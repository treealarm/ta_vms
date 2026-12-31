# Site backup and isolated restore (plan 47b)

> Moved out of the plan; this is the contract for the encrypted bundle format shared with 47d/47j
> and for the Site backup schedule, maintenance pause and restore path.

## Who does what

- **VmsCfg** owns the durable state: `backup_settings` (enabled, period in days, target path,
  executor state and target verification reported by the task), `backup_runs` (one row per period:
  `running`, `succeeded`, `failed`, `attempt_id`, `barrier_confirmed`, bundle path, error) and
  `maintenance_state` (monotonic barrier `version`, pause `token`, `attempt_id`, phase
  `preparing`/`active`/`released`, reason, start/expiry/confirmation timestamps). Its gRPC API
  exposes `GetBackupSettings`, `UpdateBackupSettings`, `GetBackupStatus`, `BeginBackupPeriod`,
  `CompleteBackupPeriod`, `BeginMaintenance`, `EndMaintenance`, `GetMaintenance` and
  `ReportBackupExecutor`; the web proxies the first three as `GET/PUT /api/deployment/backup` for
  administrators. VmsCfg never probes the target path from its own process identity.
- **VmsSingleton** (`SiteBackupScheduler`) reports the executor's real state, verifies the target
  through the local task before each run, claims the current UTC-aligned period under a
  client-generated `attempt_id` (`BeginBackupPeriod`; a succeeded or fresh-running period is never
  claimed again, a retry of the same attempt after a lost response finds its claim, a failed or
  stale-running one may be retried as a new attempt), starts the confirmed maintenance barrier,
  runs the local backup task within the pause deadline, polls the barrier during the run and
  aborts the task if its confirmation is lost, lifts the pause with an independent bounded cleanup
  token and records the result linked to the attempt (`CompleteBackupPeriod`). The task runner is
  configured with `TAVMS_BACKUP_COMMAND`, `TAVMS_INSTALL_ROOT` and `TAVMS_INSTALLATION_ID`; it
  starts the command with `backup --root <root> --installation <id> --target <path> --period
  <key> --attempt <attempt-id> --barrier-version <version>` or
  `verify-target --root <root> --installation <id> --target <path>` and accepts a single JSON
  line `{"ok":true,"bundlePath":"..."}` / `{"ok":true}` or `{"ok":false,"error":"..."}`. The
  attempt id and barrier version are the scheduler's proof of the confirmed pause; the task
  refuses to mark a bundle consistent without them. Before recording a success the scheduler
  re-checks that the configured target path did not change during the run, and after a failed
  period it backs off exponentially (capped at one hour) before opening another pause.
- **The local installer task** (`ta-install backup` / `ta-install restore` /
  `ta-install verify-target` in `../ta_install`) is the only party that reads the installation
  manifest, the secret store and the PostgreSQL owner credentials. Web and VmsSingleton never
  receive database DSNs. `verify-target` runs with the task's own rights and path view, checks
  free space for the estimated export (database sizes and settings, doubled for the dump work
  copy and the final bundle) before the maintenance pause starts, and refuses a target without
  enough space; the scheduler reports `unsupported` when no task is provisioned on this installation layout,
  `not_configured` when part of the task configuration is missing, `ready` when the command is
  usable and `error` otherwise, and records the last target check with its time and detail. A
  schedule cannot be enabled (`UpdateBackupSettings`) without a ready executor and a verified
  target matching the exact current path; the web's save triggers a fresh verification through
  VmsSingleton before saving, and `DeploymentPanel` shows the executor and target as their own
  states in a dedicated backup panel whose save/error round-trip keeps the typed input.
