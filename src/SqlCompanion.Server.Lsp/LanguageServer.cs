using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Binding;
using SqlCompanion.History;
using StreamJsonRpc;

namespace SqlCompanion.Server.Lsp;

/// <summary>
/// LSP request and notification handlers. Engine services are injected so every host exercises
/// the same implementation (ADR-0001).
/// </summary>
public sealed class LanguageServer : IDisposable
{
    private const string DiagnosticSource = "sqlwc";
    private const string RefactorRewrite = "refactor.rewrite";

    /// <summary>As much of an entry's first line as a list shows; generated SQL can be one line of megabytes.</summary>
    private const int HistoryLineLength = 200;

    private readonly ICompletionService completion;
    private readonly IFormattingService formatting;
    private readonly IDiagnosticService diagnostics;
    private readonly DocumentConnections? connections;
    private readonly ISignatureHelpService? signatures;
    private readonly IWildcardExpansionService? wildcards;
    private readonly IColumnPickerService? columns;
    private readonly UsageHistory? usage;
    private readonly HistoryStore? history;
    private readonly Timer? _pruning;
    private readonly DocumentStore _documents = new();
    private readonly ConcurrentDictionary<string, int> _analysisGeneration = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _publishing = new(1, 1);
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _shutdownRequested;

    public LanguageServer(ICompletionService completion, IFormattingService formatting, IDiagnosticService diagnostics, DocumentConnections? connections = null, ISignatureHelpService? signatures = null, IWildcardExpansionService? wildcards = null,
        IColumnPickerService? columns = null, UsageHistory? usage = null, HistoryStore? history = null)
    {
        this.history = history;
        if (history is not null)
        {
            // Entries expire also when nothing is recorded or searched. Not at once: starting up has better things to do.
            _pruning = new Timer(_ => history.Prune(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        }

        this.usage = usage;
        this.signatures = signatures;
        this.columns = columns;
        this.wildcards = wildcards;
        this.completion = completion;
        this.formatting = formatting;
        this.diagnostics = diagnostics;
        this.connections = connections;
        if (connections is not null)
        {
            // Resolution diagnostics depend on the catalogue: re-analyse its documents when it loads or changes.
            connections.Cache.Updated += snapshot => Reanalyse(connections.DocumentsOn(snapshot.Connection));
        }
    }

    public void Dispose()
    {
        _publishing.Dispose();
        _pruning?.Dispose();
        history?.Dispose();
    }

    /// <summary>Set by the host after the JSON-RPC connection is created; used for server→client notifications.</summary>
    public JsonRpc? Client { get; set; }

    /// <summary>Completes with the process exit code once the client sends <c>exit</c>.</summary>
    public Task<int> ExitCode => _exit.Task;

    /// <summary>The informational version, <c>1.0.0+&lt;commit&gt;</c>: hosts show it so a stale engine is visible.</summary>
    internal static string BuildVersion { get; } =
        typeof(LanguageServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(LanguageServer).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "JSON-RPC target methods are discovered as instance members.")]
    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public object Initialize(JsonElement parameters) => new
    {
        capabilities = new
        {
            textDocumentSync = TextDocumentSyncKind.Full,
            completionProvider = new { triggerCharacters = new[] { "@", "." } },
            signatureHelpProvider = new { triggerCharacters = new[] { "(", "," }, retriggerCharacters = new[] { " " } },
            documentFormattingProvider = true,
            codeActionProvider = new { codeActionKinds = new[] { RefactorRewrite } },
            documentRangeFormattingProvider = true,
        },
        serverInfo = new { name = "sqlwc-lsp", version = BuildVersion },
    };

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "JSON-RPC target methods are discovered as instance members.")]
    [JsonRpcMethod("initialized", UseSingleObjectParameterDeserialization = true)]
    public void Initialized(JsonElement parameters)
    {
    }

    [JsonRpcMethod("shutdown")]
    public object? Shutdown()
    {
        _shutdownRequested = true;
        return null;
    }

    [JsonRpcMethod("exit")]
    public void Exit() => _exit.TrySetResult(_shutdownRequested ? 0 : 1);

    [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
    public Task DidOpenAsync(DidOpenTextDocumentParams parameters, CancellationToken cancellationToken)
    {
        var document = parameters.TextDocument;
        return UpdateAndPublishAsync(new DocumentSnapshot(document.Uri, document.Version, document.Text), cancellationToken);
    }

    [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
    public Task DidChangeAsync(DidChangeTextDocumentParams parameters, CancellationToken cancellationToken)
    {
        // Full sync: the last change event carries the complete document text.
        if (parameters.ContentChanges.Count == 0)
        {
            return Task.CompletedTask;
        }

        var document = parameters.TextDocument;
        return UpdateAndPublishAsync(new DocumentSnapshot(document.Uri, document.Version, parameters.ContentChanges[^1].Text), cancellationToken);
    }

    [JsonRpcMethod("textDocument/didClose", UseSingleObjectParameterDeserialization = true)]
    public Task DidCloseAsync(DidCloseTextDocumentParams parameters, CancellationToken cancellationToken)
    {
        _documents.Remove(parameters.TextDocument.Uri);
        _analysisGeneration.TryRemove(parameters.TextDocument.Uri, out _);
        connections?.Remove(parameters.TextDocument.Uri);
        return PublishAsync(new PublishDiagnosticsParams(parameters.TextDocument.Uri, null, []), cancellationToken);
    }

    /// <summary>Host extension: the document's connection (SSMS sends it per query window).</summary>
    [JsonRpcMethod("sqlwc/setConnection", UseSingleObjectParameterDeserialization = true)]
    public void SetConnection(SetConnectionParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        connections?.Set(
            parameters.TextDocument.Uri,
            parameters.Server is null || parameters.Database is null
                ? null
                : new ConnectionSettings(parameters.Server, parameters.Database, parameters.Authentication ?? "windows", parameters.Encrypt, parameters.TrustServerCertificate)
                {
                    UserName = parameters.UserName,
                    Password = parameters.Password,
                    AccessToken = parameters.AccessToken,
                    AccessTokenExpiry = parameters.AccessTokenExpiry,
                });

        // Another database (or none) changes what resolves; a catalogue already cached raises no Updated event.
        Reanalyse([parameters.TextDocument.Uri]);
    }

    [JsonRpcMethod("sqlwc/catalogueStatus", UseSingleObjectParameterDeserialization = true)]
    public LspCatalogueStatus CatalogueStatus(CatalogueStatusParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return connections?.Status(parameters.TextDocument.Uri) ?? new LspCatalogueStatus("no-connection", null, null, 0, null, null, null);
    }

    [JsonRpcMethod("textDocument/completion", UseSingleObjectParameterDeserialization = true)]
    public async Task<LspCompletionList> CompletionAsync(CompletionParams parameters, CancellationToken cancellationToken)
    {
        if (!_documents.TryGet(parameters.TextDocument.Uri, out var snapshot))
        {
            return new LspCompletionList(false, []);
        }

        var offset = new LineMap(snapshot.Text).GetOffset(ToLinePosition(parameters.Position));
        var result = await completion.GetCompletionsAsync(snapshot, offset, cancellationToken).ConfigureAwait(false);

        // CMP-011: the items arrive in rank order; sortText keeps that order in clients that sort.
        var width = result.Items.Length.ToString(CultureInfo.InvariantCulture).Length;
        return new LspCompletionList(
            result.IsIncomplete,
            [.. result.Items.Select((i, index) => new LspCompletionItem(
                i.Label,
                ToLspKind(i.Kind),
                i.Detail,
                i.InsertText,
                i.InsertText is null ? null : i.Kind == CompletionItemKind.Snippet || i.InsertTextIsSnippet ? 2 : 1,
                i.Documentation,
                index.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0')))]);
    }

    /// <summary>CMP-011: the client inserted a completion item; noted in the local usage history (when it is kept).</summary>
    [JsonRpcMethod("sqlwc/completionAccepted", UseSingleObjectParameterDeserialization = true)]
    public void CompletionAccepted(CompletionAcceptedParams parameters)
    {
        if (usage is not null && parameters?.Label is { } label && FromLspKind(parameters.Kind) is { } kind)
        {
            usage.Record(kind, label);
        }
    }

    /// <summary>
    /// HIS-001: keeps a window's text. Answers once it is stored, so the host can hold it until then. Off the dispatch
    /// path, as are the other history requests: a long search must not delay completion.
    /// </summary>
    [JsonRpcMethod("sqlwc/historyRecord", UseSingleObjectParameterDeserialization = true)]
    public async Task<string> HistoryRecordAsync(HistoryRecordParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        HistoryEventKind? kind = parameters.Kind switch
        {
            "executed" => HistoryEventKind.Executed,
            "closed" => HistoryEventKind.Closed,
            "edited" => HistoryEventKind.Edited,
            _ => null,
        };
        if (history is null || kind is null || parameters.Text is null || parameters.WindowId is null)
        {
            return "refused";
        }

        var connection = parameters.Server is null || parameters.Database is null
            ? null
            : new HistoryConnection(parameters.Server, parameters.Database, parameters.Login ?? string.Empty);
        var capture = new HistoryCapture(kind.Value, parameters.WindowId, parameters.WindowName ?? string.Empty, parameters.Text, connection)
        {
            Selection = parameters is { SelectionStart: >= 0 and var start, SelectionLength: > 0 and var length } && length <= parameters.Text.Length - start
                ? new TextSpan(start, length)
                : null,
            IsUnsaved = parameters.IsUnsaved,
        };
        return await Task.Run(() => history.Keep(capture)).ConfigureAwait(false) switch
        {
            HistoryOutcome.Kept => "kept",
            HistoryOutcome.Refused => "refused",
            _ => "failed",
        };
    }

    [JsonRpcMethod("sqlwc/historyStatus")]
    public async Task<LspHistoryStatus> HistoryStatusAsync()
    {
        if (history is null)
        {
            return new LspHistoryStatus("not available in this engine", null, 0, 0);
        }

        var status = await Task.Run(() => history.Status).ConfigureAwait(false);
        return new LspHistoryStatus(status.OffReason, status.Notice, status.Entries, status.Bytes);
    }

    /// <summary>HIS-002: the newest matching texts. An empty list also when history is unavailable; the status says so.</summary>
    [JsonRpcMethod("sqlwc/historySearch", UseSingleObjectParameterDeserialization = true)]
    public async Task<IReadOnlyList<LspHistoryEntry>> HistorySearchAsync(HistorySearchParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (history is null)
        {
            return [];
        }

        var query = new HistoryQuery
        {
            Text = parameters.Text,
            Server = parameters.Server,
            Database = parameters.Database,
            From = parameters.From is { } from ? DateTimeOffset.FromUnixTimeMilliseconds(from) : null,
            ClosedUnsavedOnly = parameters.ClosedUnsavedOnly,
        };
        query = parameters.Limit is > 0 and var limit ? query with { Limit = limit } : query;
        var entries = await Task.Run(() => history.Search(query)).ConfigureAwait(false);
        return [.. entries.Select(e => new LspHistoryEntry(
            e.Id,
            e.Kind switch { HistoryEventKind.Executed => "executed", HistoryEventKind.Closed => "closed", _ => "edited" },
            e.At.ToUnixTimeMilliseconds(),
            e.WindowName,
            e.Connection?.Server,
            e.Connection?.Database,
            e.Connection?.Login,
            e.FirstLine.Length > HistoryLineLength ? e.FirstLine[..HistoryLineLength] : e.FirstLine,
            e.IsMasked,
            e.Times))];
    }

    [JsonRpcMethod("sqlwc/historyGet", UseSingleObjectParameterDeserialization = true)]
    public async Task<LspHistoryContent?> HistoryGetAsync(HistoryGetParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var content = history is null ? null : await Task.Run(() => history.Get(parameters.Id)).ConfigureAwait(false);
        return content is null ? null : new LspHistoryContent(content.Text, content.Selection?.Start, content.Selection?.Length, content.IsMasked);
    }

    [JsonRpcMethod("sqlwc/historyPlaces")]
    public async Task<IReadOnlyList<LspHistoryPlace>> HistoryPlacesAsync()
    {
        var places = history is null ? [] : await Task.Run(history.Places).ConfigureAwait(false);
        return [.. places.Select(p => new LspHistoryPlace(p.Server, p.Database))];
    }

    /// <summary>HIS-007: deletes what the scope names; an incomplete request deletes nothing.</summary>
    [JsonRpcMethod("sqlwc/historyDelete", UseSingleObjectParameterDeserialization = true)]
    public async Task<bool> HistoryDeleteAsync(HistoryDeleteParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return history is not null && await Task.Run(() => parameters switch
        {
            { Scope: "entry", Id: { } id } => history.Delete(id),
            { Scope: "server", Server: { Length: > 0 } server } => history.DeleteServer(server) is not null,
            { Scope: "all" } => history.DeleteAll(),
            _ => false,
        }).ConfigureAwait(false);
    }

    /// <summary>CMP-005: the signature of the call around the caret; null outside a known call.</summary>
    [JsonRpcMethod("textDocument/signatureHelp", UseSingleObjectParameterDeserialization = true)]
    public async Task<LspSignatureHelp?> SignatureHelpAsync(CompletionParams parameters, CancellationToken cancellationToken)
    {
        if (signatures is null || !_documents.TryGet(parameters.TextDocument.Uri, out var snapshot))
        {
            return null;
        }

        var offset = new LineMap(snapshot.Text).GetOffset(ToLinePosition(parameters.Position));
        if (await signatures.GetSignatureHelpAsync(snapshot, offset, cancellationToken).ConfigureAwait(false) is not { } help)
        {
            return null;
        }

        return new LspSignatureHelp(
            [.. help.Signatures.Select(s => new LspSignatureInformation(
                s.Label,
                s.Documentation,
                [.. s.Parameters.Select(p => new LspParameterInformation([p.Start, p.Start + p.Length], p.Documentation))]))],
            help.ActiveSignature,
            help.ActiveParameter);
    }

    /// <summary>
    /// CMP-009: the columns a pick can insert at the caret, in insertion order, for the document as last synchronised.
    /// </summary>
    [JsonRpcMethod("sqlwc/pickColumns", UseSingleObjectParameterDeserialization = true)]
    public async Task<LspColumnPick?> PickColumnsAsync(CompletionParams parameters, CancellationToken cancellationToken)
    {
        if (columns is null || !_documents.TryGet(parameters.TextDocument.Uri, out var snapshot))
        {
            return null;
        }

        var lines = new LineMap(snapshot.Text);
        var offset = lines.GetOffset(ToLinePosition(parameters.Position));
        var pick = await columns.GetColumnsAsync(snapshot, offset, cancellationToken).ConfigureAwait(false);
        return new LspColumnPick(
            [.. pick.Columns.Select(c => new LspPickableColumn(c.Source, c.Name, c.DataType, c.IsNullable, c.InsertText))],
            ToLspRange(lines, pick.Replace),
            pick.Problem);
    }

    /// <summary>
    /// CMP-010: one <c>refactor.rewrite</c> action expanding the wildcard at the caret (empty range) or every wildcard
    /// in the range. Disabled, with the reason, when wildcards are there but none can be expanded exactly.
    /// </summary>
    [JsonRpcMethod("textDocument/codeAction", UseSingleObjectParameterDeserialization = true)]
    public async Task<IReadOnlyList<LspCodeAction>> CodeActionAsync(CodeActionParams parameters, CancellationToken cancellationToken)
    {
        var only = parameters.Context?.Only;
        if (wildcards is null
            || only is { Count: > 0 } && !only.Any(k => RefactorRewrite.StartsWith(k, StringComparison.Ordinal))
            || !_documents.TryGet(parameters.TextDocument.Uri, out var snapshot))
        {
            return [];
        }

        var lines = new LineMap(snapshot.Text);
        var span = TextSpan.FromBounds(lines.GetOffset(ToLinePosition(parameters.Range.Start)), lines.GetOffset(ToLinePosition(parameters.Range.End)));
        var result = await wildcards.ExpandAsync(snapshot, span, cancellationToken).ConfigureAwait(false);
        if (result.Wildcards == 0)
        {
            return [];
        }

        var expanded = result.Edits.Length;
        var data = new WildcardActionData(result.Wildcards, expanded, result.Columns, result.Problem);
        if (expanded == 0)
        {
            return [new LspCodeAction(result.Wildcards == 1 ? "Expand wildcard" : "Expand wildcards", RefactorRewrite, null, new LspCodeActionDisabled(result.Problem ?? "nothing to expand"), data)];
        }

        var title = (result.Wildcards, expanded) switch
        {
            (1, _) => $"Expand wildcard ({result.Columns} columns)",
            var (all, done) when all == done => $"Expand {done} wildcards ({result.Columns} columns)",
            var (all, done) => $"Expand {done} of {all} wildcards ({result.Columns} columns)",
        };
        var edits = new Dictionary<string, IReadOnlyList<LspTextEdit>>(StringComparer.Ordinal)
        {
            [snapshot.Uri] = [.. result.Edits.Select(e => new LspTextEdit(ToLspRange(lines, e.Span), e.NewText))],
        };
        return [new LspCodeAction(title, RefactorRewrite, new LspWorkspaceEdit(edits), null, data)];
    }

    [JsonRpcMethod("textDocument/formatting", UseSingleObjectParameterDeserialization = true)]
    public Task<IReadOnlyList<LspTextEdit>> FormattingAsync(DocumentFormattingParams parameters, CancellationToken cancellationToken) =>
        FormatAsync(parameters.TextDocument, range: null, parameters.Options, cancellationToken);

    [JsonRpcMethod("textDocument/rangeFormatting", UseSingleObjectParameterDeserialization = true)]
    public Task<IReadOnlyList<LspTextEdit>> RangeFormattingAsync(DocumentRangeFormattingParams parameters, CancellationToken cancellationToken) =>
        FormatAsync(parameters.TextDocument, parameters.Range, parameters.Options, cancellationToken);

    private async Task<IReadOnlyList<LspTextEdit>> FormatAsync(
        TextDocumentIdentifier document, LspRange? range, LspFormattingOptions? options, CancellationToken cancellationToken)
    {
        if (!_documents.TryGet(document.Uri, out var snapshot))
        {
            return [];
        }

        var lines = new LineMap(snapshot.Text);
        TextSpan? span = range is null
            ? null
            : TextSpan.FromBounds(lines.GetOffset(ToLinePosition(range.Start)), lines.GetOffset(ToLinePosition(range.End)));
        var engineOptions = options is null ? null : new FormattingOptions(options.TabSize, options.InsertSpaces);
        var edits = await formatting.FormatAsync(snapshot, span, engineOptions, cancellationToken).ConfigureAwait(false);
        return [.. edits.Select(e => new LspTextEdit(ToLspRange(lines, e.Span), e.NewText))];
    }

    private Task UpdateAndPublishAsync(DocumentSnapshot snapshot, CancellationToken cancellationToken) =>
        _documents.TryUpdate(snapshot) ? AnalyseAndPublishAsync(snapshot, cancellationToken) : Task.CompletedTask;

    /// <summary>
    /// Computes and publishes diagnostics for <paramref name="snapshot"/>. Edits and catalogue changes both trigger
    /// analysis, possibly concurrently: only the latest analysis of the current version publishes, so neither an
    /// older version nor an older catalogue can overwrite newer results.
    /// </summary>
    private async Task AnalyseAndPublishAsync(DocumentSnapshot snapshot, CancellationToken cancellationToken)
    {
        var generation = _analysisGeneration.AddOrUpdate(snapshot.Uri, 1, (_, g) => g + 1);
        var found = await diagnostics.GetDiagnosticsAsync(snapshot, cancellationToken).ConfigureAwait(false);

        await _publishing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_documents.IsCurrent(snapshot) || _analysisGeneration.GetValueOrDefault(snapshot.Uri) != generation)
            {
                return; // superseded while computing
            }

            var lines = new LineMap(snapshot.Text);
            await PublishAsync(new PublishDiagnosticsParams(snapshot.Uri, snapshot.Version, ToLspDiagnostics(lines, found)), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _publishing.Release();
        }
    }

    /// <summary>Re-analyses open documents off the request path (catalogue loaded, connection changed).</summary>
    private void Reanalyse(IReadOnlyList<string> uris)
    {
        foreach (var uri in uris)
        {
            if (_documents.TryGet(uri, out var snapshot))
            {
                _ = Task.Run(() => AnalyseAndPublishAsync(snapshot, CancellationToken.None)).ContinueWith(
                    t => Console.Error.WriteLine($"Re-analysis failed: {t.Exception?.GetBaseException().GetType().Name}"),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }
        }
    }

    private Task PublishAsync(PublishDiagnosticsParams parameters, CancellationToken cancellationToken) =>
        Client is null
            ? Task.CompletedTask
            : Client.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics", parameters);

    private static LspDiagnostic[] ToLspDiagnostics(LineMap lines, ImmutableArray<Diagnostic> found) =>
        [.. found.Select(d => new LspDiagnostic(ToLspRange(lines, d.Span), (int)d.Severity, d.Id, DiagnosticSource, d.Message))];

    private static LinePosition ToLinePosition(LspPosition position) => new(position.Line, position.Character);

    private static LspRange ToLspRange(LineMap lines, TextSpan span)
    {
        var start = lines.GetPosition(span.Start);
        var end = lines.GetPosition(span.End);
        return new LspRange(new LspPosition(start.Line, start.Character), new LspPosition(end.Line, end.Character));
    }

    private static CompletionItemKind? FromLspKind(int kind) => kind switch
    {
        LspCompletionItemKind.Keyword => CompletionItemKind.Keyword,
        LspCompletionItemKind.Variable => CompletionItemKind.Variable,
        LspCompletionItemKind.Module => CompletionItemKind.Schema,
        LspCompletionItemKind.Struct => CompletionItemKind.Table,
        LspCompletionItemKind.Class => CompletionItemKind.View,
        LspCompletionItemKind.Field => CompletionItemKind.Column,
        LspCompletionItemKind.Function => CompletionItemKind.Function,
        LspCompletionItemKind.Method => CompletionItemKind.Procedure,
        LspCompletionItemKind.Snippet => CompletionItemKind.Snippet,
        LspCompletionItemKind.Reference => CompletionItemKind.Join,
        LspCompletionItemKind.Folder => CompletionItemKind.Database,
        _ => null,
    };

    private static int ToLspKind(CompletionItemKind kind) => kind switch
    {
        CompletionItemKind.Keyword => LspCompletionItemKind.Keyword,
        CompletionItemKind.Variable => LspCompletionItemKind.Variable,
        CompletionItemKind.Schema => LspCompletionItemKind.Module,
        CompletionItemKind.Table => LspCompletionItemKind.Struct,
        CompletionItemKind.View => LspCompletionItemKind.Class,
        CompletionItemKind.Column => LspCompletionItemKind.Field,
        CompletionItemKind.Function => LspCompletionItemKind.Function,
        CompletionItemKind.Procedure => LspCompletionItemKind.Method,
        CompletionItemKind.Snippet => LspCompletionItemKind.Snippet,
        CompletionItemKind.Join => LspCompletionItemKind.Reference,
        CompletionItemKind.Database => LspCompletionItemKind.Folder,
        _ => LspCompletionItemKind.Keyword,
    };
}
