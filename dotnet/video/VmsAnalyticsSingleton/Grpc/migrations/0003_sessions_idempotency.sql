-- Stage 3 of docs/future_plans/15-distributed-analytics.md: event grouping lives in PostgreSQL
-- and the whole detection save operation is idempotent by a stable delivery key.
--
-- No backward compatibility is kept: sessions were process-local and lost on restart, and old
-- detections already carry their frozen event_id, so neither table is backfilled.

-- The current open session of one object: the group label recent detections reuse while the gap
-- and the maximum duration allow it. Not a history: past groups are already frozen in
-- detections.event_id and in ta_fs retention_events.
CREATE TABLE object_sessions (
  object_id  text COLLATE "C" PRIMARY KEY,
  event_id   text        NOT NULL,
  started_at timestamptz NOT NULL,
  last_seen  timestamptz NOT NULL
);
CREATE INDEX idx_object_sessions_last_seen ON object_sessions (last_seen);

-- Journal of one detection save operation, keyed by (camera_id, track_id, kind, detected_at).
-- The key is stable across redeliveries: camera_id, track_id and kind come from the event, and
-- detected_at is the worker's frame timestamp, not the receive time. Each external stage records
-- its progress here before/after acting, so a retry resumes instead of repeating.
CREATE TABLE detection_deliveries (
  camera_id     uuid        NOT NULL,
  track_id      bigint      NOT NULL,
  kind          text        NOT NULL,
  detected_at   timestamptz NOT NULL,
  -- Resolved object label and selected group: frozen before any external action.
  object_id     text        NULL,
  event_id      text        NULL,
  -- Crop stage: pending -> started (storage_id/crop_path chosen and recorded) -> done.
  -- done with NULL fields means "no crop" (no JPEG, no storage, or the write failed).
  crop_state    text        NOT NULL DEFAULT 'pending',
  storage_id    uuid        NULL,
  crop_path     text        NULL,
  -- RetainEvent stage: pending (armed) | skipped (not armed) | started | done | failed.
  -- started means the call was begun (or may have been); retrying it is safe because VmsFs
  -- deduplicates RetainEvent by delivery_key.
  retain_state  text        NOT NULL DEFAULT 'pending',
  event_uuid    uuid        NULL,
  -- The finished detection row; NULL until the operation completes. The cascade removes the
  -- journal row together with the detection (CropJanitor, DetectionHistoryPurger) or the
  -- finished operation.
  detection_id  bigint      NULL REFERENCES detections(id) ON DELETE CASCADE,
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
