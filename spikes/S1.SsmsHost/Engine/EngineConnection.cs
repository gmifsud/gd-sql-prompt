using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;

namespace SqlCompanion.Spikes.S1.Engine;

/// <summary>A diagnostic reported by the engine, in LSP coordinates (zero-based line, UTF-16 character).</summary>
public sealed class EngineDiagnostic
{
    public EngineDiagnostic(int startLine, int startCharacter, int endLine, int endCharacter, string code, string message, int severity)
    {
        StartLine = startLine;
        StartCharacter = startCharacter;
        EndLine = endLine;
        EndCharacter = endCharacter;
        Code = code;
        Message = message;
        Severity = severity;
    }

    public int StartLine { get; }

    public int StartCharacter { get; }

    public int EndLine { get; }

    public int EndCharacter { get; }

    public string Code { get; }

    public string Message { get; }

    /// <summary>LSP severity: 1 error, 2 warning, 3 information, 4 hint.</summary>
    public int Severity { get; }
}

/// <summary>A completion candidate from the engine.</summary>
public sealed class EngineCompletionItem
{
    public EngineCompletionItem(string label, int kind, string? detail, string? insertText = null, bool isSnippet = false, string? documentation = null, string? sortText = null)
    {
        SortText = sortText;
        Label = label;
        Kind = kind;
        Detail = detail;
        InsertText = insertText;
        IsSnippet = isSnippet;
        Documentation = documentation;
    }

    /// <summary>Text to insert instead of the label; a template in the LSP snippet syntax when <see cref="IsSnippet"/>.</summary>
    public string? InsertText { get; }

    /// <summary>The item is a snippet (LSP <c>insertTextFormat</c> 2).</summary>
    public bool IsSnippet { get; }

    /// <summary>Longer help, e.g. a snippet's preview.</summary>
    public string? Documentation { get; }

    /// <summary>The item's place in the engine's ranking (CMP-011), compared ordinally; null from an engine without it.</summary>
    public string? SortText { get; }

    public string Label { get; }

    /// <summary>LSP <c>CompletionItemKind</c> (14 keyword, 6 variable, …).</summary>
    public int Kind { get; }

    public string? Detail { get; }
}

/// <summary>The engine's wildcard expansion (CMP-010) for one snapshot: edits plus a name-free summary.</summary>
public sealed class EngineWildcardResult
{
    public EngineWildcardResult(object? tag, IReadOnlyList<EngineTextEdit> edits, string? summary, bool expandable, string? error)
    {
        Tag = tag;
        Edits = edits;
        Summary = summary;
        Expandable = expandable;
        Error = error;
    }

    public object? Tag { get; }

    /// <summary>Non-overlapping, in document order; offsets refer to the snapshot sent.</summary>
    public IReadOnlyList<EngineTextEdit> Edits { get; }

    /// <summary>"Expand 2 wildcards (14 columns)", or why none could be expanded; null when there is no wildcard.</summary>
    public string? Summary { get; }

    public bool Expandable { get; }

    /// <summary>Why the engine could not be asked; null on success.</summary>
    public string? Error { get; }
}

/// <summary>One parameter of an <see cref="EngineSignature"/>: where its text is in the label.</summary>
public sealed class EngineSignatureParameter
{
    public EngineSignatureParameter(int start, int length, string? documentation)
    {
        Start = start;
        Length = length;
        Documentation = documentation;
    }

    public int Start { get; }

    public int Length { get; }

    public string? Documentation { get; }
}

/// <summary>One overload of the call around the caret (CMP-005).</summary>
public sealed class EngineSignature
{
    public EngineSignature(string label, string? documentation, IReadOnlyList<EngineSignatureParameter> parameters)
    {
        Label = label;
        Documentation = documentation;
        Parameters = parameters;
    }

    public string Label { get; }

    public string? Documentation { get; }

    public IReadOnlyList<EngineSignatureParameter> Parameters { get; }
}

/// <summary>The engine's <c>textDocument/signatureHelp</c> answer: overloads, the one that fits, the argument being typed.</summary>
public sealed class EngineSignatureHelp
{
    public EngineSignatureHelp(IReadOnlyList<EngineSignature> signatures, int activeSignature, int activeParameter)
    {
        Signatures = signatures;
        ActiveSignature = activeSignature;
        ActiveParameter = activeParameter;
    }

    public IReadOnlyList<EngineSignature> Signatures { get; }

    public int ActiveSignature { get; }

    public int ActiveParameter { get; }
}

/// <summary>Text of a document at one moment, plus an opaque host object (the editor snapshot) to map results back.</summary>
/// <summary>A query window's connection as the host reports it; sent to the engine as <c>sqlwc/setConnection</c>.</summary>
public sealed class EngineQueryConnection : IEquatable<EngineQueryConnection>
{
    public EngineQueryConnection(
        string server,
        string database,
        string authentication,
        bool encrypt,
        bool trustServerCertificate,
        string? userName = null,
        string? password = null,
        string? accessToken = null,
        DateTimeOffset? accessTokenExpiry = null)
    {
        AccessToken = accessToken;
        AccessTokenExpiry = accessTokenExpiry;
        Server = server;
        Database = database;
        Authentication = authentication;
        Encrypt = encrypt;
        TrustServerCertificate = trustServerCertificate;
        UserName = userName;
        Password = password;
    }

    /// <summary>SQL authentication: the window's login.</summary>
    public string? UserName { get; }

    /// <summary>SQL authentication: the window's password, as SSMS holds it (S5). Sent to the engine over its private
    /// stdio pipe; never logged, never printed by <see cref="ToString"/>.</summary>
    public string? Password { get; }

    /// <summary>Entra ID: the window's access token as SSMS renews it (S5). Same rules as <see cref="Password"/>.</summary>
    public string? AccessToken { get; }

    /// <summary>Entra ID: when <see cref="AccessToken"/> expires.</summary>
    public DateTimeOffset? AccessTokenExpiry { get; }

    /// <summary>This connection with a freshly read token.</summary>
    public EngineQueryConnection WithToken(string accessToken, DateTimeOffset expiry) =>
        new(Server, Database, Authentication, Encrypt, TrustServerCertificate, UserName, Password, accessToken, expiry);

    public string Server { get; }

    public string Database { get; }

    /// <summary><c>windows</c>, <c>sql</c> or <c>other:N</c> (SSMS's AuthenticationType).</summary>
    public string Authentication { get; }

    public bool Encrypt { get; }

    public bool TrustServerCertificate { get; }

    public bool Equals(EngineQueryConnection? other) =>
        other is not null
        && string.Equals(Server, other.Server, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Database, other.Database, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Authentication, other.Authentication, StringComparison.Ordinal)
        && Encrypt == other.Encrypt
        && TrustServerCertificate == other.TrustServerCertificate
        && string.Equals(UserName, other.UserName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Password, other.Password, StringComparison.Ordinal) // a new password must reach the engine
        && string.Equals(AccessToken, other.AccessToken, StringComparison.Ordinal); // and so must a renewed token

