using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Binding;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// CMP-010 against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with <c>SQLCOMPANION_TEST_SQL</c>):
/// with the database's own catalogue, each expanded batch returns exactly the columns of the original — same names,
/// order and types — so the expansion is a refactoring, not an approximation.
/// </summary>
public sealed class WildcardExpansionSqlTests : IAsyncLifetime
{
    private static readonly string? AdminConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string _database = "SqlcWildcard_" + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<string> _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Batches() =>
    [
        "SELECT * FROM dbo.Orders;",
        "SELECT o.*, c.Name FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId;",
        "SELECT * FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId;",
        "SELECT * FROM dbo.Orders JOIN dbo.Customers ON Customers.Id = Orders.CustomerId;",
        "SELECT dbo.Orders.* FROM dbo.Orders;",
        "SELECT * FROM dbo.Odd;",
        "SELECT * FROM dbo.OrderSummary;",
        "WITH x AS (SELECT Id, Name FROM dbo.Customers) SELECT * FROM x;",
        "SELECT * FROM (SELECT [Select] AS Key1, [a]]b], [Order Date] FROM dbo.Odd) AS d;",
        "CREATE TABLE #t (A int, B nvarchar(10));\nSELECT * FROM #t;",
        "DECLARE @v TABLE (X int, Y date);\nSELECT * FROM @v;",
        "DECLARE @v TABLE (X int);\nSELECT * FROM @v, dbo.Customers;",
        "SELECT TOP (5) * FROM dbo.Customers ORDER BY Name;",
        "SELECT DISTINCT c.* FROM dbo.Customers AS c WHERE EXISTS (SELECT * FROM dbo.Orders AS o WHERE o.CustomerId = c.Id);",
    ];

    public async ValueTask InitializeAsync()
    {
        if (AdminConnectionString is null)
        {
            return;
        }

        await ExecuteAsync("master", $"CREATE DATABASE [{_database}];");
        await ExecuteAsync(_database, """
            CREATE TABLE dbo.Customers (Id int NOT NULL PRIMARY KEY, Name nvarchar(100) NOT NULL);
            CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY, CustomerId int NOT NULL, [Order Date] date NULL, Total decimal(10, 2) NULL);
            CREATE TABLE dbo.Odd ([Select] int NULL, [a]]b] int NULL, [Order Date] datetime2 NULL);
            """);
        await ExecuteAsync(_database, "CREATE VIEW dbo.OrderSummary AS SELECT o.Id, c.Name AS Customer, o.Total FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId;");
    }

    public async ValueTask DisposeAsync()
    {
        if (AdminConnectionString is null)
        {
            return;
        }

        SqlConnection.ClearAllPools();
        await ExecuteAsync("master", $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}];");
    }

    [Theory]
    [MemberData(nameof(Batches))]
    public async Task TheExpandedBatch_ReturnsTheOriginalsColumns(string batch)
    {
        Assert.SkipWhen(AdminConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        using var connections = new DocumentConnections(provider: null, _log.Enqueue);
        const string Uri = "file:///wildcards.sql";
        var admin = new SqlConnectionStringBuilder(AdminConnectionString);
        connections.Set(Uri, new ConnectionSettings(admin.DataSource, _database, "sql", Encrypt: true, TrustServerCertificate: true) { UserName = admin.UserID, Password = admin.Password });
        await ReadyAsync(connections, Uri);

        var result = await new WildcardExpansionService(connections)
            .ExpandAsync(new DocumentSnapshot(Uri, 1, batch), new TextSpan(0, batch.Length), Ct);
        var expanded = batch;
        foreach (var edit in result.Edits.OrderByDescending(e => e.Span.Start))
        {
            expanded = expanded.Remove(edit.Span.Start, edit.Span.Length).Insert(edit.Span.Start, edit.NewText);
        }

        Assert.Null(result.Problem);
        Assert.NotEmpty(result.Edits);
        Assert.DoesNotContain("SELECT *", expanded.Replace("EXISTS (SELECT *", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(await ShapeAsync(batch), await ShapeAsync(expanded));
    }

    /// <summary>Every result set's column names and types, in order.</summary>
    private async Task<List<string>> ShapeAsync(string batch)
    {
        var builder = new SqlConnectionStringBuilder(AdminConnectionString) { InitialCatalog = _database };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(batch, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var shape = new List<string>();
        do
        {
            for (var i = 0; i < reader.FieldCount; i++)
            {
                shape.Add($"{reader.GetName(i)}:{reader.GetDataTypeName(i)}");
            }

            shape.Add("|");
        }
        while (await reader.NextResultAsync(Ct));

        return shape;
    }

    private static async Task ReadyAsync(DocumentConnections connections, string uri)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (connections.Status(uri).State != "ready")
        {
            Assert.True(DateTime.UtcNow < deadline, $"catalogue state {connections.Status(uri).State}: {connections.Status(uri).Error}");
            await Task.Delay(100, Ct);
        }
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        var builder = new SqlConnectionStringBuilder(AdminConnectionString) { InitialCatalog = database };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(Ct);
    }
}
