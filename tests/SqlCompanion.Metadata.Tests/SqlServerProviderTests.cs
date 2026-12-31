using Microsoft.Data.SqlClient;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Metadata.SqlServer;

namespace SqlCompanion.Metadata.Tests;

/// <summary>
/// Against a real SQL Server: set <c>SQLCOMPANION_TEST_SQL</c> to a connection string for <c>master</c> on a server
/// where the login may create databases (CI runs a SQL Server 2025 container). Skipped otherwise. Each test class
/// instance creates and drops its own database.
/// </summary>
public sealed class SqlServerProviderTests : IAsyncLifetime
{
    private static readonly string? MasterConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");

    private static readonly string[] Fixture =
    [
        "CREATE SCHEMA sales;",
        "CREATE TYPE dbo.Phone FROM varchar(20) NULL;",
        "CREATE TYPE dbo.IdList AS TABLE (Id int NOT NULL);",
        """
        CREATE TABLE dbo.Customer (
            Id int IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Customer PRIMARY KEY,
            Name nvarchar(100) NOT NULL,
            Phone dbo.Phone NULL,
            Balance decimal(10, 2) NULL,
            Notes nvarchar(max) NULL,
            CreatedAt datetime2(3) NOT NULL,
            NameUpper AS UPPER(Name));
        """,
        """
        CREATE TABLE sales.[Order] (
            Id int NOT NULL CONSTRAINT PK_Order PRIMARY KEY,
            CustomerId int NOT NULL CONSTRAINT FK_Order_Customer REFERENCES dbo.Customer (Id),
            Total money NULL);
        """,
        "CREATE VIEW sales.OrderTotals AS SELECT CustomerId, SUM(Total) AS Total FROM sales.[Order] GROUP BY CustomerId;",
        "CREATE PROCEDURE dbo.GetCustomer @Id int, @Name nvarchar(100) = NULL OUTPUT AS SELECT @Id;",
        "CREATE FUNCTION dbo.Twice (@x int) RETURNS bigint AS BEGIN RETURN @x * 2; END;",
        "CREATE FUNCTION sales.OrdersFor (@CustomerId int) RETURNS TABLE AS RETURN SELECT Id, Total FROM sales.[Order] WHERE CustomerId = @CustomerId;",
        "CREATE SYNONYM dbo.Orders FOR sales.[Order];",
    ];

    private readonly string _database = "SqlcMetaTest_" + Guid.NewGuid().ToString("N");
    private SqlServerCatalogueProvider? _provider;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConnectionKey Key => new(new SqlConnectionStringBuilder(MasterConnectionString).DataSource, _database);

    public async ValueTask InitializeAsync()
    {
        if (MasterConnectionString is null)
        {
            return;
        }

        await ExecuteAsync("master", $"CREATE DATABASE [{_database}];");
        foreach (var batch in Fixture)
        {
            await ExecuteAsync(_database, batch);
        }

        _provider = SqlServerCatalogueProvider.FromConnectionString(MasterConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        if (MasterConnectionString is null)
        {
            return;
        }

        SqlConnection.ClearAllPools();
        await ExecuteAsync("master", $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}];");
    }

