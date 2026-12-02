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
/// client sends only changes. For SQL authentication it passes the window's login and password, as SSMS holds them,
/// to the engine (S5): the engine opens the same connection the window has, keeps the password in memory only, and
/// neither side logs or stores it.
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
        if (ReadActiveQueryConnection() is { } connection)
        {
            EngineHost.Engine.SetConnection(uri, connection);
        }
    }

    private static string? ActiveDocumentUri()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var path = _dte?.ActiveDocument?.FullName;
            return path is { Length: > 0 } && path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? new Uri(path).AbsoluteUri : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The active query window's connection; null when the active window is not a connected query window.</summary>
    internal static EngineQueryConnection? ReadActiveQueryConnection()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (_dte?.ActiveWindow?.Object?.GetType().Name != "SqlScriptEditorControl" || ServiceCacheType.Value is not { } serviceCache)
            {
                return null;
            }

            var factory = serviceCache.GetProperty("ScriptFactory", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var active = Read(factory, "CurrentlyActiveWndConnectionInfo");
            var info = Read(active, "UIConnectionInfo");
            var server = Read(info, "ServerName") as string;
            var options = Read(info, "AdvancedOptions") as NameValueCollection;
            var database = options?["DATABASE"];
            if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(database))
            {
                return null;
            }

            var authentication = Read(info, "AuthenticationType") switch
            {
                0 => "windows",
                1 => "sql",
                var other => "other:" + other,
            };
            var sql = authentication == "sql";
            return new EngineQueryConnection(
                server!, database!, authentication, IsOn(options!["ENCRYPT_CONNECTION"]), IsOn(options["TRUST_SERVER_CERTIFICATE"]),
                sql ? Read(info, "UserName") as string : null,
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
