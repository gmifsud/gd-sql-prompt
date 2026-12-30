using System.Collections.Immutable;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>ANA-009: what each rule proposes, and which proposals can be applied together.</summary>
public sealed class QuickFixTests
{
    [Theory]
    [InlineData("SELECT 1 WHERE a = NULL", "SELECT 1 WHERE a IS NULL")]
    [InlineData("SELECT 1 WHERE a <> NULL", "SELECT 1 WHERE a IS NOT NULL")]
    [InlineData("SELECT 1 WHERE a != NULL", "SELECT 1 WHERE a IS NOT NULL")]
    [InlineData("select 1 where a=null", "select 1 where a is null")] // the case of the author's NULL
    [InlineData("SELECT 1 WHERE t.a + b = NULL AND c = 1", "SELECT 1 WHERE t.a + b IS NULL AND c = 1")]
    [InlineData("SELECT 1 WHERE NOT a = NULL OR c = 1", "SELECT 1 WHERE NOT a IS NULL OR c = 1")]
    [InlineData("SELECT 1 WHERE (a = NULL)", "SELECT 1 WHERE (a IS NULL)")]
    [InlineData("SELECT 1 WHERE f(a) = NULL", "SELECT 1 WHERE f(a) IS NULL")]
    [InlineData("SELECT 1 WHERE a = /* why */ NULL -- c", "SELECT 1 WHERE a IS /* why */ NULL -- c")]
    [InlineData("SELECT 1 WHERE a\n  = NULL;", "SELECT 1 WHERE a\n  IS NULL;")]
    [InlineData("SELECT 1 WHERE NULL = a", "SELECT 1 WHERE a IS NULL")]
    [InlineData("SELECT 1 WHERE b = 1 AND NULL <> t.a + 1 -- c\nORDER BY 1", "SELECT 1 WHERE b = 1 AND t.a + 1 IS NOT NULL -- c\nORDER BY 1")]
    [InlineData("SELECT 1 WHERE NOT NULL=f(a, 1) OR b = 1", "SELECT 1 WHERE NOT f(a, 1) IS NULL OR b = 1")]
    [InlineData("SELECT CASE WHEN NULL = a THEN 1 END", "SELECT CASE WHEN a IS NULL THEN 1 END")]
    [InlineData("SELECT CASE WHEN a = NULL THEN 1 ELSE 2 END", "SELECT CASE WHEN a IS NULL THEN 1 ELSE 2 END")]
    [InlineData("SELECT 1 WHERE NULL = CASE WHEN b = 1 AND c = 2 THEN d END AND e = 1", "SELECT 1 WHERE CASE WHEN b = 1 AND c = 2 THEN d END IS NULL AND e = 1")]
    [InlineData("SELECT 1 WHERE NULL = NULL", "SELECT 1 WHERE NULL IS NULL")]
    [InlineData("IF @a = NULL SELECT 1", "IF @a IS NULL SELECT 1")]
    public void NullComparisons_BecomeIsNull(string sql, string expected) => Assert.Equal(expected, FixAll(sql));

    [Theory]
    [InlineData("SELECT 1 WHERE a < NULL")] // which side of the boundary was meant?
    [InlineData("SELECT 1 WHERE a = NULL + 1")] // NULL is part of an operand
    [InlineData("SELECT 1 WHERE a + NULL = b")]
    [InlineData("SELECT 1 WHERE NULL = ANY (SELECT a FROM t)")]
    [InlineData("SELECT 1 WHERE NULL /* why */ = a")] // turning it round would lose the comment
    [InlineData("SELECT 1 WHERE NULL = -- why\n a")]
    [InlineData("SELECT 1 WHERE NULL =")]
    [InlineData("DELETE FROM dbo.t;")] // only the author knows the filter
    [InlineData("SELECT COUNT(a FROM t;")]
    [InlineData("SELECT 'a")]
    public void WhatCannotBeKnown_HasNoFix(string sql)
    {
        var found = Find(sql);
        Assert.NotEmpty(found);
        Assert.All(found, d => Assert.Null(d.Fix));
    }

