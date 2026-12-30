// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Contracts;

// Source witnesses are inert data. Only the exact original input session may
// lend these models to its configured, genuinely distinct target receiver.
public sealed record SupportedRestoreComposerCarrier(int MainManifestOrdinal, int MainFactOrdinal,
    string MainItemId, string MainPlaintextSha256, int ArchiveManifestOrdinal, int ArchiveFactOrdinal,
    string ArchiveItemId, string ArchivePlaintextSha256, ushort SourceId, long ReceiverBytes)
{
    // Main-only legacy input uses exact -1/-1/empty/empty archive sentinels.
    // The genuine original input issuer validates this shape; this fact is not
    // a target writer or permission to omit a wire6 preserved-input archive.
    public bool HasPreservedInput => ArchiveManifestOrdinal >= 0;
}

public enum SupportedRestoreComposerPublicationState
{ NotAttempted, MainGuardUnknown, MainGuardVerified, ArchiveUnknown, ArchiveVerified, Completed }
public sealed record SupportedRestoreComposerPublicationObservation(SupportedRestoreComposerCarrier Carrier,
    SupportedRestoreComposerPublicationState State, string ArchiveRecordIdentity, string PairSha256)
{
    // Managed archives have their own digest meaning; the positional legacy
    // PairSha256 remains a real TPCP0001 pair digest and is never relabeled.
    public string ArchivePayloadSha256 { get; init; } = string.Empty;
    // Archive fields are empty for a genuine main-only legacy carrier. They
    // never stand in for a missing required main6 archive or its acknowledgement.
    public bool WholeRestorePrepared => false;
    public bool TargetSelected => false;
}

public interface ISupportedRestoreComposerTarget : IAsyncDisposable
{
    SupportedRestoreComposerPublicationObservation? ActualPublication { get; }
    Task? ActualPhysicalSettlement { get; }
    Task ImportOnceAsync(SupportedRestoreComposerCarrier carrier,
        Func<Func<ProfileTransferQueuedArchiveEntry, CancellationToken, Task>,
            Func<ProfileTransferDocumentArchiveEntry, CancellationToken, Task>, CancellationToken, Task> consumeOriginal,
        CancellationToken cancellationToken);
}
