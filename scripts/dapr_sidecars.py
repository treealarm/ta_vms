#!/usr/bin/env python3
"""Runs the dev stack's Dapr sidecars, using the Plan 48 stand's Consul setup when it is prepared.

`dotnet/dapr.yaml` is the normal single-machine run file: sidecars use mDNS and advertise
127.0.0.1, which works only when every sidecar is on this host. `tests/distributed/plan48_stand.py
up` writes `<work>/f5/dapr.yaml`, which carries the same sidecars bound to a Consul agent with the
host's LAN address instead; without that file this script does exactly what the task used to do.

Usage:
    dapr_sidecars.py up
    dapr_sidecars.py down
"""

from __future__ import annotations

import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WORK = Path(os.environ.get("PLAN48_STAND_DIR", str(ROOT.parent / "plan48-stand"))).resolve()
STAND_RUN_FILE = WORK / "f5" / "dapr.yaml"
STAND_ENV_FILE = WORK / "f5" / "dapr.env"


def _stand_env() -> dict[str, str]:
    env: dict[str, str] = {}
    for raw in STAND_ENV_FILE.read_text(encoding="utf-8").splitlines():
        line = raw.split("#", 1)[0].strip()
        if not line or "=" not in line:
            continue
        key, value = line.split("=", 1)
        env[key.strip()] = value.strip()
    return env


def main() -> int:
    if len(sys.argv) != 2 or sys.argv[1] not in ("up", "down"):
        print("usage: dapr_sidecars.py up|down", file=sys.stderr)
        return 2
    action = sys.argv[1]

    env = os.environ.copy()
    if STAND_RUN_FILE.is_file():
        env.update(_stand_env())
        run_file = STAND_RUN_FILE
    else:
        run_file = ROOT / "dotnet" / "dapr.yaml"

    args = ["dapr", "stop" if action == "down" else "run", "-f", str(run_file)]
    os.chdir(ROOT / "dotnet")
    if os.name == "nt":
        return subprocess.call(args, env=env)
    os.execvpe(args[0], args, env)
    return 0


if __name__ == "__main__":
    sys.exit(main())
