using System.Collections.Frozen;
using System.Collections.Immutable;
using SqlCompanion.Engine.Binding;
using SqlCompanion.Engine.Syntax;

namespace SqlCompanion.Engine.Formatting;

/// <summary>What a word is where it stands; decides which casing policy applies to it.</summary>
internal enum WordRole : byte
{
    /// <summary>A name, or a word whose role is not certain: never re-cased by a policy.</summary>
    None,
    Keyword,
    Function,
    DataType,
}

/// <summary>
/// Gives every token its <see cref="WordRole"/> (FMT-002). T-SQL has few reserved words: <c>MATCHED</c>, <c>COUNT</c>
/// and <c>date</c> are syntax in one place and somebody's column in another, and under a case-sensitive collation
/// re-casing the column breaks the script. So a word gets a role from its <em>position</em>, and only where the grammar
/// leaves no other reading; anything else is <see cref="WordRole.None"/>.
/// </summary>
/// <remarks>
/// Every test ignores case and whitespace, so the roles are the same before and after formatting (idempotence).
/// One pass over the tree, O(tokens).
/// </remarks>
internal sealed class WordClassifier
{
    /// <summary>Built-in functions without a signature in <c>BuiltInFunctions.json</c>.</summary>
    private static readonly FrozenSet<string> MoreFunctions = Set(
        "STR", "CURRENT_TIMEZONE", "CURRENT_TIMEZONE_ID", "DATETIMEFROMPARTS", "SMALLDATETIMEFROMPARTS", "DATETIMEOFFSETFROMPARTS",
        "ISNUMERIC", "SIN", "COS", "TAN", "COT", "ASIN", "ACOS", "ATAN", "ATN2", "DEGREES", "RADIANS", "BIT_COUNT", "GET_BIT",
        "SET_BIT", "LEFT_SHIFT", "RIGHT_SHIFT", "STDEVP", "VARP", "CHECKSUM_AGG", "PRODUCT", "APPROX_PERCENTILE_CONT",
        "APPROX_PERCENTILE_DISC", "PERCENTILE_CONT", "PERCENTILE_DISC", "GROUPING_ID", "JSON_PATH_EXISTS", "JSON_OBJECTAGG",
        "JSON_ARRAYAGG", "JSON_CONTAINS", "NEWSEQUENTIALID", "IDENT_CURRENT", "IDENT_SEED", "IDENT_INCR", "OBJECT_DEFINITION",
        "SCHEMA_ID", "FILE_ID", "FILE_IDEX", "FILE_NAME", "FILEGROUP_ID", "FILEGROUP_NAME", "COL_NAME", "COL_LENGTH", "INDEX_COL",
        "INDEXPROPERTY", "INDEXKEY_PROPERTY", "TYPE_ID", "TYPE_NAME", "TYPEPROPERTY", "STATS_DATE", "SUSER_ID", "SUSER_NAME",
        "SUSER_SID", "USER_ID", "ORIGINAL_LOGIN", "ORIGINAL_DB_NAME", "DATABASE_PRINCIPAL_ID", "IS_MEMBER", "IS_ROLEMEMBER",
        "IS_SRVROLEMEMBER", "HAS_PERMS_BY_NAME", "PWDCOMPARE", "PWDENCRYPT", "HOST_ID", "PROGRAM_NAME", "APPLOCK_MODE",
        "APPLOCK_TEST", "ASSEMBLYPROPERTY", "OBJECTPROPERTYEX", "SESSIONPROPERTY", "FILEPROPERTY", "FILEPROPERTYEX",
        "FILEGROUPPROPERTY", "FULLTEXTCATALOGPROPERTY", "FULLTEXTSERVICEPROPERTY", "CONNECTIONPROPERTY", "CONTEXT_INFO",
        "SESSION_CONTEXT", "CURRENT_REQUEST_ID", "CURRENT_TRANSACTION_ID", "CURSOR_STATUS", "PARSENAME", "FORMATMESSAGE",
        "GETANSINULL", "MIN_ACTIVE_ROWVERSION", "ROWCOUNT_BIG", "BINARY_CHECKSUM", "ENCRYPTBYKEY", "DECRYPTBYKEY",
        "ENCRYPTBYPASSPHRASE", "DECRYPTBYPASSPHRASE", "ENCRYPTBYCERT", "DECRYPTBYCERT", "ENCRYPTBYASYMKEY", "DECRYPTBYASYMKEY",
        "KEY_GUID", "KEY_ID", "KEY_NAME", "CERT_ID", "CERTENCODED", "CERTPRIVATEKEY", "SIGNBYCERT", "SIGNBYASYMKEY",
        "VERIFYSIGNEDBYCERT", "VERIFYSIGNEDBYASYMKEY", "CRYPT_GEN_RANDOM", "TRIGGER_NESTLEVEL", "EVENTDATA", "TEXTPTR", "TEXTVALID",
        "COLUMNS_UPDATED", "BASE64_ENCODE", "BASE64_DECODE", "COLLATIONPROPERTY", "TERTIARY_WEIGHTS", "PUBLISHINGSERVERNAME",
        "SQL_VARIANT_PROPERTY", "GET_FILESTREAM_TRANSACTION_CONTEXT", "VECTOR_DISTANCE", "VECTOR_NORM", "VECTOR_NORMALIZE",
        "VECTORPROPERTY", "REGEXP_LIKE", "REGEXP_REPLACE", "REGEXP_SUBSTR", "REGEXP_INSTR", "REGEXP_COUNT", "EDIT_DISTANCE",
        "EDIT_DISTANCE_SIMILARITY", "JARO_WINKLER_DISTANCE", "JARO_WINKLER_SIMILARITY", "UNISTR", "AI_GENERATE_EMBEDDINGS");

