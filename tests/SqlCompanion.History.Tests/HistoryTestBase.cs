using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace SqlCompanion.History.Tests;

/// <summary>A store in its own directory, a clock the test moves, and hosts the test ends.</summary>
public abstract class HistoryTestBase : IDisposable
{
    protected const string Host = "ssms-1";
    private readonly string _directory = Directory.CreateTempSubdirectory("sqlc-history-").FullName;

    protected ConcurrentQueue<string> Log { get; } = new();

    protected ManualClock Clock { get; } = new();

    protected ISet<string> EndedHosts { get; } = new HashSet<string>();

    protected string StorePath => Path.Combine(_directory, "nested", "history.db");

    protected string DirectoryPath => _directory;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected HistoryStore Store(int busySeconds = 10) => new(StorePath, Log.Enqueue, Clock, h => !EndedHosts.Contains(h), busySeconds);

    protected static HistorySave Query(string text, long? tab = null, string name = "SQLQuery1.sql", string? server = "prod", string? database = "Shop", string host = Host, bool temporary = true) =>
        new(tab, "file:///temp/" + name, new HistoryDocument(name, "/temp/" + name), temporary, host, server, database, text);

    protected HistoryResults Find(HistoryStore store, string query = "", int limit = 100)
    {
        var filter = HistoryFilter.Parse(query, Clock, out var problem);
        Assert.Null(problem);
        return store.Search(filter, limit, Ct);
    }

    protected static string[] Texts(HistoryStore store, long tab) => [.. store.GetVersions(tab).Select(v => store.GetText(v.VersionId)!)];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
        GC.SuppressFinalize(this);
    }
}

public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;

    /// <summary>Tests fire the recorder's timer themselves.</summary>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Tick = () => callback(state);
        return new NoTimer();
    }

    public Action Tick { get; private set; } = () => { };

    private sealed class NoTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
