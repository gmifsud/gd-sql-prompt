using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Core.Imaging;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// S1 step 3: contributes engine completion items to SSMS query windows through the modern async completion
/// API. Active only in <see cref="CompletionMode.Replace"/> (ADR-0006), where SSMS IntelliSense is switched off;
/// every first call is logged as evidence.
/// </summary>
[Export(typeof(IAsyncCompletionSourceProvider))]
[ContentType("SQL")]
[Name("SqlCompanion.S1.Completion")]
internal sealed class CompletionSourceProvider : IAsyncCompletionSourceProvider
{
    public IAsyncCompletionSource GetOrCreate(ITextView textView)
    {
        CompletionStats.Note("GetOrCreate (provider asked for a source)");
        return textView.Properties.GetOrCreateSingletonProperty(() => new CompletionSource());
    }
}

internal sealed class CompletionSource : IAsyncCompletionSource
{
    private const string Suffix = "SQL Companion";

    private static readonly ImageElement KeywordIcon = new(new ImageId(KnownMonikers.IntellisenseKeyword.Guid, KnownMonikers.IntellisenseKeyword.Id), "Keyword");
    private static readonly ImageElement VariableIcon = new(new ImageId(KnownMonikers.LocalVariable.Guid, KnownMonikers.LocalVariable.Id), "Variable");
    private static readonly ImageElement TableIcon = new(new ImageId(KnownMonikers.Table.Guid, KnownMonikers.Table.Id), "Table");
    private static readonly ImageElement ViewIcon = new(new ImageId(KnownMonikers.Class.Guid, KnownMonikers.Class.Id), "View");
    private static readonly ImageElement ColumnIcon = new(new ImageId(KnownMonikers.Field.Guid, KnownMonikers.Field.Id), "Column");
    private static readonly ImageElement RoutineIcon = new(new ImageId(KnownMonikers.Method.Guid, KnownMonikers.Method.Id), "Routine");
    private static readonly ImageElement SchemaIcon = new(new ImageId(KnownMonikers.Namespace.Guid, KnownMonikers.Namespace.Id), "Schema");
    private static readonly ImageElement SnippetIcon = new(new ImageId(KnownMonikers.Snippet.Guid, KnownMonikers.Snippet.Id), "Snippet");
    private static readonly ImageElement DatabaseIcon = new(new ImageId(KnownMonikers.Database.Guid, KnownMonikers.Database.Id), "Database");
    private static readonly ImageElement JoinIcon = new(new ImageId(KnownMonikers.Link.Guid, KnownMonikers.Link.Id), "Join");

    /// <summary>The engine's item, kept on the editor's item for commit (snippet template) and description.</summary>
    internal static readonly object EngineItemKey = typeof(EngineCompletionItem);

    public CompletionStartData InitializeCompletion(CompletionTrigger trigger, SnapshotPoint triggerLocation, CancellationToken token)
    {
        CompletionStats.Note($"InitializeCompletion (reason {trigger.Reason})");

        // ADR-0006: our list replaces SSMS IntelliSense; in other modes SSMS's completion is left alone.
        if (CompletionModeSettings.Mode != CompletionMode.Replace)
        {
            return CompletionStartData.DoesNotParticipateInCompletion;
        }

        var typed = trigger.Character;
        var participates = trigger.Reason switch
        {
            CompletionTriggerReason.Invoke or CompletionTriggerReason.InvokeAndCommitIfUnique => true,
            CompletionTriggerReason.Insertion => char.IsLetter(typed) || typed is '@' or '_' or '#' || typed == '.' && IsNameBeforeDot(triggerLocation),
            _ => false,
        };

        if (!participates)
        {
            return CompletionStartData.DoesNotParticipateInCompletion;
        }

        ConnectionTracker.Refresh(triggerLocation.Snapshot.TextBuffer); // catches a database switch before items are fetched
        return new CompletionStartData(CompletionParticipation.ProvidesItems, WordBefore(triggerLocation));
    }

    public async Task<CompletionContext> GetCompletionContextAsync(
        IAsyncCompletionSession session,
        CompletionTrigger trigger,
        SnapshotPoint triggerLocation,
        SnapshotSpan applicableToSpan,
        CancellationToken token)
    {
        var buffer = triggerLocation.Snapshot.TextBuffer;
        if (EngineHost.UriOf(buffer) is not { } uri)
        {
            CompletionStats.Note("GetCompletionContextAsync for an untracked buffer");
            return CompletionContext.Empty;
        }

        var line = triggerLocation.GetContainingLine();
        var stopwatch = Stopwatch.StartNew();
        var items = await EngineHost.Engine.CompleteAsync(uri, line.LineNumber, triggerLocation.Position - line.Start.Position, token)
            .ConfigureAwait(false);
        CompletionStats.Record(stopwatch.Elapsed.TotalMilliseconds, items.Count);

        var completionItems = items
            .Select(i =>
            {
                var item = new CompletionItem(
                    displayText: i.Label,
                    source: this,
                    icon: IconFor(i.Kind), // 15 is a snippet; a procedure with its template (CMP-006) keeps its own icon
                    filters: ImmutableArray<CompletionFilter>.Empty,
                    suffix: i.Detail ?? Suffix,
                    insertText: i.IsSnippet ? i.Label : i.InsertText ?? i.Label, // a snippet is expanded on commit, not inserted
                    sortText: i.SortText ?? RankOf(i.Kind) + i.Label, // CMP-011: the engine's ranking
                    filterText: i.Label,
                    attributeIcons: ImmutableArray<ImageElement>.Empty);
                item.Properties.AddProperty(EngineItemKey, i);
                return item;
            })
            .ToImmutableArray();

        return new CompletionContext(completionItems);
    }

