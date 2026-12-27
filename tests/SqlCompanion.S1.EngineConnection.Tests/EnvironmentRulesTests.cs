using SqlCompanion.Spikes.S1.Environments;

namespace SqlCompanion.S1.EngineConnection.Tests;

/// <summary>ENV-001: which label a connection gets, how a mistake in the file shows, and what marking a connection writes.</summary>
public sealed class EnvironmentRulesTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("sqlc-environments-").FullName;
    private readonly List<string> _log = [];

    private string FilePath => Path.Combine(_directory, "nested", "environments.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string? Name(EnvironmentRules rules, string? server, string? database = "Shop")
    {
        Assert.Null(rules.Problem);
        return rules.Classify(server, database)?.Name;
    }

    [Fact]
    public void FirstMatchingRule_Decides()
    {
        var rules = EnvironmentRules.Parse("""
            { // order matters
              "rules": [
                { "server": "sql01", "database": "*_test", "environment": "test" },
                { "server": "SQL-PROD-?", "environment": "production" },
                { "server": "sandbox-prod", "environment": "none" },
                { "server": "*prod*", "environment": "Production (other)" },
              ] } // the end
            """);

        Assert.Equal("test", Name(rules, "SQL01", "Shop_Test"));
        Assert.Null(Name(rules, "sql01", "Shop"));
        Assert.Null(Name(rules, "sql01", null)); // a database rule needs a known database
        Assert.Equal("production", Name(rules, "sql-prod-1"));
        Assert.Equal("Production (other)", Name(rules, "sql-prod-10", null));
        Assert.Null(Name(rules, "sandbox-prod"));
        Assert.Null(Name(rules, null));
    }

    [Theory]
    [InlineData("*", "", true)]
    [InlineData("", "", true)]
    [InlineData("", "a", false)]
    [InlineData("a", "", false)]
    [InlineData("?", "", false)]
    [InlineData("a*b*c", "aXbXbc", true)]
    [InlineData("a*b*c", "aXbXbd", false)]
    [InlineData("*ab", "aab", true)] // must backtrack
    [InlineData("**", "x", true)]
    [InlineData(@".\SQL2025", @".\sql2025", true)]
    [InlineData("a.b", "aXb", false)] // not a regular expression
    [InlineData("prod", "prod2", false)] // the whole name
    public void Wildcards_MatchTheWholeName(string pattern, string text, bool expected) =>
        Assert.Equal(expected, EnvironmentRule.IsMatch(pattern, text));

    [Fact]
    public void Wildcards_StayFastOnAHostilePattern()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(EnvironmentRule.IsMatch(string.Concat(Enumerable.Repeat("a*", 50)) + "b", new string('a', 5000)));
        Assert.InRange(watch.ElapsedMilliseconds, 0, 1000);
    }

    [Fact]
    public void Colours_ComeFromTheRule_ThenTheFile_ThenTheStandard()
    {
        var rules = EnvironmentRules.Parse("""
            { "rules": [ { "server": "a", "environment": "production", "colour": "#010203" }, { "server": "b", "environment": "Production" },
                         { "server": "c", "environment": "test" }, { "server": "d", "environment": "Reporting" } ],
              "colours": { "production": "#aabbcc" } }
            """);

        Assert.Equal(["#010203", "#AABBCC", "#1565C0", "#6A1B9A"], "abcd".Select(s => rules.Classify(s.ToString(), null)!.Colour.ToString()));
    }

    [Fact]
    public void Text_IsReadableOnEveryColour()
    {
        Assert.False(Colour("#C62828").NeedsDarkText);
        Assert.True(Colour("#F9A825").NeedsDarkText);
        for (var i = 0; i < 0x1000; i++) // every fourth bit of each channel
        {
            var colour = new EnvironmentColour((byte)((i >> 8) * 17), (byte)(((i >> 4) & 15) * 17), (byte)((i & 15) * 17));
            var contrast = colour.NeedsDarkText ? (colour.Luminance + 0.05) / 0.05 : 1.05 / (colour.Luminance + 0.05);
            Assert.True(contrast >= 4.5, $"{colour}: {contrast:F2}");
        }

        static EnvironmentColour Colour(string text) => EnvironmentColour.TryParse(text, out var colour) ? colour : throw new ArgumentException(text);
    }

    [Theory]
    [InlineData("{ \"rules\": [\n { \"server\": \"SecretServer\", ", "line 2 is not valid JSON")]
    [InlineData("[]", "line 1 is not valid JSON")]
    [InlineData("{} {}", "line 1 is not valid JSON")]
    [InlineData("{ \"rules\": {} }", "line 1: \"rules\" has the wrong type")]
    [InlineData("{ \"rule\": [] }", "line 1: the file has an unknown name")]
    [InlineData("{ \"rules\": [\n\n{ \"server\": \"SecretServer\", \"databse\": \"x\", \"environment\": \"test\" } ] }", "line 3: a rule has an unknown name")]
    [InlineData("{ \"rules\": [ { \"environment\": \"test\" } ] }", "needs a \"server\"")]
    [InlineData("{ \"rules\": [ { \"server\": \"SecretServer\" } ] }", "needs an \"environment\"")]
    [InlineData("{ \"rules\": [ { \"server\": \"SecretServer\", \"environment\": \" \" } ] }", "\"environment\" must be text")]
    [InlineData("{ \"rules\": [ { \"server\": \"SecretServer\", \"environment\": \"test\", \"colour\": \"red\" } ] }", "a colour must look like")]
    [InlineData("{ \"rules\": [ \"SecretServer\" ] }", "a rule must be an object")]
    public void Mistake_TurnsTheWholeFileOff_AndSaysWhereWithoutNames(string json, string expected)
    {
        var rules = EnvironmentRules.Parse(json);

        Assert.Contains(expected, rules.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", rules.Problem, StringComparison.Ordinal);
        Assert.Null(rules.Classify("SecretServer", null));
        Assert.Throws<InvalidOperationException>(() => EnvironmentRules.Mark(json, "x", null, "test")); // never overwritten
    }

    [Fact]
    public void Marking_WinsOverWiderRules_AndKeepsTheServersOwnDatabaseRules()
    {
        var json = """{ "rules": [ { "server": "other", "environment": "test" }, { "server": "*", "environment": "development", "colour": "#010203" } ], "colours": { "test": "#040506" } }""";
        json = EnvironmentRules.Mark(json, "sql01", "Scratch", "test");
        json = EnvironmentRules.Mark(json, "SQL01", null, "production");
        json = EnvironmentRules.Mark(json, "sql01", null, "staging"); // replaces, not adds

        var rules = EnvironmentRules.Parse(json);
        Assert.Equal(("test", "staging", "staging", "development", "test"),
            (Name(rules, "sql01", "Scratch"), Name(rules, "sql01", "Shop"), Name(rules, "sql01", null), Name(rules, "sql02"), Name(rules, "other")));
        Assert.Equal(4, rules.Rules.Count);
        Assert.Equal("#010203", rules.Classify("sql02", null)!.Colour.ToString());
        Assert.Equal("#040506", rules.Classify("other", null)!.Colour.ToString());
    }

    [Fact]
    public void MarkingNone_RemovesTheMark_AndExceptsOnlyWhereNeeded()
    {
        var marked = EnvironmentRules.Mark(null, "sql01", null, "production");
        Assert.Empty(EnvironmentRules.Parse(EnvironmentRules.Mark(marked, "sql01", null, "none")).Rules);

        var excepted = EnvironmentRules.Parse(EnvironmentRules.Mark(marked, "sql01", "Scratch", "none"));
        Assert.Null(Name(excepted, "sql01", "Scratch"));
        Assert.Equal("production", Name(excepted, "sql01", "Shop"));
    }

    [Fact]
    public void File_IsReadAgainWhenItChanges_AndReportsAProblemOnce()
    {
        var file = new EnvironmentRulesFile(FilePath, _log.Add);
        Assert.Empty(file.Refresh().Rules);
        Assert.Null(file.Current.Problem);

        Write("""{ "rules": [ { "server": "SecretServer", "environment": "test" } ] }""");
        Assert.Equal("test", Name(file.Refresh(), "secretserver"));
        Assert.Same(file.Current, file.Refresh());
        Write("{");
        Assert.NotNull(file.Refresh().Problem);
        file.Refresh();
        File.Delete(FilePath);
        Assert.Null(file.Refresh().Problem);

        Assert.Equal(3, _log.Count);
        Assert.DoesNotContain(_log, l => l.Contains("Secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void File_ThatCannotBeOpened_IsAProblem_AndRecovers()
    {
        var file = new EnvironmentRulesFile(FilePath, _log.Add);
        Write("""{ "rules": [ { "server": "a", "environment": "test" } ] }""");
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Contains("could not be opened", file.Refresh().Problem, StringComparison.Ordinal);
            file.Refresh();
        }

        Assert.Equal("test", Name(file.Refresh(), "a"));
        Assert.Equal(2, _log.Count);
    }

    [Fact]
    public void Marking_SavesTheFile_KeepsABackup_AndTellsWhenCommentsAreLost()
    {
        var file = new EnvironmentRulesFile(FilePath, _log.Add);
        Assert.False(file.Mark("a", null, "production")); // creates the folder and the file
        Assert.Equal("production", Name(file.Current, "a"));

        const string Commented = """{ /* mine */ "rules": [] }""";
        Write(Commented);
        Assert.True(file.Mark("b", "Shop", "test"));
        Assert.Equal("test", Name(file.Current, "b"));
        Assert.Equal(Commented, File.ReadAllText(FilePath + ".bak"));
        Assert.False(File.Exists(FilePath + ".new"));
    }

    private void Write(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, json);
    }
}
