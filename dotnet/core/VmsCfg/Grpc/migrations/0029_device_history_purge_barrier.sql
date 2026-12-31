-- Plan 47d §3: the final history purge of a device keeps its `deleting` status until every known
-- owner of the device's intervals and queues confirmed that history writing stopped, or a
-- permanently retired node's carrier fate was confirmed by an administrator. The Site owns the
-- durable barrier and confirmations; a Node keeps its own immutable tombstone so an old snapshot
-- cannot revive a purged device, and reports its executor stop confirmations over the link.

-- Site: one barrier per device being purged, created in the transaction that moves it to deleting.
CREATE TABLE device_purge_barrier (
  device_id         uuid        PRIMARY KEY,
  kind              text        NOT NULL CHECK (length(kind) > 0),
  device_generation uuid        NOT NULL,
  created_at        timestamptz NOT NULL DEFAULT now()
);

-- Site: required owner rows. assignment_revision is the highest camera assignment revision that
-- this server owned (for a camera); it fences the delayed fact tail of that owner.
CREATE TABLE device_purge_owner (
  device_id           uuid        NOT NULL REFERENCES device_purge_barrier(device_id) ON DELETE CASCADE,
  server_id           text        NOT NULL CHECK (length(server_id) > 0),
  executor_id         text        NOT NULL CHECK (length(executor_id) > 0),
  assignment_revision bigint      NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  confirmed_at        timestamptz NULL,
  error               text        NOT NULL DEFAULT '',
  updated_at          timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (device_id, server_id, executor_id)
);

-- Site: an administrator's confirmation about what happened to the storage/media of a node that
-- permanently left the deployment (no active media_server_node row) and cannot report itself.
CREATE TABLE device_purge_carrier_disposition (
  device_id    uuid        NOT NULL REFERENCES device_purge_barrier(device_id) ON DELETE CASCADE,
  server_id    text        NOT NULL CHECK (length(server_id) > 0),
  disposition  text        NOT NULL
               CHECK (disposition IN ('archive_deleted', 'archive_retained', 'archive_transferred')),
  confirmed_by text        NOT NULL CHECK (length(confirmed_by) > 0),
  confirmed_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (device_id, server_id)
);

-- Node: durable purge tombstone, written before local device rows are removed and kept across
-- restarts. A stale snapshot with the same device generation cannot lift it; a genuinely new
-- incarnation (a different generation) replaces it.
CREATE TABLE node_device_purge_tombstone (
  device_id           uuid        PRIMARY KEY,
  kind                text        NOT NULL CHECK (length(kind) > 0),
  device_generation   uuid        NOT NULL,
  assignment_revision bigint      NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  required_executors  text[]      NOT NULL DEFAULT '{}',
  created_at          timestamptz NOT NULL DEFAULT now(),
  updated_at          timestamptz NOT NULL DEFAULT now()
);

-- Node: per-executor stop confirmations for a purge barrier, reported to the Site heartbeat.
CREATE TABLE node_device_purge_stop (
  device_id    uuid        NOT NULL REFERENCES node_device_purge_tombstone(device_id) ON DELETE CASCADE,
  executor_id  text        NOT NULL CHECK (length(executor_id) > 0),
  error        text        NOT NULL DEFAULT '',
  updated_at   timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (device_id, executor_id)
);

-- Backfill barriers for devices already in deleting when this migration runs: intervals give the
-- historical owners and the current camera revision closes the still-open interval.
INSERT INTO device_purge_barrier (device_id, kind, device_generation)
SELECT d.id, d.kind, d.generation
FROM device d
WHERE d.status = 'deleting'
ON CONFLICT (device_id) DO NOTHING;

WITH owner_rows AS (
  SELECT d.id AS device_id,
         i.server_id,
         i.fs_id AS interval_fs_id,
         n.fs_id AS node_fs_id,
         n.onvif_id,
         n.analytics_id,
         CASE
           WHEN i.to_revision IS NULL
             THEN COALESCE(cs.assignment_revision, i.from_revision)
           ELSE GREATEST(i.to_revision - 1, i.from_revision)
         END AS owned_revision
  FROM device d
  JOIN camera_assignment_interval i ON i.camera_id = d.id
  LEFT JOIN camera_setup cs ON cs.camera_id = d.id
  LEFT JOIN media_server_node n ON n.server_id = i.server_id
  WHERE d.status = 'deleting' AND d.kind = 'camera'
),
executor_revisions AS (
  SELECT device_id, server_id, server_id AS executor_id, owned_revision FROM owner_rows
  UNION ALL
  SELECT device_id, server_id, COALESCE(NULLIF(interval_fs_id, ''), NULLIF(node_fs_id, '')), owned_revision
  FROM owner_rows
  WHERE COALESCE(NULLIF(interval_fs_id, ''), NULLIF(node_fs_id, '')) IS NOT NULL
  UNION ALL
  SELECT device_id, server_id, onvif_id, owned_revision FROM owner_rows
  WHERE COALESCE(onvif_id, '') <> ''
  UNION ALL
  SELECT device_id, server_id, analytics_id, owned_revision FROM owner_rows
  WHERE COALESCE(analytics_id, '') <> ''
)
INSERT INTO device_purge_owner (device_id, server_id, executor_id, assignment_revision)
SELECT device_id, server_id, executor_id, MAX(owned_revision)
FROM executor_revisions
GROUP BY device_id, server_id, executor_id
ON CONFLICT (device_id, server_id, executor_id) DO NOTHING;
