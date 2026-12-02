"""Run and collect a bounded real-device exploratory check."""
import argparse
import json
from pathlib import Path
import subprocess

from host import BlockedError, run


def exploration_minutes(value):
    """Accept only the documented session length range."""
    minutes = int(value)
    if not 1 <= minutes <= 30:
        raise argparse.ArgumentTypeError("choose a whole number from 1 to 30")
    return minutes


def explore(state, minutes, artifacts, env):
    """Keep the Appium session alive until the agent submits a result or time expires."""
    script = Path(__file__).with_suffix(".mjs")
    submission = artifacts / "observation.json"
    try:
        run("node", str(script), state, str(minutes), env=env, interrupt_timeout=200)
        result = load_observation(submission)
        validate_observation(result)
        return result
    except subprocess.CalledProcessError as error:
        if error.returncode == 2:
            raise BlockedError("Exploratory session expired before an observation was submitted.") from error
        raise RuntimeError("Exploratory session could not open or complete. See the failing step above.") from error
    finally:
        submission.unlink(missing_ok=True)


def load_observation(path):
    """Load a concise JSON submission from the private run directory."""
    try:
        with path.open() as report_file:
            contents = report_file.read(16_385)
        if len(contents) > 16_384:
            raise ValueError("Observation exceeds 16 KiB")
        return json.loads(contents)
    except (OSError, ValueError) as error:
        raise RuntimeError("The exploratory observation must be a small JSON object.") from error


def validate_observation(result):
    """Require the operator's reported steps and expected and actual outcomes."""
    if not isinstance(result, dict):
        raise RuntimeError("The exploratory observation must be a JSON object.")
    checks = {
        "outcome": lambda value: value in ("pass", "fail", "blocked"),
        "steps": has_steps,
        "expected": is_description,
        "actual": is_description,
    }
    for field, check in checks.items():
        if not check(result.get(field)):
            raise RuntimeError(f"The exploratory observation needs a valid {field!r} field.")


def has_steps(steps):
    """Require at least one reported action with a description."""
    return isinstance(steps, list) and bool(steps) and all(map(is_description, steps))


def is_description(value):
    """Recognize brief, nonempty observations."""
    return isinstance(value, str) and bool(value.strip())
