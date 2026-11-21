using SqlCompanion.Engine.Metadata;
using SqlCompanion.Metadata.SqlServer;

namespace SqlCompanion.Metadata.Tests;

public sealed class SnapshotAndTypeNameTests
{
    private static CatalogueSnapshot Snapshot(bool caseSensitive, string? defaultSchema = "dbo") => new(
        new ConnectionKey("srv", "db"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, caseSensitive, defaultSchema,
        ["dbo", "sales"],
        [new DbObject(1, "dbo", "Customer", DbObjectKind.Table), new DbObject(2, "sales", "Customer", DbObjectKind.View), new DbObject(3, "sales", "Order", DbObjectKind.Table)],
        [],
        []);

    [Fact]
    public void Lookup_FollowsTheCollationCaseRule()
    {
        var insensitive = Snapshot(caseSensitive: false);
        var sensitive = Snapshot(caseSensitive: true);

        Assert.Equal(1, insensitive.Find("DBO", "customer")?.ObjectId);
        Assert.Null(sensitive.Find("dbo", "customer"));
        Assert.Equal(1, sensitive.Find("dbo", "Customer")?.ObjectId);
    }

    [Fact]
    public void OnePartNames_ResolveInTheDefaultSchemaThenDbo()
    {
        Assert.Equal(2, Snapshot(false, "sales").Resolve("Customer")?.ObjectId);
        Assert.Equal(1, Snapshot(false, "dbo").Resolve("Customer")?.ObjectId);
        Assert.Null(Snapshot(false, "dbo").Resolve("Order")); // sales.Order is not reachable unqualified from dbo
        Assert.Equal(2, Snapshot(false).FindByName("customer").Length);
        Assert.Equal(3, Snapshot(false).FindById(3)?.ObjectId);
    }

    [Theory]
    [InlineData("int", 4, 10, 0, false, "int")]
    [InlineData("nvarchar", 100, 0, 0, false, "nvarchar(50)")]
    [InlineData("nvarchar", -1, 0, 0, false, "nvarchar(max)")]
    [InlineData("varchar", 20, 0, 0, false, "varchar(20)")]
    [InlineData("varbinary", -1, 0, 0, false, "varbinary(max)")]
    [InlineData("nchar", 10, 0, 0, false, "nchar(5)")]
    [InlineData("decimal", 9, 10, 2, false, "decimal(10,2)")]
    [InlineData("numeric", 5, 5, 0, false, "numeric(5,0)")]
    [InlineData("datetime2", 7, 23, 3, false, "datetime2(3)")]
    [InlineData("time", 5, 16, 7, false, "time(7)")]
    [InlineData("Phone", 20, 0, 0, true, "Phone")]
    public void TypeNames_MatchHowTheyAreDeclared(string type, int maxLength, int precision, int scale, bool userDefined, string expected) =>
        Assert.Equal(expected, SqlTypeNames.Format(type, maxLength, precision, scale, userDefined));
}
