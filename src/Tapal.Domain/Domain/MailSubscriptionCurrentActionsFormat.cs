// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Root-selected closed successor syntax, not live admission. The
/// existing121 policy and all earlier wire meanings remain separate owners.</summary>
public static class MailSubscriptionCurrentActionsFormat
{
    public const int SourceCatalog = 122;
    public const string MigrationId = "0122_mail_subscription_current_actions";
    public const int IntentSchema = 5, HistorySchema = 6, StateWitnessVersion = 1;
    public const int LegacyMoveRowActionFormat = 1, RowActionFormat = 2;
    public const int Capture = 110, CaptureMailHistory = 111, CaptureMailBodyHistory = 112;
    public const int RulesSource = 6, RulesArchive = 6, SqlTable = 13,
        QueuedSql = 13, LogicalSection = 8, PhotoScope = 14;
    public const int MaximumRows = MailCleaningCohortStorageFormat.MaximumChildRows;
    public const int ReadOperationIdCharacters = 41;

    public static string CreateReviewFingerprint(MailSubscriptionCurrentActions actions,OriginalMailingListCleaningScope scope,
        string epoch,long ordinal,OriginalMailingListCleaningRow row,OriginalCleaningProtectionHeaderObservation? headers,bool published)
    {
        var original=MailCleaningCohortStorageFormat.CreateReviewFingerprint(scope,epoch,ordinal,row,headers,published);
        if(!HasRead(actions))return original;
        var read=row.ReadSource ?? throw new InvalidDataException("The original Read source observation is unavailable.");
        using var fingerprint=new MailCleaningCohortStorageFormat.Fingerprint("tapal:subscription-current-actions-review:v1");
        fingerprint.Text(original);fingerprint.Number((int)actions);fingerprint.Text(read.SourcePlacementGeneration);
        fingerprint.Text(read.RequestedSourceLocation.FolderProviderPath);fingerprint.Text(read.RequestedSourceLocation.ProviderMessageId);
        return fingerprint.Complete();
    }

    public static bool IsSourceCatalog(int? value) => value == SourceCatalog;
    public static bool IsCapture(int? value) => value is Capture or CaptureMailHistory or CaptureMailBodyHistory;
    public static int InheritedCapture(int value) => value switch
    {
        Capture => 14, CaptureMailHistory => 15, CaptureMailBodyHistory => 16,
        _ => throw new InvalidDataException("Unknown subscription current-action capture context.")
    };

    public static bool IsActions(MailSubscriptionCurrentActions actions) =>
        actions is MailSubscriptionCurrentActions.MarkRead or MailSubscriptionCurrentActions.Move or
            MailSubscriptionCurrentActions.MarkReadAndMove;
    public static bool HasRead(MailSubscriptionCurrentActions actions) =>
        IsActions(actions) && (actions & MailSubscriptionCurrentActions.MarkRead) != 0;
    public static bool HasMove(MailSubscriptionCurrentActions actions) =>
        IsActions(actions) && (actions & MailSubscriptionCurrentActions.Move) != 0;
    public static bool IsReadOperationId(string? value) =>
        value is { Length: ReadOperationIdCharacters } && value.StartsWith("markread-", StringComparison.Ordinal) &&
        MailCleaningCohortStorageFormat.IsCanonicalId(value[9..]);

    public static bool IsLink(MailSubscriptionCurrentActionBatchLink? value) => value is not null &&
        MailCleaningCohortStorageFormat.IsCanonicalId(value.CohortId) &&
        MailCleaningCohortStorageFormat.IsCanonicalId(value.BatchId) &&
        value.ParentRevision > 0 && value.ReviewGeneration > 0 &&
        MailCleaningCohortStorageFormat.IsHash(value.MembershipFingerprint) &&
        MailCleaningCohortStorageFormat.IsHash(value.ReviewFingerprint) && IsActions(value.Actions) &&
        value.FirstOrdinal >= 0 && value.MemberCount is > 0 and <= MaximumRows &&
        value.FirstOrdinal <= long.MaxValue - value.MemberCount &&
        (HasMove(value.Actions)
            ? OriginalCleaningDurableFormat.IsFolderReference(value.DestinationFolderId) &&
                OriginalCleaningDurableFormat.IsFolderReference(value.DestinationProviderPath) &&
                OriginalCleaningBatchPolicy.IsValidDisplayLabel(value.DestinationDisplayName, true)
            : value.DestinationFolderId is null && value.DestinationProviderPath is null &&
                value.DestinationDisplayName is null);

