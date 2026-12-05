using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Binding;

/// <summary>How a generated alias is formed (CMP-007).</summary>
public enum AliasStyle
{
    /// <summary>The first letter of each word: <c>OrderLines</c>, <c>order_lines</c>, <c>[Order Lines]</c> → <c>ol</c>.</summary>
    Initials,

    /// <summary>The first letter only: <c>OrderLines</c> → <c>o</c>.</summary>
    FirstLetter,
}

/// <summary>
/// CMP-007: alias conventions — whether tables chosen in completion get an alias, how it is formed, whether <c>AS</c> is
/// written, fixed aliases for named objects and objects never aliased. Collisions are resolved by appending 2, 3, …
/// while the alias is a name already in scope or a reserved word. Lower case always.
/// </summary>
public sealed record AliasConventions
{
    public static readonly AliasConventions Default = new();

    /// <summary>Tables chosen after <c>FROM</c> / <c>JOIN</c> are inserted with an alias (join suggestions always have one).</summary>
    public bool Enabled { get; init; } = true;

    public AliasStyle Style { get; init; } = AliasStyle.Initials;

    /// <summary>Write <c>Orders AS o</c> rather than <c>Orders o</c>.</summary>
    public bool UseAs { get; init; } = true;

    /// <summary>Fixed aliases by <c>schema.name</c> or <c>name</c> (any schema), case-insensitive; brackets optional.</summary>
    public ImmutableDictionary<string, string> Aliases { get; init; } = ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    /// <summary>Objects never aliased on insertion, as <c>schema.name</c> or <c>name</c>.</summary>
    public ImmutableHashSet<string> Exclude { get; init; } = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);

    public bool IsExcluded(string? schema, string name) =>
        Exclude.Contains(name) || (schema is not null && Exclude.Contains(schema + "." + name));

    /// <summary><c>AS o</c> or <c>o</c>.</summary>
    public string Clause(string alias) => UseAs ? "AS " + alias : alias;

    /// <summary>The alias for <paramref name="name"/>: its fixed alias, else the style's; numbered while taken.</summary>
    public string Generate(string? schema, string name, ISet<string> used)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(used);
        var stem = Fixed(schema, name) ?? Stem(name, Style);
        var alias = stem;
        for (var n = 2; used.Contains(alias) || SyntaxFacts.ReservedKeywords.Contains(alias); n++)
        {
            alias = stem + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return SchemaCompletionService.Quote(alias);
    }

    private string? Fixed(string? schema, string name) =>
        (schema is not null && Aliases.TryGetValue(schema + "." + name, out var qualified) ? qualified : null)
        ?? (Aliases.TryGetValue(name, out var plain) ? plain : null);

    /// <summary>
    /// A word starts at the first letter, after a non-alphanumeric character (<c>_</c>, space, <c>#</c>) and at a
    /// lower-to-upper change; <c>ORDERS</c> is one word.
    /// </summary>
    internal static string Stem(string name, AliasStyle style)
    {
        var letters = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var character = name[i];
            if (!char.IsLetter(character))
            {
                continue;
            }

            var starts = letters.Length == 0 || !char.IsLetterOrDigit(name[i - 1]) || (char.IsUpper(character) && char.IsLower(name[i - 1]));
            if (starts)
            {
                letters.Append(char.ToLowerInvariant(character));
                if (style == AliasStyle.FirstLetter)
                {
                    break;
                }
            }
        }

        return letters.Length == 0 ? "t" : letters.ToString();
    }

    internal static AliasConventions From(AliasFile file) => new()
    {
        Enabled = file.Enabled ?? true,
        Style = file.Style ?? AliasStyle.Initials,
        UseAs = file.UseAs ?? true,
        Aliases = (file.Aliases ?? new Dictionary<string, string>())
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .ToImmutableDictionary(p => Unbracket(p.Key), p => p.Value.Trim(), StringComparer.OrdinalIgnoreCase),
        Exclude = (file.Exclude ?? []).Select(Unbracket).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
    };

    /// <summary><c>[dbo].[Order Lines]</c> → <c>dbo.Order Lines</c>, the form objects are matched in.</summary>
    private static string Unbracket(string name) =>
        string.Join('.', name.Split('.').Select(CompletionContextResolver.Normalize));
}

/// <summary>
/// The per-user alias settings file, <c>%APPDATA%\SqlCompanion\aliases.json</c>, re-read when it changes (checked at
/// most every <see cref="RefreshInterval"/>); missing means the defaults, a broken file is logged by name and ignored:
/// <code>
/// { "enabled": true, "style": "initials", "useAs": true,
///   "aliases": { "dbo.Customers": "cust", "OrderLines": "ol" }, "exclude": [ "dbo.Numbers" ] }
/// </code>
/// </summary>
public sealed class AliasSettings
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly string _path;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private AliasConventions _current = AliasConventions.Default;
    private DateTime _stamp = DateTime.MinValue;
    private DateTimeOffset _checked = DateTimeOffset.MinValue;

    public AliasSettings(string path, Action<string>? log = null, TimeProvider? time = null)
    {
        _path = path;
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
    }

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "aliases.json");

    public AliasConventions Current
    {
        get
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                if (now - _checked < RefreshInterval)
                {
                    return _current;
                }

                _checked = now;
                var stamp = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : DateTime.MinValue;
                if (stamp != _stamp)
                {
                    _stamp = stamp;
                    _current = stamp == DateTime.MinValue ? AliasConventions.Default : Read();
                }

                return _current;
            }
        }
    }

    private AliasConventions Read()
    {
        var name = Path.GetFileName(_path);
        try
        {
            using var stream = File.OpenRead(_path);
            var file = JsonSerializer.Deserialize(stream, AliasJsonContext.Default.AliasFile) ?? new AliasFile(null, null, null, null, null);
            _log($"Aliases: {name} loaded.");
            return AliasConventions.From(file);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            _log($"Aliases: {name} could not be read ({exception.GetType().Name}); defaults used.");
            return AliasConventions.Default;
        }
    }
}

internal sealed record AliasFile(bool? Enabled, AliasStyle? Style, bool? UseAs, Dictionary<string, string>? Aliases, IReadOnlyList<string>? Exclude);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AliasFile))]
internal sealed partial class AliasJsonContext : JsonSerializerContext;
