-- Configuration of every manifest-driven kind: the values are validated against the kind's field
-- descriptors and stored as one JSON object. schema_version is the kind's config_schema_version at
-- the time of the write, so VmsCfg can show devices stored under an older schema.

CREATE TABLE device_config (
  device_id      uuid    PRIMARY KEY REFERENCES device (id) ON DELETE CASCADE,
  schema_version integer NOT NULL,
  config         jsonb   NOT NULL,
  CHECK (jsonb_typeof(config) = 'object'),
  CHECK (schema_version > 0)
);
