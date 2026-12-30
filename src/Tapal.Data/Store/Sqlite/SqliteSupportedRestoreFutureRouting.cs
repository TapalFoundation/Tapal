// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private async Task ImportSupportedFutureRoutingAsync(SqliteConnection connection,SqliteTransaction transaction,
        RestoreAttemptWrite exact,ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row,Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot,RestoredMailRoot> roots,
        Action requireCurrent,CancellationToken token)
    {
        var entry=borrowed.RequireCurrentImportRow(exact.Plan,row);var table=entry.Table??throw InvalidPeerRestore();
        if(entry.Quarantine || !MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(row.SourceCatalog) || !MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(exact.Plan.SourceCatalog) || row.SourceCatalog!=exact.Plan.SourceCatalog || row.SourceRowId is not null ||
            !(entry.FutureRoutingActivation || entry.FutureRoutingWork) || table.KnownTableId!=(entry.FutureRoutingActivation ? 130:131) ||
            table.SourceTableOrdinal!=(entry.FutureRoutingActivation ? 129:130)) throw InvalidPeerRestore();
        var charge=MailFutureRoutingLedgerStorageFormat.RequiredReceiverBytes(row,table.Encoding);
        if(charge<0 || charge>entry.FutureRoutingReceiverAdmitted-entry.FutureRoutingReceiverClaimed) throw InvalidPeerRestore();
        entry.FutureRoutingReceiverClaimed=checked(entry.FutureRoutingReceiverClaimed+charge);
        // Actual original target/input funding precedes source models, new IDs,
        // commands, native readbacks and refusing results. No page/GC refund.
        var output=new FutureRoutingOutputAdmission();output.Charge(65536,32768);
        borrowed.RequireCurrentImportRow(exact.Plan,row);requireCurrent();
        if(entry.FutureRoutingActivation)
        {
            var original=MailFutureRoutingLedgerStorageFormat.CaptureActivation(row);
            RestoredMailRoot? parent=null;
            foreach(var candidate in roots.Values)
                if(candidate.Original.Account is { } account && candidate.Original.Source==table.SourceId &&
                    MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(candidate.Original.Catalog) && candidate.Original.Catalog==row.SourceCatalog && account.Id==original.OwnerAccountId)
                { if(parent is not null) throw InvalidPeerRestore();parent=candidate; }
            if(parent is null || !parent.Written || parent.Original.Account is not { } sourceAccount ||
                await ReadExactRestoredArchiveAccountAsync(connection,transaction,sourceAccount with {Id=parent.Id},token).ConfigureAwait(false)!=1)
                throw InvalidPeerRestore();
            var id=NewPeerIdentity();if(id==original.Id) throw InvalidPeerRestore();
            // Current owning account changes via the real archive-account map.
            // Source scope/epoch/rule/cursor/receipt/revisions remain inert history.
            var restored=original with {Id=id,OwnerAccountId=parent.Id,Phase=MailFutureRoutingPhase.ImportedInert,Revision=1};
            await InsertFutureActivationAsync(connection,transaction,restored,token).ConfigureAwait(false);
            var retained=await ReadFutureActivationAsync(connection,transaction,id,output,token).ConfigureAwait(false);
            if(retained!=restored || retained.Phase!=MailFutureRoutingPhase.ImportedInert) throw InvalidPeerRestore();
            borrowed.RequireCurrentImportRow(exact.Plan,row);requireCurrent();
            await RecordSupportedRestoreTypedMapAsync(connection,transaction,exact,borrowed,row,11,original.Id,null,null,
                original.OwnerAccountId,false,null,id,null,token,parent.Id).ConfigureAwait(false);
        }
        else
        {
            var original=MailFutureRoutingLedgerStorageFormat.CaptureWork(row);
            var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,token).ConfigureAwait(false);
            var maps=await ReadLocalProfileRowsAsync(connection,transaction,"""
                SELECT typeof(target_id),length(CAST(target_id AS BLOB)),CAST(target_id AS BLOB),
                    typeof(target_parent_id),length(CAST(target_parent_id AS BLOB)),CAST(target_parent_id AS BLOB)
                FROM restore_import_typed_identity_maps_v10 WHERE attempt_id=$attempt AND source_id=$source AND
                    kind=11 AND evidence_format=10 AND source_catalog=$catalog AND known_table_id=130 AND source_table_ordinal=129 AND
                    original_id=$original COLLATE BINARY AND target_epoch=$epoch COLLATE BINARY LIMIT 2;
                """,reader => (Id:FutureRoutingStoredText(reader,0,32,false,encoding,output)!,
                    Owner:FutureRoutingStoredText(reader,3,32,false,encoding,output)!),2,token,
                [("$attempt",exact.AttemptId),("$source",table.SourceId),("$catalog",row.SourceCatalog),("$original",original.ActivationId),("$epoch",exact.TargetEpoch)]).ConfigureAwait(false);
            if(maps.Count!=1) throw InvalidPeerRestore();
            var parent=await ReadFutureActivationAsync(connection,transaction,maps[0].Id,output,token).ConfigureAwait(false);
            if(parent is null || parent.Phase!=MailFutureRoutingPhase.ImportedInert || parent.OwnerAccountId!=maps[0].Owner ||
                original.ObservedUid<parent.ActivationUidnextFloor || original.ObservedUid>parent.ScannedThroughUid ||
                original.OriginalPageRevision>parent.OriginalRevision) throw InvalidPeerRestore();
            var restored=original with {ActivationId=parent.Id,State=MailFutureRoutingWorkState.ImportedInert,Revision=1};
            await InsertFutureWorkAsync(connection,transaction,restored,token).ConfigureAwait(false);
            var retained=await ReadFutureWorkRowsAsync(connection,transaction,
                "WHERE activation_id=$id COLLATE BINARY AND observed_uid=$uid LIMIT 2;",2,output,token,
                ("$id",parent.Id),("$uid",(long)restored.ObservedUid)).ConfigureAwait(false);
            if(retained.Count!=1 || retained[0]!=restored) throw InvalidPeerRestore();
            borrowed.RequireCurrentImportRow(exact.Plan,row);requireCurrent();
        }
    }
}
