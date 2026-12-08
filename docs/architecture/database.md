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

## Schema files: folded into the baseline until the first commercial release

There has been no commercial release yet, so no database outside a development machine carries a
schema worth preserving. While that holds, every change to a service's schema is written into its
`Grpc/migrations/0000_init.sql` and the database is recreated instead of upgraded; the numbered
files beside it stay folded into the baseline. On 2026-12-08 `VmsCfg` and `VmsMap` were folded this
way; `VmsFs` and `VmsAnalyticsSingleton` already had a single file.

**From the first commercial release on, the baseline is frozen.** Each schema change is then a new
`000N_<name>.sql` beside it, applied in filename order and recorded in `schema_migrations`;
editing `0000_init.sql` would leave every existing installation on the old schema without a
migration to move it. The migrator's refusal of a pre-baseline database (`VmsDbMigrator`) exists
for exactly that boundary and stays in place.
