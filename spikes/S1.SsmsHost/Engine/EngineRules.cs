using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace SqlCompanion.Spikes.S1.Engine;

/// <summary>What a rule means and how severe it is for one query window (ANA-010).</summary>
public sealed class EngineRule
{
    /// <summary>The severities a rule can have, as the engine and the rules file name them.</summary>
    public static readonly string[] Severities = ["error", "warning", "information", "hint", "off"];

    internal EngineRule(JToken rule)
    {
        Id = rule.Value<string>("id") ?? string.Empty;
        Title = rule.Value<string>("title") ?? string.Empty;
        Rationale = rule.Value<string>("rationale") ?? string.Empty;
        IsConfigurable = rule.Value<bool>("isConfigurable");
        Severity = rule.Value<string>("severity") ?? string.Empty;
        DefaultSeverity = rule.Value<string>("defaultSeverity") ?? string.Empty;
        SetBy = rule.Value<string>("setBy") ?? string.Empty;
    }

    public string Id { get; }

    public string Title { get; }

    public string Rationale { get; }

    /// <summary>False for syntax errors: the text does not parse, whatever a file says.</summary>
    public bool IsConfigurable { get; }

    public string Severity { get; }

    public string DefaultSeverity { get; }

    /// <summary><c>default</c>, <c>personal</c> or <c>project</c>.</summary>
    public string SetBy { get; }

    /// <summary>A project's file wins over the personal one, so changing the rule here would do nothing.</summary>
    public bool CanChange => IsConfigurable && SetBy != "project";
}

/// <content>Rules (ANA-007, ANA-010).</content>
public sealed partial class EngineConnection
{
    /// <summary>Every rule as it applies to the document; empty when the engine is unavailable.</summary>
    public async Task<IReadOnlyList<EngineRule>> GetRulesAsync(string uri, CancellationToken cancellationToken)
    {
        var (result, _) = await InvokeExtensionAsync("sqlwc/rules", new { textDocument = new { uri } }, cancellationToken).ConfigureAwait(false);
        return (result as JArray ?? new JArray()).Select(r => new EngineRule(r)).ToList();
    }

    /// <summary>Changes a rule in the personal file; open documents get new diagnostics.</summary>
    /// <returns>Why nothing was changed, or null.</returns>
    public async Task<string?> SetRuleAsync(string uri, string rule, string severity, CancellationToken cancellationToken)
    {
        var (result, problem) = await InvokeExtensionAsync("sqlwc/setRule", new { textDocument = new { uri }, rule, severity }, cancellationToken).ConfigureAwait(false);
        return result is JObject answer ? answer.Value<string>("problem") : problem ?? "the engine gave no answer";
    }
}
