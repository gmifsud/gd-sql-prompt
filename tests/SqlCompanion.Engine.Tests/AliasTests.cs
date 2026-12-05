using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>CMP-007: automatic aliases ('|' marks the caret).</summary>
public sealed class AliasTests : IDisposable
{
    private static readonly CatalogueSnapshot Catalogue = new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo", "sales"],
        [
            new DbObject(1, "dbo", "Customers", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1)] },
            new DbObject(2, "dbo", "OrderLines", DbObjectKind.Table) { Columns = [new DbColumn("OrderId", "int", false, 1)] },
            new DbObject(3, "sales", "Order Summary", DbObjectKind.View),
            new DbObject(4, "dbo", "GetRecent", DbObjectKind.TableValuedFunction),
            new DbObject(5, "dbo", "Numbers", DbObjectKind.Table),
            new DbObject(6, "dbo", "AuditSummary", DbObjectKind.Table),
        ],
        [],
        []);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sqlc-alias-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("SELECT * FROM Cust|", "Customers", "Customers AS c")]
    [InlineData("SELECT * FROM dbo.Customers AS c JOIN Ord|", "OrderLines", "OrderLines AS ol")]
    [InlineData("SELECT * FROM dbo.Customers AS c JOIN Order|", "OrderLines", "OrderLines AS ol")] // a keyword as partial word
    [InlineData("SELECT * FROM sales.|", "[Order Summary]", "[Order Summary] AS os")]
    [InlineData("SELECT * FROM |", "sales.[Order Summary]", "sales.[Order Summary] AS os")]
    [InlineData("SELECT * FROM |", "AuditSummary", "AuditSummary AS as2")] // AS is reserved
    [InlineData("MERGE INTO |", "Customers", "Customers AS c")]
    [InlineData("MERGE INTO dbo.Numbers AS n USING |", "Customers", "Customers AS c")]
    [InlineData("DELETE x FROM |", "Customers", "Customers AS c")]
    public async Task ARowSourceChosenWhereAnAliasBelongs_IsInsertedWithOne(string marked, string label, string inserted) =>
        Assert.Equal(inserted, Item(await CompleteAsync(marked), label).InsertText);

    [Theory]
    [InlineData("SELECT * FROM dbo.Customers AS c JOIN |", "c2")] // the scope's names are taken
    [InlineData("SELECT * FROM dbo.Orders AS o WHERE EXISTS (SELECT 1 FROM |", "c")]
    [InlineData("SELECT * FROM dbo.Customers AS c WHERE EXISTS (SELECT 1 FROM |", "c2")] // outer blocks too: no shadowing
    [InlineData("SELECT * FROM dbo.Customers AS c\nSELECT * FROM |", "c")] // another statement's names are free
    [InlineData("SELECT * FROM dbo.Customers AS c;\nSELECT * FROM |", "c")]
    [InlineData("SELECT * FROM dbo.Customers AS c UNION SELECT * FROM |", "c")] // so are another query block's
    public async Task Collisions_AreNumbered(string marked, string alias) =>
        Assert.Equal("Customers AS " + alias, Item(await CompleteAsync(marked), "Customers").InsertText);

    [Theory]
    [InlineData("INSERT INTO |")]
    [InlineData("UPDATE |")]
    [InlineData("DELETE FROM |")]
    [InlineData("SELECT * FROM Cust| AS x")] // an alias is already there
    [InlineData("SELECT * FROM Cust|omers")]
    public async Task WhereNoAliasBelongs_OnlyTheNameIsInserted(string marked) =>
        Assert.Null(Item(await CompleteAsync(marked), "Customers").InsertText);

    [Fact]
    public async Task TableValuedFunctions_GetNoAlias_ItFollowsTheirArguments() =>
        Assert.Null(Item(await CompleteAsync("SELECT * FROM |"), "GetRecent").InsertText);

    [Fact]
    public async Task CtesAndTempTables_AreAliasedToo()
    {
        var items = await CompleteAsync("WITH RecentOrders AS (SELECT 1 AS x) SELECT * INTO #Work FROM RecentOrders; SELECT * FROM |");

        Assert.Equal("#Work AS w", Item(items, "#Work").InsertText);
    }

    [Fact]
    public async Task Conventions_StyleAsKeywordFixedAliasesAndExclusions()
    {
        var conventions = AliasConventions.Default with
        {
            Style = AliasStyle.FirstLetter,
            UseAs = false,
            Aliases = AliasConventions.Default.Aliases.Add("dbo.customers", "cust"),
            Exclude = AliasConventions.Default.Exclude.Add("numbers"),
        };

        var items = await CompleteAsync("SELECT * FROM |", conventions);

        Assert.Equal("Customers cust", Item(items, "Customers").InsertText);
        Assert.Equal("OrderLines o", Item(items, "OrderLines").InsertText);
        Assert.Null(Item(items, "Numbers").InsertText);
    }

    [Fact]
    public async Task Disabled_InsertsNamesOnly()
    {
        var items = await CompleteAsync("SELECT * FROM |", AliasConventions.Default with { Enabled = false });

        Assert.All(items, i => Assert.Null(i.InsertText));
    }

    [Fact]
    public async Task JoinSuggestions_FollowTheConventions()
    {
        var catalogue = new CatalogueSnapshot(
            Catalogue.Connection, "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", Catalogue.Schemas, Catalogue.Objects,
            [new DbForeignKey("fk", 2, 1, ["OrderId"], ["Id"])], []);
        var conventions = AliasConventions.Default with { UseAs = false, Aliases = AliasConventions.Default.Aliases.Add("OrderLines", "lines") };

        var items = await CompleteAsync("SELECT * FROM dbo.Customers AS c JOIN |", conventions, catalogue);

        Assert.Contains(items, i => i.Kind == CompletionItemKind.Join && i.InsertText == "OrderLines lines ON lines.OrderId = c.Id");
    }

    [Theory]
    [InlineData("OrderLines", AliasStyle.Initials, "ol")]
    [InlineData("order_lines", AliasStyle.Initials, "ol")]
    [InlineData("ORDERS", AliasStyle.Initials, "o")]
    [InlineData("#temp_Work", AliasStyle.Initials, "tw")]
    [InlineData("Order Lines", AliasStyle.Initials, "ol")]
    [InlineData("OrderLines", AliasStyle.FirstLetter, "o")]
    [InlineData("123", AliasStyle.Initials, "t")]
    public void Stems(string name, AliasStyle style, string stem) => Assert.Equal(stem, AliasConventions.Stem(name, style));

    [Fact]
    public async Task TheSettingsFile_IsReadAndReReadWhenItChanges()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "aliases.json");
        var time = new ManualTime();
        var log = new List<string>();
        var settings = new AliasSettings(path, log.Add, time);
        Assert.Same(AliasConventions.Default, settings.Current); // no file: defaults

        await File.WriteAllTextAsync(path, """
            // comments allowed
            { "style": "firstLetter", "useAs": false, "aliases": { "[dbo].[Customers]": "cust" }, "exclude": ["dbo.Numbers"], }
            """, TestContext.Current.CancellationToken);
        time.Advance(AliasSettings.RefreshInterval);
        var read = settings.Current;
        Assert.Equal((AliasStyle.FirstLetter, false, "cust", true), (read.Style, read.UseAs, read.Aliases["dbo.customers"], read.IsExcluded("dbo", "Numbers")));

        await File.WriteAllTextAsync(path, "{ broken", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        time.Advance(AliasSettings.RefreshInterval);
        Assert.Same(AliasConventions.Default, settings.Current);
        Assert.Equal(["Aliases: aliases.json loaded.", "Aliases: aliases.json could not be read (JsonException); defaults used."], log);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static CompletionItem Item(IReadOnlyList<CompletionItem> items, string label) => items.Single(i => i.Label == label && i.Kind != CompletionItemKind.Join);

    private static async Task<IReadOnlyList<CompletionItem>> CompleteAsync(string marked, AliasConventions? conventions = null, CatalogueSnapshot? catalogue = null)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var service = new SchemaCompletionService(new Source(catalogue ?? Catalogue), aliases: conventions is null ? null : () => conventions);
        var result = await service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, marked.Remove(position, 1)), position, TestContext.Current.CancellationToken);
        return [.. result.Items.Where(i => i.Kind is not (CompletionItemKind.Keyword or CompletionItemKind.Snippet))];
    }

    private sealed class Source(CatalogueSnapshot catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddYears(50);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
