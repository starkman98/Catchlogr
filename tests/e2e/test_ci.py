"""Check CI leaves existing hosts alone and cleans partial host startup."""
import tempfile
from pathlib import Path
import unittest
from unittest.mock import Mock, patch

import emulator


class HostOwnershipTests(unittest.TestCase):
    """The wrapper owns only emulator/Appium processes it actually started."""

    def test_boot_io_must_settle_before_install(self):
        busy = "some avg10=63.00\nfull avg10=25.00 avg60=4.00"
        quiet = "some avg10=18.00\nfull avg10=0.25 avg60=5.00"
        with patch.object(emulator, "Path") as path, patch.object(emulator.time, "sleep") as sleep:
            path.return_value.read_text.side_effect = [busy, quiet]
            emulator.wait_for_boot_io()
            self.assertEqual([call.args[0] for call in sleep.call_args_list], [60, 5])
            sleep.reset_mock()
            path.return_value.read_text.side_effect = None
            path.return_value.read_text.return_value = busy
            with self.assertRaisesRegex(emulator.BlockedError, "I/O pressure"):
                emulator.wait_for_boot_io()
            self.assertEqual(sum(call.args[0] for call in sleep.call_args_list), 180)

    def test_appium_timeout_does_not_allocate_an_emulator(self):
        with patch.object(emulator, "emulator_ready", side_effect=[False, True]), \
                patch.object(emulator, "appium_ready", return_value=False), \
                patch.object(emulator, "require_free_ports"), \
                patch.object(emulator, "wait_http", side_effect=RuntimeError("Appium timeout")), \
                patch.object(emulator, "start_process") as start:
            with self.assertRaisesRegex(RuntimeError, "Appium timeout"):
                emulator.start_hosts([], Mock(), "/fake/adb", "catchlogr-api36")
        self.assertEqual([call.args[2][0] for call in start.call_args_list], ["appium"])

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
