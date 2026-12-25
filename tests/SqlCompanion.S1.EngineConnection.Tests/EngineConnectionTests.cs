using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using SqlCompanion.History;
using SqlCompanion.Server.Lsp;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.S1.EngineConnection.Tests;

/// <summary>Drives the SSMS adapter's engine client against the real <c>sqlwc-lsp</c> process.</summary>
public sealed class EngineConnectionTests : IDisposable
{
    private const string Uri = "file:///C:/Users/test/AppData/Local/Temp/SQLQuery1.sql";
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
        info.Environment["SQLCOMPANION_HISTORY"] = HistoryPath;
        info.Environment["SQLCOMPANION_HISTORY_SETTINGS"] = Path.Combine(_profile, "history.json");
        return info;
    }

    private Spikes.S1.Engine.EngineConnection Create(Func<ProcessStartInfo> startInfo)
    {
        var engine = new Spikes.S1.Engine.EngineConnection(startInfo, _log.Enqueue, TimeSpan.FromMilliseconds(50));
        engine.DiagnosticsPublished += _published.Add;
        engine.Ready += _ => _ready.Release();
        return engine;
    }

    private string HistoryPath => Path.Combine(_profile, "history.db");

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
        Assert.True(atCaret.Expandable);
        Assert.Single(everywhere.Edits);
        Assert.StartsWith("Expand 1 of 2 wildcards (2 columns); others left: ", everywhere.Summary, StringComparison.Ordinal);
        Assert.Null(none.Summary);
        Assert.False(none.Expandable);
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
    public async Task History_ReachesTheStore_InOrder_EvenAcrossACrash()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "History needs DPAPI.");
        _engine.EnsureStarted();
        Assert.True(_ready.Wait(Timeout, TestContext.Current.CancellationToken));
        Assert.StartsWith("on, 0 entries", await _engine.GetHistoryStatusAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        _engine.RecordHistory(Event("SELECT 1"));
        Process.GetProcessById(_engine.ProcessId!.Value).Kill();
        for (var i = 2; i <= 10; i++)
        {
            _engine.RecordHistory(Event($"SELECT {i}"));
        }

        Assert.True(_ready.Wait(Timeout, TestContext.Current.CancellationToken), "engine did not restart: " + string.Join(" | ", _log));
        _engine.Dispose(); // waits for what is queued

        using var store = OpenHistory();
        Assert.Equal(Enumerable.Range(1, 10).Reverse().Select(i => $"SELECT {i}"), store.Search(new HistoryQuery()).Select(e => e.FirstLine));
        Assert.DoesNotContain(_log, line => line.Contains("SELECT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task History_CanBeSearchedReadAndDeleted_WithNoQueryWindowOpen()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "History needs DPAPI.");
        var ct = TestContext.Current.CancellationToken;
        _engine.RecordHistory(Event("SELECT 1"));
        _engine.RecordHistory(Event("SELECT 2", EngineHistoryEvent.Closed));

        // Nothing started the engine: asking does, and what was queued before is stored first.
        var found = await _engine.SearchHistoryAsync(new EngineHistoryQuery(), ct);
        Assert.Null(found.Problem);
        Assert.Equal(["SELECT 2", "SELECT 1"], found.Entries.Select(e => e.FirstLine));
        Assert.Equal(("closed", "q.sql", "srv", "db"), (found.Entries[0].Kind, found.Entries[0].WindowName, found.Entries[0].Server, found.Entries[0].Database));
        Assert.InRange(DateTimeOffset.Now - found.Entries[0].At, TimeSpan.Zero, TimeSpan.FromMinutes(1));

        var one = Assert.Single((await _engine.SearchHistoryAsync(new EngineHistoryQuery { Text = "select 1", Server = "srv", From = DateTimeOffset.Now.AddDays(-1) }, ct)).Entries);
        Assert.Equal("SELECT 1", (await _engine.GetHistoryTextAsync(one.Id, ct)).Text);
        Assert.Equal([("srv", "db")], await _engine.GetHistoryPlacesAsync(ct));

        Assert.Null(await _engine.DeleteHistoryAsync(EngineHistoryScope.Entry, one.Id, null, ct));
        Assert.Contains("no longer", (await _engine.GetHistoryTextAsync(one.Id, ct)).Problem, StringComparison.Ordinal);
        Assert.Null(await _engine.DeleteHistoryAsync(EngineHistoryScope.All, null, null, ct));
        Assert.Empty((await _engine.SearchHistoryAsync(new EngineHistoryQuery(), ct)).Entries);
        Assert.DoesNotContain(_log, line => line.Contains("SELECT", StringComparison.Ordinal) || line.Contains("srv", StringComparison.Ordinal));
    }

    [Fact]
    public async Task History_ThatCannotBeStoredJustNow_IsKeptAndTriedAgain_AndNothingIsDeletedMeanwhile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "History needs DPAPI.");
        var ct = TestContext.Current.CancellationToken;
        _engine.RecordHistory(Event("SELECT 'before'"));
        Assert.Single((await _engine.SearchHistoryAsync(new EngineHistoryQuery(), ct)).Entries);

        Sql("ALTER TABLE event RENAME TO away;"); // stands in for any passing storage error
        _engine.RecordHistory(Event("SELECT 'during'"));
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            // Deleting now would let the waiting one come back afterwards.
            Assert.NotNull(await _engine.DeleteHistoryAsync(EngineHistoryScope.All, null, null, timeout.Token));
        }

        Sql("ALTER TABLE away RENAME TO event;");
        Assert.Null(await _engine.DeleteHistoryAsync(EngineHistoryScope.Server, null, "elsewhere", ct)); // waits for it
        Assert.Equal(["SELECT 'during'", "SELECT 'before'"], (await _engine.SearchHistoryAsync(new EngineHistoryQuery(), ct)).Entries.Select(e => e.FirstLine));

        Sql("ALTER TABLE event RENAME TO away;");
        _engine.RecordHistory(Event("SELECT 'late'"));
        await Task.Delay(300, ct);
        Sql("ALTER TABLE away RENAME TO event;");
        Assert.Null(await _engine.DeleteHistoryAsync(EngineHistoryScope.All, null, null, ct));
        await Task.Delay(1500, ct); // longer than it waits before trying again
        Assert.Empty((await _engine.SearchHistoryAsync(new EngineHistoryQuery(), ct)).Entries);

        void Sql(string sql)
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={HistoryPath};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
#pragma warning disable CA2100 // constants of this test
            command.CommandText = sql;
