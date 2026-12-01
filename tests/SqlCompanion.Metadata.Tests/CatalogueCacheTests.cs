using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Metadata.Tests;

public sealed class CatalogueCacheTests : IDisposable
{
    private static readonly ConnectionKey Key = new("srv", "db");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly FakeProvider _provider = new();
    private readonly ManualTime _time = new();
    private readonly CatalogueCache _cache;
    private readonly ConcurrentQueue<CatalogueSnapshot> _published = new();

    public CatalogueCacheTests()
    {
        _cache = new CatalogueCache(_provider, new CatalogueCacheOptions(TimeSpan.FromSeconds(5)), _time);
        _cache.Updated += _published.Enqueue;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FirstLoad_PublishesObjectsThenTheCompleteSnapshot()
    {
        var snapshot = await _cache.EnsureFreshAsync(Key, Ct);

        Assert.Equal(CatalogueCompleteness.Complete, snapshot!.Completeness);
        Assert.Equal([CatalogueCompleteness.ObjectsOnly, CatalogueCompleteness.Complete], _published.Select(p => p.Completeness));
        Assert.Same(snapshot, _cache.TryGet(Key));
    }

    [Fact]
    public async Task ConcurrentCallers_ShareOneLoad()
    {
        _provider.Gate = new TaskCompletionSource();
        var callers = Enumerable.Range(0, 5).Select(_ => _cache.EnsureFreshAsync(Key, Ct)).ToList();

        _provider.Gate.SetResult();
        var results = await Task.WhenAll(callers).WaitAsync(Wait, Ct);

        Assert.Equal(1, _provider.Loads);
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    [Fact]
    public async Task WithinTheProbeInterval_NothingIsProbed_AfterItAnUnchangedTokenDoesNotReload()
    {
        await _cache.EnsureFreshAsync(Key, Ct);
        var probes = _provider.Probes;

        await _cache.EnsureFreshAsync(Key, Ct);
        Assert.Equal(probes, _provider.Probes);

        _time.Advance(TimeSpan.FromSeconds(6));
        await _cache.EnsureFreshAsync(Key, Ct);
        Assert.Equal(probes + 1, _provider.Probes);
        Assert.Equal(1, _provider.Loads);
    }

    [Fact]
    public async Task ChangedToken_Reloads_AndKeepsServingTheCompleteSnapshotMeanwhile()
    {
        var first = await _cache.EnsureFreshAsync(Key, Ct);
        _provider.Token = "t2";
        _provider.Gate = new TaskCompletionSource();
        _time.Advance(TimeSpan.FromSeconds(6));

        var reload = _cache.EnsureFreshAsync(Key, Ct);
        await _provider.ObjectsYielded.Task.WaitAsync(Wait, Ct);

        Assert.Same(first, _cache.TryGet(Key)); // never downgraded to the new objects-only snapshot
        Assert.True(_cache.GetStatus(Key).Loading);

        _provider.Gate.SetResult();
        var second = await reload.WaitAsync(Wait, Ct);
        Assert.Equal("t2", second!.StalenessToken);
        Assert.Equal(CatalogueCompleteness.Complete, second.Completeness);
        Assert.Same(second, _cache.TryGet(Key));
    }

    [Fact]
    public async Task FailedReload_KeepsThePreviousSnapshot_RecordsTheError_AndRetriesAfterTheInterval()
    {
        var first = await _cache.EnsureFreshAsync(Key, Ct);
        _provider.Token = "t2";
        _provider.FailWith = new InvalidOperationException("network down");
        _time.Advance(TimeSpan.FromSeconds(6));

        var afterFailure = await _cache.EnsureFreshAsync(Key, Ct);

        Assert.Same(first, afterFailure);
        Assert.Contains("network down", _cache.GetStatus(Key).LastError, StringComparison.Ordinal);

        _provider.FailWith = null;
        var loads = _provider.Loads;
        Assert.Same(first, await _cache.EnsureFreshAsync(Key, Ct)); // backing off: no immediate retry
        Assert.Equal(loads, _provider.Loads);

        _time.Advance(TimeSpan.FromSeconds(6));
        var recovered = await _cache.EnsureFreshAsync(Key, Ct);
        Assert.Equal("t2", recovered!.StalenessToken);
        Assert.Null(_cache.GetStatus(Key).LastError);
    }

    [Fact]
    public async Task FailedFirstLoad_KeepsTheNamesItGot_AndRetriesAfterTheInterval_NotOnEveryCall()
    {
        _provider.FailWith = new InvalidOperationException("login failed");

        // The failure came after object names were read: they stay usable while columns are retried later.
        Assert.Equal(CatalogueCompleteness.ObjectsOnly, (await _cache.EnsureFreshAsync(Key, Ct))!.Completeness);
        Assert.Equal(CatalogueCompleteness.ObjectsOnly, (await _cache.EnsureFreshAsync(Key, Ct))!.Completeness);
        Assert.Equal(1, _provider.Loads);

        _provider.FailWith = null;
        _time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(CatalogueCompleteness.Complete, (await _cache.EnsureFreshAsync(Key, Ct))!.Completeness);
        Assert.Equal(2, _provider.Loads);
    }

    [Fact]
    public async Task CallerCancellation_StopsOnlyThatCallersWait()
    {
        _provider.Gate = new TaskCompletionSource();
        using var impatient = new CancellationTokenSource();
        var cancelled = _cache.EnsureFreshAsync(Key, impatient.Token);
        var patient = _cache.EnsureFreshAsync(Key, Ct);

        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        _provider.Gate.SetResult();
        Assert.Equal(CatalogueCompleteness.Complete, (await patient.WaitAsync(Wait, Ct))!.Completeness);
        Assert.Equal(1, _provider.Loads);
    }

    [Fact]
    public async Task Refresh_ReloadsWithoutConsultingTheToken()
    {
        await _cache.EnsureFreshAsync(Key, Ct);
        var probes = _provider.Probes;

        await _cache.RefreshAsync(Key, Ct);

        Assert.Equal(2, _provider.Loads);
        Assert.Equal(probes, _provider.Probes);
    }

    [Fact]
    public async Task Databases_AreCachedIndependently()
    {
        var other = new ConnectionKey("SRV", "other");

        await _cache.EnsureFreshAsync(Key, Ct);
        await _cache.EnsureFreshAsync(other, Ct);

        Assert.Equal(2, _provider.Loads);
        Assert.Same(_cache.TryGet(Key), _cache.TryGet(new ConnectionKey("SRV", "DB"))); // keys ignore case
        Assert.Null(_cache.TryGet(new ConnectionKey("srv", "missing")));
    }

    // ───────────────────────────── with a durable store ─────────────────────────────

    [Fact]
    public async Task StoredSnapshot_IsServedFirst_AndAMatchingTokenVerifiesIt_WithoutAReload()
    {
        var store = new FakeStore { Stored = Stored("t1") };
        using var cache = CacheWith(store);

        var snapshot = await cache.EnsureFreshAsync(Key, Ct);

        Assert.Equal([false, true], _published.Select(p => p.IsVerified)); // served from disk, then confirmed
        Assert.True(snapshot!.IsVerified);
        Assert.Equal(0, _provider.Loads);
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task ChangedToken_Reloads_ServingTheStoredSnapshotMeanwhile_AndSavesTheNewOne()
    {
        var store = new FakeStore { Stored = Stored("old") };
        using var cache = CacheWith(store);
        _provider.Gate = new TaskCompletionSource();

        var load = cache.EnsureFreshAsync(Key, Ct);
        await _provider.ObjectsYielded.Task.WaitAsync(Wait, Ct);
        Assert.Equal("old", cache.TryGet(Key)!.StalenessToken); // the stored complete snapshot, not the new names-only one
        Assert.Equal(CatalogueCompleteness.Complete, cache.TryGet(Key)!.Completeness);

        _provider.Gate.SetResult();
        var reloaded = await load.WaitAsync(Wait, Ct);
        Assert.Equal(("t1", true), (reloaded!.StalenessToken, reloaded.IsVerified));
        Assert.Equal(1, store.Saves);
        Assert.Equal("t1", store.Stored!.StalenessToken);
    }

    [Fact]
    public async Task UnreachableServer_KeepsServingTheStoredSnapshot_Unverified()
    {
        var store = new FakeStore { Stored = Stored("t1") };
        using var cache = CacheWith(store);
        _provider.ProbeFailWith = new InvalidOperationException("network down");

        var snapshot = await cache.EnsureFreshAsync(Key, Ct);

        Assert.Equal(("t1", false), (snapshot!.StalenessToken, snapshot.IsVerified));
        Assert.Contains("network down", cache.GetStatus(Key).LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheStore_IsReadOncePerDatabase_AndSavedOnlyAfterACompleteLoad()
    {
        var store = new FakeStore();
        using var cache = CacheWith(store);

        await cache.EnsureFreshAsync(Key, Ct);
        _time.Advance(TimeSpan.FromSeconds(6));
        _provider.Token = "t2";
        await cache.EnsureFreshAsync(Key, Ct);

        Assert.Equal(1, store.Loads);
        Assert.Equal(2, store.Saves); // two complete loads (t1, then t2)

        _provider.FailWith = new InvalidOperationException("columns failed");
        _time.Advance(TimeSpan.FromSeconds(6));
        _provider.Token = "t3";
        await cache.EnsureFreshAsync(Key, Ct);
        Assert.Equal(2, store.Saves); // objects-only and failed: nothing saved
    }

    [Fact]
    public async Task AFailingStore_NeverAffectsLoading()
    {
        var store = new FakeStore { FailWith = new IOException("disk full") };
        using var cache = CacheWith(store);

        var snapshot = await cache.EnsureFreshAsync(Key, Ct);

        Assert.Equal((CatalogueCompleteness.Complete, true), (snapshot!.Completeness, snapshot.IsVerified));
        Assert.Null(cache.GetStatus(Key).LastError);
    }

    [Fact]
    public async Task AStoredSnapshotOfAnotherDatabase_IsIgnored()
    {
        using var other = CacheWith(new FakeStore { Stored = Stored("t1", new ConnectionKey("srv", "other")) });
        await other.EnsureFreshAsync(Key, Ct);
        Assert.All(_published, p => Assert.True(p.IsVerified)); // only the server's snapshots were published
    }

    public void Dispose() => _cache.Dispose();

    private CatalogueCache CacheWith(FakeStore store)
    {
        var cache = new CatalogueCache(_provider, new CatalogueCacheOptions(TimeSpan.FromSeconds(5)), _time, store);
        cache.Updated += _published.Enqueue;
        return cache;
    }

    private static CatalogueSnapshot Stored(string token, ConnectionKey? key = null) =>
        new(key ?? Key, token, DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo"], [new DbObject(1, "dbo", "t", DbObjectKind.Table)], [], [], isVerified: false);

    private sealed class FakeStore : ICatalogueStore
    {
        public CatalogueSnapshot? Stored;
        public Exception? FailWith;
        public int Loads;
        public int Saves;

        public ValueTask<CatalogueSnapshot?> LoadAsync(ConnectionKey key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Loads);
            return FailWith is { } failure ? ValueTask.FromException<CatalogueSnapshot?>(failure) : ValueTask.FromResult(Stored);
        }

        public ValueTask SaveAsync(CatalogueSnapshot snapshot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Saves);
            if (FailWith is { } failure)
            {
                return ValueTask.FromException(failure);
            }

            Stored = snapshot;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeProvider : ICatalogueProvider
    {
        private int _loads;
        private int _probes;

        public volatile string Token = "t1";
        public volatile TaskCompletionSource? Gate;
        public volatile Exception? FailWith;
        public volatile Exception? ProbeFailWith;

        public TaskCompletionSource ObjectsYielded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Loads => Volatile.Read(ref _loads);

        public int Probes => Volatile.Read(ref _probes);

        public async ValueTask<string> GetStalenessTokenAsync(ConnectionKey connection, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _probes);
            await Task.Yield();
            return ProbeFailWith is { } failure ? throw failure : Token;
        }

        public async IAsyncEnumerable<CatalogueSnapshot> LoadAsync(ConnectionKey connection, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _loads);
            var token = Token;
            yield return Snapshot(connection, token, CatalogueCompleteness.ObjectsOnly);
            ObjectsYielded.TrySetResult();
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (FailWith is { } failure)
            {
                throw failure;
            }

            yield return Snapshot(connection, token, CatalogueCompleteness.Complete);
        }

        private static CatalogueSnapshot Snapshot(ConnectionKey key, string token, CatalogueCompleteness completeness) =>
            new(key, token, DateTimeOffset.UnixEpoch, completeness, false, "dbo", ["dbo"], [new DbObject(1, "dbo", "t", DbObjectKind.Table)], [], ImmutableArray<string>.Empty);
    }
}
