using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Metadata.Sqlite;

/// <summary>
/// Complete catalogue snapshots in a local SQLite database, one row per <c>(server, database, login)</c>: the snapshot is a
/// Brotli-compressed JSON document with a format number, so a save replaces it atomically and a format change simply
/// misses. WAL mode and a busy timeout let several engine processes (one per SSMS instance) share the file.
/// </summary>
/// <remarks>
/// It is a cache, not a source of truth: a missing, outdated or damaged entry reads as a miss, a damaged file is
/// recreated, and a store that cannot be opened turns itself off — completion never fails because of it. Snapshots
/// come back unverified (<see cref="CatalogueSnapshot.IsVerified"/>). The least recently used entries beyond
/// <c>capacity</c> are evicted on save. Log lines carry no server, database or object names.
/// </remarks>
public sealed class SqliteCatalogueStore : ICatalogueStore
{
    /// <summary>Payload format; bump on any change to <see cref="StoredCatalogue"/> or its types.</summary>
    internal const int Format = 3;

    private const int SchemaVersion = 2;
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    private readonly string _path;
    private readonly string _connectionString;
    private readonly Action<string> _log;
    private readonly int _capacity;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private State _state;

    /// <param name="path">Database file; its directory is created if needed.</param>
    /// <param name="log">Diagnostics sink: categories and counts only.</param>
    /// <param name="capacity">Databases kept; least recently used beyond this are evicted.</param>
    /// <param name="time">Clock for use and save times (tests).</param>
    public SqliteCatalogueStore(string path, Action<string>? log = null, int capacity = 64, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _path = Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 10, // seconds; also how long a writer waits for another process's lock
        }.ToString();
        _log = log ?? (_ => { });
        _capacity = capacity;
        _time = time ?? TimeProvider.System;
    }

    private enum State
    {
        Unopened,
        Ready,
        Disabled,
    }

    /// <summary>The default location: per user, outside roaming profiles.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlCompanion", "catalogue.db");

    public ValueTask<CatalogueSnapshot?> LoadAsync(ConnectionKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Run("load", () => Load(key)));
    }

    public ValueTask SaveAsync(CatalogueSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.Completeness == CatalogueCompleteness.Complete)
        {
            Run("save", () => { Save(snapshot); return (CatalogueSnapshot?)null; });
        }

        return ValueTask.CompletedTask;
    }

    // Microsoft.Data.Sqlite completes its async APIs synchronously, so the work is synchronous and serialised per
    // instance; the cache calls the store from the thread pool, never from a request thread.
    private CatalogueSnapshot? Run(string operation, Func<CatalogueSnapshot?> work)
    {
        lock (_gate)
        {
            if (!Open())
            {
                return null;
            }

            try
            {
                return work();
            }
            catch (SqliteException exception) when (IsDamaged(exception))
            {
                _log($"Catalogue store: damaged file during {operation}; recreating it.");
                Recreate();
                return null;
            }
            catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
            {
                _log($"Catalogue store: {operation} failed ({exception.GetType().Name}{(exception is SqliteException sqlite ? $" {sqlite.SqliteErrorCode}" : string.Empty)}).");
                return null;
            }
        }
    }

    private CatalogueSnapshot? Load(ConnectionKey key)
    {
        using var connection = Connect();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT format, payload FROM catalogue WHERE server_key = $server AND database_key = $database AND login_key = $login;";
        AddKey(select, key);
        int format;
        byte[] payload;
        using (var reader = select.ExecuteReader())
        {
            if (!reader.Read())
            {
                return null;
            }

            format = reader.GetInt32(0);
            payload = (byte[])reader.GetValue(1);
        }

        if (format != Format)
        {
            return null; // written by another version: the next complete load replaces it
        }

        StoredCatalogue? stored;
        try
        {
            stored = Decode(payload);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or NotSupportedException)
        {
            _log($"Catalogue store: unreadable entry dropped ({exception.GetType().Name}).");
            Execute(connection, "DELETE FROM catalogue WHERE server_key = $server AND database_key = $database AND login_key = $login;", key);
            return null;
        }

        if (stored is null)
        {
            return null;
        }

        using (var touch = connection.CreateCommand())
        {
            touch.CommandText = "UPDATE catalogue SET used_at = $now WHERE server_key = $server AND database_key = $database AND login_key = $login;";
            AddKey(touch, key);
            touch.Parameters.AddWithValue("$now", Now());
            touch.ExecuteNonQuery();
        }

        return new CatalogueSnapshot(
            key,
            stored.StalenessToken,
            stored.LoadedAt,
            CatalogueCompleteness.Complete,
            stored.IsCaseSensitive,
            stored.DefaultSchema,
            stored.Schemas.IsDefault ? [] : stored.Schemas,
            stored.Objects.IsDefault ? [] : stored.Objects,
            stored.ForeignKeys.IsDefault ? [] : stored.ForeignKeys,
            stored.Warnings.IsDefault ? [] : stored.Warnings,
            isVerified: false)
        {
            Databases = stored.Databases.IsDefault ? [] : stored.Databases, // absent in stores written before 0.19.0
            Collation = stored.Collation,
        };
    }

    private void Save(CatalogueSnapshot snapshot)
    {
        var payload = Encode(new StoredCatalogue(
            snapshot.StalenessToken, snapshot.LoadedAt, snapshot.IsCaseSensitive, snapshot.DefaultSchema,
            snapshot.Schemas, snapshot.Objects, snapshot.ForeignKeys, snapshot.Warnings, snapshot.Databases, snapshot.Collation));

        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO catalogue (server_key, database_key, login_key, format, staleness_token, loaded_at, saved_at, used_at, payload)
                VALUES ($server, $database, $login, $format, $token, $loaded, $now, $now, $payload)
                ON CONFLICT (server_key, database_key, login_key) DO UPDATE SET
                    format = excluded.format, staleness_token = excluded.staleness_token, loaded_at = excluded.loaded_at,
                    saved_at = excluded.saved_at, used_at = excluded.used_at, payload = excluded.payload;
                """;
            AddKey(upsert, snapshot.Connection);
            upsert.Parameters.AddWithValue("$format", Format);
            upsert.Parameters.AddWithValue("$token", snapshot.StalenessToken);
            upsert.Parameters.AddWithValue("$loaded", snapshot.LoadedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            upsert.Parameters.AddWithValue("$now", Now());
            upsert.Parameters.AddWithValue("$payload", payload);
            upsert.ExecuteNonQuery();
        }

        using (var evict = connection.CreateCommand())
        {
            evict.Transaction = transaction;
            evict.CommandText = """
                DELETE FROM catalogue WHERE (server_key, database_key, login_key) NOT IN
                    (SELECT server_key, database_key, login_key FROM catalogue ORDER BY used_at DESC LIMIT $capacity);
                """;
            evict.Parameters.AddWithValue("$capacity", _capacity);
            evict.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>Creates the schema once per instance; a damaged file is recreated, any other failure disables the store.</summary>
    private bool Open()
    {
        if (_state != State.Unopened)
        {
            return _state == State.Ready;
        }

        try
        {
            CreateSchema();
            _state = State.Ready;
        }
        catch (SqliteException exception) when (IsDamaged(exception))
        {
            _log("Catalogue store: damaged file; recreating it.");
            _state = Recreate() ? State.Ready : State.Disabled;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            _log($"Catalogue store: unavailable ({exception.GetType().Name}); catalogues will load from the server only.");
            _state = State.Disabled;
        }

        return _state == State.Ready;
    }

    /// <summary>
    /// Schema 2 keys by login as well (S5). An older schema is dropped — the store is a cache — inside one transaction,
    /// so two engines starting together cannot interleave; a newer schema belongs to a newer engine and is left alone.
    /// </summary>
    private void CreateSchema()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var connection = Connect();
        Execute(connection, "PRAGMA journal_mode = WAL;");
        using var transaction = connection.BeginTransaction(deferred: false);
        long version;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "PRAGMA user_version;";
            version = (long)read.ExecuteScalar()!;
        }

        if (version > SchemaVersion)
        {
            throw new IOException("The catalogue store was written by a newer version.");
        }

        if (version < SchemaVersion)
        {
            using var migrate = connection.CreateCommand();
            migrate.Transaction = transaction;
            migrate.CommandText = $"""
                DROP TABLE IF EXISTS catalogue;
                CREATE TABLE catalogue (
                    server_key      TEXT    NOT NULL,
                    database_key    TEXT    NOT NULL,
                    login_key       TEXT    NOT NULL,
                    format          INTEGER NOT NULL,
                    staleness_token TEXT    NOT NULL,
                    loaded_at       TEXT    NOT NULL,
                    saved_at        TEXT    NOT NULL,
                    used_at         TEXT    NOT NULL,
                    payload         BLOB    NOT NULL,
                    PRIMARY KEY (server_key, database_key, login_key)
                ) WITHOUT ROWID;
                PRAGMA user_version = {SchemaVersion};
                """;
            migrate.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private bool Recreate()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            {
                File.Delete(file);
            }

            CreateSchema();
            return true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            _log($"Catalogue store: could not recreate ({exception.GetType().Name}); disabled.");
            _state = State.Disabled;
            return false;
        }
    }

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql, ConnectionKey? key = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (key is not null)
        {
            AddKey(command, key);
        }

        command.ExecuteNonQuery();
    }

    /// <summary>Keys compare as <see cref="ConnectionKey"/> does: ordinal, ignoring case.</summary>
    private static void AddKey(SqliteCommand command, ConnectionKey key)
    {
        command.Parameters.AddWithValue("$server", key.Server.ToUpperInvariant());
        command.Parameters.AddWithValue("$database", key.Database.ToUpperInvariant());
        command.Parameters.AddWithValue("$login", key.Login.ToUpperInvariant());
    }

    private static bool IsDamaged(SqliteException exception) =>
        exception.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase;

    private string Now() => _time.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    internal static byte[] Encode(StoredCatalogue catalogue)
    {
        using var buffer = new MemoryStream();
        using (var brotli = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            JsonSerializer.Serialize(brotli, catalogue, StoreJsonContext.Default.StoredCatalogue);
        }

        return buffer.ToArray();
    }

    internal static StoredCatalogue? Decode(byte[] payload)
    {
        using var brotli = new BrotliStream(new MemoryStream(payload), CompressionMode.Decompress);
        return JsonSerializer.Deserialize(brotli, StoreJsonContext.Default.StoredCatalogue);
    }
}

/// <summary>The persisted form of a complete snapshot (format <see cref="SqliteCatalogueStore.Format"/>).</summary>
internal sealed record StoredCatalogue(
    string StalenessToken,
    DateTimeOffset LoadedAt,
    bool IsCaseSensitive,
    string? DefaultSchema,
    ImmutableArray<string> Schemas,
    ImmutableArray<DbObject> Objects,
    ImmutableArray<DbForeignKey> ForeignKeys,
    ImmutableArray<string> Warnings,
    ImmutableArray<string> Databases = default,
    string? Collation = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, UseStringEnumConverter = true)]
[JsonSerializable(typeof(StoredCatalogue))]
internal sealed partial class StoreJsonContext : JsonSerializerContext;
