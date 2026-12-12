"""Drive the SME BACnetSim fire panel and check what VmsMap makes of it.

The simulator is driven over its HTTP API; the adapter reads only BACnet/IP. The checks read the
map back through the gateway (web_srv.Server REST), so every scenario proves the same path the
browser uses. Requires the bench stack from README.md: bacnetsim, postgres, rabbitmq, VmsBacnet,
VmsMap, VmsCfg and web-vms. The panel is a device in VmsCfg, provisioned here through
`POST /api/devices`; the adapter discovers it without a restart.

Run from the repository root:

    python3 tests/fire-panel/fire_panel_bench.py state
    python3 tests/fire-panel/fire_panel_bench.py alarm
    python3 tests/fire-panel/fire_panel_bench.py all
"""

import argparse
import contextlib
import os
import sys
import time
import uuid

import bacnet
import panel
import simapi
import vmsapi

STATES = ("quiet", "pre-alarm", "alarm", "fault")

# The adapter's own interval, so a scenario waits as long as the product needs and no longer.
POLL = int(os.environ.get("BACNET_POLL_INTERVAL_SECONDS", "10"))

FIRE_ALARM = "FIRE_ALARM"
FIRE_PREALARM = "FIRE_PREALARM"
FIRE_FAULT = "FIRE_FAULT"
OFFLINE = "OFFLINE"
DISABLED = "DISABLED"
NORM = "NORM"
CONNECTED = "CONNECTED"

SMOKE = "Smoke-101"
ZONE_101 = "1"


# ── Simulator side ─────────────────────────────────────────────────────────────

def show_state():
    objects = simapi.life_safety_objects()
    for key in sorted(objects):
        item = objects[key]
        print(f"{key}\t{item['name']}\tvalue={item['value']}\ttracking={item['tracking']}")


def show_zones():
    for instance, (name, value) in sorted(bacnet.read_zones().items()):
        print(f"life-safety-zone:{instance}\t{name}\tpresent={value}")


def set_point(name, value):
    if name not in panel.POINT_INSTANCES:
        raise SystemExit(f"unknown point {name!r}; known: {', '.join(panel.POINT_INSTANCES)}")
    if value not in STATES:
        raise SystemExit(f"unknown state {value!r}; known: {', '.join(STATES)}")
    simapi.set_life_safety(panel.point_key(name), value)
    print(f"{name} -> {value}")


def reset_panel():
    """Return every point to quiet, then unlatch the points and their zones.

    The simulator latches Present_Value: tracking follows the configuration/UI value, while
    Present_Value stays until a LifeSafetyOperation reset. A zone's tracking follows its members'
    Present_Value, so the points are reset before the zones.
    """
    for zone in panel.ZONES:
        for member in zone.members:
            simapi.set_life_safety(panel.point_key(member), "quiet")
    point_specs = [
        panel.object_spec("lsp", instance) for instance in sorted(set(panel.POINT_INSTANCES.values()))
    ]
    zone_specs = [panel.object_spec("lsz", int(zone.token)) for zone in panel.ZONES]
    bacnet.reset(*point_specs, *zone_specs)
    print("reset: all points and zones quiet")


# ── Checks ─────────────────────────────────────────────────────────────────────

def require(condition, message):
    if not condition:
        raise SystemExit(f"FAIL: {message}")
    print(f"ok: {message}")


def wait_until(what, check, timeout=None, interval=1.0):
    """Polls `check` until it is true; the timeout is in polls, not a magic number."""
    timeout = timeout or max(60, 3 * POLL + 30)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        answer = check()
        if answer:
            return answer
        time.sleep(interval)
    raise SystemExit(f"FAIL: timed out after {timeout:.0f}s waiting for {what}")


