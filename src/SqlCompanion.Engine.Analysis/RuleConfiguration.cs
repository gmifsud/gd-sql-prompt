using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using SqlCompanion.Engine.Binding;

namespace SqlCompanion.Engine.Analysis;

/// <summary>
/// ANA-007: which rules run and how severe they are. The file is JSON, <c>{ "rules": { "SQLC0301": "error" } }</c>;
/// values are <c>error</c>, <c>warning</c>, <c>information</c>, <c>hint</c> and <c>off</c>. See <c>docs/query-risk.md</c>.
/// A project's file can also suppress rules for some of its scripts (ANA-008, <see cref="ProjectSuppression"/>).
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
        QueryRiskDiagnosticIds.NullComparison,
        SuppressionDiagnosticIds.InvalidSuppression,
        UnusedDeclarationDiagnosticIds.UnusedVariable,
        UnusedDeclarationDiagnosticIds.UnusedParameter,
        UnusedDeclarationDiagnosticIds.ValueNeverRead,
        PerformanceDiagnosticIds.CalculationOnColumn,
        PerformanceDiagnosticIds.LeadingWildcard,
        PerformanceDiagnosticIds.ConvertedColumn);

    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Severity by rule id; null is off.</summary>
    private readonly ImmutableDictionary<string, DiagnosticSeverity?> _rules;

    private readonly ImmutableArray<ProjectSuppression> _suppressions;

    private RuleConfiguration(ImmutableDictionary<string, DiagnosticSeverity?> rules, ImmutableArray<ProjectSuppression> suppressions, ImmutableArray<string> problems)
    {
        _rules = rules;
        _suppressions = suppressions;
        Problems = problems;
    }

    /// <summary>Every rule at its own severity.</summary>
    public static RuleConfiguration Default { get; } =
        new(ImmutableDictionary.Create<string, DiagnosticSeverity?>(StringComparer.OrdinalIgnoreCase), [], []);

    /// <summary>Entries that were ignored, in words. The CLI refuses such a file: a misspelt rule must not pass a build.</summary>
    public ImmutableArray<string> Problems { get; }

    /// <summary>Reads a file; entries it cannot use are skipped and listed in <see cref="Problems"/>.</summary>
    /// <param name="stream">The file.</param>
    /// <param name="folder">Its folder, which the patterns of its suppressions start from; null for the personal file, which has none.</param>
    /// <exception cref="JsonException">The text is not a JSON object.</exception>
    public static RuleConfiguration Parse(Stream stream, string? folder = null)
    {
        using var json = JsonDocument.Parse(stream, JsonOptions);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The file must contain a JSON object.");
        }

        var problems = ImmutableArray.CreateBuilder<string>();
        var rules = json.RootElement.TryGetProperty("rules", out var section) ? ReadRules(section, problems) : Default._rules;
        var suppressions = json.RootElement.TryGetProperty("suppressions", out section) ? ReadSuppressions(section, folder, problems) : [];
        return new RuleConfiguration(rules, suppressions, problems.ToImmutable());
    }

    private static ImmutableDictionary<string, DiagnosticSeverity?> ReadRules(JsonElement section, ImmutableArray<string>.Builder problems)
    {
        if (section.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("\"rules\" must be an object of rule ids and severities.");
        }

        var rules = Default._rules.ToBuilder();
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

        return rules.ToImmutable();
    }

    private static ImmutableArray<ProjectSuppression> ReadSuppressions(JsonElement section, string? folder, ImmutableArray<string>.Builder problems)
    {
        if (section.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("\"suppressions\" must be a list.");
        }

        if (folder is null)
        {
            problems.Add($"\"suppressions\" belong in a project's {ProjectFileName}");
            return [];
        }

        var suppressions = ImmutableArray.CreateBuilder<ProjectSuppression>();
        foreach (var entry in section.EnumerateArray())
        {
            if (ProjectSuppression.TryCreate(Text("rule"), Text("files"), Text("reason"), folder, out var suppression) is { } problem)
            {
                problems.Add(problem);
            }
            else
            {
                suppressions.Add(suppression!);
            }

            string? Text(string name) =>
                entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        return suppressions.ToImmutable();
    }

    /// <summary>These settings, with <paramref name="other"/> winning where both name a rule.</summary>
    public RuleConfiguration OverriddenBy(RuleConfiguration other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new RuleConfiguration(_rules.SetItems(other._rules), _suppressions.AddRange(other._suppressions), Problems.AddRange(other.Problems));
    }

    /// <summary>Whether this configuration names the rule, and the severity it gives it; null is off.</summary>
    public bool TryGetSeverity(string rule, out DiagnosticSeverity? severity) => _rules.TryGetValue(rule, out severity);

    /// <summary>
    /// The file's text with one rule changed. Only that entry is touched, so comments, order and other sections stay as
    /// they are.
    /// </summary>
    /// <param name="json">The present text; null or blank when there is no file.</param>
    /// <param name="rule">A configurable rule.</param>
    /// <param name="severity">Its severity; null turns it off.</param>
    /// <exception cref="JsonException">The present text is not usable: it is never overwritten.</exception>
    public static string Set(string? json, string rule, DiagnosticSeverity? severity)
    {
        if (!ConfigurableRules.TryGetValue(rule, out var id))
        {
            throw new ArgumentException("Not a configurable rule.", nameof(rule));
        }

        var value = $"\"{NameOf(severity)}\"";
        var entry = $"\"{id}\": {value}";
        if (string.IsNullOrWhiteSpace(json))
        {
            return $$"""
                {
                  "rules": {
                    {{entry}}
                  }
                }

                """;
        }

        var text = Encoding.UTF8.GetBytes(json);
        using (var present = new MemoryStream(text))
        {
            Parse(present);
        }

        var (at, length, insert) = FindEdit(text, id, entry, value);
        byte[] changed = [.. text.AsSpan(0, at), .. Encoding.UTF8.GetBytes(insert), .. text.AsSpan(at + length)];
        using var check = new MemoryStream(changed);
        return Parse(check).TryGetSeverity(id, out var set) && set == severity
            ? Encoding.UTF8.GetString(changed)
            : throw new JsonException("The entry could not be changed.");
    }

    /// <summary>Replaces the rule's value, else adds an entry to "rules", else adds "rules". As when reading, the last of equal names counts.</summary>
    private static (int At, int Length, string Insert) FindEdit(byte[] text, string id, string entry, string value)
    {
        var reader = new Utf8JsonReader(text, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        reader.Read();
        var root = (int)reader.BytesConsumed; // after the opening brace
        var isRootEmpty = true;
        (int At, int Length, string Insert)? edit = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            isRootEmpty = false;
            var isRules = reader.ValueTextEquals("rules");
            reader.Read();
            if (!isRules)
            {
                reader.Skip();
                continue;
            }

            var start = (int)reader.BytesConsumed;
            var isEmpty = true;
            (int, int, string)? existing = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                isEmpty = false;
                var isIt = string.Equals(reader.GetString(), id, StringComparison.OrdinalIgnoreCase);
                reader.Read();
                var from = (int)reader.TokenStartIndex;
                reader.Skip();
                if (isIt)
                {
                    existing = (from, (int)reader.BytesConsumed - from, value);
                }
            }

            edit = existing ?? Insertion(text, start, entry, isEmpty);
        }

        return edit ?? Insertion(text, root, $"\"rules\": {{ {entry} }}", isRootEmpty);
    }

    /// <summary>First in the object, set off by the same white space as what is first now.</summary>
    private static (int At, int Length, string Insert) Insertion(byte[] text, int start, string entry, bool isEmpty)
    {
        var end = start;
        while (end < text.Length && text[end] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            end++;
        }

        var space = end == start ? " " : Encoding.UTF8.GetString(text, start, end - start);
        return isEmpty ? (start, 0, " " + entry + (end == start ? " " : string.Empty)) : (start, 0, space + entry + ",");
    }

    /// <summary>The name a file and the protocol use for a severity; null is <c>off</c>.</summary>
    public static string NameOf(DiagnosticSeverity? severity) => severity switch
    {
        DiagnosticSeverity.Error => "error",
        DiagnosticSeverity.Warning => "warning",
        DiagnosticSeverity.Information => "information",
        DiagnosticSeverity.Hint => "hint",
        _ => "off",
    };

    /// <param name="found">What the rules found.</param>
    /// <param name="path">The script; null for an unsaved one, which no project suppression covers.</param>
    public ImmutableArray<Diagnostic> Apply(ImmutableArray<Diagnostic> found, string? path)
    {
        if (path is not null && !_suppressions.IsEmpty && !found.IsEmpty)
        {
            var suppressed = _suppressions.Where(s => s.Covers(path)).Select(s => s.Rule).ToHashSet(StringComparer.OrdinalIgnoreCase);
            found = found.RemoveAll(d => suppressed.Contains(d.Id));
        }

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

    /// <summary>The reverse of <see cref="NameOf"/>, in any case.</summary>
    public static bool TryReadSeverity(string value, out DiagnosticSeverity? severity)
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

/// <summary>Which file gives a rule its severity.</summary>
public enum RuleOrigin
{
    Default,
    Personal,
    Project,
}

/// <summary>A rule as it applies to one document; a null severity is off.</summary>
public sealed record RuleState(RuleDescriptor Rule, DiagnosticSeverity? Severity, RuleOrigin Origin);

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
    private readonly WatchedSettingsFile<RuleConfiguration>? _personal = personalPath is null ? null : Watch(personalPath, folder: null, log, time);
    private readonly ConcurrentDictionary<string, WatchedSettingsFile<RuleConfiguration>> _projects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Checked, string? File)> _found = new(StringComparer.Ordinal);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "rules.json");

    public RuleConfiguration For(string documentUri)
    {
        var personal = _personal?.Current ?? RuleConfiguration.Default;
        return ProjectSettingsFor(documentUri) is { } project ? personal.OverriddenBy(project) : personal;
    }

    /// <summary>Every rule as it applies to the document, and which file decides that.</summary>
    public ImmutableArray<RuleState> Describe(string documentUri)
    {
        var personal = _personal?.Current ?? RuleConfiguration.Default;
        var project = ProjectSettingsFor(documentUri) ?? RuleConfiguration.Default;
        return
        [
            .. RuleCatalogue.All.Select(rule =>
                project.TryGetSeverity(rule.Id, out var severity) ? new RuleState(rule, severity, RuleOrigin.Project)
                : personal.TryGetSeverity(rule.Id, out severity) ? new RuleState(rule, severity, RuleOrigin.Personal)
                : new RuleState(rule, rule.DefaultSeverity, RuleOrigin.Default)),
        ];
    }

    /// <summary>Changes a rule in the personal file, in effect from the next analysis on. Never touches a project file.</summary>
    /// <returns>Why nothing was changed, or null.</returns>
    public string? Set(string documentUri, string rule, DiagnosticSeverity? severity)
    {
        if (_personal is null || personalPath is null)
        {
            return "there is no personal rules file";
        }

        if (!RuleConfiguration.ConfigurableRules.Contains(rule))
        {
            return "this rule cannot be changed";
        }

        if (ProjectSettingsFor(documentUri) is { } project && project.TryGetSeverity(rule, out _))
        {
            return $"this script's project decides about the rule, in {RuleConfiguration.ProjectFileName}";
        }

        var name = Path.GetFileName(personalPath);
        try
        {
            var exists = File.Exists(personalPath);
            var path = (exists ? File.ResolveLinkTarget(personalPath, returnFinalTarget: true)?.FullName : null) ?? personalPath; // replace the file, not a link to it
            var text = RuleConfiguration.Set(exists ? File.ReadAllText(path) : null, rule, severity);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var draft = path + ".new";
            File.WriteAllText(draft, text);
            File.Move(draft, path, overwrite: true); // in one step: a crash leaves the old file or the new one
        }
        catch (JsonException)
        {
            return $"{name} has a mistake in it; correct it first";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"{name} could not be written ({exception.GetType().Name})";
        }

        _personal.Reload();
        return null;
    }

    private RuleConfiguration? ProjectSettingsFor(string documentUri) =>
        ProjectFileFor(documentUri) is { } file ? _projects.GetOrAdd(file, path => Watch(path, Path.GetDirectoryName(path), log, time)).Current : null;

    /// <summary>The document's file, or null for a document that is not one.</summary>
    internal static string? PathOf(string documentUri) =>
        Uri.TryCreate(documentUri, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : null;

    private string? ProjectFileFor(string documentUri)
    {
        if (Path.GetDirectoryName(PathOf(documentUri)) is not { Length: > 0 } folder)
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

    private static WatchedSettingsFile<RuleConfiguration> Watch(string path, string? folder, Action<string>? log, TimeProvider? time) =>
        new(path, "Rules", RuleConfiguration.Default, stream =>
        {
            var configuration = RuleConfiguration.Parse(stream, folder);
            if (!configuration.Problems.IsEmpty)
            {
                log?.Invoke($"Rules: {configuration.Problems.Length} entries ignored in {Path.GetFileName(path)} (unknown rule or severity, or an incomplete suppression).");
            }

            return configuration;
        }, log, time);
}

/// <summary>Applies the document's rule configuration, its project's suppressions included, to another service's findings.</summary>
public sealed class ConfiguredDiagnosticService(IDiagnosticService inner, Func<string, RuleConfiguration> configurationFor) : IDiagnosticService
{
    public async ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var found = await inner.GetDiagnosticsAsync(document, cancellationToken).ConfigureAwait(false);
        return found.IsEmpty ? found : configurationFor(document.Uri).Apply(found, RuleSettings.PathOf(document.Uri));
    }
}
