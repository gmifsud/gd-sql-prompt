# Unused variables and parameters (ANA-004)

Spec ANA-004: *identify unused variables and parameters.*

| Id | Default | Reports |
|---|---|---|
| `SQLC0501` | Information | A variable that nothing in its batch refers to |
| `SQLC0502` | Information | A parameter that the body of its procedure or function does not refer to |
| `SQLC0503` | Information | A variable or parameter that is only ever assigned |

They need no connection, so they work in the editor and in `sqlwc analyze`. The default is *information*: the script does what
it did before, and a variable is unused for as long as it takes to write the next line. Change it like
[any other rule](query-risk.md#configuration), or [suppress](suppressions.md) one finding. A comment above `CREATE PROCEDURE`
covers all parameters of that procedure, and none of the variables inside.

## Why no control flow is needed

In most languages this is a data-flow question. In T-SQL, a variable lives from its declaration to the end of its **batch**,
whatever `BEGIN … END` it is declared in, and a procedure or function is alone in its batch. Dynamic SQL cannot see it. So the
batch is a closed world, and "no reference in the batch" is exact, not an estimate.

`SQLC0503` is the flow-insensitive form of a dead store: *no* assignment is ever read. An assignment that a later one
overwrites before anything reads it would need liveness analysis, and is not reported.

## What is not a use

| Text | `@a` is |
|---|---|
| `EXEC dbo.p @a = @b` | A parameter of `dbo.p`; only `@b` is read |
| `EXEC @a = dbo.p` | Assigned |
| `SET @a = 1`, `SET @a += 1`, `SELECT @a = x`, `UPDATE t SET @a = x = 1` | Assigned |
| `N'SELECT @a'`, `-- @a` | Text |
| `PRINT @a` after `GO` | Another batch's variable |

Everything else counts as a read, also where that is generous: `SET @a = @a + 1`, `FETCH … INTO @a` and `@a OUTPUT` (a variable
is required there), `INSERT INTO @t EXEC …`, and `sql:variable("@a")` inside the text of an XML method. Names are compared
whatever the case.

## Not reported

- An `OUTPUT` parameter that is assigned: the caller reads it. One that is never mentioned is reported.
- The `@t` of `RETURNS @t TABLE (…)`.
- Parameters of a CLR module (`AS EXTERNAL NAME`), and of one that has no body yet.
- Placeholders of an SSMS template: `<@param1, sysname, @p1>`.
- Anything in a batch with SQLCMD's `:r`: the uses may be in the other file.
- Anything in a script with an unclosed quote or comment: it turns uses into text.

There is no [quick fix](quick-fixes.md) yet. A variable may be left over, or the statement that should use it may be missing;
removing a parameter breaks the calls that pass it.

## Parser corrections

Two forms of header hid the whole body of a module from every rule, from completion and from the formatter:

- a function without the optional `AS`: `RETURNS int BEGIN …`, `RETURNS TABLE RETURN SELECT …`;
- a system function as the last default: `@server sysname = @@SERVERNAME AS …`, whose `AS` was read as that of `@p AS int`.

## Evidence (2026-12-30)

| Check | Result |
|---|---|
| 1,422 published scripts | 311 findings in 107 scripts: 123 variables, 77 parameters, 111 values that nothing reads |
| Same rules written against ScriptDom's full syntax tree, on the 1,037 scripts it accepts (8,576 declarations) | 289 findings each, the same ones |
| SQL Server 2025, corpus: rename only the declaration, compile the batch | 166 unused variables and parameters: 157 still compile, and 9 in batches with other errors get no new one about the variable. All 1,806 others sampled, in batches without other errors: *must declare the variable* |
| SQL Server 2025 in CI | 15 batches, reported exactly when the renaming breaks nothing |
| The suppression comment from the panel, for 242 of the findings | Each removes its finding |
| Formatter on the same scripts, before and after the parser corrections | Same output |
| Deliberate breakage of 27 guards | Each fails at least one test |
| Cost | 0.3 ms per script on average, on the shared syntax tree |
| In SSMS | Not verified yet: step 40 of the [checklist](../spikes/S1.SsmsHost/README.md) |

## Next

- *Remove this declaration* as a quick fix, one at a time.
- Values that are overwritten before anything reads them.
