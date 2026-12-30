using System.Collections.Immutable;
using SqlCompanion.Engine.Analysis;

namespace SqlCompanion.Engine.Tests;

/// <summary>ANA-004. In the scripts, ‹…› marks what is reported.</summary>
public sealed class UnusedDeclarationTests
{
    [Theory]
    [InlineData("DECLARE ‹@a› int;")]
    [InlineData("DECLARE ‹@a› AS int = 1, @b int = 2; PRINT @b;")]
    [InlineData("DECLARE @a int, ‹@b› varchar(10), ‹@t› TABLE (x int, y int), ‹@c› CURSOR; PRINT @a;")]
    [InlineData("DECLARE @a int = 1; DECLARE ‹@b› int = @a + 1;")] // an initial value is a use
    [InlineData("DECLARE ‹@a› int\nEXEC dbo.p 1, @b")] // @b is an argument, not the next declaration
    [InlineData("DECLARE ‹@a› int;\nGO\nPRINT @a;")] // another batch cannot see it
    [InlineData("PRINT @a;\nGO\nDECLARE ‹@a› int;")]
    [InlineData("IF 1 = 1 BEGIN DECLARE @a int; END PRINT @a;")] // but another block can
    [InlineData("DECLARE @Id int; PRINT @ID;")]
    [InlineData("DECLARE ‹@a› int; EXEC dbo.p @a = 1, @b = 2;")] // @a is the parameter of p
    [InlineData("DECLARE @a int; EXEC dbo.p @a = @a;")]
    [InlineData("DECLARE @a int; EXEC dbo.p @a;")]
    [InlineData("DECLARE @p sysname, ‹@a› int; EXECUTE @p @a = 1;")]
    [InlineData("DECLARE ‹@a› int; INSERT INTO #t EXEC dbo.p @a = 1;")]
    [InlineData("DECLARE ‹@a› int; EXEC sys.sp_executesql N'SELECT @a', N'@a int', @a = 1;")] // text of its own
    [InlineData("DECLARE ‹@a› int; -- @a\n/* @a */ PRINT '@a';")]
    [InlineData("DECLARE @x xml, @a int; SELECT @x.value('(/r[@id=sql:variable(\"@a\")])[1]', 'int');")]
    [InlineData("DECLARE @x xml, @a int; SELECT @x.exist('/r[@id=sql:variable( ''@A'' )]');")]
    [InlineData("DECLARE @x xml, ‹@a› int; SELECT @x.exist('/r[@a=1]');")]
    [InlineData("DECLARE @t TABLE (x int); INSERT INTO @t EXEC dbo.p;")] // INSERT … EXEC needs a target
    [InlineData("DECLARE @a int; FETCH NEXT FROM c INTO @a;")] // FETCH needs a variable for every column
    [InlineData("DECLARE @a int; EXEC dbo.p 1, @a OUTPUT;")]
    [InlineData("DECLARE c CURSOR FOR SELECT x FROM t WHERE x = @a;")]
    [InlineData("DECLARE <@a, sysname, @v1> int;")] // a template nobody has filled in yet
    [InlineData("DECLARE")]
    [InlineData("DECLARE @a")] // no type yet
    [InlineData("DECLARE @a, @b")]
    public void Variables(string marked) => AssertFound(marked, UnusedDeclarationDiagnosticIds.UnusedVariable, "Variable '{0}' is never used.");

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.p @a int, ‹@b› varchar(10) = 'x', ‹@c› dbo.t READONLY AS SELECT @a;")]
    [InlineData("CREATE OR ALTER PROC dbo.p (‹@a› decimal(10, 2) = NULL, ‹@b› AS int OUTPUT) WITH RECOMPILE AS BEGIN SELECT 1; END")]
    [InlineData("ALTER FUNCTION dbo.f (@a int, ‹@b› int) RETURNS @r TABLE (x int) AS BEGIN INSERT @r SELECT @a; RETURN; END")]
    [InlineData("CREATE FUNCTION dbo.f (‹@b› int) RETURNS @r TABLE (x int) AS BEGIN RETURN; END")] // RETURN returns @r
    [InlineData("CREATE FUNCTION dbo.f (@a int, ‹@b› int) RETURNS TABLE AS RETURN (SELECT @a AS x);")]
    [InlineData("CREATE FUNCTION dbo.f (@a int, ‹@b› int) RETURNS TABLE RETURN SELECT @a AS x;")]
    [InlineData("CREATE FUNCTION dbo.f (‹@a› int) RETURNS int BEGIN RETURN 1; END")]
    [InlineData("CREATE PROCEDURE dbo.p @server sysname = @@SERVERNAME AS PRINT @server;")]
    [InlineData("CREATE PROCEDURE dbo.p (‹@server› sysname = @@SERVERNAME, @b int) AS PRINT @b;")]
    [InlineData("CREATE PROCEDURE dbo.p ‹@a› int AS EXEC dbo.q @a = 1;")]
    [InlineData("CREATE PROCEDURE dbo.p ‹@a› int AS SELECT 1;\nGO\nCREATE PROCEDURE dbo.q @a int AS SELECT @a;")]
    [InlineData("CREATE PROCEDURE dbo.p @a int AS EXTERNAL NAME x.y.z;")]
    [InlineData("CREATE PROCEDURE dbo.p @a int AS")] // no body yet
    [InlineData("CREATE PROCEDURE dbo.p @a int")]
    [InlineData("CREATE PROCEDURE dbo.p <@a, sysname, @p1> <type, , int> = <default, , 0> AS SELECT 1;")]
    public void Parameters(string marked) => AssertFound(marked, UnusedDeclarationDiagnosticIds.UnusedParameter, "Parameter '{0}' is never used.");

