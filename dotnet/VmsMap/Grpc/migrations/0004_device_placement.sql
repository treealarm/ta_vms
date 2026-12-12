-- D5: one placement table for every device kind.
--
-- `camera_placement` held the camera id, the reference flag and the camera's geometry in one row.
-- A device's place on a map is not a camera fact, so the row becomes `device_placement` and the
-- camera's geometry moves to `camera_geometry`: another kind has a place and no geometry, and the
-- geometry of a future kind (a radar) will be its own table rather than columns nobody reads.
--
-- The baseline is left as it was; this file copies the rows and drops the old table. The device id
-- is not a foreign key: devices live in VmsCfg's database, and the map checks the registry when a
-- placement is written.

CREATE TABLE device_placement (
  object_id    uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  device_id    uuid NOT NULL,
  is_reference boolean NOT NULL DEFAULT true
);
CREATE INDEX idx_device_placement_device ON device_placement (device_id);
CREATE UNIQUE INDEX idx_device_placement_reference
  ON device_placement (device_id) WHERE is_reference;

CREATE TABLE camera_geometry (
  object_id   uuid PRIMARY KEY REFERENCES device_placement (object_id) ON DELETE CASCADE,
  height_m    double precision NOT NULL DEFAULT 3,
  heading_deg double precision NOT NULL DEFAULT 0,
  hfov_deg    double precision NOT NULL DEFAULT 60,
  range_m     double precision NOT NULL DEFAULT 30
);

INSERT INTO device_placement (object_id, device_id, is_reference)
  SELECT object_id, camera_id, is_reference FROM camera_placement;

INSERT INTO camera_geometry (object_id, height_m, heading_deg, hfov_deg, range_m)
  SELECT object_id, height_m, heading_deg, hfov_deg, range_m FROM camera_placement;

DROP TABLE camera_placement;
