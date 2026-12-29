#!/usr/bin/env python3
"""Bring the dev stack up, down or back up again without VS Code.

Everything is read from the files F5 itself uses, so this cannot drift away from the IDE:
`dotnet/dapr.yaml` gives each sidecar its app id and ports, `.vscode/launch.json` gives the
application its program, cwd and environment. The two are joined on the project directory —
dapr.yaml's `appDirPath` and the launch configuration's `cwd` resolve to the same path.

It used to take the daprd flags out of the `dapr:<app>:start` tasks in tasks.json instead. That
stopped working when those tasks became `dapr run` (they no longer spell out a daprd command
line), which left this script seeing zero services and failing with a KeyError. dapr.yaml is the
better source anyway: it is now the one file that lists every sidecar.

Sidecars started here are plain daprd processes with their own pid files, not `dapr run -f`, so
they can be started and stopped one service at a time — which is the point of this script. F5
starts the same sidecars through the Dapr CLI, so do not run both at once: they would fight over
the same ports.

Infrastructure (postgres, rabbitmq, mediamtx, dapr placement) is not managed here; it lives in docker
compose and is expected to be up already — including `db-init`, which creates the service
databases and which a bare `docker compose up` runs on its own.

Usage:
    dev_stack.py up [--build] [--no-demo] [service ...]
    dev_stack.py down [service ...]
    dev_stack.py restart [--build] [--no-demo] service [service ...]
    dev_stack.py status
    dev_stack.py wait-sidecars [seconds]
    dev_stack.py stop-strays
"""

from __future__ import annotations

import fcntl
import http.client
import json
import os
import re
import select
import signal
import socket
import subprocess
import sys
import tempfile
import time
import uuid
from collections.abc import Callable
from contextlib import contextmanager
from pathlib import Path

# Signals go through a pidfd, never through the bare number: once a fd is opened on a process, a
# signal sent through it cannot reach a later process that the kernel gives the same pid. Both
# halves of the API are required; falling back to os.kill() would silently give up that guarantee.
if not hasattr(os, "pidfd_open") or not hasattr(signal, "pidfd_send_signal"):
    sys.exit("dev_stack.py needs pidfd support: Linux 5.1+ and Python 3.9+")

ROOT = Path(__file__).resolve().parent.parent
SLOT_ENV = "TAVMS_DEV_SLOT"
_SLOT_PATTERN = re.compile(r"^[a-z0-9](?:[a-z0-9-]{0,18}[a-z0-9])?$")


def _slot_from_env() -> str:
    """The validated dev slot name; empty means the default F5/checkout slot."""
    slot = os.environ.get(SLOT_ENV, "").strip()
    if slot and (len(slot) > 20 or not _SLOT_PATTERN.match(slot)):
        sys.exit(f"dev_stack.py: invalid {SLOT_ENV} '{slot}': use 1-20 lowercase letters, digits or "
                 f"hyphens, starting and ending with a letter or digit")
    return slot


_DEV_SLOT = _slot_from_env()
PID_DIR = Path("/tmp/web_vms-dapr") / _DEV_SLOT if _DEV_SLOT else Path("/tmp/web_vms-dapr")
RUN_FILE = ROOT / "dotnet" / "dapr.yaml"
VITE_CONFIG = ROOT / "dotnet" / "web" / "web_srv.client" / "vite.config.ts"

# Every process this script starts carries a fresh id in its environment, and the pid file records
# it. A pid plus a start time still cannot separate a process from one that reused its number
# within the same clock tick; a random value the successor never received can.
RUN_ID_ENV = "DEV_STACK_RUN_ID"

# `_start_time()`'s answer when /proc cannot say whether the process exists at all (permissions, a
# transient read error). That is neither alive nor gone, and nothing may be signalled or deleted.
_UNKNOWN = object()

# Start order, by app id: config first (everyone resolves cameras and storages through it), then
# the leaf services, then the media server, then the gateway that fans out to all of them.
# Anything present in dapr.yaml but missing here still works, it just starts last.
ORDER = [
    "vmscfg",
    "vmslogger",
    "vmsutils",
    "vmssingleton",
    "vmsonvif",
    "vmsonvif-actors",
    "vmsfs",
    "vmsanalytics",
    "vmsptztrackingsingleton",
    "vms",
    "web-vms",
]

# Every port a dapr.yaml entry gives one service, and what it is for. `start()` insists they are
# all free before spawning a sidecar, and `stop-strays` sweeps them.
PORT_FIELDS = (
    ("appPort", "app"),
    ("daprHTTPPort", "sidecar http"),
    ("daprGRPCPort", "sidecar grpc"),
    ("metricsPort", "sidecar metrics"),
    ("daprInternalGRPCPort", "sidecar internal"),
)

# How long one `up`/`down`/`restart` of a service waits for another command that is already
# starting or stopping that same service. It has to outlast a legitimate start: `start()` waits
# up to 90 seconds for the application by default, and may spend time before that stopping a
# stale sidecar; a stop is bounded by two SIGTERM+SIGKILL waits. Only a holder that is itself
# stuck (stopped, hung) is refused, and only after this long.
SERVICE_LOCK_TIMEOUT = 120.0

# How long one metrics probe may wait for an answer. daprd serves the endpoint on the loopback
# and replies in milliseconds; the timeout is the ceiling for a process that is hung or stopped,
# not a latency budget.
METRICS_PROBE_TIMEOUT = 1.0

# The second node (its own video_srv, VmsFs, VmsOnvif and actor host, pinned to server id
# "vms-2") used to be startable with --two-nodes. Its launch configurations were removed from
# .vscode/launch.json, so there is nothing left to start; bringing it back means adding those
# configurations and matching entries in dotnet/dapr.yaml, after which they appear here on their
# own. Sharding work needs it — a single node cannot show a camera handed from one to another.


def _load_jsonc(path: Path) -> dict:
    """Parses a .vscode JSON file, dropping whole-line // comments (never inline — URLs use //)."""
    text = re.sub(r"^\s*//.*$", "", path.read_text(), flags=re.M)
    return json.loads(text)


def _expand(value: str) -> str:
    return value.replace("${workspaceFolder}", str(ROOT))


def _run_file() -> tuple[list[dict], Path]:
    """The apps declared in dotnet/dapr.yaml, plus the resources path they share.

    Parsed by hand rather than with PyYAML: the script has no dependencies today and the shape it
    needs is a flat list of `key: value` under `- appID:`.
    """
    apps: list[dict] = []
    resources = RUN_FILE.parent / "../init_files/dapr_components"
    current: dict | None = None
    in_common = False
    for raw in RUN_FILE.read_text().splitlines():
        line = raw.split("#", 1)[0].rstrip()
        if not line.strip():
            continue
        if not line.startswith((" ", "\t")):
            in_common = line.startswith("common:")
            if line.startswith("apps:"):
                current = None
            continue
        stripped = line.strip()
        if stripped.startswith("- appID:"):
            in_common = False
            current = {"appID": stripped.split(":", 1)[1].strip()}
            apps.append(current)
            continue
        if ":" not in stripped:
            continue
        key, value = (part.strip() for part in stripped.split(":", 1))
        if in_common and key == "resourcesPath":
            resources = RUN_FILE.parent / value
        elif current is not None:
            current[key] = value
    return apps, resources.resolve()


