"""Build and install Catchlogr's disposable Android app on a dedicated emulator."""
from contextlib import contextmanager
from pathlib import Path
import re
import subprocess

from host import BlockedError, ROOT, finish_cleanup, run, wait_http

HERE = Path(__file__).resolve().parent
PACKAGE = "com.catchlogr.e2e"
DEFAULT_AVD = "catchlogr-api36"


@contextmanager
def prepare_android(adb, device, env):
    """Own only the app data for the E2E package installed by this run."""
    require_booted(adb, device)
    require_avd(adb, device, env.get("E2E_AVD", DEFAULT_AVD))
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
    run("dotnet", "build", "src/Catchlogr.Mobile/Catchlogr.Mobile.csproj", "--disable-build-servers",
        "-f", "net10.0-android", "-c", "Local", "-p:RuntimeIdentifier=android-x64",
        f"-p:DirectoryBuildTargetsPath={HERE / 'android-only.targets'}",
        "-p:AndroidPackageFormats=apk", "-p:EmbedAssembliesIntoApk=true",
        f"-p:AndroidSdkDirectory={android_sdk}", f"-p:JavaSdkDirectory={java}", env=env)
    return str(android_sdk / "platform-tools" / "adb")


def require_booted(adb, device):
    """Report a missing or unbooted device before building."""
    unavailable = f"Dedicated emulator {device} is unavailable"
    booted = read_device(adb, device, ("shell", "getprop", "sys.boot_completed"), unavailable)
    if booted.strip() != "1":
        raise BlockedError("Start the dedicated Android emulator and wait for boot")


def require_avd(adb, device, avd):
    """Verify the selected serial belongs to the designated test AVD."""
    reason = f"{device} must be the dedicated {avd} AVD"
    name = read_device(adb, device, ("emu", "avd", "name"), reason)
    if name.splitlines()[:1] != [avd]:
        raise BlockedError(reason)


def read_device(adb, device, command, reason):
    """Read emulator properties with a bounded wait and a clear blocker."""
    try:
        return run(adb, "-s", device, *command, capture_output=True, text=True, timeout=10).stdout
    except (subprocess.CalledProcessError, subprocess.TimeoutExpired) as error:
        raise BlockedError(reason) from error


def install_android(adb, device):
    """Replace only the dedicated E2E package."""
    apk = ROOT / "src/Catchlogr.Mobile/bin/Local/net10.0-android/android-x64/com.catchlogr.e2e-Signed.apk"
    if not apk.is_file():
        raise RuntimeError("Build did not produce the E2E package")
    reason = "Android package service unavailable before E2E installation"
    if not read_device(adb, device, ("shell", "pm", "path", "android"), reason).startswith("package:"):
        raise BlockedError(reason)
    # Separate APK transfer from package processing so transport failures are visible.
    run(adb, "-s", device, "install", "--no-streaming", "--no-incremental", "-r", str(apk), timeout=120)


def clear_android(adb, device):
    """Stop the E2E app and remove its local data."""
    reason = "Could not clear the E2E application's data"
    try:
        cleared = run(adb, "-s", device, "shell", "pm", "clear", PACKAGE,
                      capture_output=True, text=True, timeout=30)
    except (OSError, subprocess.SubprocessError) as error:
        raise RuntimeError(reason) from error
    if cleared.stdout.strip() != "Success":
        raise RuntimeError(reason)


def resolve_activity(adb, device):
    """Resolve the installed E2E package's launch activity."""
    output = run(adb, "-s", device, "shell", "cmd", "package", "resolve-activity", "--brief", PACKAGE,
                 capture_output=True, text=True, timeout=30).stdout.strip().splitlines()
    if not output or not output[-1].startswith(PACKAGE + "/"):
        raise RuntimeError("Could not resolve the E2E application activity")
    return output[-1].split("/", 1)[1]
