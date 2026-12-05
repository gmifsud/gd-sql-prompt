using System.Collections.Concurrent;
using System.Xml.Linq;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Snippets;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Tests;

/// <summary>SNP-001–004: snippet syntax, the built-in and custom libraries, and snippet completion.</summary>
public sealed class SnippetTests : IDisposable
{
    /// <summary>Snippets that are fragments of a statement, with the SQL that completes them for a parse check.</summary>
    internal static readonly Dictionary<string, (string Before, string After)> FragmentContexts = new(StringComparer.Ordinal)
    {
        ["ij"] = ("SELECT * FROM dbo.A AS a ", "a.Id;"),
        ["lj"] = ("SELECT * FROM dbo.A AS a ", "a.Id;"),
        ["ex"] = ("SELECT 1 WHERE ", ";"),
        ["case"] = ("SELECT ", " FROM dbo.A;"),
        ["rn"] = ("SELECT ", " FROM dbo.A;"),
    };

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sqlc-snippets-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ───────────────────────────── syntax (SNP-004) ─────────────────────────────

    [Theory]
    [InlineData("SELECT $1 FROM t", "SELECT  FROM t", 14)]
    [InlineData("SELECT ${1:*} FROM ${2:dbo.T}$0", "SELECT * FROM dbo.T", 19)]
    [InlineData("${1|ASC,DESC|}", "ASC", 3)]
    [InlineData("a$0b", "ab", 1)]
    [InlineData("a${0}b", "ab", 1)]
    [InlineData("OUTPUT $action, \\$1, a\\}b, c\\\\d", "OUTPUT $action, $1, a}b, c\\d", 28)]
    [InlineData("${1:unclosed", "${1:unclosed", 12)]
    [InlineData("${1:a${2:b}c}", "abc", 3)]
    [InlineData("${x}", "${x}", 4)]
    public void Parse_ExpandsDefaultsAndPlacesTheCursor(string body, string expanded, int cursor)
    {
        var text = SnippetSyntax.ExpandPlain(SnippetSyntax.Parse(body), out var at);

        Assert.Equal(expanded, text);
        Assert.Equal(cursor, at);
    }

    [Fact]
    public void LinkedFields_ShareTheFirstNonEmptyDefault()
    {
        var parts = SnippetSyntax.Parse("JOIN ${1:t} ON $1.Id = ${2:x}.Id AND ${1}.k = 1");

        Assert.Equal("JOIN t ON t.Id = x.Id AND t.k = 1", SnippetSyntax.ExpandPlain(parts, out _));
        Assert.Equal([1, 2], SnippetSyntax.Defaults(parts).Keys);
    }

    [Fact]
    public void VsSnippetXml_IsWellFormed_OneLiteralPerField_LinkedFieldsShareIt()
    {
        var parts = SnippetSyntax.Parse("SELECT ${1:a} FROM ${2:t] ]]>} WHERE $1 = $$x$0");

        var xml = XDocument.Parse(SnippetSyntax.ToVsSnippetXml("s<1", "Title & more", "d", parts));
        XNamespace ns = "http://schemas.microsoft.com/VisualStudio/2005/CodeSnippet";

        Assert.Equal("s<1", xml.Descendants(ns + "Shortcut").Single().Value);
        Assert.Equal("Title & more", xml.Descendants(ns + "Title").Single().Value);
        Assert.Equal([("f1", "a"), ("f2", "t] ]]>")], xml.Descendants(ns + "Literal").Select(l => (l.Element(ns + "ID")!.Value, l.Element(ns + "Default")!.Value)));
        Assert.Equal("SELECT $f1$ FROM $f2$ WHERE $f1$ = $$$$x$end$", xml.Descendants(ns + "Code").Single().Value);
        Assert.Equal("SQL", xml.Descendants(ns + "Code").Single().Attribute("Language")!.Value);
    }

    // ───────────────────────────── built-in library (SNP-001) ─────────────────────────────

