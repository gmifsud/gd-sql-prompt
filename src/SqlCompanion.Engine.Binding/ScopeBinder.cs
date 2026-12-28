using System.Collections.Frozen;
using System.Collections.Immutable;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Binding;

/// <summary>A column a source exposes. Type and nullability are known for catalogue columns and declared tables.</summary>
public sealed record BoundColumn(string Name, string? DataType = null, bool? IsNullable = null);

/// <summary>
/// Scope-graph binder (roadmap Phase 2; Néron, Tolmach, Visser and Wachsmuth, <i>A Theory of Name Resolution</i>,
/// ESOP 2015). Query blocks are scopes; their table sources are declarations; correlated subqueries have a parent edge
/// to the enclosing block; a <c>WITH</c> clause imports its common table expressions into the statement (each CTE sees
/// the ones before it, and itself, for recursion). This binder answers two questions for completion:
/// which sources are visible at a position, and which columns a source exposes.
/// </summary>
/// <remarks>
/// Column sets come from the catalogue (tables, views, table-valued functions) or from the document itself: derived
/// tables and CTEs (their select list, renamed by an explicit column list), table variables (<c>DECLARE @t TABLE</c>),
/// and temp tables (<c>CREATE TABLE #t</c>, <c>SELECT … INTO #t</c>). A <c>UNION</c> takes its names from its first
/// query. Unknown column sets are null, not empty, so callers can tell "no columns" from "cannot tell".
/// Results are memoised per binder, and a cycle (a CTE that reaches itself through its anchor) yields null.
/// <para>
/// Completion prefers a partial column set to none. Diagnostics cannot use one: a column missing from a partial set
/// would be reported as unresolved. In <em>exact</em> mode a set is returned only when every contribution is known —
/// <c>*</c> or <c>t.*</c> over a source of unknown shape, a select item whose name the binder cannot determine, a
/// catalogue object without loaded columns (objects-only snapshot, synonyms) or that the document creates or alters,
/// and a temp table the document alters all make it null.
/// </para>
/// </remarks>
public sealed class ScopeBinder
{
    private static readonly FrozenSet<string> ColumnDefinitionStops = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "NOT", "NULL", "IDENTITY", "PRIMARY", "CONSTRAINT", "DEFAULT", "COLLATE", "UNIQUE", "CHECK", "REFERENCES",
        "ROWGUIDCOL", "SPARSE", "MASKED", "ENCRYPTED", "GENERATED", "HIDDEN", "FILESTREAM", "INDEX", "AS");

    private static readonly FrozenSet<string> DefinitionKinds = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase, "TABLE", "VIEW", "FUNCTION", "PROCEDURE", "PROC", "SYNONYM", "TYPE");

    private static readonly FrozenSet<string> TableConstraintStarts = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase, "CONSTRAINT", "PRIMARY", "UNIQUE", "CHECK", "FOREIGN", "INDEX", "PERIOD");

    private readonly SyntaxTree _tree;
    private readonly CatalogueSnapshot? _catalogue;
    private readonly Dictionary<SyntaxNode, IReadOnlyList<BoundColumn>?> _queryColumns = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SyntaxNode> _binding = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceBinding, IReadOnlyList<BoundColumn>?> _sourceColumns = [];
    private readonly Dictionary<SourceBinding, (DbObject, bool)?> _sourceObjects = [];
    private readonly bool _exact;
    private readonly Func<string, CatalogueSnapshot?>? _otherDatabase;
    private List<(string Name, int Position, Func<IReadOnlyList<BoundColumn>?> Columns)>? _tempTables;
    private List<(string Name, int Position, IReadOnlyList<BoundColumn> Columns)>? _tableVariables;
    private (HashSet<string> Created, HashSet<string> Altered)? _definitions;

    /// <param name="tree">The document.</param>
    /// <param name="catalogue">The connection's catalogue; null binds document-declared sources only.</param>
    /// <param name="exact">Return a column set only when it is complete (diagnostics); see the remarks.</param>
    /// <param name="otherDatabase">Catalogues of other databases on the server, for three-part names; null resolves them
    /// within the connected database only (diagnostics and other exact uses).</param>
    public ScopeBinder(SyntaxTree tree, CatalogueSnapshot? catalogue, bool exact = false, Func<string, CatalogueSnapshot?>? otherDatabase = null)
    {
        _tree = tree ?? throw new ArgumentNullException(nameof(tree));
        _catalogue = catalogue;
        _exact = exact;
        _otherDatabase = otherDatabase;
    }

    /// <summary>
    /// Sources visible in the context's scope, innermost first, then those of enclosing query blocks (correlated
    /// subqueries); an inner name shadows an outer one. A derived table or CTE body does not see its outer query.
    /// </summary>
    public IReadOnlyList<SourceBinding> VisibleSources(CompletionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Scope is null ? [.. context.Sources] : VisibleSources(context.Sources, Ancestors(context.Scope));
    }

    /// <summary>
    /// <see cref="VisibleSources(CompletionContext)"/> for a caller that walked the tree and holds the scope's ancestors
    /// (innermost first): no search from the root per scope.
    /// </summary>
    internal static List<SourceBinding> VisibleSources(IEnumerable<SourceBinding> scopeSources, IEnumerable<SyntaxNode> ancestors)
    {
        var visible = new List<SourceBinding>(scopeSources);
        var names = new HashSet<string>(visible.Select(s => s.ExposedName), StringComparer.OrdinalIgnoreCase);
        foreach (var ancestor in ancestors)
        {
            if (ancestor.Kind is SyntaxKind.CommonTableExpression or SyntaxKind.DerivedTableSource)
            {
                break; // not correlated
            }

            if (CompletionContextResolver.IsScope(ancestor.Kind))
            {
                foreach (var source in CompletionContextResolver.ScopeSources(ancestor).Where(s => names.Add(s.ExposedName)))
                {
                    visible.Add(source);
                }
            }
        }

        return visible;
    }

    /// <summary>The columns <paramref name="source"/> exposes; null when they cannot be determined.</summary>
    public IReadOnlyList<BoundColumn>? ColumnsOf(SourceBinding source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_sourceColumns.TryGetValue(source, out var columns))
        {
            columns = BindSource(source);
            _sourceColumns[source] = columns;
        }

        return columns;
    }

    /// <summary>
    /// The catalogue object behind a source and whether an alias hides its name; null for a CTE, derived table, table
    /// variable or temp table.
    /// </summary>
    internal (DbObject Object, bool IsAliased)? CatalogueObjectOf(SourceBinding source)
    {
        if (!_sourceObjects.TryGetValue(source, out var found))
        {
            found = Find();
            _sourceObjects[source] = found;
        }

        return found;

        (DbObject, bool)? Find()
        {
            if (_catalogue is null || SchemaCompletionService.Lookup(_catalogue, source.Descriptor) is not { } item
                || (!source.Descriptor.Contains('.', StringComparison.Ordinal)
                    && VisibleCtes(source.Span.Start).Any(c => NameMatches(CteName(c), source.Descriptor["name:".Length..]))))
            {
                return null;
            }

            var node = PathTo(source.Span.Start).FindLast(n => n.Kind == SyntaxKind.NamedTableSource);
            return (item, node?.ChildNodes().Any(n => n.Kind == SyntaxKind.Alias) ?? true);
        }
    }

    private IReadOnlyList<BoundColumn>? BindSource(SourceBinding source)
    {
        if (source.Descriptor.StartsWith("var:", StringComparison.Ordinal))
        {
            return TableVariableColumns(source.Descriptor["var:".Length..], source.Span.Start);
        }

        if (source.Descriptor == "derived")
        {
            return SourceNodeAt(source.Span) switch
            {
                { Kind: SyntaxKind.DerivedTableSource } derived => DerivedColumns(derived),
                { Kind: SyntaxKind.FunctionTableSource } function => FunctionColumns(function),
                _ => null,
            };
        }

        var parts = source.Descriptor["name:".Length..].Split('.');
        if (parts.Length == 1)
        {
            if (VisibleCtes(source.Span.Start).LastOrDefault(c => NameMatches(CteName(c), parts[0])) is { } cte)
            {
                return CteColumns(cte);
            }

            if (parts[0].StartsWith('#'))
            {
                return TempTableColumns(parts[0], source.Span.Start);
            }
        }

        return CatalogueColumns(source.Descriptor);
    }

    /// <summary>Names of the common table expressions visible at <paramref name="position"/>.</summary>
    public IReadOnlyList<string> CteNamesAt(int position) => [.. VisibleCtes(position).Select(CteName).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Temp tables the document creates (<c>CREATE TABLE #t</c>, <c>SELECT … INTO #t</c>).</summary>
    public IReadOnlyList<string> TempTableNames() =>
        [.. TempTableDefinitions().Select(d => d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    // ───────────────────────────── query blocks ─────────────────────────────

    /// <summary>Output columns of a query expression: its first query block names them.</summary>
    private IReadOnlyList<BoundColumn>? QueryColumns(SyntaxNode queryExpression)
    {
        var first = queryExpression.ChildNodes().FirstOrDefault(n => n.Kind is SyntaxKind.QuerySpecification or SyntaxKind.Subquery);
        return first switch
        {
            { Kind: SyntaxKind.QuerySpecification } spec => SpecificationColumns(spec),
            { Kind: SyntaxKind.Subquery } nested => nested.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.QueryExpression) is { } inner ? QueryColumns(inner) : null,
            _ => null,
        };
    }

    private IReadOnlyList<BoundColumn>? SpecificationColumns(SyntaxNode spec)
    {
        if (_queryColumns.TryGetValue(spec, out var memo))
        {
            return memo;
        }

        if (!_binding.Add(spec))
        {
            return null; // cycle
        }

        try
        {
            var result = BindSelectList(spec);
            _queryColumns[spec] = result;
            return result;
        }
        finally
        {
            _binding.Remove(spec);
        }
    }

    private List<BoundColumn>? BindSelectList(SyntaxNode spec)
    {
        var list = spec.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.SelectClause)?.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.Expression);
        if (list is null)
        {
            return null;
        }

        var sources = CompletionContextResolver.ScopeSources(spec);
        var columns = new List<BoundColumn>();
        foreach (var item in SplitAtCommas(list.Children, 0, list.Children.Length))
        {
            if (item.Count == 1 && item[0] is SyntaxToken { Kind: SyntaxKind.AsteriskToken })
            {
                if (_exact && CompletionContextResolver.FromSourceNodes(spec).Count() != sources.Length)
                {
                    return null; // a source the resolver cannot bind (an unaliased function, PIVOT) contributes unknown columns
                }

                foreach (var source in sources)
                {
                    var expanded = ColumnsOf(source);
                    if (expanded is null && _exact)
                    {
                        return null;
                    }

                    columns.AddRange(expanded ?? []);
                }

                continue;
            }

            if (item.Count >= 3 && item[^1] is SyntaxToken { Kind: SyntaxKind.AsteriskToken } && item[^2] is SyntaxToken { Kind: SyntaxKind.DotToken }
                && item[^3] is SyntaxToken qualifier && IsName(qualifier))
            {
                var source = sources.FirstOrDefault(s => NameMatches(s.ExposedName, Display(qualifier.Text)));
                var expanded = source is null ? null : ColumnsOf(source);
                if (expanded is null && _exact)
                {
                    return null;
                }

                columns.AddRange(expanded ?? []);
                continue;
            }

            if (OutputColumn(item, sources) is { } column)
            {
                columns.Add(column);
            }
            else if (_exact)
            {
                return null; // an item the binder cannot name: the set may be missing a column the query has
            }
        }

        return columns;
    }

    /// <summary><c>x AS n</c>, <c>n = x</c>, <c>x n</c>, or a column reference <c>c</c> / <c>t.c</c>; anything else is unnamed.</summary>
    private BoundColumn? OutputColumn(List<SyntaxElement> item, ImmutableArray<SourceBinding> sources)
    {
        if (item.Count >= 3 && item[0] is SyntaxToken first && IsName(first) && item[1] is SyntaxToken { Kind: SyntaxKind.EqualsToken })
        {
            return new BoundColumn(Display(first.Text)); // n = x
        }

        if (item.Count >= 1 && item[0] is SyntaxToken { Kind: SyntaxKind.VariableToken })
        {
            return null; // @v = x assigns a variable: no result column
        }

        if (item.Count >= 2 && item[^1] is SyntaxToken alias && IsAliasToken(alias))
        {
            var previous = item[^2];
            if (previous is SyntaxToken { Kind: SyntaxKind.KeywordToken } asKeyword && asKeyword.Text.Equals("AS", StringComparison.OrdinalIgnoreCase))
            {
                return new BoundColumn(Display(alias.Text));
            }

            var isReference = previous is SyntaxToken { Kind: SyntaxKind.DotToken };
            var isAfterOperand = previous is SyntaxNode || previous is SyntaxToken token && token.Kind is
                SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.NumericLiteralToken
                or SyntaxKind.StringLiteralToken or SyntaxKind.VariableToken or SyntaxKind.BinaryLiteralToken;
            if (!isReference && isAfterOperand)
            {
                return new BoundColumn(Display(alias.Text)); // x n
            }
        }

        // A column reference keeps its name (and type, when its source is known).
        var names = item.OfType<SyntaxToken>().ToList();
        var isChain = item.Count == names.Count && names.Count % 2 == 1
            && names.Select((t, i) => i % 2 == 0 ? IsName(t) : t.Kind == SyntaxKind.DotToken).All(ok => ok);
        if (!isChain)
        {
            return null;
        }

        var name = Display(names[^1].Text);
        var candidates = names.Count >= 3
            ? sources.Where(s => NameMatches(s.ExposedName, Display(names[^3].Text)))
            : sources;
        var typed = candidates.Select(ColumnsOf).Where(c => c is not null).SelectMany(c => c!).FirstOrDefault(c => NameMatches(c.Name, name));
        return typed is null ? new BoundColumn(name) : typed with { Name = name };
    }

    private IReadOnlyList<BoundColumn>? DerivedColumns(SyntaxNode derived)
    {
        var query = derived.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.Subquery)?.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.QueryExpression);
        var columns = query is null ? null : QueryColumns(query);
        // AS d (a, b): the list after the alias — the body of FROM (VALUES …) is parenthesised too.
        var renamed = derived.ChildNodes().SkipWhile(n => n.Kind != SyntaxKind.Alias).FirstOrDefault(n => n.Kind == SyntaxKind.ParenthesizedExpression);
        return renamed is null ? columns : Rename(columns, renamed);
    }

    private IReadOnlyList<BoundColumn>? FunctionColumns(SyntaxNode function) =>
        function.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.MultipartName) is { } name
            ? CatalogueColumns("name:" + string.Join('.', CompletionContextResolver.NameParts(name)))
            : null;

    // ───────────────────────────── common table expressions ─────────────────────────────

    /// <summary>CTEs in scope at <paramref name="position"/>: inside a CTE's own body, only it and those before it.</summary>
    private List<SyntaxNode> VisibleCtes(int position)
    {
        var visible = new List<SyntaxNode>();
        foreach (var node in PathTo(position))
        {
            if (node.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.WithClause) is not { } with)
            {
                continue;
            }

            foreach (var cte in with.ChildNodes().Where(n => n.Kind == SyntaxKind.CommonTableExpression))
            {
                visible.Add(cte);
                if (cte.Span.Start <= position && position <= cte.Span.End)
                {
                    break; // later CTEs are not visible inside this one
                }
            }
        }

        return visible;
    }

    private IReadOnlyList<BoundColumn>? CteColumns(SyntaxNode cte)
    {
        var query = cte.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.Subquery)?.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.QueryExpression);
        var columns = query is null ? null : QueryColumns(query);
        var declared = cte.ChildNodes().TakeWhile(n => n.Kind != SyntaxKind.Subquery).FirstOrDefault(n => n.Kind == SyntaxKind.ParenthesizedExpression);
        return declared is null ? columns : Rename(columns, declared);
    }

    private static string CteName(SyntaxNode cte) => Display(cte.FirstToken.Text);

    // ───────────────────────────── table variables and temp tables ─────────────────────────────

    private IReadOnlyList<BoundColumn>? TableVariableColumns(string variable, int position)
    {
        _tableVariables ??= [.. _tree.Root.DescendantNodes()
            .Where(n => n.Kind == SyntaxKind.DeclareStatement)
            .SelectMany(d => d.ChildNodes().Where(n => n.Kind == SyntaxKind.Expression))
            .SelectMany(TableVariableDefinitions)];
        var definitions = _tableVariables.Where(d => string.Equals(d.Name, variable, StringComparison.OrdinalIgnoreCase));
        if (_exact)
        {
            // A table variable lives in its batch: only an earlier declaration in the same batch describes it.
            var batch = Enclosing(position, SyntaxKind.Batch);
            return definitions.Where(d => d.Position < position && ReferenceEquals(Enclosing(d.Position, SyntaxKind.Batch), batch))
                .OrderBy(d => d.Position).Select(d => d.Columns).LastOrDefault();
        }

        return Nearest(definitions.Select(d => (d.Position, (IReadOnlyList<BoundColumn>?)d.Columns)), position);
    }

    /// <summary><c>DECLARE @t TABLE (…)</c> inside a declaration list.</summary>
    private static IEnumerable<(string Name, int Position, IReadOnlyList<BoundColumn> Columns)> TableVariableDefinitions(SyntaxNode list)
    {
        var children = list.Children;
        for (var i = 0; i + 2 < children.Length; i++)
        {
            if (children[i] is SyntaxToken { Kind: SyntaxKind.VariableToken } variable
                && children[i + 1] is SyntaxToken table && table.Text.Equals("TABLE", StringComparison.OrdinalIgnoreCase)
                && children[i + 2] is SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } body)
            {
                yield return (variable.Text, variable.Position, ColumnDefinitions(body));
            }
        }
    }

    private IReadOnlyList<BoundColumn>? TempTableColumns(string name, int position)
    {
        var definitions = TempTableDefinitions().Where(d => NameMatches(d.Name, name));
        if (_exact)
        {
            if (Definitions().Altered.Contains(name))
            {
                return null; // ALTER TABLE #t ADD/DROP: the definition no longer describes the table
            }

            // A temp table created in a procedure is dropped when it returns: only an earlier definition in the same
            // module (or, outside modules, earlier in the script) describes it. Others are a different table.
            var module = Enclosing(position, SyntaxKind.CreateModuleStatement);
            var definition = definitions.Where(d => d.Position < position && ReferenceEquals(Enclosing(d.Position, SyntaxKind.CreateModuleStatement), module))
                .OrderBy(d => d.Position).LastOrDefault();
            return definition.Columns?.Invoke();
        }

        return Nearest(definitions.Select(d => (d.Position, d.Columns())), position);
    }

    private List<(string Name, int Position, Func<IReadOnlyList<BoundColumn>?> Columns)> TempTableDefinitions() =>
        _tempTables ??= [.. FindTempTableDefinitions()];

    /// <summary>
    /// True when the document creates or alters an object of this (last-part) name — <c>CREATE TABLE/VIEW/FUNCTION/
    /// PROCEDURE/SYNONYM/TYPE</c>, <c>ALTER …</c>, <c>SELECT … INTO</c> — anywhere: the catalogue does not describe it
    /// (yet), whatever the statement order or control flow.
    /// </summary>
    internal bool IsDefinedInDocument(string name) =>
        Definitions().Created.Contains(name) || Definitions().Altered.Contains(name);

    private (HashSet<string> Created, HashSet<string> Altered) Definitions()
    {
        if (_definitions is { } known)
        {
            return known;
        }

        var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var altered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in _tree.Root.DescendantNodes())
        {
            if (node.Kind is SyntaxKind.SimpleStatement or SyntaxKind.CreateModuleStatement
                && (IsWordAt(node.FirstToken, "CREATE") || IsWordAt(node.FirstToken, "ALTER"))
                && DefinedName(node) is { } name)
            {
                (IsWordAt(node.FirstToken, "CREATE") ? created : altered).Add(name);
            }
            else if (node.Kind == SyntaxKind.IntoClause
                && node.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.MultipartName)?.ChildTokens().LastOrDefault(IsName) is { } into)
            {
                created.Add(Display(into.Text));
            }
        }

        _definitions = (created, altered);
        return (created, altered);
    }

    /// <summary><c>CREATE [OR ALTER] TABLE|VIEW|… a.b.Name</c> → <c>Name</c>; the header is within the first few tokens.</summary>
    private static string? DefinedName(SyntaxNode statement)
    {
        var tokens = statement.DescendantTokens().Take(16).ToList();
        var kind = tokens.FindIndex(t => DefinitionKinds.Contains(t.Text)); // CREATE [OR ALTER] kind: index 1 to 3
        if (kind is < 1 or > 3)
        {
            return null;
        }

        string? name = null;
        for (var i = kind + 1; i < tokens.Count; i += 2)
        {
            if (!IsName(tokens[i]))
            {
                break;
            }

            name = Display(tokens[i].Text);
            if (i + 1 >= tokens.Count || tokens[i + 1].Kind != SyntaxKind.DotToken)
            {
                break;
            }
        }

        return name;
    }

    private IEnumerable<(string Name, int Position, Func<IReadOnlyList<BoundColumn>?> Columns)> FindTempTableDefinitions()
    {
        foreach (var node in _tree.Root.DescendantNodes())
        {
            if (node.Kind == SyntaxKind.SimpleStatement && IsWordAt(node.FirstToken, "CREATE")
                && node.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.Expression) is { } expression
                && expression.Children.Length >= 3 && expression.Children[0] is SyntaxToken table && IsWordAt(table, "TABLE")
                && expression.Children[1] is SyntaxToken { Text: ['#', ..] } temp
                && expression.Children[2] is SyntaxNode { Kind: SyntaxKind.ParenthesizedExpression } body)
            {
                yield return (Display(temp.Text), temp.Position, () => ColumnDefinitions(body));
            }
            else if (node.Kind == SyntaxKind.IntoClause && node.Parent(_tree) is { Kind: SyntaxKind.QuerySpecification } spec
                && node.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.MultipartName) is { } target
                && target.ChildTokens().LastOrDefault() is { Text: ['#', ..] } into)
            {
                yield return (Display(into.Text), into.Position, () => SpecificationColumns(spec));
            }
        }
    }

    /// <summary>Column definitions of a table body; table constraints are skipped.</summary>
    private static List<BoundColumn> ColumnDefinitions(SyntaxNode body)
    {
        var children = body.Children;
        var end = children[^1] is SyntaxToken { Kind: SyntaxKind.CloseParenToken } ? children.Length - 1 : children.Length;
        var columns = new List<BoundColumn>();
        foreach (var item in SplitAtCommas(children, 1, end))
        {
            if (item.Count == 0 || item[0] is not SyntaxToken name || !IsName(name) || TableConstraintStarts.Contains(name.Text))
            {
                continue;
            }

            var type = string.Concat(item.Skip(1)
                .TakeWhile(e => e is SyntaxNode || e is SyntaxToken t && !ColumnDefinitionStops.Contains(t.Text))
                .Select(e => e is SyntaxNode n ? n.ToFullString().Replace(" ", string.Empty, StringComparison.Ordinal).Trim() : ((SyntaxToken)e).Text));
            var words = item.OfType<SyntaxToken>().Select(t => t.Text.ToUpperInvariant()).ToList();
            bool? nullable = words.Contains("PRIMARY") ? false
                : words.IndexOf("NULL") is var at and >= 0 ? at == 0 || words[at - 1] != "NOT"
                : null;
            columns.Add(new BoundColumn(Display(name.Text), type.Length == 0 ? null : type, nullable));
        }

        return columns;
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private IReadOnlyList<BoundColumn>? CatalogueColumns(string descriptor)
    {
        if (!_exact && _otherDatabase is not null && SchemaCompletionService.OtherDatabaseOf(_catalogue, descriptor) is { } database)
        {
            // Db.schema.Table in another database: its columns, for completion only.
            return _otherDatabase(database) is { } other && SchemaCompletionService.Lookup(other, descriptor) is { } remote
                ? [.. remote.Columns.Select(c => new BoundColumn(c.Name, c.DataType, c.IsNullable))]
                : null;
        }

        if (_catalogue is null || SchemaCompletionService.Lookup(_catalogue, descriptor) is not { } item)
        {
            return null;
        }

        // Exact: an objects-only snapshot has no columns yet, and a synonym's are its target's.
        return _exact && (_catalogue.Completeness != CatalogueCompleteness.Complete || item.Columns.IsEmpty || IsDefinedInDocument(item.Name))
            ? null
            : [.. item.Columns.Select(c => new BoundColumn(c.Name, c.DataType, c.IsNullable))];
    }

    private static IReadOnlyList<BoundColumn>? Rename(IReadOnlyList<BoundColumn>? columns, SyntaxNode names)
    {
        var declared = names.ChildTokens().Where(IsName).Select(t => Display(t.Text)).ToList();
        if (declared.Count == 0)
        {
            return columns; // not a column list: never turn a set into an empty one
        }

        return [.. declared.Select((name, i) => columns is not null && i < columns.Count ? columns[i] with { Name = name } : new BoundColumn(name))];
    }

    /// <summary>The definition closest before <paramref name="position"/>, else the first after it.</summary>
    private static IReadOnlyList<BoundColumn>? Nearest(IEnumerable<(int Position, IReadOnlyList<BoundColumn>? Columns)> definitions, int position)
    {
        var all = definitions.OrderBy(d => d.Position).ToList();
        return all.LastOrDefault(d => d.Position <= position).Columns ?? all.FirstOrDefault().Columns;
    }

    /// <summary>The innermost node of <paramref name="kind"/> containing <paramref name="position"/>, if any.</summary>
    private SyntaxNode? Enclosing(int position, SyntaxKind kind) => PathTo(position).LastOrDefault(n => n.Kind == kind);

    private SyntaxNode? SourceNodeAt(TextSpan span) =>
        _tree.Root.DescendantNodes().FirstOrDefault(n => n.Span == span && n.Kind is SyntaxKind.DerivedTableSource or SyntaxKind.FunctionTableSource);

    private List<SyntaxNode> PathTo(int position)
    {
        var path = new List<SyntaxNode>();
        var node = _tree.Root;
        while (true)
        {
            path.Add(node);
            var next = node.ChildNodes().FirstOrDefault(c => c.FullSpan.Start <= position && position <= c.FullSpan.End);
            if (next is null)
            {
                return path;
            }

            node = next;
        }
    }

    /// <summary>
    /// The nodes enclosing <paramref name="node"/>, innermost first. Descends by containment of the whole span, not of
    /// its start: two statements without a semicolon meet at one offset, and a start-based descent entered the earlier
    /// one, making its query block an "outer scope" of the next.
    /// </summary>
    private IEnumerable<SyntaxNode> Ancestors(SyntaxNode node)
    {
        var path = new List<SyntaxNode>();
        for (var current = _tree.Root; current is not null && !ReferenceEquals(current, node);
             current = current.ChildNodes().FirstOrDefault(c => c.FullSpan.Start <= node.Span.Start && node.Span.End <= c.FullSpan.End))
        {
            path.Add(current);
        }

        for (var i = path.Count - 1; i >= 0; i--)
        {
            yield return path[i];
        }
    }

    internal static List<List<SyntaxElement>> SplitAtCommas(ImmutableArray<SyntaxElement> children, int start, int end)
    {
        var items = new List<List<SyntaxElement>> { new() };
        for (var i = start; i < end; i++)
        {
            if (children[i] is SyntaxToken { Kind: SyntaxKind.CommaToken })
            {
                items.Add([]);
            }
            else
            {
                items[^1].Add(children[i]);
            }
        }

        return items;
    }

    private static bool IsName(SyntaxToken token) => token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken;

    private static bool IsAliasToken(SyntaxToken token) => IsName(token) || token.Kind == SyntaxKind.StringLiteralToken;

    private static bool IsWordAt(SyntaxToken token, string word) => token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static bool NameMatches(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name as written, without brackets or quotes: <c>[Total Amount]</c> → <c>Total Amount</c>.</summary>
    internal static string Display(string text)
    {
        if (text.Length >= 2 && (text[0], text[^1]) is ('[', ']') or ('"', '"') or ('\'', '\''))
        {
            var close = text[^1].ToString();
            return text[1..^1].Replace(close + close, close, StringComparison.Ordinal);
        }

        return text;
    }
}

internal static class SyntaxNavigation
{
    /// <summary>
    /// The name <paramref name="source"/> is referred to by, as written and unbracketed: its alias, else the last part
    /// of its table name; <see cref="SourceBinding.ExposedName"/> (lower-cased) only when neither is written. Found by
    /// descent to the source's span, not a scan of the tree, so per-source calls stay cheap on large scripts.
    /// </summary>
    public static string WrittenName(this SourceBinding source, SyntaxTree tree)
    {
        var node = tree.Root;
        while (node.Span != source.Span || node.Kind is not (SyntaxKind.NamedTableSource or SyntaxKind.DerivedTableSource))
        {
            var next = node.ChildNodes().FirstOrDefault(c => c.Span.Start <= source.Span.Start && source.Span.End <= c.Span.End);
            if (next is null)
            {
                return source.ExposedName;
            }

            node = next;
        }

        static SyntaxToken? LastName(SyntaxNode? parent) =>
            parent?.ChildTokens().LastOrDefault(t => t.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken);

        var name = LastName(node.ChildNodes().LastOrDefault(n => n.Kind == SyntaxKind.Alias))
            ?? LastName(node.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.MultipartName));
        return name is null ? source.ExposedName : ScopeBinder.Display(name.Text);
    }

    /// <summary>The parent of <paramref name="node"/> (the CST has no parent pointers; found by descent).</summary>
    public static SyntaxNode? Parent(this SyntaxNode node, SyntaxTree tree)
    {
        var current = tree.Root;
        while (true)
        {
            var next = current.ChildNodes().FirstOrDefault(c => c.FullSpan.Start <= node.FullSpan.Start && node.FullSpan.End <= c.FullSpan.End);
            if (next is null)
            {
                return null;
            }

            if (ReferenceEquals(next, node))
            {
                return current;
            }

            current = next;
        }
    }
}
