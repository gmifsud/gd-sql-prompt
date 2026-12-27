using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;

namespace SqlCompanion.Spikes.S1.Environments;

/// <summary>What a query window shows: a text, never a colour alone.</summary>
internal sealed class EnvironmentCue
{
    public EnvironmentCue(string text, EnvironmentColour colour)
    {
        Text = text;
        Background = Brush(colour);
        Foreground = colour.NeedsDarkText ? Brushes.Black : Brushes.White;
    }

    public string Text { get; }

    public Brush Background { get; }

    public Brush Foreground { get; }

    private static SolidColorBrush Brush(EnvironmentColour colour)
    {
        var brush = new SolidColorBrush(Color.FromRgb(colour.Red, colour.Green, colour.Blue));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// ENV-002: keeps every query window's cue in step with its connection. A cue that is out of date is worse than none, and
/// SSMS raises no event for <i>Change Connection</i>, the database list or <c>USE</c>, so the active window is read every
/// second. SSMS tells only the active window's connection (S1 finding F4); the others keep what they had when last active,
/// which cannot change while they are not. UI thread only.
/// </summary>
internal static class EnvironmentTracker
{
    private static readonly EnvironmentColour UnknownColour = new(0x61, 0x61, 0x61);
    private static readonly Dictionary<string, (string? Server, string? Database, bool IsSeveral, EnvironmentCue? Cue)> Windows = new(StringComparer.Ordinal);
    private static DispatcherTimer? _timer; // stays referenced
    private static EnvironmentRules? _shown;
    private static bool _failed;

    /// <summary>The cue of the window with this URI may have changed.</summary>
    public static event Action<string>? Changed;

    public static EnvironmentRulesFile File { get; } = new(
        Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "SqlCompanion", "environments.json"),
        SpikeLog.Info);

    /// <summary>For the diagnostics dialog and the shared log: no names.</summary>
    public static string Status =>
        $"{(File.Current.Problem is { } problem ? "OFF, " + problem : File.Current.Rules.Count + " rule(s)")} · {Windows.Values.Count(w => w.Cue is not null)} of {Windows.Count} window(s) labelled · tabs: {EnvironmentTabs.Status}";

    public static void Start()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Update();
        _timer.Start();
    }

    public static EnvironmentCue? CueOf(string uri) => Windows.TryGetValue(uri, out var window) ? window.Cue : null;

    /// <summary>The window closed: SSMS gives its name to another one later.</summary>
    public static void Forget(string uri) => Windows.Remove(uri);

    public static void Update()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var rules = File.Refresh();
            if (!ReferenceEquals(rules, _shown))
            {
                _shown = rules;
                foreach (var uri in Windows.Keys.ToList())
                {
                    var (knownServer, knownDatabase, knownSeveral, _) = Windows[uri];
                    Set(uri, knownServer, knownDatabase, knownSeveral, rules, always: true);
                }
            }

            if (ConnectionTracker.TryReadActiveServer(out var server, out var database, out var isSeveral) && ConnectionTracker.ActiveDocumentUri() is { } active)
            {
                Set(active, server, database, isSeveral, rules, always: false);
                if (CueOf(active) is not null || EnvironmentTabs.IsUsed)
                {
                    EnvironmentTabs.SetActive(active);
                }
            }

            EnvironmentTabs.Show();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // On SSMS's UI thread every second: report the first failure, never raise one.
            if (!_failed)
            {
                _failed = true;
                SpikeLog.Info($"Environments: {exception.GetType().Name} while updating the labels; still trying.");
            }
        }
    }

    private static void Set(string uri, string? server, string? database, bool isSeveral, EnvironmentRules rules, bool always)
    {
        var known = Windows.TryGetValue(uri, out var window);
        if (known && !always && window.Server == server && window.Database == database && window.IsSeveral == isSeveral)
        {
            return;
        }

        var cue = rules.Problem is { } problem ? new EnvironmentCue($"Environment labels are off: environments.json, {problem}", UnknownColour)
            : isSeveral && rules.Rules.Count > 0 ? new EnvironmentCue("SEVERAL SERVERS   environments not checked", UnknownColour)
            : rules.Classify(server, database) is { } label ? new EnvironmentCue($"{label.Name.ToUpperInvariant()}   {server}{(database is null ? string.Empty : " / " + database)}", label.Colour)
            : null;
        Windows[uri] = (server, database, isSeveral, cue);
        Changed?.Invoke(uri);
    }
}
