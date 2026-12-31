-- Plan 47d §3: Node local backup settings owned by the Site, the observation the Node reports
-- over the link, and the per-Node write-admission state that keeps a restored copy read-only
-- until the operator confirms executor isolation and current assignments.
--
-- node_backup_settings holds the Site's declarative period and target for one node; a write
-- bumps that node's config generation so the node artifact carries the new settings. The Node's
-- local VmsCfg materializes them into its own backup_settings row, verifies the target locally
-- and reports executor/target/last-run state back through the heartbeat into node_backup_report.
CREATE TABLE node_backup_settings (
  server_id   text PRIMARY KEY REFERENCES media_server_node(server_id) ON DELETE CASCADE,
  enabled     boolean NOT NULL DEFAULT false,
  period_days integer NOT NULL DEFAULT 7 CHECK (period_days BETWEEN 1 AND 365),
  target_path text NOT NULL DEFAULT '',
  updated_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_backup_report (
  server_id              text PRIMARY KEY REFERENCES media_server_node(server_id) ON DELETE CASCADE,
  enabled                boolean NOT NULL DEFAULT false,
  period_days            integer NOT NULL DEFAULT 7,
  target_path            text NOT NULL DEFAULT '',
  target_verified_path   text NOT NULL DEFAULT '',
  target_verified_at     timestamptz,
  executor_state         text NOT NULL DEFAULT 'unknown',
  executor_detail        text NOT NULL DEFAULT '',
  target_state           text NOT NULL DEFAULT 'not_configured',
  target_detail          text NOT NULL DEFAULT '',
  last_period_key        text NOT NULL DEFAULT '',
  last_run_state         text NOT NULL DEFAULT '',
  last_run_at            timestamptz,
  last_bundle_path       text NOT NULL DEFAULT '',
  last_error             text NOT NULL DEFAULT '',
  observed_at            timestamptz NOT NULL DEFAULT now()
);

CREATE FUNCTION node_backup_settings_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.server_id]);
    RETURN OLD;
  END IF;
  PERFORM bump_node_config_generation(ARRAY[NEW.server_id]);
  IF TG_OP = 'UPDATE' AND OLD.server_id IS DISTINCT FROM NEW.server_id THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.server_id]);
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER node_backup_settings_generation
  AFTER INSERT OR UPDATE OR DELETE ON node_backup_settings
  FOR EACH ROW EXECUTE FUNCTION node_backup_settings_generation_trigger();

-- Local (Node) authoritative write-admission state. A normal installation is admitted; a
-- verified offline restore sets read_only with the restored bundle identity, and only the
-- installer CLI's explicit confirmation turns it back to admitted.
CREATE TABLE node_write_admission (
  id                  integer PRIMARY KEY CHECK (id = 1),
  state               text NOT NULL DEFAULT 'admitted' CHECK (state IN ('admitted', 'read_only')),
  detail              text NOT NULL DEFAULT '',
  restore_attempt_id  text NOT NULL DEFAULT '',
  bundle_owner_id     text NOT NULL DEFAULT '',
  bundle_period_key   text NOT NULL DEFAULT '',
  active_generation   bigint NULL,
  active_sha256       text NOT NULL DEFAULT '',
  updated_at          timestamptz NOT NULL DEFAULT now()
);
INSERT INTO node_write_admission (id, state) VALUES (1, 'admitted');
