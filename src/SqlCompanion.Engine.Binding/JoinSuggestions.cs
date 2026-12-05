using System.Collections.Immutable;
using System.Text;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// CMP-008: join conditions from foreign keys and configured relationships (spec §14 scenario B). Three positions:
/// <list type="bullet">
/// <item>after a joined table without <c>ON</c> (<c>JOIN dbo.Customers AS c ▌</c>): <c>ON c.Id = o.CustomerId</c>;</item>
/// <item>right after <c>ON</c>: <c>c.Id = o.CustomerId</c>;</item>
/// <item>right after <c>JOIN</c>: related tables with the whole clause, <c>Customers AS c ON c.Id = o.CustomerId</c>,
/// with a generated alias that avoids the scope's names and reserved words.</item>
/// </list>
/// The new table comes first in each condition; a multi-column key is joined with <c>AND</c>; every relationship
/// between the pair is its own item ("present alternatives rather than silently selecting one"). Tables joined
/// nearest before the new one come first.
/// </summary>
internal static class JoinSuggestions
{
    public static IEnumerable<CompletionItem> At(SyntaxTree tree, int position, CatalogueSnapshot catalogue, IReadOnlyList<DbForeignKey> configured)
    {
        if (Locate(tree, position) is not { } site || EnclosingScope(tree, site.Join) is not { } scope)
        {
            return [];
        }

        // The join's own query block, not the caret's: scenario B has the caret on the line after the joined table,
        // which the completion context treats as a possible new statement.
        var sources = CompletionContextResolver.ScopeSources(scope);

        var relationships = catalogue.ForeignKeys.Concat(configured).ToList();
        if (relationships.Count == 0)
        {
            return [];
        }

        var earlier = sources
            .Where(s => s.Span.End <= site.Join.Span.Start)
            .Select(s => (Source: s, Object: SchemaCompletionService.Lookup(catalogue, s.Descriptor), Name: Written(tree, s)))
            .Where(e => e.Object is not null)
            .Select(e => (e.Source, Object: e.Object!, e.Name))
            .OrderByDescending(e => e.Source.Span.Start) // nearest first
            .ToList();
        if (earlier.Count == 0)
        {
            return [];
        }

        if (site.Kind == SiteKind.AfterJoin)
        {
            var used = new HashSet<string>(sources.Select(s => s.ExposedName), StringComparer.OrdinalIgnoreCase);
            return Targets(catalogue, relationships, earlier, used);
        }

        var joined = sources.FirstOrDefault(s => s.Span == site.Source!.Span);
        if (joined is null || SchemaCompletionService.Lookup(catalogue, joined.Descriptor) is not { } joinedObject)
        {
            return [];
        }

        var name = Written(tree, joined);
        return earlier
            .SelectMany(e => Conditions(relationships, joinedObject, name, e.Object, e.Name))
            .Distinct()
            .Select(c => new CompletionItem(site.Kind == SiteKind.AfterSource ? "ON " + c.Text : c.Text, CompletionItemKind.Join, c.Relationship));
    }

