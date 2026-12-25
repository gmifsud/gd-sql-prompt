using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// HIS-002: <b>Tools → SQL Companion: Query history</b> searches what was recorded and opens the chosen text in a new
/// window. Opening never runs anything, and the new window is not connected, so a script recorded on one server cannot
/// land on another unnoticed (docs/history.md). Messages carry reasons only, never names or SQL.
/// </summary>
internal static class HistoryCommand
{
    /// <summary>How long SSMS may take to show the window it was asked for.</summary>
    private static readonly TimeSpan OpenWithin = TimeSpan.FromSeconds(5);

    public static async Task<(bool Ok, string Message)> RunAsync(System.IServiceProvider services, JoinableTaskFactory joinableTaskFactory)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        return HistoryWindow.Choose(joinableTaskFactory) is { } text
            ? await OpenDisconnectedAsync(services, joinableTaskFactory, text, "Query history")
            : (true, "Query history: closed.");
    }

    /// <summary>
    /// SSMS connects a new query window by itself unless its script factory's public <c>OpenFileMode</c> is
    /// <c>Disconnected</c> while the window is created. When that cannot be set nothing is opened: SSMS would pick a server.
    /// </summary>
    /// <param name="text">What to put in the window.</param>
    /// <param name="command">The user's command, which messages start with.</param>
    internal static async Task<(bool Ok, string Message)> OpenDisconnectedAsync(System.IServiceProvider services, JoinableTaskFactory joinableTaskFactory, string text, string command)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        var before = HistoryRecorder.LastOpened;
        if (CreateDisconnected() is not { } created)
        {
            return (false, $"{command}: this version of SSMS cannot open a window without connecting it. Use Copy in Query history instead.");
        }

        // The text goes only into the very window SSMS created, once it is the active one. The user may switch to another
        // query meanwhile, whose text must not be replaced.
        IWpfTextView? view = null;
        for (var waited = TimeSpan.Zero; waited < OpenWithin; waited += TimeSpan.FromMilliseconds(100))
        {
            view = ReferenceEquals(ConnectionTracker.ActiveQueryEditor(), created) ? SqlFormatCommand.ActiveSqlView(services).View : null;
            if (view is not null && !ReferenceEquals(HistoryRecorder.LastOpened, before) && ReferenceEquals(HistoryRecorder.LastOpened, view))
            {
                break;
            }

            view = null;
            await Task.Delay(100);
            await joinableTaskFactory.SwitchToMainThreadAsync();
        }

        if (view is null)
        {
            return (false, $"{command}: the new query window did not come to the front, so it was left as it is. Use Copy in Query history instead.");
        }

        if (ConnectionTracker.ReadConnection(created) is not null)
        {
            return (false, $"{command}: SSMS connected the new window, so it was left empty. Use Copy in Query history instead, and check the server.");
        }

        view.TextBuffer.Replace(new Span(0, view.TextBuffer.CurrentSnapshot.Length), text); // SSMS's new-query template goes
        view.Caret.MoveTo(new SnapshotPoint(view.TextBuffer.CurrentSnapshot, 0));
        view.Caret.EnsureVisible();
        return (true, $"{command}: opened in a new window that is not connected. Nothing was run.");
    }

    /// <returns>SSMS's control for the new window; null when there is none.</returns>
    private static object? CreateDisconnected()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var factory = ConnectionTracker.ScriptFactory();
        var mode = factory?.GetType().GetProperty("OpenFileMode", BindingFlags.Public | BindingFlags.Instance);
        var create = factory?.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "CreateNewBlankScript" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsEnum);
        if (mode is not { CanRead: true, CanWrite: true, PropertyType.IsEnum: true } || create is null || !Enum.IsDefined(mode.PropertyType, "Disconnected"))
        {
            return null;
        }

        try
        {
            var usual = mode.GetValue(factory);
            mode.SetValue(factory, Enum.Parse(mode.PropertyType, "Disconnected"));
            try
            {
                return create.Invoke(factory, [Enum.Parse(create.GetParameters()[0].ParameterType, "Sql")]);
            }
            finally
            {
                mode.SetValue(factory, usual); // the user's own new windows connect as always
            }
        }
        catch (Exception exception) when (exception is TargetInvocationException or ArgumentException)
        {
            SpikeLog.Info($"Query history: SSMS could not create a window ({(exception.InnerException ?? exception).GetType().Name}).");
            return null;
        }
    }
}