- **Who executes the task.** On native systemd a Site slot's scheduler does not run the task in
  VmsSingleton's own sandbox: `TAVMS_BACKUP_COMMAND` is the wrapper
  `/etc/treealarm/ta-install-backup-<slot>` (`ta-install dispatch`), which only writes a request
  (`req-<id>.json`) into the group-writable spool `instances/<slot>/backup` and waits for
  `result-<id>.json`. A `tavms-<slot>-backup.path` watcher starts the
  `tavms-<slot>-backup.service` oneshot under a dedicated OS user `tavms-<slot>-backup`; it runs
  `ta-install task-runner --root ... --installation ... --spool ...` and processes pending
  requests. That user owns `instances/<slot>/secrets` read-only (no service reads the secrets
  directory directly), reads `config`, Dapr components, the installation manifest and
  infrastructure config through group/ACL rights, and writes only the configured target; the
  slot user and therefore VmsSingleton never read the manifest or the secret files, only the
  spool. The task unit has its own sandbox (`ProtectSystem=full`, `PrivateTmp=true`,
  `NoNewPrivileges=true`) and marks its private `/tmp` with `TAVMS_BACKUP_PRIVATE_TMP=1`; the
  task refuses a target under `/tmp`, `/var/tmp`, `/dev/shm` or `/run` as non-persistent.
  Compose and Windows do not provision this local task yet (47i packaging); there the executor
  reports `unsupported`. The direct CLI commands keep the same single-JSON-line contract
  (`{"ok":...,"bundlePath":...,"error":...}`) and return exit code 0/1, with a clear error for a
  missing or unreadable recovery key.
- **Snapshot-consistent export and publication.** Every Site database is exported in a
  repeatable-read transaction: `pg_dump --snapshot <id>` and the schema-version, realm-summary,
  `site_id` and verification queries all read one exported PostgreSQL snapshot
  (`pg_export_snapshot()`), so a write racing the export is either wholly in the bundle or absent
  from it. The consistency mark in the manifest records `complete = true`,
  `barrierConfirmed = true`, the barrier attempt id and version, and is refused by both writer
  and reader when the barrier proof or any required part is missing. The publication key is
  `(site_id, periodKey)` with the stable file name `site-<site_id>-<period_key>.tvmb`: the
  attempt writes its own temporary file, verifies it read-back, then moves it atomically into
  place. A retry (including a new process after a crash before `CompleteBackupPeriod`) finds and
  verifies the already published bundle of its Site/period and returns it without rewriting or
  creating a second file; a damaged or foreign file in that slot is refused and never
  overwritten, and previous successful periods are left untouched. Parts are dumped into a
  per-attempt work directory and streamed through the bundle writer with bounded memory; a
  failed, cancelled or out-of-space export removes only its own temporary files.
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
  - `consistency`: `complete = true`, `barrierConfirmed = true`, `barrierAttemptId`,
    `barrierVersion`, source, `siteIdSource = ta_cfg.deployment.site_id`, start and finish
    times. An incomplete bundle or one without a confirmed barrier proof is refused by the
    writer and by the reader;
  - `recoveryJournal`: journal entries; the creating task records `bundle-created`.
- Both directions use format v1 unchanged but stream through one chunk buffer: part sizes are
  64-bit and a part larger than 2 GiB is hashed, encrypted, read back and restored without being
  loaded into memory. The writer never rejects a bundle because of the total plaintext length.
- `ta-install restore` writes a separate `restore-journal.json` beside the target manifest with
  every attempt (success or failure, owner/site/period, phase, per-database and per-file status,
  detail; no secrets). The bundle itself is immutable.
