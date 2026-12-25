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
    WildcardActionData Data);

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

/// <summary>
/// <c>sqlwc/historyRecord</c> (HIS-001): a window's text at a moment worth keeping. It carries its own text and
/// connection, since the window may be gone, or connected elsewhere, when it arrives. The result is <c>kept</c>,
/// <c>refused</c> (excluded, off, incomplete) or <c>failed</c>, which may work later.
/// </summary>
/// <param name="Kind"><c>executed</c>, <c>closed</c> or <c>edited</c>.</param>
/// <param name="WindowId">Identifies the window while it is open.</param>
/// <param name="WindowName">Its title or file name.</param>
/// <param name="Text">Its whole text.</param>
/// <param name="SelectionStart">The part that ran; null for all of it.</param>
/// <param name="SelectionLength">Length of that part.</param>
/// <param name="IsUnsaved">It has changes that are not in a file.</param>
/// <param name="Server">Its server; null when unknown.</param>
/// <param name="Database">Its database; null when unknown.</param>
/// <param name="Login">Its login, if one is named.</param>
public sealed record HistoryRecordParams(
    string Kind, string WindowId, string WindowName, string Text, int? SelectionStart = null, int? SelectionLength = null,
    bool IsUnsaved = false, string? Server = null, string? Database = null, string? Login = null)
{
    /// <summary>Never prints the query (a record prints every member by default).</summary>
    public override string ToString() => $"history {Kind}, {Text?.Length} characters";
}

/// <summary><c>sqlwc/historyStatus</c> result: why nothing is recorded (null when it is), a notice, and how much is kept.</summary>
public sealed record LspHistoryStatus(string? OffReason, string? Notice, int Entries, long Bytes);

/// <summary><c>sqlwc/historySearch</c> (HIS-002): all terms must match; null means any.</summary>
/// <param name="Text">Anywhere in the query, ignoring case.</param>
/// <param name="Server">The whole name, ignoring case.</param>
/// <param name="Database">The whole name, ignoring case.</param>
/// <param name="From">Unix time in milliseconds.</param>
/// <param name="ClosedUnsavedOnly">Only windows closed with unsaved changes.</param>
/// <param name="Limit">The newest this many.</param>
public sealed record HistorySearchParams(
    string? Text = null, string? Server = null, string? Database = null, long? From = null, bool ClosedUnsavedOnly = false, int? Limit = null)
{
    public override string ToString() => "history search";
}

/// <summary>One text found, with its latest matching event. <c>At</c> is Unix time in milliseconds.</summary>
public sealed record LspHistoryEntry(
    long Id, string Kind, long At, string WindowName, string? Server, string? Database, string? Login, string FirstLine, bool IsMasked, int Times)
{
    /// <summary>Never prints the query or names (a record prints every member by default).</summary>
    public override string ToString() => $"history entry {Id}";
}

public sealed record HistoryGetParams(long Id);

/// <summary><c>sqlwc/historyGet</c> result: the whole text, and the part that ran if it was not all of it.</summary>
public sealed record LspHistoryContent(string Text, int? SelectionStart, int? SelectionLength, bool IsMasked)
{
    public override string ToString() => $"history text, {Text?.Length} characters";
}

/// <summary>A server and database with entries.</summary>
public sealed record LspHistoryPlace(string Server, string Database);

/// <summary><c>sqlwc/historyDelete</c> (HIS-007). The result says whether it is gone.</summary>
/// <param name="Scope"><c>entry</c> (needs an id), <c>server</c> (needs a server) or <c>all</c>. Anything else deletes nothing.</param>
/// <param name="Id">The entry; its repeats go too.</param>
/// <param name="Server">The server's name, ignoring case.</param>
public sealed record HistoryDeleteParams(string? Scope = null, long? Id = null, string? Server = null);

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

public sealed record LspDiagnostic(LspRange Range, int Severity, string Code, string Source, string Message);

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
