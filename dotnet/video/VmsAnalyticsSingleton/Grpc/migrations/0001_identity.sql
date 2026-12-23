-- Stage 1 of docs/future_plans/15-distributed-analytics.md: object identity lives in PostgreSQL.
--
-- The baseline is frozen (docs/architecture/database.md); everything added after it goes into
-- its own numbered file. No backward compatibility is kept: the old bytea embeddings, the
-- database sequence for object ids and the external bigint detection id are removed outright.

CREATE EXTENSION IF NOT EXISTS vector;

-- The local bigserial stays the internal key; uid is the external, node-independent identity.
ALTER TABLE detections
  ADD COLUMN uid uuid NOT NULL DEFAULT gen_random_uuid();
CREATE UNIQUE INDEX idx_detections_uid ON detections (uid);

-- detections_object_num_seq is no longer used: object ids are UUID-based strings minted by a
-- process, not a shared sequence (the nodes do not share a database or a sequence).
DROP SEQUENCE detections_object_num_seq;

-- Embeddings move from little-endian float32 bytea to pgvector with an explicit model and dim.
-- A temporary SQL decoder reads the IEEE-754 bit pattern so the conversion needs no client and
-- no rows leave the server.
CREATE OR REPLACE FUNCTION pg_temp.embedding_bytea_to_vector(data bytea)
RETURNS vector
LANGUAGE plpgsql IMMUTABLE STRICT AS $$
DECLARE
  n integer;
  result real[] := ARRAY[]::real[];
  i integer;
  bits bigint;
  sign integer;
  exponent integer;
  mantissa bigint;
  value double precision;
BEGIN
  IF octet_length(data) % 4 <> 0 THEN
    RAISE EXCEPTION 'embedding bytea length % is not a multiple of 4', octet_length(data);
  END IF;
  n := octet_length(data) / 4;
  FOR i IN 0..n - 1 LOOP
    bits := get_byte(data, i * 4)::bigint
          | (get_byte(data, i * 4 + 1)::bigint << 8)
          | (get_byte(data, i * 4 + 2)::bigint << 16)
          | (get_byte(data, i * 4 + 3)::bigint << 24);
    sign := ((bits >> 31) & 1)::integer;
    exponent := ((bits >> 23) & 255)::integer;
    mantissa := bits & 8388607;
    IF exponent = 0 THEN
      IF mantissa = 0 THEN
        value := 0.0;
      ELSE
        value := power(2.0, -126) * (mantissa::double precision / 8388608.0);
      END IF;
    ELSIF exponent = 255 THEN
      IF mantissa = 0 THEN
        value := CASE WHEN sign = 1 THEN '-Infinity'::double precision ELSE 'Infinity'::double precision END;
      ELSE
        value := 'NaN'::double precision;
      END IF;
    ELSE
      value := power(2.0, exponent - 127) * (1.0 + mantissa::double precision / 8388608.0);
    END IF;
    IF sign = 1 AND value <> 'NaN'::double precision THEN
      value := -value;
    END IF;
    result := result || value::real;
  END LOOP;
  RETURN result::vector;
END $$;

ALTER TABLE detection_embeddings ADD COLUMN embedding_vec vector;

UPDATE detection_embeddings
SET embedding_vec = pg_temp.embedding_bytea_to_vector(embedding)
WHERE embedding IS NOT NULL;

DO $$
DECLARE
  old_count bigint;
  migrated_count bigint;
  bad_dim bigint;
  bad_norm bigint;
BEGIN
  SELECT count(*) INTO old_count FROM detection_embeddings;
  SELECT count(*) INTO migrated_count FROM detection_embeddings WHERE embedding_vec IS NOT NULL;
  IF old_count <> migrated_count THEN
    RAISE EXCEPTION 'embedding migration lost rows: % before, % converted', old_count, migrated_count;
  END IF;

  SELECT count(*) INTO bad_dim
  FROM detection_embeddings
  WHERE embedding_vec IS NULL OR vector_dims(embedding_vec) <> dim;
  IF bad_dim <> 0 THEN
    RAISE EXCEPTION 'embedding migration found % rows with a dimension mismatch', bad_dim;
  END IF;

  SELECT count(*) INTO bad_norm
  FROM detection_embeddings
  WHERE abs(vector_norm(embedding_vec) - 1.0) > 0.001;
  IF bad_norm <> 0 THEN
    RAISE EXCEPTION 'embedding migration found % rows that are not normalized', bad_norm;
  END IF;
END $$;

UPDATE detection_embeddings SET model = '' WHERE model IS NULL;
ALTER TABLE detection_embeddings ALTER COLUMN model SET DEFAULT '';
ALTER TABLE detection_embeddings ALTER COLUMN model SET NOT NULL;

ALTER TABLE detection_embeddings DROP COLUMN embedding;
ALTER TABLE detection_embeddings RENAME COLUMN embedding_vec TO embedding;
ALTER TABLE detection_embeddings ALTER COLUMN embedding SET NOT NULL;
ALTER TABLE detection_embeddings
  ADD CONSTRAINT detection_embeddings_dim_check CHECK (vector_dims(embedding) = dim);

DROP INDEX idx_detection_embeddings_kind;
DROP INDEX idx_detection_embeddings_kind_model;
CREATE INDEX idx_detection_embeddings_space ON detection_embeddings (kind, model, dim);

-- Merge operations are stored as the original undirected edges. The canonical object id is the
-- lexicographically smallest id in a connected component (C collation, matching
-- StringComparer.Ordinal in the resolver). Undo deletes an edge, not a flattened alias.
CREATE TABLE object_merges (
  left_id  text COLLATE "C" NOT NULL,
  right_id text COLLATE "C" NOT NULL,
  PRIMARY KEY (left_id, right_id),
  CONSTRAINT object_merges_distinct_ordered CHECK (left_id < right_id)
);
CREATE INDEX idx_object_merges_right ON object_merges (right_id, left_id);
