using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Formatting;
using SqlCompanion.Engine.Snippets;
using SqlCompanion.History;
using SqlCompanion.Metadata.Sqlite;
using SqlCompanion.Server.Lsp;

// stdio transport: stdout carries protocol messages only. Diagnostics/logging must go to stderr.
using var stdout = Console.OpenStandardOutput();
using var stdin = Console.OpenStandardInput();

// Catalogue snapshots persist per user so a new session starts from the last known catalogue. The variable names
// another file, or "off".
var storeSetting = Environment.GetEnvironmentVariable("SQLCOMPANION_CATALOGUE_STORE");
var store = string.Equals(storeSetting, "off", StringComparison.OrdinalIgnoreCase)
    ? null
    : new SqliteCatalogueStore(string.IsNullOrWhiteSpace(storeSetting) ? SqliteCatalogueStore.DefaultPath : storeSetting, message => Console.Error.WriteLine(message));

// Custom snippets: *.json files in %APPDATA%\SqlCompanion\snippets, or in the folder the variable names.
var snippetDirectory = Environment.GetEnvironmentVariable("SQLCOMPANION_SNIPPETS");
var snippets = new SnippetLibrary(
    [string.IsNullOrWhiteSpace(snippetDirectory) ? SnippetLibrary.DefaultDirectory : snippetDirectory],
    message => Console.Error.WriteLine(message));

// Configured join relationships (CMP-008): %APPDATA%\SqlCompanion\relationships.json, or the file the variable names.
var relationshipFile = Environment.GetEnvironmentVariable("SQLCOMPANION_RELATIONSHIPS");
var relationships = new RelationshipLibrary(
    string.IsNullOrWhiteSpace(relationshipFile) ? RelationshipLibrary.DefaultPath : relationshipFile,
    message => Console.Error.WriteLine(message));

// Alias conventions (CMP-007): %APPDATA%\SqlCompanion\aliases.json, or the file the variable names.
var aliasFile = Environment.GetEnvironmentVariable("SQLCOMPANION_ALIASES");
var aliases = new AliasSettings(
    string.IsNullOrWhiteSpace(aliasFile) ? AliasSettings.DefaultPath : aliasFile,
    message => Console.Error.WriteLine(message));

// Ranking (CMP-011): the completions this user chooses, kept in %LOCALAPPDATA%\SqlCompanion\usage.json (or the file the
// variable names, or "off"), applied unless %APPDATA%\SqlCompanion\ranking.json (or SQLCOMPANION_RANKING) turns it off.
var rankingFile = Environment.GetEnvironmentVariable("SQLCOMPANION_RANKING");
var ranking = new RankingSettings(
    string.IsNullOrWhiteSpace(rankingFile) ? RankingSettings.DefaultPath : rankingFile,
    message => Console.Error.WriteLine(message));
var usageSetting = Environment.GetEnvironmentVariable("SQLCOMPANION_USAGE_HISTORY");
var usage = string.Equals(usageSetting, "off", StringComparison.OrdinalIgnoreCase)
    ? null
    : new UsageHistory(
        string.IsNullOrWhiteSpace(usageSetting) ? UsageHistory.DefaultPath : usageSetting,
        () => ranking.UsageHistory,
        message => Console.Error.WriteLine(message));

// Rule severities (ANA-007): %APPDATA%\SqlCompanion\rules.json, or the file the variable names, overridden by the nearest
// sqlcompanion.json above the script.
var ruleFile = Environment.GetEnvironmentVariable("SQLCOMPANION_RULES");
var rules = new RuleSettings(
    string.IsNullOrWhiteSpace(ruleFile) ? RuleSettings.DefaultPath : ruleFile,
    message => Console.Error.WriteLine(message));

// Formatting style (FMT-002): %APPDATA%\SqlCompanion\format.json, or the file the variable names.
var formatFile = Environment.GetEnvironmentVariable("SQLCOMPANION_FORMAT");
var format = new FormatSettings(
    string.IsNullOrWhiteSpace(formatFile) ? FormatSettings.DefaultPath : formatFile,
    message => Console.Error.WriteLine(message));

// SQL history (HIS-001): versions of every query window, encrypted, in %LOCALAPPDATA%\SqlCompanion\history.db (or the file the
// variable names, or "off"), within the limits of %APPDATA%\SqlCompanion\history.json (or SQLCOMPANION_HISTORY_SETTINGS).
var historySettingsFile = Environment.GetEnvironmentVariable("SQLCOMPANION_HISTORY_SETTINGS");
var historySettings = new HistorySettings(
    string.IsNullOrWhiteSpace(historySettingsFile) ? HistorySettings.DefaultPath : historySettingsFile,
    message => Console.Error.WriteLine(message));
var historySetting = Environment.GetEnvironmentVariable("SQLCOMPANION_HISTORY");
using var history = string.Equals(historySetting, "off", StringComparison.OrdinalIgnoreCase)
    ? null
    : new HistoryRecorder(
        new HistoryStore(string.IsNullOrWhiteSpace(historySetting) ? HistoryStore.DefaultPath : historySetting, message => Console.Error.WriteLine(message)),
        () => historySettings.Current,
        message => Console.Error.WriteLine(message));

var (rpc, server) = LanguageServerHost.Start(stdout, stdin, catalogueStore: store, snippets: snippets, relationships: relationships, aliases: aliases, usage: usage, rules: rules, format: format, history: history);
using var serverLifetime = server;

var finished = await Task.WhenAny(server.ExitCode, rpc.Completion).ConfigureAwait(false);
rpc.Dispose();

// Per LSP: exit code 0 only if 'shutdown' preceded 'exit'; a dropped connection is abnormal.
return finished == server.ExitCode ? await server.ExitCode.ConfigureAwait(false) : 1;
