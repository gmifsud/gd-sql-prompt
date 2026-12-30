using CsCheck;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Tests;

/// <summary>ANA-001: a parenthesis is reported exactly when it has no partner, never because the parser stopped early.</summary>
public sealed class SyntaxDiagnosticServiceTests
{
    /// <summary><c>«</c> and <c>»</c> mark the parentheses that are reported.</summary>
    [Theory]
    [InlineData("SELECT «1;")]
    [InlineData("SELECT «1; SELECT (2);")]
    [InlineData("SELECT COUNT«* FROM dbo.T")]
    [InlineData("SELECT a FROM t WHERE a IN «1, 2\nSELECT b FROM u")]
    [InlineData("SELECT «ISNULL«a, 0;")]
    [InlineData("SELECT «MAX(a);")] // either was meant; the ) closes the nearest
    [InlineData("MERGE RANGE «5 ;")] // no statement the parser knows
    [InlineData("SELECT ')' + «'a' -- )\n;")]
    [InlineData("SELECT 1»")]
    [InlineData("SELECT MAX(a)» FROM t; SELECT (2);")]
    [InlineData("SELECT '(' + 'a'» -- (")]
    [InlineData("SELECT 1»» + (2)")]
    [InlineData("SELECT 1» + «2")] // as many of each, and still neither has a partner
    [InlineData("SELECT «1\nGO\nSELECT 2»")]
    [InlineData("SELECT «1; 2»")]
    public void AParenthesisWithoutAPartner_IsReportedWhereItStands(string marked)
    {
        var expected = marked.Select((c, i) => (Id: c == '«' ? SyntaxDiagnosticIds.ExpectedCloseParen : SyntaxDiagnosticIds.UnexpectedCloseParen, c, i))
            .Where(p => p.c is '«' or '»').Select(p => (p.Id, DiagnosticSeverity.Error, new TextSpan(p.i, 1)));

        Assert.Equal(expected, Get(marked.Replace('«', '(').Replace('»', ')')).Select(d => (d.Id, d.Severity, d.Span)));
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
    [InlineData("SELECT 'a; SELECT ')' ; SELECT 1", SyntaxDiagnosticIds.UnterminatedString)]
    public void WhileAQuoteIsOpen_OnlyThatIsReported(string sql, string id) => Assert.Equal(id, Assert.Single(Get(sql)).Id);

    [Fact]
    public void Errors_AreInTheOrderOfTheText() =>
        Assert.Equal(
            [SyntaxDiagnosticIds.ExpectedCloseParen, SyntaxDiagnosticIds.UnexpectedCharacter, SyntaxDiagnosticIds.ExpectedCloseParen],
            Get("SELECT (1; SELECT “; SELECT (2").Select(d => d.Id));

    /// <summary>Against the plain definition: remove closed pairs until none is left; what remains has no partner.</summary>
    [Fact]
    public void AnyText_ReportsWhatIsLeftWhenAllPairsAreGone() =>
        Gen.OneOfConst("(", ")", ";", "\nGO\n", " SELECT ", " FROM t ", " a ", ",", "')'", "/*(*/", "\n", " WITH c AS ").List[0, 40].Sample(parts =>
        {
            var at = 0;
            var left = new List<(string Part, int At)>();
            foreach (var part in parts)
            {
                if (part is "(" or ")" or ";" or "\nGO\n")
                {
                    left.Add((part, at));
                }

                at += part.Length;
            }

            for (var i = 0; i + 1 < left.Count;)
            {
                if (left[i].Part == "(" && left[i + 1].Part == ")")
                {
                    left.RemoveRange(i, 2);
                    i = Math.Max(0, i - 1);
                }
                else
                {
                    i++;
                }
            }

            return Get(string.Concat(parts)).Select(d => (d.Id == SyntaxDiagnosticIds.ExpectedCloseParen ? "(" : ")", d.Span.Start))
                .SequenceEqual(left.Where(p => p.Part is "(" or ")"));
        });

    private static System.Collections.Immutable.ImmutableArray<Diagnostic> Get(string sql) =>
        new SyntaxDiagnosticService().GetDiagnosticsAsync(new DocumentSnapshot("file:///a.sql", 1, sql), CancellationToken.None).AsTask().GetAwaiter().GetResult();
}
