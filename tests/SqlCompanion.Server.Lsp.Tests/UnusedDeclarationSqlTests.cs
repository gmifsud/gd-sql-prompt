using Microsoft.Data.SqlClient;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Analysis;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// ANA-004 against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with <c>SQLCOMPANION_TEST_SQL</c>).
/// A declaration is unused exactly when the batch still compiles with only the declaration renamed: a use would then
/// refer to a variable that does not exist (error 137 or 1087).
/// </summary>
public sealed class UnusedDeclarationSqlTests
{
    private static readonly string? AdminConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");

    [Theory]
    [InlineData("DECLARE @v int;", true)]
    [InlineData("DECLARE @v int; PRINT @v;", false)]
    [InlineData("DECLARE @v int; PRINT @V;", false)]
    [InlineData("IF 1 = 1 BEGIN DECLARE @v int; END; PRINT @v;", false)]
    [InlineData("DECLARE @v int = 1; DECLARE @b int = @v; PRINT @b;", false)]
    [InlineData("DECLARE @v int; EXEC sys.sp_executesql N'SELECT @v', N'@v int', @v = 1;", true)]
    [InlineData("DECLARE @v int; EXEC sys.sp_executesql N'SELECT @v', N'@v int', @v = @v;", false)]
    [InlineData("DECLARE @v int; EXEC sys.sp_executesql N'SELECT 1', N'@v int', @v;", false)]
    [InlineData("DECLARE @x xml = '<r/>', @v int; SELECT @x.exist('/r[@id=sql:variable(\"@v\")]');", false)]
    [InlineData("DECLARE @x xml = '<r/>', @v int; SELECT @x.exist('/r[@v=1]');", true)]
    [InlineData("DECLARE @v TABLE (x int); INSERT INTO @v VALUES (1);", false)]
    [InlineData("DECLARE @v TABLE (x int);", true)]
    [InlineData("CREATE PROCEDURE #p @v int AS SELECT 1;", true)]
    [InlineData("CREATE PROCEDURE #p @v int AS SELECT @v;", false)]
    [InlineData("CREATE PROCEDURE #p (@a int, @v int OUTPUT) AS SELECT @a;", true)]
    public async Task ADeclaration_IsReported_ExactlyWhenRenamingItBreaksNothing(string sql, bool isUnused)
    {
        Assert.SkipWhen(AdminConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        var found = await new UnusedDeclarationDiagnosticService().GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, sql), TestContext.Current.CancellationToken);
        Assert.Equal(isUnused, found.Length == 1);

        var declaration = sql.IndexOf("@v", StringComparison.Ordinal);
        Assert.Null(await ErrorAsync(sql));
        Assert.Equal(isUnused ? null : "undeclared", await ErrorAsync(sql.Insert(declaration + 2, "_renamed")));
    }

    private static async Task<string?> ErrorAsync(string sql)
    {
        await using var connection = new SqlConnection(AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand("SET NOEXEC ON;", connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        command.CommandText = sql;
        try
        {
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            return null;
        }
        catch (SqlException e)
        {
            return e.Errors.Cast<SqlError>().Any(x => x.Number is 137 or 1087 or 9501) ? "undeclared" : e.Message;
        }
    }
}
