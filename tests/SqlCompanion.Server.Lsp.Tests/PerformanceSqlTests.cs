using Microsoft.Data.SqlClient;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Metadata.SqlServer;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// ANA-006 against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with <c>SQLCOMPANION_TEST_SQL</c>).
/// SQL Server itself says whether a condition can be answered by a search: with the hint <c>FORCESEEK (index (column))</c>
/// a query compiles only if it can, and gives error 8622 otherwise.
/// </summary>
public sealed class PerformanceSqlTests(PerformanceSqlTests.Databases databases) : IClassFixture<PerformanceSqlTests.Databases>
{
    /// <summary>What is reported cannot be searched, and what the message advises can, and finds the same rows.</summary>
    [Theory]
    [InlineData("dt", "YEAR(dt) = 2026", "dt >= '20260101' AND dt < '20270101'")]
    [InlineData("dt", "DATEPART(year, dt) = 2026", "dt >= '20260101' AND dt < '20270101'")]
    [InlineData("dt", "EOMONTH(dt) = '20260228'", "dt >= '20260201' AND dt < '20260301'")]
    [InlineData("dt", "DATETRUNC(month, dt) = '20260201'", "dt >= '20260201' AND dt < '20260301'")]
    [InlineData("dt", "FORMAT(dt, 'yyyy-MM') = '2026-02'", "dt >= '20260201' AND dt < '20260301'")]
    [InlineData("dt", "CONVERT(char(8), dt, 112) = '20260203'", "dt >= '20260203' AND dt < '20260204'")]
    [InlineData("dto", "CAST(dto AS date) = '20260203'", "dto >= '20260203' AND dto < '20260204'")]
    [InlineData("dt", "DATEADD(day, 7, dt) > '20260301'", "dt > DATEADD(day, -7, '20260301')")]
    [InlineData("dt", "DATEDIFF(day, dt, '20260301') < 7", "dt >= DATEADD(day, -6, '20260301')")]
    [InlineData("dt", "dt + 7 > '20260301'", "dt > DATEADD(day, -7, '20260301')")]
    [InlineData("i", "i + 1 = 5", "i = 5 - 1")]
    [InlineData("i", "i * 2 >= 11", "i >= 11 / 2.0")]
    [InlineData("i", "i * 2 = 10", "i = 10 / 2.0")]
    [InlineData("i", "CAST(i AS varchar(10)) = '5'", "i = 5")]
    [InlineData("i", "COALESCE(i, 0) = 5", "i = 5")]
    [InlineData("n", "ISNULL(n, 0) = 5", "n = 5")]
    [InlineData("n", "ISNULL(n, 0) = 0", "(n = 0 OR n IS NULL)")]
    [InlineData("v", "UPPER(v) = 'V5'", "v = 'V5'")]
    [InlineData("v", "RTRIM(v) = 'v5'", "v = 'v5'")]
    [InlineData("v", "LEFT(v, 2) = 'v5'", "v LIKE 'v5%'")]
    [InlineData("v", "SUBSTRING(v, 1, 2) = 'v5'", "v LIKE 'v5%'")]
    [InlineData("v", "CHARINDEX('v5', v) = 1", "v LIKE 'v5%'")]
    [InlineData("code", "code = 5", "code = '5'")]
    [InlineData("ncode", "ncode IN (5, 6)", "ncode IN ('5', '6')")]
    [InlineData("code", "code = @i", "code = CONVERT(varchar(20), @i)")]
    [InlineData("v", "v LIKE '%5'", null)]
    [InlineData("v", "v LIKE '_5%'", null)]
    [InlineData("v", "v LIKE '[^a]5%'", null)]
    [InlineData("i", "i LIKE '5%'", null)]
    public async Task WhatIsReported_CannotBeSearched_AndTheAdviceCan(string column, string condition, string? advised)
    {
        Assert.SkipWhen(Database.Admin is null, "SQLCOMPANION_TEST_SQL is not set");
        foreach (var database in new[] { databases.Sql, databases.Windows })
        {
            Assert.Single(await FindAsync(database, condition));
            Assert.False(await CanSeekAsync(database, column, condition), condition);
            if (advised is not null)
            {
                Assert.Empty(await FindAsync(database, advised));
                Assert.True(await CanSeekAsync(database, column, advised), advised);
                Assert.Equal(await RowsAsync(database, condition), await RowsAsync(database, advised));
            }
        }
    }

    [Theory]
    [InlineData("dt", "CAST(dt AS date) = '20260203'")]
    [InlineData("dt", "CONVERT(date, dt) BETWEEN '20260203' AND '20260205'")]
    [InlineData("i", "CAST(i AS bigint) = 5")]
    [InlineData("i", "ISNULL(i, 0) = 5")]
    [InlineData("i", "i = '5'")]
    [InlineData("i", "i = @u")]
    [InlineData("dt", "dt = '20260203'")]
    [InlineData("v", "v LIKE '[uv]5%'")]
    [InlineData("v", "v LIKE 5")]
    [InlineData("nv", "nv = 'v5'")]
    [InlineData("v", "v = @s")]
    public async Task WhatIsPassedOver_CanBeSearched(string column, string condition)
    {
        Assert.SkipWhen(Database.Admin is null, "SQLCOMPANION_TEST_SQL is not set");
        foreach (var database in new[] { databases.Sql, databases.Windows })
        {
            Assert.Empty(await FindAsync(database, condition));
            Assert.True(await CanSeekAsync(database, column, condition), condition);
        }
    }