class Bench:
    """The panel device in VmsCfg, its map nodes and the REST gateway."""

    def __init__(self):
        self.vms = vmsapi.Vms().login()
        wait_until(
            "VmsCfg to announce fire_panel/bacnet",
            lambda: any(kind.get("kind") == panel.KIND
                        and kind.get("integration") == panel.INTEGRATION
                        for kind in self.vms.device_kinds()))
        self.panel = None
        self.device = None
        self.zones = {}
        self.ensure_panel()

    def _configured_device(self):
        answer = self.vms.devices(kind=panel.KIND, integration=panel.INTEGRATION)
        for device in answer.get("devices") or []:
            if device.get("name") == panel.DEVICE_NAME:
                return device
        return None

    def _marker_for(self, name, device_id):
        """The node of this device — not a marker left by the pre-D3 bacnet slice.

        The source kind is part of the check: the old slice's UUIDv5 id is the same device id, so
        an id match alone could resolve the stale node.
        """
        for marker in self.vms.search(name, limit=50):
            if marker.get("name") == name \
                    and marker.get("deviceId") == device_id \
                    and marker.get("sourceKind") == panel.KIND:
                return marker
        return None

    def ensure_panel(self):
        """Provision the panel in VmsCfg when it is absent, then resolve its map nodes.

        The adapter reads the registry, so a device created while it runs is polled without a
        restart.
        """
        device = self._configured_device()
        if device is None:
            device = self.vms.create_device(
                panel.KIND, panel.INTEGRATION, panel.DEVICE_NAME, panel.device_fields())
            print(f"provisioned {panel.DEVICE_NAME} as device {device['id']}")

        device_id = device["id"]
        marker = wait_until(
            f"the map to know {panel.DEVICE_NAME} (device {device_id})",
            lambda: self._marker_for(panel.DEVICE_NAME, device_id))
        self.panel = marker["id"]
        self.device = device_id

        self.zones = {}
        for zone in panel.ZONES:
            found = wait_until(
                f"the map to know {zone.name}",
                lambda z=zone: self._marker_for(z.name, device_id))
            self.zones[zone.token] = found["id"]

        return device

    def states(self, object_id):
        return self.vms.states([object_id]).get(object_id, set())

    def zone_states(self, token):
        return self.states(self.zones[token])

    def panel_states(self):
        return self.states(self.panel)

    def alarms(self, zone_id=None):
        return [
            alarm for alarm in self.vms.alarms()
            if alarm.get("source") == "fire"
            and (zone_id is None or alarm.get("objectId") == zone_id)
        ]

    def active_fire(self, zone_id):
        """The critical fire alarm, not the pre-alarm or fault rows on the same zone."""
        for alarm in self.alarms(zone_id):
            if alarm.get("dedupKey", "").startswith("fire:alarm:") \
                    and alarm.get("status") in ("active", "acknowledged"):
                return alarm
        return None


def close_returned(bench, zone_id=None):
    """Operator closes every returned fire alarm; the panel's own reset never closes a row."""
    for alarm in bench.alarms(zone_id):
        if alarm.get("status") == "returned":
            bench.vms.close_alarm(alarm["id"], "false_alarm", "bench reset")


@contextlib.contextmanager
def space(bench, purpose):
    created = bench.vms.create_space(f"bench {purpose} {uuid.uuid4().hex[:8]}")
    try:
        yield created["id"]
    finally:
        try:
            bench.vms.delete_space(created["id"])
        except vmsapi.VmsError as error:
            print(f"warning: could not remove the bench space: {error}", file=sys.stderr)


def expect_zone(bench, token, state, timeout=None):
    zone = next(z for z in panel.ZONES if z.token == token)
    return wait_until(
        f"zone {zone.name} to report {state}",
        lambda: state in bench.zone_states(token), timeout)


def quiet_start(bench):
    """A scenario starts from a panel that reports nothing and has no open fire rows."""
    reset_panel()
    for zone in panel.ZONES:
        expect_zone(bench, zone.token, NORM)
    close_returned(bench)
    require(not bench.alarms(), "no fire alarm is open before the scenario")


# ── Integration availability ──────────────────────────────────────────────────

def integration_row(bench):
    for row in bench.vms.integrations():
        if row.get("id") == panel.INTEGRATION:
            return row
    return None


