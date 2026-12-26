using System.Text;
using Microsoft.Data.Sqlite;

namespace SqlCompanion.History.Tests;

/// <summary>HIS-001, HIS-002, HIS-004, HIS-007: versions, tab identity, search, protection, limits and damage.</summary>
public sealed class HistoryStoreTests : HistoryTestBase
{
    private const string Long = "SELECT o.OrderId, o.Total, c.Name FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.CustomerId = o.CustomerId";

    [Fact]
    public void ClosedUnsavedQuery_IsFoundByAnotherProcess_WithItsCompleteText()
    {
        var text = Long + "\r\nWHERE c.Name = N'Ünïcode 🎄';\r\n";
        var store = Store();
        var tab = store.Save(Query(text));
        store.Close(tab!.Value);

        var again = Store();
        var entry = Assert.Single(Find(again).Entries);
        Assert.Equal((tab, "SQLQuery1.sql", "prod", "Shop", true, 1, Clock.GetUtcNow()),
            (entry.TabId, entry.Document.Title, entry.Server, entry.Database, entry.IsClosed, entry.Versions, entry.SavedAt));
        Assert.Equal(text, again.GetText(entry.VersionId));
    }

    [Fact]
    public void SmallEdits_UpdateTheVersionInPlace_UntilTheInterval()
    {
        var store = Store();
        var tab = store.Save(Query(Long));
        Clock.Advance(TimeSpan.FromMinutes(4));
        store.Save(Query(Long + " WHERE 1", tab));
        Assert.Equal([Long + " WHERE 1"], Texts(store, tab!.Value));

        Clock.Advance(TimeSpan.FromMinutes(1));
        store.Save(Query(Long + " WHERE 1 = 1", tab));
        Assert.Equal([Long + " WHERE 1 = 1", Long + " WHERE 1"], Texts(store, tab.Value));
    }

    [Fact]
    public void ReplacingTheText_KeepsWhatWasThere()
    {
        var store = Store();
        var tab = store.Save(Query(Long));
        store.Save(Query("SELECT 1", tab));

        Assert.Equal(["SELECT 1", Long], Texts(store, tab!.Value));
    }

    [Theory]
    [InlineData("SELECT a FROM t", "SELECT a, b FROM t WHERE c = 1", false)] // only additions
    [InlineData("SELECT a, b, c FROM t", "SELECT a FROM t", false)] // a small removal
    [InlineData("SELECT a, b, c FROM t", "S", true)]
    [InlineData("aaaa", "aa", true)] // half
    [InlineData("SELECT a   ", "SELECT a", false)] // blanks do not count
    public void StartsNewVersion_WhenMuchIsRemoved(string before, string after, bool expected) =>
        Assert.Equal(expected, HistoryStore.StartsNewVersion(before, after, TimeSpan.Zero));

    [Fact]
    public void StartsNewVersion_WhenAPassageIsRemovedFromALongScript()
    {
        var rest = new string('x', 5000);
        Assert.True(HistoryStore.StartsNewVersion(rest + new string('y', 200) + rest, rest + rest, TimeSpan.Zero));
        Assert.False(HistoryStore.StartsNewVersion(rest + new string('y', 199) + rest, rest + rest, TimeSpan.Zero));
    }

    [Fact]
    public void AnotherUnsavedQueryWithTheSameName_IsAnotherTab()
    {
        var store = Store();
        var first = store.Save(Query("SELECT 1"));
        store.Close(first!.Value);
        var second = store.Save(Query("SELECT 2"));

        Assert.NotEqual(first, second);
        Assert.Equal(["SELECT 2", "SELECT 1"], Find(store).Entries.Select(e => store.GetText(e.VersionId)));
    }

    [Fact]
    public void ReopenedUnsavedQuery_ContinuesItsTab_AndTheOldVersionStays()
    {
        var store = Store();
        var first = store.Save(Query(Long));
        store.Close(first!.Value);

        var again = store.Save(Query(Long, name: "SQLQuery7.sql"));
        Assert.Equal(first, again);
        store.Save(Query(Long + " x", again, "SQLQuery7.sql"));

        var entry = Assert.Single(Find(store).Entries);
        Assert.Equal(("SQLQuery7.sql", false), (entry.Document.Title, entry.IsClosed));
    }

    [Fact]
    public void OpenUnsavedQueryWithTheSameText_IsNotTakenOver()
    {
        var store = Store();
        Assert.NotEqual(store.Save(Query(Long)), store.Save(Query(Long, name: "SQLQuery2.sql")));
    }

    [Fact]
    public void SavedFile_ContinuesItsTab_WithANewVersionWhenItChanged()
    {
        var store = Store();
        var tab = store.Save(Query("SELECT 1 AS a", name: "report.sql", temporary: false));
        store.Close(tab!.Value);

        Assert.Equal(tab, store.Save(Query("SELECT 1 AS a, 2", name: "report.sql", temporary: false)));
        Assert.Equal(["SELECT 1 AS a, 2", "SELECT 1 AS a"], Texts(store, tab.Value));

        store.Close(tab.Value);
        store.Save(Query("SELECT 1 AS a, 2", name: "report.sql", temporary: false)); // opened without a change
        Assert.Equal(2, Texts(store, tab.Value).Length);
    }

