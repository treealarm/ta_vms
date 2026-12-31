-- Plan 47d §1: immutable executable map slices published for a node revision. One
-- (server_id, revision) slot holds one saved byte set; older revisions are pruned when a newer
-- one is published, so a download of a vanished revision starts over with the new one.
CREATE TABLE node_executable_slice (
  server_id      text     NOT NULL,
  revision       bigint   NOT NULL CHECK (revision > 0),
  input_versions jsonb    NOT NULL CHECK (jsonb_typeof(input_versions) = 'array'),
  sha256         text     NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
  length         bigint   NOT NULL CHECK (length > 0),
  payload        bytea    NOT NULL CHECK (octet_length(payload) > 0),
  PRIMARY KEY (server_id, revision)
);
