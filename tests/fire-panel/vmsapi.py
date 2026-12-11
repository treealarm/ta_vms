"""ta_vms through its gateway (web_srv.Server), the API the browser uses.

The fire-panel bench drives the simulator over its HTTP API and checks what VmsMap made of the
adapter's snapshots through this client. It needs the gateway (web-vms), VmsCfg and VmsMap running;
see README.md for the compose and dev-stack commands.
"""

import json
import urllib.error
import urllib.parse
import urllib.request

DEFAULT_URL = "http://127.0.0.1:5134"
USER = "admin"
PASSWORD = "admin"


class VmsError(RuntimeError):
    pass


class Vms:
    def __init__(self, base_url=DEFAULT_URL, user=USER, password=PASSWORD):
        self.base = base_url.rstrip("/")
        self.user = user
        self.password = password
        self.token = None

    def _call(self, method, path, body=None):
        data = None if body is None else json.dumps(body).encode()
        headers = {"Content-Type": "application/json"}
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        request = urllib.request.Request(
            f"{self.base}{path}", data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                return json.loads(response.read() or b"null")
        except urllib.error.HTTPError as error:
            detail = error.read().decode(errors="replace")
            raise VmsError(f"{method} {path} -> {error.code}: {detail}") from error

    def login(self):
        """Logs in; runs without a token when the gateway says auth is off (503)."""
        try:
            answer = self._call("POST", "/api/auth/login",
                                {"username": self.user, "password": self.password})
            self.token = answer.get("access_token")
        except VmsError as error:
            if "-> 503" not in str(error):
                raise
            self.token = None
        return self

    # ── Tree reads ──────────────────────────────────────────────────────────────

    def search(self, query, limit=20):
        return self._call(
            "GET", f"/api/map/objects/search?query={urllib.parse.quote(query)}&limit={limit}"
        ).get("markers") or []

    def by_name(self, name):
        for marker in self.search(name, limit=50):
            if marker.get("name") == name:
                return marker
        return None

    def marker(self, object_id):
        """The tree node behind an id, or None when the id no longer exists.

        The search endpoint walks the logical tree and does not see figures; this reads the node
        itself, so it also answers for a picture.
        """
        return (self._call("GET", f"/api/map/objects/{object_id}/props") or {}).get("marker")

    def states(self, ids):
        answer = self._call("POST", "/api/map/states", list(ids))
        return {row["id"]: set(row.get("states") or []) for row in answer.get("states") or []}

    def alarmed(self, ids):
        answer = self._call("POST", "/api/map/states/alarmed", list(ids))
        return {
            row["id"]: {
                "alarm": bool(row.get("alarm")),
                "children": int(row.get("childrenAlarms") or 0),
            }
            for row in answer.get("states") or []
        }

    def alarms(self):
        answer = self._call("POST", "/api/map/alarms", {})
        return (answer.get("open") or {}).get("alarms") or []

    def close_alarm(self, alarm_id, reason, comment=""):
        return self._call("POST", f"/api/map/alarms/{alarm_id}/close",
                          {"reason": reason, "comment": comment})

    # ── Device registry ────────────────────────────────────────────────────────

    def devices(self, kind=None, integration=None, page_size=0, page_token=""):
        query = {name: value for name, value in (
            ("kind", kind), ("integration", integration),
            ("page_size", page_size or None), ("page_token", page_token or None),
        ) if value}
        suffix = f"?{urllib.parse.urlencode(query)}" if query else ""
        return self._call("GET", f"/api/devices{suffix}")

    def device(self, device_id):
        return self._call("GET", f"/api/devices/{device_id}")

    def device_kinds(self, integration=None):
        suffix = f"?integration={urllib.parse.quote(integration)}" if integration else ""
        return self._call("GET", f"/api/devices/kinds{suffix}")

    def create_device(self, kind, integration, name, config):
        return self._call("POST", "/api/devices", {
            "kind": kind,
            "integration": integration,
            "name": name,
            "config": config,
        })

    def update_device(self, device_id, expected_revision, fields=None, name=None, enabled=None):
        body = {"expectedRevision": expected_revision}
        if fields is not None:
            body["fields"] = fields
        if name is not None:
            body["name"] = name
        if enabled is not None:
            body["enabled"] = enabled
        return self._call("PUT", f"/api/devices/{device_id}", body)

    def set_device_enabled(self, device_id, enabled):
        return self._call("PUT", f"/api/devices/{device_id}/enabled", {"enabled": enabled})

    def delete_device(self, device_id):
        return self._call("DELETE", f"/api/devices/{device_id}")

    # ── Administration the bench needs ─────────────────────────────────────────

    def create_space(self, name):
        return self._call("PUT", "/api/spatial/spaces", {
            "name": name,
            "kind": "map",
            "realCoordinates": True,
            "view": {
                "southWest": {"lat": 38.5, "lon": -76.5},
                "northEast": {"lat": 38.6, "lon": -76.4},
            },
            "footprint": [],
        })

    def delete_space(self, space_id):
        self._call("DELETE", f"/api/spatial/spaces/{space_id}")

    def create_replica(self, owner_id, parent_id):
        return self._call("POST", "/api/map/admin/replicas", {
            "ownerId": owner_id,
            "parentId": parent_id,
        })

    def put_point(self, replica_id, parent_id, name, lat=38.55, lon=-76.45):
        return self._call("PUT", "/api/map/admin/figures", {
            "figs": [{
                "id": replica_id,
                "parentId": parent_id,
                "name": name,
                "geometry": {"type": "Point", "coord": [{"lat": lat, "lon": lon}]},
            }],
        })

    def put_rights(self, rows):
        return self._call("PUT", "/api/map/rights", {"rights": rows})

    def effective(self, username):
        answer = self._call("POST", "/api/map/rights/effective", {
            "caller": {"username": username, "roles": [], "unrestricted": False},
        })
        return {node["objectId"]: set(node.get("actions") or [])
                for node in answer.get("nodes") or []}

    def delete_objects(self, ids):
        return self._call("DELETE", "/api/map/admin/objects", {"ids": list(ids)})
