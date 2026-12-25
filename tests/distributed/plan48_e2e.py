#!/usr/bin/env python3
"""Plan 48 live end-to-end check: one core, two independent nodes, one native and one in Docker.

Topology (all on this machine, isolated from the dev stack by ports, databases and directories):

    core PostgreSQL 127.0.0.1:55431  ta_cfg_e2e, ta_state_e2e
      VmsCfg, web_srv                    (native processes, native Dapr sidecars)
    RabbitMQ 127.0.0.1:5675            (its own container)
    node A  PostgreSQL 127.0.0.1:55432 ta_fs
      VmsFs, video_srv                   (native processes, native Dapr sidecars)
    node B  PostgreSQL 127.0.0.1:55433 ta_fs
      VmsFs, video_srv                   (Docker containers, bridge network, ports published)
      Dapr sidecars                      (native processes)
    OnvifSim in Docker (tests/onvifsim/docker-compose.yml) as the two camera sources.

On Docker Desktop the bridge containers cannot share the host loopback, so the test builds
plan48-vmsfs-net and plan48-vms-net (the product images plus socat) and forwards the container
ports the host sidecars and the sibling processes need. On a native Docker Engine the same
containers would work on the host network; the forwarding keeps the stand runnable on this
development machine.

The test adds one camera per node, records real H.264 streams from OnvifSim through each node's
video_srv into that node's VmsFs, and checks:

  * clips land only in the node's own PostgreSQL database and under its own archive root;
    the core database has no ta_fs at all;
  * per-camera web_srv queries route to the camera's node;
  * global web_srv listings fan out over both node databases: FS activity, and retention events
    with two events at the same timestamp paged with limit=1 through the composite cursor;
  * with the core PostgreSQL stopped, both nodes keep recording into their local databases.

Work files default to ../plan48-e2e-work beside this repository (override with PLAN48_E2E_DIR).
Requires Docker, the built local binaries under dotnet/ and video_srv/build/vms, and the images
postgis/postgis:latest, rabbitmq:management, treealarm/vms:latest and onvifsim-lab (the last is
built by `tests/onvifsim/onvifsim_lab.py up`). The VmsFs image is built from this checkout.

Usage:
    python3 tests/distributed/plan48_e2e.py [--keep] [--skip-build] [--skip-fault]
"""

from __future__ import annotations

import argparse
import json
import os
import secrets
import shutil
import signal
import socket
import subprocess
import sys
import time
import traceback
import urllib.error
import urllib.parse
import urllib.request
import uuid
from datetime import datetime, timedelta, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORK = Path(os.environ.get("PLAN48_E2E_DIR", str(ROOT.parent / "plan48-e2e-work")))
DOTNET = shutil.which("dotnet") or "dotnet"
DAPRD = str(Path.home() / ".dapr" / "bin" / "daprd")
VMSFS_IMAGE = "plan48-vmsfs"
VMSFS_NET_IMAGE = "plan48-vmsfs-net"
VMS_IMAGE = "treealarm/vms:latest"
VMS_NET_IMAGE = "plan48-vms-net"
RABBIT_IMAGE = "rabbitmq:management"
PG_IMAGE = "postgis/postgis:latest"

PG_CORE_PORT = 55431
PG_NODE_A_PORT = 55432
PG_NODE_B_PORT = 55433
RABBIT_PORT = 5675
RABBIT_MGMT_PORT = 15675

WEB_PORT = 25134
CFG_PORT = 25135
FS_A_PORT = 25137
FS_B_PORT = 25138
VMS_A_PORT = 25151
VMS_B_PORT = 25152

# Dapr sidecar ports (http, grpc, internal grpc, metrics) for each service.
DAPR_PORTS = {
    "web": (23600, 29031, 29011, 29190),
    "cfg": (23601, 29032, 29012, 29191),
    "fs_a": (23604, 29035, 29015, 29194),
    "vms_a": (23605, 29036, 29016, 29195),
    "fs_b": (23606, 29037, 29017, 29196),
    "vms_b": (23607, 29038, 29018, 29197),
}

CONTAINERS = [
    "p48-core-pg",
    "p48-node-a-pg",
    "p48-node-b-pg",
    "p48-rabbit",
    "p48-node-b-vmsfs",
    "p48-node-b-vms",
]

PREALARM_PROFILE_ID = "00000000-0000-0000-0000-000000000002"
ONVIFSIM_RTSP = "rtsp://127.0.0.1:8560"


class Failed(Exception):
    pass


def log(message: str) -> None:
    print(f"[plan48] {message}", flush=True)


def require(condition: bool, message: str) -> None:
    if not condition:
        raise Failed(message)


def run(cmd: list[str], *, timeout: float = 120, check: bool = True,
        env: dict[str, str] | None = None, cwd: Path | None = None) -> subprocess.CompletedProcess:
    result = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, env=env, cwd=cwd)
    if check and result.returncode != 0:
        raise Failed(
            f"command failed ({result.returncode}): {' '.join(cmd)}\n"
            f"{result.stdout[-2000:]}\n{result.stderr[-2000:]}")
    return result


def clean_env(extra: dict[str, str]) -> dict[str, str]:
    """A child environment with none of this session's service variables leaking in."""
    drop_prefixes = (
        "POSTGRES", "DAPR_", "VMS_", "KEYCLOAK", "APP_ID", "OWN_SERVER_ID",
        "MEDIA_SERVER", "TAVMS_", "PUBSUB_NAME",
    )
    drop_exact = {"FS_VMS_PORT", "GRPC_VMS_PORT", "CFG_VMS_PORT", "WEB_VMS_PORT"}
    env = {
        k: v for k, v in os.environ.items()
        if not k.startswith(drop_prefixes) and k not in drop_exact
    }
    env.update({k: str(v) for k, v in extra.items()})
    return env


def wait_port(port: int, timeout: float = 60, proc: "Proc | None" = None,
              host: str = "127.0.0.1") -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if proc is not None and proc.proc.poll() is not None:
            raise Failed(f"{proc.name} exited with {proc.proc.returncode}; log:\n{proc.tail()}")
        try:
            with socket.create_connection((host, port), timeout=0.5):
                return
        except OSError:
            time.sleep(0.2)
    raise Failed(f"port {host}:{port} did not open within {timeout:.0f}s")


