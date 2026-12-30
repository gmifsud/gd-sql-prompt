# Quick fixes (ANA-009)

Spec ANA-009: *apply a single fix, fix a selection, or fix supported issues in a document.*

## Two kinds of fix

A fix that is applied to many places at once is read by nobody. So each fix says whether it is **certain**: whether the text
can have meant one thing only.

| Rule | Fix | Certain |
|---|---|---|
| `SQLC0303` comparison with `NULL` | `x = NULL` → `x IS NULL`; `NULL <> x` → `x IS NOT NULL` | Yes |
| `SQLC0201` unknown table or view | The nearest known name, its schema, or the schema that is missing | No |
| `SQLC0202`, `SQLC0203` unknown column | The nearest column of the tables in scope | No |
| `SQLC0102` a `)` too many | Remove it | No: a `(` may be missing instead |

Certain fixes can be applied one by one or together; the others only one by one.

No fix where only the author knows the answer: the `WHERE` of an unfiltered `DELETE` or `UPDATE`, where a missing `)` or
quote belongs, which side of `x < NULL` was meant, the reason of a [suppression](suppressions.md).

**Read before you run**: `x = NULL` selected nothing, and the fixed condition selects rows. In a `DELETE` or `UPDATE`, that is
the difference between no rows and the rows that were meant.

## Where

| Gesture | Fixes |
|---|---|
| Analysis panel: **Fix**, or the finding's context menu, which says what it will do | The selected finding |
| Analysis panel: **Fix all** | Every certain fix in the window |
| **Tools → SQL Companion: Fix findings** | Every certain fix in the selection, or in the window without one |
| LSP `textDocument/codeAction` | `quickfix`: one action per finding in the range, `isPreferred` when certain. `source.fixAll`: one action with the certain ones, only when asked for |

Each is one undo step, and is applied only to the exact text it was made for. Suppressed findings and rules that are off are
not touched, because only reported findings have a fix.

## Rewriting a comparison

The rule that reports a comparison also makes its fix, since it knows where the operands are. No fix when:

- `NULL` is part of a larger operand: `a = NULL + 1`;
- the comparison is with `ANY`, `ALL` or `SOME`, which `IS NULL` does not take;
- turning `NULL = x` round would lose a comment between the two.

Everything else in the text stays: comments, line breaks, and the case in which `NULL` was written. Of two fixes that overlap,
as in `NULL = CASE WHEN a = NULL …`, the outer one is applied; the inner one is reported again and fixed next time.

## Suggesting a name

Names are compared by *optimal string alignment*: the number of letters added, dropped or changed, or of neighbours swapped,
whatever the case. One such edit is near for names of 3 to 5 characters, two from 6 on. There is no suggestion when

- two names are equally near;
- the digits differ: `Sales2023` is not a misspelling of `Sales2024`;
- the column would be ambiguous, because two tables in scope have it;
- the name exists in several other schemas and the written schema is near none of them, or there are two ways to read it.

A table that only one other schema has gets that schema: `FROM Invoice` → `FROM sales.Invoice`. Suggested names keep the
delimiters of the original, or get brackets when they need them.

## Evidence (2026-12-30)

| Check | Result |
|---|---|
| 1,422 published scripts, each `IS NULL` and `IS NOT NULL` turned into `= NULL` and `<> NULL`, then *fix all* | 6,624 of 6,651 reported, every one of those fixed. In 309 of 316 scripts all were, and each came back token for token. The other 27 stand where the rule does not look, such as `CHECK` constraints |
| The same as `NULL = x` | 5,772 of 5,798 fixed; 122 of 129 scripts came back complete |
| SQL Server 2025, 13 conditions over three rows | Each original selects the wrong rows, each fixed one the rows that were meant |
| Same scripts, 9,110 injected typos, no catalogue | 85 reported (names declared in the script), 82 with a suggestion, all 82 the original name |
| Cost: 200 unknown names against 10,000 tables | 120 ms per analysis; 2.1 s before comparisons stopped at the first hopeless letter |
| Deliberate breakage of 26 guards | Each fails at least one test |
| Panel and command in SSMS | Not verified yet: step 39 of the [checklist](../spikes/S1.SsmsHost/README.md) |

## Next

- A light bulb at the squiggle (Ctrl+.), if SSMS shows it for SQL.
- `sqlwc analyze --fix`, and `fixes` in the [SARIF log](sarif.md).
