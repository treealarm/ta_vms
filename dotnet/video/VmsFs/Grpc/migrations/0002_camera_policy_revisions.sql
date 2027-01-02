-- Plan 47e §1: the last confirmed recording policy snapshot now also carries the camera
-- assignment revision and each stream's manual override revision, so a retain event recorded
-- while VmsCfg is only reachable through its snapshot still captures the fact-time revisions.
ALTER TABLE camera_policy_snapshots
  ADD COLUMN assignment_revision bigint NOT NULL DEFAULT 0,
  ADD COLUMN override_revision   bigint NOT NULL DEFAULT 0;
