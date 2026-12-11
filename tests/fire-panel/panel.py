"""The simulated fire panel: one device with two life-safety zones.

Everything the bench knows about the panel comes from here, so the scenario driver and its
checks cannot drift from the simulator configuration in bacnetsim/config.yaml.

The BACnet identity is the device instance; the router puts it on virtual network 100 at MAC 01.
"""

import os
from dataclasses import dataclass

DEVICE_ID = 1002
DEVICE_NAME = "FirePanel-1"
DEVICE_MAC = 0x01
VIRTUAL_NETWORK = 100
ROUTER_DEVICE_ID = 4194000

HTTP_URL = "http://127.0.0.1:8091"
BACNET_HOST = "127.0.0.1"
BACNET_PORT = 47808

# The device the bench provisions in VmsCfg. The adapter reads it from the registry; there is no
# panel file any more.
KIND = "fire_panel"
INTEGRATION = "bacnet"
NETWORK_KEY = "bench"

# The address the adapter uses. A compose adapter reaches the simulator by its service name; a
# local (F5/dev-stack) one by loopback, which is the default.
PANEL_HOST = os.environ.get("FIRE_PANEL_HOST", BACNET_HOST)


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


def device_fields(host=None, port=BACNET_PORT):
    """The fire_panel configuration VmsCfg stores and the adapter reads."""
    return {
        "network_key": NETWORK_KEY,
        "device_instance": DEVICE_ID,
        "network": VIRTUAL_NETWORK,
        "address": f"{DEVICE_MAC:02X}",
        "host": host or PANEL_HOST,
        "port": port,
    }
