using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// CMP-010: <b>Tools → SQL Companion: Expand wildcards</b> expands every <c>*</c> and <c>alias.*</c> in the selection, or
/// in the whole window. The engine expands the exact snapshot taken here; the edits are applied in one undo step and
/// only if the buffer is still that snapshot (as Format). Messages carry counts and reasons, never object names.
/// </summary>
internal static class WildcardCommand
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<(bool Ok, string Message)> RunAsync(System.IServiceProvider services, JoinableTaskFactory joinableTaskFactory)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        var (view, problem) = SqlFormatCommand.ActiveSqlView(services);
        if (view is null)
        {
            return (false, "Expand wildcards: " + problem);
        }

        var buffer = view.TextBuffer;
        if (EngineHost.UriOf(buffer) is not { } uri)
        {
            return (false, "Expand wildcards: this query window is not tracked by the engine yet; type a character and try again.");
        }

        var snapshot = buffer.CurrentSnapshot;
        var (start, end, isSelection) = EngineEdits.Scope(view);
        ConnectionTracker.Refresh(buffer);

        EngineEditResult result;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            result = await EngineHost.Engine.ExpandWildcardsAsync(uri, new DocumentText(snapshot.GetText(), snapshot), start, end, timeout.Token);
        }

        await joinableTaskFactory.SwitchToMainThreadAsync();
        var scope = isSelection ? "selection" : "document";
        if (result.Error is not null)
        {
            return (false, $"Expand wildcards: {result.Error}; nothing changed.");
        }

        if (result.Summary is null)
        {
            return (true, $"Expand wildcards ({scope}): no SELECT * or alias.* found.");
        }

        if (!result.HasEdits)
        {
            return (false, $"Expand wildcards ({scope}): nothing expanded; {result.Summary}.");
        }

        return EngineEdits.TryApply(buffer, snapshot, result, out var failure)
            ? (true, $"{result.Summary} ({scope}), one undo step.")
            : (false, "Expand wildcards: " + failure);
    }
}

internal static class EngineEdits
{
    /// <summary>What a command acts on: the selection, or the whole window.</summary>
    public static (int Start, int End, bool IsSelection) Scope(ITextView view)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var selected = view.Selection.SelectedSpans
            .SelectMany(span => view.BufferGraph.MapDownToBuffer(span, SpanTrackingMode.EdgeExclusive, view.TextBuffer))
            .Where(span => !span.IsEmpty)
            .ToList();
        return selected.Count == 0
            ? (0, view.TextBuffer.CurrentSnapshot.Length, false)
            : (selected.Min(span => span.Start.Position), selected.Max(span => span.End.Position), true);
    }

    /// <summary>Applies the engine's edits in one undo step, only to the snapshot they were computed for.</summary>
    public static bool TryApply(ITextBuffer buffer, ITextSnapshot snapshot, EngineEditResult result, out string failure)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!ReferenceEquals(buffer.CurrentSnapshot, snapshot) || !ReferenceEquals(result.Tag, snapshot))
        {
            failure = "the query changed meanwhile; nothing was applied. Try again.";
            return false;
        }

        if (result.Edits.Any(e => buffer.IsReadOnly(new Span(e.Start, e.Length))))
        {
            failure = "the query window is read-only (is a query running?); nothing changed.";
            return false;
        }

        using (var edit = buffer.CreateEdit())
        {
            foreach (var change in result.Edits)
            {
                edit.Replace(change.Start, change.Length, change.NewText);
            }

            edit.Apply();
        }

        failure = string.Empty;
        return true;
    }
}

/// <summary>
/// Tab straight after <c>*</c> (SQL Prompt's gesture) expands that wildcard; anywhere else, or when it cannot be
/// expanded exactly, Tab is an ordinary Tab. Replace mode only, and never while a completion list is open (Tab commits
/// it). The engine is asked synchronously, for at most a second, so the keystroke keeps its order.
/// </summary>
[Export(typeof(ICommandHandler))]
[ContentType("SQL")]
[Name("SqlCompanion.S1.WildcardTab")]
internal sealed class WildcardTabCommandHandler : IChainedCommandHandler<TabKeyCommandArgs>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private readonly IAsyncCompletionBroker _completion;

    [ImportingConstructor]
    public WildcardTabCommandHandler(IAsyncCompletionBroker completion) => _completion = completion;

    public string DisplayName => "SQL Companion wildcard expansion";

    public CommandState GetCommandState(TabKeyCommandArgs args, Func<CommandState> nextCommandHandler) => nextCommandHandler();

    public void ExecuteCommand(TabKeyCommandArgs args, Action nextCommandHandler, CommandExecutionContext executionContext)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!TryExpand(args.TextView, args.SubjectBuffer))
        {
            nextCommandHandler();
        }
    }

    private bool TryExpand(ITextView view, ITextBuffer buffer)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (CompletionModeSettings.Mode != CompletionMode.Replace
            || !view.Selection.IsEmpty
            || _completion.IsCompletionActive(view)
            || EngineHost.UriOf(buffer) is not { } uri
            || view.Caret.Position.Point.GetPoint(buffer, PositionAffinity.Predecessor) is not { } caret
            || caret.Position == 0
            || caret.Snapshot[caret.Position - 1] != '*')
        {
            return false;
        }

        var snapshot = caret.Snapshot;
        var position = caret.Position;
        EngineEditResult result;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
#pragma warning disable VSTHRD102 // A key press must be handled in order: wait (at most a second) rather than return early.
            result = ThreadHelper.JoinableTaskFactory.Run(() =>
                EngineHost.Engine.ExpandWildcardsAsync(uri, new DocumentText(snapshot.GetText(), snapshot), position, position, timeout.Token));
#pragma warning restore VSTHRD102
        }

        if (!result.HasEdits)
        {
            if (result.Summary is not null && ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
            {
                dte.StatusBar.Text = "Wildcard not expanded: " + result.Summary;
            }

            return false;
        }

        if (!EngineEdits.TryApply(buffer, snapshot, result, out _))
        {
            return false;
        }

        // The caret goes to the end of the inserted columns.
        var edit = result.Edits[0];
        var end = new SnapshotPoint(buffer.CurrentSnapshot, edit.Start + edit.NewText.Length);
        if (view.BufferGraph.MapUpToBuffer(end, PointTrackingMode.Positive, PositionAffinity.Predecessor, view.TextBuffer) is { } mapped)
        {
            view.Caret.MoveTo(mapped);
        }

        return true;
    }
}
