-- The whole schema of ta_map, one baseline. There were no releases carrying data, so the
-- migrations that grew it one feature at a time are folded into this file and the database is
-- recreated instead of upgraded (docs/plans/square-merge/m2.4a-foundation.md). See
-- docs/maps-and-plans.md and docs/plans/square-merge/README.md, section 4.2.
--
-- Derived from Square's fifteen initdb scripts (multitenant_admin, the single source of that
-- schema), with the integration tables left out and the model changes of the merge applied: one
-- object tree with side tables, typed visual properties, rights as (object, subject, action), and
-- files in the database.
--
-- Not created: integro, integro_types, integro_type_children, action_*, groups. A group is a tree
-- node now; a camera is a node with a placement.
--
-- Folded again on 2026-12-08 and on 2026-12-31, before the first commercial release.

CREATE EXTENSION IF NOT EXISTS postgis;
-- event_name is filtered with LIKE '%...%' in the journal; only a trigram index serves that.
CREATE EXTENSION IF NOT EXISTS pg_trgm;

-- Blobs: plan pictures, diagram backgrounds, event crops. In the database because the service is
-- replicable: a path on a volume would tie a row to the instance that wrote it.
CREATE TABLE files (
  id    uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  mime  text NOT NULL,
  bytes bytea NOT NULL,
  etag  text
);

-- ── The tree ──────────────────────────────────────────────────────────────────────────────────
-- One tree for spaces, objects, cameras and mnemoschemes. parent_id has no foreign key on
-- purpose: deleting a node deletes its subtree explicitly (one recursive statement), and a
-- self-referencing cascade would make a deep tree expensive to remove.
CREATE TABLE objects (
  id        uuid PRIMARY KEY,
  parent_id uuid,
  owner_id  uuid,  -- set on a replica: the node whose states and values this one shows
  name      text NOT NULL
);

CREATE INDEX idx_objects_parent_id ON objects (parent_id);
CREATE INDEX idx_objects_owner_id ON objects (owner_id);
-- The operator's context page orders nodes by name, case-insensitively, with the node id breaking
-- ties: `ORDER BY lower(name), id`, and the cursor compares the same pair. Neither the parent
-- index nor the primary key serves that order, so the page would sort the whole tree instead of
-- walking an index. The expression index is on the same normalized string the cursor carries.
CREATE INDEX idx_objects_name ON objects (lower(name), id);

-- Abstract properties only; how a node is drawn lives in `visual`.
CREATE TABLE properties (
  id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  prop_name   varchar NOT NULL,
  str_val     text,
  visual_type varchar,
  object_id   uuid NOT NULL REFERENCES objects (id) ON DELETE CASCADE
);

CREATE INDEX idx_properties_object_id ON properties (object_id);
CREATE INDEX idx_properties_prop_name ON properties (prop_name);
CREATE INDEX idx_properties_prop_name_str_val ON properties (prop_name, str_val);

-- The typed replacement for Square's magic __color/__image*/__text properties.
CREATE TABLE visual (
  object_id    uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  color        text,
  image        bytea,
  image_width  integer,
  image_height integer,
  rotation_deg double precision,
  text         text
);

-- A right is a row on a node: subject (a Keycloak role or a user name) may perform action.
-- Inheritance downwards and the open action set are M3's; the shape is already theirs.
CREATE TABLE rights (
  object_id uuid NOT NULL REFERENCES objects (id) ON DELETE CASCADE,
  subject   text NOT NULL,
  action    text NOT NULL,
  PRIMARY KEY (object_id, subject, action)
);

CREATE INDEX idx_rights_subject ON rights (subject);

-- ── Scale layers and geometry ────────────────────────────────────────────────────────────────
CREATE TABLE levels (
  id         uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  zoom_level text NOT NULL,
  zoom_min   integer NOT NULL,
  zoom_max   integer NOT NULL
);

-- What is drawn on a canvas: a point, a polyline or a polygon, in the coordinates of the nearest
-- canvas ancestor. The id is the node's. That ancestor is recorded on every figure so that a
-- query for "what is in this area" runs inside one canvas instead of guessing by the numbers:
-- conditional coordinates of different plans intersect around (0, 0).
CREATE TABLE geo_objects (
  id         uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  figure     geometry(GEOMETRY, 4326) NOT NULL,
  radius     double precision,
  zoom_level text,
  canvas_id  uuid NULL
);

CREATE INDEX idx_geo_objects_figure_gist ON geo_objects USING gist (figure);
CREATE INDEX idx_geo_objects_canvas_id ON geo_objects (canvas_id);

-- ── Mnemoschemes ─────────────────────────────────────────────────────────────────────────────
-- A type is usually just a picture with named regions. The four columns below make it a template
-- for one kind of real device as well: `source_kind` non-null means the type describes a device
-- ('camera' today), `device_manufacturer`/`device_model` say which one ('' is any), and
-- `auto_attach` lets it be created for a device that appears without an administrator asking.
CREATE TABLE diagram_types (
  id      uuid PRIMARY KEY,
  name    text NOT NULL UNIQUE,
  file_id uuid REFERENCES files (id),
  source_kind         varchar,
  device_manufacturer text NOT NULL DEFAULT '',
  device_model        text NOT NULL DEFAULT '',
  auto_attach         boolean NOT NULL DEFAULT false
);

CREATE TABLE diagram_type_regions (
  diagram_type_id uuid NOT NULL REFERENCES diagram_types (id) ON DELETE CASCADE,
  region_key      text NOT NULL,
  geometry        jsonb NOT NULL,
  styles          jsonb,
  PRIMARY KEY (diagram_type_id, region_key)
);

