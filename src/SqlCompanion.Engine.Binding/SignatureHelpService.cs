using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlCompanion.Engine.Metadata;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// CMP-005 function assistance: the signature of the call around the caret and the argument being typed.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The call is found on tokens, scanning back from the caret: the innermost unclosed <c>(</c> whose preceding
/// name is a known function. Other parentheses (<c>IN (…)</c>, <c>(a + b)</c>) are stepped out of. The argument index
/// counts top-level commas, or <c>AS</c> / <c>USING</c> for <c>CAST</c>, <c>TRY_CAST</c>, <c>PARSE</c>.</item>
/// <item>Names: built-in functions first (131, with overloads for optional arguments), then the catalogue's scalar and
/// table-valued functions (one-part by SQL Server's rule, or schema-qualified), with parameter types and return type.</item>
/// <item>Procedures after <c>EXEC</c>: positional arguments by commas; a named argument (<c>@Name =</c>) selects its
/// parameter.</item>
/// <item>Overloads: the first with enough parameters for the argument index is active; a variadic one (<c>…</c>) keeps
/// its last parameter active.</item>
/// <item>Never inside strings or comments. Works on incomplete code.</item>
/// </list>
/// </remarks>
public sealed class SignatureHelpService(ICatalogueSource catalogues) : ISignatureHelpService
{
    private const string Variadic = "…";
    private const int MaxTokensBack = 4000;

    private static readonly Lazy<FrozenDictionary<string, BuiltInFunction>> BuiltIns = new(LoadBuiltIns);

