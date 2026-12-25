using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Threading;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// HIS-004: <b>Tools → SQL Companion: Reopen closed window</b> brings back the last window closed with unsaved changes,
/// also one closed with SSMS itself; repeating it goes further back. Like the history window it opens without a
/// connection and runs nothing.
/// </summary>
internal static class ReopenCommand
{
    private const string Name = "Reopen closed window";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>One at a time: pressing the keys three times quickly reopens three windows, not one three times.</summary>
    private static readonly SemaphoreSlim Turn = new(1, 1);

    /// <summary>What this SSMS reopened already.</summary>
    private static readonly HashSet<long> Reopened = [];

    /// <returns>A message without names, and where the text came from, which must not be logged.</returns>
    public static async Task<(bool Ok, string Message, string Origin)> RunAsync(System.IServiceProvider services, JoinableTaskFactory joinableTaskFactory)
    {
        await Turn.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            var (entry, text, problem) = await EngineHost.Engine.GetLastClosedAsync(Reopened, timeout.Token);
            if (problem is not null)
            {
                return (false, $"{Name}: {problem}.", string.Empty);
            }

            if (entry is null || text is null)
            {
                var status = await EngineHost.Engine.GetHistoryStatusAsync(timeout.Token);
                return (true, $"{Name}: no {(Reopened.Count == 0 ? string.Empty : "more ")}windows closed without saving. Recording is {status}.", string.Empty);
            }

            var (ok, message) = await HistoryCommand.OpenDisconnectedAsync(services, joinableTaskFactory, text, Name);
            if (ok)
            {
                Reopened.Add(entry.Id);
            }

            return (ok, message + (entry.IsMasked ? " Passwords were replaced with '***'." : string.Empty), entry.Server is null ? string.Empty : $" Last used on {entry.Server} / {entry.Database}.");
        }
        finally
        {
            Turn.Release();
        }
    }
}
