using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Binding;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// Database names and three-part names against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with
/// <c>SQLCOMPANION_TEST_SQL</c>): a window connected to master is offered the server's databases, and another
/// database's schemas, tables and columns load on demand with the window's own login.
/// </summary>
public sealed class CrossDatabaseSqlTests : IAsyncLifetime
{
    private const string Uri = "file:///master.sql";
    private static readonly string? AdminConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string _database = "SqlcCrossDb_" + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<string> _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        if (AdminConnectionString is null)
        {
            return;
        }

        await ExecuteAsync("master", $"CREATE DATABASE [{_database}];");
        await ExecuteAsync(_database, "CREATE SCHEMA sales; ");
        await ExecuteAsync(_database, "CREATE TABLE sales.Orders (Id int NOT NULL, Total money NULL); CREATE TABLE dbo.Customers (Id int NOT NULL);");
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

    [Fact]
    public async Task ConnectedToMaster_TheDatabasesAreOffered_AndAnotherDatabasesObjectsLoadOnDemand()
    {
        Assert.SkipWhen(AdminConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        using var connections = new DocumentConnections(provider: null, _log.Enqueue);
        var admin = new SqlConnectionStringBuilder(AdminConnectionString);
        connections.Set(Uri, new ConnectionSettings(admin.DataSource, "master", "sql", Encrypt: true, TrustServerCertificate: true) { UserName = admin.UserID, Password = admin.Password });
        await ReadyAsync(connections);
        var service = new SchemaCompletionService(connections);

        var databases = await LabelsAsync(service, "SELECT * FROM ", CompletionItemKind.Database);
        Assert.Contains(_database, databases);
        Assert.Contains("master", databases);

        var tables = await EventuallyAsync(service, $"SELECT * FROM {_database}.sales.");
        Assert.Equal(["Orders"], tables);
        Assert.Contains("sales", await LabelsAsync(service, $"SELECT * FROM {_database}.", CompletionItemKind.Schema));

        var columns = await EventuallyAsync(service, $"SELECT o. FROM {_database}.sales.Orders AS o", "SELECT o.".Length);
        Assert.Equal(["Id", "Total"], columns);
        Assert.All(_log, line => Assert.DoesNotContain(_database, line, StringComparison.Ordinal)); // the shared log names no database
    }

    private static async Task<List<string>> LabelsAsync(SchemaCompletionService service, string text, CompletionItemKind kind, int? position = null)
    {
        var result = await service.GetCompletionsAsync(new DocumentSnapshot(Uri, 1, text), position ?? text.Length, Ct);
        return [.. result.Items.Where(i => i.Kind == kind).Select(i => i.Label)];
    }

    /// <summary>The first request may arrive before the other database's columns: ask again until they are there.</summary>
    private static async Task<List<string>> EventuallyAsync(SchemaCompletionService service, string text, int? position = null)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            var result = await service.GetCompletionsAsync(new DocumentSnapshot(Uri, 1, text), position ?? text.Length, Ct);
            var labels = result.Items.Where(i => i.Kind is CompletionItemKind.Table or CompletionItemKind.Column).Select(i => i.Label).ToList();
            if ((labels.Count > 0 && !result.IsIncomplete) || DateTime.UtcNow > deadline)
            {
                return labels;
            }

            await Task.Delay(100, Ct);
        }
    }

    private static async Task ReadyAsync(DocumentConnections connections)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (connections.Status(Uri).State != "ready")
        {
            Assert.True(DateTime.UtcNow < deadline, $"catalogue state {connections.Status(Uri).State}");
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
