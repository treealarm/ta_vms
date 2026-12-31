-- Plan 47d §1: immutable, addressee-encrypted node configuration artifacts.
--
-- The Site builds a node's declarative slice in one consistent read of ta_cfg for the current
-- generation and stores only the ciphertext envelope here. The per-artifact data key is wrapped
-- with the node's RSA public key from its active link membership; only the addressed node can
-- decrypt the secrets inside, both at rest and while the encrypted bytes are fetched in chunks.
-- One (authority, membership, server, generation) slot has exactly one saved byte set (CAS on
-- insert); a conflicting byte set for the same slot is an integrity error.
--
-- Until plan 47h adds the product join, link membership rows and their recipient keys are written
-- by test provisioning. A membership without a recipient key cannot produce an artifact.
ALTER TABLE link_membership
  ADD COLUMN recipient_public_key text NOT NULL DEFAULT '';

CREATE TABLE node_config_artifact (
  authority_id   text     NOT NULL,
  membership_id  text     NOT NULL,
  server_id      text     NOT NULL,
  generation     bigint   NOT NULL CHECK (generation >= 0),
  schema_version integer  NOT NULL CHECK (schema_version > 0),
  -- Plaintext JSON byte length and SHA-256; the plaintext itself is never stored.
  length         bigint   NOT NULL CHECK (length >= 0),
  sha256         text     NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
  -- RSA-OAEP-SHA256 wrapped AES-256-GCM key, 12-byte nonce, and ciphertext with a 16-byte tag.
  wrapped_key    bytea    NOT NULL CHECK (octet_length(wrapped_key) > 0),
  nonce          bytea    NOT NULL CHECK (octet_length(nonce) = 12),
  ciphertext     bytea    NOT NULL CHECK (octet_length(ciphertext) > 0),
  PRIMARY KEY (authority_id, membership_id, server_id, generation)
);

CREATE INDEX idx_node_config_artifact_node
  ON node_config_artifact (server_id, generation DESC);
