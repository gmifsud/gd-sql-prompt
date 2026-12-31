using System.Collections.Immutable;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>
/// ANA-006. In the conditions, ‹…› marks what is reported. That SQL Server agrees is tested in
/// <c>PerformanceSqlTests</c>.
/// </summary>
public sealed class PerformanceDiagnosticsTests
{
    private const string Sql = "SQL_Latin1_General_CP1_CI_AS";
    private const string Windows = "Latin1_General_100_CI_AS";

    [Theory]
    [InlineData("‹YEAR(Placed)› = 2026", "from 1 January")]
    [InlineData("2026 = ‹YEAR(Placed)›", "from 1 January")]
    [InlineData("‹DATEPART(yyyy, o.Placed)› IN (2025, 2026)", "from 1 January")]
    [InlineData("‹EOMONTH(Placed)› = '20260131'", "from the start of the period")]
    [InlineData("‹DATETRUNC(month, Placed)› = '20260101'", "from the start of the period")]
    [InlineData("‹FORMAT(Placed, 'yyyy-MM')› = '2026-01'", "from the start of the period")]
    [InlineData("‹CONVERT(char(8), Placed, 112)› = '20260101'", "from the start of the period")]
    [InlineData("‹CONVERT(char(8), Unknown, 112)› = '20260101'", "from the start of the period")] // the style says it is a date
    [InlineData("‹DATEADD(day, 7, Placed)› > GETDATE()", "with the opposite sign, and compare 'Placed' itself.")]
    [InlineData("‹DATEADD(day, 7, Placed)› > DATEADD(day, 1, @d)", "with the opposite sign")]
    [InlineData("‹DATEADD(month, 1, Placed)› > CURRENT_TIMESTAMP", "check the last days of a month")]
    [InlineData("‹DATEDIFF(day, Placed, GETDATE())› < 7", "DATEDIFF counts the boundaries")]
    [InlineData("‹DATEDIFF(day, '20260101', Placed)› < 7", "calculated once by DATEADD")]
    [InlineData("‹Quantity + 1› > 5", "Move the calculation")]
    [InlineData("5 < ‹(Quantity) - @n›", "Move the calculation")]
    [InlineData("‹2 * Quantity› = 5", "Divide by a decimal")]
    [InlineData("(‹Quantity + 1›) > 5", "Move the calculation")]
    [InlineData("‹Unknown - @x› > 5", "Move the calculation")] // only numbers and dates are subtracted
    [InlineData("‹CAST(Quantity AS varchar(10))› = '5'", "with a number")]
    [InlineData("‹CONVERT(varchar(36), RowId)› = @x", "converts the other side")]
    [InlineData("‹UPPER(Code)› = 'A'", "this database ignores case")]
    [InlineData("‹LOWER(Code)› LIKE 'a%'", "this database ignores case")]
    [InlineData("‹RTRIM(Code)› = 'A'", "ignores trailing spaces")]
    [InlineData("‹LEFT(Code, 3)› = 'ABC'", "LIKE 'abc%'")]
    [InlineData("‹LEFT(Code, 3)› IN ('ABC', N'DEF')", "LIKE 'abc%'")]
    [InlineData("‹SUBSTRING(Code, 1, 3)› = @x", "LIKE 'abc%'")]
    [InlineData("‹CHARINDEX('A', Code)› = 1", "LIKE 'abc%'")]
    [InlineData("‹ISNULL(Shipped, '19000101')› < GETDATE()", "add OR Shipped IS NULL")]
    [InlineData("‹ISNULL([Shipped], '19000101')› < GETDATE()", "add OR [Shipped] IS NULL")]
    [InlineData("‹COALESCE(Quantity, 0)› = 0", "it is never NULL")]
    [InlineData("‹YEAR(Placed)› = 2026 AND Quantity = 1 OR (Quantity = 2 AND ‹YEAR(Placed)› = 2025)", "from 1 January")]
    [InlineData("‹YEAR(Placed)› BETWEEN 2025 AND 2026 AND ‹YEAR(Shipped)› = 2026", "from 1 January")]
    [InlineData("‹YEAR(o.Placed)› = c.Since", "from 1 January")] // the other table's column can be looked up first
    public void ACalculation_IsReported_WithWhatToWriteInstead(string marked, string advice)
    {
        var found = AssertFound(Query(marked), PerformanceDiagnosticIds.CalculationOnColumn);
        Assert.All(found, d => Assert.Contains(advice, d.Message, StringComparison.Ordinal));
        Assert.All(found, d => Assert.StartsWith("This is calculated for every row", d.Message, StringComparison.Ordinal));
        Assert.All(found, d => Assert.Equal(DiagnosticSeverity.Information, d.Severity));
    }

