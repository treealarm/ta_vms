-- Plan 47d §3: durable tombstone for a camera whose analytics history is being purged. Written
-- before any detection row is deleted, it filters a delayed detection tail and survives restarts.
-- A genuinely new camera incarnation clears it when its watch starts again.
CREATE TABLE device_history_tombstone (
  camera_id uuid        PRIMARY KEY,
  purged_at timestamptz NOT NULL DEFAULT now()
);
