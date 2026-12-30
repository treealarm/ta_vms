-- Plan 47d §1: the Site assembly stores a reference to the immutable executable map slice and
-- the confirmed VmsCfg input versions, never the map's own raw settings. A new reference in the
-- same transaction raises the node's declarative configuration generation so the affected node
-- slice is rebuilt.
CREATE TABLE node_map_slice_reference (
  server_id      text    PRIMARY KEY,
  revision       bigint  NOT NULL CHECK (revision > 0),
  input_versions jsonb   NOT NULL CHECK (jsonb_typeof(input_versions) = 'array')
);

CREATE FUNCTION node_map_slice_reference_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.server_id]);
    RETURN OLD;
  END IF;
  PERFORM bump_node_config_generation(ARRAY[NEW.server_id]);
  IF TG_OP = 'UPDATE' AND OLD.server_id IS DISTINCT FROM NEW.server_id THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.server_id]);
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER node_map_slice_reference_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON node_map_slice_reference
  FOR EACH ROW EXECUTE FUNCTION node_map_slice_reference_generation_trigger();
