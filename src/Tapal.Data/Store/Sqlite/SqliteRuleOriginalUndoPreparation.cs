using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // This existing-only snapshot freezes data for the later actual whole writer.
    // It neither writes a reservation nor issues native/marker authority.
    public async Task<RuleOriginalUndoPreparation> PrepareOriginalMailRuleUndoAsync(
        RuleOriginalUndoSourceRequest source,IQueueCreationIdentityAdmission? queueAdmission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);ArgumentNullException.ThrowIfNull(source.SourceOriginal);
        ArgumentNullException.ThrowIfNull(source.SourceRosterIdentity);cancellationToken.ThrowIfCancellationRequested();
        if(!ValidOriginalJournalObservationRequest(source.SourceOriginal) || !IsLowerHex(source.UndoId,32) ||
            source.UndoId==source.SourceOriginal.ExecutionId || !IsLowerHex(source.SourceReceiptSha256,64) ||
            source.ReviewedPreviousHeldUndoId is { } prior && (!IsLowerHex(prior,32) || prior==source.UndoId || prior==source.SourceOriginal.ExecutionId))
            throw new ArgumentException("The explicit whole original Undo source is invalid.");
        IDisposable? account=null;Tapal.Core.Contracts.IProfileMutationExecution? lifecycleExecution = null; ProfileOwnedDatabaseLease? lifecycle=null;SqliteConnection? connection=null;SqliteTransaction? transaction=null;
        RuleOriginalUndoPreparation? prepared=null;Exception? first=null;
        try
        {
            if(queueAdmission is null)throw new InvalidOperationException("Undo preparation requires the current retained account admission.");
            {
                var issuer=Volatile.Read(ref boundQueueCreationIdentityIssuer)??throw new InvalidOperationException("The current account issuer is unavailable.");
                if(queueAdmission.Identity.AccountId!=source.SourceRosterIdentity.AccountId ||
                    queueAdmission.Identity.AccountIncarnationId!=source.SourceRosterIdentity.AccountIncarnationId)
                    throw new InvalidOperationException("The current account lifetime differs from the historical source.");
                account=issuer.RetainOperation(queueAdmission,source.SourceRosterIdentity.AccountId);
            }
            lifecycle=await AcquireOperationLeaseAsync(cancellationToken);
            lifecycleExecution = lifecycle.EnterExecution();
            await initializationGate.WaitAsync(cancellationToken);
            try{if(!initialized)throw new InvalidOperationException("Undo preparation requires an established database.");}
            finally{initializationGate.Release();}
            connection=await OpenExistingOriginalUndoConnectionAsync(readOnly:true,cancellationToken);transaction=AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred:true));
            var identity=await ReadOriginalObservationIdentityAsync(connection,transaction,cancellationToken);
            if(identity is null || identity.Value.Epoch!=source.SourceOriginal.ExpectedDatabaseEpoch ||
                identity.Value.Head<source.SourceOriginal.MinimumJournalHeadRevision || !await HasOriginalUndoTableAsync(connection,transaction,cancellationToken))
                throw new OriginalUndoAdmissionHeldException("The supported original Undo history is not established.");
            var observed=await ReadExactOriginalObservationAsync(connection,transaction,source.SourceOriginal,identity.Value.Epoch,identity.Value.Head,cancellationToken);
            if(!RuleOriginalExecutionCodec.TryDecodeHistorical(source.SourceOriginal,source.SourceRosterIdentity,observed,out var actual) ||
                actual!.Disposition!=RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal || actual.HeldSources.Count!=0 ||
                !await OriginalRuleAccountLifetimeMatchesAsync(connection,transaction,source.SourceRosterIdentity.AccountId,
                    source.SourceRosterIdentity.AccountIncarnationId,cancellationToken))
                throw new OriginalUndoAdmissionHeldException("The complete original ACK or current account lifetime is unavailable.");
            var providerText=await ScalarAsync<string>(connection,"SELECT provider_kind FROM accounts WHERE id=$id COLLATE BINARY;",
                cancellationToken,transaction,("$id",source.SourceRosterIdentity.AccountId));
            if(!Enum.TryParse<MailProviderKind>(providerText,out var provider) || !Enum.IsDefined(provider))
                throw new OriginalUndoAdmissionHeldException("The current provider account is unavailable.");
            var isProvider=provider is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph or MailProviderKind.ImapSmtp;
            if(isProvider && (account is null || queueAdmission is null || queueAdmission.Identity.ProviderKind!=provider))
                throw new OriginalUndoAdmissionHeldException("The current provider restore admission is unavailable.");
            var moves=new List<RuleOriginalUndoMovePlan>();
            for(var g=0;g<actual.Groups.Count;g++)
            {
                var original=actual.Groups[g];var receipt=actual.Receipts[g];
                var ordinals=Enumerable.Range(0,original.Actions.Count).Where(i=>original.Actions[i].Kind==RuleApplyActionKind.MoveToFolder).ToArray();
                if(ordinals.Length==0)continue;
                var firstMove=receipt.Actions[ordinals[0]];var lastMove=receipt.Actions[ordinals[^1]];
                var currentFolderId=original.Actions[ordinals[^1]].TargetId;
                if(provider!=original.ProviderKind || currentFolderId is null || firstMove.PreviousFolderId is null ||
                    lastMove.CommittedPlacementGeneration is null)
                    throw new OriginalUndoAdmissionHeldException("An original move chain has no complete restore witness.");
                var route=await ReadCurrentOriginalUndoRouteAsync(connection,transaction,original.Message.AccountId,original.Message.Id,
                    original.MessageLocalIncarnationToken,currentFolderId,lastMove.CommittedPlacementGeneration,cancellationToken);
                var current=await ReadBoundedOriginalUndoFolderAsync(connection,transaction,original.Message.AccountId,currentFolderId,cancellationToken);
                var restore=await ReadBoundedOriginalUndoFolderAsync(connection,transaction,original.Message.AccountId,firstMove.PreviousFolderId,cancellationToken);
                RemoteMessageLocation? remote=null;
                if(isProvider)
                {
                    if(string.IsNullOrWhiteSpace(route))throw new OriginalUndoAdmissionHeldException("The current provider message identity is unavailable.");
                    var path=current.ProviderPath??current.Name;
                    remote=provider==MailProviderKind.ImapSmtp?
                        await ReadConfirmedOriginalUndoImapRouteAsync(connection,transaction,original.Message.AccountId,original.Message.Id,path,route,cancellationToken):new(path,route);
                }
                moves.Add(new(g,original.Message.AccountId,original.Message.Id,original.MessageLocalIncarnationToken,lastMove.CommittedPlacementGeneration,
                    current,restore,provider,remote,isProvider?queueAdmission!.Identity:null));
            }
            if(moves.Count==0)throw new OriginalUndoAdmissionHeldException("This original has no local moves to restore.");
            var encoded=RuleOriginalUndoCodec.Encode(new(source.UndoId,source.SourceOriginal,source.SourceRosterIdentity,
                source.SourceReceiptSha256,Array.AsReadOnly(moves.ToArray()),source.ReviewedPreviousHeldUndoId));
            RuleOriginalUndoCodec.RequireWholeOriginal(encoded,actual);
            await transaction.CommitAsync(cancellationToken);prepared=new(encoded,null);
        }
        catch(OriginalUndoAdmissionHeldException held){prepared=new(null,held.Message);}
        catch(Exception error){first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        finally
        {
            if(transaction is not null)try{RetireProfileSqlResourceSynchronously(transaction);}catch(Exception error){first??=error;}
            if(connection is not null)try{await RetireProfileSqlResourceAsync(connection);}catch(Exception error){first??=error;}
            if(lifecycle is not null)try{lifecycleExecution?.Dispose(); lifecycleExecution = null; await lifecycle.DisposeAsync();}catch(Exception error){first??=error;}
            if(account is not null)try{account.Dispose();}catch(Exception error){first??=error;}
        }
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();return prepared!;
    }

    private static async Task<string?> ReadCurrentOriginalUndoRouteAsync(SqliteConnection connection,SqliteTransaction transaction,
        string account,string message,string token,string folder,string placement,CancellationToken cancellationToken)
    {
        SqliteCommand? command=null;SqliteDataReader? reader=null;string? route=null;Exception? first=null;bool matches=false;
        try
        {
            command=CreateCommand(connection,"""
                SELECT CASE WHEN provider_message_id IS NULL THEN NULL
                    WHEN typeof(provider_message_id)='text' AND length(CAST(provider_message_id AS BLOB)) BETWEEN 1 AND 32768
                        AND instr(provider_message_id,char(0))=0 THEN provider_message_id ELSE NULL END,
                    CASE WHEN provider_message_id IS NULL OR (typeof(provider_message_id)='text' AND length(CAST(provider_message_id AS BLOB)) BETWEEN 1 AND 32768
                        AND instr(provider_message_id,char(0))=0) THEN 1 ELSE 0 END
                FROM messages AS m WHERE m.id=$id COLLATE BINARY AND m.account_id=$account COLLATE BINARY AND m.folder_id=$folder COLLATE BINARY
                    AND EXISTS(SELECT 1 FROM message_row_incarnations WHERE message_id=m.id COLLATE BINARY AND incarnation=$token COLLATE BINARY)
                    AND EXISTS(SELECT 1 FROM message_folder_placements WHERE message_id=m.id COLLATE BINARY AND generation=$placement COLLATE BINARY) LIMIT 2;
                """,transaction);
            AddParameter(command,"$id",message);AddParameter(command,"$account",account);AddParameter(command,"$folder",folder);
            AddParameter(command,"$token",token);AddParameter(command,"$placement",placement);reader=await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            if(await reader.ReadAsync(cancellationToken) && reader.GetInt64(1)==1)
            {route=reader.IsDBNull(0)?null:reader.GetString(0);matches=route is null || route.Length<=8192;}
            if(await reader.ReadAsync(cancellationToken))matches=false;
        }
        catch(Exception error){first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        finally{if(reader is not null)try{await RetireProfileSqlResourceAsync(reader);}catch(Exception error){first??=error;}
            if(command is not null)try{await RetireProfileSqlResourceAsync(command);}catch(Exception error){first??=error;}}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        if(!matches)throw new OriginalUndoAdmissionHeldException("An original message or its committed placement changed.");return route;
    }

    private static async Task<MailFolder> ReadBoundedOriginalUndoFolderAsync(SqliteConnection connection,SqliteTransaction transaction,
        string account,string id,CancellationToken cancellationToken)
    {
        SqliteCommand? command=null;SqliteDataReader? reader=null;MailFolder? folder=null;Exception? first=null;
        try
        {
            command=CreateCommand(connection,"""
                SELECT CASE WHEN typeof(name)='text' AND length(CAST(name AS BLOB)) BETWEEN 1 AND 32768 AND instr(name,char(0))=0 THEN name ELSE NULL END,
                    CASE WHEN typeof(kind)='text' AND length(CAST(kind AS BLOB)) BETWEEN 1 AND 64 THEN kind ELSE NULL END,
                    CASE WHEN provider_path IS NULL THEN NULL WHEN typeof(provider_path)='text' AND length(CAST(provider_path AS BLOB)) BETWEEN 1 AND 32768
                        AND instr(provider_path,char(0))=0 THEN provider_path ELSE NULL END,
                    CASE WHEN provider_path IS NULL OR (typeof(provider_path)='text' AND length(CAST(provider_path AS BLOB)) BETWEEN 1 AND 32768
                        AND instr(provider_path,char(0))=0) THEN 1 ELSE 0 END
                FROM folders WHERE id=$id COLLATE BINARY AND account_id=$account COLLATE BINARY LIMIT 2;
                """,transaction);AddParameter(command,"$id",id);AddParameter(command,"$account",account);reader=await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            if(await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) && !reader.IsDBNull(1) && reader.GetInt64(3)==1 &&
                reader.GetString(0).Length<=8192 && (reader.IsDBNull(2) || reader.GetString(2).Length<=8192) &&
                Enum.TryParse<WellKnownFolder>(reader.GetString(1),out var kind) && Enum.IsDefined(kind))
                folder=new(id,account,reader.GetString(0),kind,reader.IsDBNull(2)?null:reader.GetString(2),0,0);
            if(await reader.ReadAsync(cancellationToken))folder=null;
        }
        catch(Exception error){first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        finally{if(reader is not null)try{await RetireProfileSqlResourceAsync(reader);}catch(Exception error){first??=error;}
            if(command is not null)try{await RetireProfileSqlResourceAsync(command);}catch(Exception error){first??=error;}}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        return folder??throw new OriginalUndoAdmissionHeldException("An original restore folder is unavailable.");
    }

    private static async Task<RemoteMessageLocation> ReadConfirmedOriginalUndoImapRouteAsync(SqliteConnection connection,SqliteTransaction transaction,
        string account,string message,string path,string providerId,CancellationToken cancellationToken)
    {
        SqliteCommand? command=null;SqliteDataReader? reader=null;RemoteMessageLocation? route=null;Exception? first=null;
        try
        {
            command=CreateCommand(connection,"""
                SELECT uid_validity FROM provider_message_locations AS p WHERE account_id=$account COLLATE BINARY AND message_id=$id COLLATE BINARY
                    AND folder_provider_path=$path COLLATE BINARY AND provider_message_id=$provider COLLATE BINARY
                    AND pending_operation_id IS NULL AND pending_destination_path IS NULL
                    AND (uid_validity IS NULL OR (typeof(uid_validity)='integer' AND uid_validity BETWEEN 1 AND 4294967295))
                    AND (SELECT COUNT(*) FROM (SELECT 1 FROM provider_message_locations AS same WHERE same.account_id=p.account_id COLLATE BINARY
                        AND same.folder_provider_path=p.folder_provider_path COLLATE BINARY AND same.provider_message_id=p.provider_message_id COLLATE BINARY
                        AND same.uid_validity IS p.uid_validity LIMIT 2))=1 LIMIT 2;
                """,transaction);
            AddParameter(command,"$account",account);AddParameter(command,"$id",message);AddParameter(command,"$path",path);AddParameter(command,"$provider",providerId);
            reader=await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            if(await reader.ReadAsync(cancellationToken))route=new(path,providerId,reader.IsDBNull(0)?null:checked((uint)reader.GetInt64(0)));
            if(await reader.ReadAsync(cancellationToken))route=null;
        }
        catch(Exception error){first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        finally{if(reader is not null)try{await RetireProfileSqlResourceAsync(reader);}catch(Exception error){first??=error;}
            if(command is not null)try{await RetireProfileSqlResourceAsync(command);}catch(Exception error){first??=error;}}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        return route??throw new OriginalUndoAdmissionHeldException("The IMAP original move predecessor or confirmed UID route needs review.");
    }
}
