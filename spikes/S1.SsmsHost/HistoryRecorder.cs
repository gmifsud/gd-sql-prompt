using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// HIS-001: notices when a query window's text is worth keeping (it is run, closed, or typing pauses) and hands it to
/// the engine, which decides, masks and stores (docs/history.md). Running a query is never delayed or changed: the
/// command is passed on at once and only an immutable snapshot is kept. All of this runs on the UI thread.
/// </summary>
internal sealed class HistoryRecorder : IOleCommandTarget
{
    private const int NotHandled = (int)Microsoft.VisualStudio.OLE.Interop.Constants.OLECMDERR_E_NOTSUPPORTED;
    private const string ExecuteCommandName = "Query.Execute";

    /// <summary>Typing has paused; during longer typing, the text is kept this often anyway.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestTyping = TimeSpan.FromMinutes(5);

    private static readonly Dictionary<string, QueryWindow> Windows = new(StringComparer.Ordinal);

    private readonly Guid _executeGroup;
    private readonly uint _executeId;

    private HistoryRecorder(Guid executeGroup, uint executeId)
    {
        _executeGroup = executeGroup;
        _executeId = executeId;
    }

    /// <summary>Starts noticing runs. Closing and typing are noticed from the moment a window opens.</summary>
    public static void Register(IVsRegisterPriorityCommandTarget registry, EnvDTE.DTE dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var execute = dte.Commands.Item(ExecuteCommandName);
            ErrorHandler.ThrowOnFailure(registry.RegisterPriorityCommandTarget(0, new HistoryRecorder(new Guid(execute.Guid), (uint)execute.ID), out _));
            SpikeLog.Info($"History: watching {ExecuteCommandName} ({execute.Guid} {execute.ID}).");
        }
        catch (Exception exception) when (exception is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            SpikeLog.Info($"FAILED: {ExecuteCommandName} not found ({exception.GetType().Name}); runs are not recorded.");
        }
    }

    public static void Opened(string uri, ITextView view, ITextDocument? document)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var window = new QueryWindow(view, document);
        Windows[uri] = window;
        LastOpened = view;
        view.TextBuffer.Changed += window.OnChanged;
    }

    /// <summary>The query window opened last: how a command recognises the one it asked SSMS for.</summary>
    public static ITextView? LastOpened { get; private set; }

    /// <summary>Another view of a buffer that is open already.</summary>
    public static void ViewOpened(ITextBuffer buffer, ITextView view)
    {
        if (EngineHost.UriOf(buffer) is { } uri && Windows.TryGetValue(uri, out var window))
        {
            window.Add(view);
        }
    }

    public static bool IsTracked(string uri) => Windows.ContainsKey(uri);

    /// <summary>The URI under which the document now at this path was opened; null when it is not a tracked one.</summary>
    public static string? UriOfPath(string path) =>
        Windows.FirstOrDefault(w => string.Equals(w.Value.Path, path, StringComparison.OrdinalIgnoreCase)).Key;

    /// <summary>The last view of the document closed.</summary>
    public static void Closed(string uri)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!Windows.TryGetValue(uri, out var window))
        {
            return;
        }

        Windows.Remove(uri);
        window.Stop();
        window.Capture(EngineHistoryEvent.Closed, ConnectionTracker.ReadConnection(window.Editor));
    }

    /// <summary>
    /// Remembers SSMS's control for the window, which is asked for the connection each time. A remembered connection could
    /// be an old one, and hide that the window has since moved to an excluded server.
    /// </summary>
    public static void Attach(string uri, object editor)
    {
        if (Windows.TryGetValue(uri, out var window))
        {
            window.Editor = editor;
        }
    }

    public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText) => NotHandled;

    public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (nCmdID == _executeId && pguidCmdGroup == _executeGroup)
        {
            try
            {
                OnExecute();
            }
#pragma warning disable CA1031 // Whatever goes wrong here, the user's query must run.
            catch (Exception exception)
            {
                SpikeLog.Info($"History: a run could not be captured ({exception.GetType().Name}).");
            }
#pragma warning restore CA1031
        }

        return NotHandled; // always SSMS's
    }

    private static void OnExecute()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        // By active document, not focus: F5 also runs the query from its results grid.
        if (ConnectionTracker.ActiveDocumentUri() is not { } uri || !Windows.TryGetValue(uri, out var window))
        {
            return;
        }

        window.Editor = ConnectionTracker.ActiveQueryEditor() ?? window.Editor;
        window.Capture(EngineHistoryEvent.Executed, ConnectionTracker.ReadConnection(window.Editor)); // without one SSMS asks for a server next
    }

    /// <summary>One query window, from opening to closing. Its text is never logged.</summary>
    private sealed class QueryWindow
    {
        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly ITextBuffer _buffer;
        private readonly List<ITextView> _views = [];
        private readonly ITextDocument? _document;
        private readonly DispatcherTimer _pause;
        private ITextSnapshot? _captured;
        private DateTime? _typingSince;

        public QueryWindow(ITextView view, ITextDocument? document)
        {
            _buffer = view.TextBuffer;
            Add(view);
            _document = document;
            _pause = new DispatcherTimer(DispatcherPriority.Background) { Interval = Pause };
            _pause.Tick += (_, _) => OnPause();
        }

        /// <summary>SSMS's control for this window; null until it has been active.</summary>
        public object? Editor { get; set; }

        public string? Path => _document?.FilePath;

        /// <summary>The one used last is at the end: in a split window, that is where the selection SSMS runs is.</summary>
        public void Add(ITextView view)
        {
            _views.Add(view);
            view.GotAggregateFocus += (_, _) =>
            {
                _views.Remove(view);
                _views.Add(view);
            };
            view.Closed += (_, _) =>
            {
                if (_views.Count > 1) // the last one is still needed to record the closing
                {
                    _views.Remove(view);
                }
            };
        }

        public void OnChanged(object sender, TextContentChangedEventArgs e)
        {
            _typingSince ??= DateTime.UtcNow;
            _pause.Stop();
            if (DateTime.UtcNow - _typingSince >= LongestTyping)
            {
                OnPause();
            }
            else
            {
                _pause.Start();
            }
        }

        public void Stop()
        {
            _pause.Stop();
            _buffer.Changed -= OnChanged;
        }

        private void OnPause()
        {
            _pause.Stop();
            if (!ReferenceEquals(_buffer.CurrentSnapshot, _captured)) // else it was run since
            {
                Capture(EngineHistoryEvent.Edited, ConnectionTracker.ReadConnection(Editor));
            }
        }

        public void Capture(string kind, EngineQueryConnection? connection)
        {
            _pause.Stop();
            _typingSince = null;
            var snapshot = _buffer.CurrentSnapshot;
            _captured = snapshot;

            // SSMS runs the selection when there is one, and the whole text otherwise.
            Span? selection = null;
            var view = _views[_views.Count - 1];
            if (kind == EngineHistoryEvent.Executed && !view.Selection.IsEmpty)
            {
                var spans = view.Selection.SelectedSpans.Where(s => !s.IsEmpty).ToList();
                if (spans.Count > 0)
                {
                    selection = Span.FromBounds(spans[0].Start.Position, spans[spans.Count - 1].End.Position);
                }
            }

            // A window's log line says what happened, never what is in it.
            // Not on this thread: the query is waiting, and a disk can be slow.
            var line = $"History: {kind}{(selection is null ? string.Empty : ", selection")}, {(connection is null ? "connection unknown" : "connected")}.";
            _ = System.Threading.Tasks.Task.Run(() => SpikeLog.Info(line));
            var name = _document?.FilePath is { Length: > 0 } path ? System.IO.Path.GetFileName(path) : "query";
            var isUnsaved = _document?.IsDirty ?? true;
            EngineHost.Engine.RecordHistory(new EngineHistoryEvent(kind, _id, name, snapshot.GetText, connection, selection?.Start, selection?.Length, isUnsaved));
        }
    }
}
