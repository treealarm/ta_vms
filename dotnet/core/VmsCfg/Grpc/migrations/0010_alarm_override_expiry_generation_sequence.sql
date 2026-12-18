-- Keep alarm expiry generations unique across deletions.
--
-- A pending row is deleted on acknowledgement; restarting the counter at 1 for the next expiry
-- would let a delayed acknowledgement of the old generation delete it (ABA). A sequence shared by
-- the table never reuses a value after a row is removed.
CREATE SEQUENCE alarm_override_expiry_generation_seq;

SELECT setval(
  'alarm_override_expiry_generation_seq',
  COALESCE((SELECT max(generation) FROM alarm_override_expiry_pending), 0) + 1,
  false);

ALTER TABLE alarm_override_expiry_pending
  ALTER COLUMN generation SET DEFAULT nextval('alarm_override_expiry_generation_seq');