    public override bool Equals(object? obj) => Equals(obj as EngineQueryConnection);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Server) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(Database);

    /// <summary>For the diagnostics dialog only: names the server and database, never the password.</summary>
    public override string ToString() => $"{Server}/{Database} ({Authentication}{(UserName is null ? string.Empty : ", login " + UserName)}{(Password is null ? string.Empty : ", password from SSMS")}{(AccessToken is null ? string.Empty : ", token from SSMS until " + AccessTokenExpiry?.ToLocalTime().ToString("t", System.Globalization.CultureInfo.CurrentCulture))})";
}

/// <summary>A replacement of <see cref="Length"/> characters at <see cref="Start"/>, in the text that was formatted.</summary>
/// <summary>A column the picker offers (CMP-009).</summary>
public sealed class EngineColumn
{
    public EngineColumn(string source, string name, string? type, bool? nullable, string insertText)
    {
        Source = source;
        Name = name;
        Type = type;
        Nullable = nullable;
        InsertText = insertText;
    }

    public string Source { get; }

    public string Name { get; }

    public string? Type { get; }

    public bool? Nullable { get; }

    public string InsertText { get; }
}

/// <summary>The columns at the caret, in insertion order, and the snapshot range a pick replaces.</summary>
public sealed class EngineColumnPick
{
    public EngineColumnPick(object? tag, IReadOnlyList<EngineColumn> columns, int start, int length, string? problem)
    {
        Tag = tag;
        Columns = columns;
        Start = start;
        Length = length;
        Problem = problem;
    }

    public object? Tag { get; }

    public IReadOnlyList<EngineColumn> Columns { get; }

    public int Start { get; }

    public int Length { get; }

    /// <summary>Why there are no columns (no object names), or a connection failure.</summary>
    public string? Problem { get; }
}

public sealed class EngineTextEdit
{
    public EngineTextEdit(int start, int length, string newText)
    {
        Start = start;
        Length = length;
        NewText = newText;
    }

    public int Start { get; }

    public int Length { get; }

    public string NewText { get; }
}

/// <summary>Formatting edits for one exact document text, identified by its <see cref="Tag"/> (the editor snapshot).</summary>
public sealed class EngineFormatResult
{
    public EngineFormatResult(object? tag, IReadOnlyList<EngineTextEdit> edits, string? error)
    {
        Tag = tag;
        Edits = edits;
        Error = error;
    }

    public object? Tag { get; }

    /// <summary>Non-overlapping, in document order; offsets refer to the formatted text.</summary>
    public IReadOnlyList<EngineTextEdit> Edits { get; }

    /// <summary>Why no edits could be obtained (engine down, timeout); null on success, including "nothing to change".</summary>
    public string? Error { get; }
}

/// <summary>A window's text at a moment worth keeping (HIS-001). Holds the query: never log it.</summary>
public sealed class EngineHistoryEvent
{
    public const string Executed = "executed";
    public const string Closed = "closed";
    public const string Edited = "edited";

    /// <param name="text">Read when the event is sent, off the UI thread: from a snapshot, which cannot change.</param>
    public EngineHistoryEvent(string kind, string windowId, string windowName, Func<string> text, EngineQueryConnection? connection, int? selectionStart = null, int? selectionLength = null, bool isUnsaved = false)
    {
        Kind = kind;
        WindowId = windowId;
        WindowName = windowName;
        Text = text;
        Connection = connection;
        SelectionStart = selectionStart;
        SelectionLength = selectionLength;
        IsUnsaved = isUnsaved;
    }

    public string Kind { get; }

    public string WindowId { get; }

    public string WindowName { get; }

    public Func<string> Text { get; }

    /// <summary>The window's connection then; null when unknown.</summary>
    public EngineQueryConnection? Connection { get; }

    public int? SelectionStart { get; }

    public int? SelectionLength { get; }

    public bool IsUnsaved { get; }
}

/// <summary>What to look for in the history (HIS-002): all terms must match, null means any.</summary>
public sealed class EngineHistoryQuery
{
    public string? Text { get; set; }

    public string? Server { get; set; }

    public string? Database { get; set; }

    public DateTimeOffset? From { get; set; }

    public bool ClosedUnsavedOnly { get; set; }

    /// <summary>The newest this many.</summary>
    public int Limit { get; set; } = 200;
}

/// <summary>One text in the history, with its latest matching event. Holds names and SQL: never log it.</summary>
public sealed class EngineHistoryEntry
{
    public EngineHistoryEntry(long id, string kind, DateTimeOffset at, string windowName, string? server, string? database, string firstLine, bool isMasked, int times)
    {
        Id = id;
        Kind = kind;
        At = at;
        WindowName = windowName;
        Server = server;
        Database = database;
        FirstLine = firstLine;
        IsMasked = isMasked;
        Times = times;
    }

    public long Id { get; }

    /// <summary>One of the kinds of <see cref="EngineHistoryEvent"/>.</summary>
    public string Kind { get; }

    public DateTimeOffset At { get; }

    public string WindowName { get; }

    /// <summary>Null when the connection was unknown.</summary>
    public string? Server { get; }

    public string? Database { get; }

    public string FirstLine { get; }

    /// <summary>Passwords were replaced before it was stored.</summary>
    public bool IsMasked { get; }

    public int Times { get; }
}

public enum EngineHistoryScope
{
    Entry,
    Server,
    All,
}

public sealed class DocumentText
{
    public DocumentText(string text, object? tag)
    {
        Text = text;
        Tag = tag;
    }

    public string Text { get; }

    public object? Tag { get; }
}

/// <summary>Diagnostics for one document version, with the host tag captured when that version was sent.</summary>
public sealed class PublishedDiagnostics
{
    public PublishedDiagnostics(string uri, int? version, object? tag, IReadOnlyList<EngineDiagnostic> diagnostics)
    {
        Uri = uri;
        Version = version;
        Tag = tag;
        Diagnostics = diagnostics;
    }

    public string Uri { get; }

    public int? Version { get; }

    public object? Tag { get; }

    public IReadOnlyList<EngineDiagnostic> Diagnostics { get; }
}

/// <summary>
/// Host-independent client for the out-of-process engine (<c>sqlwc-lsp</c>) over LSP/JSON-RPC on stdio.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Never blocks the caller: every operation is queued to the thread pool.</item>
/// <item>Edits are debounced per document and sent as full-text <c>didChange</c> with increasing versions.</item>
/// <item>If the engine exits or the connection drops, it is restarted with back-off and every open document is
/// re-sent (<c>didOpen</c> with its current text). More than <see cref="MaxRestartsPerMinute"/> failures stop it.</item>
/// <item>On Windows the engine runs in a kill-on-close job object, so it cannot outlive the host process.</item>
/// <item>Results for superseded versions are dropped; round-trip latency (send → diagnostics) is recorded.</item>
/// </list>
/// Compiles for .NET Framework 4.8 (inside SSMS) and modern .NET (tests).
/// </remarks>
public sealed class EngineConnection : IDisposable
{
    private static readonly string[] RefactorKinds = ["refactor.rewrite"];

