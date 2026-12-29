using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// S1 step 1 (protocol step 2): records the content type of every document editor SSMS opens and confirms caret
/// and edit events arrive. Step 2: registers SQL query buffers with the out-of-process engine.
/// </summary>
[Export(typeof(IWpfTextViewCreationListener))]
[ContentType("any")]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class TextViewProbe : IWpfTextViewCreationListener
{
    /// <summary>A query window was saved under another name: old path, new path.</summary>
    public static event Action<string, string>? Renamed;

    [Import]
    internal ITextDocumentFactoryService DocumentFactory { get; set; } = null!;

    public void TextViewCreated(IWpfTextView textView)
    {
        try
        {
            var buffer = textView.TextBuffer;
            var contentType = buffer.ContentType;
            var chain = string.Join(" > ", BaseTypeChain(contentType));
            var path = DocumentFactory.TryGetTextDocument(buffer, out var document) ? document.FilePath : "(no document)";
            var key = $"{contentType.TypeName}  [{chain}]";
            SpikeLog.ContentTypes.AddOrUpdate(key, 1, (_, count) => count + 1);
            SpikeLog.Info($"View opened: contentType={contentType.TypeName} chain=[{chain}] roles=[{string.Join(",", textView.Roles)}] path={path} length={buffer.CurrentSnapshot.Length}");

            var caretSeen = false;
            var editSeen = false;

            void OnCaret(object sender, CaretPositionChangedEventArgs e)
            {
                if (!caretSeen)
                {
                    caretSeen = true;
                    SpikeLog.Info($"Caret events OK ({contentType.TypeName}): first move to offset {e.NewPosition.BufferPosition.Position}.");
                }
            }

            void OnChanged(object sender, TextContentChangedEventArgs e)
            {
                if (!editSeen)
                {
                    editSeen = true;
                    SpikeLog.Info($"Edit events OK ({contentType.TypeName}): {e.Changes.Count} change(s), new length {e.After.Length}.");
                }
            }

            textView.Caret.PositionChanged += OnCaret;
            buffer.Changed += OnChanged;
            var tracked = contentType.IsOfType("SQL") && TrackDocument(buffer, document);
            if (tracked)
            {
                Analysis.QueryFindings.Of(buffer).AddView(textView);
            }

            textView.Closed += (_, _) =>
            {
                textView.Caret.PositionChanged -= OnCaret;
                buffer.Changed -= OnChanged;
                if (tracked)
                {
                    Analysis.QueryFindings.Of(buffer).RemoveView(textView);
                    UntrackDocument(buffer);
                }

                SpikeLog.Info($"View closed: contentType={contentType.TypeName} path={path}");
            };
        }
        catch (Exception exception)
        {
            SpikeLog.Info($"Probe failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// S1 step 2: registers a query buffer with the out-of-process engine (once per buffer; split views share it).
    /// Edits are forwarded as debounced full-text updates; the snapshot travels as the tag so squiggles map back.
    /// </summary>
    private static bool TrackDocument(ITextBuffer buffer, ITextDocument? document)
    {
        var state = buffer.Properties.GetOrCreateSingletonProperty(() => new TrackedDocument());
        if (state.Views++ > 0)
        {
            return true;
        }

        var uri = document?.FilePath is { Length: > 0 } filePath ? new Uri(filePath).AbsoluteUri : $"ssms:buffer/{Guid.NewGuid():N}";
        buffer.Properties[EngineHost.DocumentUriKey] = uri;
        state.OnChanged = (_, _) =>
        {
            if (EngineHost.UriOf(buffer) is { } current)
            {
                EngineHost.Engine.Change(current);
            }
        };
        buffer.Changed += state.OnChanged;
        if (document is not null)
        {
            var path = document.FilePath;
            state.OnFileAction = (_, e) =>
            {
                if ((e.FileActionType & FileActionTypes.DocumentRenamed) != 0 && !string.Equals(e.FilePath, path, StringComparison.Ordinal))
                {
                    var before = path;
                    path = e.FilePath;
                    RenameDocument(buffer, before, path);
                }
            };
            state.Document = document;
            document.FileActionOccurred += state.OnFileAction;
        }

        Analysis.QueryFindings.Opened(uri, buffer);
        EngineHost.Engine.Open(uri, () =>
        {
            var snapshot = buffer.CurrentSnapshot;
            return new Engine.DocumentText(snapshot.GetText(), snapshot);
        });
        SpikeLog.Info($"Engine tracking {uri}.");
        return true;
    }

    /// <summary>
    /// Save As: SSMS reports the window under its new name from now on, connection included, so everything that knows the
    /// window by name must follow. The buffer has the new name before the engine does: its first results carry it.
    /// </summary>
    private static void RenameDocument(ITextBuffer buffer, string before, string after)
    {
        Renamed?.Invoke(before, after);
        if (EngineHost.UriOf(buffer) is not { } old || !Uri.TryCreate(after, UriKind.Absolute, out var path) || path.AbsoluteUri == old)
        {
            return;
        }

        buffer.Properties[EngineHost.DocumentUriKey] = path.AbsoluteUri;
        var isFree = Analysis.QueryFindings.Renamed(old, path.AbsoluteUri);
        if (!isFree || !EngineHost.Engine.Rename(old, path.AbsoluteUri))
        {
            buffer.Properties[EngineHost.DocumentUriKey] = old;
            if (isFree)
            {
                Analysis.QueryFindings.Renamed(path.AbsoluteUri, old);
            }

            SpikeLog.Info("Engine: a renamed window keeps its old name; the new one is already open.");
            return;
        }

        SpikeLog.Info($"Engine tracking {path.AbsoluteUri} (renamed).");
    }

    private static void UntrackDocument(ITextBuffer buffer)
    {
        if (!buffer.Properties.TryGetProperty(typeof(TrackedDocument), out TrackedDocument state) || --state.Views > 0)
        {
            return;
        }

        if (state.Document is not null)
        {
            state.Document.FileActionOccurred -= state.OnFileAction;
        }

        if (EngineHost.UriOf(buffer) is { } uri)
        {
            buffer.Changed -= state.OnChanged;
            EngineHost.Engine.Close(uri);
            Analysis.QueryFindings.Closed(uri);
            buffer.Properties.RemoveProperty(EngineHost.DocumentUriKey);
            SpikeLog.Info($"Engine closed {uri}.");
        }

        buffer.Properties.RemoveProperty(typeof(TrackedDocument));
    }

    private sealed class TrackedDocument
    {
        public int Views { get; set; }

        public EventHandler<TextContentChangedEventArgs>? OnChanged { get; set; }

        public ITextDocument? Document { get; set; }

        public EventHandler<TextDocumentFileActionEventArgs>? OnFileAction { get; set; }
    }

    private static IEnumerable<string> BaseTypeChain(IContentType contentType)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<IContentType>(contentType.BaseTypes);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current.TypeName))
            {
                continue;
            }

            yield return current.TypeName;
            foreach (var parent in current.BaseTypes)
            {
                queue.Enqueue(parent);
            }
        }
    }
}
