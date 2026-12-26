using System.Text.Json;
using System.Text.Json.Serialization;
using SqlCompanion.Engine.Binding;

namespace SqlCompanion.History;

/// <summary>What is kept, and for how long; beyond a limit the oldest versions go first.</summary>
/// <param name="Enabled">Record new versions. Off keeps what is already stored until it is deleted or expires.</param>
/// <param name="Days">Versions older than this are deleted.</param>
/// <param name="MaxMegabytes">Stored size of all versions together.</param>
public sealed record HistoryOptions(bool Enabled, int Days, int MaxMegabytes)
{
    public static HistoryOptions Default { get; } = new(true, 90, 200);
}

/// <summary>
/// <c>%APPDATA%\SqlCompanion\history.json</c>, re-read when it changes: <c>{ "enabled": true, "days": 90, "maxMegabytes": 200 }</c>.
/// Missing means the defaults. A broken file turns recording off rather than on: it may be the one that said so.
/// </summary>
public sealed class HistorySettings
{
    private readonly WatchedSettingsFile<HistoryOptions> _file;

    public HistorySettings(string path, Action<string>? log = null, TimeProvider? time = null) =>
        _file = new WatchedSettingsFile<HistoryOptions>(path, "History", HistoryOptions.Default, Read, log, time, HistoryOptions.Default with { Enabled = false });

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "history.json");

    public HistoryOptions Current => _file.Current;

    private static HistoryOptions Read(Stream stream)
    {
        var file = JsonSerializer.Deserialize(stream, HistoryJsonContext.Default.HistoryFile) ?? new HistoryFile(null, null, null);
        return file is { Days: < 1 } or { MaxMegabytes: < 1 }
            ? throw new JsonException("A limit must be at least 1.")
            : new HistoryOptions(
                file.Enabled ?? HistoryOptions.Default.Enabled,
                Math.Min(file.Days ?? HistoryOptions.Default.Days, 36_500),
                file.MaxMegabytes ?? HistoryOptions.Default.MaxMegabytes);
    }
}

internal sealed record HistoryFile(bool? Enabled, int? Days, int? MaxMegabytes);

internal sealed record StoredDocument(string Title, string? Path);

internal sealed record StoredConnection(string Server, string? Database);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(HistoryFile))]
[JsonSerializable(typeof(StoredDocument))]
[JsonSerializable(typeof(StoredConnection))]
internal sealed partial class HistoryJsonContext : JsonSerializerContext;