def wait_integration(bench, available, what, timeout=None):
    """Waits for the public availability, never for the internal stale constant."""
    timeout = timeout or max(150, 6 * POLL + 90)

    def check():
        row = integration_row(bench)
        if available:
            return bool(row and row.get("available")
                        and int(row.get("availableInstances") or 0) >= 1)
        return not row or (not row.get("available")
                           and int(row.get("availableInstances") or 0) == 0)

    return wait_until(what, check, timeout)


def health_status(bench):
    try:
        return bench.vms.integration_health(panel.INTEGRATION).get("status") or "unknown"
    except vmsapi.VmsError:
        return "unknown"


def wait_health(bench, status, what, timeout=None):
    timeout = timeout or max(120, 4 * POLL + 60)
    return wait_until(what, lambda: health_status(bench) == status, timeout)


# ── Scenarios ──────────────────────────────────────────────────────────────────

def scenario_provision(bench):
    """The API creates the panel; the running adapter starts polling it without a restart."""
    existing = bench._configured_device()
    if existing is not None:
        bench.vms.delete_device(existing["id"])
        wait_until(
            "the panel node to disappear",
            lambda: bench._marker_for(panel.DEVICE_NAME, existing["id"]) is None,
            timeout=max(30, 3 * POLL + 30))
        require(bench._configured_device() is None, "the panel is gone from the registry")

    device = bench.ensure_panel()
    require(bool(bench.panel), f"the panel node exists ({bench.panel})")
    require(len(bench.zones) == len(panel.ZONES),
            f"all {len(panel.ZONES)} zones exist as parts")
    require(device.get("kind") == panel.KIND, "the device is a fire_panel")
    require(device.get("integration") == panel.INTEGRATION,
            "the device is served by the bacnet integration")
    node = bench._marker_for(panel.DEVICE_NAME, device["id"])
    require(node.get("nodeKind") == "device", "the panel node kind is device")
    require(node.get("sourceKind") == "fire_panel",
            "the panel source kind is fire_panel")
    require(CONNECTED in bench.panel_states(), "the panel reports CONNECTED")


def scenario_alarm(bench):
    quiet_start(bench)
    simapi.set_life_safety(panel.point_key(SMOKE), "alarm")

    expect_zone(bench, ZONE_101, FIRE_ALARM)
    require(FIRE_ALARM not in bench.panel_states(),
            "the panel is not itself in FIRE_ALARM: the zone is")

    alarm = bench.active_fire(bench.zones[ZONE_101])
    require(alarm is not None, "an open fire alarm exists on the zone")
    require(alarm["severity"] == "critical", "the fire alarm is critical")
    require(alarm.get("deviceId") == bench.device,
            "the alarm names the panel as its device")
    require(alarm["dedupKey"].startswith("fire:alarm:"),
            "the alarm is the alarm key, not pre-alarm or fault")

    with space(bench, "alarm") as space_id:
        replica = bench.vms.create_replica(bench.panel, space_id)["id"]
        bench.vms.put_point(replica, space_id, "panel picture")

        require(bench.vms.alarmed([replica])[replica]["children"] >= 1,
                "the picture carries the zone's alarm as its own children")
        require(bench.vms.alarmed([space_id])[space_id]["children"] >= 1,
                "the space counts the alarmed picture")

    # The panel is the latch: VmsMap only records that the condition went away.
    reset_panel()
    expect_zone(bench, ZONE_101, NORM)
    returned = bench.alarms(bench.zones[ZONE_101])
    require(len(returned) == 1, "the same alarm row remains after the reset")
    require(returned[0]["status"] == "returned", "the alarm is returned, not closed")
    require(not returned[0].get("closedAt"), "the returned alarm has no closed_at")
    close_returned(bench, bench.zones[ZONE_101])


