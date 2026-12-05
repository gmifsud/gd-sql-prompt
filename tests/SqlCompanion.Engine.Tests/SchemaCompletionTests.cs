using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>CMP-002 / CMP-003: object and column completion from a catalogue snapshot ('|' marks the caret).</summary>
public sealed class SchemaCompletionTests
{
    private static readonly string[] SchemaObjects = ["[Order]", "OrdersFor", "OrderTotals"];
    private static readonly string[] OrderColumns = ["CustomerId", "Id", "[Total Amount]"];

    private static readonly CatalogueSnapshot Catalogue = new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, isCaseSensitive: false, "dbo",
        ["dbo", "sales"],
        [
            new DbObject(1, "dbo", "Customer", DbObjectKind.Table)
            {
                Columns = [new DbColumn("Id", "int", false, 1, IsIdentity: true), new DbColumn("Name", "nvarchar(100)", false, 2)],
            },
            new DbObject(2, "sales", "Order", DbObjectKind.Table)
            {
                Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("CustomerId", "int", false, 2), new DbColumn("Total Amount", "money", true, 3)],
            },
            new DbObject(3, "sales", "OrderTotals", DbObjectKind.View) { Columns = [new DbColumn("CustomerId", "int", false, 1)] },
            new DbObject(4, "dbo", "GetCustomer", DbObjectKind.Procedure),
            new DbObject(5, "sales", "OrdersFor", DbObjectKind.TableValuedFunction) { Columns = [new DbColumn("Id", "int", false, 1)] },
        ],
        [],
        []);

    [Fact]
    public async Task FromClause_OffersSchemasAndRowSources_QualifiedOutsideTheDefaultSchema()
    {
        var labels = await LabelsAsync("SELECT * FROM |");

        Assert.Contains("dbo", labels);
        Assert.Contains("sales", labels);
        Assert.Contains("Customer", labels); // default schema: one-part
        Assert.Contains("sales.[Order]", labels); // reserved word bracketed, other schema qualified
        Assert.Contains("sales.OrderTotals", labels);
        Assert.Contains("sales.OrdersFor", labels);
        Assert.DoesNotContain("GetCustomer", labels); // procedures are not row sources
        Assert.Contains("WHERE", labels); // keywords still offered
    }

    [Fact]
    public async Task AfterSchemaDot_OffersOnlyThatSchemasObjects()
    {
        var labels = await LabelsAsync("SELECT * FROM sales.|");

        Assert.Equivalent(SchemaObjects, labels, strict: true);
    }

    [Fact]
    public async Task AfterAliasDot_OffersThatSourcesColumns()
    {
        var labels = await LabelsAsync("SELECT o.| FROM sales.[Order] AS o JOIN dbo.Customer c ON c.Id = o.CustomerId");

        Assert.Equivalent(OrderColumns, labels, strict: true);
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Customer AS c\nSELECT | FROM sales.[Order] AS o")]
    [InlineData("SELECT * FROM dbo.Customer AS c SELECT | FROM sales.[Order] AS o")]
    public async Task APreviousStatementWithoutSemicolon_IsNotAnOuterScope(string marked)
    {
        var labels = await LabelsAsync(marked);

        Assert.Contains("[Total Amount]", labels);
        Assert.DoesNotContain("Name", labels); // dbo.Customer's column, from the statement before
    }

    [Fact]
    public async Task AfterAliasDot_WithAPartialWord_StillOffersTheColumns()
    {
        var labels = await LabelsAsync("SELECT c.Na| FROM dbo.Customer AS c");

        Assert.Equal(["Id", "Name"], labels.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task UnaliasedTableName_QualifiesItsColumns()
    {
        Assert.Equal(["Id", "Name"], (await LabelsAsync("SELECT Customer.| FROM Customer")).Order(StringComparer.Ordinal));
        Assert.Equal(["Id", "Name"], (await LabelsAsync("SELECT * FROM dbo.Customer WHERE dbo.Customer.|")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SelectList_OffersColumnsOfEverySourceInScope_WithTypesInTheDetail()
    {
        var items = await ItemsAsync("SELECT | FROM dbo.Customer AS c JOIN sales.[Order] AS o ON o.CustomerId = c.Id");

        Assert.Contains(items, i => i.Label == "Name" && i.Kind == CompletionItemKind.Column && i.Detail == "c.Name nvarchar(100) NOT NULL");
        Assert.Contains(items, i => i.Label == "[Total Amount]" && i.Detail == "o.Total Amount money NULL");
        Assert.Contains(items, i => i.Label == "c" && i.Kind == CompletionItemKind.Table);
        Assert.Contains(items, i => i.Label == "SELECT" && i.Kind == CompletionItemKind.Keyword);
    }

    [Fact]
    public async Task WhereAndJoinConditions_OfferColumns()
    {
        Assert.Contains("CustomerId", await LabelsAsync("SELECT 1 FROM sales.[Order] AS o WHERE |"));
        Assert.Contains("Name", await LabelsAsync("SELECT 1 FROM sales.[Order] AS o JOIN dbo.Customer AS c ON |"));
    }

    [Fact]
    public async Task AfterExec_OffersProcedures()
    {
        var labels = await LabelsAsync("EXEC |");

        Assert.Contains("GetCustomer", labels);
        Assert.DoesNotContain("Customer", labels);
    }

    [Fact]
    public async Task SelectListBeforeItsFrom_OffersTables_ThenTheirColumnsAfterADot()
    {
        var items = await ItemsAsync("SELECT |");
        Assert.Contains(items, i => i.Label == "Customer" && i.Kind == CompletionItemKind.Table);
        Assert.Contains(items, i => i.Label == "sales.OrderTotals" && i.Kind == CompletionItemKind.View);
        Assert.DoesNotContain(items, i => i.Label == "sales.OrdersFor"); // a table-valued function needs a FROM
        Assert.DoesNotContain(items, i => i.Label == "GetCustomer");

        Assert.Equal(["Id", "Name"], (await LabelsAsync("SELECT Customer.|")).Order(StringComparer.Ordinal));
        Assert.Contains("[Total Amount]", await LabelsAsync("SELECT Id, sales.[Order].|"));
    }

    [Fact]
    public async Task SelectListWithAFrom_OffersItsColumns_NotEveryTable()
    {
        var labels = await LabelsAsync("SELECT | FROM sales.[Order]");

        Assert.Contains("CustomerId", labels);
        Assert.DoesNotContain("Customer", labels);
        Assert.DoesNotContain(await LabelsAsync("SELECT * FROM dbo.Customer WHERE Id IN (SELECT | FROM sales.[Order])"), l => l == "sales.OrderTotals");
    }

    [Fact]
    public async Task WithoutACatalogue_ItIsKeywordCompletion()
    {
        var service = new SchemaCompletionService(new Source(null));
        var result = await service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, "SELECT * FROM "), 14, TestContext.Current.CancellationToken);

        Assert.All(result.Items, i => Assert.True(i.Kind is CompletionItemKind.Keyword or CompletionItemKind.Variable));
    }

    [Fact]
    public async Task InsideAStringOrComment_NothingIsOffered()
    {
        Assert.Empty(await LabelsAsync("SELECT 'dbo.|' FROM dbo.Customer"));
        Assert.Empty(await LabelsAsync("SELECT 1 -- FROM |"));
    }

    [Fact]
    public async Task ObjectsOnlySnapshot_IsMarkedIncomplete_SoTheHostAsksAgain()
    {
        var partial = new CatalogueSnapshot(Catalogue.Connection, "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.ObjectsOnly, false, "dbo", Catalogue.Schemas, Catalogue.Objects, [], []);
        var service = new SchemaCompletionService(new Source(partial));

        var result = await service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, "SELECT * FROM "), 14, TestContext.Current.CancellationToken);

        Assert.True(result.IsIncomplete);
    }

    [Fact]
    public async Task StoredSnapshot_StillCompletes_ButIsMarkedStale()
    {
        var stored = new CatalogueSnapshot(Catalogue.Connection, "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", Catalogue.Schemas, Catalogue.Objects, [], [], isVerified: false);
        var service = new SchemaCompletionService(new Source(stored));

        var result = await service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, "SELECT * FROM "), 14, TestContext.Current.CancellationToken);

        Assert.Contains(result.Items, i => i.Label == "Customer");
        Assert.True(result.IsStale);
        Assert.False((await new SchemaCompletionService(new Source(Catalogue)).GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, "SELECT * FROM "), 14, TestContext.Current.CancellationToken)).IsStale);
    }

    [Theory]
    [InlineData("name:customer", 1)]
    [InlineData("name:sales.order", 2)]
    [InlineData("name:shop.sales.order", 2)]
    [InlineData("name:shop..customer", 1)]
    [InlineData("name:otherdb.dbo.customer", null)]
    [InlineData("derived", null)]
    public void Lookup_ResolvesResolverDescriptors(string descriptor, int? objectId) =>
        Assert.Equal(objectId, SchemaCompletionService.Lookup(Catalogue, descriptor)?.ObjectId);

    [Theory]
    [InlineData("Customer", "Customer")]
    [InlineData("Order", "[Order]")]
    [InlineData("Total Amount", "[Total Amount]")]
    [InlineData("1st", "[1st]")]
    [InlineData("we]ird", "[we]]ird]")]
    public void Quote_BracketsOnlyWhenNeeded(string name, string expected) => Assert.Equal(expected, SchemaCompletionService.Quote(name));

    private static async Task<List<string>> LabelsAsync(string marked) => [.. (await ItemsAsync(marked)).Select(i => i.Label)];

    private static async Task<IReadOnlyList<CompletionItem>> ItemsAsync(string marked)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var text = marked.Remove(position, 1);
        var service = new SchemaCompletionService(new Source(Catalogue));
        var result = await service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, text), position, TestContext.Current.CancellationToken);
        return result.Items;
    }

    private sealed class Source(CatalogueSnapshot? catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
