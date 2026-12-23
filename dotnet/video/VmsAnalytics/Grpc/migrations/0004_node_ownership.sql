-- Stage 4 of docs/future_plans/15-distributed-analytics.md: analytics runs per node. A detection
-- row and a delivery journal row remember the node that wrote them; crop files stay on that node's
-- storage disk, so cleanup and crop reads are scoped by it. Before stage 4 analytics ran only on
-- the core/standalone node (server id 'vms'), where all existing rows and crops were written.
ALTER TABLE detections
  ADD COLUMN server_id text NOT NULL DEFAULT 'vms';
ALTER TABLE detections ALTER COLUMN server_id DROP DEFAULT;

ALTER TABLE detection_deliveries
  ADD COLUMN server_id text NOT NULL DEFAULT 'vms';
ALTER TABLE detection_deliveries ALTER COLUMN server_id DROP DEFAULT;
