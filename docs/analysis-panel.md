# Analysis panel (ANA-010)

Spec ANA-010: *show rule ID, severity, location, rationale, and available actions.*

**Tools → SQL Companion: Analysis panel** opens a window that docks like any other (at first as a tab beside Output). It
lists the findings of the active query window: the same ones the squiggles show, kept in step with them, so there is no
refresh button. The most severe come first, then the order of the script.

| Spec | Where |
|---|---|
| Rule ID, severity, location | Columns, with the message. The lower part shows the selected finding's message in full |
| Rationale | Lower part: why the rule matters and what to do, and which file gives it its severity |
| Actions | *Go to* (also Enter or a double-click), *Fix*, *Fix all*, *Suppress here* (context menu), *Rule severity…* (also the context menu), *All rules…* |

- **Go to** selects the finding where it is *now*: its span follows edits, collapsed regions are opened.
- **Fix** applies what the engine proposes for the selected finding, **Fix all** everything that needs no second look
  ([quick fixes](quick-fixes.md)). The lower part says what the fix does.
- **Suppress here, with a reason** writes a [suppression](suppressions.md) for that one statement and puts the caret where
  the reason goes. The finding goes once there is one. One undo step.
- **Rule severity…** reports the selected rule as error, warning, information or hint, or turns it off, in
  `%APPDATA%\SqlCompanion\rules.json` ([configuration](query-risk.md#configuration)). Every open query window follows at
  once.
- **All rules…** does the same for any rule, which is how one that is off comes back.
- After a finding is fixed, the selection moves on to the next, so a list can be worked through from the keyboard.

Not available, with the reason shown: syntax errors (the text does not parse, whatever a file says), and rules set by the
script's project in `sqlcompanion.json`, because that file wins over the personal one. The panel never writes to it.

## Changing the file

Only the rule's own entry is spliced into the text: comments, order, layout and other sections stay byte for byte. The
result is parsed again before it is saved, and a file with a mistake in it is never overwritten. The new file replaces the
old one in one step.

## How it fits together

| Part | Role |
|---|---|
| `RuleCatalogue` (engine) | Title, default severity and rationale of every rule: one source for all hosts, and for the rules in a [SARIF log](sarif.md) |
| `sqlwc/rules`, `sqlwc/setRule` (protocol) | Rules as they apply to a document, and who decides; change one, then every open document is analysed again |
| `QueryFindings` (extension) | A window's findings as spans that follow edits. They belong to the text buffer; squiggles and panel both read them |
| `FindingList` (extension) | Order, summary and which row stays selected; free of SSMS types, so CI tests it |
| `AnalysisWindow` (extension) | The window itself; runs only in SSMS |

Two faults in the extension came to light and are fixed with it:

- **Results for an unchanged text were dropped.** The engine analyses a document again when its catalogue has loaded or its
  connection has changed, but the client took a second answer for the same version for a late one. Unresolved names in a
  script opened before its catalogue was there stayed unmarked until the next edit.
- **Closed query windows stayed in memory.** Each window's squiggles listened to an event of the whole extension and never
  stopped, which kept its text until SSMS closed.

## Privacy

Messages quote names from the query, so the log has rule ids, severities and reasons only.

## Evidence (2026-12-29)

| Check | Result |
|---|---|
| Every rule has one catalogue entry; the default severity equals the one reported | Reflection over the id classes; 7 scripts, one per rule that needs no connection |
| Random sequences of rule changes on five kinds of file | Each rule has its last severity, every comment is still there |
| Engine process: turn a rule off | Findings go without an edit, still mapped to the text they were computed for |
| Deliberate breakage of 13 guards | 12 fail at least one test, one no longer compiles |
| The window in SSMS | Not verified yet: step 35 of the [checklist](../spikes/S1.SsmsHost/README.md) |

## Next

- Findings of all open windows at once, if that turns out to be missed.
