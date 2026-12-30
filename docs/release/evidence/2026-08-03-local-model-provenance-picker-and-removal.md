# Local Model Provenance, Picker, Verification, And Removal

Date: 2026-08-03

## Scope

This evidence covers the CP-019 local-model lifecycle foundation in the exact
self-contained macOS `osx-arm64` package. It verifies system-picker import,
streaming content fingerprinting, protected registry persistence, changed-file
detection, explicit reverification, reference removal without deleting the
user's model file, restart recovery, keyboard access, and calm empty/error
states.

The human run used a 126-byte synthetic `.gguf` fixture. It is intentionally not
a functional language model. This checkpoint therefore does **not** claim local
inference, model compatibility, generated mail intelligence, model download,
or cross-platform runtime certification.

## Runtime Research And Boundary

Two maintained runtime families were reviewed as implementation candidates:

- [llama.cpp](https://github.com/ggml-org/llama.cpp) runs GGUF models locally,
  treats Apple silicon as a first-class target, publishes an XCFramework for
  iOS and macOS, and documents broad CPU/GPU backends.
- [ONNX Runtime C#](https://onnxruntime.ai/docs/get-started/with-csharp.html)
  provides .NET bindings for ONNX inference on Windows, Linux, and macOS.
  [ONNX Runtime compatibility](https://onnxruntime.ai/docs/reference/compatibility.html)
  also documents Android and iOS targets, while
  [ONNX Runtime GenAI source builds](https://onnxruntime.ai/docs/genai/howto/build-from-source.html)
  document desktop and Android build paths.

Tapal does not select or bundle either runtime in this checkpoint. A file
extension alone is not proof that a model is structurally valid, compatible
with a particular runtime, safely licensed, or executable within Tapal's memory
budget. The UI consequently says **Verified reference**, never **Installed** or
**Ready to run**.

## Behavior Implemented

- Replaced the visible raw-path entry field with the native Avalonia system
  file picker.
- Accepts existing model artifacts with the currently declared extensions:
  `.gguf`, `.onnx`, `.safetensors`, `.bin`, `.pt`, `.pth`, and `.model`.
- Streams SHA-256 calculation rather than loading an entire model into managed
  memory.
- Persists schema-2 provenance: normalized path, format, byte size, last-write
  time, SHA-256, and verification time in the authenticated OS-keyed registry.
- Migrates legacy schema-1 path references by verifying the file before
  publishing the entry.
- Detects missing, empty, unsupported, symlinked, and changed-since-verification
  files without treating them as usable models.
- Bounds recursive folder discovery by depth, result count, inaccessible paths,
  and reparse-point rejection.
- Supports cancellation during fingerprinting and rejects registry growth past
  1,024 entries rather than silently discarding references.
- Keeps full local paths out of the model card and audit log. The UI presents
  display name, format, source type, size, memory estimate, hash prefix, and
  verification time.
- Provides **Verify** and **Forget** actions. Forget removes only Tapal's
  protected reference and explicitly states that the model file was not
  deleted.
- Keeps all suggestion/application actions behind existing approval boundaries;
  registering a model cannot send, move, delete, label, or otherwise mutate
  mail.

## Defects Found And Fixed During Human Testing

The packaged UI initially exposed two defects that automated service tests did
not reveal:

1. A successful picker import displayed the verified card but left the Status
   Bar on the earlier refresh message. Import now publishes **Local model
   verified** after the refreshed collection is visible.
2. Keyboard traversal skipped the model card's Verify and Forget commands.
   Their explicit tab order now follows Choose Model File and Refresh, then
   continues into Assistant search and workflow controls.

The subsequent full UI run also exposed an aggregate-load race in Cleaning
Assistant tests: opening Cleanup had already started a scan, while immediate
Refresh returned before the shared scan published results. Refresh now
coalesces with and awaits the active scan, retains single-scan behavior, and
records the requested scan after successful completion.

## Automated Verification

| Gate | Result |
| --- | --- |
| Local-model picker/lifecycle/tamper/cancellation UI tests | 3 passed |
| AI unit tests | 23 passed |
| Full unit suite | 170 passed |
| Previously failing Cleaning Assistant/tamper aggregate scenarios | 15 passed |
| Full UI suite after Cleaning Assistant completion-boundary fix | 317 passed, 0 failed, 0 skipped |
| Release UI build | Passed with 0 warnings and 0 errors |
| Self-contained `osx-arm64` package with local DMG skip | Passed |
| Shipping assembly policy | Passed |
| Strict deep local signature | Valid on disk and satisfies its designated requirement |
| Packaged Assistant-to-Mail resource/AX smoke | Passed |

## Human-Style Packaged macOS Verification

Computer Use operated the exact package with an isolated `TAPAL_HOME` and
verified:

1. Opened Assistant through the right workspace rail.
2. Reached **Choose Model File** by keyboard and opened the native system file
   picker.
3. Selected the synthetic `.gguf` fixture and received a verified model card
   with hash prefix and verification date.
4. Restarted the package and confirmed that the protected reference persisted.
5. Reached Verify and Forget in keyboard order after the tab-order correction.
6. Forgot the reference and received the empty state plus Status Bar
   confirmation that Tapal did not delete the model file.
7. Confirmed the original fixture still existed, then added it again through
   the final package and observed **Local model verified**.

Visual evidence:

- `images/native-mobile-2026-08-02/41-macos-assistant-model-verified.jpg`
- `images/native-mobile-2026-08-02/42-macos-assistant-model-forgotten.jpg`

No personal mailbox, account credential, cloud model, network model service, or
real message content was used.

## Artifact Identity

- Managed UI assembly SHA-256:
  `0b5a775fa4c62e52753a78acf2b93a83b1652352ac9f676d78fe185c79e3396f`
- Patched Avalonia Native SHA-256:
  `c494c089c7f1f93c4d710cc1a9dd8fe266cd51de4fb328ca7d9a9a0c9700ef67`

The packaged smoke exposed one `1440x900` layer-zero Tapal window and one native
`AXWindow`. After forced full collection it used 331,152,344 of 536,870,912
allowed managed bytes and 553,304,064 of 943,718,400 allowed working-set bytes.

## Remaining Boundary

CP-019 remains `Partial`. Before Tapal may claim working local intelligence, it
still needs a signed and licensed model catalogue/download flow, source and
version provenance, resumable installation, structural runtime validation,
runtime/model compatibility checks, update/rollback/removal, one certified
inference runtime on every supported platform, enforced memory/CPU/thermal and
battery budgets, generated-result source/confidence review, AI-off equivalence,
and no-mutation evidence across all Assistant workflows. Complete packaged
VoiceOver and all-platform human certification also remain open.
