using SqlCompanion.Engine.Snippets;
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

var (rpc, server) = LanguageServerHost.Start(stdout, stdin, catalogueStore: store, snippets: snippets);
using var serverLifetime = server;

var finished = await Task.WhenAny(server.ExitCode, rpc.Completion).ConfigureAwait(false);
rpc.Dispose();

// Per LSP: exit code 0 only if 'shutdown' preceded 'exit'; a dropped connection is abnormal.
return finished == server.ExitCode ? await server.ExitCode.ConfigureAwait(false) : 1;
