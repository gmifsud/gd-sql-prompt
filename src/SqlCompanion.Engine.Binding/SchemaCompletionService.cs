using System.Collections.Immutable;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Binding;

/// <summary>The catalogue snapshot for a document's connection, if one is known and loaded (never blocks).</summary>
public interface ICatalogueSource
{
    CatalogueSnapshot? GetCatalogue(string documentUri);

    /// <summary>
    /// Another database on the document's server, reached with the same login (three-part names). Null until loaded;
    /// asking starts the load. Only names in the document catalogue's <see cref="CatalogueSnapshot.Databases"/> count.
    /// </summary>
    CatalogueSnapshot? GetCatalogue(string documentUri, string database) => null;

    /// <summary>As <see cref="GetCatalogue(string, string)"/>, waiting briefly for a first load (its objects, at least).</summary>
    ValueTask<CatalogueSnapshot?> WaitForCatalogueAsync(string documentUri, string database, CancellationToken cancellationToken) =>
        ValueTask.FromResult(GetCatalogue(documentUri, database));
}

/// <summary>
/// Schema-aware completion (CMP-002 objects, CMP-003 columns): the completion context resolver supplies the clause
/// and the table sources in scope; the document's catalogue snapshot supplies names and columns. Without a
/// catalogue it is exactly <see cref="KeywordCompletionService"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>After <c>x.</c>: the columns of the source exposed as <c>x</c> (alias or table name), else the objects of schema
/// <c>x</c>, else the columns of the object <c>x</c>. Keywords are not offered after a dot.</item>
/// <item>Where a table is expected (<c>FROM</c>, <c>JOIN</c>, DML targets): schemas, plus tables, views, table-valued
/// functions and synonyms — one-part names for the default schema and <c>dbo</c>, two-part names elsewhere.</item>
/// <item>After <c>EXEC</c>: procedures, each with its execution template when the name ends its line (CMP-006).</item>
/// <item>After <c>FROM</c>, <c>JOIN</c>, <c>MERGE INTO</c> and <c>USING</c>: tables, views, synonyms, CTEs and temp tables are
/// inserted with an alias by the <see cref="AliasConventions"/> when the name ends its line (CMP-007).</item>
/// <item>Elsewhere in a query: the columns of every source in scope, and the source names themselves. In a select
/// list written before its <c>FROM</c>: tables, views and synonyms too, so <c>Customer.</c> leads to its columns.</item>
/// </list>
/// Names that are not regular identifiers are bracketed (<c>[Order]</c>, <c>[Order Details]</c>). Derived tables and
/// table variables have no catalogue columns yet (the scope-graph binder adds them).
/// </remarks>
public sealed class SchemaCompletionService(
    ICatalogueSource catalogues, RelationshipLibrary? relationships = null, Func<AliasConventions>? aliases = null) : ICompletionService
{
    private readonly KeywordCompletionService _keywords = new();

    public async ValueTask<CompletionResult> GetCompletionsAsync(DocumentSnapshot document, int position, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var baseline = await _keywords.GetCompletionsAsync(document, position, cancellationToken).ConfigureAwait(false);
        if (baseline.Items.IsEmpty)
        {
            return baseline; // inside a literal or comment (the keyword list is otherwise never empty)
        }

        // Without a connection the binder still knows what the document declares: CTEs, derived tables, table variables, temp tables.
        var catalogue = catalogues.GetCatalogue(document.Uri);
        var tree = SyntaxTree.ParseShared(document.Text);
        var binder = new ScopeBinder(tree, catalogue, otherDatabase: database => catalogues.GetCatalogue(document.Uri, database));
        var context = CompletionContextResolver.Resolve(tree, position);
        var incomplete = catalogue is { Completeness: not CatalogueCompleteness.Complete };
        var stale = catalogue is { IsVerified: false }; // from the local store, not yet confirmed by the server (CMP-014)
        var qualifier = QualifierBefore(tree, position);
        var afterExec = IsAfterExec(tree, position);
        var endsLine = NothingFollows(document.Text, position);
        var conventions = aliases?.Invoke() ?? AliasConventions.Default;
        var insertion = new Insertion(
            Templates: afterExec && endsLine, // CMP-006
            Aliases: endsLine && conventions.Enabled && IsAliasSite(tree, position) ? new AliasSite(conventions, UsedNames(binder, context, position)) : null); // CMP-007
        if (qualifier is not null)
        {
            var other = OtherDatabase(catalogue, qualifier, binder, context, position) is { } database
                ? (Name: database, Catalogue: await catalogues.WaitForCatalogueAsync(document.Uri, database, cancellationToken).ConfigureAwait(false))
                : default;
            if (other.Name is not null)
            {
                Func<DbObject, bool> filter = afterExec ? o => o.Kind == DbObjectKind.Procedure
                    : context.Clause == CompletionClause.TableReference ? IsRowSource
                    : _ => true;
                var remote = InOtherDatabase(other.Catalogue, qualifier, filter, insertion);
                return new CompletionResult(remote, IsIncomplete: other.Catalogue is not { Completeness: CatalogueCompleteness.Complete }, stale);
            }

            return new CompletionResult(Qualified(catalogue, binder, context, qualifier, position, insertion), incomplete, stale);
        }

        var items = new List<CompletionItem>();
        if (catalogue is not null)
        {
            // CMP-008: join conditions where a join is being written; alternatives, never a silent choice.
            items.AddRange(JoinSuggestions.At(tree, position, catalogue, relationships?.For(catalogue) ?? [], conventions));
        }

        if (IsAfterUse(tree, position))
        {
            items.AddRange(Databases(catalogue).Select(d => d with { Relevance = CompletionRanking.Expected }));
        }
        else if (afterExec)
        {
            items.AddRange(catalogue is null ? [] : Objects(catalogue, o => o.Kind == DbObjectKind.Procedure, insertion));
            items.AddRange(Databases(catalogue));
        }
        else if (context.Clause == CompletionClause.TableReference)
        {
            items.AddRange(Databases(catalogue));
            items.AddRange(binder.CteNamesAt(position).Select(n => insertion.Alias(new CompletionItem(Quote(n), CompletionItemKind.Table, "common table expression") { Relevance = CompletionRanking.LocalName }, null, n)));
            items.AddRange(binder.TempTableNames().Select(n => insertion.Alias(new CompletionItem(n, CompletionItemKind.Table, "temp table") { Relevance = CompletionRanking.LocalName }, null, n)));
            if (catalogue is not null)
            {
                items.AddRange(catalogue.Schemas.Select(s => new CompletionItem(Quote(s), CompletionItemKind.Schema, "schema")));
                items.AddRange(Objects(catalogue, IsRowSource, insertion));
            }
        }
        else if (context.Clause is not (CompletionClause.None or CompletionClause.Values))
        {
            // CMP-011: the caret's own query block before enclosing ones (a correlated subquery sees both).
            foreach (var source in binder.VisibleSources(context))
            {
                var outer = !context.Sources.Contains(source);
                items.Add(new CompletionItem(Quote(source.ExposedName), CompletionItemKind.Table, source.Descriptor) { Relevance = CompletionRanking.SourceName });
                items.AddRange((binder.ColumnsOf(source) ?? []).Select(c => Column(c, source.ExposedName, outer)));
            }

            // SELECT ▌ written before its FROM: offer the tables, so `Customer.` then lists that table's columns.
            if (catalogue is not null && context.Clause == CompletionClause.SelectList && IsWithoutFrom(context.Scope))
            {
                items.AddRange(Objects(catalogue, o => o.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.Synonym));
            }
        }

        // CMP-011: where a table or procedure is expected, a variable is a table variable or EXEC @rc =, rarely the aim.
        var objectExpected = afterExec || context.Clause == CompletionClause.TableReference;
        var keywordsAndVariables = objectExpected
            ? baseline.Items.Select(i => i.Kind == CompletionItemKind.Variable ? i with { Relevance = CompletionRanking.VariableAsObject } : i)
            : baseline.Items;
        return new CompletionResult([.. items, .. keywordsAndVariables], incomplete, stale);
    }

    private static IEnumerable<CompletionItem> Databases(CatalogueSnapshot? catalogue) =>
        catalogue is null ? [] : catalogue.Databases.Select(d => new CompletionItem(Quote(d), CompletionItemKind.Database, "database"));

    /// <summary>
    /// <c>Db.▌</c> or <c>Db.schema.▌</c> naming another database the login can use (not an alias, a schema or the
    /// connected database, which the ordinary paths handle).
    /// </summary>
    private static string? OtherDatabase(CatalogueSnapshot? catalogue, IReadOnlyList<string> qualifier, ScopeBinder binder, CompletionContext context, int position)
    {
        if (catalogue is null || qualifier.Count > 2)
        {
            return null;
        }

        var first = qualifier[0];
        var database = catalogue.Databases.FirstOrDefault(d => string.Equals(d, first, StringComparison.OrdinalIgnoreCase));
        if (database is null || string.Equals(database, catalogue.Connection.Database, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (qualifier.Count == 1
            && (catalogue.Schemas.Any(s => string.Equals(s, first, StringComparison.OrdinalIgnoreCase))
                || binder.VisibleSources(context).Any(s => string.Equals(s.ExposedName, first, StringComparison.OrdinalIgnoreCase) && !(position >= s.Span.Start && position <= s.Span.End))))
        {
            return null; // an alias or schema of the same name wins, as in SQL Server
        }

        return database;
    }

    /// <summary><c>Db.▌</c>: that database's schemas; <c>Db.schema.▌</c>: its objects that fit the position.</summary>
    private static ImmutableArray<CompletionItem> InOtherDatabase(CatalogueSnapshot? other, IReadOnlyList<string> qualifier, Func<DbObject, bool> filter, Insertion insertion)
    {
        if (other is null)
        {
            return []; // still loading: the result is marked incomplete
        }

        if (qualifier.Count == 1)
        {
            return [.. other.Schemas.Select(s => new CompletionItem(Quote(s), CompletionItemKind.Schema, $"schema in {other.Connection.Database}"))];
        }

        return [.. other.Objects
            .Where(o => string.Equals(o.Schema, qualifier[1], StringComparison.OrdinalIgnoreCase) && filter(o))
            .Select(o => insertion.Apply(Object(o, qualified: false), o, other))];
    }

    /// <summary>The database a three-part descriptor (<c>name:db.schema.t</c>) names, when it is not the connected one.</summary>
    internal static string? OtherDatabaseOf(CatalogueSnapshot? catalogue, string descriptor)
    {
        if (!descriptor.StartsWith("name:", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = descriptor["name:".Length..].Split('.');
        return parts.Length == 3 && !string.Equals(parts[0], catalogue?.Connection.Database, StringComparison.OrdinalIgnoreCase) ? parts[0] : null;
    }

    private static ImmutableArray<CompletionItem> Qualified(
        CatalogueSnapshot? catalogue, ScopeBinder binder, CompletionContext context, IReadOnlyList<string> qualifier, int position, Insertion insertion)
    {
        var last = qualifier[^1];
        if (qualifier.Count == 1)
        {
            var tablePosition = context.Clause == CompletionClause.TableReference;
            var schema = catalogue?.Schemas.FirstOrDefault(s => string.Equals(s, last, StringComparison.OrdinalIgnoreCase));

            // A source never qualifies itself: the one being typed (FROM sales.▌) is not an alias. Outer query blocks
            // are searched too (correlated subqueries).
            var source = binder.VisibleSources(context).FirstOrDefault(s =>
                string.Equals(s.ExposedName, last, StringComparison.OrdinalIgnoreCase) && !(position >= s.Span.Start && position <= s.Span.End));
            if (source is not null && !(tablePosition && schema is not null))
            {
                return [.. (binder.ColumnsOf(source) ?? []).Select(c => Column(c, source.ExposedName))];
            }

            if (catalogue is not null && schema is not null)
            {
                Func<DbObject, bool> filter = tablePosition ? IsRowSource : _ => true;
                return [.. catalogue.Objects
                    .Where(o => string.Equals(o.Schema, schema, StringComparison.OrdinalIgnoreCase) && filter(o))
                    .Select(o => insertion.Apply(Object(o, qualified: false), o, catalogue))];
            }
        }

        // schema.table. or table. without an alias: that object's columns.
        if (catalogue is null)
        {
            return [];
        }

        var named = qualifier.Count >= 2 ? Find(catalogue, qualifier[^2], last) : ResolveOnePart(catalogue, last);
        return named is null ? [] : [.. named.Columns.Select(c => Column(new BoundColumn(c.Name, c.DataType, c.IsNullable), named.Name))];
    }

    private static IEnumerable<CompletionItem> Objects(CatalogueSnapshot catalogue, Func<DbObject, bool> filter, Insertion? insertion = null)
    {
        var unqualified = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo" };
        if (catalogue.DefaultSchema is { } defaultSchema)
        {
            unqualified.Add(defaultSchema);
        }

        return catalogue.Objects.Where(filter).Select(o => Object(o, qualified: !unqualified.Contains(o.Schema)) is var item && insertion is not null ? insertion.Apply(item, o, catalogue) : item);
    }

    /// <summary>Parameters are read with columns: an objects-only snapshot cannot tell "none" from "not yet".</summary>
    private static bool IsComplete(CatalogueSnapshot catalogue) => catalogue.Completeness == CatalogueCompleteness.Complete;

    private static CompletionItem Object(DbObject item, bool qualified)
    {
        var label = qualified ? $"{Quote(item.Schema)}.{Quote(item.Name)}" : Quote(item.Name);
        var detail = $"{item.Schema}.{item.Name} ({Describe(item.Kind)})";
        var kind = item.Kind switch
        {
            DbObjectKind.View => CompletionItemKind.View,
            DbObjectKind.Procedure => CompletionItemKind.Procedure,
            DbObjectKind.ScalarFunction or DbObjectKind.TableValuedFunction => CompletionItemKind.Function,
            _ => CompletionItemKind.Table,
        };
        return new CompletionItem(label, kind, detail) { Relevance = qualified ? CompletionRanking.OtherSchemaObject : CompletionRanking.DefaultSchemaObject };
    }

    private static CompletionItem Column(BoundColumn column, string source, bool outer = false)
    {
        var nullability = column.IsNullable switch
        {
            true => " NULL",
            false => " NOT NULL",
            null => string.Empty,
        };
        var type = column.DataType is null ? string.Empty : " " + column.DataType;
        return new(Quote(column.Name), CompletionItemKind.Column, $"{source}.{column.Name}{type}{nullability}")
        {
            Relevance = outer ? CompletionRanking.OuterColumn : CompletionRanking.Column,
        };
    }

    /// <summary>A query block with no <c>FROM</c> yet (table-valued functions are excluded: they need one).</summary>
    private static bool IsWithoutFrom(SyntaxNode? scope) =>
        scope is { Kind: SyntaxKind.QuerySpecification } && !scope.ChildNodes().Any(n => n.Kind == SyntaxKind.FromClause);

    private static bool IsRowSource(DbObject item) =>
        item.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.TableValuedFunction or DbObjectKind.Synonym;

    private static string Describe(DbObjectKind kind) => kind switch
    {
        DbObjectKind.TableValuedFunction => "table-valued function",
        DbObjectKind.ScalarFunction => "scalar function",
        DbObjectKind.TableType => "table type",
        _ => kind.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// The catalogue object named by a resolver descriptor (<c>name:customers</c>, <c>name:sales.order</c>,
    /// <c>name:db.dbo.t</c>). Three- and four-part names resolve only within the connected database.
    /// </summary>
    internal static DbObject? Lookup(CatalogueSnapshot catalogue, string descriptor)
    {
        if (!descriptor.StartsWith("name:", StringComparison.Ordinal))
        {
            return null; // derived tables and table variables: binder (later)
        }

        var parts = descriptor["name:".Length..].Split('.');
        return parts.Length switch
        {
            1 => ResolveOnePart(catalogue, parts[0]),
            2 => Find(catalogue, parts[0], parts[1]),
            _ when string.Equals(parts[^3], catalogue.Connection.Database, StringComparison.OrdinalIgnoreCase) =>
                parts[^2].Length == 0 ? ResolveOnePart(catalogue, parts[^1]) : Find(catalogue, parts[^2], parts[^1]),
            _ => null,
        };
    }

    /// <summary>The resolver lower-cases names; under a case-sensitive collation fall back to a case-insensitive match.</summary>
    private static DbObject? Find(CatalogueSnapshot catalogue, string schema, string name) =>
        catalogue.Find(schema, name)
        ?? (catalogue.IsCaseSensitive
            ? catalogue.Objects.FirstOrDefault(o => string.Equals(o.Schema, schema, StringComparison.OrdinalIgnoreCase) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase))
            : null);

    private static DbObject? ResolveOnePart(CatalogueSnapshot catalogue, string name) =>
        (catalogue.DefaultSchema is { } schema ? Find(catalogue, schema, name) : null) ?? Find(catalogue, "dbo", name);

    /// <summary>
    /// The dotted name before the word being typed: <c>c.Na▌</c> → [c]; <c>dbo.▌</c> → [dbo]; <c>db.dbo.T▌</c> → [db, dbo].
    /// Null when the word is not preceded by a dot.
    /// </summary>
    internal static IReadOnlyList<string>? QualifierBefore(SyntaxTree tree, int position)
    {
        var tokens = tree.Root.DescendantTokens().Where(t => t.Kind != SyntaxKind.EndOfFileToken && t.Span.End <= position).ToList();
        var index = tokens.Count - 1;
        if (index >= 0 && IsName(tokens[index]) && tokens[index].Span.End == position)
        {
            index--; // the partial word itself
        }

        var parts = new List<string>();
        while (index >= 1 && tokens[index].Kind == SyntaxKind.DotToken && IsAdjacent(tokens[index - 1], tokens[index]) && IsName(tokens[index - 1]))
        {
            parts.Insert(0, CompletionContextResolver.Normalize(tokens[index - 1].Text));
            index -= 2;
        }

        return parts.Count == 0 ? null : parts;
    }

    private static bool IsAdjacent(SyntaxToken left, SyntaxToken right) => left.Span.End == right.Position;

    private static bool IsName(SyntaxToken token) =>
        token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.KeywordToken;

    /// <summary>
    /// Where the inserted name may carry an alias: after <c>JOIN</c>, <c>USING</c>, <c>MERGE INTO</c>, and <c>FROM</c>
    /// except <c>DELETE FROM</c> (whose target takes none). <c>INSERT INTO</c> and <c>UPDATE</c> targets never do.
    /// </summary>
    private static bool IsAliasSite(SyntaxTree tree, int position)
    {
        var tokens = tree.Lex.Tokens;
        var index = KeywordBeforeName(tokens, position);
        if (index < 0)
        {
            return false;
        }

        var after = (string word) => index > 0 && IsWord(tokens[index - 1], word);
        return IsWord(tokens[index], "JOIN", "USING")
            || (IsWord(tokens[index], "FROM") && !after("DELETE"))
            || (IsWord(tokens[index], "INTO") && after("MERGE"));
    }

    /// <summary>The names a new alias must not take: the sources in scope (outer blocks too), not the one being typed.</summary>
    private static HashSet<string> UsedNames(ScopeBinder binder, CompletionContext context, int position) =>
        new(binder.VisibleSources(context).Where(s => !(position >= s.Span.Start && position <= s.Span.End)).Select(s => s.ExposedName),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The inserted name is the last thing on its line: a template or an alias is added only then, never duplicating
    /// what follows (<c>EXEC Get▌ @Id = 1</c>, <c>FROM Cust▌omers c</c>).
    /// </summary>
    private static bool NothingFollows(string text, int position)
    {
        for (var i = position; i < text.Length && text[i] is not ('\n' or '\r'); i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The index of the token before the name being written (its partial word and qualifier skipped); -1 if none.</summary>
    private static int KeywordBeforeName(ImmutableArray<SyntaxToken> tokens, int position)
    {
        var index = TokenSearch.CountBefore(tokens, position) - 1;
        if (index >= 0 && IsName(tokens[index]) && tokens[index].Span.End == position && !IsWord(tokens[index], "EXEC", "EXECUTE", "FROM", "JOIN", "USING", "INTO"))
        {
            index--; // the partial word itself
        }

        while (index >= 1 && tokens[index].Kind == SyntaxKind.DotToken && IsName(tokens[index - 1]) && !IsWord(tokens[index - 1], "EXEC", "EXECUTE"))
        {
            index -= 2; // the qualifier
        }

        return index;
    }

    private static bool IsAfterUse(SyntaxTree tree, int position)
    {
        var tokens = tree.Lex.Tokens;
        var index = TokenSearch.CountBefore(tokens, position) - 1;
        if (index >= 0 && IsName(tokens[index]) && tokens[index].Span.End == position)
        {
            index--; // the partial word itself
        }

        return index >= 0 && tokens[index].Text.Equals("USE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><c>EXEC ▌</c>, <c>EXEC na▌</c>, <c>EXEC sales.▌</c>, <c>EXEC Db.dbo.na▌</c>: a procedure name is being written.</summary>
    private static bool IsAfterExec(SyntaxTree tree, int position)
    {
        var tokens = tree.Lex.Tokens;
        var index = KeywordBeforeName(tokens, position);
        return index >= 0 && IsWord(tokens[index], "EXEC", "EXECUTE");
    }

    private static bool IsWord(SyntaxToken token, params string[] words) =>
        token.Kind is SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken && words.Any(w => token.Text.Equals(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>Brackets names that are not regular identifiers or are reserved keywords.</summary>
    internal static string Quote(string name)
    {
        var regular = name.Length > 0
            && (char.IsLetter(name[0]) || name[0] is '_' or '#')
            && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$')
            && !SyntaxFacts.IsReservedKeyword(name);
        return regular ? name : "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <summary>What a chosen name brings with it at this position: a procedure's template, or a row source's alias.</summary>
    private sealed record Insertion(bool Templates, AliasSite? Aliases)
    {
        public CompletionItem Apply(CompletionItem item, DbObject target, CatalogueSnapshot owner) => target.Kind switch
        {
            // Parameters are read with columns: an objects-only snapshot cannot tell "none" from "not yet".
            DbObjectKind.Procedure when Templates && IsComplete(owner) => ProcedureTemplate.Apply(item, target),
            DbObjectKind.Table or DbObjectKind.View or DbObjectKind.Synonym => Alias(item, target.Schema, target.Name),
            _ => item, // a table-valued function's alias follows its arguments
        };

        public CompletionItem Alias(CompletionItem item, string? schema, string name) => Aliases?.Apply(item, schema, name) ?? item;
    }

    private sealed class AliasSite(AliasConventions conventions, HashSet<string> used)
    {
        public CompletionItem Apply(CompletionItem item, string? schema, string name) =>
            conventions.IsExcluded(schema, name) ? item : item with { InsertText = $"{item.Label} {conventions.Clause(conventions.Generate(schema, name, used))}" };
    }
}
