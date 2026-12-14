using System.Collections.Immutable;
using System.Text;
using SqlCompanion.Engine.Analysis;

namespace SqlCompanion.Engine.Tests;

/// <summary>
/// ANA-005 query-risk rules and ANA-007 rule settings. <c>‹…›</c> marks where a warning is expected; text without marks
/// must produce none.
/// </summary>
public sealed class QueryRiskTests
{
    private const string NoWhere = QueryRiskDiagnosticIds.MissingWhere;
    private const string AlwaysTrue = QueryRiskDiagnosticIds.AlwaysTrueWhere;

    // ───────────────────────────── SQLC0301: no WHERE ─────────────────────────────

    [Theory]
    [InlineData("‹DELETE FROM dbo.Customer›;")]
    [InlineData("‹DELETE dbo.Customer›")]
    [InlineData("‹UPDATE dbo.Customer› SET Name = 'x';")]
    [InlineData("‹UPDATE [dbo].[Order Lines]› SET Qty = 0 OPTION (MAXDOP 1);")]
    [InlineData("‹DELETE FROM dbo.Customer› OUTPUT deleted.Id INTO @ids;")]
    [InlineData("BEGIN TRAN; ‹DELETE FROM dbo.Customer›; COMMIT;")]
    [InlineData("IF @all = 1 ‹DELETE FROM dbo.Customer›;")]
    [InlineData("CREATE PROCEDURE dbo.Purge AS BEGIN ‹DELETE FROM dbo.Customer›; END")]
    [InlineData("‹DELETE FROM dbo.A›; DELETE FROM dbo.B WHERE Id = 1;")] // the next statement's WHERE is not this one's
    [InlineData("‹UPDATE dbo.A› SET X = (SELECT MAX(Y) FROM dbo.B WHERE B.Id = 1);")] // a subquery's WHERE does not limit the target
    public void MissingWhere_IsReported(string marked) => AssertDiagnostics(marked, NoWhere);

    [Theory]
    [InlineData("‹UPDATE c› SET Name = 'x' FROM dbo.Customer AS c;")]
    [InlineData("‹UPDATE c› SET Name = s.Name FROM dbo.Customer AS c LEFT JOIN dbo.Src AS s ON s.Id = c.Id;")] // keeps every c
    [InlineData("‹DELETE c› FROM dbo.Customer AS c LEFT OUTER JOIN dbo.Src AS s ON s.Id = c.Id;")]
    [InlineData("‹DELETE c› FROM dbo.Customer AS c FULL JOIN dbo.Src AS s ON s.Id = c.Id;")]
    [InlineData("‹DELETE c› FROM dbo.Customer AS c CROSS JOIN dbo.Src AS s;")]
    [InlineData("‹UPDATE c› SET Name = s.Name FROM dbo.Customer AS c OUTER APPLY (SELECT TOP (1) Name FROM dbo.Src WHERE Id = c.Id) AS s;")]
    [InlineData("‹DELETE c› FROM dbo.Src AS s RIGHT JOIN dbo.Customer AS c ON s.Id = c.Id;")]
    [InlineData("‹DELETE c› FROM (dbo.Customer AS c LEFT JOIN dbo.Src AS s ON s.Id = c.Id);")]
    [InlineData("‹UPDATE dbo.Customer› SET Name = s.Name FROM dbo.Src AS s;")] // the target is not joined at all
    [InlineData("WITH c AS (SELECT * FROM dbo.Customer) ‹DELETE FROM c›;")]
    [InlineData("WITH s AS (SELECT Id FROM dbo.Src WHERE Id > 1) ‹DELETE FROM dbo.Customer›;")] // filters the CTE, not the target
    public void SourcesThatKeepEveryTargetRow_AreReported(string marked) => AssertDiagnostics(marked, NoWhere);

