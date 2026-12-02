-- The journal's text search is a case-insensitive substring over the event's own strings.
-- event_name already has idx_events_event_name_trgm; param0/param1 need the same trigram index
-- for ILIKE '%...%' to use an index instead of a sequential scan. The btree indexes on the same
-- columns stay: they serve the exact param filters.
--
-- Plain CREATE INDEX, not CONCURRENTLY: the migrator runs every file in one transaction, and
-- CONCURRENTLY cannot run inside one. Building these on an existing journal holds a SHARE lock on
-- `events` for the duration, so an upgrade pauses journal writes once; a fresh install builds
-- empty indexes.
CREATE INDEX IF NOT EXISTS idx_events_param0_trgm ON events USING gin (param0 gin_trgm_ops);
CREATE INDEX IF NOT EXISTS idx_events_param1_trgm ON events USING gin (param1 gin_trgm_ops);
