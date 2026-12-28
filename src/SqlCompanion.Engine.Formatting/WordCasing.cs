using System.Collections.Immutable;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Formatting;

/// <summary>The text every token of a document gets under a profile's casing policies (FMT-002).</summary>
internal static class WordCasing
{
    /// <param name="tree">The document.</param>
    /// <param name="profile">The policies.</param>
    /// <param name="definedNames">For <see cref="IdentifierCasing.AsDefined"/>: names as the database spells them, quoted as in
    /// the document, by token position. One that differs from its token by more than case is ignored.</param>
    /// <returns>By token index. Each differs from its token's text by case at most.</returns>
    public static ImmutableArray<string> Apply(SyntaxTree tree, StyleProfile profile, IReadOnlyDictionary<int, string>? definedNames)
    {
        ImmutableArray<SyntaxToken> tokens = [.. tree.Root.DescendantTokens()];
        var roles = WordClassifier.Classify(tree.Root, tokens);
        var words = ImmutableArray.CreateBuilder<string>(tokens.Length);
        for (var i = 0; i < tokens.Length; i++)
        {
            var text = tokens[i].Text;
            words.Add(roles[i] switch
            {
                WordRole.Keyword => Apply(profile.Keywords, text),
                WordRole.Function => Apply(profile.Functions, text),
                WordRole.DataType => Apply(profile.DataTypes, text),
                _ => profile.Identifiers == IdentifierCasing.AsDefined && definedNames is not null
                    && definedNames.TryGetValue(tokens[i].Position, out var name) && string.Equals(name, text, StringComparison.OrdinalIgnoreCase)
                        ? name
                        : text,
            });
        }

        return words.MoveToImmutable();
    }

    private static string Apply(KeywordCasing casing, string text) => casing switch
    {
        KeywordCasing.Upper => text.ToUpperInvariant(),
        KeywordCasing.Lower => text.ToLowerInvariant(),
        _ => text,
    };
}
