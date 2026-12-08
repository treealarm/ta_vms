"""Drive the SME BACnetSim fire panel and read it back over BACnet.

M0 commands: state, read, set, reset, dcc. The lifecycle scenarios (alarm, prealarm, fault, outage,
point, rights, delete, all) arrive with the VmsMap and VmsBacnet milestones.

Run from the repository root:

    python3 tests/fire-panel/fire_panel_bench.py state
    python3 tests/fire-panel/fire_panel_bench.py set Smoke-101 alarm
    python3 tests/fire-panel/fire_panel_bench.py reset
"""

import argparse
import sys

import bacnet
import panel
import simapi

STATES = ("quiet", "pre-alarm", "alarm", "fault")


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


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("state", help="the simulator's own life-safety view")
    sub.add_parser("read", help="life-safety zones read over routed BACnet")
    set_parser = sub.add_parser("set", help="set a point's tracking value")
    set_parser.add_argument("point")
    set_parser.add_argument("state", choices=STATES)
    sub.add_parser("reset", help="quiet every point, then reset points and zones")
    dcc_parser = sub.add_parser("dcc", help="enable or disable BACnet communication on the panel")
    dcc_parser.add_argument("state", choices=("enable", "disable", "disable-initiation"))
    sub.add_parser("all", help="the full lifecycle (needs VmsMap and VmsBacnet)")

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
    elif args.command == "all":
        raise SystemExit("the lifecycle scenarios arrive with the VmsMap and VmsBacnet milestones")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
