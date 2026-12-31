using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Metadata.Sqlite;

namespace SqlCompanion.Metadata.Tests;

/// <summary>The SQLite snapshot store: fidelity, keys, damage tolerance, eviction, sharing between processes.</summary>
public sealed class SqliteCatalogueStoreTests : IDisposable
{
    private static readonly ConnectionKey Key = new(@".\SQL2025", "Shop");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sqlc-store-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string StorePath => Path.Combine(_directory, "nested", "catalogue.db");

    [Fact]
    public async Task RoundTrip_PreservesEverything_AndComesBackUnverified()
    {
        var saved = Snapshot(Key, "tok-1");
        var store = Store();

        await store.SaveAsync(saved, Ct);
        var loaded = await new SqliteCatalogueStore(StorePath).LoadAsync(Key, Ct); // a new instance: a new process

        Assert.NotNull(loaded);
        Assert.False(loaded.IsVerified);
        Assert.Equal(CatalogueCompleteness.Complete, loaded.Completeness);
        Assert.Equal((saved.StalenessToken, saved.LoadedAt, saved.IsCaseSensitive, saved.DefaultSchema), (loaded.StalenessToken, loaded.LoadedAt, loaded.IsCaseSensitive, loaded.DefaultSchema));
        Assert.Equal(saved.Schemas, loaded.Schemas);
        Assert.Equal(saved.Databases, loaded.Databases);
        Assert.Equal("Latin1_General_100_CI_AS", loaded.Collation);
        Assert.Equal(saved.Warnings, loaded.Warnings);
        Assert.Equal(saved.Objects.Length, loaded.Objects.Length);
        foreach (var (expected, actual) in saved.Objects.Zip(loaded.Objects))
        {
            Assert.Equal((expected.ObjectId, expected.Schema, expected.Name, expected.Kind, expected.ReturnType, expected.SynonymTarget),
                (actual.ObjectId, actual.Schema, actual.Name, actual.Kind, actual.ReturnType, actual.SynonymTarget));
            Assert.Equal(expected.Columns, actual.Columns);
            Assert.Equal(expected.Parameters, actual.Parameters);
        }

        var key = Assert.Single(loaded.ForeignKeys);
        Assert.Equal(("FK_Order_Customer", 2, 1), (key.Name, key.FromObjectId, key.ToObjectId));
        Assert.Equal(["CustomerId"], key.FromColumns);
        Assert.NotNull(loaded.Find("sales", "Order")); // lookup indexes rebuilt
    }

    [Fact]
    public async Task Keys_IgnoreCase_LikeConnectionKey_AndSavingReplaces()
    {
        var store = Store();
        await store.SaveAsync(Snapshot(Key, "old"), Ct);
        await store.SaveAsync(Snapshot(new ConnectionKey(@".\sql2025", "SHOP"), "new"), Ct);

        Assert.Equal("new", (await store.LoadAsync(Key, Ct))!.StalenessToken);
        Assert.Null(await store.LoadAsync(Key with { Database = "Other" }, Ct));
    }

    [Fact]
    public async Task Logins_HaveSeparateSnapshots_OfTheSameDatabase()
    {
        var store = Store();
        await store.SaveAsync(Snapshot(Key with { Login = "alice" }, "alice-view"), Ct);
        await store.SaveAsync(Snapshot(Key with { Login = "bob" }, "bob-view"), Ct);

        Assert.Equal("alice-view", (await store.LoadAsync(Key with { Login = "ALICE" }, Ct))!.StalenessToken);
        Assert.Equal("bob-view", (await store.LoadAsync(Key with { Login = "bob" }, Ct))!.StalenessToken);
        Assert.Null(await store.LoadAsync(Key, Ct)); // Windows authentication: another principal again
    }

