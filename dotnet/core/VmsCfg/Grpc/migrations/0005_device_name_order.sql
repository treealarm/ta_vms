-- D5: the palette and Admin → Devices page the registry ordered by name with no kind filter.
--
-- `idx_device_kind_name` leads with `kind`, so it cannot answer ORDER BY (name, id) when every
-- kind is asked for. Without this index the planner scans the whole table and sorts it for each
-- page: on a hundred thousand devices that measured ~15 ms a page against ~0.06 ms with it.
CREATE INDEX idx_device_name_id ON device (name, id);
