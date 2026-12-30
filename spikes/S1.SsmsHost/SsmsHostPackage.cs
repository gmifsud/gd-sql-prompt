using System;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace SqlCompanion.Spikes.S1;

/// <summary>
/// S1 step 1: proves the package loads in SSMS, records host facts, and exposes one command.
/// Loads in the background once the shell is initialised, so it never delays SSMS start-up.
/// </summary>
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[Guid(PackageGuidString)]
[ProvideMenuResource("Menus.ctmenu", 3)] // bumped so SSMS re-merges menus and default key bindings
[ProvideToolWindow(typeof(Analysis.AnalysisWindow), Style = VsDockStyle.Tabbed, Window = EnvDTE.Constants.vsWindowKindOutput)]
[ProvideAutoLoad(VSConstants.UICONTEXT.ShellInitialized_string, PackageAutoLoadFlags.BackgroundLoad)]
public sealed class SsmsHostPackage : AsyncPackage
{
    public const string PackageGuidString = "0a7f2d1c-c557-490c-b6c3-9667d7032cd1";

    private static readonly Guid CommandSet = new("cf8f5551-6626-4240-a7fd-f1a970fb1b3c");
    private static readonly Guid OutputPaneGuid = new("a3549f22-3a25-4660-afe4-9a3bdd6db1a8");
    private const int DiagnosticsCommandId = 0x0100;
    private const int CompletionModeCommandId = 0x0101;
    private const int FormatSqlCommandId = 0x0102;
    private const int ExpandWildcardsCommandId = 0x0103;
    private const int PickColumnsCommandId = 0x0104;
    private const int HistoryCommandId = 0x0105;
    private const int EnvironmentCommandId = 0x0106;
    private const int AnalysisCommandId = 0x0107;
    private const int FixCommandId = 0x0108;

    private string _hostDescription = "(not captured)";
    private CompletionModeController? _modeController;

    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

        if (await GetServiceAsync(typeof(SVsOutputWindow)) is IVsOutputWindow output)
        {
            var paneGuid = OutputPaneGuid;
            output.CreatePane(ref paneGuid, "SQL Companion (S1)", fInitVisible: 1, fClearWithSolution: 0);
            output.GetPane(ref paneGuid, out var pane);
            SpikeLog.Pane = pane;
        }

        _hostDescription = await DescribeHostAsync();
        SpikeLog.Info($"Package loaded: SQL Companion {BuildInfo.Extension}. {_hostDescription}");

        if (await GetServiceAsync(typeof(SComponentModel)) is IComponentModel componentModel)
        {
            CompletionProviderReport.Collect(componentModel);
            if (await GetServiceAsync(typeof(SVsRegisterPriorityCommandTarget)) is IVsRegisterPriorityCommandTarget priorityTargets)
            {
                ExplicitRequestKeys.Register(this, priorityTargets, componentModel);
            }
            else
            {
                SpikeLog.Info("FAILED: priority command targets unavailable; Ctrl+Space stays with SSMS.");
            }
        }
        else
        {
            SpikeLog.Info("FAILED: SComponentModel unavailable; completion providers not enumerated.");
        }

        if (await GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)
        {
            commands.AddCommand(new MenuCommand(OnDiagnostics, new CommandID(CommandSet, DiagnosticsCommandId)));
            commands.AddCommand(new MenuCommand(OnCycleCompletionMode, new CommandID(CommandSet, CompletionModeCommandId)));
            commands.AddCommand(new MenuCommand(OnFormatSql, new CommandID(CommandSet, FormatSqlCommandId)));
            commands.AddCommand(new MenuCommand(OnExpandWildcards, new CommandID(CommandSet, ExpandWildcardsCommandId)));
            commands.AddCommand(new MenuCommand(OnPickColumns, new CommandID(CommandSet, PickColumnsCommandId)));
            commands.AddCommand(new MenuCommand(OnHistory, new CommandID(CommandSet, HistoryCommandId)));
            commands.AddCommand(new MenuCommand(OnSetEnvironment, new CommandID(CommandSet, EnvironmentCommandId)));
            commands.AddCommand(new MenuCommand(OnAnalysis, new CommandID(CommandSet, AnalysisCommandId)));
            commands.AddCommand(new MenuCommand(OnFix, new CommandID(CommandSet, FixCommandId)));
            SpikeLog.Info($"Commands registered: Tools > SQL Companion: S1 diagnostics / completion mode (current: {CompletionModeSettings.Mode}) / format SQL.");
        }
        else
        {
            SpikeLog.Info("FAILED: IMenuCommandService unavailable; commands not registered.");
        }

