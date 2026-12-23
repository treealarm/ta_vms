-- Stage 2 of docs/future_plans/15-distributed-analytics.md: archive search via pgvector.
--
-- The HNSW indexes themselves are not created here: CREATE INDEX CONCURRENTLY cannot run inside
-- a migration transaction, and the index set follows the embedding spaces. EmbeddingSearchIndexer
-- builds one partial HNSW index per (kind, model, dim) in the background.

-- Time and camera filters belong on the table the HNSW scan reads, so iterative scan sees the
-- filtered rows instead of underfilling behind a join. Both fields are immutable on a detection,
-- so the copy cannot drift; DetectionStreamConsumer (through DetectionEmbeddingWriter) fills them
-- on every write.
ALTER TABLE detection_embeddings
  ADD COLUMN camera_id uuid,
  ADD COLUMN detected_at timestamptz;

UPDATE detection_embeddings e
SET camera_id = d.camera_id, detected_at = d.detected_at
FROM detections d
WHERE d.id = e.detection_id;

DO $$
DECLARE
  missing bigint;
BEGIN
  SELECT count(*) INTO missing
  FROM detection_embeddings
  WHERE camera_id IS NULL OR detected_at IS NULL;
  IF missing <> 0 THEN
    RAISE EXCEPTION 'search migration found % embeddings without camera_id or detected_at', missing;
  END IF;
END $$;

ALTER TABLE detection_embeddings
  ALTER COLUMN camera_id SET NOT NULL,
  ALTER COLUMN detected_at SET NOT NULL;

-- The indexer discovers spaces from this registry instead of scanning the whole archive for
-- DISTINCT kind, model, dim on every start, and sees a new model/dimension as soon as it is
-- registered by the embedding write path.
CREATE TABLE embedding_spaces (
  kind  text    NOT NULL,
  model text    NOT NULL,
  dim   integer NOT NULL,
  PRIMARY KEY (kind, model, dim)
);

INSERT INTO embedding_spaces (kind, model, dim)
SELECT DISTINCT kind, model, dim FROM detection_embeddings;

-- Serves the other-model count and exact btree scans on a narrow time window.
CREATE INDEX idx_detection_embeddings_kind_time
  ON detection_embeddings (kind, detected_at) INCLUDE (model, camera_id);

-- A single-camera filter over the whole archive underfills HNSW iterative scan (recall 0.32
-- at max_scan_tuples=20000 in the perf test); this index lets the planner run an exact scan over
-- that camera's few thousand rows instead.
CREATE INDEX idx_detection_embeddings_kind_camera_time
  ON detection_embeddings (kind, camera_id, detected_at);
