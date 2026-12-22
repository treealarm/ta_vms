-- Which device a map node belongs to, kept after the node is removed. It is the list of object ids
-- whose journal rows and closed alarms are the device's history: used to read history from the
-- trash and to purge it when the device is permanently deleted.
--
-- Accumulative on purpose: a device restored and trashed again may have had different parts, and
-- the history of the old parts still belongs to it. Rows are removed only when the history purge
-- finishes.

CREATE TABLE device_history_subject (
  source_kind text NOT NULL,
  source_id   uuid NOT NULL,
  object_id   uuid NOT NULL,
  PRIMARY KEY (source_kind, source_id, object_id)
);

CREATE INDEX idx_device_history_subject_object ON device_history_subject (object_id);
