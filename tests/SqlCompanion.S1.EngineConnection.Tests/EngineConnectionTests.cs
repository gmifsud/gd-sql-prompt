using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using SqlCompanion.Server.Lsp;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.S1.EngineConnection.Tests;

/// <summary>Drives the SSMS adapter's engine client against the real <c>sqlwc-lsp</c> process.</summary>
public sealed class EngineConnectionTests : IDisposable
{
    private const string Uri = "file:///C:/Users/test/AppData/Local/Temp/SQLQuery1.sql";
    private const string Renamed = "file:///C:/Work/Report.sql";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly BlockingCollection<PublishedDiagnostics> _published = [];
    private readonly ConcurrentQueue<string> _log = new();
    private readonly SemaphoreSlim _ready = new(0);
    private readonly string _profile = Directory.CreateTempSubdirectory("sqlc-s1-").FullName;
    private string _text = string.Empty;
    private int _snapshot;

    private readonly Spikes.S1.Engine.EngineConnection _engine;

    public EngineConnectionTests()
    {
        _engine = Create(ServerStartInfo);
    }

    private ProcessStartInfo ServerStartInfo()
    {
        // The engine assembly is copied next to the tests; run it with the shared runtime, as the VSIX's apphost does.
        var serverDll = typeof(LanguageServer).Assembly.Location;
        var info = new ProcessStartInfo("dotnet", $"\"{serverDll}\"");
        info.Environment["SQLCOMPANION_CATALOGUE_STORE"] = "off"; // tests never write to the user's profile
        info.Environment["SQLCOMPANION_USAGE_HISTORY"] = Path.Combine(_profile, "usage.json");
        info.Environment["SQLCOMPANION_RANKING"] = Path.Combine(_profile, "ranking.json");
        info.Environment["SQLCOMPANION_HISTORY"] = Path.Combine(_profile, "history.db");
        info.Environment["SQLCOMPANION_HISTORY_SETTINGS"] = Path.Combine(_profile, "history.json");
        info.Environment["SQLCOMPANION_RULES"] = Path.Combine(_profile, "rules.json");
        info.Environment["SQLCOMPANION_FORMAT"] = Path.Combine(_profile, "format.json");
        return info;
    }

    private Spikes.S1.Engine.EngineConnection Create(Func<ProcessStartInfo> startInfo)
    {
        var engine = new Spikes.S1.Engine.EngineConnection(startInfo, _log.Enqueue, TimeSpan.FromMilliseconds(50));
        engine.DiagnosticsPublished += _published.Add;
        engine.Ready += _ => _ready.Release();
        return engine;
    }

    private DocumentText Capture() => new(_text, Interlocked.Increment(ref _snapshot));

    [Fact]
    public void Open_PublishesDiagnosticsWithTheSnapshotTagOfThatVersion()
    {
        _text = "SELECT 'oops";
        _engine.Open(Uri, Capture);

        var published = Next();
        Assert.Equal(Uri, published.Uri);
        Assert.Equal(1, published.Version);
        Assert.Equal(1, published.Tag);
        var diagnostic = Assert.Single(published.Diagnostics);
        Assert.Equal(("SQLC0001", 0, 7, 0, 12), (diagnostic.Code, diagnostic.StartLine, diagnostic.StartCharacter, diagnostic.EndLine, diagnostic.EndCharacter));
    }

    [Fact]
    public void QueryRiskRules_ReachTheHost_WithTheSeverityFromTheRulesFile()
    {
        File.WriteAllText(Path.Combine(_profile, "rules.json"), """{ "rules": { "SQLC0302": "information" } }""");
        _text = "DELETE FROM dbo.Orders;\nUPDATE dbo.Orders SET Status = 1;";
        _engine.Open(Uri, Capture);

        Assert.Equal([("SQLC0301", 2), ("SQLC0302", 3)], Next().Diagnostics.Select(d => (d.Code, d.Severity)));
    }