def _daprd_args(app: dict, resources: Path) -> list[str]:
    """The daprd command line matching one entry of the run file."""
    args = [
        "-app-id", app["appID"],
        "-app-port", app["appPort"],
        "-app-protocol", app.get("appProtocol", "http"),
        "-dapr-http-port", app["daprHTTPPort"],
        "-dapr-grpc-port", app["daprGRPCPort"],
        "-resources-path", str(resources),
    ]
    for flag, field in (("-metrics-port", "metricsPort"),
                        ("-dapr-internal-grpc-port", "daprInternalGRPCPort")):
        if field in app:
            args += [flag, app[field]]
    if "placementHostAddress" in app:
        # The run file gives a bare hostname on purpose (the CLI appends each platform's default
        # port); daprd itself does not, so the Linux default goes in here.
        host = app["placementHostAddress"]
        args += ["-placement-host-address", host if ":" in host else f"{host}:50005"]
    return args


def _services() -> dict[str, dict]:
    """Builds the service table by joining dapr.yaml (sidecar) with launch.json (application).

    The join key is the project directory: dapr.yaml's appDirPath is relative to dotnet/, and a
    launch configuration's cwd points at the same place. Nothing else ties the two files together
    — app ids do not appear in launch.json for the .NET services.
    """
    launch = _load_jsonc(ROOT / ".vscode" / "launch.json")
    apps, resources = _run_file()

    by_dir: dict[Path, dict] = {}
    for cfg in launch["configurations"]:
        # Two configurations share video_srv/: the Windows one only differs in how it is
        # debugged, and this script runs the binary itself.
        if not cfg.get("cwd") or cfg["name"].endswith("[Windows]"):
            continue
        by_dir[Path(_expand(cfg["cwd"])).resolve()] = cfg

    services: dict[str, dict] = {}
    for app in apps:
        app_dir = (RUN_FILE.parent / app.get("appDirPath", ".")).resolve()
        cfg = by_dir.get(app_dir)
        if cfg is None:
            continue

        if cfg["type"] == "cppdbg":
            env = {e["name"]: _expand(e["value"]) for e in cfg.get("environment", [])}
            command = [_expand(cfg["program"])]
        else:
            env = {k: _expand(v) for k, v in (cfg.get("env") or {}).items()}
            command = ["dotnet", _expand(cfg["program"])]

        key = app["appID"]
        ports = {role: int(app[field]) for field, role in PORT_FIELDS if field in app}
        services[key] = {
            "key": key,
            "name": cfg["name"],
            "command": command,
            "cwd": _expand(cfg["cwd"]),
            "env": env,
            "dapr": _daprd_args(app, resources),
            "ports": ports,
            "app_port": ports["app"],
            "dotnet": cfg["type"] != "cppdbg",
        }
    return services


def _in_order(services: dict[str, dict]) -> list[str]:
    """Known services in start order, with anything not named in ORDER appended."""
    known = [k for k in ORDER if k in services]
    return known + [k for k in services if k not in known]


def _read_pid(path: Path) -> tuple[int, int | None, str | None] | None:
    """The pid, start time and run id recorded in `path`, or None without a usable record.

    New files record all three. A file from before the start time was written next to the pid
    holds the pid alone; one from before the run id was added holds the pid and start time. The
    missing fields come back as None. A pid of zero or less is rejected outright: `os.kill(0,
    ...)` and `os.kill(-1, ...)` signal a whole process group rather than one process.
    """
    try:
        fields = path.read_text().split()
    except (OSError, ValueError):          # ValueError covers UnicodeDecodeError
        return None
    if not fields or len(fields) > 3:
        return None
    try:
        pid = int(fields[0])
        started = int(fields[1]) if len(fields) > 1 else None
    except ValueError:
        return None
    run_id = fields[2] if len(fields) > 2 else None
    if pid <= 0 or (started is None and run_id is not None):
        return None
    return pid, started, run_id


@contextmanager
def _pid_file_lock(path: Path):
    """Serializes the writers and the conditional delete of one pid file.

    A reader needs no lock: a write goes through `os.replace()`, so it sees either the old record
    or the new one. The check-then-unlink in `_forget_pid()` does: without the lock a record
    written between the check and the unlink would be lost.
    """
    with path.with_name(path.name + ".lock").open("a") as handle:
        fcntl.flock(handle, fcntl.LOCK_EX)
        try:
            yield
        finally:
            fcntl.flock(handle, fcntl.LOCK_UN)


@contextmanager
def _service_lock(key: str, timeout: float = SERVICE_LOCK_TIMEOUT):
    """Serializes start and stop of one service across processes.

    Two commands that both read a dead sidecar would each spawn a daprd: the second meets the
    first's ports or overwrites its pid file, and one sidecar is left owned by nobody. Holding
    one lock for the whole start or stop makes the second command read the finished state -- it
    finds the service up and says so -- instead of racing the first. A command that cannot take
    the lock within `timeout` refuses and changes nothing. The lock file needs no cleanup: flock
    is released when its process exits, so a leftover file cannot block anything.
    """
    PID_DIR.mkdir(parents=True, exist_ok=True)
    path = PID_DIR / f"{key}.lock"
    with path.open("a") as handle:
        deadline = time.monotonic() + timeout
        announced = False
        while True:
            try:
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except BlockingIOError:
                if not announced:
                    announced = True
                    print(f"  {key:16} another command is starting or stopping it; waiting",
                          flush=True)
                if time.monotonic() >= deadline:
                    sys.exit(f"{key}: another dev_stack.py command has been starting or stopping "
                             f"this service for {timeout:.0f}s; nothing was done — wait for it to "
                             f"finish, then retry")
                time.sleep(0.2)
        try:
            yield
        finally:
            fcntl.flock(handle, fcntl.LOCK_UN)


def _write_pid(path: Path, identity: tuple[int, int, str]) -> None:
    """Records the process -- pid, start time, run id -- atomically.

    A pid alone cannot identify a process, and neither can its start time in the tick the number
    was reused; the run id the process carries in its environment can. The temporary file plus
    `os.replace()` keeps a concurrent reader from seeing half a record.
    """
    pid, started, run_id = identity
    with _pid_file_lock(path):
        fd, tmp = tempfile.mkstemp(dir=path.parent, prefix=f".{path.name}.")
        try:
            with os.fdopen(fd, "w") as handle:
                handle.write(f"{pid} {started} {run_id}\n")
            os.replace(tmp, path)
        except OSError:
            Path(tmp).unlink(missing_ok=True)
            raise


def _run_id_matches(pid: int, run_id: str) -> bool | None:
    """Whether `pid` carries `run_id` in its environment; None if /proc cannot say.

    The run id is the only field that separates a process from one that reused its pid within the
    same start-time tick. Unreadable is not "does not match": both callers treat None as a reason
    to stop, never as proof that the process is someone else's.
    """
    try:
        raw = Path(f"/proc/{pid}/environ").read_bytes()
    except FileNotFoundError:
        return False
    except OSError:
        return None
    return f"{RUN_ID_ENV}={run_id}".encode() in raw.split(b"\0")


