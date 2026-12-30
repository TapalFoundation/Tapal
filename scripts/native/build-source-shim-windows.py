#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
"""Build the existing recovery ABI using one actual admitted Windows producer.

The canonical Framework owns toolchain admission, child Jobs and cleanup.
This app leaf selects only its two original C units and seventeen ABI exports.
No compiler discovery, second SQLite engine or POSIX helper substitution.
"""
import json
import os
from pathlib import Path
import re
import sys
import tempfile

EXPORTS = sorted([
    "tapal_recovery_members_measure_v1", "tapal_recovery_members_reserve_v1",
    "tapal_recovery_members_admit_v1", "tapal_recovery_members_enter_sdk_v1",
    "tapal_recovery_members_leave_sdk_v1", "tapal_recovery_members_open_v1",
    "tapal_recovery_members_prepare_v1", "tapal_recovery_members_close_v1",
    "tapal_recovery_members_require_destroyed_v1", "tapal_recovery_members_consume_storage_v1",
    "tapal_recovery_members_close_ledger_v1", "tapal_recovery_members_destroy_ledger_v1",
    "tapal_recovery_namespace_measure_v1", "tapal_recovery_namespace_reserve_v1",
    "tapal_recovery_namespace_retire_v1", "tapal_recovery_namespace_destroy_v1",
    "tapal_recovery_namespace_names_v1"])


