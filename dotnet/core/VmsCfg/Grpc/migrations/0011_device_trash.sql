-- Device trash lifecycle. A device is either active (visible everywhere), trashed (kept in the
-- trash with its configuration, removed from every catalog and map tree) or deleting (removed from
-- the trash for good; its history is purged in the background before the row disappears).
-- trashed_at records when the device entered the trash and stays set through deleting.

ALTER TABLE device
  ADD COLUMN status text NOT NULL DEFAULT 'active'
    CHECK (status IN ('active', 'trashed', 'deleting')),
  ADD COLUMN trashed_at timestamptz NULL;

CREATE INDEX idx_device_status_trashed
  ON device (status, trashed_at DESC, id DESC)
  WHERE status <> 'active';
