using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;

namespace SqlCompanion.Spikes.S1.Engine;

/// <summary>A query window in the history, with its newest version that matches the search (HIS-002).</summary>
public sealed class EngineHistoryEntry
{
    internal EngineHistoryEntry(JToken entry)
    {
        TabId = entry.Value<long>("tabId");
        VersionId = entry.Value<long>("versionId");
        Title = entry.Value<string>("title") ?? string.Empty;
        Path = entry.Value<string>("path");
        Server = entry.Value<string>("server");
        Database = entry.Value<string>("database");
        SavedAt = EngineHistoryVersion.Time(entry);
        IsClosed = entry.Value<bool>("isClosed");
        Versions = entry.Value<int>("versions");
        Summary = entry.Value<string>("summary") ?? string.Empty;
    }

    public long TabId { get; }

    public long VersionId { get; }

    public string Title { get; }

    public string? Path { get; }

    public string? Server { get; }

    public string? Database { get; }

    public DateTimeOffset SavedAt { get; }

    public bool IsClosed { get; }

    public int Versions { get; }

    public string Summary { get; }
}

/// <summary>One stored version of a query window.</summary>
public sealed class EngineHistoryVersion
{
    internal EngineHistoryVersion(JToken version)
    {
        VersionId = version.Value<long>("versionId");
        SavedAt = Time(version);
        Server = version.Value<string>("server");
        Database = version.Value<string>("database");
    }

    public long VersionId { get; }

    public DateTimeOffset SavedAt { get; }

    public string? Server { get; }

    public string? Database { get; }

    /// <summary>The JSON reader may already have turned the ISO 8601 text into a date.</summary>
    internal static DateTimeOffset Time(JToken owner) => owner["savedAt"] is JValue { Value: { } value }
        ? value switch
        {
            DateTimeOffset offset => offset,
            DateTime date => new DateTimeOffset(date),
            _ => DateTimeOffset.TryParse(value.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : default,
        }
        : default;
}

/// <summary>A search's results, newest first, or why there are none.</summary>
public sealed class EngineHistoryResults
{
    internal EngineHistoryResults(IReadOnlyList<EngineHistoryEntry> entries, bool isTruncated, bool isRecording, string? problem)
    {
        Entries = entries;
        IsTruncated = isTruncated;
        IsRecording = isRecording;
        Problem = problem;
    }

    public IReadOnlyList<EngineHistoryEntry> Entries { get; }

    public bool IsTruncated { get; }

    public bool IsRecording { get; }

    public string? Problem { get; }
}

/// <content>SQL history (HIS-001, HIS-002, HIS-004, HIS-007). The engine records from the document messages it gets anyway.</content>
public sealed partial class EngineConnection
{
    public async Task<EngineHistoryResults> SearchHistoryAsync(string query, CancellationToken cancellationToken)
    {
        var (result, problem) = await InvokeExtensionAsync("sqlwc/history/search", new { query }, cancellationToken).ConfigureAwait(false);
        return result is JObject found
            ? new EngineHistoryResults(
                (found["entries"] as JArray ?? new JArray()).Select(e => new EngineHistoryEntry(e)).ToList(),
                found.Value<bool>("isTruncated"),
                found.Value<bool>("isRecording"),
                found.Value<string>("problem"))
            : new EngineHistoryResults(Array.Empty<EngineHistoryEntry>(), false, false, problem ?? "the engine gave no answer");
    }

    /// <summary>A window's versions, newest first; empty when unavailable.</summary>
    public async Task<IReadOnlyList<EngineHistoryVersion>> GetHistoryVersionsAsync(long tabId, CancellationToken cancellationToken)
    {
        var (result, _) = await InvokeExtensionAsync("sqlwc/history/versions", new { tabId }, cancellationToken).ConfigureAwait(false);
        return (result as JArray ?? new JArray()).Select(v => new EngineHistoryVersion(v)).ToList();
    }

    /// <summary>A version's complete text; null when it is gone or unavailable.</summary>
    public async Task<string?> GetHistoryTextAsync(long versionId, CancellationToken cancellationToken)
    {
        var (result, _) = await InvokeExtensionAsync("sqlwc/history/text", new { versionId }, cancellationToken).ConfigureAwait(false);
        return (result as JObject)?.Value<string>("text");
    }

    /// <summary>Deletes a window's history, or all of it for null.</summary>
    public async Task<bool> DeleteHistoryAsync(long? tabId, CancellationToken cancellationToken)
    {
        var (result, _) = await InvokeExtensionAsync("sqlwc/history/delete", new { tabId, all = tabId is null }, cancellationToken).ConfigureAwait(false);
        return result is JValue { Value: true };
    }

    /// <summary>One of our own requests, and in words why it has no result.</summary>
    private async Task<(JToken? Result, string? Problem)> InvokeExtensionAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        EnsureStarted(); // this can be the first thing asked for
        JsonRpc? rpc;
        Task ready;
        lock (_gate)
        {
            (rpc, ready) = (_rpc, _ready);
        }

        if (rpc is null)
        {
            return (null, "the engine is not running");
        }

        try
        {
            await ready.ConfigureAwait(false);
            return (await rpc.InvokeWithParameterObjectAsync<JToken>(method, parameters, cancellationToken).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException)
        {
            return (null, "timed out or cancelled");
        }
        catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException or RemoteInvocationException or System.IO.IOException)
        {
            return (null, "the engine connection failed: " + exception.GetType().Name);
        }
    }
}
