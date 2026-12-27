using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SqlCompanion.Spikes.S1.Environments;

/// <summary>An opaque colour, and the text colour that reads best on it.</summary>
public readonly struct EnvironmentColour
{
    public EnvironmentColour(byte red, byte green, byte blue) => (Red, Green, Blue) = (red, green, blue);

    public byte Red { get; }

    public byte Green { get; }

    public byte Blue { get; }

    /// <summary>
    /// Black text rather than white: whichever has the higher WCAG 2 contrast ratio, (L₁ + 0.05) / (L₂ + 0.05). They are
    /// equal at a luminance of √(1.05 · 0.05) − 0.05, and the better one is never below 4.58 : 1 (AA for body text).
    /// </summary>
    public bool NeedsDarkText => Luminance + 0.05 > Math.Sqrt(1.05 * 0.05);

    /// <summary>WCAG 2 relative luminance, 0 (black) to 1 (white).</summary>
    public double Luminance => (0.2126 * Linear(Red)) + (0.7152 * Linear(Green)) + (0.0722 * Linear(Blue));

    /// <summary>Reads <c>#RRGGBB</c>.</summary>
    public static bool TryParse(string? text, out EnvironmentColour colour)
    {
        colour = default;
        if (text is not { Length: 7 } || text[0] != '#' || !int.TryParse(text.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        colour = new EnvironmentColour((byte)(value >> 16), (byte)(value >> 8), (byte)value);
        return true;
    }

    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", Red, Green, Blue);

    private static double Linear(byte channel)
    {
        var value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}

/// <summary>What a connection is labelled as.</summary>
public sealed class EnvironmentLabel
{
    public EnvironmentLabel(string name, EnvironmentColour colour) => (Name, Colour) = (name, colour);

    public string Name { get; }

    public EnvironmentColour Colour { get; }
}

/// <summary>One rule: connections whose server and database match are this environment.</summary>
public sealed class EnvironmentRule
{
    public EnvironmentRule(string server, string? database, string environment, EnvironmentColour? colour = null) =>
        (Server, Database, Environment, Colour) = (server, database, environment, colour);

    /// <summary>The server as SSMS shows it; <c>*</c> stands for any characters, <c>?</c> for one.</summary>
    public string Server { get; }

    /// <summary>Null for every database.</summary>
    public string? Database { get; }

    /// <summary>development, test, staging, production, none, or a name of the user's own.</summary>
    public string Environment { get; }

    public EnvironmentColour? Colour { get; }

    public bool Matches(string server, string? database) =>
        IsMatch(Server, server) && (Database is null || (database is not null && IsMatch(Database, database)));

    internal bool IsFor(string server, string? database) =>
        string.Equals(Server, server, StringComparison.OrdinalIgnoreCase) && string.Equals(Database, database, StringComparison.OrdinalIgnoreCase);

    /// <summary>Greedy wildcard match with one backtracking point: O(pattern × text), whatever the pattern.</summary>
    internal static bool IsMatch(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, resume = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                (star, resume) = (p++, t);
            }
            else if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                (p, t) = (star + 1, ++resume);
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }
}

/// <summary>
/// ENV-001: the rules of <c>%APPDATA%\SqlCompanion\environments.json</c>. The first rule that matches decides; a connection
/// no rule matches has no label.
/// <code>
/// { "rules": [ { "server": "*prod*", "environment": "production" },
///              { "server": "sql01", "database": "*_test", "environment": "test" },
///              { "server": "reports", "environment": "Reporting", "colour": "#8250DF" } ],
///   "colours": { "production": "#B00020" } }
/// </code>
/// </summary>
public sealed class EnvironmentRules
{
    /// <summary>The rule value for "no label", to except a connection from a wider rule.</summary>
    public const string None = "none";

    public static readonly EnvironmentRules Empty = new(Array.Empty<EnvironmentRule>(), new Dictionary<string, EnvironmentColour>(StringComparer.OrdinalIgnoreCase), null);

    /// <summary>The four the specification names, safest first.</summary>
    public static readonly IReadOnlyList<string> Standard = new[] { "development", "test", "staging", "production" };

    private static readonly Dictionary<string, EnvironmentColour> StandardColours = new(StringComparer.OrdinalIgnoreCase)
    {
        ["development"] = new(0x2E, 0x7D, 0x32), // green
        ["test"] = new(0x15, 0x65, 0xC0), // blue
        ["staging"] = new(0xF9, 0xA8, 0x25), // amber
        ["production"] = new(0xC6, 0x28, 0x28), // red
    };

    private static readonly EnvironmentColour CustomColour = new(0x6A, 0x1B, 0x9A); // purple

    private readonly IReadOnlyDictionary<string, EnvironmentColour> _colours;

    private EnvironmentRules(IReadOnlyList<EnvironmentRule> rules, IReadOnlyDictionary<string, EnvironmentColour> colours, string? problem) =>
        (Rules, _colours, Problem) = (rules, colours, problem);

    public IReadOnlyList<EnvironmentRule> Rules { get; }

    /// <summary>Why the file could not be used; it holds no names. Null when it could.</summary>
    public string? Problem { get; }

    public static EnvironmentRules Broken(string problem) => new(Empty.Rules, Empty._colours, problem);

    /// <summary>The label of a connection; null for none.</summary>
    public EnvironmentLabel? Classify(string? server, string? database)
    {
        if (string.IsNullOrEmpty(server) || Rules.FirstOrDefault(r => r.Matches(server!, database)) is not { } rule || IsNone(rule.Environment))
        {
            return null;
        }

        var colour = rule.Colour
            ?? (_colours.TryGetValue(rule.Environment, out var chosen) || StandardColours.TryGetValue(rule.Environment, out chosen) ? chosen : CustomColour);
        return new EnvironmentLabel(rule.Environment, colour);
    }

    /// <summary>
    /// Reads the file's text. One mistake makes the whole file unusable, with the reason in <see cref="Problem"/>: a rule
    /// skipped quietly could be the one for production.
    /// </summary>
    public static EnvironmentRules Parse(string json)
    {
        try
        {
            var root = Load(json);
            Expect(root, "the file", "rules", "colours", "colors");
            var colours = new Dictionary<string, EnvironmentColour>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in (Child<JObject>(root, "colours") ?? Child<JObject>(root, "colors"))?.Properties() ?? Enumerable.Empty<JProperty>())
            {
                colours[property.Name] = ReadColour(property.Value);
            }

            var rules = new List<EnvironmentRule>();
            foreach (var item in Child<JArray>(root, "rules") ?? new JArray())
            {
                var rule = item as JObject ?? throw Mistake(item, "a rule must be an object");
                Expect(rule, "a rule", "server", "database", "environment", "colour", "color");
                var colour = rule["colour"] ?? rule["color"];
                rules.Add(new EnvironmentRule(
                    Text(rule, "server") ?? throw Mistake(rule, "a rule needs a \"server\""),
                    Text(rule, "database"),
                    Text(rule, "environment") ?? throw Mistake(rule, "a rule needs an \"environment\""),
                    colour is null ? null : ReadColour(colour)));
            }

            return new EnvironmentRules(rules, colours, null);
        }
        catch (JsonReaderException exception)
        {
            return Broken(exception.Data.Contains("own") ? exception.Message : $"line {exception.LineNumber} is not valid JSON");
        }
    }

    /// <summary>
    /// The file's text with the connection marked. A rule for one database goes first; one for a whole server goes after
    /// that server's own database rules and before whatever else decides about it now. <see cref="None"/> removes the
    /// mark, and adds an exception only where a wider rule would still label the connection.
    /// </summary>
    /// <param name="json">The present text; null or blank when there is no file.</param>
    /// <param name="server">The server, literally.</param>
    /// <param name="database">Null to mark every database on it.</param>
    /// <param name="environment">What it is.</param>
    /// <exception cref="InvalidOperationException">The present text is not usable: it is never overwritten.</exception>
    public static string Mark(string? json, string server, string? database, string environment)
    {
        var text = string.IsNullOrWhiteSpace(json) ? "{}" : json!;
        if (Parse(text).Problem is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var root = Load(text);
        if (root["rules"] is not JArray rules)
        {
            root["rules"] = rules = new JArray();
        }

        foreach (var same in Read(rules).Where(r => r.Rule.IsFor(server, database)).ToList())
        {
            same.Item.Remove();
        }

        if (!IsNone(environment) || Read(rules).Any(r => r.Rule.Matches(server, database) && !IsOwnDatabaseRule(r.Rule)))
        {
            var at = database is null
                ? Read(rules).TakeWhile(r => IsOwnDatabaseRule(r.Rule) || !EnvironmentRule.IsMatch(r.Rule.Server, server)).Count()
                : 0;
            var rule = new JObject { ["server"] = server };
            if (database is not null)
            {
                rule["database"] = database;
            }

            rule["environment"] = environment;
            rules.Insert(at, rule);
        }

        return root.ToString(Formatting.Indented) + System.Environment.NewLine;

        bool IsOwnDatabaseRule(EnvironmentRule rule) =>
            database is null && rule.Database is not null && string.Equals(rule.Server, server, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether rewriting the text would lose comments.</summary>
    public static bool HasComments(string json)
    {
        using var reader = new JsonTextReader(new StringReader(json));
        while (reader.Read())
        {
            if (reader.TokenType == JsonToken.Comment)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNone(string environment) => string.Equals(environment, None, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<(JToken Item, EnvironmentRule Rule)> Read(JArray rules) =>
        rules.Select(item => (item, new EnvironmentRule((string)item["server"]!, (string?)item["database"], (string)item["environment"]!)));

    private static JObject Load(string json)
    {
        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
        var root = JObject.Load(reader, new JsonLoadSettings { CommentHandling = CommentHandling.Ignore, LineInfoHandling = LineInfoHandling.Load });
        while (reader.Read())
        {
            // only comments may follow; the reader itself refuses anything else
        }

        return root;
    }

    private static T? Child<T>(JObject owner, string name) where T : JToken =>
        owner[name] switch
        {
            null => null,
            T value => value,
            var other => throw Mistake(other, $"\"{name}\" has the wrong type"),
        };

    private static string? Text(JObject owner, string name)
    {
        var value = Child<JValue>(owner, name);
        return value is null ? null
            : value.Type == JTokenType.String && ((string)value!).Trim() is { Length: > 0 } text ? text
            : throw Mistake(value, $"\"{name}\" must be text");
    }

    private static EnvironmentColour ReadColour(JToken value) =>
        value.Type == JTokenType.String && EnvironmentColour.TryParse((string?)value, out var colour) ? colour : throw Mistake(value, "a colour must look like #C62828");

    /// <summary>A misspelt name would otherwise be ignored: <c>"databse"</c> makes a rule for every database.</summary>
    private static void Expect(JObject owner, string what, params string[] names)
    {
        if (owner.Properties().FirstOrDefault(p => !names.Contains(p.Name, StringComparer.Ordinal)) is { } unknown)
        {
            throw Mistake(unknown, $"{what} has an unknown name; known are {string.Join(", ", names)}");
        }
    }

    private static JsonReaderException Mistake(JToken at, string what)
    {
        var line = ((IJsonLineInfo)at).LineNumber;
        var exception = new JsonReaderException($"line {line}: {what}", at.Path, line, ((IJsonLineInfo)at).LinePosition, null);
        exception.Data["own"] = true;
        return exception;
    }
}

/// <summary>
/// The rules file, re-read when it changes. Missing means no rules; one that cannot be read is <see cref="EnvironmentRules.Broken"/>,
/// which the windows show: labels never disappear without a word.
/// </summary>
public sealed class EnvironmentRulesFile
{
    private readonly Action<string> _log;
    private (DateTime Written, long Length)? _stamp;

    public EnvironmentRulesFile(string path, Action<string> log) => (FilePath, _log) = (path, log);

    public string FilePath { get; }

    public EnvironmentRules Current { get; private set; } = EnvironmentRules.Empty;

    /// <summary>Reads the file if it changed since the last call.</summary>
    public EnvironmentRules Refresh()
    {
        try
        {
            var file = new FileInfo(FilePath);
            (DateTime, long)? stamp = file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
            if (stamp != _stamp)
            {
                Current = stamp is null ? EnvironmentRules.Empty : EnvironmentRules.Parse(File.ReadAllText(FilePath));
                _stamp = stamp; // only once it was read: a file an editor still holds is tried again
                _log(Current.Problem is { } problem ? $"Environments: file not usable, {problem}." : $"Environments: {Current.Rules.Count} rule(s).");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (Current.Problem is null)
            {
                _log($"Environments: file not readable ({exception.GetType().Name}).");
            }

            Current = EnvironmentRules.Broken("the file could not be opened");
            _stamp = (DateTime.MinValue, -1);
        }

        return Current;
    }

    /// <summary>
    /// Marks a connection and saves; the text before is kept in <c>environments.json.bak</c>. The new file replaces the old
    /// one in one step, so a crash leaves one or the other.
    /// </summary>
    /// <returns>Whether comments were lost (they are in the backup).</returns>
    public bool Mark(string server, string? database, string environment)
    {
        var before = File.Exists(FilePath) ? File.ReadAllText(FilePath) : null;
        var after = EnvironmentRules.Mark(before, server, database, environment);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var draft = FilePath + ".new";
        File.WriteAllText(draft, after);
        if (before is null)
        {
            File.Move(draft, FilePath);
        }
        else
        {
            File.Replace(draft, FilePath, FilePath + ".bak");
        }

        Refresh();
        return !string.IsNullOrWhiteSpace(before) && EnvironmentRules.HasComments(before!);
    }
}
