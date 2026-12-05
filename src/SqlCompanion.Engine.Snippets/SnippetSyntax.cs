using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security;
using System.Text;

// This file is also compiled into the SSMS extension (.NET Framework 4.8), which has neither span overloads of
// int.Parse nor ArgumentNullException.ThrowIfNull.
#pragma warning disable CA1846, CA1510

namespace SqlCompanion.Engine.Snippets;

/// <summary>A piece of a parsed snippet body.</summary>
public enum SnippetPartKind
{
    /// <summary>Literal text.</summary>
    Text,

    /// <summary>An editable field: <c>$1</c>, <c>${1:default}</c>, <c>${1|a,b|}</c>. Fields sharing an index are linked.</summary>
    Field,

    /// <summary>Where the cursor ends: <c>$0</c>.</summary>
    FinalCursor,
}

/// <summary>One part of a snippet body (a class, not a record: this file is also compiled for .NET Framework 4.8).</summary>
public sealed class SnippetPart
{
    public SnippetPart(SnippetPartKind kind, string text, int index = 0)
    {
        Kind = kind;
        Text = text;
        Index = index;
    }

    public SnippetPartKind Kind { get; }

    /// <summary>Literal text, or a field's default.</summary>
    public string Text { get; }

    /// <summary>A field's index (1-based); 0 for the final cursor.</summary>
    public int Index { get; }
}