    private static readonly FrozenSet<string> StatementStarts = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "SET", "DECLARE", "IF", "ELSE", "WHILE", "BEGIN", "END", "RETURN",
        "CREATE", "ALTER", "DROP", "EXEC", "EXECUTE", "WITH", "GO", "PRINT", "THROW", "RAISERROR", "TRUNCATE", "USE");

    /// <summary>Statement starts that cannot occur between a call's parenthesis and its arguments (<c>END</c> and
    /// <c>ELSE</c> can: <c>CASE … END</c>).</summary>
    private static readonly FrozenSet<string> FunctionStops = StatementStarts.Except(["END", "ELSE", "WITH"], StringComparer.OrdinalIgnoreCase).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public ValueTask<SignatureHelp?> GetSignatureHelpAsync(DocumentSnapshot document, int position, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var lex = SyntaxTree.ParseShared(document.Text).Lex;
        if (KeywordCompletionService.IsInsideOpaqueRegion(lex, position))
        {
            return ValueTask.FromResult<SignatureHelp?>(null);
        }

        var tokens = new TokenPrefix(lex.Tokens, TokenSearch.CountBefore(lex.Tokens, position));
        var catalogue = catalogues.GetCatalogue(document.Uri);
        return ValueTask.FromResult(FunctionCall(tokens, catalogue) ?? ProcedureCall(tokens, position, catalogue));
    }

    internal static FrozenDictionary<string, BuiltInFunction> BuiltInFunctions => BuiltIns.Value;

    // ───────────────────────────── functions ─────────────────────────────

    private static SignatureHelp? FunctionCall(TokenPrefix tokens, CatalogueSnapshot? catalogue)
    {
        var depth = 0;
        var commas = 0;
        var separators = new List<string>();
        for (var i = tokens.Count - 1; i >= 0 && i >= tokens.Count - MaxTokensBack; i--)
        {
            var token = tokens[i];
            switch (token.Kind)
            {
                case SyntaxKind.CloseParenToken:
                    depth++;
                    continue;
                case SyntaxKind.OpenParenToken when depth > 0:
                    depth--;
                    continue;
                case SyntaxKind.OpenParenToken:
                    if (Resolve(tokens, i, catalogue) is { } function)
                    {
                        var argument = function.Separators.Length > 0 ? separators.Count(s => function.Separators.Contains(s, StringComparer.OrdinalIgnoreCase)) : commas;
                        return Help(function.Signatures, argument);
                    }

                    commas = 0; // a grouping parenthesis: step out of it
                    separators.Clear();
                    continue;
                case SyntaxKind.SemicolonToken when depth == 0:
                    return null;
                case SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken when depth == 0 && FunctionStops.Contains(token.Text):
                    return null; // an earlier statement (or a subquery's select list): not this call
                case SyntaxKind.CommaToken when depth == 0:
                    commas++;
                    continue;
                case SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken when depth == 0:
                    separators.Add(token.Text);
                    continue;
            }
        }

        return null;
    }

    /// <summary>The function named before the parenthesis at <paramref name="open"/>, if it is one.</summary>
    private static Callable? Resolve(TokenPrefix tokens, int open, CatalogueSnapshot? catalogue)
    {
        var parts = NameBefore(tokens, open);
        if (parts.Count == 0)
        {
            return null;
        }

        if (parts.Count == 1 && BuiltIns.Value.TryGetValue(parts[0], out var builtIn))
        {
            return new Callable(builtIn.Signatures, builtIn.Separators);
        }

        var item = catalogue is null ? null : SchemaCompletionService.Lookup(catalogue, "name:" + string.Join('.', parts.Select(CompletionContextResolver.Normalize)));
        return item is { Kind: DbObjectKind.ScalarFunction or DbObjectKind.TableValuedFunction }
            ? new Callable([UserSignature(item, call: true)], [])
            : null;
    }

    /// <summary>The dotted name ending just before <paramref name="index"/>: <c>dbo.fn</c> → [dbo, fn].</summary>
    private static List<string> NameBefore(TokenPrefix tokens, int index)
    {
        var parts = new List<string>();
        var i = index - 1;
        while (i >= 0 && IsName(tokens[i]))
        {
            parts.Insert(0, tokens[i].Text);
            if (i - 1 >= 0 && tokens[i - 1].Kind == SyntaxKind.DotToken)
            {
                i -= 2;
                continue;
            }

            break;
        }

        return parts;
    }

    // ───────────────────────────── procedures ─────────────────────────────

    /// <summary><c>EXEC [@ret =] schema.proc arg, @name = arg, …</c> in the current statement, once past the name.</summary>
    private static SignatureHelp? ProcedureCall(TokenPrefix tokens, int position, CatalogueSnapshot? catalogue)
    {
        if (catalogue is null)
        {
            return null;
        }

        var exec = -1;
        for (var i = tokens.Count - 1; i >= 0 && i >= tokens.Count - MaxTokensBack; i--)
        {
            var token = tokens[i];
            if (token.Text.Equals("EXEC", StringComparison.OrdinalIgnoreCase) || token.Text.Equals("EXECUTE", StringComparison.OrdinalIgnoreCase))
            {
                exec = i;
                break;
            }

            if (token.Kind == SyntaxKind.SemicolonToken || IsStatementStart(token))
            {
                return null;
            }
        }

        var start = exec + 1;
        if (exec < 0 || start >= tokens.Count)
        {
            return null;
        }

        if (tokens[start].Kind == SyntaxKind.VariableToken && start + 1 < tokens.Count && tokens[start + 1].Kind == SyntaxKind.EqualsToken)
        {
            start += 2; // EXEC @status = dbo.proc …
        }

        var end = start;
        var parts = new List<string>();
        while (end < tokens.Count && IsName(tokens[end]))
        {
            parts.Add(CompletionContextResolver.Normalize(tokens[end].Text));
            end++;
            if (end < tokens.Count && tokens[end].Kind == SyntaxKind.DotToken)
            {
                end++;
                continue;
            }

            break;
        }

        // Nothing after the name and the caret touching it: the name is still being typed.
        if (parts.Count == 0 || end == tokens.Count && position <= tokens[end - 1].Span.End)
        {
            return null;
        }

        if (SchemaCompletionService.Lookup(catalogue, "name:" + string.Join('.', parts)) is not { Kind: DbObjectKind.Procedure } procedure)
        {
            return null;
        }

        var signature = UserSignature(procedure, call: false);
        if (signature.Parameters.Length == 0)
        {
            return new SignatureHelp([signature], 0, 0);
        }

        var commas = 0;
        var lastComma = end - 1;
        for (var i = end; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == SyntaxKind.CommaToken)
            {
                commas++;
                lastComma = i;
            }
        }

        var current = tokens.Count - lastComma > 2 ? (tokens[lastComma + 1], tokens[lastComma + 2]) : default;
        var active = commas;
        if (current is ({ Kind: SyntaxKind.VariableToken } name, { Kind: SyntaxKind.EqualsToken }))
        {
            var named = procedure.Parameters.OrderBy(p => p.Ordinal).ToList().FindIndex(p => string.Equals(p.Name, name.Text, StringComparison.OrdinalIgnoreCase));
            active = named >= 0 ? named : commas;
        }

        return active < signature.Parameters.Length ? new SignatureHelp([signature], 0, active) : null;
    }

    private static bool IsStatementStart(SyntaxToken token) =>
        token.Kind is SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken && StatementStarts.Contains(token.Text);

    // ───────────────────────────── signatures ─────────────────────────────

    private static SignatureHelp Help(ImmutableArray<SignatureInfo> signatures, int argument)
    {
        var active = 0;
        for (var i = 0; i < signatures.Length; i++)
        {
            var parameters = signatures[i].Parameters.Length;
            if (argument < parameters || IsVariadic(signatures[i]))
            {
                active = i;
                break;
            }

            active = i; // none fits: the longest (last) overload
        }

        var count = signatures[active].Parameters.Length;
        return new SignatureHelp(signatures, active, count == 0 ? 0 : Math.Min(argument, count - 1));
    }

    private static bool IsVariadic(SignatureInfo signature) =>
        signature.Parameters.Length > 0 && signature.Label.AsSpan(signature.Parameters[^1].Start, signature.Parameters[^1].Length).SequenceEqual(Variadic);

    /// <summary><c>dbo.Twice(@x int) → bigint</c>, or for a procedure <c>dbo.GetCustomer @Id int, @Name nvarchar(100) OUTPUT</c>.</summary>
    private static SignatureInfo UserSignature(DbObject item, bool call)
    {
        var label = new StringBuilder();
        label.Append(SchemaCompletionService.Quote(item.Schema)).Append('.').Append(SchemaCompletionService.Quote(item.Name)).Append(call ? "(" : " ");
        var parameters = ImmutableArray.CreateBuilder<SignatureParameter>();
        foreach (var (parameter, i) in item.Parameters.OrderBy(p => p.Ordinal).Select((p, i) => (p, i)))
        {
            if (i > 0)
            {
                label.Append(", ");
            }

            var text = $"{parameter.Name} {parameter.DataType}{(parameter.IsOutput ? " OUTPUT" : string.Empty)}";
            parameters.Add(new SignatureParameter(label.Length, text.Length, parameter.IsOutput ? "output parameter" : null));
            label.Append(text);
        }

        if (call)
        {
            label.Append(')');
            label.Append(item.Kind == DbObjectKind.TableValuedFunction ? " → table" : item.ReturnType is { } type ? " → " + type : string.Empty);
        }

        var kind = item.Kind switch
        {
            DbObjectKind.TableValuedFunction => "table-valued function",
            DbObjectKind.ScalarFunction => "scalar function",
            _ => "procedure",
        };
        return new SignatureInfo(label.ToString(), $"{item.Schema}.{item.Name} ({kind})", parameters.ToImmutable());
    }

    private static bool IsName(SyntaxToken token) =>
        token.Kind is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.KeywordToken;

    private static FrozenDictionary<string, BuiltInFunction> LoadBuiltIns()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SqlCompanion.BuiltInFunctions.json")
            ?? throw new InvalidOperationException("The built-in function catalogue is missing from the assembly.");
        var file = JsonSerializer.Deserialize(stream, FunctionJsonContext.Default.FunctionFile)!;
        return file.Functions.ToFrozenDictionary(f => f.Name, ToBuiltIn, StringComparer.OrdinalIgnoreCase);
    }

    private static BuiltInFunction ToBuiltIn(FunctionEntry entry)
    {
        var separators = entry.Separators ?? [];
        var signatures = entry.Signatures.Select(s => BuiltInSignature(entry, s, separators)).ToImmutableArray();
        return new BuiltInFunction(entry.Name, entry.Category, signatures, [.. separators]);
    }

    /// <summary><c>NAME(p1, p2) → returns</c>, <c>NAME(p1 AS p2 USING p3)</c> with separators, or the entry's own label.</summary>
    private static SignatureInfo BuiltInSignature(FunctionEntry entry, SignatureEntry signature, IReadOnlyList<string> separators)
    {
        var label = new StringBuilder(entry.Name).Append('(');
        var parameters = ImmutableArray.CreateBuilder<SignatureParameter>();
        for (var i = 0; i < signature.Parameters.Count; i++)
        {
            if (i > 0)
            {
                label.Append(separators.Count >= i ? $" {separators[i - 1]} " : ", ");
            }

            var parameter = signature.Parameters[i];
            parameters.Add(new SignatureParameter(label.Length, parameter.Name.Length, string.IsNullOrEmpty(parameter.Description) ? null : parameter.Description));
            label.Append(parameter.Name);
        }

        label.Append(')').Append(" → ").Append(signature.Returns);
        return new SignatureInfo(label.ToString(), entry.Description, parameters.ToImmutable());
    }

    /// <summary>The tokens before the caret, without copying them.</summary>
    private readonly record struct TokenPrefix(ImmutableArray<SyntaxToken> All, int Count)
    {
        public SyntaxToken this[int index] => All[index];
    }

    private sealed record Callable(ImmutableArray<SignatureInfo> Signatures, ImmutableArray<string> Separators);
}

/// <summary>A built-in function's overloads.</summary>
internal sealed record BuiltInFunction(string Name, string Category, ImmutableArray<SignatureInfo> Signatures, ImmutableArray<string> Separators);

internal sealed record FunctionFile(IReadOnlyList<FunctionEntry> Functions);

internal sealed record FunctionEntry(string Name, string Category, string Description, IReadOnlyList<SignatureEntry> Signatures, IReadOnlyList<string>? Separators);

internal sealed record SignatureEntry(IReadOnlyList<ParameterEntry> Parameters, string Returns);

internal sealed record ParameterEntry(string Name, string Description);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(FunctionFile))]
internal sealed partial class FunctionJsonContext : JsonSerializerContext;
