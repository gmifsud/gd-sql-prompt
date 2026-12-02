# Resolution diagnostics (ANA-002)

Spec ANA-002: *identify unresolved objects or columns where metadata is sufficient.* The qualifier carries the
design. A warning on valid SQL costs more trust than a missed one, so each rule reports only what it can prove, and
otherwise says nothing.

## Rules

| Id | Severity | Reports | Needs |
|---|---|---|---|
| `SQLC0201` | Warning | `Invalid object name 'dbo.Foo'.` A table source in `FROM`, `JOIN`, a DML target or `MERGE … USING` that the catalogue does not contain (including an unknown schema) | A catalogue snapshot; objects-only is enough |
| `SQLC0202` | Warning | `Invalid column name 'X': 'c' has no such column.` `alias.column` where the source behind `alias` has an exactly known column set without `X` | A complete catalogue, or a source declared in the document |

Ids follow the existing ranges: `SQLC00xx` lexical, `SQLC01xx` parser, `SQLC02xx` resolution. Both rules run on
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
| Unqualified column names | The parser does not yet tell a column from a date part (`DATEADD(day, …)`) or a type (`CAST(x AS int)`) |
| Method calls (`x.value(…)`), function calls (`dbo.fn(…)`), longer chains, `$` pseudo-columns | Not `alias.column` |
| A qualifier no visible source exposes | It may be a schema, or `inserted` in `OUTPUT` |
| A source whose column set is not known exactly | See *Exact column sets* |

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
can overwrite newer results.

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
| LSP | Diagnostics appear when the catalogue loads after the document was opened, and clear when the connection is removed |

## Next

- Unqualified columns, which need the parser to mark column references in expressions.
- `EXEC` procedure names and scalar function names.
- A configurable severity and suppressions (ANA-007, ANA-008).
