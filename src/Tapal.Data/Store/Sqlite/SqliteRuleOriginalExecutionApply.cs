using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Bound caller-owned strings before copying recipient/action arrays or
    // serializing the private roster. The final UTF-8 JSON limit is checked
    // separately; this only prevents an unbounded transient allocation.
    private static void ValidateOriginalRuleRosterText(
        IReadOnlyList<RuleApplyMessagePlan> plans,
        IReadOnlyList<RuleOriginalApplyHeldSource> heldSources)
    {
        var totalCharacters = 0;
        void Count(string? value)
        {
            if (value is null) return;
            if (value.Length > 8192 ||
                value.Length > 100000 - totalCharacters)
                throw new ArgumentException("The original Rules roster text exceeds its finite limit.",
                    nameof(plans));
            totalCharacters += value.Length;
        }

        foreach (var plan in plans)
        {
            if (plan is null || plan.ExpectedMessage is null ||
                plan.ExpectedSourceFolder is null || plan.Actions is null ||
                plan.ExpectedMessage.To is null || plan.ExpectedMessage.Cc is null ||
                plan.ExpectedMessage.To.Count > 256 || plan.ExpectedMessage.Cc.Count > 256 ||
                plan.Actions.Count is < 1 or > 4096)
                throw new ArgumentException("An original Rules group exceeds its finite input limit.",
                    nameof(plans));
            var message = plan.ExpectedMessage;
            Count(message.Id); Count(message.AccountId); Count(message.FolderId);
            Count(message.From); Count(message.Subject); Count(message.BodyPreview);
            Count(message.ThreadId); Count(message.ProviderMessageId);
            Count(message.LocalIncarnationToken);
            foreach (var recipient in message.To) Count(recipient);
            foreach (var recipient in message.Cc) Count(recipient);
            var folder = plan.ExpectedSourceFolder;
            Count(folder.Id); Count(folder.AccountId); Count(folder.Name);
            Count(folder.ProviderPath);
            foreach (var action in plan.Actions)
            {
                if (action is null)
                    throw new ArgumentException("An original Rules action is missing.", nameof(plans));
                Count(action.RuleId); Count(action.RuleName); Count(action.TargetId);
                Count(action.TargetName); Count(action.TargetProviderPath);
            }
            if (plan.CreationIdentity is { } identity)
            {
                Count(identity.AccountId); Count(identity.AccountIncarnationId);
                Count(identity.PrimaryAddress); Count(identity.PrincipalIssuer);
                Count(identity.PrincipalSubject); Count(identity.PrincipalTenantId);
                Count(identity.ImapWriterGeneration); Count(identity.ImapAuthorityDigest);
            }
        }
        foreach (var held in heldSources)
        {
            if (held is null || string.IsNullOrWhiteSpace(held.AccountId) ||
                string.IsNullOrWhiteSpace(held.MessageId) ||
                string.IsNullOrWhiteSpace(held.Reason))
                throw new ArgumentException("An excluded original Rules source is incomplete.",
                    nameof(heldSources));
            Count(held.AccountId); Count(held.MessageId); Count(held.Reason);
        }
    }

    public async Task<RuleOriginalApplyResult> ApplyOriginalMailRuleExecutionAsync(
        IRetainedMailRuleDocumentAdmission admission,
        RuleOriginalApplyRequest request,
        IQueueCreationIdentityAdmission? queueAdmission,
        CancellationToken cancellationToken)
    {
        if(request?.FutureOrigin is not null)
            throw new ArgumentException("Future execution requires the original matching-purpose owner.",nameof(request));
        return await ApplyOriginalMailRuleExecutionCoreAsync(admission,request!,queueAdmission,null,cancellationToken).ConfigureAwait(false);
    }

    private async Task<RuleOriginalApplyResult> ApplyOriginalMailRuleExecutionCoreAsync(
        IRetainedMailRuleDocumentAdmission admission,RuleOriginalApplyRequest request,
        IQueueCreationIdentityAdmission? queueAdmission,FutureRuleExecutionContext? future,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(request);
        if((future is null)!=(request.FutureOrigin is null) || future is not null &&
            !ReferenceEquals(request.FutureOrigin,future.Preparation.Origin))
            throw new ArgumentException("The original future execution context is unavailable.",nameof(request));
        ArgumentNullException.ThrowIfNull(request.Plans);
        ArgumentNullException.ThrowIfNull(request.HeldSources);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsLowerHex(request.ExecutionId, 32) ||
            !IsLowerHex(request.ProfileFingerprint, 64) ||
            !IsLowerHex(request.RequestFingerprint, 64) ||
            !IsLowerHex(request.ExpectedDocumentGeneration, 32) ||
            !IsLowerHex(request.ExpectedDocumentFingerprint, 64) ||
            !Guid.TryParseExact(request.ExpectedAccountIncarnationId, "N", out var accountIncarnation) ||
            accountIncarnation == Guid.Empty ||
            !string.Equals(accountIncarnation.ToString("N"),
                request.ExpectedAccountIncarnationId, StringComparison.Ordinal) ||
            !IsLowerHex(request.ExpectedRosterSha256, 64) ||
            !IsLowerHex(request.ExpectedDatabaseEpoch, 32) ||
            request.MinimumJournalHeadRevision < 0 ||
            request.Plans.Count is < 1 or > 256 ||
            request.HeldSources.Count > 256 - request.Plans.Count ||
            request.CompletePreviewGroupCount !=
                request.Plans.Count + request.HeldSources.Count)
            throw new ArgumentException("The original execution identity or roster is invalid.", nameof(request));

        // Freeze the entire caller-owned source roster before any document,
        // writer, store or UI callback. The one-account restriction is explicit:
        // this issuer holds only one selected-account writer at a time.
        var plans = request.Plans.Select(plan =>
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(plan.ExpectedMessage);
            ArgumentNullException.ThrowIfNull(plan.ExpectedSourceFolder);
            ArgumentNullException.ThrowIfNull(plan.Actions);
            if (plan.ExpectedMessage.To is null || plan.ExpectedMessage.Cc is null ||
                plan.ExpectedMessage.To.Count > 256 ||
                plan.ExpectedMessage.Cc.Count > 256 ||
                plan.Actions.Count is < 1 or > 4096)
                throw new ArgumentException("An original Rules group is incomplete.", nameof(request));
            return plan with
            {
                ExpectedMessage = plan.ExpectedMessage with
                {
                    To = Array.AsReadOnly(plan.ExpectedMessage.To.ToArray()),
                    Cc = Array.AsReadOnly(plan.ExpectedMessage.Cc.ToArray())
                },
                Actions = Array.AsReadOnly(plan.Actions.Select(action => action ??
                    throw new ArgumentException("An original Rules action is missing.", nameof(request))).ToArray())
            };
        }).ToArray();
        var heldSources = Array.AsReadOnly(request.HeldSources.Select(source => source is null
            ? throw new ArgumentException("An excluded original Rules source is missing.", nameof(request))
            : source with { }).ToArray());
        // All following checks and the private journal serialization use only
        // this copied cohort, never a later caller-list mutation.
        ValidateOriginalRuleRosterText(plans, heldSources);
        var accountId = plans[0].ExpectedMessage.AccountId;
        var creationIdentity = plans[0].CreationIdentity;
        if (creationIdentity is not null &&
            !string.Equals(creationIdentity.AccountIncarnationId,
                request.ExpectedAccountIncarnationId, StringComparison.Ordinal))
            throw new ArgumentException(
                "The retained account writer does not match the original account lifetime.",
                nameof(request));
        var distinctMessages = new HashSet<string>(StringComparer.Ordinal);
        var actionCount = 0;
        foreach (var plan in plans)
        {
            if (string.IsNullOrWhiteSpace(plan.ExpectedMessage.Id) ||
                string.IsNullOrWhiteSpace(accountId) ||
                !IsValidMessageIncarnation(plan.ExpectedMessage.LocalIncarnationToken) ||
                !string.Equals(plan.ExpectedMessage.AccountId, accountId, StringComparison.Ordinal) ||
                !string.Equals(plan.ExpectedSourceFolder.AccountId, accountId, StringComparison.Ordinal) ||
                !Equals(plan.CreationIdentity, creationIdentity) ||
                !distinctMessages.Add(plan.ExpectedMessage.Id) ||
                plan.Actions.Count > 4096 - actionCount)
                throw new ArgumentException("The complete original Rules roster is not uniquely addressable.", nameof(request));
            actionCount += plan.Actions.Count;
        }
        foreach (var excludedSource in heldSources)
            if (!string.Equals(excludedSource.AccountId, accountId, StringComparison.Ordinal) ||
                !distinctMessages.Add(excludedSource.MessageId))
                throw new ArgumentException(
                    "The excluded original Rules source is outside the one-account roster.",
                    nameof(request));
        // The shared generated codec preserves the original version-1 wire.
        // Encoding and its digest are data, never retained issuer authority.
        var originalRoster = future is null
            ? RuleOriginalExecutionCodec.EncodeRoster(request.ExpectedDocumentGeneration,
                request.ExpectedDocumentFingerprint,request.ExpectedAccountIncarnationId,Array.AsReadOnly(plans),heldSources)
            : RuleOriginalExecutionCodec.EncodeFutureRoster(request.ExpectedDocumentGeneration,
                request.ExpectedDocumentFingerprint,request.ExpectedAccountIncarnationId,Array.AsReadOnly(plans),future.Preparation.Origin);
        var roster = originalRoster.CopyBytes();
        var rosterSha256 = originalRoster.Sha256;
        if (!string.Equals(rosterSha256, request.ExpectedRosterSha256,
                StringComparison.Ordinal))
            throw new ArgumentException(
                "The original Rules roster differs from its pre-effect digest.",
                nameof(request));

        // This is still the same copied whole cohort. A configured actual
        // continuity issuer is mandatory; an unbound dormant writer cannot
        // reserve SQL or start mail effects through an unprotected fallback.
        var frozenRequest = request with
        {
            Plans = Array.AsReadOnly(plans),
            HeldSources = heldSources
        };
        var continuityIssuer = Volatile.Read(ref boundRuleOriginalContinuityIssuer) ??
            throw new InvalidOperationException("Original Rules continuity has no bound actual coordinator.");
        RuleOriginalContinuityStoreContext? continuityContext = null;
        RuleOriginalContinuityStoreLease? continuity = null;
        long previousContinuitySequence = -1;
        long reservationHead = -1;
        IRetainedMailRuleDocumentOperation? document = null;
        IDisposable? retainedAccount = null;
        Tapal.Core.Contracts.IProfileMutationExecution? lifecycleLeaseExecution = null; ProfileOwnedDatabaseLease? lifecycleLease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? effect = null;
        RetainedRuleOriginalContinuityJournalReader? journalReader = null;
        IDisposable? effectJournalPhase = null;
        RuleOriginalApplyResult? acknowledged = null;
        RuleOriginalApplyResult? held = null;
        Exception? primaryFailure = null;
        try
        {
            document = RetainRuleDocumentOperation(admission);
            if (!string.Equals(document.Generation,
                    request.ExpectedDocumentGeneration, StringComparison.Ordinal) ||
                !string.Equals(document.Fingerprint,
                    request.ExpectedDocumentFingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "The complete original Rules document changed before execution admission.");
            if (heldSources.Count == 0)
            {
                retainedAccount = queueAdmission is null ? null :
                    (Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
                        throw new InvalidOperationException("The mail store has no bound queue issuer."))
                        .RetainOperation(queueAdmission, accountId);
                if (queueAdmission is not null && queueAdmission.Identity != creationIdentity)
                    throw new InvalidOperationException(
                        "The original selected account writer changed.");
            }
            lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
            lifecycleLeaseExecution = lifecycleLease.EnterExecution();
            await initializationGate.WaitAsync(cancellationToken);
            try
            {
                if (!initialized)
                    throw new InvalidOperationException(
                        "The original Rules database is not established for execution.");
            }
            finally { initializationGate.Release(); }
            connection = await OpenExistingRuleJournalWriteConnectionAsync(cancellationToken);
            if(future is not null && !await MigrationAppliedAsync(connection,SqliteSchema.FutureRuleExecutionMigrationId,cancellationToken))
                throw new InvalidOperationException("The exact future execution schema is unavailable.");

            // Observe existing SQL while holding the outer owners, then acquire
            // native/marker ownership in that fixed order. No SQL write or
            // fresh profile/key creation is inferred from this observation.
            long observedHead;
            {
                var observation = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical1 = RetainProfileSqlResourceSynchronously(observation);
                try
                {
                    var (observedEpoch, head) = await ReadOriginalJournalIdentityAsync(
                        connection, observation, cancellationToken);
                    if (observedEpoch != request.ExpectedDatabaseEpoch ||
                        head < request.MinimumJournalHeadRevision)
                        throw new InvalidOperationException("Original Rules database continuity needs review.");
                    observedHead = head;
                }
                catch (Exception profileBodyFailure)
                {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            if (continuityIssuer.Binding.ProfileFingerprint != request.ProfileFingerprint ||
                continuityIssuer.Binding.DatabaseEpoch != request.ExpectedDatabaseEpoch)
                throw new InvalidOperationException("The configured original Rules profile binding changed.");
            journalReader = new(connection);
            continuityContext = new(frozenRequest, originalRoster, observedHead, journalReader);
            continuity = await continuityIssuer.AcquireAsync(continuityContext, cancellationToken);
            if (continuity is null || !ReferenceEquals(continuity.Issuer, continuityIssuer) ||
                !ReferenceEquals(continuity.Context, continuityContext) ||
                !continuity.IsCurrentlyOwned || !continuityIssuer.OwnsLease(continuity))
                throw new InvalidOperationException("The original Rules continuity lease is held.");
            var prepared = await continuity.PrepareAsync(cancellationToken);
            RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                continuityContext, prepared, RuleContinuityAnchorStage.Prepared,
                observedHead, ref previousContinuitySequence);

            // The pending row is an immutable pre-effect claim. Its commit may
            // be ambiguous; a caller retains the original ID and observes it,
            // never calls this API again with a newly minted replacement ID.
            // Stop new read admission and join prior actual snapshots before
            // using this borrowed connection for a writer transaction. The
            // phase ends after transaction/command retirement, before Reserved.
            using (await journalReader.EnterWriterPhaseAsync(cancellationToken))
            {
                var reservation = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical2 = RetainProfileSqlResourceSynchronously(reservation);
                try
                {
                    var (epoch, priorHead) = await ReadOriginalJournalIdentityAsync(
                        connection, reservation, cancellationToken);
                    if (epoch != request.ExpectedDatabaseEpoch ||
                        priorHead < request.MinimumJournalHeadRevision)
                        throw new InvalidOperationException("Original Rules database continuity needs review.");
                    if (!await OriginalRuleAccountLifetimeMatchesAsync(connection,
                            reservation, accountId, request.ExpectedAccountIncarnationId,
                            cancellationToken))
                        throw new InvalidOperationException(
                            "The original Rules account lifetime changed before reservation.");
                var insert = CreateCommand(connection, """
                    INSERT INTO rule_original_executions (
                        execution_id, database_epoch, profile_fingerprint,
                        request_fingerprint, roster_sha256, roster_bytes,
                        group_count, action_count, state, created_at_utc, roster_format)
                    VALUES ($id, $epoch, $profile, $request, $hash, $roster,
                        $groups, $actions, 'pending', $created, $format);
                    """, reservation);
                    await using var profilePhysical3 = RetainProfileSqlResource(insert);
                    try
                    {
                        AddParameter(insert, "$id", request.ExecutionId);
                        AddParameter(insert, "$epoch", epoch);
                        AddParameter(insert, "$profile", request.ProfileFingerprint);
                        AddParameter(insert, "$request", request.RequestFingerprint);
                        AddParameter(insert, "$hash", rosterSha256);
                        AddParameter(insert, "$roster", roster);
                        AddParameter(insert, "$groups", plans.Length + heldSources.Count);
                        AddParameter(insert, "$actions", actionCount);
                        AddParameter(insert, "$format", future is null ? 1 : 4);
                        AddParameter(insert, "$created", DateTimeOffset.UtcNow.ToString("O"));
                        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                            throw new InvalidDataException("The original Rules reservation was not written.");
                        if(future is not null)
                            await LinkFutureWorkToOriginalAsync(connection,reservation,document!,queueAdmission!,
                                request,future,cancellationToken).ConfigureAwait(false);
                        var (_, pendingHead) = await ReadOriginalJournalIdentityAsync(
                            connection, reservation, cancellationToken);
                        await reservation.CommitAsync(cancellationToken);
                        reservationHead = pendingHead; // First operation after known reservation commit.

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }

            var reserved = await continuity.ConfirmReservationAsync(reservationHead, cancellationToken);
            RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                continuityContext, reserved, RuleContinuityAnchorStage.Reserved,
                reservationHead, ref previousContinuitySequence);

            if (heldSources.Count != 0)
            {
                using (await journalReader.EnterWriterPhaseAsync(cancellationToken))
                    held = await MarkOriginalRuleExecutionHeldAsync(
                        connection, request.ExecutionId, request.ExpectedDatabaseEpoch,
                        rosterSha256,
                        $"{heldSources.Count} original preview group(s) require review before any action.",
                        heldSources, known => held = known, cancellationToken,future);
                var knownHeld = await continuity.RecordKnownOutcomeAsync(held, cancellationToken);
                RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                    continuityContext, knownHeld, RuleContinuityAnchorStage.LocalOutcomeKnown,
                    held.JournalHeadRevision, ref previousContinuitySequence);
                var terminalHeldRoster = await continuity.PublishTerminalOutcomeAsync(knownHeld, cancellationToken);
                RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                    continuityContext, terminalHeldRoster, RuleContinuityAnchorStage.TerminalPublication,
                    held.JournalHeadRevision, ref previousContinuitySequence);
                return held;
            }

            // A Reserved record alone permits no mail effects. Await the exact
            // acknowledged native/marker MayStart checkpoint before even
            // beginning the effect transaction; uncertainty preserves this ID.
            var mayStart = await continuity.ConfirmEffectsMayStartAsync(reservationHead, cancellationToken);
            RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                continuityContext, mayStart, RuleContinuityAnchorStage.EffectMayHaveStarted,
                reservationHead, ref previousContinuitySequence);
            effectJournalPhase = await journalReader.EnterWriterPhaseAsync(cancellationToken);
            effect = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            if (!await OriginalRuleAccountLifetimeMatchesAsync(connection,
                    effect, accountId, request.ExpectedAccountIncarnationId,
                    cancellationToken))
            {
                await effect.RollbackAsync(cancellationToken);
                RetireProfileSqlResourceSynchronously(effect);
                effect = null;
                held = await MarkOriginalRuleExecutionHeldAsync(
                    connection, request.ExecutionId, request.ExpectedDatabaseEpoch,
                    rosterSha256,
                    "The original account lifetime changed before the whole batch.",
                    heldSources, known => held = known, cancellationToken,future);
                effectJournalPhase.Dispose();
                effectJournalPhase = null;
                var knownHeld = await continuity.RecordKnownOutcomeAsync(held, cancellationToken);
                RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                    continuityContext, knownHeld, RuleContinuityAnchorStage.LocalOutcomeKnown,
                    held.JournalHeadRevision, ref previousContinuitySequence);
                var terminalHeldAccount = await continuity.PublishTerminalOutcomeAsync(knownHeld, cancellationToken);
                RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                    continuityContext, terminalHeldAccount, RuleContinuityAnchorStage.TerminalPublication,
                    held.JournalHeadRevision, ref previousContinuitySequence);
                return held;
            }
            var grouped = new List<RuleOriginalApplyGroupReceipt>(plans.Length);
            for (var ordinal = 0; ordinal < plans.Length; ordinal++)
            {
                var plan = plans[ordinal];
                var group = await ApplyOriginalRuleGroupInTransactionAsync(
                    connection, effect, document!, plan, queueAdmission,
                    retainedAccount, request.ExpectedAccountIncarnationId,
                    request.ExecutionId, ordinal,
                    cancellationToken,future);
                if (group.Disposition != RuleApplyDisposition.Applied)
                {
                    await effect.RollbackAsync(cancellationToken);
                    RetireProfileSqlResourceSynchronously(effect);
                    effect = null;
                    held = await MarkOriginalRuleExecutionHeldAsync(
                        connection, request.ExecutionId,
                        request.ExpectedDatabaseEpoch, rosterSha256,
                        $"Original group {ordinal + 1} could not be applied ({group.Disposition}); " +
                            "the whole local and queued batch was rolled back.",
                        heldSources, known => held = known, cancellationToken,future);
                    effectJournalPhase.Dispose();
                    effectJournalPhase = null;
                    var knownHeld = await continuity.RecordKnownOutcomeAsync(held, cancellationToken);
                    RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                        continuityContext, knownHeld, RuleContinuityAnchorStage.LocalOutcomeKnown,
                        held.JournalHeadRevision, ref previousContinuitySequence);
                    var terminalHeldGroup = await continuity.PublishTerminalOutcomeAsync(knownHeld, cancellationToken);
                    RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                        continuityContext, terminalHeldGroup, RuleContinuityAnchorStage.TerminalPublication,
                        held.JournalHeadRevision, ref previousContinuitySequence);
                    return held;
                }
                grouped.Add(new RuleOriginalApplyGroupReceipt(
                    accountId, plan.ExpectedMessage.Id,
                    Array.AsReadOnly(group.Receipts.ToArray()))
                {
                    MessageLocalIncarnationToken = plan.ExpectedMessage.LocalIncarnationToken,
                    AccountIncarnationId = request.ExpectedAccountIncarnationId,
                    FuturePostQueueContentWitness = future?.PostQueueContentWitness
                });
            }
            var frozenGroups = Array.AsReadOnly(grouped.ToArray());
            var receipt = RuleOriginalExecutionCodec.EncodeAcknowledgedReceipt(
                request.ExecutionId, originalRoster, frozenGroups).CopyBytes();
            if (receipt.Length is < 1 or > 1048576)
                throw new InvalidDataException(
                    "The original Rules receipt exceeded its private limit; the transaction is held.");
            var receiptHash = Convert.ToHexString(SHA256.HashData(receipt)).ToLowerInvariant();
            {
                var finish = CreateCommand(connection, """
                UPDATE rule_original_executions
                SET state = 'acknowledged', receipt_sha256 = $hash,
                    receipt_bytes = $receipt, terminal_at_utc = $terminal
                WHERE execution_id = $id COLLATE BINARY
                  AND database_epoch = $epoch COLLATE BINARY
                  AND roster_sha256 = $rosterHash COLLATE BINARY
                  AND state = 'pending';
                """, effect);
                await using var profilePhysical4 = RetainProfileSqlResource(finish);
                try
                {
                    AddParameter(finish, "$hash", receiptHash);
                    AddParameter(finish, "$receipt", receipt);
                    AddParameter(finish, "$terminal", DateTimeOffset.UtcNow.ToString("O"));
                    AddParameter(finish, "$id", request.ExecutionId);
                    AddParameter(finish, "$epoch", request.ExpectedDatabaseEpoch);
                    AddParameter(finish, "$rosterHash", rosterSha256);
                    if (await finish.ExecuteNonQueryAsync(cancellationToken) != 1)
                        throw new InvalidDataException("The original Rules receipt lost its pending reservation.");
                }
                catch (Exception profileBodyFailure)
                {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            var (_, finalHead) = await ReadOriginalJournalIdentityAsync(
                connection, effect, cancellationToken);
            // Allocate the immutable aggregate before CommitAsync. On a
            // confirmed return, storing its already-built reference is the
            // first operation; later cleanup cannot erase that typed truth.
            var candidate = new RuleOriginalApplyResult(
                request.ExecutionId, request.ExpectedDatabaseEpoch,
                finalHead, rosterSha256,
                RuleOriginalApplyDisposition.AcknowledgedLocal,
                frozenGroups);
            await effect.CommitAsync(cancellationToken);
            acknowledged = candidate;
            // Preserve known SQL truth first. Retire the real transaction before
            // opening the same connection to mandatory known-outcome snapshots.
            RetireProfileSqlResourceSynchronously(effect);
            effect = null;
            effectJournalPhase.Dispose();
            effectJournalPhase = null;
            var knownLocal = await continuity.RecordKnownOutcomeAsync(acknowledged, cancellationToken);
            RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                continuityContext, knownLocal, RuleContinuityAnchorStage.LocalOutcomeKnown,
                acknowledged.JournalHeadRevision, ref previousContinuitySequence);
            var terminalAcknowledged = await continuity.PublishTerminalOutcomeAsync(knownLocal, cancellationToken);
            RequireOriginalRuleContinuityCheckpoint(continuityIssuer, continuity,
                continuityContext, terminalAcknowledged, RuleContinuityAnchorStage.TerminalPublication,
                acknowledged.JournalHeadRevision, ref previousContinuitySequence);
            return acknowledged;
        }
        catch (Exception error)
        {
            primaryFailure = journalReader?.FirstFailure ?? error;
            // Known SQL truth precedes fallible native/marker publication. Its
            // first later error cannot turn that original into absent/retryable.
            if (acknowledged is not null)
                throw new RuleOriginalApplyAcknowledgedException(acknowledged, primaryFailure);
            if (held is not null)
                throw new RuleOriginalApplyHeldException(held, primaryFailure);
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
            throw;
        }
        finally
        {
            // Admission closes synchronously before any borrowed owner retires.
            journalReader?.CloseAdmission();
            Exception? cleanupFailure = journalReader?.FirstFailure;
            if (effect is not null)
            try { RetireProfileSqlResourceSynchronously(effect); }
                catch (Exception error) { cleanupFailure ??= error; }
            if (effectJournalPhase is not null)
                try { effectJournalPhase.Dispose(); }
                catch (Exception error) { cleanupFailure ??= error; }
            // Every admitted actual read is joined even if its caller did not
            // await it; this reader never owns/disposes connection or lifecycle.
            if (journalReader is not null)
                try { await journalReader.DisposeAsync(); }
                catch (Exception error) { cleanupFailure ??= error; }
            // Join actual continuity/native/marker work before releasing the
            // outer connection/lifecycle/account/document ownership. This is
            // outside its admitted producer, so it never awaits its own close.
            if (continuity is not null)
                try { await continuity.DisposeAsync(); }
                catch (Exception error) { cleanupFailure ??= error; }
            if (connection is not null)
            try { await RetireProfileSqlResourceAsync(connection); }
                catch (Exception error) { cleanupFailure ??= error; }
            if (lifecycleLease is not null)
            try { lifecycleLeaseExecution?.Dispose(); lifecycleLeaseExecution = null; await lifecycleLease.DisposeAsync(); }
                catch (Exception error) { cleanupFailure ??= error; }
            if (retainedAccount is not null)
                try { retainedAccount.Dispose(); }
                catch (Exception error) { cleanupFailure ??= error; }
            if (document is not null)
                try { document.Dispose(); }
                catch (Exception error) { cleanupFailure ??= error; }
            if (primaryFailure is null && cleanupFailure is not null)
            {
                if (acknowledged is not null)
                    throw new RuleOriginalApplyAcknowledgedException(acknowledged, cleanupFailure);
                if (held is not null)
                    throw new RuleOriginalApplyHeldException(held, cleanupFailure);
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private static async Task<(string Epoch, long Head)> ReadOriginalJournalIdentityAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(database_epoch) = 'text' AND
                    length(CAST(database_epoch AS BLOB)) = 32 AND
                    instr(database_epoch, char(0)) = 0
                    THEN database_epoch ELSE NULL END,
                   CASE WHEN typeof(head_revision) = 'integer' AND
                    head_revision >= 0 THEN head_revision ELSE NULL END
            FROM rule_original_journal_identity
            WHERE singleton = 1 LIMIT 2;
            """, transaction);
        await using var profilePhysical5 = RetainProfileSqlResource(command);
        try
        {
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical6 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken) ||
                    reader.IsDBNull(0) || reader.IsDBNull(1))
                    throw new InvalidDataException("The original Rules journal identity is missing.");
                var epoch = reader.GetString(0);
                var head = reader.GetInt64(1);
                if (!IsLowerHex(epoch, 32) || head < 0 ||
                    await reader.ReadAsync(cancellationToken))
                    throw new InvalidDataException("The original Rules journal identity is invalid.");
                return (epoch, head);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> OriginalRuleAccountLifetimeMatchesAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string accountIncarnationId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT EXISTS(SELECT 1 FROM accounts AS account
                WHERE typeof(account.id) = 'text'
                  AND account.id COLLATE BINARY = $accountId
                  AND typeof(account.account_incarnation_id) = 'text'
                  AND account.account_incarnation_id COLLATE BINARY = $incarnation);
            """, transaction);
        await using var profilePhysical7 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$accountId", accountId);
            AddParameter(command, "$incarnation", accountIncarnationId);
            return await command.ExecuteScalarAsync(cancellationToken) is long value && value == 1;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<RuleOriginalApplyResult> MarkOriginalRuleExecutionHeldAsync(
        SqliteConnection connection, string executionId, string epoch,
        string rosterSha256, string reason,
        IReadOnlyList<RuleOriginalApplyHeldSource> heldSources,
        Action<RuleOriginalApplyResult> retainKnownHeld,
        CancellationToken cancellationToken,FutureRuleExecutionContext? future=null)
    {
        ArgumentNullException.ThrowIfNull(retainKnownHeld);
        var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
        using var profilePhysical8 = RetainProfileSqlResourceSynchronously(transaction);
        try
        {
            {
            var command = CreateCommand(connection, """
            UPDATE rule_original_executions
            SET state = 'held', terminal_at_utc = $terminal
            WHERE execution_id = $id COLLATE BINARY
              AND database_epoch = $epoch COLLATE BINARY
              AND state = 'pending';
            """, transaction);
                await using var profilePhysical9 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$terminal", DateTimeOffset.UtcNow.ToString("O"));
                    AddParameter(command, "$id", executionId);
                    AddParameter(command, "$epoch", epoch);
                    if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                        throw new InvalidDataException("The original Rules hold lost its reservation.");
                }
                catch (Exception profileBodyFailure)
                {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            if(future is not null)
            {
                var origin=future.Preparation.Origin;
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    UPDATE rule_future_arrivals SET revision=revision+1,original_revision=revision+1,
                        state=7,original_state=7,updated_at=$now
                    WHERE activation_id=$activation COLLATE BINARY AND observed_uid=$uid
                        AND execution_id=$execution COLLATE BINARY AND state=3 AND revision=$revision;
                    ""","The known held original lost its exact future work link.",cancellationToken,
                    ("$activation",origin.ActivationId),("$uid",(long)origin.ObservedUid),("$execution",executionId),
                    ("$revision",checked(origin.WorkRevision+1)),("$now",FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            }
            var (_, head) = await ReadOriginalJournalIdentityAsync(
                connection, transaction, cancellationToken);
            var candidate = new RuleOriginalApplyResult(executionId, epoch, head,
                rosterSha256, RuleOriginalApplyDisposition.HeldAfterReservation, [])
            {
                HeldReason = reason,
                HeldSources = heldSources
            };
            await transaction.CommitAsync(cancellationToken);
            // The mandatory private caller callback is already allocated and only
            // assigns its known Held result. Retain actual SQL truth before the
            // enclosing transaction's disposal can throw and suppress this return.
            retainKnownHeld(candidate);
            return candidate;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<RuleApplyResult> ApplyOriginalRuleGroupInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        IRetainedMailRuleDocumentOperation document,
        RuleApplyMessagePlan plan,
        IQueueCreationIdentityAdmission? queueAdmission,
        IDisposable? retainedAccount,
        string expectedAccountIncarnationId,
        string executionId, int groupOrdinal,
        CancellationToken cancellationToken,FutureRuleExecutionContext? future=null)
    {
        var expected = plan.ExpectedMessage with
        {
            To = Array.AsReadOnly(plan.ExpectedMessage.To.ToArray()),
            Cc = Array.AsReadOnly(plan.ExpectedMessage.Cc.ToArray())
        };
        var proposed = Array.AsReadOnly(plan.Actions.ToArray());
        var creationIdentity = plan.CreationIdentity;
            var verifiedFuture = future is null ? null : await ValidateFutureExecutionBeforeEffectAsync(
                connection,transaction,document,queueAdmission!,executionId,future,cancellationToken).ConfigureAwait(false);
            if(future is not null && verifiedFuture is null) return Declined(RuleApplyDisposition.Held);
            var current = verifiedFuture?.Summary ?? await ReadSummaryAsync(connection, expected.Id, cancellationToken, transaction);
            if (current is null || !SameRuleMatchSource(expected, current))
                return Declined(RuleApplyDisposition.Stale);
            if (LegacySampleMailboxIdentity.IsReservedAccountId(current.AccountId))
                return Declined(RuleApplyDisposition.Conflict);

            MailProviderKind providerKind;
        {
            var account = CreateCommand(connection,
                "SELECT provider_kind FROM accounts WHERE id = $accountId;", transaction);
            await using var profilePhysical10 = RetainProfileSqlResource(account);
            try
                {
                    AddParameter(account, "$accountId", current.AccountId);
                    var value = await account.ExecuteScalarAsync(cancellationToken) as string;
                    if (value is null || !Enum.TryParse(value, out providerKind) ||
                        !Enum.IsDefined(providerKind))
                        return Declined(RuleApplyDisposition.Stale);
                }
            catch (Exception profileBodyFailure)
            {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
            var providerReplay = providerKind is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph or
                MailProviderKind.ImapSmtp;
            if (providerKind != plan.ExpectedProviderKind)
                return Declined(RuleApplyDisposition.Stale);

            IReadOnlyList<MailFolder> folders;
            if(verifiedFuture is not null) folders=Array.AsReadOnly(new[]{verifiedFuture.SourceFolder,verifiedFuture.DestinationFolder});
            else
        {
                var folderQuery = CreateCommand(connection, """
                SELECT id, account_id, name, kind, provider_path, total_count, unread_count
                FROM folders WHERE account_id = $accountId;
                """, transaction);
            await using var profilePhysical11 = RetainProfileSqlResource(folderQuery);
            try
                {
                    AddParameter(folderQuery, "$accountId", current.AccountId);
                    folders = await ReadFoldersAsync(folderQuery, cancellationToken);
            }
            catch (Exception profileBodyFailure)
            {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            var byFolderId = folders.ToDictionary(folder => folder.Id, StringComparer.Ordinal);
            if (!byFolderId.TryGetValue(current.FolderId, out var sourceFolder) ||
                !SameRuleSourceFolder(plan.ExpectedSourceFolder, sourceFolder))
                return Declined(RuleApplyDisposition.Stale);

            IReadOnlyList<MailLabel> labels;
            if(verifiedFuture is not null) labels=Array.Empty<MailLabel>();
            else
        {
                var labelQuery = CreateCommand(connection, """
                SELECT id, account_id, name, color, provider_path
                FROM labels WHERE account_id = $accountId;
                """, transaction);
            await using var profilePhysical12 = RetainProfileSqlResource(labelQuery);
            try
                {
                    AddParameter(labelQuery, "$accountId", current.AccountId);
                    labels = await ReadLabelsAsync(labelQuery, cancellationToken);
                }
            catch (Exception profileBodyFailure)
            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
            var byLabelId = labels.ToDictionary(label => label.Id, StringComparer.Ordinal);

            string? activeRun;
        {
                var runQuery = CreateCommand(connection, """
                SELECT active.run_fingerprint
                FROM local_import_active_thunderbird_runs AS active
                JOIN local_import_source_runs AS source ON source.run_fingerprint = active.run_fingerprint
                JOIN accounts AS account ON account.id = active.account_id
                WHERE active.account_id = $account AND active.is_active = 1
                  AND source.target_account_id = active.account_id
                  AND source.kind = 2 AND account.provider_kind = 'ThunderbirdImport';
                """, transaction);
            await using var profilePhysical13 = RetainProfileSqlResource(runQuery);
            try
                {
                    AddParameter(runQuery, "$account", current.AccountId);
                    activeRun = await runQuery.ExecuteScalarAsync(cancellationToken) as string;
            }
            catch (Exception profileBodyFailure)
            {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            var activeRuns = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [current.AccountId] = activeRun
            };

            // The issuer reuses the exact UI preview engine over its retained whole
            // document. A changed earlier StopProcessing rule or target metadata
            // cannot be reduced to a check of only the selected rule.
            var fresh = future is null
                ? document.PreviewSafeActions(current,providerKind,byFolderId,byLabelId,activeRuns)
                : document.PreviewFutureListAction(current,providerKind,byFolderId,future.Preparation.Origin);
            if (fresh.Count != proposed.Count || !fresh.SequenceEqual(proposed))
                return Declined(RuleApplyDisposition.Conflict);

            var sourcePath = sourceFolder.ProviderPath ?? sourceFolder.Name;
            if (providerReplay && (string.IsNullOrWhiteSpace(sourcePath) ||
                                   string.IsNullOrWhiteSpace(current.ProviderMessageId)))
                return Declined(RuleApplyDisposition.Conflict);
            var originalLocation = providerReplay
                ? new RemoteMessageLocation(sourcePath, current.ProviderMessageId!)
                : null;

            // Validate and serialize every provider payload before the first SQL
            // projection. The transaction's current source, not a stale UI fallback,
            // supplies the provider location for every ordered action.
            var operations = new QueuedMailOperation?[fresh.Count];
            var operationKinds = new MessageOperationKind?[fresh.Count];
            var createdAt = DateTimeOffset.UtcNow;
            for (var index = 0; index < fresh.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var action = fresh[index];
                object? payload = null;
                MessageOperationKind? kind = null;
                switch (action.Kind)
                {
                    case RuleApplyActionKind.MarkRead when providerReplay:
                        kind = MessageOperationKind.MarkRead;
                        payload = new MarkReadMailOperation(originalLocation!, true);
                        break;
                    case RuleApplyActionKind.Flag when providerReplay:
                        kind = MessageOperationKind.Flag;
                        payload = new FlagMailOperation(originalLocation!, true);
                        break;
                    case RuleApplyActionKind.MoveToFolder:
                        if (action.TargetId is null || !byFolderId.TryGetValue(action.TargetId, out var destination))
                            return Declined(RuleApplyDisposition.Conflict);
                        if (providerReplay)
                        {
                            var destinationPath = destination.ProviderPath ?? destination.Name;
                            if (string.IsNullOrWhiteSpace(destinationPath))
                                return Declined(RuleApplyDisposition.Conflict);
                            if(future is not null)
                            {
                                kind=MessageOperationKind.Move;payload=new MoveMailOperation(originalLocation!,destinationPath);
                            }
                            else switch (destination.Kind)
                            {
                                case WellKnownFolder.Trash:
                                    kind = MessageOperationKind.Delete;
                                    payload = new DeleteMailOperation(originalLocation!, Permanent: false);
                                    break;
                                case WellKnownFolder.Archive:
                                    kind = MessageOperationKind.Archive;
                                    payload = new ArchiveMailOperation(originalLocation!, destinationPath);
                                    break;
                                default:
                                    kind = MessageOperationKind.Move;
                                    payload = new MoveMailOperation(originalLocation!, destinationPath);
                                    break;
                            }
                        }
                        break;
                    case RuleApplyActionKind.ApplyLabel:
                        if (action.TargetId is null || !byLabelId.TryGetValue(action.TargetId, out var label))
                            return Declined(RuleApplyDisposition.Conflict);
                        if ((providerKind is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph) &&
                            !string.IsNullOrWhiteSpace(label.ProviderPath))
                        {
                            kind = MessageOperationKind.ApplyLabel;
                            payload = new LabelMailOperation(originalLocation!, label.ProviderPath, label.Name);
                        }
                        break;
                }
                if (kind is not { } selectedKind) continue;
                operationKinds[index] = selectedKind;
                // Version 1 stable ID: original execution ID plus zero-based
                // roster-group and action ordinals. A retry of this ID is
                // forbidden; reconciliation observes its retained journal row.
                operations[index] = new QueuedMailOperation(
                    Id: $"rules-{executionId}-{groupOrdinal:x3}-{index:x4}",
                    Kind: selectedKind,
                    AccountId: current.AccountId,
                    MessageId: current.Id,
                    CreatedAt: createdAt.AddTicks(index),
                    SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(selectedKind, payload!),
                    AttemptCount: 0) { CreationIdentity = creationIdentity, RulesOriginFormat = future is null ? 0 : 4 };
            }

            // One message plan commits as a unit. A real queued action must also
            // have the live issuer-owned writer retained across this whole SQL commit.
            // Keep the existing typed SQL claim and per-INSERT checks as separate fences.
            if (operations.FirstOrDefault(operation => operation is not null) is { } firstQueuedOperation)
            {
                if (retainedAccount is null || queueAdmission?.Identity != creationIdentity)
                    return Declined(RuleApplyDisposition.Held);
                try
                {
                    await RequireQueueCreationIdentityForInsertAsync(
                        connection, transaction, firstQueuedOperation, cancellationToken);
                }
                catch (InvalidOperationException)
                {
                    return Declined(RuleApplyDisposition.Held);
                }
            }

            // The existing queue payloads all name the original provider
            // location. More than one queued location change would need a
            // separately proved route chain even when SQLite can project the
            // intermediate local folders. IMAP additionally requires its
            // existing predecessor/confirmed-source admission.
            if (providerReplay)
            {
                var moveCount = 0;
                foreach (var queued in operations)
                {
                    if (queued is null || queued.Kind is not (MessageOperationKind.Move or
                        MessageOperationKind.Restore or MessageOperationKind.Archive or
                        MessageOperationKind.Delete))
                        continue;
                    if (++moveCount > 1)
                        return Declined(RuleApplyDisposition.Held);
                    if (providerKind != MailProviderKind.ImapSmtp) continue;
                    try
                    {
                        await AdmitDirectImapLocationChangingEnqueueAsync(
                            connection, transaction, queued, cancellationToken);
                    }
                    catch (Exception error) when (error is ImapQueuedMoveNeedsReviewException or
                        ProviderMessageLocationUncertainException)
                    {
                        return Declined(RuleApplyDisposition.Held);
                    }
                }
            }

            var receipts = new List<RuleApplyActionReceipt>(fresh.Count);
            var projectedFolderId = current.FolderId;
            var recount = false;
            for (var index = 0; index < fresh.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var action = fresh[index];
                var operation = operations[index];
                if (operation is not null)
                    await InsertFreshMessageOperationAsync(connection, transaction, operation, cancellationToken);
                string? previousFolderId = null;
                string? previousPlacement = null;
                string? committedPlacement = null;
                switch (action.Kind)
                {
                    case RuleApplyActionKind.MarkRead:
                        await ExecuteNonQueryAsync(connection,
                            "UPDATE messages SET is_read = 1 WHERE id = $id AND account_id = $account;",
                            cancellationToken, transaction, ("$id", current.Id), ("$account", current.AccountId));
                        recount = true;
                        break;
                    case RuleApplyActionKind.Flag:
                        await ExecuteNonQueryAsync(connection,
                            "UPDATE messages SET is_flagged = 1 WHERE id = $id AND account_id = $account;",
                            cancellationToken, transaction, ("$id", current.Id), ("$account", current.AccountId));
                        break;
                    case RuleApplyActionKind.MoveToFolder:
                        previousFolderId = projectedFolderId;
                        projectedFolderId = action.TargetId!;
                        previousPlacement = await ScalarAsync<string>(connection, """
                            SELECT generation FROM message_folder_placements
                            WHERE message_id COLLATE BINARY = $messageId;
                            """, cancellationToken, transaction,
                            ("$messageId", current.Id));
                        if (!IsValidMessageIncarnation(previousPlacement))
                            return Declined(RuleApplyDisposition.Held);
                        await PreserveInitialProviderLocationAsync(connection, transaction,
                            current.AccountId, current.Id, cancellationToken);
                {
                            var update = CreateCommand(connection, """
                            UPDATE messages SET folder_id = $folder
                            WHERE id = $id COLLATE BINARY
                              AND account_id = $account COLLATE BINARY
                              AND folder_id = $source COLLATE BINARY
                              AND EXISTS(SELECT 1 FROM message_row_incarnations AS row
                                  WHERE row.message_id = $id COLLATE BINARY
                                    AND row.incarnation = $incarnation COLLATE BINARY)
                              AND EXISTS(SELECT 1 FROM message_folder_placements AS place
                                  WHERE place.message_id = $id COLLATE BINARY
                                    AND place.generation = $placement COLLATE BINARY)
                              AND EXISTS(SELECT 1 FROM accounts AS account
                                  WHERE account.id = $account COLLATE BINARY
                                    AND typeof(account.account_incarnation_id) = 'text'
                                    AND account.account_incarnation_id = $accountIncarnation COLLATE BINARY);
                            """, transaction);
                    await using var profilePhysical14 = RetainProfileSqlResource(update);
                    try
                            {
                                AddParameter(update, "$folder", projectedFolderId);
                                AddParameter(update, "$id", current.Id);
                                AddParameter(update, "$account", current.AccountId);
                                AddParameter(update, "$source", previousFolderId);
                                AddParameter(update, "$incarnation", expected.LocalIncarnationToken);
                                AddParameter(update, "$placement", previousPlacement);
                                AddParameter(update, "$accountIncarnation", expectedAccountIncarnationId);
                                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                                    return Declined(RuleApplyDisposition.Held);
                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        committedPlacement = await ScalarAsync<string>(connection, """
                            SELECT generation FROM message_folder_placements
                            WHERE message_id COLLATE BINARY = $messageId;
                            """, cancellationToken, transaction,
                            ("$messageId", current.Id));
                        if (!IsValidMessageIncarnation(committedPlacement) ||
                            string.Equals(committedPlacement, previousPlacement,
                                StringComparison.Ordinal))
                            return Declined(RuleApplyDisposition.Held);
                        recount = true;
                        break;
                    case RuleApplyActionKind.ApplyLabel:
                        // Repeated ApplyLabel actions remain idempotent within this
                        // transaction, but a retained foreign/orphan link holds the
                        // entire rule plan before it can change message history.
                        if (!await IsVerifiedMessageLabelPresentAsync(
                                connection, transaction, current.Id, action.TargetId!, cancellationToken))
                            await ExecuteNonQueryAsync(connection, """
                                INSERT INTO message_labels (message_id, label_id)
                                VALUES ($messageId, $labelId);
                                """, cancellationToken, transaction,
                                ("$messageId", current.Id), ("$labelId", action.TargetId));
                        break;
                    default:
                        throw new InvalidDataException("The admitted rule action is unsupported.");
                }
                receipts.Add(new RuleApplyActionReceipt(action.RuleId, action.Kind,
                    operation?.Id, operationKinds[index], previousFolderId)
                {
                    PreviousPlacementGeneration = previousPlacement,
                    CommittedPlacementGeneration = committedPlacement
                });
            }
            if (recount)
                await RecalculateFolderCountsAsync(connection, current.AccountId, cancellationToken, transaction);
            // The caller freezes all groups into one journal receipt and
            // performs the sole SQL commit after every group succeeds.
            if(future is not null && !await CaptureFuturePostQueueWitnessAsync(connection,transaction,future,cancellationToken).ConfigureAwait(false))
                return Declined(RuleApplyDisposition.Held);
            var staged = new RuleApplyResult(RuleApplyDisposition.Applied,
                Array.AsReadOnly(receipts.ToArray()));
            return staged;
    }
}
