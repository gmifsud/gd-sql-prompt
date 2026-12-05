using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// CMP-009: <b>Tools → SQL Companion: Pick columns</b> lists the columns available at the caret; the ticked ones are
/// inserted in the list's order (sources as written, then each source's column order), whatever order they were ticked
/// in, joined by <c>", "</c>, replacing the word being typed. One undo step, applied only to the snapshot the engine
/// saw. Messages carry counts and reasons, never object names.
/// </summary>
internal static class ColumnPickerCommand
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<(bool Ok, string Message)> RunAsync(System.IServiceProvider services, JoinableTaskFactory joinableTaskFactory)
    {
        await joinableTaskFactory.SwitchToMainThreadAsync();
        var (view, problem) = SqlFormatCommand.ActiveSqlView(services);
        if (view is null)
        {
            return (false, "Pick columns: " + problem);
        }

        var buffer = view.TextBuffer;
        if (EngineHost.UriOf(buffer) is not { } uri)
        {
            return (false, "Pick columns: this query window is not tracked by the engine yet; type a character and try again.");
        }

        if (view.Caret.Position.Point.GetPoint(buffer, PositionAffinity.Predecessor) is not { } caret)
        {
            return (false, "Pick columns: the caret is not in the query text.");
        }

        var snapshot = buffer.CurrentSnapshot;
        ConnectionTracker.Refresh(buffer);
        EngineColumnPick pick;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            pick = await EngineHost.Engine.PickColumnsAsync(uri, new DocumentText(snapshot.GetText(), snapshot), caret.Position, timeout.Token);
        }

        await joinableTaskFactory.SwitchToMainThreadAsync();
        if (pick.Columns.Count == 0)
        {
            return (false, $"Pick columns: {pick.Problem ?? "no columns here"}.");
        }

        var chosen = ColumnPickerWindow.Choose(pick.Columns);
        if (chosen.Count == 0)
        {
            return (true, "Pick columns: cancelled.");
        }

        var text = string.Join(", ", chosen.Select(c => c.InsertText));
        if (!ReferenceEquals(buffer.CurrentSnapshot, snapshot) || !ReferenceEquals(pick.Tag, snapshot))
        {
            return (false, "Pick columns: the query changed meanwhile; nothing was inserted. Try again.");
        }

        if (buffer.IsReadOnly(new Span(pick.Start, pick.Length)))
        {
            return (false, "Pick columns: the query window is read-only (is a query running?); nothing changed.");
        }

        using (var edit = buffer.CreateEdit())
        {
            edit.Replace(pick.Start, pick.Length, text);
            edit.Apply();
        }

        var end = new SnapshotPoint(buffer.CurrentSnapshot, pick.Start + text.Length);
        if (view.BufferGraph.MapUpToBuffer(end, PointTrackingMode.Positive, PositionAffinity.Predecessor, view.TextBuffer) is { } shown)
        {
            view.Caret.MoveTo(shown);
        }

        return (true, $"Pick columns: {chosen.Count} of {pick.Columns.Count} inserted, one undo step.");
    }
}

/// <summary>
/// The picker: a filter box over a ticked list. Keyboard: type to filter; ↑/↓ move; Space ticks or unticks the current
/// column; Ctrl+A ticks every shown column (unticks them if all are ticked); Enter inserts the ticked columns, or the
/// current one when none is ticked; Esc cancels. Mouse: click a box to tick, double-click a row to insert.
/// </summary>
internal sealed class ColumnPickerWindow : DialogWindow
{
    private readonly List<Row> _rows;
    private readonly ICollectionView _view;
    private readonly TextBox _filter = new() { Margin = new Thickness(8, 8, 8, 4) };
    private readonly ListBox _list = new() { Margin = new Thickness(8, 0, 8, 4), SelectionMode = SelectionMode.Single };
    private bool _accepted;