/// <summary>
/// The dialog: search text and filters over a list, with a preview. Keyboard: type to search; ↑/↓ move; Enter opens;
/// Delete, in the list, deletes the entry; Esc closes. A search runs in the engine, one at a time; only the answer to
/// the latest question is shown.
/// </summary>
internal sealed class HistoryWindow : DialogWindow
{
    private const string Caption = "SQL Companion - Query history";
    private const string AllServers = "All servers";
    private const string AllDatabases = "All databases";

    /// <summary>A preview, not an editor: WPF's text box slows down with megabytes. Open and Copy take everything.</summary>
    private const int PreviewLength = 100_000;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly (string Label, Func<DateTimeOffset?> From)[] Periods =
    [
        ("Any time", () => null),
        ("Today", () => new DateTimeOffset(DateTime.Today)),
        ("Last 7 days", () => new DateTimeOffset(DateTime.Today.AddDays(-6))),
        ("Last 30 days", () => new DateTimeOffset(DateTime.Today.AddDays(-29))),
    ];

    private readonly JoinableTaskFactory _joinableTaskFactory;
    private readonly TextBox _search = new() { Padding = new Thickness(2) };
    private readonly ComboBox _server = new() { MinWidth = 150, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ComboBox _database = new() { MinWidth = 130, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ComboBox _period = new() { MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
    private readonly CheckBox _closedOnly = new() { Content = "_Closed without saving", VerticalAlignment = VerticalAlignment.Center };
    private readonly ListView _list = new() { SelectionMode = SelectionMode.Single };
    private readonly TextBlock _origin = new() { Margin = new Thickness(0, 6, 0, 4), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _preview = new()
    {
        IsReadOnly = true,
        FontFamily = new FontFamily("Consolas"),
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        IsInactiveSelectionHighlightEnabled = true,
    };

    private readonly TextBlock _found = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _open = NewButton("_Open in new window");
    private readonly Button _copy = NewButton("Cop_y");
    private readonly Button _delete = NewButton("_Delete entry...");
    private readonly Button _deleteServer = NewButton("Delete for this _server...");
    private readonly Button _deleteAll = NewButton("Delete _all...");
    private readonly DispatcherTimer _typing;

    private IReadOnlyList<(string Server, string Database)> _places = [];
    private bool _isFilling;
    private bool _isSearching;
    private bool _isClosed;
    private bool _opensWhenFound;
    private int _asked;
    private string? _chosen;

    private HistoryWindow(JoinableTaskFactory joinableTaskFactory)
    {
        _joinableTaskFactory = joinableTaskFactory;
        Title = Caption;
        Width = 980;
        Height = 660;
        MinWidth = 640;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        HasMinimizeButton = false;

        // SSMS's own dialog colours, light or dark.
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true);
        SetResourceReference(BackgroundProperty, ThemedDialogColors.WindowPanelBrushKey);
        SetResourceReference(ForegroundProperty, ThemedDialogColors.WindowPanelTextBrushKey);

        // The themed styles leave out lists with columns, and the word found in a preview without focus.
        _list.Style = new Style(typeof(ListView));
        _list.SetResourceReference(BackgroundProperty, ThemedDialogColors.WindowPanelBrushKey);
        _list.SetResourceReference(ForegroundProperty, ThemedDialogColors.WindowPanelTextBrushKey);
        _list.ItemContainerStyle = RowStyle();
        _preview.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = SystemColors.HighlightBrush;
        _preview.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = SystemColors.HighlightTextBrush;

        AutomationProperties.SetName(_search, "Search text");
        AutomationProperties.SetName(_server, "Server");
        AutomationProperties.SetName(_database, "Database");
        AutomationProperties.SetName(_period, "Period");
        AutomationProperties.SetName(_list, "History entries");
        AutomationProperties.SetName(_preview, "Preview");
        _list.View = Columns();
        _period.ItemsSource = Periods.Select(p => p.Label).ToList();
        _period.SelectedIndex = 0;
        FillPlaces();
        Content = Arrange();
        ShowSelected();

        _typing = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
        _typing.Tick += (_, _) => RequestSearch();
        _search.TextChanged += (_, _) => { _opensWhenFound = false; _typing.Stop(); _typing.Start(); };
        _server.SelectionChanged += (_, _) => OnServerChanged();
        _database.SelectionChanged += (_, _) => OnFilterChanged();
        _period.SelectionChanged += (_, _) => OnFilterChanged();
        _closedOnly.Click += (_, _) => RequestSearch();
        _list.SelectionChanged += (_, _) => ShowSelected();
        _list.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_list, source) is ListViewItem) // not a header
            {
                Run(OpenAsync);
            }
        };
        _open.Click += (_, _) => Run(OpenAsync);
        _copy.Click += (_, _) => Run(CopyAsync);
        _delete.Click += (_, _) => DeleteEntry();
        _deleteServer.Click += (_, _) => DeleteServer();
        _deleteAll.Click += (_, _) => DeleteEverything();
        PreviewKeyDown += OnKey;
        Loaded += (_, _) => { _search.Focus(); Refresh(); };
        Closed += (_, _) => { _isClosed = true; _typing.Stop(); };
    }

