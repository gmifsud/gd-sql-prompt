using System.Collections.Concurrent;

namespace SqlCompanion.Engine.Metadata;

/// <summary>Cache tuning (CMP-013).</summary>
/// <param name="MinProbeInterval">A complete snapshot is trusted for this long before the staleness token is read again.</param>
public sealed record CatalogueCacheOptions(TimeSpan MinProbeInterval)
{
    public static CatalogueCacheOptions Default { get; } = new(TimeSpan.FromSeconds(5));
}

/// <summary>State of one cached database, for status displays and diagnostics.</summary>
public sealed record CatalogueStatus(CatalogueSnapshot? Snapshot, bool Loading, DateTimeOffset? LastProbe, string? LastError);

/// <summary>
/// Connection-scoped catalogue cache (roadmap Phase 2). Readers call <see cref="TryGet"/>, which never blocks; work
/// is triggered by <see cref="EnsureFreshAsync"/> (cheap staleness probe, reload on change) and
/// <see cref="RefreshAsync"/> (manual reload).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>One load at a time per database; concurrent callers share it. A caller's cancellation only stops its own
/// wait — the shared load continues for the others.</item>
/// <item>Snapshots are immutable and replaced atomically. The objects-only snapshot is published only when there is
/// nothing better: a reload keeps serving the previous complete snapshot until the new complete one arrives.</item>
/// <item>A failed load keeps the previous snapshot and records the error. It is retried no sooner than
/// <see cref="CatalogueCacheOptions.MinProbeInterval"/> later, so an unreachable server (each attempt can wait out a
/// connection timeout) is not hammered on every keystroke.</item>
/// <item>The staleness token is read at most once per <see cref="CatalogueCacheOptions.MinProbeInterval"/> per
/// database (S3: ≈ 15 ms locally, so per-keystroke probing would be wasteful).</item>
/// </list>
/// </remarks>
public sealed class CatalogueCache : IDisposable
{
    private readonly ICatalogueProvider _provider;
    private readonly CatalogueCacheOptions _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<ConnectionKey, Entry> _entries = new();
    private readonly CancellationTokenSource _shutdown = new();

    public CatalogueCache(ICatalogueProvider provider, CatalogueCacheOptions? options = null, TimeProvider? time = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? CatalogueCacheOptions.Default;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised after a new snapshot is published (outside any lock).</summary>
    public event Action<CatalogueSnapshot>? Updated;

    /// <summary>The current snapshot, possibly objects-only or stale; null before the first load. Never blocks.</summary>
    public CatalogueSnapshot? TryGet(ConnectionKey key) =>
        _entries.TryGetValue(key, out var entry) ? Volatile.Read(ref entry.Snapshot) : null;

    public CatalogueStatus GetStatus(ConnectionKey key)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            return new CatalogueStatus(null, false, null, null);
        }

        lock (entry)
        {
            return new CatalogueStatus(entry.Snapshot, entry.Inflight is { IsCompleted: false }, entry.LastProbe, entry.LastError);
        }
    }

    /// <summary>Probes the staleness token (throttled) and reloads if it changed or nothing complete is cached.</summary>
    public Task<CatalogueSnapshot?> EnsureFreshAsync(ConnectionKey key, CancellationToken cancellationToken = default) =>
        StartOrJoin(key, force: false).WaitAsync(cancellationToken);

    /// <summary>Reloads unconditionally (manual refresh). Waits for a load already running, then reloads.</summary>
    public async Task<CatalogueSnapshot?> RefreshAsync(ConnectionKey key, CancellationToken cancellationToken = default)
    {
        var entry = _entries.GetOrAdd(key, k => new Entry(k));
        Task<CatalogueSnapshot?>? running;
        lock (entry)
        {
            running = entry.Inflight is { IsCompleted: false } inflight ? inflight : null;
        }

        if (running is not null)
        {
            await running.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await StartOrJoin(key, force: true).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    private Task<CatalogueSnapshot?> StartOrJoin(ConnectionKey key, bool force)
    {
        var entry = _entries.GetOrAdd(key, k => new Entry(k));
        lock (entry)
        {
            if (entry.Inflight is { IsCompleted: false } inflight)
            {
                return inflight;
            }

            var now = _time.GetUtcNow();
            var trusted = !force
                && entry.Snapshot is { Completeness: CatalogueCompleteness.Complete }
                && entry.LastProbe is { } probed
                && now - probed < _options.MinProbeInterval;
            var backingOff = !force && entry.LastFailure is { } failed && now - failed < _options.MinProbeInterval;
            if (trusted || backingOff)
            {
                return Task.FromResult(entry.Snapshot);
            }

            // Run on the thread pool so a provider that completes synchronously cannot re-enter this lock.
            entry.Inflight = Task.Run(() => LoadAsync(entry, force));
            return entry.Inflight;
        }
    }

    private async Task<CatalogueSnapshot?> LoadAsync(Entry entry, bool force)
    {
        var cancellation = _shutdown.Token;
        try
        {
            if (!force)
            {
                var token = await _provider.GetStalenessTokenAsync(entry.Key, cancellation).ConfigureAwait(false);
                CatalogueSnapshot? current;
                lock (entry)
                {
                    entry.LastProbe = _time.GetUtcNow();
                    current = entry.Snapshot;
                }

                if (current is { Completeness: CatalogueCompleteness.Complete } && string.Equals(current.StalenessToken, token, StringComparison.Ordinal))
                {
                    return current;
                }
            }

            await foreach (var snapshot in _provider.LoadAsync(entry.Key, cancellation).ConfigureAwait(false))
            {
                Publish(entry, snapshot);
            }

            lock (entry)
            {
                entry.LastError = null;
                entry.LastFailure = null;
                entry.LastProbe = _time.GetUtcNow();
                return entry.Snapshot;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return Volatile.Read(ref entry.Snapshot);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            lock (entry)
            {
                entry.LastError = $"{exception.GetType().Name}: {exception.Message}";
                entry.LastFailure = _time.GetUtcNow();
                return entry.Snapshot; // keep serving what we had
            }
        }
    }

    private void Publish(Entry entry, CatalogueSnapshot snapshot)
    {
        lock (entry)
        {
            var replacesComplete = entry.Snapshot is { Completeness: CatalogueCompleteness.Complete };
            if (snapshot.Completeness != CatalogueCompleteness.Complete && replacesComplete)
            {
                return; // never downgrade: keep columns until the new complete snapshot is ready
            }

            Volatile.Write(ref entry.Snapshot, snapshot);
        }

        Updated?.Invoke(snapshot);
    }

    private sealed class Entry(ConnectionKey key)
    {
        public readonly ConnectionKey Key = key;
        public CatalogueSnapshot? Snapshot;
        public Task<CatalogueSnapshot?>? Inflight;
        public DateTimeOffset? LastProbe;
        public string? LastError;
        public DateTimeOffset? LastFailure;
    }
}
