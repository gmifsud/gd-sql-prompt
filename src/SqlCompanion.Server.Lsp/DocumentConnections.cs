using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Server.Lsp;

/// <summary>A document's connection as the host reports it (SSMS: per query window, S1 step 6).</summary>
/// <param name="Server">Server name as the host shows it (e.g. <c>.\SQL2025</c>).</param>
/// <param name="Database">The document's current database.</param>
/// <param name="Authentication"><c>windows</c> is supported; <c>sql</c> and Entra need credentials (spike S5).</param>
/// <param name="Encrypt">Encrypt the connection (mandatory) rather than optionally.</param>
/// <param name="TrustServerCertificate">Accept the server's certificate without validation, as the host does.</param>
public sealed record ConnectionSettings(string Server, string Database, string Authentication, bool Encrypt, bool TrustServerCertificate);

/// <summary>
/// Document → connection → catalogue. Supplies <see cref="SchemaCompletionService"/> with the snapshot for a
/// document without blocking, and nudges the cache to check for schema changes as the document is used (the cache
/// throttles the probe). Windows authentication runs as the engine process's user — the user who started the host.
/// </summary>
public sealed class DocumentConnections : ICatalogueSource, IDisposable
{
    private readonly ConcurrentDictionary<string, (ConnectionSettings Settings, ConnectionKey? Key, string? Unsupported)> _documents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConnectionSettings> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string> _log;

    /// <param name="provider">Null for SQL Server via <see cref="OpenAsync"/>; tests pass a fake.</param>
    /// <param name="log">Diagnostics sink (the server writes it to stderr, which hosts may copy into logs users share):
    /// never server, database, login or object names.</param>
    /// <param name="store">Durable snapshots shared across engine processes; null keeps catalogues in memory only.</param>
    public DocumentConnections(ICatalogueProvider? provider, Action<string> log, ICatalogueStore? store = null)
    {
        _log = log;
        Cache = new CatalogueCache(provider ?? new SqlCompanion.Metadata.SqlServer.SqlServerCatalogueProvider(OpenAsync), store: store);
    }

    public CatalogueCache Cache { get; }

    /// <summary>Sets or (with null) clears a document's connection and starts loading its catalogue.</summary>
    public void Set(string uri, ConnectionSettings? settings)
    {
        if (settings is null || string.IsNullOrWhiteSpace(settings.Server) || string.IsNullOrWhiteSpace(settings.Database))
        {
            _documents.TryRemove(uri, out _);
            return;
        }

        if (!string.Equals(settings.Authentication, "windows", StringComparison.OrdinalIgnoreCase))
        {
            _documents[uri] = (settings, null, $"{settings.Authentication} authentication is not supported yet (spike S5)");
            _log($"Catalogue: {uri} uses {settings.Authentication} authentication; schema completion unavailable.");
            return;
        }

        var key = new ConnectionKey(settings.Server, settings.Database);
        _servers[settings.Server] = settings;
        _documents[uri] = (settings, key, null);
        _log($"Catalogue: {uri} → a Windows-authenticated connection."); // never server or database names: hosts share this log
        Nudge(key);
    }

    public void Remove(string uri) => _documents.TryRemove(uri, out _);

    /// <summary>Documents whose connection is <paramref name="key"/>: they are re-analysed when its catalogue changes.</summary>
    public IReadOnlyList<string> DocumentsOn(ConnectionKey key) =>
        [.. _documents.Where(d => d.Value.Key is { } k && k == key).Select(d => d.Key)];

    public CatalogueSnapshot? GetCatalogue(string documentUri)
    {
        if (!_documents.TryGetValue(documentUri, out var entry) || entry.Key is null)
        {
            return null;
        }

        Nudge(entry.Key);
        return Cache.TryGet(entry.Key);
    }

    public LspCatalogueStatus Status(string documentUri)
    {
        if (!_documents.TryGetValue(documentUri, out var entry))
        {
            return new LspCatalogueStatus("no-connection", null, null, 0, null, null, null);
        }

        if (entry.Key is null)
        {
            return new LspCatalogueStatus("unsupported", entry.Settings.Server, entry.Settings.Database, 0, null, null, entry.Unsupported);
        }

        var status = Cache.GetStatus(entry.Key);
        // "stored": served from the local store and not yet confirmed by the server (offline, or still checking).
        var state = status.Snapshot switch
        {
            null => status.LastError is null ? "loading" : "failed",
            { IsVerified: false } => "stored",
            _ => status.Loading ? "refreshing" : "ready",
        };
        return new LspCatalogueStatus(
            state,
            entry.Key.Server,
            entry.Key.Database,
            status.Snapshot?.Objects.Length ?? 0,
            status.Snapshot?.Completeness.ToString(),
            status.Snapshot?.LoadedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            status.LastError);
    }

    public void Dispose() => Cache.Dispose();

    private void Nudge(ConnectionKey key) =>
        _ = Cache.EnsureFreshAsync(key).ContinueWith(
            t => _log($"Catalogue: load failed ({t.Exception?.GetBaseException().GetType().Name})."), // messages can name logins and databases
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

    /// <summary>Opens a Windows-authenticated connection with the server's reported encryption settings.</summary>
    private async Task<DbConnection> OpenAsync(ConnectionKey key, CancellationToken cancellationToken)
    {
        if (!_servers.TryGetValue(key.Server, out var settings))
        {
            throw new InvalidOperationException($"No connection settings for server {key.Server}.");
        }

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = key.Server,
            InitialCatalog = key.Database,
            IntegratedSecurity = true,
            Encrypt = settings.Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = settings.TrustServerCertificate,
            ConnectTimeout = 15,
            ApplicationName = "SQL Companion",
        };
        var connection = new SqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