    private static readonly FrozenSet<string> RowsetFunctions = Set(
        "OPENJSON", "STRING_SPLIT", "GENERATE_SERIES", "REGEXP_MATCHES", "REGEXP_SPLIT_TO_TABLE", "AI_GENERATE_CHUNKS");

    /// <summary>Reserved words that are functions when a <c>(</c> follows (<c>LEFT(…)</c>, not <c>LEFT JOIN</c>).</summary>
    private static readonly FrozenSet<string> ReservedFunctions = Set(
        "CONVERT", "TRY_CONVERT", "COALESCE", "NULLIF", "LEFT", "RIGHT", "CONTAINSTABLE", "FREETEXTTABLE", "OPENDATASOURCE", "OPENQUERY",
        "OPENROWSET", "OPENXML", "SEMANTICKEYPHRASETABLE", "SEMANTICSIMILARITYDETAILSTABLE", "SEMANTICSIMILARITYTABLE");

    /// <summary>
    /// Words Microsoft lists as reserved but SQL Server accepts as unquoted names (tested on SQL Server 2025 as column,
    /// qualified column, column definition and alias): <c>sys.columns.precision</c> is the usual one.
    /// </summary>
    private static readonly FrozenSet<string> NotReallyReserved = Set("PRECISION", "DISK", "DUMP", "LOAD", "SECURITYAUDIT");

    private static readonly FrozenSet<string> DataTypes = Set(
        "BIGINT", "BINARY", "BIT", "CHAR", "CHARACTER", "DATE", "DATETIME", "DATETIME2", "DATETIMEOFFSET", "DEC", "DECIMAL", "FLOAT",
        "GEOGRAPHY", "GEOMETRY", "HIERARCHYID", "IMAGE", "INT", "INTEGER", "JSON", "MONEY", "NCHAR", "NTEXT", "NUMERIC", "NVARCHAR",
        "REAL", "ROWVERSION", "SMALLDATETIME", "SMALLINT", "SMALLMONEY", "SQL_VARIANT", "SYSNAME", "TEXT", "TIME", "TIMESTAMP",
        "TINYINT", "UNIQUEIDENTIFIER", "VARBINARY", "VARCHAR", "VECTOR", "XML");

    private static readonly FrozenSet<string> SetOptions = Set(
        "ANSI_DEFAULTS", "ANSI_NULL_DFLT_OFF", "ANSI_NULL_DFLT_ON", "ANSI_NULLS", "ANSI_PADDING", "ANSI_WARNINGS", "ARITHABORT",
        "ARITHIGNORE", "CONCAT_NULL_YIELDS_NULL", "CONTEXT_INFO", "CURSOR_CLOSE_ON_COMMIT", "DATEFIRST", "DATEFORMAT",
        "DEADLOCK_PRIORITY", "FIPS_FLAGGER", "FMTONLY", "FORCEPLAN", "IMPLICIT_TRANSACTIONS", "LANGUAGE", "LOCK_TIMEOUT", "NOCOUNT",
        "NOEXEC", "NUMERIC_ROUNDABORT", "PARSEONLY", "QUERY_GOVERNOR_COST_LIMIT", "QUOTED_IDENTIFIER", "REMOTE_PROC_TRANSACTIONS",
        "SHOWPLAN_ALL", "SHOWPLAN_TEXT", "SHOWPLAN_XML", "XACT_ABORT");