- Parts produced by the Site task:
  - `db/<key>.sql` — `pg_dump --format=plain --no-owner --no-privileges --no-comments` excluding
    extension-owned configuration tables (`pg_extension.extconfig`, e.g. PostGIS
    `spatial_ref_sys`) for every Site database
    (`cfg`, `map`, `analytics`, `state`, `keycloak`); the Keycloak database dump is the realm
    recovery source (users, credentials, roles, clients and realm key components), not the
    rendered `realm.json`; realm keys are read from Keycloak's real `component` +
    `component_config` schema (Keycloak 26.8.1), requiring non-empty `privateKey`/`certificate`
    for RSA/ECDSA providers and `secret` for HMAC/AES providers; a missing realm table or the
    expected realm row is an error, never a valid zero summary (values are only counted, never
    emitted), and its `MIGRATION_MODEL` version is required and recorded as
    `schema-versions.json["keycloak_version"]`;
  - `settings/...` — installation manifest, per-service env files, Dapr components/components
    config and infrastructure configuration;
  - `secrets/...` — deployed private secrets (DB passwords, Dapr tokens, WHEP key, Keycloak
    admin secrets), excluding `backup-recovery.key`;
  - `metadata/...` — manifest copy, `realm-summary.json`, `verification.json` (site_id, cfg/map
    counts and canonical MD5 digests of the tree rows (including `owner_id`) and rights rows,
    Keycloak realm counts including
    realm keys with private material) and `schema-versions.json`.

## Maintenance pause and consistency

The barrier is a bounded two-phase pause with a versioned signal and owner confirmations; it does
not rely on RPC names, a single pub/sub delivery or a fixed drain delay.

### Writers of each backed-up part

| Part | Owner | Writers | Stable point |
|---|---|---|---|
| `ta_cfg` | VmsCfg (replicable) | mutating gRPC RPCs including streaming uploads; startup writes of a new replica; schema migrations; the demo installer background task | every writer runs under a database session advisory lock shared across replicas and checks the maintenance row (no negative cache); the preparation phase takes the same lock exclusive to wait for all in-flight writes; startup migrations and startup writes wait while a pause is active |
| `ta_map` | VmsMap (replicable) | mutating gRPC RPCs and client-streaming uploads; background subscribers, sweeps, outbox and demo seeder; EF `SaveChanges` (including its implicit commit), explicit transactions and standalone DML (`ExecuteUpdate`/`ExecuteDelete`/raw SQL); the raw event-journal/outbox writer; migrations of a new replica | every write enters the in-process admission gate; replicas register in `ta_map.maintenance_participant`, close admission, drain in-flight writes, mark the drained barrier version and publish one confirmation with a short lease; a new replica checks the barrier before migrating (waits if active) and records a violation if a barrier began during its migration |
| `ta_keycloak` | Keycloak | realm administration and login session writes | **uncontrolled writer**: not paused by this barrier. The export task reads the realm dump and its summary from one PostgreSQL snapshot, so the bundle contains a consistent realm point (a concurrent realm write is excluded, not half-copied); the consistency mark is only issued under the confirmed shared barrier |
| settings, secrets, files | installer task / host | written outside the services (manifest, secrets, exports) | read by the local installer task with its own rights; Node recording and local processors are never stopped by the Site backup pause |

Normal state: independent writes do not wait on each other (the shared advisory lock allows
concurrent holders; the VmsMap gate has no mutex on the happy path), reads stay available, and
only writers that actually mutate a backed-up database pass the barrier.

### Protocol

1. `BeginBackupPeriod(period_key, attempt_id)` claims the period with a conditional upsert and
   stores the attempt id; repeating the same running attempt id is idempotent.
2. `BeginMaintenance(timeout, reason, attempt_id)` requires that running attempt. Under a
   coordinator advisory lock (serialising all transitions across VmsCfg replicas, so a late
   `Clear`/`Set` of an old version can never be published after a newer pause), VmsCfg increments
   the monotonic `version`, writes the row as `preparing` and publishes
   `maintenance-mode = {version, attemptId, token, phase, expiresAtUtc}`. It then takes the write
   fence exclusive database lock (waiting until every in-flight VmsCfg write on every replica has
   finished) and waits within the bounded preparation deadline (`10 s`) for VmsMap's confirmation
   key `maintenance-ack:map = {version, attemptId, phase: "drained"|"aborted", participants,
   expiresAtUtc, reason}` with a fresh lease (`5 s`, refreshed while active) matching this version
   and attempt.
