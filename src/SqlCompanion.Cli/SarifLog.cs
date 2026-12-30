using System.Collections.Immutable;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Analysis;

namespace SqlCompanion.Cli;

/// <summary>The findings of one <c>analyze</c> run as a SARIF 2.1.0 log (ANA-011), the format CI systems read.</summary>
/// <remarks>
/// The same scripts give the same bytes: no times, no machine or user names, and paths relative to
/// <paramref name="baseDirectory"/>, so a log can be compared, cached and shared.
/// </remarks>
/// <param name="baseDirectory">Paths in the log are relative to this folder: normally the root of the repository.</param>
public sealed class SarifLog(string baseDirectory)
{
    private readonly List<(string Uri, LineMap Lines, Diagnostic Diagnostic)> _results = [];

    /// <summary>Only names that say what they are: the file is replaced, so it must never be a script given by mistake.</summary>
    public static bool IsLogName(string path) =>
        path.EndsWith(".sarif", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".sarif.json", StringComparison.OrdinalIgnoreCase);

    public void Add(string file, LineMap lines, IEnumerable<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var uri = UriOf(file);
        _results.AddRange(diagnostics.Select(d => (uri, lines, d)));
    }

    public void Write(Stream stream)
    {
        // Only the rules that reported something: listing one that needs a connection would claim that it was checked.
        var reported = _results.Select(r => r.Diagnostic.Id).ToHashSet(StringComparer.Ordinal);
        var rules = RuleCatalogue.All.Where(r => reported.Contains(r.Id)).ToImmutableArray();

        // The relaxed encoder keeps quotes and accents readable; what it leaves alone matters in HTML only.
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        json.WriteStartObject();
        json.WriteString("$schema", "https://docs.oasis-open.org/sarif/sarif/v2.1.0/errata01/os/schemas/sarif-schema-2.1.0.json");
        json.WriteString("version", "2.1.0");
        json.WriteStartArray("runs");
        json.WriteStartObject();
        WriteTool(json, rules);

        // Both as LineMap counts them. SARIF's own default leaves out a lone \r.
        json.WriteString("columnKind", "utf16CodeUnits");
        json.WriteStartArray("newlineSequences");
        json.WriteStringValue("\r\n");
        json.WriteStringValue("\n");
        json.WriteStringValue("\r");
        json.WriteEndArray();

        json.WriteStartArray("results"); // written even when empty: without it, the log says that nothing was analysed
        foreach (var (uri, lines, diagnostic) in _results)
        {
            WriteResult(json, uri, lines, diagnostic, rules);
        }

        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteTool(Utf8JsonWriter json, ImmutableArray<RuleDescriptor> rules)
    {
        json.WriteStartObject("tool");
        json.WriteStartObject("driver");
        json.WriteString("name", "sqlwc");
        json.WriteString("fullName", "SQL Workbench Companion");
        json.WriteString("semanticVersion", typeof(SarifLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0");
        json.WriteStartArray("rules");
        foreach (var rule in rules)
        {
            json.WriteStartObject();
            json.WriteString("id", rule.Id);
            json.WriteString("name", rule.Name); // Azure DevOps requires it
            WriteText(json, "shortDescription", rule.Title + ".");
            WriteText(json, "fullDescription", rule.Rationale);
            WriteText(json, "help", rule.Rationale);
            json.WriteStartObject("defaultConfiguration");
            json.WriteString("level", LevelOf(rule.DefaultSeverity));
            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteResult(Utf8JsonWriter json, string uri, LineMap lines, Diagnostic diagnostic, ImmutableArray<RuleDescriptor> rules)
    {
        var start = lines.GetPosition(diagnostic.Span.Start);
        var end = lines.GetPosition(diagnostic.Span.End);

        json.WriteStartObject();
        json.WriteString("ruleId", diagnostic.Id);
        json.WriteNumber("ruleIndex", rules.IndexOf(rules.First(r => r.Id == diagnostic.Id)));
        json.WriteString("level", LevelOf(diagnostic.Severity));
        WriteText(json, "message", diagnostic.Message);
        json.WriteStartArray("locations");
        json.WriteStartObject();
        json.WriteStartObject("physicalLocation");
        json.WriteStartObject("artifactLocation");
        json.WriteString("uri", uri);
        json.WriteEndObject();
        json.WriteStartObject("region");
        json.WriteNumber("startLine", start.Line + 1);
        json.WriteNumber("startColumn", start.Character + 1);
        json.WriteNumber("endLine", end.Line + 1);
        json.WriteNumber("endColumn", end.Character + 1); // the column after the last character
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteText(Utf8JsonWriter json, string property, string text)
    {
        json.WriteStartObject(property);
        json.WriteString("text", text);
        json.WriteEndObject();
    }

    private static string LevelOf(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => "error",
        DiagnosticSeverity.Warning => "warning",
        _ => "note", // SARIF has nothing lower that is still shown
    };

    /// <summary>Relative with <c>/</c> below the base folder; elsewhere absolute, since <c>../</c> means nothing to a reader of the log.</summary>
    private string UriOf(string file)
    {
        var relative = Path.GetRelativePath(baseDirectory, file);
        var segments = relative.Split(Path.DirectorySeparatorChar);
        return Path.IsPathRooted(relative) || segments[0] == ".."
            ? new Uri(file).AbsoluteUri
            : string.Join('/', segments.Select(Uri.EscapeDataString));
    }
}
