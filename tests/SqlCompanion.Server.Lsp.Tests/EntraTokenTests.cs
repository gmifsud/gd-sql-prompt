using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Server.Lsp.Tests;

/// <summary>
/// S5 Entra ID: the host's renewable token reaches connections through one callback per login. Entra needs Azure SQL,
/// so these tests inspect the connection the engine would open rather than open it.
/// </summary>
public sealed class EntraTokenTests : IDisposable
{
    private const string Uri = "file:///C:/Temp/SQLQuery1.sql";
    private static readonly DateTimeOffset InAnHour = DateTimeOffset.UtcNow.AddHours(1);

    private readonly List<string> _log = [];
    private readonly DocumentConnections _connections;

    public EntraTokenTests() => _connections = new DocumentConnections(new NoProvider(), _log.Add);

    private static ConnectionKey Key => new("myserver.database.windows.net", "Shop", "alice@contoso.com");

    [Fact]
    public async Task EntraConnection_UsesTheHostsToken_ThroughACallback_NotTheWindowsIdentity()
    {
        _connections.Set(Uri, Entra("token-1", InAnHour));

        using var connection = _connections.CreateConnection(Key);

        Assert.NotNull(connection.AccessTokenCallback);
        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.False(builder.IntegratedSecurity);
        Assert.Equal(string.Empty, builder.Password);
        Assert.Equal("token-1", (await connection.AccessTokenCallback(null!, TestContext.Current.CancellationToken)).AccessToken);
    }

    [Fact]
    public async Task ARenewedToken_ReachesTheSameCallback_SoPooledConnectionsGetIt()
    {
        _connections.Set(Uri, Entra("token-1", InAnHour));
        using var before = _connections.CreateConnection(Key);

        _connections.Set(Uri, Entra("token-2", InAnHour.AddMinutes(30)));
        using var after = _connections.CreateConnection(Key);

        Assert.Same(before.AccessTokenCallback, after.AccessTokenCallback); // one delegate per login: one connection pool
        Assert.Equal("token-2", (await after.AccessTokenCallback!(null!, TestContext.Current.CancellationToken)).AccessToken);
    }

    [Fact]
    public async Task AnExpiredToken_FailsWithAnInstruction_NotASilentAuthenticationError()
    {
        _connections.Set(Uri, Entra("stale", DateTimeOffset.UtcNow.AddMinutes(-1)));
        using var connection = _connections.CreateConnection(Key);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => connection.AccessTokenCallback!(null!, TestContext.Current.CancellationToken));
        Assert.Contains("activate the query window", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EntraWithoutAToken_IsUnsupported_AndCatalogueKeysUseTheAccount()
    {
        _connections.Set(Uri, Entra(token: null, InAnHour));
        Assert.Equal("unsupported", _connections.Status(Uri).State);
        Assert.Contains("access token", _connections.Status(Uri).Error, StringComparison.Ordinal);

        _connections.Set(Uri, Entra("token-1", InAnHour));
        Assert.NotEqual("unsupported", _connections.Status(Uri).State);
        using var scoped = _connections.CreateConnection(Key); // keyed by server and account
        Assert.Throws<InvalidOperationException>(() => _connections.CreateConnection(Key with { Login = "bob@contoso.com" }));
    }

    [Fact]
    public void Tokens_NeverAppearInPrintedConnectionsOrTheLog()
    {
        const string Secret = "eyJ0eXAiOiJKV1QiLCJhbGciOi.secret-part";
        var parameters = new SetConnectionParams(new TextDocumentIdentifier(Uri), "srv", "db", "entra", true, false, "alice@contoso.com", null, Secret, InAnHour);
        var settings = Entra(Secret, InAnHour);

        _connections.Set(Uri, settings);

        Assert.DoesNotContain(Secret, parameters.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, settings.ToString(), StringComparison.Ordinal);
        Assert.All(_log, line => Assert.DoesNotContain(Secret, line, StringComparison.Ordinal));
        Assert.All(_log, line => Assert.DoesNotContain("alice", line, StringComparison.Ordinal));
    }

    [Fact]
    public void SqlAndWindowsConnections_AreUnchanged()
    {
        _connections.Set("file:///sql.sql", new ConnectionSettings("srv", "db", "sql", true, false) { UserName = "bob", Password = "pw" });
        _connections.Set("file:///win.sql", new ConnectionSettings("srv", "db", "windows", true, false));

        using var sql = _connections.CreateConnection(new ConnectionKey("srv", "db", "bob"));
        using var windows = _connections.CreateConnection(new ConnectionKey("srv", "db"));

        Assert.Null(sql.AccessTokenCallback);
        Assert.False(new SqlConnectionStringBuilder(sql.ConnectionString).IntegratedSecurity);
        Assert.True(new SqlConnectionStringBuilder(windows.ConnectionString).IntegratedSecurity);
    }

    public void Dispose() => _connections.Dispose();

    private static ConnectionSettings Entra(string? token, DateTimeOffset expiry) =>
        new(Key.Server, Key.Database, "entra", Encrypt: true, TrustServerCertificate: false)
        {
            UserName = Key.Login,
            AccessToken = token,
            AccessTokenExpiry = expiry,
        };

    /// <summary>Loads never succeed: these tests look at connections, not catalogues.</summary>
    private sealed class NoProvider : ICatalogueProvider
    {
        public ValueTask<string> GetStalenessTokenAsync(ConnectionKey connection, CancellationToken cancellationToken) =>
            ValueTask.FromException<string>(new InvalidOperationException("not under test"));

        public async IAsyncEnumerable<CatalogueSnapshot> LoadAsync(ConnectionKey connection, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            yield break;
        }
    }
}
