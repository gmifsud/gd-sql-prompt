using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SqlCompanion.Engine;

namespace SqlCompanion.History;

/// <summary>
/// Query history in a local SQLite file (HIS-001, 002, 004, 007). A <i>revision</i> is the text of a window, stored
/// once; an <i>event</i> says when and why it was kept. Everything but times, kinds and sizes is encrypted
/// (<see cref="HistoryCipher"/>), with a key wrapped for the current user. WAL mode and a busy timeout let several
/// engines share the file.
/// </summary>
/// <remarks>
/// Unlike the catalogue store this is not a cache: a file that cannot be read is set aside, never deleted. Operations
/// never throw for storage problems; <see cref="Status"/> says why recording is off. The log carries no text or names.
/// </remarks>
public sealed class HistoryStore : IDisposable
{
    private const int SchemaVersion = 1;
    private const int SqliteCorrupt = 11;
    private const int SqliteFull = 13;
    private const int SqliteNotADatabase = 26;

    /// <summary>Revisions read and decrypted at a time while searching.</summary>
    private const int SearchBatch = 5000;

    /// <summary>What an empty file and a revision's own overhead take, generously.</summary>
    private const int Overhead = 64 * 1024;

    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    /// <summary>How long deleting waits for other engines to finish reading, so that nothing is left in the log.</summary>
    private static readonly TimeSpan ReclaimWithin = TimeSpan.FromSeconds(2);

    /// <summary>An edit replaces the window's previous one this soon after it.</summary>
    private static readonly TimeSpan EditReplaces = TimeSpan.FromMinutes(10);

    private readonly string _path;
    private readonly Func<HistorySettings> _settings;
    private readonly IKeyProtector? _protector;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    private SqliteConnection? _connection;
    private byte[]? _wrappedKey;
    private HistoryCipher? _cipher;
    private DateTimeOffset _pruned = DateTimeOffset.MinValue;
    private string? _unavailable;
    private string? _notice;

    /// <param name="path">Database file; its directory is created if needed.</param>
    /// <param name="settings">Read on every capture, so a change applies at once.</param>
    /// <param name="protector">Wraps the key; null turns history off, as it is never stored unprotected.</param>
    /// <param name="log">Diagnostics sink: error types and counts only.</param>
    /// <param name="time">Clock (tests).</param>
    public HistoryStore(string path, Func<HistorySettings> settings, IKeyProtector? protector, Action<string>? log = null, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(settings);
        _path = Path.GetFullPath(path);
        _settings = settings;
        _protector = protector;
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
        _unavailable = protector is null ? "this system has no way to protect the key" : null;
    }

    /// <summary>The default location: per user, outside roaming profiles.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlCompanion", "history.db");

    public HistoryStatus Status
    {
        get
        {
            var (entries, bytes) = Run("status", () => (Scalar("SELECT COUNT(*) FROM event;"), UsedBytes()));
            return new HistoryStatus(_unavailable ?? _settings().OffReason, _notice, (int)entries, bytes);
        }
    }

    /// <summary>Keeps the window's text, its secrets masked. Whether it did; <see cref="Keep"/> says why not.</summary>
    public bool Record(HistoryCapture capture) => Keep(capture) == HistoryOutcome.Kept;

    /// <inheritdoc cref="Record"/>
    public HistoryOutcome Keep(HistoryCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        if (string.IsNullOrWhiteSpace(capture.Text) || !_settings().Allows(capture.Connection))
        {
            return HistoryOutcome.Refused;
        }

        var masked = SecretMask.Apply(capture.Text);
        TextSpan? selection = capture.Selection is { } s ? TextSpan.FromBounds(masked.Map(s.Start), masked.Map(s.End)) : null;
        var details = new EventDetails(
            capture.WindowName, capture.Connection?.Server, capture.Connection?.Database, capture.Connection?.Login,
            selection?.Start, selection?.Length, capture.IsUnsaved);
        var outcome = Run(
            "record",
            () =>
            {
                var limit = _settings().MaxMegabytes * 1024L * 1024L;
                if (!Write(cipher => Insert(cipher, capture, masked, JsonSerializer.Serialize(details, HistoryStoreJsonContext.Default.EventDetails), limit)))
                {
                    return HistoryOutcome.Refused;
                }

                if (UsedBytes() > limit)
                {
                    PruneNow();
                }

                return HistoryOutcome.Kept;
            },
            HistoryOutcome.Failed);
        return outcome == HistoryOutcome.Failed && _unavailable is not null ? HistoryOutcome.Refused : outcome; // off for the session
    }

