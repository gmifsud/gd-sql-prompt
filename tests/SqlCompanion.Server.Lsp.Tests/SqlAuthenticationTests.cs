using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// S5 against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with <c>SQLCOMPANION_TEST_SQL</c>, a SQL
/// authentication connection string to <c>master</c> for a login that may create databases and logins). The host's
/// login and password reach the provider through <see cref="DocumentConnections"/>; catalogues are scoped by login.
/// </summary>
public sealed class SqlAuthenticationTests : IAsyncLifetime
{
    private static readonly string? AdminConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string _database = "SqlcAuthTest_" + Guid.NewGuid().ToString("N");
    private readonly string _limitedLogin = "sqlc_limited_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _limitedPassword = "Aa1!" + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<string> _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SqlConnectionStringBuilder Admin => new(AdminConnectionString);

    public async ValueTask InitializeAsync()
    {
        if (AdminConnectionString is null)
        {
            return;
        }

        await ExecuteAsync("master", $"CREATE DATABASE [{_database}]; CREATE LOGIN [{_limitedLogin}] WITH PASSWORD = N'{_limitedPassword}', CHECK_POLICY = OFF;");
        await ExecuteAsync(_database, $"""
            CREATE TABLE dbo.Visible (A int NOT NULL);
            CREATE TABLE dbo.Hidden (B int NOT NULL);
            CREATE USER [{_limitedLogin}] FOR LOGIN [{_limitedLogin}];
            GRANT SELECT ON dbo.Visible TO [{_limitedLogin}];
            """);
    }

    public async ValueTask DisposeAsync()
    {
        if (AdminConnectionString is null)
        {
            return;
        }

        SqlConnection.ClearAllPools();
        await ExecuteAsync("master", $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]; DROP LOGIN [{_limitedLogin}];");
    }

    [Fact]
    public async Task EachLogin_GetsTheCatalogueItCanSee()
    {
        Assert.SkipWhen(AdminConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        using var connections = new DocumentConnections(provider: null, _log.Enqueue);

        connections.Set("file:///admin.sql", Settings(Admin.UserID, Admin.Password));
        connections.Set("file:///limited.sql", Settings(_limitedLogin, _limitedPassword));

        var admin = await ReadyAsync(connections, "file:///admin.sql");
        var limited = await ReadyAsync(connections, "file:///limited.sql");
        Assert.NotNull(admin.Find("dbo", "Hidden"));
        Assert.NotNull(limited.Find("dbo", "Visible"));
        Assert.Null(limited.Find("dbo", "Hidden")); // metadata visibility follows the login's permissions
        Assert.Equal(_limitedLogin, limited.Connection.Login);
    }

    [Fact]
    public async Task AWrongPassword_Fails_WithoutThePasswordInLogsOrStatus()
    {
        Assert.SkipWhen(AdminConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        using var connections = new DocumentConnections(provider: null, _log.Enqueue);
        const string Wrong = "Not-The-Password-7f3a";

        connections.Set("file:///wrong.sql", Settings(_limitedLogin, Wrong));
        var status = await StateAsync(connections, "file:///wrong.sql", "failed");

        Assert.Contains("Login failed", status.Error, StringComparison.Ordinal); // shown in the diagnostics dialog only
        Assert.DoesNotContain(Wrong, status.Error, StringComparison.Ordinal);
        Assert.All(_log, line => Assert.DoesNotContain(Wrong, line, StringComparison.Ordinal));
        Assert.All(_log, line => Assert.DoesNotContain(_limitedLogin, line, StringComparison.Ordinal));
        Assert.All(_log, line => Assert.DoesNotContain(_database, line, StringComparison.Ordinal));
    }

    private ConnectionSettings Settings(string userName, string password) =>
        new(Admin.DataSource, _database, "sql", Encrypt: true, TrustServerCertificate: true) { UserName = userName, Password = password };

    private static async Task<CatalogueSnapshot> ReadyAsync(DocumentConnections connections, string uri)
    {
        await StateAsync(connections, uri, "ready");
        return connections.GetCatalogue(uri)!;
    }

    private static async Task<LspCatalogueStatus> StateAsync(DocumentConnections connections, string uri, string state)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            var status = connections.Status(uri);
            if (status.State == state || DateTime.UtcNow > deadline)
            {
                Assert.Equal(state, status.State);
                return status;
            }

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