/// <summary>
/// The LSP / TextMate snippet syntax subset SQL snippets need (SNP-004): <c>$1</c>, <c>${1}</c>, <c>${1:default}</c>,
/// <c>${1|a,b|}</c> (the first choice is the default), <c>$0</c> / <c>${0}</c>, linked fields (a repeated index), and the
/// escapes <c>\$</c>, <c>\}</c>, <c>\\</c>. A <c>$</c> followed by a letter is literal (T-SQL has <c>$action</c>,
/// <c>$IDENTITY</c>); variables are not supported yet (SNP-006). A nested field's default is kept as text.
/// </summary>
public static class SnippetSyntax
{
    public static List<SnippetPart> Parse(string body)
    {
        if (body is null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        var parts = new List<SnippetPart>();
        var text = new StringBuilder();
        var i = 0;
        ParseSequence(body, ref i, parts, text, inField: false);
        Flush(parts, text);
        return parts;
    }

    /// <summary>The snippet with every field at its default, and the cursor offset ($0, else the end).</summary>
    public static string ExpandPlain(IReadOnlyList<SnippetPart> parts, out int cursor)
    {
        var defaults = Defaults(parts);
        var builder = new StringBuilder();
        cursor = -1;
        foreach (var part in parts)
        {
            switch (part.Kind)
            {
                case SnippetPartKind.Text:
                    builder.Append(part.Text);
                    break;
                case SnippetPartKind.Field:
                    builder.Append(defaults[part.Index]);
                    break;
                default:
                    cursor = builder.Length;
                    break;
            }
        }

        if (cursor < 0)
        {
            cursor = builder.Length;
        }

        return builder.ToString();
    }

    /// <summary>
    /// A Visual Studio <c>.snippet</c> document (the format SSMS's own snippet engine expands): one literal per field
    /// index, so repeated indexes stay linked; <c>$0</c> becomes <c>$end$</c>; a literal <c>$</c> is doubled.
    /// </summary>
    public static string ToVsSnippetXml(string shortcut, string title, string description, IReadOnlyList<SnippetPart> parts)
    {
        var defaults = Defaults(parts);
        var code = new StringBuilder();
        foreach (var part in parts)
        {
            switch (part.Kind)
            {
                case SnippetPartKind.Text:
                    code.Append(part.Text.Replace("$", "$$"));
                    break;
                case SnippetPartKind.Field:
                    code.Append('$').Append(FieldId(part.Index)).Append('$');
                    break;
                default:
                    code.Append("$end$");
                    break;
            }
        }

        var xml = new StringBuilder();
        xml.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
        xml.Append("<CodeSnippets xmlns=\"http://schemas.microsoft.com/VisualStudio/2005/CodeSnippet\">\n");
        xml.Append("  <CodeSnippet Format=\"1.0.0\">\n");
        xml.Append("    <Header>\n");
        xml.Append("      <Title>").Append(Escape(title)).Append("</Title>\n");
        xml.Append("      <Shortcut>").Append(Escape(shortcut)).Append("</Shortcut>\n");
        xml.Append("      <Description>").Append(Escape(description)).Append("</Description>\n");
        xml.Append("      <SnippetTypes><SnippetType>Expansion</SnippetType></SnippetTypes>\n");
        xml.Append("    </Header>\n");
        xml.Append("    <Snippet>\n");
        xml.Append("      <Declarations>\n");
        foreach (var pair in defaults)
        {
            xml.Append("        <Literal><ID>").Append(FieldId(pair.Key)).Append("</ID><ToolTip>Field ")
                .Append(pair.Key.ToString(CultureInfo.InvariantCulture)).Append("</ToolTip><Default>")
                .Append(Escape(pair.Value)).Append("</Default></Literal>\n");
        }

        xml.Append("      </Declarations>\n");
        xml.Append("      <Code Language=\"SQL\"><![CDATA[").Append(code.ToString().Replace("]]>", "]]]]><![CDATA[>")).Append("]]></Code>\n");
        xml.Append("    </Snippet>\n");
        xml.Append("  </CodeSnippet>\n");
        xml.Append("</CodeSnippets>\n");
        return xml.ToString();
    }

    /// <summary>Each field index's default: the first non-empty one written for it.</summary>
    public static SortedDictionary<int, string> Defaults(IReadOnlyList<SnippetPart> parts)
    {
        var defaults = new SortedDictionary<int, string>();
        foreach (var part in parts)
        {
            if (part.Kind != SnippetPartKind.Field)
            {
                continue;
            }

            if (!defaults.TryGetValue(part.Index, out var known) || known.Length == 0)
            {
                defaults[part.Index] = part.Text;
            }
        }

        return defaults;
    }

    private static string FieldId(int index) => "f" + index.ToString(CultureInfo.InvariantCulture);

    private static string Escape(string? text) => SecurityElement.Escape(text ?? string.Empty) ?? string.Empty;

    /// <summary>Parses until the end, or (inside a field default) until the unescaped closing brace.</summary>
    private static void ParseSequence(string body, ref int i, List<SnippetPart> parts, StringBuilder text, bool inField)
    {
        while (i < body.Length)
        {
            var c = body[i];
            if (c == '\\' && i + 1 < body.Length && (body[i + 1] == '$' || body[i + 1] == '}' || body[i + 1] == '\\'))
            {
                text.Append(body[i + 1]);
                i += 2;
                continue;
            }

            if (c == '}' && inField)
            {
                return;
            }

            if (c == '$' && i + 1 < body.Length && char.IsDigit(body[i + 1]))
            {
                var start = i + 1;
                var end = start;
                while (end < body.Length && char.IsDigit(body[end]))
                {
                    end++;
                }

                Flush(parts, text);
                AddField(parts, int.Parse(body.Substring(start, end - start), CultureInfo.InvariantCulture), string.Empty);
                i = end;
                continue;
            }

            if (c == '$' && i + 2 < body.Length && body[i + 1] == '{' && char.IsDigit(body[i + 2]) && TryParseBraced(body, ref i, parts, text))
            {
                continue;
            }

            text.Append(c);
            i++;
        }
    }

    /// <summary><c>${n}</c>, <c>${n:default}</c>, <c>${n|a,b|}</c>; false (and nothing consumed) when malformed.</summary>
    private static bool TryParseBraced(string body, ref int i, List<SnippetPart> parts, StringBuilder text)
    {
        var start = i + 2;
        var end = start;
        while (end < body.Length && char.IsDigit(body[end]))
        {
            end++;
        }

        if (end >= body.Length)
        {
            return false;
        }

        var index = int.Parse(body.Substring(start, end - start), CultureInfo.InvariantCulture);
        switch (body[end])
        {
            case '}':
                Flush(parts, text);
                AddField(parts, index, string.Empty);
                i = end + 1;
                return true;

            case ':':
            {
                var j = end + 1;
                var inner = new List<SnippetPart>();
                var innerText = new StringBuilder();
                ParseSequence(body, ref j, inner, innerText, inField: true);
                if (j >= body.Length)
                {
                    return false; // no closing brace: literal text
                }

                Flush(inner, innerText);
                var defaultText = new StringBuilder();
                foreach (var part in inner)
                {
                    defaultText.Append(part.Text); // a nested field keeps its default as text
                }

                Flush(parts, text);
                AddField(parts, index, defaultText.ToString());
                i = j + 1;
                return true;
            }

            case '|':
            {
                var close = body.IndexOf("|}", end + 1, StringComparison.Ordinal);
                if (close < 0)
                {
                    return false;
                }

                var choices = body.Substring(end + 1, close - end - 1).Split(',');
                Flush(parts, text);
                AddField(parts, index, choices.Length > 0 ? choices[0] : string.Empty);
                i = close + 2;
                return true;
            }

            default:
                return false;
        }
    }

    private static void AddField(List<SnippetPart> parts, int index, string defaultText) =>
        parts.Add(index == 0 ? new SnippetPart(SnippetPartKind.FinalCursor, string.Empty) : new SnippetPart(SnippetPartKind.Field, defaultText, index));

    private static void Flush(List<SnippetPart> parts, StringBuilder text)
    {
        if (text.Length > 0)
        {
            parts.Add(new SnippetPart(SnippetPartKind.Text, text.ToString()));
            text.Clear();
        }
    }
}