    public Task<object> GetDescriptionAsync(IAsyncCompletionSession session, CompletionItem item, CancellationToken token) =>
        Task.FromResult<object>(
            item.Properties.TryGetProperty(EngineItemKey, out EngineCompletionItem engineItem) && engineItem.Documentation is { Length: > 0 } documentation
                ? $"{engineItem.Detail}\n\n{documentation}\n\nTab or Enter expands it."
                : $"{item.DisplayText} — from the SQL Companion engine");

    // LSP CompletionItemKind numbers from the engine (sqlwc-lsp LanguageServer.ToLspKind).
    private static ImageElement IconFor(int kind) => kind switch
    {
        5 => ColumnIcon,
        6 => VariableIcon,
        7 => ViewIcon,
        22 => TableIcon,
        2 or 3 => RoutineIcon,
        9 => SchemaIcon,
        15 => SnippetIcon,
        18 => JoinIcon,
        19 => DatabaseIcon,
        _ => KeywordIcon,
    };

    /// <summary>
    /// For an engine without ranking (no <c>sortText</c>): join suggestions (only where a join is being written) first,
    /// then columns, variables, objects, schemas, snippets, keywords.
    /// </summary>
    private static string RankOf(int kind) => kind switch
    {
        18 => "!",
        5 => "0",
        6 => "1",
        7 or 22 or 2 or 3 => "2",
        9 or 19 => "3",
        15 => "4",
        _ => "5",
    };

    /// <summary>A dot after a name (<c>c.</c>, <c>dbo.</c>, <c>[sales].</c>) opens the list; after a number (<c>1.</c>) it does not.</summary>
    private static bool IsNameBeforeDot(SnapshotPoint dot)
    {
        var position = dot.Position - 1; // the trigger location is after the typed character
        var line = dot.GetContainingLine();
        if (position <= line.Start.Position)
        {
            return false;
        }

        var previous = dot.Snapshot[position - 1];
        if (previous == ']' || previous == '"')
        {
            return true;
        }

        var start = position;
        while (start > line.Start.Position && (char.IsLetterOrDigit(dot.Snapshot[start - 1]) || dot.Snapshot[start - 1] is '_' or '@' or '#' or '$'))
        {
            start--;
        }

        return start < position && !char.IsDigit(dot.Snapshot[start]);
    }

    /// <summary>The identifier being typed, ending at the caret (the span the session filters and replaces).</summary>
    private static SnapshotSpan WordBefore(SnapshotPoint point)
    {
        var start = point.Position;
        var line = point.GetContainingLine();
        while (start > line.Start.Position)
        {
            var c = point.Snapshot[start - 1];
            if (!(char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$'))
            {
                break;
            }

            start--;
        }

        return new SnapshotSpan(point.Snapshot, Span.FromBounds(start, point.Position));
    }
}

/// <summary>Completion evidence: first occurrence of each call kind, plus keystroke-to-items latency.</summary>
internal static class CompletionStats
{
    private static readonly HashSet<string> Seen = new(StringComparer.Ordinal);
    private static readonly List<double> LatenciesMs = [];
    private static readonly object Gate = new();

    public static void Note(string what)
    {
        lock (Gate)
        {
            if (!Seen.Add(what))
            {
                return;
            }
        }

        SpikeLog.Info($"Completion: first {what}.");
    }

    public static void Record(double milliseconds, int itemCount)
    {
        int count;
        lock (Gate)
        {
            LatenciesMs.Add(milliseconds);
            count = LatenciesMs.Count;
        }

        if (count <= 3 || count % 25 == 0)
        {
            SpikeLog.Info($"Completion #{count}: {itemCount} item(s) in {milliseconds:0} ms. {Summary}");
        }
    }

    public static string Summary
    {
        get
        {
            lock (Gate)
            {
                if (LatenciesMs.Count == 0)
                {
                    return "no completion requests yet";
                }

                var sorted = LatenciesMs.OrderBy(x => x).ToList();
                double At(double p) => sorted[(int)Math.Min(sorted.Count - 1, Math.Floor(p * sorted.Count))];
                return $"completion requests n={sorted.Count} p50={At(0.5):0} ms p95={At(0.95):0} ms max={sorted[sorted.Count - 1]:0} ms";
            }
        }
    }
}
