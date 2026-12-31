using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using SqlCompanion.Engine.Analysis;

namespace SqlCompanion.Engine.Tests;

/// <summary>ANA-007: rule severities from a personal file and a project file.</summary>
public sealed class RuleConfigurationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sqlc-rules-").FullName;
    private readonly ManualTime _time = new();
    private readonly List<string> _log = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void EveryRuleOfAConfigurableServiceIsListed()
    {
        var ids = new[] { typeof(ResolutionDiagnosticIds), typeof(QueryRiskDiagnosticIds), typeof(SuppressionDiagnosticIds), typeof(UnusedDeclarationDiagnosticIds), typeof(PerformanceDiagnosticIds) }
            .SelectMany(t => t.GetFields().Select(f => (string)f.GetRawConstantValue()!));
        Assert.Equal(ids.Order(StringComparer.Ordinal), RuleConfiguration.ConfigurableRules.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("error", DiagnosticSeverity.Error)]
    [InlineData("Warning", DiagnosticSeverity.Warning)]
    [InlineData("information", DiagnosticSeverity.Information)]
    [InlineData("hint", DiagnosticSeverity.Hint)]
    public void Severity_IsReplaced(string value, DiagnosticSeverity expected) =>
        Assert.Equal(expected, SeverityUnder(Parse($$"""{ "rules": { "sqlc0301": "{{value}}" } }""")));

    [Fact]
    public void Off_RemovesTheFinding_AndLeavesOtherRules()
    {
        var configuration = Parse("""
            {
                // comments and trailing commas are fine
                "rules": { "SQLC0301": "off", },
                "format": { "reserved": "for later sections" }
            }
            """);
        Assert.Null(SeverityUnder(configuration));
        Assert.Equal(DiagnosticSeverity.Warning, SeverityUnder(configuration, "SQLC0302"));
        Assert.Empty(configuration.Problems);
    }

    [Fact]
    public void MistakenEntries_AreReported_AndTheRestApplies()
    {
        var configuration = Parse("""{ "rules": { "SQLC0301": "error", "SQLC0999": "off", "SQLC0001": "off", "SQLC0302": "loud", "SQLC0303": 1 } }""");
        Assert.Equal(DiagnosticSeverity.Error, SeverityUnder(configuration));
        Assert.Equal(
            [
                "'SQLC0999' is not a configurable rule",
                "'SQLC0001' is not a configurable rule", // a syntax error stands whatever a file says
                "SQLC0302: use error, warning, information, hint or off",
                "SQLC0303: use error, warning, information, hint or off",
            ],
            configuration.Problems);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{ "rules": [] }""")]
    [InlineData("{")]
    public void MalformedFiles_Throw(string json) => Assert.ThrowsAny<JsonException>(() => Parse(json));

    [Fact]
    public void ProjectFile_OverridesThePersonalOne_RuleByRule()
    {
        var personal = Write("personal.json", """{ "rules": { "SQLC0301": "off", "SQLC0302": "hint" } }""");
        Write("project/sqlcompanion.json", """{ "rules": { "SQLC0301": "error" } }""");
        var settings = Settings(personal);

        var inProject = settings.For(UriOf("project/deploy/v1/a.sql"));
        Assert.Equal(DiagnosticSeverity.Error, SeverityUnder(inProject));
        Assert.Equal(DiagnosticSeverity.Hint, SeverityUnder(inProject, "SQLC0302"));
        Assert.Null(SeverityUnder(settings.For(UriOf("elsewhere/a.sql"))));
        Assert.Null(SeverityUnder(settings.For("ssms:buffer/1"))); // unsaved: the personal file
    }

    [Fact]
    public void NearestProjectFile_Wins()
    {
        Write("project/sqlcompanion.json", """{ "rules": { "SQLC0301": "error" } }""");
        Write("project/scratch/sqlcompanion.json", """{ "rules": { "SQLC0301": "off" } }""");
        Assert.Null(SeverityUnder(Settings(null).For(UriOf("project/scratch/a.sql"))));
    }

    [Fact]
    public void ChangesAndNewFiles_ApplyAfterTheRefreshInterval()
    {
        var settings = Settings(null);
        var uri = UriOf("project/a.sql");
        Assert.Equal(DiagnosticSeverity.Warning, SeverityUnder(settings.For(uri)));

        var file = Write("project/sqlcompanion.json", """{ "rules": { "SQLC0301": "error" } }""");
        _time.Advance(RuleSettings.RefreshInterval);
        Assert.Equal(DiagnosticSeverity.Error, SeverityUnder(settings.For(uri)));

        File.Delete(file);
        _time.Advance(RuleSettings.RefreshInterval);
        Assert.Equal(DiagnosticSeverity.Warning, SeverityUnder(settings.For(uri)));
    }

    [Fact]
    public void BrokenFile_FallsBackToTheDefaults_AndTheLogHasNoFolderNames()
    {
        Write("project/sqlcompanion.json", "{ \"rules\": ");
        Assert.Equal(DiagnosticSeverity.Warning, SeverityUnder(Settings(null).For(UriOf("project/a.sql"))));
        Assert.Contains("sqlcompanion.json could not be read", Assert.Single(_log), StringComparison.Ordinal);
        Assert.DoesNotContain(_root, _log[0], StringComparison.Ordinal);
    }

    private static RuleConfiguration Parse(string json) => RuleConfiguration.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    private static DiagnosticSeverity? SeverityUnder(RuleConfiguration configuration, string id = "SQLC0301")
    {
        ImmutableArray<Diagnostic> found = [new Diagnostic(id, DiagnosticSeverity.Warning, TextSpan.FromBounds(0, 1), "m")];
        return configuration.Apply(found, path: null) is [var only] ? only.Severity : null;
    }

    private RuleSettings Settings(string? personal) => new(personal, _log.Add, _time);

    private string Write(string relative, string json)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    private string UriOf(string relative) => new Uri(Path.Combine(_root, relative)).AbsoluteUri;

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddYears(50);

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
