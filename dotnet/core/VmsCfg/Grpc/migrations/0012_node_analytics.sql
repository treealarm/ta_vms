-- Stage 4 of docs/future_plans/15-distributed-analytics.md: analytics runs on the node of its
-- cameras, beside their workers. The node registry names the VmsAnalytics instance for each node
-- (like onvif_id and roi_id); empty means the node has no analytics.
ALTER TABLE media_server_node
  ADD COLUMN analytics_id text NOT NULL DEFAULT '';

-- Nodes already enrolled over the network get the agreed app id of their node. The core's own row
-- is configured from MEDIA_SERVER_PAIRS at the next VmsCfg start.
UPDATE media_server_node
SET analytics_id = 'vmsanalytics-' || name
WHERE NOT configured AND analytics_id = '';
