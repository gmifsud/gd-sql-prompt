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
| `CatalogueSnapshot` | Immutable: schemas, objects (tables, views, procedures, scalar and table-valued functions, synonyms, table types), columns with display types, parameters, return types, foreign keys, warnings. Lookup by `(schema, name)`, by name, by id, and SQL Server's one-part rule (default schema, then `dbo`), case-sensitive only under a `_CS` / binary collation |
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

## Hosts

| Host | How the catalogue is reached |
|---|---|
| LSP (`sqlwc-lsp`) | `sqlwc/setConnection` per document (server, database, authentication, encryption); `DocumentConnections` maps documents to cache entries and serves `SchemaCompletionService`; `sqlwc/catalogueStatus` reports the state. Windows authentication only (S5) |
| SSMS extension | `ConnectionTracker` reads the active query window's connection on activation and when completion starts (F4) and sends changes; the engine client re-sends connections after an engine restart |

## Known limits

| Limit | Plan |
|---|---|
| `DbParameter.HasDefault` is false for T-SQL parameters with defaults (SQL Server reports defaults only for CLR routines) | Parse `sys.sql_modules.definition` with our parser when the binder needs it |
| No persistence: every process start loads from the server | SQLite snapshot store keyed by `(server, database)` + token (roadmap Phase 2) |
| No connection resolution in hosts yet | SSMS: per-document connection from S1 step 6 (F4); credentials per S5 |
| Cross-database and linked-server names are not loaded | Binder resolves three- and four-part names on demand |

## Tests

| Suite | What it proves |
|---|---|
| `CatalogueCacheTests` (fake provider, manual clock) | Objects-then-complete publication; single flight; probe throttling; reload on token change without downgrade; failure keeps the snapshot and backs off; a partial first load keeps its names; caller cancellation is isolated; manual refresh; per-database isolation |
| `SnapshotAndTypeNameTests` | Collation-aware lookup; one-part resolution; display type names |
| `SqlServerProviderTests` (SQL Server 2025; CI job `sqlserver-integration`, locally with `SQLCOMPANION_TEST_SQL`) | Every object kind, columns (identity, computed, alias types, `max`, precision/scale), parameters and OUTPUT, return types, synonyms, foreign keys; token unchanged by data, changed by a non-latest drop; the cache over the real provider reloads after DDL; case-sensitive collation |
