// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Contracts;

/// <summary>Original Cleaning data-shape and comparison policy. It issues no file,
/// writer, source, effect or replay permission. Tolerant historical reads remain
/// distinct from strict new admission. These cardinalities do not fund encoded
/// files, encrypted envelopes, native SQL or a future large-cohort store.</summary>
public static class OriginalCleaningBatchPolicy
{
    public const int MaximumItemDetailCharacters = 4_096;
    public static CleaningOperationBatchActiveIntent SnapshotAndValidateCurrentActions(CleaningOperationBatchActiveIntent proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        if (!IsValidCurrentActionsIntent(proposed)) throw new ArgumentException("The subscription command is unavailable.", nameof(proposed));
        return proposed with
        {
            Items = Array.Empty<CleaningOperationBatchIntentItem>(), SenderAddresses = Array.Empty<string>(),
            ApprovedAccountIds = Array.AsReadOnly(new[] { proposed.CurrentActionsPlan!.Scope.AccountId }),
            CurrentActionsPlan = MailSubscriptionCurrentActionsFormat.Snapshot(proposed.CurrentActionsPlan)
        };
    }

    public static bool IsValidCurrentActionsIntent(CleaningOperationBatchActiveIntent? value) =>
        value is not null && value.CohortLink is null && IsCanonicalBatchId(value.Id) && value.AdmittedAtUtc.Offset == TimeSpan.Zero &&
        IsBoundedIdentity(value.GroupId, 2048) && IsBoundedIdentity(value.GroupTitle, 1024) &&
        IsBoundedIdentity(value.ActionKey, 128) && IsBoundedIdentity(value.ActionLabel, 256) &&
        value.Items is { Count: 0 } && value.SenderAddresses is { Count: 0 } &&
        value.ApprovedAccountIds is { Count: 1 } && MailSubscriptionCurrentActionsFormat.IsPlan(value.CurrentActionsPlan) &&
        value.CurrentActionsPlan!.Link.BatchId == value.Id && value.ApprovedAccountIds[0] == value.CurrentActionsPlan.Scope.AccountId;

    public static CleaningOperationBatchRecord SnapshotFinalCurrentActions(CleaningOperationBatchRecord proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        if (!IsValidCurrentActionsBatch(proposed)) throw new ArgumentException("The subscription result is unavailable.", nameof(proposed));
        return proposed with
        {
            Items = Array.Empty<CleaningOperationBatchItem>(), SourceAccountIds = Array.AsReadOnly(proposed.SourceAccountIds!.ToArray()),
            CurrentActionsReceipt = MailSubscriptionCurrentActionsFormat.Snapshot(proposed.CurrentActionsReceipt!)
        };
    }

    public static bool IsValidCurrentActionsBatch(CleaningOperationBatchRecord? value)
    {
        if (value is null || value.CohortLink is not null || !IsCanonicalBatchId(value.Id) ||
            value.StartedAtUtc.Offset != TimeSpan.Zero || value.CompletedAtUtc.Offset != TimeSpan.Zero ||
            value.CompletedAtUtc < value.StartedAtUtc || !Enum.IsDefined(value.State) ||
            !IsBoundedIdentity(value.GroupId, 2048) || !IsBoundedIdentity(value.GroupTitle, 1024) ||
            !IsBoundedIdentity(value.ActionKey, 128) || !IsBoundedIdentity(value.ActionLabel, 256) ||
            value.Items is not { Count: 0 } || !MailSubscriptionCurrentActionsFormat.IsReceipt(value.CurrentActionsReceipt) ||
            value.CurrentActionsReceipt!.Link.BatchId != value.Id || value.SourceAccountIds is not { Count: 1 } ||
            value.CurrentActionsReceipt.Rows.Any(row => row.AccountId != value.SourceAccountIds[0])) return false;
        var rows = value.CurrentActionsReceipt.Rows;
        var actions = value.CurrentActionsReceipt.Link.Actions;
        var completed = rows.Count(row => ClassifyCurrentActionRow(actions,row.Read?.LocalOutcome,row.Move?.State).Completed);
        var unconfirmed = rows.Count(row => ClassifyCurrentActionRow(actions,row.Read?.LocalOutcome,row.Move?.State).Unconfirmed);
        var failed = rows.Count(row => ClassifyCurrentActionRow(actions,row.Read?.LocalOutcome,row.Move?.State).Failed);
        var skipped = rows.Count - completed - unconfirmed - failed;
        return value.RequestedCount == rows.Count && value.CompletedCount == completed && value.UnconfirmedCount == unconfirmed &&
            value.FailedCount == failed && value.SkippedCount == skipped &&
            (value.State != CleaningOperationBatchState.Completed || completed == rows.Count && !value.CleanupHeld) &&
            (!rows.Any(row => row.Read is { CleanupHeld: true } or { ProviderCleanupHeld: true }) || value.CleanupHeld);
    }

    /// <summary>Pure semantic counts shared by actual active receipt and inert
    /// portable history. Call only after each representation's shape check;
    /// no active DTO, queue/witness, currentness or permission is constructed.</summary>
    public readonly record struct CurrentActionRowClassification(
        bool Completed,bool Unconfirmed,bool Failed,bool Skipped,bool CleanupHeld);

    public static CurrentActionRowClassification ClassifyCurrentActionRow(
        MailSubscriptionCurrentActions actions,MailSubscriptionReadLocalOutcome? read,CleaningOperationItemState? move,
        bool readCleanupHeld=false,bool moveCleanupHeld=false,bool providerCleanupHeld=false)
    {
        if(!MailSubscriptionCurrentActionsFormat.IsActions(actions) ||
            MailSubscriptionCurrentActionsFormat.HasRead(actions)!=read.HasValue ||
            MailSubscriptionCurrentActionsFormat.HasMove(actions)!=move.HasValue ||
            read is { } readValue && !Enum.IsDefined(readValue) || move is { } moveValue && !Enum.IsDefined(moveValue))
            throw new ArgumentException("The original subscription row classification is unavailable.");
        var completed=(read is null or MailSubscriptionReadLocalOutcome.Committed or MailSubscriptionReadLocalOutcome.AlreadyRead) &&
            (move is null or CleaningOperationItemState.CompletedLocalOnly or CleaningOperationItemState.QueuedForProviderReplay);
        var unconfirmed=!completed && (read==MailSubscriptionReadLocalOutcome.Unconfirmed || move==CleaningOperationItemState.EffectUnconfirmed);
        var failed=!completed && !unconfirmed && move==CleaningOperationItemState.Failed;
        return new(completed,unconfirmed,failed,!completed && !unconfirmed && !failed,
            readCleanupHeld || moveCleanupHeld || providerCleanupHeld);
    }