    private ColumnPickerWindow(IReadOnlyList<EngineColumn> columns)
    {
        Title = "SQL Companion - Pick columns";
        Width = 460;
        Height = 480;
        MinWidth = 300;
        MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        HasMinimizeButton = false;
        HasMaximizeButton = false;

        _rows = columns.Select(c => new Row(c)).ToList();
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = item => item is Row row && row.Matches(_filter.Text);
        _list.ItemsSource = _view;
        _list.ItemTemplate = RowTemplate();
        _list.MouseDoubleClick += (_, _) => Accept();
        _filter.TextChanged += (_, _) => { _view.Refresh(); SelectFirst(); };
        PreviewKeyDown += OnKey;

        var hint = new TextBlock
        {
            Margin = new Thickness(8, 0, 8, 8),
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
            Text = "Type to filter · ↑↓ move · Space tick · Ctrl+A tick all shown · Enter insert · Esc cancel",
        };
        var layout = new DockPanel();
        DockPanel.SetDock(_filter, Dock.Top);
        DockPanel.SetDock(hint, Dock.Bottom);
        layout.Children.Add(_filter);
        layout.Children.Add(hint);
        layout.Children.Add(_list);
        Content = layout;
        Loaded += (_, _) => { SelectFirst(); _filter.Focus(); };
    }

    /// <summary>The ticked columns in list order; empty when cancelled.</summary>
    public static IReadOnlyList<EngineColumn> Choose(IReadOnlyList<EngineColumn> columns)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var window = new ColumnPickerWindow(columns);
        window.ShowModal();
        if (!window._accepted)
        {
            return Array.Empty<EngineColumn>();
        }

        var ticked = window._rows.Where(r => r.IsChecked).Select(r => r.Column).ToList();
        return ticked.Count > 0 || window._list.SelectedItem is not Row current ? ticked : new[] { current.Column };
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up:
                Move(e.Key == Key.Down ? 1 : -1);
                e.Handled = true;
                break;
            case Key.Space when _list.SelectedItem is Row row:
                row.IsChecked = !row.IsChecked;
                e.Handled = true; // never typed into the filter: column names are filtered without spaces
                break;
            case Key.A when Keyboard.Modifiers == ModifierKeys.Control:
                var shown = _view.Cast<Row>().ToList();
                var tick = !shown.All(r => r.IsChecked);
                shown.ForEach(r => r.IsChecked = tick);
                e.Handled = true;
                break;
            case Key.Enter:
                Accept();
                e.Handled = true;
                break;
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
        }
    }

    private void Accept()
    {
        _accepted = true;
        Close();
    }

    private void Move(int by)
    {
        var shown = _view.Cast<Row>().ToList();
        if (shown.Count == 0)
        {
            return;
        }

        var index = _list.SelectedItem is Row row ? shown.IndexOf(row) : -1;
        _list.SelectedItem = shown[Math.Max(0, Math.Min(shown.Count - 1, index + by))];
        _list.ScrollIntoView(_list.SelectedItem);
    }

    private void SelectFirst()
    {
        _list.SelectedItem = _view.Cast<Row>().FirstOrDefault();
        if (_list.SelectedItem is not null)
        {
            _list.ScrollIntoView(_list.SelectedItem);
        }
    }

    private static DataTemplate RowTemplate()
    {
        var box = new FrameworkElementFactory(typeof(CheckBox));
        box.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(Row.IsChecked)) { Mode = BindingMode.TwoWay });
        box.SetValue(FocusableProperty, false);
        box.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Label)));
        name.SetValue(MarginProperty, new Thickness(6, 0, 12, 0));
        var type = new FrameworkElementFactory(typeof(TextBlock));
        type.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Detail)));
        type.SetValue(OpacityProperty, 0.7);
        var line = new FrameworkElementFactory(typeof(StackPanel));
        line.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        line.AppendChild(box);
        line.AppendChild(name);
        line.AppendChild(type);
        return new DataTemplate { VisualTree = line };
    }

    private sealed class Row : INotifyPropertyChanged
    {
        private bool _checked;

        public Row(EngineColumn column)
        {
            Column = column;
            Label = column.Source.Length == 0 ? column.Name : column.Source + "." + column.Name;
            Detail = column.Type is null ? string.Empty : column.Type + (column.Nullable switch { true => " NULL", false => " NOT NULL", _ => string.Empty });
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public EngineColumn Column { get; }

        public string Label { get; }

        public string Detail { get; }

        public bool IsChecked
        {
            get => _checked;
            set
            {
                if (_checked != value)
                {
                    _checked = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
                }
            }
        }

        public bool Matches(string filter) =>
            filter.Length == 0 || Label.IndexOf(filter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