3. VmsMap closes admission for every live replica on seeing a `preparing`/`active` signal, waits
   until its in-flight writes reach zero, records the drained version, and publishes `drained`
   only when all live participants (registered in `ta_map` with a heartbeat lease, dropped after
   its expiry) drained that version; any participant that migrated while the barrier began makes
   the confirmation `aborted`. A state-store read failure never clears a known pause; an expired
   signal opens admission on its own deadline even without a successful read. A newly started
   replica checks the barrier before migrating and serving; the state store being unreadable fails
   its startup closed.
4. Only after a fresh confirmation does VmsCfg mark the row `active`, set
   `backup_runs.barrier_confirmed`, republish the signal as `active` and return the pause; export
   may start only then. Any timeout, abort or publish failure rolls the row back conditionally on
   token/version, clears the signal and leaves no pause.
5. While active, VmsCfg's monitor checks the confirmation lease; a missing, expired or aborted
   confirmation marks `confirmation_lost_at` and clears `barrier_confirmed` on the attempt. The
   scheduler polls the barrier during the task, cancels the task when the confirmation is lost,
   passes the confirmed attempt id and barrier version to the local task, re-checks the target
   path after the run, and verifies again before accepting a success. `CompleteBackupPeriod` records a success only
   for the matching running attempt with `barrier_confirmed = true`; repeating the same result is
   idempotent, while a late completion of a superseded attempt changes nothing. The period's one
   row (`backup_runs.period_key`) remains the uniqueness boundary; a retry is a new attempt.
6. `EndMaintenance(token, version)` clears the row only with the matching token and version under
   the coordinator lock and publishes the clear; a stale end of an older attempt is refused and
   cannot touch a newer pause or its signal. An expired row is cleared conditionally on token,
   version and deadline. The scheduler lifts the pause with an independent bounded cleanup token
   even during shutdown; a failure to lift the pause after a confirmed slice does not discard a
   valid export, while a lost confirmation during export always fails the attempt. The token is
   never written to logs.
7. Only VmsCfg and VmsMap writes are paused; Node recording and local processors are not stopped.
   Unconfirmed facts remain at their source (the outbound journal of 47g carries them later).

## Restore (isolated, no old credentials activated)

`ta-install restore --root <clean-root> --installation <id> --bundle <file> --recovery-key-file <file>`
(with `TAVMS_KEYCLOAK_BIN` naming Keycloak's `kc.sh`/`kc.bat` or a launcher for the isolated
administrator reconciliation).

- Every attempt is journaled in `installations/<id>/restore-journal.json` before any check: attempt
  id, owner/site/period, phase (`started`/`validating`/`validated`/`loading`/`verifying`/
  `reconciling-keycloak`/`finalizing`/`failed`/`verified`), per-database status
  (`pending`/`loading`/`loaded`/`verified`/`cleaned`/`failed`) and per-file status (`restore-gate`,
  `realm-import-marker`, `keycloak-admin`). Wrong key, truncated/tampered bundle, non-empty target,
  layout mismatch, schema/version mismatch and cancelled attempts are all recorded; secrets and
  keys are never written to the journal.
- Decrypts and verifies the bundle (hashes, sizes, complete consistency mark and barrier proof,
  header/manifest identity agreement) in a streaming first pass with bounded memory before
  touching the target. Before any load it also validates the target's 47a manifest with the
  planner and compares the bundle's Site identity and layout with the target: installation id,
  profile, slot, database names, Keycloak realm, client and administrator username must agree
  (a slot is placement, not identity), and the metadata must name every target database, the
  recorded schema versions and a Keycloak migration model version.
- The target is a freshly applied manifest on a separate root; its working start is forbidden
  until verification completes: the marker `installations/<id>/restore.pending` is written before
  the first database load and removed only after a verified restore, and `TaVmsHost` and systemd
  slot units refuse to start while it exists. The source installation is never modified.
