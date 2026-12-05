using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>Database names and three-part names ('|' marks the caret); the document is connected to master.</summary>
public sealed class CrossDatabaseCompletionTests
{
    private static readonly CatalogueSnapshot Master = new(
        new ConnectionKey("srv", "master"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo", "sys"],
        [new DbObject(1, "dbo", "spt_values", DbObjectKind.Table) { Columns = [new DbColumn("name", "nvarchar(35)", true, 1)] }],
        [],
        [])
    {
        Databases = ["master", "Shop", "Sales Archive"],
    };

    private static readonly CatalogueSnapshot Shop = new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo", "sales"],
        [
            new DbObject(1, "dbo", "Orders", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("Total", "money", true, 2)] },
            new DbObject(2, "dbo", "OrderView", DbObjectKind.View) { Columns = [new DbColumn("Id", "int", false, 1)] },
            new DbObject(3, "dbo", "Archive", DbObjectKind.Procedure),
            new DbObject(4, "sales", "Region", DbObjectKind.Table),
        ],
        [],
        []);

    [Fact]
    public async Task AfterFrom_TheServersDatabasesAreOffered_WithTheConnectedDatabasesObjects()
    {
        var items = await CompleteAsync("SELECT * FROM |");

        Assert.Equal(["master", "Shop", "[Sales Archive]"], items.Where(i => i.Kind == CompletionItemKind.Database).Select(i => i.Label));
        Assert.Contains(items, i => i.Label == "spt_values");
    }

    [Theory]
    [InlineData("USE |")]
    [InlineData("USE Sh|")]
    [InlineData("EXEC |")]
    [InlineData("SELECT * FROM dbo.spt_values AS v JOIN |")]
    public async Task DatabasesAreOffered_WhereADatabaseCanBeNamed(string marked) =>
        Assert.Contains(await CompleteAsync(marked), i => i.Kind == CompletionItemKind.Database && i.Label == "Shop");

    [Theory]
    [InlineData("SELECT |")]
    [InlineData("SELECT * FROM dbo.spt_values WHERE |")]
    public async Task DatabasesAreNotOffered_WhereOnlyColumnsBelong(string marked) =>
        Assert.DoesNotContain(await CompleteAsync(marked), i => i.Kind == CompletionItemKind.Database);

    [Fact]
    public async Task DatabaseDot_OffersItsSchemas_ThenSchemaDot_ItsObjects()
    {
        Assert.Equal(["dbo", "sales"], (await CompleteAsync("SELECT * FROM Shop.|")).Select(i => i.Label));
        Assert.Equal(["Orders", "OrderView"], (await CompleteAsync("SELECT * FROM shop.dbo.|")).Select(i => i.Label)); // row sources only
        Assert.Contains("Archive", (await CompleteAsync("EXEC Shop.dbo.|")).Select(i => i.Label));
    }

    [Fact]
    public async Task AThreePartSource_GivesItsColumnsThroughTheAlias()
    {
        var items = await CompleteAsync("SELECT o.| FROM Shop.dbo.Orders AS o");

        Assert.Equal(["Id", "Total"], items.Select(i => i.Label));
    }

    [Fact]
    public async Task AnAliasNamedLikeADatabase_WinsOverTheDatabase()
    {
        var items = await CompleteAsync("SELECT Shop.| FROM dbo.spt_values AS Shop");

        Assert.Equal(["name"], items.Select(i => i.Label));
    }

    [Fact]
    public async Task ADatabaseStillLoading_GivesNothingYet_MarkedIncomplete()
    {
        var position = "SELECT * FROM Shop.".Length;
        var result = await new SchemaCompletionService(new Source(loaded: false))
            .GetCompletionsAsync(new DocumentSnapshot("file:///m.sql", 1, "SELECT * FROM Shop."), position, TestContext.Current.CancellationToken);

        Assert.Empty(result.Items);
        Assert.True(result.IsIncomplete);
    }

    [Fact]
    public async Task AnUnlistedName_IsNotTreatedAsADatabase()
    {
        var source = new Source(loaded: true);
        await new SchemaCompletionService(source)
            .GetCompletionsAsync(new DocumentSnapshot("file:///m.sql", 1, "SELECT * FROM Nope."), "SELECT * FROM Nope.".Length, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("Nope", source.Asked);
    }

    private static async Task<IReadOnlyList<CompletionItem>> CompleteAsync(string marked)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var result = await new SchemaCompletionService(new Source(loaded: true))
            .GetCompletionsAsync(new DocumentSnapshot("file:///m.sql", 1, marked.Remove(position, 1)), position, TestContext.Current.CancellationToken);
        return [.. result.Items.Where(i => i.Kind != CompletionItemKind.Keyword)];
    }

    /// <summary>As DocumentConnections: only listed databases are looked up, case-insensitively.</summary>
    private sealed class Source(bool loaded) : ICatalogueSource
    {
        public List<string> Asked { get; } = [];

        public CatalogueSnapshot? GetCatalogue(string documentUri) => Master;

        public CatalogueSnapshot? GetCatalogue(string documentUri, string database)
        {
            Asked.Add(database);
            return Master.Databases.Contains(database, StringComparer.OrdinalIgnoreCase) && loaded && database.Equals("Shop", StringComparison.OrdinalIgnoreCase) ? Shop : null;
        }
    }
}
