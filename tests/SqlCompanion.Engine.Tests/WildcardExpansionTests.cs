using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>CMP-010 wildcard expansion ('|' marks the caret; '[' and ']' mark a selection when present).</summary>
public sealed class WildcardExpansionTests
{
    private static readonly CatalogueSnapshot Catalogue = Build(isVerified: true);

    [Theory]
    [InlineData("SELECT *| FROM dbo.Orders", "SELECT Id,\n       CustomerId,\n       [Order Date] FROM dbo.Orders")]
    [InlineData("SELECT o.*| FROM dbo.Orders AS o", "SELECT o.Id,\n       o.CustomerId,\n       o.[Order Date] FROM dbo.Orders AS o")]
    [InlineData("SELECT dbo.Orders.|* FROM dbo.Orders", "SELECT dbo.Orders.Id,\n       dbo.Orders.CustomerId,\n       dbo.Orders.[Order Date] FROM dbo.Orders")]
    [InlineData("SELECT c.Name, o.*|\nFROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId",
        "SELECT c.Name, o.Id,\n               o.CustomerId,\n               o.[Order Date]\nFROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId")]
    public async Task TheWildcardAtTheCaret_BecomesItsColumns_AlignedUnderIt(string marked, string expected)
    {
        var (text, result) = await ExpandAsync(marked);

        Assert.Equal(expected, Apply(text, result));
        Assert.Equal((1, 3), (result.Wildcards, result.Columns));
    }

    [Fact]
    public async Task AStarOverSeveralSources_QualifiesEachColumn_InSourceOrder()
    {
        var (text, result) = await ExpandAsync("SELECT *| FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId");

        Assert.Equal(
            "SELECT o.Id,\n       o.CustomerId,\n       o.[Order Date],\n       c.Id,\n       c.Name FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId",
            Apply(text, result));
    }

