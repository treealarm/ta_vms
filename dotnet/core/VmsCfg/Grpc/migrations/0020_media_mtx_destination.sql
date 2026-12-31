-- Plan 47d §1: the MediaMTX destination belongs to the node, not to a random catalog pick.
--
-- media_mtx_server.server_id stays the allowed-node restriction (NULL = shared in this Site); it
-- is not a default selector. A video node names its own default MediaMTX on its media_server_node
-- row, while camera_setup.media_mtx_server_id is an explicit per-camera override; NULL inherits
-- the camera's node default. The single declarative rule is:
--   explicit camera override -> its node default -> no live destination.
-- A missing or unavailable server is never replaced automatically.

ALTER TABLE media_server_node
  ADD COLUMN media_mtx_server_id uuid NULL REFERENCES media_mtx_server(id) ON DELETE SET NULL;

-- Preserve the previous effective destination for existing installations: a node with its own
-- MediaMTX server gets that server as its default; a legacy configured node with no own server
-- gets the single shared server it was previously auto-assigned to. Cameras keep their stored
-- explicit media_mtx_server_id untouched, including values assigned automatically before this
-- migration.
UPDATE media_server_node n
SET media_mtx_server_id = own.id
FROM (
  SELECT DISTINCT ON (server_id) server_id, id
  FROM media_mtx_server
  WHERE server_id IS NOT NULL
  ORDER BY server_id, name, id
) own
WHERE n.server_id = own.server_id
  AND n.media_mtx_server_id IS NULL;

UPDATE media_server_node n
SET media_mtx_server_id = shared.id
FROM (
  SELECT id
  FROM media_mtx_server
  WHERE server_id IS NULL
  ORDER BY (name = 'Default') DESC, name, id
  LIMIT 1
) shared
WHERE n.media_mtx_server_id IS NULL
  AND n.configured
  AND (SELECT count(*) FROM media_mtx_server WHERE server_id IS NULL) = 1;

-- A node's inherited default participates in the MediaMTX generation bumps too: changing the
-- default server, its address or its credentials must reach the node whose cameras inherit it.
CREATE OR REPLACE FUNCTION media_mtx_server_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
BEGIN
  IF TG_OP = 'DELETE' THEN
    SELECT array_agg(DISTINCT x.server_id) INTO servers
    FROM (
      SELECT OLD.server_id AS server_id
      UNION
      SELECT cs.server_id
      FROM camera_setup cs
      WHERE cs.media_mtx_server_id = OLD.id
      UNION
      SELECT n.server_id
      FROM media_server_node n
      WHERE n.media_mtx_server_id = OLD.id
    ) x;
    PERFORM bump_node_config_generation(servers);
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    SELECT array_agg(DISTINCT x.server_id) INTO servers
    FROM (
      SELECT NEW.server_id AS server_id
      UNION
      SELECT cs.server_id
      FROM camera_setup cs
      WHERE cs.media_mtx_server_id = NEW.id
      UNION
      SELECT n.server_id
      FROM media_server_node n
      WHERE n.media_mtx_server_id = NEW.id
    ) x;
    PERFORM bump_node_config_generation(servers);
    RETURN NEW;
  END IF;

  SELECT array_agg(DISTINCT x.server_id) INTO servers
  FROM (
    SELECT NEW.server_id AS server_id
    UNION
    SELECT OLD.server_id
    WHERE OLD.server_id IS DISTINCT FROM NEW.server_id
    UNION
    SELECT cs.server_id
    FROM camera_setup cs
    WHERE cs.media_mtx_server_id = NEW.id
    UNION
    SELECT n.server_id
    FROM media_server_node n
    WHERE n.media_mtx_server_id = NEW.id
  ) x;
  PERFORM bump_node_config_generation(servers);
  RETURN NEW;
END;
$$;
