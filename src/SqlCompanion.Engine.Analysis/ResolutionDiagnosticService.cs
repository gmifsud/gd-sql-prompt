using System.Collections.Frozen;
using System.Collections.Immutable;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>Stable identifiers of name-resolution diagnostics (ANA-002).</summary>
public static class ResolutionDiagnosticIds
{
    /// <summary>A table or view name that the connection's catalogue does not contain.</summary>
    public const string UnresolvedObject = "SQLC0201";

    /// <summary><c>alias.column</c> where the source behind the alias is known exactly and has no such column.</summary>
    public const string UnresolvedColumn = "SQLC0202";

    /// <summary>An unqualified column name that no source in scope has, when every source's columns are known exactly.</summary>
    public const string UnresolvedUnqualifiedColumn = "SQLC0203";
}

/// <summary>
/// ANA-002: unresolved objects and columns, reported only where the metadata is sufficient — a warning on valid SQL
/// costs more trust than a missed one, so every rule prefers silence to a guess.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Objects</b> (<see cref="ResolutionDiagnosticIds.UnresolvedObject"/>): table sources in <c>FROM</c>,
/// <c>JOIN</c>, DML targets and <c>MERGE … USING</c>, checked against the catalogue (an objects-only snapshot is
/// enough). Not checked: a name ending in a dot (still being typed), CTEs in scope, temp tables, table variables, <c>inserted</c>/<c>deleted</c>, the <c>sys</c>
/// and <c>INFORMATION_SCHEMA</c> schemas and <c>sys…</c> names, other databases and linked servers, a DML target that
/// names an alias, names the document creates or alters, and every object when the document contains <c>USE</c>
/// (statements may run against another database).</item>
/// <item><b>Columns</b> (<see cref="ResolutionDiagnosticIds.UnresolvedColumn"/>): qualified references
/// <c>alias.column</c> whose alias resolves to a visible source with an exactly known column set (binder exact mode:
/// complete catalogue, or a CTE, derived table, table variable or temp table whose every column is known).
/// Unqualified names are not checked: the parser does not yet tell a column from a date part (<c>DATEADD(day, …)</c>)
/// or a type name (<c>CAST(x AS int)</c>). Method calls (<c>x.value(…)</c>), longer chains and <c>$</c> pseudo-columns
/// are skipped, as is a qualifier no visible source exposes (a schema, <c>inserted</c> in <c>OUTPUT</c>).</item>
/// </list>
/// Without a catalogue, or with one read from the local store and not yet confirmed by the server, only
/// document-declared sources are checked. Comparison is case-insensitive (lenient under a
/// case-sensitive collation). Reads the shared syntax tree: no parse of its own.
/// </remarks>
public sealed class ResolutionDiagnosticService(ICatalogueSource catalogues) : IDiagnosticService
{
    private static readonly FrozenSet<string> PseudoTables = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "inserted", "deleted");

    private static readonly FrozenSet<string> SystemSchemas = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "sys", "information_schema");

    /// <summary>Clauses whose bare names are column references.</summary>
    private static readonly FrozenSet<SyntaxKind> ColumnClauses = FrozenSet.Create(
        SyntaxKind.SelectClause, SyntaxKind.WhereClause, SyntaxKind.OnClause, SyntaxKind.GroupByClause, SyntaxKind.HavingClause,
        SyntaxKind.OrderByClause, SyntaxKind.SetClause);

    /// <summary>Contexts whose names are not (only) columns: table sources and their hints, VALUES, OUTPUT, INTO, TOP, …</summary>
    private static readonly FrozenSet<SyntaxKind> NonColumnContexts = FrozenSet.Create(
        SyntaxKind.NamedTableSource, SyntaxKind.DerivedTableSource, SyntaxKind.FunctionTableSource, SyntaxKind.VariableTableSource,
        SyntaxKind.ParenthesizedTableSource, SyntaxKind.DmlTarget, SyntaxKind.ValuesClause, SyntaxKind.OutputClause,
        SyntaxKind.InsertColumnList, SyntaxKind.IntoClause, SyntaxKind.TopClause, SyntaxKind.OffsetClause, SyntaxKind.ForClause,
        SyntaxKind.OptionClause, SyntaxKind.MergeUsingClause, SyntaxKind.MergeWhenClause, SyntaxKind.CommonTableExpression,
        SyntaxKind.WithClause);

    /// <summary>Syntax words the lexer reads as names (window frames, AT TIME ZONE, NEXT VALUE FOR, TRIM, GROUPING SETS, …).</summary>
    private static readonly FrozenSet<string> SyntaxWords = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "ROWS", "ROW", "RANGE", "UNBOUNDED", "PRECEDING", "FOLLOWING", "PARTITION", "WINDOW", "AT", "TIME", "ZONE", "NEXT", "VALUE",
        "WITHIN", "IGNORE", "RESPECT", "NULLS", "FIRST", "LAST", "ONLY", "MAX", "LEADING", "TRAILING", "BOTH", "GROUPING", "SETS",
        "CUBE", "ROLLUP", "TARGET", "SOURCE", "MATCHED", "JSON", "OBJECT", "ARRAY", "SCALAR", "TIES");

    /// <summary>A name after these keywords is not a column: an alias or type (AS), a collation, a sequence (FOR), a cursor (OF), a window (OVER).</summary>
    private static readonly FrozenSet<string> NameIntroducers = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "AS", "COLLATE", "FOR", "OF", "OVER");

    /// <summary>Keywords that end an operand, so a following name is an alias (<c>CASE … END Total</c>).</summary>
    private static readonly FrozenSet<string> OperandEndingKeywords = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase, "END", "NULL", "CURRENT_TIMESTAMP", "CURRENT_USER", "SESSION_USER", "SYSTEM_USER", "USER");

    /// <summary>Functions whose first argument is a date part or a type, not a column.</summary>
    private static readonly FrozenSet<string> FirstArgumentIsNotAColumn = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "DATETRUNC", "DATE_BUCKET", "CONVERT", "TRY_CONVERT", "IDENTITY");

    /// <summary>Functions whose arguments are not column references (graph patterns).</summary>
    private static readonly FrozenSet<string> NoColumnArguments = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "MATCH");

    public ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var tree = SyntaxTree.ParseShared(document.Text);
        // An unverified (stored) snapshot may predate a CREATE TABLE: never claim a name is missing on its evidence.
        var catalogue = ContainsUse(tree) ? null : catalogues.GetCatalogue(document.Uri);
        catalogue = catalogue is { IsVerified: true } ? catalogue : null;
        var walker = new Walker(tree, catalogue, cancellationToken);
        walker.Visit(tree.Root);
        return ValueTask.FromResult(walker.Found.ToImmutable());
    }

    internal static bool ContainsUse(SyntaxTree tree) =>
        tree.Root.DescendantNodes().Any(n => n.Kind == SyntaxKind.SimpleStatement && n.FirstToken.Text.Equals("USE", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Names as the database spells them (FMT-002, <c>asDefined</c>): each table, view and column reference that resolves
    /// to one catalogue definition, by token position, quoted as in the document. Empty without a verified catalogue and
    /// after a <c>USE</c> (as for diagnostics), and under a case-sensitive collation, where a name that resolves is
    /// already spelled that way. Queries with <c>FOR XML</c> or <c>FOR JSON</c> are left out: they return the spelling as data.
    /// </summary>
    public IReadOnlyDictionary<int, string> DefinedNames(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var tree = SyntaxTree.ParseShared(document.Text);
        var names = new Dictionary<int, string>();
        if (!ContainsUse(tree) && catalogues.GetCatalogue(document.Uri) is { IsVerified: true, IsCaseSensitive: false } catalogue)
        {
            new Walker(tree, catalogue, cancellationToken, names).Visit(tree.Root);
        }

        return names;
    }

    /// <param name="tree">The document.</param>
    /// <param name="catalogue">The connection's catalogue.</param>
    /// <param name="cancellationToken">Stops the walk.</param>
    /// <param name="definedNames">Receives the definition's spelling of every reference that resolves; null to only diagnose.</param>
    private sealed class Walker(SyntaxTree tree, CatalogueSnapshot? catalogue, CancellationToken cancellationToken, Dictionary<int, string>? definedNames = null)
    {
        private readonly ScopeBinder _binder = new(tree, catalogue, exact: true);
        private readonly List<SyntaxNode> _path = [];
        private readonly Dictionary<SyntaxNode, List<SourceBinding>> _visible = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SyntaxNode, HashSet<SyntaxToken>> _aliases = new(ReferenceEqualityComparer.Instance);

        public ImmutableArray<Diagnostic>.Builder Found { get; } = ImmutableArray.CreateBuilder<Diagnostic>();

        public void Visit(SyntaxNode node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (definedNames is not null && ReturnsNamesAsData(node))
            {
                return;
            }

            _path.Add(node);
            if (node.Kind == SyntaxKind.NamedTableSource && catalogue is not null)
            {
                CheckObject(node);
            }

            if (node.Kind == SyntaxKind.InsertColumnList && definedNames is not null)
            {
                DefineInsertColumns(node);
            }

            if (node.Kind is SyntaxKind.Expression or SyntaxKind.ParenthesizedExpression)
            {
                CheckQualifiedColumns(node);
                CheckUnqualifiedColumns(node);
            }

            foreach (var child in node.ChildNodes())
            {
                Visit(child);
            }

            _path.RemoveAt(_path.Count - 1);
        }

        // ───────────────────────────── objects ─────────────────────────────

        private void CheckObject(SyntaxNode source)
        {
            if (source.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.MultipartName) is not { } name)
            {
                return;
            }

            if (name.ChildTokens().LastOrDefault() is { Kind: SyntaxKind.DotToken })
            {
                return; // `FROM dbo.▌`: still being typed, not a name to resolve
            }

            var parts = CompletionContextResolver.NameParts(name);
            if (parts.Count == 0 || parts.Count > 3 || parts[^1].Length == 0 || parts[^1][0] is '#' or '@')
            {
                return;
            }

            if (parts.Count == 3 && !string.Equals(parts[0], catalogue!.Connection.Database, StringComparison.OrdinalIgnoreCase))
            {
                return; // another database: not this catalogue
            }

            var last = parts[^1];
            var schema = parts.Count >= 2 ? parts[^2] : string.Empty;
            if (SystemSchemas.Contains(schema) || last.StartsWith("sys", StringComparison.OrdinalIgnoreCase)
                || _binder.IsDefinedInDocument(last))
            {
                return;
            }

            if (parts.Count == 1 && (PseudoTables.Contains(last) || IsCteInScope(last, source.Span.Start) || NamesAnAlias(source, last)))
            {
                return;
            }

            if (SchemaCompletionService.Lookup(catalogue!, "name:" + string.Join('.', parts)) is { } item)
            {
                DefineObject(name, item);
            }
            else
            {
                var written = Written(name);
                Found.Add(new Diagnostic(ResolutionDiagnosticIds.UnresolvedObject, DiagnosticSeverity.Warning, name.Span, $"Invalid object name '{written}'.")
                {
                    Fix = ObjectFix(name, schema, last, source.Span.Start, parts.Count == 1),
                });
            }
        }

        private bool IsCteInScope(string name, int position) => CtesInScope(position).Contains(name, StringComparer.OrdinalIgnoreCase);

        /// <summary>CTEs visible here: each <c>WITH</c> on the path, up to the CTE containing the position (recursion).</summary>
        private IEnumerable<string> CtesInScope(int position)
        {
            foreach (var node in _path)
            {
                if (node.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.WithClause) is not { } with)
                {
                    continue;
                }

                foreach (var cte in with.ChildNodes().Where(n => n.Kind == SyntaxKind.CommonTableExpression))
                {
                    yield return ScopeBinder.Display(cte.FirstToken.Text);
                    if (cte.Span.Start <= position && position <= cte.Span.End)
                    {
                        break;
                    }
                }
            }
        }

        /// <summary><c>UPDATE c … FROM dbo.Customer AS c</c>: a one-part DML target naming one of the statement's sources.</summary>
        private bool NamesAnAlias(SyntaxNode source, string name)
        {
            if (_path.Count < 2 || _path[^2].Kind != SyntaxKind.DmlTarget || InnermostScope() is not { } scope)
            {
                return false;
            }

            return CompletionContextResolver.ScopeSources(scope).Any(s => s.Span != source.Span && string.Equals(s.ExposedName, name, StringComparison.OrdinalIgnoreCase));
        }

        // ───────────────────────────── columns ─────────────────────────────

        private void CheckQualifiedColumns(SyntaxNode expression)
        {
            var children = expression.Children;
            for (var i = 0; i + 2 < children.Length; i++)
            {
                if (children[i] is not SyntaxToken qualifier || !IsName(qualifier)
                    || children[i + 1] is not SyntaxToken { Kind: SyntaxKind.DotToken }
                    || children[i + 2] is not SyntaxToken column || !IsName(column))
                {
                    continue;
                }

                var before = i > 0 ? children[i - 1] : null;
                var after = i + 3 < children.Length ? children[i + 3] : null;
                var isLongerChain = before is SyntaxToken { Kind: SyntaxKind.DotToken or SyntaxKind.ColonColonToken }
                    || after is SyntaxToken { Kind: SyntaxKind.DotToken or SyntaxKind.OpenParenToken }
                    || after is SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression }; // x.value(…), dbo.fn(…)
                var columnName = ScopeBinder.Display(column.Text);
                if (isLongerChain || columnName.StartsWith('$'))
                {
                    continue;
                }

                CheckColumn(qualifier, column, columnName);
            }
        }

        private void CheckColumn(SyntaxToken qualifier, SyntaxToken column, string columnName)
        {
            var exposed = CompletionContextResolver.Normalize(qualifier.Text);
            var source = VisibleSources().FirstOrDefault(s => string.Equals(s.ExposedName, exposed, StringComparison.OrdinalIgnoreCase));
            if (source is null || _binder.ColumnsOf(source) is not { } columns)
            {
                return; // not an alias in scope, or its shape is not known exactly
            }

            if (columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase)) is { } definition)
            {
                if (definedNames is not null && _binder.CatalogueObjectOf(source) is var (table, isAliased))
                {
                    Define(column, definition.Name);
                    if (!isAliased)
                    {
                        Define(qualifier, table.Name); // FROM dbo.Customer WHERE customer.Id = 1
                    }
                }
            }
            else
            {
                Found.Add(new Diagnostic(
                    ResolutionDiagnosticIds.UnresolvedColumn,
                    DiagnosticSeverity.Warning,
                    column.Span,
                    $"Invalid column name '{columnName}': '{ScopeBinder.Display(qualifier.Text)}' has no such column.")
                {
                    Fix = NameFix(column, NameSuggestion.Nearest(columnName, columns.Select(c => c.Name))),
                });
            }
        }

        // ───────────────────────────── unqualified columns ─────────────────────────────

        /// <summary>
        /// A bare name in a column clause is reported when every source visible there has an exactly known column set
        /// and none has it. The parser does not mark column references, so a name is a candidate only when nothing
        /// says otherwise: see <see cref="IsColumnCandidate"/>.
        /// </summary>
        private void CheckUnqualifiedColumns(SyntaxNode node)
        {
            if (ColumnClause() is not { } clause || IsInsideApply())
            {
                return; // not a column context, or an APPLY body that may see sources the binder does not give it
            }

            var children = node.Children;
            for (var i = 0; i < children.Length; i++)
            {
                if (children[i] is SyntaxToken token && IsName(token) && IsColumnCandidate(node, i, clause))
                {
                    CheckUnqualified(token, clause);
                }
            }
        }

        private void CheckUnqualified(SyntaxToken token, SyntaxNode clause)
        {
            var name = ScopeBinder.Display(token.Text);
            var visible = VisibleSources();
            if (visible.Count == 0 || !AllVisibleSourcesBound())
            {
                return; // SELECT without FROM, no scope, or a source (unaliased function, PIVOT) whose columns are unknown
            }

            var columnSets = visible.Select(_binder.ColumnsOf).ToList();
            if (columnSets.Any(c => c is null))
            {
                return; // a source of unknown shape could have it
            }

            if (columnSets.Any(c => c!.Any(column => string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))))
            {
                if (definedNames is not null)
                {
                    DefineUnqualified(token, name, visible);
                }

                return;
            }

            if (clause.Kind == SyntaxKind.OrderByClause && SelectListNames(clause).Contains(name))
            {
                return; // ORDER BY may name a select-list alias
            }

            Found.Add(new Diagnostic(
                ResolutionDiagnosticIds.UnresolvedUnqualifiedColumn,
                DiagnosticSeverity.Warning,
                token.Span,
                $"Invalid column name '{name}': no table in scope has it.")
            {
                Fix = UnqualifiedColumnFix(token, name, columnSets!),
            });
        }

        // ───────────────────────────── fixes (ANA-009): the nearest known name ─────────────────────────────

        /// <summary>A guess, never certain: the name may be right and its object still to be created.</summary>
        private static DiagnosticFix? NameFix(SyntaxToken token, string? name, string? schema = null)
        {
            if (name is null)
            {
                return null;
            }

            var text = (schema is null ? string.Empty : SchemaCompletionService.Quote(schema) + ".") + Spelled(token, name);
            return new DiagnosticFix($"Change to '{text}'", new TextEdit(token.Span, text), IsCertain: false);
        }

        private static DiagnosticFix? UnqualifiedColumnFix(SyntaxToken token, string name, List<IReadOnlyList<BoundColumn>?> columnSets)
        {
            var nearest = NameSuggestion.Nearest(name, columnSets.SelectMany(c => c!).Select(c => c.Name));
            return nearest is not null && columnSets.Count(c => c!.Any(column => column.Name.Equals(nearest, StringComparison.OrdinalIgnoreCase))) == 1
                ? NameFix(token, nearest)
                : null; // it would be ambiguous
        }

        /// <summary>
        /// One change: a misspelt name, a misspelt schema, or a missing or wrong schema for a name that only one schema has.
        /// </summary>
        private DiagnosticFix? ObjectFix(SyntaxNode name, string schema, string last, int position, bool isOnePart)
        {
            var tokens = name.ChildTokens().Where(IsName).ToList();
            var sources = catalogue!.Objects.Where(o => o.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.Synonym);
            if (isOnePart)
            {
                if (NameSuggestion.Nearest(last, sources.Select(o => o.Name).Concat(CtesInScope(position))) is not { } nearest)
                {
                    return null;
                }

                if (IsCteInScope(nearest, position) || SchemaCompletionService.Lookup(catalogue, "name:" + nearest) is not null)
                {
                    return NameFix(tokens[^1], nearest);
                }

                return sources.Where(o => o.Name.Equals(nearest, StringComparison.OrdinalIgnoreCase)).ToList() is [var only] ? NameFix(tokens[^1], only.Name, only.Schema) : null;
            }

            if (schema.Length == 0 || tokens.Count < 2)
            {
                return null; // Shop..Orders: the schema depends on the login
            }

            bool IsIn(DbObject candidate, string? wanted) => candidate.Schema.Equals(wanted, StringComparison.OrdinalIgnoreCase);
            var sameName = sources.Where(o => o.Name.Equals(last, StringComparison.OrdinalIgnoreCase)).ToList();
            var otherName = NameSuggestion.Nearest(last, sources.Where(o => IsIn(o, schema)).Select(o => o.Name));
            return (sameName, otherName) switch
            {
                ([var only], null) => NameFix(tokens[^2], only.Schema),
                ([], not null) => NameFix(tokens[^1], otherName),
                ([_, _, ..], null) when NameSuggestion.Nearest(schema, sameName.Select(o => o.Schema)) is { } near => NameFix(tokens[^2], near),
                _ => null, // nothing near, or two ways to read it
            };
        }

        /// <summary>A name with the delimiters of the token it replaces, or with brackets when it needs them.</summary>
        private static string Spelled(SyntaxToken token, string name) => token.Text[0] is '[' or '"' ? Delimited(token, name) : SchemaCompletionService.Quote(name);

        // ───────────────────────────── definitions (FMT-002) ─────────────────────────────

        /// <summary>A name that more than one visible source has is re-cased only when they all spell it the same.</summary>
        private void DefineUnqualified(SyntaxToken token, string name, List<SourceBinding> visible)
        {
            string? spelling = null;
            foreach (var source in visible)
            {
                if (_binder.ColumnsOf(source)!.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } column)
                {
                    continue;
                }

                if (_binder.CatalogueObjectOf(source) is null || (spelling is not null && spelling != column.Name))
                {
                    return; // a CTE or derived table spells it as its own query does, which this format may change
                }

                spelling = column.Name;
            }

            Define(token, spelling!);
        }

        private void DefineObject(SyntaxNode name, DbObject item)
        {
            if (definedNames is null)
            {
                return;
            }

            var tokens = name.ChildTokens().ToList();
            Define(tokens[^1], item.Name);
            if (tokens.Count >= 3 && IsName(tokens[^3]))
            {
                Define(tokens[^3], item.Schema);
            }
        }

        /// <summary><c>INSERT INTO t (a, b)</c>, and <c>WHEN NOT MATCHED THEN INSERT (a, b)</c> into the <c>MERGE</c> target.</summary>
        private void DefineInsertColumns(SyntaxNode list)
        {
            var statement = _path.FindLast(n => n.Kind is SyntaxKind.InsertStatement or SyntaxKind.MergeStatement);
            if (statement?.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.DmlTarget)?.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.NamedTableSource)
                    ?.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.MultipartName) is not { } name)
            {
                return;
            }

            var parts = CompletionContextResolver.NameParts(name);
            if (parts.Count == 0 || _binder.IsDefinedInDocument(parts[^1]) || (parts.Count == 1 && IsCteInScope(parts[0], list.Span.Start))
                || SchemaCompletionService.Lookup(catalogue!, "name:" + string.Join('.', parts)) is not { } table)
            {
                return;
            }

            foreach (var token in list.DescendantTokens().Where(IsName))
            {
                var written = ScopeBinder.Display(token.Text);
                if (table.Columns.FirstOrDefault(c => string.Equals(c.Name, written, StringComparison.OrdinalIgnoreCase)) is { } column)
                {
                    Define(token, column.Name);
                }
            }
        }

        private void Define(SyntaxToken token, string name) => definedNames![token.Position] = Delimited(token, name);

        private static string Delimited(SyntaxToken token, string name) => token.Text[0] switch
        {
            '[' => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]",
            '"' => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
            _ => name,
        };

        /// <summary>
        /// A query with its own <c>FOR XML</c> / <c>FOR JSON</c>: element names and keys are the column names, table names and
        /// aliases as written. With common table expressions, any such query in the statement: it may read their columns.
        /// </summary>
        private static bool ReturnsNamesAsData(SyntaxNode node) =>
            node.Kind == SyntaxKind.QueryExpression
                ? node.ChildNodes().Concat(node.ChildNodes().Where(n => n.Kind == SyntaxKind.QuerySpecification).SelectMany(n => n.ChildNodes())).Any(IsForXmlOrJson)
                : node.Children[0] is SyntaxNode { Kind: SyntaxKind.WithClause } && node.DescendantNodes().Any(IsForXmlOrJson);

        private static bool IsForXmlOrJson(SyntaxNode node) =>
            node.Kind == SyntaxKind.ForClause
            && node.DescendantTokens().ElementAtOrDefault(1) is { } kind
            && (kind.Text.Equals("XML", StringComparison.OrdinalIgnoreCase) || kind.Text.Equals("JSON", StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether every scope contributing visible sources (innermost, then correlated outer blocks) binds all its sources.</summary>
        private bool AllVisibleSourcesBound()
        {
            var index = _path.FindLastIndex(n => CompletionContextResolver.IsScope(n.Kind));
            for (var i = index; i >= 0; i--)
            {
                var node = _path[i];
                if (i < index && node.Kind is SyntaxKind.CommonTableExpression or SyntaxKind.DerivedTableSource)
                {
                    break; // not correlated: the same boundary VisibleSources stops at
                }

                if (CompletionContextResolver.IsScope(node.Kind) && CompletionContextResolver.HasUnboundSources(node))
                {
                    return false;
                }
            }

            return index >= 0;
        }

        /// <summary>The nearest enclosing column clause, or null if a non-column context is nearer.</summary>
        private SyntaxNode? ColumnClause()
        {
            for (var i = _path.Count - 1; i >= 0; i--)
            {
                var kind = _path[i].Kind;
                if (ColumnClauses.Contains(kind))
                {
                    return _path[i];
                }

                if (NonColumnContexts.Contains(kind))
                {
                    return null;
                }
            }

            return null;
        }

        /// <summary>Inside <c>CROSS/OUTER APPLY (subquery)</c>: correlated with the sources before it, which the binder does not give it.</summary>
        private bool IsInsideApply()
        {
            for (var i = 1; i < _path.Count; i++)
            {
                if (_path[i].Kind == SyntaxKind.DerivedTableSource && _path[i - 1].Kind == SyntaxKind.JoinClause
                    && _path[i - 1].ChildTokens().Any(t => t.Text.Equals("APPLY", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether the name at <paramref name="index"/> may be a column reference. Not when it is qualified or qualifies
        /// (another rule), a function or method name, an alias (<c>AS x</c>, <c>x = …</c>, a trailing select-list
        /// alias), a type (after <c>AS</c> in parentheses, <c>CONVERT</c>'s first argument), a date part, a collation, a
        /// sequence, a cursor or window name, an ODBC escape, a graph pattern, or a syntax word the lexer reads as a
        /// name (<c>ROWS</c>, <c>PRECEDING</c>, <c>PARTITION</c>, …).
        /// </summary>
        private bool IsColumnCandidate(SyntaxNode node, int index, SyntaxNode clause)
        {
            var children = node.Children;
            var token = (SyntaxToken)children[index];
            var previous = index > 0 ? children[index - 1] : null;
            var next = index + 1 < children.Length ? children[index + 1] : null;
            if (ScopeBinder.Display(token.Text).StartsWith('$')
                || (token.Kind == SyntaxKind.IdentifierToken && SyntaxWords.Contains(token.Text))
                || previous is SyntaxToken { Kind: SyntaxKind.DotToken or SyntaxKind.ColonColonToken or SyntaxKind.OpenBraceToken }
                || next is SyntaxToken { Kind: SyntaxKind.DotToken or SyntaxKind.OpenParenToken or SyntaxKind.ColonColonToken }
                || next is SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression }
                || previous is SyntaxToken { Kind: SyntaxKind.KeywordToken } keyword && NameIntroducers.Contains(keyword.Text)
                || previous is SyntaxToken { Kind: SyntaxKind.IdentifierToken } word && word.Text.Equals("WINDOW", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (node.Kind == SyntaxKind.ParenthesizedExpression)
            {
                if (children.Take(index).Any(c => c is SyntaxToken { Kind: SyntaxKind.KeywordToken } k && k.Text.Equals("AS", StringComparison.OrdinalIgnoreCase)))
                {
                    return false; // CAST(x AS type), PARSE(x AS type USING …)
                }

                var function = FunctionName(node);
                if (function is not null && (NoColumnArguments.Contains(function) || (index == 1 && FirstArgumentIsNotAColumn.Contains(function))))
                {
                    return false;
                }

                if (function is null && Preceding(node) is SyntaxToken { Kind: SyntaxKind.KeywordToken } over
                    && over.Text.Equals("OVER", StringComparison.OrdinalIgnoreCase) && children.Length == 3)
                {
                    return false; // OVER (w): a named window
                }
            }

            return !(clause.Kind == SyntaxKind.SelectClause && node.Kind == SyntaxKind.Expression && ReferenceEquals(node, SelectListExpression(clause))
                && SelectListAliases(node).Contains(token));
        }

        /// <summary>The name before a parenthesised argument list (<c>DATEADD(…)</c>), upper-cased; null if none.</summary>
        private string? FunctionName(SyntaxNode parenthesized) =>
            Preceding(parenthesized) is SyntaxToken { Kind: SyntaxKind.IdentifierToken or SyntaxKind.KeywordToken } name
                ? name.Text.ToUpperInvariant()
                : null;

        private SyntaxElement? Preceding(SyntaxNode node)
        {
            if (_path.Count < 2)
            {
                return null;
            }

            var siblings = _path[^2].Children;
            var at = siblings.IndexOf(node);
            return at > 0 ? siblings[at - 1] : null;
        }

        private static SyntaxNode? SelectListExpression(SyntaxNode selectClause) =>
            selectClause.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.Expression);

        /// <summary>Alias tokens of a select list: <c>x AS a</c>, <c>x a</c>, <c>a = x</c>.</summary>
        private HashSet<SyntaxToken> SelectListAliases(SyntaxNode list)
        {
            if (_aliases.TryGetValue(list, out var known))
            {
                return known;
            }

            var aliases = new HashSet<SyntaxToken>(ReferenceEqualityComparer.Instance);
            var item = new List<SyntaxElement>();
            foreach (var element in list.Children.Append(null))
            {
                if (element is not null && element is not SyntaxToken { Kind: SyntaxKind.CommaToken })
                {
                    item.Add(element);
                    continue;
                }

                if (item.Count >= 3 && item[0] is SyntaxToken first && IsName(first) && item[1] is SyntaxToken { Kind: SyntaxKind.EqualsToken })
                {
                    aliases.Add(first);
                }

                if (item.Count >= 2 && item[^1] is SyntaxToken last && IsName(last) && EndsAnOperand(item[^2]))
                {
                    aliases.Add(last);
                }

                item.Clear();
            }

            _aliases[list] = aliases;
            return aliases;
        }

        /// <summary>After this, a name is an alias: <c>AS</c>, or the end of an operand (<c>x a</c>, <c>f(…) a</c>, <c>END a</c>).</summary>
        private static bool EndsAnOperand(SyntaxElement element) => element switch
        {
            SyntaxNode => true,
            SyntaxToken { Kind: SyntaxKind.KeywordToken } keyword => OperandEndingKeywords.Contains(keyword.Text),
            SyntaxToken token => token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.NumericLiteralToken
                or SyntaxKind.StringLiteralToken or SyntaxKind.VariableToken or SyntaxKind.BinaryLiteralToken,
            _ => false,
        };

        /// <summary>Every name in the select lists of the query an ORDER BY belongs to: its aliases are valid there.</summary>
        private HashSet<string> SelectListNames(SyntaxNode orderBy)
        {
            var owner = orderBy;
            for (var parent = Parent(orderBy); parent is not null; parent = Parent(parent))
            {
                owner = parent;
                if (parent.Kind is SyntaxKind.QuerySpecification or SyntaxKind.QueryExpression)
                {
                    break;
                }
            }

            return [.. owner.DescendantNodes(n => n.Kind is not SyntaxKind.Subquery)
                .Where(n => n.Kind == SyntaxKind.SelectClause)
                .SelectMany(n => n.DescendantTokens())
                .Where(IsName)
                .Select(t => ScopeBinder.Display(t.Text))];

            SyntaxNode? Parent(SyntaxNode child) => child.Parent(tree);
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
                var ancestors = Enumerable.Range(0, index).Select(i => _path[index - 1 - i]);
                visible = ScopeBinder.VisibleSources(CompletionContextResolver.ScopeSources(scope), ancestors);
                _visible[scope] = visible;
            }

            return visible;
        }

        private SyntaxNode? InnermostScope() => _path.LastOrDefault(n => CompletionContextResolver.IsScope(n.Kind));

        private string Written(SyntaxNode node) => tree.Text.Substring(node.Span.Start, node.Span.Length);

        private static bool IsName(SyntaxToken token) => token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken;
    }
}

/// <summary>Runs several diagnostic services over one snapshot and concatenates their findings in order.</summary>
public sealed class CompositeDiagnosticService(params IDiagnosticService[] services) : IDiagnosticService
{
    public async ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        var found = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (var service in services)
        {
            found.AddRange(await service.GetDiagnosticsAsync(document, cancellationToken).ConfigureAwait(false));
        }

        return found.ToImmutable();
    }
}