    [Fact]
    public async Task Qualifiers_AreTheNamesAsWritten_NotLowerCased()
    {
        var (text, result) = await ExpandAsync(
            "WITH Recent AS (SELECT Id FROM dbo.Orders) SELECT *| FROM dbo.Customers JOIN Recent ON Recent.Id = Customers.Id JOIN dbo.Orders AS [O 1] ON [O 1].Id = Recent.Id");

        var indent = "\n" + new string(' ', "WITH Recent AS (SELECT Id FROM dbo.Orders) SELECT ".Length);
        Assert.StartsWith(
            "WITH Recent AS (SELECT Id FROM dbo.Orders) SELECT Customers.Id," + indent + "Customers.Name," + indent + "Recent.Id," + indent + "[O 1].Id,",
            Apply(text, result),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScriptSources_DerivedTablesCtesTempTablesAndTableVariables()
    {
        var (text, result) = await ExpandAsync(
            "CREATE TABLE #t (A int, B int);\r\nDECLARE @v TABLE (X int);\r\n" +
            "WITH c AS (SELECT Id, Name FROM dbo.Customers)\r\n" +
            "SELECT * FROM c, (SELECT 1 AS One) AS d, #t, @v;", selectAll: true);

        Assert.EndsWith("SELECT c.Id,\r\n       c.Name,\r\n       d.One,\r\n       #t.A,\r\n       #t.B,\r\n       [@v].X FROM c, (SELECT 1 AS One) AS d, #t, @v;", Apply(text, result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASelection_ExpandsEveryWildcardInIt_AndSkipsExists()
    {
        var (text, result) = await ExpandAsync(
            "[SELECT * FROM dbo.Customers;\nSELECT o.* FROM dbo.Orders AS o WHERE EXISTS (SELECT * FROM dbo.Customers);\nSELECT COUNT(*) FROM dbo.Orders;]");

        Assert.Equal(
            "SELECT Id,\n       Name FROM dbo.Customers;\nSELECT o.Id,\n       o.CustomerId,\n       o.[Order Date] FROM dbo.Orders AS o WHERE EXISTS (SELECT * FROM dbo.Customers);\nSELECT COUNT(*) FROM dbo.Orders;",
            Apply(text, result));
        Assert.Equal((2, 5), (result.Wildcards, result.Columns));
    }

    [Theory]
    [InlineData("SELECT *| FROM dbo.Unknown", WildcardExpansionService.UnknownColumns)]
    [InlineData("SELECT *| FROM #elsewhere", WildcardExpansionService.UnknownColumns)]
    [InlineData("SELECT *| FROM dbo.Orders, dbo.Unknown", WildcardExpansionService.UnknownColumns)] // all or nothing
    [InlineData("SELECT x.*| FROM dbo.Orders AS o", WildcardExpansionService.UnboundSource)]
    [InlineData("SELECT *| FROM STRING_SPLIT('a,b', ',')", WildcardExpansionService.UnboundSource)]
    [InlineData("SELECT *|", WildcardExpansionService.NoSource)]
    [InlineData("CREATE VIEW dbo.Orders AS SELECT 1 AS A;\nGO\nSELECT *| FROM dbo.Orders", WildcardExpansionService.UnknownColumns)] // redefined here
    public async Task WhenColumnsAreNotKnownExactly_NothingChanges_AndTheReasonIsGiven(string marked, string problem)
    {
        var (_, result) = await ExpandAsync(marked);

        Assert.Empty(result.Edits);
        Assert.Equal(1, result.Wildcards);
        Assert.Equal(problem, result.Problem);
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Orders WHERE Id = |1")]
    [InlineData("SELECT COUNT(*|) FROM dbo.Orders")]
    [InlineData("SELECT 2 *| 3")]
    public async Task AwayFromASelectItemWildcard_NothingIsFound(string marked)
    {
        var (_, result) = await ExpandAsync(marked);

        Assert.Equal(0, result.Wildcards);
        Assert.Null(result.Problem);
    }

    [Fact]
    public async Task AnUnverifiedCatalogue_IsNotUsed_AndSaysSo()
    {
        var (_, result) = await ExpandAsync("SELECT *| FROM dbo.Orders", Build(isVerified: false));

        Assert.Empty(result.Edits);
        Assert.Equal(WildcardExpansionService.Unverified, result.Problem);
    }

    private static async Task<(string Text, WildcardExpansion Result)> ExpandAsync(string marked, CatalogueSnapshot? catalogue = null, bool selectAll = false)
    {
        int start, end;
        string text;
        if (marked.Contains('|', StringComparison.Ordinal))
        {
            start = end = marked.IndexOf('|', StringComparison.Ordinal);
            text = marked.Remove(start, 1);
        }
        else if (marked.StartsWith('['))
        {
            text = marked[1..^1];
            (start, end) = (0, text.Length);
        }
        else
        {
            text = marked;
            (start, end) = (0, selectAll ? text.Length : 0);
        }

        var result = await new WildcardExpansionService(new Source(catalogue ?? Catalogue))
            .ExpandAsync(new DocumentSnapshot("file:///w.sql", 1, text), TextSpan.FromBounds(start, end), TestContext.Current.CancellationToken);
        return (text, result);
    }

    private static string Apply(string text, WildcardExpansion result)
    {
        foreach (var edit in result.Edits.OrderByDescending(e => e.Span.Start))
        {
            text = text.Remove(edit.Span.Start, edit.Span.Length).Insert(edit.Span.Start, edit.NewText);
        }

        return text;
    }

    private static CatalogueSnapshot Build(bool isVerified) => new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo"],
        [Table(1, "Orders", "Id", "CustomerId", "Order Date"), Table(2, "Customers", "Id", "Name")],
        [],
        [],
        isVerified);

    private static DbObject Table(int id, string name, params string[] columns) =>
        new(id, "dbo", name, DbObjectKind.Table) { Columns = [.. columns.Select((c, i) => new DbColumn(c, "int", false, i + 1))] };

    private sealed class Source(CatalogueSnapshot catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
