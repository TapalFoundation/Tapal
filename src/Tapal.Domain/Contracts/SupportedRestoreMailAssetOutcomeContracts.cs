// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Contracts;

// Closed local MailV1 observations. These values never issue a transaction,
// file owner, account lifetime, replay, deletion, capture or selection right.
public enum SupportedRestoreMailAssetMainFact { Unobserved = 0, CommitReturned = 1, RollbackReturned = 2 }
public enum SupportedRestoreMailAssetAcknowledgement { Unknown = 0, Acknowledged = 1 }
public enum SupportedRestoreMailAssetTargetKind { Account = 1, Folder = 2, Message = 3 }
public enum SupportedRestoreMailAssetCellKind { Null = 0, Text = 1, Integer = 2 }
public enum SupportedRestoreMailAssetNativeObservationKind { PosixStat = 0, WindowsNtfsFileId = 1 }
// Historical comparison data only. It does not carry a HANDLE, SID or owner/ACL authority.
public readonly record struct SupportedRestoreMailAssetWindowsObservation(ulong VolumeSerialNumber,
    ulong FileIdLow, ulong FileIdHigh, long PhysicalLength, uint Attributes, uint Links);
public sealed record SupportedRestoreMailAssetOutcomeBinding(string InstallationId, string ProfileId,
    string CreationAttemptId, string TargetEpoch, string MainAttemptId, string FenceSha256,
    string SourceEpoch, string ManifestSha256, int SourceCatalog, int ManifestItems,
    long ExpectedMappings, int QuarantineItems, int Records, string KeyConfiguration,
    int MaximumIntentBytes, int MaximumMainImageBytes)
{
    public SupportedRestoreMailAssetNativeObservationKind NativeObservationKind { get; init; }
}
public sealed record SupportedRestoreMailAssetRecord(int Index, int ManifestOrdinal, string ItemId,
    uint PayloadGroup, string OperationNamespace, long RecordOrdinal, int Root, int Type,
    int Disposition, int Schema, long PlaintextLength, string PlaintextSha256,
    string PublicationToken, string StageKey, string FinalKey);
public sealed record SupportedRestoreMailAssetUse(int RecordIndex, ushort Source, uint Group,
    ushort Table, ushort KnownTable, long Page, long Row, long SourceRowId, string SourceSchema,
    int Field, ushort NamespaceOrdinal, long AliasOrdinal, string SourceAccountId,
    string SourceFolderId, string SourceMessageId, string? SourceAttachmentId,
    string TargetAccountId, string TargetFolderId, string TargetMessageId, string? TargetAttachmentId);
public sealed record SupportedRestoreMailAssetTargetRow(SupportedRestoreMailAssetTargetKind Kind,
    string Id, string? ParentId, int Parts, int Attachments);
public sealed record SupportedRestoreMailAssetIntent(SupportedRestoreMailAssetOutcomeBinding Binding,
    IReadOnlyList<SupportedRestoreMailAssetRecord> Records, IReadOnlyList<SupportedRestoreMailAssetUse> Uses,
    IReadOnlyList<SupportedRestoreMailAssetTargetRow> TargetRows);
// Live publication data is separate from the authenticated durable ACK prefix.
// Unknown native/digest flags never imply that the asset is absent. Read-only
// observations grant no writer, key, lifetime, replay or physical close right.
public interface ISupportedRestoreMailAssetLivePublicationObservation
{
    SupportedRestoreMailAssetOutcomeBinding Binding { get; }
    SupportedRestoreMailAssetRecord Record { get; }
    bool KnownPublished { get; }
    bool NativeObservationKnown { get; }
    bool NativeObservationDigestKnown { get; }
    IReadOnlyList<byte> NativeObservation { get; }
    IReadOnlyList<byte> NativeObservationDigest { get; }
}
public sealed record SupportedRestoreMailAssetFileAck(SupportedRestoreMailAssetOutcomeBinding Binding,
    int AcknowledgementOrdinal, int RecordIndex, string IntentSha256, string PreviousAckSha256, ulong Device, ulong Inode,
    ulong Owner, ulong Mode, ulong Volume0, ulong Volume1, string NativeObservationSha256)
{
    public SupportedRestoreMailAssetWindowsObservation? WindowsObservation { get; init; }
}
// Raw exact Main rows include actual message/attachment incarnations. Intent
// has no generation field: the original Core writer has not created one yet.
public sealed record SupportedRestoreMailAssetCell(SupportedRestoreMailAssetCellKind Kind, string? Text, long Integer);
public sealed record SupportedRestoreMailAssetMainRow(int Table, string Key,
    IReadOnlyList<SupportedRestoreMailAssetCell> Fields);
public sealed record SupportedRestoreMailAssetMainPrecommit(SupportedRestoreMailAssetOutcomeBinding Binding,
    string IntentSha256, string FinalAckSha256, IReadOnlyList<SupportedRestoreMailAssetMainRow> Rows);
public sealed record SupportedRestoreMailAssetMainTerminal(SupportedRestoreMailAssetOutcomeBinding Binding,
    SupportedRestoreMailAssetMainFact Fact, string IntentSha256, int AcknowledgedRecords,
    string FinalAckSha256, string? PrecommitSha256);
public sealed record SupportedRestoreMailAssetOutcomeObservation(
    SupportedRestoreMailAssetMainFact LiveMainFact, SupportedRestoreMailAssetAcknowledgement DurableAcknowledgement,
    SupportedRestoreMailAssetIntent? Intent, IReadOnlyList<SupportedRestoreMailAssetFileAck> FileAcks,
    SupportedRestoreMailAssetMainPrecommit? Precommit, SupportedRestoreMailAssetMainTerminal? Terminal,
    string CurrentMainState, bool PhysicalSettlementKnown)
{
    public bool RollbackUnconfirmed { get; init; }
    public bool OutcomeResourceSettlementKnown { get; init; }
    public IReadOnlyList<ISupportedRestoreMailAssetLivePublicationObservation> LiveFilePublications { get; init; } =
        Array.Empty<ISupportedRestoreMailAssetLivePublicationObservation>();
}
public sealed record SupportedRestoreMailAssetRestartRequest(string InstallationId, string ProfileId,
    string CreationAttemptId, string TargetEpoch, string MainAttemptId, int MaximumRecords,
    int MaximumIntentBytes, int MaximumMainImageBytes, long MaximumOwnedMemoryBytes,
    long MaximumStagingBytes, int MaximumOpenDescriptors);
