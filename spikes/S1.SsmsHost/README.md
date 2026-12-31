# Spike S1 — SSMS host (throwaway)

Prototype for the [S1 protocol](../../docs/spikes/S1-ssms-host.md). **Not for production use.**

| Step | Version | What it does |
|---|---|---|
| 1 | 0.1.0 | Loads into SSMS 22 (SSMS 21 dropped by ADR-0005), logs host facts and editor content types, adds **Tools → SQL Companion: S1 diagnostics** |
| 2 | 0.2.0 | Runs the engine (`sqlwc-lsp`, .NET 10) **out of process** and shows its diagnostics as squiggles in query windows; restarts it if it dies |
| 33 | 0.27.2 | **`CASE` inside `MERGE`**: a `CASE` in `ON`, `WHEN … AND` or `UPDATE SET` was cut off at its own `WHEN` or `THEN`, which scrambled the formatting and lost the clauses after it, completion included. To check in SSMS: (1) format a `MERGE` with a `CASE` in `UPDATE SET`; (2) complete `s.` inside that `CASE`; (3) type a `CASE` without its `END` above `WHEN NOT MATCHED`: completion in the clause below still works |
| 34 | 0.28.0 | **Casing** (FMT-002): *Format SQL* now also cases functions (upper), data types (lower) and words that are syntax only where they stand (`NOCOUNT`, `TRY`, `MATCHED`, `OUTPUT`, `GO`); columns with such names keep their case. Settings in `%APPDATA%\SqlCompanion\format.json` ([casing](../../docs/formatter.md#casing-fmt-002)). To check in SSMS: (1) format `set nocount on; select count(*), cast(1 as INT) from sys.objects`: `NOCOUNT`, `COUNT`, `int`; (2) `select c.precision from sys.columns c` keeps `precision`; (3) save `{ "casing": { "functions": "lower", "identifiers": "asDefined" } }` as `format.json`, wait 2 s, and format a query on one of your tables with its names in the wrong case: they take the database's spelling and functions turn lower; (4) misspell `functions` in the file: formatting still works and re-cases nothing |
| 35 | 0.29.0 | **Analysis panel** (ANA-010): **Tools → SQL Companion: Analysis panel**, a dockable list of the active query window's findings with reasons and rule settings ([design](../../docs/analysis-panel.md)). To check in SSMS: (1) open it: it docks and is readable in your theme; type `delete from dbo.T` and `select 1 where 1 = null`: two warnings, each with a reason; (2) add lines above, then double-click a finding: the right text is selected and the caret is in the editor; the same with Enter; (3) switch between two query windows: the list follows; close the last: it says so; (4) *Rule severity…* → *off*: finding and squiggle go at once, also in other windows; *All rules…* brings them back; (5) restart SSMS with the panel open: it comes back; (6) open a saved script that names a missing table, connected, and do not type: the warning appears once the catalogue is loaded |
| 36 | 0.29.1 | **A missing `)` is reported** (ANA-001, [design](../../docs/diagnostics.md#syntax-errors-ana-001)): it was recognised but never shown. To check in SSMS: (1) type `select count(* from sys.objects`: the `(` gets a red squiggle and the panel lists `SQLC0101`; add the `)`: both go; (2) type `select len('abc`: only the open string is reported, and nothing once `')` is there; (3) open a few of your own long procedures: no `SQLC0101` on a script that runs |
| 37 | 0.29.2 | **A `)` too many is reported** (`SQLC0102`, [design](../../docs/diagnostics.md#syntax-errors-ana-001)). To check in SSMS: (1) `select count(*)) from sys.objects`: the second `)` gets a red squiggle and the panel lists it; delete it: both go; (2) type `count(` and then `)` with SSMS closing brackets for you: no error is left behind |
| 38 | 0.30.0 | **Suppressions** (ANA-008): accept one finding with a comment and a reason, `-- sqlwc-ignore SQLC0301: reason`, or a rule for some of a project's scripts in its `sqlcompanion.json` ([design](../../docs/suppressions.md)). To check in SSMS: (1) type `delete from dbo.T` below another statement; in the analysis panel, right-click the finding → *Suppress here, with a reason*: a comment appears above the statement with the caret behind its colon, and is itself marked until there is a reason; type one: squiggle and finding go; (2) Ctrl+Z after inserting takes the whole comment away; (3) the same for `if 1 = 1 delete from dbo.T` on one line: the comment goes behind `delete`; (4) format the query: the finding stays suppressed; (5) a second `delete from dbo.U` is still reported |
| 39 | 0.31.0 | **Quick fixes** (ANA-009): `= NULL` becomes `IS NULL`, a misspelt table or column gets the nearest known name, an extra `)` can be removed ([design](../../docs/quick-fixes.md)). To check in SSMS: (1) type `select 1 where @a = null` twice; in the analysis panel, select one and press *Fix*: only that one changes, and the selection moves to the other; Ctrl+Z brings it back; (2) *Fix all*: both change, one Ctrl+Z undoes both; (3) connected, misspell a table: the panel's lower part says *Fix: Change to …*; *Fix* corrects it, *Fix all* leaves it alone; (4) select one of two statements with `= null`, then **Tools → SQL Companion: Fix findings**: only the selected one changes; (5) while a query runs, *Fix*: the panel says why nothing changed |
| 40 | 0.32.0 | **Unused variables and parameters** (ANA-004, [design](../../docs/unused-declarations.md)), as information: also a value that nothing reads. No connection needed. To check in SSMS: (1) type `declare @a int, @b int; print @b;`: only `@a` gets a faint mark, and the analysis panel lists `SQLC0501`; (2) add `exec dbo.p @a = 1;`: `@a` stays marked, because that is the parameter of `dbo.p`; add `print @a;`: the mark goes; (3) script one of your own procedures: `SQLC0502` for each parameter that its body ignores; (4) `declare @rc int; exec @rc = sys.sp_who;` gives `SQLC0503`; (5) if the marks disturb you while typing, set the rule to `off` with *Rule severity…* |
| 41 | 0.33.0 | **Performance rules** (ANA-006, [design](../../docs/performance-rules.md)): conditions that no index can search. To check in SSMS: (1) type `select 1 from dbo.T where year(OrderDate) = 2026` with a table and date column of yours: `year(OrderDate)` gets a faint mark, and the analysis panel says which range to write instead; write it: the mark goes; (2) `cast(OrderDate as date) = '20260101'` gets none, because SQL Server does search that; (3) `where Name like '%x'`: the pattern is marked; (4) connected, compare a `varchar` column with a number, `where Code = 5`: a warning, `SQLC0603`, on the number; disconnect: it goes; (5) the same column with `N'x'`: a warning only if the database's collation starts with `SQL_` (`select databasepropertyex(db_name(), 'Collation')`) |
| 32 | 0.27.1 | **Save As**: a query window saved under another name kept its old one inside the extension, so completion never saw a later *Change Connection*, history filed edits under the old name, and SSMS IntelliSense was not restored on leaving Replace. The window is now known by its new name everywhere. To check in SSMS: (1) *Save As*, then *Change Connection* or switch the database, then complete after `FROM `: objects of the new connection; (2) squiggles and the environment band still work in that window; (3) open the original file again beside it: both windows complete |
| 31 | 0.27.0 | **Environment labels** (ENV-001, ENV-002): **Tools → SQL Companion: Set environment** labels the active window's server or database as development, test, staging, production or a name of your own. Its query windows then show a coloured band with environment, server and database, and a strip on the tab. To check in SSMS: (1) label a server: the band appears at once, in every window on it as you activate them; (2) switch the database, and use *Change Connection* to an unlabelled server: the band follows within about a second; (3) look at the **tab**: is there a coloured strip, and does it stay on the right tab after reordering, closing and floating tabs? Diagnostics says what was found under *Environment labels*; (4) break `%APPDATA%\SqlCompanion\environments.json`: the band turns grey and names the line; (5) *Save As*, then *Change Connection*: the band still follows. Also fixed: an engine exit at the moment its connection closed could lock the engine client for good, and SSMS with it ([details](../../docs/environments.md)) |
| 30 | 0.26.0 | **SQL history** (HIS-001, HIS-002, HIS-004): every query window is recorded two seconds after you stop typing and when it closes, encrypted, on this machine only. **Tools → SQL Companion: SQL history** searches it (words, `"exact words"`, `server:`, `db:`, `file:`, `after:7d`, `before:today`) and opens a version in a new query window without running it. To check in SSMS: (1) type in a new query, close it without saving, find it and open it; (2) the text lands in a **new** window and existing ones are unchanged; (3) end SSMS in Task Manager while a query is unsaved, start it again and find the query; (4) open a query recorded on another server: the status bar says to check the connection. Limits and off switch: `%APPDATA%\SqlCompanion\history.json` ([details](../../docs/history.md)) |
| 29 | 0.25.1 | **Engine-exit crash fix**: if the engine process ended before its connection closed, the loss was handled twice and the second pass failed with an unhandled exception on a background thread, which could close SSMS. It is now handled once and the engine restarts |
| 28 | 0.25.0 | **Query-risk warnings** (ANA-005, ANA-007): a squiggle under `DELETE` or `UPDATE` when nothing limits it (no `WHERE`, `WHERE 1 = 1`, `OR 1 = 1`, a `LEFT JOIN` without its `WHERE`), and under `= NULL` / `<> NULL` in a condition. No connection needed. Silent for temp tables, table variables, `TOP (n)` and filtering joins. Change a rule in `%APPDATA%\SqlCompanion\rules.json`, e.g. `{ "rules": { "SQLC0301": "error", "SQLC0303": "off" } }` (error, warning, information, hint, off); applies at the next edit |
| 27 | 0.24.3 | **Ctrl+Space works in Replace mode**, as do Ctrl+J and Ctrl+Shift+Space (signature help): SSMS's language service claimed these keys even with its IntelliSense off, so the editor never asked us. In the other modes SSMS keeps them |
| 26 | 0.24.2 | **Snippets expand natively again**: 0.24.1 left an empty line for every snippet in SSMS 22, because SSMS only finds `.snippet` files in its own folders and throws for ours; the snippet is now handed over as XML. Tab and Shift+Tab move between fields, Enter finishes at `$0`, Esc finishes in place; multi-line snippets keep the query's line endings |
| 25 | 0.24.1 | **Snippet fix**: a snippet that SSMS reported as expanded but did not insert (seen with a custom `SELECT $0 FROM ${1:…}`) left an empty line where the shortcut was; the insertion is now verified, and the plain text with the cursor at `$0` is inserted instead. The `.snippet` file is looked up by the shortcut, not the display title. *S1 diagnostics* shows which path ran |
| 24 | 0.24.0 | **Suggestion ranking** (CMP-011): the list is ordered by what fits the position, so in a select list the query's own columns come first, then outer-query columns, variables, aliases and keywords; in `FROM`, CTEs and temp tables, then `dbo` tables, then other schemas. Items you insert (Tab, Enter, double-click) move up within their group next time (local history in `%LOCALAPPDATA%\SqlCompanion\usage.json`, off with `{ "usageHistory": false }` in `%APPDATA%\SqlCompanion\ranking.json`). Join suggestions now keep their nearest-table-first order |
| 23 | 0.23.0 | **Column picker** (CMP-009): *Tools → SQL Companion: Pick columns* lists the columns at the caret; type to filter, Space ticks, Ctrl+A ticks all shown, Enter inserts them in source and column order, comma-separated (qualified when several tables). Also: wildcard expansion qualifies with names as written (`Customers.Id`, was `customers.Id`) |
| 22 | 0.22.0 | **Keyword-like partial words**: `FROM Order▌`, `JOIN Group▌`, `WHERE Order▌` now offer tables and columns (with aliases) instead of being read as `ORDER BY` / `GROUP BY` |
| 21 | 0.21.0 | **Automatic aliases** (CMP-007): a table chosen after `FROM`, `JOIN`, `MERGE INTO` or `USING` is inserted as `Customers AS c` (not after `DELETE FROM`, `INSERT INTO`, `UPDATE`, or with text after it on the line); numbered on collision. Conventions in `%APPDATA%\SqlCompanion\aliases.json`. Also fixes a previous statement without `;` leaking its tables and columns into the next |
| 20 | 0.20.0 | **Procedure templates** (CMP-006): after `EXEC`, choosing a procedure with Tab or Enter inserts its parameters as named arguments, one per line with the type in a comment; each value is a snippet field (Tab moves between them). Not when text follows on the line |
| 19 | 0.19.0 | **Database names and cross-database completion**: connected to any database (e.g. master), `FROM`, `JOIN`, `EXEC` and `USE` offer the server's databases (online, with access); `db.` lists its schemas and objects, `db.schema.` its tables, and `alias.` the columns of a `db.schema.table`, loaded on demand with the window's own login |
| 18 | 0.18.0 | **Wildcard expansion** (CMP-010): Tab straight after `*` or `alias.*` replaces it with the columns, one per line; *Tools → SQL Companion: Expand wildcards* does every wildcard in the selection or window. Exact columns only, otherwise the status bar says why. One undo step |
| 17 | 0.17.0 | **Function signatures** (CMP-005): type `(` or `,` in a call, or a space after `EXEC proc`, for a tip with the signature, the argument being typed in bold and descriptions; 131 built-ins plus the database's functions and procedures. Ctrl+Shift+Space asks explicitly. Replace mode only |
| 16 | 0.16.0 | **Join suggestions** (CMP-008): after a joined table, `ON` with each foreign-key condition; after `ON`, the conditions; after `JOIN`, related tables with alias and condition. Configured relationships in `%APPDATA%\SqlCompanion\relationships.json` |
| 15 | 0.15.0 | **Snippets** (SNP-001–004): type a shortcut such as `ssf`, `bt`, `cp` or `dmwait` and press Tab: SSMS's own snippet engine expands it with editable, linked fields (plain insertion if SSMS refuses). Custom snippets in `%APPDATA%\SqlCompanion\snippets\*.json`. *S1 diagnostics* shows the last expansion's outcome |
| 14 | 0.14.0 | **Entra ID** (S5): schema completion and warnings for Entra-connected windows, using the window's renewable token (read off the UI thread, re-sent when renewed; never logged or stored). *S1 diagnostics* lists the token holder's members and expiry, never the token |
| 13 | 0.13.0 | **Unqualified column warnings** (`SQLC0203`): a bare column name no table in scope has, when every table's columns are known exactly |
| 12b | 0.12.1 | `SELECT ▌` written before its `FROM` offers tables and views; `Customer.` then lists that table's columns |
| 12 | 0.12.0 | **SQL authentication** (S5): schema completion and warnings for SQL-login windows, using the window's own login and password (never logged or stored); catalogues per login. *S1 diagnostics* adds an **S5** part: which credential members SSMS exposes (set or not, never values) and how the window's connection authenticated, for Entra ID |
| 11b | 0.11.1 | No resolution warning on a name still being typed (`FROM dbo.`) |
| 11 | 0.11.0 | **Catalogue persistence**: the engine keeps each database's last catalogue in `%LOCALAPPDATA%\SqlCompanion\catalogue.db`; a new SSMS session completes at once from it, and offline too (*S1 diagnostics* shows `stored` until the server confirms it) |
| 10 | 0.10.0 | **Resolution warnings** (ANA-002, green squiggles): unknown tables and views, and `alias.column` where the source has no such column; refreshed when the catalogue loads or the connection changes |
| 9d | 0.9.3 | Engine parses each document version once and shares the tree between diagnostics, completion and formatting: completion on a 5,000-line script p95 ≈ 15 ms (was ≈ 115 ms) |
| 9c | 0.9.2 | *S1 diagnostics* opens with the installed extension version and commit, and the running engine's build (flags a mismatch) |
| 9b | 0.9.1 | Engine binder: columns of derived tables, CTEs, table variables, temp tables and outer queries in correlated subqueries — also without a connection |
| 9 | 0.9.0 | **Schema-aware completion** (Replace mode): tables, views, functions and procedures from the query window's database; columns of the tables in scope, after `alias.` too. Windows authentication only for now |
| 8 | 0.8.0 | **Format SQL** (*Tools → SQL Companion: Format SQL*, **Ctrl+K, Ctrl+Y**): the selection, or the whole window when nothing is selected, through the engine's formatter; one undo step; editor tab settings honoured; never applied if the query changed meanwhile |
| 4 | 0.7.0 | **Write** test (*Tools → SQL Companion: Uppercase selection*, one undoable edit) with a default key binding **Ctrl+K, Ctrl+Y**; diagnostics list our bindings and any SSMS command on the same chord |
| 6b | 0.6.1 | Probe also reads `IsConnected`, `Live` and the window's own ADO.NET connection (`State`, `Database`) — the candidate for the **current** database |
| 6 | 0.6.0 | *S1 diagnostics* probes the **active query window's connection** (server, database, authentication kind) and records whether each hop is public API |
| 3e | 0.5.2 | A word-ending character (space, `.`, `(` …) closes our completion session without inserting anything, so `SELECT @` opens a fresh list with `@variables`; Tab/Enter still commit |
| 3d | 0.5.1 | Windows not ready yet (start-up, not connected) are re-checked every second instead of waiting for the next activation; closed windows are forgotten |
| 3c | 0.5.0 | Completion mode applied **per query window** on activation (SSMS's toggle is per window); windows we switched off are restored individually |
| 3b | 0.4.0 | **Completion mode** (Tools → *SQL Companion: Cycle completion mode*): **Off** (SSMS only, default) → **Replace** (ours; SSMS IntelliSense switched off via its own command, restored on leaving) → **Merge experiment** (SSMS on, ours as an extra tab if SSMS's sessions call us) — [ADR-0006](../../docs/adr/0006-completion-replaces-ssms-intellisense.md) |
| 3 | 0.3.0 | Keyword and `@variable` completion from the engine (marked **SQL Companion**) alongside SSMS IntelliSense; logs which completion machinery SSMS uses; logs engine readiness, squiggle changes and latency |

Requires the **.NET 10 runtime** (the engine ships framework-dependent).

## Get the VSIX

Built on GitHub Actions: latest **Spike S1 (SSMS extension)** run → *Artifacts* → `S1.SsmsHost-vsix` → unzip.
Or locally (Visual Studio 2026 with the extension development workload):
`msbuild spikes\S1.SsmsHost\S1.SsmsHost.csproj /restore /p:Configuration=Debug`.

## Install / upgrade / uninstall

Close SSMS, double-click the `.vsix`. Installing 0.2.0 over 0.1.0 is the **upgrade** test.
Uninstall (from SSMS's `Common7\IDE`): `VSIXInstaller.exe /uninstall:SqlCompanion.S1.SsmsHost.3fc294e9-e11e-40ef-90f0-ac920191c57d`.

## Step 9 test script — schema-aware completion (≈ 10 minutes)

Needs a query window connected with **Windows authentication** (SQL authentication is reported as unsupported until
spike S5) and the completion mode set to **Replace**.

1. Install 0.9.0. Open **New Query** on a database with tables. Wait a second, then run *S1 diagnostics*: the
   *Schema catalogue* line should read `ready … N objects (Complete)` for your server and database.
2. Type `SELECT * FROM ` → schemas, tables and views appear (other schemas as `schema.table`). Type `sales.` (a
   schema you have) → only that schema's objects.
3. Type `SELECT c. FROM dbo.SomeTable AS c` with the caret after `c.` → that table's columns, with their types.
4. In `SELECT | FROM dbo.A AS a JOIN dbo.B AS b ON …` (caret at `|`) → columns of both tables, listed before keywords.
5. `EXEC ` → procedures.
6. Switch database in the toolbar drop-down, type again → names from the new database (diagnostics shows it).
7. Create a table in another window, wait 5 s, type `FROM ` again → the new table is offered.
8. A window connected with SQL authentication → diagnostics says `unsupported`; keyword completion still works.
9. Send the diagnostics text and `s1-host.log` (the log omits server and database names).

## Step 8 test script — Format SQL (≈ 5 minutes)

1. Install 0.8.0. Open **New Query** and paste a messy query, for example
   `select a,b from dbo.t t join dbo.u u on u.id=t.id where t.x=1 and t.y between 1 and 2`.
2. Press **Ctrl+K, Ctrl+Y** (no selection) → the window is formatted; the status bar says `Format OK (document)`.
   **Ctrl+Z** once → the original text is back.
3. Select two lines of a larger script and press Ctrl+K, Ctrl+Y → only those lines change (`Format OK (selection)`).
4. *Tools → Options → Text Editor → Transact-SQL → Tabs*: switch to **Keep tabs**, format again → indentation uses tabs.
5. Paste one of your own scripts with a `CREATE TABLE` and a broken statement → those keep their layout (keywords
   upper-cased); everything else is formatted.
6. Send `s1-host.log` (the `Format` lines give edit counts and timings — no query text).

## Step 4 test script (≈ 10 minutes) — write, key bindings, uninstall

1. Install 0.7.0, start SSMS, connect, open **New Query**. Run *S1 diagnostics*: the *Commands and key bindings*
   section should show `Uppercase selection` bound to `Text Editor::Ctrl+K, Ctrl+Y` and list any clashes.
2. **Write**: type `select name from sys.objects`, select it, press **Ctrl+K, Ctrl+Y** → uppercased; the status
   bar says `Write OK`. Squiggles still behave (the engine saw the edit). **Ctrl+Z** once → original text back.
   Also try the menu item, a multi-line selection, and Alt+drag (box) selection.
3. **Rebind**: *Tools → Options → Environment → Keyboard*, search `Uppercase`, assign another chord (e.g.
   Ctrl+Alt+U, scope *Text Editor*). Restart SSMS → the new chord still works; diagnostics show it.
4. Run *S1 diagnostics*, send the dialog text and `s1-host.log`.
5. **Uninstall** (last): close SSMS, then from `C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE`:
   `VSIXInstaller.exe /uninstall:SqlCompanion.S1.SsmsHost.3fc294e9-e11e-40ef-90f0-ac920191c57d`
   (or *Extensions → Manage Extensions → Uninstall*). Start SSMS: no error dialog, no *SQL Companion* items in
   Tools, no `sqlwc-lsp.exe` in Task Manager. Then check `%APPDATA%\Microsoft\SSMS\22.0_*\ActivityLog.xml`
   (run `ssms.exe /log` once if absent) for `SqlCompanion` errors. Reinstall afterwards to keep testing.

## Step 6b test script (optional — criterion 6 already met on 0.6.0)

Run *S1 diagnostics* after **each** step, in the **same** query window, and label each dialog with the step number.

1. Connect (Windows auth) to `(local)\SQL2025`, database **A** chosen at connect time (or the default).
2. Change to database **B** in the toolbar drop-down.
3. Execute `USE master;`.
4. *Query → Connection → Disconnect*.
5. Send the five *Active connection* sections. Entra, if available, is a bonus (`AuthenticationType` only).

## Step 6 test script (≈ 5 minutes)

The probe is read-only and never reads passwords. Server, database and user names appear **in the dialog only**;
`s1-host.log` redacts them, so the log is safe to send.

1. Install 0.6.0. Open a query window connected to `(local)\SQL2025` with **Windows** authentication and pick a
   database in the toolbar drop-down. Run *S1 diagnostics*: check the *Active connection* section matches the
   status bar (server, user, database).
2. Change the database **in the drop-down**, run diagnostics again: does `AdvancedOptions[DATABASE]` follow?
3. Run `USE master;` in the window, run diagnostics again: does it follow now?
4. **New Query** that is **not connected** (Disconnect, or cancel the connect dialog): run diagnostics.
5. If you can, a connection with **SQL authentication** or **Entra**: run diagnostics (only `AuthenticationType` matters).
6. Send the *Active connection* sections (redact names if you like) and `s1-host.log`.

## Step 3e test script (≈ 5 minutes) — also covers 3d

1. Install 0.5.2. In SSMS cycle the mode to **Replace**, then **restart SSMS** (so it starts in Replace). Connect
   and stay in the start-up query window.
2. Type `DECLARE @FF INT;`, Enter, then `SELECT @` **in one go, without pausing** → the list shows `@FF` (first)
   and no SSMS "Must declare…" error. Repeat in a **New Query** a few times — it must work every time.
3. Type `sel`, press **Tab** → `SELECT` is inserted. Type `t.` → stays `t.` (no keyword inserted).
4. Close one window, run *S1 diagnostics*, cycle to **Off**; send the dialog text and `s1-host.log`.

## Step 3d test script (≈ 5 minutes)

1. Install 0.5.1 with the mode still **Replace** (it is persisted). Start SSMS so it opens a query window at
   start-up; connect as usual. **Do not click away from the query window.**
2. Within a few seconds of connecting, type `DECLARE @t INT;` then `SELECT @` → **only** SQL Companion items and no
   SSMS "Must declare…" error. (0.5.0 left SSMS IntelliSense on in this first window until you switched windows.)
3. Toolbar **New Query** → same behaviour. Close that window.
4. Run *S1 diagnostics*: the closed window must **not** be listed as "switched off by us".
5. Cycle to **Off**, then send the dialog text and `s1-host.log`. Look for `retry after N s` and
   `closed; forgotten` lines.

## Step 3c test script (≈ 5 minutes)

1. Install 0.5.0. If any query window still has SSMS IntelliSense off from the 0.4.0 test, turn it back on via
   *Query → IntelliSense Enabled* first (0.4.0 could leave one behind).
2. Open **two** query windows. In window 1: Tools → *Cycle completion mode* until **Replace**.
3. Switch to window 2 and type `DECLARE @t2 INT;` then `SELECT @` → **only** SQL Companion items, `@t2` offered,
   and no SSMS "Must declare…" error in the Error List (SSMS IntelliSense now off there too).
4. Open a **third** query window → same behaviour without doing anything.
5. Cycle to **Merge experiment**, then click into each window → SSMS IntelliSense comes back in each (its list
   with an extra *SQL Companion* tab).
6. Cycle to **Off**. Run *S1 diagnostics*; send the dialog text and `s1-host.log`.

## Step 3b test script (≈ 10 minutes)

Run each step with a **query window active** (the mode command reads SSMS's IntelliSense toggle from it).

1. Install 0.4.0 over 0.3.0, start SSMS, open **New Query**. Mode starts at **Off**: only SSMS's list should appear.
2. Tools → **SQL Companion: Cycle completion mode** → **Replace**. The dialog says whether it switched SSMS
   IntelliSense off. Type `SEL`, then `DECLARE @Total INT;` and `SELECT @` → only SQL Companion items, `@Total` offered.
   Open a **second** New Query: is SSMS IntelliSense off there too (global) or only in the first (per window)?
3. Cycle → **Merge experiment**. SSMS IntelliSense should be back on. Type `SEL` / `SELECT @`: do you see an extra
   **SQL Companion** tab or items inside SSMS's list? **Screenshot.**
4. Cycle → **Off**. SSMS behaves exactly as before installing.
5. Run **Tools → SQL Companion: S1 diagnostics** and send the dialog text plus `s1-host.log`.

## Step 3 test script (≈ 10 minutes)

1. Install 0.3.0 over 0.2.0, start SSMS, connect, open **New Query**.
2. **Completion with SSMS IntelliSense on** (default):
   - Type `SEL` — note what appears: SSMS's list only, ours only (items with the **SQL Companion** suffix and
     keyword icon), both merged in one list, or two separate pop-ups. **Screenshot it.**
   - Type `DECLARE @Total INT;` then on a new line `SELECT @` — do you see `@Total` marked SQL Companion?
   - On an empty line press **Ctrl+Space**.
3. **Completion with SSMS IntelliSense off**: *Query → IntelliSense Enabled* (toggle off; or Ctrl+Q, Ctrl+I) and
   repeat 2. Turn it back on afterwards.
4. **Squiggles** (step 2): type `SELECT 'unterminated` → red squiggle; close the quote → it clears.
5. **Crash test** (step 2): Task Manager → *Details* → end `sqlwc-lsp.exe`, type a character → squiggles and
   completion keep working within ~2 s; SSMS never freezes.
6. Run **Tools → SQL Companion: S1 diagnostics**, then close SSMS and confirm `sqlwc-lsp.exe` is gone.

Send back the screenshots from 2–3 and `%LOCALAPPDATA%\SqlCompanion\S1\s1-host.log`. The log now records which
completion providers SSMS uses, whether the editor called ours, squiggle changes, restarts and latency — no query text.

## Step 2 test script (≈ 5 minutes)

1. Start SSMS, open **New Query**, type: `SELECT 'unterminated` → a red squiggle appears under `'unterminated`;
   hover shows `SQLC0001: Unterminated string literal. (SQL Companion)`. Close the quote → squiggle disappears.
   Also try `SELECT [Name` and `/* never closed`.
2. **Typing never blocks**: type quickly in a long script; the editor must stay responsive.
3. **Crash test**: Task Manager → *Details* → end `sqlwc-lsp.exe` while typing. SSMS must not freeze. Type one
   more character: squiggles return within ~2 s. The log shows `Engine lost` and
   `Engine ready after restart in N ms; resynchronised N document(s)`.
4. **No orphan**: close SSMS → `sqlwc-lsp.exe` is gone from Task Manager.
5. Run **Tools → SQL Companion: S1 diagnostics** before closing SSMS: it shows engine pid, restarts and
   round-trip latency (p50/p95).

## Send back

- The diagnostics dialog text, and `%LOCALAPPDATA%\SqlCompanion\S1\s1-host.log` (versions, content types,
  engine events and timings — no query text).
- Anything that failed: a screenshot plus the log.
