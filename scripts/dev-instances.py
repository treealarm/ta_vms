#!/usr/bin/env python3
"""Run the integration instances placed on this dev machine, without Docker or F5.

This is the development counterpart of ta_install's `scripts/instances.sh apply` (and
`TaVmsHost instances apply` on Windows): it reads the administrator's instance definitions from
the local web, then starts `dotnet <Adapter>.dll` and a plain `daprd` for each one that is placed
on `vms` and `running`. It exists so that "create an instance in the UI, apply, it works" can be
checked against a real adapter and the real registry.

Usage:
    dev-instances.py up [--build] [--definitions-file <file>]
    dev-instances.py down
    dev-instances.py status
    dev-instances.py restart [--build]

The infrastructure (PostgreSQL, RabbitMQ, the registration services) is expected to be up, as for
`dev_stack.py up`; this script manages only the instance adapters and their sidecars. It keeps
ports and pid files under /tmp/web_vms-instances and data/instances, the same port allocation the
product deployment uses (5200 up, a block of five per instance).

When the web requires a Keycloak login, its settings are taken from the web's launch configuration
(the same file dev_stack.py starts it with), then the process environment, then `.env`; an
administrator comes from TAVMS_INSTANCES_USER/PASSWORD (or TAVMS_JOIN_USER/PASSWORD).

--definitions-file replaces the web call with a JSON array of the instance list (the web's shape:
managedBy, placementNode, desiredState); useful for a dry run.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import signal
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SLOT_ENV = "TAVMS_DEV_SLOT"
_SLOT_PATTERN = re.compile(r"^[a-z0-9](?:[a-z0-9-]{0,18}[a-z0-9])?$")


def _slot_from_env() -> str:
    """The validated dev slot name; empty means the default F5/checkout slot."""
    slot = os.environ.get(SLOT_ENV, "").strip()
    if slot and (len(slot) > 20 or not _SLOT_PATTERN.match(slot)):
        sys.exit(f"dev-instances.py: invalid {SLOT_ENV} '{slot}': use 1-20 lowercase letters, digits "
                 f"or hyphens, starting and ending with a letter or digit")
    return slot


_DEV_SLOT = _slot_from_env()
PORTS_FILE = (ROOT / "data" / "instances" / "slots" / _DEV_SLOT / "ports.json"
              if _DEV_SLOT else ROOT / "data" / "instances" / "ports.json")
PID_DIR = Path("/tmp/web_vms-instances") / _DEV_SLOT if _DEV_SLOT else Path("/tmp/web_vms-instances")
LOG_DIR = PID_DIR / "logs"

PORTS_START = 5200
PORTS_LIMIT = 32768
PORT_BLOCK = 5

# Development adapters: where the project lives, what port variable it reads, and how daprd reaches
# it. A product adapter also names an image and an exe (ta_install init_files/instances/adapters.json);
# that registry is for the deployment, this one for `dotnet run` out of the checkout.
ADAPTERS = {
    "test": {
        "project": "VmsTestSensor",
        "dll": "VmsTestSensor.dll",
        "port_env": "TEST_SENSOR_PORT",
        "protocol": "grpc",
    },
    "bacnet": {
        "project": "VmsBacnet",
        "dll": "VmsBacnet.dll",
        "port_env": "BACNET_SRV_PORT",
        "protocol": "grpc",
        # VmsBacnet BacnetStackReader.LocalPort = 0xBAC1: a fixed local UDP bind per machine.
        "udp_port": 0xBAC1,
    },
}

DEPLOYMENT_NODE = "vms"


def die(message: str) -> None:
    sys.exit(message)


def env_file() -> dict[str, str]:
    """The keys this script needs from .env, read the way the services read it."""
    values: dict[str, str] = {}
    path = ROOT / ".env"
    if not path.exists():
        return values
    for raw in path.read_text().splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
            value = value[1:-1]
        values[key.strip()] = value
    return values


def launch_env() -> dict[str, str]:
    """The environment dev_stack.py gives the dev web: its configuration in .vscode/launch.json.

    The web verifies tokens against the Keycloak named in its own process environment, which
    dev_stack takes from the launch configuration rather than from the docker-compose `.env`.
    Reading the same file here keeps the token request aimed at the same Keycloak.
    """
    try:
        text = (ROOT / ".vscode" / "launch.json").read_text()
    except OSError:
        return {}
    text = re.sub(r"^\s*//.*$", "", text, flags=re.M)
    try:
        configurations = json.loads(text)["configurations"]
    except (ValueError, KeyError, TypeError):
        return {}
    for configuration in configurations:
        environment = configuration.get("env") or {}
        if environment.get("APP_ID") == "web-vms":
            return {
                key: value.replace("${workspaceFolder}", str(ROOT))
                for key, value in environment.items()
                if isinstance(value, str)
            }
    return {}


def web_env() -> dict[str, str]:
    """The web's settings: .env, then the launch configuration, then the shell on top."""
    values = env_file()
    values.update(launch_env())
    values.update({key: value for key, value in os.environ.items() if key.startswith("KEYCLOAK_")})
    return values


