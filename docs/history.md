# Query history and closed-tab recovery (HIS-001, 002, 004, 007)

- Status: **Approved** (2026-12-19), all six decisions as proposed. All four slices are built: the
  store, recording in SSMS, the history window, and *Reopen closed window*.
- Covers: automatic snapshots, search, closed-tab recovery, retention and exclusions
- Leaves out: version comparison (HIS-003), session restoration (HIS-006); crash recovery (HIS-005) stays with SSMS, see
  [What SSMS already does](#what-ssms-already-does)

The spec is explicit that history *may contain sensitive SQL and embedded literals* (§9). So the questions that matter
are where it is kept, who can read it, how long it lasts, and what is never recorded.

## Decisions

| # | Question | Proposal | Main alternative |
|---|---|---|---|
| 1 | Where is it kept? | On this PC only: `%LOCALAPPDATA%\SqlCompanion\history.db` (SQLite, outside roaming profiles) | A folder of `.sql` files: simple, but readable by anything and hard to expire |
| 2 | Is it encrypted? | Yes, always, with a key only your Windows account can unlock. If it cannot be encrypted, nothing is recorded | Rely on folder permissions |
| 3 | Is it on by default? | On. Recovery only helps if it was running before you needed it | Off until switched on |
| 4 | How long is it kept? | 90 days, at most 200 MB, oldest removed first | Keep everything |
| 5 | What about passwords in scripts? | Replaced with `'***'` before storing | Skip the whole script, or store it as written |
| 6 | How is a server excluded? | Name patterns in a settings file. If exclusions exist and the server cannot be determined, nothing is recorded | Exclude by window |

## What is recorded

A **revision** is the full text of a query window, stored once however often it recurs. An **event** says when and why
it was kept:

| Event | When |
|---|---|
| `executed` | You run the query. Also notes which part was selected, since that is what ran |
| `closed` | The window closes, saved or not |
| `edited` | The text changed and then stayed still for 30 s, or 5 minutes passed while typing. A newer one replaces it if nothing else happened in the last 10 minutes, so typing does not fill the history |

Each event also holds the window's name, server, database and login name.

**Never recorded:** results, messages, connection passwords and tokens, or anything from windows that are not SQL.
An event says a query was *started*. SSMS keeps its "finished" events private (`SQLEditors.dll`, internal types), so
duration, row count and success are not available without depending on SSMS internals, which ADR-0005 avoids.

### Passwords in scripts

The engine's lexer finds literals assigned to a name ending in `password`, `passwd`, `pwd`, `secret` or `passphrase`,
and masks them before anything is stored. That covers `PASSWORD =`, `OLD_PASSWORD =`, `SECRET =`, `ENCRYPTION BY
PASSWORD =`, `@rmtpassword =`, `SET @pwd =`, `DECLARE @apiSecret varchar(50) =`, a `[Password]` column and password
hashes. Inside strings it masks `PWD=`, `Password=`, `AccountKey=` and the like in connection strings, and
`PASSWORD = ''…''` in dynamic SQL. A masked revision is marked, so a restored script visibly needs its password again.

This is a safety net, not a guarantee. A password in a comment, under another name (`SET @p = 'x'`), in a positional
argument or after `-P` in SQLCMD mode is not recognised. Customer data in a `WHERE` clause is not masked either: the
search would be useless without it.

## Protection

- Text, window name, server, database and login are encrypted with AES-256-GCM, each with its own nonce and bound to its
  row. Times, event kinds and sizes stay readable, because retention needs them.
- The random 256-bit key is stored in the same file, wrapped with Windows DPAPI for the current user.
- Identical text is recognised by an HMAC under that key, not a plain hash, which could be matched against guesses.
- There is **no search index**, as an index would hold the text in the clear. Search decrypts in memory instead; see
  [Evidence](#evidence).
- The log carries counts and error types only, as everywhere else. History is never sent anywhere.

| Protects against | Does not protect against |
|---|---|
| Another user of this PC reading the file | A program running as you |
| A copied file, a stolen disk image or a backup read elsewhere | Someone using your unlocked Windows session |
| Anyone reading it after *Delete all history* (the key goes too) | An administrator who controls the PC |

Without DPAPI (macOS, Linux) history stays off. There is no unencrypted fallback.

## Settings

`%APPDATA%\SqlCompanion\history.json`, re-read when it changes, like the other settings files:

```json
{
  "enabled": true,
  "keepDays": 90,
  "maxMegabytes": 200,
  "exclude": [
    { "server": "prod-*" },
    { "server": "*", "database": "Payroll" }
  ]
}
```

- `*` matches any characters; case is ignored. Patterns are compared with the server name **as used to connect**. An
  alias, an IP address or another spelling of the same server needs its own entry.
- Exclusion is decided at each event, by the window's connection at that moment. A script that reaches an excluded
  database by a three-part name or `USE` from another connection is not recognised.
- **A broken file turns recording off** until it is fixed, and so does a setting it does not know, such as `"exlcude"`.
  The other settings files fall back to defaults, but here that would drop your exclusions without telling you.
- Adding an exclusion does not remove what is already stored. *Delete history for this server* does. It also takes
  copies of those queries that were opened from the history and never connected.

- While the file is broken nothing expires either: it may ask to keep entries for longer than the defaults.

Expired revisions are removed when the store is first used and hourly, also while nothing is recorded, with SQLite's
`secure_delete` so freed pages are overwritten. The size limit counts the whole file and is checked after every entry; a
single text too large for it is refused rather than pushing out everything else. Deleting waits for queries still being
stored, and is reported as failed if another SSMS keeps the old pages in use.
Copies in backups or SSD wear-levelling are beyond its reach, though they stay encrypted.

## In SSMS

| Command (Tools menu) | Does |
|---|---|
| **SQL Companion: Query history** | A dialog, keyboard-first like the column picker: search text, filter by server, database, date and *closed windows*; preview; open or copy |
| **SQL Companion: Reopen closed window** | **Ctrl+Shift+Alt+T**. Opens the last window closed without saving, also one closed with SSMS itself. Repeat for the one before |
| In the dialog | *Delete this entry*, *Delete history for this server*, *Delete all history*, each after confirmation |

**Opening never runs anything.** The text opens in a new window that is **not
connected**, because running a development script on production is the mistake to prevent: SSMS asks for a server when
you run it. The dialog shows the server it came from. SSMS connects new windows by itself unless its script factory's
public `OpenFileMode` is `Disconnected`, so that is set while the window is created and then put back. If a version of
SSMS lacks it, nothing is opened and *Copy* remains. The text goes only into the very window SSMS created, once it is in
front and has no connection; if the user moves to another query meanwhile, that one is never touched.

*S1 diagnostics* shows whether history is on, the number of entries, the size, and why recording is off if it is.

## What SSMS already does

SSMS 22 has AutoRecover: after a crash it offers unsaved windows back. This design does not replace it (HIS-005).
History is a second chance there: it holds
the text as of the last 30 s pause, or at worst 5 minutes earlier.

**AutoRecover's copies are not encrypted.** They are plain `.sql` files in `%LOCALAPPDATA%\Microsoft\SSMS\BackupFiles`
(43 of them on the development PC). Excluding a server here does not stop SSMS from keeping its own copy. That is
controlled by SSMS's AutoRecover options.

## How it works

```text
SSMS extension                               Engine (sqlwc-lsp, out of process)
  Execute command seen ─┐
  window closed        ─┼─ sqlwc/historyRecord ──► exclude? ─► mask ─► encrypt ─► history.db
  pause in typing      ─┘                                                            │
  history dialog ◄──────── sqlwc/historySearch, historyGet, historyDelete ◄──────────┘
```

- **Running a query is never delayed.** The extension sees the Execute command in the same place it sees Ctrl+Space,
  passes it on at once, and posts the editor's immutable snapshot in the background.
- Each event is held until the engine confirms it. If the engine is restarting, up to 50 wait in memory; they are lost if
  SSMS ends first.
- The window is asked for its connection each time, also when it closes or typing pauses. A remembered one could be old
  and hide that the window has since moved to an excluded server.
- An event that cannot be stored just then, such as while the file is locked, is tried again five times.
- A run counts only the connection the window has at that moment. If it has none, SSMS asks for a server next, so the
  event is stored without one, or not at all while exclusions exist.
- The window itself is asked whether it has a connection. SSMS's "active connection" falls back to Object Explorer's
  when the window has none, which would file a run under the wrong server and could get past an exclusion.
- A text is stored once, so its entry shows the latest *known* connection: closing a disconnected copy does not make it
  forget where it came from.
- Scripts SSMS runs by itself when it opens them, such as *Select Top 1000 Rows*, are kept when closed or edited, not as
  runs: no Execute command is given for them.
- Closing SSMS closes every window at once, so the engine finishes writing before it stops, for at most 2 s.
- Several SSMS instances share the file (WAL mode and a busy timeout, as for `catalogue.db`).
- Storage is its own project, `SqlCompanion.History.Sqlite`.

```sql
CREATE TABLE revision (id INTEGER PRIMARY KEY, text_mac BLOB NOT NULL UNIQUE, masked INTEGER NOT NULL, payload BLOB NOT NULL);
CREATE TABLE event    (id INTEGER PRIMARY KEY, revision_id INTEGER NOT NULL REFERENCES revision (id),
                       window_id BLOB NOT NULL, kind INTEGER NOT NULL, at INTEGER NOT NULL, details BLOB NOT NULL);
CREATE TABLE meta     (name TEXT PRIMARY KEY, value BLOB NOT NULL);  -- the wrapped key
```

`payload`, `details`, `text_mac` and `window_id` are ciphertext or HMACs. The file's current key is read in every
transaction, so when one SSMS deletes all history, another that is already running takes up the new key.

### When something goes wrong

The catalogue store deletes and recreates a damaged file because it is only a cache. History is not, so:

| Problem | Behaviour |
|---|---|
| Damaged file, or the key cannot be unlocked (a password reset by an administrator can cause this) | The file is renamed `history.unreadable-<date>.db`, a new one starts, and diagnostics say so. Only the latest such file is kept, and *Delete all history* removes it too |
| Written by a newer version | Left untouched; history is off |
| Disk full, or the file cannot be opened | History is off for the session; everything else keeps working |

## Evidence

Slice 1, measured on the development PC (20 logical processors) through the store itself: a real file, the DPAPI key,
published scripts averaging 3.2 KB, every text different (2026-12-19).

| 50,000 entries | Time |
|---|---|
| Search that finds nothing, so reads everything | about 400 ms; 450 to 660 ms the first time after starting |
| The latest 200 entries | about 230 ms |
| Recording a run, or an edit | about 1 ms |
| File size | 71 MB for 161 MB of SQL |

The first version took 1.6 s to search and 82 ms to record an edit. Reading the texts in one pass, decrypting while
reading and reusing buffers fixed the first; not scanning every text after an edit fixed the second. An earlier
in-memory estimate (108 ms) had hidden both.

73 tests cover the store, masking and settings. Six deliberate breakages (a readable window id, a stale key, rows not
bound to their id, broken settings read as defaults, unknown connections recorded, a selection not moved by masking)
are each caught by at least one.

Slice 2, in SSMS 22.11 on a local server (2026-12-23), with harmless queries:

| Checked | Result |
|---|---|
| F5, Ctrl+E, toolbar, *Query → Execute* | each recorded once; the query ran normally |
| F5 with a selection, and again from the results grid | the whole text, with the part that ran |
| A new window left alone after typing | recorded after the 30 s pause |
| A window closed without saving; SSMS closed with two open | all three recorded as closed and unsaved |
| `DECLARE @pwd … = '…'` | stored as `'***'` |
| Byte search of `history.db` and the log for the text and the password | nothing found |
| Time for SSMS to close | 3.8 s, within the 1 to 7 s of earlier versions |

An automated test kills the engine between events: ten arrive, in order. Not tried in SSMS itself: exclusions and
`history.json`, and the time added to Execute.

Slice 3, in SSMS 22.11 with a temporary history of made-up entries (2026-12-23):

| Checked | Result |
|---|---|
| Opening the window with no query window and no connection | works; it starts the engine |
| Opening an entry with a query window and Object Explorer connected | new window disconnected, nothing run |
| Execute in that window | SSMS asks for a server; recorded as *connection unknown* |
| A new query window of one's own afterwards | connects as usual |
| Search, server filter, a match at the end of 240,000 characters, *Copy* | correct |
| Typing a search and pressing Enter at once | waits, then opens the match |
| Deleting an entry, a server and everything; Cancel | as confirmed; Cancel deletes nothing |

The trial found five faults, all fixed: Object Explorer's connection taken for the window's (in slice 2 as well), Enter
opening the previous selection, an entry forgetting its server once reopened, copies outliving *Delete history for this
server*, and an unreadable selection in the dark theme. Not tried in SSMS: the light theme after that last fix, the
database and date filters, and *Closed without saving*.

Slice 4, in SSMS 22.11 with a temporary history (2026-12-25), running the command by name:

| Checked | Result |
|---|---|
| Two windows closed without saving, then the command twice in a row | both back, the last closed first; not connected |
| Again, with none left | says so |
| A reopened window closed again | can be reopened again |
| SSMS closed with both open and unsaved, then started again | both back |
| `DECLARE @pwd … = '…'` | back with `'***'`, and the status bar says so |

Ctrl+Shift+Alt+T is bound to nothing else among SSMS's 723 key bindings; pressing the keys themselves was not tried.
SSMS's own *Restore closed tab* (Ctrl+K, Ctrl+Z) is left as it is. What was reopened is remembered until SSMS closes, so
after a restart the command starts from the last closed window again.

A review of the pull request then found 18 more faults, fixed in 0.28.1. The worst: parts of quoted passwords survived
masking, a deleted history could be written back by queries still waiting, a window could be recorded under the server it
was connected to before, and reopening could overwrite a query the user had just switched to. Each fix in the store,
masking, settings and engine client has a test that failed first; the exception is the hourly clean-up timer. Those in
the extension were tried in SSMS: closing and leaving SSMS while connected, closing after disconnecting, running a
renamed query, a split window, and switching tabs while a query was being reopened.

One finding was left as it is: of several unsaved windows with the *same* text, one comes back, since nothing is lost.

## Acceptance

1. Run a query, close the window without saving, and *Reopen closed window* brings back the exact text without running it.
   The same works for every window open when SSMS is closed and started again.
2. Searching for a word finds it in 50,000 revisions within 500 ms, disk included.
3. No text, server, database, login or window name can be found in `history.db`, its `-wal` file or the log (byte search
   for known markers).
4. Nothing is recorded for an excluded server, with an unknown connection while exclusions exist, or with a broken
   settings file.
5. Each masked form is tested, including that the original secret is absent from the file.
6. Pressing Execute takes no measurable extra time with the engine stopped.
7. Retention removes by age and size; *Delete all history* removes the key.

## Delivery

Each slice is its own pull request, and is useful or verifiable alone:

1. **Store** (built): encryption, masking, exclusions, retention and settings, with tests. Nothing recorded yet.
2. **Recording in SSMS** (built, VSIX 0.26.0). The trial passed: F5, Ctrl+E, the toolbar and the menu are each seen, once.
3. **History dialog** (built, VSIX 0.27.0): search, preview, open, copy, delete. The trial passed: windows open disconnected.
4. **Reopen closed window** (built, VSIX 0.28.0), with a shortcut that clashes with no SSMS default.
