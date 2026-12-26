using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace SqlCompanion.History;

/// <summary>
/// The program whose windows are recorded (SSMS), as <c>process id:start time</c>. A tab whose host no longer runs is a
/// closed tab, however the host ended; the start time tells a reused process id apart.
/// </summary>
public static class HistoryHost
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2); // Linux derives the start time with some jitter

    /// <summary>The host for a process id, or this process when it is unknown or gone.</summary>
    public static string Identify(int? processId)
    {
        if (processId is { } id && StartTime(id, out _) is { } started)
        {
            return Format(id, started);
        }

        using var self = Process.GetCurrentProcess();
        return Format(self.Id, self.StartTime.ToUniversalTime());
    }

    public static bool IsRunning(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var parts = host.Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
        {
            return false;
        }

        return StartTime(id, out var exists) is { } started ? (started - new DateTime(ticks, DateTimeKind.Utc)).Duration() < Tolerance : exists;
    }

    private static string Format(int id, DateTime started) => string.Create(CultureInfo.InvariantCulture, $"{id}:{started.Ticks}");

    private static DateTime? StartTime(int id, out bool exists)
    {
        exists = false;
        try
        {
            using var process = Process.GetProcessById(id);
            exists = true;
            return process.StartTime.ToUniversalTime();
        }
        catch (ArgumentException)
        {
            return null; // not running
        }
        catch (InvalidOperationException)
        {
            exists = false; // ended meanwhile
            return null;
        }
        catch (Win32Exception)
        {
            return null; // running, but not ours to look at
        }
    }
}