    [Fact]
    public async Task Rules_AreExplained_AndTurningOneOffClearsItsFindings()
    {
        var ct = TestContext.Current.CancellationToken;
        _text = "DELETE FROM dbo.Orders;\nUPDATE dbo.Orders SET Status = 1;";
        _engine.Open(Uri, Capture);
        Assert.Equal(["SQLC0301", "SQLC0302"], Next().Diagnostics.Select(d => d.Code));

        var delete = Assert.Single(await _engine.GetRulesAsync(Uri, ct), r => r.Id == "SQLC0301");
        Assert.Equal(("warning", "warning", "default", true), (delete.Severity, delete.DefaultSeverity, delete.SetBy, delete.CanChange));
        Assert.NotEmpty(delete.Title);
        Assert.Contains("WHERE", delete.Rationale, StringComparison.Ordinal);

        Assert.Null(await _engine.SetRuleAsync(Uri, "SQLC0301", "off", ct));
        var published = Next(); // without an edit, for the version that is open
        Assert.Equal((1, "SQLC0302"), (published.Version, Assert.Single(published.Diagnostics).Code));
        Assert.Equal(1, published.Tag); // still mapped to the text it was computed for
        Assert.Contains("n=1 ", _engine.Status, StringComparison.Ordinal); // not a round trip
        delete = Assert.Single(await _engine.GetRulesAsync(Uri, ct), r => r.Id == "SQLC0301");
        Assert.Equal(("off", "personal"), (delete.Severity, delete.SetBy));

        Assert.NotNull(await _engine.SetRuleAsync(Uri, "SQLC0001", "off", ct)); // a syntax error stands
        Assert.NotNull(await _engine.SetRuleAsync(Uri, "SQLC0301", "loud", ct));
    }

    [Fact]
    public async Task Suppress_AnswersForTheTextOnScreen_AndTheReasonClearsTheFinding()
    {
        var ct = TestContext.Current.CancellationToken;
        _text = "DELETE FROM dbo.Orders;";
        _engine.Open(Uri, Capture);
        Assert.Single(Next().Diagnostics);
        Assert.True(Assert.Single(await _engine.GetRulesAsync(Uri, ct), r => r.Id == "SQLC0301").CanSuppress);

        _text = "SELECT 1;\r\n" + _text; // typed since, and not sent yet
        var text = Capture();
        var comment = await _engine.SuppressAsync(Uri, text, 11, "SQLC0301", ct);
        Assert.Equal((null, text.Tag, 11, "-- sqlwc-ignore SQLC0301: \r\n", 26), (comment.Problem, comment.Tag, comment.Start, comment.Text, comment.Caret));
        Assert.Single(Next().Diagnostics);

        _text = _text.Insert(comment.Start, comment.Text.Insert(comment.Caret, "emptied before every load"));
        Assert.NotNull((await _engine.SuppressAsync(Uri, Capture(), 0, "SQLC0001", ct)).Problem); // sends the text, offers nothing
        Assert.Empty(Next().Diagnostics);
        Assert.NotNull((await _engine.SuppressAsync("file:///closed.sql", Capture(), 0, "SQLC0301", ct)).Problem);
    }

    [Fact]
    public void QueryConnections_NeverPrintThePassword_AndAChangedPasswordIsAChange()
    {
        var first = new EngineQueryConnection("srv", "db", "sql", true, false, "alice", "pa55-one");
        var renewed = new EngineQueryConnection("srv", "db", "sql", true, false, "alice", "pa55-two");

        Assert.DoesNotContain("pa55", first.ToString(), StringComparison.Ordinal);
        Assert.NotEqual(first, renewed); // re-sent to the engine, which then uses the new password
        Assert.Equal(first, new EngineQueryConnection("srv", "db", "sql", true, false, "ALICE", "pa55-one"));
    }

    [Fact]
    public void EntraConnections_NeverPrintTheToken_AndARenewedTokenIsAChange()
    {
        var connection = new EngineQueryConnection("srv", "db", "entra", true, false, "alice@contoso.com");
        var first = connection.WithToken("eyJ.token-one", DateTimeOffset.UtcNow.AddHours(1));
        var renewed = connection.WithToken("eyJ.token-two", DateTimeOffset.UtcNow.AddHours(2));

        Assert.DoesNotContain("eyJ", first.ToString(), StringComparison.Ordinal);
        Assert.Contains("token from SSMS", first.ToString(), StringComparison.Ordinal);
        Assert.NotEqual(first, renewed);
        Assert.NotEqual(connection, first);
    }

