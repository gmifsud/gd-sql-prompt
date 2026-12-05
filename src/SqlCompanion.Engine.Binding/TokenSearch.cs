using System.Collections.Immutable;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// Caret lookups that run on every keystroke without walking or copying the whole tree: a binary search over the
/// lexer's tokens and a single root-to-leaf descent.
/// </summary>
internal static class TokenSearch
{
    /// <summary>How many tokens end at or before <paramref name="position"/>, end of file excluded.</summary>
    public static int CountBefore(ImmutableArray<SyntaxToken> tokens, int position)
    {
        int low = 0, high = tokens.Length; // first index whose token ends after the position
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (tokens[middle].Span.End <= position)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        while (low > 0 && tokens[low - 1].Kind == SyntaxKind.EndOfFileToken)
        {
            low--;
        }

        return low;
    }

    /// <summary>The deepest node of <paramref name="kind"/> whose span contains <paramref name="span"/>.</summary>
    public static SyntaxNode? Innermost(SyntaxNode root, TextSpan span, SyntaxKind kind)
    {
        SyntaxNode? found = null;
        for (var node = root; node is not null;)
        {
            if (node.Kind == kind)
            {
                found = node;
            }

            SyntaxNode? next = null;
            foreach (var child in node.Children)
            {
                if (child is SyntaxNode candidate && candidate.Span.Start <= span.Start && span.End <= candidate.Span.End)
                {
                    next = candidate;
                    break;
                }
            }

            node = next;
        }

        return found;
    }
}
