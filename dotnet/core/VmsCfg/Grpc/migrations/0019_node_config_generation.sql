-- Plan 47d §1: a monotonic declarative configuration generation for every addressable node
-- server_id on the Site. Every write that changes what a node must apply bumps the generations of
-- the affected nodes in the same transaction as the declaration itself.
--
-- The bump lives in database triggers so a writer cannot forget it and a rollback undoes it with
-- the declaration. Shared dependencies (recording profiles, schedules, integrations, MediaMTX
-- servers) resolve affected cameras through indexed reverse references instead of scanning the
-- catalog. device-config-version stays only an invalidation key — its value is not this number.

-- Each committed declaration change for a node appends one row; the node's generation is the
-- number of visible rows for its server_id. Append-only rows avoid a shared counter row whose
-- row lock would invert the existing camera/storage advisory-lock order on concurrent writes;
-- count() still never goes backwards and becomes visible only when the transaction commits, so
-- a change that commits late advances the generation for the next check.
CREATE TABLE node_config_generation (
  seq       bigserial PRIMARY KEY,
  server_id text      NOT NULL
);

CREATE INDEX idx_node_config_generation_server
  ON node_config_generation (server_id);

CREATE FUNCTION bump_node_config_generation(server_ids text[]) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
  IF server_ids IS NULL OR cardinality(server_ids) = 0 THEN
    RETURN;
  END IF;
  INSERT INTO node_config_generation (server_id)
  SELECT ordered.server_id
  FROM (
    SELECT DISTINCT btrim(s) AS server_id
    FROM unnest(server_ids) AS s
    WHERE s IS NOT NULL AND btrim(s) <> ''
    ORDER BY 1
  ) ordered;
END;
$$;

CREATE FUNCTION bump_node_generation_for_cameras(camera_ids uuid[]) RETURNS void
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
BEGIN
  IF camera_ids IS NULL OR cardinality(camera_ids) = 0 THEN
    RETURN;
  END IF;
  SELECT array_agg(DISTINCT cs.server_id) INTO servers
  FROM camera_setup cs
  WHERE cs.camera_id = ANY(camera_ids);
  PERFORM bump_node_config_generation(servers);
END;
$$;

-- camera_setup itself: create/delete/move. A move bumps both the new and the previous owner.
CREATE FUNCTION camera_setup_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.server_id]);
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    PERFORM bump_node_config_generation(ARRAY[NEW.server_id]);
    RETURN NEW;
  END IF;
  PERFORM bump_node_config_generation(ARRAY[NEW.server_id]);
  IF OLD.server_id IS DISTINCT FROM NEW.server_id THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.server_id]);
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER camera_setup_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON camera_setup
  FOR EACH ROW EXECUTE FUNCTION camera_setup_node_generation_trigger();

-- Per-camera child tables keyed by camera_id.
CREATE FUNCTION camera_child_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_generation_for_cameras(ARRAY[OLD.camera_id]);
    RETURN OLD;
  ELSIF TG_OP = 'UPDATE' THEN
    IF OLD.camera_id IS DISTINCT FROM NEW.camera_id THEN
      PERFORM bump_node_generation_for_cameras(ARRAY[OLD.camera_id]);
    END IF;
    PERFORM bump_node_generation_for_cameras(ARRAY[NEW.camera_id]);
    RETURN NEW;
  END IF;
  PERFORM bump_node_generation_for_cameras(ARRAY[NEW.camera_id]);
  RETURN NEW;
END;
$$;

CREATE TRIGGER camera_stream_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON camera_stream
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER camera_storage_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON camera_storage
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER camera_schedule_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON camera_schedule
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER camera_states_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON camera_states
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER device_settings_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON device_settings
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER onvif_alarm_filter_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON onvif_alarm_filter
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER onvif_event_subscription_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON onvif_event_subscription
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER ptz_calibration_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON ptz_calibration
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER ptz_tracking_policy_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON ptz_tracking_policy
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();
CREATE TRIGGER analytics_watch_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON analytics_watch
  FOR EACH ROW EXECUTE FUNCTION camera_child_node_generation_trigger();

