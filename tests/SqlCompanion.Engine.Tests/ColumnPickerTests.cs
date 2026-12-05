using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>CMP-009: the column picker's columns, order and insert texts ('|' marks the caret).</summary>
public sealed class ColumnPickerTests
{
    private static readonly CatalogueSnapshot Catalogue = new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo"],
        [
            new DbObject(1, "dbo", "Customers", DbObjectKind.Table)
            {
                Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("Name", "nvarchar(100)", true, 2)],
            },
            new DbObject(2, "dbo", "Orders", DbObjectKind.Table)
            {
                Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("CustomerId", "int", false, 2), new DbColumn("Order Date", "date", true, 3)],
            },
        ],
        [],
        []);

    [Fact]
    public async Task OneSource_ColumnsInTheirOwnOrder_Unqualified()
    {
        var pick = await PickAsync("SELECT | FROM dbo.Customers");

        Assert.Null(pick.Problem);
        Assert.Equal(["Id", "Name"], pick.Columns.Select(c => c.InsertText));
        Assert.Equal(("Customers", "nvarchar(100)", (bool?)true), (pick.Columns[1].Source, pick.Columns[1].DataType, pick.Columns[1].IsNullable));
    }

    [Fact]
    public async Task SeveralSources_InWrittenOrder_QualifiedAndBracketed()
    {
        var pick = await PickAsync("SELECT | FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId");

        Assert.Equal(["o.Id", "o.CustomerId", "o.[Order Date]", "c.Id", "c.Name"], pick.Columns.Select(c => c.InsertText));
    }

    [Fact]
    public async Task SourceNames_AreShownAndInsertedAsWritten()
    {
        var pick = await PickAsync("SELECT | FROM dbo.Customers JOIN dbo.Orders AS [O 1] ON [O 1].CustomerId = Customers.Id");

        Assert.Equal(["Customers.Id", "Customers.Name", "[O 1].Id"], pick.Columns.Take(3).Select(c => c.InsertText));
        Assert.Equal(["Customers", "O 1"], pick.Columns.Select(c => c.Source).Distinct());
    }

    [Fact]
    public async Task OuterQueryBlocks_ComeLast()
    {
        var pick = await PickAsync("SELECT * FROM dbo.Customers AS c WHERE EXISTS (SELECT 1 FROM dbo.Orders AS o WHERE |)");

        Assert.Equal(["o", "o", "o", "c", "c"], pick.Columns.Select(c => c.Source));
    }

    [Fact]
    public async Task AfterAliasDot_ThatSourceOnly_ReplacingTheQualifier()
    {
        const string text = "SELECT c.Na FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId";
        var pick = await PickAsync(text.Insert("SELECT c.Na".Length, "|"));

        Assert.Equal(["c.Id", "c.Name"], pick.Columns.Select(c => c.InsertText));
        Assert.Equal("c.Na", text.Substring(pick.Replace.Start, pick.Replace.Length));
    }

    [Fact]
    public async Task ThePartialWord_IsReplaced()
    {
        const string text = "SELECT Na FROM dbo.Customers";
        var pick = await PickAsync(text.Insert("SELECT Na".Length, "|"));

        Assert.Equal("Na", text.Substring(pick.Replace.Start, pick.Replace.Length));
    }

    [Fact]
    public async Task InsertColumnList_TheTargetsColumns_Unqualified()
    {
        var pick = await PickAsync("INSERT INTO dbo.Orders (|) SELECT c.Id, c.Id, NULL FROM dbo.Customers AS c");

        Assert.Equal(["Id", "CustomerId", "[Order Date]"], pick.Columns.Select(c => c.InsertText));
    }

    [Theory]
    [InlineData("WHERE", "SELECT * FROM dbo.Customers WHERE |")]
    [InlineData("GROUP BY", "SELECT Name FROM dbo.Customers GROUP BY |")]
    [InlineData("ORDER BY", "SELECT Name FROM dbo.Customers ORDER BY |")]
    [InlineData("ON", "SELECT * FROM dbo.Orders AS o JOIN dbo.Customers AS c ON |")]
    public async Task OtherColumnClauses_OfferColumns(string clause, string marked)
    {
        Assert.NotNull(clause);
        Assert.NotEmpty((await PickAsync(marked)).Columns);
    }

    [Theory]
    [InlineData("SELECT * FROM |", ColumnPickerService.NotHere)]
    [InlineData("|", ColumnPickerService.NotHere)]
    [InlineData("SELECT |", ColumnPickerService.NoSources)]
    [InlineData("SELECT | FROM dbo.Unknown", ColumnPickerService.UnknownColumns)]
    public async Task WithoutColumns_TheProblemSaysWhy(string marked, string problem)
    {
        var pick = await PickAsync(marked);

        Assert.Empty(pick.Columns);
        Assert.Equal(problem, pick.Problem);
    }

    [Fact]
    public async Task WithoutAConnection_DeclaredSourcesStillGiveTheirColumns()
    {
        var pick = await PickAsync("WITH x AS (SELECT 1 AS A, 2 AS B) SELECT | FROM x", catalogue: null, useDefault: false);

        Assert.Equal(["A", "B"], pick.Columns.Select(c => c.InsertText));
    }

    private static async Task<ColumnPick> PickAsync(string marked, CatalogueSnapshot? catalogue = null, bool useDefault = true)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var source = new Source(useDefault && catalogue is null ? Catalogue : catalogue);
        return await new ColumnPickerService(source)
            .GetColumnsAsync(new DocumentSnapshot("file:///p.sql", 1, marked.Remove(position, 1)), position, TestContext.Current.CancellationToken);
    }

    private sealed class Source(CatalogueSnapshot? catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
