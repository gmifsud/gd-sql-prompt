using SqlCompanion.Spikes.S1.Analysis;

namespace SqlCompanion.S1.EngineConnection.Tests;

/// <summary>ANA-010: the analysis panel's list, apart from the window that shows it.</summary>
public sealed class FindingListTests
{
    [Fact]
    public void TheMostSevereComeFirst_ThenTheOrderOfTheText()
    {
        var rows = FindingList.Sort([Row("C", 2, line: 1, column: 9), Row("B", 2, line: 1, column: 3), Row("D", 4, line: 1), Row("A", 1, line: 8), Row("E", 2, line: 12)]);
        Assert.Equal(["A", "B", "C", "E", "D"], rows.Select(r => r.Code));
    }

    [Theory]
    [InlineData(new int[0], "No findings")]
    [InlineData(new[] { 2 }, "1 finding: 1 warning")]
    [InlineData(new[] { 2, 1, 2, 3, 4, 4 }, "6 findings: 1 error, 2 warnings, 1 information, 2 hints")]
    public void TheSummaryCountsBySeverity(int[] severities, string expected) =>
        Assert.Equal(expected, FindingList.Summarise([.. severities.Select(s => Row("X", s))]));

    [Fact]
    public void TheSelectionStaysOnTheSameFinding_WhereverEditingMovedIt()
    {
        FindingRow[] before = [Row("A", 2, 1), Row("B", 2, 5)];
        Assert.Equal(2, FindingList.Reselect(before, 1, [Row("A", 2, 1), Row("C", 2, 3), Row("B", 2, 40)]));
        Assert.Equal(0, FindingList.Reselect(before, 1, [Row("B", 2, 4)]));
    }

    [Fact]
    public void OfFindingsThatReadAlike_TheNthStaysSelected()
    {
        FindingRow[] before = [Row("N", 2, 1), Row("N", 2, 2), Row("N", 2, 3)];
        Assert.Equal(1, FindingList.Reselect(before, 1, [Row("N", 2, 11), Row("N", 2, 12), Row("N", 2, 13)])); // ten lines were added above
        Assert.Equal(2, FindingList.Reselect(before, 1, [Row("N", 2, 0), Row("N", 2, 1), Row("N", 2, 2), Row("N", 2, 3)])); // one more: the nearest
    }

    [Fact]
    public void AFixedFinding_HandsTheSelectionToTheNextOne()
    {
        FindingRow[] before = [Row("N", 2, 1), Row("N", 2, 2), Row("N", 2, 3)];
        Assert.Equal(1, FindingList.Reselect(before, 1, [Row("N", 2, 1), Row("N", 2, 3)]));
        Assert.Equal(1, FindingList.Reselect(before, 2, [Row("N", 2, 1), Row("N", 2, 2)])); // it was the last
        Assert.Equal(-1, FindingList.Reselect(before, 0, []));
        Assert.Equal(0, FindingList.Reselect([], -1, before));
    }

    [Fact]
    public void ARowReadsAsASentence() => Assert.Equal("Warning SQLC0301, line 7: DELETE …", new FindingRow("SQLC0301", "DELETE …", 2, 7, 1).ToString());

    private static FindingRow Row(string code, int severity, int line = 1, int column = 1) => new(code, "message", severity, line, column);
}