CREATE FUNCTION device_config_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_generation_for_cameras(ARRAY[OLD.device_id]);
    RETURN OLD;
  ELSIF TG_OP = 'UPDATE' THEN
    PERFORM bump_node_generation_for_cameras(ARRAY[NEW.device_id]);
    IF OLD.device_id IS DISTINCT FROM NEW.device_id THEN
      PERFORM bump_node_generation_for_cameras(ARRAY[OLD.device_id]);
    END IF;
    RETURN NEW;
  END IF;
  PERFORM bump_node_generation_for_cameras(ARRAY[NEW.device_id]);
  RETURN NEW;
END;
$$;

CREATE TRIGGER device_config_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON device_config
  FOR EACH ROW EXECUTE FUNCTION device_config_node_generation_trigger();

CREATE FUNCTION ptz_slave_binding_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_generation_for_cameras(ARRAY[OLD.slave_camera_id, OLD.master_camera_id]);
    RETURN OLD;
  ELSIF TG_OP = 'UPDATE' THEN
    PERFORM bump_node_generation_for_cameras(
      ARRAY[NEW.slave_camera_id, NEW.master_camera_id, OLD.slave_camera_id, OLD.master_camera_id]);
    RETURN NEW;
  END IF;
  PERFORM bump_node_generation_for_cameras(ARRAY[NEW.slave_camera_id, NEW.master_camera_id]);
  RETURN NEW;
END;
$$;

CREATE TRIGGER ptz_slave_binding_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON ptz_slave_binding
  FOR EACH ROW EXECUTE FUNCTION ptz_slave_binding_node_generation_trigger();

CREATE FUNCTION ptz_slave_binding_point_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_generation_for_cameras(ARRAY[OLD.slave_camera_id]);
    RETURN OLD;
  ELSIF TG_OP = 'UPDATE' THEN
    PERFORM bump_node_generation_for_cameras(ARRAY[NEW.slave_camera_id]);
    IF OLD.slave_camera_id IS DISTINCT FROM NEW.slave_camera_id THEN
      PERFORM bump_node_generation_for_cameras(ARRAY[OLD.slave_camera_id]);
    END IF;
    RETURN NEW;
  END IF;
  PERFORM bump_node_generation_for_cameras(ARRAY[NEW.slave_camera_id]);
  RETURN NEW;
END;
$$;

CREATE TRIGGER ptz_slave_binding_point_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON ptz_slave_binding_point
  FOR EACH ROW EXECUTE FUNCTION ptz_slave_binding_point_node_generation_trigger();

-- Shared recording profile: reverse lookup by its indexed references from camera_stream.
CREATE FUNCTION recording_profile_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
BEGIN
  SELECT array_agg(DISTINCT cs.server_id) INTO servers
  FROM camera_stream st
  JOIN camera_setup cs ON cs.camera_id = st.camera_id
  WHERE st.recording_profile_id = OLD.id OR st.override_profile_id = OLD.id;
  PERFORM bump_node_config_generation(servers);
  IF TG_OP = 'DELETE' THEN
    RETURN OLD;
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER recording_profile_updated_node_generation
  AFTER UPDATE ON recording_profile
  FOR EACH ROW EXECUTE FUNCTION recording_profile_node_generation_trigger();
CREATE TRIGGER recording_profile_deleted_node_generation
  BEFORE DELETE ON recording_profile
  FOR EACH ROW EXECUTE FUNCTION recording_profile_node_generation_trigger();

-- Shared recording schedule and its windows: resolve assigned cameras through camera_schedule.
CREATE FUNCTION recording_schedule_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
  new_servers text[];
