using System.Collections.Immutable;
using System.Text;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// CMP-010 / REF-005: replaces <c>*</c> and <c>alias.*</c> in a select list with the columns they stand for.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Exact or nothing: columns come from the binder in exact mode (catalogue tables and views with loaded columns,
/// derived tables, CTEs, temp tables and table variables declared in the script) and a verified catalogue. A wildcard
/// over any source whose columns are not known exactly is left alone, with the reason.</item>
/// <item><c>*</c> over one source gives bare names; over several, each column is qualified by its source's alias (or
/// table name). <c>alias.*</c> keeps the qualifier as written. Names are bracketed when needed.</item>
/// <item>One column per line, aligned under the wildcard, with the document's line ending.</item>
/// <item><c>EXISTS (SELECT * …)</c> is left alone: its select list is never read.</item>
/// </list>
/// </remarks>
public sealed class WildcardExpansionService(ICatalogueSource catalogues) : IWildcardExpansionService
{
    internal const string UnboundSource = "a table source's columns cannot be determined (a function without an alias, PIVOT, or an unknown object)";
    internal const string UnknownColumns = "a source's columns are not known exactly (not in the loaded catalogue, defined or altered in this script, or a temp table from elsewhere)";
    internal const string NoSource = "the query has no FROM";
    internal const string Unverified = "the catalogue is still being verified against the server; try again in a moment";

    public ValueTask<WildcardExpansion> ExpandAsync(DocumentSnapshot document, TextSpan range, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var tree = SyntaxTree.ParseShared(document.Text);
        var catalogue = catalogues.GetCatalogue(document.Uri);
        var binder = new ScopeBinder(tree, catalogue is { IsVerified: true } ? catalogue : null, exact: true);
        var newLine = document.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var edits = ImmutableArray.CreateBuilder<TextEdit>();
        var found = 0;
        var columns = 0;
        string? problem = null;
        foreach (var wildcard in Wildcards(tree, range))
        {
            cancellationToken.ThrowIfCancellationRequested();
            found++;
            var (names, why) = Expand(tree, binder, wildcard, document.Text);
            if (names is null)
            {
                problem ??= why == UnknownColumns && catalogue is { IsVerified: false } ? Unverified : why;
                continue;
            }

            columns += names.Count;
            edits.Add(new TextEdit(wildcard.Span, string.Join("," + newLine + Indent(document.Text, wildcard.Span.Start), names)));
        }

        return ValueTask.FromResult(new WildcardExpansion(edits.ToImmutable(), found, columns, problem));
    }

    private static (List<string>? Names, string? Problem) Expand(SyntaxTree tree, ScopeBinder binder, Wildcard wildcard, string text)
    {
        var sources = CompletionContextResolver.ScopeSources(wildcard.Query);
        if (wildcard.Qualifier is { } qualifier)
        {
            var source = sources.FirstOrDefault(s => string.Equals(s.ExposedName, ScopeBinder.Display(qualifier.Text), StringComparison.OrdinalIgnoreCase));
            if (source is null)
            {
                return (null, UnboundSource);
            }

            var prefix = text[wildcard.Span.Start..wildcard.Star.Span.Start]; // as written: "o." or "dbo.Orders."
            return binder.ColumnsOf(source) is { Count: > 0 } own
                ? ([.. own.Select(c => prefix + SchemaCompletionService.Quote(c.Name))], null)
                : (null, UnknownColumns);
        }

        var written = CompletionContextResolver.FromSourceNodes(wildcard.Query).Count();
        if (written == 0)
        {
            return (null, NoSource);
        }

        if (written != sources.Length)
        {
            return (null, UnboundSource);
        }

        var names = new List<string>();
        foreach (var source in sources)
        {
            if (binder.ColumnsOf(source) is not { Count: > 0 } sourceColumns)
            {
                return (null, UnknownColumns);
            }

            var prefix = sources.Length > 1 ? SchemaCompletionService.Quote(source.WrittenName(tree)) + "." : string.Empty;
            names.AddRange(sourceColumns.Select(c => prefix + SchemaCompletionService.Quote(c.Name)));
        }

        return (names, null);
    }

    /// <summary>Wildcard select items overlapping <paramref name="range"/>, or touching it when it is empty.</summary>
    private static IEnumerable<Wildcard> Wildcards(SyntaxTree tree, TextSpan range)
    {
        var tokens = tree.Lex.Tokens;
        foreach (var query in tree.Root.DescendantNodes().Where(n => n.Kind == SyntaxKind.QuerySpecification))
        {
            var list = query.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.SelectClause)?.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.Expression);
            if (list is null || list.Span.Start > range.End || list.Span.End < range.Start || IsExistsSubquery(tokens, query))
            {
                continue;
            }

            foreach (var item in ScopeBinder.SplitAtCommas(list.Children, 0, list.Children.Length))
            {
                if (item.Count == 0 || item[^1] is not SyntaxToken { Kind: SyntaxKind.AsteriskToken } star)
                {
                    continue;
                }

                SyntaxToken? qualifier = null;
                if (item.Count > 1)
                {
                    // name ( . name )* . *
                    var valid = item.Count % 2 == 1
                        && item.Take(item.Count - 1).Select((e, i) => i % 2 == 0 ? e is SyntaxToken { Kind: SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken } : e is SyntaxToken { Kind: SyntaxKind.DotToken }).All(ok => ok);
                    if (!valid)
                    {
                        continue;
                    }

                    qualifier = (SyntaxToken)item[^3];
                }

                var span = TextSpan.FromBounds(item[0].Span.Start, star.Span.End);
                var selected = range.Length == 0
                    ? span.Start <= range.Start && range.Start <= span.End
                    : span.Start < range.End && range.Start < span.End;
                if (selected)
                {
                    yield return new Wildcard(query, span, star, qualifier);
                }
            }
        }
    }

    /// <summary><c>EXISTS (SELECT …</c>: the tokens before the query are <c>(</c> and <c>EXISTS</c>.</summary>
    private static bool IsExistsSubquery(ImmutableArray<SyntaxToken> tokens, SyntaxNode query)
    {
        var index = TokenSearch.CountBefore(tokens, query.Span.Start);
        return index >= 2
            && tokens[index - 1].Kind == SyntaxKind.OpenParenToken
            && tokens[index - 2].Text.Equals("EXISTS", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The line's text before <paramref name="position"/> with everything but tabs turned into spaces.</summary>
    private static string Indent(string text, int position)
    {
        var lineStart = text.LastIndexOfAny(['\n', '\r'], Math.Max(0, position - 1)) + 1;
        if (position == 0)
        {
            lineStart = 0;
        }

        var indent = new StringBuilder(position - lineStart);
        for (var i = lineStart; i < position; i++)
        {
            indent.Append(text[i] == '\t' ? '\t' : ' ');
        }

        return indent.ToString();
    }

    private sealed record Wildcard(SyntaxNode Query, TextSpan Span, SyntaxToken Star, SyntaxToken? Qualifier);
}
