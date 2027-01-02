#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Tapal Foundation contributors.
# Modified 2026-10-06: delegate native source ownership to canonical Innvt APIs.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
python="${TAPAL_PYTHON:-python3}"
included_framework="$root/../Dependencies/InnvtFramework"
fallback_framework="$root/../../../Framework"
selector_locations=("$included_framework" "$fallback_framework")
selector_arguments=(--included-root "$included_framework" --fallback-root "$fallback_framework"
  --required-marker scripts/bootstrap-owned-sdk.py --required-marker scripts/owned_process.py
  --required-marker scripts/sdk_phase.py)
if [[ "${INNVT_FRAMEWORK_ROOT+x}" == x ]]; then
  selector_locations=("$INNVT_FRAMEWORK_ROOT" "${selector_locations[@]}")
  selector_arguments+=(--explicit-root "$INNVT_FRAMEWORK_ROOT")
fi
# Locate trusted common tooling only; the canonical selector owns the choice.
selector=""
for location in "${selector_locations[@]}"; do
  if [[ -n "$location" && -f "$location/scripts/framework_root.py" && ! -L "$location/scripts/framework_root.py" ]]; then
    selector="$location/scripts/framework_root.py"
    break
  fi
done
if [[ -z "$selector" ]]; then
  echo "A trusted Innvt Framework checkout containing scripts/framework_root.py is required." >&2
  exit 2
fi
framework="$("$python" "$selector" "${selector_arguments[@]}")"
exec "$python" - "$root" "$framework" "$@" <<'TAPAL_NATIVE_SOURCE_PY'
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import sys
import uuid

root, framework = Path(sys.argv[1]), Path(sys.argv[2])
operands = sys.argv[3:]
# The selected checkout and Python runtime are trusted import inputs. Later
# captures are custody only; they cannot authenticate previously imported code.
try:
    spec = importlib.util.spec_from_file_location('tapal_shared_native_bootstrap', framework / 'scripts/bootstrap-owned-sdk.py')
    bootstrap = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(bootstrap)
    owner, phase = bootstrap.process_owner, bootstrap.phase_policy
    owner.require(Path(bootstrap.__file__).resolve(strict=True) == framework / 'scripts/bootstrap-owned-sdk.py',
                  'The selected canonical native source owner was not imported')
except Exception as error:
    print('Tapal native source import: ' + str(error), file=sys.stderr)
    raise SystemExit(2)
