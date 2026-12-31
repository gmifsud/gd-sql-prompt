# Performance rules (ANA-006)

Spec ANA-006: *flag selected non-sargable expressions, conversion risks, and other explainable patterns.*

| Id | Default | Reports | Needs a connection |
|---|---|---|---|
| `SQLC0601` | Information | A condition on something calculated from a column: `YEAR(OrderDate) = 2026` | No; types and nullability make it more exact |
| `SQLC0602` | Information | `LIKE` with a pattern that starts with a wildcard: `'%abc'`, `'_bc'`, `'[^a]%'` | No |
| `SQLC0603` | Warning | A column that SQL Server converts to compare it: a `varchar` column with a number or `N'…'`, any number or date with `LIKE` | Yes: it needs the column's type |

Change a severity like that of [any other rule](query-risk.md#configuration), or [suppress](suppressions.md) one finding.

## What is claimed

An index is an ordered set, and a search in it answers one kind of question: which keys lie in this *range*? A condition can
be searched when it describes a range of the **column**. `YEAR(OrderDate) = 2026` describes a range of `YEAR(OrderDate)`. It
happens to be a range of `OrderDate` too, because `YEAR` is monotonic, but SQL Server does not work that out. So it reads all
*n* rows instead of descending the tree in *O(log n)*.

The rules do **not** claim that a query is slow. They do not know the size of the table or its indexes. On a small table,
or without an index on the column, nothing changes. Hence *information*. `SQLC0603` is a *warning* because it is often a
mistake with a second effect: `Code = 5` on a `varchar` column stops with an error at the first row whose text is no number.

## Measured, not assumed

Common lists of "non-sargable" expressions are partly wrong for current versions. Each form was put to SQL Server 2025 with
`FORCESEEK (index (column))`: the query compiles if the condition can be searched, and gives error 8622 if not.

| Searched all the same, so not reported | Not searched |
|---|---|
| `CAST(x AS date) = …` of `datetime`, `datetime2`, `smalldatetime` | The same of a `datetimeoffset` |
| `CAST(i AS bigint)`, one number type to another | `CAST(i AS varchar(10))` |
| `ISNULL(x, 0)` when `x` is `NOT NULL` | `ISNULL(x, 0)` when it is nullable; `COALESCE(x, 0)` always |
| `nvarchar` column = `'abc'`; `int` column = `'5'` | `varchar` column = `5`, a date or a `uniqueidentifier` |
| `varchar` column = `N'abc'` under a Windows collation (`Latin1_General_100_CI_AS`) | The same under a `SQL_` collation (`SQL_Latin1_General_CP1_CI_AS`) |

The last row is why the catalogue now keeps the name of the database's collation. The `SQL_` collations sort `varchar` and
`nvarchar` differently, so a range of one is not a range of the other.

The direction follows from *data type precedence*, a total order of the types: the side of lower precedence is converted.
Text is near the bottom. A text column therefore loses against almost everything, and an `int` column against almost nothing.

## `SQLC0601` reports only what can be written differently

| Condition | Advice |
|---|---|
| `YEAR(x) = n`, `DATEPART(year, x) = n` | A range from 1 January to before 1 January of the next year |
| `EOMONTH(x)`, `DATETRUNC(…, x)`, `FORMAT(x, 'yyyy-MM')`, `CONVERT(char(8), x, 112)`, `CAST(x AS date)` of a `datetimeoffset` | A range from the start of the period to before the start of the next |
| `DATEADD(day, 7, x) > y`, `x + 1 = y` | Move the calculation to the other side. For months: check the last days, since months differ in length. For `x * 2`: divide by `2.0`, since whole numbers are rounded |
| `DATEDIFF(day, x, y) < 7` | Compare `x` with a date calculated once. `DATEDIFF` counts boundaries, so check both ends |
| `ISNULL(x, c)`, `COALESCE(x, c)` | `x` itself, with `OR x IS NULL` if rows without a value should count |
| `UPPER(x)`, `LOWER(x)` where case is ignored; `RTRIM(x) = …` | `x` itself: the function changes nothing |
| `LEFT(x, 3) = 'abc'`, `SUBSTRING(x, 1, 3) = 'abc'`, `CHARINDEX('abc', x) = 1` | `x LIKE 'abc%'` |
| `CAST(x AS varchar(10))` of a number or `uniqueidentifier` | `x` itself |

`MONTH(x) = 2`, `ABS(x)`, `x % 2`, `x / 2`, `LEN(x)`, `LTRIM(x)`, `REPLACE(x, …)` and a user-defined function cannot be searched
either. They are not reported, because they have no equivalent without the calculation; the remedy is an indexed computed
column, which is a decision about the table and not about the query.

## Not reported

- Temp tables, table variables, derived tables, common table expressions and system views: rarely an index of yours.
- Conditions other than `WHERE` and `ON`: `HAVING`, `IF`, `CASE`, the select list, `WHEN MATCHED AND`.
- `NOT …`, `<>`, `NOT LIKE`, `NOT IN`: almost everything matches, however it is written.
- A calculation whose other side comes from the same row, such as `YEAR(a.x) = a.y`: there is no value to search for.
- `x + 0`, `x + ''`: written to keep an index out.
- `x + @y` when neither type is known: it may join two texts.
- `varchar(max)` and `nvarchar(max)`: they cannot be the key of an index.
- `LIKE @pattern`: what the variable holds is not known.

Without a connection, `ISNULL(x, 0)` is reported as *If 'x' can be NULL, …*, since that decides it.

## Limits

- A column with a collation of its own is taken to have the database's: `UPPER` and `N'…'` can be wrong for it.
- A user-defined type is not resolved to its base type, so `SQLC0603` says nothing about such a column.
- After `USE`, the types of the connected database are not used, as for [unresolved names](diagnostics.md).
- An indexed computed column with exactly the reported expression can be searched. The rule does not know of it: suppress it.

## Evidence (2026-12-31)

| Check | Result |
|---|---|
| Oracle, SQL Server 2025: 260 conditions under both kinds of collation, with the types known | 203 of 520 reported; 199 cannot be searched. The other 4 are `LIKE '%' + @p`: the plan shows a search, of the whole index: 20,000 of 20,000 rows read, like a scan |
| The same conditions, not reported | 215 can be searched; 102 cannot, and are passed over for the reasons above |
| Advice, SQL Server 2025 in CI: 25 conditions and their rewritten forms, under both kinds of collation | Reported form cannot be searched, advised form can, both find the same rows |
| 1,422 published scripts | 44 findings in 15 scripts: 8 calculations, 36 patterns |
| Conditions of the scripts that ScriptDom accepts which calculate on a column or start a pattern with a wildcard, but are not reported | 1,268. The 150 most frequent forms were read: temp tables, system views, negations and calculations without a better form |
| Deliberate breakage of 37 guards | Each fails at least one test |
| Cost | 0.3 ms per script on average, on the shared syntax tree; 97 ms for one of 2.2 MB |
| In SSMS | Not verified yet: step 41 of the [checklist](../spikes/S1.SsmsHost/README.md) |

## Next

- `x = COALESCE(@x, x)` and `@x IS NULL OR x = @x`: optional parameters, one plan for all of them.
- Indexes in the catalogue, to report only columns that have one.
- Quick fixes for the forms with one exact equivalent, such as `N'abc'` → `'abc'`.