    [Fact]
    public void Handshake_CapturesTheEnginesBuild_IncludingItsCommit()
    {
        Assert.Null(_engine.ServerVersion);
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();

        var expected = typeof(LanguageServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(expected, _engine.ServerVersion);
        Assert.Contains('+', expected); // the SDK stamps the commit: what the SSMS diagnostics dialog compares
        Assert.Contains(_log, line => line.Contains($"sqlwc-lsp {expected}", StringComparison.Ordinal));
    }

    [Fact]
    public void RapidChanges_AreDebouncedIntoOneUpdate()
    {
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();

        foreach (var text in new[] { "SELECT '", "SELECT 'a", "SELECT 'ab", "SELECT 'abc'" })
        {
            _text = text;
            _engine.Change(Uri);
        }

        var published = Next();
        Assert.Equal(2, published.Version);
        Assert.Empty(published.Diagnostics);
        Assert.False(_published.TryTake(out _, 500, TestContext.Current.CancellationToken), "only one coalesced update expected");
        Assert.Contains("round trips n=2", _engine.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completion_SeesEditsMadeJustBeforeTheRequest()
    {
        _text = "DECLARE @Total INT;";
        _engine.Open(Uri, Capture);
        Next();

        // Typed within the debounce window: the request must flush it rather than complete against stale text.
        _text = "DECLARE @Total INT, @Count INT;\nSELECT ";
        _engine.Change(Uri);
        var items = await _engine.CompleteAsync(Uri, line: 1, character: 7, TestContext.Current.CancellationToken);

        Assert.Contains(items, i => i.Label == "@Count" && i.Kind == 6);
        Assert.Contains(items, i => i.Label == "SELECT" && i.Kind == 14);
    }

    [Fact]
    public async Task Completion_CarriesTheEnginesRank_AndAnAcceptedItemRisesWithinItsTier()
    {
        _text = "DECLARE @a INT, @b INT;\nSELECT ";
        _engine.Open(Uri, Capture);
        Next();

        var items = await _engine.CompleteAsync(Uri, line: 1, character: 7, TestContext.Current.CancellationToken);
        Assert.Equal(items.Select(i => i.SortText), items.Select(i => i.SortText).OrderBy(t => t, StringComparer.Ordinal)); // CMP-011
        Assert.Equal(["@a", "@b"], items.Take(2).Select(i => i.Label));

        _engine.NotifyCompletionAccepted(Uri, items[1]);

        // Fire-and-forget: the notification may reach the engine after the next request.
        var deadline = DateTime.UtcNow + Timeout;
        IReadOnlyList<EngineCompletionItem> again;
        do
        {
            again = await _engine.CompleteAsync(Uri, line: 1, character: 7, TestContext.Current.CancellationToken);
        }
        while (again[0].Label != "@b" && DateTime.UtcNow < deadline && await Delay());

        Assert.Equal(["@b", "@a"], again.Take(2).Select(i => i.Label));
        Assert.Equal(CompletionItemKindKeyword, again[^1].Kind); // keywords stay last: usage reorders only within a tier
        Assert.True(File.Exists(Path.Combine(_profile, "usage.json")));
    }

    private const int CompletionItemKindKeyword = 14;

    private static async Task<bool> Delay()
    {
        await Task.Delay(20, TestContext.Current.CancellationToken);
        return true;
    }

    [Fact]
    public async Task Completion_DeliversSnippetsWithTheirTemplate_AndOtherItemsWithout()
    {
        _text = "ss";
        _engine.Open(Uri, Capture);
        Next();

        var items = await _engine.CompleteAsync(Uri, line: 0, character: 2, TestContext.Current.CancellationToken);

        var ssf = Assert.Single(items, i => i.Label == "ssf");
        Assert.True(ssf.IsSnippet);
        Assert.Equal("SELECT * FROM ${1:dbo.TableName}$0", ssf.InsertText);
        Assert.Contains("SELECT * FROM dbo.TableName", ssf.Documentation, StringComparison.Ordinal);
        Assert.All(items.Where(i => i.Kind != 15), i => Assert.False(i.IsSnippet));
    }

    [Fact]
    public async Task SignatureHelp_FlushesEdits_AndCarriesParameterOffsets()
    {
        _text = "SELECT 1;";
        _engine.Open(Uri, Capture);
        Next();

        _text = "SELECT DATEADD(day, ";
        _engine.Change(Uri);
        var help = await _engine.GetSignatureHelpAsync(Uri, line: 0, character: 20, TestContext.Current.CancellationToken);
        var none = await _engine.GetSignatureHelpAsync(Uri, line: 0, character: 3, TestContext.Current.CancellationToken);

        var signature = Assert.Single(help!.Signatures);
        Assert.Equal("DATEADD(datepart, number, date) → type of date", signature.Label);
        Assert.Equal(1, help.ActiveParameter);
        var number = signature.Parameters[help.ActiveParameter];
        Assert.Equal("number", signature.Label.Substring(number.Start, number.Length));
        Assert.Null(none);
    }

    [Fact]
    public async Task ExpandWildcards_SendsTheSnapshot_AndReturnsEditsForIt_OrTheReason()
    {
        _text = "SELECT 1;";
        _engine.Open(Uri, Capture);
        Next();

        const string Text = "CREATE TABLE #t (A int, B int);\r\nSELECT * FROM #t;\r\nSELECT * FROM dbo.Elsewhere;";
        var tag = new object();
        var atCaret = await _engine.ExpandWildcardsAsync(Uri, new DocumentText(Text, tag), 40, 40, TestContext.Current.CancellationToken);
        var everywhere = await _engine.ExpandWildcardsAsync(Uri, new DocumentText(Text, tag), 0, Text.Length, TestContext.Current.CancellationToken);
        var none = await _engine.ExpandWildcardsAsync(Uri, new DocumentText(Text, tag), 3, 3, TestContext.Current.CancellationToken);

        Assert.Same(tag, atCaret.Tag);
        var edit = Assert.Single(atCaret.Edits);
        Assert.Equal((40, 1, "A,\r\n       B"), (edit.Start, edit.Length, edit.NewText));
        Assert.Equal("Expand wildcard (2 columns)", atCaret.Summary);
        Assert.True(atCaret.HasEdits);
        Assert.Single(everywhere.Edits);
        Assert.StartsWith("Expand 1 of 2 wildcards (2 columns); others left: ", everywhere.Summary, StringComparison.Ordinal);
        Assert.Null(none.Summary);
        Assert.False(none.HasEdits);
    }

    [Fact]
    public async Task Fix_ActsOnTheFindingAtThePlace_AndFixAllOnWhatIsCertain()
    {
        var ct = TestContext.Current.CancellationToken;
        _text = "SELECT 1 WHERE @a = NULL;";
        _engine.Open(Uri, Capture);
        var published = Assert.Single(Next().Diagnostics);
        Assert.Equal(("Use IS NULL", true), (published.Fix, published.IsFixCertain));

        // Two findings that touch: the rule and the start decide which one is meant.
        const string Text = "SELECT 1;\r\nSELECT 2 WHERE @b = NULL);\r\nSELECT 3 WHERE NULL <> @c;";
        var (tag, comparison) = (new object(), Text.IndexOf('=', StringComparison.Ordinal));
        var one = await _engine.FixAsync(Uri, new DocumentText(Text, tag), comparison, comparison + 6, "SQLC0303", ct);
        Assert.Equal((comparison, 1, "IS"), one.Edits.Select(e => (e.Start, e.Length, e.NewText)).Single());
        Assert.Same(tag, one.Tag);
        var bracket = await _engine.FixAsync(Uri, new DocumentText(Text, tag), comparison + 6, comparison + 7, "SQLC0102", ct);
        Assert.Equal((comparison + 6, 1, string.Empty), bracket.Edits.Select(e => (e.Start, e.Length, e.NewText)).Single());
        Assert.False((await _engine.FixAsync(Uri, new DocumentText(Text, tag), 0, 1, "SQLC0303", ct)).HasEdits);
        Assert.False((await _engine.FixAsync(Uri, new DocumentText(Text, tag), comparison, comparison + 6, "SQLC0202", ct)).HasEdits); // another rule's
        Assert.False((await _engine.FixAsync(Uri, new DocumentText(Text, tag), comparison + 1, comparison + 6, "SQLC0303", ct)).HasEdits); // moved

        var all = await _engine.FixAllAsync(Uri, new DocumentText(Text, tag), 0, Text.Length, ct);
        Assert.Equal(["IS", "@c IS NOT NULL"], all.Edits.Select(e => e.NewText));
        Assert.False((await _engine.FixAllAsync(Uri, new DocumentText(Text, tag), 0, 9, ct)).HasEdits);
        Assert.NotNull((await _engine.FixAllAsync("file:///closed.sql", new DocumentText(Text, tag), 0, 9, ct)).Error);
    }

    [Fact]
    public async Task PickColumns_SendsTheSnapshot_AndReturnsColumnsAndTheRangeAsOffsets()
    {
        _text = "SELECT 1;";
        _engine.Open(Uri, Capture);
        Next();

        const string Text = "CREATE TABLE #t (A int NOT NULL, [B b] varchar(5));\r\nSELECT x. FROM #t AS x;\r\nSELECT * FROM ";
        var tag = new object();
        var caret = Text.IndexOf("x. ", StringComparison.Ordinal) + 2;
        var pick = await _engine.PickColumnsAsync(Uri, new DocumentText(Text, tag), caret, TestContext.Current.CancellationToken);
        var none = await _engine.PickColumnsAsync(Uri, new DocumentText(Text, tag), Text.Length, TestContext.Current.CancellationToken);

        Assert.Same(tag, pick.Tag);
        Assert.Null(pick.Problem);
        Assert.Equal(["x.A", "x.[B b]"], pick.Columns.Select(c => c.InsertText));
        Assert.Equal(("x", "A", "int", (bool?)false), (pick.Columns[0].Source, pick.Columns[0].Name, pick.Columns[0].Type, pick.Columns[0].Nullable));
        Assert.Equal("x.", Text.Substring(pick.Start, pick.Length));
        Assert.Empty(none.Columns);
        Assert.Equal("columns do not go here", none.Problem);
    }

    [Fact]
    public async Task History_FindsAWindowClosedRightAfterAnEdit_AndGivesBackItsText()
    {
        _text = "SELECT 1;";
        _engine.Open(Uri, Capture);
        _engine.SetConnection(Uri, new Spikes.S1.Engine.EngineQueryConnection("history-test.invalid", "Shop", "other", false, false));
        Next();
        _text = "SELECT 'edited last';\r\n";
        _engine.Change(Uri);
        _engine.Close(Uri); // before the edit's debounce: the close must carry it

        var ct = TestContext.Current.CancellationToken;
        EngineHistoryResults found;
        var waited = Stopwatch.StartNew();
        do
        {
            found = await _engine.SearchHistoryAsync("\"edited last\" server:history db:shop", ct);
        }
        while (found.Entries.Count == 0 && waited.Elapsed < Timeout && !ct.WaitHandle.WaitOne(50));

        var entry = Assert.Single(found.Entries);
        Assert.Equal((null, true, true, "SELECT 'edited last';"), (found.Problem, found.IsRecording, entry.IsClosed, entry.Summary));
        Assert.Equal(_text, await _engine.GetHistoryTextAsync(entry.VersionId, ct));
        Assert.Contains(await _engine.GetHistoryVersionsAsync(entry.TabId, ct), v => v.VersionId == entry.VersionId);

        Assert.Contains("is not a date", (await _engine.SearchHistoryAsync("after:soon", ct)).Problem, StringComparison.Ordinal);
        Assert.True(await _engine.DeleteHistoryAsync(entry.TabId, ct));
        Assert.Empty((await _engine.SearchHistoryAsync(string.Empty, ct)).Entries);
        Assert.Null(await _engine.GetHistoryTextAsync(entry.VersionId, ct));
    }

    [Fact]
    public async Task Completion_InsideAStringLiteral_IsEmpty()
    {
        _text = "SELECT 'abc";
        _engine.Open(Uri, Capture);
        Next();

        var items = await _engine.CompleteAsync(Uri, line: 0, character: 10, TestContext.Current.CancellationToken);

        Assert.Empty(items);
    }

    [Fact]
    public async Task Completion_ForUnknownDocument_IsEmptyWithoutStartingTheEngine()
    {
        var items = await _engine.CompleteAsync("file:///never-opened.sql", 0, 0, TestContext.Current.CancellationToken);

        Assert.Empty(items);
        Assert.Null(_engine.ProcessId);
    }

    [Fact]
    public void KilledEngine_IsRestartedAndOpenDocumentsAreResynchronised()
    {
        _text = "SELECT [unterminated";
        _engine.Open(Uri, Capture);
        Next();
        Assert.True(_ready.Wait(Timeout, TestContext.Current.CancellationToken));
        var firstPid = _engine.ProcessId!.Value;

        Process.GetProcessById(firstPid).Kill();

        Assert.True(_ready.Wait(Timeout, TestContext.Current.CancellationToken), "engine did not become ready again: " + string.Join(" | ", _log));
        var republished = Next();
        Assert.Equal("SQLC0003", Assert.Single(republished.Diagnostics).Code);
        Assert.NotEqual(firstPid, _engine.ProcessId);
        Assert.Equal(1, _engine.RestartCount);
        Assert.Contains(_log, l => l.Contains("resynchronised 1 document", StringComparison.Ordinal));
    }

    /// <summary>
    /// The engine exits while its pipes stay open (a child process holds them), so the exit is noticed before the
    /// connection closes. Closing the connection then reports the loss a second time, on the same thread.
    /// </summary>
    [Fact]
    public void ExitNoticedBeforeTheConnectionCloses_IsHandledOnce_AndTheEngineRestarts()
    {
        var starts = 0;
        using var engine = Create(() => Interlocked.Increment(ref starts) > 1 ? ServerStartInfo()
            : OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", "/c start /b ping -n 6 127.0.0.1")
            : new ProcessStartInfo("/bin/sh", "-c \"sleep 5 & exit 1\""));
        engine.EnsureStarted();

        Assert.True(_ready.Wait(Timeout, TestContext.Current.CancellationToken), "engine did not restart: " + string.Join(" | ", _log));
        Assert.Equal(1, engine.RestartCount);
        Assert.Single(_log, l => l.StartsWith("Engine lost", StringComparison.Ordinal));
    }

    /// <summary>
    /// The connection closes first and the process exits while that is being handled: the runtime then raises Exited
    /// holding its lock on the process, which the handling needs to ask whether the process is still there.
    /// </summary>
    [Fact]
    public void ExitWhileTheClosedConnectionIsHandled_DoesNotDeadlock()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "needs a process that closes its output and lives on");
        var starts = 0;
        var engine = new Spikes.S1.Engine.EngineConnection(
            () => Interlocked.Increment(ref starts) > 1 ? ServerStartInfo() : new ProcessStartInfo("/bin/sh", "-c \"exec >&-; sleep 0.3\""),
            line =>
            {
                _log.Enqueue(line);
                if (line.StartsWith("Engine lost: connection lost", StringComparison.Ordinal) && Volatile.Read(ref starts) == 1)
                {
                    Thread.Sleep(1500); // logged under the connection's lock: the exit arrives now
                }
            },
            TimeSpan.FromMilliseconds(50));
        engine.Ready += _ => _ready.Release();
        engine.EnsureStarted();

        // Not disposed on failure: that would wait for the same lock.
        Assert.True(_ready.Wait(Timeout, TestContext.Current.CancellationToken), "engine did not restart: " + string.Join(" | ", _log));
        Assert.Contains(_log, l => l.StartsWith("Engine lost: connection lost", StringComparison.Ordinal));
        Assert.Equal(1, engine.RestartCount);
        engine.Dispose();
    }

    [Fact]
    public void EngineThatCannotStart_GivesUpAfterRepeatedFailures()
    {
        using var broken = Create(() => new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "does-not-exist", "sqlwc-lsp")));
        broken.EnsureStarted();

