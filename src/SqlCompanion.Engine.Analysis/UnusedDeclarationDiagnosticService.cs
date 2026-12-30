using System.Collections.Immutable;
using System.Text.RegularExpressions;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>Stable identifiers of rules about unused declarations (ANA-004).</summary>
public static class UnusedDeclarationDiagnosticIds
{
    /// <summary>A variable that nothing in its batch refers to.</summary>
    public const string UnusedVariable = "SQLC0501";

    /// <summary>A parameter that the body of its procedure or function does not refer to.</summary>
    public const string UnusedParameter = "SQLC0502";

    /// <summary>A variable or parameter that is only ever assigned.</summary>
    public const string ValueNeverRead = "SQLC0503";
}

/// <summary>
/// ANA-004: variables and parameters that nothing reads. Syntax only. A variable lives from its declaration to the end of
/// its batch, whatever block it is declared in, and a module is alone in its batch, so one pass over the batch sees every
/// use there can be. A reference counts as a read unless it is certainly not one; see <c>docs/unused-declarations.md</c>.
/// </summary>
public sealed partial class UnusedDeclarationDiagnosticService : IDiagnosticService
{
    public ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var tree = SyntaxTree.ParseShared(document.Text);

        // One missing quote turns code into strings, and with it the uses into text.
        if (tree.Lex.Diagnostics.Any(d => d.Id is SyntaxDiagnosticIds.UnterminatedString or SyntaxDiagnosticIds.UnterminatedQuotedIdentifier or SyntaxDiagnosticIds.UnterminatedComment))
        {
            return ValueTask.FromResult(ImmutableArray<Diagnostic>.Empty);
        }

