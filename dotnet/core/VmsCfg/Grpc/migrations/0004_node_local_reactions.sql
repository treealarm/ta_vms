-- Plan 47e §3.2: the local rule context of an applied map slice and config artifact. The Node
-- materializes the map's computed part identities and every input's alarm polarity/rule columns,
-- and the compiled local reactions VmsCfg produced for this node. Both are declarative and come
-- only from the verified artifact; the Node's local VmsSingleton reads them through gRPC.
ALTER TABLE node_arming_subject
  ADD COLUMN alarm_enabled boolean NOT NULL DEFAULT false,
  ADD COLUMN trigger_on text NULL;

CREATE TABLE node_map_part (
  object_id   text PRIMARY KEY,
  source_kind text NOT NULL,
  source_id   text NOT NULL,
  part_kind   text NOT NULL,
  part_token  text NOT NULL DEFAULT ''
);

CREATE TABLE node_local_reaction_state (
  id          integer PRIMARY KEY CHECK (id = 1),
  reactions   jsonb NOT NULL DEFAULT '[]'::jsonb,
  updated_at  timestamptz NOT NULL DEFAULT now()
);