#pragma warning restore CA2100
            command.ExecuteNonQuery();
        }
    }

    [Fact]
    public async Task History_WithAnEngineThatNeverAnswers_GivesUpInTime()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses findstr, which reads and says nothing.");
        using var silent = Create(() => new ProcessStartInfo("findstr", "nothing-like-this"));
        silent.EnsureStarted();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        var search = silent.SearchHistoryAsync(new EngineHistoryQuery(), timeout.Token);
        var status = silent.GetHistoryStatusAsync(timeout.Token);
        await Task.WhenAny(Task.WhenAll(search, status), Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.True(search.IsCompleted && status.IsCompleted, "still waiting");
        Assert.NotNull((await search).Problem);
        Assert.StartsWith("unavailable", await status, StringComparison.Ordinal);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task LastClosed_WalksBackThroughUnsavedWindows_AndAWindowClosedAgainComesFirst()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "History needs DPAPI.");
        var ct = TestContext.Current.CancellationToken;
        _engine.RecordHistory(Event("SELECT 'first'", EngineHistoryEvent.Closed, isUnsaved: true));
        _engine.RecordHistory(Event("SELECT 'second'", EngineHistoryEvent.Closed, isUnsaved: true));
        _engine.RecordHistory(Event("SELECT 'saved'", EngineHistoryEvent.Closed));
        _engine.RecordHistory(Event("SELECT 'only run'"));

        var reopened = new HashSet<long>();
        async Task<string?> Next()
        {
            var (entry, text, problem) = await _engine.GetLastClosedAsync(reopened, ct);
            Assert.Null(problem);
            Assert.Equal(entry is null, text is null);
            return entry is null || !reopened.Add(entry.Id) ? null : text;
        }

        Assert.Equal("SELECT 'second'", await Next());
        Assert.Equal("SELECT 'first'", await Next());
        Assert.Null(await Next()); // no more: neither the saved one nor the run

        _engine.RecordHistory(Event("SELECT 'first'", EngineHistoryEvent.Closed, isUnsaved: true));
        Assert.Equal("SELECT 'first'", await Next());
        Assert.Null(await Next());
    }

    [Fact]
    public async Task History_WithoutAnEngine_SaysSo_RatherThanLookingEmptyOrDeleted()
    {
        using var broken = Create(() => new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "does-not-exist", "sqlwc-lsp")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        Assert.NotNull((await broken.SearchHistoryAsync(new EngineHistoryQuery(), timeout.Token)).Problem);
        Assert.NotNull((await broken.GetHistoryTextAsync(1, timeout.Token)).Problem);
        Assert.NotNull(await broken.DeleteHistoryAsync(EngineHistoryScope.All, null, null, timeout.Token));
        Assert.NotNull((await broken.GetLastClosedAsync([], timeout.Token)).Problem);
    }

    [Fact]
    public void Dispose_StoresWhatWasJustCaptured()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "History needs DPAPI.");
        _engine.EnsureStarted();
        for (var i = 0; i < 30; i++)
        {
            _engine.RecordHistory(Event($"SELECT {i}", EngineHistoryEvent.Closed)); // SSMS closing with thirty windows open
        }

        _engine.Dispose();

        using var store = OpenHistory();
        Assert.Equal(30, store.Search(new HistoryQuery()).Length);
    }

    [Fact]
    public void History_WithoutAnEngine_NeitherBlocksNorHoldsUpClosing()
    {
        using var broken = Create(() => new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "does-not-exist", "sqlwc-lsp")));
        broken.EnsureStarted();
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++)
        {
            broken.RecordHistory(Event($"SELECT {i}"));
        }

        Assert.InRange(watch.ElapsedMilliseconds, 0, 250);
        broken.Dispose();
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.Contains(_log, line => line.Contains("dropped", StringComparison.Ordinal));
    }

    private static EngineHistoryEvent Event(string text, string kind = EngineHistoryEvent.Executed, bool isUnsaved = false) =>
        new(kind, "w1", "q.sql", () => text, new EngineQueryConnection("srv", "db", "windows", true, true), isUnsaved: isUnsaved);

    private HistoryStore OpenHistory() => new(HistoryPath, () => HistorySettings.Default, KeyProtector.ForCurrentUser());

    private async Task WaitForStatusAsync(string expectedPrefix)
    {
        var deadline = Stopwatch.StartNew();
        string status;
        do
        {
            status = await _engine.GetCatalogueStatusAsync(Uri, TestContext.Current.CancellationToken);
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

    private PublishedDiagnostics Next() =>
        _published.TryTake(out var published, (int)Timeout.TotalMilliseconds, TestContext.Current.CancellationToken)
            ? published
            : throw new TimeoutException("no diagnostics published. Log: " + string.Join(" | ", _log));
}