        var found = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (var batch in tree.Root.ChildNodes().Where(n => n.Kind == SyntaxKind.Batch))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Check(batch, tree.Lex.Tokens, found);
        }

        return ValueTask.FromResult(found.ToImmutable());
    }

    private static void Check(SyntaxNode batch, ImmutableArray<SyntaxToken> tokens, ImmutableArray<Diagnostic>.Builder found)
    {
        var declarations = new List<Declaration>();
        var notReads = new HashSet<SyntaxToken>(ReferenceEqualityComparer.Instance); // declarations, assignments, names of arguments
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in batch.DescendantNodes())
        {
            switch (node.Kind)
            {
                case SyntaxKind.DeclareStatement when Child(node, SyntaxKind.Expression) is { } list:
                    AddVariables(list, declarations);
                    break;
                case SyntaxKind.CreateModuleStatement:
                    AddParameters(node, declarations);
                    break;
                case SyntaxKind.SetStatement when Child(node, SyntaxKind.Expression) is { } assignment:
                    AddAssignment(assignment.Children, 0);
                    break;
                case SyntaxKind.SetClause or SyntaxKind.SelectClause when Child(node, SyntaxKind.Expression) is { } list:
                    for (var i = 0; i < list.Children.Length; i++)
                    {
                        if (StartsItem(list.Children, i))
                        {
                            AddAssignment(list.Children, i);
                        }
                    }

                    break;
                case SyntaxKind.SimpleStatement when IsWord(node.FirstToken, "EXEC") || IsWord(node.FirstToken, "EXECUTE"):
                    AddCall(node);
                    break;
                case SyntaxKind.OpaqueStatement when node.FirstToken.Kind == SyntaxKind.ColonToken && IsWord(node.Children.OfType<SyntaxNode>().FirstOrDefault()?.FirstToken, "r"):
                    return; // SQLCMD's :r reads another file into this batch, and the uses may be there
            }
        }

        if (declarations.Count == 0)
        {
            return;
        }

        notReads.UnionWith(declarations.Select(d => d.Name));
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var span = batch.Span;
        foreach (var token in tokens)
        {
            if (token.Position < span.Start || token.Position >= span.End)
            {
                continue;
            }

            if (token.Kind == SyntaxKind.VariableToken && !notReads.Contains(token))
            {
                read.Add(token.Text);
            }
            else if (token.Kind == SyntaxKind.StringLiteralToken && token.Text.Contains("sql:variable", StringComparison.Ordinal))
            {
                read.UnionWith(XQueryVariable().Matches(token.Text).Select(m => m.Groups[1].Value));
            }
        }

        foreach (var (name, isParameter, isOutput) in declarations.Where(d => !read.Contains(d.Name.Text)))
        {
            var isWritten = written.Contains(name.Text);
            if (isWritten && isOutput)
            {
                continue; // the caller reads it
            }

            var kind = isParameter ? "Parameter" : "Variable";
            found.Add(new Diagnostic(
                isWritten ? UnusedDeclarationDiagnosticIds.ValueNeverRead : isParameter ? UnusedDeclarationDiagnosticIds.UnusedParameter : UnusedDeclarationDiagnosticIds.UnusedVariable,
                DiagnosticSeverity.Information,
                name.Span,
                isWritten ? $"{kind} '{name.Text}' is given a value that nothing reads." : $"{kind} '{name.Text}' is never used."));
        }

        void AddAssignment(ImmutableArray<SyntaxElement> children, int index)
        {
            if (children[index] is SyntaxToken { Kind: SyntaxKind.VariableToken } variable && index + 1 < children.Length && children[index + 1] is SyntaxToken next && IsAssignment(next.Kind))
            {
                notReads.Add(variable);
                written.Add(variable.Text);
            }
        }

        // EXEC @result = dbo.p @parameter = @argument: only the last of the three is read here.
        void AddCall(SyntaxNode statement)
        {
            if (Child(statement, SyntaxKind.Expression) is not { } call)
            {
                return;
            }

            AddAssignment(call.Children, 0);
            for (var i = 1; i + 1 < call.Children.Length; i++)
            {
                if (call.Children[i] is SyntaxToken { Kind: SyntaxKind.VariableToken } parameter && call.Children[i + 1] is SyntaxToken { Kind: SyntaxKind.EqualsToken })
                {
                    notReads.Add(parameter);
                }
            }
        }
    }

    /// <summary><c>DECLARE @a int = 1, @t TABLE (…)</c>. A name without a type is still being written.</summary>
    private static void AddVariables(SyntaxNode list, List<Declaration> declarations)
    {
        var children = list.Children;
        for (var i = 0; i + 1 < children.Length; i++)
        {
            if (StartsItem(children, i) && children[i] is SyntaxToken { Kind: SyntaxKind.VariableToken } name && children[i + 1] is not SyntaxToken { Kind: SyntaxKind.CommaToken } && !IsPlaceholder(children, i))
            {
                declarations.Add(new Declaration(name, IsParameter: false, IsOutput: false));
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

            declarations.Add(new Declaration(name, IsParameter: true, isOutput));
        }
    }

    private static bool StartsItem(ImmutableArray<SyntaxElement> children, int index) =>
        index == 0 || children[index - 1] is SyntaxToken { Kind: SyntaxKind.CommaToken };

    /// <summary><c>&lt;@param1, sysname, @p1&gt;</c> in a template of SSMS that nobody has filled in yet.</summary>
    private static bool IsPlaceholder(ImmutableArray<SyntaxElement> children, int index) =>
        (index > 0 && children[index - 1] is SyntaxToken { Kind: SyntaxKind.LessThanToken })
        || (index + 1 < children.Length && children[index + 1] is SyntaxToken { Kind: SyntaxKind.GreaterThanToken });

    private static bool IsAssignment(SyntaxKind kind) =>
        kind is SyntaxKind.EqualsToken or SyntaxKind.PlusEqualsToken or SyntaxKind.MinusEqualsToken or SyntaxKind.AsteriskEqualsToken
            or SyntaxKind.SlashEqualsToken or SyntaxKind.PercentEqualsToken or SyntaxKind.AmpersandEqualsToken or SyntaxKind.BarEqualsToken
            or SyntaxKind.BarBarEqualsToken or SyntaxKind.CaretEqualsToken;

    private static SyntaxNode? Child(SyntaxNode node, SyntaxKind kind) => node.ChildNodes().FirstOrDefault(n => n.Kind == kind);

    private static bool IsWord(SyntaxToken? token, string word) =>
        token?.Kind is SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>XML methods take a literal, in which <c>sql:variable("@x")</c> is a use of <c>@x</c>.</summary>
    [GeneratedRegex("""sql:variable\s*\(\s*["']+\s*(@[\w@#$]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex XQueryVariable();

    private sealed record Declaration(SyntaxToken Name, bool IsParameter, bool IsOutput);
}
