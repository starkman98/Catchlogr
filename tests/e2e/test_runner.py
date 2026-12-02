"""Verify partial startup failures cannot skip disposal of the test stack."""
import argparse
from contextlib import contextmanager
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import run as runner
import android_host


class CleanupTests(unittest.TestCase):
    """Cleanup must stay scoped and run even when Android cleanup also fails."""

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

    def test_activity_resolution_failure_clears_the_installed_e2e_package(self):
        cleared_packages = []

        def command(*args, **_kwargs):
            if "resolve-activity" in args:
                return subprocess.CompletedProcess(args, 0, "No activity found\n")
            if "getprop" in args:
                return subprocess.CompletedProcess(args, 0, "1\n")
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
                    with android_host.prepare_android(str(adb), "emulator-5554", {}):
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
