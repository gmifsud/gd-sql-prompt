using System.Collections.Immutable;
using System.Text;
using CsCheck;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Formatting;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Tests;

/// <summary>ANA-008: findings accepted in the script or in the project's file, each with a reason.</summary>
public sealed class SuppressionTests
{
    private static readonly SuppressingDiagnosticService Service = new(new CompositeDiagnosticService(new SyntaxDiagnosticService(), new QueryRiskDiagnosticService()));

    [Theory]
    [InlineData("-- sqlwc-ignore SQLC0301: staging table\nDELETE FROM t;")]
    [InlineData("DELETE FROM t; -- sqlwc-ignore SQLC0301: staging table")]
    [InlineData("DELETE FROM t -- sqlwc-ignore SQLC0301: staging table")]
    [InlineData("DELETE /* sqlwc-ignore SQLC0301: staging table */ FROM t;")]
    [InlineData("DELETE\n-- sqlwc-ignore SQLC0301: staging table\nFROM t;")]
    [InlineData("--sqlwc-ignore sqlc0301:staging table\nDELETE FROM t;")]
    [InlineData("-- SQLWC-IGNORE: SQLC0301: staging table\nDELETE FROM t;", false)] // the first colon ends the rules
    [InlineData("/* sqlwc-ignore\n   SQLC0301: staging\n   table */\nDELETE FROM t;")]
    [InlineData("-- sqlwc-ignore SQLC0302, SQLC0301: staging table\n-- more about it\n\nDELETE FROM t;")]
    [InlineData("SELECT 1;\n-- sqlwc-ignore SQLC0301: staging table\nWITH c AS (SELECT * FROM t) DELETE FROM c;")]
    [InlineData("IF @x = 1\n    -- sqlwc-ignore SQLC0301: staging table\n    DELETE FROM t;")]
    [InlineData("CREATE PROCEDURE p AS\nBEGIN\n    -- sqlwc-ignore SQLC0301: staging table\n    DELETE FROM t;\nEND")]
    [InlineData("IF @a = NULL SELECT 1;\n-- sqlwc-ignore SQLC0303: legacy check\nELSE SELECT 2;")] // before ELSE: still the IF
    public async Task AReason_SuppressesTheRuleForItsStatement(string sql, bool suppressed = true) =>
        Assert.Equal(suppressed ? [] : ["SQLC0301", "SQLC0401"], await IdsAsync(sql));

    [Theory]
    [InlineData("-- sqlwc-ignore SQLC0301: a\nDELETE FROM t;\nDELETE FROM u;")] // the next statement
    [InlineData("DELETE FROM u;\n-- sqlwc-ignore SQLC0301: a\nDELETE FROM t;")] // the one before
    [InlineData("DELETE FROM t; -- sqlwc-ignore SQLC0301: a\nDELETE FROM u;")]
    [InlineData("-- sqlwc-ignore SQLC0301: a\nIF @x = 1 DELETE FROM t;")] // nested: said nowhere near the DELETE
    [InlineData("-- sqlwc-ignore SQLC0301: a\nCREATE PROCEDURE p AS DELETE FROM t;")]
    [InlineData("-- sqlwc-ignore SQLC0302: a\nDELETE FROM t;")] // another rule
    [InlineData("-- sqlwc-ignored SQLC0301: a\nDELETE FROM t;")]
    [InlineData("-- see sqlwc-ignore SQLC0301: a\nDELETE FROM t;")]
    [InlineData("SELECT 'x -- sqlwc-ignore SQLC0301: a';\nDELETE FROM t;")]
    public async Task OtherFindings_Stay(string sql) => Assert.Equal(["SQLC0301"], await IdsAsync(sql));

