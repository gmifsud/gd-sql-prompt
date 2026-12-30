namespace SqlCompanion.Server.Lsp;

// Minimal LSP 3.17 wire types for the Phase 0 slice. Serialised with camelCase naming.

public sealed record LspPosition(int Line, int Character);

public sealed record LspRange(LspPosition Start, LspPosition End);

public sealed record TextDocumentIdentifier(string Uri);

public sealed record VersionedTextDocumentIdentifier(string Uri, int Version);

public sealed record TextDocumentItem(string Uri, string LanguageId, int Version, string Text);

public sealed record DidOpenTextDocumentParams(TextDocumentItem TextDocument);

public sealed record TextDocumentContentChangeEvent(string Text);

public sealed record DidChangeTextDocumentParams(
    VersionedTextDocumentIdentifier TextDocument,
    IReadOnlyList<TextDocumentContentChangeEvent> ContentChanges);

public sealed record DidCloseTextDocumentParams(TextDocumentIdentifier TextDocument);

public sealed record CompletionParams(TextDocumentIdentifier TextDocument, LspPosition Position);

public sealed record LspFormattingOptions(int TabSize, bool InsertSpaces);

public sealed record DocumentFormattingParams(TextDocumentIdentifier TextDocument, LspFormattingOptions? Options);

public sealed record DocumentRangeFormattingParams(TextDocumentIdentifier TextDocument, LspRange Range, LspFormattingOptions? Options);

public sealed record LspTextEdit(LspRange Range, string NewText);

public sealed record CodeActionContext(IReadOnlyList<string>? Only);

public sealed record CodeActionParams(TextDocumentIdentifier TextDocument, LspRange Range, CodeActionContext? Context);

public sealed record LspWorkspaceEdit(IReadOnlyDictionary<string, IReadOnlyList<LspTextEdit>> Changes);

public sealed record LspCodeActionDisabled(string Reason);

/// <summary>Counts behind a wildcard expansion action, for hosts that report them (CMP-010).</summary>
public sealed record WildcardActionData(int Wildcards, int Expanded, int Columns, string? Problem);

public sealed record LspCodeAction(
    string Title,
    string Kind,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LspWorkspaceEdit? Edit,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LspCodeActionDisabled? Disabled,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] WildcardActionData? Data = null)
{
    /// <summary>The findings this fixes (ANA-009).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LspDiagnostic>? Diagnostics { get; init; }

    /// <summary>The fix is certain, so a host may apply it without asking.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPreferred { get; init; }
}

/// <summary><c>sqlwc/setConnection</c>: the document's server and database; a null server clears it.</summary>
/// <summary>
/// <c>sqlwc/setConnection</c>. For SQL authentication the host passes the login and password of its own connection;
/// for Entra ID, the account and an access token SSMS renews, re-sent when renewed (S5: SSMS already holds them). The
/// engine keeps them in memory only and never logs or stores them.
/// </summary>
public sealed record SetConnectionParams(
    TextDocumentIdentifier TextDocument,
    string? Server,
    string? Database,
    string? Authentication,
    bool Encrypt,
    bool TrustServerCertificate,
    string? UserName = null,
    string? Password = null,
    string? AccessToken = null,
    DateTimeOffset? AccessTokenExpiry = null)
{
    /// <summary>Never prints the password or token (a record prints every member by default).</summary>
    public override string ToString() =>
        $"{Server}/{Database} ({Authentication}{(Password is null ? string.Empty : ", password supplied")}{(AccessToken is null ? string.Empty : ", token supplied")})";
}

public sealed record CatalogueStatusParams(TextDocumentIdentifier TextDocument);

/// <summary><c>sqlwc/catalogueStatus</c> result. <c>State</c>: no-connection, unsupported, loading, failed, refreshing or ready.</summary>
public sealed record LspCatalogueStatus(string State, string? Server, string? Database, int Objects, string? Completeness, string? LoadedAt, string? Error);

/// <summary>An LSP completion item; the optional fields are omitted when null.</summary>
/// <param name="Label">Shown and filtered on.</param>
/// <param name="Kind">LSP <c>CompletionItemKind</c>.</param>
/// <param name="Detail">One line beside the label.</param>
/// <param name="InsertText">Text to insert instead of the label (a snippet template when the format is 2).</param>
/// <param name="InsertTextFormat">1 plain text, 2 snippet (LSP).</param>
/// <param name="Documentation">Longer help, e.g. a snippet's preview.</param>
/// <param name="SortText">The item's place in the engine's ranking (CMP-011), compared ordinally.</param>
public sealed record LspCompletionItem(
    string Label,
    int Kind,
    string? Detail,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? InsertText = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? InsertTextFormat = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Documentation = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SortText = null);

/// <summary>
/// <c>sqlwc/completionAccepted</c> (client → server notification, CMP-011): the user inserted this item. It feeds the
/// local usage history; the server answers nothing.
/// </summary>
/// <param name="TextDocument">The document it was inserted in.</param>
/// <param name="Label">The item's label, as the server sent it.</param>
/// <param name="Kind">The item's LSP <c>CompletionItemKind</c>, as the server sent it.</param>
public sealed record CompletionAcceptedParams(TextDocumentIdentifier TextDocument, string Label, int Kind);