def _pid(path: Path) -> int | None:
    """The pid recorded in `path`, if that very process is still alive.

    A stored start time or run id that no longer matches means the recorded process is gone and
    the number now belongs to someone else: for `status()` and `start()` that is a dead entry,
    not a live one. When /proc cannot answer, the entry is treated as alive -- nothing may be
    deleted on a guess.
    """
    record = _read_pid(path)
    if record is None:
        return None
    pid, started, run_id = record
    if started is None:
        return None if _pid_dead(pid) else pid
    live = _start_time(pid)
    if live is _UNKNOWN:
        return pid
    if live != started:
        return None
    if run_id is not None and _run_id_matches(pid, run_id) is False:
        return None
    return pid


def _listening(port: int) -> bool:
    """Whether something holds a listening socket on `port`.

    A successful connect says the port is taken, not that the peer answers: the kernel completes
    the handshake from the backlog even for a stopped process. Good enough for port ownership;
    for a sidecar's health use `_metrics_answers()`.
    """
    with socket.socket() as sock:
        sock.settimeout(0.3)
        return sock.connect_ex(("127.0.0.1", port)) == 0


def _metrics_answers(port: int, timeout: float = METRICS_PROBE_TIMEOUT) -> bool:
    """Whether the sidecar's metrics server answers on its port right now.

    A TCP connect proves only that something holds the listening socket: the kernel completes
    the handshake from the backlog even when the process is stopped (SIGSTOP, a debugger) or
    hung. daprd serves its metrics endpoint itself, before the application starts, so a 200
    from it is the sidecar actually running -- not a full Dapr health check.
    """
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=timeout)
    try:
        # Dapr 1.18 registers the Prometheus handler on "/" (defaultMetricsPath).
        conn.request("GET", "/")
        with conn.getresponse() as response:
            return response.status == 200
    except (OSError, http.client.HTTPException):
        return False
    finally:
        conn.close()


def _forget_pid(path: Path, record: tuple[int, int | None, str | None]) -> None:
    """Removes a pid file only if it still holds exactly the record that was read.

    The whole record matters, not just the number: a concurrent start can stop the old process,
    the kernel can give its number to the new one, and the rewritten file would then hold the
    same pid with a different start time. The check and the unlink hold the file lock, so a
    record written between them is not lost.
    """
    if not path.exists():
        return
    with _pid_file_lock(path):
        if _read_pid(path) == record:
            path.unlink(missing_ok=True)


def _forget_stale_pid(path: Path) -> None:
    """Removes a pid file whose record names a process that is no longer there.

    A file that cannot be parsed is left alone: `stop` refuses it too, and a human should see
    whatever is wrong with it. Only a well-formed record whose identity is gone is stale.
    """
    record = _read_pid(path)
    if record is not None and _pid(path) is None:
        _forget_pid(path, record)


def _stop_pid_file(path: Path, expected: tuple[int, int, str | None] | None = None,
                   timeout: float = 10.0,
                   ours: Callable[[int], bool] | None = None) -> tuple[str, int | None]:
    """Stops the process a pid file names; returns (outcome, recorded pid).

    Outcomes: "stopped", "absent" (nothing it names is alive any more), "refused" (the file
    cannot be shown to name our process, or it changed underneath us -- nothing is signalled),
    "failed" (our process survived SIGTERM and SIGKILL) and "error" (the pidfd or a signal could
    not be used; nothing is known about the process). The file is removed only after a confirmed
    stop and only while it still holds the record that was read; every other outcome leaves it in
    place, because it is then the only pointer to a process, or to what a human must look at.

    `expected` is a process identity from `_identity()`, for a caller that just observed or
    spawned that very process: the file must name the same pid, start time and run id. `ours`
    proves ownership for a record without a run id (the pid alone, or the pid and start time),
    where the start time may coincide with a reincarnation in the same tick; it is required for
    those records on every path, including the `expected` one. The check runs inside
    `_stop_process()` after the pidfd is opened, and the start time is compared again after it.
    """
    record = _read_pid(path)
    if record is None:
        return ("refused" if path.exists() else "absent"), None
    pid, stored, run_id = record

    if expected is not None:
        expected_run_id = expected[2] if len(expected) > 2 else None
        # The run id must match exactly on both sides: one present and the other missing means
        # the caller and the file are talking about different records -- a concurrent start, or
        # a caller that dropped the field -- and neither may be signalled.
        if (pid != expected[0]
                or (stored is not None and stored != expected[1])
                or run_id != expected_run_id):
            return "refused", pid       # a concurrent start rewrote the file; leave it alone
        target = expected
        if expected_run_id is not None:
            check = lambda candidate: _run_id_matches(candidate, expected_run_id) is True
        else:
            # A legacy record carries no run id, so the owner is the only identity there is.
            if ours is None:
                return "refused", pid
            check = ours
    elif stored is not None:
        live = _start_time(pid)
        if live is _UNKNOWN:
            return "refused", pid
        if live is None:
            _forget_pid(path, record)
            return "absent", pid
        if live != stored:
            # The recorded process is gone and its number now belongs to someone else. Nothing
            # may be signalled, and the file stays for a human to look at.
            return "refused", pid
        if run_id is not None:
            target = (pid, stored, run_id)
            check = lambda candidate: _run_id_matches(candidate, run_id) is True
        else:
            # A file from before the run id existed: the start time can coincide with a
            # reincarnation in the same tick, so the owner is checked as well.
            if ours is None:
                return "refused", pid
            target = (pid, stored)
            check = ours
    else:
        # A legacy file names only a number: the owner is all there is to check, and the start
        # time is taken here so that `_stop_process()` can prove it did not change before the
        # signal.
        live = _start_time(pid)
        if live is _UNKNOWN:
            return "refused", pid
        if live is None:
            _forget_pid(path, record)
            return "absent", pid
        if ours is None:
            return "refused", pid
        target = (pid, live)
        check = ours

    result = _stop_process(pid, target, timeout, check=check)
    if result == "stopped":
        _forget_pid(path, record)
        return "stopped", pid
    live = _start_time(pid)
    if live is None:
        _forget_pid(path, record)   # it died while we were trying
        return "absent", pid
    if live is _UNKNOWN or live != target[1] or (check is not None and not check(pid)):
        return "refused", pid
    if result == "timeout":
        return "failed", pid
    if result == "gone":
        return "refused", pid       # ESRCH while /proc still shows it: leave the file alone
    return "error", pid             # the pidfd or a signal could not be used


def _wait_pidfd(pidfd: int, timeout: float) -> bool:
    """True once the process behind `pidfd` has terminated, zombie or not.

    `poll()` rather than `select()`: select() caps the descriptor number at FD_SETSIZE (1024),
    and a process that already has many descriptors open would fail here instead of reporting
    the stop.
    """
    poller = select.poll()
    poller.register(pidfd, select.POLLIN)
    return bool(poller.poll(timeout * 1000.0))


