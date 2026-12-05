# Join suggestions (CMP-008)

Spec CMP-008: *suggest join conditions from foreign keys and explicitly configured relationships*. Acceptance
scenario B: after `JOIN dbo.Customers AS c`, propose `ON c.CustomerId = o.CustomerId`; *when several relationships
exist, present alternatives rather than silently selecting one*.

## Where suggestions appear

| Caret | Offered | Example |
|---|---|---|
| After a joined table, no `ON` yet, also on the next line (scenario B) | `ON` + condition | `ON c.Id = o.CustomerId` |
| Right after `ON`, or typing its first word | the condition | `c.Id = o.CustomerId` |
| Right after `JOIN` (any join type) | related tables, inserted with alias and condition | `Orders` → `Orders AS o ON o.CustomerId = c.Id` |

The new table comes first in each condition. A multi-column key is joined with `AND`, and each relationship between
the pair is its own item: two foreign keys from `Orders` to `Customers` (`CustomerId`, `ShipToCustomerId`) give two
alternatives. Tables joined nearest before the new one come first. Either direction counts: a key from the new table to
an earlier one, or from an earlier one to the new table; a self-reference gives both. Names are bracketed when needed
(`[LineNo]` is reserved). In SSMS the items rank first, with a link icon.

Suggestions use the join's own query block, not the caret's completion context: after a complete table reference, a new
line could start a new statement, so the context resolver has no scope there, but scenario B puts the caret exactly
there.

## Aliases (CMP-007 basics)

A generated alias is the capitals of a PascalCase name (`OrderLines` → `ol`) or the initials of a `snake_case` one,
lower-cased, else the first letter; a number is appended while it collides with a name in the scope or a reserved word
(`AuditSummary` → `as2`).

## Configured relationships

Joins the database does not declare come from `%APPDATA%\SqlCompanion\relationships.json`
(`SQLCOMPANION_RELATIONSHIPS` names another file), re-read when it changes:

```json
{
  "relationships": [
    { "database": "Shop", "from": "dbo.Legacy", "fromColumns": ["CustomerRef"],
      "to": "dbo.Customers", "toColumns": ["Id"], "name": "legacy customer" }
  ]
}
```

`server` and `database` are optional filters; names resolve like one- or two-part names in a query. An entry whose
objects are missing or whose column counts differ is ignored; a broken file is logged by name and ignored.

## Evidence (2026-12-05)

| Check | Result |
|---|---|
| Scenario B, from the acceptance corpus file | `ON c.CustomerId = o.CustomerId` |
| Alternatives, self-reference, two-column key, unaliased tables, reserved column names, nearest table first, `LEFT OUTER JOIN`, a word being typed after `ON` | 19 tests |
| Nothing offered | after a started condition, in `WHERE`, for unknown tables, without a relationship |
| Configured relationships | Used like foreign keys; database filter respected |
| LSP | Join items arrive as kind 18 with their clause as insert text |
| Cost | 5,000-line script, completion after `JOIN`: p50 20 ms, p95 30 ms (budget 150 ms). The join site and source names come from whole-document scans; caching them per syntax tree is the next optimisation if needed |

## Next

- Name-based relationships (`Orders.CustomerId` ↔ `Customers.Id` without a key), as an opt-in.
- Derived tables and CTEs as join partners (their columns are known to the binder; keys are not).
- Configurable alias conventions (CMP-007).
