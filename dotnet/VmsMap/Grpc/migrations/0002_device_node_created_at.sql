-- When a node row appeared. A device that has never been observed must not read as lost on the
-- first sweep pass: the sweep anchors such a row to its creation time and gives it the staleness
-- window before declaring it offline. The adapter's own three failed sweeps publish earlier.
ALTER TABLE device_node ADD COLUMN created_at timestamptz NOT NULL DEFAULT now();
