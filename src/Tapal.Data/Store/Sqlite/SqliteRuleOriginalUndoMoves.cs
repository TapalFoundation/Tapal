using System.Globalization;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed class OriginalUndoAdmissionHeldException(string reason) : Exception(reason);

    // Called only inside the one actual original Undo effect transaction, after
    // its exact native/marker MayStart checkpoint. Every failed group causes the
    // caller to roll back all preceding projection and queue work.
    private async Task<RuleOriginalUndoMoveReceipt> RestoreOriginalRuleMoveInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, RuleOriginalEncodedUndo undo,
        RuleOriginalUndoMovePlan move, IQueueCreationIdentityAdmission? queueAdmission,
        IDisposable? retainedAccount, CancellationToken cancellationToken)
    {
        Exception? first=null;
        try
        {
        var accountIncarnation=undo.Request.SourceRosterIdentity.AccountIncarnationId;
        var current=await ReadSummaryAsync(connection,move.MessageId,cancellationToken,transaction);
        if(current is null || current.AccountId!=move.AccountId || current.LocalIncarnationToken!=move.MessageLocalIncarnationToken ||
            current.FolderId!=move.CurrentFolder.Id || LegacySampleMailboxIdentity.IsReservedAccountId(move.AccountId) ||
            !await OriginalRuleAccountLifetimeMatchesAsync(connection,transaction,move.AccountId,accountIncarnation,cancellationToken) ||
            await ScalarAsync<string>(connection,"SELECT provider_kind FROM accounts WHERE id = $account COLLATE BINARY;",cancellationToken,transaction,("$account",move.AccountId))!=move.ProviderKind.ToString() ||
            await ScalarAsync<string>(connection,"SELECT generation FROM message_folder_placements WHERE message_id = $id COLLATE BINARY;",cancellationToken,transaction,("$id",move.MessageId))!=move.ExpectedCommittedPlacementGeneration)
            throw new OriginalUndoAdmissionHeldException("The original message, account lifetime or committed placement changed.");
        foreach(var folder in new[]{move.CurrentFolder,move.RestoreFolder})
            if(await ScalarAsync<long>(connection,"""
                SELECT EXISTS(SELECT 1 FROM folders WHERE id = $id COLLATE BINARY AND account_id = $account COLLATE BINARY
                    AND kind = $kind COLLATE BINARY AND COALESCE(provider_path,name) = $path COLLATE BINARY);
                """,cancellationToken,transaction,("$id",folder.Id),("$account",move.AccountId),("$kind",folder.Kind.ToString()),("$path",folder.ProviderPath??folder.Name))!=1)
                throw new OriginalUndoAdmissionHeldException("An original restore folder route changed.");

        QueuedMailOperation? restore=null;
        if(move.CreationIdentity is { } identity)
        {
            if(retainedAccount is null || queueAdmission?.Identity!=identity || identity.AccountIncarnationId!=accountIncarnation ||
                move.ConfirmedProviderLocation is not { } location ||
                (current.ProviderMessageId??current.Id)!=location.ProviderMessageId ||
                location.FolderProviderPath!=(move.CurrentFolder.ProviderPath??move.CurrentFolder.Name))
                throw new OriginalUndoAdmissionHeldException("The current provider identity or restore writer is held.");
            var createdAt=await OrderedOriginalUndoQueueTimeAsync(connection,transaction,move.AccountId,move.MessageId,cancellationToken);
            restore=new(RuleOriginalUndoCodec.RestoreQueueId(undo.Request.UndoId,move.OriginalGroupOrdinal),MessageOperationKind.Restore,
                move.AccountId,move.MessageId,createdAt,ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.Restore,
                    new MoveMailOperation(location,move.RestoreFolder.ProviderPath??move.RestoreFolder.Name)),0){CreationIdentity=identity};
            // The same actual insertion contract fences current principal/store
            // identity. Graph/Gmail retain their supported queue ordering route.
            // Only IMAP's existing UID/predecessor contract adds its pending hold.
            await RequireQueueCreationIdentityForInsertAsync(connection,transaction,restore,cancellationToken);
            if(move.ProviderKind==MailProviderKind.ImapSmtp)
            {
                var confirmed=await ReadConfirmedOriginalUndoImapRouteAsync(connection,transaction,move.AccountId,move.MessageId,
                    location.FolderProviderPath,location.ProviderMessageId,cancellationToken);
                if(confirmed!=location)throw new OriginalUndoAdmissionHeldException("The exact confirmed IMAP UID route changed.");
                try{await AdmitDirectImapLocationChangingEnqueueAsync(connection,transaction,restore,cancellationToken);}
                catch(Exception error) when(error is ImapQueuedMoveNeedsReviewException or ProviderMessageLocationUncertainException)
                {throw new OriginalUndoAdmissionHeldException("The IMAP original move predecessor or confirmed UID route needs review.");}
            }
        }
        else if(move.ProviderKind is MailProviderKind.ImapSmtp or MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph)
            throw new OriginalUndoAdmissionHeldException("A provider restore cannot use a local-only fallback.");

        if(restore is not null)await InsertFreshMessageOperationAsync(connection,transaction,restore,cancellationToken);
        await PreserveInitialProviderLocationAsync(connection,transaction,move.AccountId,move.MessageId,cancellationToken);
            {
            var update=CreateCommand(connection,"""
            UPDATE messages SET folder_id = $restore
            WHERE id = $id COLLATE BINARY AND account_id = $account COLLATE BINARY AND folder_id = $current COLLATE BINARY
              AND EXISTS(SELECT 1 FROM message_row_incarnations WHERE message_id = $id COLLATE BINARY AND incarnation = $token COLLATE BINARY)
              AND EXISTS(SELECT 1 FROM message_folder_placements WHERE message_id = $id COLLATE BINARY AND generation = $placement COLLATE BINARY)
              AND EXISTS(SELECT 1 FROM accounts WHERE id = $account COLLATE BINARY AND account_incarnation_id = $accountIncarnation COLLATE BINARY);
            """,transaction);
                await using var profileAdditionalPhysical1 = RetainProfileSqlResource(update);
                try
            {
                try
                {
                AddParameter(update,"$restore",move.RestoreFolder.Id);AddParameter(update,"$id",move.MessageId);AddParameter(update,"$account",move.AccountId);
                AddParameter(update,"$current",move.CurrentFolder.Id);AddParameter(update,"$token",move.MessageLocalIncarnationToken);
                AddParameter(update,"$placement",move.ExpectedCommittedPlacementGeneration);AddParameter(update,"$accountIncarnation",accountIncarnation);
                if(await update.ExecuteNonQueryAsync(cancellationToken)!=1)throw new OriginalUndoAdmissionHeldException("The original restore lost its exact placement fence.");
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
        if(move.CurrentFolder.Id==move.RestoreFolder.Id)
        {
            // A local A->B->A original still consumes an exact new Undo
            // placement. It never resurrects an intermediate historical token.
                {
                var placement=CreateCommand(connection,"""
                UPDATE message_folder_placements SET generation = lower(hex(randomblob(16)))
                WHERE message_id = $id COLLATE BINARY AND generation = $previous COLLATE BINARY;
                """,transaction);
                    await using var profileAdditionalPhysical2 = RetainProfileSqlResource(placement);
                    try
                {
                try
                {
                AddParameter(placement,"$id",move.MessageId);AddParameter(placement,"$previous",move.ExpectedCommittedPlacementGeneration);
                if(await placement.ExecuteNonQueryAsync(cancellationToken)!=1)throw new OriginalUndoAdmissionHeldException("The original placement cycle changed.");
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
        }
        var restored=await ScalarAsync<string>(connection,"SELECT generation FROM message_folder_placements WHERE message_id = $id COLLATE BINARY;",cancellationToken,transaction,("$id",move.MessageId));
        if(!IsValidMessageIncarnation(restored) || restored==move.ExpectedCommittedPlacementGeneration)
            throw new InvalidDataException("The original restore did not establish a fresh placement.");
        return new(move.OriginalGroupOrdinal,move.AccountId,move.MessageId,move.MessageLocalIncarnationToken,accountIncarnation,
            move.CurrentFolder.Id,move.RestoreFolder.Id,move.ExpectedCommittedPlacementGeneration,restored,restore?.Id,
            restore is null?null:MessageOperationKind.Restore);
        }
        catch(Exception error){ ProfileMutationDomain.RecordCurrentBodyFailure(error);System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first??error).Throw();throw;}
    }

    private static async Task<DateTimeOffset> OrderedOriginalUndoQueueTimeAsync(SqliteConnection connection,
        SqliteTransaction transaction,string accountId,string messageId,CancellationToken cancellationToken)
    {
        SqliteCommand? command=null;SqliteDataReader? reader=null;Exception? first=null;
        var latest=DateTimeOffset.MinValue;var count=0;
        try
        {
            command=CreateCommand(connection,"""
                SELECT CASE WHEN typeof(created_at_utc)='text' AND length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64
                    AND instr(created_at_utc,char(0))=0 THEN created_at_utc ELSE NULL END
                FROM operation_queue WHERE account_id=$account COLLATE BINARY AND message_id=$id COLLATE BINARY LIMIT 4097;
                """,transaction);
            AddParameter(command,"$account",accountId);AddParameter(command,"$id",messageId);reader=await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            // ClaimPendingOperations fences all retained same-message rows by
            // created_at_utc then rowid. Validate the complete physical cohort,
            // not only a lexically last row or available_at sort.
            while(await reader.ReadAsync(cancellationToken))
            {
                if(++count>4096)throw new OriginalUndoAdmissionHeldException("The complete predecessor queue cohort exceeds its finite bound.");
                if(reader.IsDBNull(0))throw new OriginalUndoAdmissionHeldException("The actual predecessor queue order is unconfirmed.");
                var text=reader.GetString(0);
                if(!DateTimeOffset.TryParseExact(text,"O",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time) ||
                    time.Offset!=TimeSpan.Zero || time.ToString("O",CultureInfo.InvariantCulture)!=text)
                    throw new OriginalUndoAdmissionHeldException("The actual predecessor queue order is unconfirmed.");
                if(time>latest)latest=time;
            }
        }
        catch(Exception error){first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        finally
        {if(reader is not null)try{await RetireProfileSqlResourceAsync(reader);}catch(Exception error){first??=error;}
            if(command is not null)try{await RetireProfileSqlResourceAsync(command);}catch(Exception error){first??=error;}}
        if(first is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        if(latest==DateTimeOffset.MaxValue)throw new OriginalUndoAdmissionHeldException("The actual predecessor queue clock is held.");
        var now=DateTimeOffset.UtcNow;return latest<now?now:latest.AddTicks(1);
    }
}