    [Fact]
    public async Task Load_PublishesObjectNamesFirst_ThenEverything()
    {
        Assert.SkipWhen(MasterConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");

        var snapshots = new List<CatalogueSnapshot>();
        await foreach (var snapshot in _provider!.LoadAsync(Key, Ct))
        {
            snapshots.Add(snapshot);
        }

        Assert.Equal([CatalogueCompleteness.ObjectsOnly, CatalogueCompleteness.Complete], snapshots.Select(s => s.Completeness));
        Assert.All(snapshots[0].Objects, o => Assert.Empty(o.Columns));
        Assert.Equal(snapshots[0].StalenessToken, snapshots[1].StalenessToken);

        var catalogue = snapshots[1];
        Assert.Empty(catalogue.Warnings);
        Assert.False(catalogue.IsCaseSensitive);
        Assert.Contains("_CI_AS", catalogue.Collation, StringComparison.Ordinal);
        Assert.Equal("dbo", catalogue.DefaultSchema);
        Assert.Contains("sales", catalogue.Schemas);
        Assert.Equal(
            [
                ("dbo", "Customer", DbObjectKind.Table), ("dbo", "GetCustomer", DbObjectKind.Procedure), ("dbo", "IdList", DbObjectKind.TableType),
                ("dbo", "Orders", DbObjectKind.Synonym), ("dbo", "Twice", DbObjectKind.ScalarFunction), ("sales", "Order", DbObjectKind.Table),
                ("sales", "OrderTotals", DbObjectKind.View), ("sales", "OrdersFor", DbObjectKind.TableValuedFunction), // ordinal: 'T' < 's'
            ],
            catalogue.Objects.Select(o => (o.Schema, o.Name, o.Kind)));
    }

    [Fact]
    public async Task Load_DescribesColumnsParametersKeysAndSynonyms()
    {
        Assert.SkipWhen(MasterConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");

        var catalogue = await CompleteAsync();

        var customer = catalogue.Find("dbo", "Customer")!;
        Assert.Equal(
            [
                new DbColumn("Id", "int", false, 1, IsIdentity: true),
                new DbColumn("Name", "nvarchar(100)", false, 2),
                new DbColumn("Phone", "Phone", true, 3),
                new DbColumn("Balance", "decimal(10,2)", true, 4),
                new DbColumn("Notes", "nvarchar(max)", true, 5),
                new DbColumn("CreatedAt", "datetime2(3)", false, 6),
                new DbColumn("NameUpper", "nvarchar(100)", true, 7, IsComputed: true),
            ],
            customer.Columns);

        Assert.Equal(["Id"], catalogue.Find("dbo", "IdList")!.Columns.Select(c => c.Name));
        Assert.Equal(["CustomerId", "Total"], catalogue.Find("sales", "OrderTotals")!.Columns.Select(c => c.Name));
        Assert.Equal(["Id", "Total"], catalogue.Find("sales", "OrdersFor")!.Columns.Select(c => c.Name));

        var procedure = catalogue.Find("dbo", "GetCustomer")!;
        Assert.Equal([("@Id", "int", false), ("@Name", "nvarchar(100)", true)], procedure.Parameters.Select(p => (p.Name, p.DataType, p.IsOutput)));
        Assert.Equal("bigint", catalogue.Find("dbo", "Twice")!.ReturnType);
        Assert.Contains("Order", catalogue.Find("dbo", "Orders")!.SynonymTarget, StringComparison.Ordinal);

        var key = Assert.Single(catalogue.ForeignKeys);
        Assert.Equal("FK_Order_Customer", key.Name);
        Assert.Equal((catalogue.Find("sales", "Order")!.ObjectId, customer.ObjectId), (key.FromObjectId, key.ToObjectId));
        Assert.Equal(["CustomerId"], key.FromColumns);
        Assert.Equal(["Id"], key.ToColumns);
    }

    [Fact]
    public async Task StalenessToken_ChangesWithTheSchema_NotWithData()
    {
        Assert.SkipWhen(MasterConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");

        var before = await _provider!.GetStalenessTokenAsync(Key, Ct);
        await ExecuteAsync(_database, "INSERT INTO sales.[Order] (Id, CustomerId, Total) SELECT 1, Id, 10 FROM dbo.Customer;");
        Assert.Equal(before, await _provider.GetStalenessTokenAsync(Key, Ct));

        await ExecuteAsync(_database, "DROP SYNONYM dbo.Orders;"); // a drop of a non-latest object: MAX(modify_date) would miss it
        Assert.NotEqual(before, await _provider.GetStalenessTokenAsync(Key, Ct));
    }

    [Fact]
    public async Task Cache_OverTheRealProvider_ReloadsAfterASchemaChange()
    {
        Assert.SkipWhen(MasterConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");

        using var cache = new CatalogueCache(_provider!, new CatalogueCacheOptions(TimeSpan.Zero));
        var first = await cache.EnsureFreshAsync(Key, Ct);
        await ExecuteAsync(_database, "CREATE TABLE dbo.Added (A int NOT NULL);");

        var second = await cache.EnsureFreshAsync(Key, Ct);

        Assert.Null(first!.Find("dbo", "Added"));
        Assert.Equal(["A"], second!.Find("dbo", "Added")!.Columns.Select(c => c.Name));
    }

    [Fact]
    public async Task CaseSensitiveCollation_MakesLookupCaseSensitive()
    {
        Assert.SkipWhen(MasterConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");

        // A collation cannot change under schema-bound objects (the fixture's computed column), so use a fresh database.
        var database = _database + "_cs";
        await ExecuteAsync("master", $"CREATE DATABASE [{database}] COLLATE Latin1_General_CS_AS;");
        try
        {
            await ExecuteAsync(database, "CREATE TABLE dbo.Customer (Id int NOT NULL);");
            CatalogueSnapshot? catalogue = null;
            await foreach (var snapshot in _provider!.LoadAsync(Key with { Database = database }, Ct))
            {
                catalogue = snapshot;
            }

            Assert.True(catalogue!.IsCaseSensitive);
            Assert.NotNull(catalogue.Find("dbo", "Customer"));
            Assert.Null(catalogue.Find("dbo", "customer"));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync("master", $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    private async Task<CatalogueSnapshot> CompleteAsync()
    {
        CatalogueSnapshot? last = null;
        await foreach (var snapshot in _provider!.LoadAsync(Key, Ct))
        {
            last = snapshot;
        }

        return last!;
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        var builder = new SqlConnectionStringBuilder(MasterConnectionString) { InitialCatalog = database };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(Ct);
    }
}