    [Theory]
    [InlineData("-- sqlwc-ignore SQLC0301", "without a reason")]
    [InlineData("-- sqlwc-ignore SQLC0301:", "without a reason")]
    [InlineData("-- sqlwc-ignore SQLC0301: ...", "without a reason")]
    [InlineData("-- sqlwc-ignore SQLC0301 staging table", "without a reason")]
    [InlineData("-- sqlwc-ignore", "without a reason")]
    [InlineData("-- sqlwc-ignore: staging table", "names no rule")]
    [InlineData("-- sqlwc-ignore SQLC031: staging table", "'SQLC031' is not a rule")]
    [InlineData("-- sqlwc-ignore SQLC0301, SQLC0101: staging table", "'SQLC0101' is not a rule")] // all or nothing
    [InlineData("-- sqlwc-ignore SQLC0401: staging table", "'SQLC0401' is not a rule")]
    public async Task AnIncompleteSuppression_HasNoEffect_AndIsReportedOnTheComment(string comment, string message)
    {
        var sql = $"SELECT 1;\n{comment}\nDELETE FROM t;";
        var found = await FindAsync(sql);
        Assert.Equal(["SQLC0301", "SQLC0401"], found.Select(d => d.Id));
        Assert.Contains(message, found[1].Message, StringComparison.Ordinal);
        Assert.Equal(comment, sql.Substring(found[1].Span.Start, found[1].Span.Length));
    }

    [Theory]
    [InlineData("DELETE FROM t WHERE Id = 1;\n-- sqlwc-ignore SQLC0301: a\n")]
    [InlineData("SELECT 1\nGO -- sqlwc-ignore SQLC0301: a\nSELECT 2")]
    public async Task ASuppressionWithoutAStatement_IsReported(string sql) =>
        Assert.Contains("no statement", Assert.Single(await FindAsync(sql)).Message, StringComparison.Ordinal);

    [Fact]
    public async Task ASuppressionThatIsNotNeeded_IsFine() => // the rule may be off here and on for a colleague, or need a connection
        Assert.Empty(await IdsAsync("-- sqlwc-ignore SQLC0201: created by the deployment\nSELECT * FROM t;"));

    [Fact]
    public async Task SyntaxErrors_CannotBeSuppressed() =>
        Assert.Equal(["SQLC0101", "SQLC0401"], await IdsAsync("-- sqlwc-ignore SQLC0101: I know\nSELECT COUNT(* FROM t;"));

    [Theory]
    [InlineData("DELETE FROM t;", "-- sqlwc-ignore SQLC0301: ▌\r\nDELETE FROM t;")]
    [InlineData("SELECT 1;\n\tDELETE\n\tFROM t;", "SELECT 1;\n\t-- sqlwc-ignore SQLC0301: ▌\n\tDELETE\n\tFROM t;")]
    [InlineData("SELECT 1;\r\n  DELETE FROM t;", "SELECT 1;\r\n  -- sqlwc-ignore SQLC0301: ▌\r\n  DELETE FROM t;")]
    [InlineData("IF @x = 1 DELETE FROM t;", "IF @x = 1 DELETE /* sqlwc-ignore SQLC0301: ▌ */ FROM t;")]
    [InlineData("SELECT 1; DELETE FROM t;", "SELECT 1; DELETE /* sqlwc-ignore SQLC0301: ▌ */ FROM t;")]
    [InlineData("/* c */ DELETE FROM t;", "/* c */ DELETE /* sqlwc-ignore SQLC0301: ▌ */ FROM t;")]
    [InlineData("GO\nWITH c AS (SELECT * FROM t)\nDELETE FROM c;", "GO\n-- sqlwc-ignore SQLC0301: ▌\nWITH c AS (SELECT * FROM t)\nDELETE FROM c;")]
    public async Task TheInsertedComment_WorksOnceItHasAReason(string sql, string expected)
    {
        var finding = Assert.Single(await FindAsync(sql));
        var edit = InlineSuppressions.CommentFor(SyntaxTree.Parse(sql), finding.Id, finding.Span.Start)!;
        Assert.Equal(expected, sql.Insert(edit.Position, edit.Text.Insert(edit.Caret, "▌")));

        Assert.Equal(["SQLC0301", "SQLC0401"], await IdsAsync(sql.Insert(edit.Position, edit.Text)));
        Assert.Empty(await IdsAsync(sql.Insert(edit.Position, edit.Text.Insert(edit.Caret, "why"))));
    }