def scenario_prealarm(bench):
    quiet_start(bench)
    simapi.set_life_safety(panel.point_key(SMOKE), "pre-alarm")

    expect_zone(bench, ZONE_101, FIRE_PREALARM)
    alarm = bench.alarms(bench.zones[ZONE_101])
    require(len(alarm) == 1 and alarm[0]["severity"] == "warning",
            "the pre-alarm is a warning row")
    require(alarm[0]["dedupKey"].startswith("fire:prealarm:"),
            "the pre-alarm has its own key")
    require(bench.active_fire(bench.zones[ZONE_101]) is None,
            "a pre-alarm is not a critical fire alarm")
    require(not bench.vms.alarmed([bench.panel]).get(bench.panel, {}).get("children"),
            "a pre-alarm does not aggregate to the panel")

    reset_panel()
    expect_zone(bench, ZONE_101, NORM)
    close_returned(bench, bench.zones[ZONE_101])


def scenario_fault(bench):
    quiet_start(bench)
    simapi.set_life_safety(panel.point_key(SMOKE), "fault")

    expect_zone(bench, ZONE_101, FIRE_FAULT)
    require(FIRE_ALARM not in bench.zone_states(ZONE_101),
            "the panel's fault report is not a fire alarm")
    alarm = bench.alarms(bench.zones[ZONE_101])
    require(len(alarm) == 1 and alarm[0]["dedupKey"].startswith("fire:fault:"),
            "the fault is reported under the fault key")
    require(alarm[0]["severity"] == "warning", "the fire fault is a warning")
    # The map's own source='fault' (a part that stops reporting) is a different row; this one is
    # the panel saying a zone is faulty and must not be mistaken for it.
    require(not any(a["source"] == "fault" for a in bench.alarms(bench.zones[ZONE_101])),
            "the panel's fault is source fire, not the map's own fault")

    reset_panel()
    expect_zone(bench, ZONE_101, NORM)
    close_returned(bench, bench.zones[ZONE_101])


def scenario_point(bench):
    """A picture placed after the alarm must show it without waiting for a state change."""
    quiet_start(bench)
    simapi.set_life_safety(panel.point_key(SMOKE), "alarm")
    expect_zone(bench, ZONE_101, FIRE_ALARM)

    with space(bench, "point") as space_id:
        replica = bench.vms.create_replica(bench.panel, space_id)["id"]
        before = bench.vms.alarmed([space_id]).get(space_id)
        require(not before or before["children"] == 0,
                "a diagram picture without geometry does not alarm its space")

        bench.vms.put_point(replica, space_id, "late panel picture")
        after = bench.vms.alarmed([space_id])[space_id]
        require(after["children"] >= 1,
                "the point placed after the fire carries it at once")

    reset_panel()
    expect_zone(bench, ZONE_101, NORM)
    close_returned(bench, bench.zones[ZONE_101])


def scenario_rights(bench):
    """A right on one space reaches the panel through that space's picture, and only through it."""
    quiet_start(bench)
    subject = f"bench-{uuid.uuid4().hex[:8]}"
    other = f"bench-{uuid.uuid4().hex[:8]}"

    with space(bench, "rights") as granted, space(bench, "diagram") as diagram:
        picture = bench.vms.create_replica(bench.panel, granted)["id"]
        bench.vms.put_point(picture, granted, "panel picture")

        # A picture with no geometry is not a place the device stands in, so it grants nothing.
        bench.vms.create_replica(bench.panel, diagram)

        bench.vms.put_rights([
            {"objectId": granted, "subject": subject, "action": "view"},
            {"objectId": diagram, "subject": other, "action": "view"},
        ])

        effective = bench.vms.effective(subject)
        for name, object_id in (
            ("the panel", bench.panel),
            ("Zone-101", bench.zones[ZONE_101]),
            ("Zone-102", bench.zones["2"]),
            ("the picture", picture),
            ("the space", granted),
        ):
            require("view" in effective.get(object_id, set()),
                    f"a view right on the space reaches {name}")

        without = bench.vms.effective(other)
        require("view" in without.get(diagram, set()),
                "the other subject sees the space it was granted")
        require(bench.panel not in without,
                "a diagram picture without geometry grants no access to the panel")


