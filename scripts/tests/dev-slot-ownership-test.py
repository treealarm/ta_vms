#!/usr/bin/env python3
"""Regression checks for dev slot ownership (A1).

One checkout, two TAVMS_DEV_SLOT values, one app id: each slot owns its pid directory, its
instance ports file and its registry owner; a process of another slot or an unprovable process
is never signalled. Processes are simulated with short-lived python children.
"""

from __future__ import annotations

import importlib.util
import os
import signal
import socket
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

SCRIPTS = Path(__file__).resolve().parent.parent
ROOT = SCRIPTS.parent
SLOT_ENV = "TAVMS_DEV_SLOT"


def _load(name: str, filename: str, slot: str | None):
    """Loads a dev script module with TAVMS_DEV_SLOT set to `slot` (None unsets it)."""
    previous = os.environ.get(SLOT_ENV)
    if slot is None:
        os.environ.pop(SLOT_ENV, None)
    else:
        os.environ[SLOT_ENV] = slot
    try:
        spec = importlib.util.spec_from_file_location(name, SCRIPTS / filename)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return module
    finally:
        if previous is None:
            os.environ.pop(SLOT_ENV, None)
        else:
            os.environ[SLOT_ENV] = previous


def _load_invalid(filename: str, slot: str):
    previous = os.environ.get(SLOT_ENV)
    os.environ[SLOT_ENV] = slot
    try:
        spec = importlib.util.spec_from_file_location(f"invalid_{slot}", SCRIPTS / filename)
        module = importlib.util.module_from_spec(spec)
        try:
            spec.loader.exec_module(module)
            return None
        except SystemExit as error:
            return error
    finally:
        if previous is None:
            os.environ.pop(SLOT_ENV, None)
        else:
            os.environ[SLOT_ENV] = previous


def _wait_for_port(port: int, timeout: float = 5.0) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        with socket.socket() as sock:
            sock.settimeout(0.2)
            if sock.connect_ex(("127.0.0.1", port)) == 0:
                return
        time.sleep(0.05)
    raise AssertionError(f"port {port} did not open")


def _spawn_listener(slot: str, extra_args: list[str] | None = None) -> tuple[subprocess.Popen, int]:
    script = (
        "import socket, sys, time\n"
        "s = socket.socket()\n"
        "s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)\n"
        "s.bind(('127.0.0.1', 0))\n"
        "s.listen()\n"
        "print(s.getsockname()[1], flush=True)\n"
        "time.sleep(30)\n"
    )
    env = {**os.environ}
    if slot:
        env[SLOT_ENV] = slot
    else:
        env.pop(SLOT_ENV, None)
    process = subprocess.Popen(
        [sys.executable, "-c", script, str(ROOT), *(extra_args or [])],
        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, text=True)
    assert process.stdout is not None
    line = process.stdout.readline().strip()
    if not line.isdigit():
        process.kill()
        raise AssertionError(f"listener did not start: {line!r}")
    port = int(line)
    _wait_for_port(port)
    return process, port


def _alive(pid: int) -> bool:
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


class SlotValidationTests(unittest.TestCase):
    def test_invalid_slots_are_refused_by_both_scripts(self):
        for filename in ("dev_stack.py", "dev-instances.py"):
            for bad in ("../escape", "a/b", "Bad", "-lead", "x" * 21):
                self.assertIsNotNone(_load_invalid(filename, bad), f"{filename} accepted {bad!r}")

    def test_default_and_slot_paths_are_separate(self):
        stack_default = _load("stack_default", "dev_stack.py", None)
        stack_slot = _load("stack_slot_a", "dev_stack.py", "slot-a")
        self.assertEqual(stack_default.PID_DIR, Path("/tmp/web_vms-dapr"))
        self.assertEqual(stack_slot.PID_DIR, Path("/tmp/web_vms-dapr/slot-a"))

        inst_default = _load("inst_default", "dev-instances.py", None)
        inst_a = _load("inst_a", "dev-instances.py", "slot-a")
        inst_b = _load("inst_b", "dev-instances.py", "slot-b")
        self.assertEqual(inst_default.PORTS_FILE, ROOT / "data" / "instances" / "ports.json")
        self.assertEqual(inst_default._owner_key(), "dev")
        self.assertEqual(inst_default.PID_DIR, Path("/tmp/web_vms-instances"))
        self.assertNotEqual(inst_a.PORTS_FILE, inst_b.PORTS_FILE)
        self.assertIn("slot-a", str(inst_a.PORTS_FILE))
        self.assertNotEqual(inst_a._owner_key(), inst_b._owner_key())
        self.assertEqual(inst_a._owner_key(), "dev:slot-a")


