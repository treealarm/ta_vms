-- Plan 47d: a storage row names its physical owner, and the Site keeps the mapping from its
-- logical storage_id to the Node-local UUID that owns the canonical path and physical limits.
--
-- Uniqueness and overlap are scoped to the owner: two nodes may each use /data/media_storage on
-- their own host, while one node cannot have two roots that are equal or nested. The mapping
-- local_storage_id is assigned once and never regenerated for an existing disk; legacy rows get
-- one now (and their root is already the identity they were used under).
ALTER TABLE storage
  ADD COLUMN owner_server_id text NOT NULL DEFAULT '',
  ADD COLUMN local_storage_id uuid NOT NULL DEFAULT gen_random_uuid();

-- Existing disks keep the UUID they were already known by; a fresh local id is never issued
-- later for a row that already has its mapping.
UPDATE storage SET local_storage_id = storage_id;

-- Existing rows inferred their node from the cameras recording to them; use that single owner,
-- or the deployment's first node for an unused volume. Ambiguous or node-less rows stay empty
-- and must be given an owner explicitly.
UPDATE storage s
SET owner_server_id = inferred.server_id
FROM (
  SELECT a.storage_id, min(cs.server_id) AS server_id
  FROM camera_storage a
  JOIN camera_setup cs ON cs.camera_id = a.camera_id
  GROUP BY a.storage_id
  HAVING count(DISTINCT cs.server_id) = 1
) inferred
WHERE s.storage_id = inferred.storage_id
  AND s.owner_server_id = '';

UPDATE storage s
SET owner_server_id = node.server_id
FROM (
  SELECT server_id FROM media_server_node
  ORDER BY active DESC, configured DESC, server_id
  LIMIT 1
) node
WHERE s.owner_server_id = ''
  AND NOT EXISTS (
    SELECT 1 FROM camera_storage a WHERE a.storage_id = s.storage_id
  );

ALTER TABLE storage DROP CONSTRAINT storage_root_path_key;

CREATE UNIQUE INDEX ux_storage_owner_root_path
  ON storage (owner_server_id, lower(root_path));

CREATE UNIQUE INDEX ux_storage_owner_local_id
  ON storage (owner_server_id, local_storage_id);

-- Reverse lookup used when a storage changes or a camera is checked against its owner.
CREATE INDEX idx_camera_storage_storage
  ON camera_storage (storage_id, camera_id);
