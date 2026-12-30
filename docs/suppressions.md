# Suppressions (ANA-008)

Spec ANA-008: *support justified inline and project-level suppressions.*

A rule sees syntax, not intent. A suppression records the intent: this finding is known, accepted, and here is why. Turning
the rule off would also hide the next one, which may be a mistake.

## In the script

```sql
-- sqlwc-ignore SQLC0301: staging table, emptied before every load
DELETE FROM dbo.OrderImport;

DELETE FROM dbo.OrderErrors; -- sqlwc-ignore SQLC0301: same
```

- **The reason is required**: a colon, then at least one word. Without it the finding stays and the comment itself is
  reported as `SQLC0401`. The same goes for an unknown rule, and for a comment with no statement after it.
- **Several rules**: `-- sqlwc-ignore SQLC0301, SQLC0303: reason`. One unknown rule makes the whole comment ineffective.
- `/* … */` works as well. The text is a suppression only at the start of a comment, and never inside a string.
- **From the analysis panel**: right-click a finding (or *Rule severity…*), *Suppress here, with a reason*. It writes the
  comment and puts the caret where the reason goes.

### Which statement

One statement, the innermost around the comment:

| Comment | Belongs to |
|---|---|
| On a line of its own | The statement after it, or the one it stands in |
| Behind code on the same line | The statement of that code |

Statements nested in that one are not covered: a comment above `CREATE PROCEDURE` or `IF` says nothing about a `DELETE`
inside it. So a suppression can never hide a statement that somebody adds later.

This is the rule by which the lexer attaches comments to tokens, and the formatter keeps that attachment. Formatting
therefore cannot move a suppression to another statement. A rule by line number, as many linters have it, would not survive
a reflow.

## In the project

```json
{
  "suppressions": [
    { "rule": "SQLC0301", "files": "staging/**/*.sql", "reason": "Scratch data, reloaded every night" }
  ]
}
```

In the project's `sqlcompanion.json`, beside [`rules`](query-risk.md#configuration), for the editor and `sqlwc analyze`.

- `files` starts at the folder of that file: `*` within a folder, `**` across folders. Case does not matter, on any system,
  so that a build on Linux agrees with the editor on Windows. Paths outside the folder are refused.
- `rule`, `files` and `reason` are all required. The CLI stops with exit code 2 on an incomplete entry; the editor skips and
  logs it, as for `rules`.
- With `--config <file>`, patterns start at the folder of that file.
- The personal `rules.json` has no suppressions: they are a decision of the project. Unsaved queries have none either.

## What cannot be suppressed

Syntax errors (`SQLC00xx`, `SQLC01xx`), because the text does not parse whatever a comment says, and `SQLC0401` itself. Its
severity can be changed like that of any other rule.

## What happens to a suppressed finding

It is gone everywhere: no squiggle, not in the panel, not in the output of `sqlwc analyze`, no effect on its exit code, and
not in the [SARIF log](sarif.md). SARIF can carry it with a `suppressions` property instead, but a service that ignores the
property would show it as open. Whether GitHub and Azure DevOps honour it could not be confirmed.

A suppression that matches nothing is not reported. The rule may be off here and on elsewhere, or need a connection that the
CLI does not have, so "unnecessary" cannot be told from "not checked".

## How it fits together

| Part | Role |
|---|---|
| `InlineSuppressions` (engine) | Reads the comments, and writes one for the panel: one place for both directions |
| `SuppressingDiagnosticService` (engine) | Wraps the rules, for server and CLI alike |
| `ProjectSuppression`, `RuleConfiguration` (engine) | The project's entries, applied with its severities |
| `sqlwc/suppress` (protocol) | The comment to insert for a finding; `sqlwc/rules` says which rules have one (`canSuppress`) |

## Evidence (2026-12-30)

| Check | Result |
|---|---|
| 1,422 published scripts, none with a suppression | Findings unchanged in every script |
| The panel's comment, with a reason, inserted for each of the 86 findings there | Exactly that finding is gone, every time; all others are where they were |
| Random scripts of suppressed and unsuppressed statements, formatted in every built-in style | The same statements are reported before and after |
| CLI process | A suppressed error gives exit code 0 and an empty log; an unsuppressed one beside it gives 1 |
| Deliberate breakage of 20 guards | Each fails at least one test |
| The panel's action in SSMS | Not verified yet: step 38 of the [checklist](../spikes/S1.SsmsHost/README.md) |

## Next

- A list of all suppressions with their reasons, for reviews.