    public static bool IsPlan(MailSubscriptionCurrentActionPlan? value)
    {
        if (value is null || !IsLink(value.Link) || value.Scope is null ||
            !MailCleaningCohortStorageFormat.IsCanonicalId(value.SourceDatabaseEpoch) ||
            !ValidScope(value.Scope) || value.Rows is not { Count: > 0 and <= MaximumRows } ||
            value.Rows.Count > value.Link.MemberCount) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var ordinals = new HashSet<long>();
        var messages = new HashSet<string>(StringComparer.Ordinal);
        var count = value.Rows.Count;
        long previousOrdinal = -1;
        for (var at = 0; at < count; at++)
        {
            var row = value.Rows[at];
            if (row is null || row.Ordinal < value.Link.FirstOrdinal ||
                row.Ordinal >= value.Link.FirstOrdinal + value.Link.MemberCount ||
                row.Ordinal <= previousOrdinal || !ordinals.Add(row.Ordinal) || row.AccountId != value.Scope.AccountId ||
                !SourceId(row.MessageId) || !messages.Add(row.MessageId) ||
                !MailCleaningCohortStorageFormat.IsCanonicalId(row.MessageLocalIncarnationToken) ||
                !MailCleaningCohortStorageFormat.IsHash(row.ReviewFingerprint)) return false;
            previousOrdinal = row.Ordinal;
            if (HasRead(value.Link.Actions))
            {
                if (row.Read is not { } read || !IsReadOperationId(read.OperationId) || !ids.Add(read.OperationId) ||
                    !MailCleaningCohortStorageFormat.IsCanonicalId(read.SourcePlacementGeneration) ||
                    read.Request is not { Kind: MessageOperationKind.MarkRead, SourceLocation.UidValidity: null } request ||
                    request.Source is not { } source || source.AccountId != row.AccountId ||
                    source.MessageId != row.MessageId || source.MessageLocalIncarnationToken != row.MessageLocalIncarnationToken ||
                    source.AccountIncarnationId != value.Scope.ExpectedAccountIncarnationId ||
                    source.LocalAccountGeneration != value.Scope.ExpectedLocalAccountGeneration ||
                    source.ProviderKind != value.Scope.ExpectedProviderKind || request.SourceFolderId != value.Scope.SourceFolderId ||
                    !Location(request.SourceLocation) ||
                    RequiresReplay(source.ProviderKind) != (read.SelectedQueueWriterIdentity is not null) ||
                    read.SelectedQueueWriterIdentity is { } writer &&
                    (!OriginalCleaningBatchPolicy.IsValidSelectedQueueWriter(writer, row.AccountId) ||
                        writer.AccountIncarnationId != source.AccountIncarnationId || writer.ProviderKind != source.ProviderKind)) return false;
            }
            else if (row.Read is not null) return false;
            if (HasMove(value.Link.Actions))
            {
                if (row.Move is not { } move || !MailCleaningCohortStorageFormat.IsOperationId(row.MoveOperationId) ||
                    !ids.Add(row.MoveOperationId!) || move.AccountId != row.AccountId || move.MessageId != row.MessageId ||
                    move.ExactMoveScopeVersion != 2 || !OriginalCleaningBatchPolicy.IsValidMoveScope(move, fullWidth: true) ||
                    move.ExpectedLocalIncarnationToken != row.MessageLocalIncarnationToken ||
                    move.TargetFolderId != value.Link.DestinationFolderId || move.TargetProviderPath != value.Link.DestinationProviderPath ||
                    move.TargetDisplayName != value.Link.DestinationDisplayName ||
                    move.ExpectedMoveRoute!.SourceFolderId != value.Scope.SourceFolderId ||
                    !row.MoveOperationId!.StartsWith(move.OperationKind switch
                        { nameof(MessageOperationKind.Archive) => "archive-", nameof(MessageOperationKind.Delete) => "delete-", _ => "move-" }, StringComparison.Ordinal) ||
                    HasRead(value.Link.Actions) && (move.SelectedQueueWriterIdentity != row.Read!.SelectedQueueWriterIdentity ||
                        move.ExpectedMoveRoute.SourceFolderProviderPath!=row.Read.Request.SourceLocation.FolderProviderPath ||
                        move.ExpectedMoveRoute.SourceProviderMessageId!=row.Read.Request.SourceLocation.ProviderMessageId))
                    return false;
            }
            else if (row.Move is not null || row.MoveOperationId is not null) return false;
        }
        return value.Rows.Count == count;
    }

