"""The simulated fire panel: one device with two life-safety zones.

Everything the bench knows about the panel comes from here, so the scenario driver and its
checks cannot drift from the simulator configuration in bacnetsim/config.yaml.

The BACnet identity is the device instance; the router puts it on virtual network 100 at MAC 01.
"""

from dataclasses import dataclass

DEVICE_ID = 1002
DEVICE_NAME = "FirePanel-1"
DEVICE_MAC = 0x01
VIRTUAL_NETWORK = 100
ROUTER_DEVICE_ID = 4194000

HTTP_URL = "http://127.0.0.1:8091"
BACNET_HOST = "127.0.0.1"
BACNET_PORT = 47808


@dataclass(frozen=True)
class Zone:
    token: str  # the LifeSafetyZone instance, and the part token on the map
    name: str
    members: tuple[str, ...]  # LifeSafetyPoint names, in the same device


ZONES = (
    Zone("1", "Zone-101", ("Smoke-101", "Heat-101")),
    Zone("2", "Zone-102", ("Heat-102",)),
)

POINT_INSTANCES = {
    "Smoke-101": 1,
    "Heat-101": 2,
    "Heat-102": 3,
}


def point_key(name):
    return f"life-safety-point:{POINT_INSTANCES[name]}"


def zone_key(token):
    return f"life-safety-zone:{token}"


def object_spec(kind, instance):
    return f"{kind}:{instance}"
