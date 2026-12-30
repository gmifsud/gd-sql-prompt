using System.Diagnostics;
using System.Text.Json;
using SqlCompanion.Engine;

namespace SqlCompanion.Cli.Tests;

/// <summary>ANA-011: what a CI system reads from the log. CI validates a whole log against the standard as well.</summary>
public sealed class SarifLogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sqlwc-sarif-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void AResult_HasItsRuleLevelMessageAndPlace()
    {
        const string sql = "SELECT 1;\nDELETE FROM dbo.T;";
        var run = Run(sql, new Diagnostic("SQLC0301", DiagnosticSeverity.Error, new TextSpan(sql.IndexOf("DELETE", StringComparison.Ordinal), 6), "All of 'dbo.T'."));

        var result = Assert.Single(run.GetProperty("results").EnumerateArray());
        var rule = run.GetProperty("tool").GetProperty("driver").GetProperty("rules")[result.GetProperty("ruleIndex").GetInt32()];
        Assert.Equal("SQLC0301", result.GetProperty("ruleId").GetString());
        Assert.Equal("SQLC0301", rule.GetProperty("id").GetString());
        Assert.Equal("UnfilteredDelete", rule.GetProperty("name").GetString());
        Assert.Equal("error", result.GetProperty("level").GetString()); // as configured; the rule keeps its own default
        Assert.Equal("warning", rule.GetProperty("defaultConfiguration").GetProperty("level").GetString());
        Assert.Equal("All of 'dbo.T'.", result.GetProperty("message").GetProperty("text").GetString());
        Assert.Equal("a.sql", UriOf(run));
        Assert.Equal((2, 1, 2, 7), RegionOf(run));
    }

    /// <summary>Every kind of line break counts, a pair of surrogates is two columns, and an end is the column after it.</summary>
    [Theory]
    [InlineData("a\r\nb\rc\n!", 4, 1)]
    [InlineData("'😀' !", 1, 6)]
    public void Positions_AreCountedAsTheLogSays(string sql, int line, int column)
    {
        var run = Run(sql, new Diagnostic("SQLC0004", DiagnosticSeverity.Error, new TextSpan(sql.IndexOf('!', StringComparison.Ordinal), 1), "x"));

        Assert.Equal((line, column, line, column + 1), RegionOf(run));
        Assert.Equal("utf16CodeUnits", run.GetProperty("columnKind").GetString());
        Assert.Equal(["\r\n", "\n", "\r"], run.GetProperty("newlineSequences").EnumerateArray().Select(n => n.GetString()));
    }

    [Theory]
    [InlineData(DiagnosticSeverity.Error, "error")]
    [InlineData(DiagnosticSeverity.Warning, "warning")]
    [InlineData(DiagnosticSeverity.Information, "note")]
    [InlineData(DiagnosticSeverity.Hint, "note")]
    public void Levels(DiagnosticSeverity severity, string level) =>
        Assert.Equal(level, Run("x", new Diagnostic("SQLC0303", severity, new TextSpan(0, 1), "x")).GetProperty("results")[0].GetProperty("level").GetString());

    [Fact]
    public void Rules_AreThoseThatReported_AndEachResultPointsAtItsOwn()
    {
        static Diagnostic Of(string id) => new(id, DiagnosticSeverity.Warning, new TextSpan(0, 1), id);
        var run = Run("x", Of("SQLC0303"), Of("SQLC0004"), Of("SQLC0303"));

        var rules = run.GetProperty("tool").GetProperty("driver").GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToList();
        Assert.Equal(["SQLC0004", "SQLC0303"], rules);
        Assert.All(run.GetProperty("results").EnumerateArray(), r => Assert.Equal(r.GetProperty("ruleId").GetString(), rules[r.GetProperty("ruleIndex").GetInt32()]));
    }

    [Fact]
    public void NoFindings_IsAnEmptyList_NotAMissingOne() => Assert.Equal(0, Run("x").GetProperty("results").GetArrayLength());

    [Theory]
    [InlineData("sub/a b.sql", "sub/a%20b.sql")]
    [InlineData("50%#1.sql", "50%25%231.sql")]
    [InlineData("Größe.sql", "Gr%C3%B6%C3%9Fe.sql")]
    [InlineData("..a/b.sql", "..a/b.sql")]
    public void AFileBelowTheBase_IsARelativeUri(string file, string uri) => Assert.Equal(uri, UriOf(RunFor(file)));

    [Fact]
    public void AFileElsewhere_IsAnAbsoluteUri()
    {
        var uri = new Uri(UriOf(RunFor("../other #1/50%25.sql"))!);
        Assert.Equal("file", uri.Scheme);
        Assert.Equal(Path.GetFullPath("../other #1/50%25.sql", _root), uri.LocalPath);
        Assert.Empty(uri.Fragment);
    }

    [Theory]
    [InlineData("out.sarif", true)]
    [InlineData("OUT.SARIF", true)]
    [InlineData("out.sarif.json", true)]
    [InlineData("a.sql", false)]
    [InlineData("rules.json", false)]
    public void OnlyALogName_IsAccepted(string name, bool accepted) => Assert.Equal(accepted, SarifLog.IsLogName(name));

    [Fact]
    public void Analyze_WritesTheLog_BesideTheUsualOutput()
    {
        File.WriteAllText(Path.Combine(_root, "a.sql"), "DELETE FROM dbo.T;");
        File.WriteAllText(Path.Combine(_root, "b.sql"), "SELECT 'x");

        var (exitCode, output) = Analyze("--sarif", "out/log.sarif", ".");
        var first = File.ReadAllBytes(Path.Combine(_root, "out", "log.sarif"));
        Analyze("--sarif", "out/log.sarif", ".");

        Assert.Equal(1, exitCode);
        Assert.Contains("a.sql(1,1): warning SQLC0301", output, StringComparison.Ordinal);
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(_root, "out", "log.sarif")));
        using var log = JsonDocument.Parse(first);
        Assert.Equal(["SQLC0301", "SQLC0001"], log.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray().Select(r => r.GetProperty("ruleId").GetString()));
        Assert.DoesNotContain(Path.GetFileName(_root), log.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing.sql")] // no such input
    [InlineData("a.sql")] // a broken rule file
    public void AnalyzeThatStops_LeavesNoLog_NotTheLastOne(string input)
    {
        File.WriteAllText(Path.Combine(_root, "a.sql"), "SELECT 1;");
        File.WriteAllText(Path.Combine(_root, "sqlcompanion.json"), "{");
        File.WriteAllText(Path.Combine(_root, "log.sarif"), "old");

        Assert.Equal(2, Analyze("--sarif", "log.sarif", input).ExitCode);
        Assert.False(File.Exists(Path.Combine(_root, "log.sarif")));
    }

    /// <summary>What a shell makes of <c>--sarif *.sql</c>.</summary>
    [Fact]
    public void AScriptGivenAsTheLog_IsRefused_AndUntouched()
    {
        File.WriteAllText(Path.Combine(_root, "a.sql"), "SELECT 1;");
        File.WriteAllText(Path.Combine(_root, "b.sql"), "SELECT 2;");

        var (exitCode, output) = Analyze("--sarif", "a.sql", "b.sql");

        Assert.Equal(2, exitCode);
        Assert.Contains(".sarif", output, StringComparison.Ordinal);
        Assert.Equal("SELECT 1;", File.ReadAllText(Path.Combine(_root, "a.sql")));
    }

    private JsonElement RunFor(string file) => RunFor(file, "x", new Diagnostic("SQLC0004", DiagnosticSeverity.Error, new TextSpan(0, 1), "x"));

    private JsonElement Run(string sql, params Diagnostic[] diagnostics) => RunFor("a.sql", sql, diagnostics);

    private JsonElement RunFor(string file, string sql, params Diagnostic[] diagnostics)
    {
        var log = new SarifLog(_root);
        log.Add(Path.GetFullPath(file, _root), new LineMap(sql), diagnostics);
        using var stream = new MemoryStream();
        log.Write(stream);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.GetProperty("runs")[0].Clone();
    }

    private static JsonElement Place(JsonElement run) => run.GetProperty("results")[0].GetProperty("locations")[0].GetProperty("physicalLocation");

    private static string? UriOf(JsonElement run) => Place(run).GetProperty("artifactLocation").GetProperty("uri").GetString();

    private static (int, int, int, int) RegionOf(JsonElement run)
    {
        var region = Place(run).GetProperty("region");
        int Get(string name) => region.GetProperty(name).GetInt32();
        return (Get("startLine"), Get("startColumn"), Get("endLine"), Get("endColumn"));
    }

    private (int ExitCode, string Output) Analyze(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", [typeof(SarifLog).Assembly.Location, "analyze", .. arguments])
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }
}