    private static readonly FrozenSet<string> StatisticsOptions = Set("IO", "TIME", "XML", "PROFILE");

    private static readonly FrozenSet<string> IsolationWords = Set(
        "ISOLATION", "LEVEL", "COMMITTED", "UNCOMMITTED", "REPEATABLE", "SERIALIZABLE", "SNAPSHOT");

    private static readonly FrozenSet<string> TableHints = Set(
        "FORCESCAN", "FORCESEEK", "IGNORE_CONSTRAINTS", "IGNORE_TRIGGERS", "KEEPDEFAULTS", "KEEPIDENTITY", "NOEXPAND", "NOLOCK",
        "NOWAIT", "PAGLOCK", "READCOMMITTED", "READCOMMITTEDLOCK", "READPAST", "READUNCOMMITTED", "REPEATABLEREAD", "ROWLOCK",
        "SERIALIZABLE", "SNAPSHOT", "SPATIAL_WINDOW_MAX_CELLS", "TABLOCK", "TABLOCKX", "UPDLOCK", "XLOCK");

    private static readonly FrozenSet<string> QueryHints = Set(
        "CONCAT", "DISABLE", "ENABLE", "EXPAND", "EXTERNALPUSHDOWN", "FAST", "FORCE", "FORCED", "HASH", "HINT",
        "IGNORE_NONCLUSTERED_COLUMNSTORE_INDEX", "KEEP", "KEEPFIXED", "LABEL", "LOOP", "MAX_GRANT_PERCENT", "MAXDOP", "MAXRECURSION",
        "MIN_GRANT_PERCENT", "NO_PERFORMANCE_SPOOL", "OPTIMIZE", "PARAMETERIZATION", "QUERYTRACEON", "RECOMPILE", "ROBUST",
        "SCALEOUTEXECUTION", "SIMPLE", "UNKNOWN", "VIEWS");

    private static readonly FrozenSet<string> JoinWords = Set("APPLY", "HASH", "LOOP", "REMOTE", "REDUCE", "REDISTRIBUTE", "REPLICATE");

    private static readonly FrozenSet<string> TableSourceWords = Set("SYSTEM_TIME", "CONTAINED", "PATH", "SYSTEM", "REPEATABLE");

    private static readonly FrozenSet<string> OffsetWords = Set("OFFSET", "ROW", "ROWS", "FIRST", "NEXT", "ONLY");

    private static readonly FrozenSet<string> ForXmlJsonWords = Set(
        "XML", "JSON", "RAW", "AUTO", "EXPLICIT", "PATH", "ROOT", "ELEMENTS", "XSINIL", "ABSENT", "TYPE", "BINARY", "BASE64", "XMLDATA",
        "XMLSCHEMA", "INCLUDE_NULL_VALUES", "WITHOUT_ARRAY_WRAPPER");

    private static readonly FrozenSet<string> CursorOptions = Set(
        "LOCAL", "GLOBAL", "FORWARD_ONLY", "SCROLL", "STATIC", "KEYSET", "DYNAMIC", "FAST_FORWARD", "READ_ONLY", "SCROLL_LOCKS",
        "OPTIMISTIC", "TYPE_WARNING", "INSENSITIVE");

    private static readonly FrozenSet<string> FetchWords = Set("NEXT", "PRIOR", "FIRST", "LAST", "ABSOLUTE", "RELATIVE");

    private static readonly FrozenSet<string> ModuleOptions = Set(
        "RETURNS", "SCHEMABINDING", "RECOMPILE", "ENCRYPTION", "VIEW_METADATA", "NATIVE_COMPILATION", "INLINE", "CALLED", "INPUT", "CALLER",
        "SELF", "OWNER", "AFTER", "INSTEAD");

    private static readonly FrozenSet<string> ParameterOptions = Set("OUTPUT", "OUT", "READONLY");

    private static readonly FrozenSet<string> ObjectKinds = Set(
        "AGGREGATE", "ASSEMBLY", "CERTIFICATE", "CREDENTIAL", "LOGIN", "PARTITION", "QUEUE", "ROLE", "ROUTE", "SEQUENCE", "SERVICE",
        "SYNONYM", "TYPE");