-- Which device part a region of a device template stands for. The region's way of finding the
-- part is explicit — one `match_by` per region, no cascade: a token, a configured name, or the
-- part's 1-based position among its kind once sorted by token. `match_value` holds whichever of
-- the three, as text.
CREATE TABLE diagram_type_parts (
  diagram_type_id uuid NOT NULL REFERENCES diagram_types (id) ON DELETE CASCADE,
  region_key      text NOT NULL,
  part_kind       text NOT NULL,
  match_by        text NOT NULL CHECK (match_by IN ('token', 'name', 'index')),
  match_value     text NOT NULL,
  PRIMARY KEY (diagram_type_id, region_key),
  FOREIGN KEY (diagram_type_id, region_key)
    REFERENCES diagram_type_regions (diagram_type_id, region_key) ON DELETE CASCADE
);

-- The id is the node's; dgr_type is the type's id, not its name, so a rename cannot orphan the
-- diagrams of a type. SET NULL, not the default RESTRICT: a type is a shared description rather
-- than a parent, and deleting it must leave the diagrams where they are, drawn by nothing, until
-- another type is chosen for them.
CREATE TABLE diagrams (
  id        uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  dgr_type  uuid REFERENCES diagram_types (id) ON DELETE SET NULL,
  geometry  jsonb,
  region_id text,
  file_id   uuid REFERENCES files (id)
);

-- A diagram drawn for one real device from a template: the reverse of `device_node`. A row here
-- means the service owns the diagram's contents — its replicas follow the template — and
-- `auto_created` says only who asked for it. `slot` separates the views of one device (a rear
-- panel today, a front one later); the node id is derived from the key, so it must carry the slot
-- and must not carry the type: a device that starts reporting another model keeps its node.
--
-- SET NULL on the type, not CASCADE: deleting a type leaves the canvas and its replicas where they
-- are, drawn by nothing, and stops the service from maintaining them.
CREATE TABLE device_diagram (
  object_id       uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  source_kind     varchar NOT NULL,
  source_id       uuid    NOT NULL,
  slot            text    NOT NULL DEFAULT 'default',
  diagram_type_id uuid REFERENCES diagram_types (id) ON DELETE SET NULL,
  auto_created    boolean NOT NULL DEFAULT false,
  UNIQUE (source_kind, source_id, slot)
);

-- The replicas the service made, so it can tell them from the ones an administrator drew by hand
-- in the same diagram: only these are moved, renamed or removed by reconciliation.
CREATE TABLE device_diagram_parts (
  diagram_object_id uuid NOT NULL REFERENCES device_diagram (object_id) ON DELETE CASCADE,
  region_key        text NOT NULL,
  part_object_id    uuid NOT NULL REFERENCES objects (id) ON DELETE CASCADE,
  replica_object_id uuid NOT NULL REFERENCES objects (id) ON DELETE CASCADE,
  PRIMARY KEY (diagram_object_id, region_key),
  UNIQUE (diagram_object_id, part_object_id),
  UNIQUE (replica_object_id)
);

-- ── Events ───────────────────────────────────────────────────────────────────────────────────
-- Square's events table had no primary key at all; the application treated `id` as one.
-- The journal and closed alarms belong to the device, not to the tree row that stands for it:
-- object_id has no foreign key, so deleting the node keeps its history.
CREATE TABLE events (
  id             uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  object_id      uuid,
  event_name     varchar,
  event_priority integer,
  "timestamp"    timestamptz,
  param0         varchar,
  param1         varchar
);

CREATE TABLE event_props (
  id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  prop_name   varchar,
  str_val     text,
  visual_type varchar,
  owner_id    uuid REFERENCES events (id) ON DELETE CASCADE
);

CREATE INDEX idx_events_timestamp ON events ("timestamp");
CREATE INDEX idx_events_event_name ON events (event_name);
CREATE INDEX idx_events_event_name_trgm ON events USING gin (event_name gin_trgm_ops);
-- The journal's text search is a case-insensitive substring over the event's own strings; the
-- same trigram index on param0/param1 keeps ILIKE '%...%' from becoming a sequential scan. The
-- btree indexes on the same columns stay: they serve the exact param filters.
CREATE INDEX idx_events_param0_trgm ON events USING gin (param0 gin_trgm_ops);
CREATE INDEX idx_events_param1_trgm ON events USING gin (param1 gin_trgm_ops);
CREATE INDEX idx_events_object_id ON events (object_id);
CREATE INDEX idx_events_priority ON events (event_priority);
CREATE INDEX idx_events_param0 ON events (param0);
CREATE INDEX idx_events_param1 ON events (param1);
CREATE INDEX idx_events_param0_param1 ON events (param0, param1);
-- Keyset pagination: the next page starts after the last (timestamp, id) the caller saw.
CREATE INDEX idx_events_ts_id ON events ("timestamp" DESC, id DESC);
CREATE INDEX idx_events_object_ts_id ON events (object_id, "timestamp" DESC, id DESC);

-- Transactional outbox for the map's own notifications. The event row and the notification that
-- says it exists are written in one transaction, so a crash between them cannot lose the reaction;
-- the publisher is at-least-once and the receiver is idempotent. Published rows are removed.
CREATE TABLE map_outbox (
  id           bigserial PRIMARY KEY,
  topic        text NOT NULL,
  payload      jsonb NOT NULL,
  created_at   timestamptz NOT NULL DEFAULT now(),
  published_at timestamptz,
  attempts     integer NOT NULL DEFAULT 0,
  last_error   text
);

CREATE INDEX ix_map_outbox_pending ON map_outbox (id) WHERE published_at IS NULL;

CREATE INDEX idx_event_props_owner_id ON event_props (owner_id);
CREATE INDEX idx_event_props_prop_name_val ON event_props (owner_id, prop_name, str_val);

-- ── Tracks and values ────────────────────────────────────────────────────────────────────────
CREATE TABLE track_points (
  id           uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  object_id    uuid REFERENCES objects (id) ON DELETE CASCADE,
  "timestamp"  timestamptz NOT NULL,
  figure       geometry(GEOMETRY, 4326) NOT NULL,
  radius       double precision,
  zoom_level   text,
  extra_props  jsonb
);

