using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlCompanion.Engine.Binding;

namespace SqlCompanion.Engine.Analysis;

/// <summary>
/// ANA-007: which rules run and how severe they are. Rules are named by id; those not named keep their own severity.
/// <code>
/// { "rules": { "SQLC0301": "error", "SQLC0203": "off" } }
/// </code>
/// </summary>
public sealed class AnalysisSettings
{
    /// <summary>The rules a file may configure. Syntax errors are not among them: hiding one would hide a broken script.</summary>
    private static readonly FrozenSet<string> Configurable = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        ResolutionDiagnosticIds.UnresolvedObject,
        ResolutionDiagnosticIds.UnresolvedColumn,
        ResolutionDiagnosticIds.UnresolvedUnqualifiedColumn,
        QueryRiskDiagnosticIds.MissingWhere,
        QueryRiskDiagnosticIds.AlwaysTrueWhere);

    /// <summary>Configured severities by rule id; null is off.</summary>
    private readonly FrozenDictionary<string, DiagnosticSeverity?> _rules;

    private AnalysisSettings(IEnumerable<KeyValuePair<string, DiagnosticSeverity?>> rules) =>
        _rules = rules.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static AnalysisSettings Default { get; } = new([]);

    /// <summary>Reads a settings file; entries it cannot use are left out and described in <paramref name="problems"/>.</summary>
    /// <exception cref="JsonException">The file is not valid JSON of this shape.</exception>
    public static AnalysisSettings Read(Stream stream, out ImmutableArray<string> problems)
    {
        var file = JsonSerializer.Deserialize(stream, AnalysisJsonContext.Default.AnalysisFile);
        var rules = new Dictionary<string, DiagnosticSeverity?>(StringComparer.OrdinalIgnoreCase);
        var found = ImmutableArray.CreateBuilder<string>();
        foreach (var (id, value) in file?.Rules ?? [])
        {
            if (!Configurable.Contains(id))
            {
                found.Add($"'{id}' is not a configurable rule");
            }
            else if (!TryParse(value, out var severity))
            {
                found.Add($"'{id}' has an unknown severity (use off, hint, information, warning or error)");
            }
            else
            {
                rules[id] = severity;
            }
        }

        problems = found.ToImmutable();
        return new AnalysisSettings(rules);
    }

    /// <summary>The finding at its configured severity; null when its rule is off.</summary>
    internal Diagnostic? Apply(Diagnostic diagnostic) =>
        !_rules.TryGetValue(diagnostic.Id, out var severity) ? diagnostic
        : severity is { } configured ? diagnostic with { Severity = configured }
        : null;

    private static bool TryParse(string? value, out DiagnosticSeverity? severity)
    {
        severity = value?.ToUpperInvariant() switch
        {
            "ERROR" => DiagnosticSeverity.Error,
            "WARNING" => DiagnosticSeverity.Warning,
            "INFORMATION" => DiagnosticSeverity.Information,
            "HINT" => DiagnosticSeverity.Hint,
            _ => null,
        };
        return severity is not null || string.Equals(value, "off", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// The per-user settings file, <c>%APPDATA%\SqlCompanion\analysis.json</c>, re-read when it changes; missing or broken
/// means the defaults.
/// </summary>
public sealed class AnalysisSettingsFile
{
    private readonly WatchedSettingsFile<AnalysisSettings> _file;

    public AnalysisSettingsFile(string path, Action<string>? log = null, TimeProvider? time = null) =>
        _file = new WatchedSettingsFile<AnalysisSettings>(path, "Analysis", AnalysisSettings.Default, stream =>
        {
            var settings = AnalysisSettings.Read(stream, out var problems);
            foreach (var problem in problems)
            {
                log?.Invoke($"Analysis: {problem}; ignored.");
            }

            return settings;
        }, log, time);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "analysis.json");

    public AnalysisSettings Current => _file.Current;
}

/// <summary>Applies <see cref="AnalysisSettings"/> to another service's findings. The settings are read on each analysis.</summary>
public sealed class ConfiguredDiagnosticService(IDiagnosticService inner, Func<AnalysisSettings> settings) : IDiagnosticService
{
    public async ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        var current = settings();
        var found = await inner.GetDiagnosticsAsync(document, cancellationToken).ConfigureAwait(false);
        return [.. found.Select(current.Apply).OfType<Diagnostic>()];
    }
}

internal sealed record AnalysisFile(Dictionary<string, string?>? Rules);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(AnalysisFile))]
internal sealed partial class AnalysisJsonContext : JsonSerializerContext;
