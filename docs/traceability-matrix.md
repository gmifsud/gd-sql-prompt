# Traceability Matrix

Turns "like SQL Prompt" into measurable parity (spec §16). One row per reference feature; add rows as features are audited against the reference documentation.

Availability values: `standard` · `preview` · `bundle-dependent`.
Status values: `not-started` · `spike` · `in-progress` · `done` · `won't-do`.

| Reference feature | Reference doc / version | Reference host | Availability | Our requirement ID | Our target host | Our acceptance test | Status | Known limitation |
|---|---|---|---|---|---|---|---|---|
| Column completion via alias | SQL Prompt docs (current) | SSMS, VS | standard | CMP-003 | All | Scenario A | in-progress | Catalogue tables and views, derived tables, CTEs, table variables, temp tables, correlated subqueries ([binder](binder.md)); Windows authentication only (S5) |
| Join condition suggestion | SQL Prompt docs (current) | SSMS, VS | standard | CMP-008 | All | Scenario B | in-progress | Foreign keys and configured relationships ([design](joins.md)); no name-based inference; derived tables and CTEs not joined yet |
| Function and procedure parameter info | SQL Prompt docs (current) | SSMS, VS | standard | CMP-005 | All | [signatures](signatures.md) evidence | in-progress | 131 built-ins, catalogue functions and procedures; overloads by argument count; no descriptions for user routines yet |
| Expand wildcards | SQL Prompt docs (current) | SSMS, VS | standard | CMP-010, REF-005 | All | [wildcards](wildcards.md) evidence | in-progress | Exact columns only; select lists, not `OUTPUT`; one column per line |
| Procedure execution templates | SQL Prompt docs (current) | SSMS, VS | standard | CMP-006 | All | [procedures](procedures.md) evidence | in-progress | Named arguments with typed fields after `EXEC`; `NULL` placeholders (T-SQL defaults unknown); table-valued parameters need a variable |
| Automatic aliases | SQL Prompt docs (current) | SSMS, VS | standard | CMP-007 | All | [aliases](aliases.md) evidence | in-progress | After `FROM`/`JOIN`/`MERGE INTO`/`USING`; initials or first letter, `AS` optional, fixed aliases and exclusions in `aliases.json`; numbered on collision |
| Column picker | SQL Prompt docs (current) | SSMS, VS | standard | CMP-009 | All | [column picker](column-picker.md) evidence | in-progress | Keyboard dialog: filter, Space, Ctrl+A, Enter; inserted in source then column order; qualified when several sources |
| Suggestion ranking | SQL Prompt docs (current) | SSMS, VS | standard | CMP-011 | All | [ranking](ranking.md) evidence | in-progress | Tiers by scope and clause; local frecency history reorders within a tier only, off via `ranking.json`; history not scoped by connection; keywords one tier |
| Format with style | SQL Prompt docs (current) | SSMS, VS | standard | FMT-001, FMT-002, FMT-009 | All + CLI | Scenario C | in-progress | Document, range and CLI; 4 built-in profiles. DDL preserved, not reflowed. Casing of keywords, functions, data types and identifiers is configurable, by position ([design](formatter.md)) |
| Unresolved object and column warnings | SQL Prompt docs (current) | SSMS, VS | standard | ANA-002 | All | [diagnostics](diagnostics.md) evidence | in-progress | Objects and `alias.column` only; unqualified columns not yet checked; silent where metadata is not exact ([design](diagnostics.md)) |
| Code analysis: risky statements, rule settings | SQL Prompt docs (current) | SSMS, VS | standard | ANA-005, ANA-007, ANA-010 | All + CLI; panel in SSMS | [query risk](query-risk.md), [analysis panel](analysis-panel.md) evidence | in-progress | 3 rules: unfiltered `DELETE`/`UPDATE`, comparison with `NULL`; severities per project (`sqlcompanion.json`) and personal; panel with rationale, navigation and rule settings; no suppressions or quick fixes yet |
| Snippets with fields | SQL Prompt docs (current) | SSMS, VS | standard | SNP-001–004 | All | [snippets](snippets.md) evidence | in-progress | 42 built-ins; custom snippets as JSON files (no manager UI yet); SSMS expansion via its own snippet engine, plain-insert fallback; no surround or context variables yet |
| Find unused variables and parameters | SQL Prompt 8 docs | SSMS, VS | standard | ANA-004 | All | TBD | not-started | — |
| Smart rename | SQL Prompt docs (current) | SSMS, VS | standard | REF-008 | Standalone, SSMS | Scenario D | not-started | Dynamic SQL references unresolvable |
| SQL History | SQL Prompt docs (current) | SSMS only | standard | HIS-001–004, HIS-007 | Standalone, SSMS | [SQL history](history.md) evidence | in-progress | SSMS: automatic versions, search, closed-tab recovery, encryption, limits and deletion; use in SSMS to be verified. Open: compare (HIS-003), exclusions (HIS-007) |
| Tab colouring | SQL Prompt docs (current) | SSMS | standard | ENV-001, ENV-002 | Standalone, SSMS | [Environment labels](environments.md) evidence | in-progress | SSMS: rules by server and database, band in the query window, strip on the tab (best effort); use in SSMS to be verified. Open: text in tabs, connection controls |
| Text-to-SQL | SQL Prompt docs (current) | SSMS only | preview | AI-001 | TBD | Scenario E | not-started | — |
