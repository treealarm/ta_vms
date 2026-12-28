# Site backup and isolated restore (plan 47b)

> Moved out of the plan; this is the contract for the encrypted bundle format shared with 47d/47j
> and for the Site backup schedule, maintenance pause and restore path.

## Who does what

- **VmsCfg** owns the durable state: `backup_settings` (enabled, period in days, verified storage
  path), `backup_runs` (one row per period: `running`, `succeeded`, `failed`, bundle path, error)
  and `maintenance_state` (bounded pause token, reason, start and expiry). Its gRPC API exposes
  `GetBackupSettings`, `UpdateBackupSettings`, `GetBackupStatus`, `BeginBackupPeriod`,
  `CompleteBackupPeriod`, `BeginMaintenance`, `EndMaintenance` and `GetMaintenance`; the web
  proxies the first three as `GET/PUT /api/deployment/backup` for administrators.
- **VmsSingleton** (`SiteBackupScheduler`) checks the schedule, claims the current UTC-aligned
  period in VmsCfg (`BeginBackupPeriod`; a succeeded or fresh-running period is never claimed
  again, a failed or stale-running one may be retried in place), starts the maintenance pause,
  runs the local backup task, lifts the pause in every outcome and records the result
  (`CompleteBackupPeriod`). The task runner is configured with `TAVMS_BACKUP_COMMAND`,
  `TAVMS_INSTALL_ROOT` and `TAVMS_INSTALLATION_ID`; it starts the command with
  `backup --root <root> --installation <id> --target <path> --period <key>` and accepts a single
  JSON line `{"ok":true,"bundlePath":"..."}` or `{"ok":false,"error":"..."}`.
- **The local installer task** (`ta-install backup` / `ta-install restore` in `../ta_install`) is
  the only party that reads the installation manifest, the secret store and the PostgreSQL owner
  credentials. Web and VmsSingleton never receive database DSNs. The task reads the source DB
  passwords from the manifest's secret references (one per owner database) and exports each owner
  database with `pg_dump` (logical dump, never a copy of the running PostgreSQL directory).
- **The recovery key** is a 32-byte secret (`BACKUP_RECOVERY_KEY`,
  `instances/<slot>/secrets/backup-recovery.key`) generated with the other Site secrets, kept
  outside the bundle and separate from every service secret. Losing it loses the bundle; it is
  never written into the bundle or passed to VmsSingleton.

## Bundle format v1 (`.tvmb`, shared with 47d and 47j)

```
magic "TAVMSBK1" | uint32 formatVersion | uint32 headerLength | header JSON |
AES-256-GCM chunks
```

- Header JSON is plaintext metadata only: format version, algorithm, chunk size, owner id,
  site id, installation id, period key, creation time, HKDF salt (16 random bytes), 4-byte nonce
  prefix. It contains no hashes, part names or secrets.
- The encryption key is `HKDF-SHA256(recoveryKey, salt, info="tavms-backup-v1")` (32 bytes).
  Every plaintext chunk (1 MiB) is encrypted with AES-256-GCM; the 12-byte nonce is the header
  prefix plus the big-endian chunk index, and the associated data is the header bytes plus the
  chunk index, so a wrong key, reordered, truncated or tampered bundle fails loudly.
