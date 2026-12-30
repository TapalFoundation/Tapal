#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal contributors.
"""One synthetic local UI session; no package/build or personal-data acceptance."""
import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sys
import tempfile


def require(condition, message):
    if not condition:
        raise ValueError(message)


def load_pinned_helper(path, pin, name):
    # Trust starts with this maintained App consumer control and its reviewed
    # helper pins, not a path named by a child receipt or by a package.
    require(path.is_file() and not path.is_symlink(), "A regular shared helper is required.")
    body = path.read_bytes()
    require(len(body) == pin["size"] and hashlib.sha256(body).hexdigest() == pin["sha256"],
            "The shared helper differs from the current App consumer pin.")
    spec = importlib.util.spec_from_file_location(name, path)
    require(spec is not None and spec.loader is not None, "The shared helper could not be loaded.")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    # Import exactly the already checked bytes, rather than reopening the path.
    exec(compile(body, str(path), "exec"), module.__dict__)
    return module


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Absolute path to the reviewed macOS .app bundle")
    parser.add_argument("--timeout-seconds", type=int, default=1800)
    parser.add_argument("--extent", choices=("mail-receive-preview", "task-journal-preview"),
                        default="mail-receive-preview", help="Restricted named preview; Full is never selected")
    parser.add_argument("--seed-held-account", action="store_true",
                        help="Prepare one unverified synthetic account for Settings and local recipient review")
    args = parser.parse_args()
    require(sys.platform == "darwin", "This local preview requires macOS.")
    require(60 <= args.timeout_seconds <= 7200, "Preview duration must be 60 through 7200 seconds.")
    require(args.app.is_absolute() and args.app.suffix == ".app", "Use an absolute .app bundle path.")
    root = Path(__file__).resolve().parent.parent
    control = json.loads((root / "scripts/public-source.json").read_bytes())
    pins = {row["path"]: row for row in control["toolPins"]}
    require("scripts/framework_root.py" in pins and "scripts/owned_process.py" in pins,
            "The App consumer does not pin the required shared helpers.")
    included = root.parent / "Dependencies/InnvtFramework"
    fallback = root.parent.parent.parent / "Framework"
    explicit = os.environ.get("INNVT_FRAMEWORK_ROOT")
    candidates = ([Path(explicit)] if explicit is not None else []) + [included, fallback]
    selector_path = next((candidate / "scripts/framework_root.py" for candidate in candidates
                          if (candidate / "scripts/framework_root.py").is_file() and
                          not (candidate / "scripts/framework_root.py").is_symlink()), None)
    require(selector_path is not None, "The current pinned Framework selector is unavailable.")
    selector = load_pinned_helper(selector_path, pins["scripts/framework_root.py"],
                                  "tapal_human_preview_framework_root")
    framework = selector.resolve_framework_root(explicit_root=explicit,
        included_roots=(included,), fallback_root=fallback,
        required_markers=("scripts/owned_process.py", "eng/PublicSource.json"))
    publication = (framework / "eng/PublicSource.json").read_bytes()
    require(hashlib.sha256(publication).hexdigest() == control["frameworkControlSha256"],
            "The selected shared publication differs from the current App consumer.")
    public_rows = json.loads(publication)["files"]
    public_owner = [row for row in public_rows if row["path"] == "scripts/owned_process.py"]
    pin = pins["scripts/owned_process.py"]
    require(len(public_owner) == 1 and all(public_owner[0][key] == pin[key]
            for key in ("path", "size", "sha256")), "The shared process owner is not the published pinned helper.")
    owner = load_pinned_helper(framework / "scripts/owned_process.py", pin,
                              "tapal_human_preview_owned_process")
    # Existing common source predicates reject lexical aliases in each parent.
    # They do not establish installed-profile, native-image or key authority.
    app = args.app
    owner.ordinary_directory(app)
    macos = owner.ordinary_directory(app / "Contents/MacOS")
    executable = macos / "Tapal"
    executable_body = owner.read_regular(executable, maximum=67108864)
    require(bool(executable_body) and os.access(executable, os.X_OK), "The package executable is unavailable.")
    stamp = owner.read_regular(macos / "tapal-application-extent.txt", maximum=32)
    if args.extent == "task-journal-preview":
        # Older Full binaries ignore the new flag. Require the distinct package
        # selection before creating a session or starting any child process.
        require(stamp == b"task-journal-preview\n", "The Task/Journal preview requires its matching package extent stamp.")
        argv = [str(executable), "--task-journal-preview"]
    else:
        require(stamp in (b"full\n", b"mail-receive-preview\n"), "The package extent stamp is unsupported.")
        # The original Program narrows even a stamped Full bundle when this explicit
        # receive-preview argument is present. No provider sending is enabled here.
        argv = [str(executable), "--mail-receive-preview"]
    parent = owner.ordinary_directory(Path("/private/tmp"))
    session = Path(tempfile.mkdtemp(prefix="tapal-human-preview-", dir=parent))
    profile = session / "synthetic-profile"
    profile.mkdir(mode=0o700)
    (session / "logs").mkdir(mode=0o700)
    # Preserve HOME: changing it would change the original installed-path guard.
    # Inherit only ordinary host values needed by the local executable. No
    # TAPAL provider/MCP/token/model/seed configuration is inherited; the
    # optional synthetic seed request below is explicit for this fresh child.
    inherited = owner.clean_environment()
    env = {key: inherited[key] for key in ("HOME", "USER", "LOGNAME", "PATH", "TMPDIR",
           "LANG", "LC_CTYPE", "__CF_USER_TEXT_ENCODING") if key in inherited}
    env["TAPAL_HOME"] = str(profile)
    env["AVALONIA_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    if args.seed_held_account:
        env["TAPAL_SMOKE_SEED_MAILBOX"] = "1"
    journal = {"children": []}
    commands = owner.Commands(session, journal, env)
    print("Synthetic local preview only. Do not enter personal accounts, passwords or other personal data.", flush=True)
    if args.extent == "task-journal-preview":
        print("Selected: local Task/Journal preview. Device reminders, provider changes, AI and helpers remain paused.", flush=True)
    if args.seed_held_account:
        print("Requested: one fresh synthetic account with provider verification held. No provider credential is supplied.", flush=True)
        print("Use Settings to preview and apply sender defaults, then review local recipient editing. Send, Save draft and Schedule remain blocked.", flush=True)
        print("Unsaved compose/recovery persistence and personal-account use are not qualified by this preview.", flush=True)
    else:
        print("No configured-account fixture is supplied; automatic Cc/Bcc settings need their own admitted synthetic source.", flush=True)
    print("Close Tapal normally with Quit when finished. Forced/unknown shutdown is not acceptance.", flush=True)
    print("Session, synthetic data and process evidence are retained at: " + str(session), flush=True)
    try:
        with commands.operation():
            commands.run("tapal-human-preview", argv, str(macos), timeout=args.timeout_seconds)
    finally:
        # Retain on success and failure. Only a separately qualified cleanup may
        # remove this session; never delete a home immediately after kill.
        print("Retained preview session: " + str(session), flush=True)
    print("The owned process and streams returned. UI readiness, domain/native cleanup, feature usability and personal-data safety remain separately unqualified.", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
