# Scope-graph binder (Phase 2)

[`ScopeBinder`](../src/SqlCompanion.Engine.Binding/ScopeBinder.cs) — the formal model is the scope graph of Néron,
Tolmach, Visser and Wachsmuth (*A Theory of Name Resolution*, ESOP 2015), specialised to T-SQL query blocks.

| Scope-graph notion | T-SQL |
|---|---|
| Scope | Query block (`QuerySpecification`) or DML statement |
| Declaration | Table source in `FROM` / `JOIN` / `APPLY` / DML target, exposed by alias or last name part |
| Parent edge | Correlated subquery → enclosing query block (not across a derived table or CTE body) |
| Import | `WITH` clause: CTEs visible in the statement; inside CTE *i*, CTEs 1…*i* (recursion) |
| Resolution | Innermost declaration wins; an inner alias shadows an outer one |

## Column sets

| Source | Columns from |
|---|---|
| Table, view, table-valued function (also via `APPLY`) | Catalogue snapshot |
| Derived table | Its select list; `AS d (a, b)` renames |
| CTE | Its first query block's select list (a `UNION` takes the first block's names); `c (a, b) AS` renames |
| Table variable | `DECLARE @t TABLE (…)` column definitions (types and nullability as declared) |
| Temp table | `CREATE TABLE #t (…)` or `SELECT … INTO #t` — the definition nearest before the use |

Select-list items are named by `x AS n`, `n = x`, `x n`, or a column reference (`c`, `t.c`, which also carries the
type when the source is known); `*` and `t.*` expand the sources' columns; `@v = x` assigns a variable and yields no
column; other expressions are unnamed. Unknown column sets are null, distinct from empty. Memoised per binder, with
a cycle guard.

## Shared syntax tree

Parsing is a pure function of the text and .NET strings are immutable, so a tree can be memoised on the *identity*
of its text: `SyntaxTree.ParseShared(text)` keeps trees in a `ConditionalWeakTable<string, SyntaxTree>`. The LSP
server holds one `DocumentSnapshot` (one string) per version, so diagnostics, completion and formatting of a version
share one tree. The table is an ephemeron: an entry lives exactly as long as its key, so a superseded version's
tree is collected with its text — no version bookkeeping, no invalidation, nothing to leak. Keying on identity
rather than content avoids hashing a large document on every request; equal text in a different string simply
parses again. Trees are immutable, so sharing across threads is safe; two racing first callers may both parse and
one tree wins.

## Evidence (2026-11-26, latency updated 2026-11-29)

| Check | Result |
|---|---|
| Binder tests (through completion) | 19: CTEs (column lists, aliases, `t.*`, chained, recursive), derived tables (renames, `*`, `UNION`, type flow), table variables, temp tables (constraints skipped, `INTO`), correlated subqueries, derived tables not correlated, CTE visibility order, `APPLY` functions, no connection, unknown sources |
| Completion latency at the end of a 5,000-line script (no connection), before the shared tree | p50 44 ms, p95 ≈ 115 ms (budget 150 ms). Root cause: each request lexed twice and parsed once, allocating 27–31 MB; the token arrays land on the large object heap, so most requests triggered a gen2 collection — the p95 was GC pauses, not parsing |
| Same, with one shared tree per document version (2026-11-29) | Version already parsed: p50 7–12 ms, p95 13–18 ms, 3–8 MB per request. Keystroke worst case (new version parsed, then completion): p50 24–34 ms, p95 63–82 ms. A regression test fails if a completion request allocates half a parse |

## Exact mode

Diagnostics bind with `exact: true`, which returns a column set only when every contribution is known; see
[diagnostics](diagnostics.md#exact-column-sets). The same work fixed the column list of `VALUES` table constructors
(`FROM (VALUES …) AS v (a, b)`), which was read from the wrong parentheses, and memoised column sets, temp-table and
table-variable definitions per binder.

## Not yet

| Gap | Note |
|---|---|
| `MERGE` source / `OUTPUT` pseudo-tables (`inserted`, `deleted`) | Next binder slice |
| Columns of temp tables created in another batch or session | Document-local only, by design |
