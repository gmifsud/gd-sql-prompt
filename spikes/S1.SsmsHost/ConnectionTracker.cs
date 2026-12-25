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
        if (ActiveDocumentUri() is { } uri && EngineHost.IsCreated)
        {
            Send(uri);
        }
    }

    private static void Send(string uri)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ActiveQueryEditor() is not { } editor)
        {
            return;
        }

        HistoryRecorder.Attach(uri, editor);
        if (ReadActiveQueryConnection() is not { } connection)
        {
            if (ReadConnection(editor) is null)
            {
                EngineHost.Engine.SetConnection(uri, null); // disconnected: its old server's names no longer apply
            }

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
            var path = _dte?.ActiveDocument?.FullName;
            return path is { Length: > 0 } && path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                ? HistoryRecorder.UriOfPath(path) ?? new Uri(path).AbsoluteUri // saved under another name, it keeps its first URI
                : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>SSMS's public script factory, which creates query windows and knows the active one; null when not found.</summary>
    internal static object? ScriptFactory() =>
        ServiceCacheType.Value?.GetProperty("ScriptFactory", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);

    /// <summary>The active query window's connection; null when the active window is not a connected query window.</summary>
    internal static EngineQueryConnection? ReadActiveQueryConnection()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            // The window is asked first: for one without a connection, the script factory answers with Object Explorer's.
            if (ActiveQueryEditor() is not { } editor || Read(editor, "Connection") is null)
            {
                return null;
            }

            var info = Read(Read(ScriptFactory(), "CurrentlyActiveWndConnectionInfo"), "UIConnectionInfo");
            _renewableToken = Read(info, "RenewableToken");
            return Describe(info);
        }
        catch (Exception exception) when (exception is TargetInvocationException or InvalidCastException or ArgumentException or NotSupportedException)
        {
            ReportUnavailable(exception);
            return null;
        }
    }

    /// <summary>SSMS's control for the active window when it is a query window; it can be asked for its connection at any time.</summary>
    internal static object? ActiveQueryEditor()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return _dte?.ActiveWindow?.Object is { } editor && editor.GetType().Name == "SqlScriptEditorControl" ? editor : null;
    }

    /// <summary>What a query window is connected to now, active or not; null when it is not connected, or cannot say.</summary>
    internal static EngineQueryConnection? ReadConnection(object? editor)
    {
        try
        {
            return Describe(Read(editor, "Connection"));
        }
        catch (Exception exception) when (exception is TargetInvocationException or InvalidCastException or ArgumentException or NotSupportedException)
        {
            ReportUnavailable(exception);
            return null;
        }
    }

    private static void ReportUnavailable(Exception exception)
    {
        if (!_reportedUnavailable)
        {
            _reportedUnavailable = true;
            SpikeLog.Info($"Connection: cannot read a query window's connection ({exception.GetType().Name}).");
        }
    }

    /// <summary>SSMS's <c>UIConnectionInfo</c> as the engine needs it; null without a server and database.</summary>
    private static EngineQueryConnection? Describe(object? info)
    {
        var server = Read(info, "ServerName") as string;
        var options = Read(info, "AdvancedOptions") as NameValueCollection;
        var database = options?["DATABASE"];
        if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(database))
        {
            return null;
        }

        var kind = Read(info, "AuthenticationType");
        var renewable = Read(info, "RenewableToken");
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