    [Theory]
    [InlineData("DECLARE ‹@a› int = 1; SET @a = 2;")]
    [InlineData("DECLARE ‹@a› int = 1; SET @a += 2;")]
    [InlineData("DECLARE @a int = 1; SET @a = @a + 2;")] // read, if only to change it
    [InlineData("DECLARE ‹@a› int, ‹@b› int; SELECT @a = x, @b += y FROM t;")]
    [InlineData("DECLARE ‹@a› int; SELECT TOP (1) @a = x FROM t;")]
    [InlineData("DECLARE @a int; SELECT x FROM t WHERE @a = 1;")]
    [InlineData("DECLARE @a int; SELECT CASE WHEN @a = 1 THEN 2 END;")]
    [InlineData("DECLARE @a int; SELECT x = @a;")]
    [InlineData("DECLARE @a int; IF @a = 1 PRINT 1;")]
    [InlineData("DECLARE ‹@a› int; UPDATE t SET @a = x = 1, y = 2;")]
    [InlineData("DECLARE @a int; UPDATE t SET y = @a;")]
    [InlineData("DECLARE ‹@r› int, @b int; EXEC @r = dbo.p @r = @b;")]
    [InlineData("DECLARE @r int; EXEC @r = dbo.p; RETURN @r;")]
    [InlineData("DECLARE @x xml; SET @x.modify('delete /a');")] // cannot tell: counts as a read
    public void ValuesThatNothingReads(string marked) => AssertFound(marked, UnusedDeclarationDiagnosticIds.ValueNeverRead, "Variable '{0}' is given a value that nothing reads.");

    [Theory]
    [InlineData("CREATE PROC dbo.p ‹@a› int, @b int OUTPUT, @c int OUT AS SELECT @a = 1, @b = 2, @c = 3;")] // the caller reads an output
    [InlineData("CREATE PROC dbo.p (‹@a› int, @b int OUTPUT) AS SET @a = 1; SET @b = 2;")]
    public void ParameterValuesThatNothingReads(string marked) => AssertFound(marked, UnusedDeclarationDiagnosticIds.ValueNeverRead, "Parameter '{0}' is given a value that nothing reads.");

    [Theory]
    [InlineData("DECLARE @a int;\nPRINT 'it's' + @a;")] // the quote may hide a use
    [InlineData("DECLARE @a int;\n/* PRINT @a;")]
    [InlineData("DECLARE @a int;\n:r .\\body.sql")] // the uses may be in that file
    public void NothingIsReported_WhereUsesCannotBeSeen(string sql) => Assert.Empty(Find(sql));

    [Fact]
    public void AnIncludedFile_ConcernsItsOwnBatchOnly() => Assert.Single(Find("DECLARE @a int;\nGO\nDECLARE @b int;\n:r .\\body.sql"));

    [Fact]
    public async Task ACommentAboveTheProcedure_SuppressesItsParameters_NotTheVariablesInside()
    {
        const string Sql = "-- sqlwc-ignore SQLC0501, SQLC0502: called by an old client\nCREATE PROCEDURE dbo.p @a int, @b int AS\nDECLARE @c int;\nSELECT 1;";
        var found = await new SuppressingDiagnosticService(new UnusedDeclarationDiagnosticService()).GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, Sql), TestContext.Current.CancellationToken);
        Assert.Equal("Variable '@c' is never used.", Assert.Single(found).Message);
    }

    private static void AssertFound(string marked, string id, string message)
    {
        var sql = marked.Replace("‹", string.Empty, StringComparison.Ordinal).Replace("›", string.Empty, StringComparison.Ordinal);
        var expected = marked.Split('‹').Skip(1).Select(p => p[..p.IndexOf('›', StringComparison.Ordinal)]);
        var found = Find(sql);
        Assert.All(found, d => Assert.Equal((id, DiagnosticSeverity.Information), (d.Id, d.Severity)));
        Assert.Equal(expected, found.Select(d => sql.Substring(d.Span.Start, d.Span.Length)));
        Assert.Equal(expected.Select(name => message.Replace("{0}", name, StringComparison.Ordinal)), found.Select(d => d.Message));
        Assert.Equal(marked, found.Reverse().Aggregate(sql, (text, d) => text.Insert(d.Span.End, "›").Insert(d.Span.Start, "‹")));
    }

    private static ImmutableArray<Diagnostic> Find(string sql) =>
        new UnusedDeclarationDiagnosticService().GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, sql), TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();
}
