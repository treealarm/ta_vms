-- Plan 47e §1: monotonic per-stream runtime counter carried in the recording decision version.
-- Every update that can change the effective recording decision (profile assignment, manual
-- override, the local alarm lease, recordable/disabled flags) advances it; schedule boundaries
-- and runtime notifications advance it from VmsCfg's own runtime paths. runtime_changed_at is
-- the observation time shown on the Node card.
ALTER TABLE camera_stream
  ADD COLUMN runtime_counter bigint NOT NULL DEFAULT 0 CHECK (runtime_counter >= 0),
  ADD COLUMN runtime_changed_at timestamptz NOT NULL DEFAULT now();

CREATE FUNCTION camera_stream_bump_runtime_counter() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  NEW.runtime_counter := OLD.runtime_counter + 1;
  NEW.runtime_changed_at := now();
  RETURN NEW;
END;
$$;

CREATE TRIGGER camera_stream_runtime_counter_bump
BEFORE UPDATE ON camera_stream
FOR EACH ROW
WHEN (OLD.recording_profile_id IS DISTINCT FROM NEW.recording_profile_id
   OR OLD.override_profile_id IS DISTINCT FROM NEW.override_profile_id
   OR OLD.alarm_override_until IS DISTINCT FROM NEW.alarm_override_until
   OR OLD.recordable IS DISTINCT FROM NEW.recordable
   OR OLD.disabled IS DISTINCT FROM NEW.disabled)
EXECUTE FUNCTION camera_stream_bump_runtime_counter();
