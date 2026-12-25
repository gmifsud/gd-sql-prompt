using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SqlCompanion.Engine.Binding;

namespace SqlCompanion.History;

/// <summary>The server, database and login of a query window, as used to connect.</summary>
public sealed record HistoryConnection(string Server, string Database, string Login = "");

/// <summary>
/// HIS-007: whether history is recorded, for which connections, and how long it is kept. Recording stops when the file
/// cannot be understood: falling back to defaults, as other settings do, would drop the exclusions unnoticed.
/// </summary>
public sealed class HistorySettings
{
    public const int DefaultKeepDays = 90;
    public const int DefaultMaxMegabytes = 200;

    /// <summary>A century; more is as good as for ever, and dates run out.</summary>
    private const int MaxKeepDays = 36_500;

    private readonly ImmutableArray<Exclusion> _exclusions;

    private HistorySettings(string? offReason, int keepDays, int maxMegabytes, ImmutableArray<Exclusion> exclusions)
    {
        OffReason = offReason;
        KeepDays = keepDays;
        MaxMegabytes = maxMegabytes;
        _exclusions = exclusions;
    }

    public static HistorySettings Default { get; } = new(null, DefaultKeepDays, DefaultMaxMegabytes, []);

    /// <summary>For a file that cannot be used. Nothing expires meanwhile: it may ask for longer than the defaults.</summary>
    internal static HistorySettings Broken { get; } = new("history.json cannot be read", DefaultKeepDays, DefaultMaxMegabytes, []);

    /// <summary>Why nothing is recorded; null when history is on.</summary>
    public string? OffReason { get; }

    internal bool IsBroken => ReferenceEquals(this, Broken);

    public int KeepDays { get; }

    public int MaxMegabytes { get; }

    /// <summary>
    /// Whether a window on this connection may be recorded. With any exclusion set, a connection that is not fully
    /// known may not: it could be the excluded one.
    /// </summary>
    public bool Allows(HistoryConnection? connection)
    {
        if (OffReason is not null)
        {
            return false;
        }

        if (_exclusions.IsEmpty)
        {
            return true;
        }

        return connection is { Server.Length: > 0, Database.Length: > 0 }
            && !_exclusions.Any(e => e.Server.IsMatch(connection.Server) && e.Database.IsMatch(connection.Database));
    }

    /// <exception cref="JsonException">The file is malformed, has an unknown property, or a value that makes no sense.</exception>
    internal static HistorySettings Read(Stream stream)
    {
        var file = JsonSerializer.Deserialize(stream, HistoryJsonContext.Default.HistoryFile) ?? throw new JsonException("Empty settings.");
        var keepDays = file.KeepDays ?? DefaultKeepDays;
        var maxMegabytes = file.MaxMegabytes ?? DefaultMaxMegabytes;
        if (keepDays < 1 || maxMegabytes < 1)
        {
            throw new JsonException("keepDays and maxMegabytes must be at least 1.");
        }

        return new HistorySettings(
            file.Enabled ?? true ? null : "turned off in history.json",
            Math.Min(keepDays, MaxKeepDays),
            maxMegabytes,
            [.. (file.Exclude ?? []).Select(ToExclusion)]);
    }

    private static Exclusion ToExclusion(ExcludeEntry? entry)
    {
        if (entry is null || entry is { Server: null, Database: null } || entry.Server is "" || entry.Database is "")
        {
            throw new JsonException("An exclusion needs a server or a database.");
        }

        return new Exclusion(ToPattern(entry.Server ?? "*"), ToPattern(entry.Database ?? "*"));
    }

    private static Regex ToPattern(string pattern) => new(
        "^" + Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal) + @"\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking);

    private sealed record Exclusion(Regex Server, Regex Database);
}

/// <summary>The per-user settings file, <c>%APPDATA%\SqlCompanion\history.json</c>, re-read when it changes.</summary>
public sealed class HistorySettingsFile
{
    private readonly WatchedSettingsFile<HistorySettings> _file;

    public HistorySettingsFile(string path, Action<string>? log = null, TimeProvider? time = null) =>
        _file = new WatchedSettingsFile<HistorySettings>(path, "History", HistorySettings.Default, HistorySettings.Read, log, time, HistorySettings.Broken);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "history.json");

    public HistorySettings Current => _file.Current;
}

internal sealed record HistoryFile(bool? Enabled, int? KeepDays, int? MaxMegabytes, IReadOnlyList<ExcludeEntry?>? Exclude);

internal sealed record ExcludeEntry(string? Server, string? Database);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(HistoryFile))]
internal sealed partial class HistoryJsonContext : JsonSerializerContext;
