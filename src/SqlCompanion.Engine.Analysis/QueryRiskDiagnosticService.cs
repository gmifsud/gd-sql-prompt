using System.Collections.Immutable;
using System.Globalization;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>Stable identifiers of query-risk rules (ANA-005).</summary>
public static class QueryRiskDiagnosticIds
{
    /// <summary><c>DELETE</c> that nothing limits: no <c>WHERE</c>, or one that is always true.</summary>
    public const string UnfilteredDelete = "SQLC0301";

    /// <summary><c>UPDATE</c> that nothing limits: no <c>WHERE</c>, or one that is always true.</summary>
    public const string UnfilteredUpdate = "SQLC0302";

    /// <summary><c>x = NULL</c> in a predicate: never true under <c>ANSI_NULLS ON</c>.</summary>
    public const string NullComparison = "SQLC0303";
}

/// <summary>
/// ANA-005: statements that are valid but probably do not do what was meant. Syntax only, so it works without a
/// connection. A statement is reported only when nothing visible limits it; see <c>docs/query-risk.md</c>.
/// </summary>
public sealed class QueryRiskDiagnosticService : IDiagnosticService
{
    public ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var tree = SyntaxTree.ParseShared(document.Text);
        var found = ImmutableArray.CreateBuilder<Diagnostic>();
        var nullsAreComparable = tree.Root.DescendantNodes().Any(TurnsAnsiNullsOff);
        foreach (var node in tree.Root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Kind is SyntaxKind.DeleteStatement or SyntaxKind.UpdateStatement)
            {
                CheckFilter(tree, node, found);
            }