BEGIN
  SELECT array_agg(DISTINCT cs.server_id) INTO servers
  FROM camera_schedule a
  JOIN camera_setup cs ON cs.camera_id = a.camera_id
  WHERE a.schedule_id = OLD.id;
  IF TG_OP = 'UPDATE' AND NEW.id IS DISTINCT FROM OLD.id THEN
    SELECT array_agg(DISTINCT cs.server_id) INTO new_servers
    FROM camera_schedule a
    JOIN camera_setup cs ON cs.camera_id = a.camera_id
    WHERE a.schedule_id = NEW.id;
    servers := servers || new_servers;
  END IF;
  PERFORM bump_node_config_generation(servers);
  IF TG_OP = 'DELETE' THEN
    RETURN OLD;
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER recording_schedule_updated_node_generation
  AFTER UPDATE ON recording_schedule
  FOR EACH ROW EXECUTE FUNCTION recording_schedule_node_generation_trigger();
CREATE TRIGGER recording_schedule_deleted_node_generation
  BEFORE DELETE ON recording_schedule
  FOR EACH ROW EXECUTE FUNCTION recording_schedule_node_generation_trigger();

CREATE FUNCTION recording_schedule_window_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
  new_servers text[];
BEGIN
  IF TG_OP = 'DELETE' THEN
    SELECT array_agg(DISTINCT cs.server_id) INTO servers
    FROM camera_schedule a
    JOIN camera_setup cs ON cs.camera_id = a.camera_id
    WHERE a.schedule_id = OLD.schedule_id;
    PERFORM bump_node_config_generation(servers);
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    SELECT array_agg(DISTINCT cs.server_id) INTO servers
    FROM camera_schedule a
    JOIN camera_setup cs ON cs.camera_id = a.camera_id
    WHERE a.schedule_id = NEW.schedule_id;
    PERFORM bump_node_config_generation(servers);
    RETURN NEW;
  END IF;
  SELECT array_agg(DISTINCT cs.server_id) INTO servers
  FROM camera_schedule a
  JOIN camera_setup cs ON cs.camera_id = a.camera_id
  WHERE a.schedule_id = OLD.schedule_id;
  IF NEW.schedule_id IS DISTINCT FROM OLD.schedule_id THEN
    SELECT array_agg(DISTINCT cs.server_id) INTO new_servers
    FROM camera_schedule a
    JOIN camera_setup cs ON cs.camera_id = a.camera_id
    WHERE a.schedule_id = NEW.schedule_id;
    servers := servers || new_servers;
  END IF;
  PERFORM bump_node_config_generation(servers);
  RETURN NEW;
END;
$$;

CREATE TRIGGER recording_schedule_window_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON recording_schedule_window
  FOR EACH ROW EXECUTE FUNCTION recording_schedule_window_node_generation_trigger();

-- Storage catalog: its physical owner and any camera recording to it.
CREATE FUNCTION storage_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
BEGIN
  IF TG_OP = 'DELETE' THEN
    SELECT array_agg(DISTINCT x.server_id) INTO servers
    FROM (
      SELECT OLD.owner_server_id AS server_id
      UNION
      SELECT cs.server_id
      FROM camera_storage a
      JOIN camera_setup cs ON cs.camera_id = a.camera_id
      WHERE a.storage_id = OLD.storage_id
    ) x;
    PERFORM bump_node_config_generation(servers);
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    PERFORM bump_node_config_generation(ARRAY[NEW.owner_server_id]);
    RETURN NEW;
  END IF;
  SELECT array_agg(DISTINCT x.server_id) INTO servers
  FROM (
    SELECT NEW.owner_server_id AS server_id
    UNION
    SELECT OLD.owner_server_id
    WHERE OLD.owner_server_id IS DISTINCT FROM NEW.owner_server_id
    UNION
    SELECT cs.server_id
    FROM camera_storage a
    JOIN camera_setup cs ON cs.camera_id = a.camera_id
    WHERE a.storage_id = NEW.storage_id
  ) x;
  PERFORM bump_node_config_generation(servers);
  RETURN NEW;
END;
$$;

CREATE TRIGGER storage_insert_update_node_generation
  AFTER INSERT OR UPDATE ON storage
  FOR EACH ROW EXECUTE FUNCTION storage_node_generation_trigger();
CREATE TRIGGER storage_delete_node_generation
  BEFORE DELETE ON storage
  FOR EACH ROW EXECUTE FUNCTION storage_node_generation_trigger();

