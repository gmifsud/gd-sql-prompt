# SARIF output (ANA-011)

Spec ANA-011: *emit human-readable output, JSON, and a structured diagnostic interchange format.*

```bash
sqlwc analyze --sarif artifacts/sqlwc.sarif sql/
```

writes the findings to a file as [SARIF 2.1.0](https://docs.oasis-open.org/sarif/sarif/v2.1.0/sarif-v2.1.0.html), the
OASIS standard that code-scanning services read. The build log still gets one line per finding, and the exit code is the
same as without the option. SARIF is JSON, so it is the JSON output too: a second, private format would only be one more
contract to keep.

## What is in the log

| SARIF | Value |
|---|---|
| `level` | The configured severity: `error`, `warning`, and `note` for both `information` and `hint` |
| `tool.driver.rules` | Name, title, rationale and default severity, from the same catalogue as the [analysis panel](analysis-panel.md). Only rules that reported something: the rules that need a connection do not run here, and listing them would claim that they did |
| `artifactLocation.uri` | Relative to the current directory; absolute for a script outside it. **Run it from the root of the repository**, or the service cannot match the paths |
| `region` | Start and end, counted from 1, the end being the column after the last character. Columns are UTF-16 units and a lone `\r` ends a line; the log says both (`columnKind`, `newlineSequences`) |
| `results` | Empty when nothing was found. That is a statement, "analysed and clean", on which a service closes its old alerts |

Left out on purpose:

- **Times, machine and user names.** The same scripts give the same bytes, so logs can be compared and cached.
- **The SQL itself** (`snippet`). Messages do name tables, as the build log does.
- **Fingerprints.** GitHub's and Azure DevOps' upload steps compute them.

## Safety

- The file name must end in `.sarif` or `.sarif.json`. A shell turns `--sarif *.sql` into `--sarif a.sql b.sql …`, which
  would otherwise replace the first script with a log.
- An existing log is removed before the run starts. A run that stops with exit code 2 therefore leaves no log, not the
  previous one for CI to publish as the result of this commit.

## In a pipeline

Findings of severity `error` make `sqlwc` exit with 1, so the step after it must run after a failure as well.

GitHub Actions (code scanning; the job needs `permissions: security-events: write`):

```yaml
- run: sqlwc analyze --sarif sqlwc.sarif sql/
- uses: github/codeql-action/upload-sarif@v4
  if: always()
  with:
    sarif_file: sqlwc.sarif
```

Azure Pipelines, for the *Scans* tab of the "SARIF SAST Scans Tab" extension; the artifact must have this name:

```yaml
- script: sqlwc analyze --sarif $(Build.ArtifactStagingDirectory)/sqlwc.sarif sql/
  workingDirectory: $(Build.SourcesDirectory)
- task: PublishBuildArtifacts@1
  condition: succeededOrFailed()
  inputs:
    PathtoPublish: $(Build.ArtifactStagingDirectory)/sqlwc.sarif
    ArtifactName: CodeAnalysisLogs
```

With GitHub Advanced Security for Azure DevOps, `AdvancedSecurity-Publish@1` uploads the folder named in
`SarifsInputDirectory` instead. That service also wants the ids of the pipeline in `automationDetails`; `sqlwc` does not
know them and leaves the property out. Whether the task adds them has not been tried.

## Evidence (2026-12-30)

| Check | Result |
|---|---|
| Official JSON schema, both published versions; logs of the corpus, of deliberately awkward scripts, and of a clean run | Valid |
| SARIF Multitool 5.10.0, its own rules and those for GitHub code scanning | No errors; repeated in CI on every push |
| Same tool, rules for Azure DevOps | One gap left: `automationDetails`, see above |
| The same validators on a log broken on purpose | Reported, so they do check |
| Deliberate breakage of 10 guards | Each fails at least one test |
| Upload to GitHub or Azure DevOps | Not tried |

## Next

- `informationUri` and `helpUri`, once the documentation has a public address.
- [Suppressed](suppressions.md) findings with SARIF's `suppressions` property, once a service is known to honour it. Until then
  they are left out.
