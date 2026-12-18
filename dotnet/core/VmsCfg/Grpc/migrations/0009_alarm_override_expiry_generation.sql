-- Generation token for the alarm override expiry outbox.
--
-- A pending row is acknowledged only for the generation that was actually published. If another
-- override expires for the same camera while the notification is in flight, the row's generation
-- advances, so the stale acknowledgement cannot delete the newer pending notification.
ALTER TABLE alarm_override_expiry_pending
  ADD COLUMN generation bigint NOT NULL DEFAULT 1 CHECK (generation > 0);
