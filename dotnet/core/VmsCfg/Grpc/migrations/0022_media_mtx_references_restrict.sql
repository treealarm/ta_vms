-- Plan 47d §1: deleting a MediaMTX server that is still referenced by a camera override or a
-- node default must be refused until the administrator explicitly clears or replaces those
-- references, never silently cleared by ON DELETE SET NULL.
ALTER TABLE camera_setup
  DROP CONSTRAINT camera_setup_media_mtx_server_id_fkey;
ALTER TABLE camera_setup
  ADD CONSTRAINT camera_setup_media_mtx_server_id_fkey
  FOREIGN KEY (media_mtx_server_id) REFERENCES media_mtx_server(id) ON DELETE RESTRICT;

ALTER TABLE media_server_node
  DROP CONSTRAINT media_server_node_media_mtx_server_id_fkey;
ALTER TABLE media_server_node
  ADD CONSTRAINT media_server_node_media_mtx_server_id_fkey
  FOREIGN KEY (media_mtx_server_id) REFERENCES media_mtx_server(id) ON DELETE RESTRICT;
