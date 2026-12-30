using System.Security.Cryptography;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using static Tapal.Core.Contracts.OriginalCleaningBatchPolicy;

namespace Tapal.App.Services;

public sealed class CleaningOperationBatchStore : IOriginalCleaningBatchPublicationIssuer
{
    public const int CurrentSchemaVersion = OriginalCleaningDurableFormat.HistoryDocumentSchema;
    public const int CurrentIntentSchemaVersion = OriginalCleaningDurableFormat.IntentDocumentSchema;
    private const int LegacyHistorySchemaVersion = OriginalCleaningBatchPolicy.LegacyHistorySchemaVersion;
    private const int LegacyIntentSchemaVersion = OriginalCleaningBatchPolicy.LegacyIntentSchemaVersion;

    private const int MaxPersistedBatches = OriginalCleaningBatchPolicy.MaximumPersistedBatches;
    private const int MaxActiveIntents = OriginalCleaningBatchPolicy.MaximumActiveIntents;
    internal const int MaxActiveScopeEntries = OriginalCleaningBatchPolicy.MaximumActiveScopeEntries;
    private const int MaxHistoryFileBytes = 16 * 1024 * 1024;
    private const int MaxIntentFileBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = OriginalCleaningBatchJson.CreateHistoryOptions();
    private static readonly JsonSerializerOptions IntentJsonOptions = OriginalCleaningBatchJson.CreateIntentOptions();

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly EncryptedPrivateJsonFileStore intentFileStore;
    private readonly string batchPath;
    private readonly string intentPath;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public CleaningOperationBatchStore(IPlatformServices platformServices)
    {
        batchPath = Path.Combine(platformServices.Paths.ConfigDirectory, "cleaning-operation-batches.json");
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            batchPath,
            "tapal.cleaning-operation-batches.key.v1",
            "Tapal.CleaningOperationBatches.v1",
            actualProfileOwner: this);
        intentPath = Path.Combine(platformServices.Paths.ConfigDirectory,
            "cleaning-operation-batch-intents.json");
        intentFileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            intentPath,
            "tapal.cleaning-operation-batch-intents.key.v1",
            "Tapal.CleaningOperationBatchIntents.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlyList<CleaningOperationBatchRecord>> ListRecentAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListRecentAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<CleaningOperationBatchRecord>> ListRecentAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        await using var lease = await MailRuleDocumentLease.AcquireAsync(batchPath, cancellationToken, this);
        using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
            return await ListRecentUnlockedAsync(cancellationToken);
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    private async Task<IReadOnlyList<CleaningOperationBatchRecord>> ListRecentUnlockedAsync(
        CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<CleaningOperationBatchDocument>(
            OriginalCleaningBatchJson.TypeInfo<CleaningOperationBatchDocument>(JsonOptions),
            IsValidHistoryDocument,
            legacyMigration: null,
            cancellationToken: cancellationToken,
            maximumFileBytes: MaxHistoryFileBytes,
            fixedTypeInfoSelector:raw=>OriginalCleaningBatchJson.SelectSourceTypeInfo<CleaningOperationBatchDocument>(raw,JsonOptions));
        return document is not null
            ? document.Batches
                .OrderByDescending(batch => batch.CompletedAtUtc)
                .Take(MaxPersistedBatches)
                .ToArray()
            : [];
    }

    public Task<CleaningOperationBatchRecord> SaveAsync(
        CleaningOperationBatchRecord batch,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(batch, cancellationToken), cancellationToken);

