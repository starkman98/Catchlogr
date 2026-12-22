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
RUN_WITH_TEST_LOCK = """
from pathlib import Path
import runpy
import sys

lock, script = sys.argv[1:3]
sys.path.insert(0, str(Path(script).parent))
import host_lock
host_lock.HOST_LOCK = Path(lock)
sys.argv = sys.argv[2:]
runpy.run_path(script, run_name="__main__")
"""


class RunnerCliTests(unittest.TestCase):
    """Verify contention, blocked results, and retention through the CLI."""

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.state_home = Path(temporary.name)
        self.lock_path = self.state_home / "android-e2e.lock"

    def invoke(self, script, *args, path="/nonexistent"):
        return subprocess.run(
            [sys.executable, "-c", RUN_WITH_TEST_LOCK, str(self.lock_path), str(script), *args],
            cwd=script.parents[2], env={**os.environ, "PATH": str(path), "XDG_STATE_HOME": str(self.state_home)},
            capture_output=True, text=True, timeout=5,
        )

    def test_busy_host_is_reported_from_another_checkout(self):
        with tempfile.TemporaryDirectory() as temporary, self.lock_path.open("a") as lock:
            checkout = Path(temporary)
            scripts = checkout / "tests/e2e"
            scripts.mkdir(parents=True)
            for source in RUN.parent.glob("*.py"):
                shutil.copyfile(source, scripts / source.name)
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            result = self.invoke(scripts / "run.py", "--backend-only")
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("BLOCKED", result.stdout)
        self.assertIn("another Catchlogr E2E run", result.stdout)
        self.assertNotIn("Missing prerequisite", result.stdout + result.stderr)

    def test_ci_reports_contention_before_accessing_adb(self):
        with self.lock_path.open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            result = self.invoke(RUN.with_name("ci.py"))
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("BLOCKED", result.stdout)
        self.assertIn("another Catchlogr E2E run", result.stdout)

    def test_missing_prerequisite_writes_a_blocked_result(self):
        git = shutil.which("git")
        expected_commit = subprocess.check_output([git, "rev-parse", "HEAD"], cwd=RUN.parent, text=True).strip()
        (self.state_home / "git").symlink_to(git)
        result = self.invoke(RUN, "--backend-only", path=self.state_home)
        self.assertTrue(self.lock_path.is_file())
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        report_path, = self.state_home.glob("catchlogr/android-e2e/*/result.json")
        report = json.loads(report_path.read_text())

        self.assertEqual(report["commit"], expected_commit)
        self.assertEqual(report["scenario"], "backend-auth")
        self.assertIsNone(report["device"])
        self.assertEqual(report["outcome"], "blocked")
        self.assertIn("Missing prerequisite: docker", report["actual"])

    def test_exploratory_starting_state_is_recorded_when_launch_is_blocked(self):
        self.assert_blocked_exploration("populated")

    def test_saved_account_switch_reports_its_own_scenario(self):
        result = self.invoke(RUN, "--scenario", "favourite-switch")
        self.assertIn("Missing prerequisite: docker", result.stdout)
        report_path, = self.state_home.glob("catchlogr/android-e2e/*/result.json")
        report = json.loads(report_path.read_text())
        self.assertEqual(report["scenario"], "favourite-switch")
        self.assertIn("favourite", report["expected"])
        self.assertEqual(report["outcome"], "blocked")

    def test_season_is_an_exploratory_starting_state(self):
        self.assert_blocked_exploration("season")

    def assert_blocked_exploration(self, state):
        result = self.invoke(RUN, "--explore", "--state", state, "--minutes", "2")
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("Missing prerequisite: docker", result.stdout)
        report_path, = self.state_home.glob("catchlogr/android-e2e/*/result.json")
        report = json.loads(report_path.read_text())
        self.assertEqual(report["scenario"], "explore")
        self.assertEqual(report["startingState"], state)
        self.assertEqual(report["device"], "emulator-5554")
        self.assertEqual(report["outcome"], "blocked")

    def test_local_evidence_expires_and_stays_within_the_size_cap(self):
        base = self.state_home / "catchlogr/android-e2e"
        expired, older, newer, unrelated = (base / name for name in ("a" * 32, "b" * 32, "c" * 32, "keep-me"))
        for directory in (expired, older, newer, unrelated):
            directory.mkdir(parents=True)
            with (directory / "android.mp4").open("wb") as file:
                file.truncate(70 * 1024**2)
        now = time.time()
        os.utime(expired, (now, now - 8 * 86400))
        os.utime(older, (now, now - 3600))
        result = self.invoke(RUN, "--backend-only")
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertFalse(expired.exists())
        self.assertFalse(older.exists())
        self.assertTrue(newer.exists())
        self.assertTrue(unrelated.exists())


if __name__ == "__main__":
    unittest.main()
