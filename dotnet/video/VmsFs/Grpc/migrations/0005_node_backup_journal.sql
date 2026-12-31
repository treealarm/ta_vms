-- Plan 47d §3: a durable owner checkpoint and change journal for Node local backups. The backup
-- task reads the mark inside a REPEATABLE READ snapshot of ta_fs and, after all databases are
-- dumped, saves the journal rows between that snapshot mark and the coordinated final mark as a
-- tail part. Restore replays the tail after loading the snapshot, so a clip/retention/outage/import
-- change committed while the export ran is not lost or half-copied. The mark is dense and
-- transactional: the trigger locks the single owner row, so a rolled-back change gives its number
-- back and a committed change is always visible together with its journal row.
CREATE TABLE node_backup_mark (
  owner      text        PRIMARY KEY,
  seq        bigint      NOT NULL DEFAULT 0,
  updated_at timestamptz NOT NULL DEFAULT now()
);
INSERT INTO node_backup_mark (owner, seq, updated_at) VALUES ('vmsfs', 0, now());

CREATE TABLE node_backup_journal (
  seq        bigint      PRIMARY KEY,
  table_name text        NOT NULL,
  op         text        NOT NULL CHECK (op IN ('I', 'U', 'D')),
  row_data   jsonb       NOT NULL,
  at         timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX idx_node_backup_journal_at ON node_backup_journal (at);

CREATE FUNCTION node_backup_journal_row() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  next_seq bigint;
  row_json jsonb;
BEGIN
  UPDATE node_backup_mark SET seq = seq + 1, updated_at = now()
  WHERE owner = 'vmsfs'
  RETURNING seq INTO next_seq;
  IF next_seq IS NULL THEN
    RAISE EXCEPTION 'node_backup_mark row for vmsfs is missing';
  END IF;
  IF TG_OP = 'DELETE' THEN
    row_json := to_jsonb(OLD);
  ELSE
    row_json := to_jsonb(NEW);
  END IF;
  INSERT INTO node_backup_journal (seq, table_name, op, row_data)
  VALUES (next_seq, TG_TABLE_NAME, left(TG_OP, 1), row_json);
  -- A backup publishes the tail it needs and prunes older entries; this periodic prune keeps the
  -- journal bounded on an installation that never runs a Node backup. Losing an entry older than
  -- the window makes a later backup fail its tail check instead of silently bundling a gap.
  IF next_seq % 1000 = 0 THEN
    DELETE FROM node_backup_journal WHERE at < now() - interval '14 days';
  END IF;
  RETURN COALESCE(NEW, OLD);
END;
$$;

CREATE TRIGGER node_backup_journal_clips
  AFTER INSERT OR UPDATE OR DELETE ON clips
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_retention_events
  AFTER INSERT OR UPDATE OR DELETE ON retention_events
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_source_outages
  AFTER INSERT OR UPDATE OR DELETE ON source_outages
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_edge_import_jobs
  AFTER INSERT OR UPDATE OR DELETE ON edge_import_jobs
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
