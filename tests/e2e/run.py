#!/usr/bin/env python3
"""Run isolated Catchlogr authentication and sync E2E on a Linux Android host."""
import argparse
from contextlib import contextmanager, nullcontext
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import ssl
import subprocess
import tempfile
import uuid

from host import BlockedError, finish_cleanup, run, certificates, require_free_ports, wait_http
from host_lock import host_lock
from android_host import DEFAULT_AVD, build_android, prepare_android
from emulator import managed_hosts
from evidence import run_evidence
from exploration import explore, exploration_minutes, load_observation
from recording import record_android

ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent


def execute(args, artifacts, ci=False):
    """Own one disposable Compose project and clean it on success or failure."""
    print("Checking dedicated E2E ports and prerequisites...", flush=True)
    require_free_ports()
    env = os.environ.copy()
    env["E2E_API_PORT"] = api_port(args)
    env["E2E_DEVICE"] = args.device
    env["E2E_ARTIFACTS"] = str(artifacts)
    env["E2E_CAPTURE_SUCCESS"] = "1" if ci else "0"
    adb = None if args.backend_only else build_android(args.device, env)
    avd = env.get("E2E_AVD", DEFAULT_AVD)
    hosts = managed_hosts(artifacts / "host.log", adb, avd) if should_start_hosts(args, ci) else nullcontext()
    android = prepare_android(adb, args.device, env) if adb else nullcontext()
    clip_seconds = 0 if ci else 120
    recording = clip_seconds if env.get("E2E_RECORD_VIDEO") == "1" else None
    with disposable_backend(env), hosts, android:
        with record_android(adb, args.device, artifacts, recording):
            if args.explore:
                explore(args.state, args.minutes, env)
            else:
                run_scenario(args, artifacts, env)


def api_port(args):
    """Reserve the app port for fault injection or account sync observation."""
    if requested_scenario(args) not in ("android-e2e", "favourite-switch"):
        return "15001"
    require_free_ports(15002)
    return "15002"


def should_start_hosts(args, ci):
    """Provision the default emulator for CI and the one-command journey."""
    wants_hosts = ci or args.scenario is not None or args.explore
    return not args.backend_only and args.device == "emulator-5554" and wants_hosts


SAVED_JOURNEYS = {
    "planned-end": "Restart offline past a plan, keep fishing, then end explicitly and verify both times after sync.",
    "dashboard-light": "Cancel, save offline, resume one fish, reconnect and end in light mode.",
    "dashboard-dark": "Cancel, save offline, resume one fish, reconnect and end in dark mode.",
    "dashboard-start-light": "Start a trip offline, add one fish, restart and reconnect in light mode.",
    "dashboard-start-dark": "Start a trip offline, add one fish, restart and reconnect in dark mode.",
    "trip-lifecycle": "Restart offline with zero catches, reconnect and review two ambiguous trips without losing the fish.",
    "fish-catalogue": "Identify löja, log gös and makrill, and reuse private gös offline. Verify all five catches after reconnect.",
    "empty-tallies": "Recreate a tally, restart offline with two memberships and verify three details and a photo after reconnect.",
    "favourite-switch": "Restart with two tallies and a private favourite, reconnect, switch accounts and return.",
    "history-filters": "Filter five local trips, add fish offline, repeat after restart and reconnect.",
    "counted-details": "Convert a counted fish, log another and verify ten after restart and sync, then convert interval and unknown units.",
    "tally-taps": "Mix exact, interval and unknown fish, undo to zero, burst to nine and verify timing on reconnect.",
    "saved-trip": "Sign in, open Willow Lake morning, and see one Northern pike catch before and after relaunch.",
}


DASHBOARD_SCENARIOS = {
    f"dashboard-{prefix}{theme}": (entry, theme)
    for prefix, entry in (("", "log"), ("start-", "start"))
    for theme in ("light", "dark")
}


