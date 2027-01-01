-- The whole schema of ta_cfg, one baseline. There were no releases carrying data, so the
-- migrations that grew it one feature at a time are folded into this file and the database is
-- recreated instead of upgraded (docs/plans/square-merge/m2.4a-foundation.md).
--
-- Folded again on 2026-12-08 and on 2026-12-31, before the first commercial release.
--
-- Camera and storage ids are UUIDs: a camera's human-readable name is camera_setup.name, and a
-- storage's is its root_path. Proto and JSON keep carrying them as strings -- the DB layer is the
-- only place that knows the type.

CREATE EXTENSION IF NOT EXISTS pgcrypto;
-- The palette searches devices by name on the server with ILIKE '%...%'; only a trigram index
-- serves that.
CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE TABLE media_mtx_server (
  id          uuid    PRIMARY KEY DEFAULT gen_random_uuid(),
  name        text    NOT NULL,
  host        text    NOT NULL DEFAULT '',
  webrtc_host text    NOT NULL DEFAULT '',
  rtsp_port   integer NOT NULL DEFAULT 8554,
  webrtc_port integer NOT NULL DEFAULT 8889,
  api_port    integer NOT NULL DEFAULT 9997,
  -- Configurable STUN server for browser WebRTC (WHEP) playback.
  -- Empty string means "no STUN at all" — LAN-only host candidates.
  stun_url    text    NOT NULL DEFAULT '',
  -- Which node this MediaMTX belongs to. video_srv pushes a camera's stream to the
  -- MediaMTX assigned to that camera, so an assignment that ignores the node sends video
  -- across whatever link separates them. NULL means "shared": the server answers for any
  -- node, which is what a single-box installation has.
  server_id   text    NULL,
  publish_user text   NOT NULL DEFAULT '',
  publish_pass text   NOT NULL DEFAULT '',
  read_user    text   NOT NULL DEFAULT '',
  read_pass    text   NOT NULL DEFAULT '',
  -- Whether cameras publishing here get their HEVC re-encoded to H.264 for WebRTC.
  transcode_hevc boolean NOT NULL DEFAULT false,
  -- External servers are registered by the operator; their Control API is never used and the
  -- read account is only handed to the owner Node. Shared servers are external and prefix every
  -- path with this Site's durable id (<site_id>/<camera_id>/<stream_name>).
  external boolean NOT NULL DEFAULT false,
  shared_across_sites boolean NOT NULL DEFAULT false,
  site_prefix text NOT NULL DEFAULT '',
  CHECK (NOT shared_across_sites OR (external AND site_prefix <> '')),
  CHECK (site_prefix = '' OR site_prefix !~ '[/\\]')
);