def _stop_process(pid: int, expected: tuple[int, int, str | None], timeout: float = 10.0,
                  check: Callable[[int], bool] | None = None) -> str:
    """SIGTERM, wait, then SIGKILL -- through a pidfd, never through the bare number.

    A pid alone does not name a process: between an identity check and `os.kill()` the process
    can exit and the kernel can hand its number to another one. The pidfd is tied to the process
    that held the number when it was opened, so a signal sent through it cannot reach a later
    process. Readiness of that same fd ends the wait.

    `check` (a run id or an ownership test) runs after the fd is opened, and the start time is
    compared once more after it, so that the process which is signalled is the one checked.

    Returns "stopped", "gone" (it had already ended), "mismatch" (the identity, `check` or /proc
    did not confirm it -- nothing was signalled), "denied" (the pidfd or a signal could not be
    used) or "timeout" (it survived SIGKILL).
    """
    if pid <= 0 or expected[0] != pid:
        return "mismatch"
    try:
        pidfd = os.pidfd_open(pid)
    except OSError:
        return "denied"
    try:
        if _start_time(pid) != expected[1]:
            return "mismatch"
        if check is not None and not check(pid):
            return "mismatch"
        if _start_time(pid) != expected[1]:
            return "mismatch"
        try:
            signal.pidfd_send_signal(pidfd, signal.SIGTERM)
        except ProcessLookupError:
            return "gone"
        except OSError:
            return "denied"
        if _wait_pidfd(pidfd, timeout):
            return "stopped"
        try:
            signal.pidfd_send_signal(pidfd, signal.SIGKILL)
        except ProcessLookupError:
            return "gone"
        except OSError:
            return "denied"
        return "stopped" if _wait_pidfd(pidfd, timeout) else "timeout"
    finally:
        os.close(pidfd)


def _start_time(pid: int) -> int | None | object:
    """Field 22 (`starttime`) of /proc/<pid>/stat.

    None means the process is gone, `_UNKNOWN` means /proc could not say (permissions, a
    transient error) -- which must never be read as "gone". A pid alone does not identify a
    process: once one exits, the kernel can hand its number to the next one.
    """
    try:
        raw = Path(f"/proc/{pid}/stat").read_text()
    except FileNotFoundError:
        return None
    except OSError:
        return _UNKNOWN
    # comm sits in parentheses and may itself contain ") "; the rest starts after the last one.
    _, _, rest = raw.rpartition(") ")
    fields = rest.split()
    if not fields:
        return _UNKNOWN
    if fields[0] == "Z":
        return None
    try:
        return int(fields[19])
    except (IndexError, ValueError):
        return _UNKNOWN


def _identity(pid: int, run_id: str | None = None) -> tuple[int, int, str | None] | None:
    started = _start_time(pid)
    if not isinstance(started, int):
        return None
    return pid, started, run_id


def _recorded_identity(path: Path) -> tuple[int, int, str | None] | None:
    """The identity a pid file itself records, if that process is still alive."""
    record = _read_pid(path)
    if record is None or _pid(path) is None:
        return None
    pid, started, run_id = record
    return _identity(pid) if started is None else (pid, started, run_id)


def _same_process(identity: tuple[int, int, str | None]) -> bool | None:
    """True if that very process is alive, False if it is not, None if /proc cannot say.

    `None` is deliberately not folded into either answer: callers must not read an unknown
    process as confirmed alive or as confirmed dead. The signal path never relies on this check
    alone -- `_stop_process()` requires a positive match.
    """
    pid, started, run_id = identity
    live = _start_time(pid)
    if live is _UNKNOWN:
        return None
    if live != started:
        return False
    return True if run_id is None else _run_id_matches(pid, run_id)


def _pid_dead(pid: int) -> bool:
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return True
    except OSError:
        # EPERM means the process exists but is not ours to signal; any other error is not
        # proof of death either. Err towards "alive": nothing gets deleted or signalled.
        return False
    # A child we spawned ourselves stays a zombie until reaped; that still counts as gone.
    try:
        state = Path(f"/proc/{pid}/stat").read_text().split(") ", 1)[1][0]
        return state == "Z"
    except FileNotFoundError:
        return True
    except (OSError, IndexError):
        return False


def _daprd_bin() -> str:
    from shutil import which

    found = which("daprd")
    if found:
        return found
    fallback = Path.home() / ".dapr" / "bin" / "daprd"
    if fallback.is_file():
        return str(fallback)
    sys.exit("daprd not found in PATH or ~/.dapr/bin")


def _stop_pair(service: dict) -> list[tuple[Path, str, int | None]]:
    """Stops the application and the sidecar; returns (file, outcome, pid) for each, app first."""
    key = service["key"]
    app = PID_DIR / f"{key}.app.pid"
    dapr = PID_DIR / f"{key}.pid"
    return [
        (app, *_stop_pid_file(app, ours=lambda pid: _is_our_app(service, pid))),
        (dapr, *_stop_pid_file(dapr, ours=lambda pid: _is_our_daprd_for(service, pid))),
    ]


def _require_free(key: str, ports: dict[str, int]) -> None:
    """Exits unless every port in `ports` is free, naming the processes that hold them.

    Nothing is signalled here: callers pass only ports that belong to a piece about to be
    (re)started, so an occupied one means someone else -- a stray of ours or a stranger -- holds
    it, and `stop-strays` (which kills only processes of this checkout) is the right advice.
    """
    if busy := _busy_ports(ports):
        lines = []
        for role, port, pids in busy:
            who = "; ".join(f"pid {pid}: {_cmdline(pid)[:90]}" for pid in pids)
            lines.append(f"  {port} ({role}) -- {who or 'not visible to this user'}")
        sys.exit(f"{key}: these ports are already taken:\n" + "\n".join(lines)
                 + "\n  run 'scripts/dev_stack.py stop-strays' to free the ones that are ours")


def _await_free(ports: dict[str, int], timeout: float = 10.0) -> None:
    """Waits until none of `ports` is listened on any more.

    A stopped process releases its listeners a moment after it dies, and the very next step
    opens exactly those ports. On timeout nothing is printed: the `_require_free()` that follows
    reports the remaining holders.
    """
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        listening = _listen_inodes()
        if not any(port in listening for port in ports.values()):
            return
        time.sleep(0.2)


def _spawn_sidecar(service: dict, dapr_pid_file: Path) -> tuple[int, int, str]:
    """Starts the sidecar, records its identity and returns it; a failure leaves no orphan."""
    key = service["key"]
    log_path = PID_DIR / f"{key}.log"
    run_id = uuid.uuid4().hex
    with log_path.open("wb") as log:
        try:
            proc = subprocess.Popen(
                [_daprd_bin(), *service["dapr"]], stdout=log, stderr=subprocess.STDOUT,
                start_new_session=True, env={**os.environ, RUN_ID_ENV: run_id, SLOT_ENV: _DEV_SLOT})
        except OSError as exc:
            sys.exit(f"{key}: could not start daprd: {exc}")
    identity = _identity(proc.pid, run_id)
    if identity is None:
        # It is already gone: a pid file would name nothing, or, worse, a later process given
        # its number. The log is the only useful thing to point at.
        sys.exit(f"{key}: daprd (pid {proc.pid}) exited immediately; see {log_path}")
    try:
        _write_pid(dapr_pid_file, identity)
    except OSError as exc:
        # The process is running but unrecorded; without this it would be a sidecar nobody owns.
        _stop_process(proc.pid, identity)
        sys.exit(f"{key}: started daprd (pid {proc.pid}) but could not write {dapr_pid_file}: "
                 f"{exc}")
    return identity


