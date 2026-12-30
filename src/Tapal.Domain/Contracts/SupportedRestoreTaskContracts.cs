using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

// Copied content and separate observed Task commit only. These objects issue no
// source lifetime, target selection, cross-store completion or replay rights.
public enum SupportedRestoreTaskCommitState { NotAttempted, Unknown, Committed }
public enum SupportedRestoreTaskSourceLifetime { Unavailable }
public enum SupportedRestoreTaskOutcomeRole { Intent = 1, Precommit = 2, Acknowledgement = 3 }
public enum SupportedRestoreTaskDurableAcknowledgement { Unknown, Acknowledged }
public enum SupportedRestoreTaskCurrentContent { Unavailable, Changed, Exact }
// Opaque actual operation borrowing only. The original Data issuer validates
// its private implementation; constructing this DTO supplies no authority.
public sealed record SupportedRestoreTaskOutcomeBorrow(object OriginalOperation);
public sealed record SupportedRestoreTaskOutcomeBinding(string InstallationId, string ProfileId,
    string CreationAttemptId, string TargetEpoch, string MainAttemptId, string FenceSha256,
    string SourceEpoch, string ManifestSha256, int ManifestItems, long ExpectedMappings,
    int QuarantineItems, SupportedRestoreTaskCarrier Carrier);
public sealed record SupportedRestoreTaskOutcomeMap(SupportedRestoreTaskCorrespondence Correspondence,
    string PhysicalContentSha256);
public sealed record SupportedRestoreTaskOutcomeRecord(SupportedRestoreTaskOutcomeRole Role,
    SupportedRestoreTaskOutcomeBinding Binding, string TaskNamespace, long BaselineCounter,
    long FinalCounter, IReadOnlyList<SupportedRestoreTaskOutcomeMap> Maps, string? PrecommitSha256)
{
    public IReadOnlyList<SupportedRestoreTaskListOutcomeMap> ListMaps { get; init; } = Array.Empty<SupportedRestoreTaskListOutcomeMap>();
}
public sealed record SupportedRestoreTaskDurableObservation(SupportedRestoreTaskDurableAcknowledgement Acknowledgement,
    SupportedRestoreTaskOutcomeRecord? Intent, SupportedRestoreTaskOutcomeRecord? Precommit,
    SupportedRestoreTaskOutcomeRecord? Acknowledged, string? Fault);
public sealed record SupportedRestoreTaskRestartRequest(string InstallationId, string ProfileId,
    string CreationAttemptId, string TargetEpoch, string MainAttemptId, long MaximumOwnedMemoryBytes,
    long MaximumStagingBytes, int MaximumOpenDescriptors,
    // Historical parameter name: bounds all task and named-list content rows together.
    int MaximumTaskRows, int MaximumManifestItems);
public sealed record SupportedRestoreTaskRestartObservation(SupportedRestoreTaskDurableObservation Task,
    SupportedRestoreTaskCurrentContent CurrentContent, string MainState,
    bool FreshObserverPhysicalSettlementKnown)
{
    public bool WholeRestorePrepared => false;
    public bool TargetSelected => false;
    public bool CanReplay => false;
}

public sealed record SupportedRestoreTaskCarrier(int ManifestOrdinal, ushort SourceId,
    uint RowsGroup, uint MetadataGroup, string ItemId, string PlaintextSha256,
    long TaskRows, long ReceiverBytes)
{
    public long ListRows { get; init; }
    public long ContentRows => checked(TaskRows + ListRows);
}
public sealed record SupportedRestoreTaskCorrespondence(long SourcePage, long SourceRow,
    long? SourceRowId, string OriginalId, LocalTaskReference Target,
    SupportedRestoreTaskSourceLifetime SourceLifetime);
public sealed record SupportedRestoreTaskListCorrespondence(long SourcePage, long SourceRow,
    long? SourceRowId, string OriginalId, string TargetId, string TargetStoreIncarnationId, long TargetRevision);
public sealed record SupportedRestoreTaskListOutcomeMap(SupportedRestoreTaskListCorrespondence Correspondence,
    string PhysicalContentSha256);
public sealed record SupportedRestoreTaskCommitObservation(SupportedRestoreTaskCarrier Carrier,
    SupportedRestoreTaskCommitState CommitState,
    IReadOnlyList<SupportedRestoreTaskCorrespondence> Correspondence)
{
    public bool WholeRestorePrepared => false;
    public bool TargetSelected => false;
    public bool HasRestartableDurableOutcome => false;
    public IReadOnlyList<SupportedRestoreTaskListCorrespondence> ListCorrespondence { get; init; } = Array.Empty<SupportedRestoreTaskListCorrespondence>();
}

// The trusted existing composition supplies this actual target. Parsed carrier
// data does not implement this contract or recreate its private original owner.
public interface ISupportedRestoreLocalTaskTarget : IAsyncDisposable
{
    SupportedRestoreTaskCommitObservation? ActualCommitObservation { get; }
    SupportedRestoreTaskDurableObservation? ActualDurableOutcome { get; }
    Task? ActualPhysicalSettlement { get; }
    SupportedRestoreFileEffectObservation PhysicalUncertainty { get; }
    Task ImportOnceAsync(SupportedRestoreTaskCarrier carrier, SupportedRestoreTaskOutcomeBorrow originalOutcome,
        Func<Func<ProfileTransferTaskSqlRow, CancellationToken, Task>, CancellationToken, Task> consumeOriginalRows,
        CancellationToken cancellationToken);
}
