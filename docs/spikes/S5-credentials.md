# Spike S5: credentials

- Status: **SQL authentication built and confirmed against SQL Server 2025, in CI and in a local container;
  SSMS-side password access and Entra ID awaiting the developer-machine probe.**
- Code: `DocumentConnections` (engine), `ConnectionTracker` and `ConnectionProbe` (SSMS extension, VSIX 0.12.0)
- Informs: schema-aware completion and ANA-002 for SQL- and Entra-authenticated windows; the standalone host's
  credential store (Phase 4, ADR-0004)

## Questions

1. Can the engine authenticate as the query window does **without asking the user again**?
2. Which members does SSMS 22 expose for a window's credentials (SQL password, Entra method, token, account), and are
   they public?
3. Which login does a catalogue belong to, and where may credentials live?

## Decisions

| Decision | Choice | Why |
|---|---|---|
| Source of credentials | **Reuse the window's own**: SSMS already authenticated it. No prompt, no second sign-in | A prompt for a password SSMS already holds is friction SQL Prompt does not impose |
| Transport | `sqlwc/setConnection` gains `userName` and `password`, over the engine's private stdio pipe | A local child process of SSMS, running as the same Windows user: no network, no other reader |
| In the engine | Converted on arrival to a read-only `SecureString` inside one `SqlCredential` per server and login, and dropped from the settings. The password is never part of a connection string or the connection pool key | Fewest copies of the secret |
| Never | Logged, persisted, or printed. `SetConnectionParams`, `ConnectionSettings` and `EngineQueryConnection` override `ToString` (records print every member by default). The catalogue store holds catalogues, not credentials | The log is shared, and the store is a plain file |
| Catalogue scope | `ConnectionKey` gains `Login` (empty for Windows authentication). Cache, store (schema 2) and connection settings are keyed by it | Metadata visibility follows permissions: two logins can see different objects of one database |
| Entra ID | **Unsupported until the probe answers Q2**; reported as such in `sqlwc/catalogueStatus` | Signing in again from the engine (interactive MSAL) would be a second sign-in |
| OS secret stores (DPAPI, Keychain, libsecret) | Deferred to the standalone host (Phase 4) | Only a host that owns its connections needs to store credentials |

## Evidence

| Check | Result |
|---|---|
| Real SQL Server 2025, SQL authentication (`SqlAuthenticationTests`, CI job `sqlserver-integration`) | `sa` and a limited login on one database get separate catalogues. The limited login, granted `SELECT` on `dbo.Visible` only, does not see `dbo.Hidden` |
| Wrong password | State `failed` with SQL Server's `Login failed` message in the status, shown in the dialog. Neither the password nor the login or database name appears in the log |
| LSP with a fake provider | The window's credentials load a catalogue per login; a missing password and Entra are `unsupported`, with no load attempted. Printing a connection never shows its password |
| Store schema 2 | Logins kept apart. A schema-1 store (0.11.x) is replaced, not misread. A store from a newer engine is left alone and the store disables itself |
| Extension | A changed password is a changed connection, so it is re-sent; `ToString` never shows the password. The shared log line names the authentication kind only. This also fixes a 0.9.0–0.11.x leak of server and database names in that line |

## Open: what the developer machine must show (VSIX 0.12.0)

In a query window connected with **SQL authentication**, then in one connected with **Entra ID** (any method), run
*Tools → SQL Companion: S1 diagnostics*. The dialog has an *S5* part. It lists each credential-related member with
its type and whether it is set, never its value:

- **`S5 credential members of UIConnectionInfo`**: which of `Password`, `InMemoryPassword`, … exist and are `SET`,
  public or not, and `AuthenticationType` for each Entra method;
- **`S5 window connection`**: the window connection's string keys and its `Authentication` keyword (the Entra method),
  and whether `AccessToken` or `Credential` is attached.

| Outcome | Next step |
|---|---|
| SQL window: a public password member is `SET` and *Schema catalogue* reaches `ready` | Q1 answered for SQL authentication |
| SQL window: no public member holds it | Fall back to a one-time prompt per server and login, kept in memory (or Credential Manager on request) |
| Entra window: an `AccessToken` is `SET` on the window connection | Pass the token (with its expiry handling) to the engine as `SqlConnection.AccessToken` |
| Entra window: no token, but the method is `ActiveDirectoryDefault` or `Integrated` | The engine can authenticate silently with the same method |
| Entra window: interactive MFA only | Investigate SSMS's account service, or accept one interactive sign-in for the engine |