    /// <summary>Keywords an expression can follow in a statement whose structure the parser does not know.</summary>
    private static readonly FrozenSet<string> ExpressionIntroducers = Set(
        "DEFAULT", "AS", "PRINT", "RETURN", "AND", "OR", "NOT", "CASE", "WHEN", "THEN", "ELSE", "IN", "BETWEEN", "LIKE");

    private static readonly FrozenSet<SyntaxKind> StatementKinds =
        Enum.GetValues<SyntaxKind>().Where(k => k.ToString().EndsWith("Statement", StringComparison.Ordinal)).ToFrozenSet();

    private enum ParenRole
    {
        /// <summary>Function arguments, a list, or a nested expression.</summary>
        Expression,

        /// <summary><c>(name type …, name type …)</c>.</summary>
        ColumnDefinitions,

        /// <summary><c>CAST(x AS type)</c>, <c>PARSE(x AS type USING c)</c>.</summary>
        Cast,

        /// <summary><c>CONVERT(type, x)</c>.</summary>
        Convert,

        /// <summary><c>nvarchar(max)</c>.</summary>
        TypeArguments,
        ModuleParameters,
        TableHints,
        QueryHints,
        Over,
        Trim,
    }

    /// <param name="Statement">The innermost statement: its node, else null.</param>
    /// <param name="Start">Index of the statement's first token.</param>
    /// <param name="Parent">The parent of the node being visited, within the statement.</param>
    /// <param name="Paren">What the innermost parenthesis holds.</param>
    private readonly record struct Context(SyntaxNode? Statement, int Start, SyntaxNode? Parent, ParenRole Paren);

    private readonly ImmutableArray<SyntaxToken> _tokens;
    private readonly WordRole[] _roles;
    private int _next;

    private WordClassifier(ImmutableArray<SyntaxToken> tokens)
    {
        _tokens = tokens;
        _roles = new WordRole[tokens.Length];
    }

    /// <summary>The role of every token of <paramref name="root"/>, by token index.</summary>
    public static WordRole[] Classify(SyntaxNode root, ImmutableArray<SyntaxToken> tokens)
    {
        var classifier = new WordClassifier(tokens);
        classifier.Visit(root, default);
        return classifier._roles;
    }

    private void Visit(SyntaxNode node, Context context)
    {
        if (StatementKinds.Contains(node.Kind))
        {
            context = new Context(node, _next, null, ParenRole.Expression);
        }
        else if (node.Kind == SyntaxKind.ParenthesizedExpression)
        {
            context = context with { Paren = RoleOfParenthesis(_next, context) };
        }
        else if (node.Kind == SyntaxKind.Subquery)
        {
            context = context with { Paren = ParenRole.Expression };
        }

        foreach (var child in node.Children)
        {
            if (child is SyntaxToken)
            {
                _roles[_next] = Classify(_next, node, context);
                _next++;
            }
            else
            {
                Visit((SyntaxNode)child, context with { Parent = node });
            }
        }
    }

    private ParenRole RoleOfParenthesis(int open, Context context)
    {
        if (open == 0)
        {
            return ParenRole.Expression;
        }

        if (_roles[open - 1] == WordRole.DataType)
        {
            return ParenRole.TypeArguments;
        }

        if (context.Parent is { Kind: SyntaxKind.OptionClause })
        {
            return ParenRole.QueryHints;
        }

        if (Is(open - 1, "WITH"))
        {
            return context.Parent?.Kind switch
            {
                SyntaxKind.NamedTableSource => ParenRole.TableHints,
                SyntaxKind.FunctionTableSource => ParenRole.ColumnDefinitions, // OPENJSON(…) WITH (…)
                _ => ParenRole.Expression,
            };
        }

        if (_roles[open - 1] == WordRole.Function)
        {
            return _tokens[open - 1].Text.ToUpperInvariant() switch
            {
                "CAST" or "TRY_CAST" or "PARSE" or "TRY_PARSE" => ParenRole.Cast,
                "CONVERT" or "TRY_CONVERT" => ParenRole.Convert,
                "TRIM" => ParenRole.Trim,
                _ => ParenRole.Expression,
            };
        }

        if (Is(open - 1, "OVER"))
        {
            return ParenRole.Over;
        }

        if (Is(open - 1, "IDENTITY"))
        {
            return ParenRole.Convert; // SELECT IDENTITY(int, 1, 1) … INTO
        }

        if (Is(open - 1, "TABLE") || IsCreatedTable(open, context))
        {
            return ParenRole.ColumnDefinitions; // DECLARE @t TABLE (…), RETURNS @t TABLE (…), CREATE TYPE … AS TABLE (…)
        }

        return context.Parent is { Kind: SyntaxKind.ModuleHeader } && !IsWithin(context.Start, open, "VIEW", "TRIGGER")
            ? ParenRole.ModuleParameters
            : ParenRole.Expression;
    }

