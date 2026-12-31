-- Plan 47d §2: local durable copies of verified node configuration artifacts and the pointer to
-- the active generation.
--
-- The Node keeps the artifact envelope exactly as received (ciphertext, wrapped key, nonce), so an
-- older copy stays protected at rest and remains available for explicit recovery; applying never
-- rewrites or prunes these rows. The single state row records the active immutable copy and the
-- diagnostic status. It starts as unprovisioned: a fresh Node has no valid copy and must not look
-- like a successfully applied empty slice. A rejected first artifact turns it into corrupt until a
-- valid generation is applied.
CREATE TABLE node_config_copy (
  server_id       text     NOT NULL,
  generation      bigint   NOT NULL CHECK (generation >= 0),
  authority_id    text     NOT NULL,
  membership_id   text     NOT NULL,
  schema_version  integer  NOT NULL CHECK (schema_version > 0),
  length          bigint   NOT NULL CHECK (length >= 0),
  sha256          text     NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
  wrapped_key     bytea    NOT NULL CHECK (octet_length(wrapped_key) > 0),
  nonce           bytea    NOT NULL CHECK (octet_length(nonce) = 12),
  ciphertext      bytea    NOT NULL CHECK (octet_length(ciphertext) > 0),
  PRIMARY KEY (server_id, generation)
);

CREATE TABLE node_config_state (
  id                integer  PRIMARY KEY CHECK (id = 1),
  status            text     NOT NULL DEFAULT 'unprovisioned'
                    CHECK (status IN ('unprovisioned', 'applied', 'corrupt')),
  detail            text     NOT NULL DEFAULT '',
  active_server_id  text     NULL,
  active_generation bigint   NULL,
  active_sha256     text     NULL,
  applied_at        timestamptz NULL,
  CHECK (
    (status = 'applied' AND active_server_id IS NOT NULL
     AND active_generation IS NOT NULL AND active_sha256 IS NOT NULL)
    OR status <> 'applied'
  )
);

INSERT INTO node_config_state (id) VALUES (1);