    public static void RequireCurrentActionsFinalScope(CleaningOperationBatchActiveIntent intent, CleaningOperationBatchRecord receipt)
    {
        if (!IsValidCurrentActionsIntent(intent) || !IsValidCurrentActionsBatch(receipt) || intent.Id != receipt.Id ||
            intent.AdmittedAtUtc != receipt.StartedAtUtc || intent.GroupId != receipt.GroupId || intent.GroupTitle != receipt.GroupTitle ||
            intent.ActionKey != receipt.ActionKey || intent.ActionLabel != receipt.ActionLabel ||
            !MailSubscriptionCurrentActionsFormat.SameLink(intent.CurrentActionsPlan!.Link, receipt.CurrentActionsReceipt!.Link) ||
            intent.CurrentActionsPlan.Rows.Count != receipt.CurrentActionsReceipt.Rows.Count)
            throw new InvalidDataException("The original subscription result differs from its exact command.");
        for (var at = 0; at < intent.CurrentActionsPlan.Rows.Count; at++)
        {
            var before = intent.CurrentActionsPlan.Rows[at]; var after = receipt.CurrentActionsReceipt.Rows[at];
            if (before.Ordinal != after.Ordinal || before.AccountId != after.AccountId || before.MessageId != after.MessageId ||
                before.Read is { } read && (after.Read is not { } actual || read.OperationId != actual.OperationId ||
                    actual.LocalOutcome is MailSubscriptionReadLocalOutcome.Committed or MailSubscriptionReadLocalOutcome.AlreadyRead &&
                        actual.ActualBeforeIsRead != read.Request.ExpectedCurrentValue ||
                    actual.OriginalWitness is { } witness && (witness.Writer != read.SelectedQueueWriterIdentity ||
                        witness.Source != read.Request.Source || witness.SourceFolderId != read.Request.SourceFolderId ||
                        !MailSubscriptionCurrentActionsFormat.SameRequestedReadLocation(read.Request.SourceLocation,witness.SourceLocation,read.Request.Source.ProviderKind) ||
                        witness.SourcePlacementGeneration != read.SourcePlacementGeneration ||
                        witness.ReviewFingerprint != before.ReviewFingerprint)) ||
                before.Move is { } move && (after.Move is not { } result || move.OperationKind != result.OperationKind))
                throw new InvalidDataException("The original subscription row result changed its source or action.");
        }
    }
    public const int CurrentSchemaVersion = OriginalCleaningDurableFormat.HistoryDocumentSchema;
    public const int CurrentIntentSchemaVersion = OriginalCleaningDurableFormat.IntentDocumentSchema;
    public const int LegacyHistorySchemaVersion = 3;
    public const int LegacyIntentSchemaVersion = 2;
    public const int MaximumPersistedBatches = 50;
    public const int MaximumActiveIntents = 64;
    public const int MaximumActiveScopeEntries = 10_000;
    private const int MaxPersistedBatches = MaximumPersistedBatches;
    private const int MaxActiveIntents = MaximumActiveIntents;
    private const int MaxActiveScopeEntries = MaximumActiveScopeEntries;

    public static CleaningOperationBatchActiveIntent RequireNewAdmission(CleaningOperationBatchAdmissionResult admission)
    {
        if (!admission.NewlyAdmitted)
            throw new InvalidOperationException(
                "This Cleaning Assistant batch intent is already active. Review it before another effect.");
        return admission.Intent;
    }

    public static CleaningOperationBatchActiveIntent SnapshotAndValidateExactMove(
        CleaningOperationBatchActiveIntent proposed, bool allowLinked = false)
    {
        var intent = SnapshotAndValidate(proposed, fullWidth: true, allowLinked: allowLinked);
        if (intent.Items.Count == 0 || intent.SenderAddresses.Count != 0 ||
            intent.Items.Any(item => item.ExactMoveScopeVersion is not (2 or 3)) ||
            intent.Items.Select(item => (item.AccountId, item.MessageId))
                .Distinct().Count() != intent.Items.Count)
            throw new ArgumentException(
                "The exact Cleaning Assistant move requires one resolved effect or safe skip per selected message.",
                nameof(proposed));
        if(intent.CohortLink is { } link && (intent.Items.Count>MailCleaningCohortStorageFormat.MaximumChildRows ||
            !intent.Items.Where(item=>item.ExactMoveScopeVersion==2).Select(item=>(item.AccountId,item.MessageId,item.ExpectedLocalIncarnationToken))
                .OrderBy(item=>item.AccountId,StringComparer.Ordinal).ThenBy(item=>item.MessageId,StringComparer.Ordinal)
                .SequenceEqual(link.Attempts.Select(attempt=>(attempt.AccountId,attempt.MessageId,(string?)attempt.MessageLocalIncarnationToken))
                    .OrderBy(item=>item.AccountId,StringComparer.Ordinal).ThenBy(item=>item.MessageId,StringComparer.Ordinal))))
            throw new ArgumentException("The linked child attempts differ from its exact original Move scope.",nameof(proposed));
        return intent;
    }

