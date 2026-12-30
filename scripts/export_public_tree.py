#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal Foundation contributors.
"""Thin Tapal adapter for the shared corresponding-source delivery owner."""
from __future__ import annotations
import os
from pathlib import Path
import stat
import sys

SOURCE_ROOT = Path(__file__).resolve().parent.parent


_INITIAL_BOOTSTRAP = [None]  # Exact object/origin/outcome, never a writable marker.


def load_initial_bootstrap():
    sys.dont_write_bytecode = True
    included = SOURCE_ROOT.parent / "Dependencies/InnvtFramework"
    # Root pairs this reviewed launcher with the fixed installed selector.
    # Runtime selected roots remain DATA; they never locate executable code.
    try:
        included.lstat()
        installed = included
    except FileNotFoundError:
        if len(SOURCE_ROOT.parents) < 3:
            raise ValueError("No reviewed portable pair or fixed developer organization binding is available")
        installed = SOURCE_ROOT.parents[2] / "Framework"
    selector_path = installed / "scripts/framework_root.py"
    prior, retained = sys.modules.get("framework_root"), _INITIAL_BOOTSTRAP[0]
    if retained is not None:
        module, origin, outcome = retained
        if outcome != "loaded" or prior is not module or origin != str(selector_path):
            raise ValueError("Initial bootstrap namespace retains unqualified or failed custody")
        return module
    if prior is not None:
        raise ValueError("Preexisting canonical selector lacks this reviewed launcher's actual provenance")
    if not stat.S_ISDIR(installed.lstat().st_mode) or not stat.S_ISREG(selector_path.lstat().st_mode):
        raise ValueError("Reviewed installed selector pair is not ordinary")
    import importlib.util
    specification = importlib.util.spec_from_file_location("framework_root", selector_path)
    if specification is None or specification.loader is None:
        raise ValueError("Reviewed installed selector loader is unavailable")
    module = importlib.util.module_from_spec(specification)
    _INITIAL_BOOTSTRAP[0] = [module, str(selector_path), "requested"]
    sys.modules["framework_root"] = module
    try:
        specification.loader.exec_module(module)
        _INITIAL_BOOTSTRAP[0][2] = "loaded"
    except BaseException:
        _INITIAL_BOOTSTRAP[0][2] = "failed"
        raise  # No deletion, alias promotion, reimport or replay of a partial module.
    return module


def load_public_owner():
    if sys.platform not in {"linux", "darwin"} or sys.maxsize != 9223372036854775807:
        raise ValueError("Public source delivery needs the admitted retained POSIX source owner")
    selector = load_initial_bootstrap()
    included = SOURCE_ROOT.parent / "Dependencies/InnvtFramework"
    fallback = (SOURCE_ROOT.parents[2] / "Framework"
                if len(SOURCE_ROOT.parents) >= 3 else None)
    capture = selector.bootstrap_git_source(SOURCE_ROOT,
        explicit_framework_root=os.environ.get("INNVT_FRAMEWORK_ROOT"),
        included_roots=(included,), fallback_root=fallback)
    # Preserve the inspect adapter's tuple and call shapes. The returned owner
    # is the actual one-shot token; its export/inspect consume the same capture.
    return capture, capture.framework_root, capture.consumer_data


def main():
    if len(sys.argv) != 2:
        print("Usage: export-public-tree.sh <destination-directory>", file=sys.stderr)
        return 2
    if sys.platform not in {"linux", "darwin"} or sys.maxsize != 9223372036854775807:
        print("Mixed-origin source export requires the admitted retained POSIX owner", file=sys.stderr)
        return 2
    try:
        owner, framework, control = load_public_owner()
        result = owner.export_bundle(SOURCE_ROOT, framework, control, sys.argv[1])
    except (Exception, MemoryError):
        print("Public export stopped; inspect the destination and any retained declaration before retrying", file=sys.stderr)
        return 2
    print("Public source tree exported to: " + result["canonicalDestination"])
    print("Source commit: " + result["sourceCommit"])
    print("Source tree: " + result["sourceTree"])
    print("Manifest SHA-256: " + result["manifestSha256"])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
