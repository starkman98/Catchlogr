"""Check CI leaves existing hosts alone and cleans partial host startup."""
import tempfile
from pathlib import Path
import unittest
from unittest.mock import Mock, patch

import emulator


class HostOwnershipTests(unittest.TestCase):
    """The wrapper owns only emulator/Appium processes it actually started."""

    def test_live_hosts_are_reused(self):
        children = []
        with patch.object(emulator, "emulator_ready", return_value=True), \
                patch.object(emulator, "appium_ready", return_value=True), \
                patch.object(emulator.subprocess, "Popen") as spawn:
            emulator.start_hosts(children, Mock(), "/fake/adb", "catchlogr-api36")
        spawn.assert_not_called()
        self.assertEqual(children, [])

    def test_partial_host_startup_failure_stops_owned_process(self):
        child = Mock()

        def fail_after_start(children, _log, _adb, _avd):
            children.append(child)
            raise RuntimeError("Appium startup failed")

        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(emulator, "start_hosts", side_effect=fail_after_start), \
                patch.object(emulator, "stop_child") as stop:
            with self.assertRaises(RuntimeError):
                with emulator.managed_hosts(Path(temporary) / "host.log", "/fake/adb", "catchlogr-api36"):
                    self.fail("A failed host cannot run a scenario")
        stop.assert_called_once_with(child, timeout=15)


if __name__ == "__main__":
    unittest.main()
