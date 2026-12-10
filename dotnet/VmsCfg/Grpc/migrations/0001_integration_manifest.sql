-- Device integration registry (D0). The manifest belongs to the integration — one contract for
-- every instance — while an instance is one Dapr address serving its own devices. Replicas of a
-- service share an app_id and therefore one row here.
--
-- There is no registered_at/created_at: liveness is last_seen_at and the build is version, and
-- no current scenario reads a creation time. A column is added when a scenario needs it, not
-- before.

CREATE TABLE integration_manifest (
  integration_id text        PRIMARY KEY,
  api_version    integer     NOT NULL,
  -- Canonical JSON, written by the registry after parsing and validating the model.
  manifest       jsonb       NOT NULL,
  CHECK (integration_id ~ '^[a-z][a-z0-9_]*$'),
  CHECK (api_version > 0),
  CHECK (jsonb_typeof(manifest) = 'object')
);

CREATE TABLE integration_instance (
  integration_id text        NOT NULL REFERENCES integration_manifest(integration_id) ON DELETE CASCADE,
  app_id         text        NOT NULL,
  version        text        NOT NULL,
  last_seen_at   timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (integration_id, app_id),
  CHECK (app_id ~ '^[a-z][a-z0-9._-]*$'),
  CHECK (version <> '')
);
