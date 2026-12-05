using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// Format SQL (Ctrl+K, Ctrl+Y): the selection when there is one, otherwise the whole query window. The engine
/// formats the exact snapshot taken here (verify-or-refuse, ADR-0007); its edits are applied in one
/// <see cref="ITextEdit"/> — one undo step — and only if the buffer is still that snapshot, so typing during the
/// round trip can never be overwritten. Tab size and tabs-versus-spaces come from the editor's own settings.
/// </summary>
internal static class SqlFormatCommand
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<(bool Ok, string Message)> RunAsync(System.IServiceProvider services, JoinableTaskFactory joinableTaskFactory)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        var (view, problem) = ActiveSqlView(services);
        if (view is null)
        {
            return (false, "Format: " + problem);
        }

        var buffer = view.TextBuffer;
        if (EngineHost.UriOf(buffer) is not { } uri)
        {
            return (false, "Format: this query window is not tracked by the engine yet; type a character and try again.");
        }

        var snapshot = buffer.CurrentSnapshot;
        var selected = view.Selection.SelectedSpans
            .SelectMany(span => view.BufferGraph.MapDownToBuffer(span, SpanTrackingMode.EdgeExclusive, buffer))
            .Where(span => !span.IsEmpty)
            .ToList();
        int? rangeStart = selected.Count == 0 ? null : selected.Min(span => span.Start.Position);
        int? rangeEnd = selected.Count == 0 ? null : selected.Max(span => span.End.Position);
        var tabSize = view.Options.GetOptionValue(DefaultOptions.TabSizeOptionId);
        var insertSpaces = view.Options.GetOptionValue(DefaultOptions.ConvertTabsToSpacesOptionId);

        var stopwatch = Stopwatch.StartNew();
        EngineFormatResult result;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            result = await EngineHost.Engine.FormatAsync(
                uri, new DocumentText(snapshot.GetText(), snapshot), rangeStart, rangeEnd, tabSize, insertSpaces, timeout.Token);
        }

        await joinableTaskFactory.SwitchToMainThreadAsync();
        var scope = rangeStart is null ? "document" : "selection";
        if (result.Error is not null)
        {
            return (false, $"Format: {result.Error}; nothing changed.");
        }

        if (!ReferenceEquals(buffer.CurrentSnapshot, snapshot) || !ReferenceEquals(result.Tag, snapshot))
        {
            return (false, "Format: the query changed while it was being formatted; nothing was applied. Run Format again.");
        }

        if (result.Edits.Count == 0)
        {
            return (true, $"Format ({scope}): nothing to change ({stopwatch.ElapsedMilliseconds} ms).");
        }

        if (result.Edits.Any(e => buffer.IsReadOnly(new Span(e.Start, e.Length))))
        {
            return (false, "Format: the query window is read-only (is a query running?); nothing changed.");
        }

        var before = snapshot.Version.VersionNumber;
        using (var edit = buffer.CreateEdit())
        {
            foreach (var change in result.Edits)
            {
                edit.Replace(change.Start, change.Length, change.NewText);
            }

            edit.Apply();
        }

        return (true, $"Format OK ({scope}): {result.Edits.Count} edit(s) in one undo step, {stopwatch.ElapsedMilliseconds} ms (buffer v{before} → v{buffer.CurrentSnapshot.Version.VersionNumber}). Ctrl+Z undoes it.");
    }

    internal static (IWpfTextView? View, string Problem) ActiveSqlView(System.IServiceProvider services)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (services.GetService(typeof(SVsTextManager)) is not IVsTextManager textManager
            || textManager.GetActiveView(1, null, out var vsView) != VSConstants.S_OK
            || vsView is null)
        {
            return (null, "no active editor.");
        }

        if (services.GetService(typeof(SComponentModel)) is not IComponentModel componentModel)
        {
            return (null, "component model unavailable.");
        }

        var view = componentModel.GetService<IVsEditorAdaptersFactoryService>().GetWpfTextView(vsView);
        if (view is null)
        {
            return (null, "the active editor is not a WPF text view.");
        }

        return view.TextBuffer.ContentType.IsOfType("SQL")
            ? (view, string.Empty)
            : (null, $"the active editor is '{view.TextBuffer.ContentType.TypeName}', not a query window.");
    }
}

/// <summary>
/// S1 step 4: our commands' current key bindings (defaults from the .vsct, or the user's rebinding after
/// Tools → Options → Keyboard), and every other command bound to the same chord or to its first stroke alone —
/// a first-stroke binding would make our chord unreachable in that scope.
/// </summary>
internal static class KeyBindingReport
{
    public static string Describe(EnvDTE.DTE dte, Guid commandSet)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var ours = new List<(string Name, int Id, string[] Bindings)>();
        var others = new List<(string Name, string Binding)>();
        foreach (EnvDTE.Command command in dte.Commands)
        {
            string name;
            string[] bindings;
            bool isOurs;
            int id;
            try
            {
                name = command.Name;
                bindings = (command.Bindings as object[] ?? []).OfType<string>().ToArray();
                isOurs = Guid.TryParse(command.Guid, out var guid) && guid == commandSet;
                id = command.ID;
            }
            catch (Exception exception) when (exception is COMException or ArgumentException)
            {
                continue;
            }

            if (isOurs)
            {
                ours.Add((string.IsNullOrEmpty(name) ? "(unnamed)" : name, id, bindings));
            }
            else if (!string.IsNullOrEmpty(name))
            {
                others.AddRange(bindings.Select(binding => (name, binding)));
            }
        }

        if (ours.Count == 0)
        {
            return "  (no SQL Companion commands found in DTE.Commands)";
        }

        var lines = new List<string>();
        foreach (var (name, id, bindings) in ours.OrderBy(c => c.Id))
        {
            lines.Add($"  {name} (id 0x{id:X4}): {(bindings.Length == 0 ? "no key binding" : string.Join(" | ", bindings))}");
            foreach (var binding in bindings)
            {
                var chord = Chord(binding);
                var firstStroke = chord.Split(',')[0].Trim();
                var clashes = others
                    .Where(o => string.Equals(Chord(o.Binding), chord, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Chord(o.Binding), firstStroke, StringComparison.OrdinalIgnoreCase))
                    .Select(o => $"{o.Name} [{o.Binding}]")
                    .OrderBy(o => o, StringComparer.Ordinal)
                    .ToList();
                lines.Add($"    same chord or first stroke '{firstStroke}' alone: {(clashes.Count == 0 ? "none" : string.Join("; ", clashes))}");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>"Text Editor::Ctrl+K, Ctrl+Y" → "Ctrl+K, Ctrl+Y".</summary>
    private static string Chord(string binding)
    {
        var separator = binding.IndexOf("::", StringComparison.Ordinal);
        return (separator < 0 ? binding : binding.Substring(separator + 2)).Trim();
    }
}
