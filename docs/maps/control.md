# Control surface: the objects an operator acts on

> Part of [Maps & plans](../maps-and-plans.md): the model and where things live are there.

## Control surface

The operator's **Control** tab acts on **the selected object** and, when that object is a parent,
on the groups under it: the tree is the workplace's single selection, so a device answers with its
row from the control list, a container with its own guard, and an object with no handles says so.
The **Groups** section below that surface takes every descendant by type — Cameras, Sensors,
Relays — with one card per kind. A leaf has no group; a diagram of a device has none either,
because its parts stand under another node, not under the diagram.

The list itself stays server-side and is where the tab reads one object's row from:
`GET api/control/objects?spaceId=&kind=&kind=&deviceId=&pageSize=&afterName=&afterId=`, backed by
`MapService.ListControlObjects`. The administrator's placement palette reads a device's parts from
it, and a group card reads one page of its type. A space filter is the same scope the alarm list
and the rights check use: a camera is brought in by its reference placement, another device by any
geographic replica of it, so the list, the alarms and the rights of one space cannot disagree. A
row's `space_id`/`space_name` names the space it is listed through: a camera's reference placement
always, another device's picture standing in the queried space — or the selected picture when one
node is read directly. A row is the device itself or one of its parts, and each answers with what
its own action writes:

- **device** (`part_kind='device'`) — one row per device, of any kind. A camera's arming answers the
  same scheme as a sensor: its own mode in the map (`device_object_settings`, `inherit` by default),
  else the zone above its reference replica, else off. An operator's toggle
  (`PUT api/cameras/{id}/state`, `SetDeviceArming`) is an explicit command; who decides — the zone or
  the card — is the administrator's setting, and `inherit` hands the flag back to the zone. Another
  kind's row has no arming modes: only a camera has an armed flag to write.
- **digital input** — the effective arming of `EffectiveArmingResolver`, its configured mode and
  alarm flag, and the contact the camera reports (`SENSOR_OPEN`/`SENSOR_CLOSED` on the part node).
- **relay** — never armed: a relay is driven, not watched. Its action is its state
  (`POST api/DeviceIo/.../relay-outputs/{token}/state`), and its row shows what the camera reports
  (`RELAY_ACTIVE`/`RELAY_INACTIVE`).

**A container is guarded as a whole.** A space — or any node a camera's reference replica actually
stands through — has a row in `object_arming`, written by `SetNodeArming`
(`PUT api/control/objects/{id}/arming`, modes `armed`/`disarmed`/`inherit`). The row is the node's
own decision (`armed` boolean); `inherit` is its absence. It is the map's typed state, not one of an
object's free-form properties: a property was editable on the object's form, without the journal
entry and the alarm re-check an arming change owes, which is why the table replaced it. The zone is **not**
written onto the sensors: each one resolves it, and an alarm names the zone that settled its device
(`armingSourceObjectId`). A container nothing stands through — a diagram of a camera's parts, a
decorative figure, the server node — is not armable, because a property there would be read by
nobody. Arming a container writes the row, the journal entry (`arming`, with the operator) and
an outbox row in one transaction; the outbox row is what makes `SensorAlarmService` re-check the
sensors already in their trigger position, so a crash between the commit and the re-check loses
nothing. Disarming closes no alarm — only the condition leaving does.

**An explicit off inside an armed zone is a bypass.** A device or container whose own row is
`disarmed` while the nearest explicit row above it is `armed` is reported as `bypassed`: it is not
simply off, it is excluded from a zone that still guards the rest. The answer does not change
`armed` — the node's own row settled that — and `source_object_id` names the zone it is excluded
from, so its open alarms stay in that zone's group and the zone's "Acknowledge all" keeps reaching
it. The flag is derived on every read; a zone going on or off guard changes it with no write to the
node.

A bypass may carry a deadline (`bypass_until`, with the own mode to restore at it). The sweep in
VmsMap restores that mode when the deadline passes and journals the automatic action as `system`;
a contact still closed raises an alarm at that moment, which is the safety net against a forgotten
exclusion. Extending a deadline keeps the original intent: an armed room goes back to `armed`, a
node that followed its zone to `inherit`. The deadline lives on the same row as the decision, so an
explicit mode change cancels it. The action is ordinary `control`; there is no separate right, and
the journal is the existing `arming` entry with the deadline and `expired` in its extra properties.

The exclusion is set on the node the operator works with. Setting a floor or a zone excludes every
device under it that still inherits; a device with an explicit mode keeps it. Nothing is written
onto the sensors.

**The effective flag is written back to VmsCfg.** `camera_states.armed` is read by services that
cannot see the map — VmsOnvif's ONVIF retention gate and web_srv's live state — so the map writes
the value the camera's mode or its zone implies: on a zone's change, when the camera's reference
replica moves or goes, when a node is moved in the tree, when the camera's own state or settings
change, and in a sweep at startup over the zones that are set. The map is the only writer and it
writes for an explicit mode as well as an inherited one; the write happens only when the value
differs (`UPDATE … WHERE armed IS DISTINCT FROM …`), so the event a write announces cannot feed
itself. Every write is read back and derived again before the call returns, and a writer that
changes the tree inside a transaction derives the flags after its commit — so a placement move or
a zone change that lands between the read and the write cannot leave a stale flag standing until
the next trigger.

