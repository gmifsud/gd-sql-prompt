using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor.Commanding;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// Ctrl+Space, Ctrl+J and Ctrl+Shift+Space in Replace mode. SSMS's T-SQL language service claims these commands even
/// with its IntelliSense switched off, and then does nothing, so the editor never asks us. This target runs before it
/// and hands the command to the editor's own handlers. In other modes SSMS keeps the keys.
/// </summary>
internal sealed class ExplicitRequestKeys : IOleCommandTarget
{
    private const int NotHandled = (int)Microsoft.VisualStudio.OLE.Interop.Constants.OLECMDERR_E_NOTSUPPORTED;

    private readonly System.IServiceProvider _services;
    private readonly IEditorCommandHandlerServiceFactory _editorCommands;

    private ExplicitRequestKeys(System.IServiceProvider services, IEditorCommandHandlerServiceFactory editorCommands)
    {
        _services = services;
        _editorCommands = editorCommands;
    }

    public static void Register(System.IServiceProvider services, IVsRegisterPriorityCommandTarget registry, IComponentModel componentModel)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var target = new ExplicitRequestKeys(services, componentModel.GetService<IEditorCommandHandlerServiceFactory>());
        ErrorHandler.ThrowOnFailure(registry.RegisterPriorityCommandTarget(0, target, out _));
    }

    public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText) => NotHandled; // SSMS already reports them enabled

    public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var command = (VSConstants.VSStd2KCmdID)nCmdID;
        if (pguidCmdGroup != VSConstants.VSStd2K
            || command is not (VSConstants.VSStd2KCmdID.COMPLETEWORD or VSConstants.VSStd2KCmdID.SHOWMEMBERLIST or VSConstants.VSStd2KCmdID.PARAMINFO)
            || CompletionModeSettings.Mode != CompletionMode.Replace
            || SqlFormatCommand.ActiveSqlView(_services).View is not { } view)
        {
            return NotHandled;
        }

        var handled = true;
        void Unhandled() => handled = false;
        var editor = _editorCommands.GetService(view);
        switch (command)
        {
            case VSConstants.VSStd2KCmdID.COMPLETEWORD:
                editor.Execute((v, b) => new CommitUniqueCompletionListItemCommandArgs(v, b), Unhandled);
                break;
            case VSConstants.VSStd2KCmdID.SHOWMEMBERLIST:
                editor.Execute((v, b) => new InvokeCompletionListCommandArgs(v, b), Unhandled);
                break;
            default:
                editor.Execute((v, b) => new InvokeSignatureHelpCommandArgs(v, b), Unhandled);
                break;
        }

        return handled ? VSConstants.S_OK : NotHandled;
    }
}