def scenario_outage(bench):
    """Losing the connection is a panel state; it is neither a fault nor a cleared alarm."""
    quiet_start(bench)
    simapi.set_life_safety(panel.point_key(SMOKE), "alarm")
    expect_zone(bench, ZONE_101, FIRE_ALARM)
    alarm = bench.active_fire(bench.zones[ZONE_101])
    require(alarm is not None, "the fire alarm is open before the outage")

    simapi.set_dcc("disable")
    try:
        wait_until(
            "the panel to report OFFLINE",
            lambda: OFFLINE in bench.panel_states(),
            timeout=4 * POLL + 90)
        require(CONNECTED not in bench.panel_states(),
                "an offline panel is not connected")
        require(FIRE_ALARM in bench.zone_states(ZONE_101),
                "the zone keeps its fire state while the panel is unreachable")
        still = bench.active_fire(bench.zones[ZONE_101])
        require(still is not None, "the fire alarm stays open while the panel is unreachable")
        require(not any(a["source"] == "fault" for a in bench.alarms()),
                "connection loss is not the map's own fault")
    finally:
        simapi.set_dcc("enable")

    wait_until(
        "the panel to come back online",
        lambda: CONNECTED in bench.panel_states()
                and OFFLINE not in bench.panel_states(),
        timeout=4 * POLL + 90)
    require(FIRE_ALARM in bench.zone_states(ZONE_101),
            "recovery does not clear a fire the panel still reports")
    require(bench.active_fire(bench.zones[ZONE_101]) is not None,
            "recovery does not close the fire alarm")

    reset_panel()
    expect_zone(bench, ZONE_101, NORM)
    close_returned(bench, bench.zones[ZONE_101])


def scenario_delete(bench):
    """Deleting the device takes its nodes, pictures and rows, and it is not revived."""
    quiet_start(bench)
    simapi.set_life_safety(panel.point_key(SMOKE), "alarm")
    expect_zone(bench, ZONE_101, FIRE_ALARM)

    device = bench._configured_device()
    require(device is not None, "the panel is in the registry before deletion")
    device_id = device["id"]
    old_generation = device.get("generation")

    with space(bench, "delete") as space_id:
        picture = bench.vms.create_replica(bench.panel, space_id)["id"]
        bench.vms.put_point(picture, space_id, "delete picture")
        require(bench.vms.marker(picture) is not None, "the picture exists before deletion")

        # An unreachable panel keeps publishing snapshots, but they must not re-create the node:
        # the device is no longer in the registry, so the gate knows nothing about it.
        simapi.set_dcc("disable")
        try:
            wait_until(
                "the panel to report OFFLINE",
                lambda: OFFLINE in bench.panel_states(),
                timeout=4 * POLL + 90)

            bench.vms.delete_device(device_id)
            wait_until(
                "the panel node to disappear",
                lambda: bench._marker_for(panel.DEVICE_NAME, device_id) is None,
                timeout=max(30, 3 * POLL + 30))
            require(bench._configured_device() is None,
                    "the panel is gone from the registry")
            require(all(bench._marker_for(z.name, device_id) is None for z in panel.ZONES),
                    "the zones are gone with the panel")
            require(not bench.alarms(), "the fire alarms are gone with the nodes")
            require(bench.vms.marker(picture) is None,
                    "the picture is gone with the panel")

            time.sleep(2 * POLL + 5)
            require(bench._marker_for(panel.DEVICE_NAME, device_id) is None,
                    "unreachable snapshots do not re-create the deleted panel")
        finally:
            simapi.set_dcc("enable")

    # The UUIDv5 identity is the same device id, but a new generation; the running adapter polls
    # it again without a restart.
    recreated = bench.ensure_panel()
    require(recreated["id"] == device_id, "the UUIDv5 identity survives the re-creation")
    require(recreated.get("generation") != old_generation,
            "the re-created panel is a new generation")
    wait_until(
        "the re-created panel to report CONNECTED",
        lambda: CONNECTED in bench.panel_states(),
        timeout=max(60, 3 * POLL + 30))
    reset_panel()
    expect_zone(bench, ZONE_101, NORM)
    close_returned(bench)