def main():
    if os.name != "nt" or sys.platform != "win32":
        raise RuntimeError("Tapal Windows native production requires a Windows build host")
    framework = Path(os.environ["TAPAL_SOURCE_FRAMEWORK_ROOT"])
    if not framework.is_absolute() or framework != Path(os.path.abspath(framework)):
        raise RuntimeError("Select a normalized absolute canonical Framework root")
    sys.path.insert(0, str(framework / "scripts"))
    try:
        import owned_process as owner
    finally:
        sys.path.pop(0)
    owner.require(Path(owner.__file__).resolve(strict=True) == framework / "scripts/owned_process.py",
                  "Wrong canonical process owner selected")
    sys.path.insert(0, str(framework / "scripts/native"))
    try:
        import windows_toolchain as toolchain
    finally:
        sys.path.pop(0)
    owner.require(Path(toolchain.__file__).resolve(strict=True) == framework / "scripts/native/windows_toolchain.py",
                  "Wrong canonical toolchain admission selected")
    # These imports use the admitted checkout/Python boundary. Captured hashes
    # join the source ledger; they do not authenticate already executed imports.
    require, read, digest = owner.require, owner.read_regular, owner.digest
    rid = os.environ["TAPAL_SOURCE_TARGET"]
    require(rid in toolchain.RIDS, "Only win-x64 and win-arm64 are source-qualified")
    native_run = owner.ordinary_directory(Path(os.environ["TAPAL_SOURCE_SQLCIPHER_ROOT"]))
    output = Path(os.environ["TAPAL_SOURCE_OUTPUT"])
    require(output.is_absolute() and output == Path(os.path.abspath(output)) and output.name == "tapal_source.dll",
            "Select a normalized absolute tapal_source.dll intermediate output")
    profile_path = Path(os.environ["TAPAL_SOURCE_WINDOWS_TOOLCHAIN"])
    profile_sha = os.environ["TAPAL_SOURCE_WINDOWS_TOOLCHAIN_SHA256"]
    require(re.fullmatch(r"[0-9a-f]{64}", profile_sha), "An exact admitted Windows toolchain digest is required")
    (profile, captured, _admission, tools, catalogs, _catalog_roots, targets,
     _notices, _system_root) = toolchain.admit_toolchain(profile_path, profile_sha, [rid])
    require(tuple(map(int, profile["msvcVersion"].split("."))) >= (19, 35),
            "Tapal's original C11 atomics require admitted MSVC 19.35 or later with /experimental:c11atomics")
    app = Path(__file__).resolve(strict=True).parents[2]
    native = app / "src/Tapal.Platform/Native/Source"
    sources = [native / "tapal_recovery_members.c", native / "tapal_recovery_namespace.c"]
    compiler, linker, dumpbin, includes, libraries = targets[rid]
    python = owner.tool(Path(sys.executable))
    before_inputs = [{"path": str(p), "identity": i, "bytes": len(b), "sha256": digest(b)} for p, b, i in captured]
    output.parent.mkdir(parents=True, exist_ok=True)
    owner.ordinary_directory(output.parent)
    work = Path(tempfile.mkdtemp(prefix="production-windows-", dir=output.parent))
    for name in ("logs", "tmp"):
        (work / name).mkdir()
        owner.ordinary_directory(work / name)
    env = toolchain.configured_environment(tools, work / "tmp", includes,
                                           list(dict.fromkeys(p.parent for p in libraries)))
    journal = {"status": "RUNNING", "actualExit": None, "platform": "windows", "rid": rid,
               "children": [], "runtimeVerified": False,
               "qualification": "Actual helper build/input ledger only; native loading, ABI, OS import and package verification remain separate"}
    commands = owner.Commands(work, journal, env)
    config = output.with_name(output.name + ".build-config")
    guard_args = [python, app / "scripts/native/verify-source-native-inputs.py",
                  "--framework-root", framework, "--run-root", native_run,
                  "--platform", "desktop", "--target", rid,
                  "--windows-toolchain", profile_path, "--windows-toolchain-sha256", profile_sha,
                  "--snapshot", work / "native-inputs.json"]
    with commands.operation() as lifetime:
        lifetime["lease"] = owner.acquire_directory_lock(output.with_name(output.name + ".build-lock"))
        commands.run("select-inputs", toolchain.checked_argv(guard_args), app, 120)
        selected_inputs = read(work / "native-inputs.json")
        # An old cache belongs to this recipe only if its exact completed
        # producer receipt still owns the bytes. Never infer ownership from a DLL.
        previous = None
        previous_config_body, previous_output_body = None, None
        previous_config_identity, previous_output_identity = None, None
        if output.exists() or config.exists():
            require(output.exists() and config.exists(), "Incomplete prior helper publication; retain it for explicit repair")
            previous_config_identity, previous_output_identity = owner.file_identity(config), owner.file_identity(output)
            previous_config_body, previous_output_body = read(config), read(output)
            owner.require_pinned_source(config, previous_config_body, previous_config_identity)
            owner.require_pinned_source(output, previous_output_body, previous_output_identity)
            previous = json.loads(previous_config_body)
            require(previous.get("schemaVersion") == 1 and previous.get("target") == rid,
                    "Unknown prior helper build configuration")
            previous_run = owner.ordinary_directory(Path(previous["producerRun"]))
            require(previous_run.parent == output.parent and previous_run.name.startswith("production-windows-"),
                    "Prior helper producer is outside the selected intermediate output")
            prior_journal = json.loads(read(previous_run / "execution.actual.json"))
            require(prior_journal.get("operation", {}).get("status") == "SUCCEEDED" and
                    prior_journal.get("status") == "HELPER_OUTPUT_BUILT_RUNTIME_AND_PACKAGE_ACCEPTANCE_PENDING" and
                    prior_journal.get("actualExit") == 0 and prior_journal.get("artifact") == previous["artifact"] and
                    previous["artifact"]["path"] == str(output) and previous["artifact"]["exports"] == EXPORTS and
                    previous["artifact"]["sha256"] == digest(previous_output_body), "Prior helper receipt/bytes differ")
            if previous["inputSnapshotSha256"] == digest(selected_inputs):
                commands.run("verify-cached-inputs", toolchain.checked_argv([*guard_args, "--verify"]), app, 120)
                toolchain.require_unchanged_toolchain(captured, catalogs, before_inputs)
                owner.require_pinned_source(config, previous_config_body, previous_config_identity)
                owner.require_pinned_source(output, previous_output_body, previous_output_identity)
                journal.update(status="CACHED_HELPER_INPUTS_AND_BYTES_MATCH", actualExit=0,
                               producerRun=previous["producerRun"], artifact=previous["artifact"])
                return
        output_before, config_before = previous_output_identity, previous_config_identity
        guard = work / "target-guard.h"
        guard_body = ("#if !defined(_WIN32) || !defined(_MSC_VER) || defined(__clang__) || defined(_M_ARM64EC) || _MSC_VER < 1935\n#error Unsupported MSVC C11 atomic target\n#endif\n"
                      f"#if !defined({toolchain.RIDS[rid][1]})\n#error Selected compiler target differs from RID\n#endif\n"
                      "#if !defined(_MT) || defined(_DLL)\n#error Static MT CRT policy differs\n#endif\n"
                      "_Static_assert(sizeof(void*) == 8, \"Expected a 64-bit Windows target\");\n").encode()
        guard_identity = owner.fresh_write(guard, guard_body, mode=0o644)
        common = [*toolchain.C11_FLAGS, "/experimental:c11atomics",
                  "/FI" + str(guard), "/I" + str(native_run / "amalgamation"),
                  "/I" + str(native), *["/I" + str(p) for p in includes]]
        objects = []
        for index, source in enumerate(sources):
            obj = work / f"recovery-{index}.obj"
            commands.run(f"compile-{index}", toolchain.checked_argv([compiler, *common, "/c", source, "/Fo" + str(obj)]), work)
            objects.append(obj)
        artifact = work / "tapal_source.dll"
        commands.run("link", toolchain.checked_argv([linker, "/NOLOGO", "/DLL", "/NODEFAULTLIB",
                     "/MACHINE:" + toolchain.RIDS[rid][0], *toolchain.DLL_HARDENING, "/OUT:" + str(artifact),
                     "/IMPLIB:" + str(work / "tapal_source.lib"), *objects, *libraries]), work)
        commands.run("exports", [dumpbin, "/NOLOGO", "/EXPORTS", artifact], work, 120)
        require(toolchain.observed_exports(read(work / "logs/exports.stdout.txt")) == EXPORTS,
                "Helper exports differ from the original seventeen Windows recovery ABI entries")
        commands.run("headers", [dumpbin, "/NOLOGO", "/HEADERS", artifact], work, 120)
        require(re.findall(rb"(?mi)^\s*([0-9A-F]+) machine \(", read(work / "logs/headers.stdout.txt")) ==
                [b"8664" if rid == "win-x64" else b"AA64"], "Helper machine differs from the selected RID")
        commands.run("imports", [dumpbin, "/NOLOGO", "/DEPENDENTS", artifact], work, 120)
        commands.run("verify-inputs", toolchain.checked_argv([*guard_args, "--verify"]), app, 120)
        owner.require_pinned_source(guard, guard_body, guard_identity)
        journal["toolchainInputsBefore"] = before_inputs
        journal["toolchainInputsAfter"], journal["catalogDirectoriesAfter"] = toolchain.require_unchanged_toolchain(
            captured, catalogs, before_inputs)
        require(commands.stop_all(), "Original child Job retirement is unknown; retain unpublished output")
        commands.check_cancelled()
        for path, identity in ((output, output_before), (config, config_before)):
            require((owner.file_identity(path) == identity if identity is not None else not path.exists()),
                    "Helper publication endpoint changed during production")
        body = read(artifact)
        result = {"path": str(output), "bytes": len(body), "sha256": digest(body), "exports": EXPORTS,
                  "rid": rid, "machine": toolchain.RIDS[rid][0], "crt": "static-MT"}
        config_body = (json.dumps({"schemaVersion": 1, "target": rid, "producerRun": str(work),
                                  "inputSnapshotSha256": digest(selected_inputs), "artifact": result},
                                 sort_keys=True, separators=(",", ":")) + "\n").encode()
        owner.fresh_write(work / "build-config", config_body, mode=0o644)
        # Publish only after actual child settlement and all original input checks.
        # Separate replacement facts retain partial publication; no rollback/retry.
        os.replace(artifact, output)
        journal["operation"]["publication"]["binaryReplaced"] = True
        commands.save()
        commands.check_cancelled()
        os.replace(work / "build-config", config)
        journal["operation"]["publication"]["receiptReplaced"] = True
        require(digest(read(output)) == result["sha256"] and read(config) == config_body,
                "Published helper bytes/configuration differ")
        journal.update(status="HELPER_OUTPUT_BUILT_RUNTIME_AND_PACKAGE_ACCEPTANCE_PENDING", actualExit=0,
                       artifact=result, inputSnapshotSha256=digest(selected_inputs))
        commands.save()


if __name__ == "__main__":
    main()
