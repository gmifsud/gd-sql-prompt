using CsCheck;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Formatting;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Tests;

/// <summary>FMT-002: which words each casing policy reaches, and which are left as written.</summary>
public sealed class CasingTests : IDisposable
{
    private static readonly StyleProfile Lf = StyleProfile.Default with { LineEndings = LineEndingPolicy.Lf };

    private static readonly StyleProfile AsDefined = Lf with { Identifiers = IdentifierCasing.AsDefined };

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sqlc-format-" + Guid.NewGuid().ToString("N"));

    // ───────────────────────────── what is cased ─────────────────────────────

    [Theory]
    [InlineData("set nocount on;", "SET NOCOUNT ON;")]
    [InlineData("set transaction isolation level read uncommitted;", "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;")]
    [InlineData("set statistics io, time on;", "SET STATISTICS IO, TIME ON;")]
    [InlineData("begin try throw end try begin catch throw end catch", "BEGIN TRY THROW END TRY BEGIN CATCH THROW END CATCH")]
    [InlineData("select a from t with (nolock, index(ix)) cross apply dbo.f(t.a) x", "SELECT a FROM t WITH (NOLOCK, INDEX (ix)) CROSS APPLY dbo.f(t.a) x")]
    [InlineData("select a from t inner hash join u on t.a = u.a option (recompile, maxdop 1)", "SELECT a FROM t INNER HASH JOIN u ON t.a = u.a OPTION (RECOMPILE, MAXDOP 1)")]
    [InlineData("select a from t order by a offset 5 rows fetch next 10 rows only", "SELECT a FROM t ORDER BY a OFFSET 5 ROWS FETCH NEXT 10 ROWS ONLY")]
    [InlineData("select top (1) with ties a from t order by a", "SELECT TOP (1) WITH TIES a FROM t ORDER BY a")]
    [InlineData("select a from t for xml path('x'), root('y'), type", "SELECT a FROM t FOR XML PATH('x'), ROOT('y'), TYPE")]
    [InlineData("select a from t for json path, include_null_values", "SELECT a FROM t FOR JSON PATH, INCLUDE_NULL_VALUES")]
    [InlineData("select a from t for system_time all", "SELECT a FROM t FOR SYSTEM_TIME ALL")]
    [InlineData("select a at time zone 'UTC' from t", "SELECT a AT TIME ZONE 'UTC' FROM t")]
    [InlineData("set @id = next value for dbo.s;", "SET @id = NEXT VALUE FOR dbo.s;")]
    [InlineData("select a from t group by grouping sets (rollup(a), ())", "SELECT a FROM t GROUP BY GROUPING SETS (ROLLUP(a), ())")]
    [InlineData("select a from t group by a with rollup", "SELECT a FROM t GROUP BY a WITH ROLLUP")]
    [InlineData("insert into t (a) output inserted.a values (1)", "INSERT INTO t (a) OUTPUT inserted.a VALUES (1)")]
    [InlineData("declare c cursor local fast_forward for select 1", "DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT 1")]
    [InlineData("fetch next from c into @a", "FETCH NEXT FROM c INTO @a")]
    [InlineData("exec dbo.p @a = @b output, @c = @d out", "EXEC dbo.p @a = @b OUTPUT, @c = @d OUT")]
    [InlineData("create synonym s for dbo.t", "CREATE SYNONYM s FOR dbo.t")]
    [InlineData("create index ix on log (a) include (b)", "CREATE INDEX ix ON log (a) INCLUDE (b)")]
    [InlineData("waitfor delay '00:00:01'", "WAITFOR DELAY '00:00:01'")]
    [InlineData("select 1\ngo\nselect 2", "SELECT 1 GO SELECT 2")]
    [InlineData("select a from t where a = trim(leading 'x' from b)", "SELECT a FROM t WHERE a = TRIM(LEADING 'x' FROM b)")]
    [InlineData("backup database d to disk = 'x'", "BACKUP DATABASE d TO DISK = 'x'")]
    public void SyntaxWords_AreKeywords(string input, string expected) => Assert.Equal(expected, Format(input));

