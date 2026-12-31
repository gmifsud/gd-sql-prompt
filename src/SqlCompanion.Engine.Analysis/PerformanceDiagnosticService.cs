using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>Stable identifiers of performance rules (ANA-006).</summary>
public static class PerformanceDiagnosticIds
{
    /// <summary>A condition on something calculated from a column, where the column itself could be compared.</summary>
    public const string CalculationOnColumn = "SQLC0601";

    /// <summary><c>LIKE</c> with a pattern that starts with a wildcard.</summary>
    public const string LeadingWildcard = "SQLC0602";

    /// <summary>A character column that SQL Server has to convert to compare it.</summary>
    public const string ConvertedColumn = "SQLC0603";
}

/// <summary>
/// ANA-006: conditions that no index can answer by a search. An index is ordered by the column, so it finds a range of the
/// column, not of something calculated from it. A calculation is reported only when the condition can be written another
/// way, which the message says. What SQL Server can and cannot search was measured, not assumed; see
/// <c>docs/performance-rules.md</c>. Works on syntax; types and the collation come from a verified catalogue.
/// </summary>
/// <param name="catalogues">Null where there is no connection: a command line.</param>
public sealed class PerformanceDiagnosticService(ICatalogueSource? catalogues = null) : IDiagnosticService
{
    public ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var tree = SyntaxTree.ParseShared(document.Text);
        var catalogue = ResolutionDiagnosticService.ContainsUse(tree) ? null : catalogues?.GetCatalogue(document.Uri);
        var walker = new Walker(tree, catalogue is { IsVerified: true } ? catalogue : null, cancellationToken);
        walker.Visit(tree.Root);
        return ValueTask.FromResult(walker.Found.ToImmutable());
    }

    /// <summary>What matters about a type here: how it compares with a character column.</summary>
    private enum TypeClass
    {
        Unknown,
        Character,
        NationalCharacter,
        Number,
        Date,
        Guid,
    }

    /// <summary>One column in a condition, and what is known about it.</summary>
    /// <param name="Token">Its name.</param>
    /// <param name="Qualifier">As written, normalised; null without one.</param>
    /// <param name="Definition">Type and nullability, where the connected catalogue has the table.</param>
    private sealed record Column(SyntaxToken Token, string? Qualifier, BoundColumn? Definition)
    {
        public string Name => ScopeBinder.Display(Token.Text);

        public TypeClass Type => ClassOf(Definition?.DataType);
    }

    private static TypeClass ClassOf(string? type) => type is null ? TypeClass.Unknown : new string([.. type.TakeWhile(char.IsAsciiLetterOrDigit)]).ToUpperInvariant() switch
    {
        "CHAR" or "VARCHAR" or "CHARACTER" => TypeClass.Character,
        "NCHAR" or "NVARCHAR" or "SYSNAME" => TypeClass.NationalCharacter,
        "INT" or "INTEGER" or "BIGINT" or "SMALLINT" or "TINYINT" or "BIT" or "DECIMAL" or "DEC" or "NUMERIC" or "MONEY" or "SMALLMONEY" or "FLOAT" or "REAL" => TypeClass.Number,
        "DATE" or "DATETIME" or "DATETIME2" or "SMALLDATETIME" or "DATETIMEOFFSET" or "TIME" => TypeClass.Date,
        "UNIQUEIDENTIFIER" => TypeClass.Guid,
        _ => TypeClass.Unknown,
    };

    private sealed class Walker(SyntaxTree tree, CatalogueSnapshot? catalogue, CancellationToken cancellationToken)
    {
        private static readonly FrozenSet<string> SystemSchemas = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "sys", "information_schema");

        private static readonly FrozenSet<string> DatePartFunctions = FrozenSet.Create(
            StringComparer.OrdinalIgnoreCase, "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "DATETRUNC", "DATE_BUCKET", "CONVERT", "TRY_CONVERT");

        /// <summary>Months, and what consists of months.</summary>
        private static readonly FrozenSet<string> UnevenDateParts = FrozenSet.Create(
            StringComparer.OrdinalIgnoreCase, "YEAR", "YY", "YYYY", "QUARTER", "QQ", "Q", "MONTH", "MM", "M");

        /// <summary><c>CONVERT</c> styles that give the time of day only, which no range of dates can.</summary>
        private static readonly FrozenSet<string> TimeStyles = FrozenSet.Create("8", "14", "108", "114");

        private readonly ScopeBinder _binder = new(tree, catalogue, exact: true);
        private readonly List<SyntaxNode> _path = [];
        private readonly Dictionary<SyntaxNode, List<SourceBinding>> _visible = new(ReferenceEqualityComparer.Instance);
        private Dictionary<string, TypeClass> _variables = [];

        public ImmutableArray<Diagnostic>.Builder Found { get; } = ImmutableArray.CreateBuilder<Diagnostic>();

        public void Visit(SyntaxNode node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _path.Add(node);
            if (node.Kind == SyntaxKind.Batch)
            {
                _variables = new Dictionary<string, TypeClass>(StringComparer.OrdinalIgnoreCase);
                foreach (var declaration in Declaration.In(node))
                {
                    _variables[declaration.Name.Text] = ClassOf(declaration.Type);
                }
            }
            else if (node.Kind is SyntaxKind.WhereClause or SyntaxKind.OnClause && node.Children.Length == 2 && node.Children[1] is SyntaxNode condition)
            {
                CheckCondition(condition.Kind == SyntaxKind.Expression ? condition.Children.AsSpan() : node.Children.AsSpan()[1..]);
            }

            foreach (var child in node.ChildNodes())
            {
                Visit(child);
            }

            _path.RemoveAt(_path.Count - 1);
        }

        // ───────────────────────────── conditions ─────────────────────────────

        /// <summary>Terms between <c>AND</c> and <c>OR</c>, not those of <c>BETWEEN … AND</c>. <c>CASE</c> is left alone.</summary>
        private void CheckCondition(ReadOnlySpan<SyntaxElement> condition)
        {
            var start = 0;
            var isBetween = false;
            for (var i = 0; i <= condition.Length; i++)
            {
                var word = i < condition.Length ? condition[i] as SyntaxToken : null;
                if (IsWord(word, "CASE"))
                {
                    return;
                }

                if (IsWord(word, "BETWEEN"))
                {
                    isBetween = true;
                }
                else if (isBetween && IsWord(word, "AND"))
                {
                    isBetween = false;
                }
                else if (i == condition.Length || IsWord(word, "AND") || IsWord(word, "OR"))
                {
                    CheckTerm(condition[start..i]);
                    start = i + 1;
                }
            }
        }

        private void CheckTerm(ReadOnlySpan<SyntaxElement> term)
        {
            if (term is [SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } group])
            {
                CheckCondition(Inside(group));
                return;
            }

            var at = -1;
            for (var i = 0; i < term.Length; i++)
            {
                if (term[i] is not SyntaxToken token)
                {
                    continue;
                }

                if (IsWord(token, "NOT"))
                {
                    return; // everything but a range: no index helps, however it is written
                }

                if (IsComparison(token))
                {
                    if (at >= 0)
                    {
                        return;
                    }

                    at = i;
                }
            }

            if (at <= 0 || at == term.Length - 1)
            {
                return;
            }

            var comparison = (SyntaxToken)term[at];
            var left = term[..at];
            var right = term[(at + 1)..];
            if (IsWord(comparison, "LIKE"))
            {
                CheckLike(left, right, comparison);
                return;
            }

            CheckCalculation(left, comparison, right);
            CheckConversion(left, right, comparison);
            if (comparison.Kind != SyntaxKind.KeywordToken)
            {
                CheckCalculation(right, comparison, left);
                CheckConversion(right, left, comparison);
            }
        }

        private static bool IsComparison(SyntaxToken token) =>
            token.Kind is SyntaxKind.EqualsToken or SyntaxKind.LessThanToken or SyntaxKind.LessThanEqualsToken or SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanEqualsToken
            || IsWord(token, "LIKE") || IsWord(token, "IN") || IsWord(token, "BETWEEN");

        // ───────────────────────────── LIKE ─────────────────────────────

        private void CheckLike(ReadOnlySpan<SyntaxElement> left, ReadOnlySpan<SyntaxElement> pattern, SyntaxToken comparison)
        {
            if (pattern[0] is SyntaxToken { Kind: SyntaxKind.StringLiteralToken } literal && StartsWithWildcard(Content(literal)))
            {
                if (ColumnIn(left) is { } column && !(pattern.Length == 1 && Content(literal).All(c => c == '%')))
                {
                    Report(PerformanceDiagnosticIds.LeadingWildcard, literal.Span, $"The pattern starts with a wildcard, so an index on '{column.Name}' does not narrow the search: every row is read.");
                }

                return; // no spelling of the left side changes that
            }

            CheckCalculation(left, comparison, pattern);
            CheckConversion(left, pattern, comparison);
        }

        private static bool StartsWithWildcard(string pattern) => pattern.StartsWith('%') || pattern.StartsWith('_') || pattern.StartsWith("[^", StringComparison.Ordinal);

        // ───────────────────────────── calculations ─────────────────────────────

        private void CheckCalculation(ReadOnlySpan<SyntaxElement> side, SyntaxToken comparison, ReadOnlySpan<SyntaxElement> value)
        {
            side = Unwrap(side);
            var (column, advice) = side is [SyntaxToken name, SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } arguments]
                ? OfFunction(name.Text.ToUpperInvariant(), Inside(arguments), comparison, value)
                : OfArithmetic(side);
            if (column is null || advice is null || ClassIsLarge(column) || !IsIndependentOf(value, column, null))
            {
                return;
            }

            // SQL Server drops ISNULL from a column that is never NULL.
            var condition = side[0] is SyntaxToken called && IsWord(called, "ISNULL") && column.Definition?.IsNullable is null ? $"If '{column.Name}' can be NULL, this" : "This";
            var span = TextSpan.FromBounds(side[0].Span.Start, side[^1].Span.End);
            Report(PerformanceDiagnosticIds.CalculationOnColumn, span, $"{condition} is calculated for every row, so no index on '{column.Name}' can be searched. {advice}");
        }

        /// <summary>The column a function is applied to, and how to do without. No advice, no finding.</summary>
        private (Column? Column, string? Advice) OfFunction(string function, ReadOnlySpan<SyntaxElement> arguments, SyntaxToken comparison, ReadOnlySpan<SyntaxElement> value)
        {
            if (function is "CAST" or "TRY_CAST")
            {
                var @as = IndexOf(arguments, "AS");
                return @as > 0 && @as + 1 < arguments.Length ? OfConversion(arguments[..@as], arguments[@as + 1], style: null) : default;
            }

            var commas = Commas(arguments);
            var first = Argument(arguments, commas, 0);
            var second = commas.Count > 0 ? Argument(arguments, commas, 1) : default;
            var third = commas.Count > 1 ? Argument(arguments, commas, 2) : default;
            if (first.Length == 0)
            {
                return default;
            }

            var isEquality = comparison.Kind == SyntaxKind.EqualsToken || IsWord(comparison, "IN");
            switch (function, commas.Count)
            {
                case ("CONVERT" or "TRY_CONVERT", 1 or 2):
                    return OfConversion(second, first[0], third is [SyntaxToken { Kind: SyntaxKind.NumericLiteralToken } style] ? style.Text : null);

                case ("YEAR", 0):
                    return Advise(first, YearRange);

                case ("DATEPART", 1) when first is [SyntaxToken part] && (IsWord(part, "year") || IsWord(part, "yy") || IsWord(part, "yyyy")):
                    return Advise(second, YearRange);

                case ("EOMONTH", _):
                    return Advise(first, PeriodRange);

                case ("FORMAT", _) when second is [SyntaxToken { Kind: SyntaxKind.StringLiteralToken } format] && Content(format).Contains("yy", StringComparison.Ordinal):
                    return Advise(first, PeriodRange);

                case ("DATETRUNC", 1):
                    return Advise(second, PeriodRange);

                case ("DATEADD", 2):
                    var isUneven = first is [SyntaxToken unit] && UnevenDateParts.Contains(unit.Text);
                    return IsConstant(second)
                        ? Advise(third, c => $"Move the DATEADD to the other side, with the opposite sign, and compare '{c}' itself.{(isUneven ? " Months differ in length, so check the last days of a month." : string.Empty)}")
                        : default;

                case ("DATEDIFF" or "DATEDIFF_BIG", 2):
                    var isSecond = ColumnIn(second) is not null;
                    var dated = isSecond ? second : third;
                    var other = isSecond ? third : second;
                    return ColumnIn(dated) is { } start && IsIndependentOf(other, start, null)
                        ? Advise(dated, c => $"Compare '{c}' itself with a date calculated once by DATEADD. {function} counts the boundaries it crosses, so check the first and the last day.")
                        : default;

                case ("UPPER" or "LOWER", 0) when catalogue is not { IsCaseSensitive: true }:
                    return Advise(first, c => catalogue is null
                        ? $"Compare '{c}' itself, unless its collation is case-sensitive: otherwise {function} changes nothing."
                        : $"Compare '{c}' itself: this database ignores case, so {function} changes nothing unless the column has a collation of its own.");

                case ("RTRIM", 0) when isEquality:
                    return Advise(first, c => $"Compare '{c}' itself: a comparison ignores trailing spaces.");

                case ("LEFT", 1) when isEquality && IsPrefix(second, value):
                    return Advise(first, PrefixPattern);

                case ("SUBSTRING", 2) when isEquality && second is [SyntaxToken { Text: "1" }] && IsPrefix(third, value):
                    return Advise(first, PrefixPattern);

                case ("CHARINDEX", 1) when comparison.Kind == SyntaxKind.EqualsToken && value is [SyntaxToken { Text: "1" }] && IsConstant(first):
                    return Advise(second, PrefixPattern);

                case ("ISNULL", 1) or ("COALESCE", 1) when IsConstant(second) && ColumnIn(first) is { } nullable:
                    if (nullable.Definition?.IsNullable == false)
                    {
                        return function == "ISNULL" ? default : (nullable, $"Compare '{nullable.Name}' itself: it is never NULL."); // SQL Server drops the ISNULL itself
                    }

                    return (nullable, $"Compare '{nullable.Name}' itself, and add OR {nullable.Token.Text} IS NULL if rows without a value should count.");
            }

            return default;

            static string YearRange(string c) => $"Compare '{c}' itself with a range: from 1 January, and before 1 January of the next year.";
            static string PrefixPattern(string c) => $"Compare '{c}' itself: LIKE 'abc%' finds what starts with abc.";
        }

        private static string PeriodRange(string c) => $"Compare '{c}' itself with a range: from the start of the period, and before the start of the next.";

        private (Column? Column, string? Advice) Advise(ReadOnlySpan<SyntaxElement> argument, Func<string, string> advice) =>
            ColumnIn(argument) is { } column ? (column, advice(column.Name)) : default;

        /// <summary>
        /// Conversion to text, of a date or of what is known not to be text already. SQL Server sees through most others:
        /// <c>CAST(x AS date)</c> of a <c>datetime</c> is searched, though that of a <c>datetimeoffset</c> is not.
        /// </summary>
        private (Column? Column, string? Advice) OfConversion(ReadOnlySpan<SyntaxElement> converted, SyntaxElement target, string? style)
        {
            if (target is not SyntaxToken type || ColumnIn(converted) is not { } column || (style is not null && TimeStyles.Contains(style)))
            {
                return default;
            }

            var isText = ClassOf(type.Text) is TypeClass.Character or TypeClass.NationalCharacter;
            return column.Type switch
            {
                TypeClass.Date when isText || (IsWord(type, "date") && column.Definition!.DataType!.StartsWith("datetimeoffset", StringComparison.OrdinalIgnoreCase)) => (column, PeriodRange(column.Name)),
                TypeClass.Unknown when isText && style?.Length > 1 => // one digit may be the style of a number
                    (column, PeriodRange(column.Name)),
                TypeClass.Number when isText => (column, $"Compare '{column.Name}' itself with a number."),
                TypeClass.Guid when isText => (column, $"Compare '{column.Name}' itself: SQL Server converts the other side."),
                _ => default,
            };
        }

        /// <summary>
        /// <c>x + 1</c>, <c>2 * x</c>. Not division, which rounds; not text; not <c>x + 0</c>, which somebody wrote to keep
        /// the index out.
        /// </summary>
        private (Column? Column, string? Advice) OfArithmetic(ReadOnlySpan<SyntaxElement> side)
        {
            foreach (var element in side)
            {
                if (element is SyntaxToken token && !IsPartOfASum(token))
                {
                    return default;
                }
            }

            for (var i = 1; i < side.Length - 1; i++)
            {
                if (side[i] is not SyntaxToken { Kind: SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.AsteriskToken })
                {
                    continue;
                }

                var before = side[..i];
                var after = side[(i + 1)..];
                var head = ColumnIn(before);
                var column = head ?? ColumnIn(after);
                var rest = head is null ? before : after;
                if (column is null)
                {
                    continue;
                }

                if (!IsConstant(rest) || rest is [SyntaxToken { Text: "0" }] || !IsCalculable(column, side))
                {
                    return default;
                }

                return (column, Contains(side, SyntaxKind.AsteriskToken)
                    ? $"Move the calculation to the other side and compare '{column.Name}' itself. Divide by a decimal, such as 2.0: whole numbers are rounded."
                    : $"Move the calculation to the other side and compare '{column.Name}' itself.");
            }

            return default;
        }

        private static bool IsPartOfASum(SyntaxToken token) =>
            token.Kind is SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.AsteriskToken or SyntaxKind.DotToken
                or SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.NumericLiteralToken or SyntaxKind.VariableToken;

        /// <summary>Numbers or dates, not text joined with <c>+</c>. When nothing tells, it may be text.</summary>
        private bool IsCalculable(Column column, ReadOnlySpan<SyntaxElement> sum)
        {
            var isCalculable = column.Type is TypeClass.Number or TypeClass.Date;
            foreach (var element in sum)
            {
                if (element is not SyntaxToken token)
                {
                    continue;
                }

                var type = token.Kind is SyntaxKind.VariableToken or SyntaxKind.NumericLiteralToken ? ClassOfValue([token]) : TypeClass.Unknown;
                if (type is TypeClass.Character or TypeClass.NationalCharacter)
                {
                    return false;
                }

                isCalculable |= type is TypeClass.Number or TypeClass.Date || token.Kind is SyntaxKind.MinusToken or SyntaxKind.AsteriskToken;
            }

            return isCalculable && column.Type is not (TypeClass.Character or TypeClass.NationalCharacter);
        }

        private static bool Contains(ReadOnlySpan<SyntaxElement> elements, SyntaxKind kind)
        {
            foreach (var element in elements)
            {
                if (element is SyntaxToken token && token.Kind == kind)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Whether <c>LEFT(x, n) = value</c> asks for a prefix: the text is as long as <c>n</c>, or not known.</summary>
        private static bool IsPrefix(ReadOnlySpan<SyntaxElement> length, ReadOnlySpan<SyntaxElement> value)
        {
            if (length is not [SyntaxToken { Kind: SyntaxKind.NumericLiteralToken } number])
            {
                return false;
            }

            var values = value is [SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } list] ? Inside(list) : value;
            foreach (var element in values)
            {
                if (element is SyntaxToken { Kind: SyntaxKind.StringLiteralToken } text && Content(text).Length.ToString(CultureInfo.InvariantCulture) != number.Text)
                {
                    return false;
                }
            }

            return true;
        }

        // ───────────────────────────── conversions ─────────────────────────────

        /// <summary>
        /// Two types meet in a comparison and the one of lower precedence is converted. Text has the lowest, so a text
        /// column compared with a number or a date is converted row by row. In the other direction the value is converted,
        /// once. <c>varchar</c> with <c>nvarchar</c> matters under the <c>SQL_</c> collations only, which order the two
        /// differently.
        /// </summary>
        private void CheckConversion(ReadOnlySpan<SyntaxElement> side, ReadOnlySpan<SyntaxElement> value, SyntaxToken comparison)
        {
            if (ColumnIn(side) is not { Type: not TypeClass.Unknown } column || ClassIsLarge(column))
            {
                return;
            }

            if (column.Type is not (TypeClass.Character or TypeClass.NationalCharacter))
            {
                if (IsWord(comparison, "LIKE"))
                {
                    Report(PerformanceDiagnosticIds.ConvertedColumn, column.Token.Span, $"'{column.Name}' is {column.Definition!.DataType}, and LIKE converts it to text in every row, so no index on it can be searched. Compare it with a value or a range.", DiagnosticSeverity.Warning);
                }

                return;
            }

            value = value is [SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } list] && IsWord(comparison, "IN") ? Inside(list) : value;
            var start = 0;
            for (var i = 0; i <= value.Length; i++)
            {
                if (i < value.Length && !(value[i] is SyntaxToken token && (token.Kind == SyntaxKind.CommaToken || IsWord(token, "AND") || IsWord(token, "ESCAPE"))))
                {
                    continue;
                }

                if (Explain(column, value[start..i], IsWord(comparison, "LIKE")) is { } explanation)
                {
                    Report(PerformanceDiagnosticIds.ConvertedColumn, TextSpan.FromBounds(value[start].Span.Start, value[i - 1].Span.End), explanation, DiagnosticSeverity.Warning);
                    return;
                }

                start = i + 1;
            }
        }

        private string? Explain(Column column, ReadOnlySpan<SyntaxElement> value, bool isPattern)
        {
            var other = ClassOfValue(value);
            var isNational = other == TypeClass.NationalCharacter;
            if (other is TypeClass.Unknown or TypeClass.Character
                || (isPattern && !isNational) // LIKE makes text of its pattern
                || (isNational && (column.Type != TypeClass.Character || catalogue?.Collation?.StartsWith("SQL_", StringComparison.OrdinalIgnoreCase) != true)))
            {
                return null;
            }

            var type = column.Definition!.DataType;
            var kind = other switch
            {
                TypeClass.Number => "a number",
                TypeClass.Date => "a date",
                TypeClass.Guid => "a uniqueidentifier",
                _ => "nvarchar text",
            };
            var remedy = value switch
            {
                [SyntaxToken { Kind: SyntaxKind.NumericLiteralToken } number] => $"Write '{number.Text}'.",
                [SyntaxToken { Kind: SyntaxKind.StringLiteralToken } text] => text.Text.All(char.IsAscii) ? $"Write {text.Text[1..]}." : $"Convert the text to {type}.",
                [SyntaxToken { Kind: SyntaxKind.VariableToken } variable] => $"Declare {variable.Text} as {type}.",
                _ when ColumnIn(value) is { } joined => $"Convert '{joined.Name}' to {type}, or give both columns the same type.",
                _ => $"Convert the value to {type}.",
            };
            var failure = isNational ? string.Empty : $", and a row that holds no such value can stop the query";
            return $"'{column.Name}' is {type} and is compared with {kind}, so SQL Server converts it in every row: no index on it can be searched{failure}. {remedy}";
        }

        private TypeClass ClassOfValue(ReadOnlySpan<SyntaxElement> value) => value switch
        {
            [SyntaxToken { Kind: SyntaxKind.NumericLiteralToken }] or [SyntaxToken { Kind: SyntaxKind.MinusToken }, SyntaxToken { Kind: SyntaxKind.NumericLiteralToken }] => TypeClass.Number,
            [SyntaxToken { Kind: SyntaxKind.StringLiteralToken } text] => text.Text[0] is 'N' or 'n' ? TypeClass.NationalCharacter : TypeClass.Character,
            [SyntaxToken { Kind: SyntaxKind.VariableToken } variable] => _variables.GetValueOrDefault(variable.Text),
            _ => ColumnIn(value)?.Type ?? TypeClass.Unknown,
        };

        /// <summary><c>varchar(max)</c> and the like cannot be the key of an index.</summary>
        private static bool ClassIsLarge(Column column) => column.Definition?.DataType?.Contains("(max)", StringComparison.OrdinalIgnoreCase) == true;

        // ───────────────────────────── columns ─────────────────────────────

        /// <summary>
        /// The column that <paramref name="elements"/> consist of. None for a temp table, table variable, derived table,
        /// CTE or system view: they rarely have an index of the author's.
        /// </summary>
        private Column? ColumnIn(ReadOnlySpan<SyntaxElement> elements)
        {
            elements = Unwrap(elements);
            if (elements.Length is 0 or 2 or 4 or 6 or > 7)
            {
                return null;
            }

            for (var i = 0; i < elements.Length; i++)
            {
                if (elements[i] is not SyntaxToken token || (i % 2 == 0 ? !IsName(token) : token.Kind != SyntaxKind.DotToken))
                {
                    return null;
                }
            }

            var name = (SyntaxToken)elements[^1];
            var written = ScopeBinder.Display(name.Text);
            var qualifier = elements.Length > 1 ? CompletionContextResolver.Normalize(((SyntaxToken)elements[^3]).Text) : null;
            var sources = VisibleSources();
            if (qualifier is not null)
            {
                return sources.FirstOrDefault(s => s.ExposedName.Equals(qualifier, StringComparison.OrdinalIgnoreCase)) is { } source ? Bind(source) : null;
            }

            if (!sources.Any(IsTable))
            {
                return null; // before binding any: that searches the script for definitions
            }

            // Whose column it is may be unknown. It is one of a table when there is nothing else here.
            var owners = sources.Where(s => Definition(s) is not null).ToList();
            return owners.Count == 1 && sources.All(s => s == owners[0] || _binder.ColumnsOf(s) is not null) ? Bind(owners[0])
                : sources.Count > 0 && sources.All(IsTable) ? new Column(name, null, null)
                : null;

            Column? Bind(SourceBinding source) =>
                IsTable(source) ? new Column(name, qualifier, Definition(source)) : null;

            BoundColumn? Definition(SourceBinding source) =>
                _binder.ColumnsOf(source)?.FirstOrDefault(c => c.Name.Equals(written, StringComparison.OrdinalIgnoreCase));
        }

        private bool IsTable(SourceBinding source)
        {
            if (!source.Descriptor.StartsWith("name:", StringComparison.Ordinal))
            {
                return false;
            }

            var parts = source.Descriptor["name:".Length..].Split('.');
            return parts[^1].Length > 0 && parts[^1][0] != '#'
                && !(parts.Length > 1 && SystemSchemas.Contains(parts[^2]))
                && !(parts.Length == 1 && _binder.CteNamesAt(source.Span.Start).Contains(parts[0], StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>No column at all: the value is the same for every row.</summary>
        private static bool IsConstant(ReadOnlySpan<SyntaxElement> value) => value.Length > 0 && IsIndependentOf(value, null, null);

        /// <summary>
        /// Whether a value can be calculated without the row that <paramref name="column"/> is in, so that it can stand
        /// alone on its side. Columns of another source can; a subquery is taken not to.
        /// </summary>
        private static bool IsIndependentOf(ReadOnlySpan<SyntaxElement> value, Column? column, string? function)
        {
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] is SyntaxNode node)
                {
                    var name = i > 0 && value[i - 1] is SyntaxToken { Kind: SyntaxKind.IdentifierToken or SyntaxKind.KeywordToken } called ? called.Text : null;
                    if (node.Kind != SyntaxKind.ParenthesizedExpression || !IsIndependentOf(Inside(node), column, name))
                    {
                        return false;
                    }

                    continue;
                }

                var token = (SyntaxToken)value[i];
                var next = i + 1 < value.Length ? value[i + 1] : null;
                var previous = i > 0 ? value[i - 1] as SyntaxToken : null;
                if (!IsName(token) || next is SyntaxNode or SyntaxToken { Kind: SyntaxKind.DotToken } // a function, a qualifier
                    || IsWord(previous, "AS") || IsWord(previous, "COLLATE")
                    || (i == 0 && function is not null && DatePartFunctions.Contains(function)))
                {
                    continue;
                }

                var qualifier = previous?.Kind == SyntaxKind.DotToken && value[i - 2] is SyntaxToken q ? CompletionContextResolver.Normalize(q.Text) : null;
                if (column?.Qualifier is null || qualifier is null || qualifier.Equals(column.Qualifier, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Sources visible in the innermost scope on the path (memoised per scope), outer blocks included.</summary>
        private List<SourceBinding> VisibleSources()
        {
            var index = _path.FindLastIndex(n => CompletionContextResolver.IsScope(n.Kind));
            if (index < 0)
            {
                return [];
            }

            var scope = _path[index];
            if (!_visible.TryGetValue(scope, out var visible))
            {
                visible = ScopeBinder.VisibleSources(CompletionContextResolver.ScopeSources(scope), Enumerable.Range(0, index).Select(i => _path[index - 1 - i]));
                _visible[scope] = visible;
            }

            return visible;
        }

        // ───────────────────────────── helpers ─────────────────────────────

        private void Report(string id, TextSpan span, string message, DiagnosticSeverity severity = DiagnosticSeverity.Information) =>
            Found.Add(new Diagnostic(id, severity, span, message));

        /// <summary>What stands between the parentheses.</summary>
        private static ReadOnlySpan<SyntaxElement> Inside(SyntaxNode group) =>
            group.Children.Length > 2 && group.LastToken.Kind == SyntaxKind.CloseParenToken ? group.Children.AsSpan()[1..^1] : [];

        private static ReadOnlySpan<SyntaxElement> Unwrap(ReadOnlySpan<SyntaxElement> elements)
        {
            while (elements is [SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } group])
            {
                elements = Inside(group);
            }

            return elements;
        }

        private static List<int> Commas(ReadOnlySpan<SyntaxElement> elements)
        {
            var commas = new List<int>();
            for (var i = 0; i < elements.Length; i++)
            {
                if (elements[i] is SyntaxToken { Kind: SyntaxKind.CommaToken })
                {
                    commas.Add(i);
                }
            }

            return commas;
        }

        private static ReadOnlySpan<SyntaxElement> Argument(ReadOnlySpan<SyntaxElement> arguments, List<int> commas, int index) =>
            arguments[(index == 0 ? 0 : commas[index - 1] + 1)..(index < commas.Count ? commas[index] : arguments.Length)];

        private static int IndexOf(ReadOnlySpan<SyntaxElement> elements, string word)
        {
            for (var i = 0; i < elements.Length; i++)
            {
                if (IsWord(elements[i] as SyntaxToken, word))
                {
                    return i;
                }
            }

            return -1;
        }

        private static string Content(SyntaxToken literal)
        {
            var text = literal.Text.AsSpan(literal.Text[0] is 'N' or 'n' ? 1 : 0);
            return (text.Length >= 2 ? text[1..^1] : default).ToString().Replace("''", "'", StringComparison.Ordinal);
        }

        private static bool IsName(SyntaxToken token) => token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken;

        private static bool IsWord(SyntaxToken? token, string word) =>
            token?.Kind is SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);
    }
}