def _reuse_app(service: dict, app_identity: tuple[int, int, str | None],
               dapr_identity: tuple[int, int, str | None] | None, wait: float,
               overrides: dict | None) -> None:
    """Waits for the just-started sidecar while leaving the running application alone.

    The application comes from an earlier `up`, so its pid file is neither rewritten nor removed;
    success is reported only when the sidecar answers and that same application still serves.
    """
    key = service["key"]
    app_port = service["app_port"]
    metrics = service["ports"].get("sidecar metrics")
    if overrides:
        print(f"  {key:16} note: reusing the running application; DEMO_CONFIG and freshly built "
              f"binaries take effect after 'restart {key}'")
    deadline = time.monotonic() + wait
    while time.monotonic() < deadline:
        if _same_process(app_identity) is False:
            sys.exit(f"{key}: the application (pid {app_identity[0]}) died while its sidecar was "
                     f"starting; run 'scripts/dev_stack.py restart {key}'")
        dapr_pid, state = _sidecar_state(service)
        if state == "up" and _listening(app_port):
            print(f"  {key:16} sidecar up on {metrics} (pid {dapr_pid}), "
                  f"app pid {app_identity[0]} reused (port {app_port})")
            return
        time.sleep(0.3)
    if dapr_identity is not None:
        _stop_pid_file(PID_DIR / f"{key}.pid", expected=dapr_identity)
        if _same_process(dapr_identity) is not False:
            sys.exit(f"{key}: sidecar did not answer within {wait:.0f}s and could not be "
                     f"proven stopped (pid {dapr_identity[0]}); the application was left running")
    else:
        # The sidecar was healthy before the wait and predates this call; forget its file only
        # if that process is gone -- a hung one still owns it.
        _forget_stale_pid(PID_DIR / f"{key}.pid")
    sys.exit(f"{key}: sidecar did not answer within {wait:.0f}s; the application was left running")


def start(service: dict, wait: float = 90.0, overrides: dict | None = None) -> None:
    """Starts the pair, serialized against other commands handling the same service."""
    with _service_lock(service["key"]):
        _start_service(service, wait, overrides)


def _start_service(service: dict, wait: float = 90.0, overrides: dict | None = None) -> None:
    key = service["key"]
    PID_DIR.mkdir(parents=True, exist_ok=True)
    app_pid_file = PID_DIR / f"{key}.app.pid"
    dapr_pid_file = PID_DIR / f"{key}.pid"

    # A pid file proves only that the number is alive, not that it is still the process we
    # started: once a process exits, the kernel may hand its number to the next one. A number
    # that is alive but not ours is refused outright -- treating the application as dead would
    # start a second copy over a stranger's port, and stopping it would signal a stranger.
    app_pid = _pid(app_pid_file)
    app_identity = None
    if app_pid is not None:
        if not _is_ours(app_pid):
            sys.exit(f"{key}: application pid file {app_pid_file} names pid {app_pid}, which is "
                     f"not this checkout's application; not starting or stopping anything — "
                     f"remove that file if it is stale, then retry")
        app_identity = _recorded_identity(app_pid_file) or _identity(app_pid)

    dapr_pid, dapr_state = _sidecar_state(service)

    if app_identity is not None and not _listening(service["app_port"]):
        # A live application that does not serve its port is a hung one: healing it means
        # restarting the pair, never starting a second copy.
        if _same_process(app_identity) is not False and _is_ours(app_pid):
            sys.exit(f"{key}: application pid {app_pid} is alive but app port "
                     f"{service['app_port']} is closed; run 'scripts/dev_stack.py restart {key}'")
        sys.exit(f"{key}: application pid file names pid {app_pid}, which no longer belongs to "
                 f"this checkout; not starting or stopping anything — remove {app_pid_file} if "
                 f"it is stale, then retry")

    if app_identity is not None and dapr_state == "up":
        if overrides:
            print(f"  {key:16} already running; DEMO_CONFIG takes effect after "
                  f"'restart {key}'")
        else:
            print(f"  {key:16} already running")
        return

    if dapr_state == "stray":
        # The metrics port answers without a pid file: someone else's sidecar, or an orphan of
        # ours. Starting anything here would collide with it, and it is not ours to stop.
        sys.exit(f"{key}: sidecar metrics port {service['ports'].get('sidecar metrics')} is "
                 f"already in use without {dapr_pid_file}; not starting anything — stop the "
                 f"holder, or run 'scripts/dev_stack.py stop-strays' if it is ours")

    # A "down" sidecar may still hold its http/grpc/internal ports, so it has to go before the
    # free-port check below -- and only when the pid is confirmed to be this checkout's daprd.
    if dapr_state == "down":
        identity = _recorded_identity(dapr_pid_file)
        if identity is None:
            # It died on its own; only a record whose process is gone is forgotten.
            _forget_stale_pid(dapr_pid_file)
        elif _same_process(identity) is False or not _is_our_daprd_for(service, identity[0]):
            sys.exit(f"{key}: sidecar pid file names pid {identity[0]}, which is not this "
                     f"service's daprd ({_cmdline(identity[0])[:80] or 'not visible'}); not "
                     f"touching it — remove {dapr_pid_file} if it is stale, then retry")
        else:
            # The expected identity alone is not enough for a legacy record: pass the owner too.
            _stop_pid_file(dapr_pid_file, expected=identity,
                           ours=lambda pid: _is_our_daprd_for(service, pid))
            # A stop that failed leaves the process and its file; starting a second sidecar
            # over a live one would only move the failure somewhere less visible.
            if _same_process(identity) is not False:
                sys.exit(f"{key}: could not stop the sidecar (pid {identity[0]}); its pid file "
                         f"was left in place — check the process, then retry")
    elif dapr_state in ("dead", "-"):
        # The process is already gone; only a stale record is forgotten. Calling `_stop_pid_file`
        # here would re-read the number and could signal a process that has since been given it.
        _forget_stale_pid(dapr_pid_file)

    if dapr_state != "up":
        # A sidecar of an earlier run keeps its ports until it is really gone, and a second daprd
        # on the same ports dies at once with "could not listen on any endpoint" -- whose only
        # visible symptom here is some *other* service failing to reach this one 90 seconds
        # later. A live application owns its app port; everything else must be free, and the
        # holder named.
        ports = {role: port for role, port in service["ports"].items()
                 if not (app_identity and role == "app")}
        _await_free({role: port for role, port in ports.items() if role != "app"})
        _require_free(key, ports)
        sidecar_identity = _spawn_sidecar(service, dapr_pid_file)
    else:
        sidecar_identity = None
        if app_identity is None:
            # The sidecar is healthy and stays; the application is what is about to be started.
            _require_free(key, {"app": service["app_port"]})

    if app_identity is not None:
        _reuse_app(service, app_identity, sidecar_identity, wait, overrides)
        return

    run_id = uuid.uuid4().hex
    env = {**os.environ, **service["env"], **(overrides or {}), RUN_ID_ENV: run_id, SLOT_ENV: _DEV_SLOT}
    with (PID_DIR / f"{key}.app.log").open("wb") as log:
        proc = subprocess.Popen(
            service["command"], cwd=service["cwd"], env=env, stdout=log,
            stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True)
    app_identity = _identity(proc.pid, run_id)
    if app_identity is not None:
        try:
            _write_pid(app_pid_file, app_identity)
        except OSError as exc:
            # Recorded or not, the process would be one nobody owns.
            _stop_process(proc.pid, app_identity)
            sys.exit(f"{key}: started the application (pid {proc.pid}) but could not write "
                     f"{app_pid_file}: {exc}")
    # When `app_identity` is None the process was already gone; the wait below reports its log.

    deadline = time.monotonic() + wait
    while time.monotonic() < deadline:
        if _listening(service["app_port"]):
            print(f"  {key:16} up on {service['app_port']} (pid {proc.pid})")
            return
        if _pid_dead(proc.pid):
            tail = (PID_DIR / f"{key}.app.log").read_text().splitlines()[-15:]
            # The sidecar is left running otherwise, and the next start reuses it over ports that
            # a fresh one would have needed -- the failure then reappears as another service's
            # timeout, with nothing pointing back here.
            _stop_pair(service)
            sys.exit(f"{key} died on startup:\n  " + "\n  ".join(tail))
        time.sleep(0.3)
    _stop_pair(service)
    sys.exit(f"{key} did not open port {service['app_port']} within {wait:.0f}s")