    /// <summary>The parenthesis right after the name in <c>CREATE TABLE a.b (</c>.</summary>
    private bool IsCreatedTable(int open, Context context)
    {
        if (context.Statement is not { Kind: SyntaxKind.SimpleStatement } || !Is(context.Start, "CREATE") || !Is(context.Start + 1, "TABLE"))
        {
            return false;
        }

        for (var i = context.Start + 2; i < open; i++)
        {
            if (!IsName(i) && _tokens[i].Kind != SyntaxKind.DotToken)
            {
                return false;
            }
        }

        return true;
    }

    private WordRole Classify(int i, SyntaxNode node, Context context)
    {
        var token = _tokens[i];
        if (token.Kind is not (SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken)
            || KindAt(i - 1) is SyntaxKind.DotToken or SyntaxKind.ColonColonToken) // x.value(…), geography::Parse(…), c.precision
        {
            return WordRole.None;
        }

        if (token.Kind == SyntaxKind.KeywordToken)
        {
            return NotReallyReserved.Contains(token.Text) ? RoleOfNotReallyReserved(i, node, context)
                : Is(i, "DOUBLE") && Is(i + 1, "PRECISION") ? WordRole.DataType
                : ReservedFunctions.Contains(token.Text) && KindAt(i + 1) == SyntaxKind.OpenParenToken && context.Paren != ParenRole.QueryHints ? WordRole.Function
                : WordRole.Keyword;
        }

        if (KindAt(i + 1) is SyntaxKind.DotToken or SyntaxKind.ColonColonToken)
        {
            return WordRole.None;
        }

        if (context.Paren == ParenRole.TypeArguments && node.Kind == SyntaxKind.ParenthesizedExpression)
        {
            return Is(i, "MAX") ? WordRole.DataType : WordRole.None;
        }

        if (IsTypePosition(i, node, context))
        {
            return DataTypes.Contains(token.Text) ? WordRole.DataType : WordRole.None;
        }

        return IsContextualKeyword(i, node, context) ? WordRole.Keyword
            : IsFunction(i, node, context) ? WordRole.Function
            : WordRole.None;
    }

    private WordRole RoleOfNotReallyReserved(int i, SyntaxNode node, Context context) =>
        Is(i, "PRECISION") && Is(i - 1, "DOUBLE") ? WordRole.DataType
        : Is(i, "DISK") && KindAt(i + 1) == SyntaxKind.EqualsToken && context.Statement is { Kind: SyntaxKind.SimpleStatement }
            && (Is(context.Start, "BACKUP") || Is(context.Start, "RESTORE")) ? WordRole.Keyword // TO DISK = '…'
        : i == context.Start && ReferenceEquals(node, context.Statement) ? WordRole.Keyword // LOAD …, DUMP …
        : WordRole.None;

    // ───────────────────────────── data types ─────────────────────────────

    private bool IsTypePosition(int i, SyntaxNode node, Context context)
    {
        if (node.Kind == SyntaxKind.ParenthesizedExpression)
        {
            switch (context.Paren)
            {
                case ParenRole.Cast:
                    return Is(i - 1, "AS");
                case ParenRole.Convert:
                    return KindAt(i - 1) == SyntaxKind.OpenParenToken;
                case ParenRole.ColumnDefinitions:
                    return IsName(i - 1) && KindAt(i - 2) is SyntaxKind.OpenParenToken or SyntaxKind.CommaToken;
                case ParenRole.ModuleParameters:
                    return FollowsVariable(i);
                default:
                    return false;
            }
        }

        if (node.Kind == SyntaxKind.ModuleHeader)
        {
            return FollowsVariable(i) || Is(i - 1, "RETURNS");
        }

        if (node.Kind != SyntaxKind.Expression || !ReferenceEquals(context.Parent, context.Statement))
        {
            return false;
        }

        return context.Statement?.Kind switch
        {
            SyntaxKind.DeclareStatement => FollowsVariable(i),
            SyntaxKind.SimpleStatement =>
                Is(context.Start, "ALTER") && Is(context.Start + 1, "TABLE")
                    ? IsName(i - 1) && (Is(i - 2, "ADD") || Is(i - 2, "COLUMN") || KindAt(i - 2) == SyntaxKind.CommaToken)
                : Is(context.Start, "CREATE") && Is(context.Start + 1, "TYPE") ? Is(i - 1, "FROM")
                : Is(context.Start + 1, "SEQUENCE") && Is(i - 1, "AS"),
            _ => false,
        };
    }