def run_scenario(args, artifacts, env):
    script = f"{args.scenario}.mjs" if args.scenario else "auth-smoke.mjs"
    if args.scenario in DASHBOARD_SCENARIOS:
        script = "dashboard.mjs"
        entry, theme = DASHBOARD_SCENARIOS[args.scenario]
        env = {**env, "E2E_THEME": theme, "E2E_DASHBOARD_ENTRY": entry}
    command = ["node", str(HERE / script)]
    if args.backend_only:
        command.append("--backend-only")
    step = artifacts / "journey-step.txt"
    try:
        run(*command, env=env, interrupt_timeout=200)
    except subprocess.CalledProcessError as error:
        if step.is_file():
            raise RuntimeError("Journey stopped during: " + step.read_text()) from error
        raise
    finally:
        step.unlink(missing_ok=True)


@contextmanager
def disposable_backend(env):
    """Create and dispose the uniquely named migration-backed stack."""
    with tempfile.TemporaryDirectory(prefix="catchlogr-e2e-certs-") as temporary:
        certs = Path(temporary)
        certificates(certs)
        env["E2E_CERT_DIRECTORY"] = str(certs)
        env["E2E_DB_PASSWORD"] = secrets.token_urlsafe(32)
        project = "catchlogr-e2e-" + uuid.uuid4().hex[:12]
        compose = ["docker", "compose", "--project-name", project,
                   "--file", str(ROOT / "deploy/e2e/compose.yml")]
        env["E2E_COMPOSE_PROJECT"] = project
        try:
            run(*compose, "up", "--build", "--detach", env=env)
            print("Waiting for API, Web, and inbox readiness...", flush=True)
            wait_http(f"http://127.0.0.1:{env['E2E_API_PORT']}/health")
            wait_http("https://localhost:17056/confirm-email", ssl.create_default_context(cafile=str(certs / "ca.crt")))
            wait_http("http://127.0.0.1:18025/api/v1/info")
            yield
        finally:
            try:
                with finish_cleanup():
                    run(*compose, "down", "--volumes", "--remove-orphans", env=env, timeout=90)
            except (OSError, subprocess.SubprocessError) as error:
                raise RuntimeError("Could not remove the disposable E2E backend.") from error


def interrupt(_signal, _frame):
    """Turn CI termination into normal stack disposal through finally blocks."""
    raise KeyboardInterrupt


def main(ci=False):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--backend-only", action="store_true", help="Exercise API/email/Web without Android")
    mode.add_argument("--scenario", choices=SAVED_JOURNEYS,
                      help="Run a saved Android user journey")
    mode.add_argument("--explore", action="store_true", help="Open a time-bounded Android UI session")
    parser.add_argument("--device", default="emulator-5554", help="Dedicated emulator to receive the E2E package")
    parser.add_argument("--state", choices=["signed-out", "empty", "populated", "season"], help="Exploratory starting state (default: signed-out)")
    parser.add_argument("--minutes", type=exploration_minutes, help="Exploratory UI time limit (1–30, default: 10)")
    args = parser.parse_args()
    has_exploration_options = args.state is not None or args.minutes is not None
    if has_exploration_options and not args.explore:
        parser.error("--state and --minutes require --explore")
    args.state = args.state or "signed-out"
    args.minutes = args.minutes if args.minutes is not None else 10
    signal.signal(signal.SIGINT, interrupt)
    signal.signal(signal.SIGTERM, interrupt)
    report = new_report(args)
    try:
        with host_lock(), run_evidence(ci) as artifacts:
            return run_and_report(args, ci, report, artifacts)
    except (OSError, BlockedError) as error:
        reason = str(error) if isinstance(error, BlockedError) else f"Host access failed ({type(error).__name__})"
        return show_result(report, reason, 2)
    except KeyboardInterrupt:
        return show_result(report, "Cancelled", 130)


def requested_scenario(args):
    """Name the selected verification mode in logs and evidence."""
    if args.explore:
        return "explore"
    return args.scenario or ("backend-auth" if args.backend_only else "android-e2e")