NATIVE = {'version': '12.1.4', 'commit': '2d79ba55fae1b1e71c69f93a668080c9029e6a31', 'tree': '9b2a1892ff4f2c1143ffce0f37c5fe5c061c3a1b', 'sourceUrl': 'https://github.com/AvaloniaUI/Avalonia', 'abiV1Compatibility': 65551, 'abiV2': 131135, 'requiredExports': ['TapalSetAvaloniaNativeAccessibilityCommandPaletteCanRun', 'TapalSetAvaloniaNativeAccessibilityPreparedDraftPagedState', 'TapalSetAvaloniaNativeAccessibilitySelectedMessageReminderActionTokenV1', 'TapalSetAvaloniaNativeAccessibilityRightRailDescriptorsV1', 'TapalGetAvaloniaNativeAccessibilityExplicitInstallPolicyV1', 'TapalGetAvaloniaNativeAccessibilityShellLocalizationAbiV1', 'TapalSetAvaloniaNativeAccessibilityShellLocalizationV1', 'TapalClearAvaloniaNativeAccessibilityShellLocalizationV1', 'TapalGetAvaloniaNativeAccessibilityShellLocalizationAbiV2', 'TapalSetAvaloniaNativeAccessibilityShellLocalizationV2', 'TapalClearAvaloniaNativeAccessibilityShellLocalizationV2'], 'patches': [{'name': 'macos-accessibility-application-windows.patch', 'sha256': '26e7f96cf6e18c084c99fff0323d6b41a6af32fcfe3dc155914472a09c784de6', 'source': 'native/Avalonia.Native/src/OSX/app.mm', 'originalSha256': '0d10905ed16d9c3186cdba9ff72d1fbc1f1afd8883748cd038ab46b1db3e1b34'}, {'name': 'macos-accessibility-window-role.patch', 'sha256': 'e8f94dd388d62e43f2e51bfb4bc2ca3ea7f329419d3c1b224bb34c3c1035bb48', 'source': 'native/Avalonia.Native/src/OSX/AvnWindow.mm', 'originalSha256': '499273f6d02576bd192ec879d7ed5986d17f6cd69d1fdb0e55635e3db191355e'}, {'name': 'macos-cvdisplaylink-main-display-fallback.patch', 'sha256': 'd6f76ecbc7e197e74fabcc813ebafd2ca5243b24b09c024ad18b9d4330c900e8', 'source': 'native/Avalonia.Native/src/OSX/PlatformRenderTimer.mm', 'originalSha256': 'df61aac6b5ae7d3380a64b82a198396da3a06be1823cc6c0330fa8f0b7abc785'}], 'sourceHashes': {'Directory.Build.props': 'e3417886b5acf82051e39a84e890bd94c700b242c4bff6e91779843a30e48ef0', 'Directory.Build.targets': '52a2848bddd7efaeffced859a851d20bdff591579dd1dffda6a92a6c9d60fb43', 'Directory.Packages.props': 'ec4ef8988c4838f02ddbc0c9aabd2c512997a634b1f3e5091b5b27b41a4bd2f6', 'NuGet.Config': '18e49151ca766bd1a80aaa046d58e4b28429ee17b4d294c20780331991c53145', 'build/AvaloniaNative.props': 'acc5609d41d1941005bb3a25a43c228fe1c30a4a4bf78e01da827b8787c7bdb8', 'build/AvaloniaPublicKey.props': '16c2ef7444a49877714207879cd7ee26a3148babd9cfeda0318583970732e3fb', 'build/MicroCOM.props': '7b6d07e2b94baf4484a3eabe46e12d1c129c0328c29a376867605b915c3da6b6', 'build/TargetFrameworks.props': '6b92dfb65b3047cfed7a2e4deaa71a1d99a4f4005ecc01dd65b5a504d704f0d0', 'global.json': '29c42f325e6a723e4c9462b42fde2e0adda611ed191275be2f1c113e48c8fdcc', 'native/Avalonia.Native/Avalonia.Native.macOS.proj': 'c7d4d97bbc660dd2c805663d10dc1c8e1a9aecc7f9781719d59e5528f2adc406', 'native/Avalonia.Native/src/OSX/Avalonia.Native.OSX.xcodeproj/project.pbxproj': '244615b67905036d198dd386e9a366ae655c7350fb730cc14f465d9ac1cebcac', 'native/Avalonia.Native/src/OSX/AvnWindow.mm': 'cf9293c928046e16b2f2df587fba786da6b1425144b2de640cfa38652be92a5e', 'native/Avalonia.Native/src/OSX/PlatformRenderTimer.mm': 'e6a8a06a6bd2e7becbdb537592110c5ac663ec8244b00a6259714f4bc8418222', 'native/Avalonia.Native/src/OSX/app.mm': '58f2370b7858ba65bf7c0634ebeb5a39764f4a679ee74568c920778d177f33e5', 'src/Avalonia.Native/avn.idl': '7ac178038ab64cbe6d934b094d53f272bcc11c23ef114025984aa448f087ad98'}, 'sdkHashes': {'Current/Microsoft.Common.props': '87a2707df41f5abbbd8ad5678715c169ba40ee7543fef4a98d7852ff17e94e48', 'Microsoft.Common.CurrentVersion.targets': '879d9742497730b1c8bac7b90c3b14bcb3d4280a87c50b651a1c4430744207ba', 'Microsoft.Common.targets': 'e7b0bdb12309142f15fbb751b29f606977a5631097862b0d3635195d8066696a', 'Microsoft.Managed.After.targets': '14e38f5552ac3ce43879b6612ee015f7815440a092ae875e12b13729c9860cf7', 'Microsoft.Managed.Before.targets': '7e992ae947dc7f459c75c5b1fea3955201ad0b8ab0d27ff84caaf21dc16fa472', 'Microsoft.Managed.targets': 'faa218fd2b682da4d2885b5804cda49a806aecbe596e2f04f23cb73bd7d9e1da', 'Microsoft.NET.props': 'ef88d9d0f6109495a5e1fa98b26ca0189704e16e87135ab88d4940272e19fb93', 'NuGet.props': '0bd56dea541dd607af6287264e4f5aa3dd223e42d2ffcac9a5230d41bbac3d7e', 'NuGet.targets': 'ce10b22f349503468546cd445e3e0ed7637e6b759b90a225a6c96ba2759bd0fb', 'Sdks/Microsoft.NET.Sdk/Sdk/Sdk.props': '41dc552e294cd1f0c6e640c302c112b0788fa8776ecac73e7fa013382a3bf713', 'Sdks/Microsoft.NET.Sdk/Sdk/Sdk.targets': '435487667eff98890768f67c154fa1d51fb1e47df5d45a50442d978231601a98', 'Sdks/Microsoft.NET.Sdk/Sdk/UseArtifactsOutputPath.props': '641c488d3f6fdca384ff00692271817ea47a5be386369615fc30d8bbb65df063', 'Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.BeforeCommon.targets': '7889dcdd9b667f93a1fa70a99c37117a4a032995687a7faea1f89efacf63442a', 'Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.ImportWorkloads.props': '752fbaf9e95210dd420c20cc620982e318c491cc4677652342bc4a3f6705e8d0', 'Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.ImportWorkloads.targets': '2deb7485b3183b6e47d0010ab95cbe24dffe444c2667fed427b93c0e7876881c', 'Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.props': '211a5f89b3eb6076516cee71001baad4d822ab8e4143c1d656db278c7977f356', 'Sdks/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.targets': '7958c0c5010ec8d9092c079ccafac6eb7289db34829b6e2a33ba6eaefaaaa770'}, 'noTargetsVersion': '3.7.134', 'noTargetsHashes': {'Sdk/Sdk.props': 'c57068914031e58ed56a8577abc9688769017b1702ecca27971421f1ee12d53a', 'Sdk/Sdk.targets': '92152980c61b1f916afb6287938e28586f8c8ec59e1295127d695a0b354443a2', 'Sdk/DisableCopyFilesMarkedCopyLocal.targets': '60f43dbd347c7c20e5c12f2245e8959b23d300a3226e78a992cadd672b6c7b48'}, 'microComVersion': '0.11.6', 'microComHashes': {'MicroCom.CodeGenerator.MSBuild.props': '157cbf0d74ce35914f27c07181b70a036ddc89306ded4c826aa6aa324906fdcd', 'MicroCom.CodeGenerator.MSBuild.targets': '6b2c5cd8c1e91f6f1d3899f640f94bf94aaf5f2fff540e6676c4b6a1417782d8'}, 'microComBuildFolder': 'buildTransitive', 'project': 'native/Avalonia.Native/Avalonia.Native.macOS.proj', 'header': 'native/Avalonia.Native/inc/avalonia-native.h', 'xcodeProject': 'native/Avalonia.Native/src/OSX/Avalonia.Native.OSX.xcodeproj', 'xcodeProduct': 'DerivedData/Build/Products/Release/libAvalonia.Native.OSX.dylib'}