    /// <summary><c>@p type</c>, <c>@p AS type</c>.</summary>
    private bool FollowsVariable(int i) =>
        KindAt(i - 1) == SyntaxKind.VariableToken || (Is(i - 1, "AS") && KindAt(i - 2) == SyntaxKind.VariableToken);

    // ───────────────────────────── contextual keywords ─────────────────────────────

    private bool IsContextualKeyword(int i, SyntaxNode node, Context context)
    {
        var text = _tokens[i].Text;
        switch (node.Kind)
        {
            case SyntaxKind.BatchSeparator:
                return Is(i, "GO");
            case SyntaxKind.TryCatchStatement:
            case SyntaxKind.BlockStatement: // BEGIN ATOMIC
            case SyntaxKind.MergeUsingClause:
            case SyntaxKind.WithClause: // XMLNAMESPACES
            case SyntaxKind.TopClause: // TIES
                return true; // their own tokens are all syntax
            case SyntaxKind.OutputClause:
                return Is(i, "OUTPUT");
            case SyntaxKind.JoinClause:
                return JoinWords.Contains(text);
            case SyntaxKind.NamedTableSource:
            case SyntaxKind.FunctionTableSource:
                return TableSourceWords.Contains(text);
            case SyntaxKind.OffsetClause:
                return OffsetWords.Contains(text);
            case SyntaxKind.ForClause:
                return ForXmlJsonWords.Contains(text);
            case SyntaxKind.SimpleStatement:
                return Is(i, "THROW");
            case SyntaxKind.ModuleHeader:
                return IsHeaderWord(i);
            case SyntaxKind.ParenthesizedExpression when IsWordOfParenthesis(i, context.Paren):
                return true;
        }

        if (node.Kind == SyntaxKind.Expression)
        {
            switch (context.Parent?.Kind)
            {
                case SyntaxKind.OffsetClause:
                    return OffsetWords.Contains(text);
                case SyntaxKind.ForClause:
                    return ForXmlJsonWords.Contains(text);
                case SyntaxKind.MergeWhenClause:
                    // The clause's own WHEN: in WHEN MATCHED AND CASE WHEN matched = 1, the second is a column.
                    return (Is(i, "MATCHED") && ReferenceEquals(_tokens[Is(i - 1, "NOT") ? i - 2 : i - 1], context.Parent!.FirstToken))
                        || ((Is(i, "TARGET") || Is(i, "SOURCE")) && Is(i - 1, "BY") && Is(i - 2, "MATCHED"))
                        || IsWordOfExpression(i);
                case SyntaxKind.GroupByClause when Is(i - 1, "WITH"):
                    return Is(i, "ROLLUP") || Is(i, "CUBE");
                case SyntaxKind.GroupByClause when Is(i, "GROUPING"):
                    return Is(i + 1, "SETS");
                case SyntaxKind.GroupByClause when Is(i, "SETS"):
                    return Is(i - 1, "GROUPING");
                case SyntaxKind.SetStatement:
                    return IsSetOption(i, context) || IsWordOfExpression(i);
                case SyntaxKind.DeclareStatement when CursorOptions.Contains(text):
                    return IsCursorOption(i, context);
                case SyntaxKind.SimpleStatement:
                    return IsWordOfSimpleStatement(i, context);
            }
        }

        return node.Kind is SyntaxKind.Expression or SyntaxKind.ParenthesizedExpression && IsWordOfExpression(i);
    }

