# Snippets (SNP-001–004)

Typing an abbreviation and pressing **Tab** (or **Enter**) on it in the completion list expands it into a template with
editable fields. The engine owns the library and the syntax; each host owns the editing experience.

## Syntax

Bodies use the LSP / TextMate snippet syntax, so any LSP client can insert them as they are:

| Form | Meaning |
|---|---|
| `$1`, `${1}` | An empty field |
| `${1:default}` | A field with a default |
| `${1\|a,b\|}` | A choice field (the first choice is the default) |
| the same index again | A linked field: editing one edits all |
| `$0`, `${0}` | Where the cursor ends (otherwise at the end) |
| `\$`, `\}`, `\\` | Literal `$`, `}`, `\` |

A `$` followed by a letter is literal (T-SQL has `$action`, `$IDENTITY`); variables (`$TM_SELECTED_TEXT`, SNP-006) are
not supported yet. A nested field's default is kept as text. `SnippetSyntax.cs` is compiled into both the engine and
the SSMS extension, so there is one parser.

## Custom snippets (SNP-002)

Every `*.json` file in `%APPDATA%\SqlCompanion\snippets` (roams with the profile; `SQLCOMPANION_SNIPPETS` names
another folder) is loaded, in the built-in format. Comments and trailing commas are allowed:

```json
{
  "snippets": [
    {
      "shortcut": "audit",
      "title": "Recent audit rows",
      "category": "Team",
      "description": "Last day of the audit log.",
      "body": ["SELECT TOP (${1:100}) *", "FROM dbo.Audit", "WHERE CreatedAt > DATEADD(day, -1, SYSUTCDATETIME());$0"]
    }
  ]
}
```

`body` is a string or an array of lines. A custom snippet replaces a built-in with the same shortcut (case-insensitive),
and a later file (ordinal file-name order) wins over an earlier one. Files are re-read when they change, checked at
most every 2 s. Invalid files and entries are skipped and reported to the engine log by file name. Creating, editing,
duplicating and deleting snippets is done in these files, and search is the completion list's filter; a snippet manager
UI is later host work.

## Completion (SNP-003)

`SnippetCompletionService` wraps the schema completion service and adds the snippets whose shortcut starts with the
word being typed, or all of them on an explicit request with no word. Not inside strings or comments, and never after
a dot (`x.ss` is a column). An item carries its template as `insertText` (`insertTextFormat` 2) and its description and
a preview with every field at its default as `documentation`. In SSMS, snippets rank after columns, objects and schemas
and before keywords, with a snippet icon.

## Expansion in SSMS (SNP-004)

On Tab, Enter or double-click, the extension removes the typed shortcut and hands the snippet to **SSMS's own snippet
engine**: it builds Visual Studio `.snippet` XML in memory (one literal per field index, so repeated indexes stay
linked; `$0` → `$end$`; a literal `$` doubled) and calls `IVsExpansion.InsertSpecificExpansion` with the buffer's
language service. `InsertNamedExpansion` is no use here: SSMS 22 only finds snippets in its own indexed snippet folders,
and throws a `NullReferenceException` for a file anywhere else.

SSMS keeps the fields, but the extension owns the keys: Tab and Shift+Tab move between fields, Enter in a field finishes
with the cursor at `$0` (also when `$0` comes before the first field), and Esc finishes where the cursor is. An open
completion list takes these keys first. Outside the fields the snippet ends and the key does what it always does.
Inserted lines get the query's own line break. If SSMS refuses, or reports success but leaves the buffer unchanged
(`SSMS inserted nothing`), the snippet is inserted with its defaults and the cursor at `$0`.
*S1 diagnostics* shows the last outcome (`native` or `fallback (reason)`); the log records the outcome, never the text.
Typing a space or another word-ending character still closes the list without expanding.

## Built-in library (SNP-001)

42 snippets. Every body is checked by the engine's parser and by SQL Server's (`SET PARSEONLY ON`) with its
defaults; the diagnostic snippets are executed.

| Shortcut | Category | Title | What it is for |
|---|---|---|---|
| `ssf` | Query | SELECT * FROM | Every column of a table. |
| `st` | Query | SELECT TOP rows | The latest rows of a table. |
| `scf` | Query | Count rows | Row count of a table. |
| `sd` | Query | SELECT DISTINCT | Distinct values of a column. |
| `ins` | Query | INSERT … VALUES | Insert a row. |
| `inss` | Query | INSERT … SELECT | Insert rows from a query; the column list is linked. |
| `upd` | Query | UPDATE | Update rows that match a condition. |
| `del` | Query | DELETE | Delete rows that match a condition. |
| `ij` | Query | INNER JOIN | Join a table on a key; the alias is linked. |
| `lj` | Query | LEFT JOIN | Outer-join a table on a key; the alias is linked. |
| `cte` | Query | Common table expression | A named query; its name is linked. |
| `ex` | Query | EXISTS | An existence test. |
| `case` | Query | CASE | A simple CASE expression. |
| `mrg` | Query | MERGE | Upsert a target from a source; keys and columns are linked. |
| `pag` | Query | Paging | One page of rows with OFFSET / FETCH. |
| `rn` | Query | ROW_NUMBER() | Number rows within groups. |
| `dup` | Query | Find duplicates | Values that occur more than once. |
| `ct` | Definition | CREATE TABLE | A table with an identity key and an audit column. |
| `cp` | Definition | CREATE OR ALTER PROCEDURE | A procedure with SET NOCOUNT ON. |
| `cv` | Definition | CREATE OR ALTER VIEW | A view over a table. |
| `cfn` | Definition | CREATE OR ALTER FUNCTION (scalar) | A scalar function. |
| `ctvf` | Definition | CREATE OR ALTER FUNCTION (inline table) | An inline table-valued function. |
| `ci` | Definition | CREATE INDEX | A nonclustered index with included columns. |
| `atc` | Definition | ALTER TABLE … ADD | Add a nullable column. |
| `dti` | Definition | DROP TABLE IF EXISTS | Drop a table if it exists. |
| `bt` | Transaction and control | Transaction with error handling | BEGIN TRY, a transaction, ROLLBACK and rethrow on error. |
| `tc` | Transaction and control | TRY … CATCH | Run statements and rethrow on error. |
| `wh` | Transaction and control | WHILE loop | A counted loop; the counter is linked. |
| `ife` | Transaction and control | IF … ELSE | A conditional block. |
| `dec` | Transaction and control | DECLARE | A variable with a value. |
| `cur` | Transaction and control | Cursor loop | A local fast-forward cursor; names are linked. |
| `tt` | Transaction and control | Temp table | Drop and create a temp table. |
| `tv` | Transaction and control | Table variable | Declare a table variable. |
| `stio` | Transaction and control | STATISTICS IO, TIME | Measure the statements in between. |
| `dmreq` | Diagnostics | Running requests | What is running now, slowest first (needs VIEW SERVER STATE). |
| `dmblock` | Diagnostics | Blocking | Blocked sessions and who blocks them (needs VIEW SERVER STATE). |
| `dmwait` | Diagnostics | Top waits | Where the server spends its waiting time (needs VIEW SERVER STATE). |
| `dmsize` | Diagnostics | Table sizes | Rows and reserved space per table in this database. |
| `dmindex` | Diagnostics | Index usage | Reads and writes per index in this database since the last restart. |
| `dmmissing` | Diagnostics | Missing indexes | Indexes the optimiser asked for in this database, by estimated benefit. |
| `dmcpu` | Diagnostics | Top queries by CPU | Cached statements by total CPU time (needs VIEW SERVER STATE). |
| `dmlog` | Diagnostics | Log space | Transaction log size and use for this database. |

## Evidence (2026-12-05)

| Check | Result |
|---|---|
| Syntax | Fields, defaults, choices, linked fields, final cursor, escapes, literal `$action`, malformed and nested fields; VS `.snippet` XML is well-formed, one literal per index, `$end$`, `$` doubled, `]]>` split |
| Built-ins | 42 unique shortcuts in four categories; each has a final cursor and expands to SQL our parser accepts |
| SQL Server 2025 | All 42 expansions pass `SET PARSEONLY ON` (which rejects syntax errors such as `SELECT * FROM WHERE`); all 8 diagnostic snippets run |
| Custom files | Add and override, later files win, array bodies, comments and trailing commas, invalid files and entries skipped and logged, reload after a change, CRLF normalised |
| Completion | Prefix matching, all snippets on an empty request, none after a dot or in strings and comments, other items kept; the LSP item carries the template with format 2 and keyword items carry nothing extra; the SSMS engine client receives it |

## Next

- SNP-005 surround (`$SELECTED_TEXT`), SNP-006 context variables (database, schema, date), SNP-007 import / export and
  repository-managed libraries, a snippet manager UI.
