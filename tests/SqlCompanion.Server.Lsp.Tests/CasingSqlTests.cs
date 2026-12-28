using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine.Formatting;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// FMT-002 against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with <c>SQLCOMPANION_TEST_SQL</c>), in
/// a case-sensitive database whose tables and columns are named like syntax words. There a name in the wrong case is an
/// error, so SQL Server itself says whether a word that is a name was re-cased: each script must run, before and after
/// formatting with every policy upper and with every policy lower, with the same rows and column names.
/// </summary>
public sealed class CasingSqlTests(CasingSqlTests.Database database) : IClassFixture<CasingSqlTests.Database>
{
    private static readonly string? ConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Scripts() =>
    [
        "Select Count, Date, Matched, Output, Rows, Range, Target, Time, Type, Value, Zone, Next, First, Year, Rank, Status, Precision From dbo.Log",
        "Select l.Count, l.Date, l.Precision, l.Rows, Count(*) Over (Partition By l.Rows Order By Rows, Range Rows Between Unbounded Preceding And Current Row) As Max From dbo.Log As l",
        "Select Rank.Year As Day, Year(Rank.Date) Month, Max(Rank.Count) Min From Log As Rank Group By Rank.Year, Rank.Date Order By Day",
        "With Rank (Day, Count) As (Select Year, Count From Log) Select Day, Sum(Count) As Sum From Rank Group By Day",
        "Select Cast(Count As VarChar(10)) As Char, Convert(Date, Date) As Convert_, Try_Cast(Year As BigInt) Int, IsNull(Status, 'x') As Len From Log",
        "Select Date At Time Zone 'UTC' At Time Zone 'UTC' As At, Time From Log Order By Next Offset 0 Rows Fetch Next 1 Rows Only",
        "Declare @Out Int = 1, @Date Date = '2026-01-01'; Declare @Rows Table (Date Date, Time Int, Char Char(1)); Insert Into @Rows (Date, Time, Char) Values (@Date, @Out, 'a'); Select Date, Time, Char From @Rows",
        "Create Table #Log (Date Date Default (GetDate()), Time Int, Max As Upper('x'), Check (Len('a') > 0)); Insert Into #Log (Time) Values (1); Select Time, Max From #Log",
        "Merge Into Log As Target Using (Select 1 As Year) As Source On Target.Year = Source.Year When Matched And Target.Matched = 5 Then Update Set Matched = 6 When Not Matched By Target Then Insert (Year, Rank) Values (9, 9) When Not Matched By Source Then Delete Output $action, inserted.Year;",
        "Select Year, Rank From Log With (NoLock) Cross Apply (Select 1 As Path) As Hash Where Path = 1 Option (Recompile, MaxDop 1)",
        "Select Type, Path = Status From Log For Xml Path('Row'), Root('Rows'), Type",
        "Select j.Value, j.Type From OpenJson('[{\"Value\":1,\"Type\":{}}]') With (Value Int '$.Value', Type NVarChar(Max) '$.Type' As Json) As j",
        "Select value From String_Split('a,b', ',') As Value Order By Value.value Desc",
        "Set NoCount On; Set Transaction Isolation Level Read Committed; Begin Try Throw 50000, 'x', 1 End Try Begin Catch Select Error_Number() As Number End Catch",
        "Declare Rows Cursor Local Fast_Forward For Select Year From Log; Open Rows; Declare @y Int; Fetch Next From Rows Into @y; Close Rows; Deallocate Rows; Select @y As Year",
        "Merge Into Log As Target Using (Select 1 As Year) As Source On Target.Year = Source.Year When Matched And Case When Matched = 5 Then 1 End = 1 Then Delete Output deleted.Year;",
        "Declare Next Cursor Local For Select Year From Log; Declare @a Int; Open Next; Fetch Next Into @a; Select @a As Year",
        "Select Year, Count(*) As Count From Log Group By Grouping Sets (Rollup(Year), ())",
        "Declare @r Int; Exec dbo.Output @Out = @r Output; Select @r As Out",
        "Select dbo.Count(2) As Count, geography::Point(1, 2, 4326).Lat As Lat, Cast('<a>1</a>' As Xml).value('(/a)[1]', 'int') As Value",
    ];

    [Theory]
    [MemberData(nameof(Scripts))]
    public async Task FormattedScripts_ReturnTheSameRowsAndColumnNames(string sql)
    {
        Assert.SkipWhen(ConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");

        var expected = await ResultsAsync(sql);
        foreach (var casing in new[] { KeywordCasing.Upper, KeywordCasing.Lower })
        {
            var formatted = SqlFormatter.Format(sql, StyleProfile.Default with { Keywords = casing, Functions = casing, DataTypes = casing });
            Assert.Null(formatted.SkippedReason);
            Assert.True(formatted.Changed);
            Assert.Equal(expected, await ResultsAsync(formatted.Text));
        }
    }

    /// <summary>Column names and rows of every result set; runs in a transaction that is rolled back.</summary>
    private async Task<List<string>> ResultsAsync(string sql)
    {
        await using var connection = await OpenAsync(database.Name);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        await using var command = new SqlCommand(sql, connection, transaction);
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        do
        {
            lines.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)));
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
            }
        }
        while (await reader.NextResultAsync(Ct));
        return lines;
    }

    private static async Task<SqlConnection> OpenAsync(string database)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = database, Pooling = false }.ConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task RunAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>One database for all scripts: each runs in a transaction that is rolled back.</summary>
    public sealed class Database : IAsyncLifetime
    {
        public string Name { get; } = "sqlc_casing_" + Guid.NewGuid().ToString("N");

        public async ValueTask InitializeAsync()
        {
            if (ConnectionString is null)
            {
                return;
            }

            await using var connection = await OpenAsync("master");
            await RunAsync(connection, $"CREATE DATABASE {Name} COLLATE Latin1_General_100_CS_AS");
            await RunAsync(connection, $"USE {Name}");
            await RunAsync(connection, """
                CREATE TABLE dbo.Log ([Count] int DEFAULT 1, [Date] datetime2 DEFAULT '2026-01-01', [Matched] int DEFAULT 5, [Output] int, [Rows] int DEFAULT 1,
                    [Range] int, [Target] int, [Time] int, [Type] int DEFAULT 3, [Value] int, [Zone] int, [Next] int, [First] int, [Year] int, [Rank] int,
                    [Status] varchar(10), [Precision] int);
                INSERT INTO dbo.Log ([Year], [Rank]) VALUES (1, 1), (2, 1);
                """);
            await RunAsync(connection, "CREATE PROCEDURE dbo.Output @Out int OUTPUT AS SET @Out = 7");
            await RunAsync(connection, "CREATE FUNCTION dbo.Count (@Int int) RETURNS int AS BEGIN RETURN @Int END");
        }

        public async ValueTask DisposeAsync()
        {
            if (ConnectionString is not null)
            {
                await using var connection = await OpenAsync("master");
                await RunAsync(connection, $"DROP DATABASE IF EXISTS {Name}");
            }
        }
    }
}
