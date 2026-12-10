-- Device registry (D1). A device is identified by its id, kind and integration; the camera is the
-- only core-owned kind today, and its detail stays in camera_setup with camera_id as the key.
--
-- instance_app_id is the explicit assignment to one integration instance. It is nullable because
-- a built-in kind may exist before any adapter registers; the composite foreign key clears the
-- assignment when the instance row goes away, without touching the device's identity.

CREATE TABLE device (
  id              uuid        PRIMARY KEY,
  kind            text        NOT NULL,
  integration     text        NOT NULL,
  name            text        NOT NULL DEFAULT '',
  enabled         boolean     NOT NULL DEFAULT true,
  generation      uuid        NOT NULL,
  config_revision bigint      NOT NULL DEFAULT 1,
  created_at      timestamptz NOT NULL DEFAULT now(),
  instance_app_id text        NULL,
  CHECK (kind ~ '^[a-z][a-z0-9_]*$'),
  CHECK (integration ~ '^[a-z][a-z0-9_]*$'),
  CHECK (config_revision > 0)
);

CREATE INDEX idx_device_kind_name ON device (kind, name, id);
CREATE INDEX idx_device_kind_id ON device (kind, id);
CREATE INDEX idx_device_integration ON device (integration, id);
CREATE INDEX idx_device_instance
  ON device (integration, instance_app_id) WHERE instance_app_id IS NOT NULL;

INSERT INTO device (id, kind, integration, name, enabled, generation)
SELECT camera_id, 'camera', 'onvif', name, NOT COALESCE(disabled, false), gen_random_uuid()
FROM camera_setup;

-- Keep the assignment where the instance is already registered. media_server_node is seeded after
-- the migrations, so a fresh database leaves this NULL and the first registration assigns it.
UPDATE device d
SET instance_app_id = n.onvif_id
FROM camera_setup c
JOIN media_server_node n ON n.server_id = c.server_id
WHERE d.id = c.camera_id
  AND d.kind = 'camera'
  AND EXISTS (
    SELECT 1 FROM integration_instance i
    WHERE i.integration_id = 'onvif' AND i.app_id = n.onvif_id
  );

ALTER TABLE device
  ADD CONSTRAINT device_instance_fk
  FOREIGN KEY (integration, instance_app_id)
  REFERENCES integration_instance (integration_id, app_id)
  ON DELETE SET NULL (instance_app_id);

ALTER TABLE camera_setup
  ADD CONSTRAINT camera_setup_device_fk
  FOREIGN KEY (camera_id) REFERENCES device (id) ON DELETE CASCADE;

ALTER TABLE camera_setup DROP COLUMN disabled;

-- Node-scoped listing filters by server_id; the existing table had no index for it.
CREATE INDEX idx_camera_setup_server ON camera_setup (server_id, camera_id);