        if (await GetServiceAsync(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
        {
            _modeController = new CompletionModeController(this, dte, JoinableTaskFactory);
            ConnectionTracker.Initialize(dte, JoinableTaskFactory);
            Environments.EnvironmentTracker.Start();
            if (CompletionModeSettings.Mode == CompletionMode.Replace)
            {
                _modeController.ApplyToActiveWindow("package load"); // windows opened before the background load
            }
        }
        else
        {
            SpikeLog.Info("FAILED: DTE unavailable; completion mode cannot be applied to query windows.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && EngineHost.IsCreated)
        {
            // Polite shutdown; the job object kills the engine anyway if SSMS exits abnormally.
            EngineHost.Engine.Dispose();
        }

        base.Dispose(disposing);
    }

    private async System.Threading.Tasks.Task<string> DescribeHostAsync()
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync();
        var description = new StringBuilder();
        try
        {
            var process = Process.GetCurrentProcess();
            var module = process.MainModule;
            description.Append($"Host={module?.FileName} FileVersion={module?.FileVersionInfo.FileVersion} ");
            description.Append($"ProductVersion={module?.FileVersionInfo.ProductVersion} ");
            description.Append($"Runtime={RuntimeInformation.FrameworkDescription} {(Environment.Is64BitProcess ? "x64" : "x86")} ");

            if (await GetServiceAsync(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
            {
                description.Append($"DTE.Name={dte.Name} DTE.Version={dte.Version} DTE.Edition={dte.Edition}");
            }
            else
            {
                description.Append("DTE=unavailable");
            }
        }
        catch (Exception exception)
        {
            description.Append($"(host description failed: {exception.GetType().Name}: {exception.Message})");
        }

        return description.ToString();
    }

    /// <summary>
    /// Cycles Off → Replace → MergeExperiment → Off and applies the new mode to the active query window; other query
    /// windows follow as they are activated (SSMS's IntelliSense toggle is per window).
    /// </summary>
    private void OnCycleCompletionMode(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_modeController is null)
        {
            SpikeLog.Info("FAILED: completion mode controller unavailable (DTE missing); mode unchanged.");
            return;
        }

        var from = CompletionModeSettings.Mode;
        var to = from switch
        {
            CompletionMode.Off => CompletionMode.Replace,
            CompletionMode.Replace => CompletionMode.MergeExperiment,
            _ => CompletionMode.Off,
        };

        CompletionModeSettings.Save(to);
        SpikeLog.Info($"Completion mode: {from} → {to}.");
        var applied = _modeController.ApplyToActiveWindow("mode change");
        var message =
            $"Completion mode: {from} → {to}.{Environment.NewLine}{applied}{Environment.NewLine}{_modeController.Status}.{Environment.NewLine}{Environment.NewLine}" +
            to switch
            {
                CompletionMode.Replace => "SQL Companion completion is active. SSMS IntelliSense is switched off in each query window as you activate it.",
                CompletionMode.MergeExperiment => "SSMS IntelliSense on (windows we switched off are restored as you activate them); SQL Companion items appear as an extra tab in SSMS's list.",
                _ => "SSMS IntelliSense only (windows we switched off are restored as you activate them); SQL Companion completion inactive.",
            };

        VsShellUtilities.ShowMessageBox(this, message, "SQL Companion - completion mode", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }

    /// <summary>The running engine's build; a commit differing from the extension's means a stale engine is answering.</summary>
    private static string DescribeEngineBuild()
    {
        var version = EngineHost.IsCreated ? EngineHost.Engine.ServerVersion : null;
        if (version is null)
        {
            return "engine not running yet (open a query window)";
        }

        var engineCommit = BuildInfo.ShortCommit(version);
        var match = engineCommit == BuildInfo.Commit ? "same build" : $"MISMATCH: extension is {BuildInfo.Commit}";
        return $"engine sqlwc-lsp {version.Split('+')[0]} (commit {engineCommit}, {match})";
    }

    /// <summary>The active query window's connection and the engine's catalogue for it; names omitted from the log variant.</summary>
    private (string Full, string Redacted) DescribeCatalogue(EnvDTE.DTE? dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!EngineHost.IsCreated)
        {
            return ("engine not started (open a query window)", "engine not started");
        }

        string? path;
        try
        {
            path = dte?.ActiveDocument?.FullName;
        }
        catch (ArgumentException)
        {
            path = null;
        }

        if (path is null || !path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        {
            return ("activate a query window, then run diagnostics again", "no query window active");
        }

        var connection = ConnectionTracker.ReadActiveQueryConnection();
        var uri = new Uri(path).AbsoluteUri;
        string status;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            status = JoinableTaskFactory.Run(() => EngineHost.Engine.GetCatalogueStatusAsync(uri, timeout.Token));
        }

        var state = status.Split(' ')[0];
        var objects = System.Text.RegularExpressions.Regex.Match(status, @"[\d,]+ objects \(\w+\)").Value;
        var auth = connection?.Authentication ?? "unknown";
        return ($"{status} · window: {connection?.ToString() ?? "not a connected query window"}", $"{state} {objects} · authentication {auth}".TrimEnd());
    }

    /// <summary>Format SQL (Ctrl+K, Ctrl+Y): selection or document, through the engine; one undo step.</summary>
    private void OnFormatSql(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            var (ok, message) = await SqlFormatCommand.RunAsync(this, JoinableTaskFactory);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            SpikeLog.Info(message);
            if (ok && GetService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
            {
                dte.StatusBar.Text = message;
                return;
            }

            VsShellUtilities.ShowMessageBox(this, message, "SQL Companion - format", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        });
    }

    /// <summary>Pick columns (CMP-009): tick the columns available at the caret; inserted in list order, one undo step.</summary>
    private void OnPickColumns(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            var (ok, message) = await ColumnPickerCommand.RunAsync(this, JoinableTaskFactory);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            SpikeLog.Info(message); // name-free: counts and reasons only
            if (GetService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
            {
                dte.StatusBar.Text = message;
            }

            if (!ok)
            {
                VsShellUtilities.ShowMessageBox(this, message, "SQL Companion - pick columns", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        });
    }

    /// <summary>Fix findings (ANA-009): every certain fix in the selection or the window, one undo step.</summary>
    private void OnFix(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            var (ok, message) = await Analysis.FixCommand.RunAsync(this, JoinableTaskFactory);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            SpikeLog.Info(message); // name-free: counts and reasons only
            if (GetService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
            {
                dte.StatusBar.Text = message;
            }

            if (!ok)
            {
                VsShellUtilities.ShowMessageBox(this, message, "SQL Companion - fix findings", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        });
    }

    /// <summary>SQL history (HIS-002, HIS-004): find an earlier or closed query and open its text in a new query window.</summary>
    private void OnHistory(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            var (ok, message) = await HistoryCommand.RunAsync(this, JoinableTaskFactory);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            SpikeLog.Info(message); // name-free
            if (GetService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
            {
                dte.StatusBar.Text = message;
            }

            if (!ok)
            {
                VsShellUtilities.ShowMessageBox(this, message, "SQL Companion - SQL history", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        });
    }

    /// <summary>SSMS asks for this when it restores the panel at start-up, so that it need not wait for it.</summary>
    public override IVsAsyncToolWindowFactory? GetAsyncToolWindowFactory(Guid toolWindowType) =>
        toolWindowType == typeof(Analysis.AnalysisWindow).GUID ? this : base.GetAsyncToolWindowFactory(toolWindowType);

    protected override string? GetToolWindowTitle(Type toolWindowType, int id) =>
        toolWindowType == typeof(Analysis.AnalysisWindow) ? "SQL Companion - Analysis" : base.GetToolWindowTitle(toolWindowType, id);

    /// <summary>Analysis panel (ANA-010): the active query window's findings, with reasons and rule settings.</summary>
    private void OnAnalysis(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            string message;
            try
            {
                var window = await ShowToolWindowAsync(typeof(Analysis.AnalysisWindow), 0, create: true, DisposalToken);
                message = window?.Frame is null ? "the window could not be created" : string.Empty;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
            {
                message = $"{exception.GetType().Name}: {exception.Message}";
            }

            await JoinableTaskFactory.SwitchToMainThreadAsync();
            SpikeLog.Info($"Analysis panel: {(message.Length == 0 ? "shown" : message)}.");
            if (message.Length > 0)
            {
                VsShellUtilities.ShowMessageBox(this, message, "SQL Companion - analysis panel", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        });
    }

    /// <summary>Set environment (ENV-001): label the active window's server or database.</summary>
    private void OnSetEnvironment(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var (ok, message) = Environments.EnvironmentCommand.Run();
        SpikeLog.Info(message); // name-free
        if (GetService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
        {
            dte.StatusBar.Text = message;
        }

        if (!ok)
        {
            VsShellUtilities.ShowMessageBox(this, message, "SQL Companion - environment", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        }
    }

    /// <summary>Expand wildcards (CMP-010): every <c>*</c> in the selection, or in the whole window; one undo step.</summary>
    private void OnExpandWildcards(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            var (ok, message) = await WildcardCommand.RunAsync(this, JoinableTaskFactory);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            SpikeLog.Info(message); // name-free: counts and reasons only
            if (GetService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte)
            {
                dte.StatusBar.Text = message;
            }

            if (!ok)
            {
                VsShellUtilities.ShowMessageBox(this, message, "SQL Companion - expand wildcards", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        });
    }

    private void OnDiagnostics(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var contentTypes = SpikeLog.ContentTypes.IsEmpty
            ? "  (none yet: open a query window, type, then run this command again)"
            : string.Join(Environment.NewLine, SpikeLog.ContentTypes.OrderByDescending(kv => kv.Value).Select(kv => $"  {kv.Key}  x{kv.Value}"));

        var engine = EngineHost.IsCreated
            ? EngineHost.Engine.Status
            : "not started yet (open a query window)";

        var dte = GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
        var ssmsIntelliSense = (dte is null ? null : SsmsIntelliSense.IsEnabled(this, dte)) switch
        {
            true => "on",
            false => "off",
            null => "unknown (activate a query window first)",
        };
        var intelliSenseCommands = dte is null ? "  (DTE unavailable)" : SsmsIntelliSense.DescribeCommands(dte);

        var bindings = dte is null ? "  (DTE unavailable)" : KeyBindingReport.Describe(dte, CommandSet);
        var (catalogue, catalogueRedacted) = DescribeCatalogue(dte);

        string Summary(bool redact) =>
            $"SQL Companion {BuildInfo.Extension} · {DescribeEngineBuild()}{Environment.NewLine}{Environment.NewLine}" +
            $"Host: {_hostDescription}{Environment.NewLine}{Environment.NewLine}" +
            $"Completion mode: {CompletionModeSettings.Mode} · SSMS IntelliSense (active window): {ssmsIntelliSense} · {_modeController?.Status ?? "mode controller unavailable"}{Environment.NewLine}" +
            $"SSMS IntelliSense commands:{Environment.NewLine}{intelliSenseCommands}{Environment.NewLine}{Environment.NewLine}" +
            $"Editor content types seen:{Environment.NewLine}{contentTypes}{Environment.NewLine}{Environment.NewLine}" +
            $"Engine: {engine}{Environment.NewLine}Engine path: {EngineHost.ServerPath}{Environment.NewLine}{Environment.NewLine}" +
            $"Completion: {CompletionStats.Summary}{Environment.NewLine}Providers for SQL editors:{Environment.NewLine}{CompletionProviderReport.Summary}{Environment.NewLine}{Environment.NewLine}" +
            $"Commands and key bindings (step 4):{Environment.NewLine}{bindings}{Environment.NewLine}{Environment.NewLine}" +
            $"Schema catalogue (step 9): {(redact ? catalogueRedacted : catalogue)}{Environment.NewLine}{Environment.NewLine}" +
            $"Snippets: last expansion {SnippetExpander.LastOutcome ?? "none yet (type a shortcut such as ssf, then Tab)"}{Environment.NewLine}{Environment.NewLine}" +
            $"Environment labels: {Environments.EnvironmentTracker.Status}{Environment.NewLine}{Environment.NewLine}" +
            $"Active connection (step 6):{Environment.NewLine}{ConnectionProbe.Describe(dte, redact)}{Environment.NewLine}{Environment.NewLine}" +
            $"Full log: {SpikeLog.FilePath}";

        // Server, database and user names appear in the dialog only; the log (which gets shared) is redacted.
        SpikeLog.Info("Diagnostics command invoked." + Environment.NewLine + Summary(redact: true));
        var summary = Summary(redact: false);
        SpikeLog.Pane?.Activate();
        VsShellUtilities.ShowMessageBox(
            this,
            summary,
            "SQL Companion - S1 diagnostics",
            OLEMSGICON.OLEMSGICON_INFO,
            OLEMSGBUTTON.OLEMSGBUTTON_OK,
            OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }
}
