# Migration 0124 Specification — `PickerStream` Local Import Provenance

## Purpose

Track picked `.mbox`, `.mbx`, `.eml`, `.vcf`, and `.vcard` imports (Requirements `L2198`–`L2200`) with explicit `PickerStream` provenance when macOS, iOS, or desktop file pickers grant a one-shot stream handle rather than a durable filesystem path.

## Invariants

1. **Additive Migration Boundary (Catalog 123 Preserved Here):** Current shipped SQLite storage remains on `SqliteSchema.CurrentVersion = 123` until the Build Slot migration run validates `0124_picker_stream_provenance` alongside `StopRetentionAndVcardOriginFormat` and `ProfileExportP2bWorker`.
2. **Null Private Path for Picker Streams:** `LocalImportOriginKind.PickerStream` records MUST keep `PrivateAbsolutePath == null` so non-durable or sandbox-scoped picker handles are never reopened later by path, nor leaked into routine diagnostics.
3. **Filesystem Path Custody:** `LocalImportOriginKind.TypedLocalPath` preserves a rooted path (`PrivateAbsolutePath` non-null) subject to existing symlink-free regular-file admission.
4. **Content-Bound Verification:** Every admitted provenance record carries:
   - Lowercase GUID-N `SourceId` (`32` hex characters)
   - `64`-character lowercase hex SHA-256 `ContentSha256Hex` computed over the read stream octets
   - Sanitized, traversal-free single-segment `DisplayFileName` (`<= 255` chars, no `/` or `\`, no `..`)
   - Bounded `ByteLength` (`1 <= ByteLength <= 268_435_456` / `256 MiB`, or `16_777_216` / `16 MiB` for `.vcf`/`.vcard`)
5. **No Implicit Deletion or Re-Read Authority:** Recording `PickerStream` provenance does not authorize modifying, deleting, or re-reading the originating file or cloud provider copy.

## Domain Contract

- Type: `Tapal.Core.Domain.LocalImportPickerStreamProvenance`
- Validator: `Tapal.Core.Domain.LocalImportPickerStreamProvenanceValidator` (`TargetMigrationVersion = 124`)
- File: `src/Tapal.Domain/Domain/LocalImportPickerStreamProvenance.cs`
- Unit Tests: `tests/unit/Tapal.UnitTests/LocalImportPickerStreamProvenanceTests.cs`
