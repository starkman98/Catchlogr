"""Manage the shared Linux Android E2E emulator and Appium server."""
import os
from contextlib import contextmanager
import json
import subprocess
import time
import urllib.request

from host import BlockedError, finish_cleanup, require_free_ports, stop_child, wait_http


def appium_ready():
    """Detect an already running Appium server without restarting it."""
    try:
        with urllib.request.urlopen("http://127.0.0.1:4723/status", timeout=2) as response:
            return json.load(response).get("value", {}).get("ready") is True
    except (OSError, ValueError):
        return False


def emulator_ready():
    """Inspect only the fixed dedicated emulator serial."""
    result = subprocess.run(["adb", "-s", "emulator-5554", "shell", "getprop", "sys.boot_completed"],
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, timeout=10)
    return result.returncode == 0 and result.stdout.strip() == "1"


def start_hosts(processes, log):
    """Reuse live hosts or start owned processes with bounded readiness waits."""
    avd = os.environ.get("E2E_AVD", "catchlogr-api36")
    if not emulator_ready():
        require_free_ports(5554, 5555)
        start_process(processes, log, [
            "emulator", "-avd", avd, "-port", "5554",
            "-no-window", "-no-audio", "-no-boot-anim", "-gpu", "swiftshader", "-accel", "on",
            "-memory", "3072", "-cores", "4", "-no-snapshot", "-no-metrics", "-read-only",
        ])
        deadline = time.monotonic() + 180
        while not emulator_ready():
            if time.monotonic() > deadline:
                raise RuntimeError("Dedicated emulator did not boot within 180 seconds")
            time.sleep(2)
    require_avd(avd)
    if not appium_ready():
        require_free_ports(4723)
        start_process(processes, log, [
            "appium", "--address", "127.0.0.1", "--port", "4723", "--log-level", "warn", "--log-no-colors",
        ])
        wait_http("http://127.0.0.1:4723/status")


def require_avd(avd):
    """Refuse to install test builds on an unrelated emulator at the default serial."""
    response = subprocess.run(["adb", "-s", "emulator-5554", "emu", "avd", "name"],
                              capture_output=True, text=True, timeout=10)
    if response.returncode != 0 or response.stdout.splitlines()[:1] != [avd]:
        raise BlockedError(f"emulator-5554 must be the dedicated {avd} AVD")


def start_process(processes, log, command):
    """Register a child before honoring cancellation."""
    with finish_cleanup():
        try:
            processes.append(subprocess.Popen(command, stdout=log, stderr=log, start_new_session=True))
        except FileNotFoundError as error:
            raise BlockedError(f"Missing Android host prerequisite: {command[0]}") from error


def stop_hosts(processes):
    """Stop only process groups the runner started."""
    with finish_cleanup():
        for process in reversed(processes):
            stop_child(process, timeout=15)


@contextmanager
def managed_hosts(log_path):
    """Keep emulator and Appium available through work and teardown."""
    processes = []
    with log_path.open("w") as log:
        try:
            start_hosts(processes, log)
            yield
        finally:
            stop_hosts(processes)
