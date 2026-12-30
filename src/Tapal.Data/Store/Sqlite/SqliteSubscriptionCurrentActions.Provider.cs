// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // New payloads are <=64KiB; the original preclaim64MiB loan exists BEFORE
    // factories. The64KiB helper credit is ONLY fixed origin/route bookkeeping.
    // Read receipt graphs have separate measured terminal+retirement working
    // credit on that SAME flight before provider entry and through full Close.
    // Neither counter is an exact CLR/native reservation or a cap increase.
    private const int SubscriptionActionRetainedWorkingCredit=MailSubscriptionCurrentActionsFormat.CompletionFixedWorkingCredit;

    private void RequireSubscriptionReadSource(CompletionFlight owner,RemoteMessageLocation source)
    {
        RequireCompletionOrigin(owner);
        if(owner.ProfileIntent is null || !owner.ProviderStarted || owner.ActualProvider is not {IsCompleted:false} || owner.Claim is not { } claim ||
            !OperationReplayRecovery.IsSubscriptionRead(claim) || claim.Kind!=MessageOperationKind.MarkRead ||
            !MailSubscriptionCurrentActionsFormat.IsQueueOrigin(claim.SubscriptionCurrentActions,claim.Id,claim.Kind) ||
            claim.CreationIdentity is not { } writer || source is null ||
            !OriginalCleaningDurableFormat.IsFolderReference(source.FolderProviderPath) ||
            !OriginalCleaningDurableFormat.IsFolderReference(source.ProviderMessageId) ||
            writer.ProviderKind==MailProviderKind.ImapSmtp && source.UidValidity is not >0)throw CompletionHeld();
        var request=ProviderNeutralMailOperationPayloads.Deserialize<MarkReadMailOperation>(claim);
        // In-memory provider location resolution cannot change this new Read's
        // actually inserted original route/UID epoch before its native request.
        if(!request.IsRead || request.Message!=source)throw CompletionHeld();
    }

    private void RecordSubscriptionReadObservation(CompletionFlight owner,MailSubscriptionReadProviderObservation observation,
        RemoteMessageLocation source)
    {
        RequireSubscriptionReadSource(owner,source);
        if(observation is not (MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead))
            throw CompletionHeld();
        lock(completionGate)
        {owner.SubscriptionReadObservation=observation;owner.SubscriptionReadSource=source;}
    }

    private void RequireNoLiveSubscriptionReadPredecessor(QueuedMailOperation candidate)
    {
        if(candidate.SubscriptionCurrentActions is null)return; //Old independent policy remains literal.
        lock(completionGate)
            foreach(var prior in completionFlights)
                if(prior.Claim is { } read && OperationReplayRecovery.IsSubscriptionRead(read) && read.AccountId==candidate.AccountId &&
                    prior.Close is not {IsCompletedSuccessfully:true})
                    throw CompletionHeld();
        // SQL separately requires exact same-ID positive predecessor/terminal/
        // retirement. This private original-owner exclusion closes the interval
        // between its retirement write and actual full Close Task completion.
    }

    private void RemoveClosedSubscriptionReadFlightsLocked()
    {
        while(true)
        {
            var closed=completionFlights.FirstOrDefault(owner=>
                (owner.SubscriptionReadPrerequisite is not null ||
                    owner.Claim is { } read && OperationReplayRecovery.IsSubscriptionRead(read)) &&
                owner.Close is {IsCompletedSuccessfully:true});
            if(closed is null)return;
            if(completionFlights.Remove(closed))completionPayloadCredit-=closed.Credit;
        }
    }

    private static bool RequiresSubscriptionReadPrerequisite(QueuedMailOperation value) =>
        value.SubscriptionCurrentActions is
            { Leg: MailSubscriptionCurrentActionLeg.Move, Actions: MailSubscriptionCurrentActions.MarkReadAndMove };

    // This is private custody for one actual Move claim, not a persisted Read
    // ACK or permission carried by a public state DTO. The original producer
    // joins both bounded attempts through its actual provider task/full Close.
    private enum SubscriptionStateReadPurpose { ReadPrerequisite, MoveRecovery }
    private sealed class SubscriptionReadPrerequisite(RemoteMessageLocation source, long requiredCredit)
    {
        internal readonly RemoteMessageLocation Source = source;
        internal long RequiredCredit = requiredCredit;
        internal int Attempts, RecoveryAttempts, VerifiedAttempt = -1;
        internal bool ObserverActive, ReceiverTaken, JsonAdmitted;
        internal Task? First, Second, FirstRecovery, SecondRecovery, Last;
        internal Task<bool>? FirstRead, SecondRead, FirstRecoveryRead, SecondRecoveryRead;
        internal Task? FirstNative, SecondNative;
        internal Task? Attempt(int at) => at == 0 ? First : Second;
    }

    private async Task ReserveSubscriptionReadPrerequisiteAsync(SqliteConnection connection,
        SqliteTransaction transaction, CompletionFlight owner, QueuedMailOperation claim, int payloadBytes)
    {
        if (!RequiresSubscriptionReadPrerequisite(claim) || owner.ProviderStarted ||
            owner.SubscriptionReadPrerequisite is not null) throw CompletionHeld();
        // The original64MiB preclaim loan already precedes these two bounded
        // source strings. No retained batch/receipt graph or predecessor payload
        // is materialized. Extra provider/model credit is admitted before entry.
        var source = await ReadSubscriptionReadPrerequisiteSourceAsync(connection, transaction,
            claim, owner.LeaseOwner).ConfigureAwait(false);
        var required = checked(payloadBytes + SubscriptionActionRetainedWorkingCredit +
            MailSubscriptionCurrentActionsFormat.RequiredReadVerificationWorkingCredit(
                OperationReplayRecovery.RequiresProviderStateVerification(claim),claim.CreationIdentity!.ProviderKind));
        lock (completionGate)
        {
            if (owner.ProviderStarted || owner.SubscriptionReadPrerequisite is not null ||
                !completionFlights.Contains(owner) || required > MaximumCompletionPayloadCredit)
                throw CompletionHeld();
            var retained = Math.Max(owner.Credit, required);
            var extra = retained - owner.Credit;
            if (extra > MaximumCompletionPayloadCredit - completionPayloadCredit) throw CompletionHeld();
            completionPayloadCredit += extra; owner.Credit = retained;
            owner.SubscriptionReadPrerequisite = new(source, required);
        }
    }

    private async Task<RemoteMessageLocation> ReadSubscriptionReadPrerequisiteSourceAsync(
        SqliteConnection connection, SqliteTransaction transaction, QueuedMailOperation claim, string leaseOwner)
    {
        if (!RequiresSubscriptionReadPrerequisite(claim) || claim.CreationIdentity is null) throw CompletionHeld();
        var command = CreateCommand(connection, $"""
            SELECT CASE WHEN typeof(member.read_provider_folder_path)='text' AND
                       length(member.read_provider_folder_path) BETWEEN 1 AND 4096 AND
                       length(CAST(member.read_provider_folder_path AS BLOB))<=16384 AND
                       instr(member.read_provider_folder_path,char(0))=0
                       THEN member.read_provider_folder_path ELSE NULL END,
                   CASE WHEN typeof(member.read_provider_message_id)='text' AND
                       length(member.read_provider_message_id) BETWEEN 1 AND 4096 AND
                       length(CAST(member.read_provider_message_id AS BLOB))<=16384 AND
                       instr(member.read_provider_message_id,char(0))=0
                       THEN member.read_provider_message_id ELSE NULL END,
                   member.read_provider_uid_validity
            FROM operation_queue candidate
              JOIN mail_cleaning_cohort_members member ON member.cohort_id=candidate.subscription_cohort_id
                   AND member.ordinal=candidate.subscription_member_ordinal
              JOIN operation_queue predecessor ON predecessor.id=candidate.subscription_required_read_operation_id
            WHERE candidate.id=$id COLLATE BINARY AND candidate.account_id=$account COLLATE BINARY
              AND candidate.status='processing' AND candidate.lease_owner=$lease COLLATE BINARY
              AND candidate.subscription_action_format=2 AND candidate.subscription_requested_actions=3
              AND candidate.subscription_action_leg='Move' AND ({CandidateQueueCreationWitnessSql})
              AND ({CandidateSubscriptionActionWitnessSql})
              AND predecessor.creation_incarnation_id IS candidate.creation_incarnation_id COLLATE BINARY
              AND predecessor.creation_provider_kind IS candidate.creation_provider_kind COLLATE BINARY
              AND predecessor.creation_primary_address IS candidate.creation_primary_address COLLATE BINARY
              AND predecessor.creation_principal_issuer IS candidate.creation_principal_issuer COLLATE BINARY
              AND predecessor.creation_principal_subject IS candidate.creation_principal_subject COLLATE BINARY
              AND predecessor.creation_principal_tenant_id IS candidate.creation_principal_tenant_id COLLATE BINARY
              AND predecessor.creation_imap_writer_generation IS candidate.creation_imap_writer_generation COLLATE BINARY
              AND predecessor.creation_imap_authority_digest IS candidate.creation_imap_authority_digest COLLATE BINARY;
            """, transaction);
        await using var retainedCommand = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$id", claim.Id); AddParameter(command, "$account", claim.AccountId);
            AddParameter(command, "$lease", leaseOwner);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () =>
                await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false));
            await using var retainedReader = RetireCompletionSqlResource(connection, reader);
            try
            {
                if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false) ||
                    reader.IsDBNull(0) || reader.IsDBNull(1)) throw CompletionHeld();
                // SQL bounds apply BEFORE either GetString factory.
                var folder = reader.GetString(0); var message = reader.GetString(1);
                uint? uid = null;
                if (!reader.IsDBNull(2))
                {
                    if (reader.GetFieldType(2) != typeof(long)) throw CompletionHeld();
                    var raw = reader.GetInt64(2);
                    if (raw is < 1 or > uint.MaxValue) throw CompletionHeld();
                    uid = (uint)raw;
                }
                if (!OriginalCleaningDurableFormat.IsFolderReference(folder) ||
                    !OriginalCleaningDurableFormat.IsFolderReference(message) ||
                    claim.CreationIdentity.ProviderKind == MailProviderKind.ImapSmtp && uid is null ||
                    await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false)) throw CompletionHeld();
                return new(folder, message, uid);
            }
            catch (Exception error) { RecordCompletionSqlBodyFailure(connection, error); throw; }
        }
        catch (Exception error) { RecordCompletionSqlBodyFailure(connection, error); throw; }
    }

    private Task VerifyRequiredSubscriptionReadBeforeMoveAsync(CompletionFlight owner,
        Func<RemoteMessageLocation, CancellationToken, Task<bool>> observe, CancellationToken token,
        SubscriptionStateReadPurpose purpose = SubscriptionStateReadPurpose.ReadPrerequisite)
    {
        ArgumentNullException.ThrowIfNull(observe); token.ThrowIfCancellationRequested();
        RequireCompletion(owner); RequireCompletionOrigin(owner);
        var claim = owner.Claim ?? throw CompletionHeld();
        if (!RequiresSubscriptionReadPrerequisite(claim)) throw CompletionHeld();
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (completionGate)
        {
            var state = owner.SubscriptionReadPrerequisite ?? throw CompletionHeld();
            var count = purpose == SubscriptionStateReadPurpose.MoveRecovery ? state.RecoveryAttempts : state.Attempts;
            if (!owner.ProviderStarted || owner.ActualProvider is not { IsCompleted: false } ||
                owner.Credit < state.RequiredCredit || count >= MailSubscriptionCurrentActionsFormat.MaximumRequiredReadVerificationAttempts)
                throw new OperationReplayLeaseLostException(claim.Id);
            if (state.Last is { } previous)
            {
                if (previous is not { IsCompleted: true } ||
                    !previous.IsCompletedSuccessfully && previous.Exception?.InnerException is not ProviderAuthenticationRejectedException)
                    throw new OperationReplayLeaseLostException(claim.Id);
            }
            var at = count;
            if (purpose == SubscriptionStateReadPurpose.MoveRecovery) state.RecoveryAttempts++;
            else state.Attempts++;
            state.VerifiedAttempt = -1; // A new authentication attempt never inherits a bool grant.
            var actual = RunAsync(state, at);
            if (purpose == SubscriptionStateReadPurpose.MoveRecovery)
            { if (at == 0) state.FirstRecovery = actual; else state.SecondRecovery = actual; }
            else { if (at == 0) state.First = actual; else state.Second = actual; }
            state.Last = actual;
            start.TrySetResult(true); return actual;
        }

        async Task RunAsync(SubscriptionReadPrerequisite state, int at)
        {
            await start.Task.ConfigureAwait(false);
            try
            {
                bool positive;
                lock (completionGate)
                { state.ObserverActive = true; state.ReceiverTaken = false; state.JsonAdmitted = false; }
                try
                {
                    var read = observe(state.Source, token) ?? throw CompletionHeld();
                    if (purpose == SubscriptionStateReadPurpose.MoveRecovery)
                    { if (at == 0) state.FirstRecoveryRead = read; else state.SecondRecoveryRead = read; }
                    else { if (at == 0) state.FirstRead = read; else state.SecondRead = read; }
                    positive = await read.ConfigureAwait(false);
                }
                finally { lock (completionGate) state.ObserverActive = false; }
                if (!positive || !state.ReceiverTaken ||
                    purpose==SubscriptionStateReadPurpose.ReadPrerequisite &&
                    (claim.CreationIdentity?.ProviderKind is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph) &&
                    !state.JsonAdmitted)throw new OperationReplayLeaseLostException(claim.Id);
                // Recovery returns only its actual original matcher DATA. No
                // Read prerequisite is published, and no fallible fresh Read
                // check may erase an already observed recovered Move result.
                if (purpose == SubscriptionStateReadPurpose.MoveRecovery) return;
                token.ThrowIfCancellationRequested();
                // Reobserve the actual lease/account/target and same exact source
                // after network return. The read-only physical helper is fully
                // awaited before any private positive prerequisite is published.
                var native = RunCompletionPhysicalAsync(owner, async (connection, transaction) =>
                {
                    var bytes = StrictReplayPayloadEncoding.GetByteCount(claim.SerializedPayload);
                    if (!await AdmitClaimedOperationReplayCoreAsync(connection, transaction, claim,
                            owner.LeaseOwner, bytes, CancellationToken.None).ConfigureAwait(false) ||
                        await ReadSubscriptionReadPrerequisiteSourceAsync(connection, transaction,
                            claim, owner.LeaseOwner).ConfigureAwait(false) != state.Source)
                        throw CompletionHeld();
                    return true;
                }, _ => { }); // A commit callback is deliberately NOT full physical return.
                if (at == 0) state.FirstNative = native; else state.SecondNative = native;
                await native.ConfigureAwait(false); token.ThrowIfCancellationRequested();
                RequireCompletion(owner); RequireCompletionOrigin(owner);
                lock (sourceSnapshotGate)
                lock (selectedInitializationFlightGate)
                lock (completionGate)
                {
                    if (!ReferenceEquals(owner.SubscriptionReadPrerequisite, state) ||
                        state.Attempts != at + 1 || owner.FirstFailure is not null || owner.RetirementFailure is not null ||
                        sourceStoreClosing || selectedInitializationClosing || completionClosing)
                        throw CompletionHeld();
                    state.VerifiedAttempt = at;
                }
            }
            catch (ProviderAuthenticationRejectedException) { throw; } // Original bounded token recovery owns this.
            catch (OperationCanceledException) { throw; }
            catch (OperationReplayLeaseLostException) { throw; }
            catch (Exception error) { throw new OperationReplayLeaseLostException(claim.Id, error); }
        }
    }

    private async Task<ProviderOperationStateMatch> ObserveSubscriptionMoveRecoveryStateAsync(CompletionFlight owner,
        Func<CancellationToken, Task<ProviderOperationStateMatch>> observe, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(observe);
        var result = ProviderOperationStateMatch.Unknown;
        await VerifyRequiredSubscriptionReadBeforeMoveAsync(owner, async (_, cancellation) =>
        {
            result = await observe(cancellation).ConfigureAwait(false);
            return result is ProviderOperationStateMatch.Applied or ProviderOperationStateMatch.NotApplied;
        }, token, SubscriptionStateReadPurpose.MoveRecovery).ConfigureAwait(false);
        return result;
    }

    private int? TakeRequiredSubscriptionReadResponseLimit(CompletionFlight owner,
        MailProviderKind provider, string providerMessageId, RemoteMessageLocation? exactLocation)
    {
        RequireCompletionOrigin(owner);
        lock (completionGate)
        {
            var state = owner.SubscriptionReadPrerequisite;
            if (state is null || !state.ObserverActive) return null; // Original ordinary state-read behavior.
            if (state.ReceiverTaken || owner.Claim?.CreationIdentity?.ProviderKind != provider ||
                providerMessageId != state.Source.ProviderMessageId || owner.Credit < state.RequiredCredit ||
                provider == MailProviderKind.ImapSmtp && exactLocation != state.Source ||
                owner.ActualProvider is not { IsCompleted: false }) throw CompletionHeld();
            state.ReceiverTaken = true;
            return MailSubscriptionCurrentActionsFormat.MaximumRequiredReadVerificationResponseBytes;
        }
    }

    private void AdmitRequiredSubscriptionReadJson(CompletionFlight owner,ReadOnlyMemory<byte> responseBytes)
    {
        RequireCompletionOrigin(owner);owner.Cancellation.ThrowIfCancellationRequested();
        lock(completionGate)
        {
            var state=owner.SubscriptionReadPrerequisite ?? throw CompletionHeld();
            if(!state.ObserverActive || !state.ReceiverTaken || state.JsonAdmitted ||
                owner.Claim?.CreationIdentity?.ProviderKind is not (MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph) ||
                owner.ActualProvider is not {IsCompleted:false} || owner.Credit<state.RequiredCredit)
                throw CompletionHeld();
            // SAME original no-model loop, borrowing actual receiver bytes.
            // Nothing is decoded or copied by this inspection. Its prepaid
            // raw/error allowance already exists before the reader is entered.
            var working=OriginalCleaningBatchJson.MeasureRequiredReadStateJsonWorking(responseBytes.Span);
            owner.Cancellation.ThrowIfCancellationRequested();
            var required=checked(state.RequiredCredit+working);
            if(required>MaximumCompletionPayloadCredit)throw CompletionHeld();
            var retained=Math.Max(owner.Credit,required);var extra=retained-owner.Credit;
            if(extra>MaximumCompletionPayloadCredit-completionPayloadCredit)throw CompletionHeld();
            completionPayloadCredit+=extra;owner.Credit=retained;state.RequiredCredit=required;
            state.JsonAdmitted=true; // DATA-only working admission, never Read success.
        }
    }

    private static void RequireKnownSubscriptionReadPrerequisite(CompletionFlight owner)
    {
        if (owner.Claim is not { } claim || !RequiresSubscriptionReadPrerequisite(claim)) return;
        var state = owner.SubscriptionReadPrerequisite ?? throw CompletionHeld();
        if (state.VerifiedAttempt < 0 || state.VerifiedAttempt != state.Attempts - 1 ||
            state.Attempt(state.VerifiedAttempt) is not { IsCompletedSuccessfully: true } ||
            !ReferenceEquals(state.Last, state.Attempt(state.VerifiedAttempt)) ||
            owner.FirstFailure is not null || owner.RetirementFailure is not null ||
            Volatile.Read(ref owner.Store.sourceStoreClosing) ||
            Volatile.Read(ref owner.Store.selectedInitializationClosing) || Volatile.Read(ref owner.Store.completionClosing))
            throw new OperationReplayLeaseLostException(claim.Id);
    }

    private async Task SetSubscriptionReadClaimedTerminalAsync(SqliteConnection connection,SqliteTransaction transaction,
        CompletionFlight owner,string disposition)
    {
        var claim=owner.Claim ?? throw CompletionHeld();var origin=claim.SubscriptionCurrentActions ?? throw CompletionHeld();
        if(!OperationReplayRecovery.IsSubscriptionRead(claim) || !MailSubscriptionCurrentActionsFormat.IsQueueOrigin(origin,claim.Id,claim.Kind))
            throw CompletionHeld();
        var positive=owner.SubscriptionReadObservation is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead;
        var observation=positive?owner.SubscriptionReadObservation:
            disposition=="completed"?MailSubscriptionReadProviderObservation.Unconfirmed:MailSubscriptionReadProviderObservation.Held;
        var source=positive?owner.SubscriptionReadSource:null;
        if(positive && source is null)throw CompletionHeld();
        var admission=EnterSubscriptionReadCompletionWorking(owner,retirement:false);
        var child=await ReadSubscriptionActionBatchAsync(connection,transaction,origin.CohortId,origin.BatchId,admission,
            CancellationToken.None,owner.SubscriptionReadWorking).ConfigureAwait(false);
        var row=child.Intent.CurrentActionsPlan!.Rows.SingleOrDefault(value=>value.Ordinal==origin.MemberOrdinal) ?? throw CompletionHeld();
        var prior=child.Receipt?.CurrentActionsReceipt?.Rows.SingleOrDefault(value=>value.Ordinal==origin.MemberOrdinal)?.Read;
        if(child.Phase!=MailCleaningCohortBatchPhase.Settled || row.Read?.OperationId!=claim.Id || prior?.OriginalWitness is not { } witness ||
            witness.QueueOperationId!=claim.Id || witness.Writer!=claim.CreationIdentity || witness.CreatedAtUtc!=claim.CreatedAt ||
            !admission.Charge(workingBytes:checked(8L*claim.SerializedPayload.Length+16384)))throw CompletionHeld();
        var encoded=StrictReplayPayloadEncoding.GetBytes(claim.SerializedPayload);string digest;
        try{digest=Convert.ToHexStringLower(SHA256.HashData(encoded));}finally{CryptographicOperations.ZeroMemory(encoded);}
        if(digest!=witness.PayloadSha256 || positive && witness.SourceLocation!=source)throw CompletionHeld();
        var cleanup=owner.RetirementFailure is not null || owner.ActualProviderFailure is not null;
        await WriteLocalProfileRowAsync(connection,transaction,"""
            UPDATE mail_cleaning_cohort_members SET read_provider_observation=$observation,
                read_provider_terminal_known=1,read_provider_cleanup_held=CASE WHEN read_provider_cleanup_held=1 THEN 1 ELSE $cleanup END,
                read_provider_folder_path=$folder,read_provider_message_id=$message,read_provider_uid_validity=$uid
            WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND read_operation_id=$operation
                AND read_queue_operation_id=$operation AND read_local_outcome IN('AlreadyRead','Committed');
            ""","The original Read terminal observation changed.",CancellationToken.None,
            ("$observation",observation.ToString()),("$cleanup",cleanup?1:0),("$folder",source?.FolderProviderPath),
            ("$message",source?.ProviderMessageId),("$uid",source?.UidValidity),("$parent",origin.CohortId),
            ("$ordinal",origin.MemberOrdinal),("$batch",origin.BatchId),("$operation",claim.Id)).ConfigureAwait(false);
        await RefreshSubscriptionReadProviderReceiptAsync(connection,transaction,child,origin.MemberOrdinal,admission,CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RetainSubscriptionReadFlightRetirementAsync(CompletionFlight owner)
    {
        var claim=owner.Claim;
        if(claim is null || !OperationReplayRecovery.IsSubscriptionRead(claim) || !owner.TerminalCommitted ||
            owner.TerminalDisposition!="completed" || owner.SubscriptionReadObservation is not
                (MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead))return;
        // Called only from the original registered producer's finally, after
        // its actual provider and terminal command Tasks were joined. Waiting
        // for ProducerSettlement here would self-join that same producer.
        if(owner.Settled || owner.ProfileIntent is null || owner.ActualProvider is not {IsCompleted:true} ||
            owner.ActualCommand is {IsCompleted:false} || owner.OtherCommand is {IsCompleted:false})throw CompletionHeld();
        var clean=owner.FirstFailure is null && owner.RetirementFailure is null && !owner.BodyFailed &&
            owner.ActualProvider.IsCompletedSuccessfully;
        var origin=claim.SubscriptionCurrentActions ?? throw CompletionHeld();
        var admission=EnterSubscriptionReadCompletionWorking(owner,retirement:true);
        await RunCompletionPhysicalAsync(owner,async(connection,transaction)=>
        {
            var token=CancellationToken.None;
            var child=await ReadSubscriptionActionBatchAsync(connection,transaction,origin.CohortId,origin.BatchId,admission,token,
                owner.SubscriptionReadWorking).ConfigureAwait(false);
            if(child.Phase!=MailCleaningCohortBatchPhase.Settled)throw CompletionHeld();
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohort_members SET
                    read_provider_retirement_known=CASE WHEN read_provider_retirement_known=1 THEN 1 ELSE $clean END,
                    read_provider_cleanup_held=$cleanup
                WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND read_operation_id=$operation
                    AND read_queue_operation_id=$operation AND read_provider_observation=$observation AND read_provider_terminal_known=1
                    AND EXISTS(SELECT 1 FROM operation_queue q WHERE q.id=$operation AND q.status='completed' AND
                        q.subscription_action_format=2 AND q.subscription_action_leg='Read' AND q.subscription_cohort_id=$parent
                        AND q.subscription_batch_id=$batch AND q.subscription_member_ordinal=$ordinal);
                ""","The exact original Read full-flight retirement changed.",token,("$clean",clean?1:0),("$cleanup",clean?0:1),
                ("$parent",origin.CohortId),("$ordinal",origin.MemberOrdinal),("$batch",origin.BatchId),("$operation",claim.Id),
                ("$observation",owner.SubscriptionReadObservation.ToString())).ConfigureAwait(false);
            await RefreshSubscriptionReadProviderReceiptAsync(connection,transaction,child,origin.MemberOrdinal,admission,token).ConfigureAwait(false);
            return true;
        },changed=>owner.SubscriptionReadRetirementCommitted=changed).ConfigureAwait(false);
        owner.SubscriptionReadRetirementSettled=clean && owner.SubscriptionReadRetirementCommitted;
        // The original physical helper records failures on the SAME owner and
        // joins transaction/connection/lifecycle cleanup. Encompassing original
        // account/ProfileIntent retirement and actual Close still must settle;
        // the existing private same-account flight fence blocks dependent Move
        // until that actual full Close Task completed successfully.
    }

    private async Task RefreshSubscriptionReadProviderReceiptAsync(SqliteConnection connection,SqliteTransaction transaction,
        OriginalMailingListFrozenActionBatch child,long ordinal,MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        var image=child.Receipt ?? throw CompletionHeld();var values=image.CurrentActionsReceipt ?? throw CompletionHeld();
        var member=(await ReadFrozenCleaningMembersAsync(connection,transaction,child.Link.CohortId,ordinal,1,admission,token).ConfigureAwait(false))[0];
        var cells=member.CurrentActionRead ?? throw CompletionHeld();
        var rows=new MailSubscriptionCurrentActionRowReceipt[values.Rows.Count];
        for(var at=0;at<rows.Length;at++)
        {
            var row=values.Rows[at];
            if(row.Ordinal==ordinal)
            {
                var read=row.Read ?? throw CompletionHeld();
                row=row with {Read=read with {ProviderObservation=cells.ReadProviderObservation,ProviderTerminalKnown=cells.ReadProviderTerminalKnown,
                    ProviderRetirementKnown=cells.ReadProviderRetirementKnown,ProviderCleanupHeld=cells.ReadProviderCleanupHeld,
                    ProviderSourceLocation=cells.ReadProviderFolderPath is null?null:new(cells.ReadProviderFolderPath,
                        cells.ReadProviderMessageId ?? throw CompletionHeld(),cells.ReadProviderUidValidity)}};
            }
            rows[at]=row;
        }
        // This provider callback is reached only after the child's original
        // file/local settlement. Recompute current debt from the SAME native
        // member rows; carrying the old aggregate would make a genuinely
        // settled provider-cleanup hold permanent.
        var cleanup=await ScalarAsync<long>(connection,"""
            SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND batch_id=$batch AND
                (cleanup_held!=0 OR read_cleanup_held!=0 OR read_provider_cleanup_held!=0 OR
                 outcome='EffectUnconfirmed' OR read_local_outcome='Unconfirmed' OR
                 (operation_id IS NOT NULL AND physical_settlement_known!=1) OR
                 (read_operation_id IS NOT NULL AND read_physical_settlement_known!=1));
            """,token,transaction,("$parent",child.Link.CohortId),("$batch",child.Link.BatchId))!=0;
        var updated=image with {CurrentActionsReceipt=new(child.Link,Array.AsReadOnly(rows)),CleanupHeld=cleanup,
            State=cleanup?CleaningOperationBatchState.Partial:image.State};
        await WriteSubscriptionActionReceiptImageAsync(connection,transaction,child,updated,token).ConfigureAwait(false);
        await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,token).ConfigureAwait(false);
        RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false),
            MailCleaningCohortStorageFormat.SelectedBudget);
    }

    // One original completion-flight reservation. It is modeled working
    // credit, not a CLR/native allocation or a new budget/permission owner.
    private sealed record SubscriptionReadCompletionMeasure(long IntentBytes,long ReceiptBytes,
        long IntentTokens,long ReceiptTokens,long Rows);
    private sealed record SubscriptionReadCompletionWorking(string CohortId,string BatchId,
        MailSubscriptionCurrentActionsFormat.CompletionWorkingBound Bound)
    {
        internal long IntentBytes=>Bound.IntentBytes;
        internal long ReceiptBytes=>Bound.ReceiptBytes;
        internal long IntentModelWorkingBytes=>Bound.IntentModelWorkingBytes;
        internal long ReceiptModelWorkingBytes=>Bound.ReceiptModelWorkingBytes;
        internal long OutputWorkingBytes=>Bound.OutputWorkingBytes;
        internal long PhaseWorkingBytes=>Bound.PhaseWorkingBytes;
    }

    private async Task ReserveSubscriptionReadCompletionWorkingAsync(SqliteConnection connection,SqliteTransaction transaction,
        CompletionFlight owner,QueuedMailOperation claim,int payloadBytes)
    {
        var origin=claim.SubscriptionCurrentActions ?? throw CompletionHeld();
        if(!OperationReplayRecovery.IsSubscriptionRead(claim) || owner.SubscriptionReadWorking is not null || owner.ProviderStarted)
            throw CompletionHeld();
        // Before measurement factories, the existing 64MiB preclaim loan
        // covers <=20MiB raw BLOBs (2x original read credit), bounded scalar
        // fields and scanner state. No typed child graph is built here.
        var measurement=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget with
            {MaximumWorkingBytes=MaximumQueuedOutboundPayloadBytes});
        var shape=(SubscriptionReadCompletionMeasure)await ReadFrozenCleaningBatchVariantAsync(connection,transaction,
            origin.CohortId,origin.BatchId,measurement,MailSubscriptionCurrentActionsFormat.RowActionFormat,
            CancellationToken.None,measureCompletionWorking:true).ConfigureAwait(false);
        // SAME pure bound is also checked by original child Fits/Reserve
        // before any local effect. Actual measurements are no larger than
        // that conservative intent-derived guarantee for an admitted child.
        if(!MailSubscriptionCurrentActionsFormat.TryMeasureReadCompletionWorking(shape.IntentBytes,shape.IntentTokens,
            shape.ReceiptBytes,shape.ReceiptTokens,checked((int)shape.Rows),payloadBytes,out var working))throw CompletionHeld();
        var required=working.RequiredFlightCredit;
        lock(completionGate)
        {
            if(owner.ProviderStarted || owner.SubscriptionReadWorking is not null || !completionFlights.Contains(owner))throw CompletionHeld();
            var retained=Math.Max(owner.Credit,required);var extra=retained-owner.Credit;
            if(extra>MaximumCompletionPayloadCredit-completionPayloadCredit)throw CompletionHeld();
            // No wait/hold-and-expand cycle: denial throws before provider and
            // the original clean no-claim Close releases its actual loan.
            completionPayloadCredit+=extra;owner.Credit=retained;
            owner.SubscriptionReadWorking=new(origin.CohortId,origin.BatchId,working);
        }
    }

    private MailCleaningCohortStorageAdmission EnterSubscriptionReadCompletionWorking(CompletionFlight owner,bool retirement)
    {
        SubscriptionReadCompletionWorking working;
        lock(completionGate)
        {
            working=owner.SubscriptionReadWorking ?? throw CompletionHeld();
            if(!completionFlights.Contains(owner) || (retirement?owner.SubscriptionReadRetirementWorkingEntered:
                owner.SubscriptionReadTerminalWorkingEntered))throw CompletionHeld();
            if(retirement)owner.SubscriptionReadRetirementWorkingEntered=true;else owner.SubscriptionReadTerminalWorkingEntered=true;
        }
        // At most ONE graph attempt per phase. A failed command cannot build
        // unreserved retry graphs; actual ACK/cleanup debt remains retained.
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget with
            {MaximumWorkingBytes=working.PhaseWorkingBytes});
        if(!admission.Charge(workingBytes:working.OutputWorkingBytes))throw CompletionHeld();
        return admission;
    }

    private void RequireReceiptWithinLiveSubscriptionReadWorking(OriginalMailingListFrozenActionBatch child,ReadOnlySpan<byte> encoded)
    {
        lock(completionGate)
            foreach(var owner in completionFlights)
                if(owner.Close is not {IsCompletedSuccessfully:true} && owner.SubscriptionReadWorking is { } working &&
                    working.CohortId==child.Link.CohortId && working.BatchId==child.Link.BatchId)
                {
                    if(encoded.Length>working.ReceiptBytes ||
                        OriginalCleaningBatchJson.MeasureRetainedLinkedJsonWorkingBytes(encoded,
                            OriginalCleaningBatchJson.MaximumRetainedReceiptBytes)>working.ReceiptModelWorkingBytes)
                        throw CompletionHeld(); // No native receipt UPDATE has entered.
                }
    }
}
