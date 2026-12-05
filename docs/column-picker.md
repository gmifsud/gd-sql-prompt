# Column picker (CMP-009)

Spec CMP-009: *select multiple columns with keyboard support and deterministic insertion order*.

## Gesture

| Where | Gesture |
|---|---|
| SSMS | **Tools → SQL Companion: Pick columns** (no default shortcut; bind one under *Tools → Options → Environment → Keyboard*, search for "Pick columns") |
| LSP | `sqlwc/pickColumns` (`textDocument`, `position`) → `{ columns: [{ source, name, type, nullable, insertText }], range, problem }` |

The picker lists the columns available at the caret:

| Key | Does |
|---|---|
| typing | filters by `source.column` (case-insensitive substring) |
| ↑ / ↓ | moves the current row |
| Space | ticks or unticks the current column (never typed into the filter) |
| Ctrl+A | ticks every shown column; unticks them if all are ticked |
| Enter / double-click | inserts the ticked columns — or the current one when none is ticked |
| Esc | cancels |

## Order and text

- **Deterministic order**: sources as written in the query block, outer blocks (correlated subqueries) after; each
  source's columns in their own order. Ticked columns are inserted in this order, whatever order they were ticked
  in, joined by `, `.
- Qualified with the source's name as written (`o.Id`, `Customers.Id`, `[O 1].Id`) when the position sees more than
  one source; bare names otherwise. After `alias.`, only that source's columns, qualified, replacing the `alias.`.
- An `INSERT` column list offers the target's columns, never qualified.
- The word being typed is replaced; the edit is one undo step, applied only if the window still holds the text the
  engine saw (as Format and Expand wildcards).

Where columns do not go (`FROM`, `VALUES`, outside a statement), or none are known, the status bar says why, without
object names.

## Fix made with this feature

Wildcard expansion (CMP-010) qualified columns with the binder's normalised source name, lower-cased:
`SELECT * FROM dbo.Customers JOIN …` expanded to `customers.Id`, which also fails under a case-sensitive collation.
Both features now use the name as written (`SyntaxNavigation.WrittenName`), found by descent to the source's span.

## Tests

| Suite | Checks |
|---|---|
| `ColumnPickerTests` | One and several sources, written order, outer blocks last, names as written and bracketed, `alias.` restriction and replacement, partial word, `INSERT` list, `WHERE`/`GROUP BY`/`ORDER BY`/`ON`, problems, declared sources without a connection |
| `WildcardExpansionTests` | Qualifiers as written (unaliased tables, CTEs, bracketed aliases) |
| `CatalogueTests` (LSP) | `sqlwc/pickColumns` columns, types and range |
| `EngineConnectionTests` | The client sends the snapshot and returns columns and the range as offsets |

## Known limits

| Limit | Plan |
|---|---|
| Inserted on one line | One per line, as wildcard expansion, if asked |
| The picker is a dialog, not part of the completion list | The async completion API has no multi-select; revisit with a custom presenter |
| No commas are added around the insertion (`SELECT a ▌` gets no leading comma) | Add separators from the surrounding tokens if it matters in practice |