    [Theory]
    [InlineData("SELECT COUNT(*)) FROM t;", "SELECT COUNT(*) FROM t;")]
    [InlineData("SELECT a)b FROM t;", "SELECT a b FROM t;")] // not ab
    public void AnExtraParenthesis_CanBeRemoved_ButOnlyByHand(string sql, string expected)
    {
        var finding = Assert.Single(Find(sql));
        Assert.Equal(("SQLC0102", "Remove this ')'", false), (finding.Id, finding.Fix!.Title, finding.Fix.IsCertain));
        Assert.Equal(expected, Apply(sql, [finding]));
        Assert.Equal(sql, FixAll(sql));
    }

    [Theory]
    [InlineData("SELECT c.Nmae FROM dbo.Customer AS c;", "SELECT c.Name FROM dbo.Customer AS c;")]
    [InlineData("SELECT c.[nam] FROM dbo.Customer AS c;", "SELECT c.[Name] FROM dbo.Customer AS c;")]
    [InlineData("SELECT Nmae FROM dbo.Customer;", "SELECT Name FROM dbo.Customer;")]
    [InlineData("SELECT OrderDat FROM sales.[Order];", "SELECT [Order Date] FROM sales.[Order];")] // two edits, and it needs brackets
    [InlineData("SELECT * FROM dbo.Custmer;", "SELECT * FROM dbo.Customer;")]
    [InlineData("SELECT * FROM Custmer;", "SELECT * FROM Customer;")]
    [InlineData("SELECT * FROM Shop.dbo.\"Custmer\";", "SELECT * FROM Shop.dbo.\"Customer\";")]
    [InlineData("SELECT * FROM sles.[Order];", "SELECT * FROM sales.[Order];")] // the schema
    [InlineData("SELECT * FROM dbo.Invoice;", "SELECT * FROM sales.Invoice;")] // the wrong schema
    [InlineData("SELECT * FROM Invoice;", "SELECT * FROM sales.Invoice;")] // the schema is missing
    [InlineData("SELECT * FROM Invioce;", "SELECT * FROM sales.Invoice;")]
    [InlineData("WITH Recent AS (SELECT 1 AS a) SELECT * FROM Recnet;", "WITH Recent AS (SELECT 1 AS a) SELECT * FROM Recent;")]
    [InlineData("DECLARE @t TABLE (Amount int); SELECT x.Amuont FROM @t AS x;", "DECLARE @t TABLE (Amount int); SELECT x.Amount FROM @t AS x;")]
    public void AMisspeltName_CanBeChangedToTheNearest_ButOnlyByHand(string sql, string expected)
    {
        var finding = Assert.Single(Find(sql));
        Assert.False(finding.Fix!.IsCertain);
        Assert.Equal($"Change to '{finding.Fix.Edit.NewText}'", finding.Fix.Title);
        var repaired = Apply(sql, [finding]);
        Assert.Equal(expected, repaired);
        Assert.Empty(Find(repaired));
        Assert.Equal(sql, FixAll(sql));
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Elephant;")] // nothing near
    [InlineData("SELECT c.Nxxe FROM dbo.Customer AS c;")] // two edits in four letters
    [InlineData("SELECT * FROM dbo.Sales2023;")] // Sales2024 is another table, not a misspelling
    [InlineData("SELECT * FROM dbo.Regoin;")] // Region is in two schemas, neither of them dbo
    [InlineData("SELECT * FROM Regoin;")]
    [InlineData("SELECT * FROM dbo.Lines;")] // Line or Liner
    [InlineData("SELECT Idd FROM dbo.Customer, sales.[Order];")] // Id would be ambiguous
    [InlineData("SELECT * FROM Shop..Custmer;")]
    public void AnUnclearName_HasNoFix(string sql) => Assert.Null(Assert.Single(Find(sql)).Fix);

    [Fact]
    public void ASelection_LimitsWhatIsFixed_AndACaretFindsWhatItTouches()
    {
        const string Sql = "SELECT 1 WHERE a = NULL;\nSELECT 2 WHERE b = NULL;\nSELECT 3 WHERE c = NULL;";
        var second = Sql.IndexOf("SELECT 2", StringComparison.Ordinal);
        Assert.Equal("SELECT 1 WHERE a = NULL;\nSELECT 2 WHERE b IS NULL;\nSELECT 3 WHERE c = NULL;", Apply(Sql, QuickFixes.Together(Find(Sql), new TextSpan(second, 24))));

        var end = Sql.IndexOf(';', StringComparison.Ordinal); // right behind NULL
        Assert.Single(QuickFixes.In(Find(Sql), new TextSpan(end, 0)));
        Assert.Empty(QuickFixes.In(Find(Sql), new TextSpan(end + 1, 0)));
    }

    [Fact]
    public void OverlappingFixes_AreAppliedOneAfterTheOther()
    {
        const string Sql = "SELECT 1 WHERE NULL = CASE WHEN a = NULL THEN 1 END;";
        var once = FixAll(Sql);
        Assert.Equal("SELECT 1 WHERE CASE WHEN a = NULL THEN 1 END IS NULL;", once);
        Assert.Equal("SELECT 1 WHERE CASE WHEN a IS NULL THEN 1 END IS NULL;", FixAll(once));
    }

    [Fact]
    public async Task ASuppressedFinding_IsNotFixed()
    {
        var service = new SuppressingDiagnosticService(new QueryRiskDiagnosticService());
        var found = await service.GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, "-- sqlwc-ignore SQLC0303: on purpose\nSELECT 1 WHERE a = NULL;"), TestContext.Current.CancellationToken);
        Assert.Empty(QuickFixes.Together(found, new TextSpan(0, 1000)));
    }

    private static string FixAll(string sql) => Apply(sql, QuickFixes.Together(Find(sql), new TextSpan(0, sql.Length)));

    private static string Apply(string sql, IEnumerable<Diagnostic> findings)
    {
        foreach (var edit in findings.Select(d => d.Fix!.Edit).OrderByDescending(e => e.Span.Start))
        {
            sql = string.Concat(sql.AsSpan(0, edit.Span.Start), edit.NewText, sql.AsSpan(edit.Span.End));
        }

        return sql;
    }

    private static ImmutableArray<Diagnostic> Find(string sql) =>
        new CompositeDiagnosticService(new SyntaxDiagnosticService(), new ResolutionDiagnosticService(new Source()), new QueryRiskDiagnosticService())
            .GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, sql), TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();

    private sealed class Source : ICatalogueSource
    {
        private static readonly CatalogueSnapshot Catalogue = new(
            new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, isCaseSensitive: false, "dbo",
            ["dbo", "sales", "stock"],
            [
                Table(1, "dbo", "Customer", "Id", "Name"),
                Table(2, "sales", "Order", "Id", "Order Date"),
                Table(3, "sales", "Invoice", "Id"),
                Table(4, "sales", "Region", "Id"),
                Table(5, "stock", "Region", "Id"),
                Table(6, "dbo", "Sales2024", "Id"),
                Table(7, "dbo", "Line", "Id"),
                Table(8, "dbo", "Liner", "Id"),
                new DbObject(9, "dbo", "Elephants", DbObjectKind.Procedure), // not something to select from
            ],
            [],
            []);

        public CatalogueSnapshot? GetCatalogue(string documentUri) => Catalogue;

        private static DbObject Table(int id, string schema, string name, params string[] columns) =>
            new(id, schema, name, DbObjectKind.Table) { Columns = [.. columns.Select((c, i) => new DbColumn(c, "int", true, i + 1))] };
    }
}
