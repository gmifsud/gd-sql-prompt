using System.Collections.Immutable;
using SqlCompanion.Engine.Analysis;

namespace SqlCompanion.Engine.Tests;

/// <summary>
/// ANA-005 query-risk rules. <c>‹…›</c> marks where a warning is expected; text without marks must produce none.
/// </summary>
public sealed class QueryRiskTests
{
    private const string Delete = QueryRiskDiagnosticIds.UnfilteredDelete;
    private const string Update = QueryRiskDiagnosticIds.UnfilteredUpdate;
    private const string Null = QueryRiskDiagnosticIds.NullComparison;

    // ───────────────────────────── unfiltered DELETE / UPDATE ─────────────────────────────

    [Theory]
    [InlineData("‹DELETE FROM dbo.Orders›;")]
    [InlineData("‹DELETE dbo.Orders›;")]
    [InlineData("‹delete [dbo].[Orders]› OUTPUT deleted.Id;")]
    [InlineData("‹DELETE o› FROM dbo.Orders AS o;")]
    [InlineData("‹DELETE FROM dbo.Orders› WHERE 1 = 1;")]
    [InlineData("‹DELETE FROM dbo.Orders› WHERE (1 = 1);")]
    [InlineData("‹DELETE FROM dbo.Orders› WHERE Id = 5 OR 1 = 1;")] // the classic injected or left-over tautology
    [InlineData("‹DELETE FROM dbo.Orders› WHERE Id = 5 OR ('a' = 'a' AND 2 > 1.5);")]
    [InlineData("‹DELETE TOP (100) PERCENT FROM dbo.Orders›;")]
    [InlineData("‹DELETE o› FROM dbo.Orders AS o LEFT JOIN dbo.Customer AS c ON c.Id = o.CustomerId;")] // WHERE c.Id IS NULL forgotten
    [InlineData("‹DELETE o› FROM dbo.Orders AS o CROSS JOIN dbo.Customer AS c;")]
    [InlineData("‹DELETE o› FROM dbo.Orders AS o, dbo.Customer AS c;")]
    [InlineData("‹DELETE o› FROM dbo.Orders AS o OUTER APPLY dbo.Lines(o.Id) AS l;")]
    [InlineData("WITH o AS (SELECT * FROM dbo.Orders) ‹DELETE FROM o›;")]
    [InlineData("‹DELETE o› FROM (SELECT * FROM dbo.Orders) AS o;")]
    [InlineData("CREATE PROCEDURE dbo.Clear AS BEGIN IF @@TRANCOUNT = 0 ‹DELETE FROM dbo.Orders›; END")]
    [InlineData("CREATE TRIGGER dbo.T ON dbo.Orders AFTER DELETE AS ‹DELETE dbo.Audit›;")]
    [InlineData("‹DELETE FROM dbo.Orders›\nSELECT * FROM dbo.Orders WHERE Id = 1;")] // the WHERE belongs to the next statement
    public void UnfilteredDeletes_AreReported(string marked) => AssertDiagnostics(marked, Delete);

    [Theory]
    [InlineData("‹UPDATE dbo.Orders› SET Status = 1;")]
    [InlineData("‹UPDATE dbo.Orders WITH (TABLOCK)› SET Status = 1 OPTION (MAXDOP 1);")]
    [InlineData("‹UPDATE o› SET o.Status = 1 FROM dbo.Orders AS o;")]
    [InlineData("‹UPDATE dbo.Orders› SET Status = 1 WHERE 1 <> 2;")]
    [InlineData("‹UPDATE dbo.Orders› SET Total = (SELECT SUM(l.Amount) FROM dbo.Line AS l WHERE l.OrderId = Orders.Id);")] // the WHERE is the subquery's
    [InlineData("‹UPDATE o› SET Total = x.Total FROM dbo.Orders AS o LEFT JOIN (SELECT a.Id FROM a JOIN b ON a.Id = b.Id) AS x ON x.Id = o.Id;")] // the inner join is inside the derived table
    public void UnfilteredUpdates_AreReported(string marked) => AssertDiagnostics(marked, Update);