**The settings live on the node.** `device_object_settings` (VmsMap) holds the arming mode of every
camera and input node and, for a digital input, `trigger_on`/`alarm_enabled`. VmsCfg keeps only the
camera's effective `armed` flag in `camera_states` and each configured part's display name in
`device_settings`; the legacy `camera_states.arm_mode` and the behaviour columns of `device_settings`
were removed in release D2 after the one-time import into the map. An administrator edits them
through one card, the same for a camera and
an input (`Inherit / Armed / Disarmed`, plus the alarm rule for an input), shown wherever the object
is selected — Admin → Nodes and the admin map's inspector (a camera or a part as its picture,
resolved through its owner). The camera's page is about the hardware: its Main tab points there,
and its Devices tab keeps the alarm rule beside the contact's polarity, because that is what the
rule is about. The operator's actions offer the same three modes: an explicit on or off is the
operator's own decision and outranks the zone the device stands in, and `inherit` is how that
override is taken back.

**One arming scheme.** `EffectiveArmingResolver` answers what a sensor resolves to, and where the
answer came from: the part's own `arm_mode` (`armed`/`disarmed` → `explicit`), otherwise the nearest
`object_arming` row above the camera's **reference replica** (`space`), otherwise the camera's own
effective flag (`camera`). For a camera the walk ends at its own mode → zone → off: its flag is
what the walk produces, so reading it back as an input would turn the derivation into a loop.
`inherit` is a command like the other two — whoever sets an explicit mode can hand the node back
to its container.
For a container itself the walk starts at its own node (`explicit` / `inherited` / `none`), which is
what the browser paints differently: green for armed here, purple for armed through an ancestor,
grey for not armed. The scheme is the same for one card and for a page of the panel — the page
resolves in one pass, with the settings and the camera flags read in bulk.

**The list is server-side.** It is the tree's own read, not a browser enumeration:

- `space_id` covers the space **and everything under it**, which is the set the space's own `armed`
  property reaches; an empty id asks for everything the caller may see. A zone will arrive as a
  polygon in the same request, not as a second list.
- `kind` is repeated: it narrows to the kinds named — `device`, `digital_input`, `relay`, or any
  part kind a registry declares — and no kind asks for every kind. `device_id` answers one device's
  objects wherever
  they stand — the administrator's placement palette asks this way.
- Each row is addressed by `source_kind`/`source_id`/`part_kind`/`part_token`, never by a
  camera-shaped id: a fire panel and its zones are in the same list under their own kind.
- Rows are filtered before the page is cut: a camera by the caller's `view_live`, another device by
  its `view` on the canonical node. `can_control` says whether an action may be used, and the two
  are independent: a role may be allowed to act on a device without being allowed to watch it. The page is a keyset one — ordered by the object's
  name, `has_more` plus a cursor, no total — because rights can hide rows and an offset would shift
  the list every time somebody arms something.
- A camera with no reference placement stands nowhere: a space filter leaves it out, the
  unfiltered list still shows it.
- No write path is added. The actions are the commands that already write — the camera flag, the
  sensor's `SetDeviceArming`, the relay's state.

**The tab is the selected object's surface, and its groups' parent.** The operator's navigation
has no Control page of its own: the tree selects a camera, a sensor, a relay or a space, and the
Control tab fetches that node's row (`GET api/control/objects/{objectId}`) and offers its action —
the guard for a camera or a sensor, the relay's own actions, the container's own guard for a space.
A node with no row and no arming says it has no controls rather than offering an empty list. When
the selection is a parent, the Groups section below the object's own surface shows what stands
under it; a card is a slice of the parent, not a second list of what to select.
`/operator/control` is a redirect into the tab, kept because it is a deep link; a `scope` parameter
has no meaning there and is dropped.

**Row capabilities drive both surfaces.** A control row carries `capabilities`: `arming_modes`
(the modes the object accepts; empty for a relay, which is switched rather than guarded) and
`relay_output` (the part is a relay output). They come from `ArmingPolicy.ForPart`, the same policy
`SetNodeArming` validates every write with, so the row, the object's own actions and the write
cannot disagree; adding a controllable kind is declaring capabilities, not teaching each surface a
new kind. Capability is not availability: `configured` says whether the part is configured in
VmsCfg and `can_control` says whether the caller may act. A sensor with no settings row still
declares all three modes and is shown as unavailable, not as incapable. The object's own surface
reads the same fields — the guard actions exist when `arming_modes` is non-empty, the relay
actions when `relay_output` is true. One operation table renders all three surfaces: an object's
own, a container's and a group card's, so the same action is the same button everywhere.