    [Fact]
    public void SameFileOpenInTwoHosts_IsTwoTabs()
    {
        var store = Store();
        Assert.NotEqual(
            store.Save(Query("SELECT 1", name: "report.sql", temporary: false)),
            store.Save(Query("SELECT 1", name: "report.sql", temporary: false, host: "ssms-2")));
    }

    [Fact]
    public void EngineRestartUnderTheSameHost_ContinuesTheOpenTab()
    {
        var tab = Store().Save(Query("SELECT 1"));
        Assert.Equal(tab, Store().Save(Query("SELECT 1, 2")));
    }

    [Fact]
    public void HostThatEnded_LeavesClosedTabs()
    {
        var store = Store();
        store.Save(Query("SELECT 1"));
        Assert.False(Assert.Single(Find(store).Entries).IsClosed);

        EndedHosts.Add(Host); // crashed: no window was reported closed
        Assert.True(Assert.Single(Find(store).Entries).IsClosed);
    }

    [Fact]
    public void ConnectionChange_StartsAVersion_SoBothServersAreFound()
    {
        var store = Store();
        var tab = store.Save(Query("SELECT 1", server: null, database: null));
        store.Save(Query("SELECT 1", tab));
        Assert.Single(store.GetVersions(tab!.Value)); // now known, not changed
        store.Save(Query("SELECT 1", tab, server: "test"));

        Assert.Equal(["test", "prod"], store.GetVersions(tab.Value).Select(v => v.Server));
        Assert.Equal("prod", Assert.Single(Find(store, "server:PROD").Entries).Server);
        Assert.Equal("test", Assert.Single(Find(store, "server:tes").Entries).Server);
    }

    [Fact]
    public void Search_CombinesTextServerDatabaseFileAndDate()
    {
        var store = Store();
        store.Save(Query("SELECT * FROM dbo.Orders WHERE Total > 5", name: "a.sql", database: "Shop"));
        Clock.Advance(TimeSpan.FromDays(3));
        store.Save(Query("DELETE dbo.orders", name: "b.sql", database: "Archive"));

        string[] Files(string query) => [.. Find(store, query).Entries.Select(e => e.Document.Title)];
        Assert.Equal(["b.sql", "a.sql"], Files("ORDERS"));
        Assert.Equal(["a.sql"], Files("total orders"));
        Assert.Equal(["a.sql"], Files("\"from dbo.orders\""));
        Assert.Empty(Files("\"orders from\""));
        Assert.Equal(["b.sql"], Files("db:arch"));
        Assert.Equal(["a.sql"], Files("file:a.sql orders"));
        Assert.Equal(["b.sql"], Files("after:yesterday"));
        Assert.Equal(["a.sql"], Files("before:2026-12-29"));
        Assert.Equal(["b.sql"], Files("after:2026-12-29"));
        Assert.Empty(Files("nothing"));
    }

    [Fact]
    public void Search_FindsAnOlderVersion_AndSaysWhenThereIsMore()
    {
        var store = Store();
        var tab = store.Save(Query("SELECT Forgotten FROM dbo.Orders"));
        store.Save(Query("SELECT 1", tab));
        store.Save(Query("SELECT 2", name: "other.sql"));

        var entry = Assert.Single(Find(store, "forgotten").Entries);
        Assert.Equal(("SELECT Forgotten FROM dbo.Orders", 2), (store.GetText(entry.VersionId), entry.Versions));
        Assert.True(Find(store, limit: 1).IsTruncated);
        Assert.False(Find(store, limit: 2).IsTruncated);
    }

    [Theory]
    [InlineData("\n-- note\n/* x */\nSELECT 1\nFROM t", "", "SELECT 1")]
    [InlineData("SELECT 1\nFROM dbo.Orders", "orders", "FROM dbo.Orders")]
    [InlineData("-- only a note", "", "-- only a note")]
    [InlineData("SELECT 1", "file-name-term", "SELECT 1")]
    public void Summary_IsTheLineThatSaysMost(string text, string term, string expected) =>
        Assert.Equal(expected, HistoryStore.Summarise(text, term.Length == 0 ? [] : [term]));

