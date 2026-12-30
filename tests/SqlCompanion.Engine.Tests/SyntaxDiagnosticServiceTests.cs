using CsCheck;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Tests;

/// <summary>ANA-001: a parenthesis is reported exactly when it has no partner, never because the parser stopped early.</summary>
public sealed class SyntaxDiagnosticServiceTests
{
    /// <summary><c>«</c> marks the parenthesis that is reported.</summary>
    [Theory]
    [InlineData("SELECT «1;")]
    [InlineData("SELECT «1; SELECT (2);")]
    [InlineData("SELECT «1\nGO\nSELECT 2)")]
    [InlineData("SELECT COUNT«* FROM dbo.T")]
    [InlineData("SELECT a FROM t WHERE a IN «1, 2\nSELECT b FROM u")]
    [InlineData("SELECT «ISNULL«a, 0;")]
    [InlineData("SELECT «MAX(a);")] // either was meant; the ) closes the nearest
    [InlineData("MERGE RANGE «5 ;")] // no statement the parser knows
    [InlineData("SELECT ')' + «'a' -- )\n;")]
    public void AnUnclosedParenthesis_IsReportedWhereItOpens(string marked)
    {
        var expected = marked.Select((c, i) => (c, i)).Where(p => p.c == '«').Select(p => p.i);

        var found = Get(marked.Replace('«', '('));

        Assert.All(found, d => Assert.Equal((SyntaxDiagnosticIds.ExpectedCloseParen, DiagnosticSeverity.Error, 1), (d.Id, d.Severity, d.Span.Length)));
        Assert.Equal(expected, found.Select(d => d.Span.Start));
    }

    /// <summary>Valid, though the parser's recovery for unfinished text ends each of these groups early.</summary>
    [Theory]
    [InlineData("CREATE FUNCTION dbo.F() RETURNS TABLE AS RETURN(WITH g(a, b) AS (SELECT 1, 2) SELECT a FROM g)")]
    [InlineData("CREATE EVENT SESSION s ON SERVER ADD EVENT sqlserver.rpc_completed(SET collect_statement=(1)\n WHERE ([sqlserver].[x]=(1)))")]
    [InlineData("WAITFOR (RECEIVE TOP (1) @m = message_body\n FROM dbo.Q), TIMEOUT 5000;")]
    public void AGroupTheParserLeavesEarly_IsNotReported(string sql)
    {
        Assert.NotEmpty(SyntaxTree.Parse(sql).Diagnostics);
        Assert.Empty(Get(sql));
    }

    /// <summary>A quote or comment without an end changes what all the text around it means, so its parentheses say nothing.</summary>
    [Theory]
    [InlineData("SELECT f('abc", SyntaxDiagnosticIds.UnterminatedString)]
    [InlineData("SELECT f(1, [abc", SyntaxDiagnosticIds.UnterminatedQuotedIdentifier)]
    [InlineData("SELECT f(1 /* )", SyntaxDiagnosticIds.UnterminatedComment)]
    [InlineData("SELECT 'a; SELECT '(' ; SELECT 1", SyntaxDiagnosticIds.UnterminatedString)]
    public void WhileAQuoteIsOpen_OnlyThatIsReported(string sql, string id) => Assert.Equal(id, Assert.Single(Get(sql)).Id);

    [Fact]
    public void Errors_AreInTheOrderOfTheText() =>
        Assert.Equal(
            [SyntaxDiagnosticIds.ExpectedCloseParen, SyntaxDiagnosticIds.UnexpectedCharacter, SyntaxDiagnosticIds.ExpectedCloseParen],
            Get("SELECT (1; SELECT “; SELECT (2").Select(d => d.Id));

    /// <summary>As many errors as parentheses are left open, whatever stands between them.</summary>
    [Fact]
    public void AnyText_HasOneErrorPerOpenParenthesis() =>
        Gen.OneOfConst("(", ")", ";", "\nGO\n", " SELECT ", " FROM t ", " a ", ",", "')'", "/*(*/", "\n", " WITH c AS ").List[0, 40].Sample(parts =>
        {
            var open = 0;
            var expected = 0;
            foreach (var part in parts.Append(";"))
            {
                switch (part)
                {
                    case "(":
                        open++;
                        break;
                    case ")":
                        open = Math.Max(0, open - 1);
                        break;
                    case ";" or "\nGO\n":
                        expected += open;
                        open = 0;
                        break;
                }
            }

            return Get(string.Concat(parts)).Length == expected;
        });

    private static System.Collections.Immutable.ImmutableArray<Diagnostic> Get(string sql) =>
        new SyntaxDiagnosticService().GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, sql), CancellationToken.None).AsTask().GetAwaiter().GetResult();
}
