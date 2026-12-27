using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace SqlCompanion.Spikes.S1.Environments;

/// <summary>
/// ENV-001: <b>Tools → SQL Companion: Set environment</b> labels the active query window's server, or one database on it,
/// by writing a rule to <c>environments.json</c>. Messages carry no server, database or environment names.
/// </summary>
internal static class EnvironmentCommand
{
    public static (bool Ok, string Message) Run()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!ConnectionTracker.TryReadActiveServer(out var server, out var database, out var isSeveral) || server is null)
        {
            return (false, isSeveral ? "Set environment: this window is connected to several servers; use a window connected to one." : "Set environment: activate a connected query window first.");
        }

        var rules = EnvironmentTracker.File.Refresh();
        if (rules.Problem is { } problem)
        {
            return (false, $"Set environment: correct environments.json first ({problem}). Nothing was changed.{System.Environment.NewLine}{System.Environment.NewLine}{EnvironmentTracker.File.FilePath}");
        }

        if (EnvironmentWindow.Choose(server, database, rules) is not { } choice)
        {
            return (true, "Set environment: cancelled.");
        }

        try
        {
            var lostComments = EnvironmentTracker.File.Mark(server, choice.WholeServer ? null : database, choice.Environment);
            EnvironmentTracker.Update();
            return (true, "Set environment: saved." + (lostComments ? " Comments in environments.json could not be kept; the earlier file is environments.json.bak." : string.Empty));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (false, $"Set environment: environments.json could not be saved ({exception.GetType().Name}). Nothing was changed.");
        }
    }
}

internal sealed class EnvironmentWindow : DialogWindow
{
    private const string NoLabel = "(no label)";

    private readonly ComboBox _environment = new() { IsEditable = true, Margin = new Thickness(0, 4, 0, 12) };
    private readonly RadioButton _server;
    private readonly RadioButton _database;
    private readonly Button _save = new() { Content = "Save", IsDefault = true, MinWidth = 80, Padding = new Thickness(8, 3, 8, 3) };
    private bool _accepted;

    private EnvironmentWindow(string server, string? database, EnvironmentRules rules)
    {
        Title = "SQL Companion - Set environment";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        HasMinimizeButton = false;
        HasMaximizeButton = false;

        foreach (var name in EnvironmentRules.Standard
            .Concat(rules.Rules.Select(r => r.Environment).Where(e => !string.Equals(e, EnvironmentRules.None, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            _environment.Items.Add(name);
        }

        _environment.Items.Add(NoLabel);
        _environment.Text = rules.Classify(server, database)?.Name ?? string.Empty;
        _server = new RadioButton { Content = Text($"Every database on {server}"), IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
        _database = new RadioButton { Content = Text($"Only the database {database}"), IsEnabled = database is not null };
        _save.Click += (_, _) => { _accepted = _environment.Text.Trim().Length > 0; if (_accepted) { Close(); } };

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(_save);
        buttons.Children.Add(cancel);
        var layout = new StackPanel { Margin = new Thickness(12) };
        layout.Children.Add(new Label { Content = "_Environment (choose, or type a name of your own):", Target = _environment, Padding = new Thickness(0) });
        layout.Children.Add(_environment);
        layout.Children.Add(_server);
        layout.Children.Add(_database);
        layout.Children.Add(buttons);
        Content = layout;
        Loaded += (_, _) => _environment.Focus();
    }

    public static EnvironmentChoice? Choose(string server, string? database, EnvironmentRules rules)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var window = new EnvironmentWindow(server, database, rules);
        window.ShowModal();
        var name = window._environment.Text.Trim();
        return window._accepted ? new EnvironmentChoice(name == NoLabel ? EnvironmentRules.None : name, window._server.IsChecked == true) : null;
    }

    /// <summary>A text block, not a string: an underscore in a name is not an access key.</summary>
    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}

internal sealed class EnvironmentChoice
{
    public EnvironmentChoice(string environment, bool wholeServer) => (Environment, WholeServer) = (environment, wholeServer);

    public string Environment { get; }

    public bool WholeServer { get; }
}
