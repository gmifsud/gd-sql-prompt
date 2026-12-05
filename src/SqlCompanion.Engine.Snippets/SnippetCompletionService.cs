using System.Collections.Immutable;

namespace SqlCompanion.Engine.Snippets;

/// <summary>
/// Adds snippets to another completion service's items (SNP-003): those whose shortcut starts with the word being typed
/// (all of them on an explicit request with no word yet). Not inside strings and comments (the inner service returns
/// nothing there) and not after a dot (<c>x.ss▌</c> is a column, never a template). Each item carries its template as
/// <see cref="CompletionItem.InsertText"/> and a plain preview as <see cref="CompletionItem.Documentation"/>.
/// </summary>
public sealed class SnippetCompletionService(ICompletionService inner, SnippetLibrary library) : ICompletionService
{
    public async ValueTask<CompletionResult> GetCompletionsAsync(DocumentSnapshot document, int position, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var result = await inner.GetCompletionsAsync(document, position, cancellationToken).ConfigureAwait(false);
        if (result.Items.IsEmpty)
        {
            return result; // inside a literal or comment
        }

        var start = WordStart(document.Text, position);
        if (start > 0 && document.Text[start - 1] == '.')
        {
            return result;
        }

        var prefix = document.Text[start..position];
        ImmutableArray<CompletionItem> snippets = [.. library.Matching(prefix).Select(ToItem)];
        return snippets.IsEmpty ? result : result with { Items = [.. result.Items, .. snippets] };
    }

    internal static CompletionItem ToItem(Snippet snippet)
    {
        var preview = SnippetSyntax.ExpandPlain(SnippetSyntax.Parse(snippet.Body), out _);
        var documentation = snippet.Description.Length == 0 ? preview : $"{snippet.Description}\n\n{preview}";
        return new CompletionItem(snippet.Shortcut, CompletionItemKind.Snippet, snippet.Title, snippet.Body, documentation);
    }

    private static int WordStart(string text, int position)
    {
        var start = Math.Clamp(position, 0, text.Length);
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
        {
            start--;
        }

        return start;
    }
}
