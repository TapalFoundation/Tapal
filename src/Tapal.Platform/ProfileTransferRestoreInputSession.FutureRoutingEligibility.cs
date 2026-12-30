// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private const long FutureRoutingInitialScalarOwnedBytes=512;
    private byte[]? futureRoutingEligibility;
    private long[]? futureRoutingRows,futureRoutingReceiverBytes;
    private FutureRoutingCapturedActivation?[]? futureRoutingActivations;
    private FutureRoutingCapturedWork?[]? futureRoutingWork;
    private int futureRoutingActivationCount,futureRoutingWorkCount;
    private long futureRoutingControlMemory,futureRoutingValidationMemory,futureRoutingEncodedMetadata;
    private bool futureRoutingCohortOverCapacity;
    internal sealed record FutureRoutingCapturedActivation(int Item,ushort Source,MailFutureRoutingActivation Value);
    private sealed record FutureRoutingCapturedWork(int Item,ushort Source,MailFutureRoutingWork Value);

    private void AllocateFutureRoutingEligibility(int count)
    {
        var charge=checked(8192L+count*24L+MailFutureRoutingLedgerLimits.MaximumActivations*16L+
            MailFutureRoutingLedgerLimits.MaximumPositiveWorkRows*16L);
        AdmitMemory(charge);futureRoutingControlMemory=charge;
        futureRoutingEligibility=new byte[count];futureRoutingRows=new long[count];futureRoutingReceiverBytes=new long[count];
        if(retainValidation)
        {
            futureRoutingActivations=new FutureRoutingCapturedActivation?[MailFutureRoutingLedgerLimits.MaximumActivations];
            futureRoutingWork=new FutureRoutingCapturedWork?[MailFutureRoutingLedgerLimits.MaximumPositiveWorkRows];
        }
    }
    private void BeginFutureRoutingEligibility(int item,ProfileTransferSqlTableArchiveHeader header)
    {
        if(!retainValidation || !MailFutureRoutingLedgerStorageFormat.IsLedgerTable(header.TableName)) return;
        if(!MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(header.SourceCatalog) ||
            (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(header.SourceCatalog) ||
             StopRetentionAndVcardOriginFormat.IsSourceCatalog(header.SourceCatalog)) &&
                !ProfileTransferCaptureArchiveCodec.HasSubscriptionCurrentActionsSyntax(observationSummary?.Header.SchemaVersion)) throw Invalid();
        if(futureRoutingEligibility![item]!=0) throw Invalid();futureRoutingEligibility[item]=1;
    }
    private void CaptureFutureRoutingEligibility(int item,ProfileTransferCaptureTableObservation table,
        ProfileTransferSqlArchiveRow row,CancellationToken token)
    {
        if(!retainValidation || !MailFutureRoutingLedgerStorageFormat.IsLedgerTable(row.TableName)) return;
        if(futureRoutingEligibility![item] is not (1 or 2) || futureRoutingRows![item]!=row.SourceRowOrdinal) throw Invalid();
        futureRoutingRows[item]++;token.ThrowIfCancellationRequested();
        if(futureRoutingEligibility[item]==2) return;
        if(IsConfiguredHistoricalSqlSource(table.SourceId) || !MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(row.SourceCatalog) ||
            (row.TableName==MailFutureRoutingLedgerStorageFormat.ActivationTable ?
                table.ObservedRows>MailFutureRoutingLedgerLimits.MaximumActivations || futureRoutingActivationCount==MailFutureRoutingLedgerLimits.MaximumActivations :
                table.ObservedRows>MailFutureRoutingLedgerLimits.MaximumPositiveWorkRows || futureRoutingWorkCount==MailFutureRoutingLedgerLimits.MaximumPositiveWorkRows))
        { futureRoutingEligibility[item]=2;return; }
        var bytes=MailFutureRoutingLedgerStorageFormat.EncodedMetadataBytes(row,table.Encoding);
        var validation=MailFutureRoutingLedgerStorageFormat.RequiredValidationBytes(row,table.Encoding);
        if(bytes>MailFutureRoutingLedgerLimits.MaximumEncodedMetadataBytes-futureRoutingEncodedMetadata ||
            validation>budget.MaximumOwnedMemoryBytes-initialMemory-transientMemory)
        { futureRoutingEligibility[item]=2;futureRoutingCohortOverCapacity=true;return; }
        // Actual original input credit BEFORE model/scope/record factories.
        // Neither target page credit nor disposal refunds this retained source.
        AdmitMemory(validation);futureRoutingValidationMemory=checked(futureRoutingValidationMemory+validation);
        futureRoutingEncodedMetadata=checked(futureRoutingEncodedMetadata+bytes);
        futureRoutingReceiverBytes![item]=checked(futureRoutingReceiverBytes[item]+
            MailFutureRoutingLedgerStorageFormat.RequiredReceiverBytes(row,table.Encoding));
        if(row.TableName==MailFutureRoutingLedgerStorageFormat.ActivationTable)
            futureRoutingActivations![futureRoutingActivationCount++]=new(item,table.SourceId,
                MailFutureRoutingLedgerStorageFormat.CaptureActivation(row));
        else futureRoutingWork![futureRoutingWorkCount++]=new(item,table.SourceId,
            MailFutureRoutingLedgerStorageFormat.CaptureWork(row));
    }
    private void CompleteFutureRoutingEligibility(int item,ProfileTransferSqlTableArchiveHeader header,long count)
    {
        if(!retainValidation || !MailFutureRoutingLedgerStorageFormat.IsLedgerTable(header.TableName)) return;
        if(futureRoutingEligibility![item] is not (1 or 2) || futureRoutingRows![item]!=count) throw Invalid();
        futureRoutingEligibility[item]+=2;
    }
    private bool LocalFutureRoutingEligible(int item,long rows) => !futureRoutingCohortOverCapacity &&
        futureRoutingEligibility![item]==3 && futureRoutingRows![item]==rows;

    private bool FutureRoutingParentsSelected(bool[] accounts,ushort source)
    {
        for(var index=0;index<futureRoutingActivationCount;index++)
        {
            var entry=futureRoutingActivations![index]!;var value=entry.Value;var parents=0;
            if(entry.Source!=source) return false;
            for(var earlier=0;earlier<index;earlier++)
                if(futureRoutingActivations[earlier]!.Value.Id==value.Id) return false;
            for(var parent=0;parent<mailRootCount;parent++)
                if(mailRoots![parent] is {Account:{ } account} root && root.Source==source && accounts[root.Item] &&
                    account.Id==value.OwnerAccountId) parents++;
            if(parents!=1) return false;
        }
        for(var index=0;index<futureRoutingWorkCount;index++)
        {
            var entry=futureRoutingWork![index]!;var work=entry.Value;MailFutureRoutingActivation? parent=null;
            if(entry.Source!=source) return false;
            for(var earlier=0;earlier<index;earlier++)
                if(futureRoutingWork[earlier]!.Value.ActivationId==work.ActivationId &&
                    futureRoutingWork[earlier]!.Value.ObservedUid==work.ObservedUid) return false;
            for(var candidate=0;candidate<futureRoutingActivationCount;candidate++)
                if(futureRoutingActivations![candidate]!.Value is { } activation && activation.Id==work.ActivationId)
                { if(parent is not null) return false;parent=activation; }
            if(parent is null || work.ObservedUid<parent.ActivationUidnextFloor || work.ObservedUid>parent.ScannedThroughUid ||
                work.OriginalPageRevision>(parent.Phase==MailFutureRoutingPhase.ImportedInert ? parent.OriginalRevision:parent.Revision)) return false;
        }
        return true;
    }
    private void RetireFutureRoutingEligibility()
    {
        if(futureRoutingEligibility is not null) Array.Clear(futureRoutingEligibility);
        if(futureRoutingRows is not null) Array.Clear(futureRoutingRows);
        if(futureRoutingReceiverBytes is not null) Array.Clear(futureRoutingReceiverBytes);
        if(futureRoutingActivations is not null) Array.Clear(futureRoutingActivations);
        if(futureRoutingWork is not null) Array.Clear(futureRoutingWork);
        futureRoutingEligibility=null;futureRoutingRows=futureRoutingReceiverBytes=null;
        futureRoutingActivations=null;futureRoutingWork=null;futureRoutingActivationCount=futureRoutingWorkCount=0;
        transientMemory=checked(transientMemory-futureRoutingControlMemory-futureRoutingValidationMemory);
        futureRoutingControlMemory=futureRoutingValidationMemory=futureRoutingEncodedMetadata=0;
    }
}
