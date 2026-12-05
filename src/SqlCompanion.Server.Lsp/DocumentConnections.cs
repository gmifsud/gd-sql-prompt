using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Server.Lsp;

/// <summary>A document's connection as the host reports it (SSMS: per query window, S1 step 6).</summary>
/// <param name="Server">Server name as the host shows it (e.g. <c>.\SQL2025</c>).</param>
/// <param name="Database">The document's current database.</param>
/// <param name="Authentication"><c>windows</c>, <c>sql</c> or <c>entra</c> (the host's renewable Entra ID token).</param>
/// <param name="Encrypt">Encrypt the connection (mandatory) rather than optionally.</param>
/// <param name="TrustServerCertificate">Accept the server's certificate without validation, as the host does.</param>
public sealed record ConnectionSettings(string Server, string Database, string Authentication, bool Encrypt, bool TrustServerCertificate)
{
    /// <summary>SQL authentication: the login of the host's own connection.</summary>
    public string? UserName { get; init; }

    /// <summary>SQL authentication: the login's password, as the host holds it. Converted to a read-only
    /// <see cref="System.Security.SecureString"/> on arrival and dropped from these settings.</summary>
    public string? Password { get; init; }

    /// <summary>Entra ID: the access token of the host's own connection (SSMS renews it). Moved into the login's token
    /// holder on arrival and dropped from these settings.</summary>
    public string? AccessToken { get; init; }

    /// <summary>Entra ID: when <see cref="AccessToken"/> expires.</summary>
    public DateTimeOffset? AccessTokenExpiry { get; init; }

    /// <summary>Never prints the password or token (a record prints every member by default).</summary>
    public override string ToString() => $"{Server}/{Database} ({Authentication}{(UserName is null ? string.Empty : ", login " + UserName)})";
}

/// <summary>
/// An Entra ID access token for one server and login, replaced each time the host pushes a renewed one. Connections
/// read it through one <see cref="SqlConnection.AccessTokenCallback"/> per login, so pooled connections get the latest.
/// </summary>
internal sealed class EntraToken
{
    private readonly Lock _gate = new();
    private string _token;
    private DateTimeOffset _expiry;

    public EntraToken(string token, DateTimeOffset expiry)
    {
        (_token, _expiry) = (token, expiry);
        Callback = (_, _) => Task.FromResult(Current());
    }

    /// <summary>One delegate per login: SqlClient pools connections by it.</summary>
    public Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> Callback { get; }

    public void Renew(string token, DateTimeOffset expiry)
    {
        lock (_gate)
        {
            (_token, _expiry) = (token, expiry);
        }
    }

    public SqlAuthenticationToken Current()
    {
        string token;
        DateTimeOffset expiry;
        lock (_gate)
        {
            (token, expiry) = (_token, _expiry);
        }

        return expiry <= DateTimeOffset.UtcNow
            ? throw new InvalidOperationException("The Entra ID token from the host has expired: activate the query window so it sends a renewed one.")
            : new SqlAuthenticationToken(token, expiry);
    }

    public override string ToString() => "Entra ID token (never printed)";
}

/// <summary>
/// Document → connection → catalogue. Supplies <see cref="SchemaCompletionService"/> with the snapshot for a
/// document without blocking, and nudges the cache to check for schema changes as the document is used (the cache
/// throttles the probe). Windows authentication runs as the engine process's user — the user who started the host;
/// SQL authentication uses the login and password of the host's own connection (S5), held as a
/// <see cref="SqlCredential"/> so the password is never part of a connection string, a log line or the store.
/// Catalogues are scoped by login: two logins can see different objects.
/// </summary>
public sealed class DocumentConnections : ICatalogueSource, IDisposable
{
    private readonly ConcurrentDictionary<string, (ConnectionSettings Settings, ConnectionKey? Key, string? Unsupported)> _documents = new(StringComparer.Ordinal);
    // Per server and login (database empty): how to open connections for that login.
    private readonly ConcurrentDictionary<ConnectionKey, LoginContext> _logins = new();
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

        var kind = settings.Authentication.ToLowerInvariant();
        var unsupported = kind switch
        {
            "windows" => null,
            "sql" when string.IsNullOrEmpty(settings.UserName) || settings.Password is null =>
                "SQL authentication: the host did not supply the login and password of its connection (spike S5)",
            "sql" => null,
            "entra" when string.IsNullOrEmpty(settings.UserName) || settings.AccessToken is null || settings.AccessTokenExpiry is null =>
                "Entra ID: the host did not supply an access token for its connection (spike S5)",
            "entra" => null,
            _ => $"{settings.Authentication} authentication is not supported yet (spike S5)",
        };
        var kept = settings with { Password = null, AccessToken = null };
        if (unsupported is not null)
        {
            _documents[uri] = (kept, null, unsupported);
            _log($"Catalogue: {uri} uses {kind} authentication without usable credentials; schema completion unavailable.");
            return;
        }

