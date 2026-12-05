using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// CMP-008's "explicitly configured relationships": joins the database does not declare (no foreign key), read from
/// one JSON file and used like foreign keys:
/// <code>
/// { "relationships": [ { "database": "Shop", "from": "sales.Orders", "fromColumns": ["CustomerRef"],
///                       "to": "dbo.Customers", "toColumns": ["Id"], "name": "orders to customers" } ] }
/// </code>
/// <c>server</c> and <c>database</c> are optional filters. Names resolve against the catalogue (one-part names by SQL
/// Server's rule); entries whose objects or column counts do not match are ignored. The file is re-read when it changes,
/// checked at most every <see cref="RefreshInterval"/>; a broken file is reported to the log by name and ignored.
/// </summary>
public sealed class RelationshipLibrary
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly string _path;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private ImmutableArray<RelationshipEntry> _entries = [];
    private DateTime _stamp = DateTime.MinValue;
    private DateTimeOffset _checked = DateTimeOffset.MinValue;

    public RelationshipLibrary(string path, Action<string>? log = null, TimeProvider? time = null)
    {
        _path = path;
        _log = log ?? (_ => { });
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The per-user default: <c>%APPDATA%\SqlCompanion\relationships.json</c>.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SqlCompanion", "relationships.json");

    /// <summary>The configured relationships that apply to <paramref name="catalogue"/>, as foreign keys.</summary>
    public IReadOnlyList<DbForeignKey> For(CatalogueSnapshot catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        var keys = new List<DbForeignKey>();
        foreach (var entry in Entries())
        {
            if (!Applies(entry.Server, catalogue.Connection.Server) || !Applies(entry.Database, catalogue.Connection.Database)
                || Resolve(catalogue, entry.From) is not { } from || Resolve(catalogue, entry.To) is not { } to
                || entry.FromColumns is not { Count: > 0 } fromColumns || entry.ToColumns is not { Count: > 0 } toColumns || fromColumns.Count != toColumns.Count)
            {
                continue;
            }

            keys.Add(new DbForeignKey(entry.Name ?? "configured relationship", from.ObjectId, to.ObjectId, [.. fromColumns], [.. toColumns]));
        }

        return keys;
    }

    private ImmutableArray<RelationshipEntry> Entries()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (now - _checked < RefreshInterval)
            {
                return _entries;
            }

            _checked = now;
            var stamp = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : DateTime.MinValue;
            if (stamp == _stamp)
            {
                return _entries;
            }

            _stamp = stamp;
            _entries = stamp == DateTime.MinValue ? [] : Read();
            return _entries;
        }
    }

    private ImmutableArray<RelationshipEntry> Read()
    {
        var name = Path.GetFileName(_path);
        try
        {
            using var stream = File.OpenRead(_path);
            var file = JsonSerializer.Deserialize(stream, RelationshipJsonContext.Default.RelationshipFile);
            var entries = file?.Relationships ?? [];
            _log($"Relationships: {name}: {entries.Count} loaded.");
            return [.. entries];
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            _log($"Relationships: {name} could not be read ({exception.GetType().Name}); ignored.");
            return [];
        }
    }

    private static bool Applies(string? filter, string actual) =>
        string.IsNullOrEmpty(filter) || string.Equals(filter, actual, StringComparison.OrdinalIgnoreCase);

    private static DbObject? Resolve(CatalogueSnapshot catalogue, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var parts = name.Split('.').Select(CompletionContextResolver.Normalize).ToList();
        return SchemaCompletionService.Lookup(catalogue, "name:" + string.Join('.', parts));
    }
}

internal sealed record RelationshipFile(IReadOnlyList<RelationshipEntry>? Relationships);

internal sealed record RelationshipEntry(
    string? Server, string? Database, string? From, IReadOnlyList<string>? FromColumns, string? To, IReadOnlyList<string>? ToColumns, string? Name);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(RelationshipFile))]
internal sealed partial class RelationshipJsonContext : JsonSerializerContext;