    [Theory]
    [InlineData("DELETE FROM dbo.Orders WHERE Id = 5;")]
    [InlineData("DELETE FROM dbo.Orders WHERE 1 = 1 AND Id = 5;")] // the build-a-filter idiom
    [InlineData("DELETE FROM dbo.Orders WHERE 1 = 0;")]
    [InlineData("DELETE FROM dbo.Orders WHERE NOT (1 = 1);")]
    [InlineData("DELETE FROM dbo.Orders WHERE CASE WHEN Id = 1 OR 1 = 1 OR Id = 2 THEN Flag END = 1;")] // OR inside CASE is not the filter's
    [InlineData("DELETE FROM dbo.Orders WHERE Id = @id OR @id IS NULL;")]
    [InlineData("DELETE FROM dbo.Orders WHERE CURRENT OF orders_cursor;")]
    [InlineData("DELETE TOP (1000) FROM dbo.Orders;")] // batched
    [InlineData("DELETE TOP (@batch) FROM dbo.Orders;")]
    [InlineData("DELETE TOP (10) PERCENT FROM dbo.Orders;")]
    [InlineData("DELETE FROM #orders;")]
    [InlineData("DELETE FROM tempdb..#orders;")]
    [InlineData("DELETE FROM [#orders];")]
    [InlineData("DELETE FROM @orders;")]
    [InlineData("DELETE o FROM #orders AS o;")]
    [InlineData("DELETE o FROM @orders AS o;")]
    [InlineData("DELETE o FROM dbo.Orders AS o JOIN #ids AS i ON i.Id = o.Id;")]
    [InlineData("DELETE dbo.Orders FROM dbo.Orders INNER JOIN #ids AS i ON i.Id = Orders.Id;")]
    [InlineData("DELETE o FROM dbo.Orders AS o CROSS APPLY dbo.Lines(o.Id) AS l;")]
    [InlineData("DELETE o FROM dbo.Customer AS c LEFT JOIN dbo.Orders AS o ON o.CustomerId = c.Id;")] // only the matched orders
    [InlineData("WITH d AS (SELECT * FROM dbo.Orders WHERE Id = 5) DELETE FROM d;")]
    [InlineData("WITH d AS (SELECT TOP (5) * FROM dbo.Orders ORDER BY Id) DELETE FROM d;")]
    [InlineData("DELETE d FROM (SELECT * FROM dbo.Orders WHERE Id = 5) AS d;")]
    [InlineData("DELETE FROM OPENQUERY(Remote, 'SELECT * FROM t WHERE Id = 5');")]
    [InlineData("TRUNCATE TABLE dbo.Orders;")] // says what it does
    [InlineData("UPDATE STATISTICS dbo.Orders;")]
    [InlineData("GRANT DELETE, UPDATE ON dbo.Orders TO Clerk;")]
    [InlineData("CREATE TABLE dbo.A (B int REFERENCES dbo.C (D) ON DELETE CASCADE ON UPDATE SET NULL);")]
    [InlineData("CREATE TRIGGER dbo.T ON dbo.Orders AFTER UPDATE, DELETE AS IF UPDATE(Status) RETURN;")]
    [InlineData("MERGE dbo.A AS a USING dbo.B AS b ON a.Id = b.Id WHEN MATCHED THEN DELETE WHEN NOT MATCHED BY SOURCE THEN UPDATE SET X = 1;")]
    [InlineData("UPDATE o SET Status = 1 FROM dbo.Orders AS o JOIN dbo.Customer AS c ON c.Id = o.CustomerId;")]
    [InlineData("DELETE")] // the rest are still being typed
    [InlineData("DELETE FROM dbo.")]
    [InlineData("DELETE FROM dbo.Orders WHERE")]
    [InlineData("DELETE FROM dbo.Orders WHERE 1 = 1 AND")]
    [InlineData("DELETE FROM dbo.Orders WHERE (1 = 1")]
    [InlineData("DELETE FROM dbo.Orders WHERE (1 = 1 AND")]
    [InlineData("UPDATE dbo.Orders")]
    [InlineData("UPDATE dbo.Orders SET")]
    public void LimitedOrUnfinishedStatements_AreNotReported(string text) =>
        Assert.DoesNotContain(Analyse(text), d => d.Id is Delete or Update);

    [Fact]
    public void Messages_NameTheTargetAndTheReason()
    {
        Assert.Equal("DELETE without a WHERE clause removes every row of 'dbo.Orders'.", Assert.Single(Analyse("DELETE dbo.Orders;")).Message);
        Assert.Equal("The WHERE clause is always true: UPDATE changes every row of 'o'.", Assert.Single(Analyse("UPDATE o SET a = 1 WHERE 1 = 1;")).Message);
    }

    // ───────────────────────────── comparisons with NULL ─────────────────────────────