    [Theory]
    [InlineData("Placed >= '20260101' AND Placed < '20270101'")]
    [InlineData("CAST(Placed AS date) = '20260101'")] // SQL Server searches these all the same
    [InlineData("CONVERT(date, Placed) = '20260101'")]
    [InlineData("CAST(Quantity AS bigint) = 5")]
    [InlineData("ISNULL(Quantity, 0) = 0")] // never NULL: SQL Server drops the ISNULL
    [InlineData("Quantity = 4 + 1")]
    [InlineData("Placed > DATEADD(day, -7, GETDATE())")]
    [InlineData("YEAR(GETDATE()) = 2026")]
    [InlineData("YEAR(@d) = 2026")]
    [InlineData("MONTH(Placed) = 2")] // nothing better to write for these
    [InlineData("ABS(Quantity) = 5")]
    [InlineData("Quantity % 2 = 0")]
    [InlineData("Quantity / 2 = 3")]
    [InlineData("Quantity & 4 = 4")]
    [InlineData("LEN(Code) > 3")]
    [InlineData("LTRIM(Code) = 'A'")]
    [InlineData("LEFT(Code, 3) = 'AB'")] // never true
    [InlineData("LEFT(Code, 3) > 'ABC'")]
    [InlineData("LEFT(Code, Quantity) = 'ABC'")]
    [InlineData("SUBSTRING(Code, 2, 3) = 'ABC'")]
    [InlineData("CHARINDEX('A', Code) > 0")]
    [InlineData("RTRIM(Code) > 'A'")]
    [InlineData("CONVERT(char(5), Placed, 108) = '10:00'")] // a time of day is no range
    [InlineData("FORMAT(Placed, 'HH:mm') = '10:00'")]
    [InlineData("CONVERT(varchar(20), Unknown, 1) = '5'")] // money or a date
    [InlineData("CONVERT(varchar(20), Unknown) = '5'")]
    [InlineData("Quantity + 0 = 5")] // written to keep an index out
    [InlineData("Code + 'x' = 'Ax'")]
    [InlineData("Code + 1 = 5")]
    [InlineData("Unknown + @x = 'Ax'")] // may be text
    [InlineData("Unknown + @s = 'Ax'")]
    [InlineData("Quantity + o.Id > 5")] // both from the same row
    [InlineData("YEAR(Placed) = YEAR(Shipped)")]
    [InlineData("YEAR(o.Placed) = o.Id")]
    [InlineData("YEAR(Placed) = Unknown")]
    [InlineData("DATEDIFF(day, Placed, Shipped) < 7")]
    [InlineData("DATEDIFF(day, o.Placed, o.Shipped) < 7")]
    [InlineData("DATEADD(day, Quantity, Placed) > GETDATE()")]
    [InlineData("ISNULL(Shipped, Placed) > GETDATE()")]
    [InlineData("YEAR(Placed) = (SELECT MAX(y) FROM dbo.Years)")]
    [InlineData("NOT YEAR(Placed) = 2026")]
    [InlineData("NOT 2026 = YEAR(Placed)")]
    [InlineData("YEAR(Placed) BETWEEN 2020 AND o.Id")]
    [InlineData("YEAR(Placed) <> 2026")]
    [InlineData("YEAR(Placed) NOT IN (2026)")]
    [InlineData("CASE WHEN YEAR(Placed) = 2026 THEN 1 ELSE 0 END = 1")]
    [InlineData("CASE WHEN Quantity = 1 AND YEAR(Placed) = 2026 AND Quantity = 2 THEN 1 ELSE 0 END = 1")]
    [InlineData("YEAR(Placed) = ANY (SELECT y FROM dbo.Years)")]
    [InlineData("LEFT(Notes, 3) = 'ABC'")] // varchar(max) has no index
    [InlineData("YEAR(Placed) =")] // still typing
    [InlineData("YEAR(")]
    [InlineData("YEAR() = 1")]
    [InlineData("ISNULL(Shipped, ) = 1")]
    [InlineData("CAST(Placed AS) = 1")]
    [InlineData("= 1")]
    public void WhatCanBeSearched_OrHasNoBetterForm_IsNotReported(string condition) => Assert.Empty(Analyse(Query(condition), Catalogue(Sql)));

