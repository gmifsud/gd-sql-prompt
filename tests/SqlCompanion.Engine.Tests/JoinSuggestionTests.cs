using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>CMP-008 join suggestions, spec §14 scenario B ('|' marks the caret).</summary>
public sealed class JoinSuggestionTests : IDisposable
{
    private static readonly CatalogueSnapshot Catalogue = new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, isCaseSensitive: false, "dbo",
        ["dbo", "sales"],
        [
            Table(1, "dbo", "Customers", "Id", "Name"),
            Table(2, "dbo", "Orders", "Id", "CustomerId", "ShipToCustomerId"),
            Table(3, "dbo", "OrderLines", "Id", "OrderId", "ProductId"),
            Table(4, "sales", "Products", "Id"),
            Table(5, "dbo", "Employees", "Id", "ManagerId"),
            Table(6, "dbo", "Shipments", "OrderId", "LineNo"),
            Table(7, "dbo", "ShipmentLines", "OrderId", "LineNo", "Qty"),
            Table(8, "dbo", "Legacy", "CustomerRef"),
        ],
        [
            new DbForeignKey("FK_Orders_Customers", 2, 1, ["CustomerId"], ["Id"]),
            new DbForeignKey("FK_Orders_ShipTo", 2, 1, ["ShipToCustomerId"], ["Id"]),
            new DbForeignKey("FK_OrderLines_Orders", 3, 2, ["OrderId"], ["Id"]),
            new DbForeignKey("FK_OrderLines_Products", 3, 4, ["ProductId"], ["Id"]),
            new DbForeignKey("FK_Employees_Manager", 5, 5, ["ManagerId"], ["Id"]),
            new DbForeignKey("FK_ShipmentLines_Shipments", 7, 6, ["OrderId", "LineNo"], ["OrderId", "LineNo"]),
        ],
        []);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sqlc-rel-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ScenarioB_AfterTheJoinedTable_ProposesEachRelationshipAsAnAlternative()
    {
        var items = await JoinsAsync("SELECT\nFROM dbo.Orders AS o\nJOIN dbo.Customers AS c\n|");

        Assert.Equal(["ON c.Id = o.CustomerId", "ON c.Id = o.ShipToCustomerId"], items.Select(i => i.Label));
        Assert.Equal(["FK_Orders_Customers", "FK_Orders_ShipTo"], items.Select(i => i.Detail));
    }

    [Fact]
    public async Task AcceptanceScenarioB_TheSpecsExample()
    {
        var text = Corpus.Read("acceptance/B-join-generation.sql").TrimEnd() + "\n";
        var catalogue = new CatalogueSnapshot(
            new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo"],
            [Table(1, "dbo", "Customers", "CustomerId", "Name"), Table(2, "dbo", "Orders", "OrderId", "CustomerId")],
            [new DbForeignKey("FK_Orders_Customers", 2, 1, ["CustomerId"], ["CustomerId"])],
            []);

        var result = await new SchemaCompletionService(new Source(catalogue))
            .GetCompletionsAsync(new DocumentSnapshot("file:///b.sql", 1, text), text.Length, TestContext.Current.CancellationToken);

        Assert.Equal(["ON c.CustomerId = o.CustomerId"], result.Items.Where(i => i.Kind == CompletionItemKind.Join).Select(i => i.Label));
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Orders AS o JOIN dbo.Customers AS c ON |")]
    [InlineData("SELECT * FROM dbo.Orders AS o LEFT OUTER JOIN dbo.Customers AS c ON c|")] // a word being typed
    public async Task AfterOn_ProposesTheConditions(string marked) =>
        Assert.Equal(["c.Id = o.CustomerId", "c.Id = o.ShipToCustomerId"], (await JoinsAsync(marked)).Select(i => i.Label));

    [Theory]
    [InlineData("SELECT * FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = |")] // a condition already started
    [InlineData("SELECT * FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId WHERE |")]
    [InlineData("SELECT * FROM dbo.Orders AS o JOIN dbo.Products AS p |")] // dbo.Products does not exist
    [InlineData("SELECT * FROM dbo.Orders AS o JOIN sales.Products AS p |")] // no relationship
    [InlineData("SELECT * FROM dbo.Orders AS o WHERE |")]
    public async Task ElsewhereOrWithoutARelationship_NothingIsProposed(string marked) => Assert.Empty(await JoinsAsync(marked));

    [Fact]
    public async Task AfterJoin_ProposesRelatedTables_WithAliasAndCondition()
    {
        var items = await JoinsAsync("SELECT * FROM dbo.OrderLines AS ol JOIN |");

        Assert.Equal(
            [("Orders", "Orders AS o ON o.Id = ol.OrderId"), ("sales.Products", "sales.Products AS p ON p.Id = ol.ProductId")],
            items.Select(i => (i.Label, i.InsertText)));
        Assert.Equal("ON o.Id = ol.OrderId", items[0].Detail);
    }

    [Fact]
    public async Task GeneratedAliases_AvoidTheScopesNames()
    {
        var items = await JoinsAsync("SELECT * FROM dbo.Customers AS o JOIN |");

        Assert.Equal(["Orders AS o2 ON o2.CustomerId = o.Id", "Orders AS o2 ON o2.ShipToCustomerId = o.Id"], items.Select(i => i.InsertText));
    }

    [Fact]
    public async Task SelfReferences_MultiColumnKeys_AndUnaliasedTables()
    {
        Assert.Equal(
            ["ON m.ManagerId = e.Id", "ON m.Id = e.ManagerId"],
            (await JoinsAsync("SELECT * FROM dbo.Employees AS e JOIN dbo.Employees AS m |")).Select(i => i.Label));
        Assert.Equal(
            ["ON sl.OrderId = s.OrderId AND sl.[LineNo] = s.[LineNo]"], // LINENO is reserved: bracketed
            (await JoinsAsync("SELECT * FROM dbo.Shipments AS s JOIN dbo.ShipmentLines AS sl |")).Select(i => i.Label));
        Assert.Equal(
            ["ON Customers.Id = Orders.CustomerId", "ON Customers.Id = Orders.ShipToCustomerId"],
            (await JoinsAsync("SELECT * FROM dbo.Orders JOIN dbo.Customers |")).Select(i => i.Label));
    }

    [Fact]
    public async Task TheNearestEarlierTable_ComesFirst()
    {
        var items = await JoinsAsync("SELECT * FROM dbo.Customers AS c JOIN dbo.Orders AS o ON o.CustomerId = c.Id JOIN dbo.OrderLines AS ol |");

        Assert.Equal(["ON ol.OrderId = o.Id"], items.Select(i => i.Label)); // Customers has no key to OrderLines
    }

    [Fact]
    public async Task ConfiguredRelationships_JoinWhatTheDatabaseDoesNotDeclare_FilteredByDatabase()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "relationships.json");
        await File.WriteAllTextAsync(path, """
            // a legacy table without a foreign key
            { "relationships": [
                { "database": "Shop", "from": "Legacy", "fromColumns": ["CustomerRef"], "to": "dbo.[Customers]", "toColumns": ["Id"], "name": "legacy customer" },
                { "database": "Elsewhere", "from": "dbo.Legacy", "fromColumns": ["Id"], "to": "dbo.Orders", "toColumns": ["Id"] },
            ] }
            """, TestContext.Current.CancellationToken);

        var items = await JoinsAsync("SELECT * FROM dbo.Customers AS c JOIN dbo.Legacy AS l |", new RelationshipLibrary(path));

        Assert.Equal([("ON l.CustomerRef = c.Id", "legacy customer")], items.Select(i => (i.Label, i.Detail)));
    }

    [Theory]
    [InlineData("OrderLines", "ol")]
    [InlineData("Customers", "c")]
    [InlineData("order_line", "ol")]
    [InlineData("AuditSummary", "as2")] // AS is reserved
    [InlineData("Orders", "o3")] // o and o2 are taken
    public void Aliases_AreTheCapitals_AvoidingReservedWordsAndTakenNames(string name, string alias) =>
        Assert.Equal(alias, JoinSuggestions.Alias(name, new HashSet<string>(["o", "O2"], StringComparer.OrdinalIgnoreCase)));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static async Task<List<CompletionItem>> JoinsAsync(string marked, RelationshipLibrary? relationships = null)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var service = new SchemaCompletionService(new Source(Catalogue), relationships);
        var result = await service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, marked.Remove(position, 1)), position, TestContext.Current.CancellationToken);
        return [.. result.Items.Where(i => i.Kind == CompletionItemKind.Join)];
    }

    private static DbObject Table(int id, string schema, string name, params string[] columns) =>
        new(id, schema, name, DbObjectKind.Table) { Columns = [.. columns.Select((c, i) => new DbColumn(c, "int", false, i + 1))] };

    private sealed class Source(CatalogueSnapshot catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