-- MediaMTX server rows: their owning node and every camera whose explicit assignment names them.
CREATE FUNCTION media_mtx_server_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
BEGIN
  IF TG_OP = 'DELETE' THEN
    SELECT array_agg(DISTINCT x.server_id) INTO servers
    FROM (
      SELECT OLD.server_id
      UNION
      SELECT cs.server_id
      FROM camera_setup cs
      WHERE cs.media_mtx_server_id = OLD.id
    ) x;
    PERFORM bump_node_config_generation(servers);
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    PERFORM bump_node_config_generation(ARRAY[NEW.server_id]);
    RETURN NEW;
  END IF;
  SELECT array_agg(DISTINCT x.server_id) INTO servers
  FROM (
    SELECT NEW.server_id
    UNION
    SELECT OLD.server_id
    WHERE OLD.server_id IS DISTINCT FROM NEW.server_id
    UNION
    SELECT cs.server_id
    FROM camera_setup cs
    WHERE cs.media_mtx_server_id = NEW.id
  ) x;
  PERFORM bump_node_config_generation(servers);
  RETURN NEW;
END;
$$;

CREATE TRIGGER media_mtx_server_insert_update_node_generation
  AFTER INSERT OR UPDATE ON media_mtx_server
  FOR EACH ROW EXECUTE FUNCTION media_mtx_server_node_generation_trigger();
CREATE TRIGGER media_mtx_server_delete_node_generation
  BEFORE DELETE ON media_mtx_server
  FOR EACH ROW EXECUTE FUNCTION media_mtx_server_node_generation_trigger();

CREATE FUNCTION media_server_node_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.server_id]);
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    PERFORM bump_node_config_generation(ARRAY[NEW.server_id]);
    RETURN NEW;
  END IF;
  PERFORM bump_node_config_generation(ARRAY[NEW.server_id]);
  IF OLD.server_id IS DISTINCT FROM NEW.server_id THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.server_id]);
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER media_server_node_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON media_server_node
  FOR EACH ROW EXECUTE FUNCTION media_server_node_node_generation_trigger();

-- Device registry identity for cameras: enable/disable, deletion/trash, integration instance.
CREATE FUNCTION device_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    IF OLD.kind = 'camera' THEN
      PERFORM bump_node_generation_for_cameras(ARRAY[OLD.id]);
    END IF;
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    IF NEW.kind = 'camera' THEN
      PERFORM bump_node_generation_for_cameras(ARRAY[NEW.id]);
    END IF;
    RETURN NEW;
  END IF;
  IF NEW.kind = 'camera' THEN
    PERFORM bump_node_generation_for_cameras(ARRAY[NEW.id]);
  ELSIF OLD.kind = 'camera' THEN
    PERFORM bump_node_generation_for_cameras(ARRAY[OLD.id]);
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER device_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON device
  FOR EACH ROW EXECUTE FUNCTION device_node_generation_trigger();

-- Integration definitions and placements: declarative changes resolve cameras through the
-- device's (integration, instance_app_id) reverse index; runtime heartbeats do not.
CREATE FUNCTION integration_instance_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
BEGIN
  IF TG_OP = 'DELETE' THEN
    SELECT array_agg(DISTINCT cs.server_id) INTO servers
    FROM device d
    JOIN camera_setup cs ON cs.camera_id = d.id
    WHERE d.kind = 'camera'
      AND d.integration = OLD.integration_id
      AND d.instance_app_id = OLD.app_id;
    PERFORM bump_node_config_generation(servers);
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    SELECT array_agg(DISTINCT cs.server_id) INTO servers
    FROM device d
    JOIN camera_setup cs ON cs.camera_id = d.id
    WHERE d.kind = 'camera'
      AND d.integration = NEW.integration_id
      AND d.instance_app_id = NEW.app_id;
    PERFORM bump_node_config_generation(servers);
    RETURN NEW;
  END IF;
  SELECT array_agg(DISTINCT cs.server_id) INTO servers
  FROM device d
  JOIN camera_setup cs ON cs.camera_id = d.id
  WHERE d.kind = 'camera'
    AND d.integration = OLD.integration_id
    AND d.instance_app_id = OLD.app_id;
  PERFORM bump_node_config_generation(servers);
  IF NEW.integration_id IS DISTINCT FROM OLD.integration_id OR NEW.app_id IS DISTINCT FROM OLD.app_id THEN
    SELECT array_agg(DISTINCT cs.server_id) INTO servers
    FROM device d
    JOIN camera_setup cs ON cs.camera_id = d.id
    WHERE d.kind = 'camera'
      AND d.integration = NEW.integration_id
      AND d.instance_app_id = NEW.app_id;
    PERFORM bump_node_config_generation(servers);
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER integration_instance_insert_delete_node_generation
  AFTER INSERT OR DELETE ON integration_instance
  FOR EACH ROW EXECUTE FUNCTION integration_instance_node_generation_trigger();
