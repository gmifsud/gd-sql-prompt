using System.Collections.Immutable;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>Stable identifiers of query-risk diagnostics (ANA-005).</summary>
public static class QueryRiskDiagnosticIds
{
    /// <summary>An <c>UPDATE</c> or <c>DELETE</c> that nothing limits: no <c>WHERE</c>, <c>TOP</c> or limiting source.</summary>
    public const string MissingWhere = "SQLC0301";

    /// <summary>As <see cref="MissingWhere"/>, with a <c>WHERE</c> that is true for every row (<c>1 = 1</c>).</summary>
    public const string AlwaysTrueWhere = "SQLC0302";
}

/// <summary>
/// ANA-005: an <c>UPDATE</c> or <c>DELETE</c> that changes every row of a table. Needs no connection. Silent when
/// something limits the rows or the table is scratch space; the cases are listed in <c>docs/query-risk.md</c>.
/// </summary>
public sealed class QueryRiskDiagnosticService : IDiagnosticService
{
    public ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var found = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (var node in SyntaxTree.ParseShared(document.Text).Root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Kind is SyntaxKind.UpdateStatement or SyntaxKind.DeleteStatement && Check(node) is { } diagnostic)
            {
                found.Add(diagnostic);
            }
        }

        return ValueTask.FromResult(found.ToImmutable());
    }

    private static Diagnostic? Check(SyntaxNode statement)
    {
        var where = Child(statement, SyntaxKind.WhereClause);
        if (where is not null && !IsAlwaysTrue(where.Children.AsSpan()[1..])
            || Child(statement, SyntaxKind.TopClause) is not null
            || !IsComplete(statement)
            || RiskyTable(statement) is not { } table)
        {
            return null;
        }

        var verb = statement.Kind == SyntaxKind.UpdateStatement ? "UPDATE" : "DELETE";
        if (where is not null)
        {
            return new Diagnostic(
                QueryRiskDiagnosticIds.AlwaysTrueWhere,
                DiagnosticSeverity.Warning,
                where.Span,
                $"This WHERE is always true, so {verb} affects every row of '{table}'.");
        }

        // After a WITH clause, the statement proper starts at its own keyword.
        var start = statement.ChildTokens().First().Position;
        return new Diagnostic(
            QueryRiskDiagnosticIds.MissingWhere,
            DiagnosticSeverity.Warning,
            TextSpan.FromBounds(start, Child(statement, SyntaxKind.DmlTarget)!.Span.End),
            $"{verb} without WHERE affects every row of '{table}'.");
    }

    /// <summary>An <c>UPDATE</c> without its assignments is still being typed.</summary>
    private static bool IsComplete(SyntaxNode statement) =>
        statement.Kind == SyntaxKind.DeleteStatement || Child(statement, SyntaxKind.SetClause) is { Children.Length: > 1 };

    /// <summary>The table, as written, whose every row the statement changes; null when that is not certain or is harmless.</summary>
    private static string? RiskyTable(SyntaxNode statement)
    {
        if (Child(statement, SyntaxKind.DmlTarget)?.ChildNodes().FirstOrDefault() is not { Kind: SyntaxKind.NamedTableSource } target
            || NameOf(target) is not { } targetName)
        {
            return null; // a table variable, OPENQUERY(…), or nothing yet
        }

        // UPDATE c … FROM dbo.Customer AS c: the source behind the alias is what changes.
        var sources = CompletionContextResolver.FromSourceNodes(statement).ToList();
        var parts = CompletionContextResolver.NameParts(targetName);
        var source = (parts.Count == 1 ? sources.Find(s => CompletionContextResolver.Bind(s)?.ExposedName == parts[0]) : null)
            ?? sources.Find(s => NameOf(s) is { } name && CompletionContextResolver.NameParts(name)[^1] == parts[^1]);

        var changed = source ?? target;
        if (changed.Kind is not (SyntaxKind.NamedTableSource or SyntaxKind.DerivedTableSource)
            || LimitsOrReadsScratch(changed)
            || source is not null && JoinsLimit(statement, source))
        {
            return null;
        }

        if (NameOf(changed) is not { } changedName)
        {
            return Written(targetName); // an unfiltered derived table
        }

        var changedParts = CompletionContextResolver.NameParts(changedName);
        if (IsTemporary(changedName) || changedParts.Count == 1 && IsLimitedCte(statement, changedParts[0]))
        {
            return null;
        }

        return Written(changedName);
    }

    /// <summary>
    /// A CTE target counts as limited when anything in the <c>WITH</c> clause limits rows or reads scratch space: one CTE
    /// may read another, and silence is better than following them wrongly.
    /// </summary>
    private static bool IsLimitedCte(SyntaxNode statement, string name) =>
        Child(statement, SyntaxKind.WithClause) is { } with
        && with.ChildNodes().Any(cte => cte.Kind == SyntaxKind.CommonTableExpression && CompletionContextResolver.Normalize(cte.FirstToken.Text) == name)
        && LimitsOrReadsScratch(with);

    private static bool LimitsOrReadsScratch(SyntaxNode node) => node.DescendantNodes().Any(n => n.Kind switch
    {
        SyntaxKind.WhereClause or SyntaxKind.JoinClause or SyntaxKind.TopClause or SyntaxKind.HavingClause or SyntaxKind.OffsetClause => true,
        SyntaxKind.VariableTableSource => true,
        SyntaxKind.NamedTableSource => NameOf(n) is { } name && IsTemporary(name),
        _ => false,
    });

    private static bool IsTemporary(SyntaxNode name) => CompletionContextResolver.NameParts(name)[^1].StartsWith('#');

    /// <summary>
    /// Whether a join drops target rows without a match. <c>LEFT JOIN</c> keeps every row of what precedes it, and
    /// <c>RIGHT JOIN</c> every row of what it adds, so neither limits a target on that side.
    /// </summary>
    private static bool JoinsLimit(SyntaxNode statement, SyntaxNode target)
    {
        foreach (var join in Child(statement, SyntaxKind.FromClause)!.DescendantNodes(n => n.Kind is SyntaxKind.JoinClause or SyntaxKind.ParenthesizedTableSource))
        {
            if (join.Kind != SyntaxKind.JoinClause)
            {
                continue;
            }

            var isApply = join.ChildTokens().Any(t => t.Text.Equals("APPLY", StringComparison.OrdinalIgnoreCase));
            var addsTarget = join.Span.Start <= target.Span.Start && target.Span.End <= join.Span.End;
            var keepsTarget = join.FirstToken.Text.ToUpperInvariant() switch
            {
                "FULL" => true,
                "CROSS" => !isApply,
                "LEFT" or "OUTER" => !addsTarget,
                "RIGHT" => addsTarget,
                _ => false,
            };
            if (!keepsTarget)
            {
                return true;
            }
        }

        return false;
    }

    // ───────────────────────────── conditions ─────────────────────────────

    /// <summary>
    /// True for a condition made only of a literal compared with itself: <c>1 = 1</c>, in parentheses, with every
    /// <c>AND</c> term such, or any <c>OR</c> term. Anything else, including <c>NOT</c> and <c>CASE</c>, is not judged.
    /// </summary>
    private static bool IsAlwaysTrue(ReadOnlySpan<SyntaxElement> condition)
    {
        if (condition is [SyntaxNode { Kind: SyntaxKind.Expression } expression])
        {
            return IsAlwaysTrue(expression.Children.AsSpan());
        }

        if (condition is [SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } parenthesized]
            && parenthesized.Children is [SyntaxToken { Kind: SyntaxKind.OpenParenToken }, .., SyntaxToken { Kind: SyntaxKind.CloseParenToken }])
        {
            return IsAlwaysTrue(parenthesized.Children.AsSpan()[1..^1]);
        }

        if (condition is [SyntaxToken left, SyntaxToken { Kind: SyntaxKind.EqualsToken }, SyntaxToken right])
        {
            return left.Kind is SyntaxKind.NumericLiteralToken or SyntaxKind.StringLiteralToken && left.Kind == right.Kind && left.Text == right.Text;
        }

        foreach (var element in condition)
        {
            if (IsWord(element, "CASE"))
            {
                return false; // its WHEN conditions are not terms of this one
            }
        }

        // OR binds loosest: one such term is enough. AND needs all of them.
        if (SplitAt(condition, "OR", out var first, out var rest))
        {
            return IsAlwaysTrue(first) || IsAlwaysTrue(rest);
        }

        return SplitAt(condition, "AND", out first, out rest) && IsAlwaysTrue(first) && IsAlwaysTrue(rest);
    }

    private static bool SplitAt(ReadOnlySpan<SyntaxElement> condition, string word, out ReadOnlySpan<SyntaxElement> first, out ReadOnlySpan<SyntaxElement> rest)
    {
        for (var i = 0; i < condition.Length; i++)
        {
            if (IsWord(condition[i], word))
            {
                first = condition[..i];
                rest = condition[(i + 1)..];
                return true;
            }
        }

        first = rest = default;
        return false;
    }

    private static bool IsWord(SyntaxElement element, string word) =>
        element is SyntaxToken { Kind: SyntaxKind.KeywordToken } token && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    // ───────────────────────────── tree helpers ─────────────────────────────

    private static SyntaxNode? Child(SyntaxNode node, SyntaxKind kind) => node.ChildNodes().FirstOrDefault(n => n.Kind == kind);

    /// <summary>A named source's name; null for other sources and while it is being typed (<c>dbo.▌</c>).</summary>
    private static SyntaxNode? NameOf(SyntaxNode source) =>
        source.Kind == SyntaxKind.NamedTableSource
        && Child(source, SyntaxKind.MultipartName) is { } name
        && name.LastToken.Kind != SyntaxKind.DotToken
        && CompletionContextResolver.NameParts(name).Count > 0
            ? name
            : null;

    private static string Written(SyntaxNode name) => string.Concat(name.ChildTokens().Select(t => t.Text));
}
