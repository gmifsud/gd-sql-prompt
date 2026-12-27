using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SqlCompanion.Spikes.S1.Environments;

/// <summary>
/// ENV-002, best effort: a coloured strip on the document tab. The shell has no interface for this, so the tabs are found
/// in its visual tree by one type name (<c>DocumentGroupControl</c>) and one property (<c>IsActive</c>). A tab is coloured
/// only when the shell itself says it is the active one; whatever is missing leaves the tabs as they were, with the reason
/// in <see cref="Status"/>, and the band in the window still shows. UI thread only.
/// </summary>
internal static class EnvironmentTabs
{
    private const int RescanEvery = 10; // updates: new tab groups and floating windows appear rarely

    private static readonly ConditionalWeakTable<object, string> Uris = new(); // of the shell's view, not its tab: tabs are rebuilt
    private static readonly ConditionalWeakTable<TabItem, Strip> Strips = new();
    private static List<TabControl> _groups = new();
    private static int _updates;
    private static readonly HashSet<string> Logged = new(StringComparer.Ordinal);
    private static string _status = "not looked for yet";

    public static bool IsUsed => _groups.Count > 0;

    /// <summary>Name-free.</summary>
    public static string Status
    {
        get => _status;
        private set
        {
            _status = value;
            if (Logged.Add(value))
            {
                SpikeLog.Info($"Environments: tabs: {value}.");
            }
        }
    }

    /// <summary>Notes which query window the active document's tab is for.</summary>
    public static void SetActive(string uri)
    {
        FindGroups();
        var selected = _groups.Select(g => g.SelectedItem).Where(i => i is not null).ToList();
        if (selected.Count == 0)
        {
            Status = "no document tabs found";
            return;
        }

        var active = selected.Where(i => i.GetType().GetProperty("IsActive")?.GetValue(i) is true).ToList();
        if (active.Count != 1)
        {
            Status = selected.Any(i => i.GetType().GetProperty("IsActive") is not null) ? $"{active.Count} active tabs, 1 needed" : "tabs do not say which is active";
            return;
        }

        Uris.Remove(active[0]);
        Uris.Add(active[0], uri);
    }

    /// <summary>Draws the strips where they belong now.</summary>
    public static void Show()
    {
        foreach (var group in _groups)
        {
            foreach (var item in group.Items)
            {
                if (item is null || group.ItemContainerGenerator.ContainerFromItem(item) is not TabItem tab)
                {
                    continue;
                }

                var cue = Uris.TryGetValue(item, out var uri) ? EnvironmentTracker.CueOf(uri) : null;
                if (Strips.TryGetValue(tab, out var strip))
                {
                    strip.Show(cue);
                }
                else if (cue is not null)
                {
                    if (AdornerLayer.GetAdornerLayer(tab) is not { } layer)
                    {
                        Status = "found, but there is no layer to draw on";
                        continue;
                    }

                    strip = new Strip(tab);
                    strip.Show(cue);
                    layer.Add(strip);
                    Strips.Add(tab, strip);
                    Status = "coloured";
                }
            }
        }
    }

    private static void FindGroups()
    {
        if (_updates++ % RescanEvery != 0 && _groups.All(g => g.IsLoaded))
        {
            return;
        }

        var found = new List<TabControl>();
        var pending = new Stack<DependencyObject>((Application.Current?.Windows.Cast<DependencyObject>()).OrEmpty());
        while (pending.Count > 0)
        {
            var element = pending.Pop();
            if (element is TabControl control && IsDocumentGroup(control.GetType()))
            {
                found.Add(control);
                continue;
            }

            for (var i = VisualTreeHelper.GetChildrenCount(element) - 1; i >= 0; i--)
            {
                pending.Push(VisualTreeHelper.GetChild(element, i));
            }
        }

        _groups = found;
    }

    private static IEnumerable<T> OrEmpty<T>(this IEnumerable<T>? items) => items ?? Enumerable.Empty<T>();

    private static bool IsDocumentGroup(Type? type)
    {
        for (; type is not null && type != typeof(TabControl); type = type.BaseType)
        {
            if (type.Name == "DocumentGroupControl")
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Strip : Adorner
    {
        private const double Thickness = 3;
        private EnvironmentCue? _cue;

        public Strip(UIElement tab) : base(tab) => IsHitTestVisible = false;

        public void Show(EnvironmentCue? cue)
        {
            if (!ReferenceEquals(_cue, cue))
            {
                _cue = cue;
                InvalidateVisual();
            }
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_cue is not null)
            {
                drawingContext.DrawRectangle(_cue.Background, null, new Rect(0, 0, AdornedElement.RenderSize.Width, Thickness));
            }
        }
    }
}
