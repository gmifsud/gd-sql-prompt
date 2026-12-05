# Automatic aliases (CMP-007)

Spec CMP-007: *generate aliases using configurable conventions and collision handling*.

## Where

A table, view, synonym, CTE or temp table chosen from completion (Tab, Enter, double-click) is inserted with an alias
where SQL Server accepts one and the name is the last thing on its line:

| After | Example | Alias |
|---|---|---|
| `FROM` (not `DELETE FROM`), `JOIN` | `FROM Cust▌` | `Customers AS c` |
| `MERGE INTO`, `USING` | `MERGE INTO Cust▌` | `Customers AS c` |
| `DELETE FROM`, `INSERT INTO`, `UPDATE` targets | `INSERT INTO Cust▌` | none: SQL Server rejects one |
| text after the caret on the line | `FROM Cust▌ AS x`, `FROM Cust▌omers` | none: never a second alias |

Table-valued functions get none (the alias follows their arguments). Join suggestions (CMP-008) use the same
conventions for the joined table. A word-ending character (space, `.`, …) still closes the list without inserting.

## Conventions

`%APPDATA%\SqlCompanion\aliases.json` (`SQLCOMPANION_ALIASES` names another file), re-read when it changes; missing
means the defaults, a broken file is logged by file name only and the defaults are used.

```json
{
  "enabled": true,            // false: names only (join suggestions keep their alias)
  "style": "initials",        // "initials": OrderLines, order_lines, [Order Lines] → ol; "firstLetter": → o
  "useAs": true,              // Orders AS o, or Orders o
  "aliases": { "dbo.Customers": "cust", "OrderLines": "ol" },   // fixed, by schema.name or name
  "exclude": [ "dbo.Numbers" ]                                   // never aliased
}
```

| Rule | Why |
|---|---|
| A word starts at the first letter, after a non-alphanumeric character and at a lower-to-upper change; `ORDERS` is one word | PascalCase, snake_case, bracketed names with spaces and upper-case names all give short, predictable aliases |
| Lower case; bracketed when not a regular identifier | Matches the formatter's default |
| Collision: 2, 3, … appended while the alias is a name in scope (outer query blocks included) or a reserved word (`AuditSummary` → `as2`) | No shadowing in correlated subqueries; no keyword aliases. Fixed aliases are numbered the same way |
| Another statement's names are free, with or without a semicolon | Aliases are statement-scoped |

## Fixes made with this feature

The binder found a scope's ancestors by the scope's start offset; two statements without a semicolon meet at one
offset, so the earlier statement became an "outer scope" of the next — its aliases blocked new ones, and its columns
were offered in the next statement's completion. Ancestors are now found by containment of the whole span.

A partial word that is a keyword (`FROM Order▌`, `JOIN Group▌`) was read as the clause it opens (`ORDER BY`), so
no tables were offered. The resolver already re-parsed such a word as an identifier when it opened a *statement*
(`SELECT @Id = Use▌`); it now does so when it opens a *clause* too, still only where an operand is expected, so
`SELECT|*` and `a IN|(1, 2)` keep their meaning. The re-parse costs one parse on the keystroke where the word equals
the keyword: median resolve 37 ms instead of 21.5 ms on a 5,000-line script.

## Tests

| Suite | Checks |
|---|---|
| `AliasTests` | Each site and non-site, partial words, qualified and other-schema names, collisions (scope, outer block, other statements, `UNION`), reserved words, TVFs, CTEs and temp tables, every setting, join suggestions, stems, the settings file (comments, brackets, reload, broken file) |
| `SchemaCompletionTests` | A previous statement without a semicolon is not an outer scope |
| `CompletionContextTests` | `Order▌`/`Group▌` as partial words after `FROM`, `JOIN`, `WHERE`, `SELECT`, `GROUP BY` resolve to the clause they are typed in |
| `CatalogueTests` (LSP) | The alias reaches the client as plain insert text |

## Known limits

| Limit | Plan |
|---|---|
| Comma-separated `FROM a, b` gets no alias for `b` | Add the comma site if asked |
| No settings UI | The JSON file; an SSMS options page with CMP-015 |
