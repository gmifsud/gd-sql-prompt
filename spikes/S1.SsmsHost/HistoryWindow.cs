using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// HIS-002, HIS-004: <b>Tools → SQL Companion: SQL history</b> searches every recorded query window, open or closed, and
/// opens the chosen version's text in a new query window. It never runs anything and never changes an existing window.
/// Messages carry reasons only: no SQL, file, server or database names.
/// </summary>
internal static class HistoryCommand
{
    private const string FactoryTypeName = "Microsoft.SqlServer.Management.UI.VSIntegration.ServiceCache";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<(bool Ok, string Message)> RunAsync(System.IServiceProvider services, JoinableTaskFactory joinableTaskFactory)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        if (HistoryWindow.Choose(joinableTaskFactory) is not { } chosen)
        {
            return (true, "SQL history: closed.");
        }

        string? text;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            text = await EngineHost.Engine.GetHistoryTextAsync(chosen.VersionId, timeout.Token);
        }

        await joinableTaskFactory.SwitchToMainThreadAsync();
        if (text is null)
        {
            return (false, "SQL history: this version could not be read; it may have been deleted meanwhile.");
        }

        if (OpenNewQuery(services, out var how) is not { } buffer || !TryFill(buffer, text))
        {
            Clipboard.SetText(text);
            return (false, $"SQL history: a new query window could not be filled ({how}). The query is on the clipboard: open a new query and paste it.");
        }

        var now = ConnectionTracker.ReadActiveQueryConnection();
        var elsewhere = chosen.Server is not null
            && !(string.Equals(now?.Server, chosen.Server, StringComparison.OrdinalIgnoreCase) && string.Equals(now?.Database, chosen.Database, StringComparison.OrdinalIgnoreCase));
        return (true, $"SQL history: opened in a new query window; nothing was run.{(elsewhere ? " CHECK THE CONNECTION: it is not the one this query was recorded on." : string.Empty)}");
    }

    /// <summary>
    /// A new, empty query window, as SSMS's own New Query makes one; null unless a window that was not there before is
    /// active afterwards, so an existing query is never written to.
    /// </summary>
    private static ITextBuffer? OpenNewQuery(System.IServiceProvider services, out string how)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var before = SqlFormatCommand.ActiveSqlView(services).View?.TextBuffer;
        if (services.GetService(typeof(EnvDTE.DTE)) is not EnvDTE.DTE dte)
        {
            how = "DTE unavailable";
            return null;
        }

        var documents = dte.Documents.Count;
        if (CreateBlankScript() is { } failure)
        {
            how = failure;
            try
            {
                dte.ExecuteCommand("File.NewQuery");
                how += "; New Query command: no new window";
            }
            catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or ArgumentException)
            {
                how += "; New Query command: " + exception.GetType().Name;
            }
        }
        else
        {
            how = "script factory: no new window";
        }

        var after = SqlFormatCommand.ActiveSqlView(services).View?.TextBuffer;
        return dte.Documents.Count > documents && after is not null && !ReferenceEquals(after, before) ? after : null;
    }

    /// <summary><c>ServiceCache.ScriptFactory.CreateNewBlankScript(ScriptType.Sql)</c>; null when called, else why not.</summary>
    private static string? CreateBlankScript()
    {
        try
        {
            var cache = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(FactoryTypeName, throwOnError: false)).FirstOrDefault(t => t is not null);
            var factory = cache?.GetProperty("ScriptFactory", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var create = factory?.GetType().GetInterfaces().Append(factory.GetType())
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                .FirstOrDefault(m => m.Name == "CreateNewBlankScript" && m.GetParameters() is { Length: 1 } p && p[0].ParameterType.IsEnum && Enum.IsDefined(p[0].ParameterType, "Sql"));
            if (create is null)
            {
                return "script factory: no CreateNewBlankScript(ScriptType)";
            }

            create.Invoke(factory, new[] { Enum.Parse(create.GetParameters()[0].ParameterType, "Sql") });
            return null;
        }
        catch (Exception exception) when (exception is TargetInvocationException or ArgumentException or AmbiguousMatchException)
        {
            return "script factory: " + (exception.InnerException ?? exception).GetType().Name;
        }
    }

    /// <summary>Replaces what the user's new-query template put there.</summary>
    private static bool TryFill(ITextBuffer buffer, string text)
    {
        var all = new Span(0, buffer.CurrentSnapshot.Length);
        if (buffer.IsReadOnly(all))
        {
            return false;
        }

        using var edit = buffer.CreateEdit();
        return edit.Replace(all, text) && edit.Apply() is not null;
    }
}

