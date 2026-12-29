using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1.Analysis;

/// <summary>An engine diagnostic and where it is now: the span follows edits until the engine has caught up.</summary>
internal sealed class Finding(EngineDiagnostic diagnostic, ITrackingSpan span)
{
    public EngineDiagnostic Diagnostic { get; } = diagnostic;

    public ITrackingSpan Span { get; } = span;
}

/// <summary>
/// A query window's findings, for its squiggles and for the analysis panel. They belong to the buffer, and only open windows
/// are listed here, so a closed window's text can be freed.
/// </summary>
internal sealed class QueryFindings
{
    private static readonly ConcurrentDictionary<string, QueryFindings> Open = new(StringComparer.Ordinal);

    private readonly List<IWpfTextView> _views = []; // UI thread only
    private volatile IReadOnlyList<Finding>? _items;

    private QueryFindings(ITextBuffer buffer) => Buffer = buffer;

    /// <summary>The window with this URI has new findings, or was opened, renamed or closed. Any thread.</summary>
    public static event Action<string>? AnyChanged;

    /// <summary>These findings changed. Any thread.</summary>
    public event Action? Changed;

    public ITextBuffer Buffer { get; }

    /// <summary>Null until the engine's first answer.</summary>
    public IReadOnlyList<Finding>? Items => _items;

    /// <summary>A view to show a finding in; null when all are closed.</summary>
    public IWpfTextView? View => _views.FirstOrDefault(v => v.HasAggregateFocus) ?? _views.LastOrDefault();

    public static QueryFindings Of(ITextBuffer buffer) => buffer.Properties.GetOrCreateSingletonProperty(() => new QueryFindings(buffer));

    public static QueryFindings? At(string? uri) => uri is not null && Open.TryGetValue(uri, out var findings) ? findings : null;

    public static void Opened(string uri, ITextBuffer buffer)
    {
        Open[uri] = Of(buffer);
        AnyChanged?.Invoke(uri);
    }

    /// <returns>False, with nothing changed, if another window has the new name.</returns>
    public static bool Renamed(string before, string after)
    {
        if (!Open.TryGetValue(before, out var findings) || !Open.TryAdd(after, findings))
        {
            return false;
        }

        Open.TryRemove(before, out _);
        AnyChanged?.Invoke(after);
        return true;
    }

    public static void Closed(string uri)
    {
        if (Open.TryRemove(uri, out _))
        {
            AnyChanged?.Invoke(uri);
        }
    }

    public void AddView(IWpfTextView view) => _views.Add(view);

    public void RemoveView(IWpfTextView view) => _views.Remove(view);

    /// <summary>The engine's answer, mapped to the snapshot it was computed for.</summary>
    public static void Publish(PublishedDiagnostics published)
    {
        if (At(published.Uri) is not { } findings)
        {
            return; // closed meanwhile
        }

        var buffer = findings.Buffer;
        var snapshot = published.Tag as ITextSnapshot;
        if (snapshot is null || snapshot.TextBuffer != buffer)
        {
            snapshot = buffer.CurrentSnapshot;
        }

        var items = new List<Finding>(published.Diagnostics.Count);
        foreach (var diagnostic in published.Diagnostics)
        {
            var start = ToPosition(snapshot, diagnostic.StartLine, diagnostic.StartCharacter);
            var end = Math.Max(start, ToPosition(snapshot, diagnostic.EndLine, diagnostic.EndCharacter));
            if (end == start && end < snapshot.Length)
            {
                end++; // zero-width findings still need a visible squiggle
            }

            items.Add(new Finding(diagnostic, snapshot.CreateTrackingSpan(Span.FromBounds(start, end), SpanTrackingMode.EdgeExclusive)));
        }

        findings._items = items;
        findings.Changed?.Invoke();
        AnyChanged?.Invoke(published.Uri);
    }

    private static int ToPosition(ITextSnapshot snapshot, int line, int character)
    {
        if (line >= snapshot.LineCount)
        {
            return snapshot.Length;
        }

        var snapshotLine = snapshot.GetLineFromLineNumber(Math.Max(0, line));
        return snapshotLine.Start.Position + Math.Min(Math.Max(0, character), snapshotLine.Length);
    }
}
