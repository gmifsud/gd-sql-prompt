using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.Utilities;
using SqlCompanion.Spikes.S1.Engine;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// CMP-005 function assistance in SSMS: the engine's <c>textDocument/signatureHelp</c> shown through the editor's
/// signature-help broker. Typing <c>(</c> or <c>,</c> (or a space on an <c>EXEC</c> line) asks the engine; while the
/// tip is open every keystroke refreshes it, so the active argument follows the caret and <c>)</c> closes it.
/// Ctrl+Shift+Space (Edit.ParameterInfo) asks explicitly. Only in Replace mode (ADR-0006), where SSMS IntelliSense,
/// and with it SSMS's own parameter info, is off.
/// </summary>
[Export(typeof(ICommandHandler))]
[ContentType("SQL")]
[Name("SqlCompanion.S1.SignatureHelpCommands")]
internal sealed class SignatureHelpCommandHandler :
    IChainedCommandHandler<TypeCharCommandArgs>,
    IChainedCommandHandler<BackspaceKeyCommandArgs>,
    ICommandHandler<InvokeSignatureHelpCommandArgs>
{
    private readonly ISignatureHelpBroker _broker;

    [ImportingConstructor]
    public SignatureHelpCommandHandler(ISignatureHelpBroker broker) => _broker = broker;

    public string DisplayName => "SQL Companion signature help";

    public CommandState GetCommandState(TypeCharCommandArgs args, Func<CommandState> nextCommandHandler) => nextCommandHandler();

    public void ExecuteCommand(TypeCharCommandArgs args, Action nextCommandHandler, CommandExecutionContext executionContext)
    {
        nextCommandHandler();
        if (CompletionModeSettings.Mode != CompletionMode.Replace)
        {
            return;
        }

        var typed = args.TypedChar;
        if (_broker.IsSignatureHelpActive(args.TextView) || typed is '(' or ',' || typed == ' ' && OnExecLine(args.TextView, args.SubjectBuffer))
        {
            SignatureHelpController.Update(args.TextView, args.SubjectBuffer, _broker);
        }
    }

    public CommandState GetCommandState(BackspaceKeyCommandArgs args, Func<CommandState> nextCommandHandler) => nextCommandHandler();

    public void ExecuteCommand(BackspaceKeyCommandArgs args, Action nextCommandHandler, CommandExecutionContext executionContext)
    {
        nextCommandHandler();
        if (CompletionModeSettings.Mode == CompletionMode.Replace && _broker.IsSignatureHelpActive(args.TextView))
        {
            SignatureHelpController.Update(args.TextView, args.SubjectBuffer, _broker);
        }
    }

    public CommandState GetCommandState(InvokeSignatureHelpCommandArgs args) =>
        CompletionModeSettings.Mode == CompletionMode.Replace ? CommandState.Available : CommandState.Unspecified;

    public bool ExecuteCommand(InvokeSignatureHelpCommandArgs args, CommandExecutionContext executionContext)
    {
        if (CompletionModeSettings.Mode != CompletionMode.Replace)
        {
            return false; // SSMS's own parameter info
        }

        SignatureHelpController.Update(args.TextView, args.SubjectBuffer, _broker);
        return true;
    }

    private static bool OnExecLine(ITextView view, ITextBuffer buffer)
    {
        if (view.Caret.Position.Point.GetPoint(buffer, PositionAffinity.Predecessor) is not { } caret)
        {
            return false;
        }

        var line = caret.GetContainingLine();
        return line.Snapshot.GetText(line.Start, caret.Position - line.Start).IndexOf("EXEC", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}

/// <summary>Asks the engine, then opens, refreshes or closes the tip. Only the latest answer per view is applied.</summary>
internal static class SignatureHelpController
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private static int _shown;

    public static void Update(ITextView view, ITextBuffer buffer, ISignatureHelpBroker broker)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (EngineHost.UriOf(buffer) is not { } uri || view.Caret.Position.Point.GetPoint(buffer, PositionAffinity.Predecessor) is not { } caret)
        {
            return;
        }

        var state = SignatureHelpState.Of(view);
        var generation = ++state.Generation;
        var line = caret.GetContainingLine();
        var anchor = caret.Snapshot.CreateTrackingPoint(caret.Position, PointTrackingMode.Positive);
        ConnectionTracker.Refresh(buffer); // catalogue functions and procedures follow the window's database

        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            EngineSignatureHelp? help;
            using (var timeout = new CancellationTokenSource(Timeout))
            {
                help = await EngineHost.Engine.GetSignatureHelpAsync(uri, line.LineNumber, caret.Position - line.Start.Position, timeout.Token).ConfigureAwait(false);
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (generation != state.Generation || view.IsClosed)
            {
                return; // a newer request owns the tip
            }

            var active = broker.IsSignatureHelpActive(view);
            state.Help = help;
            state.Buffer = buffer;
            if (!active)
            {
                state.Anchor = anchor; // kept while the tip is open, so its span does not move under the caret
            }

            if (help is null)
            {
                if (active)
                {
                    broker.DismissAllSessions(view);
                }

                return;
            }

            if (active)
            {
                foreach (var session in broker.GetSessions(view).Where(s => !s.IsDismissed))
                {
                    session.Recalculate();
                }
            }
            else
            {
                broker.TriggerSignatureHelp(view);
                if (Interlocked.Increment(ref _shown) == 1)
                {
                    SpikeLog.Info($"Signature help: first tip shown ({help.Signatures.Count} overload(s)).");
                }
            }
        });
    }
}

