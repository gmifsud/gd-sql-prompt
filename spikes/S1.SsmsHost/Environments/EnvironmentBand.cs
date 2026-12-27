using System;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace SqlCompanion.Spikes.S1.Environments;

/// <summary>ENV-002: a coloured band with the environment, server and database along the top of each query window.</summary>
[Export(typeof(IWpfTextViewMarginProvider))]
[Name(EnvironmentBand.MarginName)]
[MarginContainer(PredefinedMarginNames.Top)]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class EnvironmentBandProvider : IWpfTextViewMarginProvider
{
    [Import]
    internal ITextDocumentFactoryService DocumentFactory { get; set; } = null!;

    public IWpfTextViewMargin? CreateMargin(IWpfTextViewHost wpfTextViewHost, IWpfTextViewMargin marginContainer) =>
        DocumentFactory.TryGetTextDocument(wpfTextViewHost.TextView.TextBuffer, out var document) ? new EnvironmentBand(wpfTextViewHost.TextView, document) : null;
}

internal sealed class EnvironmentBand : Border, IWpfTextViewMargin
{
    public const string MarginName = "SqlCompanion.S1.EnvironmentBand";

    private readonly ITextDocument _document;
    private readonly TextBlock _text = new() { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private string? _uri;
    private bool _disposed;

    public EnvironmentBand(IWpfTextView view, ITextDocument document)
    {
        _document = document;
        Child = _text;
        Padding = new Thickness(8, 2, 8, 2);
        Visibility = Visibility.Collapsed;
        EnvironmentTracker.Changed += OnChanged;
        document.FileActionOccurred += OnFileAction;
        view.Closed += (_, _) => Dispose();
        Show();
    }

    public FrameworkElement VisualElement => this;

    public double MarginSize => ActualHeight;

    public bool Enabled => !_disposed;

    public ITextViewMargin? GetTextViewMargin(string marginName) => marginName == MarginName ? this : null;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        EnvironmentTracker.Changed -= OnChanged;
        _document.FileActionOccurred -= OnFileAction;
        if (_uri is not null)
        {
            EnvironmentTracker.Forget(_uri); // a split view that stays open keeps its band; the next update finds it again
        }
    }

    private void OnChanged(string uri) => Show(); // whichever it was: this window may have a new name since

    /// <summary>
    /// Save As: SSMS now reports the connection under the new name, so the label of the old one would never change again.
    /// It goes at once, and comes back with the next update.
    /// </summary>
    private void OnFileAction(object sender, TextDocumentFileActionEventArgs e)
    {
        if ((e.FileActionType & FileActionTypes.DocumentRenamed) != 0 && CheckAccess())
        {
            Show();
        }
    }

    private void Show()
    {
        if (_disposed)
        {
            return;
        }

        var uri = Uri.TryCreate(_document.FilePath, UriKind.Absolute, out var path) ? path.AbsoluteUri : null;
        if (_uri is not null && uri != _uri)
        {
            EnvironmentTracker.Forget(_uri);
        }

        _uri = uri;
        var cue = _uri is null ? null : EnvironmentTracker.CueOf(_uri);
        Visibility = cue is null ? Visibility.Collapsed : Visibility.Visible;
        Background = cue?.Background;
        _text.Foreground = cue?.Foreground;
        _text.Text = cue?.Text ?? string.Empty;
        ToolTip = cue?.Text;
        AutomationProperties.SetName(this, cue?.Text ?? string.Empty);
    }
}
