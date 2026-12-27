# Environment labels (ENV-001, ENV-002)

Spec ENV-001: *mark connections as development, test, staging, production, or custom.*
Spec ENV-002: *show persistent colour and text labels in tabs and connection controls.*

A query window whose connection is labelled shows a coloured band along its top with the environment, server and
database, for example `PRODUCTION   sql01 / Shop`. Its document tab gets a strip in the same colour where SSMS allows it.
Without rules nothing changes.

## Labelling a connection

**Tools → SQL Companion: Set environment** labels the active window's server, or only its database. Choose one of the
four, type a name of your own, or choose *(no label)*. It writes a rule to `%APPDATA%\SqlCompanion\environments.json`,
which can also be edited by hand (applies within about a second):

```json
{
  "rules": [
    { "server": "sql01", "database": "*_test", "environment": "test" },
    { "server": "*prod*", "environment": "production" },
    { "server": "reports", "environment": "Reporting", "colour": "#8250DF" }
  ],
  "colours": { "staging": "#F9A825" }
}
```

- **The first rule that matches decides.** `*` stands for any characters and `?` for one; the whole name must match,
  ignoring case. Without `database` the rule covers every database.
- `"environment": "none"` excepts a connection from a wider rule below it.
- The server is compared **as SSMS shows it**. `localhost`, `.` and the machine's name are three names: a server you
  reach by several needs a rule for each, or a wildcard.
- Colours: the rule's, else the one in `colours`, else green, blue, amber and red for development, test, staging and
  production, and purple for other names. Text is black or white, whichever has the higher WCAG contrast; that is never
  below 4.5 : 1.

*Set environment* puts a database rule first, and a server rule before anything else that decides about the server but
after that server's own database rules. The file before the change is kept as `environments.json.bak`; comments survive
only there.

## When the label could be wrong

A label that is out of date is worse than none, so:

| Situation | What shows |
|---|---|
| *Change Connection*, the database list, `USE` | The active window is read every second, because SSMS raises no event for these |
| A window that is not active | What it had when last active; its connection cannot change meanwhile |
| *Save As* | The label goes and comes back within a second under the new name; a file not named `.sql` has none |
| Disconnected, or the connection cannot be read | No label |
| Connected to several servers (a server group) | Grey: `SEVERAL SERVERS`, if there are any rules |
| A mistake in `environments.json` | Grey, in every query window seen so far: labels are off, with the line and reason. The whole file is off, since the faulty rule could be the one for production |

No label means that no rule matched, **not** that a connection is safe.

The shared log has counts and reasons only: no server, database or environment names.

## Tabs

SSMS has no interface for colouring tabs. The strip is drawn over the tab found in SSMS's own window structure, only when
SSMS says that tab is the active one. If a future SSMS changes that structure, tabs stay as they are and the band still
shows; **S1 diagnostics** reports which happened under *Environment labels*.

## Not included yet

- A text label in the tab itself, and labels in Object Explorer and the connection dialog (rest of ENV-002).
- Asking before running something on production (ENV-003).
