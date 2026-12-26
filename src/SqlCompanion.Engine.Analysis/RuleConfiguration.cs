using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using SqlCompanion.Engine.Binding;

namespace SqlCompanion.Engine.Analysis;

/// <summary>
/// ANA-007: which rules run and how severe they are. The file is JSON, <c>{ "rules": { "SQLC0301": "error" } }</c>;
/// values are <c>error</c>, <c>warning</c>, <c>information</c>, <c>hint</c> and <c>off</c>. See <c>docs/query-risk.md</c>.
/// </summary>
public sealed class RuleConfiguration
{
    /// <summary>Name of the project file, found in the script's folder or the nearest folder above it.</summary>
    public const string ProjectFileName = "sqlcompanion.json";

    /// <summary>Rules a file may change. Syntax findings (SQLC00xx, SQLC01xx) always stand: the text does not parse.</summary>
    public static readonly FrozenSet<string> ConfigurableRules = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        ResolutionDiagnosticIds.UnresolvedObject,
        ResolutionDiagnosticIds.UnresolvedColumn,
        ResolutionDiagnosticIds.UnresolvedUnqualifiedColumn,
        QueryRiskDiagnosticIds.UnfilteredDelete,
        QueryRiskDiagnosticIds.UnfilteredUpdate,
        QueryRiskDiagnosticIds.NullComparison);

    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Severity by rule id; null is off.</summary>
    private readonly ImmutableDictionary<string, DiagnosticSeverity?> _rules;

    private RuleConfiguration(ImmutableDictionary<string, DiagnosticSeverity?> rules, ImmutableArray<string> problems)
    {
        _rules = rules;
        Problems = problems;
    }

    /// <summary>Every rule at its own severity.</summary>
    public static RuleConfiguration Default { get; } =
        new(ImmutableDictionary.Create<string, DiagnosticSeverity?>(StringComparer.OrdinalIgnoreCase), []);

    /// <summary>Entries that were ignored, in words. The CLI refuses such a file: a misspelt rule must not pass a build.</summary>
    public ImmutableArray<string> Problems { get; }

    /// <summary>Reads a file; entries it cannot use are skipped and listed in <see cref="Problems"/>.</summary>
    /// <exception cref="JsonException">The text is not a JSON object.</exception>
    public static RuleConfiguration Parse(Stream stream)
    {
        using var json = JsonDocument.Parse(stream, JsonOptions);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The file must contain a JSON object.");
        }

        if (!json.RootElement.TryGetProperty("rules", out var section))
        {
            return Default;
        }

        if (section.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("\"rules\" must be an object of rule ids and severities.");
        }

        var rules = Default._rules.ToBuilder();
        var problems = ImmutableArray.CreateBuilder<string>();
        foreach (var entry in section.EnumerateObject())
        {
            if (!ConfigurableRules.Contains(entry.Name))
            {
                problems.Add($"'{entry.Name}' is not a configurable rule");
            }
            else if (entry.Value.ValueKind != JsonValueKind.String || !TryReadSeverity(entry.Value.GetString()!, out var severity))
            {
                problems.Add($"{entry.Name}: use error, warning, information, hint or off");
            }
            else
            {
                rules[entry.Name] = severity;
            }
        }

        return new RuleConfiguration(rules.ToImmutable(), problems.ToImmutable());
    }

    /// <summary>These settings, with <paramref name="other"/> winning where both name a rule.</summary>
    public RuleConfiguration OverriddenBy(RuleConfiguration other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new RuleConfiguration(_rules.SetItems(other._rules), Problems.AddRange(other.Problems));
    }

    public ImmutableArray<Diagnostic> Apply(ImmutableArray<Diagnostic> found)
    {
        if (_rules.IsEmpty)
        {
            return found;
        }

        var kept = ImmutableArray.CreateBuilder<Diagnostic>(found.Length);
        foreach (var diagnostic in found)
        {
            if (!_rules.TryGetValue(diagnostic.Id, out var severity))
            {
                kept.Add(diagnostic);
            }
            else if (severity is { } configured)
            {
                kept.Add(diagnostic with { Severity = configured });
            }
        }

        return kept.ToImmutable();
    }

    /// <summary>The nearest project file at or above <paramref name="directory"/>, or null.</summary>
    public static string? FindProjectFile(string? directory)
    {
        for (var folder = directory; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            var candidate = Path.Combine(folder, ProjectFileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool TryReadSeverity(string value, out DiagnosticSeverity? severity)
    {
        (var known, severity) = value.ToUpperInvariant() switch
        {
            "ERROR" => (true, DiagnosticSeverity.Error),
            "WARNING" => (true, DiagnosticSeverity.Warning),
            "INFORMATION" => (true, DiagnosticSeverity.Information),
            "HINT" => (true, DiagnosticSeverity.Hint),
            "OFF" => (true, (DiagnosticSeverity?)null),
            _ => (false, null),
        };
        return known;
    }
}

/// <summary>
/// The configuration that applies to a document in an editor: the personal file (<c>rules.json</c>), overridden by the
/// nearest project file above the document. Both are re-read when they change, within <see cref="RefreshInterval"/>.
/// </summary>
/// <param name="personalPath">The personal file; null for none.</param>
/// <param name="log">Receives messages without folder, rule or object names.</param>
/// <param name="time">Clock for the refresh interval.</param>
public sealed class RuleSettings(string? personalPath, Action<string>? log = null, TimeProvider? time = null)
{
    public static readonly TimeSpan RefreshInterval = WatchedSettingsFile<RuleConfiguration>.RefreshInterval;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly WatchedSettingsFile<RuleConfiguration>? _personal = personalPath is null ? null : Watch(personalPath, log, time);
    private readonly ConcurrentDictionary<string, WatchedSettingsFile<RuleConfiguration>> _projects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Checked, string? File)> _found = new(StringComparer.Ordinal);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "rules.json");

    public RuleConfiguration For(string documentUri)
    {
        var personal = _personal?.Current ?? RuleConfiguration.Default;
        return ProjectFileFor(documentUri) is { } file
            ? personal.OverriddenBy(_projects.GetOrAdd(file, path => Watch(path, log, time)).Current)
            : personal;
    }

    private string? ProjectFileFor(string documentUri)
    {
        if (!Uri.TryCreate(documentUri, UriKind.Absolute, out var uri) || !uri.IsFile || Path.GetDirectoryName(uri.LocalPath) is not { Length: > 0 } folder)
        {
            return null; // an unsaved buffer
        }

        var now = _time.GetUtcNow();
        if (!_found.TryGetValue(folder, out var known) || now - known.Checked >= RefreshInterval)
        {
            known = (now, RuleConfiguration.FindProjectFile(folder));
            _found[folder] = known;
        }

        return known.File;
    }

    private static WatchedSettingsFile<RuleConfiguration> Watch(string path, Action<string>? log, TimeProvider? time) =>
        new(path, "Rules", RuleConfiguration.Default, stream =>
        {
            var configuration = RuleConfiguration.Parse(stream);
            if (!configuration.Problems.IsEmpty)
            {
                log?.Invoke($"Rules: {configuration.Problems.Length} entries ignored in {Path.GetFileName(path)} (unknown rule or severity).");
            }

            return configuration;
        }, log, time);
}

/// <summary>Applies the document's rule configuration to another service's findings.</summary>
public sealed class ConfiguredDiagnosticService(IDiagnosticService inner, Func<string, RuleConfiguration> configurationFor) : IDiagnosticService
{
    public async ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var found = await inner.GetDiagnosticsAsync(document, cancellationToken).ConfigureAwait(false);
        return found.IsEmpty ? found : configurationFor(document.Uri).Apply(found);
    }
}
