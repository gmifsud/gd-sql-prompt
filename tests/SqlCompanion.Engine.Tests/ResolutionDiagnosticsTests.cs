using System.Collections.Immutable;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Tests;

/// <summary>
/// ANA-002 resolution diagnostics. <c>‹…›</c> marks where a warning is expected; text without marks must produce none.
/// Most cases here are false-positive guards: a warning on valid SQL is the failure that matters.
/// </summary>
public sealed class ResolutionDiagnosticsTests
{
    private const string Object = ResolutionDiagnosticIds.UnresolvedObject;
    private const string Column = ResolutionDiagnosticIds.UnresolvedColumn;
    private const string Bare = ResolutionDiagnosticIds.UnresolvedUnqualifiedColumn;

    private static readonly CatalogueSnapshot Catalogue = Snapshot(CatalogueCompleteness.Complete);

    // ───────────────────────────── reported ─────────────────────────────

    [Theory]
    [InlineData("SELECT * FROM ‹dbo.Missing›;")]
    [InlineData("SELECT * FROM ‹Missing›;")]
    [InlineData("SELECT * FROM ‹nope.Customer›;")] // unknown schema
    [InlineData("SELECT * FROM dbo.Customer AS c JOIN ‹sales.Orders› AS o ON o.CustomerId = c.Id;")]
    [InlineData("INSERT INTO ‹dbo.Audit› (A) VALUES (1);")]
    [InlineData("UPDATE ‹dbo.Missing› SET A = 1;")]
    [InlineData("DELETE FROM ‹dbo.Missing› WHERE A = 1;")]
    [InlineData("MERGE dbo.Customer AS t USING ‹dbo.Staging› AS s ON t.Id = s.Id WHEN MATCHED THEN DELETE;")]
    [InlineData("SELECT * FROM ‹Shop.dbo.Missing›;")] // three-part, this database
    [InlineData("SELECT * FROM dbo.Customer WHERE Id IN (SELECT CustomerId FROM ‹sales.Missing›);")]
    public void UnknownObjects_AreReported(string marked) => AssertDiagnostics(marked, Object);

    [Theory]
    [InlineData("SELECT c.‹Nmae› FROM dbo.Customer AS c;")]
    [InlineData("SELECT c.Id FROM dbo.Customer AS c WHERE c.‹Missing› = 1;")]
    [InlineData("SELECT * FROM dbo.Customer AS c JOIN sales.[Order] AS o ON o.‹CustId› = c.Id;")]
    [InlineData("SELECT Customer.‹Nmae› FROM dbo.Customer;")] // table name as qualifier
    [InlineData("SELECT c.‹[Total]› FROM dbo.Customer AS c;")]
    [InlineData("UPDATE c SET c.‹Nmae› = 'x' FROM dbo.Customer AS c;")]
    [InlineData("SELECT * FROM dbo.Customer AS c WHERE EXISTS (SELECT 1 FROM sales.[Order] AS o WHERE o.CustomerId = c.‹Idd›);")] // correlated
    [InlineData("SELECT DATEADD(day, 1, c.‹Created›) FROM dbo.Customer AS c;")]
    public void UnknownColumnsOfCatalogueSources_AreReported(string marked) => AssertDiagnostics(marked, Column);

    [Theory]
    [InlineData("WITH x AS (SELECT Id, Name AS Label FROM dbo.Customer) SELECT x.‹Name› FROM x;")]
    [InlineData("WITH x (a, b) AS (SELECT 1, 2) SELECT x.‹c› FROM x;")]
    [InlineData("SELECT d.‹Name› FROM (SELECT Id FROM dbo.Customer) AS d;")]
    [InlineData("DECLARE @t TABLE (Id int);\nSELECT t.‹Name› FROM @t AS t;")]
    [InlineData("CREATE TABLE #tmp (Id int);\nSELECT x.‹Name› FROM #tmp AS x;")]
    [InlineData("SELECT Id INTO #copy FROM dbo.Customer;\nSELECT c.‹Name› FROM #copy AS c;")]
    [InlineData("CREATE PROCEDURE dbo.P AS\nBEGIN\n  CREATE TABLE #t (Id int);\n  SELECT x.‹Other› FROM #t AS x;\nEND")]
    [InlineData("SELECT v.‹z› FROM (VALUES (1, 2)) AS v (a, b);")]
    public void UnknownColumnsOfDocumentSources_AreReported(string marked) => AssertDiagnostics(marked, Column);