class DevStackSlotTests(unittest.TestCase):
    def _stray_module(self, slot: str, port: int):
        module = _load(f"stack_{slot}", "dev_stack.py", slot)
        app = {"appID": "vms", "appPort": str(port)}
        module._run_file = lambda: ([app], ROOT)
        module._vite_port = lambda: None
        return module

    def test_stop_strays_refuses_a_process_of_another_slot_and_kills_its_own(self):
        process, port = _spawn_listener("slot-a")
        try:
            other = self._stray_module("slot-b", port)
            with self.assertRaises(SystemExit) as refused:
                other.stop_strays()
            self.assertNotEqual(refused.exception.code, 0)
            self.assertTrue(_alive(process.pid), "another slot's process was signalled")

            own = self._stray_module("slot-a", port)
            own.stop_strays()
            process.wait(timeout=5)
            self.assertFalse(_alive(process.pid))
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)

    def test_default_slot_still_recognises_a_process_without_the_variable(self):
        process, port = _spawn_listener("")
        try:
            # Remove the explicit empty variable from the helper to model an F5 process.
            other = self._stray_module("", port)
            self.assertTrue(other._is_ours(process.pid))
            other.stop_strays()
            process.wait(timeout=5)
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)


class DevInstancesSlotTests(unittest.TestCase):
    def _module_with_pid_dir(self, name: str, slot: str, directory: Path):
        module = _load(name, "dev-instances.py", slot)
        module.PID_DIR = directory
        module.LOG_DIR = directory / "logs"
        return module

    def test_stop_refuses_another_slots_process_and_leaves_its_pid_file(self):
        marker = "-app-id test-inst"
        process, _ = _spawn_listener("slot-a", ["-app-id", "test-inst"])
        work = Path(tempfile.mkdtemp(prefix="dev-instances-slot-"))
        try:
            pid_dir = work / "pids"
            pid_dir.mkdir()
            (pid_dir / "test-inst.pid").write_text(f"{process.pid} {marker}\n")
            other = self._module_with_pid_dir("other", "slot-b", pid_dir)
            with self.assertRaises(SystemExit):
                other.stop("test-inst")
            self.assertTrue(_alive(process.pid))
            self.assertTrue((pid_dir / "test-inst.pid").exists())

            own = self._module_with_pid_dir("own", "slot-a", pid_dir)
            self.assertEqual(own.running_pid("test-inst"), process.pid)
            own.stop("test-inst")
            process.wait(timeout=5)
            self.assertFalse((pid_dir / "test-inst.pid").exists())
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)

    def test_foreign_or_unreadable_pid_is_refused_before_any_signal(self):
        process, _ = _spawn_listener("slot-a")
        work = Path(tempfile.mkdtemp(prefix="dev-instances-slot-"))
        try:
            pid_dir = work / "pids"
            pid_dir.mkdir()
            module = self._module_with_pid_dir("foreign", "slot-a", pid_dir)
            # A process of this checkout and slot, but with a command line that names no marker.
            (pid_dir / "bad-marker.pid").write_text(f"{process.pid} -app-id something-else\n")
            with self.assertRaises(SystemExit):
                module.stop("bad-marker")
            self.assertTrue(_alive(process.pid))
            (pid_dir / "bad-marker.pid").unlink()

            (pid_dir / "unreadable.pid").write_text("not a pid record\n")
            with self.assertRaises(SystemExit):
                module.stop("unreadable")
            self.assertTrue((pid_dir / "unreadable.pid").exists())
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)

    def test_down_checks_all_before_stopping_any(self):
        ours, _ = _spawn_listener("slot-a", ["marker-ok"])
        foreign, _ = _spawn_listener("slot-b", ["marker-other"])
        work = Path(tempfile.mkdtemp(prefix="dev-instances-slot-"))
        try:
            pid_dir = work / "pids"
            pid_dir.mkdir()
            module = self._module_with_pid_dir("down", "slot-a", pid_dir)
            (pid_dir / "a.pid").write_text(f"{ours.pid} marker-ok\n")
            (pid_dir / "b.pid").write_text(f"{foreign.pid} marker-other\n")
            # b is another slot's process: down refuses and leaves both alive.
            with self.assertRaises(SystemExit):
                module.down()
            self.assertTrue(_alive(ours.pid))
            self.assertTrue(_alive(foreign.pid))
        finally:
            for process in (ours, foreign):
                if process.poll() is None:
                    process.kill()
                    process.wait(timeout=5)

    def test_start_and_release_repeat_with_slot_marker(self):
        work = Path(tempfile.mkdtemp(prefix="dev-instances-slot-"))
        pid_dir = work / "pids"
        pid_dir.mkdir()
        module = self._module_with_pid_dir("repeat", "slot-a", pid_dir)
        script = "import time; time.sleep(30)"
        command = [sys.executable, "-c", script, str(ROOT)]
        env = {**os.environ, SLOT_ENV: "slot-a"}
        marker = str(ROOT)
        try:
            module.start("app", command, env, marker)
            pid = module.running_pid("app")
            self.assertIsNotNone(pid)
            module.start("app", command, env, marker)
            self.assertEqual(module.running_pid("app"), pid)
            module.stop("app")
            self.assertIsNone(module.running_pid("app"))
            self.assertFalse(_alive(pid))
            module.start("app", command, env, marker)
            self.assertIsNotNone(module.running_pid("app"))
            module.stop("app")
        finally:
            for path in pid_dir.glob("*.pid"):
                try:
                    pid = int(path.read_text().split()[0])
                except (OSError, ValueError, IndexError):
                    continue
                if _alive(pid):
                    try:
                        os.kill(pid, signal.SIGKILL)
                    except OSError:
                        pass

    def test_explicit_registry_modes_are_distinct(self):
        work = Path(tempfile.mkdtemp(prefix="dev-registry-"))
        previous_registry = os.environ.get("TAVMS_REGISTRY_DIR")
        previous_isolated = os.environ.get("TAVMS_DEV_ISOLATED")
        try:
            os.environ["TAVMS_REGISTRY_DIR"] = str(work / "shared")
            os.environ.pop("TAVMS_DEV_ISOLATED", None)
            module = _load("reg_explicit", "dev-instances.py", "slot-a")
            self.assertEqual(module._dev_registry_dir(), str(work / "shared"))

            os.environ.pop("TAVMS_REGISTRY_DIR", None)
            os.environ["TAVMS_DEV_ISOLATED"] = "1"
            isolated = _load("reg_isolated", "dev-instances.py", "slot-a")
            self.assertEqual(Path(isolated._dev_registry_dir()),
                             ROOT / "data" / "instances" / "registry")

            # When the shared registry cannot be used, there is no silent fallback.
            os.environ.pop("TAVMS_DEV_ISOLATED", None)

            def refuse(*_args, **_kwargs):
                raise OSError("permission denied")

            fallback = _load("reg_shared", "dev-instances.py", "slot-a")
            fallback.Path = refuse
            with self.assertRaises(SystemExit):
                fallback._dev_registry_dir()
        finally:
            if previous_registry is None:
                os.environ.pop("TAVMS_REGISTRY_DIR", None)
            else:
                os.environ["TAVMS_REGISTRY_DIR"] = previous_registry
            if previous_isolated is None:
                os.environ.pop("TAVMS_DEV_ISOLATED", None)
            else:
                os.environ["TAVMS_DEV_ISOLATED"] = previous_isolated


if __name__ == "__main__":
    unittest.main()