def daprd_bin() -> str:
    found = shutil.which("daprd")
    if found:
        return found
    fallback = Path.home() / ".dapr" / "bin" / "daprd"
    if fallback.exists():
        return str(fallback)
    die("daprd not found in PATH or ~/.dapr/bin")


def needs_auth(web: str) -> bool:
    """Whether the web refuses an anonymous admin call, i.e. it was started with KEYCLOAK_URL."""
    request = urllib.request.Request(web + "/api/integrations")
    try:
        with urllib.request.urlopen(request, timeout=15):
            return False
    except urllib.error.HTTPError as error:
        if error.code == 401:
            return True
        detail = error.read().decode(errors="replace")
        die(f"GET /api/integrations: HTTP {error.code}: {detail or error.reason}")
    except urllib.error.URLError as error:
        die(f"no TreeAlarm VMS web answers at {web}: {error.reason}")


def api(web: str, path: str, token: str | None, method: str = "GET", body: dict | None = None):
    data = None
    headers = {}
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    if token:
        headers["Authorization"] = f"Bearer {token}"
    request = urllib.request.Request(web + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            text = response.read()
            return json.loads(text) if text else None
    except urllib.error.HTTPError as error:
        detail = error.read().decode(errors="replace")
        die(f"{method} {path}: HTTP {error.code}: {detail or error.reason}")
    except urllib.error.URLError as error:
        die(f"no TreeAlarm VMS web answers at {web}: {error.reason}")


def token(env: dict[str, str]) -> str | None:
    keycloak = env.get("KEYCLOAK_URL", "").strip()
    if not keycloak:
        return None
    user = os.environ.get("TAVMS_INSTANCES_USER") or os.environ.get("TAVMS_JOIN_USER")
    password = os.environ.get("TAVMS_INSTANCES_PASSWORD") or os.environ.get("TAVMS_JOIN_PASSWORD")
    if not user:
        if not sys.stdin.isatty():
            die("set TAVMS_INSTANCES_USER and TAVMS_INSTANCES_PASSWORD to an administrator's")
        user = input("Administrator: ")
        import getpass

        password = getpass.getpass("Password: ")
    form = urllib.parse.urlencode(
        {
            "grant_type": "password",
            "client_id": env.get("KEYCLOAK_CLIENT_ID", ""),
            "username": user,
            "password": password or "",
        }
    ).encode()
    url = f"{keycloak.rstrip('/')}/realms/{env.get('KEYCLOAK_REALM_NAME', '')}/protocol/openid-connect/token"
    try:
        with urllib.request.urlopen(urllib.request.Request(url, data=form), timeout=15) as response:
            answer = json.loads(response.read())
    except urllib.error.HTTPError as error:
        die(f"Keycloak at {keycloak} did not issue a token (HTTP {error.code}): check the user name and password")
    except urllib.error.URLError as error:
        die(f"Keycloak at {keycloak} is not reachable: {error.reason}")
    return answer.get("access_token")


def definitions(web: str, auth: str | None, file: str | None) -> list[dict]:
    if file:
        data = json.loads(Path(file).read_text())
    else:
        data = []
        for integration in api(web, "/api/integrations", auth):
            if integration.get("builtin"):
                continue
            instances = api(web, f"/api/integrations/{integration['id']}/instances", auth)
            for instance in instances:
                data.append({**instance, "integrationId": integration["id"]})
    return [
        item
        for item in data
        if item.get("managedBy") == "defined" and item.get("placementNode") == DEPLOYMENT_NODE
    ]


def _install_cli() -> list[str]:
    explicit = os.environ.get("TAVMS_INSTALL_CLI", "").strip()
    if explicit:
        return explicit.split()
    tool = ROOT.parent / "ta_install" / "tools" / "TaVms.Install"
    dll = tool / "bin" / "Release" / "net10.0" / "ta-install.dll"
    if not dll.exists() and (tool / "TaVms.Install.csproj").exists():
        subprocess.run(["dotnet", "build", str(tool / "TaVms.Install.csproj"), "-c", "Release", "--nologo"],
                       check=True, stdout=subprocess.DEVNULL)
    if dll.exists():
        return ["dotnet", str(dll)]
    die("ta-install CLI not found: build ../ta_install/tools/TaVms.Install or set TAVMS_INSTALL_CLI")


def _dev_registry_dir() -> str:
    """The host registry to reserve dev instance ports in.

    The shared registry is the default and must be usable: a missing permission is an error, not
    a silent switch to a private one. An isolated per-checkout registry is explicit, either with
    TAVMS_REGISTRY_DIR or TAVMS_DEV_ISOLATED=1.
    """
    explicit = os.environ.get("TAVMS_REGISTRY_DIR", "").strip()
    if explicit:
        return explicit
    isolated = os.environ.get("TAVMS_DEV_ISOLATED", "").strip().lower()
    if isolated in ("1", "true", "yes"):
        fallback = ROOT / "data" / "instances" / "registry"
        fallback.mkdir(parents=True, exist_ok=True)
        return str(fallback)
    try:
        default = Path("/var/lib/treealarm/registry")
        default.mkdir(parents=True, exist_ok=True)
    except OSError as error:
        die(f"cannot use the shared host registry /var/lib/treealarm/registry: {error}\n"
            f"set TAVMS_REGISTRY_DIR=<dir> or TAVMS_DEV_ISOLATED=1 for an explicit isolated dev registry")
    if not os.access(default, os.W_OK):
        die(f"the shared host registry {default} is not writable by this user\n"
            f"set TAVMS_REGISTRY_DIR=<dir> or TAVMS_DEV_ISOLATED=1 for an explicit isolated dev registry")
    return str(default)


def _owner_key() -> str:
    """The registry owner of this dev slot: two slots of one checkout must not share a block."""
    return f"dev:{_DEV_SLOT}" if _DEV_SLOT else "dev"


def ports_for(app_ids: list[str], udp_ports: list[str] | None = None) -> dict[str, dict[str, int]]:
    """Allocates and reserves the blocks through the shared host registry (ta-install CLI)."""
    if not app_ids:
        return {}
    PORTS_FILE.parent.mkdir(parents=True, exist_ok=True)
    args = _install_cli() + [
        "reserve-instance-ports",
        "--owner", _owner_key(),
        "--prefix", "vms",
        "--ports-file", str(PORTS_FILE),
        "--apps", ",".join(sorted(app_ids)),
        "--start", str(PORTS_START),
        "--limit", str(PORTS_LIMIT),
        "--block", str(PORT_BLOCK),
    ]
    if udp_ports:
        args += ["--udp-ports", ",".join(sorted(set(udp_ports)))]
    args += ["--registry", _dev_registry_dir()]
    subprocess.run(args, check=True, stdout=subprocess.DEVNULL)
    ports = json.loads(PORTS_FILE.read_text()) if PORTS_FILE.exists() else {}
    return {app: ports[app] for app in app_ids}

def pid_file(name: str) -> Path:
    return PID_DIR / f"{name}.pid"


def alive(pid: int) -> bool:
    # A terminated child that nobody reaped yet is a zombie: kill(pid, 0) still succeeds, but
    # it holds no process and must not keep stop() waiting or reporting a failure.
    try:
        stat = Path(f"/proc/{pid}/stat").read_text()
        close = stat.rfind(")")
        if close >= 0 and stat[close + 2:close + 3] == "Z":
            return False
    except OSError:
        pass
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def cmdline(pid: int) -> str:
    try:
        return Path(f"/proc/{pid}/cmdline").read_bytes().replace(b"\0", b" ").decode(errors="replace")
    except OSError:
        return ""


def _process_slot(pid: int) -> str | None:
    """The slot a process carries in its environment; None when /proc cannot say."""
    try:
        raw = Path(f"/proc/{pid}/environ").read_bytes()
    except OSError:
        return None
    prefix = f"{SLOT_ENV}=".encode()
    for entry in raw.split(b"\0"):
        if entry.startswith(prefix):
            return entry[len(prefix):].decode(errors="replace").strip()
    return ""


def _belongs_to_us(pid: int, marker: str) -> str:
    """Whether `pid` is provably this slot's process of this checkout."""
    if not alive(pid):
        return "dead"
    line = cmdline(pid)
    if marker not in line or str(ROOT) not in line:
        return "foreign"
    slot = _process_slot(pid)
    if slot is None:
        return "unknown"
    return "ours" if slot == _DEV_SLOT else "foreign"


def _pid_status(name: str) -> tuple[str, int | None]:
    """Classifies a pid file: absent, running, foreign or unreadable.

    A pid file naming a process that cannot be proven to be this slot's own (wrong slot,
    another checkout, or an unreadable environment/record) is never signalled and never
    silently forgotten.
    """
    path = pid_file(name)
    if not path.exists():
        return "absent", None
    try:
        raw = path.read_text().split(maxsplit=1)
        pid, marker = int(raw[0]), raw[1].strip()
    except (OSError, ValueError, IndexError):
        return "unreadable", None
    if pid <= 0:
        return "unreadable", None
    belongs = _belongs_to_us(pid, marker)
    if belongs == "dead":
        path.unlink(missing_ok=True)
        return "absent", None
    if belongs == "ours":
        return "running", pid
    if belongs == "unknown":
        return "unreadable", pid
    return "foreign", pid


def running_pid(name: str) -> int | None:
    """The recorded pid if it is alive and provably this slot's process; None otherwise."""
    status, pid = _pid_status(name)
    return pid if status == "running" else None


def _refuse_foreign(name: str, status: str, pid: int | None) -> None:
    path = pid_file(name)
    if status == "unreadable":
        die(f"{name}: pid file {path} names pid {pid} but its identity cannot be proven for this "
            f"checkout and slot '{_DEV_SLOT}'; refusing to signal or remove it — inspect it by hand")
    die(f"{name}: pid file {path} names pid {pid}, which is not this checkout's slot "
        f"'{_DEV_SLOT}' process; refusing to signal it — inspect it by hand")


def stop(name: str) -> bool:
    status, pid = _pid_status(name)
    if status == "absent":
        return True
    if status in ("foreign", "unreadable"):
        _refuse_foreign(name, status, pid)
    assert pid is not None
    print(f"  stopping {name} (pid {pid})")
    for sig in (signal.SIGTERM, signal.SIGKILL):
        try:
            os.kill(pid, sig)
        except OSError:
            break
        for _ in range(50):
            if not alive(pid):
                break
            time.sleep(0.1)
        if not alive(pid):
            break
    if alive(pid):
        die(f"{name}: pid {pid} survived SIGTERM and SIGKILL; left {pid_file(name)} in place")
    pid_file(name).unlink(missing_ok=True)
    return True


def start(name: str, command: list[str], env: dict[str, str], marker: str) -> None:
    status, pid = _pid_status(name)
    if status == "running":
        return
    if status in ("foreign", "unreadable"):
        _refuse_foreign(name, status, pid)
    LOG_DIR.mkdir(parents=True, exist_ok=True)
    log_path = LOG_DIR / f"{name}.log"
    with log_path.open("ab") as log:
        try:
            process = subprocess.Popen(
                command,
                env=env,
                stdout=log,
                stderr=subprocess.STDOUT,
                stdin=subprocess.DEVNULL,
                start_new_session=True,
            )
        except OSError as error:
            die(f"{name}: could not start: {error}")
    pid_file(name).write_text(f"{process.pid} {marker}\n")
    print(f"  {name}: started (pid {process.pid}), log {log_path}")


def build(apps: list[str]) -> None:
    for app in sorted(set(apps)):
        project = ADAPTERS[app]["project"]
        print(f"  building {project}")
        subprocess.run(["dotnet", "build", str(ROOT / "dotnet" / project)], check=True)


def up(definitions_file: str | None, do_build: bool) -> None:
    env = web_env()
    web = f"http://127.0.0.1:{env.get('WEB_VMS_PORT', '5134')}"
    auth = None
    if definitions_file is None:
        auth = token(env) if needs_auth(web) else None
    placed = definitions(web, auth, definitions_file)
    running = [item for item in placed if item.get("desiredState", "running") == "running"]
    unknown = [item["integrationId"] for item in running if item["integrationId"] not in ADAPTERS]
    if unknown:
        die(f"no dev adapter for integration(s) {', '.join(sorted(set(unknown)))}; known: {', '.join(ADAPTERS)}")

    # An instance that is no longer placed here, or is stopped, is taken down; check every
    # unwanted pid file before signalling any of them, and refuse on an unprovable owner.
    wanted = {item["appId"] for item in running}
    unwanted = []
    for path in sorted(PID_DIR.glob("*.pid")):
        name = path.stem
        app = name[:-len(".dapr")] if name.endswith(".dapr") else name
        if app not in wanted:
            unwanted.append(name)
    for name in unwanted:
        status, pid = _pid_status(name)
        if status in ("foreign", "unreadable"):
            _refuse_foreign(name, status, pid)
    for name in unwanted:
        stop(name)

    if do_build:
        build([item["integrationId"] for item in running])

    udp_ports = [
        f"{item['appId']}:{ADAPTERS[item['integrationId']]['udp_port']}"
        for item in running
        if "udp_port" in ADAPTERS[item["integrationId"]]
    ]
    ports = ports_for([item["appId"] for item in running], udp_ports)
    common = {
        "DAPR_CFG_APP_ID": env.get("DAPR_CFG_APP_ID", "vmscfg"),
        "PUBSUB_NAME": env.get("PUBSUB_NAME", "orderpubsub"),
        "ASPNETCORE_ENVIRONMENT": "Development",
    }
    resources = ROOT / "init_files" / "dapr_components"
    print("starting:")
    for item in running:
        app = item["appId"]
        adapter = ADAPTERS[item["integrationId"]]
        block = ports[app]
        project_dir = ROOT / "dotnet" / adapter["project"]
        app_env = {**os.environ, **common, "APP_ID": app, SLOT_ENV: _DEV_SLOT,
                   adapter["port_env"]: str(block["app"]),
                   "DAPR_HTTP_PORT": str(block["daprHttp"]),
                   "DAPR_GRPC_PORT": str(block["daprGrpc"])}
        app_dll = str(project_dir / "bin" / "Debug" / "net10.0" / adapter["dll"])
        start(app, ["dotnet", app_dll], app_env, app_dll)
        daprd = [
            daprd_bin(),
            "-app-id", app,
            "-app-port", str(block["app"]),
            "-app-protocol", adapter["protocol"],
            "-dapr-http-port", str(block["daprHttp"]),
            "-dapr-grpc-port", str(block["daprGrpc"]),
            "-dapr-internal-grpc-port", str(block["daprInternal"]),
            "-metrics-port", str(block["metrics"]),
            "-dapr-listen-addresses", "127.0.0.1",
            "-resources-path", str(resources),
        ]
        start(f"{app}.dapr", daprd,
              {**os.environ, "DAPR_HTTP_PORT": str(block["daprHttp"]), SLOT_ENV: _DEV_SLOT},
              f"-app-id {app}")


def down() -> None:
    names = sorted(path.stem for path in PID_DIR.glob("*.pid"))
    if not names:
        print("nothing to stop")
        return
    for name in names:
        status, pid = _pid_status(name)
        if status in ("foreign", "unreadable"):
            _refuse_foreign(name, status, pid)
    for name in names:
        stop(name)


def status() -> None:
    names = sorted(path.stem for path in PID_DIR.glob("*.pid"))
    if not names:
        print("no dev instances are running")
        return
    for name in names:
        status, pid = _pid_status(name)
        if status == "running":
            print(f"  {name:24} running, pid {pid}")
        elif status in ("foreign", "unreadable"):
            print(f"  {name:24} {status}, pid {pid} (not signalled)")
        else:
            print(f"  {name:24} not running")


def main() -> None:
    argv = sys.argv[1:]
    action = argv[0] if argv else "up"
    do_build = "--build" in argv
    definitions_file = None
    if "--definitions-file" in argv:
        index = argv.index("--definitions-file")
        if index + 1 >= len(argv):
            die("--definitions-file needs a path")
        definitions_file = argv[index + 1]

    if action == "up":
        up(definitions_file, do_build)
    elif action == "down":
        down()
    elif action == "restart":
        down()
        up(definitions_file, do_build)
    elif action == "status":
        status()
    else:
        die(__doc__)


if __name__ == "__main__":
    main()
