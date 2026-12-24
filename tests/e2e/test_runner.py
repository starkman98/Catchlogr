"""Verify partial startup failures cannot skip disposal of the test stack."""
import argparse
from contextlib import contextmanager
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import run as runner
import android_host


class SavedScenarioTests(unittest.TestCase):
    """Saved journeys dispatch to existing modules with identifiable reports."""

    def test_favourite_switch_reserves_the_loopback_proxy_port(self):
        options = argparse.Namespace(scenario="favourite-switch", explore=False, backend_only=False)
        with patch.object(runner, "require_free_ports") as ports:
            self.assertEqual(runner.api_port(options), "15002")
            ports.assert_called_once_with(15002)
            options.scenario = "history-filters"
            self.assertEqual(runner.api_port(options), "15001")

    def test_direct_journeys_have_scripts_and_evidence(self):
        for scenario in runner.SAVED_JOURNEYS.keys() - runner.DASHBOARD_SCENARIOS.keys():
            options = argparse.Namespace(backend_only=False, scenario=scenario, explore=False, device="emulator-5554")
            with self.subTest(scenario=scenario), tempfile.TemporaryDirectory() as directory:
                self.assertTrue(runner.new_report(options)["expected"])
                script = runner.HERE / f"{scenario}.mjs"
                self.assertTrue(script.is_file())
                with patch.object(runner, "run") as run:
                    runner.run_scenario(options, Path(directory), {})
                    run.assert_called_once_with("node", str(script), env={}, interrupt_timeout=200)

    def test_dashboard_scenarios_select_the_expected_entry_and_theme(self):
        for theme in ("light", "dark"):
            for prefix, entry in (("", "log"), ("start-", "start")):
                scenario = f"dashboard-{prefix}{theme}"
                options = argparse.Namespace(backend_only=False, scenario=scenario, explore=False, device="emulator-5554")
                self.assertIn(scenario, runner.SAVED_JOURNEYS)
                self.assertEqual(runner.new_report(options)["scenario"], scenario)
                with self.subTest(scenario=scenario), tempfile.TemporaryDirectory() as directory, patch.object(runner, "run") as run:
                    runner.run_scenario(options, Path(directory), {})
                    run.assert_called_once_with("node", str(runner.HERE / "dashboard.mjs"),
                                                env={"E2E_THEME": theme, "E2E_DASHBOARD_ENTRY": entry},
                                                interrupt_timeout=200)


