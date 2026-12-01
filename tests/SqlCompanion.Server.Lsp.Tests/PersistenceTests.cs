using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Nerdbank.Streams;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Metadata.Sqlite;
using StreamJsonRpc;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// Spec §13 recovery: a new engine process starts from the last durable catalogue. Two servers in turn on one store
/// file stand in for an SSMS session and the next one.
/// </summary>
public sealed class PersistenceTests : IDisposable
{
    private const string Uri = "file:///C:/Temp/SQLQuery1.sql";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sqlc-lsp-store-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string StorePath => Path.Combine(_directory, "catalogue.db");

    [Fact]
    public async Task NextSession_ServesTheStoredCatalogue_WhileTheServerIsUnreachable_MarkedStored_AndWithoutResolutionWarnings()
    {
        await using (var first = new Session(new Provider(reachable: true), new SqliteCatalogueStore(StorePath)))
        {
            await first.OpenAndConnectAsync("SELECT 1");
            Assert.Equal("ready", (await first.WaitForStateAsync("ready")).State);
        }

        await using var next = new Session(new Provider(reachable: false), new SqliteCatalogueStore(StorePath));
        await next.OpenAndConnectAsync("SELECT * FROM dbo.Missing;\nSELECT * FROM ");

        var status = await next.WaitForStateAsync("stored");
        Assert.Equal((1, "Complete"), (status.Objects, status.Completeness));
        Assert.Contains("unreachable", status.Error, StringComparison.Ordinal);

        var completion = await next.CompleteAsync(line: 1, character: 14);
        Assert.Contains(completion.Items, i => i.Label == "Customer");

        // Opening, connecting and the stored snapshot's arrival each analyse the document; none may claim dbo.Missing
        // is missing on the stored snapshot's evidence.
        await Task.Delay(300, Ct);
        var published = new List<string[]>();
        while (next.Diagnostics.Reader.TryRead(out var codes))
        {
            published.Add(codes);
        }

        Assert.True(published.Count >= 2, $"expected re-analysis after the stored snapshot arrived; got {published.Count} publication(s)");
        Assert.All(published, codes => Assert.DoesNotContain("SQLC0201", codes));
    }

    [Fact]
    public async Task NextSession_WithTheServerReachableAndUnchanged_IsReadyWithoutReloading()
    {
        await using (var first = new Session(new Provider(reachable: true), new SqliteCatalogueStore(StorePath)))
        {
            await first.OpenAndConnectAsync("SELECT 1");
            await first.WaitForStateAsync("ready");
        }

        var provider = new Provider(reachable: true);
        await using var next = new Session(provider, new SqliteCatalogueStore(StorePath));
        await next.OpenAndConnectAsync("SELECT * FROM dbo.Missing;");

        await next.WaitForStateAsync("ready");
        Assert.Equal(0, provider.Loads); // verified by the staleness token alone
        var codes = await next.NextDiagnosticsWithAsync("SQLC0201");
        Assert.Contains("SQLC0201", codes); // verified: now it is evidence
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly JsonRpc _client;
        private readonly JsonRpc _server;
        private readonly LanguageServer _languageServer;

        public Session(ICatalogueProvider provider, ICatalogueStore store)
        {
            var (clientStream, serverStream) = FullDuplexStream.CreatePair();
            (_server, _languageServer) = LanguageServerHost.Start(serverStream, serverStream, provider, store);
            _client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, LanguageServerHost.CreateFormatter()));
            _client.AddLocalRpcTarget(new DiagnosticsTarget(Diagnostics.Writer));
            _client.StartListening();
        }

        public System.Threading.Channels.Channel<string[]> Diagnostics { get; } = System.Threading.Channels.Channel.CreateUnbounded<string[]>();

        public async Task OpenAndConnectAsync(string text)
        {
            await _client.InvokeWithParameterObjectAsync<object>("initialize", new { processId = 1, capabilities = new { } }, Ct);
            await _client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri = Uri, languageId = "sql", version = 1, text } });
            await _client.NotifyWithParameterObjectAsync("sqlwc/setConnection", new
            {
                textDocument = new { uri = Uri },
                server = ".\\SQL2025",
                database = "Shop",
                authentication = "windows",
                encrypt = true,
                trustServerCertificate = true,
            });
        }

        public async Task<LspCatalogueStatus> WaitForStateAsync(string state)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (true)
            {
                var status = await _client.InvokeWithParameterObjectAsync<LspCatalogueStatus>("sqlwc/catalogueStatus", new { textDocument = new { uri = Uri } }, Ct);
                if (status.State == state || DateTime.UtcNow > deadline)
                {
                    Assert.Equal(state, status.State);
                    return status;
                }

                await Task.Delay(20, Ct);
            }
        }

        public async Task<string[]> NextDiagnosticsWithAsync(string code)
        {
            while (true)
            {
                var codes = await Diagnostics.Reader.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
                if (codes.Contains(code))
                {
                    return codes;
                }
            }
        }

        public Task<LspCompletionList> CompleteAsync(int line, int character) =>
            _client.InvokeWithParameterObjectAsync<LspCompletionList>(
                "textDocument/completion", new { textDocument = new { uri = Uri }, position = new { line, character } }, Ct);

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            _server.Dispose();
            _languageServer.Dispose();
            await Task.CompletedTask;
        }
    }

    private sealed class DiagnosticsTarget(System.Threading.Channels.ChannelWriter<string[]> writer)
    {
        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public void PublishDiagnostics(System.Text.Json.JsonElement parameters) =>
            writer.TryWrite([.. parameters.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()!)]);
    }

    private sealed class Provider(bool reachable) : ICatalogueProvider
    {
        private int _loads;

        public int Loads => Volatile.Read(ref _loads);

        public ValueTask<string> GetStalenessTokenAsync(ConnectionKey connection, CancellationToken cancellationToken) =>
            reachable ? ValueTask.FromResult("t1") : ValueTask.FromException<string>(new InvalidOperationException("server unreachable"));

        public async IAsyncEnumerable<CatalogueSnapshot> LoadAsync(ConnectionKey connection, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _loads);
            if (!reachable)
            {
                throw new InvalidOperationException("server unreachable");
            }

            await Task.Yield();
            yield return new CatalogueSnapshot(
                connection, "t1", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo"],
                [new DbObject(1, "dbo", "Customer", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1)] }],
                [],
                []);
        }
    }
}
