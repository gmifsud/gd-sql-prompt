using System.Collections.Immutable;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>
/// ANA-001: quotes and comments without an end, parentheses without a partner, and characters T-SQL does not
/// know. Always on: rule configuration (ANA-007) does not apply to them.
/// </summary>
/// <remarks>
/// The parser's own errors are not shown. It leaves a group early where unfinished text probably goes on
/// (<c>COUNT(</c> before <c>FROM</c>), which is right for completion but also happens in valid statements.
/// </remarks>
public sealed class SyntaxDiagnosticService : IDiagnosticService
{
    public ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var tree = SyntaxTree.ParseShared(document.Text);
        var lexical = tree.Lex.Diagnostics;

        // One missing quote turns strings into code and code into strings, so the parentheses around it prove nothing.
        if (lexical.Any(d => d.Id is SyntaxDiagnosticIds.UnterminatedString or SyntaxDiagnosticIds.UnterminatedQuotedIdentifier or SyntaxDiagnosticIds.UnterminatedComment))
        {
            return ValueTask.FromResult(lexical);
        }

        var unmatched = UnmatchedParentheses(tree);
        return ValueTask.FromResult(unmatched.Count == 0 ? lexical : [.. lexical.Concat(unmatched).OrderBy(d => d.Span.Start)]);
    }

    /// <summary>
    /// The parentheses without a partner between two of <c>;</c>, <c>GO</c> and the ends of the text, none of which can
    /// stand inside a group. In valid SQL there are none, so this is never wrong about whether one is missing or too
    /// many. Which one was meant cannot be known: in <c>(MAX(a)</c>, the <c>)</c> closes the nearest, as an editor's
    /// bracket matching does.
    /// </summary>
    private static List<Diagnostic> UnmatchedParentheses(SyntaxTree tree)
    {
        var separators = tree.Root.ChildNodes().Where(n => n.Kind == SyntaxKind.BatchSeparator).Select(n => n.Span.Start).ToHashSet();
        var unmatched = new List<Diagnostic>();
        var open = new Stack<SyntaxToken>();
        foreach (var token in tree.Lex.Tokens)
        {
            if (token.Kind == SyntaxKind.OpenParenToken)
            {
                open.Push(token);
            }
            else if (token.Kind == SyntaxKind.CloseParenToken)
            {
                if (!open.TryPop(out _))
                {
                    unmatched.Add(new Diagnostic(SyntaxDiagnosticIds.UnexpectedCloseParen, DiagnosticSeverity.Error, token.Span, "This ')' has no matching '('.")
                    {
                        // Whether this one is too many or a '(' is missing cannot be known, so it is only offered.
                        Fix = new DiagnosticFix("Remove this ')'", new TextEdit(token.Span, SeparatorFor(tree.Text, token.Span)), IsCertain: false),
                    });
                }
            }
            else if (open.Count > 0 && (token.Kind is SyntaxKind.SemicolonToken or SyntaxKind.EndOfFileToken || separators.Contains(token.Position)))
            {
                unmatched.AddRange(open.Select(t => new Diagnostic(SyntaxDiagnosticIds.ExpectedCloseParen, DiagnosticSeverity.Error, t.Span, "This '(' has no matching ')'.")));
                open.Clear();
            }
        }

        return unmatched;
    }

    /// <summary>A space when the words around a removed character would otherwise become one.</summary>
    private static string SeparatorFor(string text, TextSpan removed) =>
        removed.Start > 0 && removed.End < text.Length && IsWordCharacter(text[removed.Start - 1]) && IsWordCharacter(text[removed.End]) ? " " : string.Empty;

    private static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$' or '\'' or '"' or '[' or ']';
}
