using System.Text.Json;
using System.Text.Json.Serialization;
using SqlCompanion.Engine.Binding;

namespace SqlCompanion.Engine.Formatting;

/// <summary>
/// The per-user formatting settings file, <c>%APPDATA%\SqlCompanion\format.json</c>, re-read when it changes; missing
/// means <see cref="StyleProfile.Default"/>:
/// <code>
/// { "casing": { "keywords": "upper", "functions": "upper", "dataTypes": "lower", "identifiers": "preserve" } }
/// </code>
/// While the file has a mistake (an unknown setting or value included) nothing is re-cased: the defaults could re-case
/// what the user asked to keep.
/// </summary>
public sealed class FormatSettings(string path, Action<string>? log = null, TimeProvider? time = null)
{
    private static readonly StyleProfile NoCasing = StyleProfile.Default with
    {
        Keywords = KeywordCasing.Preserve,
        Functions = KeywordCasing.Preserve,
        DataTypes = KeywordCasing.Preserve,
    };

    private readonly WatchedSettingsFile<StyleProfile> _file = new(path, "Formatting", StyleProfile.Default, Read, log, time, NoCasing);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "format.json");

    public StyleProfile Current => _file.Current;

    private static StyleProfile Read(Stream stream)
    {
        var casing = JsonSerializer.Deserialize(stream, FormatJsonContext.Default.FormatFile)?.Casing;
        var defaults = StyleProfile.Default;
        return defaults with
        {
            Keywords = casing?.Keywords ?? defaults.Keywords,
            Functions = casing?.Functions ?? defaults.Functions,
            DataTypes = casing?.DataTypes ?? defaults.DataTypes,
            Identifiers = casing?.Identifiers ?? defaults.Identifiers,
        };
    }
}

internal sealed record FormatFile(CasingSection? Casing);

internal sealed record CasingSection(KeywordCasing? Keywords, KeywordCasing? Functions, KeywordCasing? DataTypes, IdentifierCasing? Identifiers);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    UseStringEnumConverter = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(FormatFile))]
internal sealed partial class FormatJsonContext : JsonSerializerContext;
