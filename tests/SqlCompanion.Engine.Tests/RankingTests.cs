using System.Collections.Immutable;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>CMP-011: suggestion ranking by scope, syntactic relevance and local usage history ('|' marks the caret).</summary>
public sealed class RankingTests : IDisposable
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
                Columns = [new DbColumn("OrderId", "int", false, 1), new DbColumn("CustomerId", "int", false, 2)],
            },
            new DbObject(3, "dbo", "Archive", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1)] },
            new DbObject(4, "dbo", "GetCustomer", DbObjectKind.Procedure),
            new DbObject(5, "sales", "AddOrder", DbObjectKind.Procedure),
        ],
        [],
        [])
    {
        Databases = ["master", "Shop"],
    };

    private readonly string _directory = Directory.CreateTempSubdirectory("sqlc-ranking-").FullName;
    private readonly List<string> _log = [];

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task InAnExpression_ColumnsComeFirst_ThenVariables_SourceNames_Keywords()
    {
        var items = await ItemsAsync("DECLARE @limit int = 5; SELECT | FROM dbo.Customer AS c WHERE c.Id > @limit");

        var kinds = Tiers(items);
        Assert.Equal(["Id", "Name"], items.Take(2).Select(i => i.Label));
        Assert.Equal("@limit", items[2].Label);
        Assert.Equal("c", items[3].Label);
        Assert.True(kinds.SequenceEqual(kinds.Order()), "tiers never go backwards");
        Assert.Equal(CompletionItemKind.Keyword, items[^1].Kind);
    }

    [Fact]
    public async Task InACorrelatedSubquery_TheInnerBlocksColumnsComeBeforeTheOuterBlocks()
    {
        var items = await ItemsAsync("SELECT * FROM dbo.Customer AS c WHERE EXISTS (SELECT 1 FROM sales.[Order] AS o WHERE |)");

        var columns = items.Where(i => i.Kind == CompletionItemKind.Column).Select(i => i.Label).ToList();
        Assert.Equal(["CustomerId", "OrderId", "Id", "Name"], columns); // o's, then c's — each alphabetical
        Assert.Equal(CompletionRanking.OuterColumn, items.First(i => i.Label == "Name").Relevance);
    }

    [Fact]
    public async Task WhereATableIsExpected_LocalNamesThenDefaultSchemaThenOtherSchemas_ThenSchemasAndDatabases()
    {
        var items = await ItemsAsync("DECLARE @t TABLE (x int); WITH recent AS (SELECT 1 AS x) SELECT * FROM |");

        var labels = items.Select(i => i.Label).ToList();
        Assert.Equal(["recent", "Archive", "Customer", "sales.[Order]"], labels.Take(4));
        Assert.True(labels.IndexOf("sales.[Order]") < labels.IndexOf("@t"), "a variable comes after the objects");
        Assert.True(labels.IndexOf("@t") < labels.IndexOf("dbo"), "and before the schemas");
        Assert.True(labels.IndexOf("sales") < labels.IndexOf("master"), "schemas before databases");
        Assert.True(labels.IndexOf("master") < labels.IndexOf("WHERE"), "keywords last");
    }

    [Fact]
    public async Task AfterExec_ProceduresComeFirst_DefaultSchemaBeforeOthers()
    {
        var items = await ItemsAsync("EXEC |");

        Assert.Equal(["GetCustomer", "sales.AddOrder"], items.Take(2).Select(i => i.Label));
    }

    [Fact]
    public async Task AfterUse_DatabasesComeFirst()
    {
        var items = await ItemsAsync("DECLARE @x int; USE |");

        Assert.Equal(["master", "Shop"], items.Take(2).Select(i => i.Label));
    }

    [Fact]
    public void Labels_SortCaseInsensitively_ThenOrdinally()
    {
        ImmutableArray<CompletionItem> items = [Column("b"), Column("B"), Column("a"), Column("C")];

        Assert.Equal(["a", "B", "b", "C"], CompletionRanking.Rank(items).Select(i => i.Label));
    }

    [Fact]
    public void JoinSuggestions_KeepTheirNearestFirstOrder()
    {
        ImmutableArray<CompletionItem> items =
            [new("z = b.z", CompletionItemKind.Join), new("a = c.a", CompletionItemKind.Join), Column("Id")];

        Assert.Equal(["z = b.z", "a = c.a", "Id"], CompletionRanking.Rank(items).Select(i => i.Label));
    }

    [Fact]
    public void Usage_ReordersWithinATier_NeverAcrossTiers()
    {
        var usage = new UsageHistory(null);
        for (var i = 0; i < 50; i++)
        {
            usage.Record(CompletionItemKind.Keyword, "SELECT");
        }

        usage.Record(CompletionItemKind.Column, "Name");
        ImmutableArray<CompletionItem> items =
            [new("AND", CompletionItemKind.Keyword), new("SELECT", CompletionItemKind.Keyword), Column("Id"), Column("Name")];

        Assert.Equal(["Name", "Id", "SELECT", "AND"], CompletionRanking.Rank(items, usage).Select(i => i.Label));
    }

    [Fact]
    public void Usage_IsKeyedByKindAndLabel_CaseInsensitively()
    {
        var usage = new UsageHistory(null);
        usage.Record(CompletionItemKind.Table, "customer");

        Assert.Equal(1, usage.ScoreOf(CompletionItemKind.Table, "Customer"), 3); // decays on the real clock
        Assert.Equal(0, usage.ScoreOf(CompletionItemKind.Column, "Customer"));
    }

    [Fact]
    public void Usage_HalvesEveryHalfLife_SoRecentChoicesWin()
    {
        var time = new ManualTime();
        var usage = new UsageHistory(null, time: time);
        usage.Record(CompletionItemKind.Column, "Old");
        usage.Record(CompletionItemKind.Column, "Old");
        time.Advance(UsageHistory.HalfLife * 2);
        usage.Record(CompletionItemKind.Column, "New");

        Assert.Equal(0.5, usage.ScoreOf(CompletionItemKind.Column, "Old"), 6);
        Assert.Equal(["New", "Old"], CompletionRanking.Rank([Column("Old"), Column("New")], usage).Select(i => i.Label));
    }

    [Fact]
    public void WhenDisabled_NothingIsRecorded_AndNoScoreApplies()
    {
        var enabled = true;
        var usage = new UsageHistory(null, () => enabled);
        usage.Record(CompletionItemKind.Column, "Name");

        enabled = false;
        usage.Record(CompletionItemKind.Column, "Name");
        Assert.Equal(0, usage.ScoreOf(CompletionItemKind.Column, "Name"));
        Assert.Equal(["Id", "Name"], CompletionRanking.Rank([Column("Name"), Column("Id")], usage).Select(i => i.Label));

        enabled = true;
        Assert.Equal(1, usage.ScoreOf(CompletionItemKind.Column, "Name"), 3); // kept, not counted twice
    }

    [Fact]
    public void History_PersistsAcrossInstances_AndItsLogNamesNoItem()
    {
        var path = Path.Combine(_directory, "nested", "usage.json");
        new UsageHistory(path, log: _log.Add).Record(CompletionItemKind.Table, "SecretPayroll");

        var reloaded = new UsageHistory(path, log: _log.Add);

        Assert.Equal(1, reloaded.ScoreOf(CompletionItemKind.Table, "SecretPayroll"), 3);
        Assert.Contains("Ranking: usage history loaded (1 entries).", _log);
        Assert.DoesNotContain(_log, m => m.Contains("SecretPayroll", StringComparison.OrdinalIgnoreCase));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void ABrokenFile_StartsEmpty_AndIsReplacedOnTheNextChoice()
    {
        var path = Path.Combine(_directory, "usage.json");
        File.WriteAllText(path, "{ not json");
        var usage = new UsageHistory(path, log: _log.Add);

        Assert.Equal(0, usage.Count);
        Assert.Contains("Ranking: usage history could not be read (JsonException); starting empty.", _log);

        usage.Record(CompletionItemKind.Keyword, "SELECT");
        Assert.Equal(1, new UsageHistory(path).Count);
    }

    [Fact]
    public void History_IsBounded_DroppingTheLeastUsed()
    {
        var usage = new UsageHistory(null);
        usage.Record(CompletionItemKind.Column, "Favourite");
        usage.Record(CompletionItemKind.Column, "Favourite");
        for (var i = 0; i < UsageHistory.Capacity + (UsageHistory.Capacity / 10); i++) // the last one passes the bound
        {
            usage.Record(CompletionItemKind.Column, $"c{i}");
        }

        Assert.Equal(UsageHistory.Capacity, usage.Count);
        Assert.Equal(2, usage.ScoreOf(CompletionItemKind.Column, "Favourite"), 3);
    }

    [Fact]
    public void Settings_UsageHistoryIsOnUnlessTheFileTurnsItOff()
    {
        var path = Path.Combine(_directory, "ranking.json");
        var time = new ManualTime();
        var settings = new RankingSettings(path, _log.Add, time);
        Assert.True(settings.UsageHistory);

        File.WriteAllText(path, "{ \"usageHistory\": false }");
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.False(settings.UsageHistory);
        Assert.Contains("Ranking: ranking.json loaded.", _log);
    }

    private static CompletionItem Column(string name) => new(name, CompletionItemKind.Column);

    private static List<int> Tiers(IEnumerable<CompletionItem> items) => [.. items.Select(CompletionRanking.TierOf)];

    private static async Task<ImmutableArray<CompletionItem>> ItemsAsync(string marked)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var text = marked.Remove(position, 1);
        var service = new RankedCompletionService(new SchemaCompletionService(new Source(Catalogue)));
        var result = await service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, text), position, TestContext.Current.CancellationToken);
        return result.Items;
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
