# Delivery Roadmap

Supersedes §15 of [spec.md](spec.md). Requirement IDs refer to the spec.

## Rationale for re-phasing

| # | Issue in spec §15 | Impact | Remediation |
|---|---|---|---|
| 1 | Phases are bundled by surface, not by risk. | Engine risk (tolerant parsing, binding) is masked by UI work. | Phase the engine independently with measurable gates; surfaces are adapters. |
| 2 | First product surface is undecided, yet Phase 1 depends on it. | Phase 1 cannot be scoped. | Decide at the Phase 0 gate on spike evidence ([ADR-0005](adr/0005-first-product-surface.md)). |
| 3 | Parser strategy is "evaluate" but is load-bearing. | Formatter, completion, refactoring and AI validation all depend on tree properties. | Fix the tree contract now ([ADR-0002](adr/0002-lossless-error-tolerant-cst.md)); only the implementation route is spiked. |

## Core invariant

A **lossless, error-tolerant concrete syntax tree**: every source character belongs to exactly one token or trivia element, and parsing never fails — unsupported syntax degrades to opaque nodes that preserve text verbatim.

## Phases

### Phase 0 — Spikes and foundations (time-box ≈ 4 weeks, single developer)

| Spike | Question | Evidence required |
|---|---|---|
| S1 SSMS host | Can a VSIX on SSMS 22+ (VS 2026 shell, x64; SSMS 21 dropped by ADR-0005) reliably access text buffer, completion session, commands and lifecycle, talking to an out-of-process worker? | Prototype on each target SSMS version. Extensions are not officially supported in SSMS — treat API stability as a managed risk. |
| S2 Parser | What fraction of cursor positions in truncated real scripts yield a correct completion context? | Corpus ≥ 500 scripts truncated at random offsets; target ≥ 95 % correct clause/scope recovery. |
| S3 Metadata | Cold catalogue load at 10k objects / 100k columns; viability of a cheap staleness probe. | Timings for `sys.objects`/`sys.columns`/FK queries; DDL truth table for candidate invalidation keys. |
| S4 Standalone UI | Avalonia + AvaloniaEdit vs WPF vs Monaco-in-WebView. **Deferred to Phase 4** (ADR-0005: SSMS first). | One editor tab bound to the engine; keystroke→completion latency; accessibility. |
| S5 Auth / credentials | Entra ID interactive, SQL auth, integrated auth across target OSes. | `Microsoft.Data.SqlClient` prototypes; DPAPI / Keychain / libsecret storage. |

Status (2026-11-04):

| Spike | Status | Outcome |
|---|---|---|
| S1 SSMS host | **Complete — clean on SSMS 22** | All seven criteria met; ADR-0005 accepted (SSMS first). [S1 report](spikes/S1-ssms-host.md) |
| S2 Parser | **Complete — target met** | 98.5–99.9 % context recovery; ADR-0002 confirmed. [S2 report](spikes/S2-parser-recovery.md) |
| S3 Metadata | **Answered; confirmed on Windows** (remote LAN run pending) | `MAX(modify_date)` misses 6/19 schema changes on both builds; composite token P2 misses none at ≤ 16 ms p95. Spec-scale load 1.1 s cold / 435 ms warm locally; 20 real databases 89–347 ms cold. [S3 report](spikes/S3-metadata.md) |
| S4 Standalone UI | **Deferred to Phase 4** | Not needed for the SSMS-first Phase 3 (ADR-0005) |
| S5 Auth / credentials | SQL authentication confirmed end to end in SSMS 22; Entra ID built on the window's renewable token, awaiting an Entra-connected window | [S5](spikes/S5-credentials.md) |

Cross-cutting from day one: [traceability matrix](traceability-matrix.md), test corpus (`tests/Corpus`), benchmark harness (`bench/`), versioned config schema, telemetry off by default.

**Exit gate:** one document flows lexer → CST → binder → {completion, format, diagnostics}, exercised via the LSP server and the CLI; ADR-0005 accepted.

### Phase 1 — Engine core + CLI (no database, no host)

Scope: FMT-001–004, 006, 008, 009 · ANA-001, 005, 007, 010 · ANA-011 (SARIF 2.1.0) · `sqlwc format --check`, `sqlwc analyze`.

