using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SqlCompanion.Engine;
using SqlCompanion.History;

namespace SqlCompanion.History.Tests;

/// <summary>The encrypted store: what it keeps, what can be read from its files, retention, deletion and damage.</summary>
public sealed class HistoryStoreTests : IDisposable
{
    private static readonly HistoryConnection Dev = new("dev-sql", "Shop", "greg");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sqlwc-history-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ManualClock _clock = new();
    private readonly FakeProtector _protector = new();
    private readonly List<HistoryStore> _stores = [];
    private HistorySettings _settings = HistorySettings.Default;

    public HistoryStoreTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "nested", "history.db");

    public void Dispose()
    {
        CloseAll();
        Directory.Delete(_directory, recursive: true);
    }

    // ───────────────────────────── recording and reading back ─────────────────────────────

    [Fact]
    public void Record_ComesBackInANewProcess_Exactly()
    {
        const string sql = "SELECT *\r\nFROM dbo.Café -- ☕\r\nWHERE Id = 1;";
        Assert.True(Store().Record(new HistoryCapture(HistoryEventKind.Executed, "w1", "Orders.sql", sql, Dev) { Selection = new TextSpan(8, 2) }));

        var store = Store();
        var entry = Assert.Single(store.Search(new HistoryQuery()));
        Assert.Equal(
            (HistoryEventKind.Executed, "Orders.sql", Dev, _clock.Now, false, 1, "SELECT *"),
            (entry.Kind, entry.WindowName, entry.Connection, entry.At, entry.IsMasked, entry.Times, entry.FirstLine));
        var content = store.Get(entry.Id)!;
        Assert.Equal((sql, new TextSpan(8, 2)), (content.Text, content.Selection!.Value));
    }

    [Fact]
    public void Secrets_AreMaskedBeforeStoring_AndTheSelectionMovesWithTheText()
    {
        const string sql = "CREATE LOGIN a WITH PASSWORD = 'hunter2'; SELECT 1;";
        var store = Store();
        store.Record(new HistoryCapture(HistoryEventKind.Executed, "w1", "q", sql, Dev)
        {
            Selection = TextSpan.FromBounds(sql.IndexOf("SELECT", StringComparison.Ordinal), sql.Length),
        });

        var entry = Assert.Single(store.Search(new HistoryQuery()));
        var content = store.Get(entry.Id)!;
        Assert.True(entry.IsMasked);
        Assert.Equal("CREATE LOGIN a WITH PASSWORD = '***'; SELECT 1;", content.Text);
        Assert.Equal("SELECT 1;", content.Text.Substring(content.Selection!.Value.Start, content.Selection.Value.Length));
        Assert.Empty(store.Search(new HistoryQuery { Text = "hunter2" }));
    }

    [Fact]
    public void RepeatedText_IsStoredOnce_AndListedOnce()
    {
        var store = Store();
        for (var i = 0; i < 5; i++)
        {
            Execute(store, "SELECT 1;");
            Wait(minutes: 1);
        }

        var entry = Assert.Single(store.Search(new HistoryQuery()));
        Assert.Equal((5, _clock.Now.AddMinutes(-1)), (entry.Times, entry.At)); // the latest of them
        Assert.Equal((5, 1), (Scalar("SELECT COUNT(*) FROM event"), Scalar("SELECT COUNT(*) FROM revision")));
    }

    [Fact]
    public void NewerEdits_ReplaceTheOnesJustBefore_ButNeverARunOrAnotherWindow()
    {
        var store = Store();
        Record(store, HistoryEventKind.Edited, "SELECT 1", window: "other");
        Record(store, HistoryEventKind.Edited, "SELECT 1, 2");
        Wait(minutes: 5);
        Record(store, HistoryEventKind.Edited, "SELECT 1, 2, 3"); // replaces the one before
        Execute(store, "SELECT 1, 2, 3, 4");
        Record(store, HistoryEventKind.Edited, "SELECT 5");
        Wait(minutes: 11);
        Record(store, HistoryEventKind.Edited, "SELECT 6"); // too long after: both stay

        Assert.Equal(["SELECT 6", "SELECT 5", "SELECT 1, 2, 3, 4", "SELECT 1, 2, 3", "SELECT 1"], store.Search(new HistoryQuery()).Select(e => e.FirstLine));
        Assert.Equal(5, Scalar("SELECT COUNT(*) FROM revision")); // the replaced text is gone, not just its event
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public void EmptyWindows_AreNotRecorded(string sql) => Assert.False(Record(Store(), HistoryEventKind.Closed, sql));

    // ───────────────────────────── searching ─────────────────────────────

    [Fact]
    public void Search_FiltersByTextServerDatabaseDateAndClosedWindows_NewestFirst()
    {
        var store = Store();
        var start = _clock.Now;
        Record(store, HistoryEventKind.Executed, "\n\n  SELECT * FROM dbo.Orders", connection: new("dev-sql", "Shop"));
        Wait(minutes: 60);
        Record(store, HistoryEventKind.Closed, "SELECT * FROM dbo.Customers", connection: new("live-sql", "Shop"), unsaved: true);
        Wait(minutes: 60);
        Record(store, HistoryEventKind.Closed, "DELETE FROM dbo.Orders WHERE 1 = 0", connection: new("live-sql", "Archive"));
        Wait(minutes: 60);
        Record(store, HistoryEventKind.Executed, "SELECT 'no connection'");

        string[] Find(HistoryQuery query) => [.. store.Search(query).Select(e => e.FirstLine)];

        Assert.Equal(4, Find(new()).Length);
        Assert.Equal(["DELETE FROM dbo.Orders WHERE 1 = 0", "SELECT * FROM dbo.Orders"], Find(new() { Text = "ORDERS" }));
        Assert.Equal(2, Find(new() { Server = "LIVE-sql" }).Length);
        Assert.Equal(["DELETE FROM dbo.Orders WHERE 1 = 0"], Find(new() { Server = "live-sql", Database = "archive" }));
        Assert.Equal(["SELECT * FROM dbo.Customers"], Find(new() { ClosedUnsavedOnly = true }));
        Assert.Equal(["SELECT * FROM dbo.Orders"], Find(new() { Until = start.AddMinutes(1) }));
        Assert.Equal(["SELECT 'no connection'"], Find(new() { From = start.AddMinutes(150) }));
        Assert.Equal(["SELECT 'no connection'"], Find(new() { Limit = 1 }));
        Assert.Empty(Find(new() { Text = "nowhere" }));
        Assert.Null(store.Get(12345));
    }

    [Fact]
    public void Search_LooksThroughEverything_NotOnlyTheFirstBatch()
    {
        var store = Store();
        Execute(store, "SELECT 'needle';");
        for (var i = 0; i < 1500; i++)
        {
            Execute(store, $"SELECT {i};");
        }

        Assert.Equal("SELECT 'needle';", Assert.Single(store.Search(new HistoryQuery { Text = "NEEDLE" })).FirstLine);
    }

    // ───────────────────────────── protection ─────────────────────────────

    [Fact]
    public void NothingReadable_IsInTheFilesOrTheLog()
    {
        var store = Store();
        var connection = new HistoryConnection("MARKERserver", "MARKERdatabase", "MARKERlogin");
        Record(store, HistoryEventKind.Executed, "SELECT 'MARKERtext'", window: "MARKERwindowid", name: "MARKERname", connection: connection);
        Assert.Single(store.Search(new HistoryQuery { Text = "MARKERtext", Server = "MARKERserver" }));

        AssertNotInFiles("MARKER"); // with the write-ahead log still there
        CloseAll();
        AssertNotInFiles("MARKER");
        Assert.DoesNotContain(_log, line => line.Contains("MARKER", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TheKey_IsStoredOnlyWrapped()
    {
        Execute(Store(), "SELECT 1;");

        Assert.Equal(32, _protector.LastKey!.Length);
        Assert.DoesNotContain(Files(), bytes => bytes.AsSpan().IndexOf(_protector.LastKey) >= 0);
    }

    [Fact]
    public void WithoutAWayToProtectTheKey_NothingIsWritten()
    {
        using var store = new HistoryStore(DatabasePath, () => _settings, protector: null, _log.Enqueue, _clock);

        Assert.False(Execute(store, "SELECT 1;"));
        Assert.Equal("this system has no way to protect the key", store.Status.OffReason);
        Assert.False(File.Exists(DatabasePath));
    }

    [Fact]
    public void ARowMovedOrChanged_IsNotReturned_AndTheRestStillIs()
    {
        var store = Store();
        Execute(store, "SELECT 'one';");
        Execute(store, "SELECT 'two';");
        CloseAll();
        Scalar("UPDATE revision SET payload = (SELECT payload FROM revision WHERE id = 2) WHERE id = 1");

        Assert.Equal("SELECT 'two';", Assert.Single(Store().Search(new HistoryQuery())).FirstLine);
    }

    [Fact]
    public void Windows_ProtectsTheKeyForThisUser()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(KeyProtector.ForCurrentUser());
            return;
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var wrapped = KeyProtector.ForCurrentUser()!.Protect(key);
        Assert.True(wrapped.AsSpan().IndexOf(key) < 0);
        Assert.Equal(key, KeyProtector.ForCurrentUser()!.Unprotect(wrapped));
    }

    // ───────────────────────────── settings ─────────────────────────────

    [Fact]
    public void ExcludedOrTurnedOff_IsNotRecorded_ButWhatExistsCanBeRead()
    {
        var store = Store();
        Execute(store, "SELECT 'before';");

        _settings = Settings("""{ "exclude": [ { "server": "DEV-*" } ] }""");
        Assert.False(Execute(store, "SELECT 'excluded';"));
        Assert.Null(store.Status.OffReason); // on, for other servers

        _settings = Settings("""{ "enabled": false }""");
        Assert.False(Execute(store, "SELECT 'off';"));
        Assert.Equal("turned off in history.json", store.Status.OffReason);

        Assert.Equal("SELECT 'before';", Assert.Single(store.Search(new HistoryQuery())).FirstLine);
    }

    // ───────────────────────────── retention and deletion ─────────────────────────────

    [Fact]
    public void Entries_ExpireByAge_AndSharedTextStaysWhileUsed()
    {
        _settings = Settings("""{ "keepDays": 10 }""");
        var store = Store();
        Execute(store, "SELECT 'old';");
        Execute(store, "SELECT 'shared';");
        Wait(minutes: 9 * 24 * 60);
        Execute(store, "SELECT 'shared';");
        Wait(minutes: 2 * 24 * 60);
        store.Prune();

        var entry = Assert.Single(store.Search(new HistoryQuery()));
        Assert.Equal(("SELECT 'shared';", 1), (entry.FirstLine, entry.Times));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM revision"));
    }

    [Fact]
    public void Recording_PrunesByItself_OnceAnHour()
    {
        _settings = Settings("""{ "keepDays": 1 }""");
        var store = Store();
        Execute(store, "SELECT 'old';");
        Wait(minutes: 2 * 24 * 60);
        Execute(store, "SELECT 'new';");

        Assert.Equal(["SELECT 'new';"], store.Search(new HistoryQuery()).Select(e => e.FirstLine));
    }

    [Fact]
    public void Opening_PrunesToo_EvenWhileRecordingIsOff()
    {
        Execute(Store(), "SELECT 'old';");
        CloseAll();
        Wait(minutes: 100 * 24 * 60);
        _settings = Settings("""{ "enabled": false }""");

        Assert.Empty(Store().Search(new HistoryQuery()));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM revision"));
    }

    [Fact]
    public void ABrokenSettingsFile_NeverDeletesByTheDefaults()
    {
        _settings = Settings("""{ "keepDays": 1000 }""");
        var store = Store();
        Execute(store, "SELECT 'old';");
        Wait(minutes: 100 * 24 * 60);
        _settings = HistorySettings.Broken;
        store.Prune();

        Assert.Single(store.Search(new HistoryQuery()));
    }

    [Fact]
    public void Pruning_WithoutAFile_DoesNotCreateOne()
    {
        Store().Prune();

        Assert.False(File.Exists(DatabasePath));
    }

    [Fact]
    public void KeepingForMillionsOfDays_StillRecordsAndPrunesBySize()
    {
        _settings = Settings("""{ "keepDays": 2000000000 }""");
        var store = Store();

        Assert.True(Execute(store, "SELECT 1;"));
        store.Prune();
        Assert.Single(store.Search(new HistoryQuery()));
    }

    [Fact]
    public void Size_IsKept_WithinTheHour_AndOneTooLargeIsRefusedRatherThanReplacingEverything()
    {
        _settings = Settings("""{ "maxMegabytes": 1 }""");
        var store = Store();
        static string Sql(int i, int bytes) => $"-- {i}\n{Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes))}";
        for (var i = 0; i < 40; i++)
        {
            Assert.True(Execute(store, Sql(i, 50_000))); // no time passes, so nothing is due
            Assert.InRange(store.Status.Bytes, 1, 1024 * 1024);
        }

        var kept = store.Search(new HistoryQuery()).Length;
        Assert.False(Execute(store, Sql(99, 2_000_000)));
        Assert.Equal(kept, store.Search(new HistoryQuery()).Length);
        Assert.Equal("-- 39", store.Search(new HistoryQuery())[0].FirstLine);
        CloseAll();
        Assert.InRange(new FileInfo(DatabasePath).Length, 1, 1024 * 1024);
    }

    [Fact]
    public void Size_IsLimited_OldestFirst_AndTheFileShrinks()
    {
        _settings = Settings("""{ "maxMegabytes": 1 }""");
        var store = Store();
        for (var i = 0; i < 30; i++)
        {
            Execute(store, $"-- {i}\n{Convert.ToHexString(RandomNumberGenerator.GetBytes(50_000))}"); // about 50 KB each once compressed
            Wait(minutes: 1);
        }

        var before = new FileInfo(DatabasePath).Length + new FileInfo(DatabasePath + "-wal").Length;
        store.Prune();

        var left = store.Search(new HistoryQuery()).Select(e => e.FirstLine).ToList();
        Assert.InRange(left.Count, 10, 22);
        Assert.Equal([.. Enumerable.Range(0, left.Count).Select(i => $"-- {29 - i}")], left);
        Assert.InRange(store.Status.Bytes, 1, 1024 * 1024);
        Assert.InRange(new FileInfo(DatabasePath).Length, 1, Math.Min(before, 1200 * 1024));
    }

    [Fact]
    public void Delete_RemovesOneEntryWithItsRepeats_OrAServer()
    {
        var store = Store();
        Execute(store, "SELECT 'twice';");
        Execute(store, "SELECT 'twice';");
        Record(store, HistoryEventKind.Executed, "SELECT 'live';", connection: new("LIVE", "Shop"));
        Record(store, HistoryEventKind.Executed, "SELECT 'both';", connection: new("LIVE", "Shop"));
        Execute(store, "SELECT 'both';");

        Assert.True(store.Delete(store.Search(new HistoryQuery { Text = "twice" })[0].Id));
        Assert.Equal(2, store.Search(new HistoryQuery()).Length);

        Assert.Equal(2, store.DeleteServer("live"));
        Assert.Equal(["SELECT 'both';"], store.Search(new HistoryQuery()).Select(e => e.FirstLine)); // still used on dev
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM revision"));
    }

    [Fact]
    public void ReopenedWithoutAConnection_StillShowsWhereItCameFrom()
    {
        var store = Store();
        Execute(store, "SELECT 1;");
        Wait(minutes: 1);
        Record(store, HistoryEventKind.Closed, "SELECT 1;", window: "w2", name: "again.sql"); // opened from the history, never connected

        var entry = Assert.Single(store.Search(new HistoryQuery()));
        Assert.Equal((HistoryEventKind.Closed, "again.sql", Dev, 2), (entry.Kind, entry.WindowName, entry.Connection, entry.Times));
    }

    [Fact]
    public void DeleteServer_TakesCopiesReopenedWithoutAConnection_ButNotAnotherServersText()
    {
        var store = Store();
        Execute(store, "SELECT 'dev only';");
        Record(store, HistoryEventKind.Closed, "SELECT 'dev only';", window: "w2");
        Execute(store, "SELECT 'both';");
        Record(store, HistoryEventKind.Executed, "SELECT 'both';", connection: new("LIVE", "Shop"));
        Record(store, HistoryEventKind.Closed, "SELECT 'unrelated';", window: "w3");

        Assert.Equal(3, store.DeleteServer("dev-sql"));

        Assert.Equal(["SELECT 'unrelated';", "SELECT 'both';"], store.Search(new HistoryQuery()).Select(e => e.FirstLine));
        Assert.DoesNotContain(store.Places(), p => p.Server == "dev-sql");
    }

    [Fact]
    public void Places_ListsEachServerAndDatabaseOnce_Sorted_IgnoringCase()
    {
        var store = Store();
        Record(store, HistoryEventKind.Executed, "SELECT 1;", connection: new("live", "Shop", "a"));
        Record(store, HistoryEventKind.Executed, "SELECT 2;", connection: new("LIVE", "SHOP", "b"));
        Record(store, HistoryEventKind.Executed, "SELECT 3;", connection: new("live", "Admin"));
        Record(store, HistoryEventKind.Closed, "SELECT 4;"); // no connection
        Execute(store, "SELECT 5;");

        Assert.Equal(
            [("dev-sql", "Shop"), ("live", "Admin"), ("live", "Shop")],
            store.Places().Select(p => (p.Server.ToLowerInvariant(), p.Database[..1] + p.Database[1..].ToLowerInvariant())));
    }

    [Fact]
    public void DeleteAll_ChangesTheKey_AndAnotherProcessKeepsWorking()
    {
        var first = Store();
        var second = Store();
        Execute(first, "SELECT 'a';");
        Execute(second, "SELECT 'b';");
        var oldKey = _protector.LastKey!;

        Assert.True(first.DeleteAll());
        Assert.NotEqual(oldKey, _protector.LastKey);
        Assert.Empty(second.Search(new HistoryQuery()));

        Assert.True(Execute(second, "SELECT 'after';")); // must use the new key, not the one it knew
        Assert.Equal("SELECT 'after';", Assert.Single(first.Search(new HistoryQuery())).FirstLine);
        Assert.Equal("SELECT 'after';", Assert.Single(Store().Search(new HistoryQuery())).FirstLine); // one that never knew the old key
    }

    [Fact]
    public void DeletedIds_AreNotUsedAgain()
    {
        var store = Store();
        Execute(store, "SELECT 1;");
        Execute(store, "SELECT 2;");
        var last = store.Search(new HistoryQuery())[0].Id;

        store.Delete(last);
        Execute(store, "SELECT 3;");
        Assert.Equal(last + 1, store.Search(new HistoryQuery())[0].Id);

        store.DeleteAll();
        Execute(store, "SELECT 4;");
        Assert.Equal(last + 2, store.Search(new HistoryQuery())[0].Id);
    }

    [Fact]
    public void Deleting_IsNotReportedAsDone_WhileAnotherReaderKeepsTheOldPages()
    {
        var store = Store();
        Execute(store, "SELECT 1;");
        using (var reader = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            reader.Open();
            using var transaction = reader.BeginTransaction(deferred: true);
            using var command = reader.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM event;";
            command.ExecuteScalar();

            Assert.False(store.DeleteAll());
        }

        Assert.True(store.DeleteAll());
        Assert.Equal(0, new FileInfo(DatabasePath + "-wal").Length);
    }

    [Fact]
    public async Task SeveralProcesses_CanStartAndRecordAtOnce()
    {
        var stores = Enumerable.Range(0, 4).Select(_ => Store()).ToList();
        await Task.WhenAll(stores.Select((store, s) => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++)
            {
                Assert.True(Execute(store, $"SELECT {s}, {i};"));
            }
        }, TestContext.Current.CancellationToken)));

        Assert.Equal(100, Store().Search(new HistoryQuery { Limit = 1000 }).Length);
    }

    // ───────────────────────────── damage ─────────────────────────────

    [Fact]
    public void ADamagedFile_IsSetAside_AndANewOneStarts()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        File.WriteAllText(DatabasePath, new string('x', 8192));
        var store = Store();

        Assert.True(Execute(store, "SELECT 1;"));
        Assert.Single(store.Search(new HistoryQuery()));
        Assert.Single(SetAside());
        Assert.Contains("set aside", store.Status.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void DamageFoundWhileSearching_SetsTheFileAside_RatherThanThrowing()
    {
        var store = Store();
        for (var i = 0; i < 400; i++)
        {
            Execute(store, $"SELECT {i}, '{Convert.ToHexString(RandomNumberGenerator.GetBytes(300))}';");
        }

        CloseAll();
        using (var file = File.OpenWrite(DatabasePath))
        {
            file.Position = 16 * 4096; // past the schema, the roots and the key
            file.Write(Enumerable.Repeat((byte)0xEE, (int)(file.Length - file.Position)).ToArray());
        }

        var damaged = Store();
        Assert.Empty(damaged.Search(new HistoryQuery()));
        Assert.Single(SetAside());
        Assert.True(Execute(damaged, "SELECT 'after';"));
    }

    [Fact]
    public void AKeyThatCannotBeUnlocked_SetsTheFileAside_KeepingOnlyTheLatest_AndDeleteAllRemovesIt()
    {
        Execute(Store(), "SELECT 'lost';");
        CloseAll();
        _protector.Refuse = true;
        Execute(Store(), "SELECT 'lost again';");
        CloseAll();
        Wait(minutes: 1);
        _protector.Refuse = true;
        var store = Store();
        Execute(store, "SELECT 'new';");

        Assert.Equal("SELECT 'new';", Assert.Single(store.Search(new HistoryQuery())).FirstLine);
        Assert.Single(SetAside());

        store.DeleteAll();
        Assert.Empty(SetAside());
    }

    [Fact]
    public void AFileFromANewerVersion_IsLeftAlone()
    {
        Execute(Store(), "SELECT 1;");
        CloseAll();
        Scalar("PRAGMA user_version = 99");
        var before = File.ReadAllBytes(DatabasePath);
        var store = Store();

        Assert.False(Execute(store, "SELECT 2;"));
        Assert.Equal("history.db was written by a newer version", store.Status.OffReason);
        Assert.False(store.Delete(1)); // never reported as deleted when it is still there
        Assert.Null(store.DeleteServer("dev-sql"));
        Assert.False(store.DeleteAll());
        CloseAll();
        Assert.Equal(before, File.ReadAllBytes(DatabasePath));
        Assert.Empty(SetAside());
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private HistoryStore Store()
    {
        var store = new HistoryStore(DatabasePath, () => _settings, _protector, _log.Enqueue, _clock);
        _stores.Add(store);
        return store;
    }

    private void CloseAll() => _stores.ForEach(s => s.Dispose());

    private static bool Execute(HistoryStore store, string sql) => Record(store, HistoryEventKind.Executed, sql, connection: Dev);

    private static bool Record(
        HistoryStore store, HistoryEventKind kind, string sql, string window = "w1", string name = "q.sql", HistoryConnection? connection = null, bool unsaved = false) =>
        store.Record(new HistoryCapture(kind, window, name, sql, connection) { IsUnsaved = unsaved });

    private void Wait(int minutes) => _clock.Now += TimeSpan.FromMinutes(minutes);

    private static HistorySettings Settings(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return HistorySettings.Read(stream);
    }

    private string[] SetAside() => Directory.GetFiles(Path.GetDirectoryName(DatabasePath)!, "history.unreadable-*.db");

    private List<byte[]> Files()
    {
        var files = new List<byte[]>();
        foreach (var path in Directory.GetFiles(Path.GetDirectoryName(DatabasePath)!))
        {
            if (path.EndsWith("-shm", StringComparison.Ordinal))
            {
                continue; // an index of the log's pages, locked while open
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            files.Add(bytes);
        }

        Assert.NotEmpty(files);
        return files;
    }

    private void AssertNotInFiles(string marker)
    {
        foreach (var bytes in Files())
        {
            Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) < 0);
            Assert.True(bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(marker)) < 0);
        }
    }

    private int Scalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // constants of these tests
        command.CommandText = sql;
#pragma warning restore CA2100
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Stands in for DPAPI, so the tests run on every platform. <see cref="Refuse"/> fails the next unlock.</summary>
    private sealed class FakeProtector : IKeyProtector
    {
        public byte[]? LastKey { get; private set; }

        public bool Refuse { get; set; }

        public byte[] Protect(byte[] key)
        {
            LastKey = [.. key];
            return Flip(key);
        }

        public byte[] Unprotect(byte[] wrapped)
        {
            if (Refuse)
            {
                Refuse = false;
                throw new CryptographicException("refused");
            }

            return Flip(wrapped);
        }

        private static byte[] Flip(byte[] bytes) => [.. bytes.Select(b => (byte)(b ^ 0x5A))];
    }
}
