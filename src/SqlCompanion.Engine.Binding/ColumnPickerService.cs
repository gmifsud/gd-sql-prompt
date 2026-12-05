using System.Collections.Immutable;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// CMP-009: the columns a multi-column pick can insert at the caret — the same sources and columns as completion
/// (CMP-003), in a deterministic order. Hosts join the picked columns' insert texts with <c>", "</c> in this order,
/// whatever order they were ticked in.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Columns are qualified with their source's name when the position sees more than one source; after
/// <c>alias.</c>, only that source's columns, always qualified, replacing the qualifier.</item>
/// <item>An <c>INSERT</c> column list offers the target's columns, never qualified.</item>
/// <item>Not where a table or a value list is expected.</item>
/// </list>
/// </remarks>
public sealed class ColumnPickerService(ICatalogueSource catalogues) : IColumnPickerService
{
    public const string NotHere = "columns do not go here";
    public const string NoSources = "no table is in scope here";
    public const string UnknownColumns = "the columns of the tables in scope are not known (not connected, or still loading)";

    public ValueTask<ColumnPick> GetColumnsAsync(DocumentSnapshot document, int position, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var tree = SyntaxTree.ParseShared(document.Text);
        var replace = WordAt(tree, position);
        var context = CompletionContextResolver.Resolve(tree, position);
        if (context.Clause is CompletionClause.None or CompletionClause.Values or CompletionClause.TableReference)
        {
            return Result([], replace, NotHere);
        }

        var catalogue = catalogues.GetCatalogue(document.Uri);
        var binder = new ScopeBinder(tree, catalogue, otherDatabase: database => catalogues.GetCatalogue(document.Uri, database));
        var insert = context.Clause == CompletionClause.InsertColumns;
        var sources = insert ? [.. context.Sources] : binder.VisibleSources(context).Where(s => !(position >= s.Span.Start && position <= s.Span.End)).ToList();

        // alias.▌: that source only, replacing the qualifier too.
        var qualifier = SchemaCompletionService.QualifierBefore(tree, position);
        var qualify = !insert && sources.Count > 1;
        if (!insert && qualifier is [var name])
        {
            var named = sources.FirstOrDefault(s => string.Equals(s.ExposedName, name, StringComparison.OrdinalIgnoreCase));
            if (named is not null)
            {
                (sources, qualify, replace) = ([named], true, QualifiedAt(tree, replace));
            }
        }

        if (sources.Count == 0)
        {
            return Result([], replace, NoSources);
        }

        var columns = new List<PickableColumn>();
        foreach (var source in sources)
        {
            var written = source.WrittenName(tree);
            var prefix = qualify ? SchemaCompletionService.Quote(written) + "." : string.Empty;
            columns.AddRange((binder.ColumnsOf(source) ?? []).Select(c =>
                new PickableColumn(written, c.Name, c.DataType, c.IsNullable, prefix + SchemaCompletionService.Quote(c.Name))));
        }

        return Result([.. columns], replace, columns.Count == 0 ? UnknownColumns : null);
    }

    private static ValueTask<ColumnPick> Result(ImmutableArray<PickableColumn> columns, TextSpan replace, string? problem) =>
        ValueTask.FromResult(new ColumnPick(columns, replace, problem));

    /// <summary>The name being typed at the caret (empty at a word boundary).</summary>
    private static TextSpan WordAt(SyntaxTree tree, int position)
    {
        var tokens = tree.Lex.Tokens;
        var index = TokenSearch.CountBefore(tokens, position) - 1;
        return index >= 0 && tokens[index].Span.End == position
            && tokens[index].Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.KeywordToken
            ? TextSpan.FromBounds(tokens[index].Position, position)
            : new TextSpan(position, 0);
    }

    /// <summary><paramref name="word"/> widened to include <c>alias.</c> before it.</summary>
    private static TextSpan QualifiedAt(SyntaxTree tree, TextSpan word)
    {
        var tokens = tree.Lex.Tokens;
        var dot = TokenSearch.CountBefore(tokens, word.Start) - 1;
        return dot >= 1 && tokens[dot].Kind == SyntaxKind.DotToken && tokens[dot].Span.End == word.Start
            ? TextSpan.FromBounds(tokens[dot - 1].Position, word.End)
            : word;
    }
}
