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
                AddPairsInString(tokens[i], edits);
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
            i = SkipType(tokens, i);
        }

        return i + 1 < tokens.Length && tokens[i].Kind == SyntaxKind.EqualsToken && IsValue(tokens[i + 1]) ? i + 1 : null;
    }

    /// <summary>
    /// Past the type of a declared variable: <c>[AS] name[.name] [(size)] [NOT] [NULL]</c>. No more than that, or
    /// <c>SELECT @pwd FROM t WHERE Name = 'x'</c> would be taken for a declaration.
    /// </summary>
    private static int SkipType(ImmutableArray<SyntaxToken> tokens, int i)
    {
        SkipWord("AS");
        if (!IsName(i))
        {
            return i;
        }

        i++;
        if (Is(i, SyntaxKind.DotToken) && IsName(i + 1))
        {
            i += 2;
        }

        if (Is(i, SyntaxKind.OpenParenToken) && Is(i + 2, SyntaxKind.CloseParenToken))
        {
            i += 3;
        }

        SkipWord("NOT");
        SkipWord("NULL");
        return i;

        bool Is(int at, SyntaxKind kind) => at < tokens.Length && tokens[at].Kind == kind;

        bool IsName(int at) => at < tokens.Length && tokens[at].Kind is SyntaxKind.IdentifierToken or SyntaxKind.KeywordToken or SyntaxKind.QuotedIdentifierToken;

        void SkipWord(string word) => i += i < tokens.Length && tokens[i].Text.Equals(word, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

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
    private static void AddPairsInString(SyntaxToken literal, ImmutableArray<Edit>.Builder edits)
    {
        var text = literal.Text;
        var first = text.IndexOf('\'') + 1;
        var end = text.Length > first && text[^1] == '\'' ? text.Length - 1 : text.Length;
        var pair = NameInString().Match(text);
        while (pair.Success)
        {
            var start = pair.Index + pair.Length;

            // An odd number of '' before it: the name is in a string inside this one, whose own quotes are doubled again.
            var isNested = text.AsSpan(first, start - first).Count('\'') / 2 % 2 == 1;
            var stop = EndOfSecret(text, start, end, isNested);
            if (stop > start)
            {
                edits.Add(new Edit(literal.Position + start, stop - start, Mask));
            }

            pair = NameInString().Match(text, stop);
        }
    }

    /// <summary>Where the value ends. One that is quoted but never closed takes the rest: too much is masked rather than too little.</summary>
    private static int EndOfSecret(string text, int start, int end, bool isNested)
    {
        var apostrophe = isNested ? "''''" : "''";
        var unicode = start < end && text[start] is 'N' or 'n' && StartsWith(start + 1, apostrophe) ? 1 : 0;
        if (StartsWith(start + unicode, apostrophe))
        {
            return Closing(start + unicode, apostrophe);
        }

        if (StartsWith(start, "\"") || StartsWith(start, "{"))
        {
            return Closing(start, text[start] == '{' ? "}" : "\"");
        }

        for (var i = start; i < end; i++)
        {
            if (text[i] == ';' || text[i] == '"' && (i + 1 == end || !char.IsLetterOrDigit(text[i + 1])))
            {
                return i;
            }

            if (text[i] == '\'')
            {
                if (isNested && !StartsWith(i, apostrophe))
                {
                    return i; // the inner string ends here
                }

                i += apostrophe.Length - 1;
            }
        }

        return end;

        bool StartsWith(int at, string what) => at + what.Length <= end && string.CompareOrdinal(text, at, what, 0, what.Length) == 0;

        // Doubled, it is part of the value.
        int Closing(int opening, string quote)
        {
            for (var i = opening + quote.Length; i < end; i++)
            {
                if (StartsWith(i, quote))
                {
                    if (!StartsWith(i + quote.Length, quote))
                    {
                        return i + quote.Length;
                    }

                    i += 2 * quote.Length - 1;
                }
            }

            return end;
        }
    }

    [GeneratedRegex("""(?:password|passwd|pwd|secret|passphrase|accountkey|sharedaccesskey)\s*=\s*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NameInString();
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