    /// <summary>Texts that match, newest first, each listed once with its latest matching event.</summary>
    public ImmutableArray<HistoryEntry> Search(HistoryQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Run("search", () => Read(cipher => Find(cipher, query)), []);
    }

    /// <summary>An entry's full text; null when it no longer exists.</summary>
    public HistoryContent? Get(long id) => Run("read", () => Read(cipher =>
    {
        var found = ReadEvents(cipher, "WHERE id = $id", ("$id", id)).FirstOrDefault();
        return found is null || ReadRevisions(cipher, [found.RevisionId], text => text.ToString())[0] is not { Text: { } text } revision
            ? null
            : new HistoryContent(text, found.Details.SelectionStart is { } start ? new TextSpan(start, found.Details.SelectionLength ?? 0) : null, revision.IsMasked);
    }));

    /// <summary>Every server and database with entries, sorted, each once whatever its case.</summary>
    public ImmutableArray<HistoryPlace> Places() => Run("search", () => Read(cipher => ReadEvents(cipher, string.Empty)
        .Select(e => e.Details.Connection)
        .OfType<HistoryConnection>()
        .DistinctBy(c => (c.Server.ToUpperInvariant(), c.Database.ToUpperInvariant()))
        .Select(c => new HistoryPlace(c.Server, c.Database))
        .OrderBy(p => p.Server, StringComparer.OrdinalIgnoreCase)
        .ThenBy(p => p.Database, StringComparer.OrdinalIgnoreCase)
        .ToImmutableArray()), []);

    /// <summary>Removes the entry's text with every event that has it. False when that failed.</summary>
    public bool Delete(long id) => Run("delete", () =>
    {
        Write(_ => Execute("DELETE FROM event WHERE revision_id = (SELECT revision_id FROM event WHERE id = $id);", ("$id", id)) + DropUnusedRevisions());
        return Reclaim(ReclaimWithin);
    });

    /// <summary>
    /// Removes everything recorded on a server, and the same texts recorded without a known connection, such as copies
    /// opened from the history. Returns how many events that was, null when it failed.
    /// </summary>
    public int? DeleteServer(string server) => Run<int?>("delete", () =>
    {
        var deleted = Write(cipher =>
        {
            var events = ReadEvents(cipher, string.Empty);
            var texts = events.Where(IsOnServer).Select(e => e.RevisionId).ToHashSet();
            var ids = events.Where(e => IsOnServer(e) || (e.Details.Server is null && texts.Contains(e.RevisionId))).Select(e => e.Id).ToList();
            ids.ForEach(id => Execute("DELETE FROM event WHERE id = $id;", ("$id", id)));
            DropUnusedRevisions();
            return ids.Count;

            bool IsOnServer(StoredEvent e) => string.Equals(e.Details.Server, server, StringComparison.OrdinalIgnoreCase);
        });
        return Reclaim(ReclaimWithin) ? deleted : null;
    });

    /// <summary>Removes everything, the key included, and any file that was set aside. False when that failed.</summary>
    public bool DeleteAll() => Run("delete", () =>
    {
        Write(_ =>
        {
            Execute("DELETE FROM event;");
            Execute("DELETE FROM revision;");
            StoreNewKey();
            return true;
        });
        DeleteSetAside(except: null);
        _notice = null;
        return Reclaim(ReclaimWithin); // until then the log still holds the old key
    });

    /// <summary>
    /// Removes expired entries, then the oldest beyond the size limit. Using the store does this hourly by itself; the
    /// engine also calls it, for when nothing is recorded.
    /// </summary>
    public void Prune()
    {
        if (File.Exists(_path)) // else there is nothing to remove, and no reason to create it
        {
            Run("prune", () =>
            {
                PruneNow();
                return true;
            });
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Close();
            _unavailable ??= "closed";
        }
    }

    // ───────────────────────────── operations ─────────────────────────────

    /// <summary>False when the text would take all the space allowed by itself, pushing out everything else.</summary>
    private bool Insert(HistoryCipher cipher, HistoryCapture capture, MaskedText masked, string details, long limit)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var window = cipher.Mac(capture.WindowId);

