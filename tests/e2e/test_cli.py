"""Exercise the runner's public command and host resource boundaries."""
import fcntl
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import unittest

RUN = Path(__file__).with_name("run.py").resolve()
HOST_LOCK = Path("/tmp/catchlogr-android-e2e.lock")


class RunnerCliTests(unittest.TestCase):
    """Verify contention, blocked results, and retention through the CLI."""

    def test_busy_host_is_reported_from_another_checkout(self):
        with tempfile.TemporaryDirectory() as temporary, HOST_LOCK.open("a") as lock:
            checkout = Path(temporary)
            scripts = checkout / "tests/e2e"
            scripts.mkdir(parents=True)
            for source in RUN.parent.glob("*.py"):
                shutil.copyfile(source, scripts / source.name)
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            result = subprocess.run(
                [sys.executable, str(scripts / "run.py"), "--backend-only"], cwd=checkout,
                env={**os.environ, "PATH": "/nonexistent"}, capture_output=True, text=True, timeout=5,
            )
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("BLOCKED", result.stdout)
        self.assertIn("another Catchlogr E2E run", result.stdout)
        self.assertNotIn("Missing prerequisite", result.stdout + result.stderr)

    def test_ci_reports_contention_before_accessing_adb(self):
        with HOST_LOCK.open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            result = subprocess.run(
                [sys.executable, str(RUN.with_name("ci.py"))],
                env={**os.environ, "PATH": "/nonexistent"}, capture_output=True, text=True, timeout=5,
            )
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("BLOCKED", result.stdout)
        self.assertIn("another Catchlogr E2E run", result.stdout)

    def test_missing_prerequisite_writes_a_blocked_result(self):
        git = shutil.which("git")
        expected_commit = subprocess.check_output([git, "rev-parse", "HEAD"], cwd=RUN.parent, text=True).strip()
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "git").symlink_to(git)
            result = subprocess.run(
                [sys.executable, str(RUN), "--backend-only"],
                env={**os.environ, "PATH": str(root), "XDG_STATE_HOME": str(root)},
                capture_output=True, text=True, timeout=5,
            )
            self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
            files = list(root.glob("catchlogr/android-e2e/*/result.json"))
            self.assertEqual(len(files), 1)
            report = json.loads(files[0].read_text())

        self.assertEqual(report["commit"], expected_commit)
        self.assertEqual(report["scenario"], "backend-auth")
        self.assertIsNone(report["device"])
        self.assertEqual(report["outcome"], "blocked")
        self.assertIn("Missing prerequisite: docker", report["actual"])

    def test_exploratory_starting_state_is_recorded_when_launch_is_blocked(self):
        with tempfile.TemporaryDirectory() as temporary:
            result = subprocess.run(
                [sys.executable, str(RUN), "--explore", "--state", "populated", "--minutes", "2"],
                env={**os.environ, "PATH": "/nonexistent", "XDG_STATE_HOME": temporary},
                capture_output=True, text=True, timeout=5,
            )
            self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
            self.assertIn("Missing prerequisite: docker", result.stdout)
            report_path, = Path(temporary).glob("catchlogr/android-e2e/*/result.json")
            report = json.loads(report_path.read_text())
        self.assertEqual(report["scenario"], "explore")
        self.assertEqual(report["startingState"], "populated")
        self.assertEqual(report["device"], "emulator-5554")
        self.assertEqual(report["outcome"], "blocked")

    def test_local_evidence_expires_and_stays_within_the_size_cap(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            base = root / "catchlogr/android-e2e"
            expired, older, newer, unrelated = (base / name for name in ("a" * 32, "b" * 32, "c" * 32, "keep-me"))
            for directory in (expired, older, newer, unrelated):
                directory.mkdir(parents=True)
                with (directory / "android.mp4").open("wb") as file:
                    file.truncate(70 * 1024**2)
            now = time.time()
            os.utime(expired, (now, now - 8 * 86400))
            os.utime(older, (now, now - 3600))
            result = subprocess.run(
                [sys.executable, str(RUN), "--backend-only"],
                env={**os.environ, "PATH": "/nonexistent", "XDG_STATE_HOME": str(root)},
                capture_output=True, text=True, timeout=5,
            )
            self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
            self.assertFalse(expired.exists())
            self.assertFalse(older.exists())
            self.assertTrue(newer.exists())
            self.assertTrue(unrelated.exists())


if __name__ == "__main__":
    unittest.main()
