using System.Runtime.CompilerServices;
using System.Text;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Tests;

/// <summary>One syntax tree per document version: <see cref="SyntaxTree.ParseShared"/> memoises on the text's identity.</summary>
public sealed class SharedSyntaxTreeTests
{
    [Fact]
    public void SameString_SameTree_EqualButDistinctString_SeparateEquivalentTree()
    {
        var text = new string("SELECT a FROM t WHERE b = 1;".AsSpan());
        var copy = new string(text.AsSpan());

        var tree = SyntaxTree.ParseShared(text);

        Assert.Same(tree, SyntaxTree.ParseShared(text));
        Assert.NotSame(tree, SyntaxTree.ParseShared(copy)); // identity, not content: no hashing of large documents
        Assert.Equal(SyntaxTree.Parse(text).Root.ToFullString(), tree.Root.ToFullString());
        Assert.Same(text, tree.Lex.Text);
    }

    [Fact]
    public async Task ConcurrentFirstCallers_AllReceiveTheSameTree()
    {
        var text = Script(200);
        using var start = new Barrier(8);

        // Started together (materialised before awaiting), released together by the barrier.
        var callers = Enumerable.Range(0, 8)
            .Select(_ => Task.Factory.StartNew( // own threads: eight blocked pool threads would wait on thread injection
                () => { start.SignalAndWait(TestContext.Current.CancellationToken); return SyntaxTree.ParseShared(text); },
                TestContext.Current.CancellationToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
            .ToArray();
        var trees = await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.All(trees, t => Assert.Same(trees[0], t));
    }

    [Fact]
    public void TheTree_IsCollectedWithItsText()
    {
        var tree = ParseAndDropText();

        for (var i = 0; i < 3 && tree.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(tree.IsAlive, "a superseded document version must not keep its tree alive");
    }

    [Fact]
    public async Task RepeatedCompletion_OnOneDocumentVersion_DoesNotReparse()
    {
        // A request on a parsed version costs context resolution and binding only. A re-parse (as before the
        // shared tree) allocates at least the token array and the CST again: more than a whole parse of the text.
        var text = Script(2_000);
        var document = new DocumentSnapshot("file:///a.sql", 1, text);
        var service = new SchemaCompletionService(new NoCatalogue());
        var position = text.Length / 2;
        await service.GetCompletionsAsync(document, position, TestContext.Current.CancellationToken);

        var parse = Allocated(() => SyntaxTree.Parse(text));
        var request = Allocated(() => service.GetCompletionsAsync(document, position, TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult());

        Assert.True(request < parse / 2, $"completion allocated {request:N0} bytes; a parse allocates {parse:N0}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ParseAndDropText() => new(SyntaxTree.ParseShared(Script(50)));

    private static long Allocated(Action action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static string Script(int lines)
    {
        var unit = Corpus.Read("lexical/procedure.sql");
        var builder = new StringBuilder();
        for (var written = 0; written < lines; written += unit.Count(c => c == '\n'))
        {
            builder.Append(unit);
        }

        return builder.ToString();
    }

    private sealed class NoCatalogue : ICatalogueSource
    {
        public Metadata.CatalogueSnapshot? GetCatalogue(string documentUri) => null;
    }
}