    public static CleaningOperationBatchActiveIntent SnapshotAndValidate(
        CleaningOperationBatchActiveIntent proposed, bool fullWidth = false, bool allowLinked = false)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        if (proposed.Items is null || proposed.SenderAddresses is null ||
            proposed.Items.Count > MaxActiveScopeEntries ||
            proposed.SenderAddresses.Count > MaxActiveScopeEntries ||
            proposed.ApprovedAccountIds is { Count: > MaxActiveScopeEntries } ||
            (long)proposed.Items.Count + proposed.SenderAddresses.Count +
                (proposed.ApprovedAccountIds?.Count ?? 0) > MaxActiveScopeEntries)
            throw new ArgumentException("The Cleaning Assistant batch scope is invalid or too large.", nameof(proposed));
        var copy = proposed with
        {
            CohortLink = MailCleaningCohortStorageFormat.SnapshotLink(proposed.CohortLink),
            Items = proposed.Items.Select(item => item is null ? null! : item with { }).ToArray(),
            SenderAddresses = proposed.SenderAddresses.ToArray(),
            ApprovedAccountIds = proposed.ApprovedAccountIds?.ToArray()
        };
        if (!IsValidIntent(copy, fullWidth, allowLinked))
            throw new ArgumentException("The Cleaning Assistant batch scope is invalid.", nameof(proposed));
        return copy;
    }

    public static CleaningOperationBatchRecord SnapshotFinalBatch(
        CleaningOperationBatchRecord proposed, bool allowLinked = false)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        if (proposed.CurrentActionsReceipt is not null)
            throw new ArgumentException("The new subscription result requires its explicit current-action policy.", nameof(proposed));
        if (proposed.Items is null || proposed.Items.Count > MaxActiveScopeEntries ||
            proposed.SourceAccountIds is { Count: > MaxActiveScopeEntries })
            throw new ArgumentException("The Cleaning Assistant final batch scope is invalid.", nameof(proposed));
        var batch = proposed with
        {
            CohortLink = MailCleaningCohortStorageFormat.SnapshotLink(proposed.CohortLink),
            Items = proposed.Items.Select(item => item is null ? null! : item with
            {
                OriginalReplayWitness = item.OriginalReplayWitness is null
                    ? null : item.OriginalReplayWitness with
                    {
                        Writer = item.OriginalReplayWitness.Writer with { },
                        Route = item.OriginalReplayWitness.Route with { }
                    }
            }).ToArray(),
            SourceAccountIds = proposed.SourceAccountIds?.ToArray()
        };
        if (batch.CohortLink is not null && (!allowLinked ||
                !MailCleaningCohortStorageFormat.IsLink(batch.CohortLink) || batch.CohortLink.BatchId != batch.Id) ||
            !IsCanonicalBatchId(batch.Id) ||
            batch.StartedAtUtc.Offset != TimeSpan.Zero ||
            batch.CompletedAtUtc.Offset != TimeSpan.Zero ||
            batch.CompletedAtUtc < batch.StartedAtUtc ||
            !IsBoundedIdentity(batch.GroupId, 2_048) ||
            !IsBoundedIdentity(batch.GroupTitle, 1_024) ||
            !IsBoundedIdentity(batch.ActionKey, 128) ||
            !IsBoundedIdentity(batch.ActionLabel, 256) ||
            !Enum.IsDefined(batch.State) ||
            batch.RequestedCount is < 1 or > MaxActiveScopeEntries ||
            batch.CompletedCount < 0 || batch.SkippedCount < 0 || batch.FailedCount < 0 ||
            batch.UnconfirmedCount < 0 ||
            (long)batch.CompletedCount + batch.SkippedCount + batch.FailedCount +
                batch.UnconfirmedCount != batch.Items.Count ||
            (batch.UnconfirmedCount > 0 && batch.State != CleaningOperationBatchState.Partial) ||
            (batch.CleanupHeld && batch.State != CleaningOperationBatchState.Partial) ||
            batch.Items.Any(item => item is null ||
                !IsBoundedIdentity(item.AccountId, 2_048) ||
                !IsBoundedIdentity(item.MessageId, 2_048) ||
                !IsBoundedIdentity(item.OperationKind, 128) ||
                !Enum.IsDefined(item.State) ||
                item.Detail is null or { Length: > MaximumItemDetailCharacters } ||
                !IsOptionalIdentity(item.QueueOperationId, 2_048) ||
                !ValidReplayWitness(item, fullWidth: true)) ||
            (batch.SourceAccountIds is { } sourceAccounts &&
                (sourceAccounts.Any(accountId => !IsBoundedIdentity(accountId, 2_048)) ||
                 sourceAccounts.Distinct(StringComparer.Ordinal).Count() != sourceAccounts.Count)))
            throw new ArgumentException("The Cleaning Assistant final batch is invalid.", nameof(proposed));
        return batch;
    }

    public static void RequireFinalScope(
        CleaningOperationBatchActiveIntent intent, CleaningOperationBatchRecord batch)
    {
        if (intent.CurrentActionsPlan is not null || batch.CurrentActionsReceipt is not null)
        { RequireCurrentActionsFinalScope(intent, batch); return; }
        if (!MailCleaningCohortStorageFormat.SameLink(intent.CohortLink,batch.CohortLink) ||
            !string.Equals(intent.Id, batch.Id, StringComparison.Ordinal) ||
            intent.AdmittedAtUtc != batch.StartedAtUtc ||
            !string.Equals(intent.GroupId, batch.GroupId, StringComparison.Ordinal) ||
            !string.Equals(intent.GroupTitle, batch.GroupTitle, StringComparison.Ordinal) ||
            !string.Equals(intent.ActionKey, batch.ActionKey, StringComparison.Ordinal) ||
            !string.Equals(intent.ActionLabel, batch.ActionLabel, StringComparison.Ordinal) ||
            intent.SenderAddresses.Count != 0 ||
            intent.Items.Count != batch.RequestedCount ||
            batch.Items.Count != batch.RequestedCount ||
            intent.Items.Select(item => (item.AccountId, item.MessageId))
                .Distinct().Count() != intent.Items.Count ||
            batch.Items.Select(item => (item.AccountId, item.MessageId))
                .Distinct().Count() != batch.Items.Count ||
            batch.CompletedCount != batch.Items.Count(item =>
                item.State is CleaningOperationItemState.QueuedForProviderReplay or
                    CleaningOperationItemState.CompletedLocalOnly) ||
            batch.SkippedCount != batch.Items.Count(item =>
                item.State == CleaningOperationItemState.Skipped) ||
            batch.FailedCount != batch.Items.Count(item =>
                item.State == CleaningOperationItemState.Failed) ||
            batch.UnconfirmedCount != batch.Items.Count(item =>
                item.State == CleaningOperationItemState.EffectUnconfirmed))
            throw new InvalidDataException(
                "The Cleaning Assistant final batch differs from its admitted scope.");
        var admittedItems = intent.Items.Select(item =>
            (item.AccountId, item.MessageId, item.OperationKind)).ToHashSet();
        if (batch.Items.Any(item =>
                !admittedItems.Contains((item.AccountId, item.MessageId, item.OperationKind))))
            throw new InvalidDataException(
                "The Cleaning Assistant final item is outside its admitted action scope.");
        foreach (var item in batch.Items.Where(item => item.OriginalReplayWitness is not null))
        {
            var source = intent.Items.Single(candidate =>
                string.Equals(candidate.AccountId, item.AccountId, StringComparison.Ordinal) &&
                string.Equals(candidate.MessageId, item.MessageId, StringComparison.Ordinal) &&
                string.Equals(candidate.OperationKind, item.OperationKind, StringComparison.Ordinal));
            var witness = item.OriginalReplayWitness!;
            if (source.ExactMoveScopeVersion != 2 || !source.ExpectsProviderReplay ||
                !string.Equals(source.TargetFolderId, witness.DestinationFolderId,
                    StringComparison.Ordinal) ||
                !string.Equals(source.TargetProviderPath,
                    witness.Route.DestinationFolderProviderPath, StringComparison.Ordinal) ||
                !string.Equals(source.ExpectedLocalIncarnationToken,
                    witness.LocalIncarnationToken, StringComparison.Ordinal) ||
                !Equals(source.ExpectedMoveRoute, witness.Route) ||
                !Equals(source.SelectedQueueWriterIdentity, witness.Writer))
                throw new InvalidDataException(
                    "The original replay witness differs from its admitted account, row or route.");
        }
        var plannedSkips = intent.Items.Where(item => item.ExactMoveScopeVersion == 3)
            .Select(item => (item.AccountId, item.MessageId, item.OperationKind)).ToHashSet();
        if (plannedSkips.Count > 0 && batch.SourceAccountIds is null)
            throw new InvalidDataException(
                "The planned Cleaning Move account cohort is missing from its final result.");
        if (batch.Items.Any(item =>
                plannedSkips.Contains((item.AccountId, item.MessageId, item.OperationKind)) &&
                (item.State != CleaningOperationItemState.Skipped || item.QueueOperationId is not null)))
            throw new InvalidDataException(
                "A planned Cleaning Move skip cannot claim a local or provider effect.");
        if (intent.ApprovedAccountIds is { } approvedAccounts)
        {
            if (batch.SourceAccountIds is not { } completeAccounts ||
                !completeAccounts.SequenceEqual(approvedAccounts, StringComparer.Ordinal))
                throw new InvalidDataException(
                    "The approved Cleaning Move account cohort differs from its final result.");
            return;
        }
        if (batch.SourceAccountIds is { } sourceAccounts &&
            !sourceAccounts.ToHashSet(StringComparer.Ordinal).SetEquals(
                intent.Items.Select(item => item.AccountId)))
            throw new InvalidDataException(
                "The Cleaning Assistant final source accounts differ from its admitted rows.");
    }

    /// <summary>One pure witness shape owner, consumed by the original UI
    /// receipt and the linked SAME-transaction Data progress image. The actual
    /// original operation/commit owners are still required; no issuer is minted.</summary>
    public static OriginalCleaningReplayWitness? CreateReplayWitness(QueuedMailOperation original,
        MessageMoveExpectedRoute route,string destinationFolderId,string localIncarnation,string accountGeneration,string placement,
        RemoteMessageLocation? sourceLocation)
    {
        if(original.CreationIdentity is not { } writer || original.MessageId is null ||
            original.CreatedAt.Offset!=TimeSpan.Zero ||
            original.SerializedPayload is not {Length:>0 and <=65536} payload || Encoding.UTF8.GetByteCount(payload)>65536 ||
            writer.ProviderKind==MailProviderKind.ImapSmtp && sourceLocation is null ||
            sourceLocation is { } location && (location.FolderProviderPath!=route.SourceFolderProviderPath ||
                location.ProviderMessageId!=route.SourceProviderMessageId))return null;
        var bytes=Encoding.UTF8.GetBytes(payload);
        string digest;
        try {digest=Convert.ToHexStringLower(SHA256.HashData(bytes));}
        finally {CryptographicOperations.ZeroMemory(bytes);}
        var witness=new OriginalCleaningReplayWitness(1,original.Id,original.Kind,original.AccountId,
            original.MessageId,original.CreatedAt,digest,writer,route,destinationFolderId,localIncarnation,accountGeneration,placement) {CommittedImapSourceLocation=sourceLocation};
        if(!OriginalCleaningDurableFormat.RequiresWideReplayWitness(witness))return witness;
        var wide=witness with {Version=OriginalCleaningDurableFormat.ReplayWitnessVersion};
        return OriginalCleaningDurableFormat.IsReplayWitness(wide)?wide:null;
    }

    public static void RequireMonotonicLinkedReceipt(CleaningOperationBatchRecord prior,CleaningOperationBatchRecord next)
    {
        if(prior.CohortLink is null || !MailCleaningCohortStorageFormat.SameLink(prior.CohortLink,next.CohortLink) ||
            prior.Id!=next.Id || prior.StartedAtUtc!=next.StartedAtUtc || prior.RequestedCount!=next.RequestedCount ||
            prior.Items.Count!=next.Items.Count)throw new InvalidDataException("The exact linked receipt scope changed.");
        foreach(var old in prior.Items.Where(row=>row.State is CleaningOperationItemState.CompletedLocalOnly or CleaningOperationItemState.QueuedForProviderReplay))
        {
            var actual=next.Items.SingleOrDefault(row=>row.AccountId==old.AccountId && row.MessageId==old.MessageId && row.OperationKind==old.OperationKind);
            if(actual is null || actual.State!=old.State || actual.QueueOperationId!=old.QueueOperationId ||
                !Equals(actual.OriginalReplayWitness,old.OriginalReplayWitness))
                throw new InvalidDataException("An acknowledged original linked effect/witness cannot be erased or demoted.");
        }
    }

    public static void RequireMonotonicCurrentActionsReceipt(CleaningOperationBatchRecord prior, CleaningOperationBatchRecord next)
    {
        if (!IsValidCurrentActionsBatch(prior) || !IsValidCurrentActionsBatch(next) || prior.Id != next.Id ||
            prior.StartedAtUtc != next.StartedAtUtc || prior.RequestedCount != next.RequestedCount ||
            !MailSubscriptionCurrentActionsFormat.SameLink(prior.CurrentActionsReceipt!.Link, next.CurrentActionsReceipt!.Link) ||
            prior.CurrentActionsReceipt.Rows.Count != next.CurrentActionsReceipt.Rows.Count)
            throw new InvalidDataException("The original subscription result scope changed.");
        for (var at = 0; at < prior.CurrentActionsReceipt.Rows.Count; at++)
        {
            var old = prior.CurrentActionsReceipt.Rows[at]; var actual = next.CurrentActionsReceipt.Rows[at];
            if (old.Ordinal != actual.Ordinal || old.AccountId != actual.AccountId || old.MessageId != actual.MessageId ||
                old.Read is { } read && (actual.Read is not { } current || current.OperationId != read.OperationId ||
                    read.QueueOperationId is not null && current.QueueOperationId != read.QueueOperationId ||
                    read.OriginalWitness is not null && current.OriginalWitness != read.OriginalWitness ||
                    read.LocalOutcome is MailSubscriptionReadLocalOutcome.Committed or MailSubscriptionReadLocalOutcome.AlreadyRead &&
                        (current.LocalOutcome != read.LocalOutcome || current.ActualBeforeIsRead != read.ActualBeforeIsRead) ||
                    read.PhysicalSettlementKnown && !current.PhysicalSettlementKnown ||
                    read.ProviderTerminalKnown && !current.ProviderTerminalKnown ||
                    read.ProviderRetirementKnown && !current.ProviderRetirementKnown ||
                    read.ProviderObservation is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead &&
                        (current.ProviderObservation is not (MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead) ||
                         current.ProviderSourceLocation != read.ProviderSourceLocation)) ||
                old.Move is { State: CleaningOperationItemState.CompletedLocalOnly or CleaningOperationItemState.QueuedForProviderReplay } move &&
                    (actual.Move is not { } moved || moved.State != move.State || moved.QueueOperationId != move.QueueOperationId ||
                     moved.OperationKind != move.OperationKind || moved.OriginalReplayWitness != move.OriginalReplayWitness))
                throw new InvalidDataException("A known original Read or Move result cannot be erased or demoted.");
        }
    }

    public static bool ScopesOverlap(
        CleaningOperationBatchActiveIntent first,
        CleaningOperationBatchActiveIntent second)
    {
        var selectedRows = (second.CurrentActionsPlan is { } secondPlan
            ? secondPlan.Rows.Select(item => (item.AccountId, item.MessageId))
            : second.Items.Select(item => (item.AccountId, item.MessageId))).ToHashSet();
        var firstRows = first.CurrentActionsPlan is { } firstPlan
            ? firstPlan.Rows.Select(item => (item.AccountId, item.MessageId))
            : first.Items.Select(item => (item.AccountId, item.MessageId));
        if (firstRows.Any(selectedRows.Contains))
            return true;
        var selectedSenders = second.SenderAddresses.ToHashSet(StringComparer.Ordinal);
        return first.SenderAddresses.Any(selectedSenders.Contains);
    }

    public static bool SameBatch(
        CleaningOperationBatchRecord first, CleaningOperationBatchRecord second) =>
        string.Equals(first.Id, second.Id, StringComparison.Ordinal) &&
        first.StartedAtUtc == second.StartedAtUtc &&
        first.CompletedAtUtc == second.CompletedAtUtc &&
        string.Equals(first.GroupId, second.GroupId, StringComparison.Ordinal) &&
        string.Equals(first.GroupTitle, second.GroupTitle, StringComparison.Ordinal) &&
        string.Equals(first.ActionKey, second.ActionKey, StringComparison.Ordinal) &&
        string.Equals(first.ActionLabel, second.ActionLabel, StringComparison.Ordinal) &&
        first.State == second.State &&
        first.RequestedCount == second.RequestedCount &&
        first.CompletedCount == second.CompletedCount &&
        first.SkippedCount == second.SkippedCount &&
        first.FailedCount == second.FailedCount &&
        first.UnconfirmedCount == second.UnconfirmedCount &&
        first.CleanupHeld == second.CleanupHeld &&
        MailSubscriptionCurrentActionsFormat.SameReceipt(first.CurrentActionsReceipt, second.CurrentActionsReceipt) &&
        MailCleaningCohortStorageFormat.SameLink(first.CohortLink,second.CohortLink) &&
        first.Items.Count == second.Items.Count &&
        first.Items.Zip(second.Items).All(pair =>
            (pair.First with { OriginalReplayWitness = null }) ==
                (pair.Second with { OriginalReplayWitness = null }) &&
            Equals(pair.First.OriginalReplayWitness, pair.Second.OriginalReplayWitness)) &&
        (first.SourceAccountIds is null
            ? second.SourceAccountIds is null
            : second.SourceAccountIds is not null &&
              first.SourceAccountIds.SequenceEqual(second.SourceAccountIds, StringComparer.Ordinal));

    public static bool SameHistoryDocument(
        CleaningOperationBatchDocument first, CleaningOperationBatchDocument second) =>
        first.SchemaVersion == second.SchemaVersion &&
        first.Batches.Count == second.Batches.Count &&
        first.Batches.Zip(second.Batches).All(pair => SameBatch(pair.First, pair.Second));

    public static bool IsValidHistorySchema(CleaningOperationBatchDocument? document)
    {
        if (document is { SchemaVersion: MailSubscriptionCurrentActionsFormat.HistorySchema, Batches: not null })
            return document.Batches.Count <= MaxPersistedBatches && document.Batches.Any(batch => batch?.CurrentActionsReceipt is not null) &&
                document.Batches.All(batch => batch?.CurrentActionsReceipt is not null ? IsValidCurrentActionsBatch(batch) :
                    LegacyHistoryBatchShape(batch, batch?.CohortLink is null ? CurrentSchemaVersion : MailCleaningCohortStorageFormat.LinkedHistorySchema));
        return document is { SchemaVersion: 1 or 2 or LegacyHistorySchemaVersion or CurrentSchemaVersion or MailCleaningCohortStorageFormat.LinkedHistorySchema, Batches: not null } &&
        (document.SchemaVersion != MailCleaningCohortStorageFormat.LinkedHistorySchema ||
            document.Batches.Any(batch=>batch?.CohortLink is not null)) &&
        document.Batches.All(batch => LegacyHistoryBatchShape(batch, document.SchemaVersion));
    }

    private static bool LegacyHistoryBatchShape(CleaningOperationBatchRecord? batch, int schema) =>
        batch is not null && batch.CurrentActionsReceipt is null && batch.Items is not null &&
            (batch.CohortLink is null || schema==MailCleaningCohortStorageFormat.LinkedHistorySchema &&
                MailCleaningCohortStorageFormat.IsLink(batch.CohortLink) && batch.Id==batch.CohortLink.BatchId) &&
            (!batch.CleanupHeld || batch.State == CleaningOperationBatchState.Partial) &&
            (schema != 1 || !batch.CleanupHeld) &&
            (schema is LegacyHistorySchemaVersion or CurrentSchemaVersion or MailCleaningCohortStorageFormat.LinkedHistorySchema ||
             batch.Items.All(item => item is not null && item.OriginalReplayWitness is null));

    public static bool IsValidHistoryDocument(CleaningOperationBatchDocument? document) =>
        IsValidHistorySchema(document) && document!.Batches.Count <= MaxPersistedBatches &&
        document.Batches.All(batch => batch is not null &&
            batch.Items is { Count: <= MaxActiveScopeEntries } &&
            batch.UnconfirmedCount is >= 0 and <= MaxActiveScopeEntries &&
            batch.Items.All(item => ValidReplayWitness(item, document.SchemaVersion is CurrentSchemaVersion or MailCleaningCohortStorageFormat.LinkedHistorySchema or MailSubscriptionCurrentActionsFormat.HistorySchema)));

    public static bool ValidReplayWitness(CleaningOperationBatchItem? item, bool fullWidth = false)
    {
        if (item is null) return false;
        if (item.OriginalReplayWitness is not { } witness) return true;
        if (fullWidth && witness.Version == OriginalCleaningDurableFormat.ReplayWitnessVersion)
            return item.State == CleaningOperationItemState.QueuedForProviderReplay &&
                item.QueueOperationId == witness.QueueOperationId && item.AccountId == witness.AccountId &&
                item.MessageId == witness.MessageId && item.OperationKind == witness.Kind.ToString() &&
                OriginalCleaningDurableFormat.IsReplayWitness(witness);
        if (witness.Version != 1 || item.State != CleaningOperationItemState.QueuedForProviderReplay ||
            !string.Equals(item.QueueOperationId, witness.QueueOperationId, StringComparison.Ordinal) ||
            !string.Equals(item.AccountId, witness.AccountId, StringComparison.Ordinal) ||
            !string.Equals(item.MessageId, witness.MessageId, StringComparison.Ordinal) ||
            !string.Equals(item.OperationKind, witness.Kind.ToString(), StringComparison.Ordinal) ||
            witness.Kind is not (MessageOperationKind.Move or MessageOperationKind.Archive or MessageOperationKind.Delete) ||
            witness.CreatedAtUtc.Offset != TimeSpan.Zero || witness.Writer is null || witness.Route is null ||
            !Enum.IsDefined(witness.Writer.ProviderKind) ||
            !Enum.IsDefined(witness.Route.SourceFolderKind) ||
            !Enum.IsDefined(witness.Route.DestinationFolderKind) ||
            !IsBoundedIdentity(witness.QueueOperationId, 2_048) ||
            !IsBoundedIdentity(witness.DestinationFolderId, 2_048) ||
            !IsBoundedIdentity(witness.LocalIncarnationToken, 2_048) ||
            !IsBoundedIdentity(witness.LocalAccountGeneration, 2_048) ||
            !IsBoundedIdentity(witness.CommittedPlacementGeneration, 2_048) ||
            witness.PayloadSha256 is not { Length: 64 } hash ||
            hash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !IsBoundedIdentity(witness.Writer.AccountId, 2_048) ||
            !string.Equals(witness.Writer.AccountId, witness.AccountId, StringComparison.Ordinal) ||
            !IsBoundedIdentity(witness.Writer.AccountIncarnationId, 2_048) ||
            !IsBoundedIdentity(witness.Writer.PrimaryAddress, 2_048) ||
            !IsOptionalIdentity(witness.Writer.PrincipalIssuer, 2_048) ||
            !IsOptionalIdentity(witness.Writer.PrincipalSubject, 2_048) ||
            !IsOptionalIdentity(witness.Writer.PrincipalTenantId, 2_048) ||
            !IsOptionalIdentity(witness.Writer.ImapWriterGeneration, 2_048) ||
            !IsOptionalIdentity(witness.Writer.ImapAuthorityDigest, 2_048) ||
            !IsBoundedIdentity(witness.Route.SourceFolderId, 2_048) ||
            !IsBoundedIdentity(witness.Route.SourceFolderProviderPath, 2_048) ||
            !IsBoundedIdentity(witness.Route.SourceProviderMessageId, 2_048) ||
            !IsBoundedIdentity(witness.Route.DestinationFolderProviderPath, 2_048) ||
            (witness.Writer.ProviderKind == MailProviderKind.ImapSmtp &&
             witness.CommittedImapSourceLocation is null) ||
            (witness.Writer.ProviderKind != MailProviderKind.ImapSmtp &&
             witness.CommittedImapSourceLocation is not null) ||
            (witness.CommittedImapSourceLocation is { } source &&
             (!IsBoundedIdentity(source.FolderProviderPath, 2_048) ||
              !IsBoundedIdentity(source.ProviderMessageId, 2_048) ||
              !string.Equals(source.FolderProviderPath,
                  witness.Route.SourceFolderProviderPath, StringComparison.Ordinal) ||
              !string.Equals(source.ProviderMessageId,
                  witness.Route.SourceProviderMessageId, StringComparison.Ordinal))))
            return false;
        return true;
    }

    public static bool IsValidIntentDocument(CleaningOperationBatchActiveIntentDocument? document)
    {
        if (document is { SchemaVersion: MailSubscriptionCurrentActionsFormat.IntentSchema, Intents: not null })
            return document.Intents.Count <= MaxActiveIntents && document.Intents.Any(intent => intent?.CurrentActionsPlan is not null) &&
                document.Intents.All(intent => intent?.CurrentActionsPlan is not null ? IsValidCurrentActionsIntent(intent) :
                    IsValidIntent(intent, fullWidth: true, allowLinked: true)) &&
                document.Intents.Sum(ScopeEntryCount) <= MaxActiveScopeEntries &&
                document.Intents.Select(intent => intent.Id).Distinct(StringComparer.Ordinal).Count() == document.Intents.Count;
        return document is { SchemaVersion: 1 or LegacyIntentSchemaVersion or CurrentIntentSchemaVersion or MailCleaningCohortStorageFormat.LinkedIntentSchema, Intents: not null } &&
        (document.SchemaVersion == MailCleaningCohortStorageFormat.LinkedIntentSchema
            ? document.Intents.Any(intent=>intent?.CohortLink is not null)
            : document.Intents.All(intent=>intent?.CohortLink is null)) &&
        (document.SchemaVersion != 1 || document.Intents.All(intent =>
            intent is not null && intent.ApprovedAccountIds is null &&
            intent.Items is not null && intent.Items.All(item =>
                item is not null && item.PlannedSkipReason == CleaningMovePlannedSkipReason.None))) &&
        document.Intents.Count <= MaxActiveIntents &&
        document.Intents.All(intent => IsValidIntent(intent,
            document.SchemaVersion is CurrentIntentSchemaVersion or MailCleaningCohortStorageFormat.LinkedIntentSchema,
            document.SchemaVersion == MailCleaningCohortStorageFormat.LinkedIntentSchema)) &&
        document.Intents.Sum(ScopeEntryCount) <= MaxActiveScopeEntries &&
        document.Intents.Select(intent => intent.Id).Distinct(StringComparer.Ordinal).Count() ==
            document.Intents.Count;
    }

    public static bool IsValidIntent(CleaningOperationBatchActiveIntent? intent, bool fullWidth = false, bool allowLinked = false)
    {
        if (intent is null || intent.CurrentActionsPlan is not null || intent.CohortLink is not null && (!allowLinked ||
                !MailCleaningCohortStorageFormat.IsLink(intent.CohortLink) || intent.CohortLink.BatchId!=intent.Id) ||
            !IsCanonicalBatchId(intent.Id) ||
            intent.AdmittedAtUtc.Offset != TimeSpan.Zero ||
            !IsBoundedIdentity(intent.GroupId, 2_048) ||
            !IsBoundedIdentity(intent.GroupTitle, 1_024) ||
            !IsBoundedIdentity(intent.ActionKey, 128) ||
            !IsBoundedIdentity(intent.ActionLabel, 256) ||
            intent.Items is null || intent.SenderAddresses is null ||
            intent.Items.Count > MaxActiveScopeEntries ||
            intent.SenderAddresses.Count > MaxActiveScopeEntries ||
            (intent.ApprovedAccountIds is null &&
             intent.Items.Any(item => item is { ExactMoveScopeVersion: 3 })) ||
            (intent.ApprovedAccountIds is { } accounts &&
             (intent.ActionKey != "move" || accounts.Count == 0 ||
              accounts.Count > MaxActiveScopeEntries ||
              accounts.Any(id => !IsBoundedIdentity(id, 2_048)) ||
              accounts.Distinct(StringComparer.Ordinal).Count() != accounts.Count ||
              intent.Items.Any(item => item is null ||
                  !accounts.Contains(item.AccountId, StringComparer.Ordinal) ||
                  item.ExactMoveScopeVersion is not (2 or 3)) ||
              intent.SenderAddresses.Count != 0)) ||
            (long)ScopeEntryCount(intent) is < 1 or > MaxActiveScopeEntries)
            return false;

        if (intent.Items.Any(item => item is null ||
                !IsBoundedIdentity(item.AccountId, 2_048) ||
                !IsBoundedIdentity(item.MessageId, 2_048) ||
                !IsBoundedIdentity(item.OperationKind, 128) ||
                !IsOptionalFolderReference(item.TargetFolderId, fullWidth && item.ExactMoveScopeVersion == 2) ||
                !IsOptionalIdentity(item.TargetLabelId, 2_048) ||
                !IsOptionalFolderReference(item.TargetProviderPath, fullWidth && item.ExactMoveScopeVersion == 2) ||
                !IsOptionalDisplayLabel(item.TargetDisplayName, fullWidth && item.ExactMoveScopeVersion == 2) ||
                !IsValidMoveScope(item, fullWidth)))
            return false;
        if (intent.Items.Select(item => (item.AccountId, item.MessageId, item.OperationKind))
                .Distinct().Count() != intent.Items.Count)
            return false;
        if (intent.SenderAddresses.Any(address =>
                !IsBoundedIdentity(address, 320) || !address.Contains('@') ||
                !string.Equals(address, address.ToLowerInvariant(), StringComparison.Ordinal)))
            return false;
        return intent.SenderAddresses.Distinct(StringComparer.Ordinal).Count() ==
            intent.SenderAddresses.Count;
    }

    public static bool IsValidMoveScope(CleaningOperationBatchIntentItem item, bool fullWidth = false)
    {
        if (item.ExactMoveScopeVersion == 0)
            return item.ExpectedLocalIncarnationToken is null &&
                   item.ExpectedMoveRoute is null &&
                   !item.ExpectsProviderReplay &&
                   item.SelectedQueueWriterIdentity is null &&
                   item.PlannedSkipReason == CleaningMovePlannedSkipReason.None;
        if (item.ExactMoveScopeVersion == 3)
            return IsOptionalIdentity(item.ExpectedLocalIncarnationToken, 2_048) &&
                   item.TargetFolderId is null && item.TargetLabelId is null &&
                   item.TargetProviderPath is null && item.TargetDisplayName is null &&
                   item.ExpectedMoveRoute is null && !item.ExpectsProviderReplay &&
                   item.SelectedQueueWriterIdentity is null &&
                   item.OperationKind == nameof(MessageOperationKind.Move) &&
                   item.PlannedSkipReason != CleaningMovePlannedSkipReason.None &&
                   Enum.IsDefined(item.PlannedSkipReason);
        if (item.ExactMoveScopeVersion != 2 ||
            item.PlannedSkipReason != CleaningMovePlannedSkipReason.None ||
            !IsBoundedIdentity(item.ExpectedLocalIncarnationToken, 2_048) ||
            !IsValidFolderReference(item.TargetFolderId, fullWidth) ||
            item.TargetLabelId is not null ||
            !IsValidFolderReference(item.TargetProviderPath, fullWidth) ||
            !IsValidDisplayLabel(item.TargetDisplayName, fullWidth) ||
            item.ExpectedMoveRoute is not { } route ||
            !IsValidFolderReference(route.SourceFolderId, fullWidth) ||
            !Enum.IsDefined(route.SourceFolderKind) ||
            !IsValidFolderReference(route.SourceFolderProviderPath, fullWidth) ||
            !IsBoundedIdentity(route.SourceProviderMessageId, 2_048) ||
            !Enum.IsDefined(route.DestinationFolderKind) ||
            !string.Equals(route.DestinationFolderProviderPath,
                item.TargetProviderPath, StringComparison.Ordinal) ||
            item.ExpectsProviderReplay != (item.SelectedQueueWriterIdentity is not null))
            return false;

        var expectedKind = route.DestinationFolderKind switch
        {
            WellKnownFolder.Trash => MessageOperationKind.Delete,
            WellKnownFolder.Archive => MessageOperationKind.Archive,
            _ => MessageOperationKind.Move
        };
        if (!string.Equals(item.OperationKind, expectedKind.ToString(), StringComparison.Ordinal))
            return false;
        if (item.SelectedQueueWriterIdentity is not { } writer) return true;
        return IsValidSelectedQueueWriter(writer, item.AccountId);
    }

    // Shared value grammar only. The original retained issuer still supplies
    // actual selected-account admission at each queue insertion.
    public static bool IsValidSelectedQueueWriter(QueueCreationIdentity writer, string accountId) =>
               string.Equals(writer.AccountId, accountId, StringComparison.Ordinal) &&
               IsBoundedIdentity(writer.AccountIncarnationId, 2_048) &&
               (writer.ProviderKind is MailProviderKind.ImapSmtp or MailProviderKind.Gmail or
                   MailProviderKind.MicrosoftGraph) &&
               IsBoundedIdentity(writer.PrimaryAddress, 320) &&
               IsOptionalIdentity(writer.PrincipalIssuer, 2_048) &&
               IsOptionalIdentity(writer.PrincipalSubject, 2_048) &&
               IsOptionalIdentity(writer.PrincipalTenantId, 2_048) &&
               IsOptionalIdentity(writer.ImapWriterGeneration, 2_048) &&
               IsOptionalIdentity(writer.ImapAuthorityDigest, 2_048);

    public static bool IsValidFolderReference(string? value, bool fullWidth) => fullWidth
        ? OriginalCleaningDurableFormat.IsFolderReference(value) : IsBoundedIdentity(value, 2_048);
    public static bool IsOptionalFolderReference(string? value, bool fullWidth) => value is null || IsValidFolderReference(value, fullWidth);
    public static bool IsValidDisplayLabel(string? value, bool fullWidth) => fullWidth
        ? OriginalCleaningDurableFormat.IsLiteralLabel(value) : IsBoundedIdentity(value, 512);
    public static bool IsOptionalDisplayLabel(string? value, bool fullWidth) => value is null || IsValidDisplayLabel(value, fullWidth);

    // Emit the oldest supported schema for the actual retained content. Missing
    // files keep the original 2/3 defaults; unknown versions never reach writes.
    // No new file, key or namespace is created.
    public static int IntentSchemaFor(IEnumerable<CleaningOperationBatchActiveIntent> intents) =>
        intents.Any(intent => intent.CurrentActionsPlan is not null) ? MailSubscriptionCurrentActionsFormat.IntentSchema :
        intents.Any(intent=>intent.CohortLink is not null) ? MailCleaningCohortStorageFormat.LinkedIntentSchema :
        intents.All(intent => IsValidIntent(intent)) ? LegacyIntentSchemaVersion : CurrentIntentSchemaVersion;
    public static int HistorySchemaFor(IEnumerable<CleaningOperationBatchRecord> batches) =>
        batches.Any(batch => batch.CurrentActionsReceipt is not null) ? MailSubscriptionCurrentActionsFormat.HistorySchema :
        batches.Any(batch=>batch.CohortLink is not null) ? MailCleaningCohortStorageFormat.LinkedHistorySchema :
        batches.Any(batch => batch.Items.Any(item => item.OriginalReplayWitness is
            { Version: OriginalCleaningDurableFormat.ReplayWitnessVersion }))
            ? CurrentSchemaVersion : LegacyHistorySchemaVersion;

    public static int ScopeEntryCount(CleaningOperationBatchActiveIntent intent) =>
        intent.CurrentActionsPlan is { } current ? current.Rows.Count + (intent.ApprovedAccountIds?.Count ?? 0) :
        intent.Items.Count + intent.SenderAddresses.Count +
        (intent.ApprovedAccountIds?.Count ?? 0);

    public static bool IsCanonicalBatchId(string? value) =>
        Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty &&
        string.Equals(id.ToString("N"), value, StringComparison.Ordinal);

    public static bool IsBoundedIdentity(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum &&
        string.Equals(value, value.Trim(), StringComparison.Ordinal) &&
        !value.Any(char.IsControl);

    public static bool IsOptionalIdentity(string? value, int maximum) =>
        value is null || IsBoundedIdentity(value, maximum);

    public static bool SameIntent(
        CleaningOperationBatchActiveIntent first,
        CleaningOperationBatchActiveIntent second) =>
        string.Equals(first.Id, second.Id, StringComparison.Ordinal) &&
        first.AdmittedAtUtc == second.AdmittedAtUtc &&
        MailSubscriptionCurrentActionsFormat.SamePlan(first.CurrentActionsPlan, second.CurrentActionsPlan) &&
        MailCleaningCohortStorageFormat.SameLink(first.CohortLink,second.CohortLink) &&
        string.Equals(first.GroupId, second.GroupId, StringComparison.Ordinal) &&
        string.Equals(first.GroupTitle, second.GroupTitle, StringComparison.Ordinal) &&
        string.Equals(first.ActionKey, second.ActionKey, StringComparison.Ordinal) &&
        string.Equals(first.ActionLabel, second.ActionLabel, StringComparison.Ordinal) &&
        first.Items.SequenceEqual(second.Items) &&
        first.SenderAddresses.SequenceEqual(second.SenderAddresses, StringComparer.Ordinal) &&
        (first.ApprovedAccountIds is null
            ? second.ApprovedAccountIds is null
            : second.ApprovedAccountIds is not null &&
              first.ApprovedAccountIds.SequenceEqual(second.ApprovedAccountIds,
                  StringComparer.Ordinal));

    public static bool SameIntentDocument(
        CleaningOperationBatchActiveIntentDocument first,
        CleaningOperationBatchActiveIntentDocument second) =>
        first.SchemaVersion == second.SchemaVersion &&
        first.Intents.Count == second.Intents.Count &&
        first.Intents.Zip(second.Intents).All(pair => SameIntent(pair.First, pair.Second));
}
