-- Plan 47e §2: executable arming plan materialized on a Node from the applied map slice. The
-- subject row carries the current effective state; the transition rows are the remaining bypass
-- boundaries of the current plan revision; the execution rows keep the last boundary executed
-- per subject across plan revisions and restarts, so a clock rollback never restores an expired
-- exclusion.
CREATE TABLE node_arming_plan_state (
  id integer PRIMARY KEY CHECK (id = 1),
  revision bigint NOT NULL CHECK (revision > 0),
  server_id text NOT NULL,
  applied_at timestamptz NOT NULL
);

CREATE TABLE node_arming_subject (
  object_id text PRIMARY KEY,
  source_kind text NOT NULL,
  source_id text NOT NULL,
  part_kind text NOT NULL,
  part_token text NOT NULL DEFAULT '',
  armed boolean NOT NULL,
  mode text NOT NULL,
  source text NOT NULL,
  source_object_id text NOT NULL DEFAULT '',
  bypassed boolean NOT NULL DEFAULT false,
  bypass_until timestamptz NULL,
  plan_revision bigint NOT NULL
);

CREATE TABLE node_arming_transition (
  object_id text NOT NULL REFERENCES node_arming_subject(object_id) ON DELETE CASCADE,
  at timestamptz NOT NULL,
  armed boolean NOT NULL,
  mode text NOT NULL,
  source text NOT NULL,
  source_object_id text NOT NULL DEFAULT '',
  bypassed boolean NOT NULL DEFAULT false,
  bypass_until timestamptz NULL,
  reason_object_ids text[] NOT NULL DEFAULT '{}',
  plan_revision bigint NOT NULL,
  PRIMARY KEY (object_id, at)
);

CREATE TABLE node_arming_execution (
  object_id text PRIMARY KEY,
  last_executed_at timestamptz NOT NULL,
  plan_revision bigint NOT NULL,
  executed_at timestamptz NOT NULL
);