    private bool IsWordOfParenthesis(int i, ParenRole paren) => paren switch
    {
        ParenRole.TableHints => TableHints.Contains(_tokens[i].Text),
        ParenRole.QueryHints => QueryHints.Contains(_tokens[i].Text),
        ParenRole.Over => IsWindowWord(i),
        ParenRole.Cast => Is(i, "USING"),
        ParenRole.Trim => KindAt(i - 1) == SyntaxKind.OpenParenToken && (Is(i, "LEADING") || Is(i, "TRAILING") || Is(i, "BOTH"))
            && KindAt(i + 1) is not (SyntaxKind.CloseParenToken or SyntaxKind.CommaToken or SyntaxKind.OpenParenToken) && !Is(i + 1, "FROM"),
        ParenRole.ModuleParameters => IsParameterOption(i),
        ParenRole.ColumnDefinitions => Is(i, "JSON") && Is(i - 1, "AS"), // OPENJSON … WITH (a nvarchar(max) AS JSON)
        _ => false,
    };

    /// <summary>
    /// Window frames; <c>ORDER BY rows</c> names a column. The word after decides alone: SQL Server too reads
    /// <c>rows BETWEEN</c> inside <c>OVER</c> as a frame, never as a comparison.
    /// </summary>
    private bool IsWindowWord(int i) =>
        Is(i, "PARTITION") ? Is(i + 1, "BY")
        : Is(i, "ROWS") || Is(i, "RANGE")
            ? Is(i + 1, "BETWEEN") || Is(i + 1, "UNBOUNDED") || Is(i + 1, "CURRENT") || KindAt(i + 1) == SyntaxKind.NumericLiteralToken
        : Is(i, "UNBOUNDED") ? Is(i + 1, "PRECEDING") || Is(i + 1, "FOLLOWING")
        : Is(i, "PRECEDING") || Is(i, "FOLLOWING") ? Is(i - 1, "UNBOUNDED") || KindAt(i - 1) == SyntaxKind.NumericLiteralToken
        : Is(i, "ROW") && Is(i - 1, "CURRENT");

    /// <summary>Multi-word operators: a word counts only with its neighbours.</summary>
    private bool IsWordOfExpression(int i) => _tokens[i].Text.ToUpperInvariant() switch
    {
        "AT" => Is(i + 1, "TIME") && Is(i + 2, "ZONE"),
        "TIME" => Is(i - 1, "AT") && Is(i + 1, "ZONE"),
        "ZONE" => Is(i - 1, "TIME") && Is(i - 2, "AT"),
        "NEXT" => Is(i + 1, "VALUE") && Is(i + 2, "FOR"),
        "VALUE" => Is(i - 1, "NEXT") && Is(i + 1, "FOR"),
        "WITHIN" => Is(i + 1, "GROUP") && KindAt(i + 2) == SyntaxKind.OpenParenToken,
        "IGNORE" or "RESPECT" => Is(i + 1, "NULLS"),
        "NULLS" => Is(i - 1, "IGNORE") || Is(i - 1, "RESPECT"),
        "ROLLUP" or "CUBE" => KindAt(i + 1) == SyntaxKind.OpenParenToken, // GROUP BY ROLLUP (…), GROUPING SETS (ROLLUP (…), …)
        _ => false,
    };

    private bool IsHeaderWord(int i) =>
        IsParameterOption(i)
        || (ModuleOptions.Contains(_tokens[i].Text)
            && !Is(i - 1, "PROC") && !Is(i - 1, "PROCEDURE") && !Is(i - 1, "FUNCTION") && !Is(i - 1, "VIEW") && !Is(i - 1, "TRIGGER")
            && !Is(i - 1, "ON")
            && KindAt(i - 1) != SyntaxKind.EqualsToken); // @p varchar(5) = owner: an unquoted string

    /// <summary><c>@p int OUTPUT</c>: after a parameter's type or default, never where its type or name stands.</summary>
    private bool IsParameterOption(int i) =>
        ParameterOptions.Contains(_tokens[i].Text) && !FollowsVariable(i)
        && KindAt(i - 1) is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.KeywordToken or SyntaxKind.CloseParenToken
            or SyntaxKind.NumericLiteralToken or SyntaxKind.StringLiteralToken or SyntaxKind.BinaryLiteralToken
        && !Is(i - 1, "PROC") && !Is(i - 1, "PROCEDURE") && !Is(i - 1, "FUNCTION") && !Is(i - 1, "VIEW") && !Is(i - 1, "TRIGGER") && !Is(i - 1, "ON");

    private bool IsSetOption(int i, Context context)
    {
        var text = _tokens[i].Text;
        return i == context.Start + 1 ? SetOptions.Contains(text)
            : Is(context.Start + 1, "STATISTICS") ? StatisticsOptions.Contains(text)
            : Is(context.Start + 1, "TRANSACTION") && IsolationWords.Contains(text);
    }

