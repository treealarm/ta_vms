#!/usr/bin/env python3
"""Plan 48 visual stand: the standard F5 full stack plus a second node in Docker.

Topology (the dev infrastructure in Docker is reused, not duplicated):

    ta_vms-postgres-1  127.0.0.1:5432  ta_cfg, ta_map, ta_state, ta_fs, ta_analytics
    ta_vms-rabbitmq-1  127.0.0.1:5674
    ta_vms-mediamtx-1  127.0.0.1:8554 / 8889 / 9997

    Host, started by the standard VS Code compound "Full stack (F5)":
      core: VmsCfg, VmsMap, VmsUtils, VmsLogger, VmsSingleton, VmsPtzTrackingSingleton,
            web_srv (5134), Vite (5173)
      node A ("vms"): VmsFs, video_srv, VmsOnvif, VmsOnvifActors, VmsLogger, VmsAnalytics
      node A writes its archive under <repo>/../media_storage and its clips into the core
      PostgreSQL's ta_fs database.

    Docker node B (containers on ta_vms_default, their Dapr sidecars sharing each container's
    network namespace):
      VmsFs-2, video_srv-2, VmsOnvif-2, VmsOnvifActors-2, VmsLogger-2
      node B PostgreSQL (Docker, host port 55533) -> database ta_fs
      node B archive: <work>/node-b/archive

    Sidecar discovery across the host/Docker boundary uses Consul (the same resolver a real
    distributed deployment uses), started for the stand. While the stand's run file exists,
    F5's sidecars run from <work>/f5/dapr.yaml with DAPR_HOST_IP set to the host's LAN address;
    the stand's Consul and the F5 run file are removed again by `down`.

    OnvifSim in Docker (tests/onvifsim/docker-compose.yml): master -> node A, master2 -> node B.

Usage:
    python3 tests/distributed/plan48_stand.py up
    # press F5 and choose "Full stack (F5)" when prompted
    python3 tests/distributed/plan48_stand.py complete   # only if `up` timed out waiting for F5
    python3 tests/distributed/plan48_stand.py check --wait 120
    python3 tests/distributed/plan48_stand.py down

`up` backs up the dev databases into <work>/backup and resets them for a clean stand, then
starts Consul, node B's PostgreSQL and OnvifSim, and waits for the F5 full stack. Once VmsCfg and
web_srv answer, it provisions the two storages and cameras, starts node B's containers, and waits
until both nodes have recorded a clip into their own ta_fs.

Requirements: Docker; the images mcr.microsoft.com/dotnet/aspnet:10.0, daprio/daprd:latest,
treealarm/vms:latest, postgis/postgis:latest and hashicorp/consul:latest; the local Debug build
outputs under dotnet/ (and video_srv/build/vms for F5); the OnvifSim checkout next to this
repository; and the dev Keycloak on localhost:8080 with admin/admin (F5's backend uses it).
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
MEDIA_STORAGE = (ROOT.parent / "media_storage").resolve()

PREFIX = "plan48-stand-"
NETWORK = "ta_vms_default"
CORE_PG = "ta_vms-postgres-1"
CORE_DBS = ("ta_cfg", "ta_map", "ta_state", "ta_fs", "ta_analytics")

NODE_B_PG_PORT = 55533
UI_PORT = 5134
VITE_PORT = 5173
CONSUL_PORT = 8500
ONVIFSIM_API = "http://127.0.0.1:8090"
ONVIFSIM_RTSP_PORT = 8560

CAMERA_A = "aaaaaaaa-1111-4111-8111-111111111111"
CAMERA_B = "bbbbbbbb-2222-4222-8222-222222222222"
STORAGE_B = "22222222-2222-4222-8222-222222222222"
STORAGE_A_FALLBACK = "11111111-1111-4111-8111-111111111111"

DOTNET_IMAGE = "mcr.microsoft.com/dotnet/aspnet:10.0"
DAPRD_IMAGE = "daprio/daprd:latest"
VMS_IMAGE = "treealarm/vms:latest"
PG_IMAGE = "postgis/postgis:latest"
CONSUL_IMAGE = "hashicorp/consul:latest"

NODE_B_SERVICES: dict[str, dict[str, int | str]] = {
    "vmsfs-2": {
        "app": 5240, "http": 3640, "grpc": 19060, "metrics": 9240, "internal": 19080,
        "protocol": "grpc",
    },
    "vms-2": {
        "app": 50100, "http": 3641, "grpc": 19061, "metrics": 9241, "internal": 19081,
        "protocol": "grpc",
    },
    "vmsonvif-2": {
        "app": 5241, "http": 3642, "grpc": 19062, "metrics": 9242, "internal": 19082,
        "protocol": "grpc",
    },
    "vmsonvif-actors-2": {
        "app": 5242, "http": 3643, "grpc": 19063, "metrics": 9243, "internal": 19083,
        "protocol": "http",
    },
    "vmslogger-2": {
        "app": 5243, "http": 3644, "grpc": 19064, "metrics": 9244, "internal": 19084,
        "protocol": "grpc",
    },
}

# Start the file service before the media server so the first RetainEvent has somewhere to go.
NODE_B_ORDER = ("vmsfs-2", "vmsonvif-2", "vmsonvif-actors-2", "vmslogger-2", "vms-2")

NODE_B_PROGRAMS: dict[str, tuple[str, str]] = {
    "vmsfs-2": ("dotnet/video/VmsFs/bin/Debug/net10.0/VmsFs.dll", "dotnet/video/VmsFs"),
    "vmsonvif-2": ("dotnet/integrations/VmsOnvif/bin/Debug/net10.0/VmsOnvif.dll",
                   "dotnet/integrations/VmsOnvif"),
    "vmsonvif-actors-2": (
        "dotnet/integrations/VmsOnvifActors/bin/Debug/net10.0/VmsOnvifActors.dll",
        "dotnet/integrations/VmsOnvifActors"),
    "vmslogger-2": ("dotnet/core/VmsLogger/bin/Debug/net10.0/VmsLogger.dll",
                    "dotnet/core/VmsLogger"),
}

TOKEN: str | None = None


class Failed(Exception):
    pass


def log(message: str) -> None:
    print(f"[stand48] {message}", flush=True)


def step(number: int, message: str) -> None:
    log(f"({number}) {message}")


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


def host_lan_ip() -> str:
    result = subprocess.run(["hostname", "-I"], capture_output=True, text=True, check=True)
    for candidate in result.stdout.split():
        if re.fullmatch(r"\d+\.\d+\.\d+\.\d+", candidate) and not candidate.startswith("127."):
            return candidate
    raise Failed("could not find a non-loopback IPv4 address")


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
              timeout: float = 20, auth: bool = True) -> object:
    url = f"http://127.0.0.1:{UI_PORT}{path}"
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"} if body is not None else {}
    if auth and TOKEN:
        headers["Authorization"] = f"Bearer {TOKEN}"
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


def remove_stand_containers(keep: set[str] | None = None) -> None:
    r = subprocess.run(["docker", "ps", "-a", "--format", "{{.Names}}",
                        "--filter", f"name=^{PREFIX}"],
                       capture_output=True, text=True)
    names = [n.strip() for n in r.stdout.splitlines()
             if n.strip() and (not keep or n.strip() not in keep)]
    if names:
        subprocess.run(["docker", "rm", "-f", "-v", *names], capture_output=True, text=True)


def stop_legacy_proxies() -> None:
    """Kills the socat proxies an earlier version of this stand started for F5 node B."""
    node_b = WORK / "node-b"
    if not node_b.is_dir():
        return
    for pid_file in node_b.glob("*.socat.pid"):
        try:
            os.killpg(int(pid_file.read_text().strip()), signal.SIGTERM)
        except (ValueError, OSError):
            pass
        pid_file.unlink(missing_ok=True)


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
        (CONSUL_IMAGE, "docker pull hashicorp/consul:latest"),
    ):
        r = subprocess.run(["docker", "image", "inspect", image], capture_output=True)
        if r.returncode != 0:
            raise Failed(f"Docker image {image} is missing; {hint}")


def require_node_b_builds() -> None:
    for relative in (
        "dotnet/video/VmsFs/bin/Debug/net10.0/VmsFs.dll",
        "dotnet/integrations/VmsOnvif/bin/Debug/net10.0/VmsOnvif.dll",
        "dotnet/integrations/VmsOnvifActors/bin/Debug/net10.0/VmsOnvifActors.dll",
        "dotnet/core/VmsLogger/bin/Debug/net10.0/VmsLogger.dll",
    ):
        if not (ROOT / relative).exists():
            raise Failed(
                f"missing build output: {ROOT / relative}\n"
                "Let F5's build:all finish first (or run: dotnet build dotnet/ta_vms.sln)")


def core_psql(sql: str) -> None:
    run(["docker", "exec", CORE_PG, "psql", "-h", "127.0.0.1", "-p", "5432",
         "-U", "postgres", "-d", "postgres", "-v", "ON_ERROR_STOP=1", "-c", sql], timeout=60)


def core_database_exists(db: str) -> bool:
    r = subprocess.run(
        ["docker", "exec", CORE_PG, "psql", "-h", "127.0.0.1", "-p", "5432", "-U", "postgres",
         "-d", "postgres", "-Atc",
         f"select 1 from pg_database where datname='{db}'"],
        capture_output=True, text=True, timeout=30)
    return r.returncode == 0 and r.stdout.strip() == "1"


def backup_core_databases() -> None:
    stamp = time.strftime("%Y%m%d-%H%M%S")
    backup_dir = WORK / "backup" / f"{stamp}-{os.getpid()}"
    backup_dir.mkdir(parents=True, exist_ok=True)
    for db in CORE_DBS:
        if not core_database_exists(db):
            continue
        r = subprocess.run(
            ["docker", "exec", CORE_PG, "pg_dump", "-U", "postgres", "-d", db],
            capture_output=True, timeout=180)
        if r.returncode != 0:
            raise Failed(f"pg_dump of {db} failed: {r.stderr.decode(errors='replace')[-1500:]}")
        path = backup_dir / f"{db}.sql"
        path.write_bytes(r.stdout)
        log(f"backed up {db} to {path}")
    (WORK / "backup" / "active").write_text(str(backup_dir) + "\n")


def reset_core_databases() -> None:
    for db in CORE_DBS:
        core_psql(f"DROP DATABASE IF EXISTS {db} WITH (FORCE);")
        core_psql(f"CREATE DATABASE {db};")


def restore_core_databases() -> None:
    active = WORK / "backup" / "active"
    if not active.exists():
        return
    backup_dir = Path(active.read_text().strip())
    require(backup_dir.is_dir(), f"the backup directory is missing: {backup_dir}")
    log(f"restoring the dev databases from {backup_dir}")
    for db in CORE_DBS:
        core_psql(f"DROP DATABASE IF EXISTS {db} WITH (FORCE);")
        core_psql(f"CREATE DATABASE {db};")
        dump = backup_dir / f"{db}.sql"
        if not dump.exists():
            continue
        with dump.open("rb") as handle:
            r = subprocess.run(
                ["docker", "exec", "-i", CORE_PG, "psql", "-h", "127.0.0.1", "-p", "5432",
                 "-U", "postgres", "-d", db, "-v", "ON_ERROR_STOP=1", "-q"],
                stdin=handle, capture_output=True, timeout=300)
        if r.returncode != 0:
            raise Failed(
                f"restoring {db} failed: {r.stderr.decode(errors='replace')[-1500:]}")
    active.unlink(missing_ok=True)
    log("dev databases restored")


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
    log(f"starting node B PostgreSQL {name} on 0.0.0.0:{host_port}")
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


def consul_healthy_services(app_id: str) -> list[object]:
    url = f"http://127.0.0.1:{CONSUL_PORT}/v1/health/service/{app_id}?passing=true"
    with urllib.request.urlopen(url, timeout=3) as resp:
        entries = json.loads(resp.read())
    return entries if isinstance(entries, list) else []


def wait_consul_healthy(app_id: str, timeout: float = 40) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            if consul_healthy_services(app_id):
                return
        except Exception:
            pass
        time.sleep(0.5)
    raise Failed(f"{app_id} did not become healthy in Consul within {timeout:.0f}s")


def write_components(lan: str) -> None:
    components = WORK / "components"
    components.mkdir(parents=True, exist_ok=True)
    state = (ROOT / "init_files/dapr_components/statestore.yaml").read_text()
    require("host=localhost" in state, "statestore.yaml no longer has host=localhost to replace")
    (components / "statestore.yaml").write_text(state.replace("host=localhost", f"host={lan}"))
    pubsub = (ROOT / "init_files/dapr_components/orderpubsub.yaml").read_text()
    require("@localhost:5674" in pubsub,
            "orderpubsub.yaml no longer has @localhost:5674 to replace")
    (components / "orderpubsub.yaml").write_text(
        pubsub.replace("@localhost:5674", f"@{lan}:5674"))


def write_consul_config(path: Path, lan: str, name: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(
        f"""apiVersion: dapr.io/v1alpha1
