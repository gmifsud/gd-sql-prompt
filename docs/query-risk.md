# Query-risk rules (ANA-005) and rule settings (ANA-007)

Spec ANA-005: *flag configured patterns such as destructive DML without an effective filter.* Finding a missing
`WHERE` is easy. The design is in what else can limit a statement, because a warning on valid SQL costs more trust
than a missed one (as for [resolution diagnostics](diagnostics.md)).

## Rules

| Id | Severity | Reports |
|---|---|---|
| `SQLC0301` | Warning | `DELETE without WHERE affects every row of 'dbo.Customer'.` An `UPDATE` or `DELETE` that nothing limits |
| `SQLC0302` | Warning | `This WHERE is always true, so DELETE affects every row of 'dbo.Customer'.` The same, with a `WHERE` made only of a literal compared with itself: `1 = 1`, `(1 = 1) AND 2 = 2`, `Id = 5 OR 1 = 1` |

Neither needs a connection. They warn in the editor; they do not stop a query from running. `MERGE` and `TRUNCATE
TABLE` are not covered.

## What is deliberately not reported

| Case | Why |
|---|---|
| `#temp`, `##global` tables and table variables, also behind an alias, CTE or derived table | Scratch space; emptying it is normal |
| `TOP (n)` | Limited, and the usual way to delete in batches |
| A join that drops target rows without a match: `JOIN`, `CROSS APPLY`, a `LEFT JOIN` that *adds* the target | Limited by the join |
| A CTE or derived-table target whose definition has `WHERE`, `JOIN`, `TOP`, `HAVING` or `OFFSET` | Limited there. Anything in the `WITH` clause counts: one CTE may read another |
| `OPENQUERY(…)` and other function targets | Not a known table |
| `UPDATE t` without its `SET`, `DELETE FROM dbo.` | Still being typed |

Some joins limit nothing, so these **are** reported: `LEFT JOIN`, `FULL JOIN`, `CROSS JOIN` and `OUTER APPLY` after the
target, `RIGHT JOIN` adding the target, and a `FROM` that does not mention the target at all
(`UPDATE dbo.A SET X = s.X FROM dbo.S AS s`).

`1 = 1 AND Id = @id` is not reported: the second term filters. `NOT`, `CASE`, variables and column comparisons
(`Id = Id`, which is not true for `NULL`) are not judged.

## Settings

`%APPDATA%\SqlCompanion\analysis.json` sets each rule's severity, or turns it off. `SQLCOMPANION_ANALYSIS` names
another file. Comments and trailing commas are allowed:

```json
{
  "rules": {
    "SQLC0301": "error",
    "SQLC0203": "off"
  }
}
```

Severities: `error`, `warning`, `information`, `hint`, `off`. The rules are `SQLC0201`–`0203`
([resolution](diagnostics.md)), `SQLC0301` and `SQLC0302`. Syntax errors cannot be configured: hiding one would hide a
broken script. The file is re-read when it changes (checked at most every 2 s) and applies at the next analysis of
each window, that is, its next edit. Unusable entries are logged and ignored, and a broken file means the defaults.

The command line never reads the per-user file, so a build gives the same result on every machine. Pass the settings
explicitly; there, any problem with the file is an error (exit code 2):

```text
sqlwc analyze src/**/*.sql --config sqlcompanion.json
```

With `"SQLC0301": "error"`, an unfiltered `UPDATE` or `DELETE` fails the build (exit code 1).

## Evidence (2026-12-13)

| Check | Result |
|---|---|
| Unit tests | 83 cases, mostly false-positive guards |
| 1,424 published scripts (spike S2 external corpus, including two named `.SQL`) against ScriptDom | 1,481 `UPDATE`/`DELETE` statements in the 1,038 files ScriptDom parses. 82 reported, all confirmed to have no `WHERE` or `TOP`; 3 more in files ScriptDom rejects, read by hand. They are genuine whole-table statements, mostly test clean-up and staging tables |
| The same, unreported statements without `WHERE` | 538, each explained: temp table 182, join 140, table variable 92, filtered CTE 67, alias of scratch space 57 |

## Not yet

- Inline and project-level suppressions (ANA-008). Until then a deliberate whole-table statement keeps its warning.
- Settings found by project folder rather than named.