    private Row? Selected => _list.SelectedItem as Row;

    /// <summary>The text to open; null when closed without choosing one.</summary>
    public static string? Choose(JoinableTaskFactory joinableTaskFactory)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var window = new HistoryWindow(joinableTaskFactory);
        window.ShowModal();
        return window._chosen;
    }

    // ───────────────────────────── searching ─────────────────────────────

    private void Refresh()
    {
        RequestSearch();
        Run(async () =>
        {
            using var timeout = new CancellationTokenSource(Timeout);
            var places = await EngineHost.Engine.GetHistoryPlacesAsync(timeout.Token);
            var status = await EngineHost.Engine.GetHistoryStatusAsync(timeout.Token);
            await _joinableTaskFactory.SwitchToMainThreadAsync();
            _places = places;
            var server = _server.SelectedItem as string;
            FillPlaces();
            _status.Text = $"Recording is {status}. Kept on this PC, encrypted for your Windows account.";
            if (!string.Equals(server, _server.SelectedItem as string, StringComparison.Ordinal))
            {
                RequestSearch(); // the server that was filtered on has no entries left
            }
        });
    }

    private void OnServerChanged()
    {
        if (!_isFilling)
        {
            FillPlaces();
            RequestSearch();
        }
    }

    private void OnFilterChanged()
    {
        if (!_isFilling)
        {
            RequestSearch();
        }
    }

    private void FillPlaces()
    {
        _isFilling = true;
        var server = Fill(_server, AllServers, _places.Select(p => p.Server));
        Fill(_database, AllDatabases, _places.Where(p => server == AllServers || Same(p.Server, server)).Select(p => p.Database));
        _isFilling = false;

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        static string Fill(ComboBox box, string all, IEnumerable<string> names)
        {
            var selected = box.SelectedItem as string ?? all;
            var items = new[] { all }.Concat(names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)).ToList();
            box.ItemsSource = items;
            box.SelectedIndex = Math.Max(0, items.FindIndex(i => Same(i, selected)));
            return items[box.SelectedIndex];
        }
    }

    private void RequestSearch()
    {
        _typing.Stop();
        _asked++;
        if (!_isSearching)
        {
            _isSearching = true;
            Run(SearchAsync);
        }
    }

    private async Task SearchAsync()
    {
        try
        {
            int asked;
            do
            {
                asked = _asked;
                var query = new EngineHistoryQuery
                {
                    Text = _search.Text.Length == 0 ? null : _search.Text,
                    Server = _server.SelectedIndex > 0 ? (string)_server.SelectedItem : null,
                    Database = _database.SelectedIndex > 0 ? (string)_database.SelectedItem : null,
                    From = Periods[Math.Max(0, _period.SelectedIndex)].From(),
                    ClosedUnsavedOnly = _closedOnly.IsChecked == true,
                };
                using var timeout = new CancellationTokenSource(Timeout);
                var (entries, problem) = await EngineHost.Engine.SearchHistoryAsync(query, timeout.Token);
                await _joinableTaskFactory.SwitchToMainThreadAsync();
                if (asked == _asked && !_isClosed)
                {
                    Show(entries, problem, query.Limit);
                }
            }
            while (asked != _asked && !_isClosed);
        }
        finally
        {
            _isSearching = false;
        }
    }

    private void Show(IReadOnlyList<EngineHistoryEntry> entries, string? problem, int limit)
    {
        var selected = Selected?.Entry.Id;
        var rows = entries.Select(e => new Row(e)).ToList();
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(r => r.Entry.Id == selected) ?? rows.FirstOrDefault();
        if (_list.SelectedItem is not null)
        {
            _list.ScrollIntoView(_list.SelectedItem);
        }

        _found.Text = problem is not null ? $"Cannot search: {problem}."
            : rows.Count == 0 ? "Nothing found."
            : rows.Count >= limit ? $"The newest {rows.Count}. Search or filter to reach older ones."
            : rows.Count == 1 ? "1 query." : $"{rows.Count} queries.";
        if (_opensWhenFound)
        {
            _opensWhenFound = false;
            Run(OpenAsync);
        }
    }

    // ───────────────────────────── the selected entry ─────────────────────────────

    private void ShowSelected()
    {
        var row = Selected;
        _open.IsEnabled = _copy.IsEnabled = _delete.IsEnabled = row is not null;
        _deleteServer.IsEnabled = row?.Entry.Server is not null;
        _preview.Text = string.Empty;
        var origin = row is null ? " "
            : (row.Entry.Server is null ? "Recorded without a known connection." : $"Recorded on {row.Place}.")
                + " Opens without a connection, and nothing is run."
                + (row.Entry.IsMasked ? " Passwords were replaced with '***'." : string.Empty);
        _origin.Text = origin;
        if (row is null)
        {
            return;
        }

        var term = _search.Text;
        Run(async () =>
        {
            var (text, problem) = await GetTextAsync(row);
            if (!ReferenceEquals(row, Selected))
            {
                return;
            }

            if (text is null)
            {
                _preview.Text = $"({problem})";
                return;
            }

            // Of a very long text, the part with the match.
            var match = term.Length == 0 ? -1 : text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            var start = match + term.Length <= PreviewLength ? 0 : Math.Min(match, text.Length - PreviewLength / 2);
            _preview.Text = text.Length <= PreviewLength ? text : text.Substring(start, Math.Min(PreviewLength, text.Length - start));
            if (text.Length > PreviewLength)
            {
                _origin.Text = origin + $" The preview shows part of its {text.Length:N0} characters; Open and Copy take all of them.";
            }

            if (match >= 0)
            {
                _preview.Select(match - start, term.Length);
                _preview.ScrollToLine(Math.Max(0, _preview.GetLineIndexFromCharacterIndex(match - start)));
            }
        });
    }

    private async Task<(string? Text, string? Problem)> GetTextAsync(Row row)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        var result = await EngineHost.Engine.GetHistoryTextAsync(row.Entry.Id, timeout.Token);
        await _joinableTaskFactory.SwitchToMainThreadAsync();
        return result;
    }

    private async Task OpenAsync()
    {
        if (Selected is not { } row)
        {
            return;
        }

        var (text, problem) = await GetTextAsync(row);
        if (text is null)
        {
            _found.Text = $"Cannot open: {problem}.";
        }
        else if (!_isClosed)
        {
            _chosen = text;
            Close();
        }
    }

    private async Task CopyAsync()
    {
        if (Selected is not { } row)
        {
            return;
        }

        var (text, problem) = await GetTextAsync(row);
        try
        {
            if (text is not null)
            {
                Clipboard.SetDataObject(text, copy: true);
            }

            _found.Text = text is null ? $"Cannot copy: {problem}." : "Copied.";
        }
        catch (ExternalException)
        {
            _found.Text = "Cannot copy: another program is using the clipboard. Try again.";
        }
    }

    // ───────────────────────────── deleting ─────────────────────────────

    private void DeleteEntry()
    {
        if (Selected is { } row)
        {
            Delete(
                row.Entry.Times > 1 ? $"Delete this query from the history, all {row.Entry.Times} times it was recorded?" : "Delete this query from the history?",
                EngineHistoryScope.Entry, row.Entry.Id, null);
        }
    }

    private void DeleteServer()
    {
        if (Selected?.Entry.Server is { } server)
        {
            Delete($"Delete everything recorded on {server}, whatever the filters show?", EngineHistoryScope.Server, null, server);
        }
    }

    private void DeleteEverything() =>
        Delete("Delete the whole query history, for every server?", EngineHistoryScope.All, null, null);

    private void Delete(string question, EngineHistoryScope scope, long? id, string? server)
    {
        if (MessageBox.Show(this, question + Environment.NewLine + "This cannot be undone.", Caption, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return;
        }

        Run(async () =>
        {
            using var timeout = new CancellationTokenSource(Timeout);
            var problem = await EngineHost.Engine.DeleteHistoryAsync(scope, id, server, timeout.Token);
            await _joinableTaskFactory.SwitchToMainThreadAsync();
            SpikeLog.Info($"History: delete {scope}, {(problem is null ? "done" : "failed")}.");
            if (problem is not null)
            {
                MessageBox.Show(this, $"Not deleted: {problem}.", Caption, MessageBoxButton.OK, MessageBoxImage.Error);
            }

            Refresh();
        });
    }

    // ───────────────────────────── window ─────────────────────────────

    /// <summary>Runs in the background of the open dialog; a failure is shown, never thrown into SSMS.</summary>
    private void Run(Func<Task> work) => _ = _joinableTaskFactory.RunAsync(async () =>
    {
        try
        {
            await work();
        }
#pragma warning disable CA1031 // Nobody awaits this: it would vanish, or end SSMS.
        catch (Exception exception)
        {
            await _joinableTaskFactory.SwitchToMainThreadAsync();
            SpikeLog.Info($"Query history: failed ({exception.GetType().Name}).");
            _found.Text = $"Something went wrong ({exception.GetType().Name}).";
        }
#pragma warning restore CA1031
    });

    private void OnKey(object sender, KeyEventArgs e)
    {
        var focus = Keyboard.FocusedElement;
        switch (e.Key)
        {
            case Key.Down or Key.Up when ReferenceEquals(focus, _search):
                if (_list.Items.Count > 0)
                {
                    _list.SelectedIndex = Math.Max(0, Math.Min(_list.Items.Count - 1, _list.SelectedIndex + (e.Key == Key.Down ? 1 : -1)));
                    _list.ScrollIntoView(_list.SelectedItem);
                }

                e.Handled = true;
                break;
            case Key.Enter when ReferenceEquals(focus, _search) && (_typing.IsEnabled || _isSearching):
                RequestSearch();
                _opensWhenFound = true; // what is listed now is not yet what was typed
                e.Handled = true;
                break;
            case Key.Enter when ReferenceEquals(focus, _search) || focus is ListViewItem:
                Run(OpenAsync);
                e.Handled = true;
                break;
            case Key.Delete when focus is ListViewItem:
                DeleteEntry();
                e.Handled = true;
                break;
            case Key.Escape when !_server.IsDropDownOpen && !_database.IsDropDownOpen && !_period.IsDropDownOpen:
                Close();
                e.Handled = true;
                break;
        }
    }

    private Grid Arrange()
    {
        var filters = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) };
        foreach (var filter in new UIElement[] { _server, _database, _period, _closedOnly })
        {
            filters.Children.Add(filter);
        }

        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var button in new[] { _open, _copy, _delete, _deleteServer, _deleteAll })
        {
            buttons.Children.Add(button);
        }

        var hint = new TextBlock { Text = "Type to search · ↑↓ move · Enter open · Esc close", Opacity = 0.75, Margin = new Thickness(0, 6, 0, 0) };
        var splitter = new GridSplitter { Height = 5, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        var grid = new Grid { Margin = new Thickness(10) };
        var rows = new (UIElement Element, GridLength Height)[]
        {
            (_search, GridLength.Auto), (filters, GridLength.Auto), (_list, new GridLength(3, GridUnitType.Star)), (splitter, GridLength.Auto),
            (_preview, new GridLength(2, GridUnitType.Star)), (_origin, GridLength.Auto), (_found, GridLength.Auto), (buttons, GridLength.Auto),
            (hint, GridLength.Auto), (_status, GridLength.Auto),
        };
        foreach (var (element, height) in rows)
        {
            Grid.SetRow(element, grid.RowDefinitions.Count);
            grid.RowDefinitions.Add(new RowDefinition { Height = height, MinHeight = height.IsStar ? 80 : 0 });
            grid.Children.Add(element);
        }

        return grid;
    }

    private static GridView Columns()
    {
        var view = new GridView { ColumnHeaderContainerStyle = HeaderStyle() };
        foreach (var (header, property, width) in new[]
        {
            ("When", nameof(Row.When), 125.0), ("What", nameof(Row.What), 60.0), ("Times", nameof(Row.Times), 45.0),
            ("Server and database", nameof(Row.Place), 210.0), ("Window", nameof(Row.Window), 130.0), ("Query", nameof(Row.Query), 330.0),
        })
        {
            view.Columns.Add(new GridViewColumn { Header = header, DisplayMemberBinding = new Binding(property), Width = width });
        }

        return view;
    }

    private static Style RowStyle()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new Thickness(0, 2, 0, 2));
        border.AppendChild(new FrameworkElementFactory(typeof(GridViewRowPresenter)));
        var style = new Style(typeof(ListViewItem));
        style.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension(ThemedDialogColors.WindowPanelTextBrushKey)));
        style.Setters.Add(new Setter(TemplateProperty, new ControlTemplate(typeof(ListViewItem)) { VisualTree = border }));
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(BackgroundProperty, SystemColors.HighlightBrush));
        selected.Setters.Add(new Setter(ForegroundProperty, SystemColors.HighlightTextBrush));
        style.Triggers.Add(selected);
        return style;
    }

    private static Style HeaderStyle()
    {
        var text = new FrameworkElementFactory(typeof(ContentPresenter));
        text.SetValue(MarginProperty, new Thickness(6, 3, 6, 3));
        var gripper = new FrameworkElementFactory(typeof(Thumb), "PART_HeaderGripper"); // the name by which WPF resizes the column
        gripper.SetValue(WidthProperty, 8.0);
        gripper.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Right);
        gripper.SetValue(CursorProperty, Cursors.SizeWE);
        var line = new FrameworkElementFactory(typeof(Border));
        line.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        gripper.SetValue(TemplateProperty, new ControlTemplate(typeof(Thumb)) { VisualTree = line });
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetResourceReference(Panel.BackgroundProperty, ThemedDialogColors.WindowPanelBrushKey);
        grid.AppendChild(text);
        grid.AppendChild(gripper);
        var style = new Style(typeof(GridViewColumnHeader));
        style.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension(ThemedDialogColors.WindowPanelTextBrushKey)));
        style.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
        style.Setters.Add(new Setter(TemplateProperty, new ControlTemplate(typeof(GridViewColumnHeader)) { VisualTree = grid }));
        return style;
    }

    private static Button NewButton(string text) => new() { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 3, 10, 3) };

    private sealed class Row
    {
        public Row(EngineHistoryEntry entry) => Entry = entry;

        public EngineHistoryEntry Entry { get; }

        public string When => Entry.At.LocalDateTime.ToString("g", System.Globalization.CultureInfo.CurrentCulture);

        public string What => Entry.Kind switch
        {
            EngineHistoryEvent.Executed => "Run",
            EngineHistoryEvent.Closed => "Closed",
            _ => "Edited",
        };

        public int Times => Entry.Times;

        public string Place => Entry.Server is null ? "(not known)" : $"{Entry.Server} / {Entry.Database}";

        public string Window => Entry.WindowName;

        public string Query => Entry.FirstLine;

        public override string ToString() => $"{What}, {When}, {Query}"; // read out by screen readers
    }
}