**Group control is the intersection of capabilities.** A card is one kind of the parent's
descendants (the same `space_id` subtree the list walks), or a camera's own parts when the parent
is a camera. It offers only the operations every row of the page declares: a row without `inherit`
removes "inherit" from the whole group, while an unconfigured sensor removes nothing.
Actions are explicit buttons, not a tri-state checkbox, and every row is written on its own — one
refusal does not cancel the others, and the answer reports applied and unchanged rows with each
reason (`can_control`, an unconfigured part, or the server's own rejection). A bypass is `disarmed`
with a deadline, so it runs off the same `disarmed` capability rather than a fourth mode.

A card reads a page at a time (`GROUP_PAGE_SIZE`, 50) and acts on that page only. Its caption says
how far the action reaches — "all" only for a whole, unpaginated group, "the N shown" for a
paginated one (the last page included), and "M of N" when some rows are unavailable. The visible
page is re-read every few seconds and at once after an action; nothing past it is fetched
automatically. The tree's checkboxes belong to the States tab alone: checking adds a row to the
states table, and the other tabs do not read the set.

**One object by any of its nodes.** `GET api/control/objects/{objectId}` answers the same row for a
canonical node or a replica of it, resolving the replica through `objects.owner_id`. The operator
map's inspector uses it, so selecting a camera, a sensor or a relay — a picture, a diagram region,
or the node itself — offers the same actions as the panel does. A container takes the same section
with its own guard instead of a row. A node the caller may not see answers not-found, exactly as if
it did not exist.

**A list re-reads its pages every few seconds.** A change the list did not make — another
operator, a rule — appears without an action, so a group view never shows a stale control.

**A relay command is a wish until the camera confirms it.** ONVIF has no getter for a relay's state
and a camera may report the change only when its event subscription next delivers one, a minute on
some devices. VmsOnvif therefore keeps the commanded value apart from the camera's report and shows
the wish until the camera says the same state; a report repeating an older value while the wish
stands is not a transition and does not turn the switch back. The wish is repeated until the camera
confirms it, and dropped after its lifetime (a monostable relay's `delayMs` plus a margin, otherwise
20 s) with the camera's own report back on screen and a warning in the log. The card and the ONVIF
settings pages mark a value that is still a wish; the Control list does not — VmsMap knows nothing
of the wish and shows the value the command produced.

**The tree reads a part's state, it does not drive it.** A part's row in the operator map's tree and
in Admin → Nodes carries a state dot from the same `states` the Control panel reads, and no switch:
one place drives a relay, and a second switch would be a second path that could disagree with the
first. The dot is amber when the device no longer reports the part (`present=false`), even though
the row has no contact state left; that is read from the node too, and the fault is settled in the
alarm list, not from here. Admin → Nodes follows the map's watch stream, so a relay switched in the
panel changes there without reopening the row.

**The card keeps its switch.** The camera card's Device I/O overlay arms a sensor on a line of its
own, under the caption "Guard", beside the effective state — not on the token line beside the live
0/1, where it read as changing what the sensor says. Arming from the monitor is ordinary operator
work; the panel is where a whole space is worked through.

## Device commands

A manifest-driven kind declares commands, and the universal device card on Admin → Devices renders
one button per command from the descriptor's typed parameters. The command is executed through
web_srv → VmsMap → adapter; nothing about it is camera-specific.

- **Rights and checks.** `POST api/devices/{id}/commands/{commandId}` is authenticated; VmsMap
  requires `control` on the device's canonical node (geo replicas included). Before the adapter is
  reached it also requires the device to exist and be enabled, its canonical node to exist, the
  command to be declared by the descriptor, and a fresh route. A disabled device, a missing node or
  an ambiguous assignment is `FAILED_PRECONDITION` (409); no live instance, or a stale one, is
  `UNAVAILABLE` (503). A refusal before the adapter is only logged — no journal entry is written
  for a caller who never had the right.
- **request_id.** Every attempt carries one. web_srv generates it when the caller omits it and
  VmsMap refuses an empty one. The adapter deduplicates by `(device_id, request_id)` for at least
  five minutes and returns the stored result, so a retry after a timeout, a 503 or a lost response
  does not perform the action twice — this is a contract an adapter must implement before it
  declares commands. The browser keeps the id across an unresolved attempt only while that window
  is open and the parameters are unchanged; changing a parameter starts a different request with a
  new id. Once the window has expired the adapter may have forgotten the attempt, so a repeat is a
  new command too, and a definite result likewise starts one. A non-idempotent command asks before
  any repeat that gets a new id — after a definite result, a parameter change or an expired
  window — because none of them can be deduplicated.
- **Timeouts** are 300 < 305 < 320: the descriptor allows at most 300 s (0 means the 10 s default),
  the Dapr call gets five more, and the web_srv → VmsMap deadline is 320 s, so a timeout arrives as
  a status rather than a cut connection.
- **Journal.** Each attempt that reached the adapter is a `device_command` event on the canonical
  node: `param0` is the command, `param1` is `accepted`/`rejected`/`error`/`timeout`, and the
  properties carry the user, the device id, the request id and the result. The journal and closed
  alarms outlive the node, so the attempts stay visible after the device is removed and restored
  with the same id (see [states-and-alarms.md](states-and-alarms.md#the-journal-outlives-its-node)).
