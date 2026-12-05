using Microsoft.Data.SqlClient;
using SqlCompanion.Engine.Snippets;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// SNP-001 against a real SQL Server (CI job <c>sqlserver-integration</c>; locally with <c>SQLCOMPANION_TEST_SQL</c>):
/// SQL Server's own parser accepts every built-in snippet expanded with its defaults, and the diagnostic snippets,
/// which have no placeholders that need a user's objects, run.
/// </summary>
public sealed class BuiltInSnippetSqlTests
{
    private static readonly string? ConnectionString = Environment.GetEnvironmentVariable("SQLCOMPANION_TEST_SQL");

    /// <summary>Fragments of a statement, with the SQL that completes them (as in the engine's SnippetTests).</summary>
    private static readonly Dictionary<string, (string Before, string After)> Fragments = new(StringComparer.Ordinal)
    {
        ["ij"] = ("SELECT * FROM dbo.A AS a ", "a.Id;"),
        ["lj"] = ("SELECT * FROM dbo.A AS a ", "a.Id;"),
        ["ex"] = ("SELECT 1 WHERE ", ";"),
        ["case"] = ("SELECT ", " FROM dbo.A;"),
        ["rn"] = ("SELECT ", " FROM dbo.A;"),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Shortcuts() => [.. new SnippetLibrary([]).Snippets.Select(s => s.Shortcut)];

    [Theory]
    [MemberData(nameof(Shortcuts))]
    public async Task SqlServerParsesTheExpansion(string shortcut)
    {
        Assert.SkipWhen(ConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        var sql = Expanded(shortcut);

        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var on = new SqlCommand("SET PARSEONLY ON;", connection))
        {
            await on.ExecuteNonQueryAsync(Ct);
        }

        await using var parse = new SqlCommand(sql, connection);
        await parse.ExecuteNonQueryAsync(Ct); // a syntax error throws
    }

    [Theory]
    [MemberData(nameof(Shortcuts))]
    public async Task DiagnosticSnippetsRun(string shortcut)
    {
        Assert.SkipWhen(ConnectionString is null, "SQLCOMPANION_TEST_SQL is not set");
        var snippet = new SnippetLibrary([]).Snippets.Single(s => s.Shortcut == shortcut);
        Assert.SkipWhen(snippet.Category != "Diagnostics", "only diagnostic snippets run unchanged");

        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(Expanded(shortcut), connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(reader.FieldCount > 0);
    }

    private static string Expanded(string shortcut)
    {
        var snippet = new SnippetLibrary([]).Snippets.Single(s => s.Shortcut == shortcut);
        var sql = SnippetSyntax.ExpandPlain(SnippetSyntax.Parse(snippet.Body), out _);
        return Fragments.TryGetValue(shortcut, out var context) ? context.Before + sql + context.After : sql;
    }
}
