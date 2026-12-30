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
        CanSuppress = rule.Value<bool>("canSuppress");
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

    /// <summary>A comment in the script can accept one finding of this rule (ANA-008).</summary>
    public bool CanSuppress { get; }

    /// <summary>A project's file wins over the personal one, so changing the rule here would do nothing.</summary>
    public bool CanChange => IsConfigurable && SetBy != "project";
}

/// <summary>A comment to insert, and where in it the reason is typed; or why there is none.</summary>
public sealed class EngineSuppression
{
    internal EngineSuppression(object? tag, int start, string text, int caret)
    {
        Tag = tag;
        Start = start;
        Text = text;
        Caret = caret;
    }

    internal EngineSuppression(string problem) => Problem = problem;

    /// <summary>The snapshot <see cref="Start"/> is an offset in.</summary>
    public object? Tag { get; }

    public int Start { get; }

    public string Text { get; } = string.Empty;

    /// <summary>Offset in <see cref="Text"/>.</summary>
    public int Caret { get; }

    public string? Problem { get; }
}

/// <content>Rules and suppressions (ANA-007, ANA-008, ANA-010).</content>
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

    /// <summary>
    /// The comment that suppresses a rule for the statement at <paramref name="offset"/> in <paramref name="text"/>, the exact
    /// editor snapshot, which is sent first.
    /// </summary>
    public async Task<EngineSuppression> SuppressAsync(string uri, DocumentText text, int offset, string rule, CancellationToken cancellationToken)
    {
        OpenDocument? document;
        lock (_gate)
        {
            _documents.TryGetValue(uri, out document);
        }

        if (document is null)
        {
            return new EngineSuppression("the document is not tracked");
        }

        document.Debounce?.Change(Timeout.Infinite, Timeout.Infinite);
        await SendChangeAsync(document, text).ConfigureAwait(false);

        var lineStarts = LineStarts(text.Text);
        var (result, problem) = await InvokeExtensionAsync("sqlwc/suppress", new { textDocument = new { uri }, position = Position(lineStarts, offset), rule }, cancellationToken).ConfigureAwait(false);
        if (result is not JObject edit)
        {
            return new EngineSuppression(problem ?? "there is no statement to suppress it for");
        }

        var start = Offset(lineStarts, text.Text.Length, edit["position"]);
        var newText = edit.Value<string>("newText") ?? string.Empty;
        var caret = edit.Value<int>("caret");
        return start < 0 || caret < 0 || caret > newText.Length
            ? new EngineSuppression("the engine returned a place outside the document")
            : new EngineSuppression(text.Tag, start, newText, caret);
    }
}
