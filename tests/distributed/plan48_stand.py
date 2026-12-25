#!/usr/bin/env python3
"""Plan 48 visual stand: one system in Docker, one node under the F5 debugger.

Topology (the dev infrastructure in Docker is reused, not duplicated):

    ta_vms-postgres-1  127.0.0.1:5432  ta_cfg_stand, ta_map_stand, ta_state_stand
    ta_vms-rabbitmq-1  127.0.0.1:5674
    ta_vms-mediamtx-1  127.0.0.1:8554 / 8889 / 9997

    Docker system (core + node A, all app containers on ta_vms_default, their Dapr sidecars
    sharing each container's network namespace):
      VmsCfg, VmsMap, VmsUtils, VmsLogger, VmsSingleton, VmsPtzTrackingSingleton, web_srv
      node A: VmsFs, video_srv, VmsOnvif, VmsOnvifActors
      node A PostgreSQL (Docker, host port 55532) -> database ta_fs
      node A archive: <work>/node-a/archive

    F5 system (node B, started by the "Plan 48 node 2 (F5)" compound):
      VmsFs-2, video_srv-2, VmsOnvif-2, VmsOnvifActors-2, VmsLogger-2
      node B PostgreSQL (Docker, host port 55533) -> database ta_fs
      node B archive: <work>/node-b/archive
      Its Dapr sidecars run as containers on ta_vms_default; host socat proxies expose the
      F5 processes' loopback ports to those sidecars and the sidecars' ports to the host.

    OnvifSim in Docker (tests/onvifsim/docker-compose.yml): master -> node A, master2 -> node B.

Usage:
    python3 tests/distributed/plan48_stand.py up
    # press F5: "Plan 48 node 2 (F5)"
    python3 tests/distributed/plan48_stand.py check
    python3 tests/distributed/plan48_stand.py down

Requirements: the local Debug build outputs under dotnet/ and video_srv/build/vms (the F5
build), the images already present locally (mcr.microsoft.com/dotnet/aspnet:10.0,
daprio/daprd:latest, treealarm/vms:latest, postgis/postgis:latest), Docker, and the OnvifSim
checkout next to this repository.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import signal
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORK = Path(os.environ.get("PLAN48_STAND_DIR", str(ROOT.parent / "plan48-stand"))).resolve()
DIST = ROOT / "dotnet" / "web" / "web_srv.client" / "dist"

PREFIX = "plan48-stand-"
NETWORK = "ta_vms_default"
CORE_PG = "ta_vms-postgres-1"
CORE_CFG_DB = "ta_cfg_stand"
CORE_MAP_DB = "ta_map_stand"
CORE_STATE_DB = "ta_state_stand"
CORE_DBS = (CORE_CFG_DB, CORE_MAP_DB, CORE_STATE_DB)

NODE_A_PG_PORT = 55532
NODE_B_PG_PORT = 55533
UI_PORT = 5134
ONVIFSIM_API = "http://127.0.0.1:8090"
ONVIFSIM_RTSP_PORT = 8560

DOTNET_IMAGE = "mcr.microsoft.com/dotnet/aspnet:10.0"
DAPRD_IMAGE = "daprio/daprd:latest"
VMS_IMAGE = "treealarm/vms:latest"
PG_IMAGE = "postgis/postgis:latest"

# Sidecar ports and host-forwarding ports for the F5 node (node B). The F5 launch
# configurations in .vscode/launch.json carry the same numbers.
NODE_B_SERVICES: dict[str, dict[str, int | str]] = {
    "vmsfs-2": {
        "app": 5240, "http": 3640, "grpc": 19060, "metrics": 9240, "internal": 19080,
        "proxy": 15240, "protocol": "grpc", "activation": "yes",
    },
    "vms-2": {
        "app": 50100, "http": 3641, "grpc": 19061, "metrics": 9241, "internal": 19081,
        "proxy": 15100, "protocol": "grpc", "activation": "yes",
    },
    "vmsonvif-2": {
        "app": 5241, "http": 3642, "grpc": 19062, "metrics": 9242, "internal": 19082,
        "proxy": 15241, "protocol": "grpc", "activation": "yes",
    },
    "vmsonvif-actors-2": {
        "app": 5242, "http": 3643, "grpc": 19063, "metrics": 9243, "internal": 19083,
        "proxy": 15242, "protocol": "http", "activation": "yes",
    },
    "vmslogger-2": {
        "app": 5243, "http": 3644, "grpc": 19064, "metrics": 9244, "internal": 19084,
        "proxy": 15243, "protocol": "grpc", "activation": "yes",
    },
}

# Docker sidecars (core + node A). `app` is the launch.json configuration name.
DOCKER_SERVICES: list[tuple[str, str, str]] = [
    ("vmscfg", "VmsCfg (.NET)", "dotnet"),
    ("vmsmap", "VmsMap (.NET)", "dotnet"),
    ("vmsutils", "VmsUtils (.NET)", "dotnet"),
    ("vmslogger", "VmsLogger (.NET)", "dotnet"),
    ("vmssingleton", "VmsSingleton (.NET)", "dotnet"),
    ("vmsptztrackingsingleton", "VmsPtzTrackingSingleton (.NET)", "dotnet"),
    ("web-vms", "Backend (.NET)", "web"),
    ("vmsfs", "VmsFs (.NET)", "dotnet"),
    ("vms", "Media Server (C++)", "vms"),
    ("vmsonvif", "VmsOnvif (.NET)", "dotnet"),
    ("vmsonvif-actors", "VmsOnvifActors (.NET)", "dotnet"),
]

TOTAL_STEPS = 12


class Failed(Exception):
    pass


def log(message: str) -> None:
    print(f"[stand48] {message}", flush=True)


def step(number: int, message: str) -> None:
    log(f"({number}/{TOTAL_STEPS}) {message}")


def require(condition: bool, message: str) -> None:
    if not condition:
        raise Failed(message)


def run(cmd: list[str], *, timeout: float = 120, check: bool = True,
        cwd: Path | None = None, input_text: str | None = None) -> subprocess.CompletedProcess:
    result = subprocess.run(
        cmd, cwd=cwd, capture_output=True, text=True, timeout=timeout, input=input_text)
    if check and result.returncode != 0:
        raise Failed(
            f"command failed ({result.returncode}): {' '.join(cmd)}\n"
            f"{result.stdout[-3000:]}\n{result.stderr[-3000:]}")
    return result


def load_jsonc(path: Path) -> dict:
    text = re.sub(r"^\s*//.*$", "", path.read_text(encoding="utf-8"), flags=re.M)
    return json.loads(text)


def expand(value: str) -> str:
    return value.replace("${workspaceFolder}", str(ROOT))


def launch_configs() -> dict[str, dict]:
    data = load_jsonc(ROOT / ".vscode" / "launch.json")
    return {c["name"]: c for c in data["configurations"]}


def config_env(cfg: dict) -> dict[str, str]:
    if "environment" in cfg:
        return {e["name"]: expand(e["value"]) for e in cfg["environment"]}
    return {k: expand(v) for k, v in (cfg.get("env") or {}).items()}


def dapr_sidecars() -> dict[str, dict]:
    """Sidecar settings from dotnet/dapr.yaml, keyed by app id."""
    apps: dict[str, dict] = {}
    current: dict | None = None
    for raw in (ROOT / "dotnet" / "dapr.yaml").read_text().splitlines():
        line = raw.split("#", 1)[0].rstrip()
        if not line.strip():
            continue
        if not line.startswith((" ", "\t")):
            current = None
            continue
        stripped = line.strip()
        if stripped.startswith("- appID:"):
            current = {"appID": stripped.split(":", 1)[1].strip()}
            apps[current["appID"]] = current
            continue
        if current is not None and ":" in stripped:
            key, value = (part.strip() for part in stripped.split(":", 1))
            current[key] = value
    return apps


def host_lan_ip() -> str:
    result = subprocess.run(["hostname", "-I"], capture_output=True, text=True, check=True)
    for candidate in result.stdout.split():
        if re.fullmatch(r"\d+\.\d+\.\d+\.\d+", candidate) and not candidate.startswith("127."):
            return candidate
    raise Failed("could not find a non-loopback IPv4 address for MediaMTX")


def port_is_free(port: int) -> bool:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            sock.bind(("0.0.0.0", port))
        except OSError:
            return False
    return True


def port_open(port: int, host: str = "127.0.0.1") -> bool:
    try:
        with socket.create_connection((host, port), timeout=0.4):
            return True
    except OSError:
        return False


def wait_port(port: int, timeout: float = 60, host: str = "127.0.0.1") -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if port_open(port, host):
            return
        time.sleep(0.25)
    raise Failed(f"{host}:{port} did not open within {timeout:.0f}s")


def http_json(method: str, path: str, body: object | None = None,
              timeout: float = 20) -> object:
    url = f"http://127.0.0.1:{UI_PORT}{path}"
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"} if body is not None else {}
    req = urllib.request.Request(url, data=data, method=method, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read()
            return json.loads(raw) if raw else None
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode(errors="replace")
        raise Failed(f"{method} {path} -> HTTP {exc.code}: {detail[:1500]}")
    except urllib.error.URLError as exc:
        raise Failed(f"{method} {path} failed: {exc}")


def expect_ok(body: object, what: str) -> None:
    if isinstance(body, dict) and body.get("success") is False:
        raise Failed(f"{what} refused: {body.get('message') or body}")


def http_answer(port: int, timeout: float = 1.0) -> bool:
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{port}/", timeout=timeout) as resp:
            return resp.status == 200
    except Exception:
        return False


def wait_http(port: int, timeout: float = 60) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if http_answer(port):
            return
        time.sleep(0.25)
    raise Failed(f"metrics port {port} did not answer within {timeout:.0f}s")


def docker_rm(name: str) -> None:
    subprocess.run(["docker", "rm", "-f", "-v", name], capture_output=True, text=True)


def docker_container_running(name: str) -> bool:
    r = subprocess.run(["docker", "inspect", "-f", "{{.State.Running}}", name],
                       capture_output=True, text=True)
    return r.returncode == 0 and r.stdout.strip() == "true"


def docker_logs(name: str, lines: int = 80) -> str:
    r = subprocess.run(["docker", "logs", "--tail", str(lines), name],
                       capture_output=True, text=True, timeout=30)
    return (r.stdout + r.stderr)[-4000:]


def remove_stand_containers() -> None:
    r = subprocess.run(["docker", "ps", "-aq", "--filter", f"name=^{PREFIX}"],
                       capture_output=True, text=True)
    names = [n for n in r.stdout.splitlines() if n.strip()]
    if names:
        subprocess.run(["docker", "rm", "-f", "-v", *names], capture_output=True, text=True)


def stop_socat_proxies() -> None:
    matches = list((WORK / "node-b").glob("*.socat.pid")) if (WORK / "node-b").is_dir() else []
    for pid_file in matches:
        try:
            pid = int(pid_file.read_text().strip())
            os.killpg(pid, signal.SIGTERM)
        except (ValueError, OSError):
            pass
        pid_file.unlink(missing_ok=True)


def socat_proxy_running(name: str) -> bool:
    pid_file = WORK / "node-b" / f"{name}.socat.pid"
    if not pid_file.exists():
        return False
    try:
        pid = int(pid_file.read_text().strip())
        os.kill(pid, 0)
        return True
    except (ValueError, OSError):
        return False


def ensure_network() -> None:
    r = subprocess.run(["docker", "network", "inspect", NETWORK], capture_output=True, text=True)
    if r.returncode != 0:
        raise Failed(
            f"Docker network '{NETWORK}' does not exist. Start the dev infrastructure first:\n"
            "  docker compose up -d postgres rabbitmq mediamtx")


def ensure_infra() -> None:
    needed = ["ta_vms-postgres-1", "ta_vms-rabbitmq-1", "ta_vms-mediamtx-1"]
    if not all(docker_container_running(n) for n in needed):
        log("starting the dev infrastructure in Docker (postgres, rabbitmq, mediamtx, db-init)")
        run(["docker", "compose", "up", "-d", "postgres", "rabbitmq", "mediamtx", "db-init"],
            cwd=ROOT, timeout=180)
    require(docker_container_running("ta_vms-postgres-1"), "ta_vms-postgres-1 is not running")
    require(docker_container_running("ta_vms-rabbitmq-1"), "ta_vms-rabbitmq-1 is not running")
    require(docker_container_running("ta_vms-mediamtx-1"), "ta_vms-mediamtx-1 is not running")
    wait_port(5432)
    wait_port(5674)
    ensure_network()


def require_images() -> None:
    for image, hint in (
        (DOTNET_IMAGE, "pull it"),
        (DAPRD_IMAGE, "docker pull daprio/daprd:latest"),
        (VMS_IMAGE, "docker pull treealarm/vms:latest"),
        (PG_IMAGE, "docker pull postgis/postgis:latest"),
    ):
        r = subprocess.run(["docker", "image", "inspect", image], capture_output=True)
        if r.returncode != 0:
            raise Failed(f"Docker image {image} is missing; {hint}")
    for path in (
        ROOT / "dotnet/core/VmsCfg/bin/Debug/net10.0/VmsCfg.dll",
        ROOT / "dotnet/core/VmsMap/bin/Debug/net10.0/VmsMap.dll",
        ROOT / "dotnet/video/VmsFs/bin/Debug/net10.0/VmsFs.dll",
        ROOT / "dotnet/video/VmsUtils/bin/Debug/net10.0/VmsUtils.dll",
        ROOT / "dotnet/core/VmsLogger/bin/Debug/net10.0/VmsLogger.dll",
        ROOT / "dotnet/core/VmsSingleton/bin/Debug/net10.0/VmsSingleton.dll",
        ROOT / "dotnet/video/VmsPtzTrackingSingleton/bin/Debug/net10.0/VmsPtzTrackingSingleton.dll",
        ROOT / "dotnet/web/web_srv.Server/bin/Debug/net10.0/web_srv.Server.dll",
        ROOT / "dotnet/integrations/VmsOnvif/bin/Debug/net10.0/VmsOnvif.dll",
        ROOT / "dotnet/integrations/VmsOnvifActors/bin/Debug/net10.0/VmsOnvifActors.dll",
        ROOT / "video_srv/build/vms",
        DIST / "index.html",
    ):
        if not path.exists():
            raise Failed(
                f"missing build output: {path}\n"
                "Build the solution first (F5's build:all or: dotnet build dotnet/ta_vms.sln)")


def core_psql(sql: str) -> None:
    run(["docker", "exec", CORE_PG, "psql", "-h", "127.0.0.1", "-p", "5432",
         "-U", "postgres", "-d", "postgres", "-v", "ON_ERROR_STOP=1", "-c", sql], timeout=60)


def sql_literal(value: str) -> str:
    return "'" + value.replace("'", "''") + "'"


def reset_core_databases() -> None:
    for db in CORE_DBS:
        core_psql(f"DROP DATABASE IF EXISTS {db} WITH (FORCE);")
        core_psql(f"CREATE DATABASE {db};")


def psql_scalar(container: str, db: str, sql: str) -> str:
    r = subprocess.run(
        ["docker", "exec", container, "psql", "-h", "127.0.0.1", "-p", "5432",
         "-U", "postgres", "-d", db, "-At", "-F", "|", "-c", sql],
        capture_output=True, text=True, timeout=30)
    if r.returncode != 0:
        raise Failed(f"psql on {container}/{db} failed: {r.stderr[-1500:]}")
    return "\n".join(line for line in r.stdout.splitlines() if line != "")


def start_node_postgres(name: str, host_port: int) -> None:
    docker_rm(name)
    log(f"starting node PostgreSQL {name} on 127.0.0.1:{host_port}")
    run(["docker", "run", "-d", "--name", name,
         "--network", NETWORK,
         "-p", f"{host_port}:5432",
         "-v", f"{ROOT / 'scripts'}:/init:ro",
         "-e", "POSTGRES_USER=postgres", "-e", "POSTGRES_PASSWORD=postgres",
         PG_IMAGE], timeout=60)
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        r = subprocess.run(
            ["docker", "exec", name, "pg_isready", "-h", "127.0.0.1", "-p", "5432",
             "-U", "postgres"], capture_output=True, text=True)
        if r.returncode == 0:
            break
        time.sleep(0.5)
    else:
        raise Failed(f"PostgreSQL {name} did not become ready:\n{docker_logs(name)}")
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
            f"prepare-databases.sh did not create ta_fs on {name}: {r.stdout} {r.stderr}")


def write_components() -> None:
    components = WORK / "components"
    components.mkdir(parents=True, exist_ok=True)
    state = (ROOT / "init_files/dapr_components/docker/statestore.yaml").read_text()
    state = state.replace("database=ta_state ", f"database={CORE_STATE_DB} ")
    (components / "statestore.yaml").write_text(state)
    pubsub = (ROOT / "init_files/dapr_components/docker/orderpubsub.yaml").read_text()
    (components / "orderpubsub.yaml").write_text(pubsub)


def prepare_workdir() -> None:
    shutil.rmtree(WORK, ignore_errors=True)
    for d in (
        WORK / "components",
        WORK / "logs",
        WORK / "node-a/archive", WORK / "node-a/exports",
        WORK / "node-b/archive", WORK / "node-b/exports",
    ):
        d.mkdir(parents=True, exist_ok=True)


def start_onvifsim() -> None:
    if port_open(8090):
        log("OnvifSim is already running on port 8090")
        return
    log("starting OnvifSim in Docker and loading the yard world")
    result = subprocess.run(
        [sys.executable, str(ROOT / "tests/onvifsim/onvifsim_lab.py"), "up"],
        cwd=ROOT, capture_output=True, text=True, timeout=900)
    (WORK / "logs/onvifsim-up.log").write_text(result.stdout + result.stderr)
    require(result.returncode == 0,
            f"OnvifSim up failed; see {WORK / 'logs/onvifsim-up.log'}")
    wait_port(8090, timeout=30)
    wait_port(ONVIFSIM_RTSP_PORT, timeout=30)


def image_for(kind: str) -> str:
    return VMS_IMAGE if kind == "vms" else DOTNET_IMAGE


def app_env(key: str, launch_name: str) -> dict[str, str]:
    cfg = launch_configs()[launch_name]
    env = config_env(cfg)
    lan = host_lan_ip()
    env["VMS_LOG_PATH"] = str(WORK / "logs")
    if key == "vmscfg":
        env.update({
            "POSTGRES_HOST": "postgres",
            "POSTGRES_PORT": "5432",
            "POSTGRES_USER": "postgres",
            "POSTGRES_PASSWORD": "postgres",
            "POSTGRES_CFG_DB": CORE_CFG_DB,
            "VMS_STORAGE_BASE_PATH": "",
            "VMS_MTX_HOST": lan,
            "MEDIA_SERVER_PAIRS": (
                "vms:vmsfs:vmsonvif:vmslogger,"
                "vms-2:vmsfs-2:vmsonvif-2:vmslogger-2"),
            "DEMO_CONFIG": "",
            "OWN_SERVER_ID": "vms",
        })
    elif key == "vmsmap":
        env.update({
            "POSTGRES_HOST": "postgres",
            "POSTGRES_PORT": "5432",
            "POSTGRES_USER": "postgres",
            "POSTGRES_PASSWORD": "postgres",
            "POSTGRES_MAP_DB": CORE_MAP_DB,
        })
    elif key == "web-vms":
        env.update({
            "KEYCLOAK_URL": "",
            "ASPNETCORE_WEBROOT": "/wwwroot",
        })
    elif key == "vmsfs":
        env.update({
            "TAVMS_ROLE": "node",
            "POSTGRES_FS_HOST": "host.docker.internal",
            "POSTGRES_FS_PORT": str(NODE_A_PG_PORT),
            "POSTGRES_FS_USER": "postgres",
            "POSTGRES_FS_PASSWORD": "postgres",
            "POSTGRES_FS_DB": "ta_fs",
            "APP_ID": "vmsfs",
            "VMS_STORAGE_BASE_PATH": str(WORK / "node-a/archive"),
            "VMS_EXPORT_BASE_PATH": str(WORK / "node-a/exports"),
        })
        for shared in ("POSTGRES_HOST", "POSTGRES_PORT", "POSTGRES_USER", "POSTGRES_PASSWORD"):
            env.pop(shared, None)
    elif key == "vms":
        env.update({
            "APP_ID": "vms",
            "GRPC_VMS_PORT": "50051",
            "DAPR_GRPC_PORT": "19038",
            "DAPR_CFG_APP_ID": "vmscfg",
            "DAPR_UTILS_APP_ID": "vmsutils",
            "DAPR_STATE_STORE_NAME": "statestore",
            "PUBSUB_NAME": "orderpubsub",
            "VMS_STORAGE_BASE_PATH": str(WORK / "node-a/archive"),
            "VMS_EXPORT_BASE_PATH": str(WORK / "node-a/exports"),
            "VMS_WEBRTC_RTSP_BASE_URL": f"rtsp://vms_publish:dev_publish_pass@{lan}:8554",
            "VMS_MTX_HOST": lan,
            "VMS_SOURCE_LIVENESS_PERIOD_SECONDS": "15",
            "VMS_STREAM_STATS_PERIOD_SECONDS": "15",
            "VMS_DEBUG_ENTITY_STATE_SECONDS": "0",
        })
    elif key == "vmsonvif":
        env["OWN_SERVER_ID"] = "vms"
        env["APP_ID"] = "vmsonvif"
    elif key == "vmsonvif-actors":
        env["OWN_SERVER_ID"] = "vms"
        env["APP_ID"] = "vmsonvif-actors"
    return env


def start_app_container(key: str, launch_name: str, kind: str, sidecar: dict) -> tuple[str, str]:
    container = f"{PREFIX}{key}"
    cfg = launch_configs()[launch_name]
    env = app_env(key, launch_name)
    cmd = ["docker", "run", "-d", "--name", container,
           "--network", NETWORK,
           "--user", f"{os.getuid()}:{os.getgid()}",
           "--add-host", "host.docker.internal:host-gateway",
           "-v", f"{ROOT}:{ROOT}:ro",
           "-v", f"{WORK}:{WORK}"]
    if key == "web-vms":
        cmd += ["-v", f"{DIST}:/wwwroot:ro"]
    # Publish metrics so the host can probe the sidecar's readiness; only the gateway's app port
    # needs to be reachable by the browser.
    metrics = int(sidecar["metricsPort"])
    cmd += ["-p", f"127.0.0.1:{metrics}:{metrics}"]
    if key == "web-vms":
        cmd += ["-p", f"127.0.0.1:{UI_PORT}:{UI_PORT}"]
    for k, v in env.items():
        cmd += ["-e", f"{k}={v}"]
    if kind == "vms":
        cmd += [VMS_IMAGE]
    else:
        program = expand(cfg["program"])
        cwd = expand(cfg["cwd"])
        cmd += ["-w", cwd, "--entrypoint", "dotnet", DOTNET_IMAGE, program]
    run(cmd, timeout=60)
    ip = run(["docker", "inspect", "-f",
              f"{{{{(index .NetworkSettings.Networks \"{NETWORK}\").IPAddress}}}}",
              container]).stdout.strip()
    require(bool(ip), f"could not determine the container IP of {container}")
    return container, ip


def start_sidecar_shared(key: str, sidecar: dict, app_container: str, app_ip: str) -> str:
    container = f"{PREFIX}{key}-dapr"
    docker_rm(container)
    cmd = ["docker", "run", "-d", "--name", container,
           "--network", f"container:{app_container}",
           "-e", f"DAPR_HOST_IP={app_ip}",
           "-v", f"{WORK / 'components'}:/components:ro",
           "--entrypoint", "/daprd", DAPRD_IMAGE]
    cmd += daprd_args(sidecar, app_port=int(sidecar["appPort"]),
                      protocol=sidecar.get("appProtocol", "http"),
                      app_channel_address=None)
    run(cmd, timeout=60)
    wait_http(int(sidecar["metricsPort"]), timeout=45)
    return container


def daprd_args(sidecar: dict, *, app_port: int, protocol: str,
               app_channel_address: str | None) -> list[str]:
    args = [
        "-app-id", sidecar["appID"],
        "-app-port", str(app_port),
        "-app-protocol", protocol,
        "-dapr-http-port", str(sidecar["daprHTTPPort"]),
        "-dapr-grpc-port", str(sidecar["daprGRPCPort"]),
        "-dapr-internal-grpc-port", str(sidecar["daprInternalGRPCPort"]),
        "-metrics-port", str(sidecar["metricsPort"]),
        "-dapr-listen-addresses", "0.0.0.0",
        "-dapr-internal-grpc-listen-address", "0.0.0.0",
        "-resources-path", "/components",
    ]
    if app_channel_address:
        args += ["-app-channel-address", app_channel_address]
    app_id = sidecar["appID"]
    if app_id in ("vmsonvif", "vmsonvif-actors", "vmssingleton",
                  "vmsonvif-2", "vmsonvif-actors-2"):
        args += ["-placement-host-address", "host.docker.internal:50005",
                 "-scheduler-host-address", "host.docker.internal:50006"]
    return args


def container_port_open(container: str, port: int) -> bool:
    r = subprocess.run(
        ["docker", "exec", container, "/usr/bin/bash", "-c",
         f"timeout 1 bash -c '</dev/tcp/127.0.0.1/{port}'"],
        capture_output=True, text=True, timeout=10)
    return r.returncode == 0


def wait_app_port(container: str, port: int, timeout: float = 60) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if not docker_container_running(container):
            raise Failed(f"{container} exited:\n{docker_logs(container)}")
        if container_port_open(container, port):
            return
        time.sleep(0.3)
    raise Failed(f"{container} did not open port {port}:\n{docker_logs(container)}")


def start_docker_services() -> None:
    sidecars = dapr_sidecars()
    by_app = {sidecar["appID"]: sidecar for sidecar in sidecars.values()}

    # VmsCfg first: the other services retry until it answers, but the camera list and the
    # node registry come from it, and web_srv's initial server pairing needs it.
    ordered = sorted(DOCKER_SERVICES, key=lambda item: 0 if item[0] == "vmscfg" else 1)
    for key, launch_name, kind in ordered:
        sidecar = by_app.get(key)
        require(sidecar is not None, f"app id '{key}' is missing from dotnet/dapr.yaml")
        log(f"starting Docker app {key} ({launch_name})")
        app_container, ip = start_app_container(key, launch_name, kind, sidecar)
        start_sidecar_shared(key, sidecar, app_container, ip)
        app_port = int(sidecar["appPort"])
        if key != "web-vms":
            wait_app_port(app_container, app_port)
        if key == "vmscfg":
            log("VmsCfg is up")


def node_b_sidecars_up() -> None:
    ensure_network()
    components = WORK / "components"
    require((components / "statestore.yaml").exists(),
            "the stand is not prepared: run 'python3 tests/distributed/plan48_stand.py up' first")
    (WORK / "node-b").mkdir(parents=True, exist_ok=True)
    (WORK / "logs").mkdir(parents=True, exist_ok=True)

    # Recreate the proxies and sidecars so a stale static IP or an old image never lingers.
    stop_socat_proxies()
    for app_id in NODE_B_SERVICES:
        docker_rm(f"{PREFIX}node-b-{app_id}")

    for app_id, spec in NODE_B_SERVICES.items():
        proxy_port = int(spec["proxy"])
        app_port_value = int(spec["app"])
        if not port_is_free(proxy_port):
            raise Failed(f"port {proxy_port} for the node-2 sidecar proxy is already in use")
        log_file = (WORK / "logs" / f"socat-{app_id}.log").open("ab")
        # Do not expose the proxy port until the F5 process is actually listening: Dapr treats an
        # open app port as "application discovered" and would initialise without its subscriptions.
        script = (
            f"while ! timeout 0.2 bash -c '</dev/tcp/127.0.0.1/{app_port_value}' 2>/dev/null; "
            "do sleep 0.2; done; "
            f"exec socat TCP-LISTEN:{proxy_port},bind=0.0.0.0,reuseaddr,fork "
            f"TCP:127.0.0.1:{app_port_value}"
        )
        proc = subprocess.Popen(
            ["bash", "-c", script],
            stdout=log_file, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
            start_new_session=True)
        (WORK / "node-b" / f"{app_id}.socat.pid").write_text(str(proc.pid))

    for app_id, spec in NODE_B_SERVICES.items():
        container = f"{PREFIX}node-b-{app_id}"
        cmd = ["docker", "run", "-d", "--name", container,
               "--network", NETWORK,
               "--add-host", "host.docker.internal:host-gateway",
               "-v", f"{components}:/components:ro",
               "-p", f"127.0.0.1:{spec['http']}:{spec['http']}",
               "-p", f"127.0.0.1:{spec['grpc']}:{spec['grpc']}",
               "-p", f"127.0.0.1:{spec['metrics']}:{spec['metrics']}",
               "--entrypoint", "/daprd", DAPRD_IMAGE]
        cmd += daprd_args(
            {
                "appID": app_id,
                "daprHTTPPort": spec["http"],
                "daprGRPCPort": spec["grpc"],
                "daprInternalGRPCPort": spec["internal"],
                "metricsPort": spec["metrics"],
            },
            app_port=int(spec["proxy"]),
            protocol=str(spec["protocol"]),
            app_channel_address="host.docker.internal",
        )
        run(cmd, timeout=60)
        wait_http(int(spec["metrics"]), timeout=45)
    log("node B sidecars are running; start the 'Plan 48 node 2 (F5)' compound")


def node_b_sidecars_down() -> None:
    stop_socat_proxies()
    for app_id in NODE_B_SERVICES:
        docker_rm(f"{PREFIX}node-b-{app_id}")
    log("node B sidecars stopped")


def wait_web_ready(timeout: float = 90) -> None:
    deadline = time.monotonic() + timeout
    last_error = ""
    while time.monotonic() < deadline:
        try:
            body = http_json("GET", "/api/health", timeout=5)
            if isinstance(body, dict) and body.get("ok"):
                return
            last_error = str(body)
        except Exception as exc:
            last_error = str(exc)
        time.sleep(0.5)
    raise Failed(f"web_srv did not become healthy: {last_error}")


def configure_cameras() -> None:
    log("configuring the two storages and the two cameras")
    profiles = http_json("GET", "/api/recording-profiles")
    require(isinstance(profiles, list), f"unexpected recording profiles response: {profiles}")
    continuous = next(
        (p for p in profiles if p.get("id") == "00000000-0000-0000-0000-000000000001"),
        None)
    require(continuous is not None, "built-in Continuous recording profile is missing")

    mtx_servers = http_json("GET", "/api/media-mtx/servers")
    require(isinstance(mtx_servers, list) and mtx_servers,
            f"no MediaMTX server is configured: {mtx_servers}")
    mtx = next((s for s in mtx_servers if not s.get("serverId")), mtx_servers[0])
    mtx_id = mtx.get("id")
    require(bool(mtx_id), f"MediaMTX server has no id: {mtx}")

    storage_a = "11111111-1111-4111-8111-111111111111"
    storage_b = "22222222-2222-4222-8222-222222222222"
    for storage_id, root in (
        (storage_a, WORK / "node-a/archive"),
        (storage_b, WORK / "node-b/archive"),
    ):
        root.mkdir(parents=True, exist_ok=True)
        expect_ok(http_json("POST", "/api/storage", {
            "storageId": storage_id,
            "rootPath": str(root),
            "reservedBytes": 1024 * 1024 * 1024,
            "disabled": False,
        }), f"add storage {storage_id}")

    camera_a = "aaaaaaaa-1111-4111-8111-111111111111"
    camera_b = "bbbbbbbb-2222-4222-8222-222222222222"
    for camera_id, server_id, onvif_host, onvif_port, rtsp, name, storage_id in (
        (camera_a, "vms", "host.docker.internal", 8101,
         "rtsp://host.docker.internal:8560/master/h264", "stand node A master", storage_a),
        (camera_b, "vms-2", "127.0.0.1", 8103,
         "rtsp://127.0.0.1:8560/master2/h264", "stand node B master2", storage_b),
    ):
        expect_ok(http_json("POST", "/api/live/cameras", {
            "cameraId": camera_id,
            "name": name,
            "serverId": server_id,
            "enabled": True,
            "onvifConn": {
                "ip": onvif_host,
                "port": onvif_port,
                "xaddr": f"http://{onvif_host}:{onvif_port}/onvif/device_service",
            },
            "cred": {"user": "admin", "pass": "admin"},
            "mediaMtxServerId": mtx_id,
            "hasTelemetry": False,
            "streams": [{
                "streamName": "main",
                "profileToken": "",
                "path": rtsp,
                "webRtc": True,
                "recordingProfile": continuous,
            }],
        }), f"add camera {camera_id}")
        expect_ok(http_json("PUT", f"/api/storage/set_camera_storages/{camera_id}",
                            [{"cameraId": camera_id, "storageId": storage_id, "priority": 0}]),
                  f"assign storage to {camera_id}")


def wait_node_a_clip(timeout: float = 120) -> None:
    log("waiting for node A to record its first clip")
    camera_a = "aaaaaaaa-1111-4111-8111-111111111111"
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        r = subprocess.run(
            ["docker", "exec", f"{PREFIX}node-a-pg", "psql", "-h", "127.0.0.1", "-p", "5432",
             "-U", "postgres", "-d", "ta_fs", "-Atc",
             f"select count(*) from clips where camera_id='{camera_a}' and end_ts is not null and size_bytes > 0"],
            capture_output=True, text=True)
        if r.returncode == 0 and int(r.stdout.strip() or "0") > 0:
            log("node A has recorded a clip into its own ta_fs and archive")
            return
        time.sleep(1)
    raise Failed(
        "node A recorded no clips within the timeout\n"
        f"--- vms ---\n{docker_logs(f'{PREFIX}vms')}\n"
        f"--- vmsfs ---\n{docker_logs(f'{PREFIX}vmsfs')}")


def check(clip_timeout: float = 0) -> None:
    camera_a = "aaaaaaaa-1111-4111-8111-111111111111"
    camera_b = "bbbbbbbb-2222-4222-8222-222222222222"
    deadline = time.monotonic() + clip_timeout if clip_timeout > 0 else time.monotonic()
    while True:
        counts = {}
        for label, container, cam in (
            ("node A", f"{PREFIX}node-a-pg", camera_a),
            ("node B", f"{PREFIX}node-b-pg", camera_b),
        ):
            if not docker_container_running(container):
                counts[label] = "database container is not running"
                continue
            table = psql_scalar(container, "ta_fs",
                                "select coalesce(to_regclass('public.clips')::text, '')")
            if not table:
                counts[label] = "0 (schema not migrated yet — start the F5 node 2 compound)"
                continue
            counts[label] = psql_scalar(
                container, "ta_fs",
                f"select count(*) from clips where camera_id='{cam}' and end_ts is not null and size_bytes > 0")
        if clip_timeout == 0 or all(
                counts[label].isdigit() and int(counts[label]) > 0 for label in ("node A", "node B")):
            break
        if time.monotonic() >= deadline:
            break
        time.sleep(2)
    for label, key in (("node A", "node-a"), ("node B", "node-b")):
        archive = WORK / key / "archive"
        files = [p for p in archive.rglob("*") if p.is_file()] if archive.exists() else []
        size = sum(p.stat().st_size for p in files)
        if counts[label].isdigit():
            log(f"{label}: {counts[label]} finished clip(s) in ta_fs; "
                f"{len(files)} archive file(s), {size} bytes under {archive}")
        else:
            log(f"{label}: {counts[label]}; "
                f"{len(files)} archive file(s), {size} bytes under {archive}")
    try:
        activity = http_json("GET", "/api/fs/activity?limit=50")
        events = (activity or {}).get("events") or []
        log(f"web_srv UI: http://127.0.0.1:{UI_PORT}  "
            f"(FS activity lists {len(events)} event(s))")
    except Exception as exc:
        log(f"web_srv UI check failed: {exc}")


def down() -> None:
    node_b_sidecars_down()
    remove_stand_containers()
    stop_socat_proxies()
    log("stand stopped (OnvifSim and the dev infrastructure containers were left running)")


def up() -> None:
    require_images()
    ensure_infra()
    step(1, "stopping any previous stand containers")
    down()
    remove_stand_containers()
    step(2, "preparing the work directory")
    prepare_workdir()
    step(3, "resetting stand databases on Postgres")
    reset_core_databases()
    step(4, "writing Dapr components for the stand")
    write_components()
    step(5, "starting node A and node B PostgreSQL containers")
    start_node_postgres(f"{PREFIX}node-a-pg", NODE_A_PG_PORT)
    start_node_postgres(f"{PREFIX}node-b-pg", NODE_B_PG_PORT)
    step(6, "starting OnvifSim in Docker")
    start_onvifsim()
    step(7, "starting the Docker system (core + node A)")
    start_docker_services()
    step(8, "waiting for web_srv")
    wait_web_ready(timeout=90)
    step(9, "provisioning storages and cameras")
    configure_cameras()
    step(10, "waiting for node A to record")
    wait_node_a_clip(timeout=120)
    step(11, "starting node B sidecars for F5")
    node_b_sidecars_up()
    step(12, "stand is ready")
    check()
    print()
    log(f"Open the UI: http://127.0.0.1:{UI_PORT}")
    log("Now press F5 and choose the compound 'Plan 48 node 2 (F5)'.")
    log("After node B starts, run: python3 tests/distributed/plan48_stand.py check --wait 120")
    log("Stop everything with:      python3 tests/distributed/plan48_stand.py down")
    log(f"Work directory:            {WORK}")


def main() -> int:
    parser = argparse.ArgumentParser(description=documentation())
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("up", help="bring up the Docker system, OnvifSim, databases and node B sidecars")
    sub.add_parser("down", help="stop the stand containers, sidecars and host proxies")
    sub.add_parser("start", help="alias for up")
    p_check = sub.add_parser("check", help="report clip counts and archive files of both nodes")
    p_check.add_argument("--wait", type=float, default=0, help="wait up to this many seconds for both nodes")
    p_node = sub.add_parser("node-b-sidecars", help="start or stop only the F5 node B sidecars")
    p_node.add_argument("action", choices=["up", "down"])
    args = parser.parse_args()

    try:
        if args.command in ("up", "start"):
            up()
        elif args.command == "down":
            down()
        elif args.command == "check":
            check(args.wait)
        elif args.command == "node-b-sidecars":
            if args.action == "up":
                node_b_sidecars_up()
            else:
                node_b_sidecars_down()
    except Failed as exc:
        print(f"[stand48] FAILED: {exc}", file=sys.stderr, flush=True)
        return 1
    return 0


def documentation() -> str:
    return "Plan 48 visual stand: Docker system + F5 node B"


if __name__ == "__main__":
    sys.exit(main())
