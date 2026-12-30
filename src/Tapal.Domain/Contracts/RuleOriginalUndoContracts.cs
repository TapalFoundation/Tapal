using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>Exact historical source and current route data. No decoded value is a live Undo issuer.</summary>
public sealed record RuleOriginalUndoMovePlan(
    int OriginalGroupOrdinal, string AccountId, string MessageId,
    string MessageLocalIncarnationToken, string ExpectedCommittedPlacementGeneration,
    MailFolder CurrentFolder, MailFolder RestoreFolder, MailProviderKind ProviderKind,
    RemoteMessageLocation? ConfirmedProviderLocation, QueueCreationIdentity? CreationIdentity);

/// <summary>
/// One explicit user Undo of all moves from the same original. Non-move rule effects
/// remain unchanged. UndoId is captured once before admission/await; ambiguity never
/// grants a replacement ID or replay. Every original move-bearing group must appear
/// in original order. The store compares the actual original whole receipt itself.
/// </summary>
public sealed record RuleOriginalUndoRequest(
    string UndoId, RuleOriginalExecutionObservationRequest SourceOriginal,
    RuleOriginalRosterIdentity SourceRosterIdentity, string SourceReceiptSha256,
    IReadOnlyList<RuleOriginalUndoMovePlan> Moves, string? ReviewedPreviousHeldUndoId = null);

/// <summary>Data-only preflight of the whole historical source under the current account admission.</summary>
public sealed record RuleOriginalUndoSourceRequest(string UndoId,
    RuleOriginalExecutionObservationRequest SourceOriginal, RuleOriginalRosterIdentity SourceRosterIdentity,
    string SourceReceiptSha256, string? ReviewedPreviousHeldUndoId = null);

public sealed record RuleOriginalUndoPreparation(RuleOriginalEncodedUndo? OriginalUndo, string? HeldReason)
{
    public bool CompleteCurrentRoutes => OriginalUndo is not null && HeldReason is null;
}

public sealed class RuleOriginalEncodedUndo
{
    private readonly byte[] bytes;
    internal RuleOriginalEncodedUndo(RuleOriginalUndoRequest frozen, byte[] owned, string hash)
    { Request = frozen; bytes = owned; Bytes = Array.AsReadOnly(bytes); Sha256 = hash; }
    public const int FormatVersion = 3;
    public RuleOriginalUndoRequest Request { get; }
    public IReadOnlyList<byte> Bytes { get; }
    public string Sha256 { get; }
    public int MoveGroupCount => Request.Moves.Count;
    public byte[] CopyBytes() => (byte[])bytes.Clone();
}

public enum RuleOriginalUndoDisposition { AcknowledgedLocal, HeldAfterReservation }

/// <summary>Actual single local restore/queue commit, never provider delivery proof.</summary>
public sealed record RuleOriginalUndoMoveReceipt(
    int OriginalGroupOrdinal, string AccountId, string MessageId,
    string MessageLocalIncarnationToken, string AccountIncarnationId,
    string PreviousFolderId, string RestoredFolderId,
    string PreviousPlacementGeneration, string RestoredPlacementGeneration,
    string? RestoreOperationId, MessageOperationKind? RestoreOperationKind);

public sealed record RuleOriginalUndoResult(
    string UndoId, string SourceExecutionId, string DatabaseEpoch,
    long JournalHeadRevision, string UndoSha256, RuleOriginalUndoDisposition Disposition,
    IReadOnlyList<RuleOriginalUndoMoveReceipt> Moves, string? HeldReason = null);

public sealed class RuleOriginalUndoKnownException : Exception
{
    public RuleOriginalUndoKnownException(RuleOriginalUndoResult actual, Exception firstFailure)
        : base("The original Rules move Undo has a retained local result; review required.", firstFailure)
    { ArgumentNullException.ThrowIfNull(actual); Result = actual; }
    public RuleOriginalUndoResult Result { get; }
}

/// <summary>Retained actual Data reader, already under the caller's lifecycle and connection.</summary>
public sealed record RuleOriginalUndoStoreContext(
    RuleOriginalEncodedUndo OriginalUndo, long ObservedJournalHeadRevision,
    IRetainedRuleOriginalContinuityJournalReader JournalReader);

public interface IRuleOriginalUndoContinuityIssuer : IRuleOriginalPreviewCaptureContinuityIssuer
{
    Task<RuleOriginalContinuityStoreLease> AcquireUndoAsync(
        RuleOriginalUndoStoreContext context, CancellationToken cancellationToken);
}

public sealed record RuleOriginalUndoObservationRequest(
    string UndoId, string ProfileFingerprint, string ExpectedDatabaseEpoch,
    string ExpectedUndoSha256, string SourceExecutionId, long MinimumJournalHeadRevision);

public enum RuleOriginalUndoObservationDisposition
{ Unsupported, ContinuityHeld, MissingHeld, Pending, Held, AcknowledgedLocal, CorruptOrForeign }

/// <summary>Complete actual SQL data, not native acknowledgement or restore admission.</summary>
public sealed record RuleOriginalUndoObservation(
    RuleOriginalUndoObservationDisposition Disposition, string? DatabaseEpoch,
    long? JournalHeadRevision, int? CompleteJournalRowCount,
    RuleOriginalEncodedUndo? OriginalUndo, IReadOnlyList<RuleOriginalUndoMoveReceipt>? Moves,
    string? ReceiptSha256, string? HeldReason);
