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
        view.TextBuffer.Changed += window.OnChanged;
    }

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
        window.Capture(EngineHistoryEvent.Closed, window.Connection);
    }

    /// <summary>Remembers the window's connection: it can only be read while the window is active (S1 finding F4).</summary>
    public static void Connected(string uri, EngineQueryConnection connection)
    {
        if (Windows.TryGetValue(uri, out var window))
        {
            window.Connection = connection;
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

        // Only the connection as it is now counts. Without one SSMS asks for a server next, and the remembered one
        // could hide that it is an excluded server.
        var connection = ConnectionTracker.ReadActiveQueryConnection();
        if (connection is not null)
        {
            window.Connection = connection;
        }

        window.Capture(EngineHistoryEvent.Executed, connection);
    }

    /// <summary>One query window, from opening to closing. Its text is never logged.</summary>
    private sealed class QueryWindow
    {
        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly ITextView _view;
        private readonly ITextDocument? _document;
        private readonly DispatcherTimer _pause;
        private ITextSnapshot? _captured;
        private DateTime? _typingSince;

        public QueryWindow(ITextView view, ITextDocument? document)
        {
            _view = view;
            _document = document;
            _pause = new DispatcherTimer(DispatcherPriority.Background) { Interval = Pause };
            _pause.Tick += (_, _) => OnPause();
        }

        public EngineQueryConnection? Connection { get; set; }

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
            _view.TextBuffer.Changed -= OnChanged;
        }

        private void OnPause()
        {
            _pause.Stop();
            if (!ReferenceEquals(_view.TextBuffer.CurrentSnapshot, _captured)) // else it was run since
            {
                Capture(EngineHistoryEvent.Edited, Connection);
            }
        }

        public void Capture(string kind, EngineQueryConnection? connection)
        {
            _pause.Stop();
            _typingSince = null;
            var snapshot = _view.TextBuffer.CurrentSnapshot;
            _captured = snapshot;

            // SSMS runs the selection when there is one, and the whole text otherwise.
            Span? selection = null;
            if (kind == EngineHistoryEvent.Executed && !_view.Selection.IsEmpty)
            {
                var spans = _view.Selection.SelectedSpans.Where(s => !s.IsEmpty).ToList();
                if (spans.Count > 0)
                {
                    selection = Span.FromBounds(spans[0].Start.Position, spans[spans.Count - 1].End.Position);
                }
            }

            // A window's log line says what happened, never what is in it.
            SpikeLog.Info($"History: {kind}{(selection is null ? string.Empty : ", selection")}, {(connection is null ? "connection unknown" : "connected")}.");
            var name = _document?.FilePath is { Length: > 0 } path ? Path.GetFileName(path) : "query";
            var isUnsaved = _document?.IsDirty ?? true;
            EngineHost.Engine.RecordHistory(new EngineHistoryEvent(kind, _id, name, snapshot.GetText, connection, selection?.Start, selection?.Length, isUnsaved));
        }
    }
}