    [Theory]
    [InlineData("select count(*), isnull(a, 0), left(b, 1), convert(DATE, c) from t", "SELECT COUNT(*), ISNULL(a, 0), LEFT(b, 1), CONVERT(date, c) FROM t")]
    [InlineData("select sum(a) over (partition by b order by c rows between unbounded preceding and current row) from t",
        "SELECT SUM(a) OVER (PARTITION BY b ORDER BY c ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM t")]
    [InlineData("select string_agg(a, ',') within group (order by a) from t", "SELECT STRING_AGG(a, ',') WITHIN GROUP (ORDER BY a) FROM t")]
    [InlineData("select first_value(a) ignore nulls over (order by b) from t", "SELECT FIRST_VALUE(a) IGNORE NULLS OVER (ORDER BY b) FROM t")]
    [InlineData("select j.a from openjson(@j) with (a INT '$.a', b NVARCHAR(MAX) as json) j", "SELECT j.a FROM OPENJSON(@j) WITH (a int '$.a', b nvarchar(max) AS JSON) j")]
    [InlineData("print concat(@a, getdate())", "PRINT CONCAT(@a, GETDATE())")]
    [InlineData("create table t (a INT default (getdate()), b as upper(c), check (len(d) > 0))", "CREATE TABLE t (a int DEFAULT (GETDATE()), b AS UPPER(c), CHECK (LEN(d) > 0))")]
    public void BuiltInFunctions_AreCasedWhereTheyAreCalled(string input, string expected) => Assert.Equal(expected, Format(input));

    [Theory]
    [InlineData("declare @a INT = 1, @b as NVARCHAR(MAX), @t table (Id BIGINT, Name VARCHAR(10))",
        "DECLARE @a int = 1, @b AS nvarchar(max), @t TABLE (Id bigint, Name varchar(10))")]
    [InlineData("select cast(a as DECIMAL(9, 2)), try_convert(DATETIME2(3), b) from t", "SELECT CAST(a AS decimal(9, 2)), TRY_CONVERT(datetime2(3), b) FROM t")]
    [InlineData("create table #t (Id INT not null, [Date] DATE null)", "CREATE TABLE #t (Id int NOT NULL, [Date] date NULL)")]
    [InlineData("alter table t add A INT, B DATE", "ALTER TABLE t ADD A int, B date")]
    [InlineData("alter table t alter column A BIGINT", "ALTER TABLE t ALTER COLUMN A bigint")]
    [InlineData("create type dbo.Name from NVARCHAR(50)", "CREATE TYPE dbo.Name FROM nvarchar(50)")]
    [InlineData("create sequence dbo.S as INT", "CREATE SEQUENCE dbo.S AS int")]
    [InlineData("declare @a DOUBLE PRECISION", "DECLARE @a double precision")]
    [InlineData("create procedure dbo.p @a INT, @b dbo.Ids readonly, @c VARCHAR(5) output with recompile as return 1",
        "CREATE PROCEDURE dbo.p @a int, @b dbo.Ids READONLY, @c varchar(5) OUTPUT WITH RECOMPILE AS RETURN 1")]
    [InlineData("create function dbo.f (@a INT) returns NVARCHAR(10) with schemabinding as begin return 1 end",
        "CREATE FUNCTION dbo.f (@a int) RETURNS nvarchar(10) WITH SCHEMABINDING AS BEGIN RETURN 1 END")]
    public void DataTypes_AreCasedWhereATypeStands(string input, string expected) => Assert.Equal(expected, Format(input));

    // ───────────────────────────── what is not ─────────────────────────────

