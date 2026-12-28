using System.Collections.Immutable;

namespace SqlCompanion.Engine.Formatting;

/// <summary><see cref="IFormattingService"/> over <see cref="SqlFormatter"/>: minimal edits, document or range (FMT-001).</summary>
/// <param name="profile">The style, asked for on every request so that a settings change applies to the next one.</param>
/// <param name="definedNames">Names as the document's database spells them, by token position; asked for only when the style
/// uses them. Null for none.</param>
public sealed class SqlFormattingService(Func<StyleProfile> profile, Func<DocumentSnapshot, CancellationToken, IReadOnlyDictionary<int, string>>? definedNames = null) : IFormattingService
{
    public SqlFormattingService(StyleProfile profile)
        : this(() => profile) => ArgumentNullException.ThrowIfNull(profile);

    public ValueTask<ImmutableArray<TextEdit>> FormatAsync(DocumentSnapshot document, TextSpan? range, FormattingOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var style = profile();
        var names = style.Identifiers == IdentifierCasing.AsDefined ? definedNames?.Invoke(document, cancellationToken) : null;
        style = options is null ? style : style with { IndentSize = Math.Max(1, options.TabSize), UseTabs = !options.InsertSpaces };
        return ValueTask.FromResult(SqlFormatter.ComputeEdits(document.Text, style, range, names));
    }
}
