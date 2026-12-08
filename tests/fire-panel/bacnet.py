"""Routed BACnet for the bench: read the zones and reset the panel.

The reset is a LifeSafetyOperation, which the simulator exposes only over BACnet. The helper under
spike/ is test-only and not part of the solution; production code is VmsBacnet's own client.

It runs the helper through `dotnet run`, so the bench needs the .NET SDK (the stack needs it too).
"""

import subprocess
from pathlib import Path

HELPER = Path(__file__).resolve().parent / "spike" / "FirePanelSpike.csproj"


def _run(*args):
    result = subprocess.run(
        ["dotnet", "run", "--project", str(HELPER), "--", *args],
        capture_output=True,
        text=True,
        check=False,
    )
    if result.returncode != 0:
        raise RuntimeError(f"bacnet helper failed ({result.returncode}): {result.stderr.strip()}")
    return result.stdout


def read_zones():
    """{instance: (name, present_value)} for every LifeSafetyZone in the panel."""
    zones = {}
    for line in _run("read").splitlines():
        if not line.strip():
            continue
        instance, name, value = line.split("\t")
        zones[int(instance)] = (name, int(value))
    return zones


def reset(*objects):
    """Send LifeSafetyOperation reset to the given objects (lsp:1, lsz:1, ...)."""
    if not objects:
        return
    _run("reset", *objects)
