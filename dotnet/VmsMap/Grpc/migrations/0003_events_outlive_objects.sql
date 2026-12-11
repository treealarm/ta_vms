-- The journal and closed alarms belong to the device, not to the tree row that stands for it.
--
-- A deleted device keeps its history: the canonical node id is deterministic, so recreating the
-- same device id brings the same node back and the old rows join it again. Open alarms and live
-- states are the current picture, not history, and the removal path deletes the open alarms
-- explicitly (a closed one is a finished episode, and a partial unique index on open rows would
-- otherwise block the same dedup_key after a restore).
--
-- The indexes stay: idx_events_object_id and idx_events_object_ts_id still serve the journal, and
-- the alarms dedup index is unaffected.
ALTER TABLE events DROP CONSTRAINT events_object_id_fkey;
ALTER TABLE alarms DROP CONSTRAINT alarms_object_id_fkey;
