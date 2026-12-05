using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlCompanion.Engine.Snippets;

/// <summary>A snippet: an abbreviation that expands into a template (SNP-001–004).</summary>
/// <param name="Shortcut">What is typed, e.g. <c>ssf</c>. Unique, case-insensitive.</param>
/// <param name="Title">One line shown beside the shortcut.</param>
/// <param name="Description">What it is for.</param>
/// <param name="Category">Groups snippets (Query, Definition, …).</param>
/// <param name="Body">The template in <see cref="SnippetSyntax"/>, lines separated by <c>\n</c>.</param>
/// <param name="Source"><c>built-in</c> or the custom file it came from.</param>
public sealed record Snippet(string Shortcut, string Title, string Description, string Category, string Body, string Source);

/// <summary>
/// Built-in snippets merged with custom ones (SNP-002): every <c>*.json</c> file in the custom directories, in the
/// built-in format (<c>{"snippets": [{"shortcut", "title", "description", "category", "body"}]}</c>, <c>body</c> a
/// string or an array of lines). A custom snippet replaces a built-in with the same shortcut; a later file wins over an
/// earlier one (ordinal file-name order). Invalid files and entries are skipped and reported to the log by file name.
/// Files are re-read when they change, checked at most every <see cref="RefreshInterval"/>.
/// </summary>
public sealed class SnippetLibrary
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private static readonly Lazy<ImmutableArray<Snippet>> BuiltIns = new(LoadBuiltIns);

    private readonly IReadOnlyList<string> _directories;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private ImmutableArray<Snippet> _snippets = [];
    private string _fingerprint = "\u0000"; // never a real fingerprint: the first read always loads
    private DateTimeOffset _checked = DateTimeOffset.MinValue;

    /// <param name="directories">Custom snippet directories; missing ones are fine.</param>
    /// <param name="log">Diagnostics sink: file names and counts only.</param>
    /// <param name="time">Clock (tests).</param>
    public SnippetLibrary(IReadOnlyList<string> directories, Action<string>? log = null, TimeProvider? time = null)
    {
        _directories = directories ?? [];
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The per-user default: <c>%APPDATA%\SqlCompanion\snippets</c> (roams with the profile).</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "snippets");

    /// <summary>The current snippets, built-ins replaced by custom ones with the same shortcut.</summary>
    public ImmutableArray<Snippet> Snippets
    {
        get
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                if (now - _checked >= RefreshInterval)
                {
                    _checked = now;
                    var files = CustomFiles();
                    var fingerprint = string.Join("|", files.Select(f => $"{f}:{File.GetLastWriteTimeUtc(f).Ticks}"));
                    if (fingerprint != _fingerprint)
                    {
                        _fingerprint = fingerprint;
                        _snippets = Merge(BuiltIns.Value, files.SelectMany(ReadFile));
                    }
                }

                return _snippets;
            }
        }
    }

    /// <summary>Snippets whose shortcut starts with <paramref name="prefix"/> (all when empty), case-insensitively.</summary>
    public IEnumerable<Snippet> Matching(string prefix) =>
        Snippets.Where(s => s.Shortcut.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    internal static ImmutableArray<Snippet> BuiltInSnippets => BuiltIns.Value;

    private List<string> CustomFiles() =>
        [.. _directories.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "*.json")).Order(StringComparer.Ordinal)];

    private static ImmutableArray<Snippet> Merge(IEnumerable<Snippet> builtIns, IEnumerable<Snippet> custom)
    {
        var byShortcut = new Dictionary<string, Snippet>(StringComparer.OrdinalIgnoreCase);
        foreach (var snippet in builtIns.Concat(custom))
        {
            byShortcut[snippet.Shortcut] = snippet;
        }

        return [.. byShortcut.Values.OrderBy(s => s.Shortcut, StringComparer.OrdinalIgnoreCase)];
    }

    private List<Snippet> ReadFile(string path)
    {
        var name = Path.GetFileName(path);
        try
        {
            using var stream = File.OpenRead(path);
            var file = JsonSerializer.Deserialize(stream, SnippetJsonContext.Default.SnippetFile);
            var snippets = new List<Snippet>();
            var skipped = 0;
            foreach (var entry in file?.Snippets ?? [])
            {
                if (ToSnippet(entry, name) is { } snippet)
                {
                    snippets.Add(snippet);
                }
                else
                {
                    skipped++;
                }
            }

            _log($"Snippets: {name}: {snippets.Count} loaded{(skipped == 0 ? string.Empty : $", {skipped} skipped (missing shortcut or body, or a shortcut with spaces)")}.");
            return snippets;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            _log($"Snippets: {name} could not be read ({exception.GetType().Name}); skipped.");
            return [];
        }
    }

    private static Snippet? ToSnippet(SnippetEntry entry, string source)
    {
        var body = entry.Body switch
        {
            { ValueKind: JsonValueKind.String } text => text.GetString(),
            { ValueKind: JsonValueKind.Array } lines when lines.EnumerateArray().All(l => l.ValueKind == JsonValueKind.String) =>
                string.Join("\n", lines.EnumerateArray().Select(l => l.GetString())),
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(entry.Shortcut) || entry.Shortcut.Any(char.IsWhiteSpace) || string.IsNullOrEmpty(body))
        {
            return null;
        }

        return new Snippet(
            entry.Shortcut,
            entry.Title ?? entry.Shortcut,
            entry.Description ?? string.Empty,
            entry.Category ?? "Custom",
            body.Replace("\r\n", "\n", StringComparison.Ordinal),
            source);
    }

    private static ImmutableArray<Snippet> LoadBuiltIns()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SqlCompanion.BuiltInSnippets.json")
            ?? throw new InvalidOperationException("The built-in snippet library is missing from the assembly.");
        var file = JsonSerializer.Deserialize(stream, SnippetJsonContext.Default.SnippetFile)!;
        return [.. file.Snippets!.Select(e => ToSnippet(e, "built-in") ?? throw new InvalidOperationException($"Invalid built-in snippet '{e.Shortcut}'."))];
    }
}

internal sealed record SnippetFile(IReadOnlyList<SnippetEntry>? Snippets);

internal sealed record SnippetEntry(string? Shortcut, string? Title, string? Description, string? Category, JsonElement Body);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(SnippetFile))]
internal sealed partial class SnippetJsonContext : JsonSerializerContext;
