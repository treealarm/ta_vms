-- D2: the generic device path on the map.
--
-- `generation` is the identity of one incarnation of a device. A null row has never been stamped;
-- the first message that carries the catalog's generation stamps it. It is deliberately nullable
-- and has no default: gen_random_uuid() here would never match the catalog and would reject every
-- snapshot.
ALTER TABLE device_node ADD COLUMN generation uuid NULL;

-- The features a device reports about itself. They describe the device, not its configuration:
-- the catalog owns the declared set, a snapshot owns the current one, and a row here is what the
-- operator's page reads. A snapshot replaces the set of its canonical node.
CREATE TABLE device_feature (
  node_id uuid NOT NULL REFERENCES objects (id) ON DELETE CASCADE,
  feature text NOT NULL,
  PRIMARY KEY (node_id, feature)
);

-- The generic presence sweep reads the devices whose last observation is stale. It is a sweep
-- index, not one the UI uses: partial on the canonical rows only.
CREATE INDEX idx_device_node_stale
  ON device_node (last_observed_at) WHERE part_kind = 'device';

-- The three states every device understands. DISCONNECTED already exists and is aggregated; these
-- three are not alarms. UNKNOWN is the answer to a state code nobody declared, OFFLINE the
-- declared connection-loss state of the generic kinds, DISABLED the flag the catalog owns.
INSERT INTO object_state_descriptions (state, state_descr, state_color, alarm) VALUES
  ('UNKNOWN',  'Unknown',  '#808080', false),
  ('OFFLINE',  'Offline',  '#808080', false),
  ('DISABLED', 'Disabled', '#808080', false)
ON CONFLICT (state) DO NOTHING;