def _stop_problem(key: str, path: Path, outcome: str, pid: int | None) -> str:
    role = "application" if path.name.endswith(".app.pid") else "sidecar"
    if pid is None:
        return f"    {path} holds no readable pid record; left it alone — inspect it by hand"
    if outcome == "refused":
        return (f"    {path} names pid {pid}, which cannot be shown to be this checkout's "
                f"{role} (its start time or run id does not match, the record is unreadable, "
                f"or the file changed under us); nothing was signalled and the file was left "
                f"in place — check 'ps -p {pid}', then remove the file if it is stale")
    if outcome == "error":
        return (f"    {role} pid {pid} recorded in {path} could not be signalled (the pidfd or "
                f"the signal failed); the process and the file were left in place — check the "
                f"process, then retry 'scripts/dev_stack.py down {key}'")
    return (f"    {role} pid {pid} recorded in {path} survived SIGTERM and SIGKILL; the file "
            f"was left in place — check the process, then retry 'scripts/dev_stack.py down "
            f"{key}'")


def stop(service: dict) -> bool:
    """Stops the pair, serialized against other commands handling the same service."""
    with _service_lock(service["key"]):
        return _stop_service(service)


def _stop_service(service: dict) -> bool:
    """Stops the pair; True when neither half was refused or failed."""
    key = service["key"]
    results = _stop_pair(service)
    problems = [(path, outcome, pid) for path, outcome, pid in results
                if outcome in ("refused", "failed", "error")]
    stopped = any(outcome == "stopped" for _, outcome, _ in results)
    if problems:
        print(f"  {key:16} not stopped; {len(problems)} pid file(s) left in place")
        for path, outcome, pid in problems:
            print(_stop_problem(key, path, outcome, pid))
        return False
    print(f"  {key:16} {'stopped' if stopped else 'was not running'}")
    return True


def build(services: list[dict]) -> None:
    if any(s["dotnet"] for s in services):
        print("building ta_vms.sln ...")
        subprocess.run(["dotnet", "build", str(ROOT / "dotnet" / "ta_vms.sln"), "-v", "q",
                        "--nologo"], check=True)
    if any(not s["dotnet"] for s in services):
        print("building video_srv ...")
        subprocess.run(["cmake", "--build", str(ROOT / "video_srv" / "build"), "--target",
                        "vms"], check=True)


def _sidecar_state(service: dict) -> tuple[int | None, str]:
    """The recorded sidecar pid and what it is actually doing.

    A pid file alone proves nothing: it is stale after a crash, and the number may belong to
    another process by now -- including another daprd, one from another checkout that happens to
    have taken the dead one's number. So `up` needs all three: the recorded pid is alive, it is
    a daprd of this checkout, and its metrics server answers an HTTP request. A listener on the
    metrics port is not enough: a stopped or hung daprd keeps the socket while answering nothing.
    The listener alone still means the port is taken, which is what `stray` reports.
    """
    key = service["key"]
    pid_file = PID_DIR / f"{key}.pid"
    pid = _pid(pid_file)
    recorded = pid_file.exists()
    metrics = service["ports"].get("sidecar metrics")
    held = metrics is not None and _listening(metrics)
    if not recorded:
        return None, "stray" if held else "-"
    if pid is None:
        return None, "dead"
    if held and _is_our_daprd(pid) and _metrics_answers(metrics):
        return pid, "up"
    return pid, "down"


def status(services: dict[str, dict]) -> None:
    answering = 0
    missing: list[str] = []
    for key in _in_order(services):
        service = services[key]
        app = _pid(PID_DIR / f"{key}.app.pid")
        dapr, state = _sidecar_state(service)
        answering += state == "up"
        if state != "up":
            metrics = service["ports"].get("sidecar metrics")
            missing.append(f"{key} (metrics {metrics} {state})")
        label = f"{dapr}:{state}" if dapr is not None else f"-:{state}"
        if state == "stray":
            label += " (metrics listener without pid file)"
        port = "listening" if _listening(service["app_port"]) else "closed"
        print(f"  {key:16} pid={app or '-':<8} daprd={label:<16} "
              f"http={service['ports'].get('sidecar http', '-'):<6} "
              f"grpc={service['ports'].get('sidecar grpc', '-'):<6} "
              f"app={service['app_port']} {port}")
    total = len(services)
    summary = f"sidecars: {answering}/{total} answering"
    print(summary + (f": {', '.join(missing)}" if missing else ""))


def wait_sidecars(timeout: float = 120.0) -> None:
    """Blocks until every sidecar in dapr.yaml answers an HTTP request on its metrics port.

    This is what F5's "wait: sidecars ready" runs, and waiting for *every* sidecar is the whole
    point of it. It used to curl one port -- web-vms on 9190 -- which is the first app in the run
    file and therefore almost always the first one up. The gate opened while the other twelve were
    still starting, the debugger launched the applications anyway, and whichever of them beat its
    own sidecar failed to reach Dapr. The symptom was a stack that "sometimes does not come up",
    and, for the service whose sidecar lost the race, a connection refused on its app port.

    The metrics port is the right thing to probe: daprd serves it itself, so it answers whether or
    not the application behind it has started -- and the applications are started after this, by
    the debugger. The probe is an HTTP request, not a TCP connect: a stopped or hung daprd keeps
    its listener and the kernel completes the handshake from the backlog, so a connect would open
    the gate on a sidecar that answers nothing.

    Ports come from dapr.yaml, so a service added there is waited for without touching this file.
    """
    apps, _ = _run_file()
    targets = [(a["appID"], int(a["metricsPort"])) for a in apps if a.get("metricsPort")]
    if not targets:
        sys.exit(f"no sidecars with a metricsPort found in {RUN_FILE}")

    def timeout_exit(missing: list[str], unprobed: list[str]) -> None:
        # Only a probe that ran is evidence; one the deadline cut off is named as such rather than
        # reported as not ready.
        not_ready = ', '.join(missing + [f"{name} (not probed)" for name in unprobed])
        sys.exit(f"sidecars not ready after {timeout:.0f}s: {not_ready}\n"
                 f"run 'dapr stop -f .' in dotnet/ and try again, or check that terminal's log")

    deadline = time.monotonic() + timeout
    reported = 0.0
    while True:
        # Probes run one after another, each waiting at most a second, so their time is capped by
        # what is left of the deadline: thirteen hung sidecars must not stretch `timeout` to
        # thirteen seconds more than it says.
        missing = []
        unprobed: list[str] = []
        for index, (name, port) in enumerate(targets):
            left = deadline - time.monotonic()
            if left <= 0:
                unprobed = [other for other, _ in targets[index:]]
                break
            if not _metrics_answers(port, timeout=min(METRICS_PROBE_TIMEOUT, left)):
                missing.append(name)
        if not missing and not unprobed:
            print(f"sidecars ready: {len(targets)}/{len(targets)}")
            return
        if unprobed or time.monotonic() >= deadline:
            timeout_exit(missing, unprobed)
        # One line every few seconds instead of one per probe: the old curl retried sixty times
        # with --show-error and printed a failure line for each, which read like sixty errors
        # rather than one wait in progress.
        now = time.monotonic()
        if now - reported >= 5.0:
            reported = now
            print(f"waiting for {len(missing)}/{len(targets)}: {', '.join(missing)}", flush=True)
        # Sleep only up to the deadline, then report the pass that just ran: a new pass would be
        # cut off before its first probe and would name every sidecar "not probed" although they
        # were all checked a moment ago.
        time.sleep(max(0.0, min(0.5, deadline - time.monotonic())))
        if time.monotonic() >= deadline:
            timeout_exit(missing, [])