def scenario_cold(bench):
    """The API creates the panel while the adapter is stopped; the adapter picks it up on return."""
    service = vmsapi.ADAPTER_SERVICE
    quiet_start(bench)
    primary = None
    created_id = None

    try:
        vmsapi.adapter_stop(service)
        wait_integration(bench, False, "the bacnet integration to become unavailable")
        status = health_status(bench)
        require(status in ("unavailable", "unknown"),
                f"the adapter health is {status} while it is stopped")

        existing = bench._configured_device()
        if existing is not None:
            bench.vms.delete_device(existing["id"])
            wait_until(
                "the panel node to disappear",
                lambda: bench._marker_for(panel.DEVICE_NAME, existing["id"]) is None,
                timeout=max(30, 3 * POLL + 30))

        device = bench.vms.create_device(
            panel.KIND, panel.INTEGRATION, panel.DEVICE_NAME, panel.device_fields())
        created_id = device["id"]
        require(bench._configured_device() is not None,
                "the device is in the registry while the adapter is stopped")
        require(bench._marker_for(panel.DEVICE_NAME, created_id) is None,
                "no node exists without snapshots")
    except BaseException as error:
        primary = error
        raise
    finally:
        try:
            vmsapi.adapter_start(service)
            wait_integration(bench, True, "the bacnet integration to come back")
            wait_health(bench, "healthy", "the adapter health to become healthy")
        except Exception as restore:
            note = f"adapter restore also failed: {restore}"
            if primary is not None:
                if hasattr(primary, "add_note"):
                    primary.add_note(note)
                print(note, file=sys.stderr)
            else:
                raise

    recreated = bench.ensure_panel()
    require(recreated["id"] == created_id,
            "the device created while the adapter was stopped is the one being polled")
    require(CONNECTED in bench.panel_states(), "the restored adapter reports CONNECTED")
    require(len(bench.zones) == len(panel.ZONES), "its zones are back")


def scenario_enable(bench):
    """A disabled device is not polled; enabling it brings the readings back."""
    quiet_start(bench)
    device = bench._configured_device()
    require(device is not None, "the panel is in the registry")
    device_id = device["id"]

    active_before = int(bench.vms.integration_health(panel.INTEGRATION).get("activeDevices") or 0)
    require(active_before >= 1, "the adapter polls the panel before it is disabled")

    bench.vms.set_device_enabled(device_id, False)
    wait_until(
        "the panel to report DISABLED",
        lambda: DISABLED in bench.panel_states(),
        timeout=max(60, 3 * POLL + 30))
    require(CONNECTED not in bench.panel_states(), "a disabled panel is not CONNECTED")
    for zone in panel.ZONES:
        require(NORM in bench.zone_states(zone.token),
                f"{zone.name} keeps its last domain state while the panel is disabled")

    wait_until(
        "the adapter to stop counting the disabled panel",
        lambda: int(bench.vms.integration_health(panel.INTEGRATION).get("activeDevices") or 0)
                < active_before,
        timeout=max(60, 3 * POLL + 30))

    bench.vms.set_device_enabled(device_id, True)
    wait_until(
        "the panel to become CONNECTED again",
        lambda: CONNECTED in bench.panel_states() and DISABLED not in bench.panel_states(),
        timeout=max(60, 3 * POLL + 30))
    for zone in panel.ZONES:
        expect_zone(bench, zone.token, NORM)
    wait_until(
        "the adapter to count the panel again",
        lambda: int(bench.vms.integration_health(panel.INTEGRATION).get("activeDevices") or 0)
                >= active_before,
        timeout=max(60, 3 * POLL + 30))


