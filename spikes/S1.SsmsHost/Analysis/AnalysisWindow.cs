using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Outlining;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1.Analysis;

/// <summary>ANA-010: <b>Tools → SQL Companion: Analysis panel</b>, a window that docks beside the query windows.</summary>
[Guid("5c1b8a52-3f0e-4f0b-9a55-6e0f6d1f7b34")]
public sealed class AnalysisWindow : ToolWindowPane
{
    public AnalysisWindow()
        : base(null)
    {
        Caption = "SQL Companion - Analysis";
        Content = new AnalysisPanel();
    }
}

/// <summary>
/// The findings of the active query window: rule, severity, place and message, with the reason for the selected one below.
/// Enter or a double-click goes to the finding; <i>Fix</i> applies what the engine
/// proposes; the menus suppress it here or change how severe a rule is. It lists what the squiggles show and
/// follows them, so it needs no refresh button. Nothing here reaches the log: messages quote names from the query.
/// </summary>
internal sealed class AnalysisPanel : UserControl
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly TextBlock _summary = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _note = new() { Margin = new Thickness(8, 0, 8, 6), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly ListView _list = new() { SelectionMode = SelectionMode.Single, BorderThickness = new Thickness(0, 1, 0, 1) };
    private readonly GridViewColumn _message = new() { Header = "Message", DisplayMemberBinding = new Binding(nameof(FindingRow.Message)) };
    private readonly TextBlock _reason = new() { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
    private readonly Button _goTo = Button("Go to");
    private readonly Button _fix = Button("Fix");
    private readonly Button _fixAll = Button("Fix all");
    private readonly Button _severity = Button("Rule severity…");
    private readonly Button _allRules = Button("All rules…");

    private IReadOnlyDictionary<string, EngineRule> _rules = new Dictionary<string, EngineRule>();
    private IReadOnlyList<Finding>? _shown;
    private string? _uri;
    private bool _isListening;
    private int _ruleRequests;

    public AnalysisPanel()
    {
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true); // SSMS's own look, dark theme included
        SetResourceReference(BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
        SetResourceReference(ForegroundProperty, VsBrushes.ToolWindowTextKey);

        var columns = new GridView { AllowsColumnReorder = false };
        columns.Columns.Add(new GridViewColumn { Header = "Severity", Width = 90, DisplayMemberBinding = new Binding(nameof(FindingRow.SeverityText)) });
        columns.Columns.Add(new GridViewColumn { Header = "Rule", Width = 90, DisplayMemberBinding = new Binding(nameof(FindingRow.Code)) });
        columns.Columns.Add(new GridViewColumn { Header = "Location", Width = 110, DisplayMemberBinding = new Binding(nameof(FindingRow.Location)) });
        columns.Columns.Add(_message);
        _list.View = columns;
        AutomationProperties.SetName(_list, "Findings");
        _list.SizeChanged += (_, _) => _message.Width = Math.Max(200, _list.ActualWidth - 90 - 90 - 110 - SystemParameters.VerticalScrollBarWidth - 12);
        _list.SelectionChanged += (_, _) => ShowReason();
        _list.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_list, source) is ListViewItem)
            {
                GoTo(); // a row, not a column header or the scroll bar
            }
        };
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                GoTo();
                e.Handled = true;
            }
        };
        _list.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            if (_list.SelectedItem is FindingRow)
            {
                Run(() => OpenMenuAsync(_list, e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint, forSelected: true));
            }
        };
        _goTo.Click += (_, _) => GoTo();
        _fix.Click += (_, _) => Fix();
        _fixAll.Click += (_, _) => Run(FixAllAsync);
        _fixAll.ToolTip = "Applies every fix that needs no second look. Suggested names and brackets are left to you.";
        _severity.Click += (_, _) => Run(() => OpenMenuAsync(_severity, PlacementMode.Bottom, forSelected: true));
        _allRules.Click += (_, _) => Run(() => OpenMenuAsync(_allRules, PlacementMode.Bottom, forSelected: false));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_goTo);
        buttons.Children.Add(_fix);
        buttons.Children.Add(_fixAll);
        buttons.Children.Add(_severity);
        buttons.Children.Add(_allRules);
        var top = new DockPanel { Margin = new Thickness(8, 6, 8, 6) };
        DockPanel.SetDock(buttons, Dock.Right);
        top.Children.Add(buttons);
        top.Children.Add(_summary);

        var layout = new Grid();
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, new GridLength(3, GridUnitType.Star), GridLength.Auto, new GridLength(2, GridUnitType.Star) })
        {
            layout.RowDefinitions.Add(new RowDefinition { Height = height });
        }

        var splitter = new GridSplitter { Height = 4, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        var reason = new ScrollViewer { Content = _reason, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var row = 0;
        foreach (var element in new FrameworkElement[] { top, _note, _list, splitter, reason })
        {
            Grid.SetRow(element, row++);
            layout.Children.Add(element);
        }

        Content = layout;
        Loaded += (_, _) => Listen(true); // again whenever the panel is shown after being hidden behind a tab
        Unloaded += (_, _) => Listen(false);
        ShowReason();
    }

    private void Listen(bool on)
    {
        if (on != _isListening)
        {
            _isListening = on;
            if (on)
            {
                QueryFindings.AnyChanged += OnFindingsChanged;
                ConnectionTracker.WindowActivated += Refresh;
            }
            else
            {
                QueryFindings.AnyChanged -= OnFindingsChanged;
                ConnectionTracker.WindowActivated -= Refresh;
            }
        }

        if (on)
        {
            Refresh();
        }
    }

    private void OnFindingsChanged(string uri) => Run(async () =>
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        Refresh();
    });

    private void Refresh()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var active = ConnectionTracker.ActiveDocumentUri();
        var uri = active ?? _uri; // SSMS can report no document while a tool window has the focus
        var findings = QueryFindings.At(uri);
        if (findings is null)
        {
            (_uri, _shown) = (null, null);
            _list.ItemsSource = null;
            _summary.Text = active is null ? "Open a query window to see its findings." : "The active window is not a query window.";
            Note(null);
            ShowReason();
            return;
        }

        if (uri != _uri)
        {
            (_uri, _shown) = (uri, null);
            _list.ItemsSource = null;
            Note(null);
            Run(LoadRulesAsync);
        }

        var title = System.IO.Path.GetFileName(new Uri(uri!).LocalPath);
        if (findings.Items is not { } items)
        {
            _summary.Text = $"{title}: checking…";
            ShowReason();
            return;
        }

        if (ReferenceEquals(items, _shown))
        {
            return; // another window's findings: keep the selection and the scroll position here
        }

        _shown = items;
        var before = _list.ItemsSource as IReadOnlyList<FindingRow> ?? [];
        var selected = _list.SelectedIndex;
        var hadFocus = _list.IsKeyboardFocusWithin;
        var snapshot = findings.Buffer.CurrentSnapshot;
        var rows = FindingList.Sort(items.Select(f => Row(f, snapshot)));
        _list.ItemsSource = rows;
        _list.SelectedIndex = FindingList.Reselect(before, selected, rows);
        _summary.Text = $"{title}: {FindingList.Summarise(rows)}";
        if (_list.SelectedItem is { } item)
        {
            _list.ScrollIntoView(item);
            if (hadFocus)
            {
                _list.UpdateLayout();
                (_list.ItemContainerGenerator.ContainerFromItem(item) as ListViewItem)?.Focus(); // the arrow keys go on from here
            }
        }

        ShowReason();
    }

    private static FindingRow Row(Finding finding, ITextSnapshot snapshot)
    {
        var start = finding.Span.GetStartPoint(snapshot);
        var line = start.GetContainingLine();
        var diagnostic = finding.Diagnostic;
        return new FindingRow(diagnostic.Code, diagnostic.Message, diagnostic.Severity, line.LineNumber + 1, start.Position - line.Start.Position + 1, finding);
    }

    private void ShowReason()
    {
        _reason.Inlines.Clear();
        var row = _list.SelectedItem as FindingRow;
        _goTo.IsEnabled = _severity.IsEnabled = row is not null;
        _allRules.IsEnabled = _uri is not null;
        var fix = (row?.Source as Finding)?.Diagnostic.Fix;
        _fix.IsEnabled = fix is not null;
        _fix.ToolTip = fix;
        _fixAll.IsEnabled = _shown?.Any(f => f.Diagnostic.IsFixCertain) == true;
        if (row is null)
        {
            return;
        }

        var rule = _rules.TryGetValue(row.Code, out var known) ? known : null;
        _reason.Inlines.Add(new Bold(new Run(rule is null ? row.Code : $"{row.Code}  {rule.Title}")));
        _reason.Inlines.Add(new LineBreak());
        _reason.Inlines.Add(new Run(row.Message)); // in full: the list may cut it off
        if (fix is not null)
        {
            _reason.Inlines.Add(new LineBreak());
            _reason.Inlines.Add(new Run("Fix: " + fix));
        }

        if (rule is not null)
        {
            _reason.Inlines.Add(new LineBreak());
            _reason.Inlines.Add(new LineBreak());
            _reason.Inlines.Add(new Run(rule.Rationale));
            _reason.Inlines.Add(new LineBreak());
            _reason.Inlines.Add(new LineBreak());
            _reason.Inlines.Add(new Run(Origin(rule)));
        }
    }

    private static string Origin(EngineRule rule) => rule switch
    {
        { IsConfigurable: false } => "Always an error: the text does not parse.",
        { SetBy: "project" } => $"Severity: {rule.Severity}, set by this script's project (sqlcompanion.json).",
        { SetBy: "personal" } => $"Severity: {rule.Severity}, set by you (rules.json); the default is {rule.DefaultSeverity}.",
        _ => $"Severity: {rule.Severity} (default).",
    };

    private async Task LoadRulesAsync()
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var request = ++_ruleRequests;
        if (_uri is not { } uri)
        {
            return;
        }

        IReadOnlyList<EngineRule> rules;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            rules = await EngineHost.Engine.GetRulesAsync(uri, timeout.Token);
        }

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (request == _ruleRequests && uri == _uri)
        {
            _rules = rules.ToDictionary(r => r.Id, StringComparer.Ordinal);
            ShowReason();
        }
    }

    private async Task OpenMenuAsync(UIElement at, PlacementMode placement, bool forSelected)
    {
        var selected = _list.SelectedItem as FindingRow;
        await LoadRulesAsync(); // a file may have changed since
        if (_rules.Count == 0)
        {
            Note("The rules could not be read: the engine is not running.");
            return;
        }

        var menu = new ContextMenu { PlacementTarget = at, Placement = placement };
        if (!forSelected)
        {
            foreach (var rule in _rules.Values.Where(r => r.IsConfigurable))
            {
                var item = Item($"{rule.Id}  {rule.Title}: {rule.Severity}{(rule.CanChange ? string.Empty : " (set by the project)")}");
                item.IsEnabled = rule.CanChange;
                AddSeverities(item, rule);
                menu.Items.Add(item);
            }
        }
        else if (selected is not null && ReferenceEquals(selected, _list.SelectedItem) && _rules.TryGetValue(selected.Code, out var rule))
        {
            var goTo = Item("Go to");
            goTo.FontWeight = FontWeights.Bold;
            goTo.Click += (_, _) => GoTo();
            menu.Items.Add(goTo);
            if ((selected.Source as Finding)?.Diagnostic.Fix is { } fix)
            {
                var apply = Item("Fix: " + fix);
                apply.Click += (_, _) => Fix();
                menu.Items.Add(apply);
            }

            if (rule.CanSuppress)
            {
                var suppress = Item("Suppress here, with a reason");
                suppress.Click += (_, _) => Run(() => SuppressAsync(selected));
                menu.Items.Add(suppress);
            }

            menu.Items.Add(new Separator());
            var heading = Item(rule.CanChange ? $"Report {rule.Id} as (your rules.json, for all scripts)" : Origin(rule));
            heading.IsEnabled = false;
            menu.Items.Add(heading);
            if (rule.CanChange)
            {
                AddSeverities(menu, rule);
            }
        }
        else
        {
            return; // the list changed meanwhile
        }

        menu.IsOpen = true;
    }

    private void AddSeverities(ItemsControl owner, EngineRule rule)
    {
        foreach (var severity in EngineRule.Severities)
        {
            var item = Item((severity == "off" ? "off (do not report)" : severity) + (severity == rule.DefaultSeverity ? " (default)" : string.Empty));
            item.IsChecked = severity == rule.Severity;
            item.Click += (_, _) => Run(() => ChangeAsync(rule, severity));
            owner.Items.Add(item);
        }
    }

    private async Task ChangeAsync(EngineRule rule, string severity)
    {
        if (_uri is not { } uri)
        {
            return;
        }

        string? problem;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            problem = await EngineHost.Engine.SetRuleAsync(uri, rule.Id, severity, timeout.Token);
        }

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        SpikeLog.Info($"Analysis panel: {rule.Id} {(problem is null ? "set to " + severity : "not changed, " + problem)}.");
        Note(problem is not null ? $"Not changed: {problem}."
            : severity == "off" ? $"{rule.Id} is off in your rules.json. To turn it on again, use All rules."
            : $"{rule.Id}: {severity} in your rules.json.");
        await LoadRulesAsync();
    }

    /// <summary>ANA-009. The focus stays here, on the finding that takes its place, so the list can be worked through.</summary>
    private void Fix()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_uri is { } uri && _list.SelectedItem is FindingRow { Source: Finding finding } && QueryFindings.At(uri) is { } findings)
        {
            Run(async () => Report(await FixCommand.OneAsync(uri, findings.Buffer, finding, ThreadHelper.JoinableTaskFactory)));
        }
    }

    private async Task FixAllAsync()
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (_uri is { } uri && QueryFindings.At(uri) is { } findings)
        {
            Report(await FixCommand.AllAsync(uri, findings.Buffer, 0, findings.Buffer.CurrentSnapshot.Length, ThreadHelper.JoinableTaskFactory));
        }
    }

    private void Report((bool Ok, string Message) result)
    {
        SpikeLog.Info("Analysis panel: " + result.Message);
        Note(char.ToUpperInvariant(result.Message[0]) + result.Message.Substring(1));
    }

    /// <summary>ANA-008: writes the comment above the statement and puts the caret where the reason goes.</summary>
    private async Task SuppressAsync(FindingRow row)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (_uri is not { } uri || row.Source is not Finding finding || QueryFindings.At(uri) is not { View: { } view } findings)
        {
            return;
        }

        var buffer = findings.Buffer;
        var snapshot = buffer.CurrentSnapshot;
        EngineSuppression comment;
        using (var timeout = new CancellationTokenSource(Timeout))
        {
            comment = await EngineHost.Engine.SuppressAsync(uri, new DocumentText(snapshot.GetText(), snapshot), finding.Span.GetStartPoint(snapshot).Position, row.Code, timeout.Token);
        }

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var problem = comment.Problem
            ?? (!ReferenceEquals(buffer.CurrentSnapshot, snapshot) || !ReferenceEquals(comment.Tag, snapshot) ? "the query changed meanwhile; try again"
            : buffer.IsReadOnly(comment.Start) ? "the query window is read-only (is a query running?)"
            : null);
        SpikeLog.Info($"Analysis panel: {row.Code} {(problem is null ? "suppression inserted" : "not suppressed, " + problem)}.");
        if (problem is not null)
        {
            Note($"Not suppressed: {problem}.");
            return;
        }

        buffer.Insert(comment.Start, comment.Text); // one undo step
        Note("Type the reason: the finding goes once there is one.");
        ConnectionTracker.Activate(uri);
        var caret = new SnapshotPoint(buffer.CurrentSnapshot, comment.Start + comment.Caret);
        if (view.BufferGraph.MapUpToBuffer(caret, PointTrackingMode.Positive, PositionAffinity.Predecessor, view.TextBuffer) is { } shown)
        {
            view.Selection.Clear();
            view.Caret.MoveTo(shown);
            view.Caret.EnsureVisible();
        }

        view.VisualElement.Focus();
    }

    private void GoTo()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_list.SelectedItem is not FindingRow { Source: Finding finding } || QueryFindings.At(_uri)?.View is not { } view)
        {
            return;
        }

        ConnectionTracker.Activate(_uri!);
        var span = finding.Span.GetSpan(view.TextSnapshot);
        if (ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) is IComponentModel components)
        {
            components.GetService<IOutliningManagerService>()?.GetOutliningManager(view)?.ExpandAll(span, _ => true); // it may be in a collapsed region
        }

        view.Selection.Select(span, isReversed: true);
        view.Caret.MoveTo(span.Start);
        view.ViewScroller.EnsureSpanVisible(span, EnsureSpanVisibleOptions.AlwaysCenter | EnsureSpanVisibleOptions.ShowStart);
        view.VisualElement.Focus();
    }

    private void Note(string? text)
    {
        _note.Text = text ?? string.Empty;
        _note.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void Run(Func<Task> work) => _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
    {
        try
        {
            await work();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SpikeLog.Info($"Analysis panel: {exception.GetType().Name}.");
        }
    });

    private static Button Button(string text) => new() { Content = text, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(8, 2, 8, 2) };

    /// <summary>A header with its underscores shown rather than read as access keys.</summary>
    private static MenuItem Item(string text)
    {
        var item = new MenuItem { Header = new TextBlock { Text = text } };
        AutomationProperties.SetName(item, text);
        return item;
    }
}
