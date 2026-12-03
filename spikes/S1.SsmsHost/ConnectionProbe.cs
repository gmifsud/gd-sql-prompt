using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.Shell;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// S1 step 6: can the active query window's connection (server, database, authentication kind) be read, and at what
/// cost? SSMS ships no SDK for this. The route add-ins have used for years is
/// <c>ServiceCache.ScriptFactory.CurrentlyActiveWndConnectionInfo.UIConnectionInfo</c> in SSMS's own
/// <c>Microsoft.SqlServer.Management.UI.VSIntegration</c> assembly, which is not redistributable and absent at build
/// time (CI has no SSMS), so it is reached by late binding. Every hop records whether the member is public: the
/// criterion is "no reflection on non-public types", or a documented blast radius.
/// </summary>
/// <remarks>
/// Never shows a credential: the S5 section reports, for each credential-related member, its type and whether it is
/// set — never its value. Advanced options are listed by key only (values may be sensitive), except DATABASE.
/// Server, database and user names are redacted in the log and shown only in the dialog.
/// </remarks>
internal static class ConnectionProbe
{
    private const string AssemblyName = "Microsoft.SqlServer.Management.UI.VSIntegration";
    private const string ServiceCacheTypeName = AssemblyName + ".ServiceCache";

    public static string Describe(EnvDTE.DTE? dte, bool redact)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var lines = new List<string>();
        try
        {
            Probe(lines, redact);
        }
        catch (Exception exception)
        {
            lines.Add($"  probe failed: {exception.GetType().Name}: {exception.Message}");
        }

