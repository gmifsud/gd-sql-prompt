using System;
using System.Collections.Generic;
using System.Linq;

namespace SqlCompanion.Spikes.S1.Analysis;

/// <summary>A finding as the analysis panel lists it. Line and column count from 1, as the editor's status bar does.</summary>
public sealed class FindingRow
{
    public FindingRow(string code, string message, int severity, int line, int column, object? source = null)
    {
        Code = code;
        Message = message;
        Severity = severity;
        Line = line;
        Column = column;
        Source = source;
    }

    public string Code { get; }

    public string Message { get; }

    /// <summary>LSP severity: 1 error, 2 warning, 3 information, 4 hint.</summary>
    public int Severity { get; }

    public int Line { get; }

    public int Column { get; }

    /// <summary>Where the finding is in the editor.</summary>
    public object? Source { get; }

    public string SeverityText => Severity switch
    {
        1 => "Error",
        2 => "Warning",
        3 => "Information",
        _ => "Hint",
    };

    public string Location => $"Ln {Line}, Col {Column}";

    /// <summary>What a screen reader says for the row.</summary>
    public override string ToString() => $"{SeverityText} {Code}, line {Line}: {Message}";
}

/// <summary>The analysis panel's list (ANA-010), apart from the window that shows it.</summary>
public static class FindingList
{
    /// <summary>The most severe first, then in the order of the text.</summary>
    public static List<FindingRow> Sort(IEnumerable<FindingRow> rows) =>
        rows.OrderBy(r => r.Severity).ThenBy(r => r.Line).ThenBy(r => r.Column).ThenBy(r => r.Code, StringComparer.Ordinal).ToList();

    /// <summary>
    /// The row to select in a new list: the same finding, wherever editing moved it; when it is gone, the one that took its
    /// place, so that working down the list goes on from there. -1 for none.
    /// </summary>
    public static int Reselect(IReadOnlyList<FindingRow> before, int selected, IReadOnlyList<FindingRow> after)
    {
        if (after.Count == 0)
        {
            return -1;
        }

        if (selected < 0 || selected >= before.Count)
        {
            return 0;
        }

        var was = before[selected];
        var same = Enumerable.Range(0, after.Count)
            .Where(i => after[i].Code == was.Code && after[i].Message == was.Message)
            .ToList();

        // Of findings that read alike, the nth stays the nth unless one was added or removed; then the nearest.
        var alike = before.Where(r => r.Code == was.Code && r.Message == was.Message).ToList();
        if (same.Count == alike.Count && same.Count > 0)
        {
            return same[alike.IndexOf(was)];
        }

        return same.Count > 0 && same.Count > alike.Count
            ? same.OrderBy(i => Math.Abs(after[i].Line - was.Line)).First()
            : Math.Min(selected, after.Count - 1);
    }

    /// <summary><c>3 findings: 1 error, 2 warnings</c>.</summary>
    public static string Summarise(IReadOnlyCollection<FindingRow> rows)
    {
        if (rows.Count == 0)
        {
            return "No findings";
        }

        var kinds = rows.GroupBy(r => r.Severity).OrderBy(g => g.Key).Select(g => (g.Key, Count: g.Count())).Select(g => g.Key switch
        {
            1 => Count(g.Count, "error"),
            2 => Count(g.Count, "warning"),
            3 => $"{g.Count} information",
            _ => Count(g.Count, "hint"),
        });
        return $"{Count(rows.Count, "finding")}: {string.Join(", ", kinds)}";
    }

    private static string Count(int count, string what) => $"{count} {what}{(count == 1 ? string.Empty : "s")}";
}
