namespace SqlCompanion.History.Tests;

/// <summary>HIS-001: when a window is saved; the settings; the search box's syntax; host identity.</summary>
public sealed class HistoryRecorderTests : HistoryTestBase
{
    private const string Uri = "file:///windows/SQLQuery1.sql";
    private HistoryOptions _options = HistoryOptions.Default;

    private HistoryRecorder Recorder(HistoryStore store) => new(store, () => _options, Log.Enqueue, Clock, "/windows");

    private async Task Pass(HistoryRecorder recorder, double seconds)
    {
        await recorder.SettleAsync();
        Clock.Advance(TimeSpan.FromSeconds(seconds));
        Clock.Tick();
        await recorder.SettleAsync();
    }

    [Fact]
    public async Task Typing_IsSavedAfterAPause()
    {
        var store = Store();
        using var recorder = Recorder(store);
        recorder.Changed(Uri, "SELECT 1");
        await Pass(recorder, 1.5);
        Assert.Empty(Find(store).Entries);

        await Pass(recorder, 0.5);
        Assert.Equal("SELECT 1", store.GetText(Assert.Single(Find(store).Entries).VersionId));
    }

    [Fact]
    public async Task ContinuousTyping_IsSavedAtTheLatestAfterTenSeconds()
    {
        var store = Store();
        using var recorder = Recorder(store);
        for (var i = 0; i < 10; i++)
        {
            recorder.Changed(Uri, "SELECT " + i);
            await Pass(recorder, 1);
        }

        Assert.Equal("SELECT 9", store.GetText(Assert.Single(Find(store).Entries).VersionId));
    }

    [Fact]
    public async Task Closing_SavesAtOnce()
    {
        var store = Store();
        using var recorder = Recorder(store);
        recorder.Changed(Uri, "SELECT 1");
        recorder.Connected(Uri, "prod", "Shop");
        recorder.Closed(Uri);
        await recorder.SettleAsync();

        var entry = Assert.Single(Find(store).Entries);
        Assert.Equal((true, "prod", "Shop", "SQLQuery1.sql"), (entry.IsClosed, entry.Server, entry.Database, entry.Document.Title));
    }

    [Fact]
    public async Task ClearingAWindowBeforeClosingIt_KeepsWhatWasInIt()
    {
        var store = Store();
        using var recorder = Recorder(store);
        recorder.Changed(Uri, "SELECT 1");
        await Pass(recorder, 2);
        recorder.Changed(Uri, "  \r\n");
        recorder.Closed(Uri);
        await recorder.SettleAsync();

        var entry = Assert.Single(Find(store).Entries);
        Assert.Equal(("SELECT 1", true), (store.GetText(entry.VersionId), entry.IsClosed));
    }

    [Fact]
    public void Disposing_SavesWhatIsPending_AndLeavesTheTabOpen()
    {
        var store = new HistoryStore(StorePath, Log.Enqueue, Clock); // the host is this process
        using (var recorder = Recorder(store))
        {
            recorder.SetHost(Environment.ProcessId);
            recorder.Changed(Uri, "SELECT 1");
        }

        Assert.False(Assert.Single(Find(store).Entries).IsClosed);
    }

    [Fact]
    public async Task TurnedOff_RecordsNothing_AndKeepsWhatIsThere()
    {
        var store = Store();
        using var recorder = Recorder(store);
        recorder.Changed(Uri, "SELECT 1");
        await Pass(recorder, 2);
        _options = _options with { Enabled = false };
        recorder.Changed(Uri, "SELECT 'private'");
        await Pass(recorder, 2);
        recorder.Closed(Uri);
        await recorder.SettleAsync();

        Assert.Equal("SELECT 1", store.GetText(Assert.Single(Find(store).Entries).VersionId));
        Assert.Empty(Find(store, "private").Entries);
    }