    public const int MaxRestartsPerMinute = 5;

    /// <summary>History events held while the engine is down; the oldest go first beyond this.</summary>
    public const int MaxQueuedHistory = 50;

    /// <summary>How often an event is offered again when the store cannot take it just then, and how long apart.</summary>
    private const int HistoryAttempts = 5;
    private static readonly TimeSpan HistoryRetry = TimeSpan.FromSeconds(1);

    /// <summary>Closing SSMS closes every window at once: how long its last history events may take to be stored.</summary>
    private static readonly TimeSpan HistoryFlush = TimeSpan.FromSeconds(2);

    private readonly Func<ProcessStartInfo> _startInfo;
    private readonly Action<string> _log;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private readonly Dictionary<string, OpenDocument> _documents = new(StringComparer.Ordinal);
    private readonly List<DateTime> _restarts = [];
    private readonly List<double> _roundTripsMs = [];

    private Process? _process;
    private JsonRpc? _rpc;
    private JobObject? _job;
    private Task _ready = Task.CompletedTask;
    private string? _serverVersion;
    private int _generation;
    private bool _disposed;
    private bool _failed;
    private Stopwatch? _downtime;
    private double? _lastRestartMs;

    private readonly Queue<EngineHistoryEvent> _history = new();
    private Task _historySending = Task.CompletedTask;
    private bool _isSendingHistory;
    private int _historyDropped;

    public EngineConnection(Func<ProcessStartInfo> startInfo, Action<string> log, TimeSpan debounce)
    {
        _startInfo = startInfo ?? throw new ArgumentNullException(nameof(startInfo));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _debounce = debounce;
    }

    /// <summary>Raised on a thread-pool thread whenever the engine publishes diagnostics for an open document.</summary>
    public event Action<PublishedDiagnostics>? DiagnosticsPublished;

    /// <summary>Raised on a thread-pool thread after the engine (re)starts and documents are resynchronised.</summary>
    public event Action<int>? Ready;

