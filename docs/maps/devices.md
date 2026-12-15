# Cameras and detections on the map

> Part of [Maps & plans](../maps-and-plans.md): the model and where things live are there.

## Cameras that report themselves

A camera says more about itself than its position: it reports the live state of its relay outputs
and digital inputs, and where a mounted device's camera stands. Both are **property events**, not
getters — ONVIF's `GetRelayOutputs`/`GetDigitalInputs` return configuration (mode, idle state), and
there is no `GetRelayState` at all.

- **Events.** `Device/Trigger/Relay` and `Device/Trigger/DigitalInput` carry `Source/*Token` and
  `Data/LogicalState`. On subscription the camera replays the current state as
  `PropertyOperation="Initialized"` — that is the initial value, the thing a getter would have
  given — and later changes arrive as `"Changed"`. VmsOnvif's `DeviceIoStateService` opens a
  topic-filtered pull point for any camera whose relay or input list is non-empty, keeps the last
  state per `(camera, kind, token)`, and closes the subscription once both lists are empty again.
  It is separate from the optional alarm/analytics subscription (`onvif_events_enabled`): I/O state
  is part of the integration, not an opt-in.
- **The list is a cache too.** `GetRelayOutputs`/`GetDigitalInputs` return the configuration from
  the same presence the sweep keeps: token, mode, delay and idle state. A camera whose list has
  never been read is read once and the answer fills the cache, so opening a wall of tiles costs no
  ONVIF request at all; the capability flags (`hasRelayOutputs`, `hasDigitalInputs`) are answered
  from it too. A settings write records the accepted values at once and then reconciles them with
  the camera, so a panel that reloads after saving never shows the old configuration.
- **`live_active`.** Filled from the event cache, and the field is absent until the camera has
  reported the device — "unknown" is not "inactive". The web shows it as each relay's reported
  state beside the command switch, and as the sensor's own `1`/`0`.
- **Polling is ours, not the camera's.** The camera pushes; the browser holds one SSE stream
  (`api/DeviceIo/live`) and reads the list once when a panel or a tile mounts.
- **`geo_from_device`.** A camera can be told that its place on the map is its own ONVIF position.
  Off by default, because a hand-placed camera is calibrated and aimed by survey and must not drift
  with a coordinate the device happens to report. While on, `CameraGeoFollower` reads
  `GetCameraGeoLocation` every five seconds and moves **only the point** of the reference replica —
  never the canonical node, the parent, height, heading or field of view — and only when it moved more than
  half a metre, publishing `map-config-changed` with both the node and the camera id so the
  browser reloads placements instead of waiting for its 30-second poll. The follower remembers what
  it last wrote, and after a restart compares the first answer with the point the map already holds,
  so a camera that did not move outlives a downtime without a write. Geographic calibration
  (ground marks, PTZ landmark observations) and aiming (a point on the map, a GEO master/slave
  pair) refuse such a camera: a fit describes the point it has left. Self-guidance is unaffected —
  it works on the camera's own picture and uses no place.
- **Wires are the simulator's, not ta_vms's.** In OnvifSim a relay's contact can be wired to the
  digital inputs of any camera and to lamps of the world (an input reads the inversion of its
  pull-up; a lamp follows its NO/NC rule). ta_vms shows only the two ends: a relay is a camera's
  output, an input is a camera's input, and what changes one appears on the other through the
  events above.


## A device that is not a camera

A BACnet fire panel is the second device on the map, and the first that is not a camera. The parts
are shared; only the edges are its own.

- **Registry and tree.** The panel is a `device` of kind `fire_panel` served by the `bacnet`
  integration; its configuration (`network_key`, `device_instance`, the route) lives in VmsCfg, not
  in a file. `device_node` names it `source_kind='fire_panel'`, `source_id=device.id` (UUIDv5); its
  zones are parts under `part_kind='zone'`, and the panel's canonical node sits at the root,
  because a fire panel has no server identity to stand under. The node id derives from the source
  kind, the source id and the part, like a camera's.
- **Pictures.** A panel is placed as ordinary replicas (`objects.owner_id`) with a point in
  `geo_objects` and a row in `device_placement`; it has no `camera_geometry`, no heading and no view
  cone. The first placement is the device's reference, and a second space is a picture of it. Every
  geographic replica is a place the panel stands in, so every one anchors rights (a right on any of
  their spaces reaches the panel and its zones) and carries the panel's `alarm_states` row. A
  replica without geometry — a diagram picture — anchors nothing and carries no row. The palette
  lists the panel and its zones from the same registry and control list a camera's parts come from;
  a zone placed on a plan is an ordinary replica of the zone's node.
