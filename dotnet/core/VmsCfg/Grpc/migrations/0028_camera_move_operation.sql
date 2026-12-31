-- Plan 47d §3: moving a camera between nodes is a Site operation with an id and phases, not a
-- single declarative update. The camera carries a monotonic assignment revision; ownership
-- intervals preserve which node/fs owned each revision range so history routing and old archive
-- roots survive a move. Node-local tables hold durable fences and per-executor stop confirmations.

ALTER TABLE camera_setup
  ADD COLUMN assignment_revision bigint NOT NULL DEFAULT 1
  CHECK (assignment_revision > 0);

-- A revision is monotonic. A direct change of the owning node must advance it even if a caller
-- forgot to do so explicitly; moving it backwards is always refused.
CREATE FUNCTION camera_setup_assignment_revision_guard() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF NEW.assignment_revision IS NULL OR NEW.assignment_revision <= 0 THEN
    RAISE EXCEPTION 'camera % assignment_revision must be positive', OLD.camera_id;
  END IF;
  IF NEW.assignment_revision < OLD.assignment_revision THEN
    RAISE EXCEPTION 'camera % assignment_revision cannot go backwards: % -> %',
      OLD.camera_id, OLD.assignment_revision, NEW.assignment_revision;
  END IF;
  -- A move operation allocates the next revision when it starts stopping the old owner and
  -- switches server_id at that already-allocated revision. Any other direct node change must still
  -- advance the revision, so a write path that forgot it cannot reuse the old boundary.
  IF OLD.server_id IS DISTINCT FROM NEW.server_id
     AND NEW.assignment_revision <= OLD.assignment_revision THEN
    IF EXISTS (
      SELECT 1 FROM camera_move_operation m
      WHERE m.camera_id = NEW.camera_id
        AND m.assignment_revision = NEW.assignment_revision
        AND m.from_server_id = OLD.server_id
        AND m.to_server_id = NEW.server_id
        AND m.phase = 'stopping_old') THEN
      NEW.assignment_revision := OLD.assignment_revision;
    ELSE
      NEW.assignment_revision := OLD.assignment_revision + 1;
    END IF;
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER camera_setup_assignment_revision_guard
  BEFORE UPDATE ON camera_setup
  FOR EACH ROW EXECUTE FUNCTION camera_setup_assignment_revision_guard();

-- Ownership intervals are keyed by assignment revision, not wall-clock time. A move closes the
-- old interval at the new revision boundary and opens the new one from it. Rows of a deleted
-- camera are kept: the archive on the old node still belongs to its owner.
CREATE TABLE camera_assignment_interval (
  camera_id     uuid        NOT NULL,
  server_id     text        NOT NULL,
  fs_id         text        NOT NULL DEFAULT '',
  from_revision bigint      NOT NULL CHECK (from_revision > 0),
  to_revision   bigint      NULL,
  started_at    timestamptz NOT NULL DEFAULT now(),
  ended_at      timestamptz NULL,
  PRIMARY KEY (camera_id, from_revision),
  CHECK (to_revision IS NULL OR to_revision > from_revision)
);

CREATE UNIQUE INDEX idx_camera_assignment_interval_open
  ON camera_assignment_interval (camera_id)
  WHERE to_revision IS NULL;

CREATE FUNCTION camera_assignment_interval_node_fs(server_id text) RETURNS text
LANGUAGE sql STABLE AS $$
  SELECT COALESCE(
    (SELECT n.fs_id FROM media_server_node n WHERE n.server_id = $1),
    '');
$$;

CREATE FUNCTION camera_setup_assignment_interval_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  fs text;
BEGIN
  IF TG_OP = 'DELETE' THEN
    UPDATE camera_assignment_interval
    SET ended_at = COALESCE(ended_at, now())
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

CREATE TRIGGER camera_setup_assignment_interval
  AFTER INSERT OR UPDATE OR DELETE ON camera_setup
  FOR EACH ROW EXECUTE FUNCTION camera_setup_assignment_interval_trigger();

INSERT INTO camera_assignment_interval
  (camera_id, server_id, fs_id, from_revision, to_revision, started_at)
SELECT c.camera_id, c.server_id, camera_assignment_interval_node_fs(c.server_id),
       c.assignment_revision, NULL, now()
FROM camera_setup c
ON CONFLICT (camera_id, from_revision) DO NOTHING;

-- One active move per camera; history stays after completion or cancellation.
CREATE TABLE camera_move_operation (
  move_id             uuid        PRIMARY KEY,
  camera_id           uuid        NOT NULL,
  from_server_id      text        NOT NULL,
  to_server_id        text        NOT NULL,
  assignment_revision bigint      NOT NULL CHECK (assignment_revision > 0),
  target_storage_ids  uuid[]      NOT NULL DEFAULT '{}',
  required_executors  text[]      NOT NULL DEFAULT '{}',
  phase               text        NOT NULL
    CHECK (phase IN ('preparing', 'stopping_old', 'completed', 'cancelled', 'failed')),
  detail              text        NOT NULL DEFAULT '',
  created_at          timestamptz NOT NULL DEFAULT now(),
  updated_at          timestamptz NOT NULL DEFAULT now(),
  completed_at        timestamptz NULL,
  cancelled_at        timestamptz NULL
);

CREATE UNIQUE INDEX idx_camera_move_operation_active
  ON camera_move_operation (camera_id)
  WHERE phase IN ('preparing', 'stopping_old');

CREATE INDEX idx_camera_move_operation_phase
  ON camera_move_operation (phase, from_server_id);

-- Site-side per-executor acknowledgements reported by the old Node. A move advances only when the
-- Node reports all required executors stopped at the operation's revision.
CREATE TABLE camera_move_stop_confirmation (
  move_id             uuid        NOT NULL REFERENCES camera_move_operation(move_id) ON DELETE CASCADE,
  server_id           text        NOT NULL,
  executor_id         text        NOT NULL CHECK (length(executor_id) > 0),
  assignment_revision bigint      NOT NULL CHECK (assignment_revision > 0),
  error               text        NOT NULL DEFAULT '',
  updated_at          timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (move_id, server_id, executor_id)
);

-- Node-local durable assignment fence. revision is the highest assignment revision this Node has
-- seen for the camera and never decreases; an older snapshot or command/fact addressed to an older
-- revision is refused even after a restart. stop_move_id is set while the old execution must
-- stop and is cleared only by a newer declaration (cancellation or a resumed assignment).
CREATE TABLE node_camera_assignment_fence (
  camera_id         uuid        PRIMARY KEY,
  revision          bigint      NOT NULL CHECK (revision > 0),
  stop_move_id      uuid        NULL,
  stop_revision     bigint      NULL,
  required_executors text[]     NOT NULL DEFAULT '{}',
  updated_at        timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_camera_assignment_stop (
  move_id             uuid        NOT NULL,
  camera_id           uuid        NOT NULL,
  assignment_revision bigint      NOT NULL CHECK (assignment_revision > 0),
  executor_id         text        NOT NULL CHECK (length(executor_id) > 0),
  error               text        NOT NULL DEFAULT '',
  updated_at          timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (move_id, executor_id)
);
