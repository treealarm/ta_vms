-- Plan 47d §1: separate the manual stream override from the local alarm override lease.
--
-- override_profile_id is the manual intent owned by the Site; override_revision advances only
-- when that intent actually changes (including an explicit clear), so a repeated command or an
-- unrelated edit keeps the revision and cannot cancel a local alarm lease on apply. The local
-- alarm deadline is not part of the Site manual override representation.
ALTER TABLE camera_stream
  ADD COLUMN override_revision bigint NOT NULL DEFAULT 0 CHECK (override_revision >= 0);

-- Old alarm overrides shared override_profile_id with the built-in continuous profile. Split them
-- back to a deadline-only alarm and give remaining real manual overrides a starting revision.
UPDATE camera_stream
SET override_profile_id = NULL
WHERE alarm_override_until IS NOT NULL;

UPDATE camera_stream
SET override_revision = 1
WHERE override_profile_id IS NOT NULL;
