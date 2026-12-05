using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// CMP-011: which completions this user chooses, kept on this machine only, to order items within a relevance tier.
/// Each choice adds 1 to the item's score; scores halve every <see cref="HalfLife"/>, so recent habits win over old ones
/// (frecency). Items are keyed by kind and label, case-insensitively — not by server or database.
/// </summary>
/// <remarks>
/// The file holds the labels chosen (object, column and variable names), so it is written to the local profile and its
/// contents are never logged. When <c>enabled</c> returns false nothing is recorded and no score applies; what was kept
/// stays on disk until the file is deleted.
/// </remarks>
public sealed class UsageHistory
{
    /// <summary>Entries kept; the least used are dropped beyond it.</summary>
    public const int Capacity = 2000;

    /// <summary>Labels longer than this are not recorded.</summary>
    public const int MaxLabelLength = 512;

    public static readonly TimeSpan HalfLife = TimeSpan.FromDays(14);

    private readonly string? _path;
    private readonly Func<bool> _enabled;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<(CompletionItemKind Kind, string Label), Entry> _entries = new(KeyComparer.Instance);
    private bool _loaded;
    private bool _saveFailed;

    /// <param name="path">The file it persists to; null keeps it in memory.</param>
    /// <param name="enabled">Read on each use (the setting can change while the engine runs); null is always on.</param>
    /// <param name="log">Name-free messages.</param>
    /// <param name="time">Clock for decay; the system clock when null.</param>
    public UsageHistory(string? path, Func<bool>? enabled = null, Action<string>? log = null, TimeProvider? time = null)
    {
        _path = path;
        _enabled = enabled ?? (() => true);
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
    }

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlCompanion", "usage.json");

    public bool IsEnabled => _enabled();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                EnsureLoaded();
                return _entries.Count;
            }
        }
    }

    /// <summary>Notes that the user chose the item; ignored while disabled.</summary>
    public void Record(CompletionItemKind kind, string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (label.Length is 0 or > MaxLabelLength || !_enabled())
        {
            return;
        }

        lock (_gate)
        {
            EnsureLoaded();
            var now = _time.GetUtcNow();
            var key = (kind, label);
            var score = _entries.TryGetValue(key, out var entry) ? entry.ScoreAt(now) : 0;
            _entries[key] = new Entry(score + 1, now);
            if (_entries.Count > Capacity + (Capacity / 10))
            {
                Trim(now);
            }

            Save();
        }
    }

    /// <summary>The item's decayed score now; 0 when never chosen or while disabled.</summary>
    public double ScoreOf(CompletionItemKind kind, string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (!_enabled())
        {
            return 0;
        }

        lock (_gate)
        {
            EnsureLoaded();
            return _entries.TryGetValue((kind, label), out var entry) ? entry.ScoreAt(_time.GetUtcNow()) : 0;
        }
    }

    /// <summary>Scores for <paramref name="items"/>, index for index; null while disabled or when nothing is recorded.</summary>
    internal double[]? ScoresOf(ImmutableArray<CompletionItem> items)
    {
        if (!_enabled())
        {
            return null;
        }

        lock (_gate)
        {
            EnsureLoaded();
            if (_entries.Count == 0)
            {
                return null;
            }

            var now = _time.GetUtcNow();
            var scores = new double[items.Length];
            for (var i = 0; i < items.Length; i++)
            {
                scores[i] = _entries.TryGetValue((items[i].Kind, items[i].Label), out var entry) ? entry.ScoreAt(now) : 0;
            }

            return scores;
        }
    }

    private void Trim(DateTimeOffset now)
    {
        foreach (var key in _entries.OrderBy(e => e.Value.ScoreAt(now)).Take(_entries.Count - Capacity).Select(e => e.Key).ToList())
        {
            _entries.Remove(key);
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        if (_path is null || !File.Exists(_path))
        {
            return;
        }

        try
        {
            using var stream = File.OpenRead(_path);
            var file = JsonSerializer.Deserialize(stream, UsageJsonContext.Default.UsageFile);
            foreach (var stored in file?.Entries ?? [])
            {
                if (stored.Label is { Length: > 0 and <= MaxLabelLength } label && double.IsFinite(stored.Score) && stored.Score > 0)
                {
                    _entries[(stored.Kind, label)] = new Entry(stored.Score, stored.Used);
                }
            }

            _log($"Ranking: usage history loaded ({_entries.Count} entries).");
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            _entries.Clear();
            _log($"Ranking: usage history could not be read ({exception.GetType().Name}); starting empty.");
        }
    }

    /// <summary>Written whole after each choice (choices come at typing pace); a temporary file replaces it atomically.</summary>
    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        var temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var file = new UsageFile(1, [.. _entries.Select(e => new StoredUsage(e.Key.Kind, e.Key.Label, e.Value.Score, e.Value.Used))]);
            using (var stream = File.Create(temporary))
            {
                JsonSerializer.Serialize(stream, file, UsageJsonContext.Default.UsageFile);
            }

            File.Move(temporary, _path, overwrite: true);
            _saveFailed = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!_saveFailed)
            {
                _saveFailed = true;
                _log($"Ranking: usage history could not be saved ({exception.GetType().Name}).");
            }
        }
    }

    private readonly record struct Entry(double Score, DateTimeOffset Used)
    {
        public double ScoreAt(DateTimeOffset now) =>
            now <= Used ? Score : Score * Math.Pow(0.5, (now - Used).TotalDays / HalfLife.TotalDays);
    }

    private sealed class KeyComparer : IEqualityComparer<(CompletionItemKind Kind, string Label)>
    {
        public static readonly KeyComparer Instance = new();

        public bool Equals((CompletionItemKind Kind, string Label) x, (CompletionItemKind Kind, string Label) y) =>
            x.Kind == y.Kind && StringComparer.OrdinalIgnoreCase.Equals(x.Label, y.Label);

        public int GetHashCode((CompletionItemKind Kind, string Label) obj) =>
            HashCode.Combine(obj.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Label));
    }
}

/// <summary>CMP-011: <c>ranking.json</c> — whether usage history is kept and applied. Re-read when it changes.</summary>
public sealed class RankingSettings
{
    private readonly WatchedSettingsFile<RankingFile> _file;

    public RankingSettings(string path, Action<string>? log = null, TimeProvider? time = null) =>
        _file = new WatchedSettingsFile<RankingFile>(path, "Ranking", new RankingFile(null), stream =>
            JsonSerializer.Deserialize(stream, RankingJsonContext.Default.RankingFile) ?? new RankingFile(null), log, time);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "ranking.json");

    /// <summary>On unless the file sets <c>"usageHistory": false</c>.</summary>
    public bool UsageHistory => _file.Current.UsageHistory ?? true;
}

internal sealed record RankingFile(bool? UsageHistory);

internal sealed record UsageFile(int Version, IReadOnlyList<StoredUsage>? Entries);

internal sealed record StoredUsage(CompletionItemKind Kind, string? Label, double Score, DateTimeOffset Used);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(RankingFile))]
internal sealed partial class RankingJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(UsageFile))]
internal sealed partial class UsageJsonContext : JsonSerializerContext;
