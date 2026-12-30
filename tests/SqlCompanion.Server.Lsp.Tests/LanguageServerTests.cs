using System.Text.Json;
using System.Threading.Channels;
using Nerdbank.Streams;
using SqlCompanion.Engine.Analysis;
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
    private readonly string _ruleFile = Path.Combine(Directory.CreateTempSubdirectory("sqlc-lsp-").FullName, "rules.json");

    public LanguageServerTests()
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        (_serverRpc, _server) = LanguageServerHost.Start(serverStream, serverStream, rules: new RuleSettings(_ruleFile));

        _client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, LanguageServerHost.CreateFormatter()));
        _client.AddLocalRpcTarget(_sink);
        _client.StartListening();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task History_TurnedOff_SaysSo_AndDeletesNothing()
    {
        await InitializeAsync();
        var found = await _client.InvokeWithParameterObjectAsync<LspHistoryResults>("sqlwc/history/search", new { query = "x" }, Ct);

        Assert.Contains("turned off", found.Problem, StringComparison.Ordinal);
        Assert.False(await _client.InvokeWithParameterObjectAsync<bool>("sqlwc/history/delete", new { all = true }, Ct));
    }

    [Fact]
    public async Task DeleteHistory_NeedsExactlyOneTarget()
    {
        var directory = Path.GetDirectoryName(_ruleFile)!;
        using var history = new History.HistoryRecorder(new History.HistoryStore(Path.Combine(directory, "history.db")), () => History.HistoryOptions.Default);
        using var server = LanguageServerHost.Start(Stream.Null, new MemoryStream(), history: history).Server;
        history.Changed(Uri, "SELECT 1");
        history.Closed(Uri);

        Assert.False(await server.DeleteHistoryAsync(new HistoryDeleteParams(null, false), Ct)); // a client's mistake is not "everything"
        Assert.False(await server.DeleteHistoryAsync(new HistoryDeleteParams(1, true), Ct));
        Assert.Single((await server.SearchHistoryAsync(new HistorySearchParams(null, null), Ct)).Entries);
        Assert.True(await server.DeleteHistoryAsync(new HistoryDeleteParams(null, true), Ct));
        Assert.Empty((await server.SearchHistoryAsync(new HistorySearchParams(null, null), Ct)).Entries);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Initialize_AdvertisesPhase0Capabilities()
    {
        var result = await InitializeAsync();
        var capabilities = result.GetProperty("capabilities");

        Assert.Equal(1, capabilities.GetProperty("textDocumentSync").GetInt32());
        Assert.True(capabilities.GetProperty("documentFormattingProvider").GetBoolean());
        Assert.Contains("@", capabilities.GetProperty("completionProvider").GetProperty("triggerCharacters").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["quickfix", "refactor.rewrite", "source.fixAll"], capabilities.GetProperty("codeActionProvider").GetProperty("codeActionKinds").EnumerateArray().Select(e => e.GetString()));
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
    public async Task QueryRiskDiagnostics_HaveTheConfiguredSeverity()
    {
        await File.WriteAllTextAsync(_ruleFile, """{ "rules": { "SQLC0301": "error", "SQLC0303": "off" } }""", Ct);
        await InitializeAsync();

        await OpenAsync("IF @a = NULL DELETE FROM dbo.Orders;\nUPDATE dbo.Orders SET Status = 1;", version: 1);
        var published = await _sink.NextAsync(Ct);
        Assert.Equal([("SQLC0301", 1), ("SQLC0302", 2)], published.Diagnostics.Select(d => (d.Code, d.Severity)));
    }

    [Fact]
    public async Task ChangingARule_PublishesEveryOpenDocumentAgain()
    {
        await InitializeAsync();
        const string Other = "file:///other.sql";
        await OpenAsync("DELETE FROM dbo.Orders;", version: 1);
        await _sink.NextAsync(Ct);
        await _client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri = Other, languageId = "sql", version = 5, text = "DELETE FROM dbo.Lines;" } });
        await _sink.NextAsync(Ct);

        var result = await _client.InvokeWithParameterObjectAsync<LspSetRuleResult>("sqlwc/setRule", new { textDocument = new { uri = Uri }, rule = "SQLC0301", severity = "error" }, Ct);
        Assert.Null(result.Problem);
        PublishDiagnosticsParams[] again = [await _sink.NextAsync(Ct), await _sink.NextAsync(Ct)];
        Assert.Equal([(Other, 5), (Uri, 1)], again.Select(p => (p.Uri, p.Version ?? 0)).OrderByDescending(p => p.Item2));
        Assert.All(again, p => Assert.Equal(1, Assert.Single(p.Diagnostics).Severity));

        var rules = await _client.InvokeWithParameterObjectAsync<IReadOnlyList<LspRule>>("sqlwc/rules", new { textDocument = new { uri = Uri } }, Ct);
        Assert.Equal(("error", "warning", "personal"), rules.Where(r => r.Id == "SQLC0301").Select(r => (r.Severity, r.DefaultSeverity, r.SetBy)).Single());
        Assert.False(rules.Single(r => r.Id == "SQLC0001").IsConfigurable);
        Assert.Equal((false, true, false), (rules.Single(r => r.Id == "SQLC0001").CanSuppress, rules.Single(r => r.Id == "SQLC0301").CanSuppress, rules.Single(r => r.Id == "SQLC0401").CanSuppress));
    }

    [Fact]
    public async Task Suppress_ReturnsTheComment_AndASuppressedFindingIsNotPublished()
    {
        await InitializeAsync();
        await OpenAsync("SELECT 1;\n  DELETE FROM dbo.T;", version: 1);
        var finding = Assert.Single((await _sink.NextAsync(Ct)).Diagnostics);

        Task<LspSuppression?> Suppress(string rule) => _client.InvokeWithParameterObjectAsync<LspSuppression?>(
            "sqlwc/suppress", new { textDocument = new { uri = Uri }, position = finding.Range.Start, rule }, Ct);
        Assert.Equal(new LspSuppression(new LspPosition(1, 2), "-- sqlwc-ignore SQLC0301: \n  ", 26), await Suppress("SQLC0301"));
        Assert.Null(await Suppress("SQLC0101"));

        await OpenAsync("SELECT 1;\n  -- sqlwc-ignore SQLC0301: emptied before every load\n  DELETE FROM dbo.T;", version: 2);
        Assert.Empty((await _sink.NextAsync(Ct)).Diagnostics);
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

    [Fact]
    public async Task UnusedDeclarations_ArePublished_WithoutAFix()
    {
        await InitializeAsync();
        await OpenAsync("CREATE PROCEDURE dbo.p @a int AS\nDECLARE @b int;", version: 1);
        Assert.Equal([("SQLC0502", 3, 0), ("SQLC0501", 3, 1)], (await _sink.NextAsync(Ct)).Diagnostics.Select(d => (d.Code, (int)d.Severity, d.Range.Start.Line)));
    }

    [Fact]
    public async Task QuickFixes_AreAnnounced_OfferedOneByOne_AndTogetherOnRequest()
    {
        await InitializeAsync();
        await OpenAsync("SELECT 1 WHERE @a = NULL;\nSELECT 2 WHERE @b = NULL);", version: 1);
        var published = (await _sink.NextAsync(Ct)).Diagnostics;
        Assert.Equal(
            [("SQLC0102", new LspDiagnosticFix("Remove this ')'", false)), ("SQLC0303", new LspDiagnosticFix("Use IS NULL", true)), ("SQLC0303", new LspDiagnosticFix("Use IS NULL", true))],
            published.Select(d => (d.Code, d.Data!)));

        Task<LspCodeAction[]> Actions(params string[] only) => _client.InvokeWithParameterObjectAsync<LspCodeAction[]>(
            "textDocument/codeAction",
            new { textDocument = new { uri = Uri }, range = new { start = new { line = 1, character = 0 }, end = new { line = 1, character = 26 } }, context = new { diagnostics = Array.Empty<object>(), only } },
            Ct);

        var single = await Actions("quickfix");
        Assert.Equal([("Remove this ')'", false), ("Use IS NULL", true)], single.Select(a => (a.Title, a.IsPreferred)));
        Assert.All(single, a => Assert.Equal("quickfix", a.Kind));
        Assert.Equal(new LspTextEdit(new LspRange(new LspPosition(1, 18), new LspPosition(1, 19)), "IS"), Assert.Single(single[1].Edit!.Changes[Uri]));
        Assert.Equal(published[2], Assert.Single(single[1].Diagnostics!));

        var all = Assert.Single(await Actions("source")); // a kind includes the kinds below it
        Assert.Equal(("Fix 1 finding", "source.fixAll"), (all.Title, all.Kind)); // the range, and certain fixes only
        Assert.Single(all.Edit!.Changes[Uri]);
        Assert.Equal(2, (await Actions()).Length); // unasked, a client gets no fix-all
        Assert.Empty(await Actions("refactor"));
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
        Directory.Delete(Path.GetDirectoryName(_ruleFile)!, recursive: true);
        return ValueTask.CompletedTask;
    }

    private Task<JsonElement> InitializeAsync() =>
        _client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { processId = (int?)null, capabilities = new { } }, Ct);

    private Task OpenAsync(string text, int version) =>
        _client.NotifyWithParameterObjectAsync("textDocument/didOpen", new
        {
            textDocument = new { uri = Uri, languageId = "sql", version, text },
        });

    private sealed class DiagnosticsSink
    {
        private readonly Channel<PublishDiagnosticsParams> _received = Channel.CreateUnbounded<PublishDiagnosticsParams>();

        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public void Publish(PublishDiagnosticsParams parameters) => _received.Writer.TryWrite(parameters);

        public async Task<PublishDiagnosticsParams> NextAsync(CancellationToken cancellationToken) =>
            await _received.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(Timeout, cancellationToken);
    }
}
