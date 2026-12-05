# Procedure execution templates (CMP-006)

Spec CMP-006: *suggest procedure names and generate parameter placeholders*. Names after `EXEC` were already offered
(CMP-002); this adds the placeholders.

## Gesture

| Where | Gesture | Result |
|---|---|---|
| SSMS, Replace mode | After `EXEC` / `EXECUTE`, choose a procedure with **Tab**, **Enter** or a double-click | the name and its parameters, expanded by SSMS's own snippet engine: each value is a field, Tab moves between them |
| LSP | completion item of kind *Method* with `insertTextFormat` 2 | the same template in the LSP snippet syntax |

A word-ending character (space, `(`, …) still closes the list without inserting, as for every item; the template comes
only with an explicit commit. Signature help (CMP-005) keeps working on the expanded call.

## Output

```sql
EXEC dbo.Get|              →    EXEC dbo.GetOrders
                                    @CustomerId = NULL, -- int
                                    @Since = NULL, -- date
                                    @Total = @Total OUTPUT -- money
```

| Rule | Why |
|---|---|
| Named arguments in declaration order, one per line, types in a trailing comment | Named arguments survive a change of parameter order; the type is what the user needs to fill the field |
| Every parameter is listed; the placeholder is `NULL` | SQL Server reports defaults only for CLR routines (`HasDefault` is false for T-SQL), so an omitted parameter could be a required one. `NULL` is a placeholder, not a default |
| An `OUTPUT` parameter is bound to a variable of its own name, `@Total = @Total OUTPUT` | An output parameter needs a variable; declaring it is left to the user |
| The template starts with the label as inserted without one (`GetOrders`, `sales.[Close Day]`, after `Db.dbo.` just the name) | Committing replaces exactly the typed word, as before |
| No template: the procedure has no parameters; the catalogue has only object names so far; anything but white space follows the caret on its line | Never a template that is wrong or incomplete, never duplicated arguments (`EXEC Get|Orders @CustomerId = 1`) |
| Snippet syntax characters in names (`$`, `}`, `\`) are escaped | The expanded text is the name as written |

## Tests

| Suite | Checks |
|---|---|
| `ProcedureTemplateTests` | Template text and order, OUTPUT binding, preview equals the template's plain expansion, qualified and unqualified labels, no template without parameters, mid-line or before a loaded catalogue, escaping |
| `CatalogueTests` (LSP) | The item reaches the client as kind Method with snippet format |
| `ProcedureTemplateSqlTests` (SQL Server 2025) | The expanded template of a procedure with an optional, a table-valued and an OUTPUT parameter, and of a bracketed name, runs; a table-valued parameter's `NULL` is the one placeholder that must be replaced before running |

## Known limits

| Limit | Plan |
|---|---|
| A table-valued parameter's placeholder is `NULL`, which SQL Server rejects | Bind it to a variable of the table type, as for OUTPUT, once the catalogue marks `READONLY` table types |
| Defaults of T-SQL parameters are unknown, so optional parameters are listed too | Parse `sys.sql_modules.definition` (metadata known limit) |
| Typing the full name followed by a space gives no template | A Tab gesture after `EXEC name`, as for wildcards, if users ask |
