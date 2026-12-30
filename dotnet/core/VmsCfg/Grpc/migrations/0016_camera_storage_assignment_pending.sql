-- Durable request for the default storage assignment of a created camera.
--
-- A camera created while its node has no compatible volume must still get one once a volume
-- exists. The camera declaration and the request commit together; the repeatable completion
-- inserts camera_storage and bumps the camera's config_revision in one transaction, then drops
-- the request, so a restart between the steps (or a lost announcement) converges to the same
-- result.
CREATE TABLE camera_storage_assignment_pending (
  camera_id uuid PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE
);
