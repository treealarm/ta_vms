-- The whole schema of ta_analytics, one baseline. There were no releases carrying data, so the
-- migrations that grew it one feature at a time are folded into this file and the database is
-- recreated instead of upgraded (docs/plans/square-merge/m2.4a-foundation.md).
--
-- Folded again on 2026-12-31, still before any release carrying data.
--
-- camera_id and storage_id are UUIDs, the ids VmsCfg assigns. The crop a detection did not save is
-- NULL.

CREATE EXTENSION IF NOT EXISTS vector;

CREATE TABLE detections (
  id           bigserial   PRIMARY KEY,
  camera_id    uuid        NOT NULL,
  track_id     bigint      NOT NULL,
  kind         text        NOT NULL,
  confidence   real        NOT NULL,
  detected_at  timestamptz NOT NULL,
  -- Crop stored on a shared storage volume: storage_id + path relative to that storage's root.
  crop_path    text        NULL,
  storage_id   uuid        NULL,
  plate_text   text        NULL,
  -- event_id = the group this detection's episode belongs to; event_uuid = the specific episode
  -- (retention_events in ta_fs); object_id = the re-identification label of the physical object.
  event_id     text        NULL,
  event_uuid   uuid        NULL,
  object_id    text        NULL,
  -- When this detection was handed to VmsMap as `analytics-event`. NULL means "not yet" (or
  -- "given up on"): the row is itself the record a crash cannot lose, because it is written in
  -- the same transaction as the detection. The publisher's sweep picks these up; rows older than
  -- an hour are marked without being sent (docs/plans/square-merge/m2.4e-analytics-admin-demo.md).
  map_event_at timestamptz NULL,
  -- External, node-independent identity (the local bigserial stays the internal key).
  uid          uuid        NOT NULL DEFAULT gen_random_uuid(),
  -- The node that wrote the row; crop files stay on that node's storage disk.
  server_id    text        NOT NULL
);

CREATE TABLE detection_embeddings (
  detection_id bigint      PRIMARY KEY REFERENCES detections(id) ON DELETE CASCADE,
  kind         text        NOT NULL,
  dim          integer     NOT NULL,
  -- Which model produced each embedding (analytics.proto DetectionEvent.embedding_model). Vectors of
  -- different models are not comparable, even when they are the same length, so search and the
  -- re-id gallery compare a vector only with vectors of its own model.
  model        text        NOT NULL DEFAULT '',
  embedding    vector      NOT NULL,
  -- Time and camera filters are copied from the detection so the HNSW scan sees the filtered rows.
  camera_id    uuid        NOT NULL,
  detected_at  timestamptz NOT NULL,
  CONSTRAINT detection_embeddings_dim_check CHECK (vector_dims(embedding) = dim)
);

-- Merge operations are stored as the original undirected edges. The canonical object id is the
-- lexicographically smallest id in a connected component (C collation, matching
-- StringComparer.Ordinal in the resolver). Undo deletes an edge, not a flattened alias.
CREATE TABLE object_merges (
  left_id  text COLLATE "C" NOT NULL,
  right_id text COLLATE "C" NOT NULL,
  PRIMARY KEY (left_id, right_id),
  CONSTRAINT object_merges_distinct_ordered CHECK (left_id < right_id)
);

-- The indexer discovers embedding spaces from this registry instead of scanning the archive for
-- DISTINCT kind, model, dim on every start.
CREATE TABLE embedding_spaces (
  kind  text    NOT NULL,
  model text    NOT NULL,
  dim   integer NOT NULL,
  PRIMARY KEY (kind, model, dim)
);

-- The current open session of one object: the group label recent detections reuse while the gap
-- and the maximum duration allow it. Past groups are frozen in detections.event_id and
-- ta_fs retention_events.
CREATE TABLE object_sessions (
  object_id  text COLLATE "C" PRIMARY KEY,
  event_id   text        NOT NULL,
  started_at timestamptz NOT NULL,
  last_seen  timestamptz NOT NULL
);
CREATE INDEX idx_object_sessions_last_seen ON object_sessions (last_seen);

-- Journal of one detection save operation, keyed by (camera_id, track_id, kind, detected_at).
-- Each external stage records its progress here before/after acting, so a retry resumes instead
-- of repeating.
CREATE TABLE detection_deliveries (
  camera_id     uuid        NOT NULL,
  track_id      bigint      NOT NULL,
  kind          text        NOT NULL,
  detected_at   timestamptz NOT NULL,
  -- Resolved object label and selected group: frozen before any external action.
  object_id     text        NULL,
  event_id      text        NULL,
  -- Crop stage: pending -> started (storage_id/crop_path chosen and recorded) -> done.
  crop_state    text        NOT NULL DEFAULT 'pending',
  storage_id    uuid        NULL,
  crop_path     text        NULL,
  -- RetainEvent stage: pending (armed) | skipped (not armed) | started | done | failed.
  retain_state  text        NOT NULL DEFAULT 'pending',
  event_uuid    uuid        NULL,
  detection_id  bigint      NULL REFERENCES detections(id) ON DELETE CASCADE,
  server_id     text        NOT NULL,
  PRIMARY KEY (camera_id, track_id, kind, detected_at),
  CONSTRAINT detection_deliveries_crop_state_check
    CHECK (crop_state IN ('pending', 'started', 'done')),
  CONSTRAINT detection_deliveries_retain_state_check
    CHECK (retain_state IN ('pending', 'started', 'done', 'failed', 'skipped'))
);
CREATE UNIQUE INDEX idx_detection_deliveries_detection
  ON detection_deliveries (detection_id);
-- Abandoned partial operations (detection_id IS NULL) for the background cleanup.
CREATE INDEX idx_detection_deliveries_abandoned
  ON detection_deliveries (detected_at) WHERE detection_id IS NULL;

-- Plan 47d §3: durable tombstone for a camera whose analytics history is being purged. Written
-- before any detection row is deleted, it filters a delayed detection tail and survives restarts.
CREATE TABLE device_history_tombstone (
  camera_id uuid        PRIMARY KEY,
  purged_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX idx_detections_camera_ts ON detections (camera_id, detected_at DESC);
CREATE INDEX idx_detections_plate_text ON detections (plate_text) WHERE plate_text IS NOT NULL;
CREATE INDEX idx_detections_event ON detections (event_id);
CREATE INDEX idx_detections_event_uuid ON detections (event_uuid);
CREATE INDEX idx_detections_object_id ON detections (object_id);
-- The publisher's sweep asks only for what has not been handed to the map; a partial index keeps
-- it proportional to the unpublished backlog, not to the archive.
CREATE INDEX idx_detections_unpublished ON detections (id) WHERE map_event_at IS NULL;
CREATE UNIQUE INDEX idx_detections_uid ON detections (uid);

CREATE INDEX idx_detection_embeddings_space ON detection_embeddings (kind, model, dim);
-- Serves the other-model count and exact btree scans on a narrow time window.
CREATE INDEX idx_detection_embeddings_kind_time
  ON detection_embeddings (kind, detected_at) INCLUDE (model, camera_id);
-- A single-camera filter over the whole archive underfills HNSW iterative scan; this index lets
-- the planner run an exact scan over that camera's few rows instead.
CREATE INDEX idx_detection_embeddings_kind_camera_time
  ON detection_embeddings (kind, camera_id, detected_at);

CREATE INDEX idx_object_merges_right ON object_merges (right_id, left_id);