kind: Configuration
metadata:
  name: {name}
spec:
  nameResolution:
    component: "consul"
    configuration:
      client:
        address: "{lan}:{CONSUL_PORT}"
      selfRegister: true
      selfDeregister: true
      useCache: true
""")


def parse_dapr_yaml() -> list[dict[str, str]]:
    apps: list[dict[str, str]] = []
    current: dict[str, str] | None = None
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
            apps.append(current)
            continue
        if current is not None and ":" in stripped:
            key, value = (part.strip() for part in stripped.split(":", 1))
            current[key] = value
    return apps


def write_f5_stand_files(lan: str) -> None:
    f5 = WORK / "f5"
    f5.mkdir(parents=True, exist_ok=True)
    write_consul_config(f5 / "dapr-config.yaml", lan, "plan48-f5")
    apps = parse_dapr_yaml()
    require(len(apps) > 0, "dotnet/dapr.yaml declared no apps")
    lines = [
        "version: 1",
        "common:",
        f'  resourcesPath: "{ROOT / "init_files" / "dapr_components"}"',
        f'  configFilePath: "{f5 / "dapr-config.yaml"}"',
        "apps:",
    ]
    for app in apps:
        first = True
        for key, value in app.items():
            if key == "appDirPath":
                value = str((ROOT / "dotnet" / value).resolve())
                value = f'"{value}"'
            prefix = "  - " if first else "    "
            lines.append(f"{prefix}{key}: {value}")
            first = False
    (f5 / "dapr.yaml").write_text("\n".join(lines) + "\n")
    (f5 / "dapr.env").write_text(f"DAPR_HOST_IP={lan}\n")


def prepare_workdir() -> None:
    if WORK.exists():
        for child in WORK.iterdir():
            if child.name == "backup":
                continue
            if child.is_dir():
                shutil.rmtree(child, ignore_errors=True)
            else:
                child.unlink(missing_ok=True)
    for d in (
        WORK / "backup",
        WORK / "components",
        WORK / "logs",
        WORK / "node-b/archive",
        WORK / "node-b/exports",
        WORK / "f5",
    ):
        d.mkdir(parents=True, exist_ok=True)
    MEDIA_STORAGE.mkdir(parents=True, exist_ok=True)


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


def start_consul() -> None:
    container = f"{PREFIX}consul"
    docker_rm(container)
    log(f"starting Consul on 0.0.0.0:{CONSUL_PORT} for sidecar name resolution")
    run(["docker", "run", "-d", "--name", container,
         "--network", NETWORK,
         "-p", f"{CONSUL_PORT}:8500",
         CONSUL_IMAGE,
         "agent", "-dev", "-client=0.0.0.0", "-ui=false",
         "-dns-port=-1", "-grpc-port=-1"], timeout=60)
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(
                    f"http://127.0.0.1:{CONSUL_PORT}/v1/status/leader", timeout=1) as resp:
                if resp.read().decode().strip() not in ("", '""'):
                    return
        except Exception:
            pass
        time.sleep(0.25)
    raise Failed(f"Consul did not elect a leader:\n{docker_logs(container)}")


def ensure_login(force: bool = False) -> None:
    global TOKEN
    if TOKEN and not force:
        return
    url = f"http://127.0.0.1:{UI_PORT}/api/auth/login"
    data = json.dumps({"username": "admin", "password": "admin"}).encode()
    req = urllib.request.Request(
        url, data=data, method="POST", headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            body = json.loads(resp.read())
            token = body.get("access_token") if isinstance(body, dict) else None
            require(bool(token), f"login returned no access_token: {body}")
            TOKEN = token
    except urllib.error.HTTPError as exc:
        if exc.code == 503:
            TOKEN = None
            log("web_srv authentication is disabled; continuing without a token")
            return
        detail = exc.read().decode(errors="replace")
        raise Failed(f"login as admin/admin failed: HTTP {exc.code}: {detail[:500]}")
    except urllib.error.URLError as exc:
        raise Failed(f"login failed: {exc}")


def wait_stack_ready(timeout: float) -> None:
    log("waiting for the F5 full stack")
    log("Start it now: F5 -> 'Full stack (F5)'. The stand continues automatically when it is up.")
    deadline = time.monotonic() + timeout
    last_error = "web_srv did not answer yet"
    while time.monotonic() < deadline:
        if port_open(UI_PORT):
            try:
                health = http_json("GET", "/api/health", timeout=5, auth=False)
                if isinstance(health, dict) and health.get("ok"):
                    try:
                        registered = consul_healthy_services("vmscfg")
                    except Exception as exc:
                        registered = []
                        last_error = f"Consul is not answerable: {exc}"
                    if not registered:
                        last_error = (
                            "web_srv answers, but vmscfg is not registered in the stand's "
                            "Consul; the F5 sidecars were started before the stand prepared its "
                            "run file — stop F5 and start 'Full stack (F5)' again")
                        time.sleep(1)
                        continue
                    try:
                        ensure_login()
                        log("F5 full stack is up")
                        return
                    except Failed as exc:
                        last_error = str(exc)
                else:
                    last_error = f"health is not ok yet: {health}"
            except Failed as exc:
                last_error = str(exc)
        time.sleep(1)
    raise Failed(
        f"the F5 full stack did not come up within {timeout:.0f}s ({last_error}).\n"
        "The stand is prepared: press F5 -> 'Full stack (F5)', then run:\n"
        "  python3 tests/distributed/plan48_stand.py complete")


def configure_cameras(lan: str) -> None:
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
    if mtx.get("host") != lan:
        updated = dict(mtx)
        updated["host"] = lan
        if updated.get("webrtcHost") in ("localhost", "127.0.0.1"):
            updated["webrtcHost"] = lan
        expect_ok(http_json("PUT", "/api/media-mtx/servers", updated),
                  f"update MediaMTX server host to {lan}")
        log(f"MediaMTX server host set to {lan}")

    storages = http_json("GET", "/api/storage")
    require(isinstance(storages, list), f"unexpected storages response: {storages}")
    storage_a = next(
        (s for s in storages
         if isinstance(s.get("rootPath"), str)
         and Path(s["rootPath"]).resolve() == MEDIA_STORAGE),
        None)
    if storage_a is None:
        expect_ok(http_json("POST", "/api/storage", {
            "storageId": STORAGE_A_FALLBACK,
            "rootPath": str(MEDIA_STORAGE),
            "reservedBytes": 1024 * 1024 * 1024,
            "disabled": False,
        }), "add storage A")
        storage_a = {"storageId": STORAGE_A_FALLBACK}
    storage_a_id = storage_a.get("storageId")
    require(bool(storage_a_id), f"storage A has no id: {storage_a}")

    node_b_archive = WORK / "node-b/archive"
    node_b_archive.mkdir(parents=True, exist_ok=True)
    expect_ok(http_json("POST", "/api/storage", {
        "storageId": STORAGE_B,
        "rootPath": str(node_b_archive),
        "reservedBytes": 1024 * 1024 * 1024,
        "disabled": False,
    }), f"add storage {STORAGE_B}")

    for camera_id, server_id, onvif_port, rtsp_path, name, storage_id in (
        (CAMERA_A, "vms", 8101, "master/h264", "stand node a master", storage_a_id),
        (CAMERA_B, "vms-2", 8103, "master2/h264", "stand node b master2", STORAGE_B),
    ):
        expect_ok(http_json("POST", "/api/live/cameras", {
            "cameraId": camera_id,
            "name": name,
            "serverId": server_id,
            "enabled": True,
            "onvifConn": {
                "ip": lan,
                "port": onvif_port,
                "xaddr": f"http://{lan}:{onvif_port}/onvif/device_service",
            },
            "cred": {"user": "admin", "pass": "admin"},
            "mediaMtxServerId": mtx_id,
            "hasTelemetry": False,
            "streams": [{
                "streamName": "main",
                "profileToken": "",
                "path": f"rtsp://{lan}:{ONVIFSIM_RTSP_PORT}/{rtsp_path}",
                "webRtc": True,
                "recordingProfile": continuous,
            }],
        }), f"add camera {camera_id}")
        expect_ok(http_json("PUT", f"/api/storage/set_camera_storages/{camera_id}",
                            [{"cameraId": camera_id, "storageId": storage_id, "priority": 0}]),
                  f"assign storage to {camera_id}")


def node_b_env(app_id: str, lan: str) -> dict[str, str]:
    logs = str(WORK / "logs")
    archive = str(WORK / "node-b/archive")
    exports = str(WORK / "node-b/exports")
    base = {"ASPNETCORE_ENVIRONMENT": "Development", "VMS_LOG_PATH": logs}
    if app_id == "vmsfs-2":
        return {
            **base,
            "TAVMS_ROLE": "node",
            "POSTGRES_FS_HOST": "host.docker.internal",
            "POSTGRES_FS_PORT": str(NODE_B_PG_PORT),
            "POSTGRES_FS_USER": "postgres",
            "POSTGRES_FS_PASSWORD": "postgres",
            "POSTGRES_FS_DB": "ta_fs",
            "FS_VMS_PORT": "5240",
            "DAPR_HTTP_PORT": "3640",
            "DAPR_GRPC_PORT": "19060",
            "DAPR_CFG_APP_ID": "vmscfg",
            "PUBSUB_NAME": "orderpubsub",
            "APP_ID": app_id,
            "VMS_STORAGE_BASE_PATH": archive,
            "VMS_EXPORT_BASE_PATH": exports,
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
        }
    if app_id == "vms-2":
        return {
            **base,
            "DEBUGINFOD_URLS": "",
            "LIBVA_DRIVER_NAME": "iHD",
            "LIBVA_DRIVERS_PATH": "/usr/lib/x86_64-linux-gnu/dri",
            "VMS_STORAGE_BASE_PATH": archive,
            "VMS_EXPORT_BASE_PATH": exports,
            "GRPC_VMS_PORT": "50100",
            "APP_ID": app_id,
            "DAPR_GRPC_PORT": "19061",
            "DAPR_CFG_APP_ID": "vmscfg",
            "DAPR_UTILS_APP_ID": "vmsutils",
            "DAPR_STATE_STORE_NAME": "statestore",
            "PUBSUB_NAME": "orderpubsub",
            "VMS_WEBRTC_RTSP_BASE_URL":
                f"rtsp://vms_publish:dev_publish_pass@{lan}:8554",
            "VMS_SOURCE_LIVENESS_PERIOD_SECONDS": "15",
            "VMS_STREAM_STATS_PERIOD_SECONDS": "15",
            "VMS_DEBUG_ENTITY_STATE_SECONDS": "0",
            "VMS_MTX_HOST": lan,
        }
    if app_id == "vmsonvif-2":
        return {
            **base,
            "ONVIF_SRV_PORT": "5241",
            "DAPR_HTTP_PORT": "3642",
            "DAPR_GRPC_PORT": "19062",
            "DAPR_CFG_APP_ID": "vmscfg",
            "PUBSUB_NAME": "orderpubsub",
            "DAPR_STATE_STORE_NAME": "statestore",
            "APP_ID": app_id,
            "DAPR_PTZ_TRACKING_APP_ID": "vmsptztrackingsingleton",
            "OWN_SERVER_ID": "vms-2",
        }
    if app_id == "vmsonvif-actors-2":
        return {
            **base,
            "ONVIF_ACTORS_PORT": "5242",
            "DAPR_HTTP_PORT": "3643",
            "DAPR_GRPC_PORT": "19063",
            "APP_ID": app_id,
            "OWN_SERVER_ID": "vms-2",
        }
    if app_id == "vmslogger-2":
        return {
            **base,
            "LOGGER_VMS_PORT": "5243",
            "DAPR_HTTP_PORT": "3644",
            "DAPR_GRPC_PORT": "19064",
            "APP_ID": app_id,
        }
    raise Failed(f"unknown node B app id {app_id}")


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


def start_node_b_sidecar(app_id: str, spec: dict[str, int | str],
                         app_container: str, lan: str) -> None:
    container = f"{app_container}-dapr"
    docker_rm(container)
    cmd = [
        "docker", "run", "-d", "--name", container,
        "--network", f"container:{app_container}",
        "-e", f"DAPR_HOST_IP={lan}",
        "-v", f"{WORK / 'components'}:/components:ro",
        "-v", f"{WORK / 'node-b/dapr-config.yaml'}:/config/dapr-config.yaml:ro",
        "--entrypoint", "/daprd", DAPRD_IMAGE,
    ]
    cmd += [
        "-app-id", app_id,
        "-app-port", str(spec["app"]),
        "-app-protocol", str(spec["protocol"]),
        "-dapr-http-port", str(spec["http"]),
        "-dapr-grpc-port", str(spec["grpc"]),
        "-dapr-internal-grpc-port", str(spec["internal"]),
        "-metrics-port", str(spec["metrics"]),
        "-dapr-internal-grpc-listen-address", "0.0.0.0",
        "-resources-path", "/components",
        "-config", "/config/dapr-config.yaml",
        "-scheduler-host-address", f"{lan}:50006",
    ]
    if app_id in ("vmsonvif-2", "vmsonvif-actors-2"):
        cmd += ["-placement-host-address", f"{lan}:50005"]
    run(cmd, timeout=60)
    wait_http(int(spec["metrics"]), timeout=60)


def start_node_b(lan: str) -> None:
    require_node_b_builds()
    for app_id in NODE_B_ORDER:
        spec = NODE_B_SERVICES[app_id]
        container = f"{PREFIX}node-b-{app_id}"
        docker_rm(container)
        docker_rm(f"{container}-dapr")
        env = node_b_env(app_id, lan)
        cmd = [
            "docker", "run", "-d", "--name", container,
            "--network", NETWORK,
            "--user", f"{os.getuid()}:{os.getgid()}",
            "--add-host", "host.docker.internal:host-gateway",
            "-v", f"{ROOT}:{ROOT}:ro",
            "-v", f"{WORK}:{WORK}",
            # The sidecar shares this container's network namespace: these mappings are what
            # lets the host and the other containers reach its internal gRPC and HTTP ports.
            "-p", f"127.0.0.1:{spec['metrics']}:{spec['metrics']}",
            "-p", f"0.0.0.0:{spec['http']}:{spec['http']}",
            "-p", f"0.0.0.0:{spec['internal']}:{spec['internal']}",
        ]
        for key, value in env.items():
            cmd += ["-e", f"{key}={value}"]
        # The sidecar shares this namespace and can only start after the container exists;
        # wait for its gRPC port before the application starts so the app always finds its
        # sidecar, as it does under F5 where sidecars start first.
        wait_for_sidecar = (
            "until timeout 0.2 bash -c '</dev/tcp/127.0.0.1/%d' 2>/dev/null; "
            "do sleep 0.2; done; ") % int(spec["grpc"])
        if app_id == "vms-2":
            cmd += ["--entrypoint", "/usr/bin/bash", VMS_IMAGE,
                    "-c", wait_for_sidecar + "exec ./vms"]
        else:
            program, cwd = NODE_B_PROGRAMS[app_id]
            cmd += ["-w", str(ROOT / cwd), "--entrypoint", "/usr/bin/bash", DOTNET_IMAGE,
                    "-c", wait_for_sidecar + f"exec dotnet {ROOT / program}"]
        log(f"starting Docker node B app {app_id}")
        run(cmd, timeout=60)
        start_node_b_sidecar(app_id, spec, container, lan)
        wait_app_port(container, int(spec["app"]))
        if app_id == "vmsfs-2":
            # video_srv resolves VmsFs by app id through Consul; waiting for VmsFs' own check to
            # pass once avoids its first liveness/retention calls failing while it starts.
            wait_consul_healthy("vmsfs-2", timeout=40)


def wait_clip(container: str, label: str, camera_id: str, timeout: float = 120) -> None:
    log(f"waiting for {label} to record its first clip")
    deadline = time.monotonic() + timeout
    last = "database did not answer"
    while time.monotonic() < deadline:
        if container.startswith(PREFIX) and not docker_container_running(container):
            details = ""
            if label == "node B":
                details = (f"\n--- node-b vms-2 ---\n{docker_logs(f'{PREFIX}node-b-vms-2')}"
                           f"\n--- node-b vmsfs-2 ---\n{docker_logs(f'{PREFIX}node-b-vmsfs-2')}")
            raise Failed(f"{label} database container is not running{details}")
        try:
            table = psql_scalar(container, "ta_fs",
                                "select coalesce(to_regclass('public.clips')::text, '')")
            if not table:
                last = "schema not migrated yet"
            else:
                count = psql_scalar(
                    container, "ta_fs",
                    f"select count(*) from clips where camera_id='{camera_id}' "
                    "and end_ts is not null and size_bytes > 0")
                if count.isdigit() and int(count) > 0:
                    log(f"{label} has recorded a clip into its own ta_fs and archive")
                    return
                last = f"{count} finished clip(s) so far"
        except Failed as exc:
            last = str(exc)
        time.sleep(1)
    details = ""
    if label == "node B":
        details = (f"\n--- node-b vms-2 ---\n{docker_logs(f'{PREFIX}node-b-vms-2')}"
                   f"\n--- node-b vmsfs-2 ---\n{docker_logs(f'{PREFIX}node-b-vmsfs-2')}")
    else:
        details = f"\nSee the F5 debug console for node A (media server 'vms' and VmsFs)."
    raise Failed(f"{label} recorded no clips within {timeout:.0f}s ({last}){details}")


def check(clip_timeout: float = 0) -> None:
    global TOKEN
    deadline = time.monotonic() + clip_timeout if clip_timeout > 0 else time.monotonic()
    while True:
        counts: dict[str, str] = {}
        for label, container, camera in (
            ("node A", CORE_PG, CAMERA_A),
            ("node B", f"{PREFIX}node-b-pg", CAMERA_B),
        ):
            if not docker_container_running(container):
                counts[label] = "database container is not running"
                continue
            try:
                table = psql_scalar(container, "ta_fs",
                                    "select coalesce(to_regclass('public.clips')::text, '')")
                if not table:
                    counts[label] = "0 (schema not migrated yet)"
                    continue
                counts[label] = psql_scalar(
                    container, "ta_fs",
                    f"select count(*) from clips where camera_id='{camera}' "
                    "and end_ts is not null and size_bytes > 0")
            except Failed as exc:
                counts[label] = f"query failed: {exc}"
        if clip_timeout == 0 or all(
                counts[label].isdigit() and int(counts[label]) > 0
                for label in ("node A", "node B")):
            break
        if time.monotonic() >= deadline:
            break
        time.sleep(2)

    for label, root, camera in (
        ("node A", MEDIA_STORAGE, CAMERA_A),
        ("node B", WORK / "node-b/archive", CAMERA_B),
    ):
        camera_dir = root / camera
        files = [p for p in camera_dir.rglob("*") if p.is_file()] if camera_dir.exists() else []
        size = sum(p.stat().st_size for p in files)
        if counts[label].isdigit():
            log(f"{label}: {counts[label]} finished clip(s) in ta_fs; "
                f"{len(files)} archive file(s), {size} bytes under {camera_dir}")
        else:
            log(f"{label}: {counts[label]}; "
                f"{len(files)} archive file(s), {size} bytes under {camera_dir}")

    TOKEN = None
    try:
        ensure_login(force=True)
    except Failed as exc:
        log(f"web_srv login not available; UI activity check skipped ({exc})")
    try:
        activity = http_json("GET", "/api/fs/activity?limit=50")
        events = (activity or {}).get("events") or []
        log(f"web_srv UI: http://localhost:{VITE_PORT} "
            f"(Vite) / http://127.0.0.1:{UI_PORT} (backend); "
            f"FS activity lists {len(events)} event(s)")
    except Exception as exc:
        log(f"web_srv UI check failed: {exc}")


def down() -> None:
    stop_legacy_proxies()
    f5_running = any(port_open(p) for p in (UI_PORT, 5135, 3601, 5137, 50051))
    if f5_running:
        remove_stand_containers(keep={f"{PREFIX}consul"})
        log("node B stopped; the Full stack (F5) is still running with the stand's Consul setup")
        log("stop F5, then run 'plan48_stand.py down' again to remove Consul and the stand run file")
        return
    remove_stand_containers()
    shutil.rmtree(WORK / "f5", ignore_errors=True)
    restore_core_databases()
    log("stand stopped (OnvifSim and the dev infrastructure containers were left running)")


def complete(wait_f5: float = 600, lan: str | None = None) -> None:
    lan = lan or host_lan_ip()
    require((WORK / "components/statestore.yaml").exists()
            and (WORK / "f5/dapr.yaml").exists(),
            "the stand is not prepared: run 'python3 tests/distributed/plan48_stand.py up' first")
    step(6, "waiting for the Full stack (F5)")
    wait_stack_ready(timeout=wait_f5)
    step(7, "configuring the two storages and the two cameras")
    configure_cameras(lan)
    step(8, "waiting for node A to record its first clip")
    wait_clip(CORE_PG, "node A", CAMERA_A, timeout=120)
    step(9, "starting Docker node B and its Dapr sidecars")
    start_node_b(lan)
    step(10, "waiting for node B to record its first clip")
    wait_clip(f"{PREFIX}node-b-pg", "node B", CAMERA_B, timeout=120)
    step(11, "stand is ready")
    check()
    print()
    log(f"Open the UI: http://localhost:{VITE_PORT}")
    log(f"Work directory: {WORK}")
    log("Check both nodes: python3 tests/distributed/plan48_stand.py check --wait 120")
    log("Stop the stand:   python3 tests/distributed/plan48_stand.py down (stop F5 first)")


def up(wait_f5: float = 600) -> None:
    require_images()
    ensure_infra()
    lan = host_lan_ip()
    step(1, "stopping previous stand containers and host proxies")
    busy = [str(p) for p in (UI_PORT, 5135, 5151, 5137, 50051) if port_open(p)]
    if busy:
        raise Failed(
            f"the Full stack (F5) appears to be running on port(s) {', '.join(busy)}; "
            "stop it first, then run 'plan48_stand.py up'")
    stop_legacy_proxies()
    remove_stand_containers()
    # If the previous stand was interrupted before `down`, its dev-database backup is still
    # active; restore it before taking a fresh backup so the original state is never overwritten.
    restore_core_databases()
    step(2, "preparing the work directory")
    prepare_workdir()
    step(3, "backing up and resetting the dev databases on Postgres")
    backup_core_databases()
    reset_core_databases()
    step(4, "writing Dapr components and the F5 stand sidecar configuration")
    write_components(lan)
    write_consul_config(WORK / "node-b/dapr-config.yaml", lan, "plan48-node-b")
    write_f5_stand_files(lan)
    step(5, "starting Consul, node B PostgreSQL and OnvifSim")
    start_consul()
    start_node_postgres(f"{PREFIX}node-b-pg", NODE_B_PG_PORT)
    start_onvifsim()
    complete(wait_f5=wait_f5, lan=lan)


def main() -> int:
    parser = argparse.ArgumentParser(description=documentation())
    sub = parser.add_subparsers(dest="command", required=True)
    p_up = sub.add_parser("up", help="prepare the stand, wait for F5, provision and start node B")
    p_up.add_argument("--wait-f5", type=float, default=600,
                      help="seconds to wait for the F5 full stack after preparing")
    p_complete = sub.add_parser("complete", help="provision cameras and start node B for a prepared stand")
    p_complete.add_argument("--wait-f5", type=float, default=600,
                            help="seconds to wait for the F5 full stack")
    sub.add_parser("start", help="alias for up")
    p_check = sub.add_parser("check", help="report clip counts and archive files of both nodes")
    p_check.add_argument("--wait", type=float, default=0,
                         help="wait up to this many seconds for both nodes")
    sub.add_parser("down", help="stop the stand containers and remove the F5 stand sidecar setup")
    args = parser.parse_args()

    try:
        if args.command in ("up", "start"):
            up(wait_f5=args.wait_f5)
        elif args.command == "complete":
            complete(wait_f5=args.wait_f5)
        elif args.command == "down":
            down()
        elif args.command == "check":
            check(args.wait)
    except Failed as exc:
        print(f"[stand48] FAILED: {exc}", file=sys.stderr, flush=True)
        return 1
    return 0


def documentation() -> str:
    return "Plan 48 visual stand: F5 full stack (core + node A) with node B in Docker"


if __name__ == "__main__":
    sys.exit(main())