    [Fact]
    public void WithoutAConnection_OnlyDocumentDeclaredSourcesAreChecked()
    {
        AssertDiagnostics("SELECT * FROM dbo.Missing AS m WHERE m.Anything = 1;", Object, catalogue: null);
        AssertDiagnostics("DECLARE @t TABLE (Id int);\nSELECT t.‹Name› FROM @t AS t;", Column, catalogue: null);
    }

    [Fact]
    public void Messages_QuoteTheNameAsWritten()
    {
        var found = Analyse("SELECT c.[Nmae] FROM [dbo].[Missing] AS m, dbo.Customer AS c;", Catalogue);

        Assert.Equal(["Invalid column name 'Nmae': 'c' has no such column.", "Invalid object name '[dbo].[Missing]'."], found.Select(d => d.Message)); // document order
        Assert.All(found, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
    }

    // ───────────────────────────── not reported (false-positive guards) ─────────────────────────────

    [Theory]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT * FROM x;")]
    [InlineData("WITH r AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM r WHERE n < 3) SELECT * FROM r;")]
    [InlineData("SELECT * FROM #anything;")]
    [InlineData("SELECT * FROM ##global;")]
    [InlineData("SELECT * FROM @t;")]
    [InlineData("SELECT * FROM inserted AS i JOIN deleted AS d ON i.Id = d.Id;")]
    [InlineData("SELECT * FROM sys.objects;")]
    [InlineData("SELECT * FROM INFORMATION_SCHEMA.TABLES;")]
    [InlineData("SELECT * FROM sysobjects;")]
    [InlineData("SELECT * FROM msdb.dbo.backupset;")]
    [InlineData("SELECT * FROM msdb..backupset;")]
    [InlineData("SELECT * FROM dbo.")] // still being typed
    [InlineData("SELECT * FROM dbo.Customer AS c JOIN sales.")]
    [InlineData("SELECT * FROM LinkedSrv.Db.dbo.T;")]
    [InlineData("SELECT * FROM OPENJSON(@j) AS j;")]
    [InlineData("SELECT * FROM STRING_SPLIT('a,b', ',') AS s;")]
    [InlineData("SELECT * FROM dbo.Customer WITH (NOLOCK);")]
    [InlineData("SELECT * FROM customer;")] // case-insensitive database
    [InlineData("SELECT * FROM dbo.Orders;")] // synonym
    [InlineData("SELECT * FROM sales.OrdersFor(1) AS f;")]
    [InlineData("UPDATE c SET Name = 'x' FROM dbo.Customer AS c;")]
    [InlineData("DELETE c FROM dbo.Customer AS c WHERE c.Id = 1;")]
    [InlineData("CREATE TABLE dbo.Fresh (A int);\nINSERT INTO dbo.Fresh (A) VALUES (1);\nSELECT f.A FROM dbo.Fresh AS f;")]
    [InlineData("SELECT * FROM dbo.Later;\nGO\nCREATE VIEW dbo.Later AS SELECT 1 AS A;")] // created anywhere in the document
    [InlineData("SELECT Id INTO dbo.Snapshot FROM dbo.Customer;\nSELECT * FROM dbo.Snapshot;")]
    [InlineData("USE Other;\nSELECT * FROM dbo.OnlyThere AS o WHERE o.Whatever = 1;")] // another database
    public void ValidOrUnknowableObjects_AreNotReported(string sql) => AssertDiagnostics(sql, Object);

    [Theory]
    [InlineData("SELECT c.Id, c.name, c.[Name] FROM dbo.Customer AS c;")] // case-insensitive, bracketed
    [InlineData("SELECT x.value('.', 'int') FROM dbo.Customer AS c CROSS APPLY c.Doc.nodes('/a') AS t(x);")] // methods
    [InlineData("SELECT dbo.Twice(c.Id) FROM dbo.Customer AS c;")] // scalar function
    [InlineData("SELECT dbo.Customer.Id FROM dbo.Customer;")] // three-part column reference
    [InlineData("SELECT c.Id FROM dbo.Customer AS c WHERE c.Id IN (SELECT o.CustomerId FROM sales.[Order] AS o);")]
    [InlineData("MERGE dbo.Customer AS t USING sales.[Order] AS s ON t.Id = s.CustomerId WHEN MATCHED THEN UPDATE SET t.Name = s.Id OUTPUT $action, inserted.Id;")]
    [InlineData("SELECT u.$node_id FROM dbo.Customer AS u;")]
    [InlineData("SELECT m.Anything FROM dbo.Missing AS m;")] // the object is reported, its columns cannot be
    [InlineData("SELECT x.Anything FROM dbo.Customer AS c;")] // x is not a source: perhaps a schema or a typo elsewhere
    [InlineData("SELECT d.Anything FROM dbo.Customer AS c CROSS APPLY (SELECT c.Id AS Anything) AS d;")]
    public void ValidOrUnknowableColumnReferences_AreNotReported(string sql) => AssertDiagnostics(sql, Column);

    [Theory]
    [InlineData("WITH x AS (SELECT m.*, 1 AS One FROM dbo.Missing AS m) SELECT x.Anything FROM x;")] // * over unknown
    [InlineData("WITH x AS (SELECT * FROM #fromElsewhere) SELECT x.Anything FROM x;")]
    [InlineData("WITH x AS (SELECT CASE WHEN 1 = 1 THEN 1 END Total FROM dbo.Customer) SELECT x.Total FROM x;")] // unparsed alias
    [InlineData("WITH x AS (SELECT DISTINCT Id FROM dbo.Customer) SELECT x.Id FROM x;")]
    [InlineData("SELECT t.Anything FROM #fromCaller AS t;")] // temp table created by a caller
    [InlineData("CREATE TABLE #t (Id int);\nALTER TABLE #t ADD Name int;\nSELECT t.Name FROM #t AS t;")]
    [InlineData("ALTER TABLE dbo.Customer ADD Email nvarchar(200);\nSELECT c.Email FROM dbo.Customer AS c;")]
    [InlineData("DROP TABLE IF EXISTS dbo.Customer;\nCREATE TABLE dbo.Customer (Code int);\nSELECT c.Code FROM dbo.Customer AS c;")]
    [InlineData("SELECT o.Anything FROM dbo.Orders AS o;")] // synonym: columns are its target's
    [InlineData("DECLARE @t dbo.IdList;\nSELECT t.Anything FROM @t AS t;")] // table type: shape not declared here
    [InlineData("SELECT * INTO #list FROM dbo.ListThings(1);\nSELECT l.Anything FROM #list AS l;")] // unaliased function: unbound
    [InlineData("CREATE PROCEDURE dbo.A AS CREATE TABLE #t (Id int);\nGO\nCREATE PROCEDURE dbo.B AS SELECT x.Other FROM #t AS x;")] // another procedure's #t
    [InlineData("SELECT x.Other FROM #t AS x;\nCREATE TABLE #t (Id int);")] // used before it is created: the caller's
    [InlineData("DECLARE @t TABLE (Id int);\nGO\nSELECT t.Other FROM @t AS t;")] // another batch
    [InlineData("SELECT v.c FROM (VALUES (1, 2)) AS v (a, c);")]
    public void SourcesOfInexactShape_AreNotChecked(string sql) => AssertDiagnostics(sql, Column);

    [Fact]
    public void ObjectsOnlyCatalogue_ChecksObjects_ButNotColumns()
    {
        var objectsOnly = Snapshot(CatalogueCompleteness.ObjectsOnly);

        AssertDiagnostics("SELECT c.Nmae FROM dbo.Customer AS c JOIN ‹dbo.Missing› AS m ON 1 = 1;", Object, objectsOnly);
        AssertDiagnostics("SELECT c.Nmae FROM dbo.Customer AS c;", Column, objectsOnly);
    }

    [Fact]
    public void StoredSnapshotNotYetConfirmed_IsNotEvidence_DocumentSourcesStillAre()
    {
        var c = Catalogue;
        var stored = new CatalogueSnapshot(c.Connection, c.StalenessToken, c.LoadedAt, c.Completeness, c.IsCaseSensitive, c.DefaultSchema, c.Schemas, c.Objects, c.ForeignKeys, c.Warnings, isVerified: false);

        AssertDiagnostics("SELECT c.Nmae FROM dbo.Customer AS c JOIN dbo.Missing AS m ON 1 = 1;", Object, stored);
        AssertDiagnostics("SELECT c.Nmae FROM dbo.Customer AS c;", Column, stored);
        AssertDiagnostics("DECLARE @t TABLE (Id int);\nSELECT t.‹Name› FROM @t AS t;", Column, stored);
    }

    [Fact]
    public void UnqualifiedNames_AreTheirOwnRule_AndDatePartsOrTypesNeverFlag()
    {
        AssertDiagnostics("SELECT Nmae, DATEADD(day, 1, Id), CAST(Id AS varchar(10)) FROM dbo.Customer;", Column);
        AssertDiagnostics("SELECT ‹Nmae›, DATEADD(day, 1, Id), CAST(Id AS varchar(10)) FROM dbo.Customer;", Bare);
    }

    // ───────────────────────────── unqualified columns (SQLC0203) ─────────────────────────────

    [Theory]
    [InlineData("SELECT ‹Nmae› FROM dbo.Customer;")]
    [InlineData("SELECT Id FROM dbo.Customer WHERE ‹Nmae› = 'x' AND Id > 1;")]
    [InlineData("SELECT * FROM dbo.Customer AS c JOIN sales.[Order] AS o ON ‹CustId› = c.Id;")]
    [InlineData("SELECT Name, COUNT(*) FROM dbo.Customer GROUP BY ‹Nmae› HAVING COUNT(*) > ‹Idd›;")]
    [InlineData("SELECT Id FROM dbo.Customer ORDER BY ‹Nmae› DESC;")]
    [InlineData("UPDATE dbo.Customer SET ‹Nmae› = 'x' WHERE Id = 1;")]
    [InlineData("SELECT * FROM dbo.Customer AS c WHERE EXISTS (SELECT 1 FROM sales.[Order] AS o WHERE ‹Idd› = CustomerId);")]
    [InlineData("SELECT DATEADD(day, 1, ‹Created›), CAST(‹Ammount› AS int) FROM dbo.Customer;")]
    [InlineData("SELECT ‹[Total]› FROM dbo.Customer;")]
    [InlineData("DECLARE @t TABLE (Id int);\nSELECT ‹Name› FROM @t;")]
    [InlineData("WITH x AS (SELECT Id FROM dbo.Customer) SELECT ‹Name› FROM x;")]
    public void UnknownUnqualifiedColumns_AreReported(string marked) => AssertDiagnostics(marked, Bare);

    [Theory]
    [InlineData("SELECT Id, name, [Name], Doc FROM dbo.Customer;")]
    [InlineData("SELECT Name AS Label, Id Code, Total = Id, CASE WHEN Id = 1 THEN 1 END Flag, NULL Nothing FROM dbo.Customer ORDER BY Label, Code;")]
    [InlineData("SELECT DATEADD(day, 1, GETDATE()), DATEDIFF(month, 0, 0), DATE_BUCKET(week, 1, GETDATE()), DATETRUNC(year, GETDATE()) FROM dbo.Customer;")]
    [InlineData("SELECT CAST(Id AS varchar(max)), TRY_CAST(Name AS nvarchar(50)), CONVERT(nvarchar(50), Name), TRY_CONVERT(int, Name) FROM dbo.Customer;")]
    [InlineData("SELECT IDENTITY(int, 1, 1) AS n INTO #numbered FROM dbo.Customer;")]
    [InlineData("SELECT ROW_NUMBER() OVER (PARTITION BY Name ORDER BY Id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.Customer;")]
    [InlineData("SELECT FIRST_VALUE(Name) IGNORE NULLS OVER (ORDER BY Id RANGE UNBOUNDED PRECEDING) FROM dbo.Customer;")]
    [InlineData("SELECT Name COLLATE Latin1_General_CI_AS, GETDATE() AT TIME ZONE 'UTC' FROM dbo.Customer;")]
    [InlineData("SELECT NEXT VALUE FOR SomeSequence FROM dbo.Customer;")]
    [InlineData("SELECT STRING_AGG(Name, ',') WITHIN GROUP (ORDER BY Id) FROM dbo.Customer;")]
    [InlineData("SELECT TRIM(LEADING ' ' FROM Name) FROM dbo.Customer;")]
    [InlineData("SELECT Id FROM dbo.Customer GROUP BY GROUPING SETS ((Id), ());")]
    [InlineData("SELECT Id FROM dbo.Customer GROUP BY ROLLUP (Id), CUBE (Name);")]
    [InlineData("SELECT {fn NOW()}, {d '2026-01-01'} FROM dbo.Customer;")]
    [InlineData("SELECT tSQLtPrivate::Make(), geography::Point(0, 0, 4326) FROM dbo.Customer;")]
    [InlineData("SELECT x FROM dbo.Customer AS c CROSS APPLY (SELECT Name AS x WHERE Doc IS NOT NULL) AS a;")]
    [InlineData("SELECT x FROM dbo.Customer AS c OUTER APPLY (SELECT TOP 1 o.Id AS x FROM sales.[Order] AS o WHERE o.CustomerId = Doc) AS a;")] // Doc is the outer c's
    [InlineData("SELECT Anything;")] // no FROM
    [InlineData("SELECT Anything FROM dbo.Customer AS c JOIN dbo.Missing AS m ON 1 = 1;")] // unknown source
    [InlineData("SELECT StartTime FROM sys.fn_trace_gettable(N'x', DEFAULT);")] // unaliased function
    [InlineData("INSERT #r (a) SELECT MIN(StartTime) FROM ::fn_trace_gettable(N'x', DEFAULT) WHERE EventClass = 1;")] // recovered syntax
    [InlineData("SELECT Value FROM dbo.Customer CROSS APPLY STRING_SPLIT(Name, ',');")]
    [InlineData("SELECT Name, StartTime FROM dbo.Customer CROSS JOIN sys.fn_trace_gettable(N'x', DEFAULT);")] // a known source beside an unbound one
    [InlineData("CREATE TABLE #r (a int);\nINSERT #r (a) SELECT MIN(StartTime) FROM ::fn_trace_gettable(N'x', DEFAULT);")] // known INSERT target, recovered FROM
    [InlineData("SELECT * FROM dbo.Customer AS c WHERE Id IN (SELECT CustomerId FROM sales.[Order]) AND Name > '';")] // correlated: Name is outer
    [InlineData("UPDATE dbo.Customer SET Name = 'x' WHERE CURRENT OF customers;")]
    [InlineData("INSERT INTO dbo.Customer (Anything) VALUES (Whatever);")] // column list and VALUES are not checked
    [InlineData("MERGE dbo.Customer AS t USING sales.[Order] AS s ON t.Id = s.Id WHEN NOT MATCHED BY TARGET THEN INSERT (Id) VALUES (s.Id) WHEN MATCHED THEN UPDATE SET Name = 'x';")]
    [InlineData("SELECT Id FROM dbo.Customer OPTION (MAXDOP 1, RECOMPILE);")]
    [InlineData("SELECT Id FROM dbo.Customer FOR XML PATH('row'), ROOT('rows'), TYPE;")]
    [InlineData("SELECT Id FROM dbo.Customer ORDER BY Id OFFSET 10 ROWS FETCH NEXT 5 ROWS ONLY;")]
    [InlineData("SELECT TOP (10) WITH TIES Id FROM dbo.Customer ORDER BY Id;")]
    [InlineData("SELECT * FROM dbo.Customer WITH (NOLOCK, INDEX(ix)) WHERE Id = 1;")]
    [InlineData("SELECT Id FROM dbo.Orders;")] // synonym: columns unknown
    [InlineData("USE Other;\nSELECT Anything FROM dbo.Customer;")]
    public void ValidOrUnknowableUnqualifiedNames_AreNotReported(string sql) => AssertDiagnostics(sql, Bare);

    [Fact]
    public void UnqualifiedColumns_NeedExactEvidence()
    {
        AssertDiagnostics("SELECT Nmae FROM dbo.Customer;", Bare, Snapshot(CatalogueCompleteness.ObjectsOnly));
        AssertDiagnostics("SELECT Nmae FROM dbo.Customer;", Bare, catalogue: null);
        Assert.Equal("Invalid column name 'Nmae': no table in scope has it.", Analyse("SELECT Nmae FROM dbo.Customer;", Catalogue).Single().Message);
    }

    [Fact]
    public void ProcedureBodies_AreChecked()
    {
        AssertDiagnostics("CREATE PROCEDURE dbo.P AS\nBEGIN\n  SELECT c.‹Nmae› FROM dbo.Customer AS c;\nEND", Column);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static void AssertDiagnostics(string marked, string id) => AssertDiagnostics(marked, id, Catalogue);

    private static void AssertDiagnostics(string marked, string id, CatalogueSnapshot? catalogue)
    {
        var (text, expected) = Unmark(marked);
        var found = Analyse(text, catalogue).Where(d => d.Id == id).Select(d => text.Substring(d.Span.Start, d.Span.Length));
        Assert.Equal(expected, found);
    }

    private static ImmutableArray<Diagnostic> Analyse(string text, CatalogueSnapshot? catalogue) =>
        new ResolutionDiagnosticService(new Source(catalogue))
            .GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, text), TestContext.Current.CancellationToken)
            .AsTask().GetAwaiter().GetResult();

