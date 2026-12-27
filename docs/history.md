# SQL history (HIS-001, HIS-002, HIS-004)

Spec HIS-001: *save local query revisions with timestamps.* HIS-002: *search text and filter by server, database, date,
and document.* HIS-004: *recover closed and unsaved documents.*

Every query window is recorded while you type, saved or not. **Tools → SQL Companion: SQL history** finds a query and
opens its text in a new query window. Nothing is ever run, and no existing window is written to.

## Recording

| When | What happens |
|---|---|
| Typing pauses for 2 s, or 10 s after the first unsaved edit | The window's text is saved |
| The window closes | Saved at once, including an edit made just before |
| The window is blank | Nothing is saved, so clearing a window keeps what was in it |
| The text exceeds 5,000,000 characters | Not recorded |

A save updates the newest **version** in place. Another version starts when what was there may be wanted back:

- five minutes after the version was started;
- when an edit removes at least half of the text, or 200 characters, in one save;
- when the window connects to another server or database, so a search by either finds it;
- when a window is reopened and then changed.

### Which window is it?

SSMS gives unsaved windows a temporary file such as `SQLQuery1.sql`, and uses the name again in the next session. The
address alone therefore identifies a saved file, but not an unsaved query:

| Window | Continues an earlier entry when |
|---|---|
| A saved file | It is the same file, and no other running SSMS has it open |
| An unsaved query | A closed unsaved query ended with exactly the same text (you reopened it, or SSMS restored it) |
| Either | The engine restarted under the same SSMS |

A window counts as open while the SSMS process that owns it runs (process id and start time). After a crash its
windows are closed ones, without anything having had to report that.

## Searching

Words may occur in any order, in the text or the file name, ignoring case. `"Exact words"` must occur together.

| Field | Finds |
|---|---|
| `server:prod` `db:shop` `file:report` | Names containing the value; quote a value with spaces |
| `after:2026-12-31` `before:2026-12-31` | From the start of that day; before the start of that day |
| `today` `yesterday` `7d` | Can stand for the date: `after:7d` |

Each window appears once, with its newest version that matches; its other versions are in the list above the preview.
Every search reads the versions one by one (they are encrypted, so there is no text index): 0.4 s for 10,000 queries
of about 4,000 characters on the build machine, and in proportion up to the size limit.

## Opening

The text goes into a window made the way SSMS's New Query makes one, so SSMS chooses the connection. If that is not the
server and database the query was recorded on, the status bar says **CHECK THE CONNECTION**. If no new window appears,
the text is put on the clipboard instead and a message says so.

## Privacy

Queries can hold personal data and passwords, so:

- **Everything stays on this machine**, in `%LOCALAPPDATA%\SqlCompanion\history.db`. Nothing is sent anywhere, and the
  log never contains SQL, file, server or database names from the history.
- **Encrypted at rest**: SQL, file names, servers and databases with AES-256-GCM. The key is protected by Windows for
  your account (DPAPI). A copy of the file is unreadable to another account or on another machine. A program running as
  you can read it, as it can your open files. Times, sizes and process ids are not encrypted.
- **Deletable**: *Delete…* removes one window's entry, *Delete all…* the whole history. The freed space is overwritten
  in the file. Backups, and files set aside (below), are not touched.

`%APPDATA%\SqlCompanion\history.json` (applies within seconds):

```json
{ "enabled": true, "days": 90, "maxMegabytes": 200 }
```

`"enabled": false` stops recording; what is stored stays until you delete it or it expires. Beyond a limit the oldest
versions go first, checked every hour; the newest version of an open window always stays. **A file that cannot be read
turns recording off**, because it may be the one that said so.

`SQLCOMPANION_HISTORY` names another database file, or `off`; `SQLCOMPANION_HISTORY_SETTINGS` names another settings file.

## Failures

History is the only copy of some queries, so unlike the [schema catalogue](spikes/S3-metadata.md) nothing is thrown away:

- A damaged file, or one whose key this account cannot read, is renamed to `history.db.damaged-<time>` or
  `history.db.unreadable-<time>` and a new one is started. Delete those files yourself when you no longer need them.
- A file written by a newer version is left unchanged; history is off and the window says why.
- If another process holds the file for more than 10 s, the save is tried again 10 s later.
- Several SSMS instances share the file (WAL mode).

## Not included yet

- Comparing versions and restoring one into its own window (HIS-003), restoring all windows after a restart (HIS-006),
  and excluding servers or files (rest of HIS-007).
- *Save As* under a new name: the entry under the old name is closed there, and the next change starts one under the new
  name. The two are not linked.
- Which queries were run: recording follows the text, not execution.
