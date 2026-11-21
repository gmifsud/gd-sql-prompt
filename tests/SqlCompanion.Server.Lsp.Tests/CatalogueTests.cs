using System.Runtime.CompilerServices;
using Nerdbank.Streams;
using SqlCompanion.Engine.Metadata;
using StreamJsonRpc;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>Schema-aware completion over LSP: <c>sqlwc/setConnection</c> → catalogue → completion (fake provider).</summary>
public sealed class CatalogueTests : IAsyncDisposable
{
    private const string Uri = "file:///C:/Temp/SQLQuery1.sql";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly JsonRpc _client;
    private readonly JsonRpc _serverRpc;
    private readonly FakeProvider _provider = new();

    public CatalogueTests()
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        (_serverRpc, _) = LanguageServerHost.Start(serverStream, serverStream, _provider);
        _client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, LanguageServerHost.CreateFormatter()));
        _client.AddLocalRpcTarget(new IgnoreNotifications());
        _client.StartListening();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WindowsConnection_LoadsTheCatalogue_AndCompletionOffersItsTablesAndColumns()
    {
        await OpenAsync("SELECT c. FROM dbo.Customer AS c\nSELECT * FROM ");
        await SetConnectionAsync("windows");

        var status = await WaitForStateAsync("ready");
        Assert.Equal((".\\SQL2025", "Shop", 1, "Complete"), (status.Server, status.Database, status.Objects, status.Completeness));

        var tables = await CompleteAsync(line: 1, character: 14);
        Assert.Contains(tables.Items, i => i.Label == "Customer" && i.Kind == 22 /* Struct */);

        var columns = await CompleteAsync(line: 0, character: 9);
        Assert.Equal(["Id", "Name"], columns.Items.Select(i => i.Label).Order(StringComparer.Ordinal));
        Assert.All(columns.Items, i => Assert.Equal(5 /* Field */, i.Kind));
    }

    [Fact]
    public async Task SqlAuthentication_IsReportedAsUnsupported_AndCompletionStaysKeywordOnly()
    {
        await OpenAsync("SELECT * FROM ");
        await SetConnectionAsync("sql");

        var status = await StatusAsync();
        Assert.Equal("unsupported", status.State);
        Assert.Contains("S5", status.Error, StringComparison.Ordinal);
        Assert.DoesNotContain((await CompleteAsync(0, 14)).Items, i => i.Label == "Customer");
        Assert.Equal(0, _provider.Loads);
    }

    [Fact]
    public async Task ClosingTheDocument_ForgetsItsConnection()
    {
        await OpenAsync("SELECT 1");
        await SetConnectionAsync("windows");
        await WaitForStateAsync("ready");

        await _client.NotifyWithParameterObjectAsync("textDocument/didClose", new { textDocument = new { uri = Uri } });

        Assert.Equal("no-connection", (await WaitForStateAsync("no-connection")).State);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        _serverRpc.Dispose();
        await Task.CompletedTask;
    }

    private async Task OpenAsync(string text)
    {
        await _client.InvokeWithParameterObjectAsync<object>("initialize", new { processId = 1, capabilities = new { } }, Ct);
        await _client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri = Uri, languageId = "sql", version = 1, text } });
    }

    private Task SetConnectionAsync(string authentication) =>
        _client.NotifyWithParameterObjectAsync("sqlwc/setConnection", new
        {
            textDocument = new { uri = Uri },
            server = ".\\SQL2025",
            database = "Shop",
            authentication,
            encrypt = true,
            trustServerCertificate = true,
        });

    private Task<LspCatalogueStatus> StatusAsync() =>
        _client.InvokeWithParameterObjectAsync<LspCatalogueStatus>("sqlwc/catalogueStatus", new { textDocument = new { uri = Uri } }, Ct);

    private async Task<LspCatalogueStatus> WaitForStateAsync(string state)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            var status = await StatusAsync();
            if (status.State == state || DateTime.UtcNow > deadline)
            {
                Assert.Equal(state, status.State);
                return status;
            }

            await Task.Delay(20, Ct);
        }
    }

    private Task<LspCompletionList> CompleteAsync(int line, int character) =>
        _client.InvokeWithParameterObjectAsync<LspCompletionList>(
            "textDocument/completion", new { textDocument = new { uri = Uri }, position = new { line, character } }, Ct);

    private sealed class IgnoreNotifications
    {
        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public static void PublishDiagnostics(object parameters) => _ = parameters;
    }

    private sealed class FakeProvider : ICatalogueProvider
    {
        private int _loads;

        public int Loads => Volatile.Read(ref _loads);

        public ValueTask<string> GetStalenessTokenAsync(ConnectionKey connection, CancellationToken cancellationToken) => ValueTask.FromResult("t1");

        public async IAsyncEnumerable<CatalogueSnapshot> LoadAsync(ConnectionKey connection, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _loads);
            await Task.Yield();
            yield return new CatalogueSnapshot(
                connection, "t1", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo"],
                [new DbObject(1, "dbo", "Customer", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("Name", "nvarchar(100)", false, 2)] }],
                [],
                []);
        }
    }
}
