using System.Collections.Immutable;

namespace SqlCompanion.Engine.Analysis;

/// <summary>
/// ANA-009: which fixes apply to a part of a document. The rules make the fixes (<see cref="Diagnostic.Fix"/>), because
/// they know the structure they report on.
/// </summary>
public static class QuickFixes
{
    /// <summary>The findings with a fix that touch <paramref name="range"/>; an empty range is a caret.</summary>
    public static ImmutableArray<Diagnostic> In(ImmutableArray<Diagnostic> found, TextSpan range) =>
        [.. found.Where(d => d.Fix is not null && d.Span.Start <= range.End && range.Start <= d.Span.End)];

    /// <summary>
    /// The findings in <paramref name="range"/> that can be fixed together without anybody looking at each: certain fixes
    /// only. Of two that overlap, as in <c>NULL = CASE WHEN a = NULL …</c>, the first; the other is found again afterwards.
    /// </summary>
    public static ImmutableArray<Diagnostic> Together(ImmutableArray<Diagnostic> found, TextSpan range)
    {
        var chosen = ImmutableArray.CreateBuilder<Diagnostic>();
        var end = 0;
        foreach (var diagnostic in In(found, range).Where(d => d.Fix!.IsCertain).OrderBy(d => d.Fix!.Edit.Span.Start))
        {
            if (diagnostic.Fix!.Edit.Span.Start >= end)
            {
                chosen.Add(diagnostic);
                end = diagnostic.Fix.Edit.Span.End;
            }
        }

        return chosen.ToImmutable();
    }
}

/// <summary>The one known name a misspelt name is close to.</summary>
internal static class NameSuggestion
{
    /// <summary>
    /// The nearest of <paramref name="known"/>; null when none is near or two are equally near. Near is one edit, or two from
    /// six characters on, where an edit adds, drops or changes a letter or swaps two neighbours. Digits must agree:
    /// <c>Sales2023</c> is no misspelling of <c>Sales2024</c>.
    /// </summary>
    public static string? Nearest(string written, IEnumerable<string> known)
    {
        var limit = written.Length switch { < 3 => 0, < 6 => 1, _ => 2 };
        string? nearest = null;
        var isTie = false;
        foreach (var name in known)
        {
            if (Math.Abs(name.Length - written.Length) > limit)
            {
                continue;
            }

            var distance = Distance(written, name, limit);
            if (distance > limit || !Digits(name).SequenceEqual(Digits(written)))
            {
                continue;
            }

            if (nearest is null || distance < limit)
            {
                (nearest, isTie, limit) = (name, false, distance);
            }
            else
            {
                isTie |= !name.Equals(nearest, StringComparison.OrdinalIgnoreCase);
            }
        }

        return isTie ? null : nearest;
    }

    private static IEnumerable<char> Digits(string name) => name.Where(char.IsAsciiDigit);

    /// <summary>
    /// Optimal string alignment distance, whatever the case, or any number above <paramref name="limit"/>. The lowest
    /// number of a row never falls from one row to the next (a swap costs what the change of its first letter did), so most
    /// names are done after a few letters, which matters with thousands of tables.
    /// </summary>
    private static int Distance(string a, string b, int limit)
    {
        var width = b.Length + 1;
        Span<int> rows = width <= 129 ? stackalloc int[3 * width] : new int[3 * width];
        var before = rows[..width];
        var previous = rows.Slice(width, width);
        var current = rows[(2 * width)..];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var lowest = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(previous[j], current[j - 1]) + 1, previous[j - 1] + (Same(a[i - 1], b[j - 1]) ? 0 : 1));
                if (i > 1 && j > 1 && Same(a[i - 1], b[j - 2]) && Same(a[i - 2], b[j - 1]))
                {
                    current[j] = Math.Min(current[j], before[j - 2] + 1);
                }

                lowest = Math.Min(lowest, current[j]);
            }

            if (lowest > limit)
            {
                return lowest;
            }

            var oldest = before;
            before = previous;
            previous = current;
            current = oldest;
        }

        return previous[b.Length];

        static bool Same(char x, char y) => char.ToUpperInvariant(x) == char.ToUpperInvariant(y);
    }
}
