-- D5: the palette searches devices by name on the server.
--
-- A list of a hundred thousand devices is not navigated by scrolling, so `ListDevices` takes a
-- case-insensitive substring of the name. A B-tree cannot serve a leading wildcard, and the
-- table's own index is (kind, name, id) — usable only when the kind is known. pg_trgm's GIN index
-- answers the ILIKE on its own.
CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE INDEX idx_device_name_trgm ON device USING gin (name gin_trgm_ops);