    [Fact]
    public async Task VeryLongText_IsNotRecorded()
    {
        var store = Store();
        using var recorder = Recorder(store);
        recorder.Changed(Uri, new string('x', HistoryRecorder.MaxLength + 1));
        await Pass(recorder, 2);

        Assert.Empty(Find(store).Entries);
        Assert.Contains(Log, l => l.Contains("too long", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SaveWhileAnotherProcessHoldsTheFile_IsTriedAgain()
    {
        var store = Store(busySeconds: 1);
        Assert.Empty(Find(store).Entries); // created
        using var recorder = Recorder(store);
        using (var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={StorePath}"))
        {
            other.Open();
            using var transaction = other.BeginTransaction(deferred: false);
            recorder.Changed(Uri, "SELECT 1");
            await Pass(recorder, 2);
        }

        Assert.Contains(Log, l => l.StartsWith("History: save failed (SQLite 5)", StringComparison.Ordinal));
        Assert.Empty(Find(store).Entries);
        await Pass(recorder, 10);
        Assert.Single(Find(store).Entries);
    }

    [Fact]
    public async Task StoreThatCannotBeCreated_SaysSoInTheSearch()
    {
        File.WriteAllText(Path.Combine(DirectoryPath, "nested"), "a file where the directory belongs");
        var blocked = Store();
        using var recorder = Recorder(blocked);
        recorder.Changed(Uri, "SELECT 1");
        await Pass(recorder, 2);

        Assert.Contains("could not be opened", Find(blocked).Problem, StringComparison.Ordinal);
        Assert.Contains(Log, l => l.StartsWith("History: off", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FileOutsideTheTemporaryDirectory_ContinuesItsTab()
    {
        var store = Store();
        using var recorder = Recorder(store);
        foreach (var text in new[] { "SELECT 1 AS a", "SELECT 1 AS a, 2" })
        {
            recorder.Changed("file:///work/report.sql", text);
            recorder.Closed("file:///work/report.sql");
        }

        await recorder.SettleAsync();
        Assert.Equal(2, Assert.Single(Find(store).Entries).Versions);
    }

    [Theory]
    [InlineData("""{ "enabled": false }""", false, 90, 200)]
    [InlineData("""{ "days": 7, /* note */ "maxMegabytes": 50, }""", true, 7, 50)]
    [InlineData("""{ "enabled": fals""", false, 90, 200)] // may be the file that turned it off
    [InlineData("""{ "days": 0 }""", false, 90, 200)]
    public void Settings_AreRead_AndABrokenFileTurnsRecordingOff(string json, bool enabled, int days, int megabytes)
    {
        var path = Path.Combine(DirectoryPath, "history.json");
        Assert.Equal(HistoryOptions.Default, new HistorySettings(path).Current);
        File.WriteAllText(path, json);

        Assert.Equal(new HistoryOptions(enabled, days, megabytes), new HistorySettings(path, Log.Enqueue).Current);
    }

    [Theory]
    [InlineData("after:soon")]
    [InlineData("before:2026-13-01")]
    [InlineData("after:d")]
    public void Filter_ExplainsADateItCannotRead(string query)
    {
        HistoryFilter.Parse(query, Clock, out var problem);
        Assert.Contains("is not a date", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Filter_ReadsFieldsQuotesAndRelativeDates()
    {
        var filter = HistoryFilter.Parse("one \"two three\" Server:\"my server\" db:x after:7d before:today server: \"open", Clock, out var problem);

        Assert.Null(problem);
        Assert.Equal(["one", "two three", "open"], filter.Terms);
        Assert.Equal(("my server", "x"), (filter.Server, filter.Database));
        Assert.Equal((new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero)), (filter.After!.Value, filter.Before!.Value));
    }

    [Fact]
    public void Host_IsRunningWhileItsProcessIs()
    {
        Assert.True(HistoryHost.IsRunning(HistoryHost.Identify(Environment.ProcessId)));
        Assert.True(HistoryHost.IsRunning(HistoryHost.Identify(null)));
        Assert.False(HistoryHost.IsRunning($"{Environment.ProcessId}:1")); // the id was used again
        Assert.False(HistoryHost.IsRunning("999999999:1"));
        Assert.False(HistoryHost.IsRunning("nonsense"));
    }
}