/// <summary>What to reopen: a version, and the connection it was recorded on.</summary>
internal sealed class HistoryChoice(long versionId, string? server, string? database)
{
    public long VersionId { get; } = versionId;

    public string? Server { get; } = server;

    public string? Database { get; } = database;
}

/// <summary>
/// The history window: a search box over the windows found, and the selected one's versions and text. Keyboard: type to
/// search; ↑/↓ move; Enter opens; Esc closes. Searches run in the engine; a newer search or selection supersedes an
/// older one, so a slow answer never overwrites a later one.
/// </summary>
internal sealed class HistoryWindow : DialogWindow
{
    private const int LongestPreview = 200_000;
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(250);

    private readonly JoinableTaskFactory _tasks;
    private readonly DispatcherTimer _delay = new() { Interval = SearchDelay };
    private readonly TextBox _search = new() { Margin = new Thickness(8, 8, 8, 2) };
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 4, 8, 4), Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Single };
    private readonly ComboBox _versions = new() { Margin = new Thickness(0, 0, 0, 4) };
    private readonly TextBox _preview = new()
    {
        IsReadOnly = true,
        FontFamily = new FontFamily("Consolas"),
        TextWrapping = TextWrapping.NoWrap,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    private readonly Button _open = Button("Open in new query");
    private readonly Button _delete = Button("Delete…");
    private readonly Button _deleteAll = Button("Delete all…");
    private int _searches;
    private int _answered;
    private bool _isClosed;
    private Action? _cancelSearch;
    private int _selections;
    private HistoryChoice? _choice;

    private HistoryWindow(JoinableTaskFactory tasks)
    {
        _tasks = tasks;
        Title = "SQL Companion - SQL history";
        Width = 1000;
        Height = 640;
        MinWidth = 600;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        HasMinimizeButton = false;

        _list.ItemTemplate = RowTemplate();
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        _list.SelectionChanged += (_, _) => Run(ShowSelectedAsync);
        _list.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_list, source) is ListBoxItem)
            {
                Accept(); // a row, not the scroll bar
            }
        };
        _versions.SelectionChanged += (_, _) => Run(ShowTextAsync);
        _search.TextChanged += (_, _) => { _delay.Stop(); _delay.Start(); };
        _delay.Tick += (_, _) => { _delay.Stop(); Run(SearchAsync); };
        _open.Click += (_, _) => Accept();
        _delete.Click += (_, _) => Run(() => DeleteAsync(all: false));
        _deleteAll.Click += (_, _) => Run(() => DeleteAsync(all: true));
        PreviewKeyDown += OnKey;
        Closed += (_, _) => { _delay.Stop(); _isClosed = true; };
        Loaded += (_, _) => { _search.Focus(); Run(SearchAsync); };

        var hint = new TextBlock
        {
            Margin = new Thickness(8, 0, 8, 4),
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
            Text = "Words in any order, \"exact words\", and: server:  db:  file:  after:2026-12-31  before:today  after:7d",
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8) };
        buttons.Children.Add(_deleteAll);
        buttons.Children.Add(_delete);
        buttons.Children.Add(_open);

        var detail = new DockPanel { Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(_versions, Dock.Top);
        detail.Children.Add(_versions);
        detail.Children.Add(_preview);
        var panes = new Grid { Margin = new Thickness(8, 0, 8, 0) };
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        Grid.SetColumn(detail, 1);
        panes.Children.Add(_list);
        panes.Children.Add(detail);

        var layout = new DockPanel();
        foreach (var (element, dock) in new (FrameworkElement, Dock)[] { (_search, Dock.Top), (hint, Dock.Top), (buttons, Dock.Bottom), (_status, Dock.Bottom) })
        {
            DockPanel.SetDock(element, dock);
            layout.Children.Add(element);
        }

        layout.Children.Add(panes);
        Content = layout;
        UpdateButtons();
    }

    /// <summary>The version to open; null when the window was only closed.</summary>
    public static HistoryChoice? Choose(JoinableTaskFactory tasks)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var window = new HistoryWindow(tasks);
        window.ShowModal();
        return window._choice;
    }

    private async Task SearchAsync()
    {
        var search = ++_searches;
        var selected = (_list.SelectedItem as Row)?.Entry.TabId;
        EngineHistoryResults results;
        _cancelSearch?.Invoke(); // the engine stops reading for a search nobody waits for
        using (var timeout = new CancellationTokenSource(HistoryCommand.Timeout))
        {
            _cancelSearch = timeout.Cancel;
            results = await EngineHost.Engine.SearchHistoryAsync(_search.Text, timeout.Token);
            await _tasks.SwitchToMainThreadAsync();
            if (search == _searches)
            {
                _cancelSearch = null;
            }
        }

        if (search != _searches || _isClosed)
        {
            return;
        }

        _answered = search;

        var rows = results.Entries.Select(e => new Row(e)).ToList();
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(r => r.Entry.TabId == selected) ?? rows.FirstOrDefault();
        _status.Text = (results.Problem, rows.Count) switch
        {
            ({ } problem, _) => problem,
            (_, 0) when _search.Text.Trim().Length == 0 => "Nothing recorded yet: a query is recorded two seconds after you stop typing.",
            (_, 0) => "No match.",
            _ => $"{rows.Count}{(results.IsTruncated ? " most recent" : string.Empty)} quer{(rows.Count == 1 ? "y" : "ies")}.",
        } + (results.Problem is null && !results.IsRecording ? " Recording is turned off (history.json)." : string.Empty);
        UpdateButtons();
    }

    private async Task ShowSelectedAsync()
    {
        var selection = ++_selections;
        _versions.ItemsSource = null; // the previous window's versions must not be opened by accident
        UpdateButtons();
        if (_list.SelectedItem is not Row row)
        {
            _preview.Text = string.Empty;
            return;
        }

        IReadOnlyList<EngineHistoryVersion> versions;
        using (var timeout = new CancellationTokenSource(HistoryCommand.Timeout))
        {
            versions = await EngineHost.Engine.GetHistoryVersionsAsync(row.Entry.TabId, timeout.Token);
        }

        await _tasks.SwitchToMainThreadAsync();
        if (selection != _selections || _isClosed)
        {
            return;
        }

        var items = versions.Select(v => new VersionItem(v)).ToList();
        _versions.ItemsSource = items;
        _versions.SelectedItem = items.FirstOrDefault(i => i.Version.VersionId == row.Entry.VersionId) ?? items.FirstOrDefault(); // shows its text
    }

    private async Task ShowTextAsync()
    {
        UpdateButtons();
        if (_versions.SelectedItem is not VersionItem item)
        {
            return;
        }

        string? text;
        using (var timeout = new CancellationTokenSource(HistoryCommand.Timeout))
        {
            text = await EngineHost.Engine.GetHistoryTextAsync(item.Version.VersionId, timeout.Token);
        }

        await _tasks.SwitchToMainThreadAsync();
        if (ReferenceEquals(_versions.SelectedItem, item))
        {
            _preview.Text = text switch
            {
                null => "(this version could not be read)",
                { Length: > LongestPreview } => text.Substring(0, LongestPreview) + Environment.NewLine + "… (the rest opens with the query)",
                _ => text,
            };
        }
    }

    private async Task DeleteAsync(bool all)
    {
        var row = _list.SelectedItem as Row;
        if (!all && row is null)
        {
            return;
        }

        var question = all
            ? "Delete the whole SQL history, including queries this search does not show? This cannot be undone."
            : $"Delete {row!.Entry.Title} and its {row.Entry.Versions} version(s) from the history? This cannot be undone.";
        if (MessageBox.Show(this, question, Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return;
        }

        bool deleted;
        using (var timeout = new CancellationTokenSource(HistoryCommand.Timeout))
        {
            deleted = await EngineHost.Engine.DeleteHistoryAsync(all ? null : row!.Entry.TabId, timeout.Token);
        }

        await _tasks.SwitchToMainThreadAsync();
        await SearchAsync();
        if (!deleted)
        {
            _status.Text = "Nothing was deleted: the history is busy or unavailable. Try again.";
        }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up when _search.IsKeyboardFocusWithin && _list.Items.Count > 0:
                _list.SelectedIndex = Math.Max(0, Math.Min(_list.Items.Count - 1, _list.SelectedIndex + (e.Key == Key.Down ? 1 : -1)));
                _list.ScrollIntoView(_list.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter when _search.IsKeyboardFocusWithin || _list.IsKeyboardFocusWithin:
                Accept();
                e.Handled = true;
                break;
            case Key.Escape when !_versions.IsDropDownOpen:
                Close();
                e.Handled = true;
                break;
        }
    }

    private void Accept()
    {
        // Only what the window shows: nothing opens while a search or the row's versions are still on their way.
        if (!_delay.IsEnabled && _answered == _searches && _versions.SelectedItem is VersionItem { Version: var version })
        {
            _choice = new HistoryChoice(version.VersionId, version.Server, version.Database);
            Close();
        }
    }

    private void UpdateButtons()
    {
        _open.IsEnabled = _versions.SelectedItem is not null;
        _delete.IsEnabled = _list.SelectedItem is not null;
        _deleteAll.IsEnabled = _list.Items.Count > 0;
    }

    private void Run(Func<Task> work) => _ = _tasks.RunAsync(async () =>
    {
        try
        {
            await work();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SpikeLog.Info($"SQL history: {exception.GetType().Name} in the window.");
        }
    });

    private static Button Button(string text) => new() { Content = text, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4) };

    private static DataTemplate RowTemplate()
    {
        var heading = new FrameworkElementFactory(typeof(TextBlock));
        heading.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Heading)));
        heading.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var summary = new FrameworkElementFactory(typeof(TextBlock));
        summary.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Summary)));
        summary.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        summary.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
        summary.SetValue(OpacityProperty, 0.75);
        var lines = new FrameworkElementFactory(typeof(StackPanel));
        lines.SetValue(MarginProperty, new Thickness(2, 3, 2, 3));
        lines.SetBinding(ToolTipProperty, new Binding(nameof(Row.Path)));
        lines.AppendChild(heading);
        lines.AppendChild(summary);
        return new DataTemplate { VisualTree = lines };
    }

    private static string Where(string? server, string? database) => server is null ? string.Empty : $" · {server}{(database is null ? string.Empty : "/" + database)}";

    private static string When(DateTimeOffset time) => time.LocalDateTime.ToString("g", CultureInfo.CurrentCulture);

    private sealed class Row(EngineHistoryEntry entry)
    {
        public EngineHistoryEntry Entry { get; } = entry;

        public string Heading => $"{When(Entry.SavedAt)} · {Entry.Title}{(Entry.IsClosed ? string.Empty : " (open)")}{Where(Entry.Server, Entry.Database)}";

        public string Summary => Entry.Summary;

        public string? Path => Entry.Path;
    }

    private sealed class VersionItem(EngineHistoryVersion version)
    {
        public EngineHistoryVersion Version { get; } = version;

        public override string ToString() => When(Version.SavedAt) + Where(Version.Server, Version.Database);
    }
}
