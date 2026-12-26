using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SqlCompanion.History;

/// <summary>One save of a window's text.</summary>
/// <param name="TabId">The tab of the window's earlier saves; null for its first.</param>
/// <param name="Uri">The window's address.</param>
/// <param name="Document">File name and path.</param>
/// <param name="IsTemporary">An unsaved window: its address will be used again for something unrelated.</param>
/// <param name="Host">See <see cref="HistoryHost"/>.</param>
/// <param name="Server">Null when unknown.</param>
/// <param name="Database">Null when unknown.</param>
/// <param name="Text">The complete text; not blank.</param>
public sealed record HistorySave(long? TabId, string Uri, HistoryDocument Document, bool IsTemporary, string Host, string? Server, string? Database, string Text);

/// <summary>
/// HIS-001, HIS-002, HIS-004: tabs and their versions in a local SQLite database. SQL text, file names, servers and
/// databases are encrypted (<see cref="HistoryProtection"/>); times, sizes and process ids are not. WAL mode and a busy
/// timeout let several engine processes (one per SSMS instance) share the file.
/// </summary>
/// <remarks>
/// Unlike the catalogue store this is not a cache: a damaged file, or one whose key this account cannot read, is set aside
/// under another name, never deleted, and one written by a newer version is left alone. Failures turn history off, never
/// the editor. Log lines carry no SQL, server, database or file names.
/// </remarks>
public sealed class HistoryStore
{
    private const int SchemaVersion = 1;
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    /// <summary>A version is updated in place for this long; then the next edit starts another.</summary>
    public static readonly TimeSpan VersionInterval = TimeSpan.FromMinutes(5);

    private readonly string _path;
    private readonly string _connectionString;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Func<string, bool> _isRunning;
    private readonly Lock _gate = new();
    private HistoryProtection? _protection;
    private string? _problem;

