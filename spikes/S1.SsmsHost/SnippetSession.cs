using System;
using System.ComponentModel.Composition;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// One snippet being filled in (SNP-004). SSMS's editor keeps the fields, but whoever inserted the snippet must give it
/// a client (it calls <see cref="OnBeforeInsertion"/> without a null check) and route Tab and Enter to its session
/// (<see cref="SnippetKeysCommandHandler"/>). Attached to the view from insertion until the editor ends the session.
/// </summary>
internal sealed class SnippetSession(ITextView view, string newline) : IVsExpansionClient
{
    private IVsExpansionSession? _session;

    /// <summary>The view's live snippet session, if any.</summary>
    public static IVsExpansionSession? Of(ITextView view) =>
        view.Properties.TryGetProperty(typeof(SnippetSession), out SnippetSession active) ? active._session : null;

    public int OnBeforeInsertion(IVsExpansionSession pSession)
    {
        _session = pSession;
        return VSConstants.S_OK;
    }

    public int OnAfterInsertion(IVsExpansionSession pSession)
    {
        view.Properties[typeof(SnippetSession)] = this;
        return VSConstants.S_OK;
    }

    public int EndExpansion()
    {
        _session = null;
        if (view.Properties.TryGetProperty(typeof(SnippetSession), out SnippetSession active) && ReferenceEquals(active, this))
        {
            view.Properties.RemoveProperty(typeof(SnippetSession));
        }

        return VSConstants.S_OK;
    }

    /// <summary>XML parsing turns every line break into LF; gives the inserted lines the query's own line break.</summary>
    public int FormatSpan(IVsTextLines pBuffer, TextSpan[] ts)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // A $0 at the end of a line would be pushed past the new line break; its line and column stay right.
        var end = new TextSpan[1];
        var hasEnd = _session?.GetEndSpan(end) == VSConstants.S_OK;
        var snapshot = view.TextBuffer.CurrentSnapshot;
        using var edit = view.TextBuffer.CreateEdit();
        for (var number = ts[0].iStartLine; number < ts[0].iEndLine; number++)
        {
            var line = snapshot.GetLineFromLineNumber(number);
            if (line.GetLineBreakText() != newline)
            {
                edit.Replace(line.End.Position, line.LineBreakLength, newline);
            }
        }

        edit.Apply();
        if (hasEnd)
        {
            _session!.SetEndSpan(end[0]);
        }

        return VSConstants.S_OK;
    }

    public int GetExpansionFunction(MSXML.IXMLDOMNode xmlFunctionNode, string bstrFieldName, out IVsExpansionFunction? pFunc)
    {
        pFunc = null;
        return VSConstants.S_OK;
    }

    public int IsValidKind(IVsTextLines pBuffer, TextSpan[] ts, string bstrKind, out int pfIsValidKind)
    {
        pfIsValidKind = 1;
        return VSConstants.S_OK;
    }

    public int IsValidType(IVsTextLines pBuffer, TextSpan[] ts, string[] rgTypes, int iCountTypes, out int pfIsValidType)
    {
        pfIsValidType = 1;
        return VSConstants.S_OK;
    }

    public int OnItemChosen(string pszTitle, string pszPath) => VSConstants.S_OK;

    public int PositionCaretForEditing(IVsTextLines pBuffer, TextSpan[] ts) => VSConstants.S_OK;
}

/// <summary>
/// Tab and Shift+Tab move between a snippet's fields, Enter in a field finishes with the cursor at <c>$0</c>, Esc
/// finishes where the cursor is. Outside the fields the snippet ends and the key does what it always does. After
/// completion, so an open list takes the key first; before wildcard expansion, which shares Tab.
/// </summary>
[Export(typeof(ICommandHandler))]
[ContentType("SQL")]
[Name("SqlCompanion.S1.SnippetKeys")]
[Order(After = PredefinedCompletionNames.CompletionCommandHandler, Before = "SqlCompanion.S1.WildcardTab")]
internal sealed class SnippetKeysCommandHandler :
    ICommandHandler<TabKeyCommandArgs>,
    ICommandHandler<BackTabKeyCommandArgs>,
    ICommandHandler<ReturnKeyCommandArgs>,
    ICommandHandler<EscapeKeyCommandArgs>
{
    public string DisplayName => "SQL Companion snippet fields";

    public CommandState GetCommandState(TabKeyCommandArgs args) => StateOf(args.TextView);

    public CommandState GetCommandState(BackTabKeyCommandArgs args) => StateOf(args.TextView);

    public CommandState GetCommandState(ReturnKeyCommandArgs args) => StateOf(args.TextView);

    public CommandState GetCommandState(EscapeKeyCommandArgs args) => StateOf(args.TextView);

    public bool ExecuteCommand(TabKeyCommandArgs args, CommandExecutionContext executionContext)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return SnippetSession.Of(args.TextView) is { } session && MovedOrEnded(session, session.GoToNextExpansionField(fCommitIfLast: 0));
    }

    public bool ExecuteCommand(BackTabKeyCommandArgs args, CommandExecutionContext executionContext)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return SnippetSession.Of(args.TextView) is { } session && MovedOrEnded(session, session.GoToPreviousExpansionField());
    }

    public bool ExecuteCommand(ReturnKeyCommandArgs args, CommandExecutionContext executionContext)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (SnippetSession.Of(args.TextView) is not { } session)
        {
            return false;
        }

        // The session does not say whether the cursor is in a field, but moving to the next one only works from a field.
        var inField = session.GoToNextExpansionField(fCommitIfLast: 0) == VSConstants.S_OK;
        session.EndCurrentExpansion(fLeaveCaret: inField ? 0 : 1);
        return inField;
    }

    public bool ExecuteCommand(EscapeKeyCommandArgs args, CommandExecutionContext executionContext)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return SnippetSession.Of(args.TextView)?.EndCurrentExpansion(fLeaveCaret: 1) == VSConstants.S_OK;
    }

    private static CommandState StateOf(ITextView view) =>
        SnippetSession.Of(view) is null ? CommandState.Unspecified : CommandState.Available;

    private static bool MovedOrEnded(IVsExpansionSession session, int result)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (result == VSConstants.S_OK)
        {
            return true;
        }

        session.EndCurrentExpansion(fLeaveCaret: 1);
        return false;
    }
}
