# Spike S5: credentials

- Status: **SQL authentication answered and confirmed end to end in SSMS 22** (2026-12-03); **Entra ID built** on the
  window's renewable token (VSIX 0.14.0), awaiting confirmation from an Entra-connected window.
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
| Entra ID | **Reuse the window's renewable token** (`UIConnectionInfo.RenewableToken`); see below | Signing in again from the engine (interactive MSAL) would be a second sign-in |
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

## Entra ID: built, awaiting an Entra-connected window (VSIX 0.14.0)

| Piece | Implementation |
|---|---|
| Source | `UIConnectionInfo.RenewableToken`, SMO's public `IRenewableToken`: `GetAccessToken()` (renews when needed), `TokenExpiry`, `UserId`. Reached by name through the interface (no compile-time SSMS reference). A window whose `AuthenticationType` is neither 0 nor 1 and has a renewable token is `entra`, whatever the Entra method |
| Freshness | Read on every window activation and completion start, **off the UI thread** (a renewal can reach the network); the engine is sent only a changed token |
| Engine | One `EntraToken` holder per server and account, renewed in place; connections authenticate through `SqlConnection.AccessTokenCallback`, one delegate per account (stable connection pool). An expired token fails with "activate the query window so it sends a renewed one". Catalogues are keyed by the account (`UserId`) |
| Never | Logged, printed or stored: `SetConnectionParams`, `ConnectionSettings`, `EngineQueryConnection` and the token holder override `ToString`; the shared log says "token from SSMS" only |

Evidence so far: engine tests show that the connection uses the token callback, not the Windows identity, and has no
password; that a renewed token reaches the same delegate; that an expired token gives the instruction; that a missing
token is `unsupported`; that keys use the account; and that tokens never appear in printed connections or the log.
Engine-client tests show that a renewed token counts as a change, so it is re-sent, and is never printed. Entra needs
Azure SQL (or Arc-enabled SQL Server), so the end-to-end check is the developer machine's.

### What an Entra-connected window must show

Run *Tools → SQL Companion: S1 diagnostics* in a window connected with Entra ID (any method):

| Line | Expected | If not |
|---|---|---|
| `AuthenticationType` | a value other than 0 or 1 (records which number each Entra method uses) | — |
| `RenewableToken` in the S5 members | `SET` | No token to reuse: next candidate is the method itself (`ActiveDirectoryDefault` / `Integrated` silently), or one engine sign-in |
| `S5 RenewableToken` section | `IRenewableToken` found, with `GetAccessToken()`, `TokenExpiry` and `UserId` | The section lists the actual members; adapt the reader |
| *Schema catalogue* | `ready … (entra, login <account>, token from SSMS until <time>)` | The error text says whether the token was missing, expired or refused |
