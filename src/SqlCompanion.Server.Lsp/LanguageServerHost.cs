using System.Text.Json;
using Microsoft.VisualStudio.Threading;
using SqlCompanion.Engine.Analysis;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Formatting;
using SqlCompanion.Engine.Snippets;
using SqlCompanion.History;
using StreamJsonRpc;

namespace SqlCompanion.Server.Lsp;

public static class LanguageServerHost
{
    /// <summary>
    /// Wires a <see cref="LanguageServer"/> to a header-delimited JSON-RPC connection and starts listening.
    /// Messages are dispatched one at a time, in arrival order, so <c>didChange</c> notifications
    /// are applied in the sequence the client sent them.
    /// </summary>
    /// <param name="sending">Stream the server writes responses and notifications to.</param>
    /// <param name="receiving">Stream the server reads client messages from.</param>
    /// <param name="catalogueProvider">Null for SQL Server; tests pass a fake.</param>
    /// <param name="catalogueStore">Durable catalogue snapshots; null keeps them in memory (tests).</param>
    /// <param name="snippets">Built-in and custom snippets; null for built-ins only (tests).</param>
    /// <param name="relationships">Configured join relationships (CMP-008); null for foreign keys only (tests).</param>
    /// <param name="aliases">Alias conventions (CMP-007); null for the defaults (tests).</param>
    /// <param name="usage">Local usage history for ranking (CMP-011); null ranks by relevance and label only.</param>
    /// <param name="rules">Rule severities (ANA-007), personal and per project; null for the defaults (tests).</param>
    /// <param name="format">Formatting style (FMT-002); null for the default profile (tests).</param>
    /// <param name="history">SQL history (HIS-001); null keeps none (tests).</param>
    public static (JsonRpc Rpc, LanguageServer Server) Start(
        Stream sending,
        Stream receiving,
        SqlCompanion.Engine.Metadata.ICatalogueProvider? catalogueProvider = null,
        SqlCompanion.Engine.Metadata.ICatalogueStore? catalogueStore = null,
        SnippetLibrary? snippets = null,
        RelationshipLibrary? relationships = null,
        AliasSettings? aliases = null,
        UsageHistory? usage = null,
        RuleSettings? rules = null,
        FormatSettings? format = null,
        HistoryRecorder? history = null)
    {
        var connections = new DocumentConnections(catalogueProvider, message => Console.Error.WriteLine(message), catalogueStore);
        var resolution = new ResolutionDiagnosticService(connections);
        var diagnostics = new SuppressingDiagnosticService(new CompositeDiagnosticService(
            new SyntaxDiagnosticService(), resolution, new QueryRiskDiagnosticService(), new UnusedDeclarationDiagnosticService(), new PerformanceDiagnosticService(connections)));
        var server = new LanguageServer(
            new RankedCompletionService(
                new SnippetCompletionService(new SchemaCompletionService(connections, relationships, aliases is null ? null : () => aliases.Current), snippets ?? new SnippetLibrary([])),
                usage),
            new SqlFormattingService(() => format?.Current ?? StyleProfile.Default, resolution.DefinedNames),
            rules is null ? diagnostics : new ConfiguredDiagnosticService(diagnostics, rules.For),
            connections,
            new SignatureHelpService(connections),
            new WildcardExpansionService(connections),
            new ColumnPickerService(connections),
            usage,
            history,
            rules);

        var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(sending, receiving, CreateFormatter()))
        {
            SynchronizationContext = new NonConcurrentSynchronizationContext(sticky: false),
        };

        rpc.AddLocalRpcTarget(server, new JsonRpcTargetOptions { AllowNonPublicInvocation = false });
        server.Client = rpc;
        rpc.StartListening();
        return (rpc, server);
    }

    public static SystemTextJsonFormatter CreateFormatter()
    {
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        formatter.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
        return formatter;
    }
}
