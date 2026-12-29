using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using SqlCompanion.Spikes.S1.Analysis;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>Squiggles for engine diagnostics in SSMS query windows (content type <c>SQL</c>, found in step 1).</summary>
[Export(typeof(ITaggerProvider))]
[ContentType("SQL")]
[TagType(typeof(IErrorTag))]
internal sealed class DiagnosticTaggerProvider : ITaggerProvider
{
    public ITagger<T>? CreateTagger<T>(ITextBuffer buffer)
        where T : ITag =>
        buffer.Properties.GetOrCreateSingletonProperty(() => new DiagnosticTagger(buffer)) as ITagger<T>;
}

/// <summary>Shows a query window's findings; their spans follow what the user has typed since (<see cref="QueryFindings"/>).</summary>
internal sealed class DiagnosticTagger : ITagger<IErrorTag>
{
    private readonly ITextBuffer _buffer;
    private readonly QueryFindings _findings;

    public DiagnosticTagger(ITextBuffer buffer)
    {
        _buffer = buffer;
        _findings = QueryFindings.Of(buffer);
        _findings.Changed += OnChanged;
    }

    public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

    public IEnumerable<ITagSpan<IErrorTag>> GetTags(NormalizedSnapshotSpanCollection spans)
    {
        if (spans.Count == 0 || _findings.Items is not { } items)
        {
            yield break;
        }

        var snapshot = spans[0].Snapshot;
        foreach (var finding in items)
        {
            SnapshotSpan span;
            try
            {
                span = finding.Span.GetSpan(snapshot);
            }
            catch (ArgumentException)
            {
                continue; // requested snapshot predates the diagnostics; a tagger that throws gets disabled by the editor
            }

            if (spans.IntersectsWith(new NormalizedSnapshotSpanCollection(span)))
            {
                yield return new TagSpan<IErrorTag>(span, Tag(finding.Diagnostic));
            }
        }
    }

    private static ErrorTag Tag(EngineDiagnostic diagnostic) => new(
        diagnostic.Severity switch
        {
            1 => PredefinedErrorTypeNames.SyntaxError,
            2 => PredefinedErrorTypeNames.Warning,
            3 => PredefinedErrorTypeNames.Suggestion,
            _ => PredefinedErrorTypeNames.HintedSuggestion,
        },
        $"{diagnostic.Code}: {diagnostic.Message} (SQL Companion)");

    private void OnChanged() => _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var current = _buffer.CurrentSnapshot;
        TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(current, 0, current.Length)));
    });
}