    /// <param name="path">Database file; its directory is created if needed.</param>
    /// <param name="log">Diagnostics sink: categories and counts only.</param>
    /// <param name="time">Clock (tests).</param>
    /// <param name="isRunning">Whether a host still runs; null asks the operating system (tests).</param>
    /// <param name="busySeconds">How long an operation waits while another process writes.</param>
    public HistoryStore(string path, Action<string>? log = null, TimeProvider? time = null, Func<string, bool>? isRunning = null, int busySeconds = 10)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = busySeconds,
        }.ToString();
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
        _isRunning = isRunning ?? HistoryHost.IsRunning;
    }

    /// <summary>The default location: per user, outside roaming profiles.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlCompanion", "history.db");

    /// <summary>
    /// Stores the text and returns its tab; null when it could not be stored. The first save of a window continues an
    /// earlier tab when it is the same document again: the same file, or an unsaved query with the text a closed one ended
    /// with (reopened from history, or restored by the host). Later saves update the newest version in place, unless
    /// <see cref="StartsNewVersion"/>.
    /// </summary>
    public long? Save(HistorySave save)
    {
        ArgumentNullException.ThrowIfNull(save);
        return Run<long?>("save", null, protection =>
        {
            using var connection = Connect();
            using var transaction = connection.BeginTransaction(deferred: false);
            CloseTabsOfEndedHosts(connection, transaction);

            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var tab = save.TabId is { } known && Scalar(connection, transaction, "SELECT id FROM tab WHERE id = $id", ("$id", known)) is not null
                ? known
                : (long?)null;
            var isFirst = tab is null;
            tab ??= save.TabId is null ? FindEarlierTab(connection, transaction, protection, save) : null;
            var document = protection.Encrypt(JsonSerializer.Serialize(new StoredDocument(save.Document.Title, save.Document.Path), HistoryJsonContext.Default.StoredDocument));
            if (tab is null)
            {
                tab = (long)Scalar(connection, transaction,
                    "INSERT INTO tab (uri_match, document, is_temporary, host, closed_at) VALUES ($uri, $document, $temporary, $host, NULL) RETURNING id",
                    ("$uri", protection.Match(save.Uri)), ("$document", document), ("$temporary", save.IsTemporary ? 1 : 0), ("$host", save.Host))!;
            }
            else if (isFirst)
            {
                Execute(connection, transaction,
                    "UPDATE tab SET uri_match = $uri, document = $document, is_temporary = $temporary, host = $host, closed_at = NULL WHERE id = $id",
                    ("$uri", protection.Match(save.Uri)), ("$document", document), ("$temporary", save.IsTemporary ? 1 : 0), ("$host", save.Host), ("$id", tab));
            }

            var latest = Latest(connection, transaction, protection, tab.Value);
            var server = save.Server is null ? null : protection.Encrypt(JsonSerializer.Serialize(new StoredConnection(save.Server, save.Database), HistoryJsonContext.Default.StoredConnection));
            var moved = latest?.Connection is { } before && save.Server is not null && !IsSame(before, save);
            if (latest is null || moved || (latest.Text != save.Text && (isFirst || StartsNewVersion(latest.Text ?? string.Empty, save.Text, TimeSpan.FromMilliseconds(now - latest.StartedAt)))))
            {
                Execute(connection, transaction,
                    "INSERT INTO version (tab_id, started_at, saved_at, connection, text_match, text) VALUES ($tab, $now, $now, $connection, $match, $text)",
                    ("$tab", tab), ("$now", now), ("$connection", server ?? latest?.StoredConnection), ("$match", protection.Match(save.Text)), ("$text", protection.Encrypt(save.Text)));
            }
            else if (latest.Text != save.Text)
            {
                Execute(connection, transaction,
                    "UPDATE version SET saved_at = $now, connection = COALESCE($connection, connection), text_match = $match, text = $text WHERE id = $id",
                    ("$now", now), ("$connection", server), ("$match", protection.Match(save.Text)), ("$text", protection.Encrypt(save.Text)), ("$id", latest.Id));
            }
            else if (latest.Connection is null && server is not null)
            {
                Execute(connection, transaction, "UPDATE version SET connection = $connection WHERE id = $id", ("$connection", server), ("$id", latest.Id));
            }

            transaction.Commit();
            return tab;
        });
    }

    /// <summary>The window was closed.</summary>
    public void Close(long tabId) => Run("close", false, _ =>
    {
        using var connection = Connect();
        Execute(connection, null, "UPDATE tab SET closed_at = $now WHERE id = $id", ("$now", _time.GetUtcNow().ToUnixTimeMilliseconds()), ("$id", tabId));
        return true;
    });

    /// <summary>
    /// HIS-002: tabs with a version that matches, most recently saved first; for each, its newest matching version.
    /// </summary>
    public HistoryResults Search(HistoryFilter filter, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return Run("search", null, protection =>
        {
            using var connection = Connect();
            CloseTabsOfEndedHosts(connection, null);
            var entries = new List<HistoryEntry>();
            var found = new HashSet<long>();
            var unreadable = 0;
            using var command = Command(connection, null,
                """
                SELECT v.id, v.tab_id, v.saved_at, t.closed_at IS NOT NULL, t.document, v.connection, v.text,
                       (SELECT COUNT(*) FROM version c WHERE c.tab_id = v.tab_id)
                FROM version v JOIN tab t ON t.id = v.tab_id
                WHERE v.saved_at >= $after AND v.saved_at < $before
                ORDER BY v.saved_at DESC, v.id DESC
                """,
                ("$after", filter.After?.ToUnixTimeMilliseconds() ?? long.MinValue),
                ("$before", filter.Before?.ToUnixTimeMilliseconds() ?? long.MaxValue));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tab = reader.GetInt64(1);
                if (found.Contains(tab))
                {
                    continue;
                }

                try
                {
                    var stored = JsonSerializer.Deserialize(protection.Decrypt((byte[])reader.GetValue(4)), HistoryJsonContext.Default.StoredDocument)!;
                    var document = new HistoryDocument(stored.Title, stored.Path);
                    var at = ReadConnection(protection, reader.GetValue(5));
                    if (!filter.MatchesDocument(document) || !filter.MatchesConnection(at?.Server, at?.Database))
                    {
                        continue;
                    }

                    var text = protection.Decrypt((byte[])reader.GetValue(6));
                    if (!filter.MatchesText(text, document))
                    {
                        continue;
                    }

                    if (entries.Count == limit)
                    {
                        return new HistoryResults(entries, IsTruncated: true);
                    }

                    found.Add(tab);
                    entries.Add(new HistoryEntry(tab, reader.GetInt64(0), document, at?.Server, at?.Database,
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), reader.GetBoolean(3), reader.GetInt32(7), Summarise(text, filter.Terms)));
                }
                catch (Exception exception) when (IsUnreadable(exception))
                {
                    unreadable++;
                }
            }

            if (unreadable > 0)
            {
                _log($"History: {unreadable} damaged version(s) skipped.");
            }

            return new HistoryResults(entries, IsTruncated: false);
        }) ?? new HistoryResults([], false, _problem ?? "History could not be read; try again.");
    }

    /// <summary>A tab's versions, newest first.</summary>
    public IReadOnlyList<HistoryVersion> GetVersions(long tabId) => Run<IReadOnlyList<HistoryVersion>>("versions", [], protection =>
    {
        using var connection = Connect();
        using var command = Command(connection, null, "SELECT id, saved_at, connection FROM version WHERE tab_id = $id ORDER BY saved_at DESC, id DESC", ("$id", tabId));
        using var reader = command.ExecuteReader();
        var versions = new List<HistoryVersion>();
        while (reader.Read())
        {
            var at = ReadConnection(protection, reader.GetValue(2));
            versions.Add(new HistoryVersion(reader.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)), at?.Server, at?.Database));
        }

        return versions;
    });

    /// <summary>A version's complete text; null when it is gone or damaged.</summary>
    public string? GetText(long versionId) => Run<string?>("read", null, protection =>
    {
        using var connection = Connect();
        return Scalar(connection, null, "SELECT text FROM version WHERE id = $id", ("$id", versionId)) is byte[] text ? protection.Decrypt(text) : null;
    });

    /// <summary>Deletes one tab with all its versions, or everything; the space is overwritten.</summary>
    /// <returns>Whether it was done.</returns>
    public bool Delete(long? tabId) => Run("delete", false, _ =>
    {
        using var connection = Connect();
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            Execute(connection, transaction, "DELETE FROM version WHERE $id IS NULL OR tab_id = $id", ("$id", tabId));
            Execute(connection, transaction, "DELETE FROM tab WHERE $id IS NULL OR id = $id", ("$id", tabId));
            transaction.Commit();
        }

        Shrink(connection);
        return true;
    });

    /// <summary>Applies the limits. The newest version of an open tab always stays.</summary>
    public void Prune(HistoryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Run("prune", false, _ =>
        {
            using var connection = Connect();
            int deleted;
            using (var transaction = connection.BeginTransaction(deferred: false))
            {
                CloseTabsOfEndedHosts(connection, transaction);
                var maximum = options.MaxMegabytes * 1024L * 1024L;
                var total = (long)Scalar(connection, transaction, "SELECT COALESCE(SUM(LENGTH(text)), 0) FROM version")!;
                deleted = Execute(connection, transaction,
                    """
                    DELETE FROM version WHERE id IN (
                        SELECT id FROM (
                            SELECT id, saved_at, tab_id,
                                   SUM(LENGTH(text)) OVER (ORDER BY saved_at DESC, id DESC) AS size,
                                   ROW_NUMBER() OVER (PARTITION BY tab_id ORDER BY saved_at DESC, id DESC) AS place
                            FROM version) v
                        WHERE (saved_at < $oldest OR size > $size)
                          AND NOT (place = 1 AND EXISTS (SELECT 1 FROM tab t WHERE t.id = v.tab_id AND t.closed_at IS NULL)))
                    """,
                    ("$oldest", _time.GetUtcNow().AddDays(-options.Days).ToUnixTimeMilliseconds()),
                    ("$size", total > maximum ? maximum / 10 * 9 : long.MaxValue)); // some room, so not every save prunes
                Execute(connection, transaction, "DELETE FROM tab WHERE NOT EXISTS (SELECT 1 FROM version v WHERE v.tab_id = tab.id)");
                transaction.Commit();
            }

            if (deleted > 0)
            {
                Shrink(connection);
                _log($"History: {deleted} old version(s) deleted.");
            }

            return true;
        });
    }

    /// <summary>
    /// Whether to keep the earlier text and start another version: after <see cref="VersionInterval"/>, or when the edit
    /// removed at least half of it or 200 characters — what someone may want back.
    /// </summary>
    internal static bool StartsNewVersion(string before, string after, TimeSpan age)
    {
        if (age >= VersionInterval)
        {
            return true;
        }

        var shorter = Math.Min(before.Length, after.Length);
        var start = before.AsSpan().CommonPrefixLength(after);
        var end = 0;
        while (end < shorter - start && before[^(end + 1)] == after[^(end + 1)])
        {
            end++;
        }

        var removed = before.AsSpan(start, before.Length - start - end).Trim().Length;
        return removed >= 200 || (removed > 0 && removed * 2 >= before.AsSpan().Trim().Length);
    }

    /// <summary>The first line with a search term, else the first that is neither blank nor a comment, else the first.</summary>
    internal static string Summarise(string text, IReadOnlyList<string> terms)
    {
        const int Longest = 160;
        string? first = null, statement = null;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            foreach (var term in terms)
            {
                var at = line.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (at >= 0)
                {
                    return Cut(line[(at + term.Length > Longest ? at : 0)..]);
                }
            }

            first ??= Cut(line);
            if (statement is null && !line.StartsWith("--") && !line.StartsWith("/*") && !line.StartsWith("*"))
            {
                statement = Cut(line);
                if (terms.Count == 0)
                {
                    break;
                }
            }
        }

        return statement ?? first ?? string.Empty;

        static string Cut(ReadOnlySpan<char> line) => line.Length <= Longest ? line.ToString() : string.Concat(line[..(Longest - 1)], "…");
    }

    private static bool IsSame(StoredConnection stored, HistorySave save) =>
        string.Equals(stored.Server, save.Server, StringComparison.OrdinalIgnoreCase) && string.Equals(stored.Database, save.Database, StringComparison.OrdinalIgnoreCase);

    private static StoredConnection? ReadConnection(HistoryProtection protection, object value) =>
        value is byte[] stored ? JsonSerializer.Deserialize(protection.Decrypt(stored), HistoryJsonContext.Default.StoredConnection) : null;

    private static long? FindEarlierTab(SqliteConnection connection, SqliteTransaction transaction, HistoryProtection protection, HistorySave save)
    {
        // The engine restarted under a running host, or a file was opened again.
        var same = Scalar(connection, transaction,
            "SELECT id FROM tab WHERE uri_match = $uri AND is_temporary = $temporary AND ((closed_at IS NULL AND host = $host) OR (closed_at IS NOT NULL AND is_temporary = 0)) ORDER BY id DESC LIMIT 1",
            ("$uri", protection.Match(save.Uri)), ("$temporary", save.IsTemporary ? 1 : 0), ("$host", save.Host));
        return (long?)(same ?? (save.IsTemporary
            ? Scalar(connection, transaction,
                """
                SELECT t.id FROM version v JOIN tab t ON t.id = v.tab_id
                WHERE v.text_match = $match AND t.is_temporary = 1 AND t.closed_at IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM version n WHERE n.tab_id = t.id AND n.id > v.id)
                ORDER BY v.saved_at DESC LIMIT 1
                """,
                ("$match", protection.Match(save.Text)))
            : null));
    }

    private static LatestVersion? Latest(SqliteConnection connection, SqliteTransaction transaction, HistoryProtection protection, long tab)
    {
        using var command = Command(connection, transaction, "SELECT id, started_at, connection, text FROM version WHERE tab_id = $id ORDER BY id DESC LIMIT 1", ("$id", tab));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        try
        {
            return new LatestVersion(reader.GetInt64(0), reader.GetInt64(1), reader.GetValue(2) as byte[], ReadConnection(protection, reader.GetValue(2)), protection.Decrypt((byte[])reader.GetValue(3)));
        }
        catch (Exception exception) when (IsUnreadable(exception))
        {
            return null; // damaged: leave it and start another
        }
    }

    private void CloseTabsOfEndedHosts(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var hosts = new List<string>();
        using (var command = Command(connection, transaction, "SELECT DISTINCT host FROM tab WHERE closed_at IS NULL"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                hosts.Add(reader.GetString(0));
            }
        }

        foreach (var host in hosts.Where(h => !_isRunning(h)))
        {
            Execute(connection, transaction,
                "UPDATE tab SET closed_at = COALESCE((SELECT MAX(saved_at) FROM version v WHERE v.tab_id = tab.id), 0) WHERE closed_at IS NULL AND host = $host", ("$host", host));
        }
    }

    /// <summary>Returns freed pages to the disk and empties the write-ahead log, which still holds the old ones.</summary>
    private static void Shrink(SqliteConnection connection)
    {
        Execute(connection, null, "PRAGMA incremental_vacuum;");
        Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
    }

    private T Run<T>(string operation, T failed, Func<HistoryProtection, T> work)
    {
        if (Open() is not { } protection)
        {
            return failed;
        }

        try
        {
            return work(protection);
        }
        catch (SqliteException exception) when (IsDamaged(exception))
        {
            lock (_gate)
            {
                if (ReferenceEquals(_protection, protection)) // not already dealt with by another thread
                {
                    _protection = null;
                    SetAside("damaged");
                }
            }

            return failed;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException || IsUnreadable(exception))
        {
            _log($"History: {operation} failed ({Describe(exception)}).");
            return failed;
        }
    }

    private HistoryProtection? Open()
    {
        lock (_gate)
        {
            if (_protection is not null || _problem is not null)
            {
                return _protection;
            }

            for (var attempt = 0; attempt < 2 && _problem is null; attempt++)
            {
                try
                {
                    return _protection = Prepare();
                }
                catch (Exception exception) when (exception is CryptographicException || (exception is SqliteException sqlite && IsDamaged(sqlite)))
                {
                    SetAside(exception is CryptographicException ? "unreadable" : "damaged");
                }
                catch (Exception exception) when (exception is SqliteException { SqliteErrorCode: 5 or 6 })
                {
                    _log("History: the file is busy; trying again later.");
                    return null;
                }
                catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
                {
                    _problem = "The history file could not be opened; restart SSMS to try again.";
                    _log($"History: off, the file could not be opened ({Describe(exception)}).");
                }
            }

            _problem ??= "The history file could not be created; restart SSMS to try again.";
            return null;
        }
    }

    private HistoryProtection? Prepare()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var connection = Connect();
        Execute(connection, null, "PRAGMA auto_vacuum = INCREMENTAL;"); // takes effect only while the file is empty
        Execute(connection, null, "PRAGMA journal_mode = WAL;");
        using var transaction = connection.BeginTransaction(deferred: false);
        var version = (long)Scalar(connection, transaction, "PRAGMA user_version;")!;
        if (version > SchemaVersion)
        {
            _problem = "The history file was written by a newer version of SQL Companion; it is left unchanged.";
            _log("History: off, the file was written by a newer version.");
            return null;
        }

        if (version == SchemaVersion)
        {
            return HistoryProtection.Open(Scalar(connection, transaction, "SELECT value FROM setting WHERE name = 'key'") as byte[]
                ?? throw new CryptographicException("The key is missing."));
        }

        Execute(connection, transaction,
            """
            CREATE TABLE setting (name TEXT PRIMARY KEY, value BLOB NOT NULL);
            CREATE TABLE tab (id INTEGER PRIMARY KEY AUTOINCREMENT, uri_match BLOB NOT NULL, document BLOB NOT NULL, is_temporary INTEGER NOT NULL, host TEXT NOT NULL, closed_at INTEGER);
            CREATE INDEX tab_uri ON tab (uri_match);
            CREATE TABLE version (id INTEGER PRIMARY KEY AUTOINCREMENT, tab_id INTEGER NOT NULL, started_at INTEGER NOT NULL, saved_at INTEGER NOT NULL, connection BLOB, text_match BLOB NOT NULL, text BLOB NOT NULL);
            CREATE INDEX version_tab ON version (tab_id);
            CREATE INDEX version_saved ON version (saved_at);
            CREATE INDEX version_text ON version (text_match);
            """);
        var (protection, key) = HistoryProtection.Create();
        Execute(connection, transaction, "INSERT INTO setting (name, value) VALUES ('key', $key)", ("$key", key));
        Execute(connection, transaction, string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {SchemaVersion};"));
        transaction.Commit();
        return protection;
    }

    private void SetAside(string why)
    {
        SqliteConnection.ClearAllPools(); // our own handles
        var target = $"{_path}.{why}-{_time.GetUtcNow().ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)}";
        try
        {
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                if (File.Exists(_path + suffix))
                {
                    File.Move(_path + suffix, target + suffix);
                }
            }

            _log($"History: the file is {why}; kept under another name, starting a new one.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _problem = $"The history file is {why} and could not be moved aside; close other SSMS windows and restart.";
            _log($"History: off, the file is {why} and could not be moved ({exception.GetType().Name}).");
        }
    }

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            Execute(connection, null, "PRAGMA secure_delete = ON;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // constant statements; values are parameters
        command.CommandText = sql;
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteScalar() is { } value and not DBNull ? value : null;
    }

    private static bool IsDamaged(SqliteException exception) => exception.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase;

    private static bool IsUnreadable(Exception exception) => exception is CryptographicException or InvalidDataException or JsonException;

    private static string Describe(Exception exception) => exception is SqliteException sqlite ? $"SQLite {sqlite.SqliteErrorCode}" : exception.GetType().Name;

    private sealed record LatestVersion(long Id, long StartedAt, byte[]? StoredConnection, StoredConnection? Connection, string? Text);
}
