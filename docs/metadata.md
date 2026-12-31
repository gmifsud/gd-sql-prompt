# Metadata provider and catalogue cache (Phase 2)

Projects: [`SqlCompanion.Engine.Metadata`](../src/SqlCompanion.Engine.Metadata) (contracts and cache, no database
dependency) and [`SqlCompanion.Metadata.SqlServer`](../src/SqlCompanion.Metadata.SqlServer) (SQL Server / Azure SQL).
Evidence for every design choice below: [spike S3](spikes/S3-metadata.md).

## Shape

```text
host (LSP / SSMS) ──► CatalogueCache ── EnsureFreshAsync / RefreshAsync ──► ICatalogueProvider
      ▲                    │  TryGet (never blocks)                              │ SqlServerCatalogueProvider
      └──── Updated ◄──────┘                                                      ▼
                                                     token (P2) → names → snapshot ① → columns, parameters, FKs → snapshot ②
```

| Piece | Responsibility |
|---|---|
| `CatalogueSnapshot` | Immutable: schemas, objects (tables, views, procedures, scalar and table-valued functions, synonyms, table types), columns with display types, parameters, return types, foreign keys, warnings. Lookup by `(schema, name)`, by name, by id, and SQL Server's one-part rule (default schema, then `dbo`), case-sensitive only under a `_CS` / binary collation. The name of the database's collation, for [performance rules](performance-rules.md) |
| `ICatalogueProvider` | `LoadAsync` yields an objects-only snapshot, then the complete one; `GetStalenessTokenAsync` is the cheap probe |
| `SqlServerCatalogueProvider` | One connection per load, one round trip per catalogue section. Credentials are supplied by the host (`open` delegate; S5) |
| `CatalogueCache` | Per `(server, database)`: single-flight loads, throttled probes, atomic replacement, failure isolation |

## Rules

| Rule | Why (S3) |
|---|---|
| Staleness token = counts + checksums over objects, schemas and user types (P2), read **before** the load | `MAX(modify_date)` missed 6 of 19 schema changes on two builds; P2 none at ≈ 15 ms p95. Reading it first means a change during the load yields a newer token, so the next probe reloads |
| Publish object names before columns | Columns are 66–69 % of a full load; names are usable after ≈ 160 ms at 13.5k objects |
| A reload never replaces a complete snapshot with an objects-only one | Completion keeps its columns until the new complete snapshot is ready |
| Probe at most once per 5 s per database; after a failure, retry no sooner than that | A probe costs ≈ 15 ms locally; an unreachable server can cost a connection timeout per attempt |
| One cache entry per `(server, database)`, keys case-insensitive | ≈ 90 ms first-load floor per database (query compilation): switching database must not reload an unchanged catalogue |
| A catalogue section the login cannot read becomes a warning | Spec: inaccessible metadata must not prevent assistance for accessible objects |
| A caller's cancellation ends only its own wait | Several editors may wait on one load |
| Each load also reads the server's databases: online (`state = 0`) and `HAS_DBACCESS = 1`, one query, stored with the snapshot | Completion offers database names after `FROM`, `JOIN`, `EXEC` and `USE`; only listed databases are loaded for a three-part name, so a typo or a database the login cannot enter never opens a connection |
| Another database's catalogue loads on demand (`db.` or `db.schema.` in completion, `db.schema.table` columns), keyed `(server, that database, login)` with the window's own credentials; a completion waits at most 1.5 s for it, then answers incomplete and is asked again | Cross-database names are common in scripts run from `master`; one cache entry per database keeps the rules above unchanged |

## Persistence

`SqliteCatalogueStore` (project `SqlCompanion.Metadata.Sqlite`) keeps the last complete snapshot of each database in
`%LOCALAPPDATA%\SqlCompanion\catalogue.db`, per Windows user (`SQLCOMPANION_CATALOGUE_STORE` names another file, or
`off`). The engine never sends it anywhere.