    public static MailSubscriptionCurrentActionPlan Snapshot(MailSubscriptionCurrentActionPlan value)
    {
        if (!IsPlan(value)) throw new ArgumentException("The exact subscription action plan is unavailable.", nameof(value));
        var count = value.Rows.Count;
        var rows = new MailSubscriptionCurrentActionRowIntent[count];
        for (var at = 0; at < count; at++)
        {
            var row = value.Rows[at];
            rows[at] = row with
            {
                Read = row.Read is null ? null : row.Read with { Request = row.Read.Request with { } },
                Move = row.Move is null ? null : row.Move with { }
            };
        }
        var copy = value with { Link = value.Link with { }, Scope = value.Scope with { }, Rows = Array.AsReadOnly(rows) };
        if (value.Rows.Count != count || !IsPlan(copy)) throw new ArgumentException("The subscription capture changed.", nameof(value));
        return copy;
    }

    public static bool SameLink(MailSubscriptionCurrentActionBatchLink? a, MailSubscriptionCurrentActionBatchLink? b) =>
        a is null ? b is null : b is not null && a == b;

    public static bool SamePlan(MailSubscriptionCurrentActionPlan? a, MailSubscriptionCurrentActionPlan? b) =>
        a is null ? b is null : b is not null && SameLink(a.Link, b.Link) && a.Scope == b.Scope &&
            a.SourceDatabaseEpoch == b.SourceDatabaseEpoch && a.Rows.SequenceEqual(b.Rows);
    public static bool SameReceipt(MailSubscriptionCurrentActionBatchReceipt? a, MailSubscriptionCurrentActionBatchReceipt? b) =>
        a is null ? b is null : b is not null && SameLink(a.Link, b.Link) && a.Rows.SequenceEqual(b.Rows);

    public static bool IsReceipt(MailSubscriptionCurrentActionBatchReceipt? value)
    {
        if (value is null || !IsLink(value.Link) || value.Rows is not { Count: > 0 and <= MaximumRows } ||
            value.Rows.Count > value.Link.MemberCount) return false;
        var ordinals = new HashSet<long>(); var messages = new HashSet<(string Account, string Message)>();
        var count = value.Rows.Count;
        long previousOrdinal = -1;
        string? accountId = null;
        for (var at = 0; at < count; at++)
        {
            var row = value.Rows[at];
            if (row is null || !SourceId(row.AccountId) || !SourceId(row.MessageId) ||
                row.Ordinal < value.Link.FirstOrdinal || row.Ordinal >= value.Link.FirstOrdinal + value.Link.MemberCount ||
                row.Ordinal <= previousOrdinal || !ordinals.Add(row.Ordinal) || !messages.Add((row.AccountId, row.MessageId)) ||
                accountId is not null && row.AccountId != accountId) return false;
            previousOrdinal = row.Ordinal; accountId = row.AccountId;
            if (HasRead(value.Link.Actions))
            {
                if (row.Read is not { } read || !IsReadReceipt(read) || read.OriginalWitness is { } witness &&
                    (witness.Source.AccountId != row.AccountId || witness.Source.MessageId != row.MessageId)) return false;
            }
            else if (row.Read is not null) return false;
            if (HasMove(value.Link.Actions))
            {
                if (row.Move is not { } move || move.AccountId != row.AccountId || move.MessageId != row.MessageId ||
                    move.OperationKind is not (nameof(MessageOperationKind.Move) or nameof(MessageOperationKind.Archive) or nameof(MessageOperationKind.Delete)) ||
                    !Enum.IsDefined(move.State) || move.Detail is null or {Length:>OriginalCleaningBatchPolicy.MaximumItemDetailCharacters} ||
                    !OriginalCleaningBatchPolicy.ValidReplayWitness(move, fullWidth: true) ||
                    move.State == CleaningOperationItemState.QueuedForProviderReplay &&
                        (move.QueueOperationId is null || move.OriginalReplayWitness is null)) return false;
                if (HasRead(value.Link.Actions) && readCommitted(row.Read!) &&
                    move.State is not (CleaningOperationItemState.CompletedLocalOnly or CleaningOperationItemState.QueuedForProviderReplay)) return false;
                if (HasRead(value.Link.Actions) && move.State is
                    (CleaningOperationItemState.CompletedLocalOnly or CleaningOperationItemState.QueuedForProviderReplay) &&
                    row.Read!.LocalOutcome is not (MailSubscriptionReadLocalOutcome.AlreadyRead or MailSubscriptionReadLocalOutcome.Committed)) return false;
            }
            else if (row.Move is not null) return false;
        }
        return value.Rows.Count == count;
        static bool readCommitted(MailSubscriptionReadActionReceipt read) => read.LocalOutcome == MailSubscriptionReadLocalOutcome.Committed;
    }