# The generic ownership implementation exists once in Framework. Product patches remain App operands.
NATIVE['patches'].insert(0, {
    'owner': 'framework', 'name': 'macos-native-surface-registration.patch',
    'sha256': '05bb5cdc306051d95202135d61d0da4c841b0a1d8df212f26917a0642bd8dc88',
    'newSources': ['native/Avalonia.Native/src/OSX/InnvtNativeSurfaceRegistration.h', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceAbi.h', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceAbi.mm', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceElement.h', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceApplicationHooks.mm', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceLeafPublication.h', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceLeafPublication.mm']})
NATIVE['sourceHashes'].update({'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceRegistration.h': 'f84746de33e9aafb61a54f13452eb601baf2ba8e807c87313519b80cee2e0344', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceAbi.h': '9ba53ba9908c04a503865e7098ebc969266746e7b891f085b5e36d442ec1501b', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceAbi.mm': '7037941cce7400c32927006fcddeb4e98deab28286159e04c7f37b7d27020bac', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceElement.h': '08e8581827580a93ebea3dcc19731e364abce24801ea119ef583d8819b0ae54c', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceApplicationHooks.mm': 'c27edcc42459a79e0d12eeb71be56b4dbf4613e30904f9da14a9707c9ddbb6d2', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceLeafPublication.h': 'be38780659fb6e5b962ffcf92603f425803594ab53b0b18f34542749b0c101a0', 'native/Avalonia.Native/src/OSX/InnvtNativeSurfaceLeafPublication.mm': '15568dcc51d15976dd189bfa6728cb8cdb1f251966cf9af964bed2f3d4d63232'})
NATIVE['requiredExports'] += [
    'InnvtNativeSurfaceAbiV1', 'InnvtNativeSurfacePrepareV1', 'InnvtNativeSurfaceActivateV1',
    'InnvtNativeSurfaceCloseV1', 'InnvtNativeSurfaceRetireTreeOnUiV1',
    'InnvtNativeSurfaceWaitReturnedOffUiV1', 'InnvtNativeSurfaceReleaseReturnedHandleV1',
    'TapalNativeSurfaceRootFactoryV1', 'TapalNativeSurfaceTreeRetireV1']

# Avalonia.Native component floor only; App/helper/package minima remain separate.
NATIVE['macosDeploymentTarget'] = '12.0'

# These are App source paths and concrete product operands, not a second
# environment, SDK, import, custody, signal or publication policy engine.
HOST_NAMES = ('scripts/native/build-patched-avalonia-native.sh', 'scripts/package-tapal.sh',
              'Directory.Build.props', 'Directory.Build.targets', 'NuGet.Config', 'LICENSE', 'NOTICE')
HOST_NAMES += tuple('patches/avalonia-native/' + row['name'] for row in NATIVE['patches'] if row.get('owner', 'app') == 'app')
SHARED_NAMES = ('scripts/framework_root.py', 'scripts/bootstrap-owned-sdk.py',
                'scripts/owned_process.py', 'scripts/sdk_phase.py',
                'patches/avalonia-native/macos-native-surface-registration.patch')

def patch_source_path(row):
    source_root = framework if row.get('owner', 'app') == 'framework' else root
    return source_root / 'patches/avalonia-native' / row['name']

def current_policy():
    canonical, captures = bootstrap.captured_source_sdk_policy(
        framework, root, [root / name for name in HOST_NAMES])
    owner.require(canonical['avaloniaVersion'] == NATIVE['version'],
                  'The native source table does not support the current canonical Avalonia version')
    for variable, expected in (('TAPAL_AVALONIA_NATIVE_VERSION', NATIVE['version']),
                               ('TAPAL_AVALONIA_NATIVE_COMMIT', NATIVE['commit'])):
        owner.require(not os.environ.get(variable) or os.environ[variable] == expected,
                      'Native source override differs from the current canonical family: ' + variable)
    owner.require(not os.environ.get('TAPAL_AVALONIA_NUMERGE_COMMIT'),
                  'The current pinned Avalonia tree has no Numerge gitlink')
    patches = {str(patch_source_path(row)): row['sha256']
               for row in NATIVE['patches'] if row.get('owner', 'app') == 'app'}
    patch_inventory = bootstrap.source_inventory(root / 'patches/avalonia-native',
        limit=len(patches), maximum=1048576, total=3145728, suffix='.patch')
    owner.require([value['path'] for value in patch_inventory] == sorted(patches) and
                  all(value['sha256'] == patches[value['path']] for value in patch_inventory),
                  'The current complete native patch tuple changed')
    for row in NATIVE['patches']:
        if row.get('owner', 'app') == 'framework':
            actual = bootstrap.bounded_capture(patch_source_path(row), 1048576)
            owner.require(actual['sha256'] == row['sha256'], 'The original shared native patch changed')
            captures.append(actual)
    if os.environ.get('TAPAL_AVALONIA_NATIVE_WORKDIR'):
        work = Path(os.environ['TAPAL_AVALONIA_NATIVE_WORKDIR'])
    else:
        owned_work_root = root.parent.parent / 'artifacts/native-source'
        if owned_work_root.is_dir() and not owned_work_root.is_symlink():
            work = owned_work_root / ('avalonia-' + canonical['avaloniaVersion'])
        else:
            temp = Path(os.environ.get('TMPDIR') or '/private/tmp').resolve(strict=True)
            work = temp / ('tapal-avalonia-native-' + canonical['avaloniaVersion'])
    if os.environ.get('TAPAL_NATIVE_NOTARGETS_PACKAGE_SOURCE'):
        package = Path(os.environ['TAPAL_NATIVE_NOTARGETS_PACKAGE_SOURCE'])
    else:
        framework_notargets = (framework / 'artifacts/native/source-inputs/microsoft.build.notargets' /
                               NATIVE['noTargetsVersion'])
        package = (framework_notargets if framework_notargets.is_dir() and not framework_notargets.is_symlink()
                   else Path.home() / '.nuget/packages/microsoft.build.notargets' / NATIVE['noTargetsVersion'])
    policy = dict(canonical, native=NATIVE, workBase=str(work), noTargetsPackageSource=str(package),
                  runtimeCapabilityVerified=False)
    bootstrap.bounded_json_bytes(policy)
    bootstrap.check_captures(captures, bounded=True)
    return policy, captures

def paths_for(stage, policy):
    source = stage / ('Avalonia-' + policy['avaloniaVersion'])
    artifact = root / 'artifacts/native/avalonia' / policy['avaloniaVersion'] / 'libAvaloniaNative.dylib'
    return source, artifact, artifact.with_name(artifact.name + '.source.json')

def tool_bindings():
    return {name: owner.tool(Path(os.environ.get('TAPAL_DOTNET') or shutil.which(name) or '')
                             if name == 'dotnet' else Path(shutil.which(name) or ''))
            for name in ('dotnet', 'git', 'xcodebuild', 'codesign')}

def source_bindings(stage, policy, tools):
    source, _artifact, _receipt = paths_for(stage, policy)
    return dict(dotnet=tools['dotnet'], framework=str(framework), consumer=str(root),
                source=str(source), project=str(source / NATIVE['project']), stage=str(stage),
                config=str(source / 'NuGet.Config'), packages=str(stage / 'packages'),
                obj=str(stage / 'obj'), cliHome=str(stage / 'cli-home'),
                sdkVersion=policy['sdkVersion'], workloadVersion=policy['workloadVersion'],
                avaloniaVersion=policy['avaloniaVersion'], noTargetsVersion=NATIVE['noTargetsVersion'],
                microComVersion=NATIVE['microComVersion'], noTargetsPackageSource=policy['noTargetsPackageSource'],
                sourceHashes=NATIVE['sourceHashes'], sdkHashes=NATIVE['sdkHashes'],
                noTargetsHashes=NATIVE['noTargetsHashes'], microComHashes=NATIVE['microComHashes'],
                hostInputs=[str(root / name) for name in HOST_NAMES], headerOutput=str(source / NATIVE['header']))

def product_paths(stage):
    # Exact current host/Shared source and caller-minted native patch/original
    # paths. Neither receipt rows nor supplied argv select this roster.
    return ([root / name for name in HOST_NAMES] + [framework / name for name in SHARED_NAMES] +
            [stage / 'native-patches' / row['name'] for row in NATIVE['patches']] +
            [stage / 'native-originals' / str(index) for index in range(len(NATIVE['patches']))])

def child_bindings(stage, policy, tools, bindings):
    source, artifact, _receipt = paths_for(stage, policy)
    private_artifact = artifact.with_name(artifact.name + '.' + stage.name)
    git = tools['git']
    rows = [dict(name='native-source-clone', argv=[git, 'clone', '--depth', '1', '--branch',
            policy['avaloniaVersion'], NATIVE['sourceUrl'], str(source)], cwd=str(stage)),
            dict(name='native-source-commit', argv=[git, '-C', str(source), 'rev-parse', 'HEAD'], cwd=str(stage)),
            dict(name='native-source-tree', argv=[git, '-C', str(source), 'rev-parse', 'HEAD^{tree}'], cwd=str(stage)),
            dict(name='native-source-clean', argv=[git, '-C', str(source), 'status', '--porcelain=v1',
            '--untracked-files=all'], cwd=str(stage))]
    for index, row in enumerate(NATIVE['patches']):
        patch = str(stage / 'native-patches' / row['name'])
        rows.extend((dict(name='native-patch-' + str(index) + '-check',
            argv=[git, '-C', str(source), 'apply', '--recount', '--check', patch], cwd=str(stage)),
            dict(name='native-patch-' + str(index) + '-apply',
            argv=[git, '-C', str(source), 'apply', '--recount', patch], cwd=str(stage))))
    for kind in ('source-policy-evaluation', 'source-generator-restore', 'source-generator-header'):
        cwd = str(root if kind == 'source-policy-evaluation' else source)
        task = str(stage / 'packages/microcom.codegenerator.msbuild' / NATIVE['microComVersion'] /
                   'tools/netstandard2.0/MicroCom.CodeGenerator.MSBuild.dll') if kind == 'source-generator-header' else None
        rows.extend((dict(name=kind + '-sdk-version', argv=[tools['dotnet'], '--version'], cwd=cwd),
                     dict(name=kind, argv=phase.source_operation_arguments(kind, bindings, task), cwd=cwd)))
    rows.extend((dict(name='native-xcode-build', argv=[tools['xcodebuild'], '-project',
        str(source / NATIVE['xcodeProject']), '-scheme', 'Avalonia.Native.OSX', '-configuration', 'Release',
        '-derivedDataPath', str(stage / 'DerivedData'), 'ONLY_ACTIVE_ARCH=NO',
        'CLANG_CXX_LANGUAGE_STANDARD=c++17',
        'MACOSX_DEPLOYMENT_TARGET=' + policy['native']['macosDeploymentTarget'], 'build'], cwd=str(source)),
        dict(name='native-private-sign', argv=[tools['codesign'], '--force', '--sign', '-',
        str(private_artifact)], cwd=str(source))))
    return rows

def current_expected_paths(stage, state):
    source = Path(state['bindings']['source'])
    package = stage / 'packages/microcom.codegenerator.msbuild' / NATIVE['microComVersion']
    # NuGet's exact admitted source AddMSBuildAssets selects buildTransitive
    # first and suppresses the same build filenames. No restore/DTO-derived path.
    imports = [package / NATIVE['microComBuildFolder'] / ('MicroCom.CodeGenerator.MSBuild.' + suffix)
               for suffix in ('props', 'targets')]
    generator = bootstrap.source_inventory(package, limit=256, maximum=33554432, total=134217728)
    project = Path(state['bindings']['project']).name
    return dict(canonicalInputs=[Path(v['path']) for v in state['canonical']],
                sourceOriginals=[stage / 'originals/global.json'],
                selectedSourceInputs=[source / name for name in sorted(NATIVE['sourceHashes']) if name != 'global.json'] +
                    [source / 'global.json'],
                sdkDeclarations=[Path(v['path']) for v in state['sdk']],
                configuration=[stage / 'cli-home/.nuget/NuGet/NuGet.Config', stage / 'xdg-data/NuGet/Migrations/1'],
                sdkPackageSource=[Path(v['path']) for v in state['package']],
                sdkPackageCopy=[stage / 'packages/microsoft.build.notargets' / NATIVE['noTargetsVersion'] /
                    Path(v['path']).relative_to(Path(state['bindings']['noTargetsPackageSource'])) for v in state['package']],
                generatorPackageInputs=[Path(v['path']) for v in generator],
                generatedImports=[stage / 'obj' / (project + '.nuget.g.props'),
                    stage / 'obj' / (project + '.nuget.g.targets'), stage / 'obj/project.assets.json', *imports],
                generatedHeader=[Path(state['bindings']['headerOutput'])], productInputs=product_paths(stage))

def validate(artifact, rid, policy, captured):
    owner.require(rid in ('osx-arm64', 'osx-x64'), 'Use one supported native macOS RID')
    _source, current_artifact, receipt = paths_for(Path(policy['workBase']), policy)
    owner.require(artifact.is_absolute() and artifact == current_artifact,
                  'The native source receipt applies only to its exact current original artifact')
    captured_receipt = bootstrap.bounded_capture(receipt, 65536)
    # Untrusted locator only. All receipt/ledger/journal protocol, identities,
    # ordering and successful settlement are admitted solely by canonical Shared.
    locator = json.loads(captured_receipt['body'], object_pairs_hook=phase.unique_object)
    journal = Path(locator.get('executionJournal', '') if isinstance(locator, dict) else '')
    stage = journal.parent
    work = bootstrap.local_root(Path(policy['workBase']))
    owner.require(journal.name == 'execution.actual.json' and stage.parent == work and
                  re.fullmatch(r'tapal-native-' + re.escape(policy['avaloniaVersion']) + r'-[0-9a-f]{32}', stage.name),
                  'The native custody locator is outside the current owned stage binding')
    bootstrap.local_root(stage)
    tools = tool_bindings()
    bindings = source_bindings(stage, policy, tools)
    state = bootstrap.source_sdk_preflight(bindings, os.environ)
    expected = current_expected_paths(stage, state)
    rows = child_bindings(stage, policy, tools, bindings)
    admitted = bootstrap.admit_native_source_receipt(captured_receipt['body'], policy, artifact, stage, expected, rows)
    bootstrap.check_captures(captured + [captured_receipt], bounded=True)
    print('Current native source custody admitted; runtime capability remains unverified.')

def produce(policy, captured):
    work = Path(policy['workBase'])
    stage = work / ('tapal-native-' + policy['avaloniaVersion'] + '-' + uuid.uuid4().hex)
    tools = tool_bindings()
    bindings = source_bindings(stage, policy, tools)
    # Unmodified inherited environment and ordinary complete NoTargets source
    # are admitted before any stage, output directory, lease, clone or SDK call.
    state = bootstrap.source_sdk_preflight(bindings, os.environ)
    bootstrap.check_captures(captured, bounded=True)
    source, artifact, receipt = paths_for(stage, policy)
    bootstrap.generated_directory(work)
    owner.require(not os.path.lexists(stage), 'The fresh native source stage already exists')
    stage.mkdir(mode=0o700)
    bootstrap.generated_directory(stage / 'logs')
    journal = {'schema': 'tapal.native-source-operation.v1', 'children': []}
    commands = owner.Commands(stage, journal, dict(state['environment']))
    rows = child_bindings(stage, policy, tools, bindings)
    with commands.operation() as lifetime:
        bootstrap.generated_directory(artifact.parent)
        lifetime['lease'] = owner.acquire_directory_lock(artifact.parent / '.tapal-native-source.lock')
        commands.check_cancelled()
        product = [bootstrap.bounded_capture(path, 1048576) for path in
                   ([root / name for name in HOST_NAMES] + [framework / name for name in SHARED_NAMES])]
        bootstrap.generated_directory(stage / 'native-patches')
        for row in NATIVE['patches']:
            value = next(value for value in product if value['path'] == str(patch_source_path(row)))
            product.append(bootstrap.fresh_write(stage / 'native-patches' / row['name'], value['body']))
        for row in rows[:4]:
            bootstrap.check_captures(captured + product, bounded=True)
            commands.run(row['name'], row['argv'], Path(row['cwd']))
        for name, expected in (('native-source-commit', NATIVE['commit']), ('native-source-tree', NATIVE['tree'])):
            owner.require(bootstrap.bounded_capture(stage / 'logs' / (name + '.stdout.txt'), 1024)['body'].decode().strip() == expected,
                          'The native source commit/tree differs from the exact table')
        owner.require(bootstrap.bounded_capture(stage / 'logs/native-source-clean.stdout.txt', 65536)['body'] == b'',
                      'The new exact native checkout is not clean')
        bootstrap.generated_directory(stage / 'native-originals')
        for index, row in enumerate(NATIVE['patches']):
            if row.get('owner', 'app') == 'framework':
                originals = [source / name for name in row['newSources']]
                owner.require(all(not os.path.lexists(path) for path in originals),
                              'Shared native source already exists before its original one-time patch')
                original_body = bootstrap.bounded_json_bytes({'newSourceAbsence': [str(path) for path in originals]})
            else:
                original = bootstrap.bounded_capture(source / row['source'], 1048576)
                owner.require(original['sha256'] == row['originalSha256'], 'The native original source differs from its exact patch input')
                original_body = original['body']
            product.append(bootstrap.fresh_write(stage / 'native-originals' / str(index), original_body))
        for row in rows[4:4 + 2 * len(NATIVE['patches'])]:
            bootstrap.check_captures(captured + product, bounded=True)
            commands.run(row['name'], row['argv'], Path(row['cwd']))
        native_app = bootstrap.bounded_capture(source / 'native/Avalonia.Native/src/OSX/app.mm', 1048576)
        owner.require(native_app['body'].count(b'#include "InnvtNativeSurfaceAbi.mm"') == 1 and
                      b'AvnInstallApplicationAccessibilityBridge' not in native_app['body'],
                      'The generic native surface must be included exactly once without the migrated installer')
        for kind in ('source-policy-evaluation', 'source-generator-restore', 'source-generator-header'):
            bootstrap.check_captures(captured + product, bounded=True)
            bootstrap.run_source_sdk_operation(commands, kind, state)
        current_sources = captured + product + [value for values in state['prepared'].values() for value in values] + \
            [value for values in state['restored'].values() for value in values]
        bootstrap.check_captures(current_sources, bounded=True)
        build = rows[-2]
        commands.run(build['name'], build['argv'], Path(build['cwd']))
        commands.check_cancelled()
        built = bootstrap.bounded_capture(stage / NATIVE['xcodeProduct'], 67108864)
        private_artifact = artifact.with_name(artifact.name + '.' + stage.name)
        bootstrap.fresh_write(private_artifact, built['body'], mode=0o755)
        sign = rows[-1]
        bootstrap.check_captures(current_sources, bounded=True)
        commands.run(sign['name'], sign['argv'], Path(sign['cwd']))
        signed = bootstrap.bounded_capture(private_artifact, 67108864)
        groups = dict(canonicalInputs=state['canonical'], sdkPackageSource=state['package'],
                      productInputs=product, **state['prepared'], **state['restored'])
        bootstrap.check_captures(captured, bounded=True)
        bootstrap.publish_native_source_pair(commands, signed, policy, groups, artifact, receipt)
    print('Created current patched Avalonia Native source-custody artifact: ' + str(artifact))

try:
    owner.require(operands in ([], ['--print-source-policy'], ['--print-source-policy', 'defaultDylib'],
                  ['--print-source-policy', 'requiredExports']) or
                  (len(operands) == 3 and operands[0] == '--validate-artifact'),
                  'Usage: build-patched-avalonia-native.sh [--print-source-policy [defaultDylib|requiredExports] | --validate-artifact <absolute-current-dylib> <osx-arm64|osx-x64>]')
    policy, captured = current_policy()
    if operands[:1] == ['--print-source-policy']:
        if operands[1:] == ['defaultDylib']:
            print(paths_for(Path(policy['workBase']), policy)[1])
        elif operands[1:] == ['requiredExports']:
            print('\n'.join(NATIVE['requiredExports']))
        else:
            sys.stdout.buffer.write(bootstrap.bounded_json_bytes(policy) + b'\n')
    elif operands:
        validate(Path(operands[1]), operands[2], policy, captured)
    else:
        produce(policy, captured)
except Exception as error:
    print('Tapal native source: ' + str(error), file=sys.stderr)
    raise SystemExit(2)
TAPAL_NATIVE_SOURCE_PY