    [Theory]
    [InlineData("DELETE FROM dbo.Customer WHERE Id = 1;")]
    [InlineData("UPDATE dbo.Customer SET Name = 'x' WHERE CURRENT OF cur;")]
    [InlineData("DELETE FROM #work;")]
    [InlineData("UPDATE ##shared SET X = 1;")]
    [InlineData("DELETE FROM tempdb..#work;")]
    [InlineData("DELETE FROM @rows;")]
    [InlineData("UPDATE w SET X = 1 FROM #work AS w;")]
    [InlineData("DELETE r FROM @rows AS r;")]
    [InlineData("DELETE TOP (1000) FROM dbo.Customer;")] // batched delete
    [InlineData("UPDATE TOP (10) dbo.Customer SET X = 1;")]
    [InlineData("UPDATE c SET Name = s.Name FROM dbo.Customer AS c JOIN dbo.Src AS s ON s.Id = c.Id;")]
    [InlineData("UPDATE c SET Name = s.Name FROM dbo.Customer AS c INNER HASH JOIN dbo.Src AS s ON s.Id = c.Id;")]
    [InlineData("UPDATE dbo.Customer SET Name = s.Name FROM dbo.Customer AS c JOIN dbo.Src AS s ON s.Id = c.Id;")]
    [InlineData("DELETE c FROM dbo.Src AS s LEFT JOIN dbo.Customer AS c ON s.Id = c.Id;")] // only matched c rows
    [InlineData("DELETE c FROM dbo.Customer AS c CROSS APPLY (SELECT 1 AS X WHERE c.Id = 1) AS s;")]
    [InlineData("WITH c AS (SELECT * FROM dbo.Customer WHERE Id = 1) DELETE FROM c;")]
    [InlineData("WITH c AS (SELECT TOP (10) * FROM dbo.Customer ORDER BY Id) UPDATE c SET X = 1;")]
    [InlineData("WITH a AS (SELECT * FROM dbo.Customer WHERE Id = 1), b AS (SELECT * FROM a) DELETE FROM b;")]
    [InlineData("DELETE d FROM (SELECT TOP (10) * FROM dbo.Customer ORDER BY Id) AS d;")]
    [InlineData("WITH c AS (SELECT * FROM #work) UPDATE c SET X = 1;")]
    [InlineData("WITH c AS (SELECT * FROM @rows AS r) DELETE FROM c;")]
    [InlineData("DELETE d FROM (SELECT * FROM #work) AS d;")]
    [InlineData("DELETE FROM OPENQUERY(Srv, 'SELECT 1');")]
    [InlineData("DELETE c FROM (dbo.Customer AS c JOIN dbo.Src AS s ON s.Id = c.Id);")]
    public void LimitedOrScratchTargets_AreNotReported(string sql) => AssertDiagnostics(sql, NoWhere);

    [Theory]
    [InlineData("UPDATE STATISTICS dbo.Customer;")]
    [InlineData("TRUNCATE TABLE dbo.Customer;")]
    [InlineData("MERGE dbo.A AS t USING dbo.B AS s ON t.Id = s.Id WHEN MATCHED THEN DELETE;")]
    [InlineData("MERGE dbo.A AS t USING dbo.B AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET X = 1;")]
    [InlineData("ALTER TABLE dbo.A ADD CONSTRAINT FK FOREIGN KEY (B) REFERENCES dbo.B (Id) ON DELETE CASCADE ON UPDATE CASCADE;")]
    [InlineData("GRANT SELECT, UPDATE, DELETE ON dbo.A TO r;")]
    [InlineData("CREATE TRIGGER tr ON dbo.A AFTER UPDATE, DELETE AS SELECT 1;")]
    [InlineData("IF UPDATE(Name) SELECT 1;")]
    [InlineData("SELECT * FROM dbo.A WITH (UPDLOCK);")]
    [InlineData("DELETE")] // still being typed
    [InlineData("DELETE FROM")]
    [InlineData("DELETE FROM dbo.")]
    [InlineData("UPDATE dbo.Customer")]
    [InlineData("UPDATE dbo.Customer SET")]
    public void OtherUsesAndHalfTypedStatements_AreNotReported(string sql) => AssertDiagnostics(sql, NoWhere);