        var deadline = Stopwatch.StartNew();
        while (!broken.Status.Contains("FAILED", StringComparison.Ordinal) && deadline.Elapsed < Timeout)
        {
            TestContext.Current.CancellationToken.WaitHandle.WaitOne(100);
        }

        Assert.Contains("FAILED", broken.Status, StringComparison.Ordinal);
        Assert.Equal(Spikes.S1.Engine.EngineConnection.MaxRestartsPerMinute, broken.RestartCount);
    }

    [Fact]
    public void Dispose_StopsTheEngineProcess()
    {
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();
        var process = Process.GetProcessById(_engine.ProcessId!.Value);

        _engine.Dispose();

        Assert.True(process.WaitForExit(5000));
    }

    [Theory]
    [InlineData("select a,b from t where x=1\r\n")]
    [InlineData("select a from t\nselect   b from u\n")]
    [InlineData("select a\rfrom t\rwhere x=1")] // lone CR line breaks: offsets use the engine's own line rules
    [InlineData("if 1=1 begin select 1 end")]
    public async Task Format_EditsReproduceTheEngineFormatterOutput(string text)
    {
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();

        var result = await _engine.FormatAsync(Uri, new DocumentText(text, "snapshot-7"), null, null, 4, true, TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
        Assert.Equal("snapshot-7", result.Tag); // the caller applies edits only to this snapshot
        Assert.Equal(
            Engine.Formatting.SqlFormatter.Format(text, Engine.Formatting.StyleProfile.Default).Text,
            Apply(text, result.Edits));
    }

    [Fact]
    public async Task FormatRange_TouchesOnlyTheSelectedLines_AndHonoursEditorTabs()
    {
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();
        const string text = "select a from t\nif 1=1 begin select 2 end\nselect c from v\n";
        var start = text.IndexOf("if", StringComparison.Ordinal);

        var result = await _engine.FormatAsync(Uri, new DocumentText(text, 1), start, start + 2, 4, insertSpaces: false, TestContext.Current.CancellationToken);
        var formatted = Apply(text, result.Edits);

        Assert.Null(result.Error);
        Assert.StartsWith("select a from t\nIF 1 = 1\nBEGIN\n\tSELECT 2\nEND\nselect c from v\n", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Format_ForUntrackedDocument_ReportsAnError()
    {
        var result = await _engine.FormatAsync("file:///nowhere.sql", new DocumentText("select 1", 1), null, null, 4, true, TestContext.Current.CancellationToken);

        Assert.NotNull(result.Error);
        Assert.Empty(result.Edits);
    }

    [Fact]
    public async Task Connection_ReachesTheEngine_AndIsResentAfterARestart()
    {
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();
        Assert.True(_ready.Wait(Timeout, TestContext.Current.CancellationToken));
        Assert.StartsWith("no-connection", await _engine.GetCatalogueStatusAsync(Uri, TestContext.Current.CancellationToken), StringComparison.Ordinal);

        // SQL authentication: the engine reports it as unsupported without needing a server.
        _engine.SetConnection(Uri, new EngineQueryConnection(".\\SQL2025", "Shop", "sql", true, true));
        await WaitForStatusAsync("unsupported .\\SQL2025/Shop");

        Process.GetProcessById(_engine.ProcessId!.Value).Kill();
        Assert.True(_ready.Wait(Timeout, TestContext.Current.CancellationToken), "engine did not restart: " + string.Join(" | ", _log));
        Next();

        await WaitForStatusAsync("unsupported .\\SQL2025/Shop"); // re-sent with the document, not lost
    }

    [Fact]
    public void Connection_IsSentOnlyWhenItChanges()
    {
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();
        var connection = new EngineQueryConnection(".\\SQL2025", "Shop", "windows", true, true);

        _engine.SetConnection(Uri, connection);
        _engine.SetConnection(Uri, new EngineQueryConnection(".\\sql2025", "SHOP", "windows", true, true)); // same, other case
        _engine.SetConnection(Uri, new EngineQueryConnection(".\\SQL2025", "Other", "windows", true, true));

        Assert.Equal(2, _log.Count(l => l.StartsWith("Connection for", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Rename_MovesTheDocumentWithItsConnection_AndFollowsLaterChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();
        _engine.SetConnection(Uri, new EngineQueryConnection("one", "Shop", "sql", true, true));
        await WaitForStatusAsync("unsupported one/Shop");

        _text = "SELECT 'typed just before";
        _engine.Change(Uri); // still waiting for its debounce
        Assert.True(_engine.Rename(Uri, Renamed));

        Assert.Equal("SQLC0001", Assert.Single(Next(p => p.Uri == Renamed).Diagnostics).Code);
        await WaitForStatusAsync("unsupported one/Shop", Renamed); // came along
        Assert.StartsWith("no-connection", await _engine.GetCatalogueStatusAsync(Uri, ct), StringComparison.Ordinal);

        _engine.SetConnection(Renamed, new EngineQueryConnection("two", "Shop", "sql", true, true));
        await WaitForStatusAsync("unsupported two/Shop", Renamed);
        _text = "SELECT 2";
        _engine.Change(Renamed);
        Next(p => p.Uri == Renamed && p.Diagnostics.Count == 0);

        _text = "SELECT 'the original, opened again";
        _engine.Open(Uri, Capture);
        Next(p => p.Uri == Uri && p.Diagnostics.Count == 1);
    }

    [Fact]
    public void AChangedConnection_IsAnsweredAgain_WithoutAnEdit()
    {
        _text = "SELECT 'oops";
        _engine.Open(Uri, Capture);
        var first = Next();

        _engine.SetConnection(Uri, new EngineQueryConnection("one", "Shop", "sql", true, true)); // so does a catalogue that has loaded
        var again = Next();
        Assert.Equal((first.Version, first.Tag, 1), (again.Version, again.Tag, again.Diagnostics.Count));

        _text = "SELECT 'fixed'";
        _engine.Change(Uri);
        var fixedOne = Next();
        Assert.Equal((2, 0), (fixedOne.Version, fixedOne.Diagnostics.Count));
    }

    [Fact]
    public async Task Rename_FilesTheLastEditUnderTheOldName_AndLaterOnesUnderTheNew()
    {
        var ct = TestContext.Current.CancellationToken;
        _text = "SELECT 1;";
        _engine.Open(Uri, Capture);
        Next();
        _text = "SELECT 'before';";
        _engine.Change(Uri);
        Assert.True(_engine.Rename(Uri, Renamed));
        Next();
        _text = "SELECT 'after';";
        _engine.Change(Renamed);
        _engine.Close(Renamed);

        Assert.Equal("SQLQuery1.sql", (await FindAsync("before")).Title);
        Assert.Equal("Report.sql", (await FindAsync("after")).Title);

        async Task<EngineHistoryEntry> FindAsync(string text)
        {
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed < Timeout)
            {
                if ((await _engine.SearchHistoryAsync(text, ct)).Entries is [var entry, ..])
                {
                    return entry;
                }

                await Task.Delay(50, ct);
            }

            throw new TimeoutException(text + " not found");
        }
    }

    [Fact]
    public void Rename_ToAnOpenDocument_OrOfAnUnknownOne_ChangesNothing()
    {
        _text = "SELECT 1";
        _engine.Open(Uri, Capture);
        Next();
        _engine.Open(Renamed, Capture);
        Next();

        Assert.False(_engine.Rename(Uri, Renamed));
        Assert.False(_engine.Rename("file:///C:/unknown.sql", "file:///C:/other.sql"));
        _engine.Change(Uri);
        Assert.Equal(Uri, Next().Uri);
    }

    private async Task WaitForStatusAsync(string expectedPrefix, string uri = Uri)
    {
        var deadline = Stopwatch.StartNew();
        string status;
        do
        {
            status = await _engine.GetCatalogueStatusAsync(uri, TestContext.Current.CancellationToken);
            if (status.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        while (deadline.Elapsed < Timeout);

        Assert.Fail($"status '{status}' never started with '{expectedPrefix}'. Log: {string.Join(" | ", _log)}");
    }

    private static string Apply(string text, IReadOnlyList<EngineTextEdit> edits)
    {
        var builder = new System.Text.StringBuilder(text);
        foreach (var edit in edits.OrderByDescending(e => e.Start))
        {
            builder.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
        }

        return builder.ToString();
    }

    public void Dispose()
    {
        _engine.Dispose();
        _published.Dispose();
        _ready.Dispose();
        try
        {
            Directory.Delete(_profile, recursive: true);
        }
        catch (IOException)
        {
            // the engine may still be closing the file; the temp folder is the OS's to clean
        }
    }

    /// <summary>The next answer that fits: a new connection brings an extra one, unless a newer analysis overtakes it.</summary>
    private PublishedDiagnostics Next(Func<PublishedDiagnostics, bool> fits)
    {
        while (true)
        {
            if (Next() is var published && fits(published))
            {
                return published;
            }
        }
    }

    private PublishedDiagnostics Next() =>
        _published.TryTake(out var published, (int)Timeout.TotalMilliseconds, TestContext.Current.CancellationToken)
            ? published
            : throw new TimeoutException("no diagnostics published. Log: " + string.Join(" | ", _log));
}