- **States and alarms.** Only the adapter writes what the device reports; the tree aggregates.
  `FIRE_ALARM` is the only fire state whose dictionary flag is raised, so only a real fire reaches
  `children_alarms` and colours a space. `FIRE_PREALARM` and the panel's `FIRE_FAULT` are the zone's
  own indication. Losing the connection is the common `OFFLINE` on the panel, not a closure; the
  journal shows the transition as `device_state`.
- **Deletion** is the administrator's ordinary subtree removal, which takes the parts, pictures,
  geometry, live states and open alarms with it; the journal and closed alarms stay (see
  [states-and-alarms.md](states-and-alarms.md#the-journal-outlives-its-node)); the camera-specific
  removal is VmsCfg's path and is not reused.

The adapter and the slice's limits — polling instead of COV, the simulator's `Present_Value`
profile, Reset staying on the panel — are recorded in
[../plans/archive/device-integration.md](../plans/archive/device-integration.md) and the bench's README.

## A device the map has no code for

A manifest-driven device is the third kind, and the one that proves the platform: VmsCfg's registry
owns its identity and configuration, its adapter publishes snapshots, and VmsMap builds the tree
from the manifest's descriptors alone. A camera and a BACnet panel go through the same path with
a translator of their own; nothing in the generic one names a kind.

- **The registry is the truth.** `IDeviceCatalog` reads `ListDevices`/`GetDevice`, the kinds every
  integration declares and the route a command would take. Summaries are cached for the gate;
  `DeviceResyncService` re-reads the registry on `device-config-changed`, on the shared
  `device-config-version` key and on a periodic full walk, and removes what the registry no longer
  lists. A message never creates a device — the configuration path does.
- **The gate.** `DeviceSnapshotGate` resolves the kind by the pair `(kind, integration)` — one kind
  may be served by more than one integration, and the sender's descriptor is the one that applies —
  and drops a message for a pair the registry does not declare, a device it does not know or has
  disabled, a revision older than the catalog's, and an old generation. A manifest-driven kind must
  carry a valid `generation` and a non-zero `config_revision`; the camera's older wire shape keeps
  working. A new generation clears the node's cursor, states and alarms and keeps the journal.
- **The translation.** `GenericDeviceTranslator` materialises the part's state from the
  manifest — a code's `class` decides its colour and whether it aggregates into `ALARM` — writes an
  absent part's fault, replaces the device's `device_feature` rows and shows the kind's
  connection-loss state when the device is unreachable. `GenericPresenceSweep` marks a device whose
  last observation is older than ninety seconds, or a never-observed one whose node is older than
  that grace period; a disabled device keeps `DISABLED` instead. The adapter's own three failed
  sweeps publish the unreachable transition first, so the sweep is the backstop for an adapter
  that stopped publishing at all.
- **Parts and placement.** Parts come with the snapshot (`parts[].parent_token` nests them); the
  canonical node stands at the root, because a manifest-driven device has no deployment container
  to stand under. Pictures are ordinary replicas.
- **Removal** is `device-config-changed` → the subtree, its parts, pictures and diagrams; open
  alarms go with the subtree, while the journal and closed alarms stay. The full walk is the
  backstop for a message this replica never received.

[`tests/device-integration/README.md`](../../tests/device-integration/README.md) runs the
`test_sensor` proof end to end. A new adapter starts from
[`dotnet/integrations/templates/ta-vms-integration/README.md`](../../dotnet/integrations/templates/ta-vms-integration/README.md):
the template generates the service, manifest, Dockerfile, Dapr run file and contract tests.

## Writing an adapter

A new integration is a service, not a change to VmsCfg, VmsMap or web_srv. `dotnet new
ta-vms-integration` generates the service, the manifest, a Dockerfile, a Dapr run file and the
contract tests; [`dotnet/integrations/templates/ta-vms-integration/README.md`](../../dotnet/integrations/templates/ta-vms-integration/README.md)
walks from that skeleton to a registered adapter, a device, a snapshot and a command. The adapter
implements `DeviceIntegration`, reads its devices through `IntegrationDeviceSource`, publishes
snapshots through `IDeviceStatePublisher`, and answers the commands its manifest declares. It never
touches a database, the map or rights.

The README is the only author's guide; this document describes what the map does with the result.
`tests/device-integration/README.md` is the end-to-end proof: it creates a manifest-driven kind,
follows its palette row and placement, drives its state, alarm and command, and removes it without
kind-specific code in VmsMap. The template's smoke check (`tests/device-integration/check-template.sh`)
generates a throwaway adapter, runs its contract tests and, with `--docker`, builds its image.

The limits are those of the contract, not of the map: the SDK is a `ProjectReference` inside this
checkout (not a NuGet package yet), `config_storage: typed` belongs to the core-owned camera alone,
and the `secret` field type has no defined semantics. The first two are recorded in
[future_plans/41](../future_plans/41-integration-sdk-distribution.md).

`VmsOnvif` is the built-in camera adapter: it registers on the contract through the SDK's
registration-only extension (`AddVmsIntegrationRegistration`) and passes the same contract tests.
Its camera pipeline keeps its own configuration subscription, so it does not use the generic device
source. See [architecture/device-model.md](../architecture/device-model.md).

## The Devices page

Admin → Devices is the registry's own page, the administration's default one and the device tree.
It has three levels — integration → instance → device — and the camera keeps its specialized editor
at the bottom of them.

- **The tree.** Each registered integration is a group; opening one lists its instances, and
  opening an instance lists its devices a page at a time. Nothing is selected on arrival, so the
  page shows only the groups. "Unassigned" is the separate root for devices with
  `instance_app_id IS NULL`. The groups are the
  integrations from `ListIntegrations`, titled by the manifest's `title_key` with the id as fallback;
  a device naming an integration with no manifest appears under "Other devices", discovered from
  the rows already in view. Instances are ordered by `display_name`, with the app id and the state
  on the second line. Nothing is expanded until it is chosen, so the page does not size itself by
  the number of devices in the installation.
- **Instances.** An instance is a definition or a fact: `defined` rows are created here, `builtin`
  rows are projections of media server nodes for nodes whose adapter has not registered yet (below),
  and `registered` rows are a process that registered itself with VmsCfg, including live `VmsOnvif`
  instances. The instance card shows the state, the placement node, the configuration from the
  manifest's `instance.config`, and start/stop/delete for a definition. Every write is a definition
  change, not a process change: the card says `instances apply` on the placement machine, and
  deployment is what starts, reconfigures or stops the adapter. A `registered` instance is read-only
  — to manage it, create a definition with its app id and adopt it. Deleting is reserved for
  definitions and only after they are stopped; a live process left running registers itself again
  as `registered`, which is visible in the tree rather than silently lost.
- **Creating.** "+" on a group creates an instance: display name, an app id suggested as
  `<integration>` or `<integration>-N`, a placement node from `GET /api/deployment/nodes`, and the
  manifest's instance fields. For an integration whose kinds use `container: server` — the camera
  today — the "+" leads to Deployment: its instances are nodes and are created there, not here.
  (`instancesComeFromDeployment` in `deviceTree.ts` uses that check as a temporary heuristic for
  the current model, not as a universal meaning of `container`; the manifest's `builtin` flag is not
  used because a live camera registration turns it false.) "+" on an instance offers only that
  integration's kinds; a camera is therefore never offered under BACnet and a panel never under
  ONVIF. The instance is fixed by the tree, so the universal form asks for no assignment.
- **Cameras are a projection.** An ONVIF instance is not a separate record to create: VmsCfg's
  `SyncOnvifInstancesAsync` projects every `media_server_node` into a `builtin` instance
  (`app_id = onvif_id`, `display_name = server_id`, placement `server_id`), and existing cameras get
  `device.instance_app_id = onvif_id` by an idempotent backfill. When `VmsOnvif` starts on a node it
  registers `(onvif, node app id)`: the row becomes `registered` with its version and heartbeat, the
  node's display name and placement survive, and the first live registration replaces the builtin
  placeholder manifest so the integration is no longer `builtin`. The projection leaves `registered`
  and `defined` rows alone and keeps creating `builtin` rows for nodes without a live adapter; a
  stopped adapter's row stays `registered` with `available = false` and its placement, not a
  hand-made record. The camera create path finds the video server whose `onvif_id` is the selected
  instance's app id — a different entity from the placement node, even when the strings coincide —
  and the camera form receives that server. A builtin projection's availability is the node's
  status, merged by web_srv; a registered instance's availability is its heartbeat freshness. The
  universal registry itself reads no video columns.
- **The detail** is chosen by a small registry: a camera gets `CameraSetupPanel`, every other kind
  the universal form built from the manifest — types, required, pattern, min/max, enum, defaults,
  and an unknown type read-only with a warning. On update the identity fields are read-only because
  the server refuses to change them. `editable_on_update` is not the source of truth yet: its
  `bool` default makes an omitted YAML key look read-only (see
  [future_plans/36](../future_plans/36-fire-panel-discovery-reset-nesting.md)).
- **A camera's streams** are a tab of the camera card: the list, the dialog, the duplicate-name
  check and the write are one section, and a stream is saved into the same camera as the card's
  other fields. Closing a half-edited stream asks first; the card's own unsaved changes are
  unrelated. Removing the last stream clears the legacy top-level `path`, so a synthetic "main"
  stream is not recreated.
- **Restore.** The create form's optional id recreates a device with a previously deleted one. For
  a `server` identity this is manual id assignment: the id must be a free UUID, and if it belonged
  to a deleted device its journal and closed alarms become visible again; rights and map placement
  are not restored. For `uuid5` the id must match the derived one. There is no registry of deleted
  ids, so the server cannot verify provenance — recorded in
  [future_plans/37](../future_plans/37-device-history-retention.md).
- **Deletion** is local: the registry row, the device's current state and the map bindings go; the
  physical device and its history do not. The confirmation shows the id so it can be used to
  restore.
- **Health** is on Admin → Integrations: an aggregate over the live instances, asked on demand.
  `builtin` is the placeholder for an integration with no adapter process yet; after the first live
  registration the adapter's `Health` is polled like any other integration. A regular integration
  with no live instance, or none answering, is `unavailable`; part of them failing is `degraded`.
  `Health.active_devices` counts cameras known to the last successful discovery sweep, not cameras
  currently reachable; one offline camera does not make the adapter's `Health.Ok` false.
- **D4 revised.** D4 kept `instance_app_id` out of the device DTO and left the assignment to the
  create form. The tree made it the second level, so `DeviceDto` carries `instanceAppId` and the
  list accepts `integration`, `instanceAppId` and `unassignedInstance`. The browser still never
  writes an instance except through the tree's choice of one.

## The map palette

Admin → Maps → Devices is where a device is put on a space. It reads `ListDevices` a page at a
time and narrows on the server: a debounced name search, a kind filter and a server filter (with
"no server" for the kinds that have no deployment container). Rows are grouped by `container_id`
and ranked with what is drawn here first, what is still to be placed next and what stands in
another space last. The dot is the same map state the Devices page shows, so a stopped adapter is
visible in the palette as `OFFLINE`/`DISCONNECTED` rather than as a healthy row.

One click arms a device (`pendingNode`), the next click on the map places it; no separate camera
and part tools exist. A whole device gets a replica and a `device_placement` row, a camera with its
`camera_geometry` copied from its reference (or the defaults) and a non-camera kind without; a part
gets an ordinary replica of its node. A camera's picture keeps its specialized panel (height,
bearing, cone, reference, calibration); another device's picture is drawn by the figures layer and
gets a small panel that says what it is and takes it off the space.

## Detections on the map

The operator's map shows the live detections of every fixed camera mapped onto the ground whose
reference placement shares geometry with the space on screen (VmsCfg decides which, by the same
rule as everything else). "Detections" in the map's corner turns them off and on.

- The browser gets each camera's mapping as a 3×3 matrix straight to WGS84 (`GET
  api/ground-geo?spaceId=`) and only multiplies by it; the fit is the server's. Detections come
  from the same live stream the video overlay uses (`api/analytics/live`), with the same fade.
- The point projected is the bottom middle of the box — feet, wheels. Faces and plates are not
  drawn: they sit on a person or vehicle that already is.
- A point beyond the horizon, or farther than the camera's range on its placement, is dropped: near
  the horizon one pixel spans kilometres, and such a point says more about the fit than about the
  object.
- A dot has its track's colour, the same as its box on the video, so the two can be matched.
