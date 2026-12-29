# Resolution diagnostics (ANA-002)

Spec ANA-002: *identify unresolved objects or columns where metadata is sufficient.* The qualifier carries the
design. A warning on valid SQL costs more trust than a missed one, so each rule reports only what it can prove, and
otherwise says nothing.

## Rules

| Id | Severity | Reports | Needs |
|---|---|---|---|
| `SQLC0201` | Warning | `Invalid object name 'dbo.Foo'.` A table source in `FROM`, `JOIN`, a DML target or `MERGE … USING` that the catalogue does not contain (including an unknown schema) | A catalogue snapshot; objects-only is enough |
| `SQLC0203` | Warning | `Invalid column name 'X': no table in scope has it.` A bare name in a column clause (select list, `WHERE`, `ON`, `GROUP BY`, `HAVING`, `ORDER BY`, `UPDATE … SET`) that no visible source has | Every source visible there, including correlated outer blocks, has an exactly known column set |
| `SQLC0202` | Warning | `Invalid column name 'X': 'c' has no such column.` `alias.column` where the source behind `alias` has an exactly known column set without `X` | A complete catalogue, or a source declared in the document |

Ids follow the existing ranges: `SQLC00xx` lexical, `SQLC01xx` parser, `SQLC02xx` resolution, `SQLC03xx`
[query risk](query-risk.md). Severities are [configurable](query-risk.md#configuration). Both rules run on
the shared syntax tree, so they add no parse of their own. Name comparison is case-insensitive, which is lenient
under a case-sensitive collation.

## What is deliberately not reported

| Case | Why |
|---|---|
| A name ending in a dot (`FROM dbo.`) | Still being typed: a squiggle there would flash on every pause |
| CTEs in scope, `#temp` and `##global` tables, table variables, `inserted`/`deleted` | Not catalogue objects |
| The `sys` and `INFORMATION_SCHEMA` schemas, `sys…` names (`sysobjects`) | System objects are not in the catalogue (`is_ms_shipped = 0`) |
| Three-part names in another database, linked-server names | Not this catalogue |
| A DML target naming an alias (`UPDATE c … FROM dbo.Customer AS c`) | It is the alias |
| A name the document creates or alters (`CREATE TABLE/VIEW/…`, `ALTER …`, `SELECT … INTO`), anywhere in the document | The catalogue does not describe it yet, whatever the statement order or control flow |
| Every catalogue check when the document contains `USE` | Statements may run against another database |
| Method calls (`x.value(…)`), function calls (`dbo.fn(…)`), longer chains, `$` pseudo-columns | Not `alias.column` |
| A qualifier no visible source exposes | It may be a schema, or `inserted` in `OUTPUT` |
| A source whose column set is not known exactly | See *Exact column sets* |

## Unqualified columns (SQLC0203)

The parser does not mark column references, so a bare name is a candidate only when nothing says otherwise. Not
candidates:

| Excluded | Examples |
|---|---|
| Qualified, or qualifying | `c.Name`, `Name.Method`, `Type::Member` |
| Function and method names | `GETDATE()`, `IIF(…)` |
| Aliases | `x AS a`, `x a`, `a = x`, `CASE … END Total`, `NULL Nothing` |
| Types | after `AS` inside parentheses (`CAST`, `TRY_CAST`, `PARSE`), the first argument of `CONVERT`, `TRY_CONVERT`, `IDENTITY` |
| Date parts | the first argument of `DATEADD`, `DATEDIFF`, `DATEDIFF_BIG`, `DATEPART`, `DATENAME`, `DATETRUNC`, `DATE_BUCKET` |
| Names after `COLLATE`, `FOR` (`NEXT VALUE FOR seq`), `OF` (`CURRENT OF cursor`), `OVER w`, `WINDOW w` | collations, sequences, cursors, windows |
| Syntax words the lexer reads as names | `ROWS`, `RANGE`, `UNBOUNDED`, `PRECEDING`, `PARTITION`, `AT TIME ZONE`, `WITHIN GROUP`, `IGNORE NULLS`, `GROUPING SETS`, `ROLLUP`, `CUBE`, `LEADING`, `MAX`, `TARGET`, … |
| ODBC escapes, graph patterns | `{fn NOW()}`, `MATCH(…)` |
| Contexts | table sources and hints, `VALUES`, `OUTPUT`, `INTO`, `TOP`, `OFFSET`, `FOR XML`, `OPTION`, `MERGE` clauses, CTE column lists, `INSERT` column lists |
| Scopes | `APPLY` bodies (they see the sources before them, which the binder does not give them); any scope with a source the resolver cannot bind (an unaliased function, `PIVOT`) or a `FROM` with no table source |

`ORDER BY` also accepts the select list's names (aliases are valid there).

## Exact column sets

Completion is happy with a partial column list. A diagnostic cannot use one, because a column missing from a partial
set would be reported as unresolved. The binder's **exact mode** (`ScopeBinder(…, exact: true)`) therefore returns
a column set only when every contribution is known. Any of these makes the set *unknown*:

- `*` or `t.*` over a source of unknown shape, or `*` in a block with a source the resolver cannot bind (an unaliased
  function, `PIVOT`);
- a select item whose output name the binder cannot determine (`CASE … END Total` is not yet named);
- a catalogue object from an objects-only snapshot, with no columns, or one the document creates or alters;
- a temp table that the document alters (`ALTER TABLE #t ADD …`);
- a temp table with no earlier definition in the same module. A `#t` created inside a procedure is dropped when the
  procedure returns, so another procedure's `#t` is a different table. One used before it is created is the caller's
  table;
- a table variable with no earlier declaration in the same batch.

## Freshness

The LSP server re-analyses a document whenever its text changes, its connection changes (`sqlwc/setConnection`,
including to none), or its catalogue loads or reloads (`CatalogueCache.Updated`). Opening a query before its
catalogue arrives therefore still produces warnings once it does. Each analysis carries a per-document generation,
and only the latest analysis of the current version is published. Neither an older version nor an older catalogue
can overwrite newer results. (Until 0.29.0 the SSMS extension dropped such a repeated analysis, so there the warnings
waited for the next edit.)

## Evidence (2026-11-29)

| Check | Result |
|---|---|
| Unit tests | 80 cases: 29 that must report (objects, catalogue columns, document-declared columns, procedure bodies, messages), 51 false-positive guards |
| Guards have teeth | With exact mode disabled, 8 tests fail. One is `CASE … END Total`, a real false positive |
| 1,422 published scripts (spike S2 external corpus), no catalogue | 0 findings. The first run found 510, all false positives from two binder bugs, both fixed: a `VALUES` table constructor's column list was read from the wrong parentheses (completion was affected too), and a temp table was matched to another procedure's definition |
| Same corpus, 2,586 injected column typos, no catalogue | 7.2% caught, from document-declared sources only. Every other warning was a correct consequence of the injected typo |
| WideWorldImporters SSDT: 256 scripts against a catalogue built from its own DDL (231 objects, 808 columns) | 0 findings |
| Same, injected typos | Table names: 114 of 136 caught (83.8%). Qualified columns: 179 of 415 caught (43.1%; views and functions had no columns in that catalogue). 0 unrelated warnings |
| Cost on a 5,000-line script (no connection) | 9 ms p50, 11 ms p95, 5.9 MB, no gen2 collections. Runs off the typing path, after the host's debounce |
| `SQLC0203` (2026-12-03): 1,422 published scripts, no catalogue | 0 findings. The first run found 45, all false positives from four root causes, all fixed: unaliased function sources (`FROM sys.dm_os_file_exists(…)`) were invisible to the rule, `IDENTITY(type, …)`, `Type::Member`, and a `FROM` the parser recovered from (`FROM ::fn_trace_gettable(…)`) |
| `SQLC0203`: WideWorldImporters, 256 scripts against its catalogue | 0 findings. 140 of 541 injected bare-column typos caught (25.9%), 0 unrelated warnings. Misses: skipped contexts (`INSERT` lists, `VALUES`, `MERGE`, `APPLY`), views and functions without columns in that catalogue, scopes with a source of unknown shape |
| `SQLC0203` tests | 11 cases that must report, 35 false-positive guards plus the objects-only, no-catalogue and message checks; removing the `APPLY`, unbound-source or syntax-word guard fails 1, 2 and 8 tests respectively |
| LSP | Diagnostics appear when the catalogue loads after the document was opened, and clear when the connection is removed |

## Next

- `INSERT` column lists and `MERGE` clauses for `SQLC0203`; `APPLY` bodies once the binder gives them their preceding sources.
- `EXEC` procedure names and scalar function names.
- Suppressions (ANA-008).
