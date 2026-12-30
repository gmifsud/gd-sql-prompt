using Microsoft.Data.SqlClient;
using SqlCompanion.Engine;
using SqlCompanion.Engine.Analysis;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// ANA-009 against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with <c>SQLCOMPANION_TEST_SQL</c>): a fixed
/// comparison with <c>NULL</c> is valid SQL and selects the rows it was meant to, where the original selects none.
/// </summary>
public sealed class QuickFixSqlTests
{
    private static readonly string? AdminConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");

    /// <summary>Conditions over three rows: (1, NULL), (2, 5) and (3, NULL); the rows meant.</summary>
    [Theory]
    [InlineData("b = NULL", "1,3")]
    [InlineData("b <> NULL", "2")]
    [InlineData("NULL = b", "1,3")]
    [InlineData("NULL != b", "2")]
    [InlineData("a + b = NULL", "1,3")]
    [InlineData("NULL <> a * b + 1", "2")]
    [InlineData("a & b = NULL", "1,3")]
    [InlineData("NOT b = NULL", "2")]
    [InlineData("a = 1 AND NULL = NULLIF(b, 5)", "1")]
    [InlineData("(b = NULL OR a = 2) AND a < 3", "1,2")]
    [InlineData("CASE WHEN b = NULL THEN 1 ELSE 0 END = 1", "1,3")]
    [InlineData("NULL = CASE WHEN a = 1 AND a < 2 THEN b ELSE a END", "1")]
    [InlineData("(SELECT MAX(v.x) FROM (VALUES (b)) AS v (x)) = NULL", "1,3")]
    public async Task TheFixedCondition_SelectsTheRowsMeant(string condition, string rows)
    {
        Assert.SkipWhen(AdminConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        var sql = $"SELECT a FROM (VALUES (1, NULL), (2, 5), (3, NULL)) AS t (a, b) WHERE {condition} ORDER BY a;";
        var found = await new QueryRiskDiagnosticService().GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, sql), TestContext.Current.CancellationToken);
        var edit = Assert.Single(QuickFixes.Together(found, new TextSpan(0, sql.Length))).Fix!.Edit;

        Assert.NotEqual(rows, await RowsAsync(sql));
        Assert.Equal(rows, await RowsAsync(string.Concat(sql.AsSpan(0, edit.Span.Start), edit.NewText, sql.AsSpan(edit.Span.End))));
    }

    private static async Task<string> RowsAsync(string sql)
    {
        await using var connection = new SqlConnection(AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<int>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows.Add(reader.GetInt32(0));
        }

        return string.Join(',', rows);
    }
}
