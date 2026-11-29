using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>Scope-graph binder, observed through completion ('|' marks the caret).</summary>
public sealed class BinderTests
{
    private static readonly CatalogueSnapshot Catalogue = new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, isCaseSensitive: false, "dbo",
        ["dbo", "sales"],
        [
            new DbObject(1, "dbo", "Customer", DbObjectKind.Table)
            {
                Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("Name", "nvarchar(100)", false, 2)],
            },
            new DbObject(2, "sales", "Order", DbObjectKind.Table)
            {
                Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("CustomerId", "int", false, 2)],
            },
            new DbObject(5, "sales", "OrdersFor", DbObjectKind.TableValuedFunction) { Columns = [new DbColumn("OrderId", "int", false, 1)] },
        ],
        [],
        []);

    [Theory]
    [InlineData("WITH c (k, v) AS (SELECT Id, Name FROM dbo.Customer) SELECT c.| FROM c", "k,v")]
    [InlineData("WITH c AS (SELECT Id AS Code, Name Label, Total = 2 * Id, 'x' AS [Odd Name] FROM dbo.Customer) SELECT c.| FROM c", "Code,Label,Total,Odd Name")]
    [InlineData("WITH c AS (SELECT x.*, 1 AS One FROM dbo.Customer AS x) SELECT c.| FROM c", "Id,Name,One")]
    [InlineData("WITH a AS (SELECT Id FROM dbo.Customer), b AS (SELECT a.Id, 2 AS Two FROM a) SELECT b.| FROM b", "Id,Two")]
    [InlineData("WITH r AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT r.| FROM r", "n")]
    public void CommonTableExpressions_ExposeTheirSelectListOrDeclaredColumns(string marked, string expected) =>
        Assert.Equal(expected.Split(','), Columns(marked));

    [Theory]
    [InlineData("SELECT d.| FROM (SELECT 1 AS One, Name FROM dbo.Customer) AS d", "One,Name")]
    [InlineData("SELECT d.| FROM (SELECT 1 AS One, Name FROM dbo.Customer) AS d (A, B)", "A,B")]
    [InlineData("SELECT d.| FROM (SELECT * FROM dbo.Customer) d", "Id,Name")]
    [InlineData("SELECT u.| FROM (SELECT Id FROM dbo.Customer UNION SELECT CustomerId FROM sales.[Order]) AS u", "Id")]
    [InlineData("SELECT v.| FROM (VALUES (1, 'a'), (2, 'b')) AS v (Num, Letter)", "Num,Letter")]
    [InlineData("SELECT v.| FROM dbo.Customer AS c CROSS APPLY (VALUES (c.Id)) v (Code)", "Code")]
    public void DerivedTables_ExposeTheirSelectList(string marked, string expected) =>
        Assert.Equal(expected.Split(','), Columns(marked));

    [Fact]
    public void ColumnTypes_FlowThroughDerivedTables()
    {
        var item = Items("SELECT d.| FROM (SELECT c.Name FROM dbo.Customer AS c) AS d").Single();

        Assert.Equal("d.Name nvarchar(100) NOT NULL", item.Detail);
    }

    [Fact]
    public void TableVariables_ExposeTheirDeclaredColumns()
    {
        var items = Items("DECLARE @t TABLE (Id int NOT NULL PRIMARY KEY, Name nvarchar(50) NULL);\nSELECT t.| FROM @t AS t");

        Assert.Equal(["t.Id int NOT NULL", "t.Name nvarchar(50) NULL"], items.Select(i => i.Detail));
    }

    [Fact]
    public void TempTables_FromCreateTable_SkipConstraints_AndBracketOddNames()
    {
        var items = Items("CREATE TABLE #tmp (Id int, [Total Amount] decimal(10, 2), CONSTRAINT pk PRIMARY KEY (Id));\nSELECT x.| FROM #tmp AS x");

        Assert.Equal(["Id", "[Total Amount]"], items.Select(i => i.Label));
        Assert.Equal("x.Total Amount decimal(10,2)", items[1].Detail);
    }

    [Fact]
    public void TempTables_FromSelectInto_ExposeTheSelectList()
    {
        Assert.Equal(["Id", "Name"], Columns("SELECT Id, Name INTO #copy FROM dbo.Customer;\nSELECT c.| FROM #copy AS c"));
        Assert.Contains("#copy", Labels("SELECT Id INTO #copy FROM dbo.Customer;\nSELECT * FROM |"));
    }

    [Fact]
    public void CorrelatedSubqueries_SeeTheOuterQuery()
    {
        Assert.Equal(["Id", "Name"], Columns("SELECT * FROM dbo.Customer AS c WHERE EXISTS (SELECT 1 FROM sales.[Order] AS o WHERE o.CustomerId = c.|)"));

        var unqualified = Labels("SELECT * FROM dbo.Customer AS c WHERE EXISTS (SELECT 1 FROM sales.[Order] AS o WHERE |)");
        Assert.Contains("CustomerId", unqualified); // inner
        Assert.Contains("Name", unqualified); // outer
    }

    [Fact]
    public void DerivedTables_DoNotSeeTheirOuterQuery()
    {
        Assert.Empty(Columns("SELECT * FROM dbo.Customer AS c JOIN (SELECT c.| FROM sales.[Order]) AS d ON 1 = 1"));
    }

    [Fact]
    public void InsideACte_OnlyItAndEarlierCtesAreVisible()
    {
        var labels = Labels("WITH a AS (SELECT 1 AS x), b AS (SELECT * FROM |), c AS (SELECT 2 AS y) SELECT * FROM c");

        Assert.Contains("a", labels);
        Assert.Contains("b", labels); // recursion
        Assert.DoesNotContain("c", labels);
    }

    [Fact]
    public void ApplyFunctions_ExposeTheirCatalogueColumns()
    {
        Assert.Equal(["OrderId"], Columns("SELECT f.| FROM dbo.Customer AS c CROSS APPLY sales.OrdersFor(c.Id) AS f"));
    }

    [Fact]
    public void WithoutAConnection_DocumentDeclaredColumnsStillComplete()
    {
        Assert.Equal(["k", "v"], Columns("WITH c (k, v) AS (SELECT 1, 2) SELECT c.| FROM c", catalogue: null));
        Assert.Equal(["Id"], Columns("DECLARE @t TABLE (Id int);\nSELECT t.| FROM @t t", catalogue: null));
    }

    [Fact]
    public void UnknownSources_GiveNoColumns_NotAnError()
    {
        Assert.Empty(Columns("SELECT x.| FROM dbo.Missing AS x"));
        Assert.Empty(Columns("SELECT x.| FROM #never AS x"));
    }

    private static List<string> Columns(string marked) => Columns(marked, Catalogue);

    private static List<string> Columns(string marked, CatalogueSnapshot? catalogue) =>
        [.. Items(marked, catalogue).Where(i => i.Kind == CompletionItemKind.Column).Select(i => ScopeBinder.Display(i.Label))];

    private static List<string> Labels(string marked) => [.. Items(marked).Select(i => i.Label)];

    private static List<CompletionItem> Items(string marked, CatalogueSnapshot? catalogue = null)
    {
        catalogue ??= marked.Contains("dbo.", StringComparison.Ordinal) || marked.Contains("sales.", StringComparison.Ordinal) ? Catalogue : null;
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var service = new SchemaCompletionService(new Source(catalogue));
        var result = service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, marked.Remove(position, 1)), position, TestContext.Current.CancellationToken)
            .AsTask().GetAwaiter().GetResult();
        return [.. result.Items];
    }

    private sealed class Source(CatalogueSnapshot? catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