def _vite_port() -> int | None:
    """The dev server's port, read from vite.config.ts so the two cannot drift apart."""
    match = re.search(r"^\s*port:\s*(\d+)", VITE_CONFIG.read_text(), re.M)
    return int(match.group(1)) if match else None


def _listen_inodes() -> dict[int, int]:
    """TCP port -> socket inode, for every listening socket on the machine."""
    ports: dict[int, int] = {}
    for family in ("tcp", "tcp6"):
        try:
            rows = Path(f"/proc/net/{family}").read_text().splitlines()[1:]
        except OSError:
            continue
        for row in rows:
            fields = row.split()
            # st 0A is TCP_LISTEN; local_address is host:port, both hexadecimal.
            if len(fields) > 9 and fields[3] == "0A":
                ports[int(fields[1].split(":")[1], 16)] = int(fields[9])
    return ports


def _pids_by_inode() -> dict[int, set[int]]:
    """Socket inode -> the pids holding it. A set, because a forked child shares its parent's
    descriptors and the port stays open while either of them lives."""
    holders: dict[int, set[int]] = {}
    for entry in Path("/proc").iterdir():
        if not entry.name.isdigit():
            continue
        try:
            for fd in (entry / "fd").iterdir():
                link = os.readlink(fd)
                if link.startswith("socket:["):
                    holders.setdefault(int(link[8:-1]), set()).add(int(entry.name))
        except OSError:
            continue  # exited between iterdir and readlink, or belongs to another user
    return holders


def _cmdline_args(pid: int) -> list[str]:
    try:
        raw = Path(f"/proc/{pid}/cmdline").read_bytes().decode(errors="replace")
    except OSError:
        return []
    return [part for part in raw.split("\0") if part]


def _cmdline(pid: int) -> str:
    return " ".join(_cmdline_args(pid))


def _busy_ports(ports: dict[str, int]) -> list[tuple[str, int, list[int]]]:
    """Every port in `ports` (role -> number) that is already listened on, with the pids holding it.

    /proc is how the holder gets named; without it the answer is still true, only anonymous.
    """
    if not Path("/proc/net/tcp").exists():
        return [(role, port, []) for role, port in ports.items() if _listening(port)]
    inodes = _listen_inodes()
    holders = _pids_by_inode()
    return [(role, port, sorted(holders.get(inodes[port], ())))
            for role, port in ports.items() if port in inodes]


def _process_slot(pid: int) -> str | None:
    """The slot a process belongs to, from its environment; None when /proc cannot say.

    An absent variable is the default slot (empty string), so processes started by F5 without
    any slot remain recognisable. An unreadable environment is not proof of our slot.
    """
    try:
        raw = Path(f"/proc/{pid}/environ").read_bytes()
    except OSError:
        return None
    prefix = f"{SLOT_ENV}=".encode()
    for entry in raw.split(b"\0"):
        if entry.startswith(prefix):
            return entry[len(prefix):].decode(errors="replace").strip()
    return ""


def _slot_matches(pid: int) -> bool:
    slot = _process_slot(pid)
    return slot is not None and slot == _DEV_SLOT


def _is_ours(pid: int) -> bool:
    """Whether this process belongs to the checkout and to this dev slot.

    Everything F5 starts names the workspace on its command line: `dotnet <root>/dotnet/.../X.dll`,
    the two C++ binaries by absolute path, vite through <root>/.../node_modules, and daprd through
    its -resources-path. The working directory is the fallback for anything that does not.
    A process of another slot of the same checkout is never ours: the slot in its environment
    must match, and an unreadable environment refuses rather than killing on a guess.
    """
    if not _slot_matches(pid):
        return False
    root = str(ROOT)
    if root in _cmdline(pid):
        return True
    try:
        return os.readlink(f"/proc/{pid}/cwd").startswith(root)
    except OSError:
        return False


def _is_our_daprd(pid: int) -> bool:
    """Whether `pid` is a daprd of this checkout.

    Checked before stopping a sidecar recorded in a pid file: the number may have been reused by
    an unrelated process, and that must never be signalled.
    """
    try:
        if Path(os.readlink(f"/proc/{pid}/exe")).name != "daprd":
            return False
    except OSError:
        return False
    return _is_ours(pid)


def _is_our_app(service: dict, pid: int) -> bool:
    """Whether `pid` runs this service's application.

    Only a legacy one-number pid file needs this: it records no start time, so the program on
    the command line is what tells our process from the number's later owner.
    """
    return _is_ours(pid) and service["command"][-1] in _cmdline_args(pid)


def _is_our_daprd_for(service: dict, pid: int) -> bool:
    """Whether `pid` is this service's sidecar, for a legacy one-number pid file.

    `_is_our_daprd()` alone is true for any daprd of this checkout, including another service's
    or one started by F5; the app id on its command line pins it to this service.
    """
    if not _is_our_daprd(pid):
        return False
    args = _cmdline_args(pid)
    try:
        return args[args.index("-app-id") + 1] == service["key"]
    except (ValueError, IndexError):
        return False


def _await_gone(busy: dict[int, int], wanted: dict[int, str], pids: list[int],
                timeout: float = 15.0) -> None:
    """Blocks until every port in `busy` is free and every process in `pids` is gone, escalating to
    SIGKILL once before giving up.

    Waiting is the whole point: a dying daprd holds its listeners until it is really gone, and the
    step after this opens exactly those ports.
    """
    def remaining() -> list[str]:
        listening = _listen_inodes()
        return ([f"{port} ({wanted[port]})" for port in busy if port in listening]
                + [f"pid {pid}" for pid in pids if not _pid_dead(pid)])

    deadline = time.monotonic() + timeout
    left = remaining()
    while left and time.monotonic() < deadline:
        time.sleep(0.2)
        left = remaining()
    if not left:
        return

    for pid in pids:
        if not _pid_dead(pid):
            try:
                os.kill(pid, signal.SIGKILL)
            except OSError:
                pass
    time.sleep(1.0)
    if (left := remaining()):
        sys.exit("stop-strays: still there after SIGKILL: " + ", ".join(left))
    print("  (needed SIGKILL)")


