using System.Collections.Immutable;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine.Metadata;
using DbColumn = SqlCompanion.Engine.Metadata.DbColumn; // not System.Data.Common.DbColumn
using DbParameter = SqlCompanion.Engine.Metadata.DbParameter; // not System.Data.Common.DbParameter

namespace SqlCompanion.Metadata.SqlServer;

/// <summary>
/// SQL Server / Azure SQL catalogue provider (spike S3 → Phase 2). One connection per load; each catalogue section
/// is one round trip. Objects are published before columns (S3 F3/F10). A section the login cannot read becomes a
/// warning on the snapshot instead of failing the load (spec: inaccessible metadata must not prevent assistance).
/// </summary>
public sealed class SqlServerCatalogueProvider : ICatalogueProvider
{
    /// <summary>S3 token P2: no misses and no false positives over 19 schema changes, ≈ 15 ms p95 at 13.5k objects.</summary>
    internal const string StalenessTokenSql = """
        SELECT CONCAT(
            (SELECT CONCAT(COUNT_BIG(*), ':', CONVERT(varchar(30), MAX(o.modify_date), 126), ':',
                           CHECKSUM_AGG(CHECKSUM(o.object_id, o.modify_date)))
             FROM sys.objects AS o WHERE o.is_ms_shipped = 0), '|',
            (SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(CHECKSUM(s.schema_id, s.name))) FROM sys.schemas AS s), '|',
            (SELECT CONCAT(COUNT_BIG(*), ':', CHECKSUM_AGG(CHECKSUM(t.user_type_id, t.name)))
             FROM sys.types AS t WHERE t.is_user_defined = 1));
        """;

    private const string DatabaseInfoSql = "SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation')), SCHEMA_NAME();";

    private const string SchemasSql = "SELECT s.name FROM sys.schemas AS s;";

    /// <summary>Online databases the login can use: what a three-part name can reach.</summary>
    internal const string DatabasesSql = "SELECT d.name FROM sys.databases AS d WHERE d.state = 0 AND HAS_DBACCESS(d.name) = 1 ORDER BY d.name;";

    private const string TypesSql = "SELECT t.user_type_id, t.name, t.is_user_defined FROM sys.types AS t;";

    private const string ObjectsSql = """
        SELECT o.object_id, SCHEMA_NAME(o.schema_id), o.name, RTRIM(o.type)
        FROM sys.objects AS o
        WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'P', 'PC', 'X', 'FN', 'FS', 'IF', 'TF', 'FT', 'SN');
        """;

    private const string TableTypesSql = """
        SELECT tt.type_table_object_id, SCHEMA_NAME(tt.schema_id), tt.name
        FROM sys.table_types AS tt
        WHERE tt.is_user_defined = 1;
        """;

    private const string SynonymsSql = "SELECT s.object_id, s.base_object_name FROM sys.synonyms AS s;";

    private const string ColumnsSql = """
        SELECT c.object_id, c.column_id, c.name, c.user_type_id, c.max_length, c.precision, c.scale,
               c.is_nullable, c.is_identity, c.is_computed
        FROM sys.columns AS c
        JOIN sys.objects AS o ON o.object_id = c.object_id
        WHERE o.is_ms_shipped = 0 OR o.type = 'TT'
        ORDER BY c.object_id, c.column_id;
        """;

    private const string ParametersSql = """
        SELECT p.object_id, p.parameter_id, p.name, p.user_type_id, p.max_length, p.precision, p.scale,
               p.is_output, p.has_default_value
        FROM sys.parameters AS p
        JOIN sys.objects AS o ON o.object_id = p.object_id
        WHERE o.is_ms_shipped = 0
        ORDER BY p.object_id, p.parameter_id;
        """;

    private const string ForeignKeysSql = """
        SELECT fk.object_id, fk.name, fk.parent_object_id, fk.referenced_object_id, pc.name, rc.name
        FROM sys.foreign_keys AS fk
        JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
        JOIN sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
        JOIN sys.columns AS rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
        ORDER BY fk.object_id, fkc.constraint_column_id;
        """;

    private readonly Func<ConnectionKey, CancellationToken, Task<DbConnection>> _open;
    private readonly TimeProvider _time;

