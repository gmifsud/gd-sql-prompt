using System.Collections.Immutable;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Analysis;

/// <summary>
/// ANA-001 seed: reports lexical diagnostics. Always on: rule configuration (ANA-007) does not apply to them.
/// </summary>
public sealed class SyntaxDiagnosticService : IDiagnosticService
{
    public ValueTask<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(DocumentSnapshot document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(SyntaxTree.ParseShared(document.Text).Lex.Diagnostics);
    }
}