    public static bool IsReadReceipt(MailSubscriptionReadActionReceipt value)
    {
        if (!IsReadOperationId(value.OperationId) || !Enum.IsDefined(value.LocalOutcome) ||
            value.LocalOutcome is MailSubscriptionReadLocalOutcome.NotRequested or MailSubscriptionReadLocalOutcome.Excluded ||
            !Enum.IsDefined(value.ProviderObservation) ||
            value.LocalOutcome == MailSubscriptionReadLocalOutcome.AlreadyRead && value.ActualBeforeIsRead is not true ||
            value.LocalOutcome == MailSubscriptionReadLocalOutcome.Committed && value.ActualBeforeIsRead is not false ||
            value.PhysicalSettlementKnown && value.LocalOutcome == MailSubscriptionReadLocalOutcome.Unconfirmed ||
            value.QueueOperationId is not null && value.QueueOperationId != value.OperationId ||
            value.OriginalWitness is not null && (!IsReadWitness(value.OriginalWitness) || value.OriginalWitness.QueueOperationId != value.QueueOperationId) ||
            value.QueueOperationId is not null && value.OriginalWitness is null ||
            value.ProviderRetirementKnown && !value.ProviderTerminalKnown ||
            value.ProviderObservation == MailSubscriptionReadProviderObservation.Pending && value.QueueOperationId is null) return false;
        var positive = value.ProviderObservation is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead;
        if (positive && (value.QueueOperationId is null || !value.ProviderTerminalKnown || !Location(value.ProviderSourceLocation) ||
            value.OriginalWitness!.Writer.ProviderKind == MailProviderKind.ImapSmtp && value.ProviderSourceLocation!.UidValidity is null)) return false;
        if (value.ProviderObservation == MailSubscriptionReadProviderObservation.NotQueued &&
            (value.QueueOperationId is not null || value.ProviderTerminalKnown || value.ProviderRetirementKnown || value.ProviderSourceLocation is not null)) return false;
        return true;
    }

    public static MailSubscriptionCurrentActionBatchReceipt Snapshot(MailSubscriptionCurrentActionBatchReceipt value)
    {
        if (!IsReceipt(value)) throw new ArgumentException("The original subscription results are unavailable.", nameof(value));
        var count = value.Rows.Count;
        var rows = new MailSubscriptionCurrentActionRowReceipt[count];
        for (var at = 0; at < count; at++)
        {
            var row = value.Rows[at];
            rows[at] = row with { Read = row.Read is null ? null : row.Read with { }, Move = row.Move is null ? null : row.Move with { } };
        }
        var copy = value with { Link = value.Link with { }, Rows = Array.AsReadOnly(rows) };
        if (value.Rows.Count != count || !IsReceipt(copy)) throw new ArgumentException("The subscription result capture changed.", nameof(value));
        return copy;
    }