            if (!nullsAreComparable)
            {
                CheckNullComparisons(tree.Text, node, found);
            }
        }

        return ValueTask.FromResult(found.ToImmutable());
    }

    // ───────────────────────────── DELETE / UPDATE ─────────────────────────────

    private static void CheckFilter(SyntaxTree tree, SyntaxNode statement, ImmutableArray<Diagnostic>.Builder found)
    {
        var isDelete = statement.Kind == SyntaxKind.DeleteStatement;
        if (Child(statement, SyntaxKind.DmlTarget) is not { } target
            || target.ChildNodes().FirstOrDefault() is not { Kind: SyntaxKind.NamedTableSource } source
            || Child(source, SyntaxKind.MultipartName) is not { } name
            || name.LastToken.Kind == SyntaxKind.DotToken // dbo. — still being typed
            || (!isDelete && Child(statement, SyntaxKind.SetClause) is not { Children.Length: > 1 }))
        {
            return;
        }

        var where = Child(statement, SyntaxKind.WhereClause);
        if (where is not null && !IsAlwaysTrue(where))
        {
            return;
        }

        if (LimitsRows(Child(statement, SyntaxKind.TopClause)) || IsLimitedByItsSource(statement, name))
        {
            return;
        }

        var written = tree.Text.Substring(name.Span.Start, name.Span.Length);
        var (id, verb, effect) = isDelete
            ? (QueryRiskDiagnosticIds.UnfilteredDelete, "DELETE", "removes")
            : (QueryRiskDiagnosticIds.UnfilteredUpdate, "UPDATE", "changes");
        var message = where is null
            ? $"{verb} without a WHERE clause {effect} every row of '{written}'."
            : $"The WHERE clause is always true: {verb} {effect} every row of '{written}'.";
        var keyword = statement.ChildTokens().First();
        found.Add(new Diagnostic(id, DiagnosticSeverity.Warning, TextSpan.FromBounds(keyword.Span.Start, target.Span.End), message));
    }

    /// <summary><c>TOP (n)</c> bounds the statement (batched deletes); <c>TOP (100) PERCENT</c> does not.</summary>
    private static bool LimitsRows(SyntaxNode? top) =>
        top is not null
        && !(top.ChildTokens().Any(t => IsWord(t, "PERCENT"))
            && top.DescendantNodes().SelectMany(n => n.ChildTokens()).Any(t => t.Kind == SyntaxKind.NumericLiteralToken && Number(t) == 100));

    /// <summary>
    /// True when the target is scratch data (temp table, table variable), a CTE or derived table that filters, or is
    /// restricted by a join. <c>LEFT</c>, <c>FULL</c> and <c>CROSS JOIN</c>, <c>OUTER APPLY</c> and a comma keep every
    /// row of the source they start from, so they do not count.
    /// </summary>
    private static bool IsLimitedByItsSource(SyntaxNode statement, SyntaxNode name)
    {
        var targetName = LastPart(name);
        if (targetName.StartsWith('#'))
        {
            return true;
        }

        var isSinglePart = name.ChildTokens().Count() == 1;
        var from = Child(statement, SyntaxKind.FromClause);
        if (from is not null)
        {
            if (from.DescendantNodes(IsSameQuery).Any(n => n.Kind == SyntaxKind.JoinClause && Filters(n)))
            {
                return true;
            }

            var source = Sources(from).FirstOrDefault(s => ExposedName(s) is { } exposed && exposed.Equals(targetName, StringComparison.OrdinalIgnoreCase));
            if (source is not null && isSinglePart)
            {
                switch (source.Kind)
                {
                    case SyntaxKind.VariableTableSource or SyntaxKind.FunctionTableSource:
                        return true;
                    case SyntaxKind.DerivedTableSource:
                        return ContainsFilter(source);
                    case SyntaxKind.NamedTableSource when Child(source, SyntaxKind.MultipartName) is { } actual:
                        targetName = LastPart(actual);
                        isSinglePart = actual.ChildTokens().Count() == 1;
                        break;
                }

                if (targetName.StartsWith('#') || IsRightOfALeftJoin(from, source))
                {
                    return true;
                }
            }
        }

        return isSinglePart
            && Child(statement, SyntaxKind.WithClause) is { } with
            && with.ChildNodes().Any(c => c.Kind == SyntaxKind.CommonTableExpression && ScopeBinder.Display(c.FirstToken.Text).Equals(targetName, StringComparison.OrdinalIgnoreCase))
            && ContainsFilter(with);
    }

    private static bool Filters(SyntaxNode join)
    {
        var words = join.ChildTokens().ToList();
        bool Has(string word) => words.Any(t => IsWord(t, word));
        return !(Has("LEFT") || Has("FULL") || (Has("CROSS") && !Has("APPLY")) || (Has("OUTER") && Has("APPLY")));
    }

    private static bool IsRightOfALeftJoin(SyntaxNode from, SyntaxNode source) =>
        from.DescendantNodes(IsSameQuery).Any(n => n.Kind == SyntaxKind.JoinClause && n.ChildTokens().Any(t => IsWord(t, "LEFT")) && Sources(n).Contains(source));

    private static bool ContainsFilter(SyntaxNode node) =>
        node.DescendantNodes().Any(n =>
            (n.Kind == SyntaxKind.WhereClause && !IsAlwaysTrue(n))
            || (n.Kind == SyntaxKind.TopClause && LimitsRows(n))
            || (n.Kind == SyntaxKind.JoinClause && Filters(n))
            || n.Kind == SyntaxKind.OffsetClause);

    private static IEnumerable<SyntaxNode> Sources(SyntaxNode node) =>
        node.DescendantNodes(IsSameQuery).Where(n =>
            n.Kind is SyntaxKind.NamedTableSource or SyntaxKind.DerivedTableSource or SyntaxKind.FunctionTableSource or SyntaxKind.VariableTableSource);

    private static bool IsSameQuery(SyntaxNode node) => node.Kind != SyntaxKind.Subquery;

    /// <summary>The name a source answers to: its alias, else the last part of its name.</summary>
    private static string? ExposedName(SyntaxNode source)
    {
        if (Child(source, SyntaxKind.Alias) is { } alias)
        {
            return alias.ChildTokens().FirstOrDefault(IsName) is { } token ? ScopeBinder.Display(token.Text) : null;
        }

        return source.Kind == SyntaxKind.NamedTableSource && Child(source, SyntaxKind.MultipartName) is { } name ? LastPart(name) : null;
    }

    // ───────────────────────────── always-true predicates ─────────────────────────────

    private static bool IsAlwaysTrue(SyntaxNode where) =>
        where.ChildNodes().ToList() is [var only] && where.ChildTokens().Count() == 1 && IsAlwaysTrue(only.Children.AsSpan());

    /// <summary>
    /// Constant folding over <c>OR</c>, <c>AND</c> and parentheses with literal comparisons as leaves. Anything else is
    /// unknown, and unknown is never "always true".
    /// </summary>
    private static bool IsAlwaysTrue(ReadOnlySpan<SyntaxElement> predicate)
    {
        foreach (var alternative in Split(predicate, "OR"))
        {
            var conjunction = predicate[alternative];
            var allTrue = true;
            foreach (var term in Split(conjunction, "AND"))
            {
                allTrue &= IsTrueTerm(conjunction[term]);
            }

            if (allTrue)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTrueTerm(ReadOnlySpan<SyntaxElement> term)
    {
        if (term is [SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } inner])
        {
            return inner.Children.Length > 2 && inner.LastToken.Kind == SyntaxKind.CloseParenToken && IsAlwaysTrue(inner.Children.AsSpan()[1..^1]);
        }

        if (term is not [SyntaxToken left, SyntaxToken @operator, SyntaxToken right])
        {
            return false;
        }

        if (left.Kind == SyntaxKind.StringLiteralToken && right.Kind == SyntaxKind.StringLiteralToken)
        {
            return @operator.Kind == SyntaxKind.EqualsToken && left.Text == right.Text;
        }

        return Number(left) is { } a && Number(right) is { } b && @operator.Kind switch
        {
            SyntaxKind.EqualsToken => a == b,
            SyntaxKind.NotEqualsToken => a != b,
            SyntaxKind.LessThanToken => a < b,
            SyntaxKind.LessThanEqualsToken => a <= b,
            SyntaxKind.GreaterThanToken => a > b,
            SyntaxKind.GreaterThanEqualsToken => a >= b,
            _ => false,
        };
    }

    /// <summary>Splits at a keyword, except inside <c>CASE … END</c>, whose <c>WHEN</c> conditions have their own <c>OR</c> and <c>AND</c>.</summary>
    private static List<Range> Split(ReadOnlySpan<SyntaxElement> elements, string keyword)
    {
        var parts = new List<Range>();
        var start = 0;
        var cases = 0;
        for (var i = 0; i < elements.Length; i++)
        {
            if (elements[i] is not SyntaxToken token)
            {
                continue;
            }

            if (IsWord(token, "CASE"))
            {
                cases++;
            }
            else if (IsWord(token, "END"))
            {
                cases--;
            }
            else if (cases == 0 && IsWord(token, keyword))
            {
                parts.Add(start..i);
                start = i + 1;
            }
        }

        parts.Add(start..elements.Length);
        return parts;
    }

    private static decimal? Number(SyntaxToken token) =>
        token.Kind == SyntaxKind.NumericLiteralToken && decimal.TryParse(token.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    // ───────────────────────────── comparisons with NULL ─────────────────────────────

    /// <summary>
    /// <c>x = NULL</c> is also an assignment (<c>SET</c>, <c>DECLARE</c>, <c>EXEC</c>), a column alias and a parameter
    /// default, so only conditions are read: <c>WHERE</c>, <c>ON</c>, <c>HAVING</c>, <c>IF</c>, <c>WHILE</c>,
    /// <c>MERGE … WHEN</c>, and <c>CASE WHEN … THEN</c> anywhere.
    /// </summary>
    private static void CheckNullComparisons(string text, SyntaxNode node, ImmutableArray<Diagnostic>.Builder found)
    {
        var isCondition = node.Kind is SyntaxKind.WhereClause or SyntaxKind.OnClause or SyntaxKind.HavingClause
            or SyntaxKind.IfStatement or SyntaxKind.WhileStatement or SyntaxKind.MergeWhenClause;
        foreach (var child in node.ChildNodes())
        {
            // An expression nested in another is read with its parent, which knows whether it is a condition.
            if (child.Kind is SyntaxKind.Expression or SyntaxKind.ParenthesizedExpression && node.Kind is not (SyntaxKind.Expression or SyntaxKind.ParenthesizedExpression))
            {
                CheckNullComparisons(text, child, isCondition, found);
            }
        }
    }

    private static void CheckNullComparisons(string text, SyntaxNode expression, bool isCondition, ImmutableArray<Diagnostic>.Builder found)
    {
        var children = expression.Children;
        var outer = new Stack<bool>(); // CASE nests: END returns to the condition state around it
        for (var i = 0; i < children.Length; i++)
        {
            if (children[i] is SyntaxNode nested)
            {
                if (nested.Kind is SyntaxKind.Expression or SyntaxKind.ParenthesizedExpression)
                {
                    CheckNullComparisons(text, nested, isCondition, found);
                }

                continue;
            }

            var token = (SyntaxToken)children[i];
            if (IsWord(token, "CASE"))
            {
                outer.Push(isCondition);
            }
            else if (IsWord(token, "END") && outer.Count > 0)
            {
                isCondition = outer.Pop();
            }
            else if (IsWord(token, "WHEN"))
            {
                isCondition = true;
            }
            else if (isCondition && IsComparison(token.Kind))
            {
                var before = i > 0 && children[i - 1] is SyntaxToken b && IsWord(b, "NULL") ? b : null;
                var after = i + 1 < children.Length && children[i + 1] is SyntaxToken a && IsWord(a, "NULL") ? a : null;
                if (before is not null || after is not null)
                {
                    var advice = token.Kind switch
                    {
                        SyntaxKind.EqualsToken => ": use IS NULL.",
                        SyntaxKind.NotEqualsToken => ": use IS NOT NULL.",
                        _ => ".",
                    };
                    found.Add(new Diagnostic(
                        QueryRiskDiagnosticIds.NullComparison,
                        DiagnosticSeverity.Warning,
                        TextSpan.FromBounds((before ?? token).Span.Start, (after ?? token).Span.End),
                        $"Comparing with NULL using '{token.Text}' is never true{advice}")
                    {
                        Fix = NullFix(text, children, i, before, after),
                    });
                }
            }
        }
    }

    /// <summary>
    /// <c>x = NULL</c> → <c>x IS NULL</c>, <c>NULL &lt;&gt; x</c> → <c>x IS NOT NULL</c>, in the case the author gave
    /// <c>NULL</c>. None for <c>&lt;</c> and the like, for <c>NULL</c> as part of a larger operand, before <c>ANY</c> or
    /// <c>ALL</c>, and where turning the comparison round would lose a comment.
    /// </summary>
    private static DiagnosticFix? NullFix(string text, ImmutableArray<SyntaxElement> children, int index, SyntaxToken? before, SyntaxToken? after)
    {
        var comparison = (SyntaxToken)children[index];
        if (comparison.Kind is not (SyntaxKind.EqualsToken or SyntaxKind.NotEqualsToken))
        {
            return null;
        }

        var negated = comparison.Kind == SyntaxKind.NotEqualsToken;
        var title = negated ? "Use IS NOT NULL" : "Use IS NULL";
        var isLower = (after ?? before)!.Text == "null";
        string Cased(string words) => isLower ? words.ToLowerInvariant() : words;
        if (after is not null)
        {
            if (index == 0 || !EndsOperand(children, index + 2))
            {
                return null;
            }

            var span = comparison.Span;
            var words = Cased(negated ? "IS NOT" : "IS");
            var left = span.Start > 0 && char.IsWhiteSpace(text[span.Start - 1]) ? string.Empty : " ";
            var right = char.IsWhiteSpace(text[span.End]) ? string.Empty : " ";
            return new DiagnosticFix(title, new TextEdit(span, left + words + right), IsCertain: true);
        }

        var end = index + 1;
        var cases = 0;
        while (end < children.Length && (cases > 0 || !EndsOperand(children, end)))
        {
            cases += children[end] is not SyntaxToken token ? 0 : IsWord(token, "CASE") ? 1 : IsWord(token, "END") ? -1 : 0;
            end++;
        }

        if (end == index + 1
            || (index >= 2 && !StartsOperand(children[index - 2]))
            || children[index + 1] is SyntaxToken first && (IsWord(first, "ANY") || IsWord(first, "ALL") || IsWord(first, "SOME"))
            || !string.IsNullOrWhiteSpace(text[before!.Span.End..comparison.Span.Start])
            || !string.IsNullOrWhiteSpace(text[comparison.Span.End..children[index + 1].Span.Start]))
        {
            return null;
        }

        var operand = TextSpan.FromBounds(children[index + 1].Span.Start, children[end - 1].Span.End);
        return new DiagnosticFix(
            title,
            new TextEdit(TextSpan.FromBounds(before.Span.Start, operand.End), $"{text.AsSpan(operand.Start, operand.Length)}{Cased(negated ? " IS NOT NULL" : " IS NULL")}"),
            IsCertain: true);
    }

    /// <summary>Whether the operand of a comparison ends before <paramref name="index"/>.</summary>
    private static bool EndsOperand(ImmutableArray<SyntaxElement> children, int index) =>
        index >= children.Length
        || children[index] is SyntaxToken token
            && (token.Kind is SyntaxKind.CloseParenToken or SyntaxKind.CommaToken or SyntaxKind.SemicolonToken
                || IsWord(token, "AND") || IsWord(token, "OR") || IsWord(token, "THEN"));

    /// <summary>Whether an operand starts right after this.</summary>
    private static bool StartsOperand(SyntaxElement element) =>
        element is SyntaxToken token
        && (token.Kind is SyntaxKind.OpenParenToken or SyntaxKind.CommaToken
            || IsWord(token, "AND") || IsWord(token, "OR") || IsWord(token, "NOT") || IsWord(token, "WHEN"));

    private static bool IsComparison(SyntaxKind kind) =>
        kind is SyntaxKind.EqualsToken or SyntaxKind.NotEqualsToken or SyntaxKind.LessThanToken or SyntaxKind.LessThanEqualsToken
            or SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanEqualsToken;

    private static bool TurnsAnsiNullsOff(SyntaxNode node) =>
        node.Kind == SyntaxKind.SetStatement
        && Child(node, SyntaxKind.Expression) is { } options
        && options.ChildTokens().Any(t => IsWord(t, "ANSI_NULLS") || IsWord(t, "ANSI_DEFAULTS"))
        && IsWord(options.LastToken, "OFF");

    // ───────────────────────────── helpers ─────────────────────────────

    private static SyntaxNode? Child(SyntaxNode node, SyntaxKind kind) => node.ChildNodes().FirstOrDefault(n => n.Kind == kind);

    private static bool IsWord(SyntaxToken token, string word) =>
        token.Kind is SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static bool IsName(SyntaxToken token) => token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken;

    private static string LastPart(SyntaxNode multipartName) => ScopeBinder.Display(multipartName.LastToken.Text);
}
