using System;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// Keeps the engine told which server and database each query window uses, for schema-aware completion. Reads
/// SSMS's <c>ServiceCache.ScriptFactory.CurrentlyActiveWndConnectionInfo.UIConnectionInfo</c> (public types,
/// late-bound by name: S1 step 6) — and only while that query window is the active window, because the property
/// follows the active window, Object Explorer included (S1 finding F4). Refreshed when a query window is activated
/// and whenever completion starts, which also catches a database switch (drop-down or <c>USE</c>). The engine
/// client sends only changes. For SQL authentication it passes the window's login and password, as SSMS holds them;
/// for Entra ID, the account and an access token from the window's renewable token, read off the UI thread and re-sent
/// when renewed (S5). The engine opens the same connection the window has, keeps secrets in memory only, and neither
/// side logs or stores them.
/// </summary>
internal static class ConnectionTracker
{
    private const string ServiceCacheTypeName = "Microsoft.SqlServer.Management.UI.VSIntegration.ServiceCache";
    private static readonly Lazy<Type?> ServiceCacheType = new(() =>
        AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(ServiceCacheTypeName, throwOnError: false)).FirstOrDefault(t => t is not null));

    private static EnvDTE.DTE? _dte;
    private static EnvDTE.WindowEvents? _windowEvents; // must stay referenced or the COM event sink is collected
    private static bool _reportedUnavailable;

    /// <summary>Another window became active, tool windows included. UI thread.</summary>
    public static event Action? WindowActivated;

    public static void Initialize(EnvDTE.DTE dte, Microsoft.VisualStudio.Threading.JoinableTaskFactory joinableTaskFactory)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _dte = dte;
        _windowEvents = dte.Events.WindowEvents;
        _windowEvents.WindowActivated += (_, _) =>
            _ = joinableTaskFactory.RunAsync(async () =>
            {
                await joinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true); // let activation finish first
                RefreshActive();
            });
    }

    /// <summary>Called when completion starts in <paramref name="buffer"/> (UI thread).</summary>
    public static void Refresh(ITextBuffer buffer)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (EngineHost.UriOf(buffer) is { } uri && string.Equals(ActiveDocumentUri(), uri, StringComparison.Ordinal))
        {
            Send(uri);
        }
    }

    private static void RefreshActive()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        WindowActivated?.Invoke();
        Environments.EnvironmentTracker.Update();
        if (ActiveDocumentUri() is { } uri && EngineHost.IsCreated)
        {
            Send(uri);
        }
    }

    private static void Send(string uri)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ReadActiveQueryConnection() is not { } connection)
        {
            return;
        }

        if (connection.Authentication != "entra")
        {
            EngineHost.Engine.SetConnection(uri, connection);
            return;
        }

        // Entra ID: renewing can reach the network, so the token is read off the UI thread (S5). Re-read on every
        // activation and completion start; the engine is sent only a changed token.
        var renewable = ReadRenewableToken();
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            if (renewable is not null && FetchToken(renewable) is { } token)
            {
                EngineHost.Engine.SetConnection(uri, connection.WithToken(token.Value, token.Expiry));
            }
        });
    }

    private static object? _renewableToken; // the active window's IRenewableToken, captured on the UI thread

    private static object? ReadRenewableToken() => _renewableToken;

    /// <summary>
    /// SMO's public <c>IRenewableToken</c>: <c>GetAccessToken()</c> renews when needed; <c>TokenExpiry</c> and
    /// <c>UserId</c> describe it. Reached by name through the interface (no compile-time SSMS reference).
    /// </summary>
    private static (string Value, DateTimeOffset Expiry)? FetchToken(object renewable)
    {
        try
        {
            var contract = renewable.GetType().GetInterfaces().FirstOrDefault(i => i.Name == "IRenewableToken") ?? renewable.GetType();
            if (contract.GetMethod("GetAccessToken", Type.EmptyTypes)?.Invoke(renewable, null) is not string { Length: > 0 } token)
            {
                SpikeLog.Info("Connection: the Entra ID token holder returned no token; schema completion unavailable.");
                return null;
            }

            var expiry = contract.GetProperty("TokenExpiry")?.GetValue(renewable) switch
            {
                DateTimeOffset offset => offset,
                DateTime time => new DateTimeOffset(time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time),
                _ => DateTimeOffset.UtcNow.AddMinutes(10), // unknown: re-read as the window is used
            };
            return (token, expiry);
        }
        catch (Exception exception) when (exception is TargetInvocationException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            SpikeLog.Info($"Connection: could not read the Entra ID token ({(exception.InnerException ?? exception).GetType().Name}).");
            return null;
        }
    }

    private static string? EntraUser(object renewable)
    {
        var contract = renewable.GetType().GetInterfaces().FirstOrDefault(i => i.Name == "IRenewableToken") ?? renewable.GetType();
        return contract.GetProperty("UserId")?.GetValue(renewable) as string;
    }

    internal static string? ActiveDocumentUri()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            // Whatever its extension: a query window can be saved as any. Callers check that it is a query window.
            return Uri.TryCreate(_dte?.ActiveDocument?.FullName, UriKind.Absolute, out var path) ? path.AbsoluteUri : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Brings the document with this URI to the front.</summary>
    internal static void Activate(string uri)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        foreach (EnvDTE.Document document in _dte?.Documents ?? (System.Collections.IEnumerable)Array.Empty<EnvDTE.Document>())
        {
            try
            {
                if (Uri.TryCreate(document.FullName, UriKind.Absolute, out var path) && path.AbsoluteUri == uri)
                {
                    document.Activate();
                    return;
                }
            }
            catch (ArgumentException)
            {
                // a document without a name is not the one
            }
        }
    }

    /// <summary>The active query window's connection; null when the active window is not a connected query window.</summary>
    internal static EngineQueryConnection? ReadActiveQueryConnection()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (!IsQueryWindowActive() || ActiveConnectionInfo() is not { } info)
            {
                return null;
            }

            var server = Read(info, "ServerName") as string;
            var options = Read(info, "AdvancedOptions") as NameValueCollection;
            var database = options?["DATABASE"];
            if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(database))
            {
                return null;
            }

            var kind = Read(info, "AuthenticationType");
            var renewable = Read(info, "RenewableToken");
            _renewableToken = renewable;
            var authentication = kind switch
            {
                0 => "windows",
                1 => "sql",
                _ when renewable is not null => "entra", // whatever the Entra method, SSMS holds a renewable token
                var other => "other:" + other,
            };
            var sql = authentication == "sql";
            var entra = authentication == "entra";
            return new EngineQueryConnection(
                server!, database!, authentication, IsOn(options!["ENCRYPT_CONNECTION"]), IsOn(options["TRUST_SERVER_CERTIFICATE"]),
                sql ? Read(info, "UserName") as string : entra ? EntraUser(renewable!) ?? Read(info, "UserName") as string : null,
                sql ? ReadPassword(info!) : null);
        }
        catch (Exception exception) when (exception is TargetInvocationException or InvalidCastException or ArgumentException or NotSupportedException)
        {
            if (!_reportedUnavailable)
            {
                _reportedUnavailable = true;
                SpikeLog.Info($"Connection: cannot read the query window's connection ({exception.GetType().Name}); schema completion unavailable.");
            }

            return null;
        }
    }

    /// <summary>
    /// Server and database of the active query window, without its credentials; nulls while it is not connected or cannot be
    /// read, or is connected to several servers at once (a server group). False when no query window is active.
    /// </summary>
    internal static bool TryReadActiveServer(out string? server, out string? database, out bool isSeveral)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        (server, database, isSeveral) = (null, null, false);
        var isQueryWindow = false;
        try
        {
            isQueryWindow = IsQueryWindowActive();
            if (!isQueryWindow)
            {
                return false;
            }

            isSeveral = Read(ActiveConnection(), "IsMultipleConnection") is true;
            if (isSeveral)
            {
                return true;
            }

            var info = ActiveConnectionInfo();
            server = Read(info, "ServerName") as string is { Length: > 0 } name ? name : null;
            database = server is null ? null : (Read(info, "AdvancedOptions") as NameValueCollection)?["DATABASE"] is { Length: > 0 } current ? current : null;
            return true;
        }
        catch (Exception exception) when (exception is TargetInvocationException or InvalidCastException or ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            (server, database) = (null, null);
            return isQueryWindow; // unknown now, whatever it was before
        }
    }

    private static bool IsQueryWindowActive()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return _dte?.ActiveWindow?.Object?.GetType().Name == "SqlScriptEditorControl";
    }

    private static object? ActiveConnectionInfo() => Read(ActiveConnection(), "UIConnectionInfo");

    private static object? ActiveConnection() =>
        Read(ServiceCacheType.Value?.GetProperty("ScriptFactory", BindingFlags.Public | BindingFlags.Static)?.GetValue(null), "CurrentlyActiveWndConnectionInfo");

    /// <summary>
    /// Candidate members for the SQL login's password on <c>UIConnectionInfo</c>, public only (the S1 criterion); the
    /// S5 probe in the diagnostics dialog reports which exist and are set. Null when none holds a password.
    /// </summary>
    internal static readonly string[] PasswordMembers = ["Password", "InMemoryPassword", "SecurePassword"];

    private static string? ReadPassword(object info)
    {
        foreach (var name in PasswordMembers)
        {
            switch (Read(info, name))
            {
                case string { Length: > 0 } text:
                    return text;
                case System.Security.SecureString { Length: > 0 } secure:
                    return Unprotect(secure);
            }
        }

        return null;
    }

    private static string Unprotect(System.Security.SecureString secure)
    {
        var pointer = System.Runtime.InteropServices.Marshal.SecureStringToGlobalAllocUnicode(secure);
        try
        {
            return System.Runtime.InteropServices.Marshal.PtrToStringUni(pointer) ?? string.Empty;
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ZeroFreeGlobalAllocUnicode(pointer);
        }
    }

    /// <summary>SSMS stores these as strings: "True"/"False", or SqlClient's Mandatory / Optional / Strict for encryption.</summary>
    private static bool IsOn(string? value) =>
        value is not null && (value.Equals("True", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Mandatory", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Strict", StringComparison.OrdinalIgnoreCase));

    private static object? Read(object? target, string name) =>
        target?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);
}
