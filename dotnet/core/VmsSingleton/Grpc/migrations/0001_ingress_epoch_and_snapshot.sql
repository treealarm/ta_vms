-- Plan 47e §3.1: the ingress condition state keeps the per-part fact key's last contact and state,
-- the epoch-change boundary (retired epochs instead of ordering epoch UUIDs) and the separate
-- snapshot revision so a snapshot without seq never interferes with event sequencing.
ALTER TABLE ingress_fact
  ADD COLUMN snapshot_revision bigint NOT NULL DEFAULT 0 CHECK (snapshot_revision >= 0),
  ADD COLUMN state             text   NULL;

ALTER TABLE condition_state
  ADD COLUMN state                  text     NULL,
  ADD COLUMN retired_epochs         text[]   NOT NULL DEFAULT '{}',
  ADD COLUMN epoch_changed_at       timestamptz NULL,
  ADD COLUMN last_snapshot_revision bigint   NOT NULL DEFAULT 0 CHECK (last_snapshot_revision >= 0);

ALTER TABLE reaction_transition
  ADD COLUMN from_state text NULL,
  ADD COLUMN to_state   text NULL;