    [Fact]
    public void BuiltIns_HaveUniqueShortcuts_Titles_AndAllFourCategories()
    {
        var builtIns = SnippetLibrary.BuiltInSnippets;

        Assert.Equal(builtIns.Length, builtIns.Select(s => s.Shortcut).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(builtIns, s => Assert.False(string.IsNullOrWhiteSpace(s.Title)));
        Assert.Equal(["Definition", "Diagnostics", "Query", "Transaction and control"], builtIns.Select(s => s.Category).Distinct().Order(StringComparer.Ordinal));
        Assert.All(FragmentContexts.Keys, k => Assert.Contains(builtIns, s => s.Shortcut == k));
    }

    public static TheoryData<string> BuiltInShortcuts() => [.. SnippetLibrary.BuiltInSnippets.Select(s => s.Shortcut)];

    [Theory]
    [MemberData(nameof(BuiltInShortcuts))]
    public void EveryBuiltIn_ExpandsToSqlThatParses_WithAFinalCursor(string shortcut)
    {
        var snippet = SnippetLibrary.BuiltInSnippets.Single(s => s.Shortcut == shortcut);
        var parts = SnippetSyntax.Parse(snippet.Body);
        var sql = Completed(shortcut, SnippetSyntax.ExpandPlain(parts, out _));

        Assert.Contains(parts, p => p.Kind == SnippetPartKind.FinalCursor);
        Assert.Empty(SyntaxTree.Parse(sql).Diagnostics);
    }

    internal static string Completed(string shortcut, string expanded) =>
        FragmentContexts.TryGetValue(shortcut, out var context) ? context.Before + expanded + context.After : expanded;

    // ───────────────────────────── custom snippets (SNP-002) ─────────────────────────────

    [Fact]
    public void CustomSnippets_AddAndOverride_LaterFilesWin_ArrayBodiesJoin()
    {
        Write("a.json", """{ "snippets": [ { "shortcut": "ssf", "title": "Mine", "body": "SELECT TOP 10 * FROM $1" } ] }""");
        Write("b.json", """
            // comments and trailing commas are fine
            { "snippets": [
                { "shortcut": "audit", "category": "Team", "body": ["SELECT *", "FROM dbo.Audit;$0"] },
                { "shortcut": "SSF", "title": "Theirs", "body": "SELECT 1" },
            ] }
            """);

        var snippets = Library().Snippets;

        Assert.Equal(("Theirs", "b.json"), snippets.Where(s => s.Shortcut.Equals("ssf", StringComparison.OrdinalIgnoreCase)).Select(s => (s.Title, s.Source)).Single());
        Assert.Equal(("SELECT *\nFROM dbo.Audit;$0", "Team"), snippets.Where(s => s.Shortcut == "audit").Select(s => (s.Body, s.Category)).Single());
        Assert.Equal(SnippetLibrary.BuiltInSnippets.Length + 1, snippets.Length);
    }

    [Fact]
    public void InvalidFilesAndEntries_AreSkipped_AndReportedByFileName()
    {
        Write("broken.json", "{ not json");
        Write("partial.json", """{ "snippets": [ { "shortcut": "ok", "body": "x" }, { "shortcut": "two words", "body": "x" }, { "body": "no shortcut" } ] }""");

        var snippets = Library().Snippets;

        Assert.Contains(snippets, s => s.Shortcut == "ok");
        Assert.Contains(_log, l => l.Contains("broken.json could not be read", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.Contains("partial.json: 1 loaded, 2 skipped", StringComparison.Ordinal));
    }

    [Fact]
    public void AChangedFile_IsReloaded_AfterTheRefreshInterval()
    {
        var time = new ManualTime();
        var library = Library(time);
        Assert.DoesNotContain(library.Snippets, s => s.Shortcut == "fresh");

        Write("new.json", """{ "snippets": [ { "shortcut": "fresh", "body": "SELECT 1;\r\n$0" } ] }""");
        Assert.DoesNotContain(library.Snippets, s => s.Shortcut == "fresh"); // within the interval: no file system check

        time.Advance(SnippetLibrary.RefreshInterval);
        Assert.Equal("SELECT 1;\n$0", library.Snippets.Single(s => s.Shortcut == "fresh").Body);
    }

    // ───────────────────────────── completion (SNP-003) ─────────────────────────────

    [Fact]
    public async Task TypingAShortcutPrefix_OffersMatchingSnippets_WithTemplateAndPreview()
    {
        var items = await CompleteAsync("ss|");

        var ssf = Assert.Single(items, i => i.Label == "ssf");
        Assert.Equal(CompletionItemKind.Snippet, ssf.Kind);
        Assert.Equal("SELECT * FROM ${1:dbo.TableName}$0", ssf.InsertText);
        Assert.Contains("SELECT * FROM dbo.TableName", ssf.Documentation, StringComparison.Ordinal);
        Assert.DoesNotContain(items, i => i.Kind == CompletionItemKind.Snippet && !i.Label.StartsWith("ss", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, i => i.Kind == CompletionItemKind.Keyword); // the inner items stay
    }

    [Theory]
    [InlineData("SELECT x.ss| FROM t AS x")] // a column after a dot, never a template
    [InlineData("SELECT 'ss|'")]
    [InlineData("-- ss|")]
    public async Task SnippetsAreNotOffered_AfterADot_OrInStringsAndComments(string marked) =>
        Assert.DoesNotContain(await CompleteAsync(marked), i => i.Kind == CompletionItemKind.Snippet);

    [Fact]
    public async Task AnExplicitRequestWithNoWord_OffersEverySnippet()
    {
        var items = await CompleteAsync("SELECT 1;\n|");

        Assert.Equal(SnippetLibrary.BuiltInSnippets.Length, items.Count(i => i.Kind == CompletionItemKind.Snippet));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static async Task<IReadOnlyList<CompletionItem>> CompleteAsync(string marked)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var service = new SnippetCompletionService(new KeywordCompletionService(), new SnippetLibrary([]));
        var result = await service.GetCompletionsAsync(new DocumentSnapshot("file:///a.sql", 1, marked.Remove(position, 1)), position, Ct);
        return result.Items;
    }

    private SnippetLibrary Library(TimeProvider? time = null) => new([_directory], _log.Enqueue, time);

    private void Write(string name, string content)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(Directory.GetFiles(_directory).Length)); // distinct fingerprints
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 5, 6, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