Status (2026-11-04): **formatter v0.1 delivered** ([design](formatter.md), [ADR-0007](adr/0007-formatter-verify-or-refuse.md)) — FMT-001/003/004/006/008/009 in place, FMT-002 for reserved keywords only at that date; `sqlwc format --check / --write`. Status (2026-12-26): **query-risk rules and rule configuration delivered** ([design](query-risk.md)) — ANA-005 and ANA-007, in the editor and `sqlwc analyze`. Status (2026-12-28): **casing delivered** ([design](formatter.md#casing-fmt-002)) — the rest of FMT-002, with a per-user settings file. Status (2026-12-29): **analysis panel delivered** ([design](analysis-panel.md)) — ANA-010 in SSMS. Status (2026-12-30): **SARIF output delivered** ([design](sarif.md)) — ANA-011, `sqlwc analyze --sarif`.

**Exit gate:**
- `format ∘ format = format` (idempotence) over the corpus, as a property test. ✅ 1,432 scripts, every built-in profile on the fixtures.
- `tokens≠trivia(format(x)) ≡ tokens≠trivia(x)` modulo casing policy (semantic preservation). ✅ Enforced at runtime on every format (verify-or-refuse); 0 refusals on the corpus.
- 5,000-line script formats in < 2 s. ✅ 65 ms including verification.
- Zero statement-boundary divergence from the ScriptDom oracle on complete scripts.

### Phase 2 — Metadata, binder, completion over LSP

Status (2026-11-21): **metadata provider and catalogue cache delivered** ([design](metadata.md)) — SQL Server provider, connection-scoped cache with the S3 staleness token, objects-first publication, failure isolation; integration-tested against SQL Server 2025 in CI. Schema-aware completion (CMP-002 objects, CMP-003 columns incl. alias qualification) live in the LSP and the SSMS extension for Windows-authenticated connections. Scope-graph binder ([design](binder.md)): columns of derived tables, CTEs, table variables, temp tables, `APPLY` functions and correlated outer queries. Shared syntax tree per document version (2026-11-29): completion on a parsed 5,000-line script p95 13–18 ms (was ≈ 115 ms). Resolution diagnostics ANA-002 (2026-11-29, [design](diagnostics.md)): unresolved objects and `alias.column`, exact-or-silent; 0 findings on 1,422 published scripts. SQLite catalogue persistence (2026-12-01, [design](metadata.md#persistence)): a new session starts from the last snapshot, verified by the staleness token without a reload; offline sessions keep completing, marked stale. S5 credentials (2026-12-02, [spike](spikes/S5-credentials.md)): SQL authentication with the window's own credentials, catalogues scoped by login; Entra ID pending the probe. Unqualified column warnings SQLC0203 (2026-12-03): 0 findings on 1,422 published scripts and on WideWorldImporters with its catalogue. Entra ID (2026-12-03): the window's renewable token through an access-token callback, awaiting an Entra-connected window. Snippets SNP-001–004 (2026-12-05, [design](snippets.md)): 42 built-ins checked by SQL Server's parser, custom JSON libraries, Tab expansion through SSMS's own snippet engine. Join suggestions CMP-008 (2026-12-05, [design](joins.md)): foreign keys and configured relationships, scenario B passes, alternatives listed. Function signatures CMP-005 (2026-12-05, [design](signatures.md)): 131 built-ins with overloads, catalogue functions and procedures, the active argument by commas, `AS`/`USING` or `@name =`. Wildcard expansion CMP-010 (2026-12-05, [design](wildcards.md)): Tab after `*` or a command, exact columns only; 14 batches return the original columns on SQL Server 2025. Database names and three-part names (2026-12-05, [design](metadata.md#rules)): the server's databases offered in completion, another database's objects and columns loaded on demand with the window's login. Procedure execution templates CMP-006 (2026-12-05, [design](procedures.md)): after `EXEC`, a procedure expands to named arguments with typed, editable fields; the expanded calls run on SQL Server 2025. Automatic aliases CMP-007 (2026-12-05, [design](aliases.md)): tables chosen after `FROM`/`JOIN` inserted with an alias by configurable conventions, numbered on collision. Column picker CMP-009 (2026-12-05, [design](column-picker.md)): the columns at the caret, ticked from the keyboard, inserted in source and column order. Suggestion ranking CMP-011 (2026-12-05, [design](ranking.md)): tiers by scope and clause (the caret's own columns, then outer ones, then variables, aliases, objects, keywords), local usage history reorders within a tier, off by `ranking.json`.

Scope: provider abstraction + SQL Server/Azure SQL provider · connection-scoped catalogue with SQLite persistence · scope-graph binder · CMP-001–005, 013 · ANA-002 · SNP-001–004 · VS Code thin LSP client (development harness).

Timing rules:
- Every request carries the document version; stale-version results are discarded.
- `CancellationToken` chains from keystroke debounce through metadata fetch.
- Catalogue snapshots are immutable and swapped atomically.

**Exit gate:** acceptance scenario A at warm-cache p95 < 150 ms on the benchmark corpus; cold / local / remote reported separately.

### Phase 3 — First product surface

Branch selected by ADR-0005: **3a (accepted 2026-11-03)**; 3b moves to Phase 4.

- **3a SSMS adapter (SSMS 22+)** — thin VSIX + engine worker; HIS-001/002/004 ([SQL history](history.md), delivered; verification in SSMS open) and ENV-001/002 ([environment labels](environments.md), delivered in part; verification in SSMS open) within SSMS.
- **3b Standalone** — APP-001–007, 009 · HIS-001, 002, 004–007 · ENV-001/002. SQLite (WAL) history encrypted at rest; recovery via periodic durable snapshots; session restore never executes SQL.

**Exit gate:** two weeks of daily use as a primary SQL editor, with defects logged.

### Phase 4 — Credible SQL Prompt alternative

CMP P1 · FMT P1 + repository configuration · ANA P1 (ANA-004 [delivered](unused-declarations.md), ANA-006 [delivered](performance-rules.md)) + quick fixes ([delivered](quick-fixes.md)) + suppressions ([delivered](suppressions.md)) · REF-001–007 with REF-011/012 · NAV P1 · second surface.

### Phase 5 — Advanced

REF-008–010 · AI-* · APP-012 · organisation policy. AI is deliberately last: AI-011 (validate generated SQL) reuses parser, binder and rules; without a mature engine, §10 security requirements are unenforceable.

## Critical path

```text
Lexer/CST ──► Formatter ──► CLI ─────────────────────────────┐
    │                                                        │
    └──► Binder ◄── Metadata catalogue ◄── Provider/Auth     ├──► Phase 3 surface ──► Phase 4 ──► AI (P5)
              │                                              │
              └──► Completion / ANA-002 ──► LSP server ──────┘
                       ▲
     Dependency graph (sys.sql_expression_dependencies) ──► REF-008/010 (P5)
```

S1 ran in parallel with the lexer/CST → binder chain; S4 moves to Phase 4 with the standalone surface.

## Formal underpinnings

| Concern | Model | Consequence |
|---|---|---|
| Formatting | Wadler, *A Prettier Printer* — `Doc` algebra; formatter as an idempotent projection | Style profile → `Doc`; idempotence is a property test. |
| Name resolution | Scope graphs — Néron, Tolmach, Visser, Wachsmuth, *A Theory of Name Resolution* (ESOP 2015) | Logical processing order and correlated subqueries become explicit visibility edges. |
| Unused declarations | Liveness as a monotone dataflow problem on a powerset lattice; Kildall worklist over a CFG | Sound may-analysis; termination bounded by lattice height × CFG size. |
| Rename / split impact | Transitive closure on the dependency graph | Under-approximation (dynamic SQL, external consumers) — never "guaranteed safe". |
| Join suggestion | FK graph paths | Multiple candidates are surfaced, not chosen; multi-hop is k-shortest-paths. |

## Decisions

| Decision | Status | Record |
|---|---|---|
| Shared engine, thin host adapters, LSP as the host-independent API | Accepted | [ADR-0001](adr/0001-shared-engine-host-adapters.md) |
| Lossless error-tolerant CST; hybrid parser with ScriptDom oracle | Accepted | [ADR-0002](adr/0002-lossless-error-tolerant-cst.md) |
| Engine-first phasing | Accepted | [ADR-0003](adr/0003-engine-first-phasing.md) |
| Cross-platform engine/CLI, Windows-first UI | Accepted | [ADR-0004](adr/0004-platform-targets.md) |
| First product surface: **SSMS adapter first, SSMS 22+** | Accepted | [ADR-0005](adr/0005-first-product-surface.md) |
| SQL Companion completion replaces SSMS IntelliSense in query windows (default off until schema-aware) | Accepted | [ADR-0006](adr/0006-completion-replaces-ssms-intellisense.md) |
| Formatter changes whitespace and keyword casing only; every result is verified, refused on mismatch | Accepted | [ADR-0007](adr/0007-formatter-verify-or-refuse.md) |
| Distribution model (personal/OSS vs commercial) | Open | — |

## Assumptions

- Single developer or very small team; phases largely sequential.
- .NET 10 (LTS) for engine, server and CLI.
- T-SQL only through Phase 4; provider abstraction exists as an interface but is not exercised.
