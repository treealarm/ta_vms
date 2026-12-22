-- Object ids of a device whose history has been purged. It closes the gap between deleting the
-- last device_history_subject row (the purge-progress marker) and VmsCfg removing the device row:
-- a late journal event or alarm transition must still be rejected for that object id. The gate
-- always allows a writer when the object has a live device_node row, so a restored or newly
-- created device with the same id is writable again.

CREATE TABLE device_history_tombstone (
  source_kind text NOT NULL,
  source_id   uuid NOT NULL,
  object_id   uuid NOT NULL,
  PRIMARY KEY (source_kind, source_id, object_id)
);

CREATE INDEX idx_device_history_tombstone_object ON device_history_tombstone (object_id);