def _stray_dapr_cli() -> list[int]:
    """Leftover multi-app `dapr run` processes belonging to this checkout.

    Looked up by identity rather than by port, because it holds none -- which is exactly why it
    survives everything else. VS Code's Stop ends the debug sessions, each one's postDebugTask runs
    `dapr stop --app-id X`, the sidecars die one by one, and their supervisor is left alive with
    nothing to supervise. VS Code still counts 'dapr: sidecars up' as a running background task, so
    the next F5 never starts a new one and the stack simply does not come up -- with every port
    free and nothing to point at. Observed.
    """
    found: list[int] = []
    root = str(ROOT)
    for entry in Path("/proc").iterdir():
        if not entry.name.isdigit():
            continue
        pid = int(entry.name)
        try:
            if Path(os.readlink(f"/proc/{pid}/exe")).name != "dapr":
                continue
            if "run" not in _cmdline(pid).split():
                continue
            if not os.readlink(f"/proc/{pid}/cwd").startswith(root):
                continue
            if not _slot_matches(pid):
                continue
        except OSError:
            continue
        found.append(pid)
    return found


def stop_strays() -> None:
    """Frees every port the stack is about to need, and refuses to start if it cannot.

    `dapr stop -f .` ends the sidecars, and nothing ends the applications: VS Code does not stop a
    debug session when a new one starts, and a session that was interrupted rather than stopped
    leaves its processes running. Either way the next F5 launches a service whose port is already
    taken -- which surfaces much later as a service that "did not come up", not as a port message.

    A port is only cleared when its holder is recognisably ours. Anything else is reported and
    fails the run: silently killing a stranger's process because it sits on 5432 or 5173 would be
    a far worse outcome than not starting.
    """
    if not Path("/proc/net/tcp").exists():
        print("stop-strays: needs /proc, so nothing was swept -- close the old run's terminals by hand")
        return

    apps, _ = _run_file()
    wanted: dict[int, str] = {}
    for app in apps:
        app_id = app["appID"]
        for field, role in PORT_FIELDS:
            if field in app:
                wanted[int(app[field])] = f"{app_id} {role}"
    vite = _vite_port()
    if vite:
        wanted[vite] = "frontend (vite)"

    def survey() -> tuple[dict[int, int], dict[int, list[str]], list[tuple[int, set[int]]]]:
        """(busy ports, pids to signal with what they hold, ports whose holder is not ours)."""
        inodes = _listen_inodes()
        busy = {port: inodes[port] for port in wanted if port in inodes}
        holders = _pids_by_inode()
        victims: dict[int, list[str]] = {}
        unknown: list[tuple[int, set[int]]] = []
        for port, inode in sorted(busy.items()):
            pids = holders.get(inode, set())
            mine = {pid for pid in pids if _is_ours(pid)}
            if not mine:
                unknown.append((port, pids))
            for pid in mine:
                victims.setdefault(pid, []).append(f"{port} ({wanted[port]})")
        return busy, victims, unknown

    # The whole picture is read before anything is signalled, and this ordering is the point: the
    # refusal below has to leave a running stack exactly as it found it. The first version of this
    # ended the leftover `dapr run` up front -- so a foreign port made it take every sidecar down
    # on its way to announcing that it had changed nothing.
    clis = _stray_dapr_cli()
    busy, victims, unknown = survey()
    if unknown:
        # A holder that cannot be named is usually one that is on its way out: /proc/net/tcp is
        # read before the descriptor scan, so a socket closed in between looks exactly like a
        # stranger's. Ask once more before refusing to start over it.
        time.sleep(0.5)
        busy, victims, unknown = survey()
    if unknown:
        print("stop-strays: refusing to start, these ports are held by processes that are not ours:")
        for port, pids in unknown:
            who = ", ".join(f"pid {pid}: {_cmdline(pid)[:80]}" for pid in pids)
            print(f"  {port} ({wanted[port]}) -- {who or 'not visible to this user'}")
        sys.exit(1)

    # The supervisor first: ending it is the graceful way to take its sidecars down with it, and
    # whatever it fails to take down is in `victims` anyway.
    for pid in clis:
        print(f"  ending leftover `dapr run` (pid {pid}) -- holds no port, but keeps the task alive")
        try:
            os.kill(pid, signal.SIGTERM)
        except OSError:
            pass
    for pid, ports in sorted(victims.items()):
        print(f"  killing pid {pid} on {', '.join(ports)}: {_cmdline(pid)[:70]}")
        try:
            os.kill(pid, signal.SIGTERM)
        except OSError:
            pass

    _await_gone(busy, wanted, [*victims, *clis])
    if clis:
        # Gone from /proc is not yet gone for VS Code: it still counts 'dapr: sidecars up' as
        # running until it has handled the exit, and a new instance started before that has been
        # seen to be terminated along with the old one's terminal. A moment costs nothing here.
        time.sleep(2.0)
    if busy or clis:
        print(f"stop-strays: freed {len(busy)} port(s)")
    else:
        print(f"stop-strays: all {len(wanted)} ports free")


def main() -> None:
    argv = sys.argv[1:]
    if not argv:
        sys.exit(__doc__)
    action, argv = argv[0], argv[1:]

    # Answered from dapr.yaml alone: this must work for sidecars that have no launch
    # configuration (VmsSingleton), which the join below would drop.
    if action == "wait-sidecars":
        wait_sidecars(float(argv[0]) if argv else 120.0)
        return
    if action == "stop-strays":
        stop_strays()
        return

    do_build = "--build" in argv
    no_demo = "--no-demo" in argv
    # F5's launch.json names the demo; the flag wins over it without editing the file. An empty
    # value is what both demo installers read as "off".
    overrides = {"DEMO_CONFIG": ""} if no_demo else None
    names = [a for a in argv if not a.startswith("-")]

    services = _services()
    if not services:
        sys.exit(f"no services found — {RUN_FILE.name} and .vscode/launch.json do not line up "
                 f"on any project directory")
    unknown = [n for n in names if n not in services]
    if unknown:
        sys.exit(f"unknown service(s): {', '.join(unknown)}\nknown: {', '.join(services)}")
    chosen = [services[k] for k in (names or _in_order(services))]

    if action == "status":
        status(services)
    elif action == "up":
        if do_build:
            build(chosen)
            print("note: --build does not restart running services; "
                  "use 'restart <service>' to apply new binaries")
        if overrides:
            print("demo configuration off (--no-demo)")
        print("starting:")
        for service in chosen:
            start(service, overrides=overrides)
    elif action == "down":
        print("stopping:")
        failed = [s["key"] for s in reversed(chosen) if not stop(s)]
        if failed:
            sys.exit(f"down: could not stop: {', '.join(failed)}; everything else was stopped")
    elif action == "restart":
        if not names:
            sys.exit("restart needs at least one service name")
        print("stopping:")
        failed = [s["key"] for s in reversed(chosen) if not stop(s)]
        if do_build:
            build(chosen)
        if overrides:
            print("demo configuration off (--no-demo)")
        print("starting:")
        for service in chosen:
            if service["key"] in failed:
                print(f"  {service['key']:16} not restarted: it was not stopped (see above)")
                continue
            start(service, overrides=overrides)
        if failed:
            sys.exit(f"restart: could not stop: {', '.join(failed)}; those services were left "
                     f"as they were")
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main()
