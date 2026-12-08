"""Capture only the selected emulator during an explicitly requested test run."""
from contextlib import contextmanager, suppress
import select
import subprocess
import uuid

from host import finish_cleanup, run, stop_child


class AndroidRecording:
    """Own one remote screenrecord process and retrieve its finalized MP4."""

    def __init__(self, adb, device, artifacts, seconds):
        self.adb = [adb, "-s", device]
        self.destination = artifacts / "android.mp4"
        self.remote = f"/sdcard/catchlogr-e2e-{uuid.uuid4().hex}.mp4"
        self.process = None
        self.pid = None
        self.seconds = seconds

    def start(self):
        """Read the owned shell PID before exec replaces it with screenrecord."""
        command = ("echo $$; exec screenrecord --size 540x1200 --bit-rate 1500000 "
                   f"--time-limit {self.seconds} {self.remote}")
        self.process = subprocess.Popen(self.adb + ["shell", command],
                                        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                                        errors="replace", start_new_session=True)
        if not select.select([self.process.stdout], [], [], 10)[0]:
            raise RuntimeError("Android recorder did not report its process ID")
        pid = self.process.stdout.readline().strip()
        if not pid.isdecimal():
            raise RuntimeError("Android recorder reported an invalid process ID")
        self.pid = pid

    def stop(self):
        """Signal only our recorder, pull its video, then delete its device file."""
        if self.process is None:
            return
        try:
            if self.pid and self.process.poll() is None:
                # The recorder can finish naturally between the local poll and remote signal.
                with suppress(OSError, subprocess.SubprocessError):
                    run(*self.adb, "shell", "kill", "-2", self.pid, capture_output=True, timeout=10)
            status = self.process.wait(timeout=20)
            if self.pid:
                self.retrieve_clip(status)
        finally:
            try:
                stop_child(self.process)
            finally:
                self.process.stdout.close()
                run(*self.adb, "shell", "rm", "-f", self.remote, timeout=10)


    def retrieve_clip(self, status):
        """Reject missing or empty evidence and retain only sanitized diagnostics."""
        try:
            run(*self.adb, "pull", self.remote, str(self.destination), capture_output=True, timeout=30)
        except (OSError, subprocess.SubprocessError) as error:
            self.destination.unlink(missing_ok=True)
            raise self.failure("could not retrieve the clip", status) from error
        if not self.destination.is_file() or self.destination.stat().st_size == 0:
            self.destination.unlink(missing_ok=True)
            raise self.failure("clip was empty or missing", status)

    def failure(self, message, status):
        """Classify native diagnostics without leaking raw subprocess output."""
        output = self.process.stdout.read(4096).lower()
        categories = {
            "encoder": "encoder error",
            "codec": "codec error",
            "permission denied": "device storage access denied",
            "no space left": "device storage full",
        }
        reason = next((category for marker, category in categories.items() if marker in output),
                      "no recognized recorder diagnostic")
        return RuntimeError(f"Android video capture failed: {message} (screenrecord exit {status}, {reason}).")


@contextmanager
def record_android(adb, device, artifacts, seconds):
    """Finalize recording on success, failure or cancellation; no-op by default."""
    if seconds is None or not adb:
        yield
        return
    recording = AndroidRecording(adb, device, artifacts, seconds)
    try:
        recording.start()
        yield
    except BaseException:
        try:
            with finish_cleanup():
                recording.stop()
        except (RuntimeError, OSError, subprocess.SubprocessError) as error:
            reason = str(error) if isinstance(error, RuntimeError) else type(error).__name__
            print(f"Android video teardown also failed: {reason}", flush=True)
        raise
    else:
        with finish_cleanup():
            recording.stop()
