-- The retention window of an episode is fixed when the episode is created. Camera profiles change
-- and cameras disappear from VmsCfg; neither may move the boundaries of an alarm window that
-- already existed. Readers take pre_record_seconds and post_record_seconds from the row itself.
--
-- Existing rows predate per-event policy. 30 is the fallback they were read with, kept as the
-- default only through the backfill below; it is not a recovered historical policy. The default
-- is dropped immediately afterwards, so the code always writes both values explicitly.
ALTER TABLE retention_events
  ADD COLUMN pre_record_seconds  integer NOT NULL DEFAULT 30,
  ADD COLUMN post_record_seconds integer NOT NULL DEFAULT 30;

ALTER TABLE retention_events
  ALTER COLUMN pre_record_seconds  DROP DEFAULT,
  ALTER COLUMN post_record_seconds DROP DEFAULT;
