# Demo configuration

> Part of [Maps & plans](../maps-and-plans.md): the model and where things live are there.

## Demo configuration

An empty installation shows an empty map. An optional demo world, `umd-datacenter` ("UMD Data
Center"), fills it with a fictional data centre so the product can be looked at — and checked
without a browser — right after an install.

**What it contains.** A map named `map1` over the real campus of the University of
Maryland; the first floor of **Biomolecular Sciences** as a plan — named `plan1`, its footprint
the building's own 19-corner outline, the one OnvifSim builds its prism from, with the doorway cut in
its north wall. The floor is the room: no plan of a room is nested in it, and the hall pair stands on
its plan directly. What stands in the room is drawn as two diagrams: `diag1`, a schematic of
the floor with its four racks in regions of its type, each opening on its own canvas — four racks,
every slot of every rack filled with a switch and every switch carrying its eight ports — and
`diag2`, the shared board described below. The third
port of the first switch of the first rack is `CONNECTED`: the demo writes no
synthetic alarm, so its map starts calm. The five
OnvifSim cameras — `sim-master`, `sim-master2`, `sim-ptz`, `sim-ptz2` and `sim-vehicle` — are placed
where the world wants them; a camera the deployment does not have yet is skipped and reported, and
reinstalling once it is provisioned places it. They form two master/slave pairs, both on the same
walking person: `sim-master` → `sim-ptz`, whose master stands south of the hall on the line the
person walks out by and holds the hall and the doorway in one lens; and `sim-master2` → `sim-ptz2`
out in the parking lot, whose master, on a pole north-west of the doorway, looks back along the line
and reports the person's boxes, and whose slave stands on a pole of its own between that doorway and
the master: it holds the doorway at one side of its picture and the lot the person turns into at the
other. The car still drives the block's real ring (Regents, Paint Branch and Technology Drive), but
neither master is close enough to it to detect it. `sim-vehicle` is flagged `geo_from_device`: the
place given here is only where it starts, and the map follows the position the camera reports from
then on.

**The shared board.** `diag2` is one canvas with two bays, and the two hall cameras' rear panels
stand in them side by side: the master's in `left`, the slave's in `right`. Each is a
**representation** of that camera's canonical diagram — the same content in a second place — so
closing `peer` on the master lights its socket on the board, and a part configured later appears in
both places at once. The type `Cam diagrams` draws the board and its two bays; a bay is a place, not
a slot, so it carries no part binding of its own. The seeder shows the panels through the same
device-diagram service the camera's button in Admin → Maps calls: the master's canonical diagram is
the one under its picture, and the slave has no other, so the board is where it is made. The blank
diagram `spare` on the same board is nobody's: the acceptance run binds it to a camera, watches the
configured part arrive as a replica, unbinds it and checks the drawing stays — with its type, its
place and no replica — which is the whole of the bind/unbind contract in one pass.

**The camera's own diagram.** The same floor carries the indoor master's device diagram: the
`Camera rear panel` template — the camera's body, lens and cable, and the terminal block its parts
are wired to — with the relay and input replicas in its five regions. `DemoSeeder` asks the
device-diagram service for it, exactly as the
administrator's button in Admin → Maps does, so the demo ships the service's own object, kept under
the camera's picture (the map offers a link into it beside the selected camera) under the name of
the device and its template. Its marker is a thumbnail
of that same picture. Removing the demo removes it with the world and the next install makes it
again.

**A part on the map.** The map carries one replica the world places itself: the indoor master's
fourth relay, `relay4 rep1`. It closes the same sensor `relay3` does in the simulator, so either of
them raises what the input raises, and it stands on the map rather than in the camera's diagram
because that is where an operator switches it — the inspector resolves the picture to the relay and
offers the switch, as the Control panel does. The demo grants `control` to the `user` role on the
floor (`space/building`) — a deliberate narrowing of the write scope to the building's devices, not
the yard's; an ancestor grant on the map would reach them too, through the space a device's
reference replica stands in.

**The world is code.** `dotnet/core/VmsMap/Demo/DemoWorlds.cs` builds it from loops and constants;
`DemoWorld.cs` is the description (spaces, types and their regions, nodes, levels, camera
placements, states, rights) and `DemoSeeder.cs` applies it through the ordinary services. The
pictures ship with the code, so an install never depends on a file on the instance's disk: the floor
plan, the diagram backgrounds — the switch, the rack, the floor layout, the telemetry panel — and
the port's icon are SVG drawn by `Demo/DemoArt.cs` from the same
functions that lay the type's regions out. A socket and the region a port fills are therefore one
rectangle by construction, and a region keeps the aspect of the diagram it holds: the switch drawn in
a rack slot and the rack drawn in the floor diagram are not stretched. There is no import/export
format for maps, and the demo does not add one.

**The registry.** `demo_config` and `demo_object` (`Grpc/migrations/0000_init.sql`) record the
logical key of every row the world created — `space/building`, `object/floor-layout`,
`object/rack-a-01`, `type/rack`, `file/rack-background`, `level/rack`, `camera/sim-master` — and the
id it was created with. A
space's id is assigned by the server, so the registry is the only way to find it again. An install
upserts everything the world names under the recorded id and deletes the recorded rows the world no
longer names; a removal deletes them all, values included. **Rows the demo did not write are never
named by the registry and are never touched**: a user's own node beside the world survives both an
install and a removal.

**Installing.** Either `DEMO_CONFIG=umd-datacenter` (VmsMap installs the map, VmsCfg the cameras and
the video wall, at startup) or the button at the foot of Administration → Deployment (`POST
api/map/admin/demo/install` and
`.../remove`, `GET api/map/admin/demo`, administrators only), which calls both services and merges
their reports. Both paths use the same seeder, so they are interchangeable; installing twice is
idempotent. With `DEMO_CONFIG` unset — the dev bench started by `scripts/dev-up.sh --no-demo` — the
button is the only path, which is what the GUI parity run needs: the world it builds must not share
a database with the seeded one. The whole install is one transaction under `pg_advisory_xact_lock`,
so two replicas starting with the flag cannot each write half a world.

**Built by hand.** The demo is also the statement that every configuration primitive it seeds can be
assembled by an administrator: `tests/demo/gui/build_world.cjs` builds one instance of each through
the browser, and the result is compared with the demo's own inventory, read back through the API and
exercised on the simulator. How to run it, what it covers and the traps it documents:
[`tests/demo/gui/README.md`](../../tests/demo/gui/README.md).

**The demo ships calibrated.** An install also writes what the bench used to prepare: the five
OnvifSim cameras (VmsCfg, at `DEMO_ONVIFSIM_HOST`, pinned to `OWN_SERVER_ID`), the ten landmarks of
the two pairs on the floor and on the map (VmsMap), each master's ground marks and each slave's PTZ
observations — projected once from the simulator's own world and pinned with it — and the two
`method = geo` bindings with their `person` policies (VmsCfg). Without `DEMO_ONVIFSIM_HOST` the
cameras, and with them the calibration, are skipped and the report names them; the world itself
still installs. The bench (`tests/onvifsim`) is therefore a check rather than a preparation:
`provision`, `calibrate` and `bind` remain for a world of the bench's own, and `check_demo.py`
compares what is installed with the world's projection.

A diagram that stands on a plan is an ordinary point figure, not geometry of its own: in Admin →
Maps, selecting it shows a draggable handle, and "+ diagram" in the node list arms the map so the
next click places a new one where the administrator clicks rather than at the centre of the view.
The floor's diagram is such a node; its icon on the floor is its `visual.image`.

**Plan pictures and free figures.** A plan's picture is uploaded in Admin → Maps and stored as PNG,
JPEG or WebP; an SVG is accepted too and rasterized in the browser before it is sent, so the server
never serves markup. The plan editor also draws free text labels and pictures of their own beside
the point, line and polygon tools — a picture is a `visual.image` on a point figure, a label is its
`visual.text`.

**The video wall** belongs to VmsCfg: a wall named `UMD DC`, layout `3x3`, showing the five demo
cameras the deployment has — a row per master/slave pair, the hall's first and the yard's second, and
the camera on the car alone on the last row. It is installed and removed with the world, and a camera
that does not exist yet is simply absent from it. The two halves are independent: the wall is built from cameras, so when
VmsCfg is unreachable the map's world is still installed and the report says what the wall failed
on, rather than failing the whole install.

**Rights.** A fresh installation starts with rights enforced (see the migration that creates the
switch); the world grants the realm role `user` `view` and `view_live` on its map and `control` on
the floor, so an operator sees the world without an administrator granting anything by hand.
`view_live` is the read — the Control list's rows and the wall's cells — and `control` the write
(arming, relays); neither implies the other, and the floor grant is kept narrower than the map on
purpose. With the floor selected the Control list shows the building's devices (`sim-master`,
`sim-ptz` and their parts); with the map or All selected it shows all five demo cameras, and the
wall shows all five in its slots. `admin` bypasses rights in any case.
