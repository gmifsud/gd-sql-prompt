using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.FileSystemGlobbing;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>Stable identifiers of findings about suppressions (ANA-008).</summary>
public static class SuppressionDiagnosticIds
{
    /// <summary>A suppression comment without a reason, or for a rule that cannot be suppressed. It has no effect.</summary>
    public const string InvalidSuppression = "SQLC0401";
}

/// <summary>A comment to insert, and where the caret goes for the reason.</summary>
/// <param name="Position">Where to insert.</param>
/// <param name="Text">What to insert.</param>
/// <param name="Caret">Offset in <paramref name="Text"/> at which the reason is typed.</param>
public sealed record SuppressionEdit(int Position, string Text, int Caret);

/// <summary>
/// ANA-008, inline: <c>-- sqlwc-ignore SQLC0301: reason</c> takes that rule's findings away from one statement. A comment
/// on a line of its own belongs to the statement after it, one behind code to the statement it is behind. That is how the
/// lexer attaches comments to tokens and the formatter keeps them, so formatting never moves a suppression to another
/// statement. Statements nested in that one are not covered.
/// </summary>
public static class InlineSuppressions
{
    private const string Marker = "sqlwc-ignore";

    /// <summary>Whether a finding of this rule can be suppressed: not syntax errors, nor a finding about a suppression.</summary>
    public static bool CanSuppress(string rule) =>
        RuleConfiguration.ConfigurableRules.Contains(rule) && !string.Equals(rule, SuppressionDiagnosticIds.InvalidSuppression, StringComparison.OrdinalIgnoreCase);

    /// <summary>The findings that no comment suppresses, and one for each comment that is not a valid suppression.</summary>
    public static ImmutableArray<Diagnostic> Apply(SyntaxTree tree, ImmutableArray<Diagnostic> found)
    {
        ArgumentNullException.ThrowIfNull(tree);
        if (!tree.Text.Contains(Marker, StringComparison.OrdinalIgnoreCase))
        {
            return found;
        }

        var suppressed = new HashSet<(SyntaxNode Statement, string Rule)>();
        var invalid = new List<Diagnostic>();
        foreach (var token in tree.Lex.Tokens)
        {
            foreach (var trivia in token.LeadingTrivia.Concat(token.TrailingTrivia))
            {
                if (!SyntaxFacts.IsComment(trivia.Kind) || !TryRead(trivia.Text, out var rules, out var problem))
                {
                    continue;
                }

                var statement = StatementAt(tree, token.Position);
                problem ??= statement is null ? "This suppression has no effect: there is no statement after it." : null;
                if (problem is not null)
                {
                    invalid.Add(new Diagnostic(SuppressionDiagnosticIds.InvalidSuppression, DiagnosticSeverity.Warning, new TextSpan(trivia.Position, trivia.Text.Length), problem));
                }
                else
                {
                    suppressed.UnionWith(rules.Select(r => (statement!, r)));
                }
            }
        }

        return suppressed.Count == 0 && invalid.Count == 0
            ? found
            : [.. found.Where(d => !IsSuppressed(d)), .. invalid];

        bool IsSuppressed(Diagnostic diagnostic) =>
            CanSuppress(diagnostic.Id) && StatementAt(tree, diagnostic.Span.Start) is { } around && suppressed.Contains((around, diagnostic.Id));
    }

    /// <summary>
    /// The comment that suppresses a rule for the statement at <paramref name="position"/>: on a line above it, or behind
    /// its first word when it shares its line with what comes before. Null when there is nothing to suppress there.
    /// </summary>
    public static SuppressionEdit? CommentFor(SyntaxTree tree, string rule, int position)
    {
        ArgumentNullException.ThrowIfNull(tree);
        if (!CanSuppress(rule) || StatementAt(tree, position) is not { } statement)
        {
            return null;
        }

        var text = tree.Text;
        var first = statement.FirstToken;
        var lineStart = first.Position;
        while (lineStart > 0 && text[lineStart - 1] is not ('\r' or '\n'))
        {
            lineStart--;
        }

        var indent = text[lineStart..first.Position];
        if (string.IsNullOrWhiteSpace(indent))
        {
            var comment = $"-- {Marker} {rule}: ";
            return new SuppressionEdit(first.Position, comment + NewLineOf(text) + indent, comment.Length);
        }

        var opening = $" /* {Marker} {rule}: ";
        return new SuppressionEdit(first.Span.End, opening + " */", opening.Length);
    }

