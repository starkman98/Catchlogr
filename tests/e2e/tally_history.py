"""Read the stopped E2E app's synthetic tally without retaining its account database."""

from contextlib import closing
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import tempfile


def read_history(database):
    with closing(sqlite3.connect(f"{database.as_uri()}?mode=ro", uri=True)) as db:
        [(history,)] = db.execute("SELECT TapHistory FROM TallyLocalEntity WHERE IsDeleted = 0")
    return [api_tap(tap) for tap in json.loads(history)]


def api_tap(tap):
    result = {"id": tap["Id"], "caughtAt": tap["CaughtAt"], "undoOf": tap["UndoOf"]}
    if "Batch" in tap:
        result["batch"] = {key[0].lower() + key[1:]: value for key, value in tap["Batch"].items()}
    return result


def device_history():
    device = os.environ["E2E_DEVICE"]
    if not re.fullmatch(r"emulator-\d+", device):
        raise ValueError("Use the disposable emulator")
    adb = Path(os.environ["ANDROID_HOME"]) / "platform-tools/adb"
    prefix = [adb, "-s", device, "exec-out", "run-as", "com.catchlogr.e2e"]
    listing = subprocess.check_output([*prefix, "find", "files/accounts", "-type", "f"], timeout=10)
    [source] = [path for path in listing.decode().splitlines()
                if re.fullmatch(r"files/accounts/[a-f0-9]{32}/[\w.-]+\.db3", path)]
    with tempfile.TemporaryDirectory() as folder:
        database = Path(folder) / "offline.db3"
        with database.open("wb") as target:
            subprocess.run([*prefix, "cat", source], stdout=target, timeout=10, check=True)
        return read_history(database)


if __name__ == "__main__":
    print(json.dumps(device_history()))
