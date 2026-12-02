"""Build and install Catchlogr's disposable Android app on a dedicated emulator."""
from contextlib import contextmanager
from pathlib import Path
import re
import subprocess

from host import BlockedError, ROOT, finish_cleanup, run, wait_http

HERE = Path(__file__).resolve().parent
PACKAGE = "com.catchlogr.e2e"


@contextmanager
def prepare_android(adb, device, env):
    """Own only the app data for the E2E package installed by this run."""
    require_booted(adb, device)
    wait_http("http://127.0.0.1:4723/status")
    installed = False
    try:
        with finish_cleanup():
            install_android(adb, device)
            installed = True
        clear_android(adb, device)
        env["E2E_ACTIVITY"] = resolve_activity(adb, device)
        yield
    finally:
        if installed:
            with finish_cleanup():
                clear_android(adb, device)


def build_android(device, env):
    """Build the Local E2E identity before starting the emulator."""
    if not re.fullmatch(r"emulator-[0-9]+", device):
        raise BlockedError("E2E runner accepts emulator serials only")
    android_sdk = Path(env.get("ANDROID_HOME", ""))
    java = env.get("JAVA_HOME")
    if not java or not (android_sdk / "platform-tools" / "adb").is_file():
        raise BlockedError("Set JAVA_HOME and ANDROID_HOME using the Android host setup")
    run("dotnet", "build", "src/Catchlogr.Mobile/Catchlogr.Mobile.csproj",
        "-f", "net10.0-android", "-c", "Local", "-p:RuntimeIdentifier=android-x64",
        f"-p:DirectoryBuildTargetsPath={HERE / 'android-only.targets'}",
        "-p:AndroidPackageFormats=apk", "-p:EmbedAssembliesIntoApk=true",
        f"-p:AndroidSdkDirectory={android_sdk}", f"-p:JavaSdkDirectory={java}", env=env)
    return str(android_sdk / "platform-tools" / "adb")


def require_booted(adb, device):
    """Report a missing or unbooted device before building."""
    try:
        booted = run(adb, "-s", device, "shell", "getprop", "sys.boot_completed",
                     capture_output=True, text=True, timeout=10)
    except (subprocess.CalledProcessError, subprocess.TimeoutExpired) as error:
        raise BlockedError(f"Dedicated emulator {device} is unavailable") from error
    if booted.stdout.strip() != "1":
        raise BlockedError("Start the dedicated Android emulator and wait for boot")


def install_android(adb, device):
    """Replace only the dedicated E2E package."""
    apk = ROOT / "src/Catchlogr.Mobile/bin/Local/net10.0-android/android-x64/com.catchlogr.e2e-Signed.apk"
    if not apk.is_file():
        raise RuntimeError("Build did not produce the E2E package")
    run(adb, "-s", device, "install", "--no-incremental", "-r", str(apk), timeout=120)


def clear_android(adb, device):
    """Stop the E2E app and remove its local data."""
    cleared = run(adb, "-s", device, "shell", "pm", "clear", PACKAGE,
                  capture_output=True, text=True, timeout=30)
    if cleared.stdout.strip() != "Success":
        raise RuntimeError("Could not clear the E2E application's data")


def resolve_activity(adb, device):
    """Resolve the installed E2E package's launch activity."""
    output = run(adb, "-s", device, "shell", "cmd", "package", "resolve-activity", "--brief", PACKAGE,
                 capture_output=True, text=True, timeout=30).stdout.strip().splitlines()
    if not output or not output[-1].startswith(PACKAGE + "/"):
        raise RuntimeError("Could not resolve the E2E application activity")
    return output[-1].split("/", 1)[1]