- The plaintext stream is: 4-byte big-endian manifest length, encrypted manifest JSON, then the
  part bytes in manifest order. The manifest carries:
  - `ownerId` (the Site's `site_id` from `ta_cfg.deployment`), `siteId`, `installationId`,
    `periodKey`, `createdAtUtc`;
  - `schemaVersions`: per database key, the ordered `schema_migrations` filenames (and the
    Keycloak migration-model version when present);
  - `parts`: name, kind (`database`, `setting`, `secret`, `metadata`), optional `dbKey`, size and
    lower-case SHA-256;
  - `consistency`: `complete = true`, source, `siteIdSource = ta_cfg.deployment.site_id`, start
    and finish times. An incomplete bundle is refused by the writer and by the reader;
  - `recoveryJournal`: journal entries; the creating task records `bundle-created`.
- `ta-install restore` writes a separate `restore-journal.json` beside the target manifest with
  every attempt (success or failure, owner/site/period, detail). The bundle itself is immutable.
- Parts produced by the Site task:
  - `db/<key>.sql` — `pg_dump --format=plain --no-owner --no-privileges` for every Site database
    (`cfg`, `map`, `analytics`, `state`, `keycloak`); the Keycloak database dump is the realm
    recovery source (users, credentials, roles, clients and realm key components), not the
    rendered `realm.json`;
  - `settings/...` — installation manifest, per-service env files, Dapr components/components
    config and infrastructure configuration;
  - `secrets/...` — deployed private secrets (DB passwords, Dapr tokens, WHEP key, Keycloak
    admin secrets), excluding `backup-recovery.key`;
  - `metadata/...` — manifest copy, `realm-summary.json`, `verification.json` (site_id, cfg/map
    counts and canonical MD5 digests of the tree and rights rows, Keycloak realm counts including
    realm keys with private material) and `schema-versions.json`.

## Maintenance pause and consistency

- `BeginMaintenance` is bounded (clamped to 5..900 seconds, default 300) and records a one-time
  token. VmsCfg serialises writes through its gate, waits for in-flight writes in its own process
  and rejects new mutating RPCs with `FAILED_PRECONDITION` while the pause is active; reads stay
  available. It publishes `maintenance-mode = "<token>:<expiresAtUnixMs>"` to the shared state
  store; VmsMap caches that key and refuses its mutating unary/client-streaming RPCs while it is
  unexpired. `EndMaintenance(token)` clears the row and the key; an unreleased pause expires on its
  own, and a publisher failure rolls the pause back immediately.
- The scheduler waits a short drain grace (default 500 ms, `TAVMS_MAINTENANCE_DRAIN_MS`) after the
  pause becomes visible, then runs the task for at most the pause deadline minus a margin. Any
  task failure, timeout or exception lifts the pause and records the period as failed; the previous
  successful bundle stays last success and is never overwritten or deleted.
- Only VmsCfg and VmsMap writes are paused; Node recording and local processors are not stopped.
  Unconfirmed facts remain at their source (the outbound journal of 47g carries them later).

## Restore (isolated, no old credentials activated)

`ta-install restore --root <clean-root> --installation <id> --bundle <file> --recovery-key-file <file>`

- Decrypts and verifies the bundle (hashes, sizes, complete consistency mark, header/manifest
  identity agreement) before touching the target.
- Requires a freshly applied manifest on the target root with the same Site identity/layout
  (same slot, database names and realm name). Every target database must have no user tables;
  otherwise the restore is refused. Target database roles/passwords and freshly generated secrets
  are used, not the source ones: old service secrets, recovery key, Dapr tokens and database
  passwords from the bundle are never installed into the target layout.
- Restores each `db/<key>.sql` through `psql --single-transaction --set ON_ERROR_STOP=1`, then
  closes legacy enrollment (`deployment.enrollment_open = false`).
- Computes the same verification summary on the restored databases and compares it with the
  bundle's `metadata/verification.json`: `site_id`, cfg/map counts and tree/rights digests, and
  the Keycloak realm summary read back from the restored database (users, credentials, roles,
  clients, realm keys with private material). It also compares every database's
  `schema_migrations` list with the bundle. Any mismatch fails the restore and is journaled.
- On success the result names the restored `site_id` and the journal path. A failed attempt is
  never reported as verified.

## Status and limitations (2026-12-28)

- Automated checks: `VmsCfg.Tests` (PostgreSQL: settings verification, period dedup/retry/last
  success, maintenance gate/expiry/rollback, Site identity/empty seed/import-once/active
  selection), `VmsSingleton.Tests` (scheduler claim/pause/export/release/failure paths),
  `TaVmsHost.Tests` (`BackupBundleTests`, and `SiteBackupTaskTests` against PostgreSQL when
  `TAVMS_BACKUP_TEST_ADMIN_DSN` is set: round-trip, wrong key/tamper/truncation, restore into a
  clean Site, realm-from-DB checks, mismatch rejection, journal).
- The systemd renderer passes `TAVMS_INSTALL_ROOT` and
  `TAVMS_BACKUP_COMMAND=<install-prefix>/ta-install` to the Site's VmsSingleton unit. Wiring the
  same local task for Compose/Windows and packaging `ta-install` at that path remain to be done
  when the delivery cutover (47i) picks the platform layout; the CLI path is already tested.