    public static bool IsQueueOrigin(MailSubscriptionCurrentActionQueueOrigin? value, string operationId,
        MessageOperationKind kind)
    {
        if (value is null || value.RowActionFormat != RowActionFormat || !IsActions(value.Actions) ||
            !MailCleaningCohortStorageFormat.IsCanonicalId(value.CohortId) ||
            !MailCleaningCohortStorageFormat.IsCanonicalId(value.BatchId) || value.MemberOrdinal < 0 ||
            !Enum.IsDefined(value.Leg) ||
            (HasRead(value.Actions) ? !IsReadOperationId(value.ReadOperationId) : value.ReadOperationId is not null) ||
            (HasMove(value.Actions) ? !MailCleaningCohortStorageFormat.IsOperationId(value.MoveOperationId) : value.MoveOperationId is not null))
            return false;
        return value.Leg == MailSubscriptionCurrentActionLeg.Read
            ? HasRead(value.Actions) && kind == MessageOperationKind.MarkRead && operationId == value.ReadOperationId &&
                value.RequiredReadOperationId is null
            : HasMove(value.Actions) && kind is MessageOperationKind.Move or MessageOperationKind.Archive or MessageOperationKind.Delete &&
                operationId == value.MoveOperationId && value.RequiredReadOperationId ==
                    (HasRead(value.Actions) ? value.ReadOperationId : null);
    }

    public static bool IsReadWitness(MailSubscriptionReadReplayWitness? value) => value is not null &&
        value.Version == StateWitnessVersion && IsReadOperationId(value.QueueOperationId) &&
        value.CreatedAtUtc.Offset == TimeSpan.Zero && MailCleaningCohortStorageFormat.IsHash(value.PayloadSha256) &&
        value.Writer is not null && value.Source is not null &&
        OriginalCleaningBatchPolicy.IsValidSelectedQueueWriter(value.Writer, value.Source.AccountId) &&
        value.Writer.AccountIncarnationId == value.Source.AccountIncarnationId &&
        value.Writer.ProviderKind == value.Source.ProviderKind && SourceId(value.Source.AccountId) &&
        SourceId(value.Source.MessageId) && MailCleaningCohortStorageFormat.IsCanonicalId(value.Source.MessageLocalIncarnationToken) &&
        MailCleaningCohortStorageFormat.IsCanonicalId(value.Source.LocalAccountGeneration) &&
        MailCleaningCohortStorageFormat.IsCanonicalId(value.Source.AccountIncarnationId) &&
        OriginalCleaningDurableFormat.IsFolderReference(value.SourceFolderId) && Location(value.SourceLocation) &&
        (value.Writer.ProviderKind!=MailProviderKind.ImapSmtp || value.SourceLocation.UidValidity is >0) &&
        MailCleaningCohortStorageFormat.IsCanonicalId(value.SourcePlacementGeneration) &&
        MailCleaningCohortStorageFormat.IsHash(value.ReviewFingerprint);

    // The requested clicked-state grammar stays UIDVALIDITY-null. Only the
    // original same-snapshot provider route may add its confirmed epoch; no
    // folder/UID substitution or caller-supplied equality becomes permission.
    public static bool SameRequestedReadLocation(RemoteMessageLocation requested,RemoteMessageLocation committed,
        MailProviderKind provider) => requested.FolderProviderPath==committed.FolderProviderPath &&
        requested.ProviderMessageId==committed.ProviderMessageId &&
        (provider==MailProviderKind.ImapSmtp?committed.UidValidity is >0 &&
            (requested.UidValidity is null || requested.UidValidity==committed.UidValidity):requested==committed);

    private static bool SourceId(string? value) => value is { Length: > 0 and <= MailCleaningCohortStorageFormat.SourceIdentityCharacters } &&
        value.Trim() == value && OriginalCleaningDurableFormat.IsFolderReference(value);
    private static bool Location(RemoteMessageLocation? value) => value is not null &&
        OriginalCleaningDurableFormat.IsFolderReference(value.FolderProviderPath) &&
        OriginalCleaningDurableFormat.IsFolderReference(value.ProviderMessageId) &&
        (value.UidValidity is null or > 0);
    public static bool RequiresReplay(MailProviderKind provider) => provider is
        MailProviderKind.ImapSmtp or MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph;
    private static bool ValidScope(OriginalMailingListCleaningScope value) => SourceId(value.AccountId) &&
        MailCleaningCohortStorageFormat.IsCanonicalId(value.ExpectedAccountIncarnationId) &&
        MailCleaningCohortStorageFormat.IsCanonicalId(value.ExpectedLocalAccountGeneration) &&
        Enum.IsDefined(value.ExpectedProviderKind) && OriginalCleaningDurableFormat.IsFolderReference(value.SourceFolderId) &&
        ObservedMailingListIdentity.IsSupported(value.ObservedListId);

