#!/usr/bin/env python3
"""Run the full Android E2E suite with CI artifact paths."""
from run import main


if __name__ == "__main__":
    raise SystemExit(main(ci=True))
