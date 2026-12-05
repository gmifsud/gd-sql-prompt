# Function assistance (CMP-005)

Spec CMP-005: *show function signatures, argument positions, and available descriptions*. Inside a call, a tip shows the
function's signature with the argument being typed in bold, the function's description and the argument's.

## What is shown

| Caret | Tip | Active argument |
|---|---|---|
| `DATEADD(day, ▌` | `DATEADD(datepart, number, date) → type of date` | `number`: counted by top-level commas |
| `CAST(x AS ▌` | `CAST(expression AS data_type) → data_type` | `data_type`: `AS` and `USING` separate the arguments of `CAST`, `TRY_CAST`, `PARSE`, `TRY_PARSE` |
| `ROUND(x, 2, ▌` | both overloads, the three-argument one selected | the first overload with enough parameters; a variadic one (`CONCAT(value1, value2, …)`) keeps `…` active |
| `dbo.Twice(▌` | `dbo.Twice(@x int) → bigint` | catalogue scalar and table-valued functions, with parameter types and return type |
| `EXEC dbo.GetCustomer 42, ▌` | `dbo.GetCustomer @Id int, @Name nvarchar(100) OUTPUT, @Flag bit` | positional by commas; `@Flag = ▌` selects `@Flag` |

The innermost unclosed call wins: in `LEFT(UPPER(▌` the tip is `UPPER`'s; in `LEFT(UPPER(Name), ▌` it is `LEFT`'s.
Grouping parentheses (`(a + b)`, `IN (…)`, a type's `decimal(10, 2)`) are stepped out of. No tip inside strings or
comments, after the closing parenthesis, for tables, unknown names, or past an earlier statement (a semicolon, or a
statement keyword such as `SELECT` between the call and the caret; `CASE … END` is fine).

## Sources

| Names | Source | Notes |
|---|---|---|
| Built-in functions | `BuiltInFunctions.json`, embedded in the engine: 131 functions in 10 categories (string, date and time, conversion, logical, mathematical, aggregate, ranking and window, JSON, metadata, error handling) | Optional arguments are separate overloads. One-part names only, so `dbo.LEFT` is a user function |
| User functions | The catalogue's `Parameters` and `ReturnType` for the window's connection | Schema-qualified or one-part (default schema); quoted names fine |
| Procedures | The catalogue, after `EXEC`/`EXECUTE`, also `EXEC @rc = …` | Shown once past the name; more arguments than parameters closes the tip |

The locator works on tokens, scanning back from the caret (at most 4,000 tokens), so it works on incomplete code and
does not depend on the parse tree's recovery.

## Protocol and SSMS

- LSP `textDocument/signatureHelp`, advertised with trigger characters `(` and `,`, retrigger on space. Parameter labels
  are `[start, end)` offsets into the signature's label. Null outside a call.
- SSMS (VSIX 0.17.0, Replace mode only, where SSMS's own parameter info is off with its IntelliSense): the editor's
  signature-help broker. Typing `(` or `,`, or a space on an `EXEC` line, asks the engine; while the tip is open every
  keystroke and Backspace refresh it, so `)` closes it. Ctrl+Shift+Space (Edit.ParameterInfo) asks explicitly. Only the
  latest answer per window is applied. The log records the first tip shown, with its overload count only.

## Evidence

| Check | Result |
|---|---|
| Engine (`SignatureHelpTests`) | 33 cases: built-ins, separators, overloads, variadic, nesting, grouping, `CASE … END`, catalogue functions, procedures by position and by name, and 13 places with no tip. The catalogue's parameter offsets all fall inside their labels |
| LSP | Capability advertised; offsets and null over JSON-RPC |
| Engine client (net48) | Pending edits flushed before the request; offsets parsed |
| Latency (4,000-line script, Release) | p50 1.7 ms, p95 5.4 ms on a parsed version: a binary search over the lexer's tokens, no tree walk |
| SSMS | Compiles against the VS 17.14 SDK; behaviour in SSMS 22 is the developer machine's check |

## Not yet

- Descriptions for user routines (extended properties) and parameter defaults' values.
- Overloads chosen by argument types (only by count).
- CMP-006 procedure execution templates (insert all parameters).
