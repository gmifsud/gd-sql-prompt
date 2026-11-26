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

## Evidence (2026-11-26)

| Check | Result |
|---|---|
| Binder tests (through completion) | 19: CTEs (column lists, aliases, `t.*`, chained, recursive), derived tables (renames, `*`, `UNION`, type flow), table variables, temp tables (constraints skipped, `INTO`), correlated subqueries, derived tables not correlated, CTE visibility order, `APPLY` functions, no connection, unknown sources |
| Completion latency at the end of a 5,000-line script (no connection) | p50 44 ms, p95 ≈ 115 ms (budget 150 ms). Lexing 8 ms and parse + context 22 ms dominate: the next optimisation is one shared syntax tree per document version in the LSP server, not the binder |

## Not yet

| Gap | Note |
|---|---|
| `MERGE` source / `OUTPUT` pseudo-tables (`inserted`, `deleted`) | Next binder slice |
| Unresolved-name diagnostics (ANA-002) | The binder has what it needs: unknown source = null column set |
| Columns of temp tables created in another batch or session | Document-local only, by design |