    [Theory]
    [InlineData("SELECT 1 FROM #t WHERE YEAR(x) = 2026;")]
    [InlineData("SELECT 1 FROM @t AS t WHERE YEAR(t.x) = 2026;")]
    [InlineData("SELECT 1 FROM (SELECT x FROM dbo.a) AS t WHERE YEAR(t.x) = 2026;")]
    [InlineData("WITH t AS (SELECT x FROM dbo.a) SELECT 1 FROM t WHERE YEAR(x) = 2026;")]
    [InlineData("SELECT 1 FROM sys.objects WHERE YEAR(create_date) = 2026;")]
    [InlineData("SELECT 1 FROM master.sys.objects AS o WHERE o.name LIKE '%x';")]
    [InlineData("SELECT 1 FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME LIKE '%x';")]
    [InlineData("SELECT 1 FROM dbo.a CROSS JOIN #t WHERE YEAR(x) = 2026;")] // whose x?
    [InlineData("SELECT YEAR(x) FROM dbo.a GROUP BY YEAR(x) HAVING YEAR(x) = 2026;")]
    [InlineData("IF YEAR(@d) = 2026 SELECT 1;")]
    [InlineData("UPDATE dbo.a SET x = YEAR(x);")]
    [InlineData("MERGE dbo.a AS t USING dbo.b AS s ON t.id = s.id WHEN MATCHED AND YEAR(t.x) = 2026 THEN DELETE;")]
    [InlineData("SELECT 1 FROM dbo.a AS t WHERE YEAR(z.x) = 2026;")]
    public void OnlyConditionsOnTables_AreRead(string sql) => Assert.Empty(Analyse(sql, null));

    [Theory]
    [InlineData("SELECT 1 FROM dbo.a WHERE ‹YEAR(x)› = 2026;")]
    [InlineData("SELECT 1 FROM t WHERE ‹YEAR(x)› = 2026;")]
    [InlineData("SELECT 1 FROM dbo.a AS a JOIN dbo.b AS b ON ‹YEAR(a.x)› = b.y;")]
    [InlineData("UPDATE dbo.a SET x = 1 WHERE ‹YEAR(x)› = 2026;")]
    [InlineData("DELETE a FROM dbo.a AS a WHERE ‹YEAR(a.x)› = 2026;")]
    [InlineData("MERGE dbo.a AS t USING dbo.b AS s ON ‹YEAR(t.x)› = s.y WHEN MATCHED THEN DELETE;")]
    [InlineData("IF EXISTS (SELECT 1 FROM dbo.a WHERE ‹YEAR(x)› = 2026) SELECT 1;")]
    [InlineData("SELECT 1 FROM dbo.b AS b WHERE NOT EXISTS (SELECT 1 FROM dbo.a AS a WHERE ‹YEAR(a.x)› = b.y);")]
    [InlineData("CREATE PROCEDURE dbo.p @y int AS SELECT 1 FROM dbo.a WHERE ‹YEAR(x)› = @y;")]
    [InlineData("SELECT 1 FROM dbo.a AS a JOIN #t AS t ON t.id = a.id WHERE ‹YEAR(a.x)› = 2026;")]
    [InlineData("SELECT 1 FROM dbo.a WHERE ‹YEAR([x])› = 2026")]
    public void EveryCondition_IsRead_WithoutAConnection(string marked) => AssertFound(marked, PerformanceDiagnosticIds.CalculationOnColumn, catalogue: null);

    [Fact]
    public void WithoutAConnection_IsNullIsReportedConditionally_AndCaseIsNotTakenForGranted()
    {
        Assert.StartsWith("If 'x' can be NULL, this is calculated", Assert.Single(Analyse("SELECT 1 FROM dbo.a WHERE ISNULL(x, 0) = 1;", null)).Message, StringComparison.Ordinal);
        Assert.Contains("unless its collation is case-sensitive", Assert.Single(Analyse("SELECT 1 FROM dbo.a WHERE UPPER(x) = 'A';", null)).Message, StringComparison.Ordinal);
        Assert.Empty(Analyse(Query("UPPER(Code) = 'A'"), Catalogue("Latin1_General_100_CS_AS", isCaseSensitive: true)));
    }

