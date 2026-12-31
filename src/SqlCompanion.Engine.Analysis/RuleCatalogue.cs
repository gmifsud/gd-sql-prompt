using System.Collections.Immutable;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>What a rule reports and why it matters (ANA-010).</summary>
/// <param name="Id">The stable identifier.</param>
/// <param name="Name">One word for lists and logs, e.g. <c>UnfilteredDelete</c>.</param>
/// <param name="Title">What it reports, in a few words.</param>
/// <param name="DefaultSeverity">Its severity where no file changes it.</param>
/// <param name="Rationale">Why that is a problem, and what to do about it.</param>
public sealed record RuleDescriptor(string Id, string Name, string Title, DiagnosticSeverity DefaultSeverity, string Rationale)
{
    public bool IsConfigurable => RuleConfiguration.ConfigurableRules.Contains(Id);
}

/// <summary>Every rule the engine can report, in id order.</summary>
public static class RuleCatalogue
{
    public static ImmutableArray<RuleDescriptor> All { get; } =
    [
        new(SyntaxDiagnosticIds.UnterminatedString, nameof(SyntaxDiagnosticIds.UnterminatedString), "String without an end", DiagnosticSeverity.Error,
            "The closing quote is missing, so everything up to the end of the text belongs to the string. A quote inside a string is written twice: 'it''s'."),
        new(SyntaxDiagnosticIds.UnterminatedComment, nameof(SyntaxDiagnosticIds.UnterminatedComment), "Comment without an end", DiagnosticSeverity.Error,
            "The closing */ is missing, so the rest of the script is a comment and does not run. Block comments nest: each /* needs its own */."),
        new(SyntaxDiagnosticIds.UnterminatedQuotedIdentifier, nameof(SyntaxDiagnosticIds.UnterminatedQuotedIdentifier), "Quoted name without an end", DiagnosticSeverity.Error,
            "The closing ] or \" is missing, so everything after it is read as part of the name. A ] inside a bracketed name is written twice."),
        new(SyntaxDiagnosticIds.UnexpectedCharacter, nameof(SyntaxDiagnosticIds.UnexpectedCharacter), "Unexpected character", DiagnosticSeverity.Error,
            "T-SQL has no use for this character here. Text pasted from a document or a web page often brings typographic quotes and dashes with it."),
        new(SyntaxDiagnosticIds.ExpectedCloseParen, nameof(SyntaxDiagnosticIds.ExpectedCloseParen), "Missing closing parenthesis", DiagnosticSeverity.Error,
            "An opening parenthesis has no partner, so SQL Server rejects the batch. The ) that is missing may belong to a group inside this one: a ) always closes the nearest (."),
        new(SyntaxDiagnosticIds.UnexpectedCloseParen, nameof(SyntaxDiagnosticIds.UnexpectedCloseParen), "Closing parenthesis too many", DiagnosticSeverity.Error,
            "A closing parenthesis has no partner, so SQL Server rejects the batch. Either it is one too many, or the ( it belongs to is missing further up in the statement."),
        new(ResolutionDiagnosticIds.UnresolvedObject, nameof(ResolutionDiagnosticIds.UnresolvedObject), "Unknown table or view", DiagnosticSeverity.Warning,
            "The connected database has no object with this name, so the statement fails when it runs. Check the spelling, the schema and the database this window is connected to. An object created moments ago in another window can be missing here until the catalogue is refreshed."),
        new(ResolutionDiagnosticIds.UnresolvedColumn, nameof(ResolutionDiagnosticIds.UnresolvedColumn), "Unknown column", DiagnosticSeverity.Warning,
            "The table behind this alias has no column with this name, so the statement fails when it runs. Check the spelling, and whether the alias is the one you meant."),
        new(ResolutionDiagnosticIds.UnresolvedUnqualifiedColumn, nameof(ResolutionDiagnosticIds.UnresolvedUnqualifiedColumn), "Unknown column in every table", DiagnosticSeverity.Warning,
            "No table in scope has a column with this name, so the statement fails when it runs. Check the spelling, and whether a join is missing."),
        new(QueryRiskDiagnosticIds.UnfilteredDelete, nameof(QueryRiskDiagnosticIds.UnfilteredDelete), "DELETE that nothing limits", DiagnosticSeverity.Warning,
            "Every row of the table goes, and without an open transaction there is no undo. If only some rows should go, add a WHERE clause; run it as a SELECT first to see which. If all of them should, TRUNCATE TABLE says so and is faster, where no foreign key refers to the table."),
        new(QueryRiskDiagnosticIds.UnfilteredUpdate, nameof(QueryRiskDiagnosticIds.UnfilteredUpdate), "UPDATE that nothing limits", DiagnosticSeverity.Warning,
            "Every row of the table changes, and without an open transaction the old values are gone. If only some rows should change, add a WHERE clause; run it as a SELECT first to see which."),
        new(QueryRiskDiagnosticIds.NullComparison, nameof(QueryRiskDiagnosticIds.NullComparison), "Comparison with NULL", DiagnosticSeverity.Warning,
            "NULL means unknown, so comparing with it is neither true nor false, and a condition keeps only what is true: this one never matches. Write IS NULL or IS NOT NULL."),
        new(SuppressionDiagnosticIds.InvalidSuppression, nameof(SuppressionDiagnosticIds.InvalidSuppression), "Suppression without effect", DiagnosticSeverity.Warning,
            "A suppression counts only with a rule that can be suppressed and a reason, so that whoever reads the script next knows why the finding is accepted: -- sqlwc-ignore SQLC0301: reason. Until then the finding stays."),
        new(UnusedDeclarationDiagnosticIds.UnusedVariable, nameof(UnusedDeclarationDiagnosticIds.UnusedVariable), "Unused variable", DiagnosticSeverity.Information,
            "Nothing in the batch refers to this variable. Either it is left over and can go, or the statement that should use it is missing or uses another one."),
        new(UnusedDeclarationDiagnosticIds.UnusedParameter, nameof(UnusedDeclarationDiagnosticIds.UnusedParameter), "Unused parameter", DiagnosticSeverity.Information,
            "Callers can pass a value, but the body ignores it: a filter they rely on may be missing. Before removing the parameter, check who passes it, because their calls would fail."),
        new(UnusedDeclarationDiagnosticIds.ValueNeverRead, nameof(UnusedDeclarationDiagnosticIds.ValueNeverRead), "Value that nothing reads", DiagnosticSeverity.Information,
            "The variable is assigned, but no statement in the batch reads it. Often a check is missing, such as the one of a procedure's return code; otherwise the assignment is work for nothing."),
        new(PerformanceDiagnosticIds.CalculationOnColumn, nameof(PerformanceDiagnosticIds.CalculationOnColumn), "Calculation on a column in a condition", DiagnosticSeverity.Information,
            "An index is sorted by the column, not by what is calculated from it, so SQL Server reads every row and calculates. With the column alone on its side of the comparison, an index on it can be searched. On a small table, or without such an index, it makes no difference."),
        new(PerformanceDiagnosticIds.LeadingWildcard, nameof(PerformanceDiagnosticIds.LeadingWildcard), "Pattern that starts with a wildcard", DiagnosticSeverity.Information,
            "An index is sorted from the first character, so a pattern that leaves it open matches anywhere in the index and every row is read. Give the beginning if it is known. To look for words in long text, a full-text index is made for that."),
        new(PerformanceDiagnosticIds.ConvertedColumn, nameof(PerformanceDiagnosticIds.ConvertedColumn), "Column converted to another type", DiagnosticSeverity.Warning,
            "The two sides have different types, and SQL Server converts the column rather than the value. That happens in every row, so an index on the column cannot be searched. Give the value the type of the column."),
    ];
}
