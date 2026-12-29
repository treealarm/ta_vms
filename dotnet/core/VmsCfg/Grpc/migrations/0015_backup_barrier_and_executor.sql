-- Plan 47abc R1/R2/R3: a backup attempt is distinct from the period, the maintenance signal has
-- a monotonic version, and the executor/target availability reported by the local installer task
-- is kept separately from anything VmsCfg could check from its own process identity.

-- Every running or finished period belongs to one attempt; a retry of a failed period starts a
-- new attempt, and a completion of an older attempt can no longer touch the current row.
ALTER TABLE backup_runs ADD COLUMN attempt_id uuid;
UPDATE backup_runs SET attempt_id = gen_random_uuid() WHERE attempt_id IS NULL;
ALTER TABLE backup_runs ALTER COLUMN attempt_id SET NOT NULL;
-- True only when the maintenance barrier was confirmed for this attempt and never lost while the
-- pause was active. A successful result is refused without it.
ALTER TABLE backup_runs ADD COLUMN barrier_confirmed boolean NOT NULL DEFAULT false;

-- Version is bumped on every maintenance take-over; token and version identify the one pause a
-- late End/Clear may release. Phase: preparing while owners drain, active while export runs,
-- released when cleared or expired.
ALTER TABLE maintenance_state ADD COLUMN version bigint NOT NULL DEFAULT 0;
ALTER TABLE maintenance_state ADD COLUMN attempt_id uuid;
ALTER TABLE maintenance_state ADD COLUMN phase text NOT NULL DEFAULT 'released';
ALTER TABLE maintenance_state ADD COLUMN confirmed_at timestamptz;
ALTER TABLE maintenance_state ADD COLUMN confirmation_lost_at timestamptz;
UPDATE maintenance_state SET phase = 'active' WHERE active = true;

-- Executor and target state reported by the backup task through VmsSingleton. The path the
-- verification was for is stored beside the state so a changed path cannot inherit an old pass.
ALTER TABLE backup_settings ADD COLUMN executor_state text NOT NULL DEFAULT 'unknown';
ALTER TABLE backup_settings ADD COLUMN executor_detail text NOT NULL DEFAULT '';
ALTER TABLE backup_settings ADD COLUMN executor_checked_at timestamptz;
ALTER TABLE backup_settings ADD COLUMN target_state text NOT NULL DEFAULT 'not_configured';
ALTER TABLE backup_settings ADD COLUMN target_detail text NOT NULL DEFAULT '';
ALTER TABLE backup_settings ADD COLUMN target_checked_at timestamptz;
ALTER TABLE backup_settings ADD COLUMN verified_path text NOT NULL DEFAULT '';
-- The old process-local probe was never the task's verification; drop what it marked.
UPDATE backup_settings SET target_verified_at = NULL, verified_path = '', target_state = 'unverified'
  WHERE target_path <> '';