    [Theory]
    [InlineData("Code LIKE ‹'%A'›")]
    [InlineData("Code LIKE ‹N'%A%'›")]
    [InlineData("Code LIKE ‹'_A'›")]
    [InlineData("Code LIKE ‹'[^A]%'›")]
    [InlineData("Code LIKE ‹'%'› + @x + '%'")]
    [InlineData("Unknown LIKE ‹'%A'› ESCAPE '\\'")]
    [InlineData("Quantity LIKE ‹'%5'›")]
    [InlineData("Code LIKE 'A%'")]
    [InlineData("Code LIKE '[AB]%'")]
    [InlineData("Code LIKE '%'")] // everything that is not NULL
    [InlineData("Code LIKE ''")]
    [InlineData("Code LIKE @x")]
    [InlineData("Code NOT LIKE '%A'")] // would read every row without the wildcard as well
    [InlineData("LTRIM(Code) LIKE '%A'")]
    [InlineData("UPPER(Code) LIKE '%A'")] // without UPPER it is no better
    [InlineData("'A' LIKE '%A'")]
    [InlineData("Code LIKE")]
    [InlineData("Code LIKE '")]
    public void APattern_IsReported_WhenItsBeginningIsOpen(string marked) => AssertFound(Query(marked), PerformanceDiagnosticIds.LeadingWildcard);

