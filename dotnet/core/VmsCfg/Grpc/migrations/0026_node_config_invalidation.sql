-- Plan 47d §2: durable local invalidation jobs written in the same transaction as the applied
-- node configuration slice. Post-commit dispatch raises local version keys and publishes
-- addressed signals; unfinished jobs survive a restart and are retried until delivered.
CREATE TABLE node_config_invalidation_job (
  id bigserial PRIMARY KEY,
  generation bigint NOT NULL CHECK (generation >= 0),
  kind text NOT NULL CHECK (kind IN ('version_key', 'pubsub')),
  target text NOT NULL CHECK (length(target) > 0),
  payload jsonb NOT NULL DEFAULT '{}'::jsonb,
  attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
  last_error text NOT NULL DEFAULT '',
  created_at timestamptz NOT NULL DEFAULT now(),
  completed_at timestamptz NULL
);

CREATE INDEX node_config_invalidation_job_pending_idx
  ON node_config_invalidation_job (id)
  WHERE completed_at IS NULL;
