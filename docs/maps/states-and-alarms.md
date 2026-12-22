# States, events and rights on the map

> Part of [Maps & plans](../maps-and-plans.md): the model and where things live are there.

## States, events and rights

The tree is also where the system's states, journal and permissions live; nothing in video_srv,
VmsFs, VmsOnvif or VmsCfg is written for the map's sake.

- **Every device is a node from creation.** `DeviceNodeService` (`VmsMap/Adapter/`) creates the
  canonical node from the registry, which is the truth: a camera's node stands **under its server
  node**, a manifest-driven device's at the root because it has no deployment container. The node
  id is derived from `(kind, device id, part, token)`; `device_node` (`source_kind`, `source_id`,
  `part_kind`, `part_token`) maps a device or one of its parts back to its node, because the id is
  a one-way MD5. Any drawing — map, plan or diagram — is a replica (`objects.owner_id`) with its
  own view; the reference placement (`is_reference`, what aiming and calibration go by) belongs to
  a replica, not to the canonical node, which carries no `visual` and no `geo_objects`. Parts are
  rows of the same registry. A device VmsCfg no longer lists is removed with its replicas,
  placements and observations; the full resync is the backstop for a lost event. The journal and
  closed alarms stay (below), live states and open alarms go with the subtree.
- **A camera's rights follow its reference replica; another kind's follow every geographic
  replica.** A canonical node under the server does not inherit a right granted on the space the
  camera is drawn in, so a camera node (and its parts) is also checked from its reference replica
  and that replica's space; with no reference replica the server's path is all there is. A
  manifest-driven device's canonical node is at the root, and every geographic replica is a place
  it stands in, so a right on any of their spaces reaches the device and its parts.
- **A device's parts are nodes of the same device, and a node need not be placed.** A digital input
  or a relay is a canonical node under its device (`device_node.part_kind`), created from  `device-event`/`device-snapshot` and named by the settings that configure it; it has no geometry
  and no placement of its own, and is drawn only when placed as an ordinary replica (see
  [Maps & plans](../maps-and-plans.md), Model). **Admin → Nodes** shows the whole
  logical tree a level at a time, with a server-side search; **Admin → Maps → Devices** is the
  placement palette (a click makes a picture, and the first placement becomes the reference); the
  map's **Nodes** tab is only what is drawn on that canvas.
