-- The operator's context table is one keyset page ordered by the node's name, case-insensitively,
-- with the node id breaking ties: `ORDER BY lower(name), id` and the cursor compares the same
-- pair. Neither idx_objects_parent_id nor the primary key serves that order, so the page would
-- sort the whole tree instead of walking an index. The expression index is on the same
-- normalized string the cursor carries.
CREATE INDEX IF NOT EXISTS idx_objects_name ON objects (lower(name), id);