    [Theory]
    [InlineData("v = N'v5'")]
    [InlineData("v = @u")]
    [InlineData("v LIKE N'v5%'")]
    [InlineData("v IN (N'v5', N'v6')")]
    public async Task NvarcharText_StopsTheSearch_UnderASqlCollationOnly(string condition)
    {
        Assert.SkipWhen(Database.Admin is null, "SQLCOMPANION_TEST_SQL is not set");
        Assert.Equal(PerformanceDiagnosticIds.ConvertedColumn, Assert.Single(await FindAsync(databases.Sql, condition)).Id);
        Assert.False(await CanSeekAsync(databases.Sql, "v", condition));
        Assert.Empty(await FindAsync(databases.Windows, condition));
        Assert.True(await CanSeekAsync(databases.Windows, "v", condition));
    }

    private const string Variables = "DECLARE @i int = 5, @s varchar(20) = 'v5', @u nvarchar(20) = N'5'; ";

    private static async Task<IReadOnlyList<Diagnostic>> FindAsync(Database database, string condition) =>
        await new PerformanceDiagnosticService(database).GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, $"{Variables}SELECT id FROM dbo.t WHERE {condition};"), Ct);

    private static async Task<bool> CanSeekAsync(Database database, string column, string condition)
    {
        await using var connection = await database.OpenAsync();
        await using var command = new SqlCommand("SET NOEXEC ON;", connection);
        await command.ExecuteNonQueryAsync(Ct);
        command.CommandText = $"{Variables}SELECT id FROM dbo.t WITH (FORCESEEK (ix_{column} ({column}))) WHERE {condition};";
        try
        {
            await command.ExecuteNonQueryAsync(Ct);
            return true;
        }
        catch (SqlException e) when (e.Number == 8622)
        {
            return false;
        }
    }

    private static async Task<List<int>> RowsAsync(Database database, string condition)
    {
        await using var connection = await database.OpenAsync();
        await using var command = new SqlCommand($"{Variables}SELECT id FROM dbo.t WHERE {condition} ORDER BY id;", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<int>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetInt32(0));
        }

        Assert.True(rows.Count is > 0 and < 3000, $"{condition} finds {rows.Count} rows, which tells nothing");
        return rows;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One database per kind of collation, with an index on every column of <c>dbo.t</c>.</summary>
    public sealed class Databases : IAsyncLifetime
    {
        internal Database Sql { get; } = new("SQL_Latin1_General_CP1_CI_AS");

        internal Database Windows { get; } = new("Latin1_General_100_CI_AS");

        public async ValueTask InitializeAsync()
        {
            if (Database.Admin is not null)
            {
                await Task.WhenAll(Sql.CreateAsync(), Windows.CreateAsync());
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Database.Admin is not null)
            {
                await Task.WhenAll(Sql.DropAsync(), Windows.DropAsync());
            }
        }
    }

    internal sealed class Database(string collation) : ICatalogueSource
    {
        internal static readonly string? Admin = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");

        private readonly string _name = $"sqlwc_perf_{Guid.NewGuid():N}";
        private CatalogueSnapshot? _catalogue;

        public CatalogueSnapshot? GetCatalogue(string documentUri) => _catalogue;

        public async Task CreateAsync()
        {
            await ExecuteAsync(Admin!, $"CREATE DATABASE [{_name}] COLLATE {collation};");
            await ExecuteAsync(ConnectionString, """
                CREATE TABLE dbo.t (id int IDENTITY PRIMARY KEY, i int NOT NULL, n int NULL, dt datetime NOT NULL, dto datetimeoffset NOT NULL, v varchar(20) NOT NULL, nv nvarchar(20) NOT NULL, code varchar(20) NOT NULL, ncode nvarchar(20) NOT NULL);
                INSERT INTO dbo.t (i, n, dt, dto, v, nv, code, ncode)
                SELECT value, NULLIF(value % 9, 8), DATEADD(hour, 5 * value, '20251201'), DATEADD(hour, 5 * value, '20251201'), CONCAT('v', value), CONCAT('v', value), value, value
                FROM GENERATE_SERIES(0, 2999);
                CREATE INDEX ix_i ON dbo.t (i); CREATE INDEX ix_n ON dbo.t (n); CREATE INDEX ix_dt ON dbo.t (dt); CREATE INDEX ix_dto ON dbo.t (dto); CREATE INDEX ix_v ON dbo.t (v); CREATE INDEX ix_nv ON dbo.t (nv);
                CREATE INDEX ix_code ON dbo.t (code); CREATE INDEX ix_ncode ON dbo.t (ncode);
                """);
            var provider = SqlServerCatalogueProvider.FromConnectionString(Admin!);
            await foreach (var snapshot in provider.LoadAsync(new ConnectionKey(new SqlConnectionStringBuilder(Admin).DataSource, _name), Ct))
            {
                _catalogue = snapshot;
            }
        }

        public async Task<SqlConnection> OpenAsync()
        {
            var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync(Ct);
            return connection;
        }

        public async Task DropAsync() =>
            await ExecuteAsync(Admin!, $"IF DB_ID('{_name}') IS NOT NULL BEGIN ALTER DATABASE [{_name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_name}]; END");

        private string ConnectionString => new SqlConnectionStringBuilder(Admin) { InitialCatalog = _name, Pooling = false }.ConnectionString;

        private static async Task ExecuteAsync(string connectionString, string sql)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