        // The write lock is held, so the next id is known before the row is encrypted and bound to it.
        var mac = cipher.Mac(masked.Text);
        var revision = Query("SELECT id FROM revision WHERE text_mac = $mac;", r => (long?)r.GetInt64(0), ("$mac", mac)).FirstOrDefault();
        if (revision is null)
        {
            revision = Scalar("SELECT COALESCE(MAX(id), 0) + 1 FROM revision;");
            var payload = cipher.Encrypt(masked.Text, RevisionContext(revision.Value));
            if (payload.Length > limit - Overhead)
            {
                return false;
            }

            Execute(
                "INSERT INTO revision (id, text_mac, masked, payload) VALUES ($id, $mac, $masked, $payload);",
                ("$id", revision), ("$mac", mac), ("$masked", masked.IsMasked ? 1 : 0), ("$payload", payload));
        }

        if (capture.Kind == HistoryEventKind.Edited)
        {
            var previous = Query(
                "SELECT id, revision_id, kind, at FROM event WHERE window_id = $window ORDER BY id DESC LIMIT 1;",
                r => (Id: r.GetInt64(0), Revision: r.GetInt64(1), Kind: (HistoryEventKind)r.GetInt32(2), At: r.GetInt64(3)),
                ("$window", window)).FirstOrDefault();
            if (previous.Kind == HistoryEventKind.Edited && previous.At > now - (long)EditReplaces.TotalMilliseconds)
            {
                // Only this text can have become unused: looking at all of them would cost more with every entry kept.
                Execute("DELETE FROM event WHERE id = $id;", ("$id", previous.Id));
                Execute(
                    "DELETE FROM revision WHERE id = $id AND id <> $current AND NOT EXISTS (SELECT 1 FROM event WHERE revision_id = $id);",
                    ("$id", previous.Revision), ("$current", revision));
            }
        }

