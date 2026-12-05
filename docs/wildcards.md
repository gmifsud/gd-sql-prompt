# Wildcard expansion (CMP-010, REF-005)

Spec CMP-010: *replace `*` or `alias.*` with explicit column lists*; REF-005: *generate explicit columns using resolved
metadata*.

## Gestures

| Where | Gesture | Scope |
|---|---|---|
| SSMS, Replace mode | **Tab** straight after `*` (SQL Prompt's gesture) | that wildcard; anywhere else Tab is a Tab |
| SSMS | **Tools → SQL Companion: Expand wildcards** | every wildcard in the selection, or in the whole window |
| LSP | `textDocument/codeAction`, kind `refactor.rewrite` | the wildcard touching an empty range, or every one in the range |

Both SSMS gestures send the exact snapshot and apply the edits in one undo step, only if the window has not changed
(verify-or-refuse, as Format). When a wildcard cannot be expanded, the status bar says why and Tab stays a Tab.

## Output

```sql
SELECT o.*, c.Name                      SELECT o.Id,
FROM dbo.Orders AS o              →            o.CustomerId,
JOIN dbo.Customers AS c ON …                   o.[Order Date], c.Name
```

- `*` over one source gives bare names; over several, each column is qualified with its source's alias or table name
  as written (`Customers.Id`, not `customers.Id`)
  (`[@v].X` for an unaliased table variable). `alias.*` keeps the qualifier as written (`dbo.Orders.Id`).
- Names are bracketed when needed (`[Order Date]`, `[Select]`, `[a]]b]`).
- One column per line, aligned under the wildcard (tabs kept), with the document's line ending. Format the query
  afterwards for the house style.
- `EXISTS (SELECT * …)` is left alone (its select list is never read), as are `COUNT(*)` and multiplication.

## Exact or nothing

Columns come from the binder in exact mode and a verified catalogue: catalogue tables and views with loaded columns,
derived tables, CTEs (with renamed columns), temp tables and table variables declared in the script. A wildcard is left
alone, with a reason that names no object, when any source behind it is:

| Case | Reason |
|---|---|
| unknown to the catalogue, created or altered in this script, or a temp table from elsewhere | columns not known exactly |
| a function without an alias, `PIVOT`, or an alias that matches no source | a table source's columns cannot be determined |
| a catalogue restored from disk and not yet verified against the server | still being verified; try again |
| no `FROM` | the query has no FROM |

Partial expansion would silently drop columns, so a `*` over two sources of which one is unknown is not expanded.

## Evidence

| Check | Result |
|---|---|
| Engine (`WildcardExpansionTests`) | 18 cases: caret and selection, qualification, script sources, alignment and CRLF, `EXISTS`/`COUNT(*)`/multiplication, each refusal and its reason |
| SQL Server 2025 (`WildcardExpansionSqlTests`, CI job `sqlserver-integration`) | 14 batches expanded with the database's own catalogue return exactly the original's columns (names, order, types): joins with duplicate names, unaliased tables, three-part qualifiers, a view, a CTE, a derived table, odd names, a temp table, table variables, `TOP`, `DISTINCT`, `EXISTS` |
| LSP | Action, edit and disabled reason over JSON-RPC |
| Engine client (net48) | Snapshot sent, edits mapped to it, summary for partial expansion |
| Latency (Release) | Tab at a wildcard in a 4,000-line script: p50 3.9 ms, p95 5.7 ms. Whole script with 2,000 wildcards: p50 0.7 s |

## Not yet

- Expanding through `OUTPUT inserted.*` / `deleted.*`.
- A style option for one-line lists.