def new_report(args):
    """Describe the requested run before acquiring any shared resources."""
    commit, dirty = checkout_identity()
    scenario = requested_scenario(args)
    expected = {
        "explore": "Exercise the ticket's acceptance steps through the Android UI.",
        **SAVED_JOURNEYS,
        "backend-auth": "Register, confirm email, sign in, verify isolated saved fixtures and race creates.",
        "android-e2e": "Register, sign in, sync trips, catches and photos, recover from an API outage and lost create replies, verify Catches (1), and isolate accounts.",
    }
    report = {
        "commit": commit,
        "dirty": dirty,
        "scenario": scenario,
        "device": None if args.backend_only else args.device,
        "expected": expected[scenario],
        "backendOnly": args.backend_only,
    }
    if args.explore:
        report["startingState"] = args.state
    elif args.scenario == "saved-trip":
        report["steps"] = [
            "Prepare the confirmed synthetic account with one saved trip and catch.",
            "Sign in and open Willow Lake morning. Check Catches (1) and Northern pike.",
            "Relaunch the app, reopen the saved trip, and check both labels again.",
        ]
    return report


def checkout_identity():
    """Capture the checkout's commit and whether its source has local changes."""
    try:
        commit = run("git", "rev-parse", "HEAD", capture_output=True, text=True, timeout=5).stdout.strip()
        changes = run("git", "status", "--porcelain", capture_output=True, text=True, timeout=5)
        return commit, bool(changes.stdout)
    except (OSError, subprocess.SubprocessError):
        return None, None


def require_tools(args):
    tools = ["docker", "openssl", "node"]
    if not args.backend_only:
        tools.append("dotnet")
    for tool in tools:
        if not shutil.which(tool):
            raise BlockedError(f"Missing prerequisite: {tool}")
    if not (HERE / "node_modules/playwright").is_dir():
        raise BlockedError("Run npm ci --prefix tests/e2e and install Playwright Chromium first")


def run_and_report(args, ci, report, artifacts):
    status, actual = run_result(args, ci, artifacts)
    if args.explore:
        status, actual = add_observation(report, artifacts / "observation.json", status, actual)
    return show_result(report, actual, status, artifacts)


def run_result(args, ci, artifacts):
    """Report startup, execution, or teardown failures without subprocess details."""
    try:
        require_tools(args)
        execute(args, artifacts, ci=ci)
    except BlockedError as error:
        return 2, str(error)
    except KeyboardInterrupt:
        return 130, "Cancelled"
    except RuntimeError as error:
        return 1, str(error)
    except (OSError, subprocess.SubprocessError) as error:
        return 1, f"{type(error).__name__}. See the failing step above."
    if args.scenario == "saved-trip":
        return 0, "Willow Lake morning showed Catches (1) and Northern pike after sign-in and after relaunch."
    return 0, "All scenario assertions passed."


def add_observation(report, submission, status, actual):
    """Keep the observed UI result alongside any subsequent runner failure."""
    try:
        observation = load_observation(submission)
    except RuntimeError as error:
        return (status, actual) if status else (1, str(error))
    report.update(steps=observation["steps"], expected=observation["expected"])
    if status:
        report.update(observationOutcome=observation["outcome"], runError=actual)
    else:
        status = {"pass": 0, "fail": 1, "blocked": 2}[observation["outcome"]]
    return status, observation["actual"]


def show_result(report, actual, status, artifacts=None):
    """Print a short result and keep the JSON CI consumers already use."""
    outcome = {0: "pass", 1: "fail", 2: "blocked", 130: "fail"}[status]
    report.update(outcome=outcome, passed=status == 0, actual=actual)
    print(f"{outcome.upper()} {report['scenario']} | {report['device'] or 'backend'} | "
          f"{report['commit'] or 'unknown commit'}{' (dirty)' if report['dirty'] else ''} | {actual}", flush=True)
    if "runError" in report:
        print(f"Runner: {report['runError']}", flush=True)
    if artifacts:
        (artifacts / "result.json").write_text(json.dumps(report, indent=2) + "\n")
        print(f"Result: {artifacts / 'result.json'}", flush=True)
    return status


if __name__ == "__main__":
    raise SystemExit(main())
