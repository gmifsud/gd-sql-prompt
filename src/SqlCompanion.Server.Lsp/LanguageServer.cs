using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Syntax;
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
    private const string QuickFix = "quickfix";
    private const string FixAll = "source.fixAll";

    private readonly ICompletionService completion;
    private readonly IFormattingService formatting;
    private readonly IDiagnosticService diagnostics;
    private readonly DocumentConnections? connections;
    private readonly ISignatureHelpService? signatures;
    private readonly IWildcardExpansionService? wildcards;
    private readonly IColumnPickerService? columns;
    private readonly UsageHistory? usage;
    private readonly HistoryRecorder? history;
    private readonly RuleSettings rules;
    private readonly DocumentStore _documents = new();
    private readonly ConcurrentDictionary<string, int> _analysisGeneration = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _publishing = new(1, 1);
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _shutdownRequested;

    public LanguageServer(ICompletionService completion, IFormattingService formatting, IDiagnosticService diagnostics, DocumentConnections? connections = null, ISignatureHelpService? signatures = null, IWildcardExpansionService? wildcards = null,
        IColumnPickerService? columns = null, UsageHistory? usage = null, HistoryRecorder? history = null, RuleSettings? rules = null)
    {
        this.rules = rules ?? new RuleSettings(personalPath: null);
        this.history = history;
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

    public void Dispose() => _publishing.Dispose();

    /// <summary>Set by the host after the JSON-RPC connection is created; used for server→client notifications.</summary>
    public JsonRpc? Client { get; set; }

    /// <summary>Completes with the process exit code once the client sends <c>exit</c>.</summary>
    public Task<int> ExitCode => _exit.Task;

    /// <summary>The informational version, <c>1.0.0+&lt;commit&gt;</c>: hosts show it so a stale engine is visible.</summary>
    internal static string BuildVersion { get; } =
        typeof(LanguageServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(LanguageServer).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public object Initialize(JsonElement parameters)
    {
        history?.SetHost(parameters.TryGetProperty("processId", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt32() : null);
        return Capabilities;
    }

    private static object Capabilities { get; } = new
    {
        capabilities = new
        {
            textDocumentSync = TextDocumentSyncKind.Full,
            completionProvider = new { triggerCharacters = new[] { "@", "." } },
            signatureHelpProvider = new { triggerCharacters = new[] { "(", "," }, retriggerCharacters = new[] { " " } },
            documentFormattingProvider = true,
            codeActionProvider = new { codeActionKinds = new[] { QuickFix, RefactorRewrite, FixAll } },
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
        history?.Closed(parameters.TextDocument.Uri);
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

        if (parameters.Server is not null && parameters.Database is not null)
        {
            history?.Connected(parameters.TextDocument.Uri, parameters.Server, parameters.Database);
        }

        // Another database (or none) changes what resolves; a catalogue already cached raises no Updated event.
        Reanalyse([parameters.TextDocument.Uri]);
    }

    [JsonRpcMethod("sqlwc/catalogueStatus", UseSingleObjectParameterDeserialization = true)]
    public LspCatalogueStatus CatalogueStatus(CatalogueStatusParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return connections?.Status(parameters.TextDocument.Uri) ?? new LspCatalogueStatus("no-connection", null, null, 0, null, null, null);
    }

    /// <summary>ANA-010: what the rules mean, and how severe each is for the document.</summary>
    [JsonRpcMethod("sqlwc/rules", UseSingleObjectParameterDeserialization = true)]
    public IReadOnlyList<LspRule> Rules(RulesParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return
        [
            .. rules.Describe(parameters.TextDocument.Uri).Select(s => new LspRule(
                s.Rule.Id, s.Rule.Title, s.Rule.Rationale, s.Rule.IsConfigurable, RuleConfiguration.NameOf(s.Severity), RuleConfiguration.NameOf(s.Rule.DefaultSeverity),
                s.Origin switch { RuleOrigin.Project => "project", RuleOrigin.Personal => "personal", _ => "default" },
                InlineSuppressions.CanSuppress(s.Rule.Id))),
        ];
    }

    /// <summary>ANA-007, ANA-010: changes a rule in the personal file and shows the effect in every open document.</summary>
    [JsonRpcMethod("sqlwc/setRule", UseSingleObjectParameterDeserialization = true)]
    public LspSetRuleResult SetRule(SetRuleParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (!RuleConfiguration.TryReadSeverity(parameters.Severity ?? string.Empty, out var severity))
        {
            return new LspSetRuleResult("unknown severity");
        }

        var problem = rules.Set(parameters.TextDocument.Uri, parameters.Rule ?? string.Empty, severity);
        if (problem is null)
        {
            Reanalyse(_documents.Uris);
        }

        return new LspSetRuleResult(problem);
    }

    /// <summary>ANA-008: the comment that suppresses a rule for the statement at a position; null when there is nothing to suppress.</summary>
    [JsonRpcMethod("sqlwc/suppress", UseSingleObjectParameterDeserialization = true)]
    public LspSuppression? Suppress(SuppressParams parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (!_documents.TryGet(parameters.TextDocument.Uri, out var snapshot))
        {
            return null;
        }

        var lines = new LineMap(snapshot.Text);
        return InlineSuppressions.CommentFor(SyntaxTree.ParseShared(snapshot.Text), parameters.Rule ?? string.Empty, lines.GetOffset(ToLinePosition(parameters.Position))) is { } edit
            ? new LspSuppression(ToLspRange(lines, new TextSpan(edit.Position, 0)).Start, edit.Text, edit.Caret)
            : null;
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

    /// <summary>HIS-002: tabs whose text, file, server, database and date match; see <see cref="HistoryFilter"/> for the syntax.</summary>
    [JsonRpcMethod("sqlwc/history/search", UseSingleObjectParameterDeserialization = true)]
    public async Task<LspHistoryResults> SearchHistoryAsync(HistorySearchParams parameters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (history is null)
        {
            return new LspHistoryResults([], false, false, "SQL history is turned off for this engine (SQLCOMPANION_HISTORY).");
        }

        var filter = HistoryFilter.Parse(parameters.Query, TimeProvider.System, out var problem);
        if (problem is not null)
        {
            return new LspHistoryResults([], false, history.IsRecording, problem);
        }

        await history.SettleAsync().WaitAsync(cancellationToken).ConfigureAwait(false); // a window closed a moment ago is found
        var results = await Task.Run(() => history.Store.Search(filter, Math.Clamp(parameters.Limit ?? 200, 1, 1000), cancellationToken), cancellationToken).ConfigureAwait(false);
        return new LspHistoryResults(
            [.. results.Entries.Select(e => new LspHistoryEntry(e.TabId, e.VersionId, e.Document.Title, e.Document.Path, e.Server, e.Database, Timestamp(e.SavedAt), e.IsClosed, e.Versions, e.Summary))],
            results.IsTruncated,
            history.IsRecording,
            results.Problem);
    }

    /// <summary>HIS-001: a tab's versions, newest first.</summary>
    [JsonRpcMethod("sqlwc/history/versions", UseSingleObjectParameterDeserialization = true)]
    public async Task<IReadOnlyList<LspHistoryVersion>> HistoryVersionsAsync(HistoryVersionsParams parameters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return history is null
            ? []
            : await Task.Run(() => (LspHistoryVersion[])[.. history.Store.GetVersions(parameters.TabId).Select(v => new LspHistoryVersion(v.VersionId, Timestamp(v.SavedAt), v.Server, v.Database))], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>HIS-004: a version's complete text.</summary>
    [JsonRpcMethod("sqlwc/history/text", UseSingleObjectParameterDeserialization = true)]
    public async Task<LspHistoryText> HistoryTextAsync(HistoryTextParams parameters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return new LspHistoryText(history is null ? null : await Task.Run(() => history.Store.GetText(parameters.VersionId), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>HIS-007: deletes one tab, or everything when <c>all</c> says so; true when done.</summary>
    [JsonRpcMethod("sqlwc/history/delete", UseSingleObjectParameterDeserialization = true)]
    public async Task<bool> DeleteHistoryAsync(HistoryDeleteParams parameters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (history is null || (parameters.TabId is null) != parameters.All)
        {
            return false; // neither, or both: never guess at "everything"
        }

        await history.SettleAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => history.Store.Delete(parameters.TabId), CancellationToken.None).ConfigureAwait(false);
    }

    private static string Timestamp(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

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
    /// ANA-009: a <c>quickfix</c> for each finding in the range that has one, and, when asked for by name, one
    /// <c>source.fixAll</c> action with every certain fix in the range. CMP-010: wildcard expansion.
    /// </summary>
    [JsonRpcMethod("textDocument/codeAction", UseSingleObjectParameterDeserialization = true)]
    public async Task<IReadOnlyList<LspCodeAction>> CodeActionAsync(CodeActionParams parameters, CancellationToken cancellationToken)
    {
        if (!_documents.TryGet(parameters.TextDocument.Uri, out var snapshot))
        {
            return [];
        }

        var only = parameters.Context?.Only ?? [];
        bool IsWanted(string kind) => only.Any(k => kind == k || kind.StartsWith(k + ".", StringComparison.Ordinal));
        var lines = new LineMap(snapshot.Text);
        var span = TextSpan.FromBounds(lines.GetOffset(ToLinePosition(parameters.Range.Start)), lines.GetOffset(ToLinePosition(parameters.Range.End)));
        var actions = new List<LspCodeAction>();
        if (only.Count == 0 || IsWanted(QuickFix) || IsWanted(FixAll))
        {
            var found = await diagnostics.GetDiagnosticsAsync(snapshot, cancellationToken).ConfigureAwait(false);
            if (only.Count == 0 || IsWanted(QuickFix))
            {
                actions.AddRange(QuickFixes.In(found, span).Select(d => FixAction(d.Fix!.Title, QuickFix, snapshot.Uri, lines, [d]) with { IsPreferred = d.Fix.IsCertain }));
            }

            if (IsWanted(FixAll) && QuickFixes.Together(found, span) is { IsEmpty: false } together)
            {
                actions.Add(FixAction(together.Length == 1 ? "Fix 1 finding" : $"Fix {together.Length} findings", FixAll, snapshot.Uri, lines, together));
            }
        }

        if (only.Count == 0 || IsWanted(RefactorRewrite))
        {
            actions.AddRange(await ExpandWildcardsAsync(snapshot, lines, span, cancellationToken).ConfigureAwait(false));
        }

        return actions;
    }

    private static LspCodeAction FixAction(string title, string kind, string uri, LineMap lines, ImmutableArray<Diagnostic> fixedOnes) =>
        new(title, kind, Changes(uri, lines, fixedOnes.Select(d => d.Fix!.Edit)), null) { Diagnostics = ToLspDiagnostics(lines, fixedOnes) };

    private static LspWorkspaceEdit Changes(string uri, LineMap lines, IEnumerable<TextEdit> edits) =>
        new(new Dictionary<string, IReadOnlyList<LspTextEdit>>(StringComparer.Ordinal) { [uri] = [.. edits.Select(e => new LspTextEdit(ToLspRange(lines, e.Span), e.NewText))] });

    /// <summary>
    /// CMP-010: one <c>refactor.rewrite</c> action expanding the wildcard at the caret (empty range) or every wildcard
    /// in the range. Disabled, with the reason, when wildcards are there but none can be expanded exactly.
    /// </summary>
    private async Task<IReadOnlyList<LspCodeAction>> ExpandWildcardsAsync(DocumentSnapshot snapshot, LineMap lines, TextSpan span, CancellationToken cancellationToken)
    {
        if (wildcards is null)
        {
            return [];
        }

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
        return [new LspCodeAction(title, RefactorRewrite, Changes(snapshot.Uri, lines, result.Edits), null, data)];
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

    private Task UpdateAndPublishAsync(DocumentSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!_documents.TryUpdate(snapshot))
        {
            return Task.CompletedTask;
        }

        history?.Changed(snapshot.Uri, snapshot.Text);
        return AnalyseAndPublishAsync(snapshot, cancellationToken);
    }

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
        [.. found.Select(d => new LspDiagnostic(ToLspRange(lines, d.Span), (int)d.Severity, d.Id, DiagnosticSource, d.Message, d.Fix is { } fix ? new LspDiagnosticFix(fix.Title, fix.IsCertain) : null))];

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
