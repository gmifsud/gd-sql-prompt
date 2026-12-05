using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using SqlCompanion.Engine.Snippets;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// SNP-003/004: replaces a typed shortcut with its snippet. First through SSMS's own snippet engine
/// (<c>IVsExpansion.InsertNamedExpansion</c> with a generated <c>.snippet</c> file): editable fields, linked fields and
/// Tab navigation as SSMS's own snippets have them. If SSMS refuses, the snippet is inserted with its defaults and the
/// cursor at <c>$0</c>. The outcome is kept for the diagnostics dialog; snippet text is never logged.
/// </summary>
internal static class SnippetExpander
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlCompanion", "S1", "snippets");

    /// <summary>"native", or "fallback (reason)", for the last expansion; null before the first.</summary>
    public static string? LastOutcome { get; private set; }

    public static void Expand(ITextView view, IVsEditorAdaptersFactoryService adapters, SnapshotSpan typed, string shortcut, string title, string template)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var parts = SnippetSyntax.Parse(template);
        var buffer = view.TextBuffer;
        var start = typed.Start.Position;
        buffer.Replace(typed.TranslateTo(buffer.CurrentSnapshot, SpanTrackingMode.EdgeInclusive), string.Empty);

        var refused = TryNative(view, adapters, start, shortcut, title, parts);
        if (refused is null)
        {
            Record("native");
            return;
        }

        var newline = NewlineOf(buffer.CurrentSnapshot);
        var text = SnippetSyntax.ExpandPlain(parts, out var cursor);
        var before = text.Substring(0, cursor).Replace("\n", newline);
        var inserted = before + text.Substring(cursor).Replace("\n", newline);
        buffer.Insert(start, inserted);
        view.Caret.MoveTo(new SnapshotPoint(buffer.CurrentSnapshot, start + before.Length));
        Record($"fallback ({refused})");
    }

    /// <summary>Null when SSMS's snippet engine took it; otherwise why not.</summary>
    private static string? TryNative(ITextView view, IVsEditorAdaptersFactoryService adapters, int position, string shortcut, string title, System.Collections.Generic.IReadOnlyList<SnippetPart> parts)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (adapters.GetBufferAdapter(view.TextBuffer) is not IVsTextLines lines)
            {
                return "no text buffer adapter";
            }

            if (lines is not IVsExpansion expansion)
            {
                return "the buffer has no snippet support";
            }

            ErrorHandler.ThrowOnFailure(lines.GetLanguageServiceID(out var language));
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, SafeFileName(shortcut) + ".snippet");
            var xml = SnippetSyntax.ToVsSnippetXml(shortcut, title, string.Empty, parts).Replace("\n", "\r\n");
            File.WriteAllText(path, xml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var line = view.TextBuffer.CurrentSnapshot.GetLineFromPosition(position);
            var column = position - line.Start.Position;
            var span = new TextSpan { iStartLine = line.LineNumber, iStartIndex = column, iEndLine = line.LineNumber, iEndIndex = column };
            var hr = expansion.InsertNamedExpansion(title, path, span, null, language, 0, out _);
            return ErrorHandler.Succeeded(hr) ? null : $"InsertNamedExpansion 0x{hr:X8}";
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return exception.GetType().Name;
        }
    }

    private static void Record(string outcome)
    {
        LastOutcome = outcome;
        SpikeLog.Info($"Snippet expanded: {outcome}."); // never the snippet's text
    }

    private static string NewlineOf(ITextSnapshot snapshot) =>
        snapshot.LineCount > 1 ? snapshot.GetLineFromLineNumber(0).GetLineBreakText() is { Length: > 0 } text ? text : "\r\n" : "\r\n";

    private static string SafeFileName(string shortcut)
    {
        var builder = new StringBuilder();
        foreach (var character in shortcut)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '_' or '-' ? character : '_');
        }

        return builder.Length == 0 ? "snippet" : builder.ToString();
    }
}
