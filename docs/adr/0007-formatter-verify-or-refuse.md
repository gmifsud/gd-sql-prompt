# ADR-0007: The formatter verifies every result and refuses rather than risk a change of meaning

- Status: Accepted
- Date: 2026-11-04
- Amended: 2026-12-28 (casing by position, FMT-002)
- Evidence: [formatter design note](../formatter.md); 1,432-file corpus run (0 refusals, idempotent)

## Context

A formatter that occasionally changes what a script does is worse than none: users run formatted SQL against
production databases. T-SQL makes this easy to get wrong — `GO` is a batch separator only when alone on a line,
removing a space can merge tokens (`1 .5`), and comments, string literals and quoted identifiers can span lines.
The parser is error-tolerant (ADR-0002), so a layout engine also meets half-typed and unparsed code.

## Decision

1. **Whitespace and the case of words only.** The formatter never inserts, removes or reorders tokens; comments keep
   their order and exact text; literals and comments keep their own line breaks.
2. **Verify or refuse.** Every result is re-parsed and compared with the input: same tokens (each exactly
   the text the casing policies intended for it, which differs from the input by case at most), same comments, same statement and batch boundaries. A result that fails is discarded and
   the document is returned unchanged with the reason — in the service, the LSP and the CLI (exit code 3).
3. **Unknown means untouched.** Statements the parser holds as opaque or simple (DDL, `EXEC`, `PRINT`, …) or that
   carry a syntax diagnostic keep their original whitespace; only casing is applied to them. The same holds for a word: without a certain role it keeps its case.
4. **Edits, not documents.** Hosts receive one edit per changed whitespace run or re-cased word, owned by the
   following token or comment. Range formatting keeps only edits owned by tokens on the selected lines.

## Consequences

- Correctness does not depend on the layout rules being bug-free: a layout bug costs a refusal, not a corrupted
  script. The corpus run is the regression signal (refusals must stay at zero).
- Verification doubles parse cost; at 5,000 lines the whole format still takes ≈ 65 ms (budget 2 s).
- DDL and other preserved statements are not reflowed until the parser models them (Phase 1 continuation).
- Verification cannot tell a wrongly classified word from a right one: both are intended. That rests on
  `WordClassifier` and on `CasingSqlTests`, where a case-sensitive SQL Server is the judge.
- Upper or lower case for identifiers is not offered: it changes result-set column names.
