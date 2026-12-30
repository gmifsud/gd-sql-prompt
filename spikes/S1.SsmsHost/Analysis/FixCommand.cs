using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1.Analysis;

/// <summary>
/// ANA-009: applies the engine's fixes to a query window, in one undo step and only to the text they were made for.
/// <b>Tools → SQL Companion: Fix findings</b> fixes the selection, or the whole window; the analysis panel fixes one finding
/// or all. Results name rules and counts, never what was in the query.
/// </summary>
internal static class FixCommand
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<(bool Ok, string Message)> RunAsync(IServiceProvider services, JoinableTaskFactory joinableTaskFactory)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        var (view, problem) = SqlFormatCommand.ActiveSqlView(services);
        if (view is null)
        {
            return (false, "Fix findings: " + problem);
        }

        if (EngineHost.UriOf(view.TextBuffer) is not { } uri)
        {
            return (false, "Fix findings: this query window is not tracked by the engine yet; type a character and try again.");
        }

        var (start, end, isSelection) = EngineEdits.Scope(view);
        var (ok, message) = await AllAsync(uri, view.TextBuffer, start, end, joinableTaskFactory);
        return (ok, $"Fix findings ({(isSelection ? "selection" : "document")}): {message}");
    }

    /// <summary>Every certain fix between two positions of the current text.</summary>
    public static async Task<(bool Ok, string Message)> AllAsync(string uri, ITextBuffer buffer, int start, int end, JoinableTaskFactory joinableTaskFactory)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        var snapshot = buffer.CurrentSnapshot;
        EngineEditResult result;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            result = await EngineHost.Engine.FixAllAsync(uri, new DocumentText(snapshot.GetText(), snapshot), start, end, timeout.Token);
        }

        await joinableTaskFactory.SwitchToMainThreadAsync();
        if (result.Error is not null)
        {
            return (false, result.Error + "; nothing changed.");
        }

        if (!result.HasEdits)
        {
            return (true, "nothing to fix without a second look.");
        }

        return EngineEdits.TryApply(buffer, snapshot, result, out var failure) ? (true, $"{result.Edits.Count} fixed, one undo step.") : (false, failure);
    }

    /// <summary>The fix of one finding, wherever editing has moved it.</summary>
    public static async Task<(bool Ok, string Message)> OneAsync(string uri, ITextBuffer buffer, Finding finding, JoinableTaskFactory joinableTaskFactory)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        var snapshot = buffer.CurrentSnapshot;
        var span = finding.Span.GetSpan(snapshot);
        var rule = finding.Diagnostic.Code;
        EngineEditResult result;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            result = await EngineHost.Engine.FixAsync(uri, new DocumentText(snapshot.GetText(), snapshot), span.Start, span.End, rule, timeout.Token);
        }

        await joinableTaskFactory.SwitchToMainThreadAsync();
        if (!result.HasEdits)
        {
            return (false, $"{rule} not fixed: {result.Error ?? "the finding has changed; try again"}.");
        }

        return EngineEdits.TryApply(buffer, snapshot, result, out var failure) ? (true, $"{rule} fixed, one undo step.") : (false, $"{rule} not fixed: {failure}");
    }
}
