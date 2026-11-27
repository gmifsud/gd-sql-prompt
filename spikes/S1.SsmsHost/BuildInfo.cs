using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// What is installed: the VSIX version from the installed <c>extension.vsixmanifest</c> (the one source of truth —
/// the assembly version is not kept in step) and the commit the SDK stamps into the informational version.
/// </summary>
internal static class BuildInfo
{
    public static string ExtensionVersion { get; } = ReadManifestVersion() ?? "unknown";

    /// <summary>Short commit of this build, or "unknown" when the build had no git metadata.</summary>
    public static string Commit { get; } = ShortCommit(
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>"0.9.2 (commit 1a2b3c4)".</summary>
    public static string Extension => $"{ExtensionVersion} (commit {Commit})";

    /// <summary>"1.0.0+&lt;sha&gt;" → "1a2b3c4"; anything without a '+' → "unknown".</summary>
    public static string ShortCommit(string? informationalVersion)
    {
        var plus = informationalVersion?.IndexOf('+') ?? -1;
        if (plus < 0)
        {
            return "unknown";
        }

        var sha = informationalVersion!.Substring(plus + 1);
        return sha.Length > 7 ? sha.Substring(0, 7) : sha;
    }

    private static string? ReadManifestVersion()
    {
        try
        {
            var directory = Path.GetDirectoryName(typeof(BuildInfo).Assembly.Location);
            var manifest = directory is null ? null : Path.Combine(directory, "extension.vsixmanifest");
            if (manifest is null || !File.Exists(manifest))
            {
                return null;
            }

            return XDocument.Load(manifest).Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity")?.Attribute("Version")?.Value;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }
}
