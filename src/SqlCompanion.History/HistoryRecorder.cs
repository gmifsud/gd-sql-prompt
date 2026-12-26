using System.Threading.Channels;

namespace SqlCompanion.History;

/// <summary>
/// HIS-001: turns a host's document events into saves. A window is saved once typing pauses for <see cref="Quiet"/>, at the
/// latest <see cref="Longest"/> after the first unsaved edit, and when it closes. Blank text is never saved, so clearing a
/// window keeps what was in it. Events are queued to one worker, in order: no caller waits for the disk.
/// </summary>
public sealed class HistoryRecorder : IDisposable
{
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(10);

    /// <summary>Longer texts are not recorded: one would push out much of the history.</summary>
    public const int MaxLength = 5_000_000;

    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private readonly HistoryStore _store;
    private readonly Func<HistoryOptions> _options;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly string _temporary;
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _worker;
    private readonly ITimer _timer;

    // Owned by the worker.
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private string? _host;
    private DateTimeOffset _nextPrune = DateTimeOffset.MinValue;

    /// <param name="store">Where versions go.</param>
    /// <param name="options">Read at each save (the settings can change while the engine runs).</param>
    /// <param name="log">Name-free messages.</param>
    /// <param name="time">Clock (tests).</param>
    /// <param name="temporaryDirectory">Where the host keeps unsaved windows; null for the user's temporary directory.</param>
    public HistoryRecorder(HistoryStore store, Func<HistoryOptions> options, Action<string>? log = null, TimeProvider? time = null, string? temporaryDirectory = null)
    {
        _store = store;
        _options = options;
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
        _temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(temporaryDirectory ?? Path.GetTempPath())) + Path.DirectorySeparatorChar;
        _worker = Task.Run(WorkAsync);
        _timer = _time.CreateTimer(_ => Queue(SaveDue), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public HistoryStore Store => _store;

    public bool IsRecording => _options().Enabled;

    /// <summary>The process whose windows these are (LSP <c>initialize.processId</c>).</summary>
    public void SetHost(int? processId) => Queue(() => _host = HistoryHost.Identify(processId));

    /// <summary>The window was opened or edited.</summary>
    public void Changed(string uri, string text)
    {
        var now = _time.GetUtcNow();
        Queue(() =>
        {
            if (!_windows.TryGetValue(uri, out var window))
            {
                _windows[uri] = window = new Window(uri, Describe(uri), IsTemporary(uri));
            }

            window.Edit(text, now);
        });
    }

    /// <summary>The window's connection; a disconnected window keeps the last one it had.</summary>
    public void Connected(string uri, string server, string database)
    {
        var now = _time.GetUtcNow();
        Queue(() =>
        {
            if (_windows.TryGetValue(uri, out var window) && (window.Server, window.Database) != (server, database))
            {
                (window.Server, window.Database) = (server, database);
                window.Edit(window.Text, now);
            }
        });
    }

    public void Closed(string uri) => Queue(() =>
    {
        if (_windows.Remove(uri, out var window))
        {
            Save(window);
            if (window.TabId is { } tab)
            {
                _store.Close(tab);
            }
        }
    });

    /// <summary>Saves what is pending. Windows stay open in the history: the host may go on with another engine.</summary>
    public void Dispose()
    {
        _timer.Dispose();
        Queue(() =>
        {
            foreach (var window in _windows.Values)
            {
                Save(window);
            }
        });
        _work.Writer.TryComplete();
        _worker.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>Completes when everything queued so far is done (tests, and searches that must see the latest text).</summary>
    public Task SettleAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_work.Writer.TryWrite(done.SetResult))
        {
            done.SetResult();
        }

        return done.Task;
    }

    private void Queue(Action action) => _work.Writer.TryWrite(action);

    private async Task WorkAsync()
    {
        await foreach (var action in _work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
#pragma warning disable CA1031 // history must never stop the engine, nor one failure stop history
            try
            {
                action();
            }
            catch (Exception exception)
            {
                _log($"History: unexpected {exception.GetType().Name}; continuing.");
            }
#pragma warning restore CA1031
        }
    }

    private void SaveDue()
    {
        var now = _time.GetUtcNow();
        foreach (var window in _windows.Values)
        {
            if (window.IsDue(now))
            {
                Save(window);
            }
        }

        if (now >= _nextPrune)
        {
            _nextPrune = now + PruneInterval;
            _store.Prune(_options());
        }
    }

    private void Save(Window window)
    {
        if (!window.IsPending)
        {
            return;
        }

        if (!_options().Enabled || string.IsNullOrWhiteSpace(window.Text))
        {
            window.Saved();
            return;
        }

        if (window.Text.Length > MaxLength)
        {
            window.Saved();
            if (!window.IsTooLong)
            {
                window.IsTooLong = true;
                _log("History: a window is too long to record.");
            }

            return;
        }

        _host ??= HistoryHost.Identify(null);
        if (_store.Save(new HistorySave(window.TabId, window.Uri, window.Document, window.IsTemporary, _host, window.Server, window.Database, window.Text)) is { } tab)
        {
            window.TabId = tab;
            window.Saved();
        }
        else
        {
            window.Retry(_time.GetUtcNow()); // busy or full: the text is still here
        }
    }

    private static HistoryDocument Describe(string uri)
    {
        var path = PathOf(uri);
        return new HistoryDocument(path is null ? "Query" : path[(path.LastIndexOfAny(['/', '\\']) + 1)..], path);
    }

    private bool IsTemporary(string uri) =>
        PathOf(uri) is not { } path || Path.GetFullPath(path).StartsWith(_temporary, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? PathOf(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? parsed.LocalPath : null;

    private sealed class Window(string uri, HistoryDocument document, bool isTemporary)
    {
        private DateTimeOffset _firstEdit;
        private DateTimeOffset _lastEdit;

        public string Uri { get; } = uri;

        public HistoryDocument Document { get; } = document;

        public bool IsTemporary { get; } = isTemporary;

        public string Text { get; private set; } = string.Empty;

        public string? Server { get; set; }

        public string? Database { get; set; }

        public long? TabId { get; set; }

        public bool IsTooLong { get; set; }

        public bool IsPending { get; private set; }

        public void Edit(string text, DateTimeOffset now)
        {
            Text = text;
            _lastEdit = now;
            _firstEdit = IsPending ? _firstEdit : now;
            IsPending = true;
        }

        public bool IsDue(DateTimeOffset now) => IsPending && (now - _lastEdit >= Quiet || now - _firstEdit >= Longest);

        public void Saved() => IsPending = false;

        public void Retry(DateTimeOffset now) => (_firstEdit, _lastEdit) = (now, now + Longest);
    }
}