-- Owner-side WHEP session leases (plan 47g §4). Stored only in a Node's local local ta_cfg by its
-- VmsSingleton; the Site's tables never carry a session URL. pending is written before the POST to
-- MediaMTX; open carries the verified same-origin Location path; closing/close_unconfirmed keep a
-- durable retry target until the DELETE is confirmed. No FK cascades: removing a camera or a
-- MediaMTX row must not erase the binding needed to close an existing session.
CREATE TABLE live_session (
  session_id           text        PRIMARY KEY,
  owner_server_id      text        NOT NULL,
  camera_id            uuid        NOT NULL,
  stream_name          text        NOT NULL,
  owner                text        NOT NULL DEFAULT '',
  media_mtx_server_id  uuid        NOT NULL,
  physical_path        text        NOT NULL,
  assignment_revision  bigint      NOT NULL CHECK (assignment_revision > 0),
  server_origin        text        NOT NULL,
  location_path        text        NOT NULL DEFAULT '',
  state                text        NOT NULL CHECK (state IN ('pending','open','closing','closed','close_unconfirmed')),
  close_detail         text        NOT NULL DEFAULT '',
  expires_at           timestamptz NOT NULL,
  created_at           timestamptz NOT NULL DEFAULT now(),
  updated_at           timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX idx_live_session_due
  ON live_session (state, expires_at);
CREATE INDEX idx_live_session_owner
  ON live_session (owner_server_id, state);

-- Device integration registry (D0). The manifest belongs to the integration — one contract for
-- every instance — while an instance is one Dapr address serving its own devices.
CREATE TABLE integration_manifest (
  integration_id text        PRIMARY KEY,
  api_version    integer     NOT NULL,
  -- Canonical JSON, written by the registry after parsing and validating the model.
  manifest       jsonb       NOT NULL,
  CHECK (integration_id ~ '^[a-z][a-z0-9_]*$'),
  CHECK (api_version > 0),
  CHECK (jsonb_typeof(manifest) = 'object')
);

-- An instance row may be a definition with no running process (version and last_seen_at NULL).
-- display_name, config, desired_state and managed_by hold the administrator's fields; placement
-- is a separate table because the machine that applies it changes independently.
CREATE TABLE integration_instance (
  integration_id text        NOT NULL REFERENCES integration_manifest(integration_id) ON DELETE CASCADE,
  app_id         text        NOT NULL,
  version        text        NULL,
  last_seen_at   timestamptz NULL DEFAULT now(),
  display_name   text        NOT NULL,
  config         jsonb       NULL,
  desired_state  text        NOT NULL DEFAULT 'running',
  managed_by     text        NOT NULL DEFAULT 'registered',
  PRIMARY KEY (integration_id, app_id),
  CHECK (app_id ~ '^[a-z][a-z0-9._-]*$'),
  CHECK (version IS NULL OR version <> ''),
  CHECK (config IS NULL OR jsonb_typeof(config) = 'object'),
  CHECK (desired_state IN ('running', 'stopped')),
  CHECK (managed_by IN ('registered', 'defined', 'builtin'))
);

-- The Dapr app id is one address in one deployment: a second integration holding it is a
-- deployment error, not another instance.
CREATE UNIQUE INDEX ux_integration_instance_app_id ON integration_instance (app_id);

CREATE TABLE integration_instance_placement (
  app_id          text PRIMARY KEY
    REFERENCES integration_instance(app_id) ON DELETE CASCADE,
  -- A deployment node identifier (`vms`, `vms-<name>`), not a media server id.
  deployment_node text NOT NULL,
  CHECK (app_id ~ '^[a-z][a-z0-9._-]*$'),
  CHECK (deployment_node ~ '^[a-z][a-z0-9._-]*$')
);

CREATE INDEX idx_integration_instance_placement_node
  ON integration_instance_placement (deployment_node);

-- What an adapter on a Node last reported: registration (version, canonical manifest) and its
-- latest heartbeat. It is an observation, never a declaration: only an instance already placed on
-- that node is accepted, and no manifest, instance or device assignment is created from it.
CREATE TABLE integration_observation (
  server_id       text        NOT NULL,
  integration_id  text        NOT NULL,
  app_id          text        NOT NULL,
  api_version     integer     NOT NULL CHECK (api_version > 0),
  version         text        NOT NULL,
  manifest        jsonb       NOT NULL CHECK (jsonb_typeof(manifest) = 'object'),
  registered_at   timestamptz NOT NULL,
  last_seen_at    timestamptz NOT NULL,
  PRIMARY KEY (server_id, app_id),
  FOREIGN KEY (integration_id, app_id)
    REFERENCES integration_instance (integration_id, app_id) ON DELETE CASCADE,
  CHECK (server_id ~ '^[a-z][a-z0-9._-]*$')
);

CREATE INDEX idx_integration_observation_app_id
  ON integration_observation (app_id);

-- Device registry (D1). A device is identified by its id, kind and integration; the camera is the
-- only core-owned kind today, and its detail stays in camera_setup with camera_id as the key.
-- status is the trash lifecycle: active, trashed, deleting (history purged before row removal).
CREATE TABLE device (
  id              uuid        PRIMARY KEY,
  kind            text        NOT NULL,
  integration     text        NOT NULL,
  name            text        NOT NULL DEFAULT '',
  enabled         boolean     NOT NULL DEFAULT true,
  generation      uuid        NOT NULL,
  config_revision bigint      NOT NULL DEFAULT 1,
  created_at      timestamptz NOT NULL DEFAULT now(),
  instance_app_id text        NULL,
  status          text        NOT NULL DEFAULT 'active'
                  CHECK (status IN ('active', 'trashed', 'deleting')),
  trashed_at      timestamptz NULL,
  CHECK (kind ~ '^[a-z][a-z0-9_]*$'),
  CHECK (integration ~ '^[a-z][a-z0-9_]*$'),
  CHECK (config_revision > 0),
  CONSTRAINT device_instance_fk
    FOREIGN KEY (integration, instance_app_id)
    REFERENCES integration_instance (integration_id, app_id)
    ON DELETE SET NULL (instance_app_id)
);

CREATE INDEX idx_device_kind_name ON device (kind, name, id);
CREATE INDEX idx_device_kind_id ON device (kind, id);
CREATE INDEX idx_device_integration ON device (integration, id);
CREATE INDEX idx_device_instance
  ON device (integration, instance_app_id) WHERE instance_app_id IS NOT NULL;
CREATE INDEX idx_device_name_trgm ON device USING gin (name gin_trgm_ops);
CREATE INDEX idx_device_name_id ON device (name, id);
CREATE INDEX idx_device_status_trashed
  ON device (status, trashed_at DESC, id DESC)
  WHERE status <> 'active';

-- Configuration of every manifest-driven kind: the values are validated against the kind's field
-- descriptors and stored as one JSON object. schema_version is the kind's schema_version at the
-- time of the write.
CREATE TABLE device_config (
  device_id      uuid    PRIMARY KEY REFERENCES device (id) ON DELETE CASCADE,
  schema_version integer NOT NULL,
  config         jsonb   NOT NULL,
  CHECK (jsonb_typeof(config) = 'object'),
  CHECK (schema_version > 0)
);

-- Plan 47d §1: the MediaMTX destination belongs to the node, not to a random catalog pick.
-- media_mtx_server.server_id stays the allowed-node restriction (NULL = shared in this Site);
-- media_server_node.media_mtx_server_id is the node default and camera_setup.media_mtx_server_id
-- an explicit per-camera override. The rule is: explicit override -> node default -> no live.
-- Deleting a referenced server is refused (RESTRICT) until references are cleared explicitly.
CREATE TABLE camera_setup (
  camera_id           uuid    PRIMARY KEY,
  server_id           text    NOT NULL,
  cred_user           text    NULL,
  cred_pass           text    NULL,
  onvif_ip            text    NULL,
  onvif_port          integer NULL,
  media_mtx_server_id uuid    NULL REFERENCES media_mtx_server(id) ON DELETE RESTRICT,
  name                text    NOT NULL DEFAULT '',
  onvif_xaddr         text    NULL,

  -- Automatic recovery of archive gaps from the camera's own storage, and which of our
  -- streams the recovered footage belongs to; empty means off.
  edge_backfill_stream    text             NOT NULL DEFAULT '',

  -- Re-encode this camera's finished clips with ROI. Off by default.
  roi_transcode           boolean          NOT NULL DEFAULT false,

  -- How long a clip stays untouched before the pass may re-encode it, in hours.
  roi_delay_hours         double precision NOT NULL DEFAULT 0,

  -- The band of ROI coverage in which re-encoding is worth doing.
  roi_min_coverage        double precision NOT NULL DEFAULT 0,
  roi_max_coverage        double precision NOT NULL DEFAULT 1,

  -- Ignore the object boxes this camera puts in its own RTSP metadata track.
  onvif_metadata_disabled boolean          NOT NULL DEFAULT false,

  -- Whether the camera really has a motor behind the ONVIF PTZ service it advertises.
  has_telemetry           boolean          NOT NULL DEFAULT false,

  -- Take the camera's place on the map from the device's own ONVIF position.
  geo_from_device         boolean          NOT NULL DEFAULT false,

  -- Record where a camera's analytics saw moving objects and keep that history for the map.
  store_tracks            boolean          NOT NULL DEFAULT true,

  -- Plan 47d §3: monotonic assignment revision owned by the camera; advances on every node move.
  assignment_revision     bigint           NOT NULL DEFAULT 1
                          CHECK (assignment_revision > 0)
);

ALTER TABLE camera_setup
  ADD CONSTRAINT camera_setup_device_fk
  FOREIGN KEY (camera_id) REFERENCES device (id) ON DELETE CASCADE;

CREATE INDEX idx_camera_setup_name ON camera_setup (name, camera_id);
CREATE INDEX idx_camera_setup_server ON camera_setup (server_id, camera_id);
CREATE INDEX idx_camera_setup_media_mtx
  ON camera_setup (media_mtx_server_id) WHERE media_mtx_server_id IS NOT NULL;

CREATE TABLE recording_profile (
  id                  uuid    PRIMARY KEY DEFAULT gen_random_uuid(),
  name                text    NOT NULL UNIQUE,
  mode                text    NOT NULL DEFAULT 'continuous',
  pre_record_seconds  integer NOT NULL DEFAULT 0,
  post_record_seconds integer NOT NULL DEFAULT 0,
  segment_seconds     integer NOT NULL DEFAULT 60,
  is_override_preset  boolean NOT NULL DEFAULT false,
  is_builtin          boolean NOT NULL DEFAULT false
);

-- Well-known UUIDs so default profiles survive re-deploys
INSERT INTO recording_profile (id, name, mode, pre_record_seconds, post_record_seconds, segment_seconds, is_override_preset, is_builtin) VALUES
  ('00000000-0000-0000-0000-000000000001', 'Continuous',    'continuous', 0, 0, 60, true, true),
  ('00000000-0000-0000-0000-000000000002', 'Pre-alarm',     'prealarm',  5, 5, 5,  true, true),
  ('00000000-0000-0000-0000-000000000003', 'Recording Off', 'off',       0, 0, 60, true, true);

-- Recording schedules: named sets of time windows assigned to cameras. While a window is open the
-- camera records continuously, overriding both the stream's base profile and any manual/alarm
-- override. Active/inactive state is always recomputed by VmsCfg from the wall clock.
CREATE TABLE recording_schedule (
  id              uuid    PRIMARY KEY DEFAULT gen_random_uuid(),
  name            text    NOT NULL UNIQUE,
  timezone        text    NOT NULL DEFAULT 'UTC',
  -- Seconds to switch recording on ahead of a window start.
  lead_in_seconds integer NOT NULL DEFAULT 5
);

-- Seconds are counted from local midnight in the schedule's timezone, so 0..86400. end_second is
-- exclusive, and end_second <= start_second means the window wraps past midnight. Windows are
-- additive.
CREATE TABLE recording_schedule_window (
  id           uuid     PRIMARY KEY DEFAULT gen_random_uuid(),
  schedule_id  uuid     NOT NULL REFERENCES recording_schedule(id) ON DELETE CASCADE,
  kind         text     NOT NULL,  -- 'weekly' | 'date'
  day_of_week  smallint NULL,      -- 0=Sunday..6=Saturday, NULL for 'date'
  date_value   date     NULL,      -- NULL for 'weekly'
  start_second integer  NOT NULL,
  end_second   integer  NOT NULL
);

CREATE INDEX idx_schedule_window_schedule ON recording_schedule_window (schedule_id);

-- override_profile_id is the manual intent owned by the Site; override_revision advances only
-- when that intent actually changes (including an explicit clear), so a repeated command or an
-- unrelated edit keeps the revision and cannot cancel a local alarm lease on apply.
CREATE TABLE camera_stream (
  camera_id             uuid        NOT NULL REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  stream_name           text        NOT NULL,
  profile_token         text        NOT NULL DEFAULT '',
  path                  text        NOT NULL DEFAULT '',
  web_rtc               boolean     NOT NULL DEFAULT false,
  recording_profile_id  uuid        NULL REFERENCES recording_profile(id) ON DELETE SET NULL,
  override_profile_id   uuid        NULL REFERENCES recording_profile(id) ON DELETE SET NULL,
  alarm_override_until  timestamptz NULL,
  disabled              boolean     NULL,
  -- Viewing and recording are independent: false keeps the stream available for live playback
  -- while excluding it from schedules and recording overrides.
  recordable            boolean     NOT NULL DEFAULT true,
  -- Resolution declared by the bound ONVIF profile. Zero means unknown.
  declared_width        integer     NOT NULL DEFAULT 0,
  declared_height       integer     NOT NULL DEFAULT 0,
  override_revision     bigint      NOT NULL DEFAULT 0 CHECK (override_revision >= 0),
  PRIMARY KEY (camera_id, stream_name)
);

CREATE INDEX idx_camera_stream_camera_id
  ON camera_stream (camera_id);
CREATE INDEX idx_camera_stream_alarm_override
  ON camera_stream (alarm_override_until)
  WHERE alarm_override_until IS NOT NULL;
CREATE INDEX idx_camera_stream_recording_profile
  ON camera_stream (recording_profile_id) WHERE recording_profile_id IS NOT NULL;
CREATE INDEX idx_camera_stream_override_profile
  ON camera_stream (override_profile_id) WHERE override_profile_id IS NOT NULL;

-- Plan 47d §1: a storage row names its physical owner, and the Site keeps the mapping from its
-- logical storage_id to the Node-local UUID that owns the canonical path and physical limits.
-- Uniqueness and overlap are scoped to the owner: two nodes may each use /data/media_storage on
-- their own host, while one node cannot have two roots that are equal or nested.
CREATE TABLE storage (
  storage_id      uuid    PRIMARY KEY,
  root_path       text    NOT NULL,
  reserved_bytes  bigint  NOT NULL DEFAULT 0,
  -- Out of service without being removed. This keeps the row and the assignments and only stops
  -- new recordings from choosing it; clips already on it stay readable.
  disabled        boolean NOT NULL DEFAULT false,
  owner_server_id text    NOT NULL DEFAULT '',
  local_storage_id uuid   NOT NULL DEFAULT gen_random_uuid()
);

CREATE UNIQUE INDEX ux_storage_owner_root_path
  ON storage (owner_server_id, lower(root_path));
CREATE UNIQUE INDEX ux_storage_owner_local_id
  ON storage (owner_server_id, local_storage_id);

CREATE TABLE camera_storage (
  camera_id  uuid    NOT NULL REFERENCES camera_setup(camera_id)  ON DELETE CASCADE,
  storage_id uuid    NOT NULL REFERENCES storage(storage_id)       ON DELETE CASCADE,
  priority   integer NOT NULL DEFAULT 0,
  PRIMARY KEY (camera_id, storage_id)
);

CREATE INDEX idx_camera_storage_priority
  ON camera_storage (camera_id, priority ASC);
CREATE INDEX idx_camera_storage_storage
  ON camera_storage (storage_id, camera_id);

CREATE TABLE camera_schedule (
  camera_id   uuid NOT NULL REFERENCES camera_setup(camera_id)     ON DELETE CASCADE,
  schedule_id uuid NOT NULL REFERENCES recording_schedule(id)      ON DELETE CASCADE,
  PRIMARY KEY (camera_id, schedule_id)
);

CREATE INDEX idx_camera_schedule_schedule
  ON camera_schedule (schedule_id, camera_id);

-- Durable request for the default storage assignment of a created camera. The camera declaration
-- and the request commit together; the repeatable completion inserts camera_storage, bumps the
-- camera's config_revision and drops the request in one transaction.
CREATE TABLE camera_storage_assignment_pending (
  camera_id uuid PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE
);

-- 'wall' monitors are the shared, admin-managed video walls. 'investigation' boards belong to the
-- operator who created them and are only ever listed back to that operator.
CREATE TABLE monitor (
  id      uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  name    text NOT NULL,
  layout  text NOT NULL DEFAULT '2x2',
  kind    text NOT NULL DEFAULT 'wall',
  owner   text NOT NULL DEFAULT '',
  -- Names only have to be unique within one owner's set.
  CONSTRAINT monitor_name_kind_owner_key UNIQUE (name, kind, owner)
);

CREATE INDEX idx_monitor_kind_owner ON monitor (kind, owner);

CREATE TABLE monitor_camera (
  monitor_id  uuid NOT NULL REFERENCES monitor(id) ON DELETE CASCADE,
  position    int  NOT NULL,
  camera_id   uuid NOT NULL REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  PRIMARY KEY (monitor_id, position)
);

CREATE INDEX idx_monitor_camera_mid ON monitor_camera (monitor_id, position ASC);

CREATE TABLE monitor_slot (
  monitor_id  uuid NOT NULL REFERENCES monitor(id) ON DELETE CASCADE,
  slot_index  int  NOT NULL,
  camera_id   uuid NOT NULL REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  PRIMARY KEY (monitor_id, slot_index)
);

CREATE TABLE monitor_slot_pref (
  owner       text NOT NULL,
  monitor_id  uuid NOT NULL REFERENCES monitor(id) ON DELETE CASCADE,
  slot_index  int  NOT NULL,
  stream_name text NOT NULL DEFAULT '',
  PRIMARY KEY (owner, monitor_id, slot_index)
);

CREATE INDEX idx_monitor_slot_pref_lookup
  ON monitor_slot_pref (owner, monitor_id);

CREATE TABLE onvif_alarm_filter (
  id              uuid    PRIMARY KEY DEFAULT gen_random_uuid(),
  camera_id       uuid    NOT NULL REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  filter_text     text    NOT NULL,
  timeout_seconds integer NOT NULL DEFAULT 30,
  text_filter     text    NOT NULL DEFAULT ''
);

CREATE INDEX idx_onvif_alarm_filter_camera_id ON onvif_alarm_filter (camera_id);

CREATE TABLE onvif_event_subscription (
  camera_id            uuid    PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  subscribed           boolean NOT NULL DEFAULT true,
  poll_timeout_seconds integer NOT NULL DEFAULT 5,
  message_limit        integer NOT NULL DEFAULT 1024
);

-- A camera is armed the way a sensor is: an explicit mode, otherwise the zone it stands in,
-- otherwise not at all. `armed` stays the effective flag every other service reads; the mode
-- itself belongs to VmsMap's device_object_settings.
CREATE TABLE camera_states (
  camera_id uuid    PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  armed     boolean NOT NULL DEFAULT false
);

-- What the operator says about a camera's digital inputs and relays. A camera stays one row of
-- camera_setup; its parts are described here, keyed by the ONVIF token the device itself uses.
-- The behaviour columns live in VmsMap's device_object_settings; only the display name stays.
CREATE TABLE device_settings (
  camera_id     uuid NOT NULL REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  kind          text NOT NULL CHECK (kind IN ('digital_input','relay')),
  token         text NOT NULL,
  name          text NOT NULL DEFAULT '',
  PRIMARY KEY (camera_id, kind, token)
);

-- The definitions an alarm is raised under. The alarm rows themselves live in VmsMap's database.
CREATE TABLE alarm_definitions (
  id         uuid NOT NULL PRIMARY KEY,
  name       text NOT NULL UNIQUE,
  severity   text NOT NULL DEFAULT 'warning' CHECK (severity IN ('warning', 'critical')),
  ack_policy text NOT NULL DEFAULT 'required'  CHECK (ack_policy IN ('required', 'auto_on_normal'))
);

-- Fixed ids: a raise travels the bus as a UUID and the alarm row keeps it forever.
INSERT INTO alarm_definitions (id, name, severity, ack_policy) VALUES
  ('00000000-0000-0000-0000-00000000a101', 'sensor',       'warning', 'required'),
  ('00000000-0000-0000-0000-00000000a102', 'retention',    'warning', 'auto_on_normal'),
  ('00000000-0000-0000-0000-00000000a103', 'subscription', 'warning', 'required');

CREATE TABLE ptz_calibration (
  camera_id    uuid PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  pan_dx       real NOT NULL,
  pan_dy       real NOT NULL,
  tilt_dx      real NOT NULL,
  tilt_dy      real NOT NULL,
  confidence   real NOT NULL DEFAULT 0,
  calibrated_at timestamptz NOT NULL DEFAULT now(),
  method       text NOT NULL DEFAULT 'auto'
);

CREATE TABLE ptz_tracking_policy (
  camera_id uuid    PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  enabled   boolean NOT NULL DEFAULT false,
  kinds     text    NOT NULL DEFAULT '',
  sources   text    NOT NULL DEFAULT 'cv,onvif',
  -- CASCADE so deleting the master leaves the slave switched off rather than hunting on its own.
  master_camera_id uuid REFERENCES camera_setup(camera_id) ON DELETE CASCADE
);

CREATE TABLE ptz_slave_binding (
  slave_camera_id  uuid PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  master_camera_id uuid NOT NULL REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  method           text NOT NULL DEFAULT 'absolute',
  calibrated_at    timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE ptz_slave_binding_point (
  slave_camera_id uuid NOT NULL REFERENCES ptz_slave_binding(slave_camera_id) ON DELETE CASCADE,
  ordinal         int  NOT NULL,
  master_x        real NOT NULL,
  master_y        real NOT NULL,
  pan             real,
  tilt            real,
  preset_token    text,
  preset_name     text,
  PRIMARY KEY (slave_camera_id, ordinal)
);

CREATE TABLE analytics_watch (
  camera_id          uuid    PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  stream_name        text    NOT NULL,
  enabled            boolean NOT NULL DEFAULT false,
  classes            text    NOT NULL DEFAULT 'person',
  min_confidence     real    NOT NULL DEFAULT 0.5,
  sample_fps         integer NOT NULL DEFAULT 1,
  attach_debug_crops boolean NOT NULL DEFAULT false,
  timeout_seconds    integer NOT NULL DEFAULT 10,
  store_embeddings   boolean NOT NULL DEFAULT false
);

-- The deployment's nodes: one row per media server with the services pinned to its machine.
-- media_mtx_server_id is the node's default MediaMTX destination (explicit override on the
-- camera wins; NULL means no live destination, never an automatic fallback).
CREATE TABLE media_server_node (
  server_id   text        PRIMARY KEY,
  fs_id       text        NOT NULL,
  onvif_id    text        NOT NULL,
  logger_id   text        NOT NULL,
  roi_id      text        NOT NULL DEFAULT '',
  name        text        NOT NULL UNIQUE,
  address     text        NOT NULL DEFAULT '',
  media_mtx   boolean     NOT NULL DEFAULT false,
  configured  boolean     NOT NULL DEFAULT false,
  enrolled_at timestamptz NOT NULL DEFAULT now(),
  analytics_id text       NOT NULL DEFAULT '',
  active      boolean     NOT NULL DEFAULT true,
  media_mtx_server_id uuid NULL REFERENCES media_mtx_server(id) ON DELETE RESTRICT
);

-- Plan 47b: the Site's durable identity and the active-node selection. site_id is generated once
-- by the database and never derived from external configuration; pairs_imported marks the
-- one-time legacy import. Enrollment starts closed on a fresh database.
CREATE TABLE deployment (
  id              int     PRIMARY KEY CHECK (id = 1),
  enrollment_open boolean NOT NULL DEFAULT false,
  site_id         uuid    NOT NULL DEFAULT gen_random_uuid(),
  pairs_imported  boolean NOT NULL DEFAULT false
);
INSERT INTO deployment (id) VALUES (1);

-- Durable outbox for the runtime announcement after an alarm recording override expires. One row
-- per camera; generation is a sequence value so a delayed acknowledgement cannot delete a newer
-- row (ABA).
CREATE SEQUENCE alarm_override_expiry_generation_seq;

CREATE TABLE alarm_override_expiry_pending (
  camera_id  uuid   PRIMARY KEY REFERENCES camera_setup(camera_id) ON DELETE CASCADE,
  generation bigint NOT NULL DEFAULT nextval('alarm_override_expiry_generation_seq')
             CHECK (generation > 0)
);

-- Minimal link membership and session-number records shared by 47c and 47d. Site rows hold
-- next_session_number (reserved even when the handshake dies); Node rows hold the highest
-- accepted welcome number. recipient_public_key wraps node artifact secrets until 47h adds join.
CREATE TABLE link_membership (
  authority_id text NOT NULL,
  member_id text NOT NULL,
  membership_id text NOT NULL,
  link_id text NOT NULL,
  active boolean NOT NULL DEFAULT true,
  next_session_number bigint NOT NULL DEFAULT 1 CHECK (next_session_number > 0),
  accepted_session_number bigint NOT NULL DEFAULT 0 CHECK (accepted_session_number >= 0),
  -- Session number of the link currently admitted on this Node (0 when none is connected);
  -- written by NodeLink at session open/close for producers that stamp source_session_number.
  live_session_number bigint NOT NULL DEFAULT 0 CHECK (live_session_number >= 0),
  recipient_public_key text NOT NULL DEFAULT '',
  PRIMARY KEY (authority_id, member_id, membership_id)
);

CREATE INDEX link_membership_lookup_idx
  ON link_membership (member_id, membership_id, link_id);

-- Plan 47d §1: immutable, addressee-encrypted node configuration artifacts. The Site builds a
-- node's declarative slice for the current generation and stores only the ciphertext envelope.
-- One (authority, membership, server, generation) slot has exactly one saved byte set (CAS).
CREATE TABLE node_config_artifact (
  authority_id   text     NOT NULL,
  membership_id  text     NOT NULL,
  server_id      text     NOT NULL,
  generation     bigint   NOT NULL CHECK (generation >= 0),
  schema_version integer  NOT NULL CHECK (schema_version > 0),
  length         bigint   NOT NULL CHECK (length >= 0),
  sha256         text     NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
  wrapped_key    bytea    NOT NULL CHECK (octet_length(wrapped_key) > 0),
  nonce          bytea    NOT NULL CHECK (octet_length(nonce) = 12),
  ciphertext     bytea    NOT NULL CHECK (octet_length(ciphertext) > 0),
  PRIMARY KEY (authority_id, membership_id, server_id, generation)
);

CREATE INDEX idx_node_config_artifact_node
  ON node_config_artifact (server_id, generation DESC);

-- Plan 47d §1: the Site assembly stores a reference to the immutable executable map slice and
-- the confirmed VmsCfg input versions. A new reference raises the node's generation.
CREATE TABLE node_map_slice_reference (
  server_id      text    PRIMARY KEY,
  revision       bigint  NOT NULL CHECK (revision > 0),
  input_versions jsonb   NOT NULL CHECK (jsonb_typeof(input_versions) = 'array')
);

-- Plan 47d §2: local durable copies of verified node configuration artifacts and the pointer to
-- the active generation. The Node keeps the envelope as received; applying never rewrites or
-- prunes these rows. The state row starts unprovisioned; a rejected first artifact turns it into
-- corrupt until a valid generation is applied.
CREATE TABLE node_config_copy (
  server_id       text     NOT NULL,
  generation      bigint   NOT NULL CHECK (generation >= 0),
  authority_id    text     NOT NULL,
  membership_id   text     NOT NULL,
  schema_version  integer  NOT NULL CHECK (schema_version > 0),
  length          bigint   NOT NULL CHECK (length >= 0),
  sha256          text     NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
  wrapped_key     bytea    NOT NULL CHECK (octet_length(wrapped_key) > 0),
  nonce           bytea    NOT NULL CHECK (octet_length(nonce) = 12),
  ciphertext      bytea    NOT NULL CHECK (octet_length(ciphertext) > 0),
  PRIMARY KEY (server_id, generation)
);

CREATE TABLE node_config_state (
  id                integer  PRIMARY KEY CHECK (id = 1),
  status            text     NOT NULL DEFAULT 'unprovisioned'
                    CHECK (status IN ('unprovisioned', 'applied', 'corrupt')),
  detail            text     NOT NULL DEFAULT '',
  active_server_id  text     NULL,
  active_generation bigint   NULL,
  active_sha256     text     NULL,
  applied_at        timestamptz NULL,
  CHECK (
    (status = 'applied' AND active_server_id IS NOT NULL
     AND active_generation IS NOT NULL AND active_sha256 IS NOT NULL)
    OR status <> 'applied'
  )
);

INSERT INTO node_config_state (id) VALUES (1);

-- Plan 47d §2: durable local invalidation jobs written in the same transaction as the applied
-- node configuration slice. Unfinished jobs survive a restart and are retried until delivered.
CREATE TABLE node_config_invalidation_job (
  id bigserial PRIMARY KEY,
  generation bigint NOT NULL CHECK (generation >= 0),
  kind text NOT NULL CHECK (kind IN ('version_key', 'pubsub')),
  target text NOT NULL CHECK (length(target) > 0),
  payload jsonb NOT NULL DEFAULT '{}'::jsonb,
  attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
  last_error text NOT NULL DEFAULT '',
  created_at timestamptz NOT NULL DEFAULT now(),
  completed_at timestamptz NULL
);

CREATE INDEX node_config_invalidation_job_pending_idx
  ON node_config_invalidation_job (id)
  WHERE completed_at IS NULL;

-- Plan 47d §2: consumer confirmations of an applied generation, plus the Site-side snapshot
-- reported over the link for the Deployment UI. A stale report for an older generation is ignored.
CREATE TABLE node_config_consumer (
  consumer_id  text        PRIMARY KEY CHECK (length(consumer_id) > 0),
  generation   bigint      NOT NULL CHECK (generation >= 0),
  error        text        NOT NULL DEFAULT '',
  updated_at   timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_config_report (
  server_id          text        PRIMARY KEY REFERENCES media_server_node(server_id) ON DELETE CASCADE,
  status             text        NOT NULL CHECK (status IN ('unprovisioned', 'applied', 'corrupt')),
  detail             text        NOT NULL DEFAULT '',
  applied_generation bigint      NOT NULL DEFAULT 0 CHECK (applied_generation >= 0),
  observed_at        timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_config_report_consumer (
  server_id   text        NOT NULL REFERENCES node_config_report(server_id) ON DELETE CASCADE,
  consumer_id text        NOT NULL CHECK (length(consumer_id) > 0),
  generation  bigint      NOT NULL CHECK (generation >= 0),
  error       text        NOT NULL DEFAULT '',
  updated_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (server_id, consumer_id)
);

-- Plan 47b: Site backup schedule/status and the bounded maintenance pause used for a consistent
-- export. The bundle itself is written by the local installer task with backup rights.
CREATE TABLE backup_settings (
  id                 int     PRIMARY KEY CHECK (id = 1),
  enabled            boolean NOT NULL DEFAULT false,
  period_days        integer NOT NULL DEFAULT 7 CHECK (period_days BETWEEN 1 AND 365),
  target_path        text    NOT NULL DEFAULT '',
  target_verified_at timestamptz,
  updated_at         timestamptz NOT NULL DEFAULT now(),
  executor_state     text    NOT NULL DEFAULT 'unknown',
  executor_detail    text    NOT NULL DEFAULT '',
  executor_checked_at timestamptz,
  target_state       text    NOT NULL DEFAULT 'not_configured',
  target_detail      text    NOT NULL DEFAULT '',
  target_checked_at  timestamptz,
  verified_path      text    NOT NULL DEFAULT ''
);
INSERT INTO backup_settings (id) VALUES (1);

-- One row per backup period. A period copies once; a retry is a new attempt.
CREATE TABLE backup_runs (
  period_key        text        PRIMARY KEY,
  state             text        NOT NULL CHECK (state IN ('running', 'succeeded', 'failed')),
  started_at        timestamptz NOT NULL DEFAULT now(),
  finished_at       timestamptz,
  bundle_path       text        NOT NULL DEFAULT '',
  error             text        NOT NULL DEFAULT '',
  attempt_id        uuid        NOT NULL,
  barrier_confirmed boolean     NOT NULL DEFAULT false
);
CREATE INDEX idx_backup_runs_finished ON backup_runs (finished_at DESC) WHERE state = 'succeeded';

-- Plan 47abc R1/R2/R3: monotonic maintenance version, attempt id and confirmation timestamps.
CREATE TABLE maintenance_state (
  id                   int     PRIMARY KEY CHECK (id = 1),
  active               boolean NOT NULL DEFAULT false,
  token                uuid,
  reason               text    NOT NULL DEFAULT '',
  started_at           timestamptz,
  expires_at           timestamptz,
  version              bigint  NOT NULL DEFAULT 0,
  attempt_id           uuid,
  phase                text    NOT NULL DEFAULT 'released',
  confirmed_at         timestamptz,
  confirmation_lost_at timestamptz
);
INSERT INTO maintenance_state (id) VALUES (1);

-- Plan 47d §1: a monotonic declarative configuration generation for every addressable node
-- server_id on the Site. Each committed declaration change appends one row; the node's generation
-- is the count of visible rows for its server_id. Append-only rows avoid a shared counter row.
CREATE TABLE node_config_generation (
  seq       bigserial PRIMARY KEY,
  server_id text      NOT NULL
);

CREATE INDEX idx_node_config_generation_server
  ON node_config_generation (server_id);

-- Plan 47d §3: moving a camera between nodes is a Site operation with an id and phases.
-- camera_assignment_interval preserves which node/fs owned each revision range so history
-- routing and old archive roots survive a move. Node-local tables hold durable fences and stop
-- confirmations.
CREATE TABLE camera_assignment_interval (
  camera_id     uuid        NOT NULL,
  server_id     text        NOT NULL,
  fs_id         text        NOT NULL DEFAULT '',
  from_revision bigint      NOT NULL CHECK (from_revision > 0),
  to_revision   bigint      NULL,
  started_at    timestamptz NOT NULL DEFAULT now(),
  ended_at      timestamptz NULL,
  PRIMARY KEY (camera_id, from_revision),
  CHECK (to_revision IS NULL OR to_revision > from_revision)
);

CREATE UNIQUE INDEX idx_camera_assignment_interval_open
  ON camera_assignment_interval (camera_id)
  WHERE to_revision IS NULL;

CREATE TABLE camera_move_operation (
  move_id             uuid        PRIMARY KEY,
  camera_id           uuid        NOT NULL,
  from_server_id      text        NOT NULL,
  to_server_id        text        NOT NULL,
  assignment_revision bigint      NOT NULL CHECK (assignment_revision > 0),
  target_storage_ids  uuid[]      NOT NULL DEFAULT '{}',
  required_executors  text[]      NOT NULL DEFAULT '{}',
  phase               text        NOT NULL
    CHECK (phase IN ('preparing', 'stopping_old', 'completed', 'cancelled', 'failed')),
  detail              text        NOT NULL DEFAULT '',
  created_at          timestamptz NOT NULL DEFAULT now(),
  updated_at          timestamptz NOT NULL DEFAULT now(),
  completed_at        timestamptz NULL,
  cancelled_at        timestamptz NULL
);

CREATE UNIQUE INDEX idx_camera_move_operation_active
  ON camera_move_operation (camera_id)
  WHERE phase IN ('preparing', 'stopping_old');

CREATE INDEX idx_camera_move_operation_phase
  ON camera_move_operation (phase, from_server_id);

CREATE TABLE camera_move_stop_confirmation (
  move_id             uuid        NOT NULL REFERENCES camera_move_operation(move_id) ON DELETE CASCADE,
  server_id           text        NOT NULL,
  executor_id         text        NOT NULL CHECK (length(executor_id) > 0),
  assignment_revision bigint      NOT NULL CHECK (assignment_revision > 0),
  error               text        NOT NULL DEFAULT '',
  updated_at          timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (move_id, server_id, executor_id)
);

CREATE TABLE node_camera_assignment_fence (
  camera_id          uuid        PRIMARY KEY,
  revision           bigint      NOT NULL CHECK (revision > 0),
  stop_move_id       uuid        NULL,
  stop_revision      bigint      NULL,
  required_executors text[]      NOT NULL DEFAULT '{}',
  updated_at         timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_camera_assignment_stop (
  move_id             uuid        NOT NULL,
  camera_id           uuid        NOT NULL,
  assignment_revision bigint      NOT NULL CHECK (assignment_revision > 0),
  executor_id         text        NOT NULL CHECK (length(executor_id) > 0),
  error               text        NOT NULL DEFAULT '',
  updated_at          timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (move_id, executor_id)
);

-- Actual previous local assignment revisions whose final clip facts still drain after the Node's
-- setup changed or was removed (cancelled move, newer declaration, trash). Rows survive restarts
-- until the media server confirms the camera's ingest queue is empty.
CREATE TABLE node_camera_assignment_tail (
  camera_id           uuid        NOT NULL,
  assignment_revision bigint      NOT NULL CHECK (assignment_revision > 0),
  created_at          timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (camera_id, assignment_revision)
);

-- Plan 47d §3: final history purge barrier. The Site keeps a barrier and per-owner rows until
-- every known owner of the device's intervals and queues confirmed history writing stopped, or a
-- retired node's carrier fate was confirmed by an administrator. A Node keeps its own durable
-- tombstone so an old snapshot cannot revive a purged device.
CREATE TABLE device_purge_barrier (
  device_id         uuid        PRIMARY KEY,
  kind              text        NOT NULL CHECK (length(kind) > 0),
  device_generation uuid        NOT NULL,
  created_at        timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE device_purge_owner (
  device_id           uuid        NOT NULL REFERENCES device_purge_barrier(device_id) ON DELETE CASCADE,
  server_id           text        NOT NULL CHECK (length(server_id) > 0),
  executor_id         text        NOT NULL CHECK (length(executor_id) > 0),
  assignment_revision bigint      NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  confirmed_at        timestamptz NULL,
  error               text        NOT NULL DEFAULT '',
  updated_at          timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (device_id, server_id, executor_id)
);

CREATE TABLE device_purge_carrier_disposition (
  device_id    uuid        NOT NULL REFERENCES device_purge_barrier(device_id) ON DELETE CASCADE,
  server_id    text        NOT NULL CHECK (length(server_id) > 0),
  disposition  text        NOT NULL
               CHECK (disposition IN ('archive_deleted', 'archive_retained', 'archive_transferred')),
  confirmed_by text        NOT NULL CHECK (length(confirmed_by) > 0),
  confirmed_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (device_id, server_id)
);

CREATE TABLE node_device_purge_tombstone (
  device_id           uuid        PRIMARY KEY,
  kind                text        NOT NULL CHECK (length(kind) > 0),
  device_generation   uuid        NOT NULL,
  assignment_revision bigint      NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  required_executors  text[]      NOT NULL DEFAULT '{}',
  created_at          timestamptz NOT NULL DEFAULT now(),
  updated_at          timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_device_purge_stop (
  device_id    uuid        NOT NULL REFERENCES node_device_purge_tombstone(device_id) ON DELETE CASCADE,
  executor_id  text        NOT NULL CHECK (length(executor_id) > 0),
  error        text        NOT NULL DEFAULT '',
  updated_at   timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (device_id, executor_id)
);

-- Plan 47d §3: Node local backup settings owned by the Site, the observation the Node reports
-- over the link, and the per-Node write-admission state that keeps a restored copy read-only
-- until the operator confirms executor isolation and current assignments.
CREATE TABLE node_backup_settings (
  server_id   text PRIMARY KEY REFERENCES media_server_node(server_id) ON DELETE CASCADE,
  enabled     boolean NOT NULL DEFAULT false,
  period_days integer NOT NULL DEFAULT 7 CHECK (period_days BETWEEN 1 AND 365),
  target_path text NOT NULL DEFAULT '',
  updated_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_backup_report (
  server_id              text PRIMARY KEY REFERENCES media_server_node(server_id) ON DELETE CASCADE,
  enabled                boolean NOT NULL DEFAULT false,
  period_days            integer NOT NULL DEFAULT 7,
  target_path            text NOT NULL DEFAULT '',
  target_verified_path   text NOT NULL DEFAULT '',
  target_verified_at     timestamptz,
  executor_state         text NOT NULL DEFAULT 'unknown',
  executor_detail        text NOT NULL DEFAULT '',
  target_state           text NOT NULL DEFAULT 'not_configured',
  target_detail          text NOT NULL DEFAULT '',
  last_period_key        text NOT NULL DEFAULT '',
  last_run_state         text NOT NULL DEFAULT '',
  last_run_at            timestamptz,
  last_bundle_path       text NOT NULL DEFAULT '',
  last_error             text NOT NULL DEFAULT '',
  observed_at            timestamptz NOT NULL DEFAULT now()
);

-- Local (Node) authoritative write-admission state. A normal installation is admitted; a verified
-- offline restore sets read_only with the restored bundle identity, and only the installer CLI's
-- explicit confirmation turns it back to admitted.
CREATE TABLE node_write_admission (
  id                  integer PRIMARY KEY CHECK (id = 1),
  state               text NOT NULL DEFAULT 'admitted' CHECK (state IN ('admitted', 'read_only')),
  detail              text NOT NULL DEFAULT '',
  restore_attempt_id  text NOT NULL DEFAULT '',
  bundle_owner_id     text NOT NULL DEFAULT '',
  bundle_period_key   text NOT NULL DEFAULT '',
  active_generation   bigint NULL,
  active_sha256       text NOT NULL DEFAULT '',
  updated_at          timestamptz NOT NULL DEFAULT now()
);
INSERT INTO node_write_admission (id, state) VALUES (1, 'admitted');

-- ── Event routing ──────────────────────────────────────────────────────────────

CREATE TABLE event_subscriptions (
  id              uuid    PRIMARY KEY,
  name            text    NOT NULL,
  enabled         boolean NOT NULL DEFAULT true,
  event_name      text    NOT NULL,
  source_filter   jsonb   NOT NULL DEFAULT '{}',
  armed_condition text    NOT NULL DEFAULT 'any'
    CHECK (armed_condition IN ('any', 'armed', 'disarmed')),
  cooldown_ms     integer NOT NULL DEFAULT 0 CHECK (cooldown_ms >= 0),
  version         integer NOT NULL DEFAULT 1
);

CREATE TABLE subscription_actions (
  subscription_id uuid    NOT NULL REFERENCES event_subscriptions(id) ON DELETE CASCADE,
  position        integer NOT NULL,
  kind            text    NOT NULL CHECK (kind IN
    ('retain_recording', 'set_relay', 'emit_event', 'raise_alarm')),
  params          jsonb   NOT NULL,
  PRIMARY KEY (subscription_id, position)
);

-- ── Functions and triggers ─────────────────────────────────────────────────────

-- Generation bumps and reverse-reference triggers (plan 47d §1).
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

-- MediaMTX server rows: their owning node, cameras with an explicit assignment and nodes using
-- it as their default.
CREATE FUNCTION media_mtx_server_node_generation_trigger() RETURNS trigger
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

CREATE FUNCTION node_backup_settings_generation_trigger() RETURNS trigger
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

CREATE TRIGGER node_backup_settings_generation
  AFTER INSERT OR UPDATE OR DELETE ON node_backup_settings
  FOR EACH ROW EXECUTE FUNCTION node_backup_settings_generation_trigger();

-- Plan 47d §3: camera assignment revision guard and ownership intervals.
CREATE FUNCTION camera_setup_assignment_revision_guard() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF NEW.assignment_revision IS NULL OR NEW.assignment_revision <= 0 THEN
    RAISE EXCEPTION 'camera % assignment_revision must be positive', OLD.camera_id;
  END IF;
  IF NEW.assignment_revision < OLD.assignment_revision THEN
    RAISE EXCEPTION 'camera % assignment_revision cannot go backwards: % -> %',
      OLD.camera_id, OLD.assignment_revision, NEW.assignment_revision;
  END IF;
  -- A move operation allocates the next revision when it starts stopping the old owner and
  -- switches server_id at that already-allocated revision. Any other direct node change must
  -- still advance the revision, so a write path that forgot it cannot reuse the old boundary.
  IF OLD.server_id IS DISTINCT FROM NEW.server_id
     AND NEW.assignment_revision <= OLD.assignment_revision THEN
    IF EXISTS (
      SELECT 1 FROM camera_move_operation m
      WHERE m.camera_id = NEW.camera_id
        AND m.assignment_revision = NEW.assignment_revision
        AND m.from_server_id = OLD.server_id
        AND m.to_server_id = NEW.server_id
        AND m.phase = 'stopping_old') THEN
      NEW.assignment_revision := OLD.assignment_revision;
    ELSE
      NEW.assignment_revision := OLD.assignment_revision + 1;
    END IF;
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER camera_setup_assignment_revision_guard
  BEFORE UPDATE ON camera_setup
  FOR EACH ROW EXECUTE FUNCTION camera_setup_assignment_revision_guard();

CREATE FUNCTION camera_assignment_interval_node_fs(server_id text) RETURNS text
LANGUAGE sql STABLE AS $$
  SELECT COALESCE(
    (SELECT n.fs_id FROM media_server_node n WHERE n.server_id = $1),
    '');
$$;

CREATE FUNCTION camera_setup_assignment_interval_trigger() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  fs text;
BEGIN
  IF TG_OP = 'DELETE' THEN
    UPDATE camera_assignment_interval
    SET to_revision = COALESCE(
          to_revision,
          GREATEST(from_revision, OLD.assignment_revision) + 1),
        ended_at = COALESCE(ended_at, now())
    WHERE camera_id = OLD.camera_id AND to_revision IS NULL;
    RETURN OLD;
  END IF;

  IF TG_OP = 'INSERT' THEN
    fs := camera_assignment_interval_node_fs(NEW.server_id);
    INSERT INTO camera_assignment_interval
      (camera_id, server_id, fs_id, from_revision, to_revision, started_at)
    VALUES (NEW.camera_id, NEW.server_id, fs, NEW.assignment_revision, NULL, now())
    ON CONFLICT (camera_id, from_revision) DO NOTHING;
    RETURN NEW;
  END IF;

  IF OLD.server_id IS DISTINCT FROM NEW.server_id THEN
    UPDATE camera_assignment_interval
    SET to_revision = NEW.assignment_revision, ended_at = now()
    WHERE camera_id = NEW.camera_id AND to_revision IS NULL
      AND from_revision < NEW.assignment_revision;
    fs := camera_assignment_interval_node_fs(NEW.server_id);
    INSERT INTO camera_assignment_interval
      (camera_id, server_id, fs_id, from_revision, to_revision, started_at)
    VALUES (NEW.camera_id, NEW.server_id, fs, NEW.assignment_revision, NULL, now())
    ON CONFLICT (camera_id, from_revision) DO NOTHING;
  ELSE
    fs := camera_assignment_interval_node_fs(NEW.server_id);
    UPDATE camera_assignment_interval
    SET fs_id = fs
    WHERE camera_id = NEW.camera_id AND to_revision IS NULL AND fs_id <> fs;
  END IF;
  RETURN NEW;
END;
$$;

CREATE TRIGGER camera_setup_assignment_interval
  AFTER INSERT OR UPDATE OR DELETE ON camera_setup
  FOR EACH ROW EXECUTE FUNCTION camera_setup_assignment_interval_trigger();

-- Plan 47g §2: replaceable Node runtime state source and Site projection. State is keyed by a
-- structured (source_id, kind, state_key) identity; seq is a durable source-global monotonic
-- sequence (also the key revision) that never resets on restart. Deltas are merged by seq and a
-- paginated snapshot with a boundary self-checks completeness before the receiver removes absent
-- keys. Local Dapr state-store keys stay local and are never copied into state_key.
CREATE TABLE node_state_counter (
  source_id text        PRIMARY KEY,
  next_seq  bigint      NOT NULL DEFAULT 0 CHECK (next_seq >= 0),
  updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_state (
  source_id             text        NOT NULL,
  kind                  text        NOT NULL,
  state_key             text        NOT NULL,
  revision              bigint      NOT NULL CHECK (revision > 0),
  deleted               boolean     NOT NULL DEFAULT false,
  payload               bytea       NOT NULL DEFAULT '',
  payload_sha256        text        NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
  source_version        text        NOT NULL DEFAULT '',
  device_epoch          text        NOT NULL DEFAULT '',
  device_seq            bigint      NOT NULL DEFAULT 0 CHECK (device_seq >= 0),
  source_time           timestamptz NOT NULL,
  assignment_revision   bigint      NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  pair_server_id        text        NOT NULL DEFAULT '',
  pair_fs_id            text        NOT NULL DEFAULT '',
  pair_onvif_id         text        NOT NULL DEFAULT '',
  producer              text        NOT NULL DEFAULT '',
  membership_id         text        NOT NULL DEFAULT '',
  updated_at            timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (source_id, kind, state_key)
);
CREATE INDEX idx_node_state_not_deleted ON node_state (source_id) WHERE NOT deleted;

CREATE TABLE node_state_change (
  source_id             text        NOT NULL,
  seq                   bigint      NOT NULL CHECK (seq > 0),
  membership_id         text        NOT NULL,
  producer              text        NOT NULL DEFAULT '',
  kind                  text        NOT NULL,
  state_key             text        NOT NULL,
  deleted               boolean     NOT NULL DEFAULT false,
  payload               bytea       NOT NULL DEFAULT '',
  payload_sha256        text        NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
  source_version        text        NOT NULL DEFAULT '',
  device_epoch          text        NOT NULL DEFAULT '',
  device_seq            bigint      NOT NULL DEFAULT 0,
  source_time           timestamptz NOT NULL,
  assignment_revision   bigint      NOT NULL DEFAULT 0,
  pair_server_id        text        NOT NULL DEFAULT '',
  pair_fs_id            text        NOT NULL DEFAULT '',
  pair_onvif_id         text        NOT NULL DEFAULT '',
  created_at            timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (source_id, seq)
);
CREATE INDEX idx_node_state_change_source ON node_state_change (source_id, seq);

CREATE TABLE node_state_snapshot (
  snapshot_id           text        PRIMARY KEY,
  source_id             text        NOT NULL,
  membership_id         text        NOT NULL,
  boundary_seq          bigint      NOT NULL CHECK (boundary_seq >= 0),
  total_pages           integer     NOT NULL CHECK (total_pages > 0),
  total_entries         bigint      NOT NULL CHECK (total_entries >= 0),
  digest_sha256         text        NOT NULL CHECK (digest_sha256 ~ '^[0-9a-f]{64}$'),
  created_at            timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX idx_node_state_snapshot_source ON node_state_snapshot (source_id, created_at DESC);

CREATE TABLE node_state_snapshot_page (
  snapshot_id text   NOT NULL REFERENCES node_state_snapshot(snapshot_id) ON DELETE CASCADE,
  page_index  integer NOT NULL CHECK (page_index >= 0),
  page_bytes  bytea  NOT NULL,
  PRIMARY KEY (snapshot_id, page_index)
);

CREATE TABLE node_state_projection (
  source_id             text        NOT NULL,
  kind                  text        NOT NULL,
  state_key             text        NOT NULL,
  revision              bigint      NOT NULL CHECK (revision > 0),
  deleted               boolean     NOT NULL DEFAULT false,
  payload               bytea       NOT NULL DEFAULT '',
  payload_sha256        text        NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
  source_version        text        NOT NULL DEFAULT '',
  device_epoch          text        NOT NULL DEFAULT '',
  device_seq            bigint      NOT NULL DEFAULT 0,
  source_time           timestamptz NOT NULL,
  received_at           timestamptz NOT NULL DEFAULT now(),
  membership_id         text        NOT NULL DEFAULT '',
  producer              text        NOT NULL DEFAULT '',
  source_session_number bigint      NOT NULL DEFAULT 0,
  delivery_session_number bigint    NOT NULL DEFAULT 0,
  assignment_revision   bigint      NOT NULL DEFAULT 0,
  pair_server_id        text        NOT NULL DEFAULT '',
  pair_fs_id            text        NOT NULL DEFAULT '',
  pair_onvif_id         text        NOT NULL DEFAULT '',
  updated_at            timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (source_id, kind, state_key)
);
CREATE INDEX idx_node_state_projection_live
  ON node_state_projection (source_id, kind)
  WHERE NOT deleted;

CREATE TABLE node_state_snapshot_inbox (
  snapshot_id           text        PRIMARY KEY,
  source_id             text        NOT NULL,
  membership_id         text        NOT NULL,
  boundary_seq          bigint      NOT NULL,
  total_pages           integer     NOT NULL,
  total_entries         bigint      NOT NULL,
  digest_sha256         text        NOT NULL,
  delivery_session_number bigint    NOT NULL DEFAULT 0,
  created_at            timestamptz NOT NULL DEFAULT now(),
  updated_at            timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_state_snapshot_inbox_page (
  snapshot_id text   NOT NULL REFERENCES node_state_snapshot_inbox(snapshot_id) ON DELETE CASCADE,
  page_index  integer NOT NULL CHECK (page_index >= 0),
  page_bytes  bytea  NOT NULL,
  received_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (snapshot_id, page_index)
);

CREATE TABLE node_state_last_snapshot (
  source_id    text        PRIMARY KEY,
  snapshot_id  text        NOT NULL,
  boundary_seq bigint      NOT NULL DEFAULT 0,
  digest_sha256 text       NOT NULL DEFAULT '',
  applied_at   timestamptz NOT NULL DEFAULT now()
);