- Requires every target database to have no user objects; extension-owned objects (PostGIS
  `spatial_ref_sys`, installed by the provisioner) are ignored through `pg_depend`, so a target
  prepared with PostGIS still counts as clean, while one user table still blocks the restore.
  Target database roles/passwords and freshly generated secrets are used, not the source ones:
  old service secrets, recovery key, Dapr tokens and database passwords from the bundle are
  never installed into the target layout.
- Restores each `db/<key>.sql` through `psql --single-transaction --set ON_ERROR_STOP=1` as the
  unprivileged database owner (the dump omits comments and extension-owned configuration tables
  and the Keycloak dump carries its migration model version, so pre-created extensions need no
  superuser), then closes legacy enrollment (`deployment.enrollment_open = false`). Because the
  export runs inside the source's maintenance pause, the restored `ta_cfg` would otherwise carry
  the source's active pause, running backup attempt and host-specific schedule target: restore
  clears `maintenance_state`, marks any `running` `backup_runs` row `failed` (interrupted by the
  restore) and resets `backup_settings` to disabled/unconfigured so the isolated Site starts
  unpaused and its administrator verifies a target before enabling a schedule.
- Retry after failure or interruption is safe: for the same target, Site/period and bundle
  identity, only the databases recorded as `loading`/`loaded`/`verified` in the unfinished
  attempt's own journal entry and covered by its own restore marker are cleaned (non-extension
  objects are dropped) and reloaded; a different bundle, a foreign marker or a non-empty target
  without such an own unfinished record is refused. A partial Site never reads as verified.
- Computes the same verification summary on the restored databases and compares it with the
  bundle's `metadata/verification.json`: `site_id`, cfg/map counts and tree/rights digests (the
  tree digest includes `objects.owner_id`), and the Keycloak realm summary read back from the
  restored database (users, credentials, roles, clients, realm keys with private material). It
  also compares every database's `schema_migrations` list and the Keycloak migration model version
  with the bundle, and checks the restored map for broken `owner_id` (must name an original),
  `parent_id` and `rights` references. Any mismatch fails the restore and is journaled.
