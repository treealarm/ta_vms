# Creating a database: name it in `.env`, nothing else

> Moved out of `CLAUDE.md`. This is the full statement, including why
> `docker-entrypoint-initdb.d` is not used; the rule itself lives there.

## Creating a database: name it in `.env`, nothing else

Databases are created by exactly one thing per platform, and both read the same names: in Docker
`scripts/prepare-databases.sh`, run as the `db-init` compose service; on Windows the supervisor
`TaVmsHost` (`../ta_install/windows`), at every start. Each creates **every** database named by a
`POSTGRES_*_DB` variable in the environment. (On Windows there is nothing to cross-check against
the Dapr components either: `TaVmsHost` writes them from the same environment.) So a new service's database is added by putting `POSTGRES_<NAME>_DB` into `.env` (and
`../ta_install/.env`), and by nothing else.

Do **not** go back to `docker-entrypoint-initdb.d`: that hook only fires when the data directory is
initialised from empty, so anything added to it is silently skipped on every deployment that
already has data — which is all of them after the first. And do not hardcode a list of database
names anywhere: names are stamped per tenant (see `multitenant_admin/mt_admin/DbAdmin`), so a fixed
list is wrong by construction.

`DbMigrator` migrates the schema *inside* an existing database; it does not create one. A missing
database now fails fast with a message naming it, instead of retrying "Postgres not ready" forever.

## A database on its own server: `POSTGRES_<NAME>_*`, and the node's `ta_fs`

A database named by `POSTGRES_<NAME>_DB` is created on the server of its own block when
`POSTGRES_<NAME>_HOST/PORT/USER/PASSWORD` are set, and on the shared `POSTGRES_*` server otherwise.
On a node (`TAVMS_ROLE=node`) the block for `ta_fs` — `POSTGRES_FS_HOST/PORT/USER/PASSWORD/DB` — is
required in full and the shared block is never a fallback: on a node `POSTGRES_*` remains the core's
server for `ta_cfg`, `ta_state`, `ta_analytics` and the rest, while `POSTGRES_FS_*` points at the
node's own PostgreSQL on the loopback. The block is written at join into `data/distributed/node.env`
(Linux) or `site.env` (Windows) and is never a DSN; the node package does not carry `POSTGRES_FS_DB`.
`VmsFs` resolves its connection as `VMS_FS_POSTGRES_DSN` → `POSTGRES_DSN` → block/shared on a core
or standalone, and on a node as the explicit `VMS_FS_POSTGRES_DSN` override or the complete
`POSTGRES_FS_*` block (`POSTGRES_DSN` is refused there).

The node's `ta_fs` is created by `node-db-init` (`prepare-databases.sh`, given only `node.env`) on
Linux and by `TaVmsHost` on Windows, before `vmsfs-<node>` starts; the mechanism resolves each
`POSTGRES_*_DB` through its block and creates only the databases present in its environment.

Fan-out listings in `web_srv` (`retention-events`, `source-outages`, `fs activity`, exports) merge
the independent node databases: the order is the key, then `fs_id`, then the row id, the limit is
the merged limit, and the retention events cursor carries the boundary event id as well as the
timestamp, which the local VmsFs query also applies before its own limit. Event ids compare in
UTF-8 byte order on both sides (`COLLATE "C"` locally, `CompareEventIdsUtf8` in the gateway).
Rights filters are pushed into each local query before that limit, and the gateway applies its own
visibility guard before both grouping and choosing the floor, so a hidden row can neither fill a
page nor become the returned cursor. Whenever an instance stopped at its local limit, all shown
groups are re-fetched in batches by the completion pass (also carrying the camera filter) and
their episodes are merged by `(fs_id, event_uuid)`, so a group is complete on first display even
when older episodes were behind the local limit, and an instance absent from the second fan-out
does not erase episodes already fetched. The local query asks for `limit + 1` rows so `HasMore`
is exact. The page is cut at the newest last visible row among instances that stopped at their
local limit (the common floor), and the cursor is built before group completion, so a quiet
instance's older rows cannot skip a busy instance's unseen groups and a completed group cannot
move the cursor back. The cursor is still returned when the floor leaves no visible groups but
more rows remain. Paging is keyset over the rows still present in each database, not a snapshot
across them; the retention events group boundary may overlap rather than drop a group.

The fan-out is best-effort: an unreachable `VmsFs` is skipped for a short cooldown and its rows
are absent from merged answers until it answers again; the response carries no partial flag, so
callers cannot distinguish that temporarily missing node from an empty one. Row UIDs
(`clip_uid`, `event_uuid`, `outage_uid`, `job_uid`) are globally unique UUIDs and are addressed
globally — a duplicate UUID across nodes is only a synthetic test case for deterministic
tie-breaking, not a supported production state.

## Schema files: folded into the baseline until the first commercial release

There has been no commercial release yet, so no database outside a development machine carries a
schema worth preserving. While that holds, every change to a service's schema is written into its
`Grpc/migrations/0000_init.sql` and the database is recreated instead of upgraded; the numbered
files beside it stay folded into the baseline. On 2026-12-08 `VmsCfg` and `VmsMap` were folded this
way; `VmsFs` and `VmsAnalytics` already had a single file.

**From the first commercial release on, the baseline is frozen.** Each schema change is then a new
`000N_<name>.sql` beside it, applied in filename order and recorded in `schema_migrations`;
editing `0000_init.sql` would leave every existing installation on the old schema without a
migration to move it. The migrator's refusal of a pre-baseline database (`VmsDbMigrator`) exists
for exactly that boundary and stays in place.
