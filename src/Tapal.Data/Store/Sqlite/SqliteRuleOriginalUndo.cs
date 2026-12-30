using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<RuleOriginalUndoResult> RestoreOriginalMailRuleMovesAsync(
        RuleOriginalUndoRequest request, IQueueCreationIdentityAdmission? queueAdmission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request); cancellationToken.ThrowIfCancellationRequested();
        // Freeze all source/current-route data and the same explicit attempt ID
        // before any account/lifecycle/native admission. This returns no issuer.
        var undo=RuleOriginalUndoCodec.Encode(request);request=undo.Request;
        var continuityIssuer=Volatile.Read(ref boundRuleOriginalContinuityIssuer) as IRuleOriginalUndoContinuityIssuer ??
            throw new InvalidOperationException("Original move Undo has no configured actual continuity coordinator.");
        if(continuityIssuer.Binding.ProfileFingerprint!=request.SourceOriginal.ProfileFingerprint ||
            continuityIssuer.Binding.DatabaseEpoch!=request.SourceOriginal.ExpectedDatabaseEpoch ||
            !HasBoundRuleOriginalContinuityIssuer(continuityIssuer))
            throw new InvalidOperationException("The selected original Undo profile binding changed.");
        IDisposable? accountOperation=null;Tapal.Core.Contracts.IProfileMutationExecution? lifecycleExecution = null; ProfileOwnedDatabaseLease? lifecycle=null;SqliteConnection? connection=null;
        SqliteTransaction? transaction=null;RetainedRuleOriginalContinuityJournalReader? reader=null;
        IDisposable? writerPhase=null;RuleOriginalContinuityStoreLease? continuity=null;
        RuleOriginalUndoStoreContext? context=null;RuleOriginalUndoResult? known=null;Exception? first=null;
        var previousSequence=-1L;var reservationHead=-1L;
        try
        {
            var issuer=Volatile.Read(ref boundQueueCreationIdentityIssuer) ?? throw new InvalidOperationException("The current Undo account issuer is unavailable.");
            if(queueAdmission is null || queueAdmission.Identity.AccountId!=request.SourceRosterIdentity.AccountId ||
                queueAdmission.Identity.AccountIncarnationId!=request.SourceRosterIdentity.AccountIncarnationId ||
                queueAdmission.Identity.ProviderKind!=request.Moves[0].ProviderKind ||
                request.Moves[0].CreationIdentity is { } creation && queueAdmission.Identity!=creation)
                throw new InvalidOperationException("The current Undo account writer changed.");
            accountOperation=issuer.RetainOperation(queueAdmission,request.SourceRosterIdentity.AccountId);
            lifecycle=await AcquireOperationLeaseAsync(cancellationToken);
            lifecycleExecution = lifecycle.EnterExecution();
            await initializationGate.WaitAsync(cancellationToken);
            try{if(!initialized)throw new InvalidOperationException("Original Undo requires an established current database.");}
            finally{initializationGate.Release();}
            connection=await OpenExistingOriginalUndoConnectionAsync(readOnly:false,cancellationToken);
            long head;
            {
                var observation=AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred:true));
                using var profileAdditionalPhysical1 = RetainProfileSqlResourceSynchronously(observation);
                try
                {
                    try
                    {
                    if(!await HasOriginalUndoTableAsync(connection,observation,cancellationToken))
                        throw new InvalidOperationException("The supported original Undo migration is not established.");
                    var identity=await ReadOriginalJournalIdentityAsync(connection,observation,cancellationToken);
                    if(identity.Epoch!=request.SourceOriginal.ExpectedDatabaseEpoch || identity.Head<request.SourceOriginal.MinimumJournalHeadRevision)
                        throw new InvalidOperationException("The original Undo database continuity is held.");
                    await RequireActualOriginalUndoSourceAsync(connection,observation,undo,identity.Head,cancellationToken);
                    head=identity.Head;
                    }
                    catch(Exception error){ ProfileMutationDomain.RecordCurrentBodyFailure(error);first??=error;throw;}
                }
                catch (Exception profileBodyFailure)
                {
                    profileAdditionalPhysical1.RecordBodyFailure(profileBodyFailure);
                    ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
                    throw;
                }
            }
            reader=new(connection);context=new(undo,head,reader);
            continuity=await continuityIssuer.AcquireUndoAsync(context,cancellationToken);
            RequireOriginalUndoLease(continuityIssuer,continuity,context);
            var prepared=await continuity.PrepareAsync(cancellationToken);
            RequireOriginalUndoCheckpoint(continuityIssuer,continuity,context,prepared,RuleContinuityAnchorStage.Prepared,head,ref previousSequence);
            using(await reader.EnterWriterPhaseAsync(cancellationToken))
            {
                var reservation=AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred:false));
                using var profileAdditionalPhysical2 = RetainProfileSqlResourceSynchronously(reservation);
                try
                {
                    try
                    {
                    var identity=await ReadOriginalJournalIdentityAsync(connection,reservation,cancellationToken);
                    if(identity.Epoch!=request.SourceOriginal.ExpectedDatabaseEpoch || identity.Head!=head)
                        throw new InvalidOperationException("The original history changed before Undo reservation.");
                    await RequireActualOriginalUndoSourceAsync(connection,reservation,undo,head,cancellationToken);
                        {
                    var insert=CreateCommand(connection,"""
                    INSERT INTO rule_original_undos(undo_id,source_execution_id,prior_held_undo_id,database_epoch,profile_fingerprint,
                        undo_sha256,undo_bytes,move_group_count,reservation_revision,state,created_at_utc)
                    VALUES($id,$source,$prior,$epoch,$profile,$hash,$bytes,$count,$revision,'pending',$created);
                    """,reservation);
                            await using var profileAdditionalPhysical3 = RetainProfileSqlResource(insert);
                            try
                        {
                        try
                        {
                        AddParameter(insert,"$id",request.UndoId);AddParameter(insert,"$source",request.SourceOriginal.ExecutionId);
                        AddParameter(insert,"$prior",request.ReviewedPreviousHeldUndoId);AddParameter(insert,"$epoch",request.SourceOriginal.ExpectedDatabaseEpoch);
                        AddParameter(insert,"$profile",request.SourceOriginal.ProfileFingerprint);AddParameter(insert,"$hash",undo.Sha256);
                        AddParameter(insert,"$bytes",undo.CopyBytes());AddParameter(insert,"$count",undo.MoveGroupCount);
                        AddParameter(insert,"$revision",checked(head+1));AddParameter(insert,"$created",DateTimeOffset.UtcNow.ToString("O"));
                        if(await insert.ExecuteNonQueryAsync(cancellationToken)!=1)throw new InvalidDataException("Original Undo reservation was not inserted.");
                        }
                                catch(Exception error){ ProfileMutationDomain.RecordCurrentBodyFailure(error);first??=error;throw;}
                            }
                            catch (Exception profileBodyFailure)
                            {
                                profileAdditionalPhysical3.RecordBodyFailure(profileBodyFailure);
                                ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
                                throw;
                            }
                    }
                    var actual=await ReadOriginalJournalIdentityAsync(connection,reservation,cancellationToken);
                    await reservation.CommitAsync(cancellationToken);reservationHead=actual.Head;
                    }
                    catch(Exception error){ ProfileMutationDomain.RecordCurrentBodyFailure(error);first??=error;throw;}
                }
                catch (Exception profileBodyFailure)
                {
                    profileAdditionalPhysical2.RecordBodyFailure(profileBodyFailure);
                    ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
                    throw;
                }
            }
            var reserved=await continuity.ConfirmReservationAsync(reservationHead,cancellationToken);
            RequireOriginalUndoCheckpoint(continuityIssuer,continuity,context,reserved,RuleContinuityAnchorStage.Reserved,reservationHead,ref previousSequence);
            var mayStart=await continuity.ConfirmEffectsMayStartAsync(reservationHead,cancellationToken);
            RequireOriginalUndoCheckpoint(continuityIssuer,continuity,context,mayStart,RuleContinuityAnchorStage.EffectMayHaveStarted,reservationHead,ref previousSequence);
            writerPhase=await reader.EnterWriterPhaseAsync(cancellationToken);transaction=AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred:false));
            await RequireActualOriginalUndoSourceAsync(connection,transaction,undo,reservationHead,cancellationToken);
            var staged=new RuleOriginalUndoMoveReceipt[undo.MoveGroupCount];
            try
            {
                for(var i=0;i<staged.Length;i++)staged[i]=await RestoreOriginalRuleMoveInTransactionAsync(connection,transaction,undo,request.Moves[i],queueAdmission,accountOperation,cancellationToken);
            }
            catch(OriginalUndoAdmissionHeldException held)
            {
                // Every preceding projection/queue insert belongs to this same
                // transaction. Only a joined known rollback + retirement can
                // produce the whole Held no-restore result.
                await transaction.RollbackAsync(CancellationToken.None);RetireProfileSqlResourceSynchronously(transaction);transaction=null;
                known=await CommitOriginalUndoHeldAsync(connection,request,undo.Sha256,held.Message,value=>known=value,CancellationToken.None);
                writerPhase.Dispose();writerPhase=null;
                var checkpoint=await continuity.RecordOriginalUndoOutcomeAsync(known,CancellationToken.None);
                RequireOriginalUndoCheckpoint(continuityIssuer,continuity,context,checkpoint,RuleContinuityAnchorStage.LocalOutcomeKnown,known.JournalHeadRevision,ref previousSequence);
                var terminalHeld=await continuity.PublishTerminalOutcomeAsync(checkpoint,CancellationToken.None);
                RequireOriginalUndoCheckpoint(continuityIssuer,continuity,context,terminalHeld,RuleContinuityAnchorStage.TerminalPublication,known.JournalHeadRevision,ref previousSequence);
                return known;
            }
            await RecalculateFolderCountsAsync(connection,request.SourceRosterIdentity.AccountId,cancellationToken,transaction);
            var moves=Array.AsReadOnly(staged);var receipt=RuleOriginalUndoCodec.EncodeReceipt(undo,moves);
            var identityBefore=await ReadOriginalJournalIdentityAsync(connection,transaction,cancellationToken);
            {
                var terminal=CreateCommand(connection,"""
                UPDATE rule_original_undos SET state='acknowledged',receipt_sha256=$hash,receipt_bytes=$bytes,
                    terminal_revision=$revision,terminal_at_utc=$time
                WHERE undo_id=$id COLLATE BINARY AND source_execution_id=$source COLLATE BINARY
                    AND database_epoch=$epoch COLLATE BINARY AND undo_sha256=$undoHash COLLATE BINARY AND state='pending';
                """,transaction);
                await using var profileAdditionalPhysical4 = RetainProfileSqlResource(terminal);
                try
                {
                    try
                    {
                    AddParameter(terminal,"$hash",receipt.Sha256);AddParameter(terminal,"$bytes",receipt.CopyBytes());
                    AddParameter(terminal,"$revision",checked(identityBefore.Head+1));AddParameter(terminal,"$time",DateTimeOffset.UtcNow.ToString("O"));
                    AddParameter(terminal,"$id",request.UndoId);AddParameter(terminal,"$source",request.SourceOriginal.ExecutionId);
                    AddParameter(terminal,"$epoch",request.SourceOriginal.ExpectedDatabaseEpoch);AddParameter(terminal,"$undoHash",undo.Sha256);
                    if(await terminal.ExecuteNonQueryAsync(cancellationToken)!=1)throw new InvalidDataException("The complete Undo lost its pending reservation.");
                    }
                    catch(Exception error){ ProfileMutationDomain.RecordCurrentBodyFailure(error);first??=error;throw;}
                }
                catch (Exception profileBodyFailure)
                {
                    profileAdditionalPhysical4.RecordBodyFailure(profileBodyFailure);
                    ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
                    throw;
                }
            }
            var identityAfter=await ReadOriginalJournalIdentityAsync(connection,transaction,cancellationToken);
            var candidate=new RuleOriginalUndoResult(request.UndoId,request.SourceOriginal.ExecutionId,request.SourceOriginal.ExpectedDatabaseEpoch,
                identityAfter.Head,undo.Sha256,RuleOriginalUndoDisposition.AcknowledgedLocal,moves);
            await transaction.CommitAsync(cancellationToken);known=candidate;
            RetireProfileSqlResourceSynchronously(transaction);transaction=null;writerPhase.Dispose();writerPhase=null;
            var acknowledged=await continuity.RecordOriginalUndoOutcomeAsync(known,cancellationToken);
            RequireOriginalUndoCheckpoint(continuityIssuer,continuity,context,acknowledged,RuleContinuityAnchorStage.LocalOutcomeKnown,known.JournalHeadRevision,ref previousSequence);
            var terminalAcknowledged=await continuity.PublishTerminalOutcomeAsync(acknowledged,cancellationToken);
            RequireOriginalUndoCheckpoint(continuityIssuer,continuity,context,terminalAcknowledged,RuleContinuityAnchorStage.TerminalPublication,known.JournalHeadRevision,ref previousSequence);
            return known;
        }
        catch(Exception error)
        { ProfileMutationDomain.RecordCurrentBodyFailure(error);
            first??=reader?.FirstFailure??error;
            if(known is not null)throw new RuleOriginalUndoKnownException(known,first);
            // Generic errors, failed reservation/Commit, cancelled producer and
            // rollback/cleanup ambiguity retain this same attempt as unconfirmed.
            // No nominal public exception/result is accepted as SQL truth.
            ExceptionDispatchInfo.Capture(first).Throw();throw;
        }
        finally
        {
            reader?.CloseAdmission();Exception? cleanup=reader?.FirstFailure;
            if(transaction is not null)try{RetireProfileSqlResourceSynchronously(transaction);}catch(Exception error){cleanup??=error;}
            if(writerPhase is not null)try{writerPhase.Dispose();}catch(Exception error){cleanup??=error;}
            if(reader is not null)try{await reader.DisposeAsync();}catch(Exception error){cleanup??=error;}
            if(continuity is not null)try{await continuity.DisposeAsync();}catch(Exception error){cleanup??=error;}
            if(connection is not null)try{await RetireProfileSqlResourceAsync(connection);}catch(Exception error){cleanup??=error;}
            if(lifecycle is not null)try{lifecycleExecution?.Dispose(); lifecycleExecution = null; await lifecycle.DisposeAsync();}catch(Exception error){cleanup??=error;}
            if(accountOperation is not null)try{accountOperation.Dispose();}catch(Exception error){cleanup??=error;}
            if(first is null && cleanup is not null)
            {if(known is not null)throw new RuleOriginalUndoKnownException(known,cleanup);ExceptionDispatchInfo.Capture(cleanup).Throw();}
        }
    }

    private static async Task RequireActualOriginalUndoSourceAsync(SqliteConnection connection,SqliteTransaction transaction,
        RuleOriginalEncodedUndo undo,long head,CancellationToken cancellationToken)
    {
        var request=undo.Request;
        var observed=await ReadExactOriginalObservationAsync(connection,transaction,request.SourceOriginal,
            request.SourceOriginal.ExpectedDatabaseEpoch,head,cancellationToken);
        if(!RuleOriginalExecutionCodec.TryDecodeHistorical(request.SourceOriginal,request.SourceRosterIdentity,observed,out var actual))
            throw new InvalidOperationException("The exact whole original move receipt is unavailable.");
        RuleOriginalUndoCodec.RequireWholeOriginal(undo,actual!);
    }

    private static async Task<RuleOriginalUndoResult> CommitOriginalUndoHeldAsync(SqliteConnection connection,
        RuleOriginalUndoRequest request,string undoSha256,string reason,Action<RuleOriginalUndoResult> retain,CancellationToken cancellationToken)
    {
        Exception? first=null;
        try
        {
            var transaction=AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred:false));
            using var profilePhysical1 = RetainProfileSqlResourceSynchronously(transaction);
            try
            {
            try
            {
            var before=await ReadOriginalJournalIdentityAsync(connection,transaction,cancellationToken);
                    {
            var hold=CreateCommand(connection,"""
            UPDATE rule_original_undos SET state='held',held_reason=$reason,terminal_revision=$revision,terminal_at_utc=$time
            WHERE undo_id=$id COLLATE BINARY AND source_execution_id=$source COLLATE BINARY
                AND database_epoch=$epoch COLLATE BINARY AND undo_sha256=$hash COLLATE BINARY AND state='pending';
            """,transaction);
                        await using var profileAdditionalPhysical5 = RetainProfileSqlResource(hold);
                        try
                {
                    try
                    {
                    AddParameter(hold,"$reason",reason);AddParameter(hold,"$revision",checked(before.Head+1));AddParameter(hold,"$time",DateTimeOffset.UtcNow.ToString("O"));
                    AddParameter(hold,"$id",request.UndoId);AddParameter(hold,"$source",request.SourceOriginal.ExecutionId);
                    AddParameter(hold,"$epoch",request.SourceOriginal.ExpectedDatabaseEpoch);AddParameter(hold,"$hash",undoSha256);
                    if(await hold.ExecuteNonQueryAsync(cancellationToken)!=1)throw new InvalidDataException("The original Undo hold lost its reservation.");
                    }
                            catch(Exception error){ ProfileMutationDomain.RecordCurrentBodyFailure(error);first??=error;throw;}
                        }
                        catch (Exception profileBodyFailure)
                        {
                            profileAdditionalPhysical5.RecordBodyFailure(profileBodyFailure);
                            ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure);
                            throw;
                        }
            }
            var after=await ReadOriginalJournalIdentityAsync(connection,transaction,cancellationToken);
            var candidate=new RuleOriginalUndoResult(request.UndoId,request.SourceOriginal.ExecutionId,request.SourceOriginal.ExpectedDatabaseEpoch,
                after.Head,undoSha256,RuleOriginalUndoDisposition.HeldAfterReservation,[],reason);
            await transaction.CommitAsync(cancellationToken);retain(candidate);return candidate;
            }
                catch(Exception error){ ProfileMutationDomain.RecordCurrentBodyFailure(error);first??=error;throw;}

            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch(Exception error){ ProfileMutationDomain.RecordCurrentBodyFailure(error);ExceptionDispatchInfo.Capture(first??error).Throw();throw;}
    }

    private static void RequireOriginalUndoLease(IRuleOriginalUndoContinuityIssuer issuer,RuleOriginalContinuityStoreLease lease,RuleOriginalUndoStoreContext context)
    {
        if(lease is null || !ReferenceEquals(lease.Issuer,issuer) || !ReferenceEquals(lease.UndoContext,context) || !issuer.OwnsLease(lease) || !lease.IsCurrentlyOwned)
            throw new InvalidOperationException("The actual original Undo continuity lease is held.");
    }
    private static void RequireOriginalUndoCheckpoint(IRuleOriginalUndoContinuityIssuer issuer,RuleOriginalContinuityStoreLease lease,
        RuleOriginalUndoStoreContext context,RuleOriginalContinuityStoreCheckpoint checkpoint,RuleContinuityAnchorStage stage,long head,ref long previousSequence)
    {
        RequireOriginalUndoLease(issuer,lease,context);var anchor=checkpoint.Native.Anchor.Data;var original=anchor.Original;var undo=context.OriginalUndo;
        if(!lease.OwnsCheckpoint(checkpoint) || checkpoint.Native.Kind!=RuleContinuityNativeAcknowledgementKind.PublishedAndReadBack ||
            anchor.Binding!=issuer.Binding || anchor.Stage!=stage || anchor.PublicationPending || anchor.JournalHeadFloor!=head || anchor.Sequence<=previousSequence ||
            original is null || original.ExecutionId!=undo.Request.UndoId || original.RequestSha256!=undo.Sha256 || original.RosterSha256!=undo.Sha256 ||
            checkpoint.Marker.Binding!=anchor.Binding || checkpoint.Marker.WholeMarkerSha256!=anchor.WholeMarkerSha256 ||
            checkpoint.Marker.MarkerKeyBindingSha256!=anchor.MarkerKeyBindingSha256)
            throw new InvalidOperationException("The exact original Undo native/marker checkpoint is held.");
        previousSequence=anchor.Sequence;
    }
}
