-- Instance lifecycle (integration-instances, stage 1). An instance row used to exist only while a
-- process registered and heartbeated; a definition is a row without either fact. So version and
-- last_seen_at become nullable, and the row gains the administrator's fields: a display label,
-- the adapter configuration, the desired state and how the row came to exist.
--
-- Placement is a separate table: identity/configuration belong to the instance, the machine that
-- applies it is infrastructure and changes independently. No row means no machine applies it.

ALTER TABLE integration_instance
  ADD COLUMN display_name text,
  ADD COLUMN config jsonb NULL,
  ADD COLUMN desired_state text NOT NULL DEFAULT 'running',
  ADD COLUMN managed_by text NOT NULL DEFAULT 'registered';

ALTER TABLE integration_instance
  ALTER COLUMN version DROP NOT NULL,
  ALTER COLUMN last_seen_at DROP NOT NULL;

-- Existing rows are registered instances, named after their app id until someone renames them.
UPDATE integration_instance SET display_name = app_id WHERE display_name IS NULL;
ALTER TABLE integration_instance ALTER COLUMN display_name SET NOT NULL;

ALTER TABLE integration_instance DROP CONSTRAINT integration_instance_version_check;
ALTER TABLE integration_instance
  ADD CONSTRAINT integration_instance_version_check CHECK (version IS NULL OR version <> ''),
  ADD CONSTRAINT integration_instance_config_check
    CHECK (config IS NULL OR jsonb_typeof(config) = 'object'),
  ADD CONSTRAINT integration_instance_desired_state_check
    CHECK (desired_state IN ('running', 'stopped')),
  ADD CONSTRAINT integration_instance_managed_by_check
    CHECK (managed_by IN ('registered', 'defined', 'builtin'));

-- The Dapr app id is one address in one deployment: a second integration holding it is a
-- deployment error, not another instance. The composite primary key did not say that. Name the
-- duplicates before the index creation fails on one of them with only a value.
DO $$
DECLARE duplicates text;
BEGIN
  SELECT string_agg(format('%L (%s rows)', app_id, rows), ', ')
  INTO duplicates
  FROM (
    SELECT app_id, count(*) AS rows
    FROM integration_instance
    GROUP BY app_id
    HAVING count(*) > 1
  ) d;

  IF duplicates IS NOT NULL THEN
    RAISE EXCEPTION
      'integration_instance.app_id must be globally unique; duplicates: %', duplicates;
  END IF;
END $$;

CREATE UNIQUE INDEX ux_integration_instance_app_id ON integration_instance (app_id);

CREATE TABLE integration_instance_placement (
  app_id          text PRIMARY KEY
    REFERENCES integration_instance(app_id) ON DELETE CASCADE,
  -- A deployment node identifier (`vms`, `vms-<name>`), not a media server id: the namespaces
  -- coincide today, the entities do not.
  deployment_node text NOT NULL,
  CHECK (app_id ~ '^[a-z][a-z0-9._-]*$'),
  CHECK (deployment_node ~ '^[a-z][a-z0-9._-]*$')
);

-- `apply` selects the definitions of one machine.
CREATE INDEX idx_integration_instance_placement_node
  ON integration_instance_placement (deployment_node);
