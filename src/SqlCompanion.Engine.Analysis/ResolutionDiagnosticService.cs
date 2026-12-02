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

    private static bool ContainsUse(SyntaxTree tree) =>
        tree.Root.DescendantNodes().Any(n => n.Kind == SyntaxKind.SimpleStatement && n.FirstToken.Text.Equals("USE", StringComparison.OrdinalIgnoreCase));

    private sealed class Walker(SyntaxTree tree, CatalogueSnapshot? catalogue, CancellationToken cancellationToken)
    {
        private readonly ScopeBinder _binder = new(tree, catalogue, exact: true);
        private readonly List<SyntaxNode> _path = [];
        private readonly Dictionary<SyntaxNode, List<SourceBinding>> _visible = new(ReferenceEqualityComparer.Instance);

        public ImmutableArray<Diagnostic>.Builder Found { get; } = ImmutableArray.CreateBuilder<Diagnostic>();

        public void Visit(SyntaxNode node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _path.Add(node);
            if (node.Kind == SyntaxKind.NamedTableSource && catalogue is not null)
            {
                CheckObject(node);
            }

            if (node.Kind is SyntaxKind.Expression or SyntaxKind.ParenthesizedExpression)
            {
                CheckQualifiedColumns(node);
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

            if (SchemaCompletionService.Lookup(catalogue!, "name:" + string.Join('.', parts)) is null)
            {
                var written = Written(name);
                Found.Add(new Diagnostic(ResolutionDiagnosticIds.UnresolvedObject, DiagnosticSeverity.Warning, name.Span, $"Invalid object name '{written}'."));
            }
        }

        /// <summary>CTEs visible here: each <c>WITH</c> on the path, up to the CTE containing the position (recursion).</summary>
        private bool IsCteInScope(string name, int position)
        {
            foreach (var node in _path)
            {
                if (node.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.WithClause) is not { } with)
                {
                    continue;
                }

                foreach (var cte in with.ChildNodes().Where(n => n.Kind == SyntaxKind.CommonTableExpression))
                {
                    if (string.Equals(CompletionContextResolver.Normalize(cte.FirstToken.Text), name, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (cte.Span.Start <= position && position <= cte.Span.End)
                    {
                        break;
                    }
                }
            }

            return false;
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

            if (!columns.Any(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase)))
            {
                Found.Add(new Diagnostic(
                    ResolutionDiagnosticIds.UnresolvedColumn,
                    DiagnosticSeverity.Warning,
                    column.Span,
                    $"Invalid column name '{columnName}': '{ScopeBinder.Display(qualifier.Text)}' has no such column."));
            }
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