    [Fact]
    public async Task ASchema1Store_IsReplaced_NotMisread()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        Execute("""
            CREATE TABLE catalogue (server_key TEXT NOT NULL, database_key TEXT NOT NULL, format INTEGER NOT NULL,
                staleness_token TEXT NOT NULL, loaded_at TEXT NOT NULL, saved_at TEXT NOT NULL, used_at TEXT NOT NULL,
                payload BLOB NOT NULL, PRIMARY KEY (server_key, database_key)) WITHOUT ROWID;
            INSERT INTO catalogue VALUES ('SRV', 'DB', 1, 't', '', '', '', x'00');
            """); // what 0.11.x wrote: no login column, user_version 0
        var store = Store();

        await store.SaveAsync(Snapshot(Key, "t"), Ct);

        Assert.Equal("t", (await store.LoadAsync(Key, Ct))!.StalenessToken);
        Assert.Equal(2L, Scalar("PRAGMA user_version;"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM catalogue;"));
    }

    [Fact]
    public async Task AStoreFromANewerVersion_IsLeftAlone_AndTheStoreTurnsItselfOff()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        Execute("CREATE TABLE future (x INTEGER); PRAGMA user_version = 99;");
        var store = Store();

        await store.SaveAsync(Snapshot(Key, "t"), Ct);

        Assert.Null(await store.LoadAsync(Key, Ct));
        Assert.Equal(99L, Scalar("PRAGMA user_version;"));
        Assert.Contains(_log, line => line.Contains("unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ObjectsOnlySnapshots_AreNotSaved()
    {
        var store = Store();
        await store.SaveAsync(Snapshot(Key, "t", CatalogueCompleteness.ObjectsOnly), Ct);

        Assert.Null(await store.LoadAsync(Key, Ct));
    }

    [Fact]
    public async Task AnotherFormat_IsAMiss()
    {
        var store = Store();
        await store.SaveAsync(Snapshot(Key, "t"), Ct);
        Execute("UPDATE catalogue SET format = format + 1;");

        Assert.Null(await store.LoadAsync(Key, Ct));
    }

    /// <summary>An entry without a new field would be served until the schema changes, which may be never.</summary>
    [Fact]
    public void AChangedPayload_NeedsANewFormat() => Assert.Equal(
        "3: Collation, Databases, DefaultSchema, ForeignKeys, IsCaseSensitive, LoadedAt, Objects, Schemas, StalenessToken, Warnings",
        $"{SqliteCatalogueStore.Format}: {string.Join(", ", typeof(StoredCatalogue).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal))}");

    [Fact]
    public async Task UnreadablePayload_IsDropped_NotThrown()
    {
        var store = Store();
        await store.SaveAsync(Snapshot(Key, "t"), Ct);
        Execute("UPDATE catalogue SET payload = x'00010203';");

        Assert.Null(await store.LoadAsync(Key, Ct));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM catalogue;"));
        Assert.Contains(_log, line => line.Contains("unreadable entry dropped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DamagedFile_IsRecreated()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        await File.WriteAllTextAsync(StorePath, "this is not a SQLite database, just text long enough to fill a header page", Ct);
        var store = Store();

        await store.SaveAsync(Snapshot(Key, "t"), Ct);

        Assert.Equal("t", (await store.LoadAsync(Key, Ct))!.StalenessToken);
        Assert.Contains(_log, line => line.Contains("damaged file", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnusableLocation_DisablesTheStore_WithoutThrowing()
    {
        Directory.CreateDirectory(_directory);
        var blocker = Path.Combine(_directory, "a-file");
        await File.WriteAllTextAsync(blocker, "x", Ct);
        var store = new SqliteCatalogueStore(Path.Combine(blocker, "catalogue.db"), _log.Enqueue); // parent is a file

        await store.SaveAsync(Snapshot(Key, "t"), Ct);

        Assert.Null(await store.LoadAsync(Key, Ct));
        Assert.Contains(_log, line => line.Contains("unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BeyondCapacity_TheLeastRecentlyUsedDatabaseIsEvicted()
    {
        var time = new ManualTime();
        var store = new SqliteCatalogueStore(StorePath, _log.Enqueue, capacity: 2, time);
        ConnectionKey Db(string name) => new("srv", name);

        await store.SaveAsync(Snapshot(Db("a"), "t"), Ct);
        time.Advance();
        await store.SaveAsync(Snapshot(Db("b"), "t"), Ct);
        time.Advance();
        await store.LoadAsync(Db("a"), Ct); // a is now more recently used than b
        time.Advance();
        await store.SaveAsync(Snapshot(Db("c"), "t"), Ct);

        Assert.NotNull(await store.LoadAsync(Db("a"), Ct));
        Assert.Null(await store.LoadAsync(Db("b"), Ct));
        Assert.NotNull(await store.LoadAsync(Db("c"), Ct));
    }

    [Fact]
    public async Task TwoInstancesOnOneFile_ShareSnapshots_UnderConcurrentWrites()
    {
        var first = Store();
        var second = Store(); // as two engine processes, one per SSMS instance
        var writers = Enumerable.Range(0, 20).Select(i => Task.Run(
            async () => await (i % 2 == 0 ? first : second).SaveAsync(Snapshot(new ConnectionKey("srv", "db" + (i % 4)), "t" + i), Ct), Ct));

        await Task.WhenAll(writers);

        for (var db = 0; db < 4; db++)
        {
            Assert.NotNull(await first.LoadAsync(new ConnectionKey("srv", "db" + db), Ct));
        }

        Assert.DoesNotContain(_log, line => line.Contains("failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheLog_NeverNamesServersDatabasesOrObjects()
    {
        var store = Store();
        await store.SaveAsync(Snapshot(Key, "t"), Ct);
        Execute("UPDATE catalogue SET payload = x'00';");
        await store.LoadAsync(Key, Ct);

        Assert.NotEmpty(_log);
        Assert.All(_log, line => Assert.DoesNotContain("SQL2025", line, StringComparison.OrdinalIgnoreCase));
        Assert.All(_log, line => Assert.DoesNotContain("Shop", line, StringComparison.OrdinalIgnoreCase));
        Assert.All(_log, line => Assert.DoesNotContain("Customer", line, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    internal static CatalogueSnapshot Snapshot(ConnectionKey key, string token, CatalogueCompleteness completeness = CatalogueCompleteness.Complete) =>
        new(
            key, token, new DateTimeOffset(2026, 11, 30, 8, 15, 0, TimeSpan.Zero), completeness, isCaseSensitive: true, "dbo",
            ["dbo", "sales"],
            [
                new DbObject(1, "dbo", "Customer", DbObjectKind.Table)
                {
                    Columns = [new DbColumn("Id", "int", false, 1, IsIdentity: true), new DbColumn("Name", "nvarchar(100)", true, 2), new DbColumn("Upper", "nvarchar(100)", true, 3, IsComputed: true)],
                },
                new DbObject(2, "sales", "Order", DbObjectKind.Table) { Columns = [new DbColumn("CustomerId", "int", false, 1)] },
                new DbObject(3, "dbo", "GetCustomer", DbObjectKind.Procedure) { Parameters = [new DbParameter("@Id", "int", 1, false, false), new DbParameter("@Name", "nvarchar(100)", 2, true, false)] },
                new DbObject(4, "dbo", "Twice", DbObjectKind.ScalarFunction) { ReturnType = "bigint", Parameters = [new DbParameter("@x", "int", 1, false, false)] },
                new DbObject(5, "dbo", "Orders", DbObjectKind.Synonym) { SynonymTarget = "[sales].[Order]" },
            ],
            [new DbForeignKey("FK_Order_Customer", 2, 1, ["CustomerId"], ["Id"])],
            ["permissions: sys.sql_modules"])
        {
            Databases = ["master", "Shop", "Warehouse"],
            Collation = "Latin1_General_100_CI_AS",
        };

    private SqliteCatalogueStore Store() => new(StorePath, _log.Enqueue);

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={StorePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={StorePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 1, 6, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance() => _now += TimeSpan.FromMinutes(1);
    }
}