    // ONE business-purpose modeled working policy, used by original child
    // Fits/Reserve and actual provider completion. No field grants admission.
    public const long MaximumCompletionPayloadCredit=128L*1024*1024;
    public const int CompletionFixedWorkingCredit=64*1024;
    public const int MaximumReadCompletionPayloadBytes=64*1024;
    // The original HTTP state readers use this same256KiB wire ceiling.
    // Both original authentication paths permit at most two attempts. A retry
    // may also read the Move's current state before the Read prerequisite.
    // Reserve those cumulative modeled buffers/DTOs until encompassing Close;
    // returning/zeroing a buffer is not credited as collection or native return.
    public const int MaximumRequiredReadVerificationResponseBytes=256*1024;
    public const int MaximumRequiredReadVerificationAttempts=2;
    public const int MaximumRequiredReadSourceBytes=2*16384;
    // HTTP raw buffers/negative parsing/error bookkeeping are prepaid; actual
    // DTO/constructor/property-set working is cumulatively admitted from the
    // SAME completion flight before decoding each borrowed response. The
    // finite negative IMAP reader retains its separately derived wire/prefix
    // allowance. Neither is exact CLR/native resident or injected-transport proof.
    public static long RequiredReadVerificationWorkingCredit(bool includesMoveStateRecovery,MailProviderKind provider) => checked(
        MaximumRequiredReadVerificationAttempts*(includesMoveStateRecovery ? 2 : 1)*
            ((provider==MailProviderKind.ImapSmtp?96L:8L)*(MaximumRequiredReadVerificationResponseBytes+1)+256*1024)+
        (MaximumRequiredReadVerificationAttempts+1)*(8L*MaximumRequiredReadSourceBytes+4096));
    public sealed record CompletionWorkingBound(long IntentBytes,long ReceiptBytes,
        long IntentModelWorkingBytes,long ReceiptModelWorkingBytes,long OutputWorkingBytes,
        long PhaseWorkingBytes,long TotalWorkingBytes,long RequiredFlightCredit);

    public static bool TryMeasureReadCompletionWorking(long intentBytes,long intentTokens,long receiptBytes,
        long receiptTokens,int memberCount,int payloadBytes,out CompletionWorkingBound bound)
    {
        bound=null!;
        if(intentBytes is <1 or >OriginalCleaningBatchJson.MaximumRetainedIntentBytes ||
            receiptBytes is <1 or >OriginalCleaningBatchJson.MaximumRetainedReceiptBytes ||
            intentTokens is <1 or >OriginalCleaningBatchJson.MaximumLinkedJsonTokens ||
            receiptTokens is <1 or >OriginalCleaningBatchJson.MaximumLinkedJsonTokens ||
            memberCount is <1 or >MaximumRows || payloadBytes is <1 or >MaximumReadCompletionPayloadBytes)return false;
        try
        {
            var futureBytes=checked(2*receiptBytes+1024L*(memberCount+1));
            var futureTokens=checked(2*receiptTokens+64L*(memberCount+1));
            if(futureBytes>OriginalCleaningBatchJson.MaximumRetainedReceiptBytes ||
                futureTokens>OriginalCleaningBatchJson.MaximumLinkedJsonTokens)return false;
            var intentModel=checked(8*intentBytes+128*intentTokens+8192);
            var receiptModel=checked(8*futureBytes+128*futureTokens+8192);
            var output=checked(receiptModel+65536);
            var phase=checked(2L*1024*1024+2*(intentBytes+futureBytes)+256*1024+intentModel+receiptModel+output);
            var total=checked(2*phase);
            var required=checked(payloadBytes+CompletionFixedWorkingCredit+total);
            if(required>MaximumCompletionPayloadCredit)return false;
            bound=new(intentBytes,futureBytes,intentModel,receiptModel,output,phase,total,required);
            return true;
        }
        catch(OverflowException){return false;}
    }

