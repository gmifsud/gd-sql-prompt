using System.Collections.Immutable;
using System.Text.Json;
using CsCheck;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Tests;

/// <summary>ANA-010: what the rules mean, and changing one from the analysis panel.</summary>
public sealed class RuleCatalogueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sqlc-panel-").FullName;

    private string Personal => Path.Combine(_root, "profile", "rules.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void EveryRuleIsExplained_Once()
    {
        var ids = new[] { typeof(SyntaxDiagnosticIds), typeof(ResolutionDiagnosticIds), typeof(QueryRiskDiagnosticIds), typeof(SuppressionDiagnosticIds), typeof(UnusedDeclarationDiagnosticIds), typeof(PerformanceDiagnosticIds) }
            .SelectMany(t => t.GetFields().Select(f => (string)f.GetRawConstantValue()!));
        Assert.Equal(ids.Order(StringComparer.Ordinal), RuleCatalogue.All.Select(r => r.Id));
        Assert.All(RuleCatalogue.All, r => Assert.True(r.Title.Length > 0 && !r.Title.EndsWith('.') && r.Rationale.EndsWith('.')));
    }

    [Theory]
    [InlineData("SELECT 'a", "SQLC0001")]
    [InlineData("SELECT 1 /* a", "SQLC0002")]
    [InlineData("SELECT [a", "SQLC0003")]
    [InlineData("SELECT (a", "SQLC0101")]
    [InlineData("SELECT a)", "SQLC0102")]
    [InlineData("SELECT ” FROM t", "SQLC0004")]
    [InlineData("DELETE FROM dbo.T;", "SQLC0301")]
    [InlineData("UPDATE dbo.T SET a = 1;", "SQLC0302")]
    [InlineData("SELECT 1 FROM t WHERE a = NULL", "SQLC0303")]
    [InlineData("DECLARE @a int;", "SQLC0501")]
    [InlineData("CREATE PROCEDURE p @a int AS SELECT 1;", "SQLC0502")]
    [InlineData("DECLARE @a int; SET @a = 1;", "SQLC0503")]
    [InlineData("SELECT 1 FROM t WHERE YEAR(x) = 2026;", "SQLC0601")]
    [InlineData("SELECT 1 FROM t WHERE x LIKE '%a';", "SQLC0602")]
    public async Task TheDefaultSeverity_IsTheOneReported(string sql, string id)
    {
        var service = new CompositeDiagnosticService(new SyntaxDiagnosticService(), new QueryRiskDiagnosticService(), new UnusedDeclarationDiagnosticService(), new PerformanceDiagnosticService());
        var found = Assert.Single(await service.GetDiagnosticsAsync(new DocumentSnapshot("a.sql", 1, sql), TestContext.Current.CancellationToken));
        Assert.Equal((id, RuleCatalogue.All.Single(r => r.Id == id).DefaultSeverity), (found.Id, found.Severity));
    }

    [Theory]
    [InlineData("""{ "rules": { "SQLC0301": "error" } }""", """{ "rules": { "SQLC0301": "off" } }""")]
    [InlineData("""{ "rules": { "sqlc0301" : "error", } }""", """{ "rules": { "sqlc0301" : "off", } }""")]
    [InlineData("""{ "rules": { "SQLC0302": "hint" } }""", """{ "rules": { "SQLC0301": "off", "SQLC0302": "hint" } }""")]
    [InlineData("""{ "rules": {} }""", """{ "rules": { "SQLC0301": "off" } }""")]
    [InlineData("""{ "rules": { } }""", """{ "rules": { "SQLC0301": "off" } }""")]
    [InlineData("{}", """{ "rules": { "SQLC0301": "off" } }""")]
    [InlineData("""{"x":{"rules":{"SQLC0301":"error"}}}""", """{ "rules": { "SQLC0301": "off" },"x":{"rules":{"SQLC0301":"error"}}}""")] // only the top level counts
    [InlineData("""{ "rules": { "SQLC0301": "hint", "SQLC0301": "error" } }""", """{ "rules": { "SQLC0301": "hint", "SQLC0301": "off" } }""")] // the last one counts
    [InlineData("""{ "rules": { "SQLC0301": 7, "note": "é→" } }""", """{ "rules": { "SQLC0301": "off", "note": "é→" } }""")]
    public void OnlyTheEntryItselfChanges(string before, string after) => Assert.Equal(after, RuleConfiguration.Set(before, "SQLC0301", null));

    [Fact]
    public void CommentsAndLayoutStay()
    {
        const string Before = "{\r\n  // agreed with the team\r\n  \"rules\": {\r\n    /* noisy */ \"SQLC0302\": \"hint\", // staging\r\n  },\r\n}\r\n";
        Assert.Equal(
            "{\r\n  // agreed with the team\r\n  \"rules\": {\r\n    \"SQLC0301\": \"error\",\r\n    /* noisy */ \"SQLC0302\": \"hint\", // staging\r\n  },\r\n}\r\n",
            RuleConfiguration.Set(Before, "sqlc0301", DiagnosticSeverity.Error));
        Assert.Equal(Before.Replace("\"hint\"", "\"off\"", StringComparison.Ordinal), RuleConfiguration.Set(Before, "SQLC0302", null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  \n")]
    public void WithoutAFile_OneIsWritten(string? json)
    {
        var text = RuleConfiguration.Set(json, "SQLC0303", DiagnosticSeverity.Information);
        Assert.Equal("{\n  \"rules\": {\n    \"SQLC0303\": \"information\"\n  }\n}\n", text.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("{ \"rules\": ")]
    [InlineData("""{ "rules": [] }""")]
    [InlineData("[]")]
    public void ABrokenFile_IsNeverOverwritten(string json)
    {
        Assert.ThrowsAny<JsonException>(() => RuleConfiguration.Set(json, "SQLC0301", null));
        Write(json);
        Assert.Contains("mistake", new RuleSettings(Personal).Set("ssms:buffer/1", "SQLC0301", null), StringComparison.Ordinal);
        Assert.Equal(json, File.ReadAllText(Personal));
    }

    /// <summary>Whatever sequence of changes: each rule has its last severity, and the comments are all still there.</summary>
    [Fact]
    public void AnySequenceOfChanges_LeavesTheRestAlone()
    {
        string?[] files = [null, "{}", "{ /* c */ }", "{\n  // c\n  \"rules\": { /* c */ }\n}", "{ \"format\": { \"a\": [1, { }] }, // c\n \"rules\": { \"SQLC0301\": \"hint\", // c\n } }"];
        var rules = RuleConfiguration.ConfigurableRules.Order(StringComparer.Ordinal).ToArray();
        DiagnosticSeverity?[] severities = [null, DiagnosticSeverity.Error, DiagnosticSeverity.Warning, DiagnosticSeverity.Information, DiagnosticSeverity.Hint];
        Gen.Select(Gen.Int[0, files.Length - 1], Gen.Select(Gen.Int[0, rules.Length - 1], Gen.Int[0, severities.Length - 1]).Array[1, 12]).Sample((file, changes) =>
        {
            var text = files[file];
            var expected = new Dictionary<string, DiagnosticSeverity?>(StringComparer.Ordinal);
            foreach (var (rule, severity) in changes)
            {
                text = RuleConfiguration.Set(text, rules[rule], severities[severity]);
                expected[rules[rule]] = severities[severity];
            }

            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text!));
            var read = RuleConfiguration.Parse(stream);
            return read.Problems.IsEmpty
                && expected.All(e => read.TryGetSeverity(e.Key, out var severity) && severity == e.Value)
                && Comments(text) == Comments(files[file]);
        });

        static int Comments(string? text) => text is null ? 0 : text.Split("// c").Length + text.Split("/* c */").Length - 2;
    }

    [Fact]
    public void AChange_CountsAtOnce_AndSaysWhoDecides()
    {
        var settings = new RuleSettings(Personal);
        Assert.Equal((DiagnosticSeverity.Warning, RuleOrigin.Default), State(settings, "ssms:buffer/1"));

        Assert.Null(settings.Set("ssms:buffer/1", "SQLC0301", null)); // the folder did not exist either
        Assert.Equal((null, RuleOrigin.Personal), State(settings, "ssms:buffer/1"));
        Assert.Null(settings.Set("ssms:buffer/1", "SQLC0301", DiagnosticSeverity.Hint)); // within the two seconds a file is trusted for
        Assert.Equal((DiagnosticSeverity.Hint, RuleOrigin.Personal), State(settings, "ssms:buffer/1"));
        Assert.Equal(["rules.json"], Directory.GetFiles(Path.GetDirectoryName(Personal)!).Select(Path.GetFileName));
    }

    [Fact]
    public void WhereTheProjectDecides_NothingIsChanged()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        File.WriteAllText(Path.Combine(project, "sqlcompanion.json"), """{ "rules": { "SQLC0301": "error" } }""");
        var uri = new Uri(Path.Combine(project, "a.sql")).AbsoluteUri;
        var settings = new RuleSettings(Personal);

        Assert.Equal((DiagnosticSeverity.Error, RuleOrigin.Project), State(settings, uri));
        Assert.Contains("sqlcompanion.json", settings.Set(uri, "SQLC0301", null), StringComparison.Ordinal);
        Assert.False(File.Exists(Personal));
        Assert.Null(settings.Set(uri, "SQLC0302", null)); // the project says nothing about this one
    }

    [Fact]
    public void WhatCannotBeChanged_SaysWhy()
    {
        Assert.NotNull(new RuleSettings(personalPath: null).Set("ssms:buffer/1", "SQLC0301", null));
        Assert.NotNull(new RuleSettings(Personal).Set("ssms:buffer/1", "SQLC0001", null));
        Directory.CreateDirectory(Personal); // a folder where the file should be
        Assert.Contains("could not be written", new RuleSettings(Personal).Set("ssms:buffer/1", "SQLC0301", null), StringComparison.Ordinal);
    }

    private static (DiagnosticSeverity?, RuleOrigin) State(RuleSettings settings, string uri)
    {
        var state = settings.Describe(uri).Single(s => s.Rule.Id == "SQLC0301");
        return (state.Severity, state.Origin);
    }

    private void Write(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Personal)!);
        File.WriteAllText(Personal, json);
    }
}
