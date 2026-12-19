using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.History;

/// <summary>
/// Replaces passwords in a script with <c>***</c> before it is stored: literals assigned to a name ending in
/// <c>password</c>, <c>pwd</c>, <c>secret</c> and the like, and such pairs inside strings (connection strings, dynamic
/// SQL). A safety net, not a guarantee: comments, positional arguments and other names are not recognised.
/// </summary>
internal static partial class SecretMask
{
    private const string Mask = "***";

    /// <summary>Tokens between a declared variable and its value: <c>@pwd AS nvarchar(50) =</c>, with room to spare.</summary>
    private const int MaxTypeTokens = 10;

    private static readonly string[] SecretNames = ["PASSWORD", "PASSWD", "PWD", "SECRET", "PASSPHRASE"];

    public static MaskedText Apply(string text)
    {
        var tokens = Lexer.Lex(text).Tokens;
        var edits = ImmutableArray.CreateBuilder<Edit>();
        for (var i = 0; i < tokens.Length; i++)
        {
            if (IsSecretName(tokens[i]) && ValueAfter(tokens, i) is { } value)
            {
                // 'a' + 'b': every part of the value
                edits.Add(Whole(tokens[value]));
                for (i = value; i + 2 < tokens.Length && tokens[i + 1].Kind == SyntaxKind.PlusToken && IsValue(tokens[i + 2]); i += 2)
                {
                    edits.Add(Whole(tokens[i + 2]));
                }
            }
            else if (tokens[i].Kind == SyntaxKind.StringLiteralToken)
            {
                foreach (Match match in PairInString().Matches(tokens[i].Text))
                {
                    var secret = match.Groups["value"];
                    edits.Add(new Edit(tokens[i].Position + secret.Index, secret.Length, Mask));
                }
            }
        }

        if (edits.Count == 0)
        {
            return new MaskedText(text, []);
        }

        var builder = new StringBuilder(text.Length);
        var copied = 0;
        foreach (var edit in edits)
        {
            builder.Append(text, copied, edit.Start - copied).Append(edit.Replacement);
            copied = edit.Start + edit.Length;
        }

        return new MaskedText(builder.Append(text, copied, text.Length - copied).ToString(), edits.ToImmutable());
    }

    private static bool IsSecretName(SyntaxToken token) =>
        token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.KeywordToken or SyntaxKind.VariableToken or SyntaxKind.QuotedIdentifierToken
        && SecretNames.Any(name => token.Text.AsSpan().Trim("[]\"").EndsWith(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The index of the literal assigned to the name at <paramref name="name"/>, if one is.</summary>
    private static int? ValueAfter(ImmutableArray<SyntaxToken> tokens, int name)
    {
        var i = name + 1;
        if (tokens[name].Kind == SyntaxKind.VariableToken)
        {
            while (i < tokens.Length && i <= name + MaxTypeTokens && IsPartOfType(tokens[i]))
            {
                i++;
            }
        }

        return i + 1 < tokens.Length && tokens[i].Kind == SyntaxKind.EqualsToken && IsValue(tokens[i + 1]) ? i + 1 : null;
    }

    private static bool IsPartOfType(SyntaxToken token) => token.Kind is
        SyntaxKind.IdentifierToken or SyntaxKind.KeywordToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.NumericLiteralToken
        or SyntaxKind.OpenParenToken or SyntaxKind.CloseParenToken or SyntaxKind.DotToken;

    /// <summary>A string, also in double quotes (<c>QUOTED_IDENTIFIER OFF</c>), or a password hash.</summary>
    private static bool IsValue(SyntaxToken token) =>
        token.Kind is SyntaxKind.StringLiteralToken or SyntaxKind.BinaryLiteralToken
        || token.Kind == SyntaxKind.QuotedIdentifierToken && token.Text[0] == '"';

    private static Edit Whole(SyntaxToken value) => new(value.Position, value.Text.Length, value.Kind switch
    {
        SyntaxKind.BinaryLiteralToken => "0x00",
        SyntaxKind.QuotedIdentifierToken => "\"***\"",
        _ => value.Text[0] is 'N' or 'n' ? value.Text[0] + "'***'" : "'***'",
    });

    /// <summary><c>Password=…;</c> in a connection string, or <c>PASSWORD = ''…''</c> in dynamic SQL (quotes doubled).</summary>
    [GeneratedRegex("""(?:password|passwd|pwd|secret|passphrase|accountkey|sharedaccesskey)\s*=\s*(?<value>N?''(?:[^']|'''')*''(?!')|"[^"]*"|\{[^}]*\}|[^;'"\s][^;'"]*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PairInString();
}

/// <summary>One replacement, in offsets of the original text.</summary>
internal readonly record struct Edit(int Start, int Length, string Replacement);

/// <param name="Text">The text with its secrets replaced; the original instance when it has none.</param>
/// <param name="Edits">The replacements, in order.</param>
internal sealed record MaskedText(string Text, ImmutableArray<Edit> Edits)
{
    public bool IsMasked => Edits.Length > 0;

    /// <summary>Where an offset of the original text is in <see cref="Text"/>; inside a secret, somewhere in its mask.</summary>
    public int Map(int offset)
    {
        var shift = 0;
        foreach (var edit in Edits)
        {
            if (offset < edit.Start + edit.Length)
            {
                return offset <= edit.Start ? offset + shift : edit.Start + shift + Math.Min(offset - edit.Start, edit.Replacement.Length);
            }

            shift += edit.Replacement.Length - edit.Length;
        }

        return offset + shift;
    }
}
