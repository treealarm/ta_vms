-- Plan 47e §1: local durable job for bringing a committed retention episode's alarm override to
-- the media server. Written in the same transaction as the episode and its 47g outbox fact, so a
-- crash between the commit and the executor call leaves the job to be retried from the database.
-- The expected assignment and manual-override revisions are captured at fact time: a newer
-- manual command or assignment makes the job stale instead of resurrecting a cleared lease.
CREATE TABLE alarm_recording_jobs (
  event_uuid              uuid        NOT NULL REFERENCES retention_events(event_uuid) ON DELETE CASCADE,
  revision                bigint      NOT NULL CHECK (revision > 0),
  camera_id               uuid        NOT NULL,
  stream_name             text        NULL,
  until                   timestamptz NOT NULL,
  assignment_revision     bigint      NOT NULL DEFAULT 0,
  override_revisions      jsonb       NOT NULL DEFAULT '{}'::jsonb,
  created_at              timestamptz NOT NULL DEFAULT now(),
  completed_at            timestamptz NULL,
  completed_reason        text        NOT NULL DEFAULT '',
  attempts                integer     NOT NULL DEFAULT 0,
  last_error              text        NOT NULL DEFAULT '',
  PRIMARY KEY (event_uuid, revision)
);

CREATE INDEX idx_alarm_recording_jobs_pending
  ON alarm_recording_jobs (created_at, event_uuid)
  WHERE completed_at IS NULL;
