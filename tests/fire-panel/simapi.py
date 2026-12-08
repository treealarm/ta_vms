"""The simulator's HTTP API, used by the scenario driver only.

VmsBacnet never calls this: the adapter speaks standard BACnet/IP. The driver uses HTTP to move
the panel between scenarios (a point's tracking value, communication disable/enable) and to read
the panel's own view for assertions.
"""

import json
import urllib.error
import urllib.request

from panel import DEVICE_ID, HTTP_URL


class SimError(RuntimeError):
    pass


def request(method, path, body=None, timeout=10.0):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(HTTP_URL + path, data=data, method=method)
    req.add_header("Accept", "application/json")
    if data is not None:
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read()
    except urllib.error.HTTPError as error:
        raise SimError(f"{method} {path} -> {error.code}: {error.read().decode(errors='replace')}") from None
    return json.loads(raw) if raw else None


def version():
    return request("GET", "/api/version")


def state():
    return request("GET", "/api/state")


def config():
    return request("GET", f"/api/devices/{DEVICE_ID}/config")


def set_life_safety(key, value):
    """Set a point's Tracking_Value; a zone follows its members and is rejected by the simulator."""
    return request("POST", f"/api/devices/{DEVICE_ID}/life-safety/{key}/state", {"state": value})


def set_dcc(value):
    """enable / disable / disable-initiation: BACnet stops answering, HTTP keeps working."""
    return request("POST", f"/api/devices/{DEVICE_ID}/dcc", {"state": value})


def life_safety_objects():
    panel = next(device for device in state()["devices"] if device["device_id"] == DEVICE_ID)
    return {
        obj["k"]: {"name": obj["name"], "value": obj["value"], "tracking": obj["tracking"]}
        for obj in panel["objects"]
        if obj.get("life_safety")
    }