    private static (string Text, List<string> Expected) Unmark(string marked)
    {
        var expected = new List<string>();
        var text = new System.Text.StringBuilder();
        var start = -1;
        foreach (var ch in marked)
        {
            if (ch == '‹')
            {
                start = text.Length;
            }
            else if (ch == '›')
            {
                expected.Add(text.ToString(start, text.Length - start));
            }
            else
            {
                text.Append(ch);
            }
        }

        return (text.ToString(), expected);
    }

    private static CatalogueSnapshot Snapshot(CatalogueCompleteness completeness)
    {
        var complete = completeness == CatalogueCompleteness.Complete;
        return new CatalogueSnapshot(
            new ConnectionKey("srv", "Shop"), "t", DateTimeOffset.UnixEpoch, completeness, isCaseSensitive: false, "dbo",
            ["dbo", "sales"],
            [
                new DbObject(1, "dbo", "Customer", DbObjectKind.Table)
                {
                    Columns = complete ? [new DbColumn("Id", "int", false, 1), new DbColumn("Name", "nvarchar(100)", false, 2), new DbColumn("Doc", "xml", true, 3)] : [],
                },
                new DbObject(2, "sales", "Order", DbObjectKind.Table)
                {
                    Columns = complete ? [new DbColumn("Id", "int", false, 1), new DbColumn("CustomerId", "int", false, 2)] : [],
                },
                new DbObject(3, "dbo", "Orders", DbObjectKind.Synonym) { SynonymTarget = "[sales].[Order]" },
                new DbObject(4, "dbo", "Twice", DbObjectKind.ScalarFunction),
                new DbObject(5, "sales", "OrdersFor", DbObjectKind.TableValuedFunction) { Columns = complete ? [new DbColumn("OrderId", "int", false, 1)] : [] },
                new DbObject(6, "dbo", "IdList", DbObjectKind.TableType) { Columns = complete ? [new DbColumn("Id", "int", false, 1)] : [] },
            ],
            [],
            []);
    }

    private sealed class Source(CatalogueSnapshot? catalogue) : ICatalogueSource
    {
        public CatalogueSnapshot? GetCatalogue(string documentUri) => catalogue;
    }
}