    // ───────────────────────────── SQLC0302: WHERE that filters nothing ─────────────────────────────

    [Theory]
    [InlineData("DELETE FROM dbo.Customer ‹WHERE 1 = 1›;")]
    [InlineData("UPDATE dbo.Customer SET X = 1 ‹WHERE (1=1)›;")]
    [InlineData("DELETE FROM dbo.Customer ‹WHERE 'a' = 'a'›;")]
    [InlineData("DELETE FROM dbo.Customer ‹WHERE 1 = 1 AND (2 = 2)›;")]
    [InlineData("DELETE FROM dbo.Customer ‹WHERE Id = 5 OR 1 = 1›;")]
    [InlineData("DELETE FROM dbo.Customer ‹WHERE (Id = 5 OR 1 = 1) AND 1 = 1›;")]
    public void AlwaysTrueWhere_IsReported(string marked) => AssertDiagnostics(marked, AlwaysTrue);

    [Theory]
    [InlineData("DELETE FROM dbo.Customer WHERE 1 = 1 AND Id = 5;")]
    [InlineData("DELETE FROM dbo.Customer WHERE 1 = 0;")]
    [InlineData("DELETE FROM dbo.Customer WHERE 1 = 0 OR Id = 5;")]
    [InlineData("DELETE FROM dbo.Customer WHERE NOT 1 = 1;")]
    [InlineData("DELETE FROM dbo.Customer WHERE NOT (1 = 1);")]
    [InlineData("DELETE FROM dbo.Customer WHERE Id BETWEEN 1 AND 1;")]
    [InlineData("DELETE FROM dbo.Customer WHERE CASE WHEN Id = 1 OR 1 = 1 OR Id = 2 THEN 0 ELSE 1 END = 1;")]
    [InlineData("DELETE FROM dbo.Customer WHERE EXISTS (SELECT 1 FROM dbo.Src WHERE 1 = 1);")]
    [InlineData("DELETE FROM dbo.Customer WHERE Id = Id;")] // not true for NULL
    [InlineData("SELECT * FROM dbo.Customer WHERE 1 = 1;")] // harmless
    [InlineData("DELETE FROM #work WHERE 1 = 1;")]
    [InlineData("DELETE TOP (10) FROM dbo.Customer WHERE 1 = 1;")]
    [InlineData("DELETE c FROM dbo.Customer AS c JOIN dbo.Src AS s ON s.Id = c.Id WHERE 1 = 1;")]
    public void WhereThatFilters_OrNeedNot_IsNotReported(string sql) => AssertDiagnostics(sql, AlwaysTrue);

    [Fact]
    public void Messages_NameTheStatementAndTheTable()
    {
        Assert.Equal("DELETE without WHERE affects every row of 'dbo.Customer'.", Single("DELETE FROM dbo.Customer;").Message);
        Assert.Equal("UPDATE without WHERE affects every row of 'dbo.Customer'.", Single("update c set x = 1 from dbo.Customer as c;").Message);
        Assert.Equal("This WHERE is always true, so DELETE affects every row of '[Order Lines]'.", Single("DELETE [Order Lines] WHERE 1 = 1").Message);
        Assert.Equal(DiagnosticSeverity.Warning, Single("DELETE FROM dbo.Customer;").Severity);
    }

    // ───────────────────────────── settings (ANA-007) ─────────────────────────────

