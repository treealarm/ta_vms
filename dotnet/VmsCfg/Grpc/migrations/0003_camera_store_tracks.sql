-- Record where a camera's analytics saw moving objects and keep that history for the map.
--
-- On by default: a camera without a ground calibration produces no track, so the default is
-- silent until the camera can contribute something. Turning it off is one switch per camera.
-- A NULL never appears here: the column is written from the proto's optional value, and an
-- absent value becomes true on insert (see CameraStorage).
ALTER TABLE camera_setup
  ADD COLUMN store_tracks boolean NOT NULL DEFAULT true;
