-- Idempotency of RetainEvent by the caller's stable delivery key. One row per applied call:
-- several deliveries with different keys can extend the same episode (same event_id group), so
-- the key cannot live as a single column on retention_events.
CREATE TABLE retention_event_deliveries (
  delivery_key text PRIMARY KEY,
  event_uuid   uuid NOT NULL REFERENCES retention_events(event_uuid) ON DELETE CASCADE
);
