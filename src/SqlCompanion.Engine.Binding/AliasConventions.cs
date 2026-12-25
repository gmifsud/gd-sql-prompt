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
    public static readonly TimeSpan RefreshInterval = WatchedSettingsFile<AliasConventions>.RefreshInterval;

    private readonly WatchedSettingsFile<AliasConventions> _file;

    public AliasSettings(string path, Action<string>? log = null, TimeProvider? time = null) =>
        _file = new WatchedSettingsFile<AliasConventions>(path, "Aliases", AliasConventions.Default, stream =>
            AliasConventions.From(JsonSerializer.Deserialize(stream, AliasJsonContext.Default.AliasFile) ?? new AliasFile(null, null, null, null, null)), log, time);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "aliases.json");

    public AliasConventions Current => _file.Current;
}

/// <summary>
/// A per-user JSON settings file re-read when its time stamp changes, checked at most every <see cref="RefreshInterval"/>:
/// missing means <c>defaults</c>; a broken file is logged by file name (never its contents) and <c>broken</c> is used, by
/// default also the defaults.
/// </summary>
internal sealed class WatchedSettingsFile<T>
    where T : class
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly string _path;
    private readonly string _area;
    private readonly T _defaults;
    private readonly T _broken;
    private readonly Func<Stream, T> _read;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private T _current;
    private DateTime? _stamp = DateTime.MinValue; // null: could not be opened, try again
    private bool _retrying;
    private DateTimeOffset _checked = DateTimeOffset.MinValue;

    /// <param name="path">The file.</param>
    /// <param name="area">Prefix of the log messages (<c>Aliases</c>).</param>
    /// <param name="defaults">The value while the file is missing.</param>
    /// <param name="read">Parses the file; throws <see cref="JsonException"/> when it is malformed.</param>
    /// <param name="log">Name-free messages.</param>
    /// <param name="time">Clock for the refresh interval.</param>
    /// <param name="broken">The value while the file is broken; null for <paramref name="defaults"/>.</param>
    public WatchedSettingsFile(string path, string area, T defaults, Func<Stream, T> read, Action<string>? log, TimeProvider? time, T? broken = null)
    {
        _path = path;
        _area = area;
        _defaults = defaults;
        _broken = broken ?? defaults;
        _current = defaults;
        _read = read;
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
    }

    public T Current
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
                var stamp = Stamp();
                if (stamp != _stamp || stamp is null)
                {
                    _stamp = stamp;
                    _current = stamp == DateTime.MinValue ? _defaults : Read();
                }

                return _current;
            }
        }
    }

    /// <summary>When it was written; the earliest date when it is missing, null when that cannot be told.</summary>
    private DateTime? Stamp()
    {
        try
        {
            File.GetAttributes(_path); // File.Exists also says no when access is denied
            return File.GetLastWriteTimeUtc(_path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return DateTime.MinValue;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private T Read()
    {
        var name = Path.GetFileName(_path);
        try
        {
            using var stream = File.OpenRead(_path);
            var value = _read(stream);
            _retrying = false;
            _log($"{_area}: {name} loaded.");
            return value;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            var canRetry = exception is not JsonException;
            if (!(canRetry && _retrying)) // once, not every two seconds
            {
                _log($"{_area}: {name} could not be read ({exception.GetType().Name}); {(ReferenceEquals(_broken, _defaults) ? "defaults used" : "turned off until it is fixed")}.");
            }

            // Malformed stays so until the file changes; a file that could not be opened (being saved) is tried again.
            _retrying = canRetry;
            _stamp = canRetry ? null : _stamp;
            return _broken;
        }
    }
}

internal sealed record AliasFile(bool? Enabled, AliasStyle? Style, bool? UseAs, Dictionary<string, string>? Aliases, IReadOnlyList<string>? Exclude);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AliasFile))]
internal sealed partial class AliasJsonContext : JsonSerializerContext;
