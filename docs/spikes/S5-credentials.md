# Spike S5: credentials

- Status: **SQL authentication answered and confirmed end to end in SSMS 22** (2026-12-03); Entra ID awaiting a probe
  from an Entra-connected window.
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

## Results: SSMS 22.11 on the developer machine (VSIX 0.12.0, 2026-12-03)

| Window | `AuthenticationType` | Credential members of `UIConnectionInfo` (all public) | Outcome |
|---|---|---|---|
| SQL authentication (`sa`) | 1 | `Password` (String) **SET**, `InMemoryPassword` (SecureString) **SET**, `EncryptedPassword` null, `RenewableToken` null | *Schema catalogue* `ready`, 191 objects (Complete), "password from SSMS". **Q1 answered for SQL authentication: no prompt needed** |
| Windows authentication | 0 | Password members empty, `RenewableToken` null | Unchanged: the engine's Windows identity |

`SqlScriptEditorControl.Connection` is a `UIConnectionInfo`, not an ADO.NET connection, so there is no connection string
or `AccessToken` to inspect there. The Entra lead is `UIConnectionInfo.RenewableToken` (`IRenewableToken`, public),
null for both windows above. It is expected to be set for Entra connections.

## Open: Entra ID

In a query window connected with **Entra ID** (any method), run *Tools → SQL Companion: S1 diagnostics*. The *S5* part
lists each credential-related member with its type and whether it is set, never its value:

- **`S5 credential members of UIConnectionInfo`**: which of `Password`, `InMemoryPassword`, … exist and are `SET`,
  public or not, and `AuthenticationType` for each Entra method;
- **`S5 window connection`**: the window connection's string keys and its `Authentication` keyword (the Entra method),
  and whether `AccessToken` or `Credential` is attached.

| Outcome | Next step |
|---|---|
| `RenewableToken` is `SET` (and `AuthenticationType` names the method) | Probe `IRenewableToken`'s members next; pass the token, refreshed through it, to the engine as `SqlConnection.AccessToken` |
| Entra window: an `AccessToken` is `SET` on the window connection | Pass the token (with its expiry handling) to the engine as `SqlConnection.AccessToken` |
| Entra window: no token, but the method is `ActiveDirectoryDefault` or `Integrated` | The engine can authenticate silently with the same method |
| Entra window: interactive MFA only | Investigate SSMS's account service, or accept one interactive sign-in for the engine |