| Decision | Choice | Why |
|---|---|---|
| Shape | One row per `(server, database, login)` (schema 2; an older schema is replaced): format number (3 since the collation; an older format is a miss and reloads), staleness token, times, and the snapshot as Brotli-compressed JSON | A save replaces one row atomically; a format change is a miss, never a misread. A normalised schema buys SQL queries over metadata, which nothing needs yet |
| Sharing | WAL mode, 10 s busy timeout | One engine process per SSMS instance, one file |
| Trust | A stored snapshot is **unverified** (`CatalogueSnapshot.IsVerified`) until the server's staleness token matches it; then it is promoted without a reload | Completion uses it at once, marked stale (CMP-014); ANA-002 ignores it, so a table created since the last session is never reported missing |
| Offline | An unreachable server leaves the stored snapshot serving, unverified; `sqlwc/catalogueStatus` reports `stored` | Disconnected assistance with stale context marked (CMP-014) |
| Failure | A damaged entry is dropped, a damaged file recreated, an unusable location disables the store; the cache ignores store errors | A cache, never a source of failure |
| Size | Least recently used databases beyond 64 are evicted on save | Bounded growth |
| Privacy | Log lines carry categories and counts only | Hosts copy engine stderr into logs users share |

The cache restores once per database and process, before the first server contact; each complete server load is
saved. At spec scale (10,000 objects, 100,000 columns): save 55 ms p50, load 221 ms p50 including the lookup
indexes, 1.5 MB on disk.

## Hosts

| Host | How the catalogue is reached |
|---|---|
| LSP (`sqlwc-lsp`) | `sqlwc/setConnection` per document (server, database, authentication, encryption); `DocumentConnections` maps documents to cache entries and serves `SchemaCompletionService`; `sqlwc/catalogueStatus` reports the state. Windows, SQL authentication (the window's own login and password) and Entra ID (the window's renewable token), [S5](spikes/S5-credentials.md); catalogues keyed by server, database and login |
| SSMS extension | `ConnectionTracker` reads the active query window's connection on activation and when completion starts (F4) and sends changes; the engine client re-sends connections after an engine restart |

## Known limits

| Limit | Plan |
|---|---|
| `DbParameter.HasDefault` is false for T-SQL parameters with defaults (SQL Server reports defaults only for CLR routines) | Parse `sys.sql_modules.definition` with our parser when the binder needs it |
| No connection resolution in hosts yet | SSMS: per-document connection from S1 step 6 (F4); credentials per S5 |
| A database created or brought online after a load is listed only at the next reload: the staleness token covers the connected database's objects, not `sys.databases` | Add the database list to the token, or a manual refresh, if it matters in practice |
| Linked-server (four-part) names are not loaded; three-part names are used for completion and inferred columns only, never for diagnostics or wildcard expansion | Verified other-database catalogues for exact-mode binding when needed |

## Tests

| Suite | What it proves |
|---|---|
| `CatalogueCacheTests` (fake provider, manual clock) | Objects-then-complete publication; single flight; probe throttling; reload on token change without downgrade; failure keeps the snapshot and backs off; a partial first load keeps its names; caller cancellation is isolated; manual refresh; per-database isolation |
| `CatalogueCacheTests` (fake store) | The stored snapshot is served first and verified by a matching token without a reload; a changed token reloads while it serves and saves the new one; an unreachable server keeps it, unverified; read once, saved only after complete loads; a failing store never affects loading; another database's snapshot is ignored |
| `SqliteCatalogueStoreTests` | Round trip of every field, unverified on return; case-insensitive keys; objects-only not saved; another format is a miss; unreadable payload dropped; damaged file recreated; unusable location disables the store; LRU eviction; two instances on one file under concurrent writes; log has no names |
| `PersistenceTests` (LSP, two sessions on one store) | Next session with the server unreachable: `stored`, completion works, no `SQLC0201`. Reachable and unchanged: `ready` with no reload, and resolution warnings resume |
| `SnapshotAndTypeNameTests` | Collation-aware lookup; one-part resolution; display type names |
| `SqlServerProviderTests` (SQL Server 2025; CI job `sqlserver-integration`, locally with `SQLCOMPANION_TEST_SQL`) | Every object kind, columns (identity, computed, alias types, `max`, precision/scale), parameters and OUTPUT, return types, synonyms, foreign keys; token unchanged by data, changed by a non-latest drop; the cache over the real provider reloads after DDL; case-sensitive collation |
