namespace Tapal.Core.Contracts;

// Archive syntax only. These values never authorize a source read or target effect.
public enum ProfileTransferAssetRootKind : byte { ManagedMailboxBlob = 1, ContactPhotoCache = 2, HistoricalRecovery = 5, MailOutcomeHistory = 6 }
public enum ProfileTransferAssetType : byte
{
    Attachment = 1, RawMime = 2, GenericContent = 3, PublicationOrHistoricalBlob = 4,
    PhotoImage = 16, AuthenticatedPhotoSidecar = 17, RemovalOrHistoricalPhoto = 18,
    RecoveryDatabase = 48, RecoveryWal = 49, RecoveryShm = 50, HistoricalBlob = 51, RecoveryMetadata = 52, MailOutcomeHistory = 64, MailOutcomeBodyCoverage = 65
}
public enum ProfileTransferAssetReferenceDisposition : byte { Current = 1, Historical = 2, CurrentAndHistorical = 3, Unreferenced = 4 }
public sealed record ProfileTransferAssetPackHeader(string ArchiveOperationNamespace, ProfileTransferAssetRootKind Root);
public sealed record ProfileTransferAssetRecordHeader(long RecordOrdinal, ProfileTransferAssetType Type,
    ProfileTransferAssetReferenceDisposition ReferenceDisposition, int PortableContentSchemaVersion);
public sealed record ProfileTransferAssetRecordTerminal(long RecordOrdinal, long ActualPlaintextLength,
    long ActualContentChunkCount, string PlaintextSha256);
public sealed record ProfileTransferAssetPackTerminal(long RecordCount, long TotalPlaintextLength,
    long TotalContentChunkCount, long CompleteEncodedPackLength);
public sealed record ProfileTransferAssetRecordReference(string PackItemId, string ArchiveOperationNamespace,
    ProfileTransferAssetRootKind Root, long RecordOrdinal, ProfileTransferAssetType Type);
public sealed record ProfileTransferAssetPackSummary(ProfileTransferAssetPackHeader Header, ProfileTransferAssetPackTerminal Terminal);
public sealed record ProfileTransferAssetRecordSummary(ProfileTransferAssetRecordHeader Header, ProfileTransferAssetRecordTerminal Terminal);