    [Theory]
    [InlineData("SELECT * FROM t WHERE a ‹= NULL›;")]
    [InlineData("SELECT * FROM t WHERE a ‹<> NULL› AND b ‹!= NULL› AND c ‹>= NULL›;")]
    [InlineData("SELECT * FROM t WHERE ‹NULL =› a;")]
    [InlineData("SELECT * FROM t WHERE (x = 1 OR (a ‹= null›));")]
    [InlineData("SELECT * FROM t JOIN u ON t.a ‹= NULL›;")]
    [InlineData("SELECT a FROM t GROUP BY a HAVING MAX(b) ‹= NULL›;")]
    [InlineData("IF @a ‹= NULL› PRINT 1;")]
    [InlineData("WHILE (@a ‹<> NULL›) BREAK;")]
    [InlineData("SELECT CASE WHEN a ‹= NULL› THEN 1 END FROM t;")]
    [InlineData("UPDATE t SET a = CASE WHEN b ‹= NULL› THEN NULL ELSE 1 END WHERE Id = 1;")]
    [InlineData("SELECT * FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.a ‹= NULL›);")] // once, not once per level
    [InlineData("SELECT * FROM t WHERE CASE WHEN a = 1 THEN b END ‹= NULL›;")]
    [InlineData("MERGE t USING u ON t.Id = u.Id WHEN MATCHED AND t.a ‹= NULL› THEN DELETE;")]
    [InlineData("MERGE t USING u ON t.Id = u.Id WHEN MATCHED THEN UPDATE SET a = CASE WHEN u.b = 1 THEN 1 WHEN u.b ‹= NULL› THEN 2 END;")]
    public void NullComparisonsInConditions_AreReported(string marked) => AssertDiagnostics(marked, Null);

    [Theory]
    [InlineData("UPDATE t SET a = NULL, b = NULL WHERE Id = 1;")]
    [InlineData("SELECT a = NULL FROM t;")] // an alias
    [InlineData("SELECT CASE WHEN x = 1 THEN CASE WHEN y = 1 THEN 2 END END, a = NULL FROM t;")]
    [InlineData("SELECT * FROM t WHERE Id IN (SELECT x = NULL FROM u);")]
    [InlineData("SELECT @a = NULL;")]
    [InlineData("SET @a = NULL;")]
    [InlineData("DECLARE @a int = NULL;")]
    [InlineData("EXEC dbo.P @a = NULL;")]
    [InlineData("IF @x = 1 SET @a = NULL ELSE SET @b = NULL;")]
    [InlineData("CREATE PROCEDURE dbo.P @a int = NULL AS SELECT 1;")]
    [InlineData("SELECT * FROM t WHERE a IS NULL AND b IS NOT NULL;")]
    [InlineData("SELECT * FROM t WHERE a IS NOT DISTINCT FROM NULL;")]
    [InlineData("SELECT * FROM t WHERE a = NULLIF(b, 1);")]
    [InlineData("SELECT * FROM t WHERE a = CASE WHEN b = 1 THEN NULL ELSE c END;")]
    [InlineData("MERGE t USING u ON t.Id = u.Id WHEN MATCHED THEN UPDATE SET a = NULL;")]
    [InlineData("MERGE t USING u ON t.Id = u.Id WHEN MATCHED THEN UPDATE SET a = CASE WHEN u.b = 1 THEN 1 END, c = NULL WHEN NOT MATCHED BY SOURCE THEN UPDATE SET c = NULL;")]
    [InlineData("SET ANSI_NULLS OFF;\nGO\nSELECT * FROM t WHERE a = NULL;")] // true there
    [InlineData("SET ANSI_NULLS, QUOTED_IDENTIFIER OFF;\nSELECT * FROM t WHERE a = NULL;")]
    public void AssignmentsAliasesDefaultsAndNullTests_AreNotReported(string text) => AssertDiagnostics(text, Null);

    [Fact]
    public void NullMessage_SaysWhatToWrite()
    {
        Assert.Equal("Comparing with NULL using '=' is never true: use IS NULL.", Assert.Single(Analyse("IF @a = NULL RETURN;")).Message);
        Assert.Equal("Comparing with NULL using '<>' is never true: use IS NOT NULL.", Assert.Single(Analyse("IF @a <> NULL RETURN;")).Message);
        Assert.Equal("Comparing with NULL using '<' is never true.", Assert.Single(Analyse("IF @a < NULL RETURN;")).Message);
    }

    private static void AssertDiagnostics(string marked, string id)
    {
        var expected = new List<string>();
        var text = new System.Text.StringBuilder();
        var start = 0;
        foreach (var ch in marked)
        {
            if (ch == '‹')
            {
                start = text.Length;
            }
            else if (ch == '›')
            {
                expected.Add(text.ToString(start, text.Length - start));
            }
            else
            {
                text.Append(ch);
            }
        }

        var sql = text.ToString();
        Assert.Equal(expected, Analyse(sql).Where(d => d.Id == id).Select(d => sql.Substring(d.Span.Start, d.Span.Length)));
    }

    private static ImmutableArray<Diagnostic> Analyse(string text) =>
        new QueryRiskDiagnosticService()
            .GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, text), TestContext.Current.CancellationToken)
            .AsTask().GetAwaiter().GetResult();
}