- Reconciles administrator access with the target secrets: Keycloak's full dump carries the
  source's administrator credentials, and `KC_BOOTSTRAP_ADMIN_*` does not change an existing user.
  The restore adds a temporary master administrator with Keycloak's offline `bootstrap-admin
  user`, starts a short-lived loopback-only Keycloak on the restored database, resets the
  master-realm administrator and the application realm's initial administrator (`admin`) to the
  target's `KEYCLOAK_ADMIN_PASSWORD` / `KEYCLOAK_REALM_ADMIN_PASSWORD` through Keycloak's Admin
  REST API, verifies both can log in, and removes the temporary administrator before stopping the
  process. Users, roles, clients and realm keys of the application realm stay intact; the
  source's administrator passwords no longer work.
- Writes `instances/<slot>/keycloak/imported` after reconciliation so the first working start does
  not import the freshly rendered realm template over the restored realm, releases the restore
  marker, and marks the attempt verified. On success the result names the restored `site_id` and
  the journal path; a failed attempt is never reported as verified.


## Node local backup and restore (plan 47d §3)

A Node has no Site maintenance pause, realm or map database. Its bundle uses format v1 with
`ownerKind = "node"`, `ownerId = serverId`, `siteId = ""`, the stable name
`node-<server_id>-<period_key>.tvmb` and consistency mark `source = "node-backup-task"`. The
consistency mark proves coordination of the Node's own owners (`ownerMarks`, `ownersCoordinated`)
instead of a barrier: a bundle without coordinated owner marks is refused by writer and reader.

- **Sources.** Local databases `db/<key>.sql` (`cfg`, `fs`, `state`, `analytics` as planned for the
  Node), settings (`instances/<slot>/config`, `dapr/components`, `dapr/config`, installation
  infrastructure config), secrets (never `backup-recovery.key`; the key stays outside the bundle,
  `BACKUP_RECOVERY_KEY` is now generated for Node slots too), the applied configuration copy
  descriptor (`metadata/node-copy.json`; the immutable encrypted copy lives in the `cfg` dump),
  volume bindings and the Node storage-base ingest-tail metadata (`metadata/volumes.json`), and
  the ingest retry outbox/permanent-failure tails read once from the Node storage base
  (`VMS_STORAGE_BASE_PATH`, where `video_srv` writes them), independent of the registered volume
  list (`journal/fs-outbox.jsonl`, `journal/fs-permanent-failures.jsonl`). Later branches add their
  owners.
- **Owner marks and journal tails.** Every owner reports a durable mark before/at its snapshot and
  at the coordinated final point. The applied configuration copy and the storage-bindings digest
  must not move during the export (a new generation applied mid-backup aborts the backup, never
  recording). Recording must not stop, so the VmsFs owner keeps a transactional change journal
  (`ta_fs` migration `0005`: `node_backup_mark` + `node_backup_journal`, triggers on `clips`,
  `retention_events`, `source_outages`, `edge_import_jobs`; journal pruned after a published
  bundle, and periodically after 14 days). The task reads the snapshot mark inside the `ta_fs`
  `REPEATABLE READ` snapshot and writes the rows between snapshot and final marks to
  `journal/vmsfs-tail.jsonl`; a gap in the tail aborts the backup. `state` and `analytics` are
  replaceable runtime state and are marked `replaceable`. Volume roots must exist and be writable
  at both points. The Node ingest tails are copied from a stable snapshot before the final VmsFs
  mark is read, then the journal is collected and the configuration generation and volume bindings
  are checked again; a queued close accepted in that window is covered by the journal tail and may
  overlap the copied outbox, which is harmless because replay uses the same path and creates no
  second clip. An inconsistent read, changed mark or read error aborts the backup without stopping
  recording. `--barrier-version` is refused with `--role node`; Node backups never use the Site
  pause.
- **Restore.** `ta-install restore --root … --installation … --bundle … --recovery-key-file …`
  auto-detects a Node-only manifest or takes `--role node`. It verifies layout identity (profile,
  slot, database names, `serverId`, app pair) and bundle owner kind/node id/installation, loads
  clean databases, compares the snapshot verification summary (config copy state, devices,
  cameras, clips/retention/outage/import counts) and schema versions, replays the VmsFs journal
  tail (idempotent upserts/deletes per table, journal rows inserted, mark advanced to the final
  mark), restores the outbox/permanent-failure tails once into the Node storage base (checking
  each part hash and refusing to overwrite a different existing file), then verifies disks, clip
  files (reporting missing files and missing volumes, unindexed files and unclosed segments,
  matching each clip by `(storage_id, relative path)`) and the restored ingest tails. Nothing is
  cleaned or deleted during that verification. `restore.pending` blocks service start until the
  restore verifies; the journal is `installations/<id>/restore-journal.json` (per database/file
  statuses, missing files/volumes, no secrets).
- **Write admission.** Releasing `restore.pending` does not confirm that the previous executor is
  isolated or that restored assignments are current. A verified Node restore writes a separate
  write-admission marker (`installations/<id>/node-write-admission.json`, audit copy) and the
  authoritative `node_write_admission` row (`read_only`) in the restored `cfg` database.
  `ta-install restore-admit --confirm-isolation --confirm-assignments` flips it to `admitted`;
  without both confirmations it stays read-only. Every Node writer and cleaner uses the same gate:
  only an explicit `admitted` row and a valid `applied` configuration copy allow work. Startup
  inspection decrypts and hashes the stored copy bytes instead of trusting the recorded SHA fields
  and reports a damaged copy as `corrupt`; a missing admission row is a refusal on a Node, not a
  default `admitted`. While refused or when the local VmsCfg RPC is unavailable, local VmsCfg
  rejects artifact apply (`NodeConfigApplyService`), VmsFs `IngestClip` answers `RetryableFailure`
  (the outbox keeps the clip for retry), `EdgeImportScheduler` claims no work, and `video_srv` runs
  no cameras: its reload, addressed update and resync share one gate before configuring anything,
  an explicit refusal stops running cameras, and an unavailable local RPC starts no new ones and
  confirms no generation. Loss of the Site is not a refusal; archive reads remain available. Link
  resume/reconciliation is 47h.
- **Local execution and Site GUI.** Each Node's VmsSingleton runs `NodeBackupScheduler` against its
  local VmsCfg without waiting for Site: it verifies the target through the local installer task
  (`verify-target --role node`), reports executor/target state via `ReportBackupExecutor`, claims
  the UTC-aligned period (`BeginBackupPeriod`), runs `backup --role node` and records the result
  via `CompleteNodeBackupPeriod` (no barrier flag), backing off exponentially on failure. The Site
  owns desired `node_backup_settings` per node (migration `0031`: enabled, period days, absolute
  target path; writes bump the node config generation) and the last observation
  `node_backup_report`, carried in the Node heartbeat (`NodeConfigExecutionState.node_backup`) and
  the link report sink; enabling requires the Node's report to have verified exactly that target.
  The web exposes `GET/PUT /api/deployment/nodes/{serverId}/backup` and the Deployment panel's
  node detail shows the executor/target chips, verified path, last run and edits the schedule and
  target. Systemd renders the dedicated backup-task user, spool, oneshot/path units and install
  permissions for Node slots as well as Site slots; Compose/Windows packaging of the local task
  remains 47i.
- **Ingest durability.** `video_srv/grpc_layer/fs_client.cpp` persists every closed clip
  (`size_bytes > 0`) to `.fs_ingest_outbox.jsonl` before the first `IngestClip` attempt and keeps
  the record on disk until VmsFs answers success or permanent failure; a kill while queued or in
  flight leaves the record, the next start retries the identical request (same clip path, no new
  clip identity) and only then rewrites the outbox without it. Permanent failures move to
  `.fs_ingest_permanent_failures.jsonl` and leave the outbox. Open-segment notices stay in memory.
  Both files live once at the Node storage base, not on a storage volume root. VmsFs runs a
  startup storage reconciliation (`StorageReconciliation`) comparing the index by
  `(storage_id, relative path)`, the files on every root, the outbox/permanent-failure tails once
  at the storage base and missing volumes/unclosed segments; `ClipCleaner` and
  `StorageSpaceCleaner` refuse to delete until that scan completes **and** the Node write gate
  confirms an explicit `admitted` admission plus a valid `applied` configuration copy, holding the
  pass and retrying later otherwise; anomalies are reported rather than deleted or invented into
  the index.

## Status and limitations (2026-12-29)

- Automated checks: `VmsCfg.Tests` (PostgreSQL: executor/target report and verified-path rules,
  attempt-scoped period claim/complete/idempotency, barrier preparation/drain/fence/confirmation,
  rollback, stale end/clear, expiry, lost-confirmation monitor, Site identity/empty
  seed/import-once/active selection), `VmsMap.Tests` (barrier gate with two replicas, long write
  drain, nested admitted writes, warm negative state across polls, state-store read failure,
  stale signal, new-replica wait/violation, lease expiry, EF interceptors; PostgreSQL participant
  table), `VmsSingleton.Tests` (scheduler verify/claim/pause/monitor/abort/cleanup/retry paths,
  barrier-proof forwarding, target-change refusal and failure backoff, and local task runner,
  including the real `ta-install` CLI through `ProcessBackupTaskRunner` when the sibling
  checkout is built), `TaVmsHost.Tests` (`BackupBundleTests` including round-trip, wrong
  key/tamper/truncation, barrier refusal, ENOSPC temp cleanup and a >2 GiB streamed bundle with
  bounded allocations; `SiteBackupTaskTests` against PostgreSQL when
  `TAVMS_BACKUP_TEST_ADMIN_DSN` is set: round-trip, wrong key/tamper/truncation, restore into a
  clean Site, realm-from-DB checks on the real schema, concurrent realm write excluded by the
  per-database snapshot, retry reuse in a new process, damaged/foreign publication slot refusal,
  ENOSPC and cancellation cleanup, free-space refusal, missing-realm refusal, mismatch rejection,
  journal of wrong key/truncation/non-empty/layout/model/link failures without secrets, restore
  into a PostGIS/extension-provisioned target by the unprivileged owner, mid-restore failure on
  the third database with safe retry cleaning only its own objects, `objects.owner_id` digest and
  broken-reference refusal, installation layout/slot/database/realm mismatch refusal, restore
  gate startup check, journal, target verification, private-tmp target refusal, and the real CLI
  process contract;
  `BackupTaskSpoolTests`: dispatcher/request/result protocol, barrier options and refusal paths;
  renderer tests and `scripts/tests/installation-systemd-test.sh` for the dedicated task
  user/units/permissions). `scripts/tests/installation-keycloak-backup-test.sh`
  runs real Keycloak 26.8.1 containers against PostgreSQL: imports the rendered realm, creates a
  user and role, backs up, restores into a clean Site on a second PostgreSQL prepared with the
  extensions, verifies the restored key material/credentials hashes, a password login (including
  the same signing `kid`), that the restored master and application-realm administrators use the
  destination secrets, that the source administrator passwords are refused, that the temporary
  restore administrator is gone, and that a new user created through the Admin REST API can log
  in.
- The systemd renderer's dedicated backup task was verified live on 2026-12-30 in a disposable
  Ubuntu 24.04 VM: `install.sh`, `systemctl`, the path unit triggering `task-runner` under the
  separate `tavms-<slot>-backup` UID, `verify-target`, a backup of the real Site databases, a
  same-period retry returning the same file, the missing-key error, and `restore` into a clean
  Site on a second PostgreSQL with the real Keycloak CLI (realm user login, target administrator
  secrets accepted, source administrator passwords refused). The task reads only its own
  installation's infrastructure config and never lists `installations/`. Wiring the same local
  task for Compose/Windows and packaging `ta-install` at `<install-prefix>/ta-install` remain to
  be done when the delivery cutover (47i) picks the platform layout; on those layouts the
  executor reads as `unsupported` and the schedule cannot be enabled. The CLI path and the spool
  protocol are tested.
- The barrier is implemented and tested against a real PostgreSQL with two service instances
  sharing the database; a two-process/live Compose run, a real Keycloak realm change during an
  export, and a throughput/pause-duration benchmark were not performed. Keycloak remains an
  uncontrolled writer: R5 proves the real realm schema/key/credential recovery and login on a
  quiesced export, and R6 (stage 07b) reads the Keycloak dump and realm summary from one
  PostgreSQL snapshot under the confirmed barrier; `SiteBackupTaskTests` inserts a realm row
  racing the dump and proves the bundle restores the pre-write snapshot, so a realm change
  during export is excluded rather than half-copied and R1 is closed. The >2 GiB test uses a
  sparse file part; a real 2 GiB database export was not run. The isolated restore was exercised
  against real Keycloak through a container launcher for `TAVMS_KEYCLOAK_BIN` and, on 2026-12-30,
  in the live systemd VM with the installed Keycloak CLI (`restore` verified 5 databases and
  reconciled administrators; restored realm login checked against a temporary Keycloak on the
  restored database). A live service-start refusal under systemd with an existing
  `restore.pending` marker and the Windows host path remain renderer/unit-checked only. On
  2026-12-30 the systemd VM restore discovered the stale maintenance pause/running attempt
  carried by a bundle exported during the pause; the cleanup above is covered by the live
  PostgreSQL `SiteBackupTaskTests` restore fixture (seeded pause, running attempt and enabled
  schedule assert the clean target), while a full systemd restore after that fix was not repeated.
