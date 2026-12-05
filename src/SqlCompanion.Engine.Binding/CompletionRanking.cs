using System.Collections.Immutable;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// CMP-011: relevance tiers, lower first. The tier says what fits the position (scope and syntax); usage history only
/// reorders items within a tier, never across one, so a frequently chosen keyword cannot bury a column in a select list.
/// </summary>
public static class CompletionRanking
{
    /// <summary>A join condition, or a joined table with its condition, where a join is being written.</summary>
    public const int Join = 0;

    /// <summary>The one kind of name the syntax requires: a database after <c>USE</c>.</summary>
    public const int Expected = 5;

    /// <summary>A column of a source in the caret's own query block.</summary>
    public const int Column = 10;

    /// <summary>A column of a source in an enclosing query block (correlated subquery).</summary>
    public const int OuterColumn = 15;

    /// <summary>A name the script itself defines where a table is expected: a CTE or a temp table.</summary>
    public const int LocalName = 20;

    /// <summary>A variable in an expression.</summary>
    public const int Variable = 25;

    /// <summary>A source's exposed name (alias or table) in an expression, to qualify a column with.</summary>
    public const int SourceName = 30;

    /// <summary>An object reached by a one-part name: the default schema or <c>dbo</c>.</summary>
    public const int DefaultSchemaObject = 40;

    /// <summary>An object in another schema (two-part name).</summary>
    public const int OtherSchemaObject = 45;

    /// <summary>A variable where a table or procedure is expected (a table variable, <c>EXEC @rc =</c>).</summary>
    public const int VariableAsObject = 47;

    public const int Schema = 50;

    public const int Database = 55;

    public const int Snippet = 60;

    public const int Keyword = 70;

    /// <summary>The tier of an item that does not set <see cref="CompletionItem.Relevance"/>.</summary>
    public static int Default(CompletionItemKind kind) => kind switch
    {
        CompletionItemKind.Join => Join,
        CompletionItemKind.Column => Column,
        CompletionItemKind.Variable => Variable,
        CompletionItemKind.Table or CompletionItemKind.View or CompletionItemKind.Function or CompletionItemKind.Procedure => DefaultSchemaObject,
        CompletionItemKind.Schema => Schema,
        CompletionItemKind.Database => Database,
        CompletionItemKind.Snippet => Snippet,
        _ => Keyword,
    };

    public static int TierOf(CompletionItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Relevance ?? Default(item.Kind);
    }

    /// <summary>
    /// Orders <paramref name="items"/> by tier, then by usage (most used first), then by label — case-insensitively,
    /// then ordinally, so the order is total and repeatable. Join suggestions keep the order they were produced in
    /// (nearest source first) after usage; equal items keep their relative order.
    /// </summary>
    public static ImmutableArray<CompletionItem> Rank(ImmutableArray<CompletionItem> items, UsageHistory? usage = null)
    {
        if (items.Length < 2)
        {
            return items;
        }

        var scores = usage?.ScoresOf(items);
        var order = new int[items.Length];
        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        var tiers = new int[items.Length];
        for (var i = 0; i < tiers.Length; i++)
        {
            tiers[i] = TierOf(items[i]);
        }

        Array.Sort(order, (a, b) =>
        {
            var compared = tiers[a].CompareTo(tiers[b]);
            if (compared == 0 && scores is not null)
            {
                compared = scores[b].CompareTo(scores[a]);
            }

            if (compared == 0 && tiers[a] != Join) // join alternatives arrive nearest source first: that order stands
            {
                compared = StringComparer.OrdinalIgnoreCase.Compare(items[a].Label, items[b].Label);
                if (compared == 0)
                {
                    compared = StringComparer.Ordinal.Compare(items[a].Label, items[b].Label);
                }
            }

            return compared == 0 ? a.CompareTo(b) : compared;
        });

        var builder = ImmutableArray.CreateBuilder<CompletionItem>(items.Length);
        foreach (var index in order)
        {
            builder.Add(items[index]);
        }

        return builder.MoveToImmutable();
    }
}

/// <summary>
/// CMP-011: returns another completion service's items in rank order (<see cref="CompletionRanking.Rank"/>). Hosts
/// keep that order — the LSP server sends it as <c>sortText</c>.
/// </summary>
public sealed class RankedCompletionService(ICompletionService inner, UsageHistory? usage = null) : ICompletionService
{
    public async ValueTask<CompletionResult> GetCompletionsAsync(DocumentSnapshot document, int position, CancellationToken cancellationToken)
    {
        var result = await inner.GetCompletionsAsync(document, position, cancellationToken).ConfigureAwait(false);
        return result.Items.Length < 2 ? result : result with { Items = CompletionRanking.Rank(result.Items, usage) };
    }
}