    [Theory]
    [InlineData("SQLC0101")]
    [InlineData("SQLC0401")]
    [InlineData("nonsense")]
    public void NoComment_IsOfferedForWhatCannotBeSuppressed(string rule) =>
        Assert.Null(InlineSuppressions.CommentFor(SyntaxTree.Parse("DELETE FROM t;"), rule, 0));

    /// <summary>Whatever the layout and the style: suppressed statements stay suppressed and the others reported.</summary>
    [Fact]
    public void Formatting_NeverMovesASuppressionToAnotherStatement()
    {
        string[] pieces =
        [
            "DELETE FROM t0;\n",
            "-- sqlwc-ignore SQLC0301: r\nDELETE FROM t1;\n",
            "DELETE FROM t2; -- sqlwc-ignore SQLC0301: r\n",
            "DELETE FROM t3 -- sqlwc-ignore SQLC0301: r\n",
            "SELECT 1; DELETE /* sqlwc-ignore SQLC0301: r */ FROM t4;\n",
            "IF @a = 1\n-- sqlwc-ignore SQLC0301: r\nDELETE FROM t5;\nELSE DELETE FROM t0;\n",
            "SELECT 1, 2 FROM a WHERE b = 1;\n",
        ];
        var profiles = StyleProfile.BuiltIn.Values.ToArray();
        Gen.Select(Gen.Int[0, pieces.Length - 1].Array[1, 6], Gen.Int[0, profiles.Length - 1]).Sample((chosen, profile) =>
        {
            var sql = string.Concat(chosen.Select(i => pieces[i]));
            var formatted = SqlFormatter.Format(sql, profiles[profile]).Text;
            return Reported(sql).SequenceEqual(Reported(formatted)) && !Reported(sql).Any(t => t != "t0");
        });

        static List<string> Reported(string sql) =>
            [.. Service.GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 0, sql), CancellationToken.None).AsTask().GetAwaiter().GetResult()
                .Select(d => sql.Substring(sql.IndexOf('t', sql.IndexOf("FROM", d.Span.Start, StringComparison.OrdinalIgnoreCase)), 2))];
    }

    [Theory]
    [InlineData("staging/**/*.sql", "staging/a.sql", true)]
    [InlineData("staging/**/*.sql", "staging/x/y/A.SQL", true)] // as on Windows, whatever the build server
    [InlineData("Staging\\*.sql", "staging/a.sql", true)]
    [InlineData("staging/*.sql", "staging/x/a.sql", false)]
    [InlineData("staging/**/*.sql", "deploy/staging/a.sql", false)] // from the file's folder, not anywhere
    [InlineData("a.sql", "a.sql", true)]
    [InlineData("a.sql", "x/a.sql", false)]
    [InlineData("**/a.sql", "x/a.sql", true)]
    public void ProjectSuppressions_CoverTheirFiles(string files, string script, bool covered)
    {
        var folder = Path.Combine(Path.GetTempPath(), "project");
        var configuration = Parse($$"""{ "suppressions": [ { "rule": "sqlc0301", "files": {{System.Text.Json.JsonSerializer.Serialize(files)}}, "reason": "scratch data" } ] }""", folder);
        Assert.Empty(configuration.Problems);

        ImmutableArray<Diagnostic> found = [Finding("SQLC0301"), Finding("SQLC0302")];
        Assert.Equal(covered ? ["SQLC0302"] : ["SQLC0301", "SQLC0302"], configuration.Apply(found, Path.Combine([folder, .. script.Split('/')])).Select(d => d.Id));
        Assert.Equal(2, configuration.Apply(found, path: null).Length); // unsaved
        Assert.Equal(2, configuration.Apply(found, Path.Combine(Path.GetTempPath(), "elsewhere", "a.sql")).Length);
    }

    [Theory]
    [InlineData("""{ "rule": "SQLC0301", "files": "*.sql" }""", "SQLC0301: a suppression needs a \"reason\"")]
    [InlineData("""{ "rule": "SQLC0301", "files": "*.sql", "reason": "-" }""", "SQLC0301: a suppression needs a \"reason\"")]
    [InlineData("""{ "rule": "SQLC0301", "reason": "r" }""", "SQLC0301: \"files\" must be a pattern")]
    [InlineData("""{ "rule": "SQLC0301", "files": "../other/*.sql", "reason": "r" }""", "SQLC0301: \"files\" must be a pattern")]
    [InlineData("""{ "rule": "SQLC0301", "files": "/a/*.sql", "reason": "r" }""", "SQLC0301: \"files\" must be a pattern")]
    [InlineData("""{ "rule": "SQLC0301", "files": "C:\\a\\*.sql", "reason": "r" }""", "SQLC0301: \"files\" must be a pattern")]
    [InlineData("""{ "rule": "SQLC0101", "files": "*.sql", "reason": "r" }""", "'SQLC0101' is not a rule that can be suppressed")]
    [InlineData("""{ "files": "*.sql", "reason": "r" }""", "'' is not a rule that can be suppressed")]
    [InlineData("\"SQLC0301\"", "'' is not a rule that can be suppressed")]
    public void MistakenEntries_AreReported_AndTheRestApplies(string entry, string problem)
    {
        var folder = Path.GetTempPath();
        var configuration = Parse($$"""{ "suppressions": [ {{entry}}, { "rule": "SQLC0302", "files": "**/*.sql", "reason": "r" } ] }""", folder);
        Assert.StartsWith(problem, Assert.Single(configuration.Problems), StringComparison.Ordinal);
        Assert.Equal(["SQLC0301"], configuration.Apply([Finding("SQLC0301"), Finding("SQLC0302")], Path.Combine(folder, "a.sql")).Select(d => d.Id));
    }

    [Fact]
    public void ThePersonalFile_HasNoSuppressions() =>
        Assert.Contains("sqlcompanion.json", Assert.Single(Parse("""{ "suppressions": [] }""", folder: null).Problems), StringComparison.Ordinal);

    [Fact]
    public void ASuppressionsSectionThatIsNoList_Throws() =>
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => Parse("""{ "suppressions": {} }""", Path.GetTempPath()));

    [Fact]
    public async Task TheEditor_AppliesTheProjectsSuppressions_BesideThePersonalRules()
    {
        var root = Directory.CreateTempSubdirectory("sqlc-suppress-").FullName;
        try
        {
            var personal = Path.Combine(root, "rules.json");
            await File.WriteAllTextAsync(personal, """{ "rules": { "SQLC0302": "hint" } }""", TestContext.Current.CancellationToken);
            Directory.CreateDirectory(Path.Combine(root, "p", "staging"));
            await File.WriteAllTextAsync(Path.Combine(root, "p", "sqlcompanion.json"), """{ "suppressions": [ { "rule": "SQLC0301", "files": "staging/*", "reason": "scratch" } ] }""", TestContext.Current.CancellationToken);
            var service = new ConfiguredDiagnosticService(Service, new RuleSettings(personal).For);

            Assert.Equal([("SQLC0302", DiagnosticSeverity.Hint)], await In("p/staging/a.sql"));
            Assert.Equal([("SQLC0301", DiagnosticSeverity.Warning), ("SQLC0302", DiagnosticSeverity.Hint)], await In("p/a.sql"));

            async Task<IEnumerable<(string, DiagnosticSeverity)>> In(string script) =>
                (await service.GetDiagnosticsAsync(new DocumentSnapshot(new Uri(Path.Combine(root, script)).AbsoluteUri, 1, "DELETE FROM t; UPDATE t SET a = 1;"), TestContext.Current.CancellationToken)).Select(d => (d.Id, d.Severity));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Diagnostic Finding(string id) => new(id, DiagnosticSeverity.Warning, new TextSpan(0, 1), "m");

    private static RuleConfiguration Parse(string json, string? folder) => RuleConfiguration.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json)), folder);

    private static async Task<ImmutableArray<Diagnostic>> FindAsync(string sql) =>
        await Service.GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, sql), TestContext.Current.CancellationToken);

    private static async Task<IEnumerable<string>> IdsAsync(string sql) => (await FindAsync(sql)).Select(d => d.Id);
}