        // Never one that was used before: hosts remember ids, and a deleted entry's must not come to mean another.
        var id = Scalar("SELECT MAX(COALESCE((SELECT value FROM meta WHERE name = 'last_event'), 0), COALESCE((SELECT MAX(id) FROM event), 0)) + 1;");
        Execute("INSERT INTO meta (name, value) VALUES ('last_event', $id) ON CONFLICT (name) DO UPDATE SET value = excluded.value;", ("$id", id));
        Execute(
            "INSERT INTO event (id, revision_id, window_id, kind, at, details) VALUES ($id, $revision, $window, $kind, $at, $details);",
            ("$id", id), ("$revision", revision), ("$window", window), ("$kind", (int)capture.Kind), ("$at", now),
            ("$details", cipher.Encrypt(details, EventContext(id, revision.Value, (int)capture.Kind, now))));
        return true;
    }

    private ImmutableArray<HistoryEntry> Find(HistoryCipher cipher, HistoryQuery query)
    {
        var events = ReadEvents(
                cipher, "WHERE at >= $from AND at <= $until ORDER BY at DESC, id DESC",
                ("$from", query.From?.ToUnixTimeMilliseconds() ?? long.MinValue), ("$until", query.Until?.ToUnixTimeMilliseconds() ?? long.MaxValue))
            .Where(e => Matches(query.Server, e.Details.Server)
                && Matches(query.Database, e.Details.Database)
                && (!query.ClosedUnsavedOnly || e.Kind == HistoryEventKind.Closed && e.Details.IsUnsaved))
            .GroupBy(e => e.RevisionId) // in order of each text's latest event
            .ToList();

        var found = ImmutableArray.CreateBuilder<HistoryEntry>();
        foreach (var batch in events.Chunk(SearchBatch))
        {
            var revisions = ReadRevisions(
                cipher, [.. batch.Select(g => g.Key)],
                text => text.Contains(query.Text, StringComparison.OrdinalIgnoreCase) ? FirstLineOf(text) : null); // no term: always contained
            foreach (var (group, revision) in batch.Zip(revisions))
            {
                if (revision.Text is not { } firstLine)
                {
                    continue;
                }

                if (found.Count >= query.Limit)
                {
                    return found.ToImmutable();
                }

                var latest = group.First();
                found.Add(new HistoryEntry(
                    latest.Id, latest.Kind, DateTimeOffset.FromUnixTimeMilliseconds(latest.At), latest.Details.WindowName,
                    group.Select(e => e.Details.Connection).FirstOrDefault(c => c is not null), // opened from here, it has none of its own
                    firstLine, revision.IsMasked, group.Count()));
            }
        }

        return found.ToImmutable();
    }

    private static bool Matches(string? wanted, string? actual) =>
        string.IsNullOrEmpty(wanted) || string.Equals(wanted, actual, StringComparison.OrdinalIgnoreCase);

    private static string FirstLineOf(ReadOnlySpan<char> text)
    {
        var start = text.TrimStart();
        var end = start.IndexOfAny('\r', '\n');
        return (end < 0 ? start : start[..end]).TrimEnd().ToString();
    }

    /// <summary>The events in the order of the query; those that were changed are left out.</summary>
    private List<StoredEvent> ReadEvents(HistoryCipher cipher, string where, params (string Name, object? Value)[] parameters)
    {
        using var command = Command($"SELECT id, revision_id, kind, at, details FROM event {where};", parameters);
        return [.. WhileReading(Rows(), row =>
            cipher.Decrypt(row.Details, EventContext(row.Id, row.Revision, row.Kind, row.At), text => text.ToString()) is { } json
            && JsonSerializer.Deserialize(json, HistoryStoreJsonContext.Default.EventDetails) is { } details
                ? new StoredEvent(row.Id, row.Revision, (HistoryEventKind)row.Kind, row.At, details)
                : null).OfType<StoredEvent>()];

        IEnumerable<(long Id, long Revision, int Kind, long At, byte[] Details)> Rows()
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                yield return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt64(3), (byte[])reader.GetValue(4));
            }
        }
    }

    /// <summary>
    /// What <paramref name="select"/> takes from each revision, in the order asked for; null where it takes nothing, or
    /// the revision was changed or is missing.
    /// </summary>
    private StoredRevision[] ReadRevisions(HistoryCipher cipher, long[] ids, Func<ReadOnlySpan<char>, string?> select)
    {
        // Neighbouring ids, the usual case, are read in one pass: several times faster than one by one.
        var (first, last) = (ids.Min(), ids.Max());
        var positions = ids.Index().ToDictionary(i => i.Item, i => i.Index);
        var revisions = new StoredRevision[ids.Length];
        var found = last - first < ids.Length * 4L
            ? WhileReading(Rows("SELECT id, masked, payload FROM revision WHERE id BETWEEN $first AND $last;", ("$first", first), ("$last", last)), Select)
            : WhileReading(ids.SelectMany(id => Rows("SELECT id, masked, payload FROM revision WHERE id = $id;", ("$id", id))), Select);
        foreach (var (position, revision) in found)
        {
            if (position >= 0)
            {
                revisions[position] = revision;
            }
        }

        return revisions;

        (int Position, StoredRevision Revision) Select((long Id, bool Masked, byte[] Payload) row) =>
            positions.TryGetValue(row.Id, out var position)
                ? (position, new StoredRevision(cipher.Decrypt(row.Payload, RevisionContext(row.Id), select), row.Masked))
                : (-1, default);

        IEnumerable<(long Id, bool Masked, byte[] Payload)> Rows(string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = Command(sql, parameters);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                yield return (reader.GetInt64(0), reader.GetInt32(1) != 0, (byte[])reader.GetValue(2));
            }
        }
    }

    /// <summary>
    /// Decrypts on all cores while the rows are still being read, keeping their order. The rows are read one at a time,
    /// as a SQLite connection requires, whichever thread asks for the next.
    /// </summary>
    private static List<TResult> WhileReading<TRow, TResult>(IEnumerable<TRow> rows, Func<TRow, TResult> decrypt)
    {
        try
        {
            return [.. rows.AsParallel().AsOrdered().WithMergeOptions(ParallelMergeOptions.FullyBuffered).Select(decrypt)];
        }
        catch (AggregateException exception) when (exception.Flatten().InnerExceptions is var all && all.All(IsStorageProblem))
        {
            ExceptionDispatchInfo.Throw(all[0]); // as it would have been without the other threads
            throw;
        }
    }

    private static bool IsStorageProblem(Exception exception) =>
        exception is SqliteException or IOException or UnauthorizedAccessException or CryptographicException;

    private void PruneNow()
    {
        var settings = _settings();
        if (settings.IsBroken)
        {
            return; // it may ask to keep more
        }

        _pruned = _time.GetUtcNow();
        var removed = Write(_ =>
        {
            var count = Execute("DELETE FROM event WHERE at < $before;", ("$before", _pruned.AddDays(-settings.KeepDays).ToUnixTimeMilliseconds()));
            DropUnusedRevisions();
            var limit = settings.MaxMegabytes * 1024L * 1024L;
            while (UsedBytes() > limit)
            {
                // A tenth at a time, so a much smaller limit does not take thousands of passes.
                var oldest = Execute("DELETE FROM event WHERE id IN (SELECT id FROM event ORDER BY at, id LIMIT MAX(1, (SELECT COUNT(*) FROM event) / 10));");
                if (oldest == 0)
                {
                    break;
                }

                count += oldest;
                DropUnusedRevisions();
            }

            return count;
        });
        if (removed > 0)
        {
            _log($"History: {removed} old entries removed.");
            Reclaim(TimeSpan.Zero);
        }
    }

    private int DropUnusedRevisions() => Execute("DELETE FROM revision WHERE NOT EXISTS (SELECT 1 FROM event WHERE event.revision_id = revision.id);");

    /// <summary>What the file takes, indexes and all, without pages that were freed.</summary>
    private long UsedBytes() => (Scalar("PRAGMA page_count;") - Scalar("PRAGMA freelist_count;")) * Scalar("PRAGMA page_size;");

    /// <summary>
    /// Gives freed pages back, and empties the write-ahead log, which still holds what was deleted. False when another
    /// engine kept that from happening by reading all the while.
    /// </summary>
    private bool Reclaim(TimeSpan within)
    {
        Execute("PRAGMA incremental_vacuum;");
        var waited = Stopwatch.StartNew();
        while (Scalar("PRAGMA wal_checkpoint(TRUNCATE);") != 0) // the first column: whether it was blocked
        {
            if (waited.Elapsed >= within)
            {
                return false;
            }

            Thread.Sleep(50);
        }

        return true;
    }

    // ───────────────────────────── file, key and errors ─────────────────────────────

    private T? Run<T>(string operation, Func<T> work, T? otherwise = default)
    {
        lock (_gate)
        {
            for (var attempt = 0; _unavailable is null; attempt++)
            {
                try
                {
                    Open();
                    if (_time.GetUtcNow() - _pruned >= PruneInterval)
                    {
                        PruneNow();
                    }

                    return work();
                }
                catch (NewerVersionException)
                {
                    TurnOff("history.db was written by a newer version");
                }
                catch (Exception exception) when (attempt == 0 && exception is CryptographicException or SqliteException { SqliteErrorCode: SqliteCorrupt or SqliteNotADatabase })
                {
                    SetAside(exception is CryptographicException ? "its key cannot be unlocked" : "it is damaged");
                }
                catch (Exception exception) when (IsStorageProblem(exception))
                {
                    var code = exception is SqliteException sqlite ? " " + sqlite.SqliteErrorCode.ToString(CultureInfo.InvariantCulture) : string.Empty;
                    _log($"History: {operation} failed ({exception.GetType().Name}{code}).");
                    if (_connection is null)
                    {
                        TurnOff("history.db cannot be opened");
                    }
                    else if (exception is SqliteException { SqliteErrorCode: SqliteFull })
                    {
                        TurnOff("the disk is full");
                    }

                    return otherwise;
                }
            }

            return otherwise;
        }
    }

    private void TurnOff(string reason)
    {
        _unavailable = reason;
        _log($"History: off, {reason}.");
        Close();
    }

    private void Close()
    {
        _connection?.Dispose();
        _connection = null;
        _cipher = null;
        _wrappedKey = null;
    }

    private void Open()
    {
        if (_connection is not null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 10, // seconds; also how long to wait for another engine's lock
        }.ToString());
        try
        {
            _connection.Open();
            if (Scalar("PRAGMA user_version;") > SchemaVersion)
            {
                throw new NewerVersionException();
            }

            Execute("PRAGMA auto_vacuum = INCREMENTAL;"); // takes effect only before the first table exists
            Execute("PRAGMA journal_mode = WAL;");
            Execute("PRAGMA secure_delete = ON;"); // overwrite what is deleted
            Execute("PRAGMA mmap_size = 268435456;"); // reads every text in a search: map the file rather than copy pages
            CreateSchema();
        }
        catch
        {
            Close();
            throw;
        }
    }

    private void CreateSchema()
    {
        using var transaction = _connection!.BeginTransaction(deferred: false); // two engines may start together
        if (Scalar("PRAGMA user_version;") == 0)
        {
            Execute(
                $"""
                CREATE TABLE revision (id INTEGER PRIMARY KEY, text_mac BLOB NOT NULL UNIQUE, masked INTEGER NOT NULL, payload BLOB NOT NULL);
                CREATE TABLE event (
                    id          INTEGER PRIMARY KEY,
                    revision_id INTEGER NOT NULL REFERENCES revision (id),
                    window_id   BLOB    NOT NULL,
                    kind        INTEGER NOT NULL,
                    at          INTEGER NOT NULL,
                    details     BLOB    NOT NULL
                );
                CREATE INDEX event_revision ON event (revision_id);
                CREATE INDEX event_window ON event (window_id);
                CREATE INDEX event_at ON event (at);
                CREATE TABLE meta (name TEXT PRIMARY KEY, value BLOB NOT NULL) WITHOUT ROWID;
                PRAGMA user_version = {SchemaVersion};
                """);
            StoreNewKey();
        }

        transaction.Commit();
    }

    private T Read<T>(Func<HistoryCipher, T> work) => InTransaction(work, deferred: true);

    private T Write<T>(Func<HistoryCipher, T> work) => InTransaction(work, deferred: false);

    /// <summary>
    /// Runs in one transaction with the file's current key. Another engine may have replaced it
    /// (<see cref="DeleteAll"/>), so it is compared each time and unlocked again only when it changed.
    /// </summary>
    private T InTransaction<T>(Func<HistoryCipher, T> work, bool deferred)
    {
        using var transaction = _connection!.BeginTransaction(deferred);
        var wrapped = Query("SELECT value FROM meta WHERE name = 'key';", r => (byte[])r.GetValue(0)).FirstOrDefault()
            ?? throw new CryptographicException("The key is missing.");
        if (_cipher is null || !wrapped.AsSpan().SequenceEqual(_wrappedKey))
        {
            _cipher = new HistoryCipher(_protector!.Unprotect(wrapped));
            _wrappedKey = wrapped;
        }

        var result = work(_cipher);
        transaction.Commit();
        return result;
    }

    private void StoreNewKey()
    {
        var wrapped = _protector!.Protect(RandomNumberGenerator.GetBytes(HistoryCipher.KeySize));
        Execute("INSERT INTO meta (name, value) VALUES ('key', $key) ON CONFLICT (name) DO UPDATE SET value = excluded.value;", ("$key", wrapped));
    }

    /// <summary>Renames a file that cannot be read, keeping only the latest such file, so a new one can start.</summary>
    private void SetAside(string reason)
    {
        Close();
        var name = $"history.unreadable-{_time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.db";
        var target = Path.Combine(Path.GetDirectoryName(_path)!, name);
        try
        {
            File.Move(_path, target, overwrite: true);
            File.Delete(_path + "-wal");
            File.Delete(_path + "-shm");
            DeleteSetAside(except: target);
            _notice = $"the previous history was set aside as {name} because {reason}";
            _log($"History: file set aside, {reason}.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TurnOff($"history.db cannot be read: {reason}"); // in use by another engine: leave it
        }
    }

    private void DeleteSetAside(string? except)
    {
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(_path)!, "history.unreadable-*.db"))
        {
            if (!string.Equals(file, except, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
            }
        }
    }

    // ───────────────────────────── SQLite ─────────────────────────────

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        return command.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var command = Command(sql, []);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    private SqliteCommand Command(string sql, (string Name, object? Value)[] parameters)
    {
        var command = _connection!.CreateCommand(); // joins the connection's current transaction
#pragma warning disable CA2100 // Statements are constants of this class; values are parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static byte[] RevisionContext(long id) => Context(1, id);

    private static byte[] EventContext(long id, long revision, long kind, long at) => Context(2, id, revision, kind, at);

    private static byte[] Context(params ReadOnlySpan<long> values)
    {
        var bytes = new byte[values.Length * sizeof(long)];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * sizeof(long)), values[i]);
        }

        return bytes;
    }

    private sealed record StoredEvent(long Id, long RevisionId, HistoryEventKind Kind, long At, EventDetails Details);

    private readonly record struct StoredRevision(string? Text, bool IsMasked);

    private sealed class NewerVersionException : Exception;
}

/// <summary>The encrypted part of an event.</summary>
internal sealed record EventDetails(
    string WindowName, string? Server, string? Database, string? Login, int? SelectionStart, int? SelectionLength, bool IsUnsaved)
{
    [JsonIgnore]
    public HistoryConnection? Connection => Server is null || Database is null ? null : new HistoryConnection(Server, Database, Login ?? string.Empty);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EventDetails))]
internal sealed partial class HistoryStoreJsonContext : JsonSerializerContext;
