using System.Globalization;

namespace SqlCompanion.History;

/// <summary>
/// HIS-002: the one search box. Words must all occur in the text or the file name, in any order, ignoring case;
/// <c>"quoted words"</c> must occur together. Fields narrow it: <c>server:</c>, <c>db:</c>, <c>file:</c> (contains),
/// <c>after:</c> and <c>before:</c> (a date, <c>today</c>, <c>yesterday</c>, or <c>7d</c> for seven days ago).
/// </summary>
public sealed record HistoryFilter
{
    public IReadOnlyList<string> Terms { get; private init; } = [];

    public string? Server { get; private init; }

    public string? Database { get; private init; }

    public string? File { get; private init; }

    /// <summary>From the start of this day.</summary>
    public DateTimeOffset? After { get; private init; }

    /// <summary>Before the start of this day.</summary>
    public DateTimeOffset? Before { get; private init; }

    public static HistoryFilter Everything { get; } = new();

    /// <summary>Reads the box; <paramref name="problem"/> says what is wrong with a date, in words for the user.</summary>
    /// <param name="text">What the user typed.</param>
    /// <param name="time">Clock and time zone: dates are the user's days.</param>
    /// <param name="problem">Null when the filter is usable.</param>
    public static HistoryFilter Parse(string? text, TimeProvider time, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(time);
        problem = null;
        var terms = new List<string>();
        var filter = Everything;
        foreach (var (field, value) in Split(text ?? string.Empty))
        {
            switch (field)
            {
                case null:
                    terms.Add(value);
                    break;
                case "server":
                    filter = filter with { Server = value };
                    break;
                case "db":
                    filter = filter with { Database = value };
                    break;
                case "file":
                    filter = filter with { File = value };
                    break;
                default:
                    if (StartOfDay(value, time) is not { } day)
                    {
                        problem ??= $"'{value}' is not a date: use 2026-12-31, today, yesterday or 7d.";
                    }
                    else
                    {
                        filter = field == "after" ? filter with { After = day } : filter with { Before = day };
                    }

                    break;
            }
        }

        return filter with { Terms = terms };
    }

    public bool MatchesTime(DateTimeOffset savedAt) => !(savedAt < After) && !(savedAt >= Before);

    public bool MatchesConnection(string? server, string? database) =>
        (Server is null || Contains(server, Server)) && (Database is null || Contains(database, Database));

    public bool MatchesDocument(HistoryDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return File is null || Contains(document.Title, File) || Contains(document.Path, File);
    }

    public bool MatchesText(string text, HistoryDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Terms.All(t => Contains(text, t) || Contains(document.Title, t));
    }

    private static bool Contains(string? text, string value) => text is not null && text.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<(string? Field, string Value)> Split(string text)
    {
        var position = 0;
        while (position < text.Length)
        {
            if (char.IsWhiteSpace(text[position]))
            {
                position++;
                continue;
            }

            string? field = null;
            foreach (var name in new[] { "server", "db", "file", "after", "before" })
            {
                if (string.Compare(text, position, name + ":", 0, name.Length + 1, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    field = name;
                    position += name.Length + 1;
                    break;
                }
            }

            int end;
            if (position < text.Length && text[position] == '"')
            {
                position++;
                end = text.IndexOf('"', position);
                end = end < 0 ? text.Length : end; // still being typed
            }
            else
            {
                end = position;
                while (end < text.Length && !char.IsWhiteSpace(text[end]))
                {
                    end++;
                }
            }

            if (end > position)
            {
                yield return (field, text[position..end]);
            }

            position = end + 1;
        }
    }

    private static DateTimeOffset? StartOfDay(string value, TimeProvider time)
    {
        var today = time.GetLocalNow().Date;
        DateTime day;
        if (value.Equals("today", StringComparison.OrdinalIgnoreCase))
        {
            day = today;
        }
        else if (value.Equals("yesterday", StringComparison.OrdinalIgnoreCase))
        {
            day = today.AddDays(-1);
        }
        else if (value.Length is > 1 and <= 5 && char.ToUpperInvariant(value[^1]) == 'D' && int.TryParse(value[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var days))
        {
            day = today.AddDays(-days);
        }
        else if (!DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
        {
            return null;
        }

        return new DateTimeOffset(day, time.LocalTimeZone.GetUtcOffset(day));
    }
}
