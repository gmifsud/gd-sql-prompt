using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Snippets;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// CMP-006 against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with <c>SQLCOMPANION_TEST_SQL</c>):
/// the template the catalogue produces, expanded with its defaults, is a call SQL Server runs — parameters in
/// declaration order, the OUTPUT parameter bound to a variable, a table-type parameter and a bracketed name included.
/// </summary>
public sealed class ProcedureTemplateSqlTests : IAsyncLifetime
{
    private const string Uri = "file:///templates.sql";
    private static readonly string? AdminConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string _database = "SqlcTemplates_" + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<string> _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        if (AdminConnectionString is null)
        {
            return;
        }

        await ExecuteAsync("master", $"CREATE DATABASE [{_database}];");
        await ExecuteAsync(_database, "CREATE TYPE dbo.IdList AS TABLE (Id int NOT NULL);");
        await ExecuteAsync(_database, """
            CREATE PROCEDURE dbo.GetOrders @CustomerId int, @Since date = NULL, @Ids dbo.IdList READONLY, @Total money OUTPUT
            AS SET @Total = ISNULL(@CustomerId, 0) + (SELECT COUNT(*) FROM @Ids);
            """);
        await ExecuteAsync(_database, "CREATE PROCEDURE dbo.[Close Day] @Day date AS SELECT @Day AS Day;");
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
    public async Task TheExpandedTemplate_RunsOnSqlServer()
    {
        Assert.SkipWhen(AdminConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        using var connections = new DocumentConnections(provider: null, _log.Enqueue);
        var admin = new SqlConnectionStringBuilder(AdminConnectionString);
        connections.Set(Uri, new ConnectionSettings(admin.DataSource, _database, "sql", Encrypt: true, TrustServerCertificate: true) { UserName = admin.UserID, Password = admin.Password });
        await ReadyAsync(connections);
        var service = new SchemaCompletionService(connections);
        var items = (await service.GetCompletionsAsync(new DocumentSnapshot(Uri, 1, "EXEC "), 5, Ct)).Items;

        var getOrders = Expand(Assert.Single(items, i => i.Label == "GetOrders"));
        Assert.Equal(
            "GetOrders\n    @CustomerId = NULL, -- int\n    @Since = NULL, -- date\n    @Ids = NULL, -- IdList\n    @Total = @Total OUTPUT -- money",
            getOrders);

        // A table-valued parameter cannot take NULL: the user replaces that placeholder with a variable, as here.
        await ExecuteAsync(_database, "DECLARE @Total money, @IdList dbo.IdList;\nEXEC " + getOrders.Replace("@Ids = NULL", "@Ids = @IdList", StringComparison.Ordinal));
        await ExecuteAsync(_database, "EXEC " + Expand(Assert.Single(items, i => i.Label == "[Close Day]")));
    }

    private static string Expand(CompletionItem item)
    {
        Assert.True(item.InsertTextIsSnippet);
        return SnippetSyntax.ExpandPlain(SnippetSyntax.Parse(item.InsertText!), out _);
    }

    private static async Task ReadyAsync(DocumentConnections connections)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (connections.Status(Uri) is not { State: "ready", Completeness: "Complete" })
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
