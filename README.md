# SQL Workbench Companion

A T-SQL developer productivity platform — schema-aware completion, formatting, analysis, refactoring and snippets — built as one shared engine behind multiple surfaces (LSP editors, SSMS, standalone app, CLI).

- Specification: [docs/spec.md](docs/spec.md)
- Roadmap and phase gates: [docs/roadmap.md](docs/roadmap.md)
- Architecture decisions: [docs/adr/](docs/adr)
- Parity tracking: [docs/traceability-matrix.md](docs/traceability-matrix.md)

## Status: Phase 0 (spikes and foundations)

| Area | State |
|---|---|
| Lossless, error-tolerant lexer | Implemented; round-trip invariant property-tested |
| Tolerant parser (CST) | Implemented for the high-traffic subset; spike S2 passed ([report](docs/spikes/S2-parser-recovery.md)) |
| Completion context resolver + binder | Clause and in-scope sources at a caret; scope-graph binder for derived tables, CTEs, table variables, temp tables, correlated subqueries ([binder](docs/binder.md)) |
| Engine service contracts | Defined (`IDiagnosticService`, `IFormattingService`, `ICompletionService`) |
| LSP server (stdio) | initialise / sync / diagnostics / completion / formatting / shutdown |
| CLI | `lex`, `analyze`, `format` |
| Formatter | v0.1: clause layout, lists, predicates, CASE, control flow; casing of keywords, functions, types and names; 4 profiles; verify-or-refuse ([design](docs/formatter.md)) |
| Analysis | Syntax, unresolved names, query risk, unused variables and parameters ([design](docs/unused-declarations.md)), conditions that no index can search ([design](docs/performance-rules.md)); severities per project and personal ([rules](docs/query-risk.md)); panel in SSMS ([design](docs/analysis-panel.md)); SARIF for CI ([design](docs/sarif.md)); suppressions with a reason ([design](docs/suppressions.md)); quick fixes ([design](docs/quick-fixes.md)) |
| Completion | Keywords, variables, and — with a connection — schemas, tables, views, routines and in-scope columns ([metadata](docs/metadata.md)) |
| Metadata | SQL Server provider + connection-scoped catalogue cache; integration-tested on SQL Server 2025 ([design](docs/metadata.md)) |
| Spike S1 (SSMS) | **Complete** — clean on SSMS 22; first surface is the SSMS adapter, SSMS 22+; 0.26.0 – 0.33.0 await one [combined check](docs/ssms-check/README.md) ([evidence](docs/spikes/S1-ssms-host.md), [ADR-0005](docs/adr/0005-first-product-surface.md)) |
| Spike S2 (parser) | Complete — target met |
| Spike S3 (metadata) | Answered and confirmed on Windows: composite staleness token, spec-scale load 1.1 s cold ([report](docs/spikes/S3-metadata.md)); remote run pending |
| Spike S4 (standalone UI) | Deferred to Phase 4 (ADR-0005) |
| Spike S5 (auth) | Not started |

## Layout

```text
src/
  SqlCompanion.Engine.Abstractions   text spans, line mapping, diagnostics, service contracts
  SqlCompanion.Engine.Syntax         lexer, tolerant parser, lossless CST
  SqlCompanion.Engine.Binding        completion context resolver, completion
  SqlCompanion.Engine.Formatting     formatter: Doc algebra, layout, verify-or-refuse
  SqlCompanion.Engine.Analysis       diagnostics and rules
  SqlCompanion.Engine.Metadata       catalogue snapshot, provider contract, catalogue cache
  SqlCompanion.Metadata.SqlServer    SQL Server / Azure SQL catalogue provider
  SqlCompanion.Server.Lsp            sqlwc-lsp — Language Server over stdio
  SqlCompanion.Cli                   sqlwc — command-line tools
tests/
  Corpus/                            byte-exact SQL fixtures shared by tests and benchmarks
  SqlCompanion.Engine.Tests
  SqlCompanion.Server.Lsp.Tests      end-to-end LSP over in-memory streams
  SqlCompanion.Metadata.Tests        catalogue cache; SQL Server provider (set SQLCOMPANION_TEST_SQL to run against a server)
bench/
  SqlCompanion.Benchmarks            BenchmarkDotNet
spikes/
  S2.ParserRecovery                  parser-recovery harness (ScriptDom oracle)
  S3.Metadata                        catalogue load and staleness-probe harness (SQL Server)
  S1.SsmsHost                        SSMS 22 extension prototype (VSIX, built on Windows CI)
tools/
  fetch-corpus.sh                    pinned external T-SQL corpus for spikes
```

## Build and test

Requires the .NET 10 SDK.

```bash
dotnet build -c Release
dotnet test -c Release
```

Tests run on Microsoft.Testing.Platform (opted in via `global.json`).

## Tools

```bash
# Token stream with trivia
dotnet run --project src/SqlCompanion.Cli -- lex tests/Corpus/lexical/literals.sql

# Diagnostics in MSBuild canonical format. Accepts files, directories (recursive *.sql)
# and glob patterns; wildcards are expanded by sqlwc itself, so they work in cmd/PowerShell too.
dotnet run --project src/SqlCompanion.Cli -- analyze tests/Corpus/incomplete/*.sql
dotnet run --project src/SqlCompanion.Cli -- analyze "D:\scripts\**\*.sql"
dotnet run --project src/SqlCompanion.Cli -- analyze D:\scripts
# Rule severities come from the nearest sqlcompanion.json above each script, or one file for all (docs/query-risk.md)
dotnet run --project src/SqlCompanion.Cli -- analyze --config rules.json D:\scripts
# Also as SARIF 2.1.0 for code scanning; run it from the root of the repository (docs/sarif.md)
dotnet run --project src/SqlCompanion.Cli -- analyze --sarif sqlwc.sarif sql

# Format: print to stdout, or check / rewrite in place (encoding and BOM preserved)
dotnet run --project src/SqlCompanion.Cli -- format query.sql
dotnet run --project src/SqlCompanion.Cli -- format --check "D:\scripts\**\*.sql"
dotnet run --project src/SqlCompanion.Cli -- format --write --style leading-commas D:\scripts

# Benchmarks
dotnet run -c Release --project bench/SqlCompanion.Benchmarks -- --filter '*'

# Spike S2 harness (fetches ~1,400 public scripts at pinned commits)
tools/fetch-corpus.sh
dotnet run -c Release --project spikes/S2.ParserRecovery -- tests/Corpus/external artifacts/s2

# Your own scripts; --placeholders lets ScriptDom check templated SQL ({name}, $(name), <name, type, default>)
dotnet run -c Release --project spikes/S2.ParserRecovery -- D:\my-scripts artifacts/s2-local --placeholders

# Spike S3 harness (SQL Server). --all creates and drops scratch databases: local instances only
dotnet run -c Release --project spikes/S3.Metadata -- --server "(local)\SQL2025" --trust-server-certificate --all
```

`sqlwc` exit codes: `0` success · `1` SQL errors reported (`analyze`) or files need formatting (`format --check`) · `2` invalid input (a path or pattern matched no file, a file could not be read, the SARIF log could not be written, or a rule configuration has a mistake in it) · `3` the formatter's safety check left a file unchanged (a formatter bug; please report it).

The language server (`sqlwc-lsp`) speaks LSP over stdio and can be attached to any LSP client.
