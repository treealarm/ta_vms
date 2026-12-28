-- Plan 47b: Site backup schedule/status and the bounded maintenance pause used for a consistent
-- export. The bundle itself is written by the local installer task with backup rights; these rows
-- are the durable state VmsCfg owns and VmsSingleton/settings report through.

CREATE TABLE backup_settings (
  id                 int     PRIMARY KEY CHECK (id = 1),
  enabled            boolean NOT NULL DEFAULT false,
  period_days        integer NOT NULL DEFAULT 7 CHECK (period_days BETWEEN 1 AND 365),
  target_path        text    NOT NULL DEFAULT '',
  target_verified_at timestamptz,
  updated_at         timestamptz NOT NULL DEFAULT now()
);
INSERT INTO backup_settings (id) VALUES (1);

-- One row per backup period. A period copies once: a succeeded or fresh running row cannot be
-- claimed again; a failed or stale-running row may be retried without creating a second copy.
CREATE TABLE backup_runs (
  period_key   text        PRIMARY KEY,
  state        text        NOT NULL CHECK (state IN ('running', 'succeeded', 'failed')),
  started_at   timestamptz NOT NULL DEFAULT now(),
  finished_at  timestamptz,
  bundle_path  text        NOT NULL DEFAULT '',
  error        text        NOT NULL DEFAULT ''
);
CREATE INDEX idx_backup_runs_finished ON backup_runs (finished_at DESC) WHERE state = 'succeeded';

CREATE TABLE maintenance_state (
  id         int        PRIMARY KEY CHECK (id = 1),
  active     boolean    NOT NULL DEFAULT false,
  token      uuid,
  reason     text       NOT NULL DEFAULT '',
  started_at timestamptz,
  expires_at timestamptz
);
INSERT INTO maintenance_state (id) VALUES (1);
