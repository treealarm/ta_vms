-- Release D2: drop the arming columns the map used to import from VmsCfg.
--
-- A camera's arming mode and an input's alarm rule are logical object settings and live in
-- VmsMap's device_object_settings. Release D1 imported the old rows once; the map recorded a
-- successful import with the state-store key `object-settings-seeded`.
--
-- Deployment precondition: before installing this release on an existing installation, verify
-- that `object-settings-seeded` is `1` in the Dapr state store and that the expected settings are
-- present in `device_object_settings`. Without the marker the D1 import did not finish.
--
-- VmsCfg enforces the marker automatically: before migrations run, it refuses to start when the
-- legacy columns are still present with non-default values and the marker is absent, so this file
-- cannot drop the only copy of settings the map has not imported yet.
--
-- `camera_states` stays for the effective `armed` flag the map writes; `device_settings` stays
-- for the camera part's display name.

ALTER TABLE camera_states DROP COLUMN arm_mode;

ALTER TABLE device_settings
  DROP COLUMN arm_mode,
  DROP COLUMN trigger_on,
  DROP COLUMN alarm_enabled;