    [Fact]
    public void Files_HoldNoReadableSqlOrNames()
    {
        var store = Store();
        store.Save(Query("SELECT 'SecretLiteral' FROM dbo.SecretTable", name: "SecretFile.sql", server: "SecretServer", database: "SecretDatabase"));

        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(StorePath)!))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            Assert.DoesNotContain("Secret", Encoding.UTF8.GetString(bytes), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Secret", Encoding.Unicode.GetString(bytes), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Delete_RemovesOneTabOrEverything_AndGivesBackTheSpace()
    {
        var store = Store();
        var random = new Random(1);
        var big = string.Concat(Enumerable.Range(0, 200_000).Select(_ => (char)random.Next(33, 126)));
        var tab = store.Save(Query(big));
        store.Save(Query("SELECT 2", name: "b.sql"));
        var before = new FileInfo(StorePath).Length + new FileInfo(StorePath + "-wal").Length;

        Assert.True(store.Delete(tab));
        Assert.Equal("b.sql", Assert.Single(Find(store).Entries).Document.Title);
        Assert.InRange(new FileInfo(StorePath).Length, 0, before / 3);
        Assert.Equal(0, new FileInfo(StorePath + "-wal").Length);

        Assert.True(store.Delete(null));
        Assert.Empty(Find(store).Entries);
        Assert.NotNull(store.Save(Query("SELECT 3", tab))); // the window is still open and edited again
        Assert.Single(Find(store).Entries);
    }

    [Fact]
    public void Prune_DeletesOldVersions_ButNeverAnOpenTabsNewest()
    {
        var store = Store();
        var open = store.Save(Query("SELECT 1"));
        store.Close(store.Save(Query("SELECT 2", name: "closed.sql"))!.Value);
        Clock.Advance(TimeSpan.FromDays(89));
        store.Prune(HistoryOptions.Default);
        Assert.Equal(2, Find(store).Entries.Count);

        Clock.Advance(TimeSpan.FromDays(2));
        store.Prune(HistoryOptions.Default);
        Assert.Equal(open, Assert.Single(Find(store).Entries).TabId);
    }

    [Fact]
    public void Prune_OverTheSize_DeletesTheOldestFirst()
    {
        var store = Store();
        var random = new Random(1);
        for (var i = 0; i < 6; i++)
        {
            var text = string.Concat(Enumerable.Range(0, 300_000).Select(_ => (char)random.Next(33, 126))); // about 0.25 MB each
            store.Close(store.Save(Query(text, name: $"{i}.sql"))!.Value);
            Clock.Advance(TimeSpan.FromMinutes(1));
        }

        store.Prune(HistoryOptions.Default with { MaxMegabytes = 1 });
        var left = Find(store).Entries.Select(e => e.Document.Title).ToArray();
        Assert.InRange(left.Length, 2, 4);
        Assert.Equal(Enumerable.Range(0, left.Length).Select(i => $"{5 - i}.sql"), left);
    }

    [Fact]
    public void DamagedFile_IsKeptUnderAnotherName_AndHistoryGoesOn()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        File.WriteAllText(StorePath, new string('x', 5000));
        var store = Store();

        Assert.NotNull(store.Save(Query("SELECT 1")));
        var kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(StorePath)!, "*.damaged-*"));
        Assert.Equal(new string('x', 5000), File.ReadAllText(kept));
    }

    [Fact]
    public void KeyThatCannotBeRead_SetsTheFileAside()
    {
        Store().Save(Query("SELECT 1"));
        using (var connection = new SqliteConnection($"Data Source={StorePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM setting";
            command.ExecuteNonQuery();
        }

        Assert.NotNull(Store().Save(Query("SELECT 2")));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(StorePath)!, "history.db.unreadable-*"), f => !f.EndsWith("-wal", StringComparison.Ordinal) && !f.EndsWith("-shm", StringComparison.Ordinal));
    }

    [Fact]
    public void DamagedVersion_IsSkipped_AndTheRestIsFound()
    {
        var store = Store();
        store.Save(Query("SELECT 1"));
        store.Save(Query("SELECT 2", name: "good.sql"));
        using (var connection = new SqliteConnection($"Data Source={StorePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE version SET text = x'00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff' WHERE id = 1";
            command.ExecuteNonQuery();
        }

        Assert.Equal("good.sql", Assert.Single(Find(store).Entries).Document.Title);
        Assert.Null(store.GetText(1));
    }

    [Fact]
    public void FileOfANewerVersion_IsLeftUnchanged_AndTheSearchSaysWhy()
    {
        Store().Save(Query("SELECT 1"));
        using (var connection = new SqliteConnection($"Data Source={StorePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 99";
            command.ExecuteNonQuery();
        }

        var store = Store();
        Assert.Null(store.Save(Query("SELECT 2")));
        Assert.Contains("newer version", Find(store).Problem, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(StorePath)!, "*.db"));
    }

    [Fact]
    public async Task SeveralProcesses_ShareTheFile()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(p => Task.Run(
            () =>
            {
                var store = Store(); // its own connections and key, opened at the same moment
                for (var i = 0; i < 20; i++)
                {
                    Assert.NotNull(store.Save(Query($"SELECT {p}, {i}", name: $"{p}-{i}.sql", host: $"ssms-{p}")));
                }
            }, Ct)));

        Assert.Equal(80, Find(Store()).Entries.Count);
    }

    [Fact]
    public void Log_NamesNothing()
    {
        DamagedVersion_IsSkipped_AndTheRestIsFound();
        Store().Prune(new HistoryOptions(true, 1, 1));

        Assert.NotEmpty(Log);
        Assert.All(Log, l =>
        {
            foreach (var name in new[] { "SELECT", "prod", "Shop", "good", "SQLQuery", DirectoryPath })
            {
                Assert.DoesNotContain(name, l, StringComparison.OrdinalIgnoreCase);
            }
        });
    }
}