    /// <summary>Between <c>CURSOR</c> and <c>FOR</c>, or <c>INSENSITIVE</c> / <c>SCROLL</c> right before <c>CURSOR</c>.</summary>
    private bool IsCursorOption(int i, Context context)
    {
        var before = i - 1;
        while (before > context.Start && CursorOptions.Contains(_tokens[before].Text))
        {
            before--;
        }

        return Is(before, "CURSOR") || (i > context.Start + 1 && Is(i + 1, "CURSOR"));
    }

    private bool IsWordOfSimpleStatement(int i, Context context)
    {
        var first = _tokens[context.Start].Text.ToUpperInvariant();
        var second = i == context.Start + 1;
        return first switch
        {
            "CREATE" or "ALTER" or "DROP" => (second && ObjectKinds.Contains(_tokens[i].Text))
                || (Is(i, "INCLUDE") && KindAt(i - 1) == SyntaxKind.CloseParenToken && KindAt(i + 1) == SyntaxKind.OpenParenToken),
            "EXEC" or "EXECUTE" => ((Is(i, "OUTPUT") || Is(i, "OUT")) && KindAt(i - 1) == SyntaxKind.VariableToken)
                || (Is(i, "RECOMPILE") && Is(i - 1, "WITH")),
            "FETCH" => second && FetchWords.Contains(_tokens[i].Text) && !IsEnd(i + 1) && !Is(i + 1, "INTO"), // FETCH next: a cursor
            "WAITFOR" => second && (Is(i, "DELAY") || Is(i, "TIME")),
            "RAISERROR" => Is(i - 1, "WITH") && (Is(i, "NOWAIT") || Is(i, "LOG") || Is(i, "SETERROR")),
            _ => IsWordOfExpression(i),
        };
    }

    // ───────────────────────────── functions ─────────────────────────────

    private bool IsFunction(int i, SyntaxNode node, Context context)
    {
        if (KindAt(i + 1) != SyntaxKind.OpenParenToken)
        {
            return false;
        }

        if (node.Kind == SyntaxKind.MultipartName)
        {
            return context.Parent?.Kind == SyntaxKind.FunctionTableSource && RowsetFunctions.Contains(_tokens[i].Text);
        }

        if (node.Kind is not (SyntaxKind.Expression or SyntaxKind.ParenthesizedExpression)
            || context.Paren is ParenRole.TableHints or ParenRole.QueryHints
            || !(SignatureHelpService.BuiltInFunctions.ContainsKey(_tokens[i].Text) || MoreFunctions.Contains(_tokens[i].Text)))
        {
            return false;
        }

        // INSERT INTO log (…), CREATE INDEX … ON log (…): where the parser does not mark names, an expression must be certain.
        return context.Statement is { Kind: not (SyntaxKind.SimpleStatement or SyntaxKind.OpaqueStatement) }
            ? !Is(i - 1, "AS")
            : KindAt(i - 1) == SyntaxKind.KeywordToken
                ? ExpressionIntroducers.Contains(_tokens[i - 1].Text)
                : KindAt(i - 1) is not (SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken or SyntaxKind.CloseParenToken);
    }

    // ───────────────────────────── tokens ─────────────────────────────

    private SyntaxKind KindAt(int i) => i >= 0 && i < _tokens.Length ? _tokens[i].Kind : SyntaxKind.None;

    private bool Is(int i, string word) =>
        KindAt(i) is SyntaxKind.KeywordToken or SyntaxKind.IdentifierToken && _tokens[i].Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private bool IsName(int i) =>
        KindAt(i) is SyntaxKind.IdentifierToken or SyntaxKind.QuotedIdentifierToken
        || (KindAt(i) == SyntaxKind.KeywordToken && NotReallyReserved.Contains(_tokens[i].Text));

    private bool IsEnd(int i) => KindAt(i) is SyntaxKind.None or SyntaxKind.EndOfFileToken or SyntaxKind.SemicolonToken;

    private bool IsWithin(int start, int end, params ReadOnlySpan<string> words)
    {
        for (var i = start; i < end; i++)
        {
            foreach (var word in words)
            {
                if (Is(i, word))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static FrozenSet<string> Set(params string[] words) => FrozenSet.Create(StringComparer.OrdinalIgnoreCase, words);
}