def port_is_free(port: int,) -> bool:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            s.bind(("127.0.0.1", port))
        except OSError:
            return False
    return True


def http_json(method: str, path: str, body: object | None = None,
              timeout: float = 20) -> object:
    url = f"http://127.0.0.1:{WEB_PORT}{path}"
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"} if body is not None else {}
    req = urllib.request.Request(url, data=data, method=method, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read()
            return json.loads(raw) if raw else None
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode(errors="replace")
        raise Failed(f"{method} {path} -> HTTP {exc.code}: {detail[:1000]}")
    except urllib.error.URLError as exc:
        raise Failed(f"{method} {path} failed: {exc}") from exc


def expect_ok(body: object, what: str) -> None:
    if isinstance(body, dict) and body.get("success") is False:
        raise Failed(f"{what} refused: {body.get('message') or body}")


def psql(container: str, port: int, db: str, sql: str) -> list[str]:
    # Containers listen on 5432; `port` is the host published port and is kept in the signature
    # so callers read naturally.
    _ = port
    result = subprocess.run(
        ["docker", "exec", container, "psql", "-h", "127.0.0.1", "-p", "5432",
         "-U", "postgres", "-d", db, "-At", "-F", "|", "-c", sql],
        capture_output=True, text=True, timeout=30)
    if result.returncode != 0:
        raise Failed(f"psql on {container}/{db} failed:\n{result.stderr[-2000:]}")
    return [line for line in result.stdout.splitlines() if line != ""]


def scalar(container: str, port: int, db: str, sql: str) -> str:
    rows = psql(container, port, db, sql)
    return rows[0] if rows else ""


def docker_rm(name: str) -> None:
    subprocess.run(["docker", "rm", "-f", "-v", name], capture_output=True, text=True)


def docker_logs(name: str) -> str:
    result = subprocess.run(["docker", "logs", name], capture_output=True, text=True, timeout=30)
    return (result.stdout + result.stderr)[-3000:]


class Proc:
    def __init__(self, name: str, command: list[str], env: dict[str, str],
                 cwd: Path, log_path: Path):
        self.name = name
        self.command = command
        self.env = env
        self.cwd = cwd
        self.log_path = log_path
        self.proc: subprocess.Popen | None = None
        self._log_file = None

    def start(self) -> "Proc":
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        self._log_file = self.log_path.open("wb")
        self.proc = subprocess.Popen(
            self.command, cwd=self.cwd, env=self.env,
            stdout=self._log_file, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
            start_new_session=True)
        return self

    def stop(self) -> None:
        if self.proc is None:
            return
        if self.proc.poll() is None:
            try:
                os.killpg(self.proc.pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
            try:
                self.proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                try:
                    os.killpg(self.proc.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                try:
                    self.proc.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    pass
        if self._log_file is not None:
            self._log_file.close()
            self._log_file = None

    def tail(self, lines: int = 40) -> str:
        try:
            text = self.log_path.read_text(errors="replace").splitlines()
            return "\n".join(text[-lines:])
        except OSError:
            return ""


class Harness:
    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.procs: list[Proc] = []
        self.containers_started: list[str] = []
        self.tag = secrets.token_hex(3)
        self.app = {
            "web": f"web-vms-plan48-{self.tag}",
            "cfg": f"vmscfg-plan48-{self.tag}",
            "fs_a": f"vmsfs-a-plan48-{self.tag}",
            "fs_b": f"vmsfs-b-plan48-{self.tag}",
            "vms_a": f"vms-a-plan48-{self.tag}",
            "vms_b": f"vms-b-plan48-{self.tag}",
            "logger_a": f"vmslogger-a-plan48-{self.tag}",
            "logger_b": f"vmslogger-b-plan48-{self.tag}",
            "onvif_a": f"vmsonvif-a-plan48-{self.tag}",
            "onvif_b": f"vmsonvif-b-plan48-{self.tag}",
            "utils": f"vmsutils-plan48-{self.tag}",
            "map": f"vmsmap-plan48-{self.tag}",
            "singleton": f"vmssingleton-plan48-{self.tag}",
            "ptz": f"vmsptz-plan48-{self.tag}",
        }
        self.server_a = self.app["vms_a"]
        self.server_b = self.app["vms_b"]
        self.cam_a = str(uuid.uuid4())
        self.cam_b = str(uuid.uuid4())
        self.storage_a = str(uuid.uuid4())
        self.storage_b = str(uuid.uuid4())
        self.components = WORK / "components"
        self.started_sim = False

    # ── setup ────────────────────────────────────────────────────────────────────────────────

    def prepare(self) -> None:
        require(Path(DAPRD).exists(), f"daprd not found at {DAPRD}")
        for path in (
            ROOT / "dotnet/core/VmsCfg/bin/Debug/net10.0/VmsCfg.dll",
            ROOT / "dotnet/web/web_srv.Server/bin/Debug/net10.0/web_srv.Server.dll",
            ROOT / "dotnet/video/VmsFs/bin/Debug/net10.0/VmsFs.dll",
            ROOT / "video_srv/build/vms",
        ):
            require(path.exists(), f"missing build output: {path} (build the solution first)")
        for image, hint in ((VMS_IMAGE, "docker pull"), (PG_IMAGE, ""), (RABBIT_IMAGE, "")):
            if subprocess.run(["docker", "image", "inspect", image],
                              capture_output=True).returncode != 0:
                raise Failed(f"Docker image {image} is missing; {hint or 'pull it first'}")
        for name in CONTAINERS:
            docker_rm(name)
        shutil.rmtree(WORK, ignore_errors=True)
        for d in (
            WORK / "components", WORK / "logs",
            WORK / "core/archive", WORK / "core/exports", WORK / "core/logs",
            WORK / "node-a/archive", WORK / "node-a/exports", WORK / "node-a/logs",
            WORK / "node-b/archive", WORK / "node-b/exports", WORK / "node-b/logs",
            WORK / "rabbit",
        ):
            d.mkdir(parents=True, exist_ok=True)
        os.chmod(WORK / "rabbit", 0o777)
        self._check_ports()
        self._write_components()

    def _check_ports(self) -> None:
        ports = [
            PG_CORE_PORT, PG_NODE_A_PORT, PG_NODE_B_PORT, RABBIT_PORT, RABBIT_MGMT_PORT,
            WEB_PORT, CFG_PORT, FS_A_PORT, FS_B_PORT, VMS_A_PORT, VMS_B_PORT,
        ]
        for http, grpc, internal, metrics in DAPR_PORTS.values():
            ports += [http, grpc, internal, metrics]
        busy = [p for p in ports if not port_is_free(p)]
        require(not busy, f"ports already in use: {busy}")

    def _write_components(self) -> None:
        state = (ROOT / "init_files/dapr_components/statestore.yaml").read_text()
        state = state.replace(
            "host=localhost port=5432 user=postgres password=postgres database=ta_state sslmode=disable",
            f"host=localhost port={PG_CORE_PORT} user=postgres password=postgres "
            f"database=ta_state_e2e sslmode=disable")
        (self.components / "statestore.yaml").write_text(state)
        pubsub = (ROOT / "init_files/dapr_components/orderpubsub.yaml").read_text()
        pubsub = pubsub.replace("amqp://vms:vms@localhost:5674/",
                                f"amqp://vms:vms@localhost:{RABBIT_PORT}/")
        (self.components / "orderpubsub.yaml").write_text(pubsub)

    def build_vmsfs_image(self) -> None:
        if self.args.skip_build:
            require(subprocess.run(["docker", "image", "inspect", VMSFS_IMAGE],
                                   capture_output=True).returncode == 0,
                    f"{VMSFS_IMAGE} image is missing and --skip-build was given")
            self._build_net_images()
            return
        log("building VmsFs Docker image from this checkout")
        result = subprocess.run(
            ["docker", "build", "-q", "-t", VMSFS_IMAGE, "-f",
             "dotnet/video/VmsFs/Dockerfile", "."],
            cwd=ROOT, capture_output=True, text=True, timeout=600)
        (WORK / "build-vmsfs.log").write_text(result.stdout + result.stderr)
        require(result.returncode == 0,
                f"VmsFs image build failed; see {WORK / 'build-vmsfs.log'}")
        self._build_net_images()

    def _build_net_images(self) -> None:
        # Docker Desktop on Linux puts bridge containers behind its VM; the apps listen on
        # loopback inside their container, so a tiny socat layer forwards the ports the host
        # sidecars and the sibling containers need.
        log("preparing container network forwarder images")
        ctx = WORK / "build-context"
        ctx.mkdir(parents=True, exist_ok=True)
        for base, tag in ((VMSFS_IMAGE, VMSFS_NET_IMAGE), (VMS_IMAGE, VMS_NET_IMAGE)):
            dockerfile = (
                f"FROM {base}\n"
                "RUN apt-get update && apt-get install -y --no-install-recommends socat "
                "&& rm -rf /var/lib/apt/lists/*\n")
            if self.args.skip_build and \
                    subprocess.run(["docker", "image", "inspect", tag],
                                   capture_output=True).returncode == 0:
                continue
            result = subprocess.run(
                ["docker", "build", "-q", "-t", tag, "-f", "-", str(ctx)],
                input=dockerfile, capture_output=True, text=True, timeout=600)
            (WORK / f"build-{tag}.log").write_text(result.stdout + result.stderr)
            require(result.returncode == 0,
                    f"network forwarder image {tag} build failed; see {WORK / f'build-{tag}.log'}")

    def start_onvifsim(self) -> None:
        # The bench starts OnvifSim and loads the yard world; if the container is already up it
        # just verifies and reloads the world.
        try:
            urllib.request.urlopen("http://127.0.0.1:8090/api/cameras", timeout=2).read()
            already = True
        except Exception:
            already = False
        log("starting OnvifSim (Docker)" if not already else "OnvifSim already running")
        result = subprocess.run(
            [sys.executable, str(ROOT / "tests/onvifsim/onvifsim_lab.py"), "up"],
            cwd=ROOT, capture_output=True, text=True, timeout=900)
        (WORK / "logs/onvifsim-up.log").write_text(result.stdout + result.stderr)
        require(result.returncode == 0,
                f"OnvifSim up failed; see {WORK / 'logs/onvifsim-up.log'}")
        self.started_sim = not already
        require(urllib.request.urlopen("http://127.0.0.1:8090/api/cameras", timeout=5).status == 200,
                "OnvifSim API is not reachable on 8090")
        wait_port(8560, timeout=30)

    def _start_pg(self, name: str, host_port: int) -> None:
        log(f"starting PostgreSQL {name} on {host_port}")
        run(["docker", "run", "-d", "--name", name,
             "-p", f"{host_port}:5432",
             "-v", f"{ROOT / 'scripts'}:/init:ro",
             "-e", "POSTGRES_USER=postgres", "-e", "POSTGRES_PASSWORD=postgres",
             PG_IMAGE])
        self.containers_started.append(name)
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            r = subprocess.run(
                ["docker", "exec", name, "pg_isready", "-h", "127.0.0.1",
                 "-p", "5432", "-U", "postgres"], capture_output=True, text=True)
            if r.returncode == 0:
                return
            time.sleep(0.5)
        raise Failed(f"PostgreSQL {name} did not become ready:\n{docker_logs(name)}")

    def start_infra(self) -> None:
        log("starting RabbitMQ container")
        run(["docker", "run", "-d", "--name", "p48-rabbit",
             "-p", f"{RABBIT_PORT}:5672", "-p", f"{RABBIT_MGMT_PORT}:15672",
             "-v", f"{WORK / 'rabbit'}:/var/lib/rabbitmq",
             "-e", "RABBITMQ_DEFAULT_USER=vms", "-e", "RABBITMQ_DEFAULT_PASS=vms",
             RABBIT_IMAGE])
        self.containers_started.append("p48-rabbit")
        deadline = time.monotonic() + 90
        while time.monotonic() < deadline:
            r = subprocess.run(
                ["docker", "exec", "p48-rabbit", "rabbitmq-diagnostics", "-q", "check_running"],
                capture_output=True, text=True)
            if r.returncode == 0:
                break
            time.sleep(1)
        else:
            raise Failed(f"RabbitMQ did not become ready:\n{docker_logs('p48-rabbit')}")
        wait_port(RABBIT_PORT, timeout=30)

        self._start_pg("p48-core-pg", PG_CORE_PORT)
        self._start_pg("p48-node-a-pg", PG_NODE_A_PORT)
        self._start_pg("p48-node-b-pg", PG_NODE_B_PORT)

        log("creating core databases")
        run(["docker", "exec", "p48-core-pg", "psql", "-h", "127.0.0.1",
             "-p", "5432", "-U", "postgres", "-d", "postgres",
             "-v", "ON_ERROR_STOP=1",
             "-c", "CREATE DATABASE ta_cfg_e2e;",
             "-c", "CREATE DATABASE ta_state_e2e;"])

        for name in ("p48-node-a-pg", "p48-node-b-pg"):
            log(f"creating ta_fs on {name} through the node database preparation path")
            r = run([
                "docker", "exec",
                "-e", "TAVMS_ROLE=node",
                "-e", "POSTGRES_FS_HOST=127.0.0.1",
                "-e", "POSTGRES_FS_PORT=5432",
                "-e", "POSTGRES_FS_USER=postgres",
                "-e", "POSTGRES_FS_PASSWORD=postgres",
                "-e", "POSTGRES_FS_DB=ta_fs",
                name, "bash", "/init/prepare-databases.sh",
            ], timeout=120)
            require("ta_fs" in (r.stdout + r.stderr),
                    f"prepare-databases.sh did not report ta_fs on {name}: {r.stdout} {r.stderr}")

    # ── processes ────────────────────────────────────────────────────────────────────────────

    def _sidecar(self, key: str, app_id: str, app_port: int, protocol: str) -> Proc:
        http, grpc, internal, metrics = DAPR_PORTS[key]
        p = Proc(
            f"dapr-{key}",
            [DAPRD, "-app-id", app_id, "-app-port", str(app_port), "-app-protocol", protocol,
             "-dapr-http-port", str(http), "-dapr-grpc-port", str(grpc),
             "-dapr-internal-grpc-port", str(internal), "-metrics-port", str(metrics),
             "-resources-path", str(self.components)],
            clean_env({}), ROOT, WORK / "logs" / f"{key}-dapr.log").start()
        self.procs.append(p)
        wait_port(http, timeout=30, proc=p)
        return p

    def _app(self, key: str, name: str, command: list[str], port: int,
             env: dict[str, str], cwd: Path) -> Proc:
        p = Proc(name, command, clean_env(env), cwd, WORK / "logs" / f"{name}.log").start()
        self.procs.append(p)
        # Wait for the sidecar first? It is already started; app should open its port.
        wait_port(port, timeout=60, proc=p)
        return p

    def _vmsfs_env(self, node: str, fs_app: str, fs_port: int,
                   pg_port: int, pg_host: str = "127.0.0.1") -> dict[str, str]:
        base = WORK / f"node-{node}"
        http, grpc, _, _ = DAPR_PORTS[f"fs_{node}"]
        return {
            "ASPNETCORE_ENVIRONMENT": "Development",
            "TAVMS_ROLE": "node",
            "POSTGRES_FS_HOST": pg_host,
            "POSTGRES_FS_PORT": str(pg_port),
            "POSTGRES_FS_USER": "postgres",
            "POSTGRES_FS_PASSWORD": "postgres",
            "POSTGRES_FS_DB": "ta_fs",
            "FS_VMS_PORT": str(fs_port),
            "DAPR_HTTP_PORT": str(http),
            "DAPR_GRPC_PORT": str(grpc),
            "DAPR_CFG_APP_ID": self.app["cfg"],
            "PUBSUB_NAME": "orderpubsub",
            "APP_ID": fs_app,
            "VMS_STORAGE_BASE_PATH": str(base / "archive"),
            "VMS_EXPORT_BASE_PATH": str(base / "exports"),
            "VMS_EDGE_EXPORT_TTL_HOURS": "24",
            "VMS_SOURCE_LIVENESS_STALE_SECONDS": "60",
            "VMS_SOURCE_OUTAGE_GRACE_SECONDS": "15",
            "VMS_BACKFILL_SETTLE_SECONDS": "60",
            "VMS_BACKFILL_RETRY_SECONDS": "300",
            "VMS_BACKFILL_LOOKBACK_HOURS": "48",
            "VMS_BACKFILL_JOB_RETENTION_HOURS": "24",
            "VMS_ROI_RETRY_SECONDS": "600",
            "VMS_ROI_MAX_ATTEMPTS": "3",
            "VMS_ROI_CRF": "28",
            "VMS_ROI_BACKGROUND_QP_DELTA": "8",
            "VMS_ROI_HOLD_SEC": "0.5",
            "VMS_OUTAGE_RETENTION_DAYS": "90",
            "VMS_LOG_PATH": str(base / "logs"),
        }

    def _vms_env(self, node: str, server_id: str, vms_port: int) -> dict[str, str]:
        base = WORK / f"node-{node}"
        _, grpc, _, _ = DAPR_PORTS[f"vms_{node}"]
        return {
            "APP_ID": server_id,
            "GRPC_VMS_PORT": str(vms_port),
            "DAPR_GRPC_PORT": str(grpc),
            "DAPR_CFG_APP_ID": self.app["cfg"],
            "DAPR_UTILS_APP_ID": self.app["utils"],
            "DAPR_STATE_STORE_NAME": "statestore",
            "PUBSUB_NAME": "orderpubsub",
            "VMS_STORAGE_BASE_PATH": str(base / "archive"),
            "VMS_EXPORT_BASE_PATH": str(base / "exports"),
            "VMS_LOG_PATH": str(base / "logs"),
            "VMS_WEBRTC_RTSP_BASE_URL": "rtsp://localhost:8554",
            "VMS_MTX_HOST": "localhost",
            "VMS_SOURCE_LIVENESS_PERIOD_SECONDS": "15",
            "VMS_STREAM_STATS_PERIOD_SECONDS": "15",
            "VMS_DEBUG_ENTITY_STATE_SECONDS": "0",
        }

    def start_services(self) -> None:
        # Core: VmsCfg, then web_srv once VmsCfg can answer ListMediaServers.
        cfg_env = {
            "ASPNETCORE_ENVIRONMENT": "Development",
            "CFG_VMS_PORT": str(CFG_PORT),
            "DAPR_HTTP_PORT": str(DAPR_PORTS["cfg"][0]),
            "DAPR_GRPC_PORT": str(DAPR_PORTS["cfg"][1]),
            "PUBSUB_NAME": "orderpubsub",
            "POSTGRES_HOST": "127.0.0.1",
            "POSTGRES_PORT": str(PG_CORE_PORT),
            "POSTGRES_USER": "postgres",
            "POSTGRES_PASSWORD": "postgres",
            "POSTGRES_CFG_DB": "ta_cfg_e2e",
            "VMS_MTX_HOST": "localhost",
            "VMS_MEDIAMTX_PUBLISH_USER": "vms_publish",
            "VMS_MEDIAMTX_PUBLISH_PASS": "dev_publish_pass",
            "VMS_MEDIAMTX_READ_USER": "vms_read",
            "VMS_MEDIAMTX_READ_PASS": "dev_read_pass",
            "VMS_STORAGE_BASE_PATH": str(WORK / "core/archive"),
            "MEDIA_SERVER_PAIRS": (
                f"{self.server_a}:{self.app['fs_a']}:{self.app['onvif_a']}:{self.app['logger_a']},"
                f"{self.server_b}:{self.app['fs_b']}:{self.app['onvif_b']}:{self.app['logger_b']}"),
            "DAPR_STATE_STORE_NAME": "statestore",
            "APP_ID": self.app["cfg"],
            "OWN_SERVER_ID": self.server_a,
            "DEMO_CONFIG": "",
            "DEMO_ONVIFSIM_HOST": "127.0.0.1",
            "VMS_LOG_PATH": str(WORK / "core/logs"),
        }
        log("starting VmsCfg")
        self._sidecar("cfg", self.app["cfg"], CFG_PORT, "grpc")
        self._app("cfg", "cfg", [DOTNET, str(ROOT / "dotnet/core/VmsCfg/bin/Debug/net10.0/VmsCfg.dll")],
                  CFG_PORT, cfg_env, ROOT / "dotnet/core/VmsCfg")

        log("starting web_srv")
        web_env = {
            "ASPNETCORE_ENVIRONMENT": "Development",
            "WEB_VMS_PORT": str(WEB_PORT),
            "DAPR_HTTP_PORT": str(DAPR_PORTS["web"][0]),
            "DAPR_GRPC_PORT": str(DAPR_PORTS["web"][1]),
            "DAPR_LOGGER_APP_ID": self.app["logger_a"],
            "DAPR_CFG_APP_ID": self.app["cfg"],
            "DAPR_MAP_APP_ID": self.app["map"],
            "DAPR_UTILS_APP_ID": self.app["utils"],
            "DAPR_SINGLETON_APP_ID": self.app["singleton"],
            "DAPR_PTZ_TRACKING_APP_ID": self.app["ptz"],
            "APP_ID": self.app["web"],
            "PUBSUB_NAME": "orderpubsub",
            "DAPR_STATE_STORE_NAME": "statestore",
            "VMS_WHEP_SESSION_KEY": "8S4c0cfJ2TWKPRYaZ8OWyevkXfxYqedQq4/54QMcyyU=",
            "VMS_LOG_PATH": str(WORK / "core/logs"),
            "VMS_EDGE_EXPORT_CHUNK_SECONDS": "60",
            "VMS_LIVE_TEST_PLAYER": "",
            "VMS_MAP_TILE_URL": "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
            "VMS_MAP_TILE_ATTRIBUTION": "© OpenStreetMap contributors",
        }
        self._sidecar("web", self.app["web"], WEB_PORT, "http")
        self._app("web", "web", [DOTNET, str(ROOT / "dotnet/web/web_srv.Server/bin/Debug/net10.0/web_srv.Server.dll")],
                  WEB_PORT, web_env, ROOT / "dotnet/web/web_srv.Server")
        # Wait until the gateway has loaded the pairing (it retries every 5 s).
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            try:
                body = http_json("GET", "/api/health", timeout=5)
                if isinstance(body, dict) and body.get("ok"):
                    break
            except Failed:
                pass
            time.sleep(0.5)
        else:
            raise Failed("web_srv did not become healthy")
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            log_text = (WORK / "logs/web.log").read_text(errors="replace") if \
                (WORK / "logs/web.log").exists() else ""
            if "Server/FS pairing loaded from VmsCfg" in log_text:
                break
            time.sleep(0.5)
        else:
            raise Failed("web_srv did not load the FS pairing")

        # Node A (local processes, node role with its own database block).
        log("starting node A (native)")
        fs_a_env = self._vmsfs_env("a", self.app["fs_a"], FS_A_PORT, PG_NODE_A_PORT)
        self._sidecar("fs_a", self.app["fs_a"], FS_A_PORT, "grpc")
        self._app("fs_a", "fs-a", [DOTNET, str(ROOT / "dotnet/video/VmsFs/bin/Debug/net10.0/VmsFs.dll")],
                  FS_A_PORT, fs_a_env, ROOT / "dotnet/video/VmsFs")
        self._sidecar("vms_a", self.server_a, VMS_A_PORT, "grpc")
        vms_a_env = self._vms_env("a", self.server_a, VMS_A_PORT)
        self._app("vms_a", "vms-a", [str(ROOT / "video_srv/build/vms")],
                  VMS_A_PORT, vms_a_env, WORK)

        # Node B (Docker containers for PostgreSQL, VmsFs and video_srv; sidecars on the host).
        log("starting node B (Docker)")
        self._wait_database("p48-node-b-pg", PG_NODE_B_PORT, "ta_fs")
        self._start_node_b_vmsfs()
        self._sidecar("fs_b", self.app["fs_b"], FS_B_PORT, "grpc")
        self._sidecar("vms_b", self.server_b, VMS_B_PORT, "grpc")
        self._start_node_b_vms()

        # Let mDNS and subscriptions settle, and confirm both FS instances answer fan-out.
        time.sleep(3)
        for name, port in (("fs-a", FS_A_PORT), ("fs-b", FS_B_PORT),
                           ("vms-a", VMS_A_PORT), ("vms-b", VMS_B_PORT)):
            require(self._port_open(port), f"{name} is not listening on {port}")
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            if "paired: fs" in (WORK / "logs/vms-a.log").read_text(errors="replace"):
                break
            time.sleep(0.5)
        else:
            raise Failed(f"vms-a did not pair with its FS:\n{self._log_tail('vms-a')}")
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            if "paired: fs" in docker_logs("p48-node-b-vms"):
                break
            time.sleep(0.5)
        else:
            raise Failed(f"vms-b did not pair with its FS:\n{docker_logs('p48-node-b-vms')}")

    def _wait_database(self, container: str, port: int, db: str) -> None:
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            r = subprocess.run(
                ["docker", "exec", container, "psql", "-h", "127.0.0.1", "-p", "5432",
                 "-U", "postgres", "-d", db, "-Atc", "select 1"],
                capture_output=True, text=True)
            if r.returncode == 0:
                return
            time.sleep(0.5)
        raise Failed(f"{container}/{db} not queryable")

    def _port_open(self, port: int) -> bool:
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.5):
                return True
        except OSError:
            return False

    def _log_tail(self, name: str, lines: int = 60) -> str:
        path = WORK / "logs" / f"{name}.log"
        try:
            return "\n".join(path.read_text(errors="replace").splitlines()[-lines:])
        except OSError:
            return ""

    def _start_node_b_vmsfs(self) -> None:
        # Inside the container VmsFs listens on loopback:25139; socat publishes it as
        # 0.0.0.0:25138 for the host sidecar and forwards the sidecar's two ports to the host.
        env = self._vmsfs_env("b", self.app["fs_b"], FS_B_PORT, PG_NODE_B_PORT,
                              pg_host="host.docker.internal")
        env["POSTGRES_FS_PORT"] = str(PG_NODE_B_PORT)
        env["FS_VMS_PORT"] = "25139"
        inner = (
            "socat TCP-LISTEN:25138,bind=0.0.0.0,reuseaddr,fork TCP:127.0.0.1:25139 & "
            "socat TCP-LISTEN:23606,bind=127.0.0.1,reuseaddr,fork TCP:host.docker.internal:23606 & "
            "socat TCP-LISTEN:29037,bind=127.0.0.1,reuseaddr,fork TCP:host.docker.internal:29037 & "
            "exec dotnet VmsFs.dll")
        args = ["docker", "run", "-d", "--name", "p48-node-b-vmsfs",
                "-p", f"127.0.0.1:{FS_B_PORT}:25138",
                "--user", f"{os.getuid()}:{os.getgid()}",
                "-v", f"{WORK}:{WORK}",
                "--entrypoint", "/bin/sh"]
        for k, v in env.items():
            args += ["-e", f"{k}={v}"]
        args += [VMSFS_NET_IMAGE, "-c", inner]
        run(args)
        self.containers_started.append("p48-node-b-vmsfs")
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            if self._port_open(FS_B_PORT):
                deadline2 = time.monotonic() + 30
                while time.monotonic() < deadline2:
                    text = docker_logs("p48-node-b-vmsfs")
                    if "VmsFs: using database 'ta_fs' on host 'host.docker.internal'" in text:
                        return
                    time.sleep(0.5)
                raise Failed(f"node B VmsFs did not log its database selection:\n{docker_logs('p48-node-b-vmsfs')}")
            time.sleep(0.5)
        raise Failed(f"node B VmsFs did not listen on {FS_B_PORT}:\n{docker_logs('p48-node-b-vmsfs')}")

    def _start_node_b_vms(self) -> None:
        # video_srv takes its listen address as argv[1]; forward its Dapr gRPC port to the host
        # sidecar, and publish the app port for that sidecar.
        env = self._vms_env("b", self.server_b, VMS_B_PORT)
        inner = (
            "socat TCP-LISTEN:29038,bind=127.0.0.1,reuseaddr,fork TCP:host.docker.internal:29038 & "
            f"exec ./vms 0.0.0.0:{VMS_B_PORT}")
        args = ["docker", "run", "-d", "--name", "p48-node-b-vms",
                "-p", f"127.0.0.1:{VMS_B_PORT}:{VMS_B_PORT}",
                "--user", f"{os.getuid()}:{os.getgid()}",
                "-v", f"{WORK}:{WORK}",
                "--entrypoint", "/bin/sh"]
        for k, v in env.items():
            args += ["-e", f"{k}={v}"]
        args += [VMS_NET_IMAGE, "-c", inner]
        run(args)
        self.containers_started.append("p48-node-b-vms")
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            if self._port_open(VMS_B_PORT):
                return
            time.sleep(0.5)
        raise Failed(f"node B video_srv did not listen on {VMS_B_PORT}:\n{docker_logs('p48-node-b-vms')}")

    # ── configuration and verification ──────────────────────────────────────────────────────

    def configure_cameras(self) -> None:
        log("configuring storages and cameras")
        for storage_id, node in ((self.storage_a, "a"), (self.storage_b, "b")):
            root = str(WORK / f"node-{node}/archive")
            (WORK / f"node-{node}/archive").mkdir(parents=True, exist_ok=True)
            resp = http_json("POST", "/api/storage", {
                "storageId": storage_id,
                "rootPath": root,
                "reservedBytes": 1024 * 1024 * 1024,
                "disabled": False,
            })
            expect_ok(resp, f"add storage {storage_id}")

        profiles = http_json("GET", "/api/recording-profiles")
        require(isinstance(profiles, list), f"unexpected recording profiles response: {profiles}")
        prealarm = next((p for p in profiles if p.get("id") == PREALARM_PROFILE_ID), None)
        require(prealarm is not None, "built-in Pre-alarm profile is missing")

        for cam, server, onvif_port, path in (
            (self.cam_a, self.server_a, 8101, "master/h264"),
            (self.cam_b, self.server_b, 8103, "master2/h264"),
        ):
            rtsp_host = "127.0.0.1" if cam == self.cam_a else "host.docker.internal"
            resp = http_json("POST", "/api/live/cameras", {
                "cameraId": cam,
                "name": f"plan48 {server}",
                "serverId": server,
                "enabled": True,
                "onvifConn": {
                    "ip": "127.0.0.1",
                    "port": onvif_port,
                    "xaddr": f"http://127.0.0.1:{onvif_port}/onvif/device_service",
                },
                "cred": {"user": "admin", "pass": "admin"},
                "hasTelemetry": False,
                "streams": [{
                    "streamName": "main",
                    "profileToken": "",
                    "path": f"rtsp://{rtsp_host}:8560/{path}",
                    "webRtc": False,
                    "recordingProfile": prealarm,
                }],
            })
            expect_ok(resp, f"add camera {cam}")
            resp = http_json("PUT", f"/api/storage/set_camera_storages/{cam}",
                             [{"cameraId": cam, "storageId":
                               self.storage_a if cam == self.cam_a else self.storage_b,
                               "priority": 0}])
            expect_ok(resp, f"assign storage to {cam}")

    def wait_for_clips(self, timeout: float = 120) -> None:
        log("waiting for recorded segments from both nodes")
        deadline = time.monotonic() + timeout
        counts = {"a": 0, "b": 0}
        while time.monotonic() < deadline:
            counts["a"] = int(scalar("p48-node-a-pg", PG_NODE_A_PORT, "ta_fs",
                f"select count(*) from clips where camera_id='{self.cam_a}' and end_ts is not null and size_bytes > 0"))
            counts["b"] = int(scalar("p48-node-b-pg", PG_NODE_B_PORT, "ta_fs",
                f"select count(*) from clips where camera_id='{self.cam_b}' and end_ts is not null and size_bytes > 0"))
            if counts["a"] > 0 and counts["b"] > 0:
                log(f"clips recorded: node A={counts['a']}, node B={counts['b']}")
                return
            time.sleep(1)
        raise Failed(
            f"no clips within {timeout:.0f}s: node A={counts['a']}, node B={counts['b']}\n"
            f"--- vms-a ---\n{self._log_tail('vms-a')}\n--- vms-b ---\n{self._log_tail('vms-b')}\n"
            f"--- fs-a ---\n{self._log_tail('fs-a')}\n--- fs-b ---\n{docker_logs('p48-node-b-vmsfs')}\n"
            f"--- vms-b container ---\n{docker_logs('p48-node-b-vms')}")

    def verify_isolation(self) -> None:
        log("checking database and archive isolation")
        core_has_ta_fs = scalar("p48-core-pg", PG_CORE_PORT, "postgres",
                                "select count(*) from pg_database where datname='ta_fs'")
        require(core_has_ta_fs == "0", "the core PostgreSQL unexpectedly has a ta_fs database")

        for container, port, own_cam, other_cam, label in (
            ("p48-node-a-pg", PG_NODE_A_PORT, self.cam_a, self.cam_b, "node A"),
            ("p48-node-b-pg", PG_NODE_B_PORT, self.cam_b, self.cam_a, "node B"),
        ):
            own = int(scalar(container, port, "ta_fs",
                             f"select count(*) from clips where camera_id='{own_cam}'"))
            foreign = int(scalar(container, port, "ta_fs",
                                 f"select count(*) from clips where camera_id='{other_cam}'"))
            require(own > 0, f"{label} has no clips of its own camera")
            require(foreign == 0, f"{label} ta_fs contains {foreign} clip(s) of the other node's camera")
            log(f"{label} ta_fs: own clips={own}, foreign=0")

        for node, own_cam, other_cam in (("a", self.cam_a, self.cam_b),
                                         ("b", self.cam_b, self.cam_a)):
            root = WORK / f"node-{node}/archive"
            files = [p for p in root.rglob("*") if p.is_file()]
            own_files = [p for p in files if own_cam in p.parts or own_cam in str(p)]
            foreign_files = [p for p in files if other_cam in str(p)]
            require(own_files and all(p.stat().st_size > 0 for p in own_files),
                    f"node {node.upper()} archive has no non-empty clip files of {own_cam}: {files[:5]}")
            require(not foreign_files,
                    f"node {node.upper()} archive contains files of the other camera: {foreign_files[:3]}")
            log(f"node {node.upper()} archive: {len(own_files)} file(s), foreign=0")

    def verify_web_fanout(self) -> None:
        log("checking retention, per-camera routing and global fan-out through web_srv")

        # Two retention events with the exact same timestamp, one in each node database. They
        # also make the pre-alarm clips retained, so the per-camera listing can see them.
        alarm_start = (datetime.now(timezone.utc) - timedelta(seconds=12)).isoformat(
            timespec="microseconds").replace("+00:00", "Z")
        event_a = f"plan48-{self.tag}-event-a"
        event_b = f"plan48-{self.tag}-event-b"
        for cam, event_id in ((self.cam_a, event_a), (self.cam_b, event_b)):
            resp = http_json("POST", "/api/fs/events", {
                "eventId": event_id,
                "cameraId": cam,
                "streamName": "main",
                "alarmStartTs": alarm_start,
                "timeoutSeconds": 300,
                "raiseAlarm": False,
            })
            expect_ok(resp, f"retain event {event_id}")

        for container, port, own_event in (
            ("p48-node-a-pg", PG_NODE_A_PORT, event_a),
            ("p48-node-b-pg", PG_NODE_B_PORT, event_b),
        ):
            rows = psql(container, port, "ta_fs",
                        "select event_id from retention_events order by event_id;")
            require(rows == [own_event],
                    f"{container} retention_events should hold only {own_event}, got {rows}")

        for cam in (self.cam_a, self.cam_b):
            resp = http_json("POST", "/api/fs/recordings", {"cameraId": cam, "limit": 50})
            reqs = (resp or {}).get("recordings") or []
            require(reqs, f"no recordings returned for {cam}")
            require(all(cam in (r.get("filePath") or "") for r in reqs),
                    f"recordings for {cam} contain another camera's file: "
                    f"{[r.get('filePath') for r in reqs][:5]}")

        activity = http_json("GET", "/api/fs/activity?limit=200")
        events = (activity or {}).get("events") or []
        cams = {e.get("cameraId") for e in events}
        require(self.cam_a in cams and self.cam_b in cams,
                f"global FS activity does not contain both nodes: {cams}")
        log(f"global FS activity contains both cameras ({len(events)} events)")

        page = http_json("GET", "/api/fs/retention-events?limit=10")
        groups = (page or {}).get("groups") or []
        ids = {g.get("eventId") for g in groups}
        require(ids == {event_a, event_b}, f"global retention events should contain both events, got {ids}")

        # Same-timestamp group pagination: the composite cursor must not lose the second event.
        first = http_json("GET", "/api/fs/retention-events?limit=1")
        first_groups = (first or {}).get("groups") or []
        require(len(first_groups) == 1, f"limit=1 should return one group, got {len(first_groups)}")
        require(first.get("hasMore") is True, f"limit=1 should report hasMore=true: {first}")
        before_alarm = first.get("nextBeforeAlarmStart")
        before_event = first.get("nextBeforeEventId")
        require(before_alarm and before_event,
                f"composite cursor is incomplete: {first}")
        query = urllib.parse.urlencode({
            "limit": 1,
            "before": before_alarm,
            "beforeEventId": before_event,
        })
        second = http_json("GET", f"/api/fs/retention-events?{query}")
        second_groups = (second or {}).get("groups") or []
        require(len(second_groups) == 1, f"second page should return one group, got {len(second_groups)}")
        seen = [first_groups[0].get("eventId"), second_groups[0].get("eventId")]
        require(set(seen) == {event_a, event_b} and len(set(seen)) == 2,
                f"same-timestamp paging lost or duplicated an event: {seen}")
        require(second.get("hasMore") is False, f"last page should report hasMore=false: {second}")
        log("same-timestamp retention events paged across both nodes")

    def verify_core_outage(self) -> None:
        if self.args.skip_fault:
            log("skipping the core PostgreSQL outage check (--skip-fault)")
            return
        log("stopping core PostgreSQL and waiting for both nodes to keep recording")
        before_a = int(scalar("p48-node-a-pg", PG_NODE_A_PORT, "ta_fs",
                              f"select count(*) from clips where camera_id='{self.cam_a}' and end_ts is not null"))
        before_b = int(scalar("p48-node-b-pg", PG_NODE_B_PORT, "ta_fs",
                              f"select count(*) from clips where camera_id='{self.cam_b}' and end_ts is not null"))
        run(["docker", "stop", "p48-core-pg"], timeout=30)
        self.core_stopped = True
        try:
            deadline = time.monotonic() + 75
            after_a = before_a
            after_b = before_b
            while time.monotonic() < deadline:
                after_a = int(scalar("p48-node-a-pg", PG_NODE_A_PORT, "ta_fs",
                                     f"select count(*) from clips where camera_id='{self.cam_a}' and end_ts is not null"))
                after_b = int(scalar("p48-node-b-pg", PG_NODE_B_PORT, "ta_fs",
                                     f"select count(*) from clips where camera_id='{self.cam_b}' and end_ts is not null"))
                if after_a > before_a and after_b > before_b:
                    break
                time.sleep(2)
            require(after_a > before_a and after_b > before_b,
                    f"recording did not continue while core PostgreSQL was down: "
                    f"node A {before_a}->{after_a}, node B {before_b}->{after_b}\n"
                    f"--- vms-a ---\n{self._log_tail('vms-a')}\n--- vms-b ---\n{docker_logs('p48-node-b-vms')}")
            log(f"archives grew while the core database was down: "
                f"node A {before_a}->{after_a}, node B {before_b}->{after_b}")
        finally:
            log("starting core PostgreSQL again")
            run(["docker", "start", "p48-core-pg"], timeout=30)
            self.core_stopped = False
            self._start_pg_ready_only("p48-core-pg", PG_CORE_PORT)
            # VmsCfg and web_srv reconnect lazily; wait briefly for a healthy answer and verify the
            # merged listing is still served.
            deadline = time.monotonic() + 30
            healthy = False
            while time.monotonic() < deadline:
                try:
                    body = http_json("GET", "/api/health", timeout=5)
                    if isinstance(body, dict) and body.get("ok"):
                        healthy = True
                        break
                except Failed:
                    pass
                time.sleep(1)
            if healthy:
                activity = http_json("GET", "/api/fs/activity?limit=200")
                cams = {e.get("cameraId") for e in (activity or {}).get("events") or []}
                require(self.cam_a in cams and self.cam_b in cams,
                        f"after core recovery global activity lost a node: {cams}")
                log("web_srv recovered and still fan-outs over both nodes")
            else:
                log("note: web_srv/VmsCfg did not report healthy within 30 s after core recovery")

    def _start_pg_ready_only(self, name: str, port: int) -> None:
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            r = subprocess.run(
                ["docker", "exec", name, "pg_isready", "-h", "127.0.0.1",
                 "-p", "5432", "-U", "postgres"], capture_output=True, text=True)
            if r.returncode == 0:
                return
            time.sleep(0.5)
        raise Failed(f"PostgreSQL {name} did not come back")

    # ── lifecycle ───────────────────────────────────────────────────────────────────────────

    def run(self) -> None:
        self.prepare()
        self.build_vmsfs_image()
        self.start_onvifsim()
        self.start_infra()
        self.start_services()
        self.configure_cameras()
        self.wait_for_clips()
        self.verify_isolation()
        self.verify_web_fanout()
        self.verify_core_outage()
        log("ALL CHECKS PASSED")

    def cleanup(self) -> None:
        for proc in reversed(self.procs):
            proc.stop()
        for name in reversed(self.containers_started):
            if name == "p48-core-pg" and getattr(self, "core_stopped", False):
                docker_rm(name)
            else:
                docker_rm(name)
        if self.started_sim:
            subprocess.run(
                [sys.executable, str(ROOT / "tests/onvifsim/onvifsim_lab.py"), "down"],
                cwd=ROOT, capture_output=True, text=True)
        if not self.args.keep:
            shutil.rmtree(WORK, ignore_errors=True)
        else:
            log(f"work directory kept at {WORK}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true", help="keep the work directory and its logs")
    parser.add_argument("--skip-build", action="store_true",
                        help="reuse the existing plan48-vmsfs image instead of rebuilding it")
    parser.add_argument("--skip-fault", action="store_true",
                        help="skip the core PostgreSQL outage check")
    args = parser.parse_args()
    h = Harness(args)
    ok = False
    try:
        h.run()
        ok = True
    except Exception as exc:
        if isinstance(exc, Failed):
            print(f"\n[plan48] FAILED: {exc}", file=sys.stderr, flush=True)
        else:
            print("\n[plan48] FAILED with an unexpected error:", file=sys.stderr, flush=True)
            traceback.print_exc()
        for proc in reversed(h.procs):
            proc.stop()
        for name in h.containers_started:
            print(f"--- docker logs {name} ---", file=sys.stderr)
            print(docker_logs(name), file=sys.stderr)
        h.args.keep = True
    finally:
        h.cleanup()
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
