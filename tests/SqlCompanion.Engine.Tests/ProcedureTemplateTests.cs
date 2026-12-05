using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Snippets;

namespace SqlCompanion.Engine.Tests;

/// <summary>CMP-006: procedure execution templates ('|' marks the caret).</summary>
public sealed class ProcedureTemplateTests
{
    private static readonly DbObject GetOrders = new(1, "dbo", "GetOrders", DbObjectKind.Procedure)
    {
        Parameters =
        [
            new DbParameter("@Total", "money", 2, IsOutput: true, HasDefault: false),
            new DbParameter("@CustomerId", "int", 1, IsOutput: false, HasDefault: false),
        ],
    };

    private static readonly CatalogueSnapshot Catalogue = Snapshot(CatalogueCompleteness.Complete,
        GetOrders,
        new DbObject(2, "dbo", "Ping", DbObjectKind.Procedure),
        new DbObject(3, "sales", "Close Day", DbObjectKind.Procedure) { Parameters = [new DbParameter("@Day", "date", 1, false, false)] },
        new DbObject(4, "dbo", "Orders", DbObjectKind.Table));

    [Fact]
    public async Task AfterExec_AProcedureExpandsToNamedArguments_InDeclarationOrder()
    {
        var item = Single(await CompleteAsync("EXEC Get|"), "GetOrders");

        Assert.True(item.InsertTextIsSnippet);
        Assert.Equal("GetOrders\n    @CustomerId = ${1:NULL}, -- int\n    @Total = ${2:@Total} OUTPUT$0 -- money", item.InsertText);
        Assert.Equal("GetOrders\n    @CustomerId = NULL, -- int\n    @Total = @Total OUTPUT -- money", item.Documentation);
    }

    [Fact]
    public async Task ThePreview_IsTheTemplateWithItsDefaults()
    {
        foreach (var item in (await CompleteAsync("EXEC |")).Where(i => i.InsertTextIsSnippet))
        {
            Assert.Equal(item.Documentation, SnippetSyntax.ExpandPlain(SnippetSyntax.Parse(item.InsertText!), out _));
        }
    }

    [Fact]
    public async Task AProcedureWithoutParameters_IsJustItsName()
    {
        var item = Single(await CompleteAsync("EXEC |"), "Ping");

        Assert.Null(item.InsertText);
        Assert.False(item.InsertTextIsSnippet);
    }

    [Theory]
    [InlineData("EXEC sales.|")]
    [InlineData("EXECUTE |")]
    public async Task QualifiedOrNot_TheTemplateStartsWithTheLabel(string marked)
    {
        var item = (await CompleteAsync(marked)).Single(i => i.Label.EndsWith("[Close Day]", StringComparison.Ordinal));

        Assert.StartsWith(item.Label + "\n    @Day = ${1:NULL}$0 -- date", item.InsertText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("EXEC Get| @CustomerId = 1")] // the call already has arguments
    [InlineData("EXEC Get|Orders")] // a name being corrected
    public async Task WithTextAfterTheName_OnlyTheNameIsInserted(string marked) =>
        Assert.Null(Single(await CompleteAsync(marked), "GetOrders").InsertText);

    [Fact]
    public async Task AnObjectsOnlyCatalogue_HasNoTemplates_ItsParametersAreNotLoadedYet()
    {
        var partial = Snapshot(CatalogueCompleteness.ObjectsOnly, new DbObject(1, "dbo", "GetOrders", DbObjectKind.Procedure));

        Assert.Null(Single(await CompleteAsync("EXEC |", partial), "GetOrders").InsertText);
    }

    [Fact]
    public async Task OutsideExec_ProceduresGetNoTemplate() =>
        Assert.DoesNotContain(await CompleteAsync("SELECT * FROM |"), i => i.InsertTextIsSnippet);

    [Fact]
    public void SnippetSyntaxCharacters_InNamesAreEscaped()
    {
        var odd = new DbObject(9, "dbo", "p$}", DbObjectKind.Procedure) { Parameters = [new DbParameter("@a$", "int", 1, false, false)] };
        var item = ProcedureTemplate.Apply(new CompletionItem("[p$}]", CompletionItemKind.Procedure), odd);

        Assert.Equal("[p$}]\n    @a$ = NULL -- int", SnippetSyntax.ExpandPlain(SnippetSyntax.Parse(item.InsertText!), out _));
    }

    private static CompletionItem Single(IReadOnlyList<CompletionItem> items, string label) => items.Single(i => i.Label == label);

    private static async Task<IReadOnlyList<CompletionItem>> CompleteAsync(string marked, CatalogueSnapshot? catalogue = null)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        var result = await new SchemaCompletionService(new Source(catalogue ?? Catalogue))
            .GetCompletionsAsync(new DocumentSnapshot("file:///p.sql", 1, marked.Remove(position, 1)), position, TestContext.Current.CancellationToken);
        return [.. result.Items.Where(i => i.Kind != CompletionItemKind.Keyword)];
    }

    private static CatalogueSnapshot Snapshot(CatalogueCompleteness completeness, params DbObject[] objects) =>
        new(new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, completeness, false, "dbo", ["dbo", "sales"], [.. objects], [], []);

    private sealed class Source(CatalogueSnapshot catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
