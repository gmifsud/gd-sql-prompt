using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>CMP-005 function assistance ('|' marks the caret).</summary>
public sealed class SignatureHelpTests
{
    private static readonly CatalogueSnapshot Catalogue = new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, isCaseSensitive: false, "dbo",
        ["dbo", "sales"],
        [
            new DbObject(1, "dbo", "Orders", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1)] },
            new DbObject(2, "dbo", "Twice", DbObjectKind.ScalarFunction)
            {
                Parameters = [new DbParameter("@x", "int", 1, false, false)],
                ReturnType = "bigint",
            },
            new DbObject(3, "sales", "OrdersSince", DbObjectKind.TableValuedFunction)
            {
                Parameters = [new DbParameter("@from", "date", 1, false, false), new DbParameter("@region", "nvarchar(20)", 2, false, true)],
            },
            new DbObject(4, "dbo", "GetCustomer", DbObjectKind.Procedure)
            {
                Parameters = [new DbParameter("@Id", "int", 1, false, false), new DbParameter("@Name", "nvarchar(100)", 2, true, false), new DbParameter("@Flag", "bit", 3, false, true)],
            },
        ],
        [],
        []);

    [Theory]
    [InlineData("SELECT LEFT(|", "LEFT(string, length) → varchar or nvarchar", "string")]
    [InlineData("SELECT LEFT(Name, |", "LEFT(string, length) → varchar or nvarchar", "length")]
    [InlineData("SELECT DATEADD(day, 1, |) FROM t", "DATEADD(datepart, number, date) → type of date", "date")]
    [InlineData("SELECT dateadd(day, |", "DATEADD(datepart, number, date) → type of date", "number")]
    [InlineData("SELECT CAST(x AS |", "CAST(expression AS data_type) → data_type", "data_type")]
    [InlineData("SELECT CAST(x AS decimal(10, |", "CAST(expression AS data_type) → data_type", "data_type")] // inside the type's own parentheses
    [InlineData("SELECT LEFT(UPPER(Name), |", "LEFT(string, length) → varchar or nvarchar", "length")] // a nested call is closed
    [InlineData("SELECT LEFT(UPPER(|", "UPPER(string) → varchar or nvarchar", "string")] // the innermost call wins
    [InlineData("SELECT LEFT(a + (b * c), |", "LEFT(string, length) → varchar or nvarchar", "length")] // grouping parentheses
    [InlineData("SELECT IIF(CASE WHEN a = 1 THEN 1 END = 1, |", "IIF(condition, true_value, false_value) → the higher-precedence type of the two values", "true_value")]
    [InlineData("SELECT CONCAT(a, b, c, d, |", "CONCAT(value1, value2, …) → varchar or nvarchar", "…")] // variadic: the last parameter stays active
    public async Task BuiltIns_ShowTheSignature_AndTheArgumentBeingTyped(string marked, string label, string parameter)
    {
        var help = Assert.IsType<SignatureHelp>(await HelpAsync(marked));

        var signature = help.Signatures[help.ActiveSignature];
        Assert.Equal(label, signature.Label);
        var active = signature.Parameters[help.ActiveParameter];
        Assert.Equal(parameter, signature.Label.Substring(active.Start, active.Length));
    }

    [Fact]
    public async Task Overloads_TheFirstWithEnoughParametersIsActive()
    {
        var two = (await HelpAsync("SELECT ROUND(x, |"))!;
        var three = (await HelpAsync("SELECT ROUND(x, 2, |"))!;

        Assert.Equal(2, two.Signatures.Length);
        Assert.Equal((0, 1), (two.ActiveSignature, two.ActiveParameter));
        Assert.Equal((1, 2), (three.ActiveSignature, three.ActiveParameter));
    }

    [Theory]
    [InlineData("SELECT dbo.Twice(|", "dbo.Twice(@x int) → bigint", 0)]
    [InlineData("SELECT * FROM sales.OrdersSince('2026-01-01', |", "sales.OrdersSince(@from date, @region nvarchar(20)) → table", 1)]
    [InlineData("SELECT * FROM [sales].[OrdersSince](|", "sales.OrdersSince(@from date, @region nvarchar(20)) → table", 0)]
    public async Task CatalogueFunctions_ShowParameterTypes_AndTheReturnType(string marked, string label, int parameter)
    {
        var help = (await HelpAsync(marked))!;

        Assert.Equal(label, help.Signatures.Single().Label);
        Assert.Equal(parameter, help.ActiveParameter);
    }

    [Theory]
    [InlineData("EXEC dbo.GetCustomer |", 0)]
    [InlineData("EXEC dbo.GetCustomer 42, |", 1)]
    [InlineData("EXECUTE @rc = GetCustomer 42, @Flag = |", 2)] // a named argument selects its parameter
    [InlineData("EXEC dbo.GetCustomer @Name = @n OUTPUT, @Id = |", 0)]
    public async Task Procedures_PositionalOrNamedArguments(string marked, int parameter)
    {
        var help = (await HelpAsync(marked))!;

        Assert.Equal("dbo.GetCustomer @Id int, @Name nvarchar(100) OUTPUT, @Flag bit", help.Signatures.Single().Label);
        Assert.Equal(parameter, help.ActiveParameter);
    }

    [Theory]
    [InlineData("SELECT LEFT|")] // before the parenthesis
    [InlineData("SELECT LEFT(a, 1)|")] // after the call
    [InlineData("SELECT 'LEFT(|'")]
    [InlineData("-- LEFT(|")]
    [InlineData("SELECT * FROM t WHERE Id IN (|")]
    [InlineData("SELECT dbo.Orders(|")] // a table, not a function
    [InlineData("SELECT dbo.Unknown(|")]
    [InlineData("SELECT LEFT(a\nSELECT b, |")] // an earlier, broken statement
    [InlineData("SELECT LEFT(a; SELECT |")]
    [InlineData("EXEC dbo.GetCustomer|")] // the name is still being typed
    [InlineData("EXEC dbo.GetCustomer 1, 2, 3, |")] // more arguments than parameters
    [InlineData("EXEC dbo.Nope |")]
    [InlineData("EXEC dbo.GetCustomer 1; SELECT |")]
    public async Task Elsewhere_NoHelp(string marked) => Assert.Null(await HelpAsync(marked));

    [Fact]
    public void TheBuiltInCatalogue_IsWellFormed()
    {
        var functions = SignatureHelpService.BuiltInFunctions;

        Assert.True(functions.Count >= 120);
        Assert.All(functions.Values, f =>
        {
            Assert.NotEmpty(f.Signatures);
            Assert.All(f.Signatures, s => Assert.All(s.Parameters, p => Assert.InRange(p.Start + p.Length, 1, s.Label.Length)));
            Assert.All(f.Signatures, s => Assert.StartsWith(f.Name + "(", s.Label, StringComparison.Ordinal));
        });
    }

    private static ValueTask<SignatureHelp?> HelpAsync(string marked)
    {
        var position = marked.IndexOf('|', StringComparison.Ordinal);
        return new SignatureHelpService(new Source(Catalogue))
            .GetSignatureHelpAsync(new DocumentSnapshot("file:///a.sql", 1, marked.Remove(position, 1)), position, TestContext.Current.CancellationToken);
    }

    private sealed class Source(CatalogueSnapshot catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
