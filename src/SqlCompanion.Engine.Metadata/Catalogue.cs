using System.Collections.Frozen;
using System.Collections.Immutable;

namespace SqlCompanion.Engine.Metadata;

/// <summary>
/// Identifies the scope of a metadata cache: one database on one server, seen by one login — two logins can see
/// different objects. Compared case-insensitively.
/// </summary>
/// <param name="Server">Server name as the host reports it.</param>
/// <param name="Database">Database name.</param>
/// <param name="Login">The SQL or Entra login; empty for Windows authentication, where the engine process runs as the
/// Windows user and one store belongs to one Windows user.</param>
public sealed record ConnectionKey(string Server, string Database, string Login = "")
{
    public bool Equals(ConnectionKey? other) =>
        other is not null
        && string.Equals(Server, other.Server, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Database, other.Database, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Login, other.Login, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(Server),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Database),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Login));

    public override string ToString() => Login.Length == 0 ? $"{Server}/{Database}" : $"{Server}/{Database} as {Login}";
}

public enum DbObjectKind
{
    Table,
    View,
    Procedure,
    ScalarFunction,
    TableValuedFunction,
    Synonym,
    TableType,
}

/// <summary>A column of a table, view, table-valued function or table type.</summary>
/// <param name="Name">Column name.</param>
/// <param name="DataType">Display form, e.g. <c>nvarchar(50)</c>, <c>decimal(10,2)</c>, <c>varchar(max)</c>.</param>
/// <param name="IsNullable">Whether the column accepts NULL.</param>
/// <param name="Ordinal">1-based position.</param>
/// <param name="IsIdentity">An identity column (not insertable by default).</param>
/// <param name="IsComputed">A computed column (never insertable).</param>
public sealed record DbColumn(string Name, string DataType, bool IsNullable, int Ordinal, bool IsIdentity = false, bool IsComputed = false);

/// <summary>A parameter of a procedure or function.</summary>
/// <param name="Name">Including the leading <c>@</c>.</param>
/// <param name="DataType">Display form, as for columns.</param>
/// <param name="Ordinal">1-based position.</param>
/// <param name="IsOutput">An OUTPUT parameter.</param>
/// <param name="HasDefault">Has a default value, so it may be omitted. SQL Server reports this only for CLR routines
/// (<c>sys.parameters.has_default_value</c> is 0 for T-SQL defaults); T-SQL defaults need the module definition parsed.</param>
public sealed record DbParameter(string Name, string DataType, int Ordinal, bool IsOutput, bool HasDefault);

/// <summary>A table, view, routine, synonym or table type. Columns and parameters are empty until loaded.</summary>
public sealed record DbObject(int ObjectId, string Schema, string Name, DbObjectKind Kind)
{
    public ImmutableArray<DbColumn> Columns { get; init; } = [];

    public ImmutableArray<DbParameter> Parameters { get; init; } = [];

    /// <summary>Return type of a scalar function.</summary>
    public string? ReturnType { get; init; }

    /// <summary>The object a synonym names, as written (<c>[db].[schema].[name]</c>).</summary>
    public string? SynonymTarget { get; init; }
}

/// <summary>A foreign key; columns are paired by position.</summary>
public sealed record DbForeignKey(string Name, int FromObjectId, int ToObjectId, ImmutableArray<string> FromColumns, ImmutableArray<string> ToColumns);

public enum CatalogueCompleteness
{
    /// <summary>Schemas and object names only: published first so name completion starts early (S3 F3/F10).</summary>
    ObjectsOnly,

    /// <summary>Columns, parameters and foreign keys included.</summary>
    Complete,
}

/// <summary>
/// An immutable catalogue snapshot. A refresh produces a new snapshot that replaces the old one atomically, so
/// readers never observe a partially refreshed catalogue. Name lookup follows the database collation's case rule.
/// </summary>
public sealed class CatalogueSnapshot
{
    private readonly FrozenDictionary<string, DbObject> _byQualifiedName;
    private readonly FrozenDictionary<string, ImmutableArray<DbObject>> _byName;
    private readonly FrozenDictionary<int, DbObject> _byId;

    public CatalogueSnapshot(
        ConnectionKey connection,
        string stalenessToken,
        DateTimeOffset loadedAt,
        CatalogueCompleteness completeness,
        bool isCaseSensitive,
        string? defaultSchema,
        ImmutableArray<string> schemas,
        ImmutableArray<DbObject> objects,
        ImmutableArray<DbForeignKey> foreignKeys,
        ImmutableArray<string> warnings,
        bool isVerified = true)
    {
        Connection = connection;
        IsVerified = isVerified;
        StalenessToken = stalenessToken;
        LoadedAt = loadedAt;
        Completeness = completeness;
        IsCaseSensitive = isCaseSensitive;
        DefaultSchema = defaultSchema;
        Schemas = schemas;
        Objects = objects;
        ForeignKeys = foreignKeys;
        Warnings = warnings;

        var comparer = isCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        _byQualifiedName = objects
            .GroupBy(o => o.Schema + "\u0001" + o.Name, comparer)
            .ToFrozenDictionary(g => g.Key, g => g.First(), comparer);
        _byName = objects
            .GroupBy(o => o.Name, comparer)
            .ToFrozenDictionary(g => g.Key, g => g.ToImmutableArray(), comparer);
        _byId = objects.ToFrozenDictionary(o => o.ObjectId);
    }