    private async Task<CleaningOperationBatchRecord> SaveAsyncProfileDocumentCore2(
        CleaningOperationBatchRecord batch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if(batch.CohortLink is not null || batch.CurrentActionsReceipt is not null)
            throw new InvalidOperationException("A linked Cleaning receipt requires its retained original publication.");
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var lease = await MailRuleDocumentLease.AcquireAsync(batchPath, cancellationToken, this);
            using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
                var existingHistory = await ListRecentUnlockedAsync(cancellationToken);
                var existingReceipt = existingHistory.FirstOrDefault(existing =>
                    string.Equals(existing.Id, batch.Id, StringComparison.Ordinal));
                if (existingReceipt is not null)
                {
                    if (!SameBatch(existingReceipt, batch))
                        throw new InvalidDataException("A finalized Cleaning batch receipt is immutable.");
                    return existingReceipt;
                }
                var batches = existingHistory
                    .Prepend(batch)
                    .OrderByDescending(existing => existing.CompletedAtUtc)
                    .Take(MaxPersistedBatches)
                    .ToArray();

                var document = new CleaningOperationBatchDocument(HistorySchemaFor(batches), batches);
                await fileStore.SaveAsync(
                    document,
                    OriginalCleaningBatchJson.TypeInfoForValue(document,JsonOptions),
                    cancellationToken,
                    MaxHistoryFileBytes);
                return batch;
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    /// <summary>
    /// Retains an exact frozen scope before effects. A returned admission proves
    /// encrypted publication and exact readback in the current running system.
    /// The underlying atomic writer flushes the file but does not fsync the
    /// parent directory; this is not a power-loss durability guarantee.
    /// Callers must hold all effects on an exception, including an ambiguous
    /// save/readback failure, and must never replay an AlreadyPresent intent.
    /// </summary>
    public Task<CleaningOperationBatchAdmissionResult> AdmitAsync(
        CleaningOperationBatchActiveIntent proposed,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => AdmitAsyncProfileDocumentCore3(proposed, cancellationToken), cancellationToken);

    private Task<CleaningOperationBatchAdmissionResult> AdmitAsyncProfileDocumentCore3(
        CleaningOperationBatchActiveIntent proposed,
        CancellationToken cancellationToken) => AdmitCoreAsync(proposed, cancellationToken, fullWidthExactMove: false);

    private async Task<CleaningOperationBatchAdmissionResult> AdmitCoreAsync(
        CleaningOperationBatchActiveIntent proposed, CancellationToken cancellationToken, bool fullWidthExactMove)
    {
        var intent = fullWidthExactMove ? SnapshotAndValidateExactMove(proposed) : SnapshotAndValidate(proposed);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var lease = await MailRuleDocumentLease.AcquireAsync(batchPath, cancellationToken, this);
            using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
                return await AdmitUnlockedAsync(intent,cancellationToken,linkedStore:null);
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally
        {
            mutationGate.Release();
        }
    }


    private async Task<CleaningOperationBatchAdmissionResult> AdmitUnlockedAsync(
        CleaningOperationBatchActiveIntent intent,CancellationToken cancellationToken,
        IOriginalMailingListFrozenCohortStore? linkedStore,
        OriginalSubscriptionCompletionCoverage? completionCoverage = null)
    {
        var history = await ReadHistoryForAdmissionUnlockedAsync(cancellationToken);
        if (history.Batches.Any(batch => string.Equals(batch.Id, intent.Id, StringComparison.Ordinal)))
            throw new InvalidOperationException("The Cleaning Assistant batch ID already has a final receipt.");

        var current = await ReadIntentsUnlockedAsync(cancellationToken);
        var existing = current.Intents.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, intent.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (!SameIntent(existing, intent))
                throw new InvalidDataException("The Cleaning Assistant batch ID has a different retained scope.");
            return new CleaningOperationBatchAdmissionResult(existing, NewlyAdmitted: false);
        }

        // An unresolved batch can have committed an effect even when its
        // final receipt is absent. A fresh ID must not bypass that hold for
        // the same selected row or normalized sender.
        if (current.Intents.Any(existingIntent => ScopesOverlap(existingIntent, intent)))
            throw new InvalidOperationException(
                "A Cleaning Assistant action for this selected scope is still active. Review its retained intent before another action.");

        if (current.Intents.Count >= MaxActiveIntents ||
            current.Intents.Sum(ScopeEntryCount) + ScopeEntryCount(intent) > MaxActiveScopeEntries)
            throw new InvalidOperationException("The Cleaning Assistant active-intent capacity is full.");

        if(frozenCohortStore is { } actualFrozen &&
            await actualFrozen.HasUnfinishedOriginalCleaningFrozenOverlapAsync(intent,cancellationToken))
            throw new InvalidOperationException("An original linked Cleaning child for this scope is still settling.");
        if(linkedStore is not null)
        {
            if(intent.CurrentActionsPlan is { } plan)
            {
                var publication=RequireFrozenPublication(frozenPublication.Value ??
                    throw new InvalidOperationException("The live original subscription publisher is required."));
                if(!ReferenceEquals(publication.Store,linkedStore) || !ReferenceEquals(publication.Intent,intent))
                    throw new InvalidDataException("The original subscription command owner changed.");
                OriginalMailingListFrozenActionBatch reserved;
                if (completionCoverage is null)
                    reserved=await RequireCurrentActionsStore(linkedStore)
                        .ReserveOriginalMailingListCurrentActionBatchAsync(intent,cancellationToken);
                else
                {
                    if (!completionCoverage.MatchesProposed(intent) || linkedStore is not IClaimedProviderCompletionStore completionStore)
                        throw new InvalidDataException("The original completion notification scope changed.");
                    reserved=await completionStore.ReserveOriginalSubscriptionCompletionBatchAsync(
                        intent,completionCoverage,cancellationToken);
                }
                if(!SameIntent(reserved.Intent,intent) || reserved.IntentFingerprint!=publication.Fingerprint ||
                    !MailSubscriptionCurrentActionsFormat.SameLink(reserved.Link,plan.Link))
                    throw new InvalidDataException("The complete original subscription reservation changed.");
            }
            else await linkedStore.ReserveOriginalMailingListFrozenBatchAsync(intent.CohortLink ??
                throw new InvalidDataException("The exact linked child is missing."),intent,cancellationToken);
        }
        IReadOnlyList<CleaningOperationBatchActiveIntent> nextIntents = [.. current.Intents, intent];
        var next = new CleaningOperationBatchActiveIntentDocument(
            IntentSchemaFor(nextIntents), nextIntents);
        await intentFileStore.SaveAsync(next,
            OriginalCleaningBatchJson.TypeInfoForValue(next,IntentJsonOptions),
            cancellationToken, MaxIntentFileBytes);

        // Read even after cancellation following publication. No effect is
        // admitted until this exact ID and scope are proved under the lease.
        var observed = await ReadIntentsUnlockedAsync(CancellationToken.None);
        var retained = observed.Intents.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, intent.Id, StringComparison.Ordinal));
        if (retained is null || !SameIntentDocument(observed, next))
            throw new InvalidDataException("The Cleaning Assistant intent publication could not be verified.");
        return new CleaningOperationBatchAdmissionResult(retained, NewlyAdmitted: true);
    }

    /// <summary>
    /// Admission for a new action. An identical retained ID is a recovery hold,
    /// never permission to repeat an effect.
    /// </summary>
    public Task<CleaningOperationBatchActiveIntent> AdmitNewAsync(
        CleaningOperationBatchActiveIntent proposed, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => AdmitNewAsyncProfileDocumentCore4(proposed, cancellationToken), cancellationToken);

    private async Task<CleaningOperationBatchActiveIntent> AdmitNewAsyncProfileDocumentCore4(
        CleaningOperationBatchActiveIntent proposed, CancellationToken cancellationToken)
    {
        var admission = await AdmitAsync(proposed, cancellationToken);
        return RequireNewAdmission(admission);
    }

    /// <summary>
    /// Admission for a fully resolved, row-incarnation-bound move plan. Legacy
    /// v1 intents remain readable recovery holds, never execution authority.
    /// Every selected row is admitted before any effect. Version 2 rows have
    /// exact destinations; version 3 rows are explicit non-executable skips.
    /// </summary>
    public Task<CleaningOperationBatchActiveIntent> AdmitNewExactMoveAsync(
        CleaningOperationBatchActiveIntent proposed, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => AdmitNewExactMoveAsyncProfileDocumentCore5(proposed, cancellationToken), cancellationToken);

    private async Task<CleaningOperationBatchActiveIntent> AdmitNewExactMoveAsyncProfileDocumentCore5(
        CleaningOperationBatchActiveIntent proposed, CancellationToken cancellationToken)
    {
        var admission = await AdmitCoreAsync(proposed, cancellationToken, fullWidthExactMove: true);
        return RequireNewAdmission(admission);
    }

    // Read-only representation DATA, not active-intent admission or membership
    // authority. The actual original admission checks current aggregate/file
    // capacity and publishes/readbacks again before the first Move.
    internal Task<CleaningExactMoveRepresentationObservation> ObserveExactMoveRepresentationAsync(
        CleaningOperationBatchActiveIntent proposed, CancellationToken cancellationToken, bool allowLinked = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CleaningOperationBatchActiveIntent snapshot;
        try { snapshot = SnapshotAndValidateExactMove(proposed,allowLinked); }
        catch (ArgumentException)
        {
            // This new observation classifies the SAME original closed shape
            // refusal. Real admission retains its original throwing semantics.
            return Task.FromResult(new CleaningExactMoveRepresentationObservation(
                null, false, false, null, MaxIntentFileBytes));
        }
        return Task.Run(async () =>
        {
            var observation = await intentFileStore.ObserveCapacityAsync(
                new CleaningOperationBatchActiveIntentDocument(IntentSchemaFor([snapshot]), [snapshot]),
                snapshot.CohortLink is null ? OriginalCleaningBatchJson.TypeInfo<CleaningOperationBatchActiveIntentDocument>(IntentJsonOptions)
                    : OriginalCleaningBatchJson.LinkedTypeInfo<CleaningOperationBatchActiveIntentDocument>(IntentJsonOptions),
                MaxIntentFileBytes, cancellationToken).ConfigureAwait(false);
            return new CleaningExactMoveRepresentationObservation(snapshot,
                observation.MetadataSupported, observation.GuaranteedFits,
                observation.EncryptedWireUpperBound, MaxIntentFileBytes);
        }, cancellationToken);
    }

    internal sealed record CleaningExactMoveRepresentationObservation(
        CleaningOperationBatchActiveIntent? Snapshot, bool MetadataSupported, bool GuaranteedFits,
        long? ConservativeEncryptedWireUpperBound, int MaximumWireBytes);

    // Same bounded encrypted-envelope observation, with the original closed
    // current-action graph. This DATA does not admit a row or a publication.
    internal Task<CleaningExactMoveRepresentationObservation> ObserveCurrentActionsRepresentationAsync(
        CleaningOperationBatchActiveIntent proposed,CancellationToken token,
        bool includeCompletionEvidence = false)
    {
        token.ThrowIfCancellationRequested();
        CleaningOperationBatchActiveIntent snapshot;
        try {snapshot=SnapshotAndValidateCurrentActions(proposed);}
        catch(ArgumentException)
        {return Task.FromResult(new CleaningExactMoveRepresentationObservation(null,false,false,null,MaxIntentFileBytes));}
        return Task.Run(async ()=>
        {
            var document=new CleaningOperationBatchActiveIntentDocument(IntentSchemaFor([snapshot]),[snapshot]);
            var observed=await intentFileStore.ObserveCapacityAsync(document,
                OriginalCleaningBatchJson.TypeInfoForValue(document,IntentJsonOptions),MaxIntentFileBytes,token).ConfigureAwait(false);
            // Original encrypted-document upper also bounds the SAME generated
            // bare intent (document adds framing/indentation). No new serializer
            // buffer, native call or fabricated successful result is needed.
            var completionFits=includeCompletionEvidence
                ? MailSubscriptionCurrentActionsFormat.GuaranteesReadCompletionAndEvidenceFromIntent(
                    observed.EncryptedWireUpperBound ?? 0,snapshot.CurrentActionsPlan!)
                : MailSubscriptionCurrentActionsFormat.GuaranteesReadCompletionFromIntent(
                    observed.EncryptedWireUpperBound ?? 0,snapshot.CurrentActionsPlan!);
            return new CleaningExactMoveRepresentationObservation(snapshot,observed.MetadataSupported,
                observed.GuaranteedFits && completionFits,observed.EncryptedWireUpperBound,MaxIntentFileBytes);
        },token);
    }

    internal static bool SameExactMoveRepresentation(
        CleaningOperationBatchActiveIntent first, CleaningOperationBatchActiveIntent second) =>
        SameIntent(first, second);

    /// <summary>
    /// Write and verify the encrypted v1 final history before retiring its
    /// active intent. Retry with the same exact batch after an ambiguous write:
    /// a matching history receipt completes retirement for settled effects;
    /// an unconfirmed effect keeps its active intent as a recovery hold.
    /// A different receipt or missing intent never authorizes re-execution.
    /// </summary>
    public Task<CleaningOperationBatchRecord> FinalizeAdmittedAsync(
        CleaningOperationBatchRecord proposed, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => FinalizeAdmittedAsyncProfileDocumentCore6(proposed, cancellationToken), cancellationToken);

    private async Task<CleaningOperationBatchRecord> FinalizeAdmittedAsyncProfileDocumentCore6(
        CleaningOperationBatchRecord proposed, CancellationToken cancellationToken)
    {
        if(proposed.CurrentActionsReceipt is not null)
            throw new InvalidOperationException("A subscription result requires its retained original publication.");
        var batch = SnapshotFinalBatch(proposed);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            // This one lease covers both encrypted documents for cooperating
            // writers; their two file replacements are not one atomic write.
            await using var lease = await MailRuleDocumentLease.AcquireAsync(batchPath, cancellationToken, this);
            using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
                return await FinalizeUnlockedAsync(batch,cancellationToken,linkedPublication:null);
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
        }
        finally
        {
            mutationGate.Release();
        }
    }


    private async Task<CleaningOperationBatchRecord> FinalizeUnlockedAsync(CleaningOperationBatchRecord batch,
        CancellationToken cancellationToken,FrozenCleaningPublication? linkedPublication)
    {
        var history = await ReadHistoryForAdmissionUnlockedAsync(cancellationToken);
        var intents = await ReadIntentsUnlockedAsync(cancellationToken);
        var existing = history.Batches.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, batch.Id, StringComparison.Ordinal));
        var intent = intents.Intents.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, batch.Id, StringComparison.Ordinal));
        if (existing is null && intent is null)
            throw new InvalidOperationException(
                "This Cleaning Assistant batch has neither an active intent nor a final receipt.");
        if (intent is not null) RequireFinalScope(intent, batch);
        var currentReceiptPublication=linkedPublication?.CurrentPlan is not null && batch.CurrentActionsReceipt is not null;
        if(existing is not null && !SameBatch(existing,batch) &&
            !(currentReceiptPublication && existing.CurrentActionsReceipt is not null))
            throw new InvalidDataException("The Cleaning Assistant batch ID already has a different final receipt.");

        if(linkedPublication is not null)
        {
            if(linkedPublication.CurrentPlan is not null)
            {
                PrepareCurrentReceiptCandidate(linkedPublication,batch);
                OriginalMailingListFrozenActionBatch known;
                try {known=await RequireCurrentActionsStore(linkedPublication.Store)
                    .RetainOriginalMailingListCurrentActionReceiptAsync(linkedPublication,batch,CancellationToken.None);}
                catch(MailSubscriptionCurrentActionBatchAcknowledgedCleanupException acknowledged)
                {
                    linkedPublication.DataSettlementHeld=true;linkedPublication.AllowsEffects=false;
                    try {RetainKnownCurrentReceipt(linkedPublication,acknowledged.KnownBatch);}
                    catch(Exception mismatch) {throw new AggregateException(acknowledged,mismatch);}
                    throw;
                }
                catch(MailSubscriptionCurrentActionBatchCommitUncertainException uncertain)
                {
                    linkedPublication.DataSettlementHeld=true;linkedPublication.AllowsEffects=false;
                    var plan=linkedPublication.CurrentPlan!;
                    if(uncertain.CohortId!=plan.Link.CohortId || uncertain.BatchId!=plan.Link.BatchId ||
                        uncertain.IntentFingerprint is { } intended && intended!=linkedPublication.Fingerprint ||
                        uncertain.ReceiptFingerprint is { } result && result!=linkedPublication.PendingCurrentReceiptFingerprint)
                        throw new AggregateException(uncertain,new InvalidDataException("The unconfirmed Data request differs from its retained candidate."));
                    throw;
                }
                catch
                {
                    linkedPublication.DataSettlementHeld=true;linkedPublication.AllowsEffects=false;throw;
                }
                RetainKnownCurrentReceipt(linkedPublication,known);
                // Provider/member state may have advanced while this original
                // Data task was running. Persist and return its acknowledged
                // receipt, never the older local proposal.
                batch=linkedPublication.ActualReceipt ?? throw CurrentReceiptAcknowledgementMismatch(linkedPublication);
            }
            else
            {
                linkedPublication.ActualReceipt=batch;
                await linkedPublication.Store.RetainOriginalMailingListFrozenReceiptAsync(linkedPublication,batch,CancellationToken.None);
            }
        }
        var replaceCurrentReceipt=existing is not null && !SameBatch(existing,batch);
        if(replaceCurrentReceipt)
        {
            if(!currentReceiptPublication || existing!.CurrentActionsReceipt is null || batch.CurrentActionsReceipt is null)
                throw new InvalidDataException("The Cleaning Assistant batch ID already has a different final receipt.");
            RequireMonotonicCurrentActionsReceipt(existing,batch);
        }
        if (existing is null || replaceCurrentReceipt)
        {
            var nextBatches = (replaceCurrentReceipt ? history.Batches.Where(candidate=>candidate.Id!=batch.Id) : history.Batches)
                .Prepend(batch)
                .OrderByDescending(candidate => candidate.CompletedAtUtc)
                .Take(MaxPersistedBatches)
                .ToArray();
            if (!nextBatches.Any(candidate =>
                    string.Equals(candidate.Id, batch.Id, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    "The final receipt falls outside retained Cleaning Assistant history.");
            if(linkedPublication is not null)
                nextBatches=await FitLinkedHistoryUnlockedAsync(nextBatches,batch,linkedPublication.Store,cancellationToken);
            var nextHistory = new CleaningOperationBatchDocument(HistorySchemaFor(nextBatches), nextBatches);
            await fileStore.SaveAsync(nextHistory,
                OriginalCleaningBatchJson.TypeInfoForValue(nextHistory,JsonOptions),
                cancellationToken, MaxHistoryFileBytes);
            // A cancellation after publication cannot turn an unverified
            // save into authority to remove the only active attempt marker.
            var observedHistory = await ReadHistoryForAdmissionUnlockedAsync(CancellationToken.None);
            if (!SameHistoryDocument(observedHistory, nextHistory))
                throw new InvalidDataException(
                    "The Cleaning Assistant final history publication could not be verified.");
        }

        // Unknown effects retain the overlap hold even after their final
        // review receipt is visible. A new batch ID cannot retry them.
        if (intent is not null && batch.UnconfirmedCount == 0 && !batch.CleanupHeld &&
            (batch.CurrentActionsReceipt is null || !HasCurrentActionsReceiptDebt(batch)) &&
            (linkedPublication is null || !linkedPublication.DataSettlementHeld))
        {
            var nextIntents = new CleaningOperationBatchActiveIntentDocument(
                IntentSchemaFor(intents.Intents.Where(candidate =>
                    !string.Equals(candidate.Id, batch.Id, StringComparison.Ordinal))),
                intents.Intents.Where(candidate =>
                    !string.Equals(candidate.Id, batch.Id, StringComparison.Ordinal)).ToArray());
            await intentFileStore.SaveAsync(nextIntents,
                OriginalCleaningBatchJson.TypeInfoForValue(nextIntents,IntentJsonOptions),
                CancellationToken.None, MaxIntentFileBytes);
            var observedIntents = await ReadIntentsUnlockedAsync(CancellationToken.None);
            if (!SameIntentDocument(observedIntents, nextIntents))
                throw new InvalidDataException(
                    "The Cleaning Assistant active-intent retirement could not be verified.");
            if(linkedPublication is not null)linkedPublication.FileRetirementKnown=true;
        }
        return currentReceiptPublication ? batch : existing ?? batch;
    }

    public Task<IReadOnlyList<CleaningOperationBatchActiveIntent>> ListActiveIntentsAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListActiveIntentsAsyncProfileDocumentCore7(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<CleaningOperationBatchActiveIntent>> ListActiveIntentsAsyncProfileDocumentCore7(
        CancellationToken cancellationToken)
    {
        await using var lease = await MailRuleDocumentLease.AcquireAsync(batchPath, cancellationToken, this);
        using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
            return (await ReadIntentsUnlockedAsync(cancellationToken)).Intents;
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    public Task<CleaningOperationBatchActiveIntent?> ReadActiveIntentAsync(
        string batchId,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReadActiveIntentAsyncProfileDocumentCore8(batchId, cancellationToken), cancellationToken);

    private async Task<CleaningOperationBatchActiveIntent?> ReadActiveIntentAsyncProfileDocumentCore8(
        string batchId,
        CancellationToken cancellationToken)
    {
        if (!IsCanonicalBatchId(batchId))
            throw new ArgumentException("A canonical Cleaning Assistant batch ID is required.", nameof(batchId));
        await using var lease = await MailRuleDocumentLease.AcquireAsync(batchPath, cancellationToken, this);
        using var profileDocumentExecution = lease.EnterProfileExecution();
        try
        {
            return (await ReadIntentsUnlockedAsync(cancellationToken)).Intents.FirstOrDefault(intent =>
                string.Equals(intent.Id, batchId, StringComparison.Ordinal));
        }
        catch (Exception documentBodyFailure)
        {
            lease.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }

    private async Task<CleaningOperationBatchDocument> ReadHistoryForAdmissionUnlockedAsync(
        CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<CleaningOperationBatchDocument>(
            OriginalCleaningBatchJson.TypeInfo<CleaningOperationBatchDocument>(JsonOptions),
            candidate => IsValidHistorySchema(candidate) &&
                candidate.Batches is { Count: <= MaxPersistedBatches } &&
                candidate.Batches.All(batch => batch is not null &&
                    !string.IsNullOrWhiteSpace(batch.Id) && batch.Id.Length <= 128 &&
                    batch.Items is { Count: <= MaxActiveScopeEntries } &&
                    batch.UnconfirmedCount is >= 0 and <= MaxActiveScopeEntries &&
                    batch.Items.All(item => item is not null &&
                        IsBoundedIdentity(item.AccountId, 2_048) &&
                        IsBoundedIdentity(item.MessageId, 2_048) &&
                        IsBoundedIdentity(item.OperationKind, 128) &&
                        item.Detail is not null &&
                        (item.QueueOperationId is null || item.QueueOperationId.Length <= 2_048) &&
                        ValidReplayWitness(item, candidate.SchemaVersion is CurrentSchemaVersion or MailCleaningCohortStorageFormat.LinkedHistorySchema or MailSubscriptionCurrentActionsFormat.HistorySchema))) &&
                candidate.Batches.Select(batch => batch.Id).Distinct(StringComparer.Ordinal).Count() ==
                    candidate.Batches.Count,
            static (_, _) => Task.CompletedTask,
            cancellationToken,
            MaxHistoryFileBytes,
            fixedTypeInfoSelector:raw=>OriginalCleaningBatchJson.SelectSourceTypeInfo<CleaningOperationBatchDocument>(raw,JsonOptions));
        return document ?? new CleaningOperationBatchDocument(LegacyHistorySchemaVersion, []);
    }

    private async Task<CleaningOperationBatchActiveIntentDocument> ReadIntentsUnlockedAsync(
        CancellationToken cancellationToken)
    {
        RejectIntentSymlink();
        await RequireEncryptedIntentEnvelopeAsync(cancellationToken);
        var document = await intentFileStore.LoadAsync<CleaningOperationBatchActiveIntentDocument>(
            OriginalCleaningBatchJson.TypeInfo<CleaningOperationBatchActiveIntentDocument>(IntentJsonOptions),
            IsValidIntentDocument,
            static (_, _) => Task.CompletedTask,
            cancellationToken,
            MaxIntentFileBytes,
            fixedTypeInfoSelector:raw=>OriginalCleaningBatchJson.SelectSourceTypeInfo<CleaningOperationBatchActiveIntentDocument>(raw,IntentJsonOptions));
        RejectIntentSymlink();
        return document ?? new CleaningOperationBatchActiveIntentDocument(LegacyIntentSchemaVersion, []);
    }

    private async Task RequireEncryptedIntentEnvelopeAsync(CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                await RequireEncryptedIntentEnvelopeAsyncWithOwnedBuffers(cancellationToken, buffers);
                return;
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        byte[]? bytes = null;
        try
        {
            await using var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(intentPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
            var stream = streamOwner.Actual;
            try
            {
                if (stream.Length is <= 0 or > MaxIntentFileBytes)
                    throw new InvalidDataException("The Cleaning Assistant intent document is empty or too large.");
                bytes = new byte[checked((int)stream.Length)];
                await stream.ReadExactlyAsync(bytes, cancellationToken);
                using var jsonOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(bytes));
                var json = jsonOwner.Actual;
                try
                {
                    if (json.RootElement.ValueKind != JsonValueKind.Object ||
                        !json.RootElement.TryGetProperty("envelopeVersion", out _))
                        throw new InvalidDataException("The Cleaning Assistant intent document is not encrypted.");
                }
                catch (Exception documentBodyFailure)
                {
                    jsonOwner.RecordBodyFailure(documentBodyFailure);
                    throw;
                }
            }
            catch (Exception documentBodyFailure)
            {
                streamOwner.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The Cleaning Assistant intent document is malformed.", exception);
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void RejectIntentSymlink()
    {
        if (new FileInfo(intentPath).LinkTarget is not null)
            throw new IOException("The Cleaning Assistant intent file cannot be a symbolic link.");
    }

    private async Task RequireEncryptedIntentEnvelopeAsyncWithOwnedBuffers(
        CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        byte[]? bytes = null;
        try
        {
            await using var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(intentPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
            var stream = streamOwner.Actual;
            try
            {
                if (stream.Length is <= 0 or > MaxIntentFileBytes)
                    throw new InvalidDataException("The Cleaning Assistant intent document is empty or too large.");
                bytes = buffers.Produce(() => new byte[checked((int)stream.Length)]);
                await stream.ReadExactlyAsync(bytes, cancellationToken);
                using var jsonOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(bytes));
                var json = jsonOwner.Actual;
                try
                {
                    if (json.RootElement.ValueKind != JsonValueKind.Object ||
                        !json.RootElement.TryGetProperty("envelopeVersion", out _))
                        throw new InvalidDataException("The Cleaning Assistant intent document is not encrypted.");
                }
                catch (Exception documentBodyFailure)
                {
                    jsonOwner.RecordBodyFailure(documentBodyFailure);
                    throw;
                }
            }
            catch (Exception documentBodyFailure)
            {
                streamOwner.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException exception)
        {
            var classified = new InvalidDataException("The Cleaning Assistant intent document is malformed.", exception);
            buffers.RecordBodyFailure(classified); throw classified;
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            if (bytes is not null) buffers.Clear(bytes);
        }
    }

    private IOriginalMailingListFrozenCohortStore? frozenCohortStore;
    private readonly AsyncLocal<FrozenCleaningPublication?> frozenPublication=new();

    public void BindOriginalMailingListFrozenCohortStore(IOriginalMailingListFrozenCohortStore actualStore)
    {
        ArgumentNullException.ThrowIfNull(actualStore);
        var old=Interlocked.CompareExchange(ref frozenCohortStore,actualStore,null);
        if(old is not null && !ReferenceEquals(old,actualStore))
            throw new InvalidOperationException("A different original frozen Cleaning store is already bound.");
    }

    private sealed class FrozenCleaningPublication(CleaningOperationBatchStore owner,
        IOriginalMailingListFrozenCohortStore store,CleaningOperationBatchActiveIntent intent,string fingerprint)
        :IRetainedOriginalCleaningBatchPublication
    {
        internal CleaningOperationBatchStore Owner {get;}=owner;
        internal IOriginalMailingListFrozenCohortStore Store {get;}=store;
        internal CleaningOperationBatchActiveIntent Intent {get;}=intent;
        internal string Fingerprint {get;}=fingerprint;
        internal OriginalCleaningCohortBatchLink Link=>Intent.CohortLink ?? throw new InvalidDataException("The original child link is unavailable.");
        internal MailSubscriptionCurrentActionPlan? CurrentPlan=>Intent.CurrentActionsPlan;
        internal bool FilePublicationKnown,FileRetirementKnown,PhysicalSettlementKnown,AllowsEffects,Ended,DataSettlementHeld;
        internal bool FileMutationActive;
        internal CleaningOperationBatchRecord? ActualReceipt;
        internal CleaningOperationBatchRecord? PendingCurrentReceipt;
        internal string? PendingCurrentReceiptFingerprint;
        internal bool CurrentFinalReceiptKnown;
        internal readonly List<OriginalCleaningCohortRowSettlement> Settlements=new(MailCleaningCohortStorageFormat.MaximumChildRows);
        internal readonly List<MailSubscriptionCurrentActionRowSettlement>? CurrentSettlements=
            intent.CurrentActionsPlan is null?null:new(MailSubscriptionCurrentActionsFormat.MaximumRows);
        internal readonly Dictionary<long,CurrentActionEntryObservation>? CurrentEntries=
            intent.CurrentActionsPlan is null?null:new();
        internal int Readers;
    }

    // Observes only the original configured Data registration Task. It is not
    // a second admission or a substitute for native member/progress checks.
    private sealed class CurrentActionEntryObservation
    {
        internal Task<OriginalMailingListFrozenActionBatch>? Task;
        internal bool RegistrationKnown,RegistrationUnconfirmed,CommitUncertain,CleanupHeld;
    }

    private sealed class RetainedFrozenCleaningOperation(FrozenCleaningPublication source):IRetainedOriginalCleaningBatchOperation
    {
        private FrozenCleaningPublication? current=source;
        private FrozenCleaningPublication Require()=>current is {Ended:false} value?value:
            throw new InvalidOperationException("The original linked Cleaning operation has retired.");
        public OriginalCleaningCohortBatchLink Link=>Require().Link;
        public CleaningOperationBatchActiveIntent Intent=>Require().Intent;
        public string IntentFingerprint=>Require().Fingerprint;
        public bool FilePublicationKnown=>Require().FilePublicationKnown;
        public bool FileRetirementKnown=>Require().FileRetirementKnown;
        public bool PhysicalSettlementKnown=>Require().PhysicalSettlementKnown;
        public bool AllowsEffects=>Require().AllowsEffects;
        public bool HasUnsettledBookkeeping=>Require().DataSettlementHeld;
        public CleaningOperationBatchRecord? ActualReceipt=>Require().ActualReceipt;
        public IReadOnlyList<OriginalCleaningCohortRowSettlement> ActualRowSettlements=>Require().Settlements.AsReadOnly();
        public void Dispose()
        {
            var value=Interlocked.Exchange(ref current,null);
            if(value is not null)Interlocked.Decrement(ref value.Readers);
        }
    }

    IRetainedOriginalCleaningBatchOperation IOriginalCleaningBatchPublicationIssuer.RetainOriginalCleaningBatch(
        IRetainedOriginalCleaningBatchPublication publication,object actualStore)
    {
        if(publication is not FrozenCleaningPublication candidate || !ReferenceEquals(candidate.Owner,this) ||
            !ReferenceEquals(candidate.Store,actualStore) || !ReferenceEquals(candidate.Store,frozenCohortStore) ||
            !ReferenceEquals(frozenPublication.Value,candidate) || candidate.Ended ||
            candidate.Intent.CohortLink is null || candidate.CurrentPlan is not null)
            throw new InvalidOperationException("The same live original Cleaning publisher is required.");
        Interlocked.Increment(ref candidate.Readers);
        return new RetainedFrozenCleaningOperation(candidate);
    }

    private sealed class RetainedSubscriptionCurrentActionOperation(FrozenCleaningPublication source)
        :IRetainedOriginalSubscriptionCurrentActionOperation
    {
        private FrozenCleaningPublication? current=source;
        private FrozenCleaningPublication Require()=>current is {Ended:false,CurrentPlan:not null} value?value:
            throw new InvalidOperationException("The original subscription operation has retired.");
        public MailSubscriptionCurrentActionPlan Plan=>Require().CurrentPlan!;
        public CleaningOperationBatchActiveIntent Intent=>Require().Intent;
        public string IntentFingerprint=>Require().Fingerprint;
        public bool FilePublicationKnown=>Require().FilePublicationKnown;
        public bool FileRetirementKnown=>Require().FileRetirementKnown;
        public bool PhysicalSettlementKnown=>Require().PhysicalSettlementKnown;
        public bool AllowsEffects=>Require().AllowsEffects;
        public bool HasUnsettledBookkeeping=>Require().DataSettlementHeld || Require().PendingCurrentReceipt is not null ||
            Require().CurrentEntries!.Values.Any(entry=>entry.RegistrationUnconfirmed || entry.CommitUncertain || entry.CleanupHeld) ||
            Require().ActualReceipt is { } receipt && HasCurrentActionsReceiptDebt(receipt);
        public CleaningOperationBatchRecord? ActualReceipt=>Require().ActualReceipt;
        public IReadOnlyList<MailSubscriptionCurrentActionRowSettlement> ActualRowSettlements=>
            Require().CurrentSettlements!.AsReadOnly();
        public void Dispose()
        {
            var value=Interlocked.Exchange(ref current,null);
            if(value is not null)Interlocked.Decrement(ref value.Readers);
        }
    }

    IRetainedOriginalSubscriptionCurrentActionOperation IOriginalCleaningBatchPublicationIssuer.RetainOriginalSubscriptionCurrentActionBatch(
        IRetainedOriginalCleaningBatchPublication publication,object actualStore)
    {
        var value=RequireFrozenPublication(publication);
        if(value.CurrentPlan is null || value.Intent.CohortLink is not null ||
            !ReferenceEquals(value.Store,actualStore) || !ReferenceEquals(value.Store,frozenCohortStore))
            throw new InvalidOperationException("The same live original subscription publisher and store are required.");
        _=RequireCurrentActionsStore(value.Store);
        Interlocked.Increment(ref value.Readers);
        return new RetainedSubscriptionCurrentActionOperation(value);
    }

    private IOriginalMailSubscriptionCurrentActionsStore RequireCurrentActionsStore(IOriginalMailingListFrozenCohortStore store) =>
        ReferenceEquals(store,frozenCohortStore) && store is IOriginalMailSubscriptionCurrentActionsStore current
            ? current : throw new InvalidOperationException("The configured original subscription store is unavailable.");

    private static void RequireCurrentBatchAcknowledgement(FrozenCleaningPublication value,
        OriginalMailingListFrozenActionBatch known)
    {
        if(value.CurrentPlan is not { } plan || !SameIntent(known.Intent,value.Intent) ||
            known.IntentFingerprint!=value.Fingerprint || !MailSubscriptionCurrentActionsFormat.SameLink(known.Link,plan.Link))
            throw CurrentReceiptAcknowledgementMismatch(value);
    }

    internal async Task RegisterCurrentActionEntryAsync(IRetainedOriginalCleaningBatchPublication publication,
        long ordinal,CancellationToken token)
    {
        var value=RequireFrozenPublication(publication);
        var plan=value.CurrentPlan ?? throw new InvalidDataException("The original subscription plan is unavailable.");
        var entries=value.CurrentEntries!;
        if(!value.FileMutationActive || !value.AllowsEffects || value.DataSettlementHeld || value.PendingCurrentReceipt is not null ||
            !plan.Rows.Any(row=>row.Ordinal==ordinal) || entries.Count>=plan.Rows.Count || entries.ContainsKey(ordinal))
            throw new InvalidOperationException("This original subscription entry is closed or already attempted.");
        var entry=new CurrentActionEntryObservation();
        entries.Add(ordinal,entry);
        OriginalMailingListFrozenActionBatch known;
        try
        {
            entry.Task=RequireCurrentActionsStore(value.Store).RegisterOriginalMailingListCurrentActionEntryAsync(value,ordinal,token);
            known=await entry.Task;
        }
        catch(MailSubscriptionCurrentActionBatchAcknowledgedCleanupException acknowledged)
        {
            entry.CleanupHeld=true;value.DataSettlementHeld=true;value.AllowsEffects=false;
            try
            {
                RequireCurrentBatchAcknowledgement(value,acknowledged.KnownBatch);
                entry.RegistrationKnown=true;
                RetainKnownCurrentReceipt(value,acknowledged.KnownBatch,requirePending:false);
            }
            catch(Exception mismatch) {throw new AggregateException(acknowledged,mismatch);}
            throw;
        }
        catch(MailSubscriptionCurrentActionBatchCommitUncertainException uncertain)
        {
            entry.CommitUncertain=true;entry.RegistrationUnconfirmed=true;
            value.DataSettlementHeld=true;value.AllowsEffects=false;
            if(uncertain.CohortId!=plan.Link.CohortId || uncertain.BatchId!=plan.Link.BatchId ||
                uncertain.IntentFingerprint is { } fingerprint && fingerprint!=value.Fingerprint)
                throw new AggregateException(uncertain,new InvalidDataException("The unconfirmed registration differs from its actual plan."));
            throw;
        }
        catch
        {
            entry.RegistrationUnconfirmed=true;value.DataSettlementHeld=true;value.AllowsEffects=false;
            throw;
        }
        try {RequireCurrentBatchAcknowledgement(value,known);}
        catch {entry.RegistrationUnconfirmed=true;value.DataSettlementHeld=true;value.AllowsEffects=false;throw;}
        entry.RegistrationKnown=true;
        RetainKnownCurrentReceipt(value,known,requirePending:false);
    }

    private static void PrepareCurrentReceiptCandidate(FrozenCleaningPublication value,CleaningOperationBatchRecord batch)
    {
        var fingerprint=CurrentReceiptFingerprint(batch);
        value.PendingCurrentReceipt=batch;
        value.PendingCurrentReceiptFingerprint=fingerprint;
    }

    private static string CurrentReceiptFingerprint(CleaningOperationBatchRecord batch)
    {
        var bytes=OriginalCleaningBatchJson.EncodeRetainedCurrentActionsReceipt(batch);
        try {return Convert.ToHexStringLower(SHA256.HashData(bytes));}
        finally {CryptographicOperations.ZeroMemory(bytes);}
    }

    private static void RetainKnownCurrentReceipt(FrozenCleaningPublication value,OriginalMailingListFrozenActionBatch known,
        bool requirePending=true)
    {
        RequireCurrentBatchAcknowledgement(value,known);
        if(!requirePending && known.Receipt is null)return;
        var candidate=value.PendingCurrentReceipt;
        if(known.Receipt is not {CurrentActionsReceipt: { } actual} receipt ||
            !MailCleaningCohortStorageFormat.IsHash(known.ReceiptFingerprint) ||
            !MailSubscriptionCurrentActionsFormat.SameLink(known.Link,actual.Link))
            throw CurrentReceiptAcknowledgementMismatch(value);
        if(requirePending && (candidate is not {CurrentActionsReceipt: { } proposed} ||
                value.PendingCurrentReceiptFingerprint is not {Length:64} ||
                !MailSubscriptionCurrentActionsFormat.SameLink(known.Link,proposed.Link)))
            throw CurrentReceiptAcknowledgementMismatch(value);
        try
        {
            RequireCurrentActionsFinalScope(value.Intent,receipt);
            if(CurrentReceiptFingerprint(receipt)!=known.ReceiptFingerprint)
                throw CurrentReceiptAcknowledgementMismatch(value);
            if(requirePending && !SameBatch(candidate!,receipt))
                RequireMonotonicCurrentActionsReceipt(candidate!,receipt);
            if(value.ActualReceipt is { } prior && !SameBatch(prior,receipt))
                RequireMonotonicCurrentActionsReceipt(prior,receipt);
        }
        catch {value.DataSettlementHeld=true;value.AllowsEffects=false;throw;}
        value.ActualReceipt=receipt;
        if(requirePending)
        {
            value.PendingCurrentReceipt=null;value.PendingCurrentReceiptFingerprint=null;
            value.CurrentFinalReceiptKnown=known.Phase is MailCleaningCohortBatchPhase.Settling or MailCleaningCohortBatchPhase.Settled;
        }
        if(requirePending && !value.CurrentFinalReceiptKnown)
        {value.DataSettlementHeld=true;value.AllowsEffects=false;}
        if(HasCurrentActionsReceiptDebt(receipt))
        {value.DataSettlementHeld=true;value.AllowsEffects=false;}
    }

    private static InvalidDataException CurrentReceiptAcknowledgementMismatch(FrozenCleaningPublication value)
    {
        value.DataSettlementHeld=true;value.AllowsEffects=false;
        return new InvalidDataException("The actual subscription receipt acknowledgement differs from its retained candidate.");
    }

    private async Task AcknowledgeCurrentRetirementAsync(FrozenCleaningPublication value,CancellationToken token)
    {
        OriginalMailingListFrozenActionBatch known;
        try
        {
            known=await RequireCurrentActionsStore(value.Store)
                .AcknowledgeOriginalMailingListCurrentActionRetirementAsync(value,token);
        }
        catch(MailSubscriptionCurrentActionBatchAcknowledgedCleanupException acknowledged)
        {
            value.DataSettlementHeld=true;value.PhysicalSettlementKnown=false;value.AllowsEffects=false;
            try
            {
                if(acknowledged.KnownBatch.Receipt is null)throw CurrentReceiptAcknowledgementMismatch(value);
                RetainKnownCurrentReceipt(value,acknowledged.KnownBatch,requirePending:false);
            }
            catch(Exception mismatch) {throw new AggregateException(acknowledged,mismatch);}
            throw;
        }
        catch {value.DataSettlementHeld=true;value.PhysicalSettlementKnown=false;value.AllowsEffects=false;throw;}
        if(known.Receipt is null)throw CurrentReceiptAcknowledgementMismatch(value);
        RetainKnownCurrentReceipt(value,known,requirePending:false);
        if(known.Phase!=MailCleaningCohortBatchPhase.Settled || !known.FileRetirementKnown || !known.PhysicalSettlementKnown ||
            value.ActualReceipt is not { } receipt || HasCurrentActionsReceiptDebt(receipt))
        {
            value.DataSettlementHeld=true;value.PhysicalSettlementKnown=false;value.AllowsEffects=false;
            throw new InvalidOperationException("The original subscription result still has unsettled bookkeeping.");
        }
    }

    private static bool HasCurrentActionsReceiptDebt(CleaningOperationBatchRecord batch) =>
        batch.CleanupHeld || batch.UnconfirmedCount!=0 || batch.CurrentActionsReceipt is { } receipt &&
        receipt.Rows.Any(row=>row.Read is { } read &&
            (read.LocalOutcome==MailSubscriptionReadLocalOutcome.Unconfirmed || read.CleanupHeld || read.ProviderCleanupHeld ||
             (read.LocalOutcome is MailSubscriptionReadLocalOutcome.Committed or MailSubscriptionReadLocalOutcome.AlreadyRead or
                 MailSubscriptionReadLocalOutcome.NoEffect) && !read.PhysicalSettlementKnown ||
             read.ProviderObservation is MailSubscriptionReadProviderObservation.Held or MailSubscriptionReadProviderObservation.Unconfirmed ||
             read.ProviderTerminalKnown!=read.ProviderRetirementKnown ||
             read.ProviderTerminalKnown && read.ProviderObservation==MailSubscriptionReadProviderObservation.Pending) ||
            row.Move?.State==CleaningOperationItemState.EffectUnconfirmed);

    private static bool HasCurrentActionSettlementDebt(MailSubscriptionCurrentActionRowSettlement row) =>
        row.EffectIdentityHeld || row.IssuerCleanupHeld || row.Effect.Failure is not null ||
        row.Effect.Read is {Disposition:MessageStateEffectDisposition.Unconfirmed} or {CleanupHeld:true} ||
        row.Effect.Move is {Disposition:MessageMoveEffectDisposition.Unconfirmed} or {CleanupHeld:true};

    internal async Task RetainCurrentActionRowSettlementAsync(IRetainedOriginalCleaningBatchPublication publication,
        MailSubscriptionCurrentActionRowSettlement actual,CancellationToken token)
    {
        var value=RequireFrozenPublication(publication);
        var plan=value.CurrentPlan ?? throw new InvalidDataException("The original subscription plan is unavailable.");
        var rows=value.CurrentSettlements!;
        var expected=plan.Rows.SingleOrDefault(row=>row.Ordinal==actual.Ordinal);
        if(!value.FileMutationActive || expected is null || actual.Effect.Ordinal!=actual.Ordinal ||
            !value.CurrentEntries!.TryGetValue(actual.Ordinal,out var entry) || !entry.RegistrationKnown ||
            entry.Task is {IsCompleted:false} ||
            rows.Count>=MailSubscriptionCurrentActionsFormat.MaximumRows || rows.Any(row=>row.Ordinal==actual.Ordinal) ||
            actual.Effect.Read is { } read && (expected.Read is null || read.Source!=expected.Read.Request.Source ||
                read.Kind!=MessageOperationKind.MarkRead) ||
            actual.Effect.ReadAlreadySatisfied && (expected.Read is null || actual.Effect.ActualBeforeIsRead is not true) ||
            actual.Effect.Move is { } move && (expected.Move is null || move.AccountId!=expected.AccountId || move.MessageId!=expected.MessageId))
            throw new InvalidDataException("The actual subscription row result differs from its retained entry.");
        rows.Add(actual);
        OriginalMailingListFrozenActionBatch known;
        try
        {
            known=await RequireCurrentActionsStore(value.Store).SettleOriginalMailingListCurrentActionEntryAsync(value,actual.Ordinal,token);
        }
        catch(MailSubscriptionCurrentActionBatchAcknowledgedCleanupException acknowledged)
        {
            value.DataSettlementHeld=true;value.AllowsEffects=false;
            try {RetainKnownCurrentReceipt(value,acknowledged.KnownBatch,requirePending:false);}
            catch(Exception mismatch) {throw new AggregateException(acknowledged,mismatch);}
            throw;
        }
        catch {value.DataSettlementHeld=true;value.AllowsEffects=false;throw;}
        RetainKnownCurrentReceipt(value,known,requirePending:false);
        if(HasCurrentActionSettlementDebt(actual))
        {value.DataSettlementHeld=true;value.AllowsEffects=false;}
    }

    internal Task<CleaningOperationBatchRecord> FinalizeOriginalSubscriptionCurrentActionsAsync(
        IRetainedOriginalCleaningBatchPublication publication,CleaningOperationBatchRecord proposed,CancellationToken token)
    {
        var value=RequireFrozenPublication(publication);
        if(value.CurrentPlan is null || !value.FileMutationActive || !value.FilePublicationKnown)
            throw new InvalidOperationException("The original subscription publication is unavailable.");
        var batch=SnapshotFinalCurrentActions(proposed);
        RequireCurrentActionsFinalScope(value.Intent,batch);
        // Recording an actual result is not another row effect. Closing this
        // gate cannot discard known results or require a clean-result fiction.
        value.AllowsEffects=false;
        return FinalizeUnlockedAsync(batch,token,value);
    }

    private FrozenCleaningPublication RequireFrozenPublication(IRetainedOriginalCleaningBatchPublication publication)
    {
        if(publication is not FrozenCleaningPublication value || !ReferenceEquals(value.Owner,this) ||
            !ReferenceEquals(frozenPublication.Value,value) || value.Ended)
            throw new InvalidOperationException("The same private original Cleaning publication is required.");
        return value;
    }

    // Only the actual original Cleaning row loop calls this after its FULL
    // typed row task returns, including original selected-account retirement.
    internal async Task RetainLinkedRowSettlementAsync(IRetainedOriginalCleaningBatchPublication publication,
        OriginalCleaningCohortRowSettlement actual,CancellationToken token)
    {
        var value=RequireFrozenPublication(publication);
        if(!value.AllowsEffects || value.Settlements.Count>=MailCleaningCohortStorageFormat.MaximumChildRows ||
            value.Settlements.Any(row=>row.Ordinal==actual.Ordinal) ||
            !value.Link.Attempts.Any(row=>row.Ordinal==actual.Ordinal && row.OperationId==actual.OperationId &&
                row.AccountId==actual.Effect.AccountId && row.MessageId==actual.Effect.MessageId))
            throw new InvalidDataException("The actual original child row result differs from its entry.");
        value.Settlements.Add(actual);
        try {await value.Store.SettleOriginalMailingListFrozenEntryAsync(value,actual.Ordinal,token);}
        catch {value.DataSettlementHeld=true;throw;}
    }

    internal Task<CleaningOperationBatchRecord> FinalizeLinkedOriginalMoveAsync(
        IRetainedOriginalCleaningBatchPublication publication,CleaningOperationBatchRecord proposed,CancellationToken token)
    {
        var value=RequireFrozenPublication(publication);
        if(!value.AllowsEffects || !value.FilePublicationKnown)throw new InvalidOperationException("The original file publication is unavailable.");
        var batch=SnapshotFinalBatch(proposed,allowLinked:true);
        if(!MailCleaningCohortStorageFormat.SameLink(value.Link,batch.CohortLink))
            throw new InvalidDataException("The final original receipt differs from its retained child.");
        RequireFinalScope(value.Intent,batch);
        return FinalizeUnlockedAsync(batch,token,value);
    }

    internal Task RunLinkedOriginalMoveAsync(CleaningOperationBatchActiveIntent proposed,
        OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,
        Func<IRetainedOriginalCleaningBatchPublication,Task> originalBody,CancellationToken token) =>
        RunOriginalFrozenBatchAsync(proposed,parent,accounts,originalBody,token,currentActions:false,retainLatestKnown:null);

    internal Task RunOriginalSubscriptionCurrentActionsAsync(CleaningOperationBatchActiveIntent proposed,
        OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,
        Func<IRetainedOriginalCleaningBatchPublication,Task> originalBody,
        Func<IRetainedOriginalCleaningBatchPublication,CleaningOperationBatchRecord,Task> retainLatestKnown,CancellationToken token,
        OriginalSubscriptionCompletionCoverage? completionCoverage = null) =>
        RunOriginalFrozenBatchAsync(proposed,parent,accounts,originalBody,token,currentActions:true,
            retainLatestKnown:retainLatestKnown,completionCoverage:completionCoverage);

    private async Task RunOriginalFrozenBatchAsync(CleaningOperationBatchActiveIntent proposed,
        OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,
        Func<IRetainedOriginalCleaningBatchPublication,Task> originalBody,CancellationToken token,bool currentActions,
        Func<IRetainedOriginalCleaningBatchPublication,CleaningOperationBatchRecord,Task>? retainLatestKnown,
        OriginalSubscriptionCompletionCoverage? completionCoverage = null)
    {
        ArgumentNullException.ThrowIfNull(originalBody);
        if(currentActions)ArgumentNullException.ThrowIfNull(retainLatestKnown);
        var store=frozenCohortStore ?? throw new InvalidOperationException("The original frozen Cleaning store is unavailable.");
        var intent=currentActions ? SnapshotAndValidateCurrentActions(proposed) : SnapshotAndValidateExactMove(proposed,allowLinked:true);
        if(currentActions)_=RequireCurrentActionsStore(store);
        else if(intent.CohortLink is null)throw new ArgumentException("The exact frozen child is required.",nameof(proposed));
        // This prefix is invoked on the original retained worker. Actual upper
        // bounds fund two4MiB serializer arrays plus metadata/model references.
        var bytes=currentActions ? OriginalCleaningBatchJson.EncodeRetainedCurrentActionsIntent(intent) :
            OriginalCleaningBatchJson.EncodeRetainedLinkedIntent(intent);
        string fingerprint;
        try {fingerprint=Convert.ToHexStringLower(SHA256.HashData(bytes));}
        finally {CryptographicOperations.ZeroMemory(bytes);}
        var value=new FrozenCleaningPublication(this,store,intent,fingerprint);
        var prior=frozenPublication.Value;
        if(prior is not null)throw new InvalidOperationException("A linked Cleaning operation cannot re-enter its original file owner.");
        frozenPublication.Value=value;
        Exception? firstFailure=null;
        try
        {
            await ProfileDocumentMutationOwnership.RunAsync(this,RunCoreAsync,token);
            // Only a normally returned original Full task proves retirement of
            // its file/profile owners. This post-phase cannot enter more Moves.
            value.PhysicalSettlementKnown=value.FileRetirementKnown && !value.DataSettlementHeld &&
                value.ActualReceipt is {CleanupHeld:false,UnconfirmedCount:0} &&
                (value.CurrentPlan is not null ? !HasCurrentActionsReceiptDebt(value.ActualReceipt!) &&
                    value.CurrentSettlements!.All(row=>!HasCurrentActionSettlementDebt(row)) :
                    value.Settlements.All(row=>!row.IssuerCleanupHeld && !row.Effect.CleanupHeld &&
                        !row.EffectIdentityHeld && row.Effect.Disposition!=MessageMoveEffectDisposition.Unconfirmed));
            if(value.PhysicalSettlementKnown)
            {
                if(currentActions)await AcknowledgeCurrentRetirementAsync(value,CancellationToken.None);
                else await store.AcknowledgeOriginalMailingListFrozenRetirementAsync(value,CancellationToken.None);
            }
        }
        catch(Exception error){firstFailure=error;throw;}
        finally
        {
            await EndOriginalPublicationAsync(value,retainLatestKnown,firstFailure,prior);
        }

        async Task RunCoreAsync()
        {
            await mutationGate.WaitAsync(token);
            try
            {
                await using var lease=await MailRuleDocumentLease.AcquireAsync(batchPath,token,this);
                using var execution=lease.EnterProfileExecution();
                value.FileMutationActive=true;
                try
                {
                    if(value.CurrentPlan is { } plan)RequireCurrentActionsParent(parent,plan);
                    else if(parent.Id!=value.Link.CohortId || parent.Revision!=value.Link.ParentRevision ||
                        parent.ReviewFingerprint!=value.Link.ReviewFingerprint)throw new InvalidDataException("The same complete parent is required.");
                    await accounts.RunOriginalCleaningAccountPhaseAsync(store,parent.SourceScope,async phaseToken=>
                    {
                        var admitted=await AdmitUnlockedAsync(intent,phaseToken,store,completionCoverage);
                        _=RequireNewAdmission(admitted);
                        value.FilePublicationKnown=true;value.AllowsEffects=true;
                        if(currentActions)await RequireCurrentActionsStore(store)
                            .AcknowledgeOriginalMailingListCurrentActionPublicationAsync(value,CancellationToken.None);
                        else await store.AcknowledgeOriginalMailingListFrozenPublicationAsync(value,CancellationToken.None);
                    },token);
                    // Actual account phase/retirement completed before the old
                    // row loop acquires its own selected account admission.
                    await originalBody(value);
                    if(value.ActualReceipt is null || currentActions && !value.CurrentFinalReceiptKnown)
                        throw new InvalidOperationException("The retained child has no final original receipt. Preserve its exact identity.");
                }
                catch(Exception error){lease.RecordBodyFailure(error);throw;}
                finally {value.AllowsEffects=false;value.FileMutationActive=false;}
            }
            finally {mutationGate.Release();}
        }
    }

    private async Task EndOriginalPublicationAsync(FrozenCleaningPublication value,
        Func<IRetainedOriginalCleaningBatchPublication,CleaningOperationBatchRecord,Task>? retainLatestKnown,
        Exception? firstFailure,FrozenCleaningPublication? ambient)
    {
        value.AllowsEffects=false;value.FileMutationActive=false;
        frozenPublication.Value=value;
        try
        {
            if(retainLatestKnown is not null && value.ActualReceipt is { } known)
                await retainLatestKnown(value,known);
        }
        catch(Exception notificationFailure)
        {
            if(firstFailure is not null)throw new AggregateException(firstFailure,notificationFailure);
            throw;
        }
        finally {value.Ended=true;frozenPublication.Value=ambient;}
    }

    private static void RequireCurrentActionsParent(OriginalMailingListFrozenCohort parent,
        MailSubscriptionCurrentActionPlan plan,bool requireOriginalRevision=true)
    {
        var link=plan.Link;
        if(parent.RowActionFormat!=MailSubscriptionCurrentActionsFormat.RowActionFormat || parent.CurrentActions!=link.Actions ||
            parent.Id!=link.CohortId || (requireOriginalRevision && parent.Revision!=link.ParentRevision) || parent.SourceScope!=plan.Scope ||
            parent.SourceDatabaseEpoch!=plan.SourceDatabaseEpoch || parent.MembershipFingerprint!=link.MembershipFingerprint ||
            parent.ReviewGeneration!=link.ReviewGeneration || parent.ReviewFingerprint!=link.ReviewFingerprint ||
            parent.UsesPublishedHeaders!=link.UsesPublishedHeaders || parent.DestinationFolderId!=link.DestinationFolderId ||
            parent.DestinationProviderPath!=link.DestinationProviderPath || parent.DestinationDisplayName!=link.DestinationDisplayName ||
            parent.Counts.Frozen<link.MemberCount || link.FirstOrdinal>parent.Counts.Frozen-link.MemberCount)
            throw new InvalidDataException("The complete original subscription parent differs from the retained plan.");
        // These are negative DATA comparisons only. The actual same-store
        // reservation/readback in the original account phase still admits it.
    }

    private async Task<CleaningOperationBatchRecord[]> FitLinkedHistoryUnlockedAsync(
        CleaningOperationBatchRecord[] proposed,CleaningOperationBatchRecord latest,
        IOriginalMailingListFrozenCohortStore store,CancellationToken token)
    {
        var candidates=proposed;
        var intents=await ReadIntentsUnlockedAsync(token);
        while(true)
        {
            var document=new CleaningOperationBatchDocument(HistorySchemaFor(candidates),candidates);
            var observed=await fileStore.ObserveCapacityAsync(document,
                OriginalCleaningBatchJson.TypeInfoForValue(document,JsonOptions),MaxHistoryFileBytes,token);
            if(observed.MetadataSupported && observed.GuaranteedFits)return candidates;
            CleaningOperationBatchRecord? removable=null;
            foreach(var older in candidates.Reverse())
            {
                var parentId=FrozenReceiptParentId(older);
                if(older.Id==latest.Id || parentId is null || older.CleanupHeld || older.UnconfirmedCount!=0 ||
                    older.CurrentActionsReceipt is not null && HasCurrentActionsReceiptDebt(older) ||
                    intents.Intents.Any(intent=>intent.Id==older.Id))continue;
                // Keep the latest projection of EACH parent as well as the
                // current child. No unlinked history is removed by byte fitting.
                if(candidates.Where(other=>FrozenReceiptParentId(other)==parentId)
                    .OrderByDescending(other=>other.CompletedAtUtc).First().Id==older.Id)continue;
                if(older.CurrentActionsReceipt is { } current)
                {
                    var retained=await RequireCurrentActionsStore(store).ReadOriginalMailingListCurrentActionBatchAsync(
                        current.Link.CohortId,current.Link.BatchId,token);
                    if(retained.Phase!=MailCleaningCohortBatchPhase.Settled || !retained.FileRetirementKnown ||
                        !retained.PhysicalSettlementKnown || retained.Receipt is null || !SameBatch(retained.Receipt,older) ||
                        !MailSubscriptionCurrentActionsFormat.SameLink(retained.Link,current.Link))continue;
                }
                else
                {
                    var link=older.CohortLink!;
                    var retained=await store.ObserveOriginalMailingListFrozenBatchAsync(link.CohortId,link.BatchId,token);
                    if(retained.Phase!=MailCleaningCohortBatchPhase.Settled || !retained.FileRetirementKnown ||
                        !retained.PhysicalSettlementKnown || retained.Receipt is null ||
                        !SameBatch(retained.Receipt,older) || !MailCleaningCohortStorageFormat.SameLink(retained.Link,link))continue;
                }
                removable=older;break;
            }
            if(removable is null)
                throw new InvalidOperationException("The complete linked history fit could not be confirmed. Its known Data receipt and original intent remain retained.");
            candidates=candidates.Where(candidate=>candidate.Id!=removable.Id).ToArray();
        }
    }

    private static string? FrozenReceiptParentId(CleaningOperationBatchRecord receipt) =>
        receipt.CurrentActionsReceipt?.Link.CohortId ?? receipt.CohortLink?.CohortId;

    private readonly AsyncLocal<FrozenCleaningInspection?> frozenInspection=new();
    private sealed class FrozenCleaningInspection(CleaningOperationBatchStore owner,
        IOriginalMailingListFrozenCohortStore store,OriginalMailingListFrozenCohort parent,
        IReadOnlyList<CleaningOperationBatchActiveIntent> intents,IReadOnlyList<CleaningOperationBatchRecord> history):IRetainedOriginalCleaningCohortInspection
    {
        internal CleaningOperationBatchStore Owner {get;}=owner;
        internal IOriginalMailingListFrozenCohortStore Store {get;}=store;
        internal OriginalMailingListFrozenCohort Parent {get;}=parent;
        internal IReadOnlyList<CleaningOperationBatchActiveIntent> Intents {get;}=intents;
        internal IReadOnlyList<CleaningOperationBatchRecord> History {get;}=history;
        internal bool Active;
    }
    private sealed class RetainedFrozenCleaningInspection(FrozenCleaningInspection value):IRetainedOriginalCleaningCohortInspectionOperation
    {
        private FrozenCleaningInspection? current=value;
        private FrozenCleaningInspection Require()=>current is {Active:true} actual?actual:
            throw new InvalidOperationException("The original file/account inspection has retired.");
        public OriginalMailingListFrozenCohort Parent=>Require().Parent;
        public IReadOnlyList<CleaningOperationBatchActiveIntent> ActualFileIntents=>Require().Intents;
        public IReadOnlyList<CleaningOperationBatchRecord> ActualFileHistory=>Require().History;
        public void Dispose()=>current=null;
    }
    IRetainedOriginalCleaningCohortInspectionOperation IOriginalCleaningBatchPublicationIssuer.RetainOriginalCleaningInspection(
        IRetainedOriginalCleaningCohortInspection inspection,object actualStore)
    {
        if(inspection is not FrozenCleaningInspection value || !value.Active || !ReferenceEquals(value.Owner,this) ||
            !ReferenceEquals(value.Store,actualStore) || !ReferenceEquals(value.Store,frozenCohortStore) ||
            !ReferenceEquals(frozenInspection.Value,value))
            throw new InvalidOperationException("The same original file/account inspection is required.");
        return new RetainedFrozenCleaningInspection(value);
    }

    internal Task<MailCleaningCohortContinuationObservation> ObserveFrozenContinuationAsync(
        OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,CancellationToken token) =>
        ReadOriginalFrozenDocumentsAsync(()=>ObserveFrozenContinuationUnlockedAsync(parent,accounts,token),token);

    internal Task<MailSubscriptionCurrentActionContinuationObservation> ObserveCurrentActionsContinuationAsync(
        OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,CancellationToken token) =>
        ReadOriginalFrozenDocumentsAsync(()=>ObserveCurrentActionsContinuationUnlockedAsync(parent,accounts,token),token);

    private Task<T> ReadOriginalFrozenDocumentsAsync<T>(Func<Task<T>> body,CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this,async ()=>
        {
            await mutationGate.WaitAsync(token);
            try
            {
                await using var lease=await MailRuleDocumentLease.AcquireAsync(batchPath,token,this);
                using var execution=lease.EnterProfileExecution();
                try {return await body();}
                catch(Exception error){lease.RecordBodyFailure(error);throw;}
            }
            finally {mutationGate.Release();}
        },token);

    private Task<MailCleaningCohortContinuationObservation> ObserveFrozenContinuationUnlockedAsync(
        OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,CancellationToken token) =>
        InspectOriginalFrozenDocumentsUnlockedAsync(parent,accounts,
            static (store,inspection,phaseToken)=>store.InspectOriginalMailingListFrozenContinuationAsync(inspection,phaseToken),token);

    private Task<MailSubscriptionCurrentActionContinuationObservation> ObserveCurrentActionsContinuationUnlockedAsync(
        OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,CancellationToken token)
    {
        if(parent.RowActionFormat!=MailSubscriptionCurrentActionsFormat.RowActionFormat)
            throw new InvalidDataException("The current-action parent format is unavailable.");
        return InspectOriginalFrozenDocumentsUnlockedAsync(parent,accounts,
            (store,inspection,phaseToken)=>RequireCurrentActionsStore(store)
                .InspectOriginalMailingListCurrentActionContinuationAsync(inspection,phaseToken),token);
    }

    private async Task<T> InspectOriginalFrozenDocumentsUnlockedAsync<T>(
        OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,
        Func<IOriginalMailingListFrozenCohortStore,IRetainedOriginalCleaningCohortInspection,CancellationToken,Task<T>> inspect,
        CancellationToken token) where T:class
    {
        var store=frozenCohortStore ?? throw new InvalidOperationException("The original Cleaning store is unavailable.");
        // Both complete original snapshots are retained. Missing/unsupported
        // data never becomes an empty/Ready observation.
        var history=await ReadHistoryForAdmissionUnlockedAsync(token);
        var intents=await ReadIntentsUnlockedAsync(token);
        var value=new FrozenCleaningInspection(this,store,parent,intents.Intents,history.Batches);
        var prior=frozenInspection.Value;
        if(prior is not null)throw new InvalidOperationException("The original Cleaning inspection cannot re-enter itself.");
        frozenInspection.Value=value;
        try
        {
            T? result=null;
            await accounts.RunOriginalCleaningAccountPhaseAsync(store,parent.SourceScope,async phaseToken=>
            {
                value.Active=true;
                try {result=await inspect(store,value,phaseToken);}
                finally {value.Active=false;}
            },token);
            return result ?? throw new InvalidDataException("The complete original inspection returned no result.");
        }
        finally {value.Active=false;frozenInspection.Value=prior;}
    }

    private async Task<(OriginalMailingListFrozenCohort? Cohort,MailCleaningCohortContinuationDisposition Disposition,string? RecoveryBatchId)>
        ObserveRecordedRetirementUnlockedAsync(OriginalMailingListFrozenCohort parent,AccountConfigurationStore accounts,CancellationToken token)
    {
        if(parent.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat)
        {
            var observed=await ObserveCurrentActionsContinuationUnlockedAsync(parent,accounts,token);
            return (observed.Cohort,observed.Disposition,observed.RecoveryBatchId);
        }
        var legacy=await ObserveFrozenContinuationUnlockedAsync(parent,accounts,token);
        return (legacy.Cohort,legacy.Disposition,legacy.RecoveryBatchId);
    }

    // These values are copied only from the actual configured store read. They
    // are comparison DATA; the same private issuer/file/account owners below
    // still perform every acknowledgement and never enter another row.
    private sealed record FrozenRecordedBatch(MailCleaningCohortBatchPhase Phase,
        CleaningOperationBatchActiveIntent? Intent,CleaningOperationBatchRecord? Receipt,
        string IntentFingerprint,bool FilePublicationKnown);

    private async Task<FrozenRecordedBatch> ReadOriginalRecordedBatchAsync(IOriginalMailingListFrozenCohortStore store,
        OriginalMailingListFrozenCohort parent,string batchId,CancellationToken token)
    {
        if(parent.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat)
        {
            var current=await RequireCurrentActionsStore(store).ReadOriginalMailingListCurrentActionBatchAsync(parent.Id,batchId,token);
            if(current.Intent.CurrentActionsPlan is not { } plan ||
                !MailSubscriptionCurrentActionsFormat.SameLink(current.Link,plan.Link))
                throw new InvalidDataException("The same complete recorded subscription plan is required.");
            RequireCurrentActionsParent(parent,plan,requireOriginalRevision:false);
            return new(current.Phase,current.Intent,current.Receipt,current.IntentFingerprint,current.FilePublicationKnown);
        }
        var legacy=await store.ObserveOriginalMailingListFrozenBatchAsync(parent.Id,batchId,token);
        return new(legacy.Phase,legacy.Intent,legacy.Receipt,legacy.IntentFingerprint,legacy.FilePublicationKnown);
    }

    internal Task<CleaningOperationBatchRecord> FinishFrozenRecordedResultAsync(
        OriginalMailingListFrozenCohort parent,string exactBatchId,AccountConfigurationStore accounts,CancellationToken token) =>
        FinishOriginalRecordedResultCoreAsync(parent,exactBatchId,accounts,retainLatestKnown:null,token);

    internal Task<CleaningOperationBatchRecord> FinishCurrentActionsRecordedResultAsync(
        OriginalMailingListFrozenCohort parent,string exactBatchId,AccountConfigurationStore accounts,
        Func<IRetainedOriginalCleaningBatchPublication,CleaningOperationBatchRecord,Task> retainLatestKnown,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(retainLatestKnown);
        if(parent.RowActionFormat!=MailSubscriptionCurrentActionsFormat.RowActionFormat)
            throw new InvalidDataException("The current-action recording context is unavailable.");
        return FinishOriginalRecordedResultCoreAsync(parent,exactBatchId,accounts,retainLatestKnown,token);
    }

    private async Task<CleaningOperationBatchRecord> FinishOriginalRecordedResultCoreAsync(
        OriginalMailingListFrozenCohort parent,string exactBatchId,AccountConfigurationStore accounts,
        Func<IRetainedOriginalCleaningBatchPublication,CleaningOperationBatchRecord,Task>? retainLatestKnown,CancellationToken token)
    {
        if(!MailCleaningCohortStorageFormat.IsCanonicalId(exactBatchId))throw new ArgumentException("The exact recorded child identity is required.");
        if(frozenPublication.Value is not null)throw new InvalidOperationException("The original publisher cannot re-enter itself.");
        var store=frozenCohortStore ?? throw new InvalidOperationException("The original Cleaning store is unavailable.");
        FrozenCleaningPublication? value=null;var alreadySettled=false;
        var ambient=frozenPublication.Value;Exception? firstFailure=null;
        try
        {
            var result=await ProfileDocumentMutationOwnership.RunAsync(this,async ()=>
            {
                await mutationGate.WaitAsync(token);
                try
                {
                    await using var lease=await MailRuleDocumentLease.AcquireAsync(batchPath,token,this);
                    using var execution=lease.EnterProfileExecution();
                    try
                    {
                        var observed=await ObserveRecordedRetirementUnlockedAsync(parent,accounts,token);
                        // A Ready race still never falls through to row execution.
                        // Only this exact recording can be completed by this method.
                        if(observed.Cohort is not { } current || current.Id!=parent.Id || current.Revision!=parent.Revision ||
                            current.ReviewFingerprint!=parent.ReviewFingerprint || current.SourceScope!=parent.SourceScope ||
                            observed.Disposition is not (MailCleaningCohortContinuationDisposition.RecoveryAvailable or
                                MailCleaningCohortContinuationDisposition.Ready or MailCleaningCohortContinuationDisposition.NoRemaining) ||
                            observed.Disposition==MailCleaningCohortContinuationDisposition.RecoveryAvailable && observed.RecoveryBatchId!=exactBatchId)
                            throw new InvalidOperationException("The exact saved result cannot be completed from this observation.");
                        var child=await ReadOriginalRecordedBatchAsync(store,current,exactBatchId,token);
                        if(child.Phase is not (MailCleaningCohortBatchPhase.Settling or MailCleaningCohortBatchPhase.Settled) ||
                            child.Intent is null || child.Receipt is not {CleanupHeld:false,UnconfirmedCount:0} receipt ||
                            receipt.CurrentActionsReceipt is not null && HasCurrentActionsReceiptDebt(receipt))
                            throw new InvalidOperationException("The saved child is ambiguous or still has cleanup debt.");
                        alreadySettled=child.Phase==MailCleaningCohortBatchPhase.Settled;
                        value=new FrozenCleaningPublication(this,store,child.Intent,child.IntentFingerprint)
                            {FilePublicationKnown=child.FilePublicationKnown,ActualReceipt=receipt,AllowsEffects=false,FileMutationActive=true};
                        var prior=frozenPublication.Value;
                        if(prior is not null)throw new InvalidOperationException("The original publisher cannot re-enter itself.");
                        frozenPublication.Value=value;
                        try
                        {
                            await accounts.RunOriginalCleaningAccountPhaseAsync(store,current.SourceScope,async phaseToken=>
                            {
                                var history=await ReadHistoryForAdmissionUnlockedAsync(phaseToken);
                                var intents=await ReadIntentsUnlockedAsync(phaseToken);
                                var own=intents.Intents.SingleOrDefault(intent=>intent.Id==exactBatchId);
                                var existing=history.Batches.SingleOrDefault(batch=>batch.Id==exactBatchId);
                                if(own is null && existing is null || own is not null && !SameIntent(own,child.Intent))
                                    throw new InvalidDataException("The original file/result lineage is missing or changed.");
                                if(existing is not null && !SameBatch(existing,receipt))
                                {
                                    if(receipt.CurrentActionsReceipt is null || existing.CurrentActionsReceipt is null)
                                        throw new InvalidDataException("The original file/result lineage is missing or changed.");
                                    // The actual Data acknowledgement below may
                                    // be newer than both this read and the file.
                                }
                                receipt=await FinalizeUnlockedAsync(receipt,phaseToken,value);
                                // Validate against the actual acknowledged result,
                                // which may be newer than the earlier Data read.
                                var afterHistory=await ReadHistoryForAdmissionUnlockedAsync(CancellationToken.None);
                                var afterIntents=await ReadIntentsUnlockedAsync(CancellationToken.None);
                                var retained=afterHistory.Batches.SingleOrDefault(batch=>batch.Id==exactBatchId);
                                if(retained is null || !SameBatch(retained,receipt) || afterIntents.Intents.Any(intent=>intent.Id==exactBatchId))
                                    throw new InvalidDataException("The same saved result retirement did not return an exact readback.");
                                value.FileRetirementKnown=true;
                            },token);
                            return receipt;
                        }
                        finally {value.AllowsEffects=false;value.FileMutationActive=false;frozenPublication.Value=prior;}
                    }
                    catch(Exception error){lease.RecordBodyFailure(error);throw;}
                }
                finally {mutationGate.Release();}
            },token);
            if(value is null)throw new InvalidDataException("The original saved-result operation returned no custody.");
            frozenPublication.Value=value;
            value.PhysicalSettlementKnown=value.FileRetirementKnown && !value.DataSettlementHeld &&
                (value.CurrentPlan is null || value.ActualReceipt is { } actual && !HasCurrentActionsReceiptDebt(actual));
            if(!alreadySettled)
            {
                if(value.CurrentPlan is not null)
                {
                    if(!value.PhysicalSettlementKnown)
                        throw new InvalidOperationException("The original subscription result still has physical debt.");
                    await AcknowledgeCurrentRetirementAsync(value,CancellationToken.None);
                }
                else await store.AcknowledgeOriginalMailingListFrozenRetirementAsync(value,CancellationToken.None);
            }
            return value.CurrentPlan is null ? result : value.ActualReceipt ??
                throw new InvalidDataException("The actual acknowledged subscription result is missing.");
        }
        catch(Exception error){firstFailure=error;throw;}
        finally
        {
            if(value is not null)
                await EndOriginalPublicationAsync(value,retainLatestKnown,firstFailure,ambient);
        }
    }

}