    /// <param name="open">Opens a connection to the key's server and database (credentials are the host's concern, spike S5).</param>
    /// <param name="time">Clock for <see cref="CatalogueSnapshot.LoadedAt"/>.</param>
    public SqlServerCatalogueProvider(Func<ConnectionKey, CancellationToken, Task<DbConnection>> open, TimeProvider? time = null)
    {
        _open = open ?? throw new ArgumentNullException(nameof(open));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>A provider whose connections use <paramref name="connectionString"/> with the key's server and database.</summary>
    public static SqlServerCatalogueProvider FromConnectionString(string connectionString, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        return new SqlServerCatalogueProvider(
            async (key, cancellationToken) =>
            {
                var builder = new SqlConnectionStringBuilder(connectionString)
                {
                    DataSource = key.Server,
                    InitialCatalog = key.Database,
                    ApplicationName = "SQL Companion",
                };
                var connection = new SqlConnection(builder.ConnectionString);
                try
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    return connection;
                }
                catch
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            },
            time);
    }

    public async ValueTask<string> GetStalenessTokenAsync(ConnectionKey connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var db = await _open(connection, cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            return await ReadTokenAsync(db, cancellationToken).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<CatalogueSnapshot> LoadAsync(ConnectionKey connection, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var db = await _open(connection, cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            // Token first: a change made while we load gives a newer token than this snapshot, so it is reloaded.
            var token = await ReadTokenAsync(db, cancellationToken).ConfigureAwait(false);
            var warnings = ImmutableArray.CreateBuilder<string>();

            string? collation = null;
            string? defaultSchema = null;
            await ReadAsync(db, "database", DatabaseInfoSql, r =>
            {
                collation = r.IsDBNull(0) ? null : r.GetString(0);
                defaultSchema = r.IsDBNull(1) ? null : r.GetString(1);
            }, warnings, cancellationToken).ConfigureAwait(false);
            var caseSensitive = collation is not null
                && (collation.Contains("_CS", StringComparison.OrdinalIgnoreCase) || collation.Contains("_BIN", StringComparison.OrdinalIgnoreCase));

            var schemas = ImmutableArray.CreateBuilder<string>();
            await ReadAsync(db, "schemas", SchemasSql, r => schemas.Add(r.GetString(0)), warnings, cancellationToken).ConfigureAwait(false);

            var databases = ImmutableArray.CreateBuilder<string>();
            await ReadAsync(db, "databases", DatabasesSql, r => databases.Add(r.GetString(0)), warnings, cancellationToken).ConfigureAwait(false);
            var databaseList = databases.ToImmutable();

            var types = new Dictionary<int, (string Name, bool UserDefined)>();
            await ReadAsync(db, "types", TypesSql, r => types[Int(r, 0)] = (r.GetString(1), r.GetBoolean(2)), warnings, cancellationToken).ConfigureAwait(false);

            // Object names are essential: a failure here fails the load (the cache keeps its previous snapshot).
            var objects = new Dictionary<int, DbObject>();
            await ReadAsync(db, "objects", ObjectsSql, r =>
            {
                var id = Int(r, 0);
                objects[id] = new DbObject(id, r.GetString(1), r.GetString(2), KindOf(r.GetString(3)));
            }, warnings: null, cancellationToken).ConfigureAwait(false);
            await ReadAsync(db, "table types", TableTypesSql, r =>
            {
                var id = Int(r, 0);
                objects[id] = new DbObject(id, r.GetString(1), r.GetString(2), DbObjectKind.TableType);
            }, warnings, cancellationToken).ConfigureAwait(false);
            await ReadAsync(db, "synonyms", SynonymsSql, r =>
            {
                var id = Int(r, 0);
                if (objects.TryGetValue(id, out var synonym))
                {
                    objects[id] = synonym with { SynonymTarget = r.IsDBNull(1) ? null : r.GetString(1) };
                }
            }, warnings, cancellationToken).ConfigureAwait(false);

            var schemaList = schemas.ToImmutable();
            yield return Snapshot(CatalogueCompleteness.ObjectsOnly, [.. objects.Values], [], warnings.ToImmutable());

            var columns = new Dictionary<int, ImmutableArray<DbColumn>.Builder>();
            await ReadAsync(db, "columns", ColumnsSql, r =>
            {
                var id = Int(r, 0);
                if (!objects.ContainsKey(id))
                {
                    return;
                }

                if (!columns.TryGetValue(id, out var list))
                {
                    columns[id] = list = ImmutableArray.CreateBuilder<DbColumn>();
                }

                list.Add(new DbColumn(
                    r.GetString(2), TypeName(types, Int(r, 3), Int(r, 4), Int(r, 5), Int(r, 6)), r.GetBoolean(7), list.Count + 1, r.GetBoolean(8), r.GetBoolean(9)));
            }, warnings, cancellationToken).ConfigureAwait(false);

            var parameters = new Dictionary<int, ImmutableArray<DbParameter>.Builder>();
            var returnTypes = new Dictionary<int, string>();
            await ReadAsync(db, "parameters", ParametersSql, r =>
            {
                var id = Int(r, 0);
                var type = TypeName(types, Int(r, 3), Int(r, 4), Int(r, 5), Int(r, 6));
                if (Int(r, 1) == 0)
                {
                    returnTypes[id] = type; // parameter 0 is a scalar function's return value
                    return;
                }

                if (!parameters.TryGetValue(id, out var list))
                {
                    parameters[id] = list = ImmutableArray.CreateBuilder<DbParameter>();
                }

                list.Add(new DbParameter(r.GetString(2), type, list.Count + 1, r.GetBoolean(7), r.GetBoolean(8)));
            }, warnings, cancellationToken).ConfigureAwait(false);

            var foreignKeys = new List<(int Id, string Name, int From, int To, List<string> FromColumns, List<string> ToColumns)>();
            await ReadAsync(db, "foreign keys", ForeignKeysSql, r =>
            {
                var id = Int(r, 0);
                if (foreignKeys.Count == 0 || foreignKeys[^1].Id != id)
                {
                    foreignKeys.Add((id, r.GetString(1), Int(r, 2), Int(r, 3), [], []));
                }

                foreignKeys[^1].FromColumns.Add(r.GetString(4));
                foreignKeys[^1].ToColumns.Add(r.GetString(5));
            }, warnings, cancellationToken).ConfigureAwait(false);

            var complete = objects.Values
                .Select(o => o with
                {
                    Columns = columns.TryGetValue(o.ObjectId, out var c) ? c.ToImmutable() : [],
                    Parameters = parameters.TryGetValue(o.ObjectId, out var p) ? p.ToImmutable() : [],
                    ReturnType = returnTypes.GetValueOrDefault(o.ObjectId),
                })
                .ToImmutableArray();
            yield return Snapshot(
                CatalogueCompleteness.Complete,
                complete,
                [.. foreignKeys.Select(f => new DbForeignKey(f.Name, f.From, f.To, [.. f.FromColumns], [.. f.ToColumns]))],
                warnings.ToImmutable());

            CatalogueSnapshot Snapshot(CatalogueCompleteness completeness, ImmutableArray<DbObject> items, ImmutableArray<DbForeignKey> keys, ImmutableArray<string> notes) =>
                new(connection, token, _time.GetUtcNow(), completeness, caseSensitive, defaultSchema, schemaList,
                    [.. items.OrderBy(o => o.Schema, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.Ordinal)], keys, notes)
                { Databases = databaseList, Collation = collation };
        }
    }

    internal static DbObjectKind KindOf(string type) => type switch
    {
        "U" => DbObjectKind.Table,
        "V" => DbObjectKind.View,
        "P" or "PC" or "X" => DbObjectKind.Procedure,
        "FN" or "FS" => DbObjectKind.ScalarFunction,
        "IF" or "TF" or "FT" => DbObjectKind.TableValuedFunction,
        "SN" => DbObjectKind.Synonym,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unexpected sys.objects type."),
    };

    private static async Task<string> ReadTokenAsync(DbConnection db, CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand();
        command.CommandText = StalenessTokenSql;
        command.CommandTimeout = 30;
        return (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString() ?? string.Empty;
    }

    /// <summary>Runs one section query. With <paramref name="warnings"/>, a database error becomes a warning; without, it propagates.</summary>
    private static async Task ReadAsync(
        DbConnection db, string section, string sql, Action<DbDataReader> row, ImmutableArray<string>.Builder? warnings, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = db.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = 120;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                row(reader);
            }
        }
        catch (DbException exception) when (warnings is not null && !cancellationToken.IsCancellationRequested)
        {
            var number = exception is SqlException sqlException ? $" (SQL error {sqlException.Number})" : string.Empty;
            warnings.Add($"{section}: not readable{number}");
        }
    }

    private static string TypeName(Dictionary<int, (string Name, bool UserDefined)> types, int userTypeId, int maxLength, int precision, int scale) =>
        types.TryGetValue(userTypeId, out var type) ? SqlTypeNames.Format(type.Name, maxLength, precision, scale, type.UserDefined) : "?";

    private static int Int(DbDataReader reader, int ordinal) => Convert.ToInt32(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
}
