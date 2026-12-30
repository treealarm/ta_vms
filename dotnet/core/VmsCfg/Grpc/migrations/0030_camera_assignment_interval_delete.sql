-- Plan 47d §3: deleting a camera closes its open ownership interval at the next revision instead of
-- leaving to_revision NULL. A closed interval releases the unique open-interval slot, so a later
-- incarnation of the same camera id (or a purge followed by re-creation) can open a new interval
-- while history routing still sees the deleted owner's range as ended at its last revision.
CREATE OR REPLACE FUNCTION camera_setup_assignment_interval_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  fs text;
BEGIN
  IF TG_OP = 'DELETE' THEN
    UPDATE camera_assignment_interval
    SET to_revision = COALESCE(
          to_revision,
          GREATEST(from_revision, OLD.assignment_revision) + 1),
        ended_at = COALESCE(ended_at, now())
    WHERE camera_id = OLD.camera_id AND to_revision IS NULL;
    RETURN OLD;
  END IF;

  IF TG_OP = 'INSERT' THEN
    fs := camera_assignment_interval_node_fs(NEW.server_id);
    INSERT INTO camera_assignment_interval
      (camera_id, server_id, fs_id, from_revision, to_revision, started_at)
    VALUES (NEW.camera_id, NEW.server_id, fs, NEW.assignment_revision, NULL, now())
    ON CONFLICT (camera_id, from_revision) DO NOTHING;
    RETURN NEW;
  END IF;

  IF OLD.server_id IS DISTINCT FROM NEW.server_id THEN
    UPDATE camera_assignment_interval
    SET to_revision = NEW.assignment_revision, ended_at = now()
    WHERE camera_id = NEW.camera_id AND to_revision IS NULL
      AND from_revision < NEW.assignment_revision;
    fs := camera_assignment_interval_node_fs(NEW.server_id);
    INSERT INTO camera_assignment_interval
      (camera_id, server_id, fs_id, from_revision, to_revision, started_at)
    VALUES (NEW.camera_id, NEW.server_id, fs, NEW.assignment_revision, NULL, now())
    ON CONFLICT (camera_id, from_revision) DO NOTHING;
  ELSE
    fs := camera_assignment_interval_node_fs(NEW.server_id);
    UPDATE camera_assignment_interval
    SET fs_id = fs
    WHERE camera_id = NEW.camera_id AND to_revision IS NULL AND fs_id <> fs;
  END IF;
  RETURN NEW;
END;
$$;
