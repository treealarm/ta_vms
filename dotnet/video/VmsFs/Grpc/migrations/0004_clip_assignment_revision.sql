-- Plan 47d §3: facts carry the camera assignment revision that produced them. Ownership is
-- fenced by revision, not by wall-clock time; a late edge import into an older time range stays
-- valid under the camera's current assignment revision.
ALTER TABLE clips
  ADD COLUMN assignment_revision bigint NOT NULL DEFAULT 1
  CHECK (assignment_revision > 0);
