-- Durable outbox for the runtime announcement after an alarm recording override expires.
--
-- ExpireAlarmOverrides clears the override on camera_stream before the notification is published.
-- A cleared row no longer looks expired, so without a persisted marker a VmsSingleton restart
-- between clearing and publishing would lose the announcement and leave video_srv recording
-- continuously until the next unrelated event. The row is inserted by the same statement that
-- clears the override and deleted once NotifyCameraRuntimeChanged has published it.
--
-- One row per camera: the announcement addresses cameras, not streams, and covers every stream
-- whose override expired in the same sweep.
CREATE TABLE alarm_override_expiry_pending (
  camera_id uuid PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE
);