    public ConnectionKey Connection { get; }

    /// <summary>
    /// True when this process has checked the snapshot against the server: loaded from it, or its staleness token
    /// matched. A snapshot read from the local store is unverified until then — good enough for completion (marked
    /// stale, CMP-014), not for diagnostics that claim a name does not exist (ANA-002).
    /// </summary>
    public bool IsVerified { get; }

    /// <summary>Compared with the provider's current token to detect a schema change.</summary>
    public string StalenessToken { get; }

    /// <summary>Surfaced to users when assistance relies on stale metadata (CMP-014).</summary>
    public DateTimeOffset LoadedAt { get; }

    public CatalogueCompleteness Completeness { get; }

    /// <summary>From the database collation (<c>_CS</c> or binary): identifiers compare case-sensitively.</summary>
    public bool IsCaseSensitive { get; }

    /// <summary>The database's collation, e.g. <c>Latin1_General_100_CI_AS</c>; null when it is not known.</summary>
    public string? Collation { get; init; }

    /// <summary>The login's default schema, searched first for one-part names.</summary>
    public string? DefaultSchema { get; }

    public ImmutableArray<string> Schemas { get; }

    /// <summary>
    /// Online databases on the server that the login can use (<c>HAS_DBACCESS</c>), for three-part names. Read with the
    /// rest of the catalogue: a database created later appears at the next reload.
    /// </summary>
    public ImmutableArray<string> Databases { get; init; } = [];

    /// <summary>Accessible objects. Objects the login cannot see are absent, not errors.</summary>
    public ImmutableArray<DbObject> Objects { get; }

    public ImmutableArray<DbForeignKey> ForeignKeys { get; }

    /// <summary>Catalogue sections that could not be read (e.g. permission denied); the rest is still usable.</summary>
    public ImmutableArray<string> Warnings { get; }

    public DbObject? Find(string schema, string name) =>
        _byQualifiedName.GetValueOrDefault(schema + "\u0001" + name);

    public DbObject? FindById(int objectId) => _byId.GetValueOrDefault(objectId);

    /// <summary>Every object with this name, in any schema (the binder applies resolution rules).</summary>
    public ImmutableArray<DbObject> FindByName(string name) => _byName.GetValueOrDefault(name, []);

    /// <summary>
    /// SQL Server's rule for a one-part name: the default schema, then <c>dbo</c>.
    /// </summary>
    public DbObject? Resolve(string name) =>
        (DefaultSchema is null ? null : Find(DefaultSchema, name)) ?? Find("dbo", name);

    /// <summary>The same snapshot, marked verified; shares the lookup indexes (no rebuild).</summary>
    internal CatalogueSnapshot AsVerified() => IsVerified ? this : new CatalogueSnapshot(this);

    private CatalogueSnapshot(CatalogueSnapshot unverified)
    {
        Connection = unverified.Connection;
        StalenessToken = unverified.StalenessToken;
        LoadedAt = unverified.LoadedAt;
        Completeness = unverified.Completeness;
        IsCaseSensitive = unverified.IsCaseSensitive;
        Collation = unverified.Collation;
        DefaultSchema = unverified.DefaultSchema;
        Schemas = unverified.Schemas;
        Databases = unverified.Databases;
        Objects = unverified.Objects;
        ForeignKeys = unverified.ForeignKeys;
        Warnings = unverified.Warnings;
        IsVerified = true;
        _byQualifiedName = unverified._byQualifiedName;
        _byName = unverified._byName;
        _byId = unverified._byId;
    }
}

/// <summary>
/// Durable copies of complete snapshots, so a new process starts from the last known catalogue instead of the server
/// (roadmap Phase 2). Implementations never throw for a missing, outdated or damaged entry: it is a cache.
/// </summary>
public interface ICatalogueStore
{
    /// <summary>The last complete snapshot saved for <paramref name="key"/>, unverified; null if none is usable.</summary>
    ValueTask<CatalogueSnapshot?> LoadAsync(ConnectionKey key, CancellationToken cancellationToken);

    /// <summary>Saves a complete snapshot, replacing the previous one for its database.</summary>
    ValueTask SaveAsync(CatalogueSnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>Database-specific metadata loader (SQL Server / Azure SQL: <c>SqlCompanion.Metadata.SqlServer</c>).</summary>
public interface ICatalogueProvider
{
    /// <summary>
    /// Yields an <see cref="CatalogueCompleteness.ObjectsOnly"/> snapshot as soon as object names are read, then the
    /// <see cref="CatalogueCompleteness.Complete"/> one. Both carry the staleness token read before loading began,
    /// so a schema change made during the load is caught by the next probe.
    /// </summary>
    IAsyncEnumerable<CatalogueSnapshot> LoadAsync(ConnectionKey connection, CancellationToken cancellationToken);

    /// <summary>
    /// Cheap probe used to decide whether to reload. Not <c>MAX(modify_date)</c> alone: spike S3 showed it misses drops of
    /// non-latest objects and schema / user-type changes; the SQL Server token adds counts and checksums (S3 token P2).
    /// </summary>
    ValueTask<string> GetStalenessTokenAsync(ConnectionKey connection, CancellationToken cancellationToken);
}
