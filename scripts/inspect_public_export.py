#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal Foundation contributors.
"""Read-only Tapal adapter for both original and mixed-origin source exports."""
from __future__ import annotations
import json
from pathlib import Path
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
from export_public_tree import SOURCE_ROOT, load_public_owner


def main():
    if len(sys.argv) != 2:
        print("Usage: inspect-public-export.sh <destination-directory>", file=sys.stderr)
        return 2
    try:
        owner, framework, control = load_public_owner()
        result = owner.inspect(SOURCE_ROOT, sys.argv[1])
    except (Exception, MemoryError):
        print("Public export inspection stopped; no recovery action was performed", file=sys.stderr)
        return 2
    print(json.dumps(result, sort_keys=True, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
