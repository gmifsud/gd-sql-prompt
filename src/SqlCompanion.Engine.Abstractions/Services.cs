using System.Collections.Immutable;

namespace SqlCompanion.Engine;

public enum DiagnosticSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4,
}

/// <summary>A finding with a stable rule identifier (e.g. <c>SQLC0001</c>) and a precise source range.</summary>
public sealed record Diagnostic(string Id, DiagnosticSeverity Severity, TextSpan Span, string Message)
{
    /// <summary>What would resolve the finding (ANA-009); null when only the author can know.</summary>
    public DiagnosticFix? Fix { get; init; }
}

/// <param name="Title">What the fix does, e.g. <c>Use IS NULL</c>.</param>
/// <param name="Edit">The change.</param>
/// <param name="IsCertain">
/// True when there is one thing the text can have meant, so that many can be fixed at once; false for a guess, which somebody
/// has to look at.
/// </param>
public sealed record DiagnosticFix(string Title, TextEdit Edit, bool IsCertain);

public enum CompletionItemKind
{
    Keyword,
    Variable,
    Schema,
    Table,
    View,
    Column,
    Function,
    Procedure,
    Snippet,

    /// <summary>A join condition or a joined table with its condition (CMP-008).</summary>
    Join,

    /// <summary>A database on the server, for three-part names.</summary>
    Database,
}

/// <param name="Label">What is shown and filtered on.</param>
/// <param name="Kind">The item's kind (icon and ranking).</param>
/// <param name="Detail">One line beside the label.</param>
/// <param name="InsertText">Text to insert instead of the label; for <see cref="CompletionItemKind.Snippet"/>, a template in
/// the LSP snippet syntax.</param>
/// <param name="Documentation">Longer help, e.g. a snippet's preview.</param>
public sealed record CompletionItem(string Label, CompletionItemKind Kind, string? Detail = null, string? InsertText = null, string? Documentation = null)
{
    /// <summary>
    /// <see cref="InsertText"/> is in the LSP snippet syntax although the item is not a <see cref="CompletionItemKind.Snippet"/>
    /// (a procedure's execution template, CMP-006).
    /// </summary>
    public bool InsertTextIsSnippet { get; init; }

    /// <summary>
    /// How relevant the item is where it is offered — lower comes first (CMP-011). Null: the default for its kind.
    /// Ranking orders by this, then by local usage, then by label.
    /// </summary>
    public int? Relevance { get; init; }
}

/// <param name="Items">Candidate completions.</param>
/// <param name="IsIncomplete">True when the host should re-query as the user keeps typing.</param>
/// <param name="IsStale">True when the results rely on cached metadata that may be out of date (CMP-014).</param>
public sealed record CompletionResult(ImmutableArray<CompletionItem> Items, bool IsIncomplete = false, bool IsStale = false)
{
    public static CompletionResult Empty { get; } = new([]);
}

/// <summary>
/// Engine service contracts. Every operation takes an immutable snapshot and a cancellation token
/// so hosts can abandon work superseded by newer edits.
/// </summary>
public interface IDiagnosticService
{
    ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken);
}

/// <summary>Editor-supplied whitespace settings that override the style profile for one request (FMT-003).</summary>
public sealed record FormattingOptions(int TabSize, bool InsertSpaces);

public interface IFormattingService
{
    /// <summary>Returns edits that format the document, or the given range when supplied (FMT-001).</summary>
    ValueTask<ImmutableArray<TextEdit>> FormatAsync(DocumentSnapshot document, TextSpan? range, FormattingOptions? options, CancellationToken cancellationToken);
}

/// <summary>
/// The wildcards found in a range and the edits that expand those whose columns are known exactly (CMP-010).
/// <paramref name="Problem"/> says, without object names, why the first wildcard left alone could not be expanded.
/// </summary>
public sealed record WildcardExpansion(ImmutableArray<TextEdit> Edits, int Wildcards, int Columns, string? Problem);

public interface IWildcardExpansionService
{
    /// <summary>
    /// Expands <c>*</c> and <c>alias.*</c> select items: the one touching the caret when <paramref name="range"/> is
    /// empty, otherwise every one overlapping it.
    /// </summary>
    ValueTask<WildcardExpansion> ExpandAsync(DocumentSnapshot document, TextSpan range, CancellationToken cancellationToken);
}

/// <summary>A column the picker offers (CMP-009).</summary>
/// <param name="Source">The name its source is referred to by (alias, table name, CTE) — shown, not inserted.</param>
/// <param name="Name">The column's name as declared.</param>
/// <param name="DataType">Display type (<c>nvarchar(50)</c>); null when unknown.</param>
/// <param name="IsNullable">Null when unknown.</param>
/// <param name="InsertText">What choosing it inserts: the column, qualified when the position has several sources.</param>
public sealed record PickableColumn(string Source, string Name, string? DataType, bool? IsNullable, string InsertText);

/// <summary>
/// The columns available at a position, in a fixed order — sources as written (outer query blocks last), each source's
/// columns in their own order — and the text a pick replaces (the word, and qualifier, being typed).
/// <paramref name="Problem"/> says, without object names, why there are none.
/// </summary>
public sealed record ColumnPick(ImmutableArray<PickableColumn> Columns, TextSpan Replace, string? Problem);

public interface IColumnPickerService
{
    ValueTask<ColumnPick> GetColumnsAsync(DocumentSnapshot document, int position, CancellationToken cancellationToken);
}

/// <summary>One parameter of a signature: where its text is in the signature's label.</summary>
public sealed record SignatureParameter(int Start, int Length, string? Documentation);

/// <summary>One overload: <c>DATEADD(datepart, number, date) → type of date</c>.</summary>
public sealed record SignatureInfo(string Label, string? Documentation, ImmutableArray<SignatureParameter> Parameters);

/// <summary>The call around the caret (CMP-005): its overloads, the one that fits, and the argument being typed.</summary>
public sealed record SignatureHelp(ImmutableArray<SignatureInfo> Signatures, int ActiveSignature, int ActiveParameter);

public interface ISignatureHelpService
{
    /// <summary>Null when the caret is not inside a known function call or procedure execution.</summary>
    ValueTask<SignatureHelp?> GetSignatureHelpAsync(DocumentSnapshot document, int position, CancellationToken cancellationToken);
}

public interface ICompletionService
{
    ValueTask<CompletionResult> GetCompletionsAsync(DocumentSnapshot document, int position, CancellationToken cancellationToken);
}