/// <summary>LSP <c>ParameterInformation</c>: <c>label</c> is the [start, end) offsets of the parameter in the signature's label.</summary>
public sealed record LspParameterInformation(
    IReadOnlyList<int> Label,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Documentation);

public sealed record LspSignatureInformation(
    string Label,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Documentation,
    IReadOnlyList<LspParameterInformation> Parameters);

public sealed record LspSignatureHelp(IReadOnlyList<LspSignatureInformation> Signatures, int ActiveSignature, int ActiveParameter);

public sealed record LspCompletionList(bool IsIncomplete, IReadOnlyList<LspCompletionItem> Items);

/// <summary>A column the picker offers (<c>sqlwc/pickColumns</c>, CMP-009).</summary>
public sealed record LspPickableColumn(string Source, string Name, string? Type, bool? Nullable, string InsertText);

/// <summary>
/// The columns at a position, in insertion order, and the range a pick replaces; <c>problem</c> (no object names) when
/// there are none.
/// </summary>
public sealed record LspColumnPick(IReadOnlyList<LspPickableColumn> Columns, LspRange Range, string? Problem);

/// <summary><c>sqlwc/history/search</c>: the search box as typed; at most <c>Limit</c> tabs (200).</summary>
public sealed record HistorySearchParams(string? Query, int? Limit);

/// <summary>A tab, with its newest matching version. <c>SavedAt</c> is ISO 8601.</summary>
public sealed record LspHistoryEntry(long TabId, long VersionId, string Title, string? Path, string? Server, string? Database, string SavedAt, bool IsClosed, int Versions, string Summary);

/// <summary>Newest first. <c>Problem</c> says why there are none, when that is not simply "no match".</summary>
public sealed record LspHistoryResults(IReadOnlyList<LspHistoryEntry> Entries, bool IsTruncated, bool IsRecording, string? Problem);

public sealed record HistoryVersionsParams(long TabId);

public sealed record LspHistoryVersion(long VersionId, string SavedAt, string? Server, string? Database);

public sealed record HistoryTextParams(long VersionId);

/// <summary><c>Text</c> is null when the version is gone.</summary>
public sealed record LspHistoryText(string? Text);

/// <summary>Exactly one of <c>TabId</c> and <c>All</c>.</summary>
public sealed record HistoryDeleteParams(long? TabId, bool All);

/// <summary><c>Data</c> tells the host that <c>textDocument/codeAction</c> has a fix for it; null when there is none (ANA-009).</summary>
public sealed record LspDiagnostic(
    LspRange Range,
    int Severity,
    string Code,
    string Source,
    string Message,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LspDiagnosticFix? Data = null);

/// <summary>A fix's title, and whether <c>source.fixAll</c> applies it.</summary>
public sealed record LspDiagnosticFix(string Fix, bool IsCertain);

/// <summary><c>sqlwc/rules</c>: the document whose rules are asked for (ANA-010).</summary>
public sealed record RulesParams(TextDocumentIdentifier TextDocument);

/// <summary>
/// A rule as it applies to the document. Severities are <c>error</c>, <c>warning</c>, <c>information</c>, <c>hint</c> and
/// <c>off</c>; <c>SetBy</c> is <c>default</c>, <c>personal</c> or <c>project</c>.
/// </summary>
public sealed record LspRule(string Id, string Title, string Rationale, bool IsConfigurable, string Severity, string DefaultSeverity, string SetBy, bool CanSuppress);

/// <summary><c>sqlwc/setRule</c>: a rule's severity in the personal file.</summary>
public sealed record SetRuleParams(TextDocumentIdentifier TextDocument, string Rule, string Severity);

/// <summary><c>sqlwc/suppress</c>: the comment that accepts a rule's finding at a position (ANA-008).</summary>
public sealed record SuppressParams(TextDocumentIdentifier TextDocument, LspPosition Position, string Rule);

/// <summary>What to insert at <c>Position</c>; the reason is typed at offset <c>Caret</c> of <c>NewText</c>.</summary>
public sealed record LspSuppression(LspPosition Position, string NewText, int Caret);

/// <summary><c>Problem</c> says why nothing was changed; null when it was.</summary>
public sealed record LspSetRuleResult(string? Problem);

public sealed record PublishDiagnosticsParams(string Uri, int? Version, IReadOnlyList<LspDiagnostic> Diagnostics);

/// <summary>LSP <c>CompletionItemKind</c> values.</summary>
internal static class LspCompletionItemKind
{
    public const int Function = 3;
    public const int Field = 5;
    public const int Variable = 6;
    public const int Class = 7;
    public const int Module = 9;
    public const int Keyword = 14;
    public const int Snippet = 15;
    public const int Reference = 18;
    public const int Folder = 19;
    public const int Struct = 22;
    public const int Method = 2;
}

/// <summary>LSP <c>TextDocumentSyncKind</c> values.</summary>
internal static class TextDocumentSyncKind
{
    public const int Full = 1;
}
