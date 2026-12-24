"""Manage the shared Linux Android E2E emulator and Appium server."""
from contextlib import contextmanager
import json
from pathlib import Path
import subprocess
import time
import urllib.request

from android_host import require_avd
from host import run, BlockedError, finish_cleanup, require_free_ports, stop_child, wait_http


def appium_ready():
    """Detect an already running Appium server without restarting it."""
    try:
        with urllib.request.urlopen("http://127.0.0.1:4723/status", timeout=2) as response:
            return json.load(response).get("value", {}).get("ready") is True
    except (OSError, ValueError):
        return False


def emulator_ready(adb):
    """Inspect only the fixed dedicated emulator serial."""
    result = subprocess.run([adb, "-s", "emulator-5554", "shell", "getprop", "sys.boot_completed"],
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, timeout=10)
    return result.returncode == 0 and result.stdout.strip() == "1"


def start_hosts(processes, log, adb, avd):
    """Reuse live hosts or start owned processes with bounded readiness waits."""
    if not appium_ready():
        require_free_ports(4723)
        start_process(processes, log, [
            "appium", "--address", "127.0.0.1", "--port", "4723", "--log-level", "warn", "--log-no-colors",
        ])
        wait_http("http://127.0.0.1:4723/status")
    if not emulator_ready(adb):
        require_free_ports(5554, 5555)
        start_process(processes, log, [
            "emulator", "-avd", avd, "-port", "5554",
            "-no-window", "-no-audio", "-no-boot-anim", "-gpu", "swiftshader", "-accel", "on",
            "-skin", "720x1600", "-feature", "-Vulkan",
            # Without -lowram the API 36 image raises a 1536 MiB request to 2560 MiB.
            "-lowram", "-memory", "1536", "-cores", "2", "-no-snapshot", "-no-metrics", "-read-only",
        ])
        deadline = time.monotonic() + 180
        while not emulator_ready(adb):
            if time.monotonic() > deadline:
                raise RuntimeError("Dedicated emulator did not boot within 180 seconds")
            time.sleep(2)
        require_avd(adb, "emulator-5554", avd)
        run(adb, "-s", "emulator-5554", "shell", "wm", "density", "280", timeout=30)
        wait_for_boot_io()


def wait_for_boot_io():
    """Keep APK transfer out of the initial post-boot disk burst on shared Linux hosts."""
    pressure = Path("/proc/pressure/io")
    if not pressure.is_file():
        return
    print("Waiting for emulator boot I/O to settle...", flush=True)
    time.sleep(60)
    for elapsed in range(60, 181, 5):
        full = next((line for line in pressure.read_text().splitlines() if line.startswith("full ")), "")
        if not full or float(full.split("avg10=")[1].split()[0]) < 10:
            return
        if elapsed < 180:
            time.sleep(5)
    raise BlockedError("Host I/O pressure remained high after emulator boot")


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
def managed_hosts(log_path, adb, avd):
    """Keep emulator and Appium available through work and teardown."""
    processes = []
    with log_path.open("w") as log:
        try:
            start_hosts(processes, log, adb, avd)
            yield
        finally:
            stop_hosts(processes)
