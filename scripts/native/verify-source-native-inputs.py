#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
"""Bind helper compiler inputs to one actual canonical producer run (data only)."""
import argparse
import json
import os
from pathlib import Path
import sys

def unique_object(rows):
    result = {}
    for key, value in rows:
        if key in result:
            raise RuntimeError("Duplicate native input JSON property")
        result[key] = value
    return result

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--framework-root", type=Path, required=True)
    parser.add_argument("--run-root", type=Path, required=True)
    parser.add_argument("--platform", choices=("desktop", "android", "ios"), required=True)
    parser.add_argument("--target", required=True)
    parser.add_argument("--minimum-version", default="")
    parser.add_argument("--helper-minimum-version", default="")
    parser.add_argument("--windows-toolchain", type=Path)
    parser.add_argument("--windows-toolchain-sha256", default="")
    parser.add_argument("--snapshot", type=Path, required=True)
    parser.add_argument("--verify", action="store_true")
    args = parser.parse_args()
    # Canonical ordinary imports retain the trusted checkout/Python boundary.
    # A later digest is an input ledger, not proof of previously executed bytes.
    framework = args.framework_root
    if not framework.is_absolute() or framework != Path(os.path.abspath(framework)):
        raise RuntimeError("A normalized absolute canonical Framework root is required")
    owner_scripts = framework / "scripts"
    sys.path.insert(0, str(owner_scripts))
    try:
        import owned_process as owner
    finally:
        sys.path.pop(0)
    if Path(owner.__file__).resolve(strict=True) != owner_scripts / "owned_process.py":
        raise RuntimeError("The canonical ordinary file/process owner was not selected")
    require, read_regular = owner.require, owner.read_regular
    owner.ordinary_directory(framework)
    run = owner.ordinary_directory(args.run_root)
    staging = framework / "artifacts/native/sqlcipher"
    require(run != staging and run.is_relative_to(staging), "Select a canonical producer run root, not its native subfolder")
    app = Path(__file__).resolve(strict=True).parents[2]
    windows = args.platform == "desktop" and args.target in ("win-x64", "win-arm64")
    require(windows or (args.windows_toolchain is None and not args.windows_toolchain_sha256),
            "Windows toolchain operands are only valid for Windows")
    controls = []
    def capture(path):
        identity = owner.file_identity(path)
        body = read_regular(path)
        require(owner.file_identity(path) == identity, "Helper input changed during capture")
        controls.append({"path": str(path), "identity": identity, "bytes": len(body), "sha256": owner.digest(body)})
        return body
    def same_recorded_identity(recorded, current, expected_device):
        if not (isinstance(recorded, dict) and isinstance(current, dict) and set(recorded.keys()) == set(current.keys())):
            return False
        if sys.platform != "darwin":
            return recorded == current
        return (type(recorded.get("device")) is int and
                type(current.get("device")) is int and
                current["device"] == expected_device and
                all(recorded[k] == current[k] for k in recorded if k != "device"))
    journal = json.loads(capture(run / "execution.actual.json"), object_pairs_hook=unique_object)
    journal_device = controls[0]["identity"].get("device")
    spec_body = capture(framework / "scripts/native/sqlcipher/sources.json")
    spec = json.loads(spec_body, object_pairs_hook=unique_object)
    producer = capture(framework / "scripts/native/sqlcipher/build_sqlcipher.py")
    process_owner = capture(owner_scripts / "owned_process.py")
    require(journal.get("status") == "NATIVE_OUTPUTS_BUILT_RUNTIME_AND_PACKAGE_ACCEPTANCE_PENDING" and
            type(journal.get("actualExit")) is int and journal["actualExit"] == 0 and
            journal.get("runtimeVerified") is False, "Select a completed actual producer output, not a runtime certificate")
    require(journal.get("producerSha256") == owner.digest(producer) and
            journal.get("sourceManifestSha256") == owner.digest(spec_body) and
            journal.get("processOwnerSource", {}).get("sha256") == owner.digest(process_owner),
            "Actual producer input controls do not match the selected canonical source")
    provenance = journal.get("sourceProvenance", {}).get("sqlcipher", {})
    if windows:
        require(provenance.get("commit") == spec["sqlcipher"]["commit"] and
                type(provenance.get("files")) is int and provenance["files"] > 0 and
                type(provenance.get("logicalBytes")) is int and provenance["logicalBytes"] > 0 and
                isinstance(provenance.get("contentLedgerSha256"), str) and
                len(provenance["contentLedgerSha256"]) == 64,
                "Actual Windows copied-source projection differs")
        recipe_path = framework / "scripts/native/sqlcipher/windows_sqlcipher.py"
        recipe = capture(recipe_path)
        admission_path = framework / "scripts/native/windows_toolchain.py"
        admission = capture(admission_path)
        adapter_path = owner_scripts / "owned_windows.py"
        adapter = capture(adapter_path)
        require(spec["windowsRecipe"]["path"] == "windows_sqlcipher.py" and
                spec["windowsRecipe"]["sha256"] == owner.digest(recipe) and
                spec["windowsToolchain"]["path"] == "../windows_toolchain.py" and
                spec["windowsToolchain"]["sha256"] == owner.digest(admission),
                "Windows producer source manifest differs")
        for field, path, body in (("windowsRecipeSource", recipe_path, recipe),
                                  ("toolchainAdmissionSource", admission_path, admission),
                                  ("windowsAdapterSource", adapter_path, adapter)):
            row = journal.get(field, {})
            require(row.get("path") == str(path) and row.get("sha256") == owner.digest(body),
                    "Actual Windows producer source differs")
        profile = journal.get("toolchainProfile", {})
        require(args.windows_toolchain is not None and
                profile.get("path") == str(args.windows_toolchain) and
                profile.get("sha256") == args.windows_toolchain_sha256 and
                profile.get("minimumVersion") == "10.0.19041.0" and
                profile.get("crt") == "static-MT" and journal.get("admittedToolchainUnchanged") is True,
                "Select the actual producer's same admitted Windows toolchain")
        before, after = journal.get("toolchainInputsBefore"), journal.get("toolchainInputsAfter")
        require(type(before) is list and before and before == after,
                "Actual Windows toolchain input ledger differs")
        for row in before:
            path = Path(row["path"])
            body = capture(path)
            require(row.get("identity") == controls[-1]["identity"] and
                    type(row.get("bytes")) is int and row["bytes"] == len(body) and
                    row.get("sha256") == owner.digest(body), "Actual Windows toolchain endpoint differs")
        require(before[0]["path"] == str(args.windows_toolchain) and
                before[0]["sha256"] == args.windows_toolchain_sha256,
                "The retained Windows profile is not the selected actual profile")
    else:
        require(provenance.get("commit") == spec["sqlcipher"]["commit"] and
                provenance.get("repository") == spec["sqlcipher"]["repository"], "Actual copied source provenance differs")
    generated = journal.get("amalgamationInputs", {})
    require(generated.get("schemaVersion") == 1 and
            journal.get("sameRunAmalgamationUnchanged" if windows else "amalgamationInputsUnchangedAfterChildren") is True,
            "Actual producer run has no retained generated-header correspondence")
    recorded_run_root = run
    first_recorded = generated.get("sqlite3.c", {}).get("path")
    if isinstance(first_recorded, str) and first_recorded != str(run / "amalgamation/sqlite3.c"):
        rec = Path(first_recorded)
        if (rec.is_absolute() and len(rec.parts) >= 6 and
                rec.parts[-2:] == ("amalgamation", "sqlite3.c") and
                rec.parents[1].name == run.name and
                rec.parents[1].parts[-4:-1] == ("artifacts", "native", "sqlcipher")):
            recorded_run_root = rec.parents[1]
    for name in ("sqlite3.c", "sqlite3.h"):
        path = run / "amalgamation" / name
        body = capture(path)
        row = generated.get(name, {})
        require(row.get("path") == str(recorded_run_root / "amalgamation" / name) and type(row.get("bytes")) is int and
                row["bytes"] == len(body) and row.get("sha256") == owner.digest(body) and
                same_recorded_identity(row.get("identity"), controls[-1]["identity"], journal_device),
                "Generated SQLite input differs from the actual run")
    targets = {
        ("desktop", "win-x64"): ("windows", "native/win-x64/e_sqlcipher.dll", "X64"),
        ("desktop", "win-arm64"): ("windows", "native/win-arm64/e_sqlcipher.dll", "ARM64"),
        ("desktop", "osx-arm64"): ("macos", "native/arm64/libe_sqlcipher.dylib", "arm64"),
        ("desktop", "osx-x64"): ("macos", "native/x86_64/libe_sqlcipher.dylib", "x86_64"),
        ("desktop", "linux-x64"): ("linux", "native/x86_64/libe_sqlcipher.so", "x86_64"),
        ("ios", "ios-arm64"): ("ios-device", "native/arm64/e_sqlcipher.a", "arm64"),
        ("ios", "iossimulator-arm64"): ("ios-simulator", "native/e_sqlcipher.a", "arm64"),
        ("ios", "iossimulator-x64"): ("ios-simulator", "native/e_sqlcipher.a", "x86_64")
    }
    if args.platform == "android" and args.target in ("arm64-v8a", "armeabi-v7a", "x86", "x86_64"):
        selected = ("android", "native/" + args.target + "/libe_sqlcipher.so", args.target)
    elif (args.platform, args.target) == ("desktop", "linux-arm64"):
        names = [name for name in ("arm64", "aarch64") if any(
            row.get("path") == str(recorded_run_root / "native" / name / "libe_sqlcipher.so") for row in journal.get("artifacts", []))]
        require(len(names) == 1, "Actual Linux arm64 directory must be unique")
        selected = ("linux", "native/" + names[0] + "/libe_sqlcipher.so", names[0])
    else:
        require((args.platform, args.target) in targets, "Unsupported helper/native target")
        selected = targets[(args.platform, args.target)]
    native_platform, relative, architecture = selected
    require(journal.get("platform") == native_platform, "Actual producer platform does not match the helper target")
    artifact_path = run / relative
    matches = [row for row in journal.get("artifacts", []) if row.get("path") == str(recorded_run_root / relative)]
    require(len(matches) == 1, "Actual selected engine artifact must be unique")
    artifact = matches[0]
    require((artifact.get("rid") == args.target and artifact.get("machine") == architecture and
             artifact.get("crt") == "static-MT") if windows else
            (artifact.get("architecture") == architecture or architecture in artifact.get("architectures", [])),
            "Actual engine artifact does not contain the helper architecture")
    artifact_body = capture(artifact_path)
    require(type(artifact.get("bytes")) is int and artifact["bytes"] == len(artifact_body) and
            artifact.get("sha256") == owner.digest(artifact_body), "Actual engine artifact bytes differ")
    if args.platform in ("android", "ios"):
        compatibility = journal.get("mobileCompatibility", {})
        expected_minimum = args.minimum_version
        require(expected_minimum and compatibility.get("minimumVersion") == expected_minimum and
                compatibility.get("runtimeVerified") is False, "Selected native target/minimum must match the actual producer run")
        projection_path = run / "native-compatibility.xml"
        projection = capture(projection_path)
        require(compatibility.get("path") == str(recorded_run_root / "native-compatibility.xml") and
                compatibility.get("bytes") == len(projection) and
                compatibility.get("sha256") == owner.digest(projection), "Actual compatibility projection bytes differ")
        # The canonical imported MSBuild target owns platform/minimum/XPath/hash
        # admission. This join only binds helper compilation to its same run.
    if args.platform == "ios" or native_platform == "macos":
        expected_minimum = args.minimum_version if args.platform == "ios" else spec["platforms"]["macos"]["minimumVersion"]
        # The current Mac producer has no minimum override: its target triple
        # uses this same captured manifest. This is source/input correspondence,
        # never a whole-app runtime support certificate.
        if native_platform == "macos" and not args.helper_minimum_version:
            args.helper_minimum_version = expected_minimum
        def apple_version(value):
            parts = value.split(".")
            require(1 <= len(parts) <= 3 and all(part.isascii() and part.isdecimal() for part in parts),
                    "Invalid explicit Apple helper minimum")
            return tuple(int(part) for part in parts) + (0,) * (3 - len(parts))
        require(apple_version(args.helper_minimum_version) >= apple_version(expected_minimum),
                "The helper target minimum is lower than the actual selected native engine; choose a compatible producer run")
    native = app / "src/Tapal.Platform/Native/Source"
    native_inputs = ("tapal_recovery_members.c", "tapal_recovery_members.h", "tapal_recovery_namespace.c",
                     "tapal_recovery_namespace.h", "tapal_sqlite_vfs_abi.h") if windows else (
                     "tapal_source.c", "tapal_source.h", "tapal_recovery_members.c", "tapal_recovery_members.h",
                     "tapal_recovery_namespace.c", "tapal_recovery_namespace.h", "tapal_sqlite_vfs_abi.h")
    for name in native_inputs:
        capture(native / name)
    if args.platform == "ios" or args.target.startswith("osx-"):
        capture(native / "tapal_notification_sound_assets.m")
    if args.platform == "ios":
        capture(framework / "scripts/native/sqlcipher/innvt_sqlite_static_exports.c")
        capture(framework / "scripts/native/sqlcipher/innvt_sqlite_static_exports.h")
    capture(app / "build/Tapal.SourceNative.targets")
    capture(framework / "eng/SqlCipher.Native.targets")
    capture(app / ("scripts/native/build-source-shim-windows.py" if windows else "scripts/native/build-source-shim.sh"))
    if windows:
        capture(Path(sys.executable))
    capture(Path(__file__).resolve(strict=True))
    value = {"schemaVersion": 1, "platform": args.platform, "target": args.target,
             "nativeRoot": str(run), "minimumVersion": args.minimum_version,
             "helperMinimumVersion": args.helper_minimum_version, "inputs": controls,
             "qualification": "Input correspondence under trusted checkout/toolchain custody only; no compiler/runtime/native/physical-release acceptance"}
    body = (json.dumps(value, sort_keys=True, separators=(",", ":")) + "\n").encode()
    owner.ordinary_directory(args.snapshot.parent)
    if args.verify:
        require(read_regular(args.snapshot) == body, "Compiler inputs changed after helper input selection")
    elif windows:
        owner.fresh_write(args.snapshot, body, mode=0o600)
    else:
        fd = os.open(args.snapshot, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
        with os.fdopen(fd, "wb") as stream:
            require(stream.write(body) == len(body), "Incomplete helper input snapshot")
            stream.flush()
            os.fsync(stream.fileno())

if __name__ == "__main__":
    main()