    /// <summary>Whether the comment is meant as a suppression; then its rules, or what is wrong with it.</summary>
    private static bool TryRead(string comment, out ImmutableArray<string> rules, out string? problem)
    {
        (rules, problem) = ([], null);
        var text = comment.StartsWith("/*", StringComparison.Ordinal) && comment.EndsWith("*/", StringComparison.Ordinal) && comment.Length >= 4 ? comment[2..^2] : comment[2..];
        text = text.Trim();
        if (!text.StartsWith(Marker, StringComparison.OrdinalIgnoreCase) || (text.Length > Marker.Length && text[Marker.Length] != ':' && !char.IsWhiteSpace(text[Marker.Length])))
        {
            return false;
        }

        var body = text[Marker.Length..];
        var colon = body.IndexOf(':', StringComparison.Ordinal);
        var names = (colon < 0 ? body : body[..colon]).Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (colon < 0 || !HasReason(body[(colon + 1)..]))
        {
            problem = $"This suppression has no effect without a reason: -- {Marker} {(names.Length > 0 && CanSuppress(names[0]) ? names[0] : "SQLC0301")}: why it is right here.";
        }
        else if (names.Length == 0)
        {
            problem = $"This suppression has no effect: it names no rule. Write -- {Marker} SQLC0301: reason.";
        }
        else if (names.FirstOrDefault(n => !CanSuppress(n)) is { } unknown)
        {
            problem = $"This suppression has no effect: '{unknown}' is not a rule that can be suppressed.";
        }
        else
        {
            rules = [.. names.Select(n => n.ToUpperInvariant())];
        }

        return true;
    }

    /// <summary>A word at least: punctuation is no justification.</summary>
    internal static bool HasReason([NotNullWhen(true)] string? text) => text is not null && text.Any(char.IsLetterOrDigit);

    /// <summary>The innermost statement around a position.</summary>
    private static SyntaxNode? StatementAt(SyntaxTree tree, int position)
    {
        SyntaxNode? statement = null;
        for (var node = tree.Root; node is not null; node = node.ChildNodes().FirstOrDefault(n => n.Span.Start <= position && position < n.Span.End))
        {
            statement = IsStatement(node.Kind) ? node : statement;
        }

        return statement;
    }

    private static bool IsStatement(SyntaxKind kind) =>
        kind is >= SyntaxKind.EmptyStatement and <= SyntaxKind.OpaqueStatement and not (SyntaxKind.ElseClause or SyntaxKind.ModuleHeader);

    private static string NewLineOf(string text) => text.IndexOfAny(['\r', '\n']) switch
    {
        < 0 => "\r\n",
        var at when text[at] == '\n' => "\n",
        var at => at + 1 < text.Length && text[at + 1] == '\n' ? "\r\n" : "\r",
    };
}

/// <summary>Takes away the findings of another service that a comment in the script suppresses.</summary>
public sealed class SuppressingDiagnosticService(IDiagnosticService inner) : IDiagnosticService
{
    public async ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var found = await inner.GetDiagnosticsAsync(document, cancellationToken).ConfigureAwait(false);
        return InlineSuppressions.Apply(SyntaxTree.ParseShared(document.Text), found);
    }
}

/// <summary>
/// ANA-008, for a project: an entry of <c>"suppressions"</c> in its <c>sqlcompanion.json</c>,
/// <c>{ "rule": "SQLC0301", "files": "staging/**/*.sql", "reason": "…" }</c>.
/// </summary>
public sealed class ProjectSuppression
{
    private readonly string _folder;
    private readonly Matcher _files;

    private ProjectSuppression(string rule, string folder, Matcher files) => (Rule, _folder, _files) = (rule, folder, files);

    public string Rule { get; }

    /// <param name="rule">The rule to suppress.</param>
    /// <param name="files">A pattern relative to <paramref name="folder"/>.</param>
    /// <param name="reason">Required, though only people read it.</param>
    /// <param name="folder">The folder of the project file.</param>
    /// <param name="suppression">The entry, when nothing is wrong with it.</param>
    /// <returns>What is wrong with the entry, or null.</returns>
    public static string? TryCreate(string? rule, string? files, string? reason, string folder, out ProjectSuppression? suppression)
    {
        suppression = null;
        if (rule is null || !InlineSuppressions.CanSuppress(rule))
        {
            return $"'{rule}' is not a rule that can be suppressed";
        }

        var pattern = files?.Trim().Replace('\\', '/') ?? string.Empty;
        if (pattern.Length == 0 || pattern[0] == '/' || pattern.Contains(':', StringComparison.Ordinal) || pattern.Split('/').Contains(".."))
        {
            return $"{rule}: \"files\" must be a pattern below the folder of this file, such as staging/**/*.sql";
        }

        if (!InlineSuppressions.HasReason(reason))
        {
            return $"{rule}: a suppression needs a \"reason\"";
        }

        // Whatever the case, on every system: a build on Linux must agree with the editor on Windows.
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        try
        {
            matcher.AddInclude(pattern);
        }
        catch (ArgumentException)
        {
            return $"{rule}: \"files\" is not a pattern that can be read";
        }

        suppression = new ProjectSuppression(rule.ToUpperInvariant(), folder, matcher);
        return null;
    }

    public bool Covers(string path) => _files.Match(_folder, path).HasMatches;
}
