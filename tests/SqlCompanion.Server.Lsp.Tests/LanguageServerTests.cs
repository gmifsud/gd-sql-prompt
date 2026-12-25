using System.Text.Json;
using System.Threading.Channels;
using Nerdbank.Streams;
using SqlCompanion.Engine;
using SqlCompanion.History;
using StreamJsonRpc;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// End-to-end Phase 0 slice: an LSP client drives the server over an in-memory duplex stream
/// through initialise → open/change → diagnostics → completion → formatting → shutdown/exit.
/// </summary>
public sealed class LanguageServerTests : IAsyncDisposable
{
    private const string Uri = "file:///workspace/query.sql";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly JsonRpc _client;
    private readonly JsonRpc _serverRpc;
    private readonly LanguageServer _server;
    private readonly DiagnosticsSink _sink = new();
    private readonly string _profile = Directory.CreateTempSubdirectory("sqlc-lsp-").FullName;
    private readonly HistoryStore _history;

    public LanguageServerTests()
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        _history = new HistoryStore(Path.Combine(_profile, "history.db"), () => HistorySettings.Default, new NoProtection());
        (_serverRpc, _server) = LanguageServerHost.Start(serverStream, serverStream, history: _history);

        _client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, LanguageServerHost.CreateFormatter()));
        _client.AddLocalRpcTarget(_sink);
        _client.StartListening();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Initialize_AdvertisesPhase0Capabilities()
    {
        var result = await InitializeAsync();
        var capabilities = result.GetProperty("capabilities");

        Assert.Equal(1, capabilities.GetProperty("textDocumentSync").GetInt32());
        Assert.True(capabilities.GetProperty("documentFormattingProvider").GetBoolean());
        Assert.Contains("@", capabilities.GetProperty("completionProvider").GetProperty("triggerCharacters").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["refactor.rewrite"], capabilities.GetProperty("codeActionProvider").GetProperty("codeActionKinds").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["(", ","], capabilities.GetProperty("signatureHelpProvider").GetProperty("triggerCharacters").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task OpenAndChange_PublishVersionedDiagnostics()
    {
        await InitializeAsync();

        await OpenAsync("SELECT 'oops", version: 1);
        var first = await _sink.NextAsync(Ct);
        Assert.Equal(1, first.Version);
        Assert.Equal("SQLC0001", Assert.Single(first.Diagnostics).Code);
        Assert.Equal(new LspRange(new LspPosition(0, 7), new LspPosition(0, 12)), first.Diagnostics[0].Range);

        await _client.NotifyWithParameterObjectAsync("textDocument/didChange", new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = "SELECT 'fixed'" } },
        });
        var second = await _sink.NextAsync(Ct);
        Assert.Equal(2, second.Version);
        Assert.Empty(second.Diagnostics);
    }

    [Fact]
    public async Task UnfilteredDelete_IsPublishedAsAWarning()
    {
        await InitializeAsync();

        await OpenAsync("DELETE FROM dbo.Customer;", version: 1);

        var diagnostic = Assert.Single((await _sink.NextAsync(Ct)).Diagnostics);
        Assert.Equal(("SQLC0301", 2), (diagnostic.Code, diagnostic.Severity));
    }

    [Fact]
    public async Task HistoryRecord_KeepsTheEvent_AndStatusCountsIt()
    {
        await InitializeAsync();
        Task<string> Record(object parameters) => _client.InvokeWithParameterObjectAsync<string>("sqlwc/historyRecord", parameters, Ct);

        Assert.Equal("kept", await Record(new { kind = "executed", windowId = "w", windowName = "q.sql", text = "SELECT 1; SELECT 2;", selectionStart = 10, selectionLength = 9, server = "srv", database = "db", login = "me" }));
        Assert.Equal("kept", await Record(new { kind = "closed", windowId = "w", windowName = "q.sql", text = "SELECT 3;", isUnsaved = true, selectionStart = 500, selectionLength = 9 }));
        Assert.Equal("refused", await Record(new { kind = "imagined", windowId = "w", windowName = "q.sql", text = "SELECT 4;" }));
        Assert.Equal("refused", await Record(new { kind = "closed" }));

        var entries = _history.Search(new HistoryQuery());
        Assert.Equal([(HistoryEventKind.Closed, null), (HistoryEventKind.Executed, new HistoryConnection("srv", "db", "me"))], entries.Select(e => (e.Kind, e.Connection)));
        Assert.Null(_history.Get(entries[0].Id)!.Selection); // outside the text: ignored
        Assert.Equal(10, _history.Get(entries[1].Id)!.Selection!.Value.Start);
        Assert.Single(_history.Search(new HistoryQuery { ClosedUnsavedOnly = true }));

        var status = await _client.InvokeWithCancellationAsync<LspHistoryStatus>("sqlwc/historyStatus", null, Ct);
        Assert.Equal((null, 2), (status.OffReason, status.Entries));
    }

    [Fact]
    public async Task HistorySearch_FindsWhatMatches_AndGetReturnsTheWholeText()
    {
        await InitializeAsync();
        var live = new HistoryConnection("live", "Shop", "me");
        var longLine = "SELECT '" + new string('x', 5000) + "';";
        _history.Record(new HistoryCapture(HistoryEventKind.Executed, "w1", "a.sql", "\n" + longLine + "\nSELECT 2;", live) { Selection = new TextSpan(1, 6) });
        _history.Record(new HistoryCapture(HistoryEventKind.Closed, "w2", "b.sql", "SELECT 3;", new HistoryConnection("dev", "Shop")) { IsUnsaved = true });
        Task<List<LspHistoryEntry>> Search(object parameters) => _client.InvokeWithParameterObjectAsync<List<LspHistoryEntry>>("sqlwc/historySearch", parameters, Ct);

        Assert.Equal(["b.sql", "a.sql"], (await Search(new { })).Select(e => e.WindowName));
        Assert.Equal("b.sql", Assert.Single(await Search(new { limit = 1 })).WindowName);
        Assert.Equal("b.sql", Assert.Single(await Search(new { closedUnsavedOnly = true })).WindowName);
        Assert.Empty(await Search(new { server = "live", text = "select 3" }));
        Assert.Empty(await Search(new { from = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds() }));

        var entry = Assert.Single(await Search(new { text = "select 2", server = "LIVE", database = "shop" }));
        Assert.Equal(("executed", "live", "Shop", "me", 1, false), (entry.Kind, entry.Server, entry.Database, entry.Login, entry.Times, entry.IsMasked));
        Assert.InRange(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - entry.At, 0, 60_000);
        Assert.Equal(200, entry.FirstLine.Length); // a list line, not megabytes of generated SQL

        var content = await _client.InvokeWithParameterObjectAsync<LspHistoryContent?>("sqlwc/historyGet", new { id = entry.Id }, Ct);
        Assert.Equal(("\n" + longLine + "\nSELECT 2;", 1, 6), (content!.Text, content.SelectionStart, content.SelectionLength));
        Assert.Null(await _client.InvokeWithParameterObjectAsync<LspHistoryContent?>("sqlwc/historyGet", new { id = 999 }, Ct));
        Assert.DoesNotContain("SELECT", content.ToString() + entry, StringComparison.Ordinal); // never printed

        var places = await _client.InvokeWithCancellationAsync<List<LspHistoryPlace>>("sqlwc/historyPlaces", null, Ct);
        Assert.Equal([new("dev", "Shop"), new("live", "Shop")], places);
    }

    [Fact]
    public async Task HistoryDelete_NeedsAnExplicitScope()
    {
        await InitializeAsync();
        var one = new HistoryConnection("one", "db");
        void Record(string sql, HistoryConnection connection) => _history.Record(new HistoryCapture(HistoryEventKind.Executed, "w", "q.sql", sql, connection));
        int Count() => _history.Search(new HistoryQuery()).Length;
        Task<bool> Delete(object parameters) => _client.InvokeWithParameterObjectAsync<bool>("sqlwc/historyDelete", parameters, Ct);
        Record("SELECT 1;", one);
        Record("SELECT 2;", one);
        Record("SELECT 3;", new HistoryConnection("two", "db"));
        Record("SELECT 4;", new HistoryConnection("two", "db"));

        Assert.False(await Delete(new { }));
        Assert.False(await Delete(new { scope = "entry" }));
        Assert.False(await Delete(new { scope = "server" }));
        Assert.False(await Delete(new { id = 1 }));
        Assert.Equal(4, Count());

        Assert.True(await Delete(new { scope = "entry", id = _history.Search(new HistoryQuery { Text = "SELECT 3" })[0].Id }));
        Assert.Equal(3, Count());
        Assert.True(await Delete(new { scope = "server", server = "one" }));
        Assert.Equal(1, Count());
        Assert.True(await Delete(new { scope = "all" }));
        Assert.Equal(0, Count());
    }

    [Fact]
    public async Task Completion_ReturnsKeywordsAtCaret()
    {
        await InitializeAsync();
        await OpenAsync("SEL", version: 1);
        await _sink.NextAsync(Ct);

        var list = await _client.InvokeWithParameterObjectAsync<LspCompletionList>(
            "textDocument/completion",
            new { textDocument = new { uri = Uri }, position = new { line = 0, character = 3 } },
            Ct);

        Assert.Contains(list.Items, i => i.Label == "SELECT" && i.Kind == 14);
    }

    [Fact]
    public async Task SignatureHelp_ReturnsTheCallsSignature_WithParameterOffsets_OrNull()
    {
        await InitializeAsync();
        await OpenAsync("SELECT LEFT(Name, ", version: 1);
        await _sink.NextAsync(Ct);

        var help = await _client.InvokeWithParameterObjectAsync<LspSignatureHelp?>(
            "textDocument/signatureHelp",
            new { textDocument = new { uri = Uri }, position = new { line = 0, character = 18 } },
            Ct);
        var none = await _client.InvokeWithParameterObjectAsync<LspSignatureHelp?>(
            "textDocument/signatureHelp",
            new { textDocument = new { uri = Uri }, position = new { line = 0, character = 6 } },
            Ct);

        var signature = Assert.Single(help!.Signatures);
        Assert.Equal("LEFT(string, length) → varchar or nvarchar", signature.Label);
        Assert.Equal(1, help.ActiveParameter);
        Assert.Equal([13, 19], signature.Parameters[1].Label); // "length"
        Assert.Null(none);
    }

    [Fact]
    public async Task CodeAction_ExpandsTheWildcard_OrIsDisabledWithTheReason()
    {
        await InitializeAsync();
        await OpenAsync("CREATE TABLE #t (A int, [B C] int);\nSELECT * FROM #t;\nSELECT * FROM dbo.Elsewhere;", version: 1);
        await _sink.NextAsync(Ct);

        var expand = await CodeActionsAsync(1, 8);
        var disabled = await CodeActionsAsync(2, 8);
        var none = await CodeActionsAsync(0, 3);

        var action = Assert.Single(expand);
        Assert.Equal(("Expand wildcard (2 columns)", "refactor.rewrite"), (action.Title, action.Kind));
        var edit = Assert.Single(action.Edit!.Changes[Uri]);
        Assert.Equal((new LspRange(new LspPosition(1, 7), new LspPosition(1, 8)), "A,\n       [B C]"), (edit.Range, edit.NewText));
        Assert.NotNull(Assert.Single(disabled).Disabled);
        Assert.Null(disabled[0].Edit);
        Assert.Empty(none);
    }

    private Task<LspCodeAction[]> CodeActionsAsync(int line, int character) =>
        _client.InvokeWithParameterObjectAsync<LspCodeAction[]>(
            "textDocument/codeAction",
            new { textDocument = new { uri = Uri }, range = new { start = new { line, character }, end = new { line, character } }, context = new { diagnostics = Array.Empty<object>() } },
            Ct);

    [Fact]
    public async Task Formatting_ReturnsMinimalEdits()
    {
        await InitializeAsync();
        await OpenAsync("select 1", version: 1);
        await _sink.NextAsync(Ct);

        var edits = await _client.InvokeWithParameterObjectAsync<LspTextEdit[]>(
            "textDocument/formatting",
            new { textDocument = new { uri = Uri }, options = new { tabSize = 4, insertSpaces = true } },
            Ct);

        var edit = Assert.Single(edits);
        Assert.Equal("SELECT", edit.NewText);
        Assert.Equal(new LspRange(new LspPosition(0, 0), new LspPosition(0, 6)), edit.Range);
    }

    [Fact]
    public async Task RangeFormatting_UsesTheEditorIndentAndTouchesOnlyTheRange()
    {
        await InitializeAsync();
        await OpenAsync("if 1 = 1 begin select 1 end\nselect   2", version: 1);
        await _sink.NextAsync(Ct);

        var edits = await _client.InvokeWithParameterObjectAsync<LspTextEdit[]>(
            "textDocument/rangeFormatting",
            new
            {
                textDocument = new { uri = Uri },
                range = new { start = new { line = 0, character = 0 }, end = new { line = 0, character = 5 } },
                options = new { tabSize = 2, insertSpaces = false },
            },
            Ct);

        Assert.All(edits, e => Assert.Equal(0, e.Range.Start.Line));
        Assert.Contains(edits, e => e.NewText.Contains("\n\tSELECT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShutdownThenExit_CompletesWithZeroExitCode()
    {
        await InitializeAsync();
        await _client.InvokeWithCancellationAsync<object?>("shutdown", arguments: null, Ct);
        await _client.NotifyAsync("exit");

        Assert.Equal(0, await _server.ExitCode.WaitAsync(Timeout, Ct));
    }

    [Fact]
    public async Task ExitWithoutShutdown_CompletesWithNonZeroExitCode()
    {
        await InitializeAsync();
        await _client.NotifyAsync("exit");

        Assert.Equal(1, await _server.ExitCode.WaitAsync(Timeout, Ct));
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _serverRpc.Dispose();
        _server.Dispose(); // and the history with it
        Directory.Delete(_profile, recursive: true);
        return ValueTask.CompletedTask;
    }

    private Task<JsonElement> InitializeAsync() =>
        _client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { processId = (int?)null, capabilities = new { } }, Ct);

    private Task OpenAsync(string text, int version) =>
        _client.NotifyWithParameterObjectAsync("textDocument/didOpen", new
        {
            textDocument = new { uri = Uri, languageId = "sql", version, text },
        });

    /// <summary>Stands in for DPAPI, which only Windows has.</summary>
    private sealed class NoProtection : IKeyProtector
    {
        public byte[] Protect(byte[] key) => key;

        public byte[] Unprotect(byte[] wrapped) => wrapped;
    }

    private sealed class DiagnosticsSink
    {
        private readonly Channel<PublishDiagnosticsParams> _received = Channel.CreateUnbounded<PublishDiagnosticsParams>();

        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public void Publish(PublishDiagnosticsParams parameters) => _received.Writer.TryWrite(parameters);

        public async Task<PublishDiagnosticsParams> NextAsync(CancellationToken cancellationToken) =>
            await _received.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(Timeout, cancellationToken);
    }
}