CREATE TRIGGER integration_instance_update_node_generation
  AFTER UPDATE ON integration_instance
  FOR EACH ROW
  WHEN (OLD.config IS DISTINCT FROM NEW.config
        OR OLD.desired_state IS DISTINCT FROM NEW.desired_state
        OR OLD.display_name IS DISTINCT FROM NEW.display_name
        OR OLD.integration_id IS DISTINCT FROM NEW.integration_id
        OR OLD.app_id IS DISTINCT FROM NEW.app_id)
  EXECUTE FUNCTION integration_instance_node_generation_trigger();

CREATE FUNCTION integration_placement_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.deployment_node]);
    RETURN OLD;
  ELSIF TG_OP = 'INSERT' THEN
    PERFORM bump_node_config_generation(ARRAY[NEW.deployment_node]);
    RETURN NEW;
  END IF;
  PERFORM bump_node_config_generation(ARRAY[NEW.deployment_node]);
  IF OLD.deployment_node IS DISTINCT FROM NEW.deployment_node THEN
    PERFORM bump_node_config_generation(ARRAY[OLD.deployment_node]);
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER integration_placement_node_generation
  AFTER INSERT OR UPDATE OR DELETE ON integration_instance_placement
  FOR EACH ROW EXECUTE FUNCTION integration_placement_node_generation_trigger();

CREATE FUNCTION integration_manifest_node_generation_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  servers text[];
BEGIN
  IF TG_OP = 'DELETE' THEN
    SELECT array_agg(DISTINCT cs.server_id) INTO servers
    FROM device d
    JOIN camera_setup cs ON cs.camera_id = d.id
    WHERE d.kind = 'camera'
      AND d.integration = OLD.integration_id;
    PERFORM bump_node_config_generation(servers);
    RETURN OLD;
  END IF;
  SELECT array_agg(DISTINCT cs.server_id) INTO servers
  FROM device d
  JOIN camera_setup cs ON cs.camera_id = d.id
  WHERE d.kind = 'camera'
    AND d.integration = NEW.integration_id;
  PERFORM bump_node_config_generation(servers);
  RETURN NEW;
END;
$$;

CREATE TRIGGER integration_manifest_updated_node_generation
  AFTER UPDATE ON integration_manifest
  FOR EACH ROW EXECUTE FUNCTION integration_manifest_node_generation_trigger();
CREATE TRIGGER integration_manifest_deleted_node_generation
  BEFORE DELETE ON integration_manifest
  FOR EACH ROW EXECUTE FUNCTION integration_manifest_node_generation_trigger();

-- Reverse-reference indexes used by the shared-dependency triggers above.
CREATE INDEX idx_camera_stream_recording_profile
  ON camera_stream (recording_profile_id) WHERE recording_profile_id IS NOT NULL;
CREATE INDEX idx_camera_stream_override_profile
  ON camera_stream (override_profile_id) WHERE override_profile_id IS NOT NULL;
CREATE INDEX idx_camera_schedule_schedule
  ON camera_schedule (schedule_id, camera_id);
CREATE INDEX idx_camera_setup_media_mtx
  ON camera_setup (media_mtx_server_id) WHERE media_mtx_server_id IS NOT NULL;
