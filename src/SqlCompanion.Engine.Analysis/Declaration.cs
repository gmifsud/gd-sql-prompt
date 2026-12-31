using System.Collections.Immutable;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>A variable or parameter where it is declared.</summary>
/// <param name="Name">The token, with its <c>@</c>.</param>
/// <param name="Type">The first word of its type, as written: no length. Null for a table.</param>
/// <param name="IsParameter">A parameter of a procedure or function.</param>
/// <param name="IsOutput">An <c>OUTPUT</c> parameter.</param>
internal sealed record Declaration(SyntaxToken Name, string? Type, bool IsParameter, bool IsOutput)
{
    /// <summary>Everything a batch declares: its variables, and the parameters of the module it creates.</summary>
    public static List<Declaration> In(SyntaxNode batch)
    {
        var declarations = new List<Declaration>();
        foreach (var node in batch.DescendantNodes())
        {
            if (node.Kind == SyntaxKind.DeclareStatement && node.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.Expression) is { } list)
            {
                AddVariables(list, declarations);
            }
            else if (node.Kind == SyntaxKind.CreateModuleStatement)
            {
                AddParameters(node, declarations);
            }
        }

        return declarations;
    }

    /// <summary>Whether an item of a comma-separated list starts here.</summary>
    public static bool StartsItem(ImmutableArray<SyntaxElement> children, int index) =>
        index == 0 || children[index - 1] is SyntaxToken { Kind: SyntaxKind.CommaToken };

    /// <summary><c>DECLARE @a int = 1, @t TABLE (…)</c>. A name without a type is still being written.</summary>
    private static void AddVariables(SyntaxNode list, List<Declaration> declarations)
    {
        var children = list.Children;
        for (var i = 0; i + 1 < children.Length; i++)
        {
            if (StartsItem(children, i) && children[i] is SyntaxToken { Kind: SyntaxKind.VariableToken } name && children[i + 1] is not SyntaxToken { Kind: SyntaxKind.CommaToken } && !IsPlaceholder(children, i))
            {
                declarations.Add(new Declaration(name, TypeAt(children, i + 1), IsParameter: false, IsOutput: false));
            }
        }
    }

    /// <summary>
    /// The parameters in a header, with or without parentheses. None while there is no body, or when it is elsewhere
    /// (<c>AS EXTERNAL NAME</c>). A function always has the parentheses, so the <c>@t</c> of <c>RETURNS @t TABLE (…)</c>,
    /// which <c>RETURN</c> reads, is not among them.
    /// </summary>
    private static void AddParameters(SyntaxNode module, List<Declaration> declarations)
    {
        if (module.ChildNodes().ElementAtOrDefault(1) is not { } body || IsWord(body.FirstToken, "EXTERNAL"))
        {
            return;
        }

        var header = module.ChildNodes().First();
        var elements = header.Children.FirstOrDefault(c => c is SyntaxNode or SyntaxToken { Kind: SyntaxKind.VariableToken }) is SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } list
            ? list.Children
            : header.Children;
        for (var i = 0; i < elements.Length; i++)
        {
            if (elements[i] is not SyntaxToken { Kind: SyntaxKind.VariableToken } name
                || (i > 0 && elements[i - 1] is SyntaxToken { Kind: SyntaxKind.EqualsToken }) // @server sysname = @@SERVERNAME
                || IsPlaceholder(elements, i))
            {
                continue;
            }

            var isOutput = false;
            for (var j = i + 1; j < elements.Length && elements[j] is not SyntaxToken { Kind: SyntaxKind.CommaToken }; j++)
            {
                isOutput |= IsWord(elements[j] as SyntaxToken, "OUTPUT") || IsWord(elements[j] as SyntaxToken, "OUT");
            }

            declarations.Add(new Declaration(name, TypeAt(elements, i + 1), IsParameter: true, isOutput));
        }
    }

    private static string? TypeAt(ImmutableArray<SyntaxElement> children, int index)
    {
        index += index < children.Length && IsWord(children[index] as SyntaxToken, "AS") ? 1 : 0;
        return index < children.Length && children[index] is SyntaxToken { Kind: SyntaxKind.IdentifierToken or SyntaxKind.KeywordToken } type
            && !IsWord(type, "TABLE")
                ? type.Text
                : null;
    }

    /// <summary><c>&lt;@param1, sysname, @p1&gt;</c> in a template of SSMS that nobody has filled in yet.</summary>
    private static bool IsPlaceholder(ImmutableArray<SyntaxElement> children, int index) =>
        (index > 0 && children[index - 1] is SyntaxToken { Kind: SyntaxKind.LessThanToken })
        || (index + 1 < children.Length && children[index + 1] is SyntaxToken { Kind: SyntaxKind.GreaterThanToken });

    private static bool IsWord(SyntaxToken? token, string word) =>
        token?.Kind is SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);
}