        var key = new ConnectionKey(settings.Server, settings.Database, kind == "windows" ? string.Empty : settings.UserName!);
        var loginKey = key with { Database = string.Empty };
        _logins.AddOrUpdate(
            loginKey,
            _ => Context(kept, settings, existing: null),
            (_, existing) => Context(kept, settings, existing));
        _documents[uri] = (kept, key, null);
        _log($"Catalogue: {uri} → a {kind} connection."); // never names or secrets: hosts share this log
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

    /// <summary>How long a completion request waits for another database's first catalogue.</summary>
    internal static TimeSpan OtherDatabaseWait { get; set; } = TimeSpan.FromSeconds(1.5);

    public CatalogueSnapshot? GetCatalogue(string documentUri, string database) =>
        OtherDatabaseKey(documentUri, database) is { } key ? Load(key) : null;

    public async ValueTask<CatalogueSnapshot?> WaitForCatalogueAsync(string documentUri, string database, CancellationToken cancellationToken)
    {
        if (OtherDatabaseKey(documentUri, database) is not { } key)
        {
            return null;
        }

        if (Load(key) is { } loaded)
        {
            return loaded;
        }

        // Objects are published before columns, so a short wait usually gives at least the object names.
        var deadline = DateTime.UtcNow + OtherDatabaseWait;
        while (DateTime.UtcNow < deadline && Cache.TryGet(key) is null && Cache.GetStatus(key).LastError is null)
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return Cache.TryGet(key);
    }

    /// <summary>The document's server and login with another database the login can use; null for any other name.</summary>
    private ConnectionKey? OtherDatabaseKey(string documentUri, string database)
    {
        if (!_documents.TryGetValue(documentUri, out var entry) || entry.Key is not { } key || Cache.TryGet(key) is not { } current)
        {
            return null;
        }

        var listed = current.Databases.FirstOrDefault(d => string.Equals(d, database, StringComparison.OrdinalIgnoreCase));
        return listed is null ? null : key with { Database = listed };
    }

    private CatalogueSnapshot? Load(ConnectionKey key)
    {
        Nudge(key);
        return Cache.TryGet(key);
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

    /// <summary>How to authenticate one login. An Entra token holder is kept and renewed, so its callback stays stable.</summary>
    private static LoginContext Context(ConnectionSettings kept, ConnectionSettings received, LoginContext? existing)
    {
        switch (received.Authentication.ToLowerInvariant())
        {
            case "sql":
                return new LoginContext(kept, Credential(received.UserName!, received.Password!), null);
            case "entra" when existing?.Token is { } token:
                token.Renew(received.AccessToken!, received.AccessTokenExpiry!.Value);
                return existing with { Settings = kept };
            case "entra":
                return new LoginContext(kept, null, new EntraToken(received.AccessToken!, received.AccessTokenExpiry!.Value));
            default:
                return new LoginContext(kept, null, null);
        }
    }

    /// <summary>A read-only secure copy; one per login, so connection pooling sees one credential.</summary>
    private static SqlCredential Credential(string userName, string password)
    {
        var secure = new System.Security.SecureString();
        foreach (var character in password)
        {
            secure.AppendChar(character);
        }

        secure.MakeReadOnly();
        return new SqlCredential(userName, secure);
    }

    /// <summary>Opens a connection for the key's login with the server's reported encryption settings.</summary>
    private async Task<DbConnection> OpenAsync(ConnectionKey key, CancellationToken cancellationToken)
    {
        var connection = CreateConnection(key);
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

    /// <summary>An unopened connection for the key's login: Windows identity, SQL credential, or Entra token callback.</summary>
    internal SqlConnection CreateConnection(ConnectionKey key)
    {
        if (!_logins.TryGetValue(key with { Database = string.Empty }, out var login))
        {
            throw new InvalidOperationException("No connection settings for this server and login.");
        }

        var settings = login.Settings;
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = key.Server,
            InitialCatalog = key.Database,
            IntegratedSecurity = login.Credential is null && login.Token is null,
            Encrypt = settings.Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = settings.TrustServerCertificate,
            ConnectTimeout = 15,
            ApplicationName = "SQL Companion",
        };
        return (login.Credential, login.Token) switch
        {
            ({ } credential, _) => new SqlConnection(builder.ConnectionString, credential),
            (_, { } token) => new SqlConnection(builder.ConnectionString) { AccessTokenCallback = token.Callback },
            _ => new SqlConnection(builder.ConnectionString),
        };
    }

    /// <summary>How one server and login authenticates; never printed with its secrets.</summary>
    private sealed record LoginContext(ConnectionSettings Settings, SqlCredential? Credential, EntraToken? Token)
    {
        public override string ToString() => $"{Settings} ({(Credential is null ? Token is null ? "Windows identity" : "Entra token" : "SQL credential")})";
    }
}
