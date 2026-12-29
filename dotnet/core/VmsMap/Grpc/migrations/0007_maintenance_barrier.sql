-- Plan 47abc R1: VmsMap's side of the Site backup barrier. Each replica heartbeats in its own
-- table, records the barrier version it drained and a violation if a barrier began while it was
-- migrating. VmsCfg receives the aggregated confirmation through the shared state store; no other
-- service reads this table.

CREATE TABLE maintenance_participant (
  instance_id       uuid        PRIMARY KEY,
  instance_key      text        NOT NULL,
  registered_at     timestamptz NOT NULL DEFAULT now(),
  heartbeat_at      timestamptz NOT NULL DEFAULT now(),
  expires_at        timestamptz NOT NULL,
  drained_version   bigint      NOT NULL DEFAULT 0,
  violation_version bigint      NOT NULL DEFAULT 0
);

CREATE INDEX idx_maintenance_participant_expires ON maintenance_participant (expires_at);
