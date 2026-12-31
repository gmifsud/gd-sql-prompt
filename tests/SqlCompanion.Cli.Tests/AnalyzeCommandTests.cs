using System.Diagnostics;

namespace SqlCompanion.Cli.Tests;

/// <summary>ANA-008 through the real command: a suppressed finding is not printed, not in the log and does not fail the build.</summary>
public sealed class AnalyzeCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sqlwc-run-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task SuppressedFindings_DoNotFailTheBuild_AndOthersDo()
    {
        Write("sqlcompanion.json", """{ "rules": { "SQLC0301": "error" }, "suppressions": [ { "rule": "SQLC0301", "files": "staging/*.sql", "reason": "scratch data" } ] }""");
        Write("staging/a.sql", "DELETE FROM dbo.T;");
        Write("b.sql", "-- sqlwc-ignore SQLC0301: emptied before every load\nDELETE FROM dbo.T;");
        Assert.Equal((0, string.Empty), await RunAsync("analyze", ".", "--sarif", "log.sarif"));
        Assert.DoesNotContain("\"level\"", Results(), StringComparison.Ordinal);

        Write("c.sql", "DELETE FROM dbo.T;");
        var (exit, output) = await RunAsync("analyze", ".", "--sarif", "log.sarif");
        Assert.Equal(1, exit);
        Assert.Contains("c.sql(1,1): error SQLC0301", Assert.Single(output.Split('\n', StringSplitOptions.RemoveEmptyEntries)), StringComparison.Ordinal);
        Assert.Contains("c.sql", Results(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnusedDeclarations_AreInformation_UnlessTheProjectSaysOtherwise()
    {
        Write("a.sql", "DECLARE @a int;");
        var (exit, output) = await RunAsync("analyze", ".");
        Assert.Equal(0, exit);
        Assert.EndsWith("a.sql(1,9): info SQLC0501: Variable '@a' is never used.", output.TrimEnd(), StringComparison.Ordinal);

        Write("sqlcompanion.json", """{ "rules": { "SQLC0501": "error" } }""");
        Assert.Equal(1, (await RunAsync("analyze", ".")).Exit);
    }

    [Fact]
    public async Task ConditionsThatNoIndexCanSearch_AreReported_WithoutAConnection()
    {
        Write("a.sql", "SELECT 1 FROM dbo.a WHERE YEAR(x) = 2026 AND y LIKE '%b';");
        var (exit, output) = await RunAsync("analyze", ".");
        Assert.Equal(0, exit);
        Assert.Contains("a.sql(1,27): info SQLC0601: ", output, StringComparison.Ordinal);
        Assert.Contains("a.sql(1,53): info SQLC0602: ", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProjectSuppressionWithoutAReason_StopsTheRun()
    {
        Write("sqlcompanion.json", """{ "suppressions": [ { "rule": "SQLC0301", "files": "*.sql" } ] }""");
        Write("a.sql", "SELECT 1;");
        Assert.Equal(2, (await RunAsync("analyze", ".")).Exit);
    }

    private string Results()
    {
        var log = File.ReadAllText(Path.Combine(_root, "log.sarif"));
        return log[log.IndexOf("\"results\"", StringComparison.Ordinal)..];
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private async Task<(int Exit, string Output)> RunAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = _root, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(InputFiles).Assembly.Location);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, output);
    }
}
