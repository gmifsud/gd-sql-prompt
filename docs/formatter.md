# Formatter (Phase 1)

Project: [`src/SqlCompanion.Engine.Formatting`](../src/SqlCompanion.Engine.Formatting). Safety contract:
[ADR-0007](adr/0007-formatter-verify-or-refuse.md).

## Pipeline

```text
text ──► SyntaxTree.Parse ──► LayoutBuilder ──► Doc ──► DocPrinter ──► formatted
                                                                          │
           original tree ◄── Verify (tokens, comments, structure) ◄── re-parse
                │
                ├─ pass: result (or minimal edits via anchors)
                └─ fail: original text + reason
```

| Component | Role |
|---|---|
| `Doc`, `DocPrinter` | Wadler/Leijen document algebra: `Text`, `Space`, `Line`, `SoftLine`, `HardLine`, `BlankLine`, `Nest`, `Group`. A group prints flat if it fits in the remaining width, else breaks. Indentation is written lazily, so no trailing whitespace and no space at a line start. O(n·w) |
| `WordClassifier`, `WordCasing` | The role of every word by position (keyword, function, data type, or none), and the text the casing policies give it. [Casing](#casing-fmt-002) |
| `LayoutBuilder` | CST → `Doc`. Emits every token once, in order, with its comments; chooses separators |
| `SqlFormatter` | Layout, line endings, final newline; verification; edit computation |
| `SqlFormattingService` | `IFormattingService` for the LSP (document and range; editor tab settings override the profile) |
| SSMS extension | *Format SQL* (Ctrl+K, Ctrl+Y) sends the exact editor snapshot over LSP, converts the edits to offsets with the engine's line rules, and applies them in one undo step only if the buffer is unchanged (`spikes/S1.SsmsHost/EditorCommands.cs`) |
| `StyleProfile`, `FormatSettings` | Options and built-in profiles; the per-user settings file |

## Layout rules (default profile)

| Construct | Rule |
|---|---|
| Statements | One per line; one blank line kept where the source had one or more |
| Query clauses | `SELECT`, `FROM`, `WHERE`, `GROUP BY`, `HAVING`, `ORDER BY`, set operators: each starts a line |
| Lists (select list, `GROUP BY`, `SET`, `DECLARE`, `VALUES`, parenthesised lists) | Flat if they fit, else one item per line, indented |
| Predicates (`WHERE`, `HAVING`, `ON`, `IF`, `WHILE`, `CASE WHEN`) | Flat if they fit, else break before top-level `AND` / `OR` (not the `AND` of `BETWEEN`) |
| Joins | One per line, indented under `FROM`; `ON` stays on the join line |
| Subqueries, CTE bodies | Inside `(` … `)` on their own lines, indented |
| `CASE` | Flat if it fits, else one branch per line |
| Control flow | `BEGIN` aligned with `IF` / `WHILE`; bodies indented; `ELSE IF` on one line |
| Modules | Header (`CREATE PROCEDURE … AS`) preserved; body formatted |
| Preserved | Opaque, simple (DDL, `EXEC`, `PRINT`, `RETURN`, `THROW`), and statements with syntax diagnostics: original whitespace, words cased |
| Spacing | One space after `,` and around comparison / assignment operators; none before `, ; ) .`, after `( .`, around `::`; keyword functions (`CONVERT(`, `COALESCE(`) unspaced; elsewhere a space only where the source had whitespace (keeps `-1` unary and `b+1` as written) |
| Comments | Own-line comments stay on their own line; trailing comments stay on their line; a `--` comment before a comma moves the comma to the next line |

## Profiles

| Name | Difference from `default` |
|---|---|
| `default` | Upper-case keywords and functions, lower-case data types, 4 spaces, width 120, trailing commas, every clause on its own line |
| `compact` | Queries that fit stay on one line |
| `leading-commas` | `, item` at line start when a list breaks |
| `lowercase` | Lower-case keywords and functions |

Options: `Keywords`, `Functions`, `DataTypes` (upper / lower / preserve), `Identifiers` (preserve / as defined), `IndentSize`, `UseTabs`, `MaxLineWidth`, `Commas`,
`CollapseShortQueries`, `IndentJoins`, `LineEndings` (preserve / CRLF / LF), `MaxBlankLines` (0–1).

## Casing (FMT-002)

`%APPDATA%\SqlCompanion\format.json` (`SQLCOMPANION_FORMAT` names another file), re-read within 2 s of a change. These are
the defaults, used when the file or a setting is missing:

```json
{ "casing": { "keywords": "upper", "functions": "upper", "dataTypes": "lower", "identifiers": "preserve" } }
```

| Setting | Values | Applies to |
|---|---|---|
| `keywords` | `upper`, `lower`, `preserve` | Reserved words, and words that are syntax where they stand: `NOCOUNT`, `TRY`, `MATCHED`, `OUTPUT`, `ROWS`, hints, `GO`, … |
| `functions` | `upper`, `lower`, `preserve` | Built-in functions where they are called, `LEFT(…)` and `CONVERT(…)` included |
| `dataTypes` | `upper`, `lower`, `preserve` | Built-in types where a type stands: declarations, parameters, columns, `CAST`, `CONVERT`, `OPENJSON … WITH` |
| `identifiers` | `preserve`, `asDefined` | Table, view and column names: `asDefined` gives them the connected database's spelling |

With a mistake in the file, an unknown setting or value included, nothing is re-cased until it is corrected; the log says
so. `sqlwc format` does not read the file: it has `--style` (FMT-010 is open).

### A word's role comes from its position

Few T-SQL words are reserved. `Matched`, `Count` and `Date` are syntax in one place and a column in another, and under a
case-sensitive collation re-casing the column breaks the script. `WordClassifier` therefore maps *(word, position)* to a
role, never the word alone, and only where the grammar leaves no other reading; every other word keeps its case.

| Kept as written | Because |
|---|---|
| Anything after `.` or `::` | XML and CLR methods are case-sensitive; the rest are names |
| `$action` | `$ACTION` is an invalid column name under a case-sensitive collation |
| Date parts (`DATEADD(day, …)`), most DDL options | No policy covers them; not classified |
| `PRECISION`, `DISK`, `DUMP`, `LOAD`, `SECURITYAUDIT` used as names | Listed as reserved by Microsoft, but accepted as unquoted names (`sys.columns.precision`). Until 0.28.0 they were re-cased |

### Why identifiers have no upper or lower

A result set names a column as the query writes it: `SELECT customerid` returns `customerid` although the table says
`CustomerID`, and `FOR JSON` makes it the key. Upper or lower would change results. `asDefined` can change that spelling
too, so it is off by default and limited:

- Only names that resolve to one definition in the catalogue of a **verified** connection, by the same resolution as the
  [unresolved-name rules](diagnostics.md). Not after `USE`; not a name that two sources in scope spell differently.
- Not in a query with its own `FOR XML` / `FOR JSON`, nor in a statement that has one and common table expressions.
- Nothing under a case-sensitive collation: a name that resolves there is already spelled as defined.
- An unaliased column of an ordinary result set, or of a view or `SELECT … INTO`, does take the new spelling. Code that
  reads result columns case-sensitively notices.
- Aliases, CTE and derived-table columns, temp tables, `EXEC` and DDL keep their spelling.

### Evidence (2026-12-28)

| Check | Result |
|---|---|
| 41 type names and about 270 function names, each in lower, upper and mixed case, on SQL Server 2025 and 2019 with a case-sensitive server collation | The case never made a difference (names 2019 does not have fail in every case) |
| `CasingSqlTests` (SQL Server; CI job `sqlserver-integration`): 20 scripts in a case-sensitive database whose tables and columns are named like syntax words, run as written, all upper and all lower | Same rows and column names |
| 5,000 random sequences of syntax words | No accidental re-casing, idempotent |
| Benchmark, 5,000 lines | 67 ms (72 ms before, same machine: no measurable cost) |

## Evidence (2026-11-04)

| Check | Result |
|---|---|
| Corpus: 1,432 scripts (public corpus + fixtures) | 1,251 reformatted, **0 refused** by verification |
| Idempotence over the corpus (second pass) | **0** files change |
| Developer's private scripts (34, not in the repository) | 34 reformatted, **0 refused** (2026-11-05) |
| Unit tests | Golden layouts, every corpus fixture × every profile (safe + idempotent), 3,000 random token sequences, verification rejects corrupted layouts, edits reproduce the formatted text, range edits stay on selected lines |
| Performance (BenchmarkDotNet, including verification) | 500 lines 3.4 ms · **5,000 lines 65 ms** (gate: < 2 s) · 45,000-line install script 1.8 s end to end via the CLI |
| Lines over 120 columns in the corpus | 64,165 → 14,775 (remainder: long literals, comments and preserved statements) |

## Known gaps

| Gap | Requirement | Note |
|---|---|---|
| DDL (`CREATE TABLE`, `ALTER`), `EXEC` arguments and module headers are preserved, not formatted | FMT-004 | Needs parser structure for them |
| Expression layout options (`CASE` style, function arguments, nested subquery style) | FMT-005 (P1) | Groups exist; options do not |
| Alignment of aliases and assignments | FMT-007 (P1) | — |
| Repository configuration file | FMT-010 (P1) | Profiles are built in; `format.json` is per user and has casing only |