CREATE INDEX idx_track_points_object_id ON track_points (object_id);
CREATE INDEX idx_track_points_ts ON track_points ("timestamp");
CREATE INDEX idx_track_points_extra_props ON track_points USING gin (extra_props);
CREATE INDEX idx_track_points_figure_gist ON track_points USING gist (figure);

CREATE TABLE db_values (
  id       uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  owner_id uuid NOT NULL REFERENCES objects (id) ON DELETE CASCADE,
  name     varchar NOT NULL,
  value    jsonb
);

CREATE INDEX idx_db_values_owner_id ON db_values (owner_id);
CREATE INDEX idx_db_values_name ON db_values (name);

-- ── States and alarms ────────────────────────────────────────────────────────────────────────
-- The id of a state row is the monitored object's, not a key of its own.
CREATE TABLE object_states (
  id          uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  "timestamp" timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE object_state_values (
  id        uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  object_id uuid NOT NULL REFERENCES object_states (id) ON DELETE CASCADE,
  state     varchar NOT NULL
);

CREATE INDEX idx_object_state_values_object_id ON object_state_values (object_id);
-- The presence sweep re-checks exactly the cameras whose video is gone.
CREATE INDEX idx_object_state_values_no_video
  ON object_state_values (object_id) WHERE state = 'NO_VIDEO';

CREATE TABLE object_state_descriptions (
  id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  alarm       boolean NOT NULL DEFAULT false,
  state       varchar NOT NULL UNIQUE,
  state_descr text,
  state_color varchar
);

CREATE TABLE alarm_states (
  id              uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  alarm           boolean NOT NULL DEFAULT false,
  children_alarms integer NOT NULL DEFAULT 0
);

CREATE INDEX idx_alarm_states_alarm_true ON alarm_states (id) WHERE alarm;

-- The operator's alarm entity, on top of the ALARM state rather than instead of it: the state says
-- "something is wrong here now" and colours the map, this row says "somebody has to deal with it"
-- and carries the status, the acknowledgement and the close reason. Acknowledgement does not clear
-- ALARM: the physical condition is still there.
--
-- cleared_at is when the condition went away, closed_at when the alarm was dealt with; a 'returned'
-- alarm has the first and not the second. Deleting a node cascades its alarms into history, exactly
-- as it does its events: a camera recreated with a new id must not inherit anything.
CREATE TABLE alarms (
  id               uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  object_id        uuid NOT NULL,
  -- The definition in VmsCfg's alarm_definitions, and the subscription a subscription-sourced
  -- alarm belongs to (VmsCfg's event_subscriptions). Cross-database, so no foreign key: the raise
  -- checks them against the caches and carries on with a warning when it does not know them.
  definition_id    uuid,
  subscription_id  uuid,
  -- 'fault' is a part a successful manifest no longer lists: raised regardless of arming and
  -- alarm settings, never writes ALARM, and stays latched until an operator resets it.
  -- 'fire' mirrors a panel-reported condition; it writes its own FIRE_* state, never ALARM.
  source           text NOT NULL CHECK (source IN ('sensor', 'retention', 'subscription', 'fault', 'fire')),
  -- What makes a second raise of the same condition the same alarm: the part, the retention
  -- episode, the subscription and its subject.
  dedup_key        text NOT NULL,
  condition_active boolean NOT NULL,
  status           varchar NOT NULL CHECK (status IN ('active', 'acknowledged', 'returned', 'closed')),
  severity         text NOT NULL CHECK (severity IN ('warning', 'critical')),
  raised_at        timestamptz NOT NULL DEFAULT now(),
  cleared_at       timestamptz,
  -- Retention: when the episode is projected to end. A renewal moves it.
  expected_end_ts  timestamptz,
  acknowledged_at  timestamptz,
  acknowledged_by  text,
  ack_comment      text,
  closed_at        timestamptz,
  -- 'reset' closes a fault, not a condition: the operator says the part is back and the fault is
  -- over. The condition alarms keep their own reasons.
  close_reason     text CHECK (close_reason IN
    ('returned_to_normal', 'acknowledged_after_normal', 'auto_returned_to_normal',
     'device_gone', 'false_alarm', 'other', 'reset')),
  close_comment    text,
  closed_by        text,  -- the operator's name, or 'system'
  source_event_id  uuid
);

-- One open alarm per condition. A partial unique index, not a lookup in code: two deliveries of the
-- same sensor transition race, and only the database can decide which raise created the row.
CREATE UNIQUE INDEX ux_alarms_open_dedup
  ON alarms (object_id, dedup_key) WHERE status <> 'closed';

-- The event router's operation key: one subscription raise per trigger event and action, even
-- after the alarm was closed. Without it a repeat that arrives once the operator has dealt with
-- the row would find no open alarm and raise a second one for the same event. Retention is
-- excluded: it reuses the episode's id for every renewal, which must still move the projected end.
CREATE UNIQUE INDEX ux_alarms_subscription_event
  ON alarms (source_event_id, object_id, dedup_key)
  WHERE source_event_id IS NOT NULL AND source = 'subscription';

-- The two pages GetAlarms reads. Open and closed are separate queries with separate cursors, and
-- one index cannot serve both: the open one orders by raised_at, the closed one by closed_at.
CREATE INDEX ix_alarms_open ON alarms (raised_at DESC, id DESC) WHERE status <> 'closed';
CREATE INDEX ix_alarms_closed_at ON alarms (closed_at DESC, id DESC) WHERE status = 'closed';
CREATE INDEX ix_alarms_object ON alarms (object_id, raised_at DESC);

-- ── Arming ───────────────────────────────────────────────────────────────────────────────────
-- Arming a zone is the map's own state, not one of an object's free-form properties: a row here
-- means the node is set to armed or disarmed explicitly, and no row means it follows its parent.
--
-- An explicit `disarmed` may carry a deadline: the node is excluded from an armed zone until
-- `bypass_until`, then the sweep restores `restore_mode`, the own mode it had before the bypass.
-- The deadline is a modifier of the decision, not a second state: a row with `armed = true` (or a
-- device with any mode but `disarmed`) cannot carry one.
CREATE TABLE object_arming (
  object_id    uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  armed        boolean NOT NULL,
  bypass_until timestamptz,
  restore_mode text,
  CONSTRAINT object_arming_bypass_pair
    CHECK ((bypass_until IS NULL) = (restore_mode IS NULL)),
  CONSTRAINT object_arming_bypass_restore
    CHECK (restore_mode IS NULL OR restore_mode IN ('inherit', 'armed')),
  CONSTRAINT object_arming_bypass_disarmed
    CHECK (bypass_until IS NULL OR NOT armed)
);

-- The sweep asks only for rows that have a deadline, so the index is partial and small.
CREATE INDEX idx_object_arming_bypass_due
  ON object_arming (bypass_until) WHERE bypass_until IS NOT NULL;

-- Behaviour of a logical device object: who decides its arming and what its contact means. The map
-- owns it because the map is the only consumer — VmsOnvif and the routing gateway read the
-- effective camera flag, which the map derives and writes into VmsCfg.
--
-- A camera keeps its mode here and its effective flag in VmsCfg; a digital input keeps its mode and
-- its alarm rule (which contact state is alarming) here. A row is created on demand: no row means
-- the defaults — inherit, and no alarm.
CREATE TABLE device_object_settings (
  object_id     uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  arm_mode      text NOT NULL DEFAULT 'inherit'
                CHECK (arm_mode IN ('inherit', 'armed', 'disarmed')),
  trigger_on    text CHECK (trigger_on IN ('open', 'closed')),
  alarm_enabled boolean NOT NULL DEFAULT false,
  bypass_until  timestamptz,
  restore_mode  text,
  CHECK (NOT alarm_enabled OR trigger_on IS NOT NULL),
  CONSTRAINT device_object_settings_bypass_pair
    CHECK ((bypass_until IS NULL) = (restore_mode IS NULL)),
  CONSTRAINT device_object_settings_bypass_restore
    CHECK (restore_mode IS NULL OR restore_mode IN ('inherit', 'armed')),
  CONSTRAINT device_object_settings_bypass_disarmed
    CHECK (bypass_until IS NULL OR arm_mode = 'disarmed')
);

CREATE INDEX idx_device_settings_bypass_due
  ON device_object_settings (bypass_until) WHERE bypass_until IS NOT NULL;

-- ── Spaces, placements and calibrations ──────────────────────────────────────────────────────
-- A space is a node of `objects` with a row here: its name and parent are the object's, its row
-- says what kind of world it is. A nested plan's footprint is its figure in `geo_objects`, drawn
-- in the coordinates of the nearest canvas ancestor; a plan picture is a table of its own, so that
-- listing spaces never reads the bytes. Nothing stores sizes or positions in plan pixels.
--
-- kind 'map' is a root with map tiles underneath and real coordinates; 'plan' is a root or a nested
-- space drawn on its own picture. real_coordinates is what makes two spaces share geometry: cameras
-- and landmarks in the same space, or in any two spaces with real coordinates, can be aimed at one
-- another; a plan in made-up coordinates is a world of its own.
--
-- Names are unique among sibling spaces in the service, not here: in one tree a space shares its
-- parent with diagrams, cameras and objects, and those may carry the same name.
CREATE TABLE spaces (
  object_id        uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  kind             text NOT NULL,
  real_coordinates boolean NOT NULL,
  -- Order among siblings: the floors of a building, read bottom to top.
  ordinal          integer NOT NULL DEFAULT 0,
  -- Height of this space's floor above the ground, in metres. Only meaningful where coordinates
  -- are real, so that a camera upstairs and one in the yard agree on heights.
  elevation_m      double precision NOT NULL DEFAULT 0,
  -- What the space shows when it is opened: two corners, fitted into whatever window shows it.
  view_south       double precision NOT NULL,
  view_west        double precision NOT NULL,
  view_north       double precision NOT NULL,
  view_east        double precision NOT NULL
);

-- A plan space's picture and where it lies in that space: three of its corners (top-left,
-- top-right, bottom-left), an affine placement -- position, scale, rotation. A table of its own so
-- that listing spaces never reads the bytes.
CREATE TABLE space_plan (
  space_id  uuid    PRIMARY KEY REFERENCES spaces (object_id) ON DELETE CASCADE,
  mime      text    NOT NULL,
  width_px  integer NOT NULL,
  height_px integer NOT NULL,
  tl_lat    double precision NOT NULL,
  tl_lon    double precision NOT NULL,
  tr_lat    double precision NOT NULL,
  tr_lon    double precision NOT NULL,
  bl_lat    double precision NOT NULL,
  bl_lon    double precision NOT NULL,
  -- sha256 of image, hex. The HTTP ETag of the image and the client's cache key.
  etag      text    NOT NULL,
  image     bytea   NOT NULL
);

-- Where a device is drawn. A device may be drawn in several spaces -- the yard map and the
-- detailed plan of its corner -- and exactly one of those, the reference, is where it really
-- stands: aiming, calibration and master/slave go by it, the others are only pictures (replicas
-- of the device node, Square's owner_id relation).
--
-- The device id is not a foreign key: devices live in VmsCfg's database, and the service checks
-- the registry when a placement is written. The device node's id is derived from the device id,
-- so it stays the same across restarts.
CREATE TABLE device_placement (
  object_id    uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  device_id    uuid NOT NULL,
  is_reference boolean NOT NULL DEFAULT true
);
CREATE INDEX idx_device_placement_device ON device_placement (device_id);
CREATE UNIQUE INDEX idx_device_placement_reference
  ON device_placement (device_id) WHERE is_reference;

-- A device's place on a map is not a camera fact: the camera's geometry lives in its own table.
CREATE TABLE camera_geometry (
  object_id   uuid PRIMARY KEY REFERENCES device_placement (object_id) ON DELETE CASCADE,
  height_m    double precision NOT NULL DEFAULT 3,
  -- Compass bearing: 0 = north, clockwise.
  heading_deg double precision NOT NULL DEFAULT 0,
  hfov_deg    double precision NOT NULL DEFAULT 60,
  range_m     double precision NOT NULL DEFAULT 30
);

-- A named point whose position is known -- a corner, a pole, a hatch -- used to calibrate cameras.
-- Operators never see these. The name and the space are the object's; the point is in geo_objects.
CREATE TABLE landmark (
  object_id uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  height_m  double precision NOT NULL DEFAULT 0
);

-- Where a PTZ camera was pointing when it was centred on a landmark. pan/tilt are in whatever
-- space the camera answers in and are not interpreted, exactly like ptz_slave_binding_point: the
-- fit is made to these measurements, so degrees and normalised -1..1 work out the same. The fit
-- itself is never stored -- VmsPtzTrackingSingleton computes it from these rows.
CREATE TABLE ptz_geo_observation (
  camera_id   uuid NOT NULL,
  landmark_id uuid NOT NULL REFERENCES landmark (object_id) ON DELETE CASCADE,
  pan         real NOT NULL,
  tilt        real NOT NULL,
  -- How far a PTZ slave zooms for an object at the distance of this landmark: the operator frames
  -- the landmark as the slave should show a person standing there, and records the zoom it took.
  -- Optional and separate from pan and tilt, in the camera's own zoom units. The distance is not
  -- stored: it follows from where the camera and the landmark stand, and moves with them.
  zoom        real NULL,
  PRIMARY KEY (camera_id, landmark_id)
);

-- Where a landmark stands on the ground in a fixed camera's picture: x, y normalised to 0..1 across
-- the frame, the same convention as detection boxes, so any stream of the camera with the same view
-- can be used. The landmark's own height does not take part -- what is marked is its foot. The
-- image-to-ground homography fitted from these rows is never stored; VmsPtzTrackingSingleton
-- computes it, as it does the PTZ fit from ptz_geo_observation.
CREATE TABLE ground_observation (
  camera_id   uuid NOT NULL,
  landmark_id uuid NOT NULL REFERENCES landmark (object_id) ON DELETE CASCADE,
  x           real NOT NULL,
  y           real NOT NULL,
  PRIMARY KEY (camera_id, landmark_id)
);

-- The registry from a real device, or one part of it, to the tree node that stands for it. The
-- node id is derived from the key and the derivation is one-way MD5, so given a node id nobody can
-- say what it is; this table is the reverse lookup. `camera_node` was the camera-only version of
-- it, and the key is wider on purpose: a fire panel must be able to register its zones and relays
-- in the same index without a second registry beside this one.
--
--   source_kind  'camera' today; the device type later
--   source_id    the id in the owning service's table (camera_id)
--   part_kind    'device' for the device as a whole, 'digital_input' / 'relay' for one part
--   part_token   the part's token; '' for the device as a whole
--
-- A device node is one row of part_kind='device'. Pictures of a device are replicas and keep their
-- own camera_placement row; they need no row here.
CREATE TABLE device_node (
  object_id   uuid    PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  source_kind varchar NOT NULL,
  source_id   uuid    NOT NULL,
  part_kind   varchar NOT NULL,
  part_token  varchar NOT NULL,
  -- Whether the device still declares the part, and whether the device answered the last sweep at
  -- all. They are different facts: a network timeout is not a part disappearing, and only a
  -- successful answer that no longer lists a part may set present=false.
  present     boolean NOT NULL DEFAULT true,
  reachable   boolean NOT NULL DEFAULT true,
  -- The monotonicity guard for device-event: epoch is the publishing process, seq grows per part
  -- within it. Comparing timestamps would compare this machine's clock with another's.
  last_epoch       uuid,
  last_seq         bigint NOT NULL DEFAULT 0,
  last_observed_at timestamptz,
  -- The identity of one incarnation of a device; nullable because a row has never been stamped.
  generation       uuid,
  -- A device that has never been observed must not read as lost on the first sweep pass.
  created_at       timestamptz NOT NULL DEFAULT now(),
  -- The index the unique key builds also serves every lookup by device: its leftmost columns are
  -- the key, and parts are only ever read for one device at a time.
  UNIQUE (source_kind, source_id, part_kind, part_token)
);

-- The generic presence sweep reads the devices whose last observation is stale; partial on the
-- canonical rows only.
CREATE INDEX idx_device_node_stale
  ON device_node (last_observed_at) WHERE part_kind = 'device';

-- The features a device reports about itself; a snapshot replaces the set of its canonical node.
CREATE TABLE device_feature (
  node_id uuid NOT NULL REFERENCES objects (id) ON DELETE CASCADE,
  feature text NOT NULL,
  PRIMARY KEY (node_id, feature)
);

-- Which device a map node belongs to, kept after the node is removed: used to read history from
-- the trash and to purge it when the device is permanently deleted. Accumulative on purpose.
CREATE TABLE device_history_subject (
  source_kind text NOT NULL,
  source_id   uuid NOT NULL,
  object_id   uuid NOT NULL,
  PRIMARY KEY (source_kind, source_id, object_id)
);

CREATE INDEX idx_device_history_subject_object ON device_history_subject (object_id);

-- Object ids of a device whose history has been purged. A late journal event or alarm transition
-- is still rejected for that object id; a live device_node row always allows a writer.
CREATE TABLE device_history_tombstone (
  source_kind text NOT NULL,
  source_id   uuid NOT NULL,
  object_id   uuid NOT NULL,
  PRIMARY KEY (source_kind, source_id, object_id)
);

CREATE INDEX idx_device_history_tombstone_object ON device_history_tombstone (object_id);

-- Plan 47abc R1: VmsMap's side of the Site backup barrier. Each replica heartbeats in its own
-- row, records the barrier version it drained and a violation if a barrier began while migrating.
CREATE TABLE maintenance_participant (
  instance_id       uuid        PRIMARY KEY,
  instance_key      text        NOT NULL,
  registered_at     timestamptz NOT NULL DEFAULT now(),
  heartbeat_at      timestamptz NOT NULL DEFAULT now(),
  expires_at        timestamptz NOT NULL,
  drained_version   bigint      NOT NULL DEFAULT 0,
  violation_version bigint      NOT NULL DEFAULT 0
);

CREATE INDEX idx_maintenance_participant_expires ON maintenance_participant (expires_at);

-- Plan 47d §1: immutable executable map slices published for a node revision. One
-- (server_id, revision) slot holds one saved byte set; older revisions are pruned when a newer
-- one is published, so a download of a vanished revision starts over with the new one.
CREATE TABLE node_executable_slice (
  server_id      text     NOT NULL,
  revision       bigint   NOT NULL CHECK (revision > 0),
  input_versions jsonb    NOT NULL CHECK (jsonb_typeof(input_versions) = 'array'),
  sha256         text     NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
  length         bigint   NOT NULL CHECK (length > 0),
  payload        bytea    NOT NULL CHECK (octet_length(payload) > 0),
  PRIMARY KEY (server_id, revision)
);

-- What a device says about itself. A snapshot of the hardware, not configuration: the integration
-- owns it, and it is stored rather than read from the event so that a diagram template still
-- matches after a restart. Only an answering camera writes here; a timeout leaves the last known
-- model in place.
CREATE TABLE device_info (
  source_kind  varchar NOT NULL,
  source_id    uuid    NOT NULL,
  manufacturer text    NOT NULL DEFAULT '',
  model        text    NOT NULL DEFAULT '',
  firmware     text    NOT NULL DEFAULT '',
  PRIMARY KEY (source_kind, source_id)
);

-- ── Rights mode ──────────────────────────────────────────────────────────────────────────────
-- The switch that says what a node with no rows means. A fresh installation starts enforced:
-- nobody has been granted anything yet, and a new deployment must not open every camera by
-- default.
CREATE TABLE rights_mode (
  id   boolean PRIMARY KEY DEFAULT true CHECK (id),
  mode text NOT NULL
);

INSERT INTO rights_mode (mode) VALUES ('enforced');

-- ── Demo registry ────────────────────────────────────────────────────────────────────────────
-- The demo world is installed by code, but its rows must be recognizable afterwards: they are the
-- only ones a reinstall or a removal may touch, and a user's own node next to them must survive
-- both. A space's id is assigned by the server (UpsertSpace), so the logical key below is the only
-- thing that says which row is ours on the next install.
CREATE TABLE demo_config (
  demo_key   text PRIMARY KEY,
  version    integer NOT NULL,
  applied_at timestamptz NOT NULL DEFAULT now()
);

-- One row per entity the demo created, under the key the world model names it by:
-- `space/room-101`, `diagram/rack-a-01`, `type/rack`, `file/rack-background`, `level/room`,
-- `camera/sim-master`. The prefix is the kind: it tells a removal what service deletes the row.
-- object_id has no foreign key: rows here name a space, an object, a type, a file or a level.
CREATE TABLE demo_object (
  demo_key    text NOT NULL REFERENCES demo_config (demo_key) ON DELETE CASCADE,
  logical_key text NOT NULL,
  object_id   uuid NOT NULL,
  PRIMARY KEY (demo_key, logical_key)
);

-- ── Seeds ────────────────────────────────────────────────────────────────────────────────────
-- Square inserted these from InitHostedService on first start; a replicable service must not
-- race itself into two default sets, so they belong to the migration that creates the tables.
INSERT INTO object_state_descriptions (state, state_descr, state_color, alarm) VALUES
  ('CONNECTED',    'Connected',    '#00FF00', false),
  ('DISCONNECTED', 'Disconnected', '#FF0000', true),
  -- Video loss is not a network loss: a camera that is reachable but delivers no frames. It must
  -- not raise alarms or light up spaces — the red and alarming state is DISCONNECTED alone.
  ('NO_VIDEO',     'No video',     '#ffc107', false),
  ('ALARM',        'Alarm',        '#FF0000', true),
  ('INFO',         'Info',         '#00FF00', false),
  ('NORM',         'Normal',       '#0000FF', false),
  -- Device parts. Without a row here the map has neither a colour nor the alarm flag, and an
  -- unknown state is not shown at all. None of them is an alarm by itself: whether an open contact
  -- alarms is the operator's setting, and the alarm entity is M2.4c.
  ('SENSOR_OPEN',  'Open',         '#FF9900', false),
  ('SENSOR_CLOSED','Closed',       '#00AA00', false),
  ('RELAY_ACTIVE', 'Active',       '#3399FF', false),
  ('RELAY_INACTIVE','Inactive',    '#808080', false),
  -- Fire panel. Only a real fire aggregates into spaces; pre-alarm and a panel-reported fault
  -- colour the zone but do not raise children_alarms. Losing the panel is not a fire state: it is
  -- the generic OFFLINE from 0001, which says nothing about the condition.
  ('FIRE_ALARM',   'Fire alarm',   '#FF0000', true),
  ('FIRE_PREALARM','Fire pre-alarm','#FF9900', false),
  ('FIRE_FAULT',   'Fire fault',   '#FFC107', false),
  -- The three states every device understands. DISCONNECTED is aggregated; these are not alarms.
  ('UNKNOWN',      'Unknown',      '#808080', false),
  ('OFFLINE',      'Offline',      '#808080', false),
  ('DISABLED',     'Disabled',     '#808080', false);

-- The scale layers, named the way a map is read: OSM's tiles are cut at these zooms, and the
-- names are what an operator recognises. Ranges may share a zoom — a gate lies both on its street
-- and in the building it is set in.
INSERT INTO levels (zoom_level, zoom_min, zoom_max) VALUES
  ('World',      0,  3),
  ('Continent',  4,  5),
  ('Country',    6,  7),
  ('Region',     8,  9),
  ('City',      10, 12),
  ('District',  13, 14),
  ('Street',    15, 16),
  ('Building',  17, 18),
  ('Room',      19, 22);

-- ── Outbound journal reception (plan 47g §1) ───────────────────────────────────────────────────
-- The Site's receiving owner keeps its own inbox; the transport never reads another service's
-- tables. A batch is fixed durably in outbound_inbox and its contiguous checkpoint advances in
-- the same transaction, so an acknowledgement means durable reception, not completed projection.

-- Session barrier (membership_id, session, allowed): a newer session number replaces an older
-- one, allowed=false is irreversible for its number and a stale session can never re-open a flow.
CREATE TABLE outbound_barrier (
  membership_id  text        NOT NULL PRIMARY KEY,
  session_number bigint      NOT NULL DEFAULT 0 CHECK (session_number >= 0),
  allowed        boolean     NOT NULL DEFAULT false,
  updated_at     timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE outbound_stream_inbox (
  membership_id        text        NOT NULL,
  producer             text        NOT NULL,
  receiver             text        NOT NULL,
  partition            text        NOT NULL,
  checkpoint_seq       bigint      NOT NULL DEFAULT 0 CHECK (checkpoint_seq >= 0),
  schema_error         boolean     NOT NULL DEFAULT false,
  schema_error_detail  text        NOT NULL DEFAULT '',
  recovery_required    boolean     NOT NULL DEFAULT false,
  recovery_detail      text        NOT NULL DEFAULT '',
  updated_at           timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (membership_id, producer, receiver, partition)
);

-- One row per durably accepted transport position, kept for repeat comparison and history.
CREATE TABLE outbound_inbox (
  membership_id            text        NOT NULL,
  producer                 text        NOT NULL,
  receiver                 text        NOT NULL,
  partition                text        NOT NULL,
  seq                      bigint      NOT NULL CHECK (seq > 0),
  change_uid               uuid        NOT NULL,
  fact_kind                text        NOT NULL,
  fact_uuid                uuid        NOT NULL,
  fact_revision            bigint      NOT NULL,
  part_index               integer     NOT NULL DEFAULT 0,
  part_count               integer     NOT NULL DEFAULT 1,
  payload                  bytea       NOT NULL,
  part_sha256              text        NOT NULL CHECK (part_sha256 ~ '^[0-9a-f]{64}$'),
  payload_sha256           text        NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
  total_length             bigint      NOT NULL,
  occurred_at              timestamptz NOT NULL,
  source_session_number    bigint      NOT NULL DEFAULT 0,
  delivery_session_number  bigint      NOT NULL DEFAULT 0,
  assignment_revision      bigint      NOT NULL DEFAULT 0,
  config_generation        bigint      NOT NULL DEFAULT 0,
  target_parent            text        NOT NULL DEFAULT '',
  epoch                    text        NOT NULL,
  origin                   text        NOT NULL,
  received_at              timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (membership_id, producer, receiver, partition, seq),
  UNIQUE (membership_id, producer, receiver, partition, change_uid)
);
CREATE INDEX idx_outbound_inbox_fact
  ON outbound_inbox (origin, fact_kind, fact_uuid, fact_revision);

-- Verified parts of a multi-part fact before the fact is complete. Parts stay after assembly so a
-- repeat of any part is compared by hash instead of substituting accepted content.
CREATE TABLE outbound_fact_part (
  origin                   text        NOT NULL,
  fact_kind                text        NOT NULL,
  fact_uuid                uuid        NOT NULL,
  fact_revision            bigint      NOT NULL,
  part_index               integer     NOT NULL,
  part_count               integer     NOT NULL,
  payload                  bytea       NOT NULL,
  part_sha256              text        NOT NULL,
  payload_sha256           text        NOT NULL,
  total_length             bigint      NOT NULL,
  first_seq                bigint      NOT NULL,
  occurred_at              timestamptz NOT NULL,
  source_session_number    bigint      NOT NULL DEFAULT 0,
  delivery_session_number  bigint      NOT NULL DEFAULT 0,
  assignment_revision      bigint      NOT NULL DEFAULT 0,
  config_generation        bigint      NOT NULL DEFAULT 0,
  membership_id            text        NOT NULL,
  producer                 text        NOT NULL,
  receiver                 text        NOT NULL,
  partition                text        NOT NULL,
  received_at              timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (origin, fact_kind, fact_uuid, fact_revision, part_index)
);

-- A complete immutable fact, deduplicated by immutable origin + UUID + revision rather than by
-- the transport position, so a re-import under a new membership still has one effect.
CREATE TABLE accepted_fact (
  origin                   text        NOT NULL,
  fact_kind                text        NOT NULL,
  fact_uuid                uuid        NOT NULL,
  fact_revision            bigint      NOT NULL,
  payload                  bytea       NOT NULL,
  payload_sha256           text        NOT NULL,
  first_seq                bigint      NOT NULL,
  last_seq                 bigint      NOT NULL,
  stream_membership_id     text        NOT NULL,
  stream_producer          text        NOT NULL,
  stream_receiver          text        NOT NULL,
  stream_partition         text        NOT NULL,
  occurred_at              timestamptz NOT NULL,
  source_session_number    bigint      NOT NULL DEFAULT 0,
  delivery_session_number  bigint      NOT NULL DEFAULT 0,
  assignment_revision      bigint      NOT NULL DEFAULT 0,
  config_generation        bigint      NOT NULL DEFAULT 0,
  received_at              timestamptz NOT NULL DEFAULT now(),
  processed_at             timestamptz NULL,
  processing_result        text        NOT NULL DEFAULT '',
  processing_error         text        NOT NULL DEFAULT '',
  PRIMARY KEY (origin, fact_kind, fact_uuid, fact_revision)
);
CREATE INDEX idx_accepted_fact_pending
  ON accepted_fact (received_at, first_seq, fact_uuid)
  WHERE processed_at IS NULL;

-- Final deletion marker: a late fact naming the tombstoned object is rejected with the explicit
-- processing result instead of resurrecting it.
CREATE TABLE journal_tombstone (
  target_kind text        NOT NULL,
  target_uuid uuid        NOT NULL,
  result      text        NOT NULL,
  origin      text        NOT NULL,
  source_sequence bigint  NOT NULL DEFAULT 0,
  recorded_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (target_kind, target_uuid)
);

-- Accepted retention revision per episode: one map record per event_uuid; a renewal advances the
-- projected end only, an already elapsed end never opens a live alarm.
CREATE TABLE retention_episode (
  event_uuid            uuid        PRIMARY KEY,
  event_id              text        NOT NULL,
  camera_id             uuid        NOT NULL,
  stream_name           text        NULL,
  alarm_start_ts        timestamptz NOT NULL,
  alarm_end_ts          timestamptz NOT NULL,
  expected_end_ts       timestamptz NOT NULL,
  object_id             text        NULL,
  trigger               text        NULL,
  raise_alarm           boolean     NOT NULL DEFAULT true,
  revision              bigint      NOT NULL,
  origin                text        NOT NULL,
  payload_sha256        text        NOT NULL DEFAULT '',
  source_occurred_at    timestamptz NOT NULL,
  source_session_number bigint      NOT NULL DEFAULT 0,
  assignment_revision   bigint      NOT NULL DEFAULT 0,
  updated_at            timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX idx_retention_episode_camera
  ON retention_episode (camera_id, alarm_start_ts DESC);

-- Accepted source outage revision per interval.
CREATE TABLE source_outage (
  outage_uid            uuid        PRIMARY KEY,
  camera_id             uuid        NOT NULL,
  stream_name           text        NOT NULL DEFAULT '',
  started_ts            timestamptz NOT NULL,
  ended_ts              timestamptz NULL,
  cause                 text        NOT NULL,
  state                 text        NOT NULL,
  filled_ms             bigint      NOT NULL DEFAULT 0,
  attempts              integer     NOT NULL DEFAULT 0,
  message               text        NOT NULL DEFAULT '',
  revision              bigint      NOT NULL,
  origin                text        NOT NULL,
  payload_sha256        text        NOT NULL DEFAULT '',
  source_occurred_at    timestamptz NOT NULL,
  source_session_number bigint      NOT NULL DEFAULT 0,
  assignment_revision   bigint      NOT NULL DEFAULT 0,
  updated_at            timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX idx_source_outage_camera
  ON source_outage (camera_id, stream_name, started_ts DESC);

-- Diagnostics for a foreign content substitution at the same key.
CREATE TABLE outbound_quarantine (
  id            bigserial   PRIMARY KEY,
  membership_id text        NOT NULL,
  producer      text        NOT NULL,
  receiver      text        NOT NULL,
  partition     text        NOT NULL,
  seq           bigint      NOT NULL,
  change_uid    uuid        NULL,
  fact_kind     text        NOT NULL DEFAULT '',
  fact_uuid     uuid        NULL,
  reason        text        NOT NULL,
  detail        text        NOT NULL DEFAULT '',
  detected_at   timestamptz NOT NULL DEFAULT now()
);

-- Sweep note for an alarm whose accepted revision is missing: an unknown tail is not a confirmed
-- end and stays separate from one.
CREATE TABLE retention_sweep_unknown (
  event_uuid     uuid        PRIMARY KEY,
  object_id      uuid        NOT NULL,
  last_checked_at timestamptz NOT NULL DEFAULT now()
);

-- Incompleteness reported by an accepted journal.gap marker (plan 47g §2). The marker is acked
-- like any dense position, but the fact that local changes were dropped stays visible until an
-- operator confirms it after reconciling the current state. Lost changes are not recoverable.
CREATE TABLE outbound_incomplete (
  origin             text        NOT NULL,
  gap_uuid           uuid        NOT NULL,
  membership_id      text        NOT NULL,
  producer           text        NOT NULL,
  receiver           text        NOT NULL,
  partition          text        NOT NULL,
  gap_seq            bigint      NOT NULL CHECK (gap_seq > 0),
  first_local_change bigint      NOT NULL CHECK (first_local_change > 0),
  last_local_change  bigint      NOT NULL CHECK (last_local_change >= first_local_change),
  loss_count         bigint      NOT NULL CHECK (loss_count > 0),
  reason             text        NOT NULL,
  first_at           timestamptz NOT NULL,
  last_at            timestamptz NOT NULL,
  accepted_at        timestamptz NOT NULL DEFAULT now(),
  confirmed_at       timestamptz NULL,
  confirmed_by       text        NOT NULL DEFAULT '',
  PRIMARY KEY (origin, gap_uuid)
);
CREATE INDEX idx_outbound_incomplete_stream
  ON outbound_incomplete (membership_id, producer, receiver, partition)
  WHERE confirmed_at IS NULL;
