# Query-risk rules and rule configuration (ANA-005, ANA-007)

Spec ANA-005: *flag configured patterns such as destructive DML without an effective filter.*
Spec ANA-007: *enable/disable rules and configure severity by project.*

The rules read syntax only, so they work without a connection, in the editor and in `sqlwc analyze`.

## Rules

| Id | Default | Reports |
|---|---|---|
| `SQLC0301` | Warning | `DELETE` that nothing limits: no `WHERE`, or one that is always true |
| `SQLC0302` | Warning | `UPDATE` that nothing limits: no `WHERE`, or one that is always true |
| `SQLC0303` | Warning | A comparison with `NULL` (`= NULL`, `<> NULL`, `NULL = x`, …) in a condition: never true, so the filter matches nothing |

### What counts as a limit

"Effective filter" is the point of the requirement: a `WHERE` is neither necessary nor sufficient.

| Statement has | Limited? | Why |
|---|---|---|
| `WHERE` | Yes, unless always true | `1 = 1`, `Id = 5 OR 1 = 1`, `('a' = 'a' AND 2 > 1)` are folded; `1 = 1 AND Id = 5` is a real filter |
| `TOP (n)`, `TOP (n) PERCENT` | Yes | Batched deletes. `TOP (100) PERCENT` is not a limit |
| `INNER JOIN`, `RIGHT JOIN`, `CROSS APPLY` | Yes | Only rows with a match are affected |
| `LEFT JOIN`, `FULL JOIN`, `CROSS JOIN`, `OUTER APPLY`, comma | No | Every target row survives the join. `LEFT JOIN` without its `WHERE … IS NULL` is the common slip. A target on the right of a `LEFT JOIN` is limited |
| A CTE or derived table as target | If it filters | By any of the above, or `OFFSET … FETCH` |

Folding is three-valued: a term is *true* or *unknown*, `OR` needs one true alternative, `AND` needs every term true.
Only comparisons of two literals are evaluated; everything else (`NOT`, functions, variables, columns) is unknown, and
unknown is never reported. The analysis is therefore sound for "always true" and incomplete by design.

### Not reported

- Temp tables and table variables, directly or through an alias: scratch data.
- `TRUNCATE` and `DROP`: they say what they do. Confirmation before running is ENV-003.
- `MERGE … THEN DELETE`: its `ON` and `WHEN` conditions are not analysed yet.
- `OPENQUERY(…)` and other function targets: the filter may be inside the remote text.
- Unfinished statements: `DELETE FROM dbo.`, `UPDATE t SET`, a `WHERE` with nothing after it.
- `a = NULL` where it is not a condition: `SET`, `SELECT a = NULL`, `DECLARE`, `EXEC`, parameter defaults. Conditions
  are `WHERE`, `ON`, `HAVING`, `IF`, `WHILE`, `MERGE … WHEN` and `CASE WHEN`; the first argument of `IIF` in a
  select list is not read.
- Any comparison with `NULL` in a script that contains `SET ANSI_NULLS OFF`: it can be true there.

`SQLC0303` has a [quick fix](quick-fixes.md); the other two need the author's filter.

## Configuration

```json
{
  "rules": {
    "SQLC0301": "error",
    "SQLC0302": "error",
    "SQLC0303": "off"
  }
}
```

Severities: `error`, `warning`, `information`, `hint`, `off`. Comments and trailing commas are accepted.
Configurable rules: `SQLC0201`–`0203` ([resolution](diagnostics.md)), `SQLC0301`–`0303`, `SQLC0401`
([suppression without effect](suppressions.md)), `SQLC0501`–`0503` ([unused declarations](unused-declarations.md)) and
`SQLC0601`–`0603` ([performance](performance-rules.md)). Syntax errors
(`SQLC00xx`, `SQLC01xx`) cannot be changed: the text does not parse, whatever a file says.

| File | Applies to | Read by |
|---|---|---|
| `sqlcompanion.json`, in the script's folder or the nearest folder above it | The project; commit it with the scripts | Editor and CLI |
| `%APPDATA%\SqlCompanion\rules.json` (or the file `SQLCOMPANION_RULES` names) | You: every script, and unsaved queries | Editor only |

The [analysis panel](analysis-panel.md) edits the personal file for you, in effect at once.

The project file wins, rule by rule, so a team's setting cannot be weakened by a personal one. Only the nearest
project file is read; files do not merge up the tree.

The two readers treat mistakes differently, on purpose:

- **Editor**: lenient. A broken file means default severities; an unknown rule or severity is skipped. Both are
  logged, without folder names. Changes apply within 2 seconds, at the next edit of the document.
- **CLI**: strict. A broken file, an unknown rule or an unknown severity stops the run with exit code 2, so a build
  does not pass because of a typo. The personal file is ignored, so the result does not depend on who runs it.
  `--config <file>` uses one file for every script.

`sqlwc analyze` prints `information` and `hint` as `info`, and exits with 1 only for errors: set a rule to `error` to
fail a build on it. For CI services, `--sarif` writes the same findings as a [SARIF log](sarif.md).

## Evidence (2026-12-26)

| Check | Result |
|---|---|
| SQL Server 2025, 27 `DELETE`/`UPDATE` statements run against a 5-row table and rolled back | Reported exactly when every row was affected (14), silent when fewer were (13) |
| SQL Server 2025, 14 comparisons with `NULL` (seven operators, both sides) | 0 rows matched with `ANSI_NULLS ON`; `= NULL` matched 2 with `OFF` |
| 1,422 published scripts | 86 findings: 63 `DELETE`, 22 `UPDATE`, 1 `= NULL` (a real bug in the AdventureWorks install script) |
| Same scripts against ScriptDom, where it parses them (1,037 scripts, 1,481 statements) | None of the 82 findings there has a `WHERE`. The 538 other statements without one are each limited or scratch data: 455 temp tables or table variables, 67 CTEs, 8 joins, 8 a `TOP 1` derived table |
| Mutation of 13 guards | Each fails at least one test |
| Cost | 0.4 ms per script on average, on the shared syntax tree |

Most corpus findings are deliberate (test set-up, staging tables). That is the nature of the rule: it cannot see
intent, so such statements should be [suppressed](suppressions.md) with a reason, one by one or by folder.

## Next

- `MERGE` with an unconditional `NOT MATCHED BY SOURCE THEN DELETE`.