    [Fact]
    public void Settings_TurnRulesOff_AndChangeSeverity_CaseInsensitively()
    {
        const string sql = "DELETE FROM dbo.A; DELETE FROM dbo.B WHERE 1 = 1;";
        var (settings, problems) = Parse("""
            // comments and trailing commas are fine
            { "rules": { "sqlc0301": "Error", "SQLC0302": "off", } }
            """);

        Assert.Empty(problems);
        var found = Assert.Single(Analyse(sql, settings));
        Assert.Equal((NoWhere, DiagnosticSeverity.Error), (found.Id, found.Severity));
    }

    [Fact]
    public void Settings_CannotHideSyntaxErrors()
    {
        var (settings, problems) = Parse("""{ "rules": { "SQLC0001": "off" } }""");

        Assert.Equal(["'SQLC0001' is not a configurable rule"], problems);
        Assert.Contains(Analyse("SELECT 'unterminated", settings), d => d.Id == "SQLC0001");
    }

    [Fact]
    public void Settings_ReportUnknownRulesAndSeverities_AndKeepTheRest()
    {
        var (settings, problems) = Parse("""{ "rules": { "SQLC9999": "off", "SQLC0301": "loud", "SQLC0302": "hint" } }""");

        Assert.Equal(["'SQLC9999' is not a configurable rule", "'SQLC0301' has an unknown severity (use off, hint, information, warning or error)"], problems);
        Assert.Equal(DiagnosticSeverity.Warning, Assert.Single(Analyse("DELETE FROM dbo.A;", settings)).Severity);
        Assert.Equal(DiagnosticSeverity.Hint, Assert.Single(Analyse("DELETE FROM dbo.A WHERE 1 = 1;", settings)).Severity);
    }

    [Fact]
    public void SettingsFile_IsReadAgainWhenItChanges_AndABrokenOneMeansDefaults()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sqlwc-analysis-{Guid.NewGuid():N}.json");
        try
        {
            var log = new List<string>();
            var clock = new ManualClock();
            var file = new AnalysisSettingsFile(path, log.Add, clock);
            Assert.Single(Analyse("DELETE FROM dbo.A;", file.Current));

            Write("""{ "rules": { "SQLC0301": "off" } }""", minutes: 1);
            Assert.Empty(Analyse("DELETE FROM dbo.A;", file.Current));

            Write("{ broken", minutes: 2);
            Assert.Single(Analyse("DELETE FROM dbo.A;", file.Current));
            Assert.Contains(log, line => line.Contains("could not be read", StringComparison.Ordinal));

            void Write(string json, int minutes)
            {
                File.WriteAllText(path, json);
                File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, minutes, 0, DateTimeKind.Utc));
                clock.Now += TimeSpan.FromMinutes(1);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (AnalysisSettings Settings, ImmutableArray<string> Problems) Parse(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var settings = AnalysisSettings.Read(stream, out var problems);
        return (settings, problems);
    }

    private static Diagnostic Single(string sql) => Assert.Single(Analyse(sql));

    private static ImmutableArray<Diagnostic> Analyse(string sql, AnalysisSettings? settings = null)
    {
        var service = new ConfiguredDiagnosticService(
            new CompositeDiagnosticService(new SyntaxDiagnosticService(), new QueryRiskDiagnosticService()),
            () => settings ?? AnalysisSettings.Default);
        return service.GetDiagnosticsAsync(new DocumentSnapshot("file:///risk.sql", 1, sql), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    private static void AssertDiagnostics(string marked, string id)
    {
        var expected = new List<string>();
        var sql = new StringBuilder();
        var start = 0;
        foreach (var c in marked)
        {
            switch (c)
            {
                case '‹':
                    start = sql.Length;
                    break;
                case '›':
                    expected.Add($"{id} [{start}..{sql.Length})");
                    break;
                default:
                    sql.Append(c);
                    break;
            }
        }

        var found = Analyse(sql.ToString()).Where(d => d.Id.StartsWith("SQLC03", StringComparison.Ordinal));
        Assert.Equal(expected, found.Select(d => $"{d.Id} [{d.Span.Start}..{d.Span.End})"));
    }
}