    public int? ProcessId
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return _process is { HasExited: false } ? _process.Id : null;
                }
                catch (InvalidOperationException)
                {
                    return null;
                }
            }
        }
    }

    /// <summary>The running engine's <c>serverInfo.version</c> from the LSP handshake; null until it completes.</summary>
    public string? ServerVersion
    {
        get
        {
            lock (_gate)
            {
                return _serverVersion;
            }
        }
    }

    public int RestartCount
    {
        get
        {
            lock (_gate)
            {
                return _restarts.Count;
            }
        }
    }

    public string Status
    {
        get
        {
            lock (_gate)
            {
                var state = _failed ? "FAILED (gave up after repeated crashes)" : _process is null ? "not started" : "running";
                var latency = _roundTripsMs.Count == 0
                    ? "no round trips yet"
                    : $"round trips n={_roundTripsMs.Count} p50={Percentile(0.50):0} ms p95={Percentile(0.95):0} ms max={_roundTripsMs.Max():0} ms";
                var restart = _lastRestartMs is { } ms ? $" last restart {ms:0} ms;" : string.Empty;
                return $"engine {state}, pid {ProcessId?.ToString() ?? "-"}, restarts {_restarts.Count};{restart} documents {_documents.Count}; {latency}";
            }
        }
    }

    /// <summary>Starts the engine if it is not running. Safe to call repeatedly.</summary>
    public void EnsureStarted()
    {
        lock (_gate)
        {
            if (_disposed || _failed || _process is not null)
            {
                return;
            }

            StartLocked();
        }
    }

    public void Open(string uri, Func<DocumentText> currentText)
    {
        OpenDocument document;
        lock (_gate)
        {
            if (_disposed || _documents.ContainsKey(uri))
            {
                return;
            }

            document = new OpenDocument(uri, currentText);
            _documents[uri] = document;
        }

        EnsureStarted();
        _ = Task.Run(() => SendOpenAsync(document));
    }

    /// <summary>Schedules a debounced full-text update; rapid edits coalesce into one message.</summary>
    public void Change(string uri)
    {
        lock (_gate)
        {
            if (_disposed || !_documents.TryGetValue(uri, out var document))
            {
                return;
            }

            document.Dirty = true;
            document.Debounce ??= new Timer(_ => _ = Task.Run(() => SendChangeAsync(document)), null, Timeout.Infinite, Timeout.Infinite);
            document.Debounce.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    public void Close(string uri)
    {
        OpenDocument? document;
        lock (_gate)
        {
            if (!_documents.TryGetValue(uri, out document))
            {
                return;
            }

            _documents.Remove(uri);
            document.Debounce?.Dispose();
        }

        _ = Task.Run(() => SendAsync(rpc => rpc.NotifyWithParameterObjectAsync("textDocument/didClose", new { textDocument = new { uri } })));
    }

    public void Dispose()
    {
        Process? process;
        JsonRpc? rpc;
        JobObject? job;
        Task historySending;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            historySending = _historySending;
        }

        historySending.Wait(HistoryFlush);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var document in _documents.Values)
            {
                document.Debounce?.Dispose();
            }

            _documents.Clear();
            (process, rpc, job) = (_process, _rpc, _job);
            (_process, _rpc, _job) = (null, null, null);
        }

        try
        {
            if (rpc is not null)
            {
                // Polite LSP shutdown, bounded so disposal never hangs the host.
                var shutdown = rpc.InvokeAsync<object?>("shutdown");
                if (shutdown.Wait(TimeSpan.FromSeconds(1)))
                {
                    rpc.NotifyAsync("exit").Wait(TimeSpan.FromMilliseconds(500));
                }
            }
        }
        catch (Exception exception) when (exception is AggregateException or ConnectionLostException or ObjectDisposedException)
        {
        }

        try
        {
            if (process is { HasExited: false } && !process.WaitForExit(1000))
            {
                process.Kill();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        rpc?.Dispose();
        process?.Dispose();
        job?.Dispose();
        _log("Engine stopped.");
    }

    // ───────────────────────────── lifecycle ─────────────────────────────

    private void StartLocked()
    {
        var generation = ++_generation;
        Process process;
        try
        {
            var info = _startInfo();
            info.UseShellExecute = false;
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.CreateNoWindow = true;
            process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.Start();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or System.IO.IOException)
        {
            _log($"Engine failed to start: {exception.GetType().Name}: {exception.Message}");
            ScheduleRestartLocked(generation);
            return;
        }

        if (JobObject.IsSupported)
        {
            _job ??= new JobObject();
            _job.Assign(process);
        }

        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                _log($"engine stderr: {e.Data}");
            }
        };
        process.BeginErrorReadLine();
        process.Exited += (_, _) => OnConnectionLost(generation, $"engine process exited (code {SafeExitCode(process)})");

        var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, new JsonMessageFormatter()));
        rpc.AddLocalRpcTarget(new ClientTarget(this));
        rpc.Disconnected += (_, e) => OnConnectionLost(generation, $"connection lost ({e.Reason})");
        rpc.StartListening();

        // Sends wait for the LSP handshake only — not for resynchronisation, which itself sends (no self-wait).
        var initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _process = process;
        _rpc = rpc;
        _ready = initialized.Task;
        _ = Task.Run(() => InitializeAsync(rpc, generation, initialized));
        _log($"Engine started: pid {process.Id} ({process.StartInfo.FileName}).");
    }

    private async Task InitializeAsync(JsonRpc rpc, int generation, TaskCompletionSource<bool> initialized)
    {
        try
        {
            var result = await rpc.InvokeWithParameterObjectAsync<JToken>("initialize", new { processId = Process.GetCurrentProcess().Id, rootUri = (string?)null, capabilities = new { } })
                .ConfigureAwait(false);
            var version = result?.SelectToken("serverInfo.version")?.ToString();
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _serverVersion = version;
                }
            }

            await rpc.NotifyWithParameterObjectAsync("initialized", new { }).ConfigureAwait(false);
            initialized.TrySetResult(true);
            _log($"Engine ready (LSP handshake complete, generation {generation}, sqlwc-lsp {version ?? "version unknown"}).");
        }
        catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException or RemoteInvocationException)
        {
            _log($"Engine initialise failed: {exception.Message}");
            initialized.TrySetResult(false); // pending sends proceed and fail fast; the restart path resynchronises
            return;
        }

        List<OpenDocument> resync;
        lock (_gate)
        {
            if (generation != _generation || _disposed)
            {
                return;
            }

            resync = [.. _documents.Values];
            if (_downtime is not null)
            {
                _lastRestartMs = _downtime.Elapsed.TotalMilliseconds;
                _downtime = null;
            }
        }

        // After a restart the engine has no documents: re-send every open document with its current text.
        foreach (var document in resync)
        {
            if (document.OpenedInGeneration != generation)
            {
                await SendOpenAsync(document).ConfigureAwait(false);
            }
        }

        if (_lastRestartMs is { } ms && RestartCount > 0)
        {
            _log($"Engine ready after restart in {ms:0} ms; resynchronised {resync.Count} document(s).");
        }

        Ready?.Invoke(generation);
    }

    private void OnConnectionLost(int generation, string reason)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation || _process is null)
            {
                return; // already handled for this generation, or shutting down
            }

            _log($"Engine lost: {reason}.");
            _downtime = Stopwatch.StartNew();
            try
            {
                _rpc?.Dispose();
                if (_process is { HasExited: false })
                {
                    _process.Kill();
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            _process.Dispose();
            _process = null;
            _rpc = null;
            ScheduleRestartLocked(generation);
        }
    }

    private void ScheduleRestartLocked(int generation)
    {
        var now = DateTime.UtcNow;
        _restarts.RemoveAll(t => now - t > TimeSpan.FromMinutes(1));
        if (_restarts.Count >= MaxRestartsPerMinute)
        {
            _failed = true;
            _log($"Engine failed {MaxRestartsPerMinute} times within a minute; not restarting. Diagnostics are unavailable.");
            return;
        }

        _restarts.Add(now);
        var delay = TimeSpan.FromMilliseconds(200 * _restarts.Count);
        _ = Task.Delay(delay).ContinueWith(
            _ =>
            {
                lock (_gate)
                {
                    if (!_disposed && !_failed && _process is null && generation == _generation)
                    {
                        StartLocked();
                    }
                }
            },
            TaskScheduler.Default);
    }

    // ───────────────────────────── documents ─────────────────────────────

    private async Task SendOpenAsync(OpenDocument document)
    {
        int generation;
        lock (_gate)
        {
            generation = _generation;
        }

        var text = document.Capture();
        var version = document.Record(text.Tag);
        document.OpenedInGeneration = generation;
        await SendAsync(rpc => rpc.NotifyWithParameterObjectAsync("textDocument/didOpen", new
        {
            textDocument = new { uri = document.Uri, languageId = "sql", version, text = text.Text },
        })).ConfigureAwait(false);

        // After a restart the engine has forgotten connections too: re-send it with the document.
        if (document.Connection is { } connection)
        {
            await SendConnectionAsync(document.Uri, connection).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tells the engine which server and database <paramref name="uri"/> is connected to (sent only when it changes,
    /// and again after an engine restart). The engine loads that database's catalogue for schema-aware completion.
    /// </summary>
    public void SetConnection(string uri, EngineQueryConnection? connection)
    {
        OpenDocument? document;
        lock (_gate)
        {
            if (!_documents.TryGetValue(uri, out document) || Equals(document.Connection, connection))
            {
                return;
            }

            document.Connection = connection;
        }

        _log($"Connection for {uri}: {(connection is null ? "none" : connection.Authentication + (connection.Password is null ? string.Empty : ", password from SSMS") + (connection.AccessToken is null ? string.Empty : ", token from SSMS"))}."); // the log is shared: no names
        _ = Task.Run(() => SendConnectionAsync(uri, connection));
    }

    private Task SendConnectionAsync(string uri, EngineQueryConnection? connection) =>
        SendAsync(rpc => rpc.NotifyWithParameterObjectAsync("sqlwc/setConnection", new
        {
            textDocument = new { uri },
            server = connection?.Server,
            database = connection?.Database,
            authentication = connection?.Authentication,
            encrypt = connection?.Encrypt ?? false,
            trustServerCertificate = connection?.TrustServerCertificate ?? false,
            userName = connection?.UserName,
            password = connection?.Password,
            accessToken = connection?.AccessToken,
            accessTokenExpiry = connection?.AccessTokenExpiry,
        }));

    /// <summary>
    /// CMP-011: tells the engine the user inserted this item, for its local usage history. Fire-and-forget: never blocks
    /// the commit, and dropped when the engine is down.
    /// </summary>
    public void NotifyCompletionAccepted(string uri, EngineCompletionItem item)
    {
        if (item is null)
        {
            return;
        }

        _ = Task.Run(() => SendAsync(rpc => rpc.NotifyWithParameterObjectAsync("sqlwc/completionAccepted", new
        {
            textDocument = new { uri },
            label = item.Label,
            kind = item.Kind,
        })));
    }

    /// <summary>
    /// HIS-001: hands the engine a window's text to keep. Returns at once. Events are sent in order, one at a time, and
    /// each is held until the engine confirms it, so a restart in between loses nothing.
    /// </summary>
    public void RecordHistory(EngineHistoryEvent captured)
    {
        lock (_gate)
        {
            if (_disposed || _failed || captured is null)
            {
                return;
            }

            if (_history.Count >= MaxQueuedHistory)
            {
                _history.Dequeue();
                _historyDropped++;
            }

            _history.Enqueue(captured);
            if (!_isSendingHistory)
            {
                _isSendingHistory = true;
                _historySending = Task.Run(SendHistoryAsync);
            }
        }
    }

    private async Task SendHistoryAsync()
    {
        var failures = 0; // of the event at the front
        while (true)
        {
            EngineHistoryEvent next;
            JsonRpc? rpc;
            Task ready;
            lock (_gate)
            {
                if (_historyDropped > 0)
                {
                    _log($"History: {_historyDropped} event(s) dropped while the engine was unavailable.");
                    _historyDropped = 0;
                }

                if (_disposed || _failed || _history.Count == 0)
                {
                    _history.Clear();
                    _isSendingHistory = false;
                    return;
                }

                (next, rpc, ready) = (_history.Peek(), _rpc, _ready);
            }

            var isDone = false;
            if (rpc is not null)
            {
                try
                {
                    await ready.ConfigureAwait(false);
                    var outcome = await rpc.InvokeWithParameterObjectAsync<string>("sqlwc/historyRecord", new
                    {
                        kind = next.Kind,
                        windowId = next.WindowId,
                        windowName = next.WindowName,
                        text = next.Text(),
                        selectionStart = next.SelectionStart,
                        selectionLength = next.SelectionLength,
                        isUnsaved = next.IsUnsaved,
                        server = next.Connection?.Server,
                        database = next.Connection?.Database,
                        login = next.Connection?.UserName,
                    }).ConfigureAwait(false);
                    if (outcome == "failed" && ++failures < HistoryAttempts)
                    {
                        await Task.Delay(HistoryRetry).ConfigureAwait(false);
                        continue;
                    }

                    if (outcome == "failed")
                    {
                        _log("History: an event was dropped, as it could not be stored.");
                    }

                    isDone = true; // kept, or refused on purpose (excluded, off)
                }
                catch (RemoteInvocationException exception)
                {
                    _log($"History: the engine could not take an event ({exception.GetType().Name}).");
                    isDone = true; // it would fail again
                }
                catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException or System.IO.IOException)
                {
                }
            }

            if (isDone)
            {
                failures = 0;
                lock (_gate)
                {
                    if (_history.Count > 0 && ReferenceEquals(_history.Peek(), next)) // not if it was dropped meanwhile
                    {
                        _history.Dequeue();
                    }
                }
            }
            else
            {
                await Task.Delay(100).ConfigureAwait(false); // restarting
            }
        }
    }

    /// <summary>Whether history is recorded and how much is kept, as one line for diagnostics.</summary>
    public async Task<string> GetHistoryStatusAsync(CancellationToken cancellationToken)
    {
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            (rpc, ready) = (_rpc, _ready);
        }

        if (rpc is null)
        {
            return "engine not running";
        }

        try
        {
            await WhenReadyAsync(ready, cancellationToken).ConfigureAwait(false);
            var status = await rpc.InvokeWithCancellationAsync<JToken>("sqlwc/historyStatus", null, cancellationToken).ConfigureAwait(false);
            var state = status?.Value<string>("offReason") is { } reason ? $"off: {reason}" : "on";
            var notice = status?.Value<string>("notice") is { } message ? $"; {message}" : string.Empty;
            return $"{state}, {status?.Value<int>("entries")} entries, {(status?.Value<long>("bytes") ?? 0) / 1024} KB{notice}";
        }
        catch (Exception exception) when (exception is OperationCanceledException or ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return "unavailable: " + exception.GetType().Name;
        }
    }

    /// <summary>HIS-002: the newest matching entries, or why there is no answer. Starts the engine if needed.</summary>
    public async Task<(IReadOnlyList<EngineHistoryEntry> Entries, string? Problem)> SearchHistoryAsync(EngineHistoryQuery query, CancellationToken cancellationToken)
    {
        var (result, problem) = await AskHistoryAsync("sqlwc/historySearch", new
        {
            text = query.Text,
            server = query.Server,
            database = query.Database,
            from = query.From?.ToUnixTimeMilliseconds(),
            closedUnsavedOnly = query.ClosedUnsavedOnly,
            limit = query.Limit,
        }, cancellationToken).ConfigureAwait(false);
        var entries = (result as JArray ?? new JArray()).Select(e => new EngineHistoryEntry(
            e.Value<long>("id"),
            e.Value<string>("kind") ?? string.Empty,
            DateTimeOffset.FromUnixTimeMilliseconds(e.Value<long>("at")).ToLocalTime(),
            e.Value<string>("windowName") ?? string.Empty,
            e.Value<string>("server"),
            e.Value<string>("database"),
            e.Value<string>("firstLine") ?? string.Empty,
            e.Value<bool>("isMasked"),
            e.Value<int>("times"))).ToList();
        return (entries, problem);
    }

    /// <summary>An entry's whole text, or why there is none.</summary>
    public async Task<(string? Text, string? Problem)> GetHistoryTextAsync(long id, CancellationToken cancellationToken)
    {
        var (result, problem) = await AskHistoryAsync("sqlwc/historyGet", new { id }, cancellationToken).ConfigureAwait(false);
        var text = (result as JObject)?.Value<string>("text");
        return (text, problem ?? (text is null ? "this entry is no longer in the history" : null));
    }

    /// <summary>
    /// HIS-004: the window closed last with unsaved changes, leaving out what was reopened already. All null when there is
    /// none. Closing a reopened window makes a new entry, so it can be reopened again.
    /// </summary>
    public async Task<(EngineHistoryEntry? Entry, string? Text, string? Problem)> GetLastClosedAsync(ICollection<long> reopened, CancellationToken cancellationToken)
    {
        // Newest first, so at most the reopened ones come before it.
        var query = new EngineHistoryQuery { ClosedUnsavedOnly = true, Limit = reopened.Count + 1 };
        var (entries, problem) = await SearchHistoryAsync(query, cancellationToken).ConfigureAwait(false);
        if (entries.FirstOrDefault(e => !reopened.Contains(e.Id)) is not { } entry)
        {
            return (null, null, problem);
        }

        (var text, problem) = await GetHistoryTextAsync(entry.Id, cancellationToken).ConfigureAwait(false);
        return (entry, text, problem);
    }

    /// <summary>The servers and databases with entries; none when the engine cannot say.</summary>
    public async Task<IReadOnlyList<(string Server, string Database)>> GetHistoryPlacesAsync(CancellationToken cancellationToken)
    {
        var (result, _) = await AskHistoryAsync("sqlwc/historyPlaces", null, cancellationToken).ConfigureAwait(false);
        return (result as JArray ?? new JArray()).Select(p => (p.Value<string>("server") ?? string.Empty, p.Value<string>("database") ?? string.Empty)).ToList();
    }

    /// <summary>HIS-007: null when it is gone, otherwise why not.</summary>
    public async Task<string?> DeleteHistoryAsync(EngineHistoryScope scope, long? id, string? server, CancellationToken cancellationToken)
    {
        // What was captured before must be stored first, or it would come back afterwards.
        if (!await IsHistorySentAsync(cancellationToken).ConfigureAwait(false))
        {
            return "recent queries are still being stored; try again in a moment";
        }

        var (result, problem) = await AskHistoryAsync("sqlwc/historyDelete", new { scope = scope.ToString().ToLowerInvariant(), id, server }, cancellationToken).ConfigureAwait(false);
        return problem ?? (result?.Type == JTokenType.Boolean && result.Value<bool>() ? null : "not everything could be removed from the history file, perhaps because another SSMS is using it; try again in a moment");
    }

    private async Task<bool> IsHistorySentAsync(CancellationToken cancellationToken)
    {
        EnsureStarted();
        Task sending;
        lock (_gate)
        {
            sending = _historySending;
        }

        await Task.WhenAny(sending, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
        return sending.IsCompleted;
    }

    /// <summary>Waits for the handshake, but no longer than the caller does: an engine can hang while starting.</summary>
    private static async Task WhenReadyAsync(Task ready, CancellationToken cancellationToken)
    {
        await Task.WhenAny(ready, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<(JToken? Result, string? Problem)> AskHistoryAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        EnsureStarted(); // the history can be opened before any query window
        JsonRpc? rpc;
        Task ready;
        Task sending;
        lock (_gate)
        {
            (rpc, ready, sending) = (_rpc, _ready, _historySending);
        }

        if (rpc is null)
        {
            return (null, "the engine is not running");
        }

        try
        {
            await WhenReadyAsync(ready, cancellationToken).ConfigureAwait(false);
            await Task.WhenAny(sending, Task.Delay(HistoryFlush, cancellationToken)).ConfigureAwait(false); // so a window closed just now is included
            var result = parameters is null
                ? await rpc.InvokeWithCancellationAsync<JToken>(method, null, cancellationToken).ConfigureAwait(false)
                : await rpc.InvokeWithParameterObjectAsync<JToken>(method, parameters, cancellationToken).ConfigureAwait(false);
            return (result, null);
        }
        catch (OperationCanceledException)
        {
            return (null, "timed out");
        }
        catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return (null, "the engine connection failed: " + exception.GetType().Name);
        }
    }

    /// <summary>The engine's catalogue state for <paramref name="uri"/>, as one line for diagnostics.</summary>
    public async Task<string> GetCatalogueStatusAsync(string uri, CancellationToken cancellationToken)
    {
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            (rpc, ready) = (_rpc, _ready);
        }

        if (rpc is null)
        {
            return "engine not running";
        }

        try
        {
            await ready.ConfigureAwait(false);
            var status = await rpc.InvokeWithParameterObjectAsync<JToken>("sqlwc/catalogueStatus", new { textDocument = new { uri } }, cancellationToken).ConfigureAwait(false);
            var state = status?.Value<string>("state") ?? "?";
            var where = status?.Value<string>("server") is { } server ? $" {server}/{status?.Value<string>("database")}" : string.Empty;
            var objects = status?.Value<int?>("objects") is int count && count > 0 ? $", {count:N0} objects ({status?.Value<string>("completeness")}), loaded {status?.Value<string>("loadedAt")}" : string.Empty;
            var error = status?.Value<string>("error") is { } message ? $" — {message}" : string.Empty;
            return state + where + objects + error;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return "unavailable: " + exception.GetType().Name;
        }
    }

    private async Task SendChangeAsync(OpenDocument document, DocumentText? exactText = null)
    {
        lock (_gate)
        {
            if (!_documents.ContainsKey(document.Uri))
            {
                return;
            }
        }

        document.Dirty = false;
        var text = exactText ?? document.Capture();
        var version = document.Record(text.Tag);
        await SendAsync(rpc => rpc.NotifyWithParameterObjectAsync("textDocument/didChange", new
        {
            textDocument = new { uri = document.Uri, version },
            contentChanges = new[] { new { text = text.Text } },
        })).ConfigureAwait(false);
    }

    /// <summary>Sends once the engine is initialised; drops the message if the connection is down (resync covers it).</summary>
    private async Task SendAsync(Func<JsonRpc, Task> send)
    {
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            (rpc, ready) = (_rpc, _ready);
        }

        if (rpc is null)
        {
            return;
        }

        try
        {
            await ready.ConfigureAwait(false);
            await send(rpc).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException or System.IO.IOException)
        {
        }
    }

    /// <summary>
    /// Requests completion at a zero-based line/character. Pending (debounced) edits are flushed first so the
    /// engine sees exactly what the user sees; the server processes messages in order. Returns an empty list
    /// if the engine is unavailable or the request is cancelled — completion must never block typing.
    /// </summary>
    public async Task<IReadOnlyList<EngineCompletionItem>> CompleteAsync(string uri, int line, int character, CancellationToken cancellationToken)
    {
        OpenDocument? document;
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            _documents.TryGetValue(uri, out document);
            (rpc, ready) = (_rpc, _ready);
        }

        if (document is null || rpc is null)
        {
            return Array.Empty<EngineCompletionItem>();
        }

        try
        {
            if (document.Dirty)
            {
                document.Debounce?.Change(Timeout.Infinite, Timeout.Infinite);
                await SendChangeAsync(document).ConfigureAwait(false);
            }

            await ready.ConfigureAwait(false);
            var result = await rpc.InvokeWithParameterObjectAsync<JToken>(
                "textDocument/completion",
                new { textDocument = new { uri }, position = new { line, character } },
                cancellationToken).ConfigureAwait(false);

            var items = (result?["items"] as JArray ?? new JArray())
                .Select(i => new EngineCompletionItem(
                    i.Value<string>("label") ?? string.Empty,
                    i.Value<int?>("kind") ?? 0,
                    i.Value<string>("detail"),
                    i.Value<string>("insertText"),
                    i.Value<int?>("insertTextFormat") == 2,
                    i.Value<string>("documentation"),
                    i.Value<string>("sortText")))
                .Where(i => i.Label.Length > 0)
                .ToList();
            return items;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return Array.Empty<EngineCompletionItem>();
        }
    }

    /// <summary>
    /// Asks the engine to expand the wildcard at <paramref name="start"/> (when <paramref name="end"/> equals it) or every
    /// wildcard in [<paramref name="start"/>, <paramref name="end"/>) of <paramref name="text"/>, which is sent first so
    /// the edits refer to exactly that snapshot (as <see cref="FormatAsync"/>).
    /// </summary>
    public async Task<EngineWildcardResult> ExpandWildcardsAsync(string uri, DocumentText text, int start, int end, CancellationToken cancellationToken)
    {
        OpenDocument? document;
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            _documents.TryGetValue(uri, out document);
            (rpc, ready) = (_rpc, _ready);
        }

        if (document is null || rpc is null)
        {
            return new EngineWildcardResult(text.Tag, Array.Empty<EngineTextEdit>(), null, false, "the engine is not running or the document is not tracked");
        }

        try
        {
            document.Debounce?.Change(Timeout.Infinite, Timeout.Infinite);
            await SendChangeAsync(document, text).ConfigureAwait(false);
            await ready.ConfigureAwait(false);

            var lineStarts = LineStarts(text.Text);
            var actions = await rpc.InvokeWithParameterObjectAsync<JToken>(
                "textDocument/codeAction",
                new
                {
                    textDocument = new { uri },
                    range = new { start = Position(lineStarts, start), end = Position(lineStarts, end) },
                    context = new { diagnostics = Array.Empty<object>(), only = RefactorKinds },
                },
                cancellationToken).ConfigureAwait(false);
            if ((actions as JArray)?.FirstOrDefault() is not JObject action)
            {
                return new EngineWildcardResult(text.Tag, Array.Empty<EngineTextEdit>(), null, false, null);
            }

            if (action["disabled"]?.Value<string>("reason") is { } reason)
            {
                return new EngineWildcardResult(text.Tag, Array.Empty<EngineTextEdit>(), reason, false, null);
            }

            var edits = new List<EngineTextEdit>();
            foreach (var edit in action["edit"]?["changes"]?[uri] as JArray ?? new JArray())
            {
                var from = Offset(lineStarts, text.Text.Length, edit["range"]?["start"]);
                var to = Offset(lineStarts, text.Text.Length, edit["range"]?["end"]);
                if (from < 0 || to < from)
                {
                    return new EngineWildcardResult(text.Tag, Array.Empty<EngineTextEdit>(), null, false, "the engine returned an edit outside the document");
                }

                edits.Add(new EngineTextEdit(from, to - from, edit.Value<string>("newText") ?? string.Empty));
            }

            edits.Sort((a, b) => a.Start.CompareTo(b.Start));
            var summary = action.Value<string>("title");
            var problem = action["data"]?.Value<string>("problem");
            return new EngineWildcardResult(text.Tag, edits, problem is null ? summary : $"{summary}; others left: {problem}", edits.Count > 0, null);
        }
        catch (OperationCanceledException)
        {
            return new EngineWildcardResult(text.Tag, Array.Empty<EngineTextEdit>(), null, false, "timed out or cancelled");
        }
        catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return new EngineWildcardResult(text.Tag, Array.Empty<EngineTextEdit>(), null, false, "the engine connection failed: " + exception.GetType().Name);
        }
    }

    /// <summary>
    /// CMP-009: the columns a pick can insert at <paramref name="offset"/> in <paramref name="text"/> — the exact editor
    /// snapshot, sent first as for <see cref="ExpandWildcardsAsync"/> — and the range a pick replaces, as offsets into it.
    /// </summary>
    public async Task<EngineColumnPick> PickColumnsAsync(string uri, DocumentText text, int offset, CancellationToken cancellationToken)
    {
        OpenDocument? document;
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            _documents.TryGetValue(uri, out document);
            (rpc, ready) = (_rpc, _ready);
        }

        if (document is null || rpc is null)
        {
            return new EngineColumnPick(text.Tag, Array.Empty<EngineColumn>(), offset, 0, "the engine is not running or the document is not tracked");
        }

        try
        {
            document.Debounce?.Change(Timeout.Infinite, Timeout.Infinite);
            await SendChangeAsync(document, text).ConfigureAwait(false);
            await ready.ConfigureAwait(false);

            var lineStarts = LineStarts(text.Text);
            var result = await rpc.InvokeWithParameterObjectAsync<JToken>(
                "sqlwc/pickColumns",
                new { textDocument = new { uri }, position = Position(lineStarts, offset) },
                cancellationToken).ConfigureAwait(false);
            if (result is not JObject pick)
            {
                return new EngineColumnPick(text.Tag, Array.Empty<EngineColumn>(), offset, 0, "the engine does not know this document");
            }

            var from = Offset(lineStarts, text.Text.Length, pick["range"]?["start"]);
            var to = Offset(lineStarts, text.Text.Length, pick["range"]?["end"]);
            if (from < 0 || to < from)
            {
                return new EngineColumnPick(text.Tag, Array.Empty<EngineColumn>(), offset, 0, "the engine returned a range outside the document");
            }

            var columns = (pick["columns"] as JArray ?? new JArray())
                .Select(c => new EngineColumn(
                    c.Value<string>("source") ?? string.Empty,
                    c.Value<string>("name") ?? string.Empty,
                    c.Value<string>("type"),
                    c.Value<bool?>("nullable"),
                    c.Value<string>("insertText") ?? string.Empty))
                .Where(c => c.InsertText.Length > 0)
                .ToList();
            return new EngineColumnPick(text.Tag, columns, from, to - from, pick.Value<string>("problem"));
        }
        catch (OperationCanceledException)
        {
            return new EngineColumnPick(text.Tag, Array.Empty<EngineColumn>(), offset, 0, "timed out or cancelled");
        }
        catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return new EngineColumnPick(text.Tag, Array.Empty<EngineColumn>(), offset, 0, "the engine connection failed: " + exception.GetType().Name);
        }
    }

    /// <summary>
    /// Requests the signature of the call around a zero-based line/character (CMP-005), after flushing pending edits
    /// as <see cref="CompleteAsync"/> does. Null outside a known call, or when the engine is unavailable.
    /// </summary>
    public async Task<EngineSignatureHelp?> GetSignatureHelpAsync(string uri, int line, int character, CancellationToken cancellationToken)
    {
        OpenDocument? document;
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            _documents.TryGetValue(uri, out document);
            (rpc, ready) = (_rpc, _ready);
        }

        if (document is null || rpc is null)
        {
            return null;
        }

        try
        {
            if (document.Dirty)
            {
                document.Debounce?.Change(Timeout.Infinite, Timeout.Infinite);
                await SendChangeAsync(document).ConfigureAwait(false);
            }

            await ready.ConfigureAwait(false);
            var result = await rpc.InvokeWithParameterObjectAsync<JToken>(
                "textDocument/signatureHelp",
                new { textDocument = new { uri }, position = new { line, character } },
                cancellationToken).ConfigureAwait(false);
            if (result is not JObject help || help["signatures"] is not JArray { Count: > 0 } signatures)
            {
                return null;
            }

            var parsed = signatures
                .Select(s => new EngineSignature(
                    s.Value<string>("label") ?? string.Empty,
                    s.Value<string>("documentation"),
                    (s["parameters"] as JArray ?? new JArray())
                        .Select(p => p["label"] is JArray { Count: 2 } offsets
                            ? new EngineSignatureParameter(offsets[0].Value<int>(), offsets[1].Value<int>() - offsets[0].Value<int>(), p.Value<string>("documentation"))
                            : null)
                        .Where(p => p is not null)
                        .Select(p => p!)
                        .ToList()))
                .ToList();
            var active = Math.Max(0, Math.Min(help.Value<int?>("activeSignature") ?? 0, parsed.Count - 1));
            return new EngineSignatureHelp(parsed, active, help.Value<int?>("activeParameter") ?? 0);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Formats <paramref name="text"/> — the exact editor snapshot the caller will edit — or the
    /// [<paramref name="rangeStart"/>, <paramref name="rangeEnd"/>) part of it. The text is sent first, so the engine
    /// formats precisely that snapshot (the server processes messages in order); the result carries its tag so the
    /// caller can refuse to apply edits to a buffer that changed meanwhile. Edits come back as absolute offsets,
    /// converted with the engine's own line rules (\r\n, \n, \r), independent of how the editor counts lines.
    /// </summary>
    public async Task<EngineFormatResult> FormatAsync(
        string uri, DocumentText text, int? rangeStart, int? rangeEnd, int tabSize, bool insertSpaces, CancellationToken cancellationToken)
    {
        OpenDocument? document;
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            _documents.TryGetValue(uri, out document);
            (rpc, ready) = (_rpc, _ready);
        }

        if (document is null || rpc is null)
        {
            return new EngineFormatResult(text.Tag, Array.Empty<EngineTextEdit>(), "the engine is not running or the document is not tracked");
        }

        try
        {
            document.Debounce?.Change(Timeout.Infinite, Timeout.Infinite);
            await SendChangeAsync(document, text).ConfigureAwait(false);
            await ready.ConfigureAwait(false);

            var lineStarts = LineStarts(text.Text);
            var options = new { tabSize, insertSpaces };
            JToken? result;
            if (rangeStart is { } start && rangeEnd is { } end)
            {
                result = await rpc.InvokeWithParameterObjectAsync<JToken>(
                    "textDocument/rangeFormatting",
                    new { textDocument = new { uri }, range = new { start = Position(lineStarts, start), end = Position(lineStarts, end) }, options },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result = await rpc.InvokeWithParameterObjectAsync<JToken>(
                    "textDocument/formatting", new { textDocument = new { uri }, options }, cancellationToken).ConfigureAwait(false);
            }

            var edits = new List<EngineTextEdit>();
            foreach (var edit in result as JArray ?? new JArray())
            {
                var from = Offset(lineStarts, text.Text.Length, edit["range"]?["start"]);
                var to = Offset(lineStarts, text.Text.Length, edit["range"]?["end"]);
                if (from < 0 || to < from)
                {
                    return new EngineFormatResult(text.Tag, Array.Empty<EngineTextEdit>(), "the engine returned an edit outside the document");
                }

                edits.Add(new EngineTextEdit(from, to - from, edit.Value<string>("newText") ?? string.Empty));
            }

            edits.Sort((a, b) => a.Start.CompareTo(b.Start));
            return new EngineFormatResult(text.Tag, edits, null);
        }
        catch (OperationCanceledException)
        {
            return new EngineFormatResult(text.Tag, Array.Empty<EngineTextEdit>(), "timed out or cancelled");
        }
        catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return new EngineFormatResult(text.Tag, Array.Empty<EngineTextEdit>(), "the engine connection failed: " + exception.GetType().Name);
        }
    }

    /// <summary>Line start offsets, with the engine's line breaks: \r\n, \n or \r.</summary>
    internal static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                starts.Add(i + 1);
            }
            else if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return starts;
    }

    private static object Position(List<int> lineStarts, int offset)
    {
        var index = lineStarts.BinarySearch(offset);
        var line = index >= 0 ? index : ~index - 1;
        return new { line, character = offset - lineStarts[line] };
    }

    private static int Offset(List<int> lineStarts, int length, JToken? position)
    {
        var line = position?.Value<int?>("line") ?? -1;
        var character = position?.Value<int?>("character") ?? -1;
        if (line < 0 || character < 0 || line >= lineStarts.Count)
        {
            return -1;
        }

        var offset = lineStarts[line] + character;
        return offset <= length ? offset : -1;
    }

    private void OnPublishDiagnostics(JToken parameters)
    {
        var uri = parameters.Value<string>("uri") ?? string.Empty;
        var version = parameters.Value<int?>("version");
        var diagnostics = (parameters["diagnostics"] as JArray ?? new JArray())
            .Select(d => new EngineDiagnostic(
                d["range"]?["start"]?.Value<int>("line") ?? 0,
                d["range"]?["start"]?.Value<int>("character") ?? 0,
                d["range"]?["end"]?.Value<int>("line") ?? 0,
                d["range"]?["end"]?.Value<int>("character") ?? 0,
                d.Value<string>("code") ?? string.Empty,
                d.Value<string>("message") ?? string.Empty,
                d.Value<int?>("severity") ?? 1))
            .ToList();

        OpenDocument? document;
        lock (_gate)
        {
            _documents.TryGetValue(uri, out document);
        }

        if (document is null)
        {
            return; // closed meanwhile
        }

        object? tag = null;
        if (version is { } v)
        {
            if (!document.TryComplete(v, out tag, out var roundTripMs))
            {
                return; // superseded by a newer version already published
            }

            lock (_gate)
            {
                _roundTripsMs.Add(roundTripMs);
                if (_roundTripsMs.Count > 2000)
                {
                    _roundTripsMs.RemoveRange(0, 1000);
                }
            }
        }

        DiagnosticsPublished?.Invoke(new PublishedDiagnostics(uri, version, tag, diagnostics));
    }

    private double Percentile(double p)
    {
        var sorted = _roundTripsMs.OrderBy(x => x).ToList();
        return sorted[(int)Math.Min(sorted.Count - 1, Math.Floor(p * sorted.Count))];
    }

    private static string SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (InvalidOperationException)
        {
            return "?";
        }
    }

    private sealed class OpenDocument
    {
        private readonly object _gate = new();
        private readonly Func<DocumentText> _currentText;
        private readonly Dictionary<int, (object? Tag, long SentTimestamp)> _pending = new();
        private int _version;
        private int _lastPublished;

        public OpenDocument(string uri, Func<DocumentText> currentText)
        {
            Uri = uri;
            _currentText = currentText;
        }

        public string Uri { get; }

        public Timer? Debounce { get; set; }

        private int _dirty;

        /// <summary>Edits not yet sent to the engine (flushed before a completion request).</summary>
        public bool Dirty
        {
            get => Volatile.Read(ref _dirty) != 0;
            set => Volatile.Write(ref _dirty, value ? 1 : 0);
        }

        public int OpenedInGeneration { get; set; }

        /// <summary>Last connection reported for the document (re-sent after a restart).</summary>
        public EngineQueryConnection? Connection { get; set; }

        public DocumentText Capture() => _currentText();

        public int Record(object? tag)
        {
            lock (_gate)
            {
                _version++;
                _pending[_version] = (tag, Stopwatch.GetTimestamp());
                return _version;
            }
        }

        /// <summary>Accepts results for <paramref name="version"/> unless a newer version was already published.</summary>
        public bool TryComplete(int version, out object? tag, out double roundTripMs)
        {
            lock (_gate)
            {
                tag = null;
                roundTripMs = 0;
                if (version <= _lastPublished || !_pending.TryGetValue(version, out var sent))
                {
                    return false;
                }

                _lastPublished = version;
                foreach (var stale in _pending.Keys.Where(k => k <= version).ToList())
                {
                    _pending.Remove(stale);
                }

                tag = sent.Tag;
                roundTripMs = (Stopwatch.GetTimestamp() - sent.SentTimestamp) * 1000.0 / Stopwatch.Frequency;
                return true;
            }
        }
    }

    /// <summary>Server → client notifications.</summary>
    private sealed class ClientTarget
    {
        private readonly EngineConnection _owner;

        public ClientTarget(EngineConnection owner) => _owner = owner;

        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public void PublishDiagnostics(JToken parameters) => _owner.OnPublishDiagnostics(parameters);
    }
}