    [Theory]
    [InlineData("Code = ‹5›", "is varchar(20) and is compared with a number", "Write '5'.")]
    [InlineData("‹5› = Code", "with a number", "Write '5'.")]
    [InlineData("Code > ‹-5›", "with a number", "Convert the value to varchar(20).")]
    [InlineData("Code IN ('A', ‹5›, 6)", "with a number", "Write '5'.")]
    [InlineData("Code BETWEEN ‹1› AND 5", "with a number", "Write '1'.")]
    [InlineData("Code BETWEEN 'A' AND ‹5›", "with a number", "Write '5'.")]
    [InlineData("Code = ‹@n›", "with a number", "Declare @n as varchar(20).")]
    [InlineData("Code = ‹@d›", "with a date", "Declare @d as varchar(20).")]
    [InlineData("Code = ‹Quantity›", "with a number", "Convert 'Quantity' to varchar(20), or give both columns the same type.")]
    [InlineData("Code = ‹o.RowId›", "with a uniqueidentifier", "Convert 'RowId' to varchar(20)")]
    [InlineData("Title = ‹5›", "is nvarchar(50) and is compared with a number", "Write '5'.")]
    [InlineData("Code = ‹N'A'›", "with nvarchar text", "Write 'A'.")]
    [InlineData("Code LIKE ‹N'A%'›", "with nvarchar text", "Write 'A%'.")]
    [InlineData("Code = ‹N'Ω'›", "with nvarchar text", "Convert the text to varchar(20).")]
    [InlineData("Code = ‹@u›", "with nvarchar text", "Declare @u as varchar(20).")]
    [InlineData("Code = ‹Title›", "with nvarchar text", "Convert 'Title' to varchar(20)")]
    [InlineData("‹Quantity› LIKE '5%'", "'Quantity' is int, and LIKE converts it", "with a value or a range")]
    [InlineData("‹Placed› LIKE '2026%'", "'Placed' is datetime, and LIKE converts it", "with a value or a range")]
    public void AConvertedColumn_IsReported_WithTheTypeToUse(string marked, string reason, string remedy)
    {
        var found = Assert.Single(AssertFound(Query(marked), PerformanceDiagnosticIds.ConvertedColumn));
        Assert.Contains(reason, found.Message, StringComparison.Ordinal);
        Assert.Contains(remedy, found.Message, StringComparison.Ordinal);
        Assert.Equal(DiagnosticSeverity.Warning, found.Severity);
        Assert.Equal(!found.Message.Contains("nvarchar text", StringComparison.Ordinal) && !found.Message.Contains("LIKE", StringComparison.Ordinal), found.Message.Contains("can stop the query", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Code = 'A'")]
    [InlineData("Code = @s")]
    [InlineData("Code = @x")] // not declared here
    [InlineData("Code LIKE 5")] // LIKE makes text of the pattern
    [InlineData("Title = N'A'")]
    [InlineData("Title = 'A'")] // the value is converted, once
    [InlineData("Title = Code")]
    [InlineData("Quantity = '5'")]
    [InlineData("Placed = '20260101'")]
    [InlineData("RowId = '…'")]
    [InlineData("Unknown = 5")]
    [InlineData("Notes = 5")]
    [InlineData("Code <> 5")]
    public void AConvertedValue_IsNotReported(string condition)
    {
        // Title = Code converts Code, which is reported there and not for Title.
        var found = Analyse(Query(condition), Catalogue(Sql));
        Assert.Equal(condition == "Title = Code" ? 1 : 0, found.Length);
    }

    [Fact]
    public void NvarcharText_MattersOnlyUnderASqlCollation_AndOnlyForTheDatabasesOwnTables()
    {
        Assert.Single(Analyse(Query("Code = N'A'"), Catalogue(Sql)));
        Assert.Empty(Analyse(Query("Code = N'A'"), Catalogue(Windows)));
        Assert.Empty(Analyse(Query("Code = N'A'"), Catalogue(null)));
        Assert.Single(Analyse(Query("Code = 5"), Catalogue(Windows)));
        Assert.Empty(Analyse("CREATE TABLE dbo.New (Code varchar(20)); SELECT 1 FROM dbo.New WHERE Code = N'A';", Catalogue(Sql)));
    }

    [Fact]
    public void ACatalogue_IsUsed_OnlyWhenVerified_AndForItsOwnDatabase()
    {
        Assert.Empty(Analyse(Query("Code = 5"), Catalogue(Sql, isVerified: false)));
        Assert.Empty(Analyse("USE Other;\nGO\n" + Query("Code = 5"), Catalogue(Sql)));
        Assert.Single(Analyse("USE Other;\nGO\n" + Query("YEAR(Placed) = 2026"), Catalogue(Sql)));
    }

    [Fact]
    public void AVariable_HasTheTypeOfItsOwnBatch() =>
        Assert.Single(Analyse("DECLARE @v int; SELECT 1 FROM dbo.Orders WHERE Code = @V;\nGO\nDECLARE @v varchar(20); SELECT 1 FROM dbo.Orders WHERE Code = @v;", Catalogue(Sql)));

    private static string Query(string condition) =>
        $"DECLARE @n int = 1, @d AS date, @s varchar(20), @u nvarchar(20), @t dbo.SomeType; SELECT 1 FROM dbo.Orders AS o CROSS JOIN dbo.Customers AS c WHERE {condition}";

    private static ImmutableArray<Diagnostic> AssertFound(string marked, string id) => AssertFound(marked, id, Catalogue(Sql));

    private static ImmutableArray<Diagnostic> AssertFound(string marked, string id, CatalogueSnapshot? catalogue)
    {
        var sql = marked.Replace("‹", string.Empty, StringComparison.Ordinal).Replace("›", string.Empty, StringComparison.Ordinal);
        var found = Analyse(sql, catalogue);
        var actual = found.OrderByDescending(d => d.Span.Start).Aggregate(sql, (text, d) => text.Insert(d.Span.End, "›").Insert(d.Span.Start, "‹"));
        Assert.Equal(marked, actual);
        Assert.All(found, d => Assert.Equal(id, d.Id));
        return found;
    }

    private static ImmutableArray<Diagnostic> Analyse(string sql, CatalogueSnapshot? catalogue) =>
        new PerformanceDiagnosticService(catalogue is null ? null : new Source(catalogue))
            .GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, sql), TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();

    private static CatalogueSnapshot Catalogue(string? collation, bool isCaseSensitive = false, bool isVerified = true) => new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, isCaseSensitive, "dbo", ["dbo"],
        [
            new DbObject(1, "dbo", "Orders", DbObjectKind.Table)
            {
                Columns =
                [
                    new DbColumn("Id", "int", false, 1), new DbColumn("Placed", "datetime", false, 2), new DbColumn("Shipped", "datetime", true, 3),
                    new DbColumn("Quantity", "int", false, 4), new DbColumn("Code", "varchar(20)", false, 5), new DbColumn("Title", "nvarchar(50)", false, 6),
                    new DbColumn("RowId", "uniqueidentifier", false, 7), new DbColumn("Notes", "varchar(max)", true, 8),
                ],
            },
            new DbObject(2, "dbo", "Customers", DbObjectKind.Table) { Columns = [new DbColumn("Since", "int", false, 1)] },
        ],
        [], [], isVerified)
    { Collation = collation };

    private sealed class Source(CatalogueSnapshot catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
