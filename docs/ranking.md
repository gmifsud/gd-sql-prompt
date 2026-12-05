# Suggestion ranking (CMP-011)

Spec CMP-011: *rank by scope, syntactic relevance, and optional local usage history*.

## Order

Every completion list is ordered by three keys, in turn:

1. **Tier**: what fits the position, from scope and syntax (lower first, table below).
2. **Usage**: how often, and how recently, you chose the item (optional, below). Usage only reorders items
   **within** a tier. A keyword you choose a hundred times never moves above a column in a select list.
3. **Label**: case-insensitive, then ordinal, so the order is total and the same every time.

Join suggestions are the exception to step 3: within their tier they keep the order they were produced in, with
conditions on the nearest source first ([joins](joins.md)).

| Tier | Items | Where it matters |
|---:|---|---|
| 0 | Join conditions; joined tables with their condition | `JOIN`, `ON` |
| 5 | Databases after `USE` | `USE ▌` |
| 10 | Columns of the caret's own query block | select list, `WHERE`, `ON`, `GROUP BY`, `ORDER BY`, `SET`, … |
| 15 | Columns of an enclosing query block | correlated subqueries |
| 20 | CTEs and temp tables | where a table is expected |
| 25 | Variables | in expressions |
| 30 | Source names (aliases, table names) to qualify a column with | in expressions |
| 40 | Objects reached by a one-part name (default schema, `dbo`) | `FROM`, `JOIN`, `EXEC`, select list before `FROM` |
| 45 | Objects in other schemas (`sales.Orders`) | as above |
| 47 | Variables where a table or procedure is expected (table variables, `EXEC @rc =`) | `FROM`, `EXEC` |
| 50 | Schemas | |
| 55 | Databases | three-part names |
| 60 | Snippets | |
| 70 | Keywords | |

Some examples:

* In `SELECT ▌ FROM dbo.Customer AS c` the list starts with `c`'s columns, then variables, then `c`, then keywords.
* In `… WHERE EXISTS (SELECT 1 FROM Orders AS o WHERE ▌)` the subquery's columns (`o`) come before the outer
  query's (`c`).
* In `FROM ▌` the order is the script's own CTEs and temp tables, then `dbo` tables, then other schemas, then schemas
  and databases.

The engine sends the list already in this order. Over LSP each item carries a `sortText` (its position, zero-padded),
so clients that sort keep the engine's order. SSMS shows the list in this order. While you type, which item is selected
is SSMS's own choice of the best match for the typed text.

## Usage history

Each time you insert an item with Tab, Enter or a double-click, SSMS tells the engine
(`sqlwc/completionAccepted { textDocument, label, kind }`). The engine adds 1 to that item's score. Scores halve
every 14 days, so recent habits win over old ones (frecency). Closing the list with a word-ending character
inserts nothing and records nothing.

* **Key**: kind and label, ignoring case. It is not tied to a server or database, so choosing `Customer` in one
  database also ranks `Customer` higher in another.
* **Storage**: `%LOCALAPPDATA%\SqlCompanion\usage.json` on this machine only, or the file `SQLCOMPANION_USAGE_HISTORY`
  names. The file holds the labels you chose, which are object, column and variable names. They are never logged and
  never sent anywhere. The log says only `Ranking: usage history loaded (N entries).` or that the file could not be
  read or saved.
* **Bounds**: 2,000 entries; past 2,200 the least-used are dropped. Labels over 512 characters are not kept. Each
  choice rewrites the file through a temporary file, so it is never left half-written.
* **Off**: `%APPDATA%\SqlCompanion\ranking.json` (or the file `SQLCOMPANION_RANKING` names) is re-read within
  2 seconds of a change:

  ```json
  { "usageHistory": false }
  ```

  While it is off, nothing is recorded and no score applies; the ranking is tier then label. What was recorded stays
  in `usage.json` until you delete the file. `SQLCOMPANION_USAGE_HISTORY=off` disables history for the process
  without reading or writing any file (tests use this, or a temporary file).

## Not yet

* Usage is not scoped by connection. A per-database key would stop names shared across databases from boosting one
  another, but it would split the history of the same schema deployed under several names.
* Keywords are one tier. Ranking the keywords a clause expects next (`WHERE`, `JOIN`, `GROUP BY` after a table
  source) would need the resolver to predict follow sets.
* Other LSP clients can rank in the same way by sending `sqlwc/completionAccepted` when an item is inserted.
