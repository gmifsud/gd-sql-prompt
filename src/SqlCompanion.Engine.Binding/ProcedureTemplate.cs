using System.Text;
using SqlCompanion.Engine.Metadata;

namespace SqlCompanion.Engine.Binding;

/// <summary>
/// CMP-006: the execution template for a procedure chosen after <c>EXEC</c> — its name, then one named argument per
/// parameter in declaration order, each an editable snippet field with the parameter's type in a trailing comment:
/// <code>
/// dbo.GetOrders
///     @CustomerId = NULL, -- int
///     @Total = @Total OUTPUT -- money
/// </code>
/// Named arguments, so the call stays correct if the parameter order changes. <c>NULL</c> is a placeholder, not a guess at
/// a default: SQL Server does not report T-SQL parameter defaults, so every parameter is listed.
/// </summary>
public static class ProcedureTemplate
{
    private const string Indent = "    ";

    /// <summary>
    /// The item with the template as an LSP snippet and a plain preview as documentation; the item unchanged when the
    /// procedure has no parameters.
    /// </summary>
    public static CompletionItem Apply(CompletionItem item, DbObject procedure)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(procedure);
        var parameters = procedure.Parameters.Where(p => p.Name.Length > 1).OrderBy(p => p.Ordinal).ToList();
        if (parameters.Count == 0)
        {
            return item;
        }

        var template = new StringBuilder(Escape(item.Label));
        var preview = new StringBuilder(item.Label);
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            var last = i == parameters.Count - 1;
            var value = parameter.IsOutput ? parameter.Name : "NULL";
            var output = parameter.IsOutput ? " OUTPUT" : string.Empty;
            var separator = last ? string.Empty : ",";
            var comment = " -- " + parameter.DataType;
            template.Append('\n').Append(Indent).Append(Escape(parameter.Name)).Append(" = ${").Append(i + 1).Append(':').Append(Escape(value)).Append('}')
                .Append(output).Append(separator).Append(last ? "$0" : string.Empty).Append(Escape(comment));
            preview.Append('\n').Append(Indent).Append(parameter.Name).Append(" = ").Append(value).Append(output).Append(separator).Append(comment);
        }

        return item with { InsertText = template.ToString(), Documentation = preview.ToString(), InsertTextIsSnippet = true };
    }

    /// <summary>
    /// A template fits where the procedure name is the last thing on its line: a call that already has arguments, or
    /// a name being corrected mid-line, gets the name alone.
    /// </summary>
    public static bool Fits(string text, int position)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (var i = position; i < text.Length && text[i] is not ('\n' or '\r'); i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The snippet syntax's escapes (SNP-004): <c>\$</c>, <c>\}</c>, <c>\\</c>.</summary>
    private static string Escape(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal).Replace("}", "\\}", StringComparison.Ordinal);
}