    /// <summary>CMP-007 basics: the capitals of a PascalCase name (<c>OrderLines</c> → <c>ol</c>), else its first letter.</summary>
    internal static string Alias(string name, ISet<string> used)
    {
        var letters = new StringBuilder();
        foreach (var (character, i) in name.Select((c, i) => (c, i)))
        {
            if (char.IsLetter(character) && (i == 0 || char.IsUpper(character) || name[i - 1] == '_'))
            {
                letters.Append(char.ToLowerInvariant(character));
            }
        }

        var stem = letters.Length == 0 ? "t" : letters.ToString();
        var alias = stem;
        for (var n = 2; used.Contains(alias) || SyntaxFacts.ReservedKeywords.Contains(alias); n++)
        {
            alias = stem + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return alias;
    }

    private static IEnumerable<CompletionItem> Targets(
        CatalogueSnapshot catalogue, List<DbForeignKey> relationships, List<(SourceBinding Source, DbObject Object, string Name)> earlier, HashSet<string> used)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, existing, existingName) in earlier)
        {
            foreach (var key in relationships.Where(k => k.FromObjectId == existing.ObjectId || k.ToObjectId == existing.ObjectId))
            {
                var targetId = key.FromObjectId == existing.ObjectId ? key.ToObjectId : key.FromObjectId;
                if (catalogue.FindById(targetId) is not { } target)
                {
                    continue;
                }

                var alias = Alias(target.Name, used);
                foreach (var condition in Conditions([key], target, alias, existing, existingName))
                {
                    var label = Display(catalogue, target);
                    if (seen.Add(label + "\u0001" + condition.Text))
                    {
                        yield return new CompletionItem(label, CompletionItemKind.Join, $"ON {condition.Text}", $"{label} AS {alias} ON {condition.Text}", condition.Relationship);
                    }
                }
            }
        }
    }

    /// <summary>Each relationship between the pair, either direction, as <c>new.col = existing.col [AND …]</c>.</summary>
    private static IEnumerable<(string Text, string Relationship)> Conditions(
        IEnumerable<DbForeignKey> relationships, DbObject joined, string joinedName, DbObject existing, string existingName)
    {
        foreach (var key in relationships)
        {
            if (key.FromObjectId == joined.ObjectId && key.ToObjectId == existing.ObjectId)
            {
                yield return (Equate(joinedName, key.FromColumns, existingName, key.ToColumns), key.Name);
            }

            if (key.FromObjectId == existing.ObjectId && key.ToObjectId == joined.ObjectId)
            {
                yield return (Equate(joinedName, key.ToColumns, existingName, key.FromColumns), key.Name);
            }
        }
    }

    private static string Equate(string left, ImmutableArray<string> leftColumns, string right, ImmutableArray<string> rightColumns) =>
        string.Join(" AND ", leftColumns.Zip(rightColumns, (l, r) => $"{left}.{SchemaCompletionService.Quote(l)} = {right}.{SchemaCompletionService.Quote(r)}"));

    private static string Display(CatalogueSnapshot catalogue, DbObject item) =>
        string.Equals(item.Schema, "dbo", StringComparison.OrdinalIgnoreCase) || string.Equals(item.Schema, catalogue.DefaultSchema, StringComparison.OrdinalIgnoreCase)
            ? SchemaCompletionService.Quote(item.Name)
            : $"{SchemaCompletionService.Quote(item.Schema)}.{SchemaCompletionService.Quote(item.Name)}";

    /// <summary>The name a source is referred to by, as written: its alias, else its table name.</summary>
    private static string Written(SyntaxTree tree, SourceBinding source)
    {
        var node = tree.Root.DescendantNodes().FirstOrDefault(n => n.Span == source.Span && n.Kind == SyntaxKind.NamedTableSource);
        var alias = node?.ChildNodes().LastOrDefault(n => n.Kind == SyntaxKind.Alias)?.ChildTokens().LastOrDefault(t => t.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken);
        var name = alias ?? node?.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.MultipartName)?.ChildTokens().LastOrDefault(t => t.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken);
        return name?.Text ?? source.ExposedName;
    }

    private static SyntaxNode? EnclosingScope(SyntaxTree tree, SyntaxNode node)
    {
        for (var parent = node.Parent(tree); parent is not null; parent = parent.Parent(tree))
        {
            if (CompletionContextResolver.IsScope(parent.Kind))
            {
                return parent;
            }
        }

        return null;
    }

    private enum SiteKind
    {
        AfterJoin,
        AfterSource,
        AfterOn,
    }

    private sealed record Site(SiteKind Kind, SyntaxNode Join, SyntaxNode? Source);

    /// <summary>Where the caret is relative to the innermost join clause, if at one of the three positions.</summary>
    private static Site? Locate(SyntaxTree tree, int position)
    {
        var tokens = tree.Root.DescendantTokens().Where(t => t.Kind != SyntaxKind.EndOfFileToken && t.Span.End <= position).ToList();
        if (tokens.Count == 0)
        {
            return null;
        }

        var last = tokens[^1];
        if (last.Span.End == position && last.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken)
        {
            if (tokens.Count < 2)
            {
                return null;
            }

            last = tokens[^2]; // a word being typed: look at what precedes it
        }

        var join = tree.Root.DescendantNodes().LastOrDefault(n => n.Kind == SyntaxKind.JoinClause && n.Span.Start <= last.Span.Start && last.Span.End <= n.Span.End);
        if (join is null)
        {
            return null;
        }

        var source = join.ChildNodes().FirstOrDefault(n => n.Kind is SyntaxKind.NamedTableSource or SyntaxKind.DerivedTableSource or SyntaxKind.FunctionTableSource);
        var on = join.ChildNodes().FirstOrDefault(n => n.Kind == SyntaxKind.OnClause);
        if (source is null && last.Text.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
        {
            return new Site(SiteKind.AfterJoin, join, null);
        }

        if (source is not null && on is null && last.Span.End == source.Span.End)
        {
            return new Site(SiteKind.AfterSource, join, source);
        }

        if (source is not null && on is not null && ReferenceEquals(last, on.FirstToken) && last.Text.Equals("ON", StringComparison.OrdinalIgnoreCase))
        {
            return new Site(SiteKind.AfterOn, join, source);
        }

        return null;
    }
}
