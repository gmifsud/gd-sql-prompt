namespace SqlCompanion.Cli.Tests;

/// <summary>ANA-007 in the CLI: found per file, and strict, so a mistake in the file stops the build.</summary>
public sealed class RuleConfigurationFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sqlwc-rules-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void NoFile_MeansTheDefaults() => Assert.Equal((true, null), Get(new RuleConfigurationFiles(null), "a.sql"));

    [Theory]
    [InlineData("""{ "rules": { "SQLC0301": "error" } }""", null)]
    [InlineData("""{ "rules": { "SQLC031": "error" } }""", "'SQLC031' is not a configurable rule")]
    [InlineData("""{ "rules": { "SQLC0301": "fatal" } }""", "SQLC0301: use error, warning, information, hint or off")]
    [InlineData("{", "cannot read")]
    public void ProjectFile_IsUsed_OrRefusedWithTheReason(string json, string? expected)
    {
        File.WriteAllText(Path.Combine(_root, "sqlcompanion.json"), json);
        var (ok, problem) = Get(new RuleConfigurationFiles(null), Path.Combine("deploy", "a.sql"));

        Assert.Equal(expected is null, ok);
        if (expected is not null)
        {
            Assert.Contains(expected, problem, StringComparison.Ordinal);
            Assert.Contains("sqlcompanion.json", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ExplicitFile_ReplacesTheProjectFile_AndMustExist()
    {
        File.WriteAllText(Path.Combine(_root, "sqlcompanion.json"), "{");
        var strict = Path.Combine(_root, "strict.json");
        File.WriteAllText(strict, "{}");

        Assert.True(Get(new RuleConfigurationFiles(strict), "a.sql").Ok);
        Assert.False(Get(new RuleConfigurationFiles(Path.Combine(_root, "missing.json")), "a.sql").Ok);
    }

    private (bool Ok, string? Problem) Get(RuleConfigurationFiles files, string script) =>
        (files.TryGetFor(Path.Combine(_root, script), out _, out var problem), problem);
}