        try
        {
            DescribeActiveWindowObject(dte, lines, redact);
        }
        catch (Exception exception)
        {
            lines.Add($"  active window object: {exception.GetType().Name}: {exception.Message}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static void Probe(List<string> lines, bool redact)
    {
        var serviceCache = FindType(ServiceCacheTypeName, AssemblyName, lines);
        if (serviceCache is null)
        {
            return;
        }

        var scriptFactory = Get(null, serviceCache, "ScriptFactory", lines);
        if (scriptFactory is null)
        {
            return;
        }

        var events = scriptFactory.GetType().GetEvents(BindingFlags.Public | BindingFlags.Instance).Select(e => e.Name).OrderBy(n => n).ToList();
        lines.Add($"  ScriptFactory public events: {(events.Count == 0 ? "(none)" : string.Join(", ", events))}");

        var active = Get(scriptFactory, scriptFactory.GetType(), "CurrentlyActiveWndConnectionInfo", lines);
        if (active is null)
        {
            lines.Add("  (null: activate a connected query window, then run diagnostics again)");
            return;
        }

        lines.Add($"  {active.GetType().Name} public properties: {PublicProperties(active.GetType())}");
        lines.Add($"  Live = {Read(active, "Live") ?? "(missing)"} · IsMultipleConnection = {Read(active, "IsMultipleConnection") ?? "(missing)"}");
        var info = Get(active, active.GetType(), "UIConnectionInfo", lines);
        if (info is null)
        {
            return;
        }

        var infoType = info.GetType();
        lines.Add($"  {infoType.Name} public properties: {PublicProperties(infoType)}");
        lines.Add($"  ServerName = {Show(Read(info, "ServerName"), redact)}");
        lines.Add($"  UserName = {Show(Read(info, "UserName"), redact)}");
        lines.Add($"  AuthenticationType = {Read(info, "AuthenticationType") ?? "(missing)"}");
        if (Read(info, "AdvancedOptions") is NameValueCollection options)
        {
            lines.Add($"  AdvancedOptions keys: {string.Join(", ", options.AllKeys.OrderBy(k => k, StringComparer.Ordinal))}");
            lines.Add($"  AdvancedOptions[DATABASE] = {Show(options["DATABASE"], redact)}");
        }
        else
        {
            lines.Add("  AdvancedOptions: not a NameValueCollection or missing");
        }

        DescribeCredentialMembers(info, lines);
        if (Read(info, "RenewableToken") is { } renewable)
        {
            DescribeRenewableToken(renewable, lines, redact);
        }
    }

    /// <summary>
    /// S5 Entra ID: the renewable token's type, interfaces and members, and the values of the non-secret ones (expiry,
    /// resource; tenant and account in the dialog only). Never calls <c>GetAccessToken</c> and never shows a token.
    /// </summary>
    private static void DescribeRenewableToken(object renewable, List<string> lines, bool redact)
    {
        var type = renewable.GetType();
        lines.Add($"  S5 RenewableToken: {type.FullName} (public type {type.IsVisible}); interfaces: {string.Join(", ", type.GetInterfaces().Select(i => i.FullName))}");
        var contract = type.GetInterfaces().FirstOrDefault(i => i.Name == "IRenewableToken");
        if (contract is null)
        {
            lines.Add("    IRenewableToken interface: NOT FOUND (the engine cannot use this token)");
            return;
        }

        lines.Add($"    methods: {string.Join(", ", contract.GetMethods().Where(m => !m.IsSpecialName).Select(m => $"{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})"))}");
        foreach (var property in contract.GetProperties())
        {
            object? value;
            try
            {
                value = property.GetValue(renewable);
            }
            catch (TargetInvocationException exception)
            {
                lines.Add($"    {property.Name} ({property.PropertyType.Name}): threw {exception.InnerException?.GetType().Name}");
                continue;
            }

            var secret = property.Name.IndexOf("Token", StringComparison.OrdinalIgnoreCase) >= 0 && property.PropertyType == typeof(string);
            var identifying = property.Name.IndexOf("User", StringComparison.OrdinalIgnoreCase) >= 0 || property.Name.IndexOf("Tenant", StringComparison.OrdinalIgnoreCase) >= 0;
            var shown = value is null ? "null" : secret ? "SET" : identifying ? Show(value, redact) : value.ToString();
            lines.Add($"    {property.Name} ({property.PropertyType.Name}): {shown}");
        }
    }

    private static readonly string[] CredentialWords =
        ["password", "token", "secret", "credential", "azure", "activedirectory", "entra", "tenant", "account", "mfa", "authentication", "certificate"];

    /// <summary>
    /// S5: which credential-related members exist on <paramref name="target"/>, public or not, their types, and whether
    /// each is set. Values are never shown, except an authentication kind (a number or enum, not a secret).
    /// </summary>
    private static void DescribeCredentialMembers(object target, List<string> lines)
    {
        var type = target.GetType();
        lines.Add($"  S5 credential members of {type.Name}:");
        var members = type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && CredentialWords.Any(w => p.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
        if (members.Count == 0)
        {
            lines.Add("    (none)");
        }

        foreach (var property in members)
        {
            string state;
            try
            {
                var value = property.GetValue(target);
                var isKind = property.Name.IndexOf("Authentication", StringComparison.OrdinalIgnoreCase) >= 0
                    && (property.PropertyType.IsEnum || property.PropertyType == typeof(int));
                state = value switch
                {
                    null => "null",
                    string { Length: 0 } => "empty",
                    System.Security.SecureString { Length: 0 } => "empty",
                    _ when isKind => $"= {value} ({value.GetType().Name})",
                    _ => "SET",
                };
            }
            catch (TargetInvocationException exception)
            {
                state = $"threw {exception.InnerException?.GetType().Name}";
            }

            var access = property.GetMethod?.IsPublic == true ? "public" : "NON-PUBLIC";
            lines.Add($"    {property.Name} ({access} {property.PropertyType.Name}): {state}");
        }
    }

    /// <summary>
    /// S5: how the window's own connection authenticated — the connection string's keys, its <c>Authentication</c>
    /// keyword (the Entra method; not a secret) and whether an access token or credential object is attached. Other
    /// values are never shown: with Persist Security Info the string could hold a password.
    /// </summary>
    private static void DescribeConnectionAuthentication(object connection, List<string> lines)
    {
        var type = connection.GetType();
        lines.Add($"  S5 window connection: {type.FullName}");
        if (Read(connection, "ConnectionString") is string text)
        {
            var builder = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = text };
            var keys = builder.Keys.Cast<string>().OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            lines.Add($"    connection string keys: {string.Join(", ", keys)}");
            var method = keys.FirstOrDefault(k => k.Equals("Authentication", StringComparison.OrdinalIgnoreCase));
            lines.Add($"    Authentication keyword: {(method is null ? "(absent)" : builder[method])}");
        }

        foreach (var name in new[] { "AccessToken", "Credential", "AccessTokenCallback" })
        {
            var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            object? value = null;
            try
            {
                value = property?.GetValue(connection);
            }
            catch (TargetInvocationException)
            {
            }

            lines.Add($"    {name}: {(property is null ? "(no such member)" : value is null ? "null" : value is string { Length: 0 } ? "empty" : "SET")}");
        }
    }

    /// <summary>The query window's own automation object — a lead for the <b>current</b> database if UIConnectionInfo only holds the initial one.</summary>
    private static void DescribeActiveWindowObject(EnvDTE.DTE? dte, List<string> lines, bool redact)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var window = dte?.ActiveWindow;
        var value = window?.Object;
        if (value is null)
        {
            lines.Add("  active window object: none");
            return;
        }

        var type = value.GetType();
        var leads = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .Where(n => n.IndexOf("Connect", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Database", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Server", StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderBy(n => n)
            .ToList();
        lines.Add($"  active window object: {type.FullName} (public type {type.IsVisible}); connection-related public properties: {(leads.Count == 0 ? "(none)" : string.Join(", ", leads))}");
        lines.Add($"  IsConnected = {Read(value, "IsConnected") ?? "(missing)"}");

        var list = Get(value, type, "ConnectionInfoList", lines);
        if (list is System.Collections.ICollection collection)
        {
            lines.Add($"  ConnectionInfoList count = {collection.Count}");
        }

        // The window's own connection: ADO.NET updates Database from the server on USE / drop-down changes, so this
        // is the candidate for the *current* database. Read-only: never opens it; the connection string is read for
        // its keys and authentication method only (S5).
        var connection = Get(value, type, "Connection", lines);
        if (connection is System.Data.IDbConnection db)
        {
            lines.Add($"  Connection.State = {db.State} · Connection.Database = {Show(db.Database, redact)}");
            if (connection is System.Data.Common.DbConnection common)
            {
                lines.Add($"  Connection.DataSource = {Show(common.DataSource, redact)}");
            }

            DescribeConnectionAuthentication(connection, lines);
        }
        else if (connection is not null)
        {
            lines.Add($"  Connection is not an IDbConnection; public properties: {PublicProperties(connection.GetType())}");
        }
    }

    private static Type? FindType(string fullName, string assemblyName, List<string> lines)
    {
        var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(fullName, throwOnError: false)).FirstOrDefault(t => t is not null);
        if (type is null)
        {
            try
            {
                type = Assembly.Load(assemblyName).GetType(fullName, throwOnError: false);
            }
            catch (Exception exception) when (exception is System.IO.IOException or BadImageFormatException)
            {
                lines.Add($"  {assemblyName}: not loadable ({exception.GetType().Name}: {exception.Message})");
                return null;
            }
        }

        if (type is null)
        {
            lines.Add($"  {fullName}: not found");
            return null;
        }

        var assembly = type.Assembly.GetName();
        lines.Add($"  {type.FullName} in {assembly.Name} {assembly.Version} ({System.IO.Path.GetFileName(type.Assembly.Location)}); public type {type.IsVisible}");
        return type;
    }

    /// <summary>Reads a property, preferring the public surface, and records how it was reached.</summary>
    private static object? Get(object? target, Type type, string name, List<string> lines)
    {
        var scope = target is null ? BindingFlags.Static : BindingFlags.Instance;
        var property = type.GetProperty(name, scope | BindingFlags.Public);
        var access = "public";
        if (property is null)
        {
            property = type.GetProperty(name, scope | BindingFlags.NonPublic);
            access = "NON-PUBLIC";
        }

        if (property is null)
        {
            lines.Add($"  {type.Name}.{name}: not found");
            return null;
        }

        object? value;
        try
        {
            value = property.GetValue(target);
        }
        catch (TargetInvocationException exception)
        {
            lines.Add($"  {type.Name}.{name} ({access}): threw {exception.InnerException?.GetType().Name}: {exception.InnerException?.Message}");
            return null;
        }

        var declared = property.PropertyType;
        lines.Add($"  {type.Name}.{name} ({access}; declared {declared.FullName}, public type {declared.IsVisible}) → {(value is null ? "null" : value.GetType().FullName + (value.GetType().IsVisible ? "" : " (NON-PUBLIC runtime type)"))}");
        return value;
    }

    private static object? Read(object target, string name) =>
        target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);

    private static string PublicProperties(Type type) =>
        string.Join(", ", type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).Where(n => n.IndexOf("Password", StringComparison.OrdinalIgnoreCase) < 0).OrderBy(n => n));

    private static string Show(object? value, bool redact) => value switch
    {
        null => "(null)",
        string { Length: 0 } => "(empty)",
        _ when redact => $"<redacted, {value.ToString()!.Length} chars>",
        _ => value.ToString()!,
    };
}