- **States come from their owners, not from the map.** `retention-event-created` becomes `ALARM`
  plus one `alarm` event (the event id is the episode's `event_uuid`, so a redelivery is a no-op);
  a sweep re-checks VmsFs before it puts `NORM` back. A camera's `CONNECTED`/`DISCONNECTED` are its
  **presence on the network**, evidenced by any channel: a live video stream (VmsFs derives each
  stream's state from the heartbeats), an answer to the ONVIF probe, or a device event.
  `DISCONNECTED` is written only when no channel reports life; it is the alarming state.
  `NO_VIDEO` — every configured stream known dead — travels beside it and is **not** an alarm. The
  sources are deliberately not an archive outage (written only where recording was expected) and
  not a MediaMTX path (torn down by `video_srv` when nobody watches); a `video_srv` that stops
  reporting makes the video unknown, not the cameras absent. Another kind has no presence
  composition of its own: its manifest names `connection_loss_state` (`OFFLINE` or `DISCONNECTED`),
  the generic presence sweep writes it from snapshot freshness, and a disabled device keeps
  `DISABLED` instead. `camera-state-changed` re-derives a camera's arming and re-checks its
  sensors — it does not write a property on the camera's node: the camera's mode is the map's row
  and its flag is VmsCfg's, which the map writes. The alarm counters bubble up `alarm_states` in
  the same transaction as the state write.
- **An alarm reaches the room the device stands in.** The canonical tree ends at the server, so the
  counters alone would stop above the camera. A camera whose row changes has that row mirrored onto
  its **reference replica** — the picture on the floor plan — and the spaces above it recount; a
  picture's row is never counted as a second alarm, and only the reference replica gets one. When a
  placement moves the reference, the old picture's row goes and the new one's appears. **Another
  device's row is mirrored onto every geographic replica**, because for a panel any picture is a
  place it stands in; a placement made after the alarm was raised carries it at once.
- **A bypassed node's alarm belongs to the zone it is excluded from.** An explicit `disarmed`
  under an armed zone keeps its open alarms; they are grouped under that zone (the node
  `arming_source_object_id` names) and the zone's "Acknowledge all" reaches them, because the
  device is still found through its reference replica. When the deadline passes, the sweep restores
  the mode and the sensors are re-checked through the outbox: a contact still closed raises
  immediately.
- **Device events are monotonic.** The publisher's `(epoch, seq)` decides what is accepted; a clock
  is only the fallback across processes. A repeat of the value already stored is not a transition
  and writes no journal row, but it still advances the cursor — that is how a lost message or a
  restart is repaired.
- **A configuration change rebuilds the subscription, not what the camera has.**
  `device-config-changed` makes VmsOnvif drop a camera's device subscription — an address or a
  credential may have moved, and the old pull point would poll the old one — but the parts it
  knows and their idle states stay, and the new subscription's replay is announced to the map.
  Both matter: with the manifest dropped, every event about an input would carry no contact and
  the map would discard it, and a change that falls into the rebuild window would otherwise leave
  the map's contact stale until the part next moved. Arming a zone writes each camera's flag, so
  without this the act of arming would blind the alarms of the sensors under it.
- **A part that vanishes from its device's manifest is a fault, not a closure.** `device_node.present`
  is the single truth: a successful snapshot that no longer lists the part (or lists it
  `present=false`) clears its live contact state and marks the part absent; a part listed
  `present=true` marks it present again. Only a successful manifest may say a part is gone — an
  unreachable camera says nothing about its parts. The map reads `present` on every part marker and
  figure, a replica's value coming from its owner, and the operator surface draws the fault from
  that flag and not from an alarm: the tree's amber dot and the "Fault" chip stay while the fault is
  open and after it is closed, because the absence is the fact and the alarm is the task.
- **The absence is also an alarm of its own.** `source='fault'`, one open row per part under the
  dedup key `fault:{object_id}`, written by the snapshot in the same transaction that writes
  `present` — a commit or a rollback takes both, and an unreachable camera neither raises nor clears
  one. It is latched: when the part reports again the row becomes `returned`, from `active` and from
  `acknowledged`, and waits; a second disappearance before the reset reopens the same row. A fault
  never writes `ALARM`, never raises `children_alarms`, and is independent of the condition alarm on
  the same part, so a zone's "accept all" skips it.
- **A fault is reset, not acknowledged.** A returned fault is closed through the ordinary
  `CloseAlarm` with `reason='reset'` and a required comment, and only while its condition is
  inactive; an active fault is acknowledged with an optional comment like any row. Both actions
  need the same `acknowledge` right on the node. The returned fault's `ack_blocked_reason` is
  `reset_required`, which is how a button knows to say "Reset fault".
- **A fire alarm is latched by the panel, not by VmsMap.** A BACnet panel reports `FIRE_ALARM`,
  `FIRE_PREALARM` or `FIRE_FAULT` on its zones, and the map writes an `alarms` row with
  `source='fire'` under the keys `fire:alarm:`, `fire:prealarm:` and `fire:fault:`
  (`fire:alarm:` is critical; the other two are warnings). Only `FIRE_ALARM` is flagged in the
  dictionary, so only a real fire is counted in `children_alarms`; a pre-alarm and the panel's
  fault colour their zone and stop there. When the panel reports quiet the row becomes `returned`
  with `cleared_at` and is **never closed automatically**: the panel's latch and its
  `LifeSafetyOperation` reset are the panel's, and an operator closes the row. The panel's own
  fault is `source='fire'` and does not replace the map's `source='fault'` for a part that stopped
  reporting; the two can be open on one node. Loss of the connection is the common `OFFLINE` on the
  panel (`alarm=false`, never a fault and never a closure) — returning does not clear a fire the
  panel still reports. A zone state transition is journaled as `device_state` on the zone; the
  panel's connection transition is a state on its root node, not a separate `connection` event.
- **`ALARM` is the condition; acknowledgement is the operator's mark.** A live condition on an
  armed node may be acknowledged, but only with a comment; the ack never removes `ALARM`, and
  closing is what does. The row carries why the action is unavailable (`ack_blocked_reason`) so
  the button says it rather than staying a mute check mark.
- **The routing engine is VmsSingleton's module**, not VmsMap's: VmsMap writes the journal row and
  its outbox row in one transaction, and the router trusts `map-event-created` for the id only — it
  re-reads the event, the subscriptions and the arming. A run's progress, cooldowns and diagnostics
  live in the shared state store, so a second instance would degrade delivery but not duplicate it.
- **An analytics detection reaches the journal only while an enabled `analytics` subscription asks
  for one.** The detection stays in `ta_analytics` regardless; `map_event_at` and the publisher's
  sweep make a crash between the insert and the bus harmless. VmsMap's gate is evaluated when the
  detection is processed (≤30 s of staleness) and fails closed until it has loaded the
  subscriptions once.
- **Rights are rows on tree nodes**: `rights(object_id, subject, action)`, with `subject` a Keycloak
  role or user name and `action` from the open set `RightActions`. They inherit downwards; `admin`
  bypasses them and the single open/enforced switch decides what a node with no rows means. The
  actions are independent: `view_live` reads live state and `control` writes, one never implies the
  other, a space may carry either or both, and inheritance applies to each action separately. VmsMap
  computes the effective set (`GetEffectiveRights`) and also applies it to every multi-node read, so
  a node the caller may not see never leaves the service. web_srv's `RightsService` caches that set
  per user and drops it on `rights-version`; `[RequiresRight(...)]` replaces the old camera ACL
  attributes. VmsCfg keeps no permission tables. The event journal resolves the visible node set
  **before** the keyset page is cut — inside one repeatable-read snapshot with the page — and its
  `has_more` describes the visible journal, not the raw one, so a page is short only at the end.
  The tree's shape (`objects`, the parent/owner edges, the device anchors) is cached per process;
  an entry lives five seconds from the snapshot it was read in, so a node created or moved is
  picked up by the first journal request after those five seconds, while rights rows are read on
  every request, so a revocation is immediate. A cached shape is applied only as `Include`: a node
  it does not contain stays invisible until the next load.
- **`Watch`** is one server stream per client (`box`, `ids`, `values` in the request; a change of
  view is a new stream, because Dapr proxies server-streaming but not a bidirectional call). One
  poller per VmsMap process reads every watched set once a second and diffs by xmin; web_srv serves
  it as `api/map/live` SSE, and the browser fetches the changed nodes over `api/map/*`. A box scope
  also states its completeness: `set_box_truncated` (`{"truncated": true|false}`, no items) is sent
  on the first poll and whenever the answer changes, because the box read is capped at 10 000
  figures; an id scope lists its nodes explicitly and never sends it.

### The journal outlives its node

The journal belongs to the device id, not to the tree row that stands for it. `events.object_id`
and `alarms.object_id` carry no foreign key to `objects` (migration
`0003_events_outlive_objects`), so removing a node keeps its events and its **closed** alarms; the
canonical node id is deterministic, so recreating the same device id brings the node back and the
old rows join it again. Live state is not history: `object_states`, `alarm_states` and the **open**
alarms are deleted with the subtree, and the removal path deletes the open alarms explicitly, so
the partial unique index does not block the same `dedup_key` after a restore. A new generation of
the same device follows the same rule — its cursor, states and open alarms are cleared, its journal
and closed alarms stay. Device events carry `source_kind` and `source_id` in their properties, so a
row whose node is gone still names the device. The normal journal and alarm list walk the visible
tree, so those rows are read again only after the device is recreated with the same id; a dedicated
view of removed devices and the retention/purge policy are described in
[`37-device-history-retention.md`](../plans/archive/37-device-history-retention.md).

## Alarms on the map

An alarm here is what the rest of ta_vms already calls one: a retention episode in VmsFs, opened
and renewed by `RetainEvent` (VmsOnvif for a matched ONVIF event, VmsAnalyticsSingleton for an
analytics detection). Its `alarm_end_ts` is always set — the projected end every renewal pushes
forward — so an alarm is **running** while that is in the future, and there is no such thing as one
left open by a crash.

- A running alarm is a state on the camera's node, and the operator's feed reads it from VmsMap —
  `POST api/map/states/alarmed` with an empty list, which asks for every alarmed node the caller may
  see — every 15 s. A slow poll, not the live stream: an alarm is a state, and a state has to be
  right across replicas.
- Alarms that have already ended come from the journal instead: `api/map/events` over the last
  15 minutes (`RECENT_ALARM_MINUTES`), filtered to `alarm` events, polled every 60 s. The start of
  such an event may be older than the window — an alarm that ran for an hour and ended a minute ago
  — so the window is filtered by its end.
- Scoped by `ViewLive`: that a camera is alarming is part of its live state, like the boxes over its
  picture. Each alarm carries `archive` — whether the caller may also watch its recording.
- A running alarm puts a breathing red ring on the camera, wherever it is drawn (where it stands and
  its pictures alike); one that ended lately, a faint ring. It also lights every space it is drawn
  in **and every space those are nested in**: the outline of a building on the site map burns when
  a camera on any of its floors alarms, and the floor switcher and the breadcrumbs show a dot.
- The list beside the map starts with the alarms; picking one opens the space the camera is drawn
  in (this one if it is here, otherwise where it really stands) and selects it. The camera's panel
  then says since when and why, and offers the recording of the alarm beside the live picture.
- Accepting is offered wherever an alarm is met — the list's row, the node's panel (a camera shows
  its sensors' alarms too) and an alarm event's details — as the same labelled control, with the
  same explanation of a refusal.

### The operator's object context

The operator's workplace reads one object's area instead of the whole map, and the area is the
same for the alarm list, the states table and "accept the zone":

- **The area** is the node, its parent-only descendants, every device family (a camera with all its
  parts) of a device node or of a node a replica draws, and — when devices are asked for — the
  device families of the cameras whose **reference** replica stands inside it. The owner edge is
  not walked downwards: a replica is not a child, and counting it would list one device twice.
  `ContextScopeQuery` is that area as a parameterized SQL fragment, composed into the read rather
  than materialized into ids.
- **Rights run before the page is cut.** `GetAlarms` with `object_id` and `GetContextStates` apply
  the caller's visible set inside the query, before the keyset predicate and the limit, so a short
  page means the accessible part is short — never that hidden rows happened to come first.
  `has_more` and the cursor describe accessible rows; the cursor carries the last permitted row.
- **The states table is keyed by the canonical node.** A row is `COALESCE(owner_id, id)`, ordered by
  `(lower(name), id)`; the cursor carries the same normalized `lower(name)` the server returned in
  `next`, because comparing a raw name with a sorted lower name skips rows on mixed case. A row
  without a stored state is still listed — the table is an inventory.
- **Aggregates show only what the caller may reach.** An empty context table, an empty queue or the
  header's counter mean "no accessible data", not "nothing exists". The header counts the loaded,
  permitted open alarms and marks the count with `+` while another page exists; it never claims a
  total.
- **The context tabs do not hide on a container's right.** States and Alarms are part of the
  workplace for the node kinds that can carry them; if the caller may see only some children, the
  server answers with those and the empty state says that available data is empty.