    // Conservative standalone receiver guarantee for a REAL validated intent,
    // without constructing any successful receipt, queue witness or provider
    // permission. The caller supplies an original guaranteed byte upper.
    public static bool GuaranteesReadCompletionFromIntent(long guaranteedIntentBytes,
        MailSubscriptionCurrentActionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if(!HasRead(plan.Link.Actions) || !RequiresReplay(plan.Scope.ExpectedProviderKind))return true;
        return TryGuaranteeCompletionWorkingFromIntent(guaranteedIntentBytes,plan,out _);
    }

    // The same bounded intent-derived receiver guarantee is used by the
    // optional positive-notice purpose, including genuine Move-only children.
    // No successful receipt/witness is fabricated to measure its capacity.
    public static bool GuaranteesReadCompletionAndEvidenceFromIntent(long guaranteedIntentBytes,
        MailSubscriptionCurrentActionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if(!RequiresReplay(plan.Scope.ExpectedProviderKind))return true;
        return TryMeasureReadCompletionAndEvidenceFromIntent(guaranteedIntentBytes,plan,out _);
    }

    // SAME original guarantee, with its actual derived scalar retained by the
    // native optional owner. This is capacity DATA, never effect permission.
    public static bool TryMeasureReadCompletionAndEvidenceFromIntent(long guaranteedIntentBytes,
        MailSubscriptionCurrentActionPlan plan,out CompletionWorkingBound working)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return TryGuaranteeCompletionWorkingFromIntent(guaranteedIntentBytes,plan,out working) &&
            CompletionEvidenceWorkingCredit(plan.Link.MemberCount,plan.Link.Actions)<=
                MaximumCompletionPayloadCredit-working.RequiredFlightCredit-CompletionEvidenceOwnerWorkingCredit-
                    CompletionEvidenceInvocationWorkingCredit-CompletionEvidenceAccountWorkingCredit;
    }

    // ONE proposed compact-value occurrence price shared by child Fits,
    // native reservation and the real original completion-gate scope loan.
    // This is modeled working, not exact CLR/native layout or a cap increase.
    public const int MaximumCompletionEvidenceScopes=128;
    // Native128-reference array/view, binding fields, two owner references and
    // original-store counter. UI9 roles below are prepaid by this SAME owner
    // before its Bind factories. They do not claim CLR/native layout or fund
    // every inherited notification/JSON/native allocation in the application.
    private const long CompletionEvidenceNativeOwnerWorkingCredit=128L*8+24+8+24+
        (24+4*8+4*8)+2*8+8;
    // One retained use: actual152B frame; four barriers; marker; original F
    // receiver/slot/no-entry proof/two receipts; two observer registrations;
    // four bounded source async roles; producer/purpose closures; original
    // account callback; additive caller fields and the compact cycle carrier.
    private const long CompletionEvidenceUiUseWorkingCredit=152+4*88+40+104+72+24+2*56+
        2*(152+72)+4*(24+16*8+8*8)+2*(72+88)+(216+72+88)+24+40;
    // Exact14 added StateStore refs/two scalar words, original admission/gate/
    // drain, AsyncLocal/accounting gate, cached close/publication tasks, one
    // refusal and null results; original runtime/view/driver added roles.
    private const long CompletionEvidenceUiPersistentWorkingCredit=14*8+2*8+(64+24+88)+40+24+88+
        2*216+(152+152+288)+2*152+3*8+72+40+32+8+8+24+8;
    // ONE full notification workspace is retained beyond F business-slot
    // reuse by the actual notification-frame guard. Each positive candidate:
    //104B value +one account array +512-char detail +purpose key +six actual
    // UTF8/SHA/hex/slice/lower/prefix sequences +event strings/epoch ref.
    // Existing512 state capacity includes both markers; no pending eviction.
    private const long CompletionEvidenceUiNotificationWorkspaceWorkingCredit=
        128L*(104+32+1056+136+6*528+2*224+8)+512L*(64+120)+8*(72+88)+2*64;
    // Ordered metadata-error envelopes: <=128 evidence retirements in the
    // one notification Full, <=128 held invocation rejects, <=128 scope
    // rejects and one binding close. Actual source errors are borrowed; this
    // prices introduced aggregate/params roles, not exception stack internals.
    private const long CompletionEvidenceUiSettlementEnvelopeWorkingCredit=
        (3L*MaximumCompletionEvidenceScopes+1)*(152+40);
    public const long CompletionEvidenceOwnerWorkingCredit=CompletionEvidenceNativeOwnerWorkingCredit+
        MaximumCompletionEvidenceScopes*CompletionEvidenceUiUseWorkingCredit+
        CompletionEvidenceUiPersistentWorkingCredit+CompletionEvidenceUiNotificationWorkspaceWorkingCredit+
        CompletionEvidenceUiSettlementEnvelopeWorkingCredit;
    // Short-lived purpose holders use the SAME gate, separately from E. Their
    // actual account/full-return or invocation acceptance/rejection retires
    // these loans, including attempts with no newly closed legs.
    public const long CompletionEvidenceInvocationWorkingCredit=(24+4*8+4*8)+
        2*(24+8*8+8*8)+(24+4*8+4*8);
    // Account return, context/nonce, async return fields and ordered-error
    // metadata: four source roles of header+8reference+8numeric words. These
    // are modeled roles, not native/CLR layout or exception-graph guarantees.
    public const long CompletionEvidenceAccountWorkingCredit=4*(24+8*8+8*8)+
        // Two original-owner return publication fields/start and the actual
        // join observer; own account producer is published before callbacks.
        (24+2*8)+(24+4*8+4*8)+(24+8*8+8*8)+8+(24+8*8+8*8)+
        (24+4*8+4*8)+(24+8*8+8*8);
    private const long CompletionEvidenceReceiptWorking=4L*(136+144)+24+
        2L*(24+2*32)+2L*(24+32)+3L*(24+4*8+4*8)+24;
    public static long CompletionEvidenceWorkingCredit(int memberCount,MailSubscriptionCurrentActions actions)
    {
        if(memberCount is <1 or >MaximumRows || !IsActions(actions))
            throw new ArgumentOutOfRangeException(nameof(memberCount));
        var legs=checked(memberCount*(HasRead(actions)&&HasMove(actions)?2:1));
        // Three immutable negative observations and one positive observation
        // (56-byte roles) plus their4 native/UI reference destinations32.
        // Negative polls use ValueTask values, never allocate completed Tasks.
        // Exact read-return/pending observation refs and the derived future-F
        // scalar are retained in this SAME scope. New E admission preserves
        // actual aggregate future-read headroom under the original gate.
        return checked(legs*(CompletionEvidenceReceiptWorking+144+8)+(legs+7)/8+496+4*56+4*8+3*8);
    }

    private static bool TryGuaranteeCompletionWorkingFromIntent(long guaranteedIntentBytes,
        MailSubscriptionCurrentActionPlan plan,out CompletionWorkingBound bound)
    {
        bound=null!;
        var count=plan.Link.MemberCount; // Full interval, including exclusions.
        if(count is <1 or >MaximumRows || guaranteedIntentBytes is <1 or >OriginalCleaningBatchJson.MaximumRetainedIntentBytes)return false;
        try
        {
            // Every variable-width witness string is copied from the actual
            // plan/header/source/route/selected writer at most four times.
            // Root16KiB +row16KiB covers all new framing/indentation, fixed
            // IDs/hash/time/enum/numeric fields. Detail uses its OLD4096-char
            // bound at <=6 JSON bytes per UTF16 code unit, only for Move.
            var detail=HasMove(plan.Link.Actions)?6L*OriginalCleaningBatchPolicy.MaximumItemDetailCharacters:0;
            var receipt=checked(4*guaranteedIntentBytes+16*1024L+count*(16*1024L+detail));
            var tokens=checked((long)count*OriginalCleaningBatchJson.RetainedJsonTokensPerRow+
                OriginalCleaningBatchJson.RetainedJsonRootTokens);
            return TryMeasureReadCompletionWorking(guaranteedIntentBytes,tokens,receipt,tokens,count,
                MaximumReadCompletionPayloadBytes,out bound);
        }
        catch(OverflowException){return false;}
    }
}
