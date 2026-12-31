using System.Runtime.CompilerServices;
using Nerdbank.Streams;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Formatting;
using SqlCompanion.Engine.Metadata;
using StreamJsonRpc;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>Schema-aware completion over LSP: <c>sqlwc/setConnection</c> → catalogue → completion (fake provider).</summary>
public sealed class CatalogueTests : IAsyncDisposable
{
    private const string Uri = "file:///C:/Temp/SQLQuery1.sql";
    private const string Uri2 = "file:///C:/Temp/SQLQuery2.sql";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly JsonRpc _client;
    private readonly JsonRpc _serverRpc;
    private readonly FakeProvider _provider = new();
    private readonly PublishedDiagnostics _published = new();
    private readonly UsageHistory _usage = new(null);
    private readonly string _formatFile = Path.Combine(Path.GetTempPath(), "sqlc-format-" + Guid.NewGuid().ToString("N") + ".json");

    public CatalogueTests()
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        (_serverRpc, _) = LanguageServerHost.Start(serverStream, serverStream, _provider, usage: _usage, format: new FormatSettings(_formatFile));
        _client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, LanguageServerHost.CreateFormatter()));
        _client.AddLocalRpcTarget(_published);
        _client.StartListening();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WindowsConnection_LoadsTheCatalogue_AndCompletionOffersItsTablesAndColumns()
    {
        await OpenAsync("SELECT c. FROM dbo.Customer AS c\nSELECT * FROM ");
        await SetConnectionAsync("windows");

        var status = await WaitForStateAsync("ready");
        Assert.Equal((".\\SQL2025", "Shop", 3, "Complete"), (status.Server, status.Database, status.Objects, status.Completeness));

        var tables = await CompleteAsync(line: 1, character: 14);
        Assert.Contains(tables.Items, i => i.Label == "Customer" && i.Kind == 22 /* Struct */);
        var customer = Assert.Single(tables.Items, i => i.Label == "Customer");
        Assert.Equal(("Customer AS c", 1 /* plain text */), (customer.InsertText, customer.InsertTextFormat)); // CMP-007

        var columns = await CompleteAsync(line: 0, character: 9);
        Assert.Equal(["Id", "Name"], columns.Items.Select(i => i.Label).Order(StringComparer.Ordinal));
        Assert.All(columns.Items, i => Assert.Equal(5 /* Field */, i.Kind));
    }

    [Fact]
    public async Task SqlAuthentication_WithTheHostsCredentials_LoadsACatalogueScopedToTheLogin()
    {
        await OpenAsync("SELECT * FROM ");
        await SetConnectionAsync("sql", "alice", "alice-secret");
        Assert.Equal("ready", (await WaitForStateAsync("ready")).State);

        await _client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri = Uri2, languageId = "sql", version = 1, text = "SELECT 1" } });
        await SetConnectionAsync("sql", "bob", "bob-secret", Uri2);
        Assert.Equal("ready", (await WaitForStateAsync("ready", Uri2)).State);

        Assert.Equal(["alice", "bob"], _provider.Logins.Order(StringComparer.Ordinal)); // one catalogue per login
        Assert.Contains((await CompleteAsync(0, 14)).Items, i => i.Label == "Customer");
    }

    [Fact]
    public async Task Snippets_ReachTheClient_AsLspSnippetTemplates()
    {
        await OpenAsync("ss");

        var items = (await CompleteAsync(0, 2)).Items;

        var ssf = Assert.Single(items, i => i.Label == "ssf");
        Assert.Equal((15 /* Snippet */, 2 /* snippet format */), (ssf.Kind, ssf.InsertTextFormat));
        Assert.Equal("SELECT * FROM ${1:dbo.TableName}$0", ssf.InsertText);
        Assert.All(items.Where(i => i.Kind != 15), i => Assert.Null(i.InsertText));
    }

    [Fact]
    public async Task JoinSuggestions_ReachTheClient_WithTheirClause()
    {
        await OpenAsync("SELECT * FROM dbo.Customer AS c JOIN ");
        await SetConnectionAsync("windows");
        await WaitForStateAsync("ready");

        var joins = (await CompleteAsync(0, 37)).Items.Where(i => i.Kind == 18 /* Reference: join */).ToList();

        var orders = Assert.Single(joins);
        Assert.Equal(("Orders", "Orders AS o ON o.CustomerId = c.Id", 1), (orders.Label, orders.InsertText, orders.InsertTextFormat));
    }

    [Fact]
    public async Task ProcedureTemplates_ReachTheClient_AsSnippetsOfKindProcedure()
    {
        await OpenAsync("EXEC ");
        await SetConnectionAsync("windows");
        await WaitForStateAsync("ready");

        var procedure = Assert.Single((await CompleteAsync(0, 5)).Items, i => i.Label == "GetOrders");

        Assert.Equal((2 /* Method: procedure */, 2 /* snippet format */), (procedure.Kind, procedure.InsertTextFormat));
        Assert.Equal("GetOrders\n    @CustomerId = ${1:NULL}$0 -- int", procedure.InsertText);
    }

    [Fact]
    public async Task Completion_ComesInRankOrder_AndAnAcceptedItemRisesWithinItsTier()
    {
        await OpenAsync("SELECT * FROM ");
        await SetConnectionAsync("windows");
        await WaitForStateAsync("ready");

        var ranked = (await CompleteAsync(0, 14)).Items;
        Assert.Equal(ranked.Select(i => i.SortText), ranked.Select(i => i.SortText).Order(StringComparer.Ordinal)); // CMP-011
        Assert.Equal(["Customer", "Orders"], ranked.Take(2).Select(i => i.Label));

        await _client.NotifyWithParameterObjectAsync("sqlwc/completionAccepted", new { textDocument = new { uri = Uri }, label = "Orders", kind = 22 });
        var labels = (await CompleteAsync(0, 14)).Items.Select(i => i.Label).ToList();

        Assert.Equal(["Orders", "Customer"], labels.Take(2));
        Assert.True(labels.IndexOf("dbo") > 1, "the schema stays in its own tier");
        Assert.Equal(1, _usage.Count);
    }

    [Fact]
    public async Task PickColumns_ReturnsTheColumnsInOrder_AndTheRangeToReplace()
    {
        await OpenAsync("SELECT c.Na FROM dbo.Customer AS c JOIN dbo.Orders AS o ON o.CustomerId = c.Id");
        await SetConnectionAsync("windows");
        await WaitForStateAsync("ready");

        var pick = await _client.InvokeWithParameterObjectAsync<LspColumnPick>(
            "sqlwc/pickColumns", new { textDocument = new { uri = Uri }, position = new { line = 0, character = 11 } }, Ct);

        Assert.Null(pick.Problem);
        Assert.Equal(["c.Id", "c.Name"], pick.Columns.Select(c => c.InsertText));
        Assert.Equal(("c", "nvarchar(100)", (bool?)false), (pick.Columns[1].Source, pick.Columns[1].Type, pick.Columns[1].Nullable));
        Assert.Equal((0, 7, 0, 11), (pick.Range.Start.Line, pick.Range.Start.Character, pick.Range.End.Line, pick.Range.End.Character)); // "c.Na"
    }

    [Fact]
    public async Task EntraAuthentication_IsReportedAsUnsupported()
    {
        await OpenAsync("SELECT 1");
        await SetConnectionAsync("other:5");

        var status = await StatusAsync();
        Assert.Equal("unsupported", status.State);
        Assert.Contains("S5", status.Error, StringComparison.Ordinal);
        Assert.Equal(0, _provider.Loads);
    }

    [Fact]
    public void Passwords_NeverAppearWhenConnectionsArePrinted()
    {
        var parameters = new SetConnectionParams(new TextDocumentIdentifier(Uri), "srv", "db", "sql", true, false, "alice", "s3cr3t-pa55");
        var settings = new ConnectionSettings("srv", "db", "sql", true, false) { UserName = "alice", Password = "s3cr3t-pa55" };

        Assert.DoesNotContain("s3cr3t-pa55", parameters.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t-pa55", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlAuthentication_WithoutAPassword_IsReportedAsUnsupported_AndCompletionStaysKeywordOnly()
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

    [Fact]
    public async Task ResolutionDiagnostics_AppearWhenTheCatalogueLoads_AndClearWhenTheConnectionGoes()
    {
        await OpenAsync("SELECT c.Nmae FROM dbo.Customer AS c JOIN dbo.Missing AS m ON 1 = 1;");
        Assert.Empty(await _published.NextAsync(Ct)); // no connection: nothing to resolve against

        await SetConnectionAsync("windows"); // the catalogue loads after the document was opened and analysed
        var resolved = await _published.NextWithAsync("SQLC0201", Ct);
        Assert.Equal(["SQLC0201", "SQLC0202"], resolved.Order(StringComparer.Ordinal));

        await _client.NotifyWithParameterObjectAsync("sqlwc/setConnection", new { textDocument = new { uri = Uri } });
        Assert.Empty(await _published.NextAsync(Ct));
    }

    /// <summary>ANA-006: what the types of the columns tell arrives with the connection.</summary>
    [Fact]
    public async Task PerformanceDiagnostics_UseTheTypesOfTheConnectedDatabase()
    {
        await OpenAsync("SELECT 1 FROM dbo.Customer AS c WHERE c.Name = 5;");
        Assert.Empty(await _published.NextAsync(Ct));

        await SetConnectionAsync("windows");
        Assert.Equal(["SQLC0603"], await _published.NextWithAsync("SQLC0603", Ct));
    }

    /// <summary>FMT-002: the settings file reaches the formatter, and identifiers take the connected database's spelling.</summary>
    [Fact]
    public async Task Formatting_FollowsTheSettingsFile_AndSpellsNamesAsTheDatabaseDoes()
    {
        await File.WriteAllTextAsync(_formatFile, """{ "casing": { "keywords": "lower", "functions": "lower", "dataTypes": "upper", "identifiers": "asDefined" } }""", Ct);
        const string text = "SELECT CAST(c.name AS nvarchar(5)), COUNT(*)\nFROM DBO.customer AS c";
        await OpenAsync(text);
        await SetConnectionAsync("windows");
        await WaitForStateAsync("ready");

        var edits = await _client.InvokeWithParameterObjectAsync<LspTextEdit[]>(
            "textDocument/formatting", new { textDocument = new { uri = Uri }, options = new { tabSize = 4, insertSpaces = true } }, Ct);

        var lines = text.Split('\n');
        foreach (var edit in edits.Reverse())
        {
            Assert.Equal(edit.Range.Start.Line, edit.Range.End.Line);
            var line = lines[edit.Range.Start.Line];
            lines[edit.Range.Start.Line] = line[..edit.Range.Start.Character] + edit.NewText + line[edit.Range.End.Character..];
        }

        Assert.Equal(["select cast(c.Name as NVARCHAR(5)), count(*)", "from dbo.Customer as c"], lines);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        _serverRpc.Dispose();
        File.Delete(_formatFile);
        await Task.CompletedTask;
    }

    private async Task OpenAsync(string text)
    {
        await _client.InvokeWithParameterObjectAsync<object>("initialize", new { processId = 1, capabilities = new { } }, Ct);
        await _client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri = Uri, languageId = "sql", version = 1, text } });
    }

    private Task SetConnectionAsync(string authentication, string? userName = null, string? password = null, string uri = Uri) =>
        _client.NotifyWithParameterObjectAsync("sqlwc/setConnection", new
        {
            textDocument = new { uri },
            server = ".\\SQL2025",
            database = "Shop",
            authentication,
            encrypt = true,
            trustServerCertificate = true,
            userName,
            password,
        });

    private Task<LspCatalogueStatus> StatusAsync(string uri = Uri) =>
        _client.InvokeWithParameterObjectAsync<LspCatalogueStatus>("sqlwc/catalogueStatus", new { textDocument = new { uri } }, Ct);

    private async Task<LspCatalogueStatus> WaitForStateAsync(string state, string uri = Uri)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            var status = await StatusAsync(uri);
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

    /// <summary>The diagnostic codes of each <c>publishDiagnostics</c>, in arrival order.</summary>
    private sealed class PublishedDiagnostics
    {
        private readonly System.Threading.Channels.Channel<string[]> _codes = System.Threading.Channels.Channel.CreateUnbounded<string[]>();

        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public void PublishDiagnostics(System.Text.Json.JsonElement parameters) =>
            _codes.Writer.TryWrite([.. parameters.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()!)]);

        public async Task<string[]> NextAsync(CancellationToken cancellationToken) =>
            await _codes.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(Timeout, cancellationToken);

        public async Task<string[]> NextWithAsync(string code, CancellationToken cancellationToken)
        {
            while (true)
            {
                var codes = await NextAsync(cancellationToken);
                if (codes.Contains(code))
                {
                    return codes;
                }
            }
        }
    }

    private sealed class FakeProvider : ICatalogueProvider
    {
        private int _loads;

        public int Loads => Volatile.Read(ref _loads);

        public System.Collections.Concurrent.ConcurrentBag<string> Logins { get; } = [];

        public ValueTask<string> GetStalenessTokenAsync(ConnectionKey connection, CancellationToken cancellationToken) => ValueTask.FromResult("t1");

        public async IAsyncEnumerable<CatalogueSnapshot> LoadAsync(ConnectionKey connection, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _loads);
            Logins.Add(connection.Login);
            await Task.Yield();
            yield return new CatalogueSnapshot(
                connection, "t1", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, false, "dbo", ["dbo"],
                [
                    new DbObject(1, "dbo", "Customer", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("Name", "nvarchar(100)", false, 2)] },
                    new DbObject(2, "dbo", "Orders", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("CustomerId", "int", false, 2)] },
                    new DbObject(3, "dbo", "GetOrders", DbObjectKind.Procedure) { Parameters = [new DbParameter("@CustomerId", "int", 1, false, false)] },
                ],
                [new DbForeignKey("FK_Orders_Customer", 2, 1, ["CustomerId"], ["Id"])],
                []);
        }
    }
}