/// <summary>The latest engine answer for a view, read by <see cref="SignatureHelpSource"/> when the broker asks.</summary>
internal sealed class SignatureHelpState
{
    public int Generation { get; set; }

    public EngineSignatureHelp? Help { get; set; }

    public ITextBuffer? Buffer { get; set; }

    public ITrackingPoint? Anchor { get; set; }

    public static SignatureHelpState Of(ITextView view) => view.Properties.GetOrCreateSingletonProperty(typeof(SignatureHelpState), () => new SignatureHelpState());
}

[Export(typeof(ISignatureHelpSourceProvider))]
[ContentType("SQL")]
[Name("SqlCompanion.S1.SignatureHelp")]
[Order(Before = "default")]
internal sealed class SignatureHelpSourceProvider : ISignatureHelpSourceProvider
{
    public ISignatureHelpSource TryCreateSignatureHelpSource(ITextBuffer textBuffer) => new SignatureHelpSource(textBuffer);
}

internal sealed class SignatureHelpSource : ISignatureHelpSource
{
    private readonly ITextBuffer _buffer;

    public SignatureHelpSource(ITextBuffer buffer) => _buffer = buffer;

    public void AugmentSignatureHelpSession(ISignatureHelpSession session, IList<ISignature> signatures)
    {
        if (CompletionModeSettings.Mode != CompletionMode.Replace
            || !session.TextView.Properties.TryGetProperty(typeof(SignatureHelpState), out SignatureHelpState state)
            || state.Help is not { } help
            || !ReferenceEquals(state.Buffer, _buffer)
            || state.Anchor is null)
        {
            return;
        }

        var snapshot = _buffer.CurrentSnapshot;
        var span = snapshot.CreateTrackingSpan(new Span(state.Anchor.GetPosition(snapshot), 0), SpanTrackingMode.EdgeInclusive);
        for (var i = 0; i < help.Signatures.Count; i++)
        {
            signatures.Add(new Signature(span, help.Signatures[i], help.ActiveParameter, i == help.ActiveSignature));
        }
    }

    public ISignature? GetBestMatch(ISignatureHelpSession session) =>
        session.Signatures.OfType<Signature>().FirstOrDefault(s => s.IsBestMatch);

    public void Dispose()
    {
    }
}

internal sealed class Signature : ISignature
{
    public Signature(ITrackingSpan applicableTo, EngineSignature signature, int activeParameter, bool isBestMatch)
    {
        ApplicableToSpan = applicableTo;
        Content = signature.Label;
        Documentation = signature.Documentation ?? string.Empty;
        IsBestMatch = isBestMatch;
        Parameters = new ReadOnlyCollection<IParameter>(
            signature.Parameters
                .Where(p => p.Start >= 0 && p.Start + p.Length <= signature.Label.Length)
                .Select(p => (IParameter)new Parameter(this, signature.Label.Substring(p.Start, p.Length), p.Documentation, new Span(p.Start, p.Length)))
                .ToList());
        CurrentParameter = Parameters.Count == 0 ? null : Parameters[Math.Min(Math.Max(0, activeParameter), Parameters.Count - 1)];
    }

    // The tip is rebuilt from the engine on every refresh rather than updated in place.
    public event EventHandler<CurrentParameterChangedEventArgs>? CurrentParameterChanged
    {
        add { }
        remove { }
    }

    public bool IsBestMatch { get; }

    public ITrackingSpan ApplicableToSpan { get; }

    public string Content { get; }

    public string PrettyPrintedContent => Content;

    public string Documentation { get; }

    public ReadOnlyCollection<IParameter> Parameters { get; }

    public IParameter? CurrentParameter { get; }
}

internal sealed class Parameter : IParameter
{
    public Parameter(ISignature signature, string name, string? documentation, Span locus)
    {
        Signature = signature;
        Name = name;
        Documentation = documentation ?? string.Empty;
        Locus = locus;
    }

    public ISignature Signature { get; }

    public string Name { get; }

    public string Documentation { get; }

    public Span Locus { get; }

    public Span PrettyPrintedLocus => Locus;
}
