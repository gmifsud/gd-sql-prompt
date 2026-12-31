# SSMS check for 0.26.0 – 0.33.0

One pass over everything built since 0.25.1 that has not been seen in SSMS: steps 30–41 of the
[checklist](../../spikes/S1.SsmsHost/README.md), without their repeated set-up. About 35 minutes. If time is short, parts 1–3
take about 15 and cover the most code.

**What it checks.** The engine's answers are already tested: every expected result below was produced by the engine on SQL
Server 2025, with these scripts. What only SSMS can show is the rest: drawing, menus, undo, windows, restarts. So a wrong
*count* here means that the extension and the engine disagree, not that a rule is wrong.

**How to report.** Note only what differs, by number: `all pass except 3.4: nothing selected`. Send
`%LOCALAPPDATA%\SqlCompanion\S1\s1-host.log` with it: it holds no server, database, login or object names and no query text.
The *S1 diagnostics* dialog does show server and database names, so copy from it only what you want to share.

## Prepare (5 minutes)

1. Close SSMS. Install `S1.SsmsHost-vsix` 0.33.0
   ([download](https://github.com/gmifsud/gd-sql-prompt/actions/runs/52916076208/artifacts/18310140744)).
2. Keep your settings, in PowerShell:

   ```powershell
   $settings = "$env:APPDATA\SqlCompanion"
   if ((Test-Path $settings) -and -not (Test-Path "$settings.before-check")) { Copy-Item $settings "$settings.before-check" -Recurse }
   ```

3. Start SSMS, connect to a **local or test** server, open [`setup.sql`](setup.sql) and press F5. It creates `SqlcCheck` and
   `SqlcCheckWin`, and stops without a change if either name is taken.
4. Set the completion mode to **Replace** (*Tools → SQL Companion: Cycle completion mode*).
5. *Tools → SQL Companion: S1 diagnostics*: version `0.33.0 (commit 3cc0c09)`, and the engine says *same build*.
   **If not, stop here:** an old engine is answering, and nothing below would mean anything.

## 1 · Findings (5 minutes; steps 35, 40, 41)

Open [`findings.sql`](findings.sql) on database **SqlcCheck** with the panel open (*Tools → SQL Companion: Analysis panel*). Do
not type.

| # | Do | Expect |
|---|---|---|
| 1.1 | Wait about 5 s | **9** findings. **6** means that the catalogue is not loaded: check *Schema catalogue* in *S1 diagnostics* |
| 1.2 | Look at panel and squiggles | Readable in your theme; the information marks are fainter than the warnings; line 14, `CAST(Placed AS date)`, has none |
| 1.3 | Click the `SQLC0601` row | The lower part gives the reason, and the message says which range to write |
| 1.4 | Add two empty lines at the top, then double-click `SQLC0303` | `= NULL` is selected and the caret is in the editor. The same with Enter |
| 1.5 | Choose **SqlcCheckWin** in the database list | **8**: `N'5'` goes, `5` stays (the two collations differ). Go back to **SqlcCheck**: 9 |
| 1.6 | *Rule severity…* on `SQLC0301` → *off* | Row and squiggle go at once. *All rules…* brings them back |

## 2 · While typing (3 minutes; steps 36, 37)

A **new** query window on SqlcCheck. The panel follows it.

| # | Do | Expect |
|---|---|---|
| 2.1 | Type `select count(* from sys.objects` | Red squiggle at `(`, `SQLC0101`. If SSMS adds the `)` for you, delete it. Add it again: both go |
| 2.2 | Type `select len('abc` | Only the open string is reported. Finish with `')`: nothing |
| 2.3 | Type `select count(*)) from sys.objects` | The second `)` has a red squiggle, `SQLC0102`. Delete it: it goes |

## 3 · Fixes and suppressions (7 minutes; steps 38, 39)

Back in `findings.sql`.

| # | Do | Expect |
|---|---|---|
| 3.1 | Select the first `SQLC0303` in the panel, *Fix* | Only that line changes, to `IS NULL`; the other one is now selected. Ctrl+Z brings it back |
| 3.2 | *Fix all* | Both `NULL` lines change, and nothing else: **7** left. **One** Ctrl+Z undoes both |
| 3.3 | Select `SQLC0201` | *Fix: Change to 'Customers'*. *Fix* corrects `Custmers` |
| 3.4 | Select only the line with `<> NULL` in the editor, *Tools → SQL Companion: Fix findings* | Only that line changes |
| 3.5 | Right-click `SQLC0301` → *Suppress here, with a reason* | A comment appears above `DELETE`, caret behind its colon; the comment itself is marked. Type `scratch data`: comment mark and finding go |
| 3.6 | Ctrl+Z until the comment is gone | It goes as a whole, and the finding is back |
| 3.7 | New window: `if 1 = 1 delete from dbo.Orders` on one line, suppress it, then format (Ctrl+K, Ctrl+Y) | The comment stands behind `delete`, and the finding stays suppressed after formatting |
| 3.8 | New window: `select Id from dbo.Orders where Shipped = null; waitfor delay '00:00:20';`, F5, and *Fix* while it runs | The panel says that the query window is read-only; the text is unchanged |

## 4 · Formatting (4 minutes; steps 33, 34)

| # | Do | Expect |
|---|---|---|
| 4.1 | Open [`format.sql`](format.sql), Ctrl+K, Ctrl+Y | [This text](#expected-format): `NOCOUNT`, `COUNT`, `int`, but `c.precision` as it was; `CASE … END` whole |
| 4.2 | Inside that `CASE`, after `WHEN`, type `s.` | Columns of `dbo.Orders` |
| 4.3 | Save `{ "casing": { "functions": "lower", "identifiers": "asDefined" } }` as `%APPDATA%\SqlCompanion\format.json`, wait 2 s, format `select COUNT(*), TITLE from DBO.orders group by TITLE` | `count(*)`, `Title`, `dbo.Orders` |
| 4.4 | Write `"functoins"` in that file, wait 2 s, format again | Formatting still works and changes no casing. Then delete the file |

## 5 · Windows (8 minutes; steps 30, 31, 32)

| # | Do | Expect |
|---|---|---|
| 5.1 | In `findings.sql` on SqlcCheck: *Tools → SQL Companion: Set environment*, *Only the database SqlcCheck*, test, *Save* | A coloured band along the top at once, with environment, server and database |
| 5.2 | Look at its **tab**. Move it, float it, close a neighbour | A strip in the same colour, always on the right tab. *No strip at all* is a possible result: say so |
| 5.3 | Choose **SqlcCheckWin** in the database list | The band goes within about a second. Go back: it returns |
| 5.4 | *Save As* `findings2.sql` in a temporary folder, on SqlcCheck, then choose **SqlcCheckWin** | Findings follow (one fewer), and `SELECT * FROM ` offers `OnlyInWin`: the renamed window is still followed |
| 5.5 | Open the original `findings.sql` beside it | Both windows have findings and completion |
| 5.6 | Put a stray `x` in `%APPDATA%\SqlCompanion\environments.json` | The band turns grey and names the line. Take it out: the colour returns |
| 5.7 | New window on SqlcCheck: type `select 'zebra one'`, wait 3 s, close **without saving**. *Tools → SQL Companion: SQL history*, search `zebra` | It is found |
| 5.8 | With a **SqlcCheckWin** window active, *Open in new query* | It opens in a **new** window; nothing runs, no other window changes; the status bar says `CHECK THE CONNECTION`, because it was recorded on SqlcCheck |

## 6 · Restarts (5 minutes; steps 29, 30, 35)

**Save your own work first:** 6.2 ends SSMS the hard way.

| # | Do | Expect |
|---|---|---|
| 6.1 | Task Manager → *Details* → end `sqlwc-lsp.exe` | SSMS stays open and responsive. Within about 10 s the findings are back, also after typing. *S1 diagnostics*: `restarts 1` |
| 6.2 | New window: type `select 'zebra two'`, wait 3 s, leave the analysis panel open, end `Ssms.exe` in Task Manager. Start SSMS | It starts normally. The history finds `zebra two` |
| 6.3 | Close SSMS normally with the panel open, start it again | The panel comes back and works |

## 7 · Your own scripts (as long as you like)

The most useful part: these scripts are the only ones nobody has tested. Open three or four long procedures of yours, connected,
and read the panel.

| # | Look for | Report |
|---|---|---|
| 7.1 | `SQLC0101`, `SQLC0102` on a script that runs | Always a bug |
| 7.2 | `SQLC0201`, `SQLC0202`, `SQLC0203` on a name that exists | Always a bug |
| 7.3 | Any other finding that is wrong, or right but not worth reading | Rule number and the *shape* of the code: `YEAR(col) = col of the same table`. No names, no code |
| 7.4 | Typing that lags, or marks that disturb | Rule number, and about how long the script is |

## Clean up

1. Close the windows on the two databases, then run [`cleanup.sql`](cleanup.sql). It removes those two and nothing else.
2. Close SSMS and restore your settings:

   ```powershell
   $settings = "$env:APPDATA\SqlCompanion"
   if (Test-Path "$settings.before-check") { Remove-Item $settings -Recurse; Rename-Item "$settings.before-check" "SqlCompanion" }
   ```

   Without a copy there were no settings before: delete `environments.json`, `rules.json` and `format.json` from that folder if
   the check left them there.

## Expected format

```sql
SET NOCOUNT ON;
SELECT c.precision, COUNT(*), CAST(1 AS int)
FROM sys.columns c
GROUP BY c.precision;
MERGE dbo.Orders AS t
USING dbo.Orders AS s
ON t.Id = s.Id
WHEN MATCHED THEN UPDATE
    SET Title = CASE WHEN s.Shipped IS NULL THEN N'open' ELSE s.Title END
WHEN NOT MATCHED THEN INSERT (Id, CustomerId, Placed, Code, Title)
    VALUES (s.Id, s.CustomerId, s.Placed, s.Code, s.Title);
```
