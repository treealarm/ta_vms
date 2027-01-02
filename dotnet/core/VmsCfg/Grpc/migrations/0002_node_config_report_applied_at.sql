-- Plan 47e §1: the Site shows when the Node's configuration was activated on its card.
ALTER TABLE node_config_report
  ADD COLUMN applied_at timestamptz NULL;