    [Theory]
    [InlineData("SELECT Date, Matched, Output, Rows, Status, Type, Count FROM t")]
    [InlineData("SELECT t.Count, t.Date, t.Precision, Precision, t.Rows FROM t ORDER BY Rows, Target")]
    [InlineData("SELECT a AS Count, b Date, c AS Rank FROM Log AS Rank")]
    [InlineData("SELECT SUM(a) OVER (ORDER BY Rows, Range) FROM t")]
    [InlineData("SELECT dbo.Count(a), x.Value('.', 'INT'), geography::Point(1, 2, 4326) FROM t")]
    [InlineData("SELECT Next, First, Value, Zone, Time, At FROM t")]
    [InlineData("INSERT INTO Log (Year, Rank) VALUES (1, 2)")]
    [InlineData("WITH Rank (Day) AS (SELECT 1) SELECT Day FROM Rank")]
    [InlineData("CREATE TABLE Log (Date int, Time int, Char char(1))")]
    [InlineData("CREATE INDEX Rank ON Log (Year)")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT Fk FOREIGN KEY (Year) REFERENCES Log (Year)")]
    [InlineData("SELECT [Count], \"Date\", 'Count(1)' FROM t")]
    [InlineData("DELETE FROM t OUTPUT $action, Deleted.Id")]
    [InlineData("DECLARE @a dbo.Date, @b MyType")]
    [InlineData("EXEC dbo.p Output, @Date = 1")]
    [InlineData("CREATE VIEW Output AS SELECT 1 AS Output")]
    [InlineData("SELECT DATEADD(Day, 1, a) FROM t")] // date parts keep their case
    [InlineData("MERGE t USING u ON t.a = u.a WHEN MATCHED AND CASE WHEN Matched = 1 THEN 1 END = 1 THEN DELETE")]
    [InlineData("FETCH Next INTO @a")] // a cursor
    [InlineData("CREATE PROCEDURE p @a varchar(5) = Owner AS RETURN 1")] // an unquoted string
    public void NamesThatLookLikeSyntax_KeepTheirCase(string sql) => Assert.Equal(sql, Format(sql));

    /// <summary>Whatever stands next to them, words change by case only, and the same way on every pass.</summary>
    [Fact]
    public void RandomSyntaxWords_AreCasedSafelyAndIdempotently()
    {
        string[] vocabulary =
        [
            "select", "from", "with", "over", "group", "by", "order", "as", "cast", "convert", "create", "table", "alter", "add", "declare", "set",
            "when", "not", "merge", "using", "matched", "target", "output", "rows", "between", "unbounded", "preceding", "current", "row", "partition",
            "count", "max", "date", "int", "nvarchar", "precision", "double", "openjson", "json", "nocount", "on", "next", "value", "for", "at", "time",
            "zone", "offset", "only", "option", "hash", "join", "apply", "try", "begin", "end", "catch", "throw", "exec", "cursor", "local", "procedure",
            "returns", "function", "trigger", "disk", "@x", "@y", "(", ")", "(", ")", ",", ".", "::", "=", "1", "'s'", "[q]", "a", ";", "\n", "go\n",
        ];
        var soup = Gen.Int[0, vocabulary.Length - 1].Array[0, 40].Select(indexes => string.Join(" ", indexes.Select(i => vocabulary[i])));

        soup.Sample(text =>
        {
            var once = SqlFormatter.Format(text, Lf);
            if (once.SkippedReason is null)
            {
                Assert.Equal(once.Text, SqlFormatter.Format(once.Text, Lf).Text);
            }

            Assert.False(once.SkippedReason?.Contains("changed ('", StringComparison.Ordinal) ?? false, once.SkippedReason);
        }, iter: 5_000);
    }

    [Fact]
    public void EachPolicy_IsItsOwn()
    {
        const string sql = "Select Count(*) From t Where Cast(a As Int) = 1";

        Assert.Equal("select COUNT(*) from t where CAST(a as Int) = 1",
            Format(sql, Lf with { Keywords = KeywordCasing.Lower, DataTypes = KeywordCasing.Preserve }));
        Assert.Equal("Select count(*) From t Where cast(a As INT) = 1",
            Format(sql, Lf with { Keywords = KeywordCasing.Preserve, Functions = KeywordCasing.Lower, DataTypes = KeywordCasing.Upper }));
    }

    [Fact]
    public void EveryFunctionWithASignature_IsCased()
    {
        foreach (var name in SignatureHelpService.BuiltInFunctions.Keys)
        {
            Assert.StartsWith("SELECT " + name.ToUpperInvariant() + "(", Format($"select {name.ToLowerInvariant()}(1)"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Verify_RejectsAWordRecasedByAccident()
    {
        var tree = SyntaxTree.Parse("SELECT Status FROM t");

        Assert.Contains("'Status' → 'STATUS'", SqlFormatter.Verify(tree, SyntaxTree.Parse("SELECT STATUS FROM t"), WordCasing.Apply(tree, Lf, null)), StringComparison.Ordinal);
    }

    // ───────────────────────────── identifiers, as defined ─────────────────────────────

    [Theory]
    [InlineData("SELECT CUSTOMERID, name FROM DBO.customer", "SELECT CustomerId, Name FROM dbo.Customer")]
    [InlineData("SELECT c.customerid, [c].[name] FROM customer AS c", "SELECT c.CustomerId, [c].[Name] FROM Customer AS c")]
    [InlineData("SELECT customer.name FROM dbo.customer WHERE customer.customerid = 1", "SELECT Customer.Name FROM dbo.Customer WHERE Customer.CustomerId = 1")]
    [InlineData("SELECT CUSTOMER.name FROM dbo.customer AS CUSTOMER", "SELECT CUSTOMER.Name FROM dbo.Customer AS CUSTOMER")] // the alias's own spelling
    [InlineData("UPDATE dbo.customer SET name = 'x' WHERE customerid = 1", "UPDATE dbo.Customer SET Name = 'x' WHERE CustomerId = 1")]
    [InlineData("INSERT INTO dbo.customer (customerid, name) VALUES (1, 'x')", "INSERT INTO dbo.Customer (CustomerId, Name) VALUES (1, 'x')")]
    [InlineData("SELECT name AS NAME FROM dbo.customer ORDER BY name", "SELECT Name AS NAME FROM dbo.Customer ORDER BY Name")]
    [InlineData("SELECT o.CUSTOMERID FROM dbo.customer c JOIN dbo.orders o ON o.CUSTOMERID = c.CUSTOMERID",
        "SELECT o.customerID FROM dbo.Customer c JOIN dbo.Orders o ON o.customerID = c.CustomerId")]
    public void AsDefined_UsesTheDatabasesSpelling(string input, string expected) => Assert.Equal(expected, FormatAsDefined(input));

    [Theory]
    [InlineData("SELECT customerid FROM Customer, Orders")] // both have it, spelled differently
    [InlineData("SELECT nosuch FROM Customer")]
    [InlineData("SELECT x.name FROM (SELECT Name FROM Customer) x")]
    [InlineData("SELECT name FROM #customer")]
    [InlineData("WITH customer AS (SELECT 1 AS name) SELECT name FROM customer")]
    [InlineData("WITH customer AS (SELECT c.Name FROM dbo.Customer c) SELECT NAME, customer.NAME FROM customer")]
    [InlineData("SELECT name FROM customer FOR JSON PATH")] // the keys are the names as written
    [InlineData("SELECT (SELECT name FROM customer FOR XML PATH('x'), TYPE)")]
    [InlineData("WITH q AS (SELECT name FROM customer) SELECT name FROM q FOR JSON PATH")]
    [InlineData("USE Other; SELECT name FROM customer")]
    public void AsDefined_LeavesWhatItCannotResolveOrMustNotChange(string sql) => Assert.Equal(sql, FormatAsDefined(sql));

    [Fact]
    public void AsDefined_KeepsAStringBuildingSubqueryAndCasesTheRest() =>
        Assert.Equal(
            "SELECT Name, STUFF((SELECT ',' + name FROM customer FOR XML PATH('')), 1, 1, '') AS x FROM dbo.Customer",
            FormatAsDefined("SELECT name, STUFF((SELECT ',' + name FROM customer FOR XML PATH('')), 1, 1, '') AS x FROM dbo.customer"));

    [Fact]
    public void AsDefined_NeedsAVerifiedCaseInsensitiveCatalogue()
    {
        const string sql = "SELECT name FROM customer";

        Assert.Equal(sql, FormatAsDefined(sql, Catalogue(isCaseSensitive: true)));
        Assert.Equal(sql, FormatAsDefined(sql, Catalogue(isVerified: false)));
        Assert.Equal(sql, FormatAsDefined(sql, null));
        Assert.Equal(sql, Format(sql, Lf, Names(sql, Catalogue()))); // preserve: the names are not used
    }

    [Fact]
    public async Task Service_AsksForNamesOnlyWhenTheStyleUsesThem()
    {
        var asked = 0;
        var style = Lf;
        var service = new SqlFormattingService(() => style, (d, _) =>
        {
            asked++;
            return Names(d.Text, Catalogue());
        });
        var document = new DocumentSnapshot("file:///a.sql", 1, "SELECT name\nFROM Customer\n");

        Assert.Empty(await service.FormatAsync(document, null, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, asked);

        style = AsDefined;
        Assert.Equal(new TextEdit(new TextSpan(7, 4), "Name"), Assert.Single(await service.FormatAsync(document, null, null, TestContext.Current.CancellationToken)));
        Assert.Equal(1, asked);
    }

    // ───────────────────────────── settings ─────────────────────────────

    [Fact]
    public async Task Settings_AreReadAgainWhenTheFileChanges_AndAMistakeTurnsCasingOff()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "format.json");
        var time = new ManualTime();
        var log = new List<string>();
        var settings = new FormatSettings(path, log.Add, time);
        Assert.Equal(StyleProfile.Default, settings.Current);

        await WriteAsync("""{ "casing": { "keywords": "lower", "identifiers": "asDefined", } } // comments allowed""", 1);
        Assert.Equal(StyleProfile.Default with { Keywords = KeywordCasing.Lower, Identifiers = IdentifierCasing.AsDefined }, settings.Current);

        var minute = 2;
        foreach (var mistake in new[]
        {
            """{ "casing": { "keyword": "lower" } }""", """{ "casing": { "keywords": "small" } }""", """{ "casing": { "identifiers": "upper" } }""", "{ broken",
        })
        {
            await WriteAsync(mistake, minute++);
            Assert.Equal("select Count(*)\nfrom t", SqlFormatter.Format("select   Count(*) from t", settings.Current).Text.ReplaceLineEndings("\n"));
        }

        Assert.Equal("Formatting: format.json loaded.", log[0]);
        Assert.Equal(4, log.Count(l => l == "Formatting: format.json could not be read (JsonException); turned off until it is corrected."));

        async Task WriteAsync(string text, int minutes)
        {
            await File.WriteAllTextAsync(path, text, TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(minutes));
            time.Advance(TimeSpan.FromSeconds(2));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>Formats, checks that a second pass changes nothing, and puts the layout on one line.</summary>
    private static string Format(string sql, StyleProfile? profile = null, IReadOnlyDictionary<int, string>? names = null)
    {
        var result = SqlFormatter.Format(sql, profile ?? Lf, names);
        Assert.Null(result.SkippedReason);
        if (names is null)
        {
            Assert.Equal(result.Text, SqlFormatter.Format(result.Text, profile ?? Lf).Text);
        }

        return OneLine(result.Text);
    }

    private static string FormatAsDefined(string sql) => FormatAsDefined(sql, Catalogue());

    private static string FormatAsDefined(string sql, CatalogueSnapshot? catalogue)
    {
        var once = SqlFormatter.Format(sql, AsDefined, Names(sql, catalogue));
        Assert.Null(once.SkippedReason);
        Assert.Equal(once.Text, SqlFormatter.Format(once.Text, AsDefined, Names(once.Text, catalogue)).Text);
        return OneLine(once.Text);
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("( ", "(", StringComparison.Ordinal).Replace(" )", ")", StringComparison.Ordinal);

    private static IReadOnlyDictionary<int, string> Names(string sql, CatalogueSnapshot? catalogue) =>
        new ResolutionDiagnosticService(new Source(catalogue)).DefinedNames(new DocumentSnapshot("file:///a.sql", 1, sql), TestContext.Current.CancellationToken);

    private static CatalogueSnapshot Catalogue(bool isCaseSensitive = false, bool isVerified = true) => new(
        new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, CatalogueCompleteness.Complete, isCaseSensitive, "dbo", ["dbo"],
        [
            new DbObject(1, "dbo", "Customer", DbObjectKind.Table) { Columns = [new DbColumn("CustomerId", "int", false, 1), new DbColumn("Name", "nvarchar(50)", true, 2)] },
            new DbObject(2, "dbo", "Orders", DbObjectKind.Table) { Columns = [new DbColumn("Id", "int", false, 1), new DbColumn("customerID", "int", false, 2)] },
        ],
        [], [], isVerified);

    private sealed class Source(CatalogueSnapshot? catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