class CleanupTests(unittest.TestCase):
    """Cleanup must stay scoped and run even when Android cleanup also fails."""

    def test_exploratory_report_keeps_observation_when_teardown_fails(self):
        observation = {
            "steps": ["Open the trip", "Restart and reopen it"],
            "expected": "The Northern pike persists.",
            "actual": "The reopened trip showed Northern pike.",
            "outcome": "pass",
        }
        options = argparse.Namespace(backend_only=False, device="emulator-5554", scenario=None,
                                     explore=True, state="populated")
        report = runner.new_report(options)

        def fail_after_observation(_args, artifacts, ci):
            (artifacts / "observation.json").write_text(json.dumps(observation))
            raise RuntimeError("Could not remove the disposable E2E backend.")

        with tempfile.TemporaryDirectory() as temporary, patch.object(runner, "require_tools"), \
                patch.object(runner, "execute", side_effect=fail_after_observation):
            artifacts = Path(temporary)
            status = runner.run_and_report(options, False, report, artifacts)
            result = json.loads((artifacts / "result.json").read_text())

        self.assertEqual(status, 1)
        self.assertEqual(result["outcome"], "fail")
        self.assertEqual(result["observationOutcome"], "pass")
        for field in ("steps", "expected", "actual"):
            self.assertEqual(result[field], observation[field])
        self.assertIn("remove the disposable E2E backend", result["runError"])

    def test_partial_stack_startup_is_disposed(self):
        commands = []

        def command(*args, **_kwargs):
            commands.append(args)
            if "up" in args:
                raise RuntimeError("Simulated partial startup failure")

        options = argparse.Namespace(backend_only=True, device="emulator-5554", scenario=None, explore=False)
        with patch.object(runner, "require_free_ports"), patch.object(runner, "certificates"), \
                patch.object(runner, "run", side_effect=command):
            with self.assertRaises(RuntimeError):
                runner.execute(options, Path("/tmp/unused-e2e-artifacts"))

        startup, disposal = commands
        self.assertEqual(startup[:6], disposal[:6])
        self.assertTrue(startup[3].startswith("catchlogr-e2e-"))
        self.assertEqual(disposal[6:], ("down", "--volumes", "--remove-orphans"))

    def test_unrelated_booted_avd_is_rejected_before_app_changes(self):
        def command(*args, **_kwargs):
            if "getprop" in args:
                return subprocess.CompletedProcess(args, 0, "1\n")
            if args[3:] == ("emu", "avd", "name"):
                return subprocess.CompletedProcess(args, 0, "unrelated-avd\nOK\n")
            self.fail(f"Unexpected device operation: {args}")

        for device in ("emulator-5554", "emulator-5556"):
            with self.subTest(device=device), patch.object(android_host, "run", side_effect=command), \
                    patch.object(android_host, "wait_http", side_effect=AssertionError("AVD check must precede Appium")):
                with self.assertRaisesRegex(android_host.BlockedError, f"{device} must be the dedicated catchlogr-api36 AVD"):
                    with android_host.prepare_android("/sdk/platform-tools/adb", device, {}):
                        self.fail("An unrelated emulator cannot run a scenario")

    def test_unavailable_package_service_blocks_install(self):
        with patch.object(Path, "is_file", return_value=True), patch.object(android_host, "run") as command:
            command.return_value.stdout = ""
            with self.assertRaisesRegex(android_host.BlockedError, "package service"):
                android_host.install_android("adb", "emulator-5554")
            command.assert_called_once_with("adb", "-s", "emulator-5554", "shell", "pm", "path", "android",
                                            capture_output=True, text=True, timeout=10)

    def test_activity_resolution_failure_clears_the_installed_e2e_package(self):
        cleared_packages = []

        def command(*args, **_kwargs):
            if "resolve-activity" in args:
                return subprocess.CompletedProcess(args, 0, "No activity found\n")
            if "getprop" in args:
                return subprocess.CompletedProcess(args, 0, "1\n")
            if args[3:] == ("emu", "avd", "name"):
                return subprocess.CompletedProcess(args, 0, "manual-qa\nOK\n")
            if args[3:] == ("shell", "pm", "path", "android"):
                return subprocess.CompletedProcess(args, 0, "package:/system/framework/framework-res.apk\n")
            if "install" in args:
                self.assertIn("--no-streaming", args)
            if "clear" in args:
                cleared_packages.append(args[-1])
                return subprocess.CompletedProcess(args, 0, "Success\n")
            return subprocess.CompletedProcess(args, 0)

        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            adb = root / "platform-tools/adb"
            adb.parent.mkdir()
            adb.touch()
            apk = root / "src/Catchlogr.Mobile/bin/Local/net10.0-android/android-x64/com.catchlogr.e2e-Signed.apk"
            apk.parent.mkdir(parents=True)
            apk.touch()
            with patch.object(android_host, "ROOT", root), \
                    patch.object(android_host, "wait_http"), \
                    patch.object(android_host, "run", side_effect=command):
                with self.assertRaisesRegex(RuntimeError, "resolve the E2E application activity"):
                    with android_host.prepare_android(str(adb), "emulator-5556", {"E2E_AVD": "manual-qa"}):
                        self.fail("An unresolved launch activity cannot run a scenario")

        self.assertEqual(cleared_packages, ["com.catchlogr.e2e", "com.catchlogr.e2e"])

    def test_android_cleanup_failure_still_disposes_stack(self):
        commands = []

        @contextmanager
        def android(_adb, _device, _env):
            try:
                yield "/fake/adb"
            finally:
                raise RuntimeError("Simulated device cleanup failure")

        def command(*args, **_kwargs):
            commands.append(args)

        options = argparse.Namespace(backend_only=False, device="emulator-5554", scenario=None, explore=False)
        with patch.object(runner, "require_free_ports"), patch.object(runner, "certificates"), \
                patch.object(runner, "build_android", return_value="/fake/adb"), \
                patch.object(runner, "prepare_android", side_effect=android), \
                patch.object(runner, "wait_http"), patch.object(runner.ssl, "create_default_context"), \
                patch.object(runner, "run", side_effect=command):
            with self.assertRaises(RuntimeError):
                runner.execute(options, Path("/tmp/unused-e2e-artifacts"))

        self.assertEqual(commands[-1][6:], ("down", "--volumes", "--remove-orphans"))
        self.assertEqual(commands[0][:6], commands[-1][:6])


if __name__ == "__main__":
    unittest.main()
