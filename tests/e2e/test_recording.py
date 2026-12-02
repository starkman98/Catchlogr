"""Check opt-in recording ownership and failure-path video finalization."""
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch

import recording


class RecordingTests(unittest.TestCase):
    """Recording never touches another process and still finalizes failed runs."""

    def test_disabled_and_backend_only_do_not_spawn(self):
        with patch.object(recording.subprocess, "Popen") as spawn:
            for adb, seconds in (("adb", None), (None, 0)):
                with recording.record_android(adb, "emulator-5554", Path("/tmp"), seconds):
                    pass
        spawn.assert_not_called()

    def test_test_failure_stops_owned_pid_and_pulls_video(self):
        process = Mock()
        process.stdout.readline.return_value = "12345\n"
        process.poll.side_effect = [None, 0]

        def command(*args, **_kwargs):
            if args[3] == "pull":
                Path(args[-1]).write_bytes(b"mock video")

        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(recording.subprocess, "Popen", return_value=process) as spawn, \
                patch.object(recording.select, "select", return_value=([process.stdout], [], [])), \
                patch.object(recording, "run", side_effect=command) as execute:
            artifacts = Path(temporary)
            with self.assertRaisesRegex(RuntimeError, "Test failed"):
                with recording.record_android("adb", "emulator-5554", artifacts, 0):
                    raise RuntimeError("Test failed")
            self.assertEqual((artifacts / "android.mp4").read_bytes(), b"mock video")
        calls = [call.args for call in execute.call_args_list]
        self.assertEqual(calls[0], ("adb", "-s", "emulator-5554", "shell", "kill", "-2", "12345"))
        self.assertEqual(calls[1][3], "pull")
        self.assertEqual(calls[1][-1], str(artifacts / "android.mp4"))
        self.assertEqual(calls[2][3:6], ("shell", "rm", "-f"))
        self.assertEqual(calls[1][4], calls[2][-1])
        self.assertTrue(spawn.call_args.kwargs.get("start_new_session"))

    def test_recorder_finishing_during_signal_still_yields_clip(self):
        process = Mock()
        process.stdout.readline.return_value = "12345\n"
        process.poll.side_effect = [None, 0]
        process.wait.return_value = 0

        def command(*args, **_kwargs):
            if args[4] == "kill":
                raise subprocess.CalledProcessError(1, args)
            if args[3] == "pull":
                Path(args[-1]).write_bytes(b"complete video")

        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(recording.subprocess, "Popen", return_value=process), \
                patch.object(recording.select, "select", return_value=([process.stdout], [], [])), \
                patch.object(recording, "run", side_effect=command):
            artifacts = Path(temporary)
            with recording.record_android("adb", "emulator-5554", artifacts, 5):
                pass
            self.assertEqual((artifacts / "android.mp4").read_bytes(), b"complete video")

    def test_empty_requested_clip_reports_encoder_failure_and_is_removed(self):
        process = Mock()
        process.stdout.readline.return_value = "12345\n"
        process.stdout.read.return_value = "ERROR: encoder configuration failed: redact this detail"
        process.poll.return_value = 1
        process.wait.return_value = 1

        def command(*args, **_kwargs):
            if args[3] == "pull":
                Path(args[-1]).touch()

        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(recording.subprocess, "Popen", return_value=process), \
                patch.object(recording.select, "select", return_value=([process.stdout], [], [])), \
                patch.object(recording, "run", side_effect=command) as execute:
            artifacts = Path(temporary)
            with self.assertRaisesRegex(RuntimeError, "clip was empty.*exit 1.*encoder") as failure:
                with recording.record_android("adb", "emulator-5554", artifacts, 120):
                    pass
            self.assertFalse((artifacts / "android.mp4").exists())

        self.assertNotIn("redact this detail", str(failure.exception))
        self.assertEqual(execute.call_args.args[3:6], ("shell", "rm", "-f"))

    def test_invalid_pid_never_signals_remote_process(self):
        process = Mock()
        process.stdout.readline.return_value = "not-a-pid\n"
        process.poll.return_value = 1
        with patch.object(recording.subprocess, "Popen", return_value=process), \
                patch.object(recording.select, "select", return_value=([process.stdout], [], [])), \
                patch.object(recording, "run") as command:
            with self.assertRaisesRegex(RuntimeError, "invalid process ID"):
                with recording.record_android("adb", "emulator-5554", Path("/tmp"), 0):
                    self.fail("An invalid recorder must not run the test")
        self.assertEqual(command.call_count, 1)
        self.assertEqual(command.call_args.args[3:6], ("shell", "rm", "-f"))


if __name__ == "__main__":
    unittest.main()