def scenario_reconfigure(bench):
    """Changing the address mid-poll moves the panel offline and back without closing its fire."""
    quiet_start(bench)
    device = bench._configured_device()
    require(device is not None, "the panel is in the registry")
    device_id = device["id"]
    original_host = (device.get("config") or {}).get("host") or panel.PANEL_HOST
    revision = device["configRevision"]

    simapi.set_life_safety(panel.point_key(SMOKE), "alarm")
    expect_zone(bench, ZONE_101, FIRE_ALARM)

    try:
        bench.vms.update_device(device_id, revision, fields={"host": "127.0.0.2"})
        wait_until(
            "the panel to report OFFLINE after the address change",
            lambda: OFFLINE in bench.panel_states(),
            timeout=4 * POLL + 90)
        require(CONNECTED not in bench.panel_states(),
                "a panel with an unreachable address is not CONNECTED")
        require(FIRE_ALARM in bench.zone_states(ZONE_101),
                "the zone keeps its fire while the adapter cannot reach the panel")
        require(bench.active_fire(bench.zones[ZONE_101]) is not None,
                "the fire alarm stays open while the panel is unreachable")

        refused = False
        try:
            bench.vms.update_device(device_id, revision, fields={"host": original_host})
        except vmsapi.VmsError as error:
            refused = "-> 409" in str(error)
        require(refused, "an old expected revision is refused with 409")

        fresh = bench.vms.device(device_id)
        require(fresh["configRevision"] > revision, "the address change moved the revision")
        bench.vms.update_device(
            device_id, fresh["configRevision"], fields={"host": original_host})

        wait_until(
            "the panel to come back after the address is restored",
            lambda: CONNECTED in bench.panel_states() and OFFLINE not in bench.panel_states(),
            timeout=4 * POLL + 90)
        require(FIRE_ALARM in bench.zone_states(ZONE_101),
                "recovery keeps the fire the panel still reports")
        require(bench.active_fire(bench.zones[ZONE_101]) is not None,
                "recovery does not close the fire alarm")
    finally:
        try:
            current = bench.vms.device(device_id)
            if (current.get("config") or {}).get("host") != original_host:
                bench.vms.update_device(
                    device_id, current["configRevision"], fields={"host": original_host})
        except vmsapi.VmsError as error:
            print(f"warning: could not restore the panel host: {error}", file=sys.stderr)

    reset_panel()
    expect_zone(bench, ZONE_101, NORM)
    close_returned(bench, bench.zones[ZONE_101])


SCENARIOS = {
    "provision": scenario_provision,
    "cold": scenario_cold,
    "enable": scenario_enable,
    "reconfigure": scenario_reconfigure,
    "alarm": scenario_alarm,
    "prealarm": scenario_prealarm,
    "fault": scenario_fault,
    "point": scenario_point,
    "rights": scenario_rights,
    "outage": scenario_outage,
    "delete": scenario_delete,
}


def main(argv):
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("state", help="the simulator's own life-safety view")
    sub.add_parser("read", help="life-safety zones read over routed BACnet")
    set_parser = sub.add_parser("set", help="set a point's tracking value")
    set_parser.add_argument("point")
    set_parser.add_argument("state", choices=STATES)
    sub.add_parser("reset", help="quiet every point, then reset points and zones")
    dcc_parser = sub.add_parser("dcc", help="enable or disable BACnet communication on the panel")
    dcc_parser.add_argument("state", choices=("enable", "disable", "disable-initiation"))

    for name in SCENARIOS:
        sub.add_parser(name, help=SCENARIOS[name].__doc__ or name)
    all_parser = sub.add_parser("all", help="the full lifecycle, in order")
    all_parser.add_argument(
        "--skip", default="",
        help="comma-separated scenario names to leave out, e.g. cold for a dev-stack adapter")

    args = parser.parse_args(argv)
    if args.command == "state":
        show_state()
    elif args.command == "read":
        show_zones()
    elif args.command == "set":
        set_point(args.point, args.state)
    elif args.command == "reset":
        reset_panel()
    elif args.command == "dcc":
        simapi.set_dcc(args.state)
        print(f"panel communication: {args.state}")
    else:
        bench = Bench()
        if args.command == "all":
            skipped = {name.strip() for name in args.skip.split(",") if name.strip()}
            unknown = skipped - set(SCENARIOS)
            if unknown:
                parser.error(f"unknown scenario(s) to skip: {', '.join(sorted(unknown))}")
            order = [name for name in SCENARIOS if name not in skipped]
        else:
            order = [args.command]
        for name in order:
            print(f"\n== {name}")
            SCENARIOS[name](bench)
        print("\nall scenarios passed" if args.command == "all" else "\nscenario passed")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
