// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mail;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private byte[]? historyBytes,historyDecodeBytes;
    private string?[]? historyAttempts;
    private int historyCount,historyLength,historyItem=-1;
    private long historyRecord=-1,historyPlaintext,historyReceiptLimit,historyCoverageLimit;
    private ProfileTransferMailOutcomeHistoryData? historyModel;
    private ProfileTransferMailOutcomeBodyCoverageData? coverageModel;
    private InputHistoryAttempt[]? coverageAttempts;
    private InputHistoryCell[]? coverageCells;
    private bool coverageHistoryClosed,coverageBodyClosed;
    private int coverageCellCount,coverageBodyItem=-1,coverageHistoryItem=-1;
    private long coverageBodyPlaintext,coverageBodyRecords;
    private ProfileTransferCapturePackTarget? coverageTerminal;
    private ProfileTransferMailOutcomeCoverageSummary? coverageSummary;
    private bool coverageValidated;
    private sealed class InputHistoryAttempt
    {internal int First,Records,Acknowledged;internal ProfileTransferCapturePackTarget? Target;}
    private sealed class InputHistoryCell
    {internal int Type;internal long Length;internal string? Sha,Token;internal bool KnownAck;internal ProfileTransferCapturePackTarget? BodyTarget;}
    private bool SelectedBodyCoverage => ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(observationSummary?.Header.SchemaVersion);

    private static long HistoryInitialOwnedBytes(ProfileTransferManifest manifest,ProfileTransferRestoreInputBudget budget)
    {
        var selected=manifest.Items.Any(static item=>item.Kind==ProfileTransferPayloadKind.SourceSnapshotObservations&&ProfileTransferCaptureArchiveCodec.HasMailOutcomeHistorySyntax(item.PayloadSchemaVersion));
        if(!selected)return 0;
        var policy=budget.MailOutcomeHistory??throw Invalid();
        if(manifest.Items.Any(static item=>item.Kind==ProfileTransferPayloadKind.SourceSnapshotObservations&&ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(item.PayloadSchemaVersion))&&policy.BodyCoverage is null)throw Invalid();
        return policy.RequireFiniteCredits().InputPeak;
    }
    private void AllocateHistoryControls()
    {
        if(!manifest.Items.Any(static item=>item.Kind==ProfileTransferPayloadKind.SourceSnapshotObservations&&ProfileTransferCaptureArchiveCodec.HasMailOutcomeHistorySyntax(item.PayloadSchemaVersion)))return;
        var policy=budget.MailOutcomeHistory??throw Invalid();var credits=policy.RequireFiniteCredits();
        historyReceiptLimit=credits.PortableBytesPerAttempt;historyCoverageLimit=credits.BodyCoverage?.CoverageUpper??0;
        var selected=manifest.Items.Any(static item=>item.Kind==ProfileTransferPayloadKind.SourceSnapshotObservations&&ProfileTransferCaptureArchiveCodec.HasMailOutcomeBodyCoverageSyntax(item.PayloadSchemaVersion));
        if(selected&&policy.BodyCoverage is null)throw Invalid();
        historyBytes=new byte[checked((int)Math.Max(credits.PortableBytesPerAttempt,selected?credits.BodyCoverage!.CoverageUpper:0))];historyAttempts=new string?[policy.MaximumAttempts];
        if(selected)
        {
            coverageAttempts=new InputHistoryAttempt[policy.MaximumAttempts];for(var i=0;i<coverageAttempts.Length;i++)coverageAttempts[i]=new();
            coverageCells=new InputHistoryCell[policy.BodyCoverage!.MaximumExpectedRecords];for(var i=0;i<coverageCells.Length;i++)coverageCells[i]=new();
        }
    }
    private void RequireHistoryConsumer()
    {owner.RequireExactTypedInput(this);if(!ReferenceEquals(current.Value,this)||retired||FirstRetirementFailure is not null)throw Invalid();}
    private void CaptureHistoryContent(int item,ProfileTransferAssetPackHeader pack,ProfileTransferAssetRecordHeader record,
        ReadOnlyMemory<byte> copied,CancellationToken token)
    {
        if(pack.Root!=ProfileTransferAssetRootKind.MailOutcomeHistory)return;
        token.ThrowIfCancellationRequested();RequireHistoryConsumer();
        var coverage=record.Type==ProfileTransferAssetType.MailOutcomeBodyCoverage;
        if(!ProfileTransferCaptureArchiveCodec.HasMailOutcomeHistorySyntax(observationSummary?.Header.SchemaVersion)||historyBytes is null||historyAttempts is null||item!=currentItem||
            record.Type is not (ProfileTransferAssetType.MailOutcomeHistory or ProfileTransferAssetType.MailOutcomeBodyCoverage)||
            record.ReferenceDisposition!=ProfileTransferAssetReferenceDisposition.Historical||record.PortableContentSchemaVersion!=(coverage?2:1)||
            coverage&&(!SelectedBodyCoverage||coverageTerminal is not null))throw Invalid();
        if(historyItem<0){if(record.RecordOrdinal!=historyCount||!coverage&&historyCount>=historyAttempts.Length)throw Invalid();historyItem=item;historyRecord=record.RecordOrdinal;historyLength=0;}
        if(coverageHistoryItem<0)coverageHistoryItem=item;else if(coverageHistoryItem!=item)throw Invalid();
        var cap=coverage?historyCoverageLimit:historyReceiptLimit;
        if(copied.Length>cap-historyLength)throw Invalid();
        if(historyItem!=item||historyRecord!=record.RecordOrdinal||copied.Length>historyBytes.Length-historyLength)throw Invalid();
        copied.Span.CopyTo(historyBytes.AsSpan(historyLength));historyLength+=copied.Length;
    }
    private async Task CompleteHistoryRecordAsync(int item,ProfileTransferAssetPackHeader pack,
        ProfileTransferAssetRecordSummary actual,ProfileTransferCapturePackTarget target,CancellationToken token)
    {
        if(pack.Root!=ProfileTransferAssetRootKind.MailOutcomeHistory)return;
        CaptureHistoryContent(item,pack,actual.Header,ReadOnlyMemory<byte>.Empty,token);
        if(actual.Terminal.ActualPlaintextLength!=historyLength||target.PlaintextLength!=historyLength)throw Invalid();
        var group=await ReadGroupAsync(target.PayloadGroup).ConfigureAwait(false);
        if(group.SourceId!=8||families![8]!=(byte)ProfileTransferCaptureSourceFamily.MailOutcomeHistory||
            group.GroupKind!=ProfileTransferCaptureGroupKind.AssetPack||group.Selector!=ProfileTransferCaptureSelector.WholeItem||
            group.FirstLogicalOrdinal!=0||group.LogicalCount!=1||group.ManifestKind!=ProfileTransferPayloadKind.PortableAssetPack||
            group.PayloadSchema!=1||group.SourceRole!=ProfileTransferDocumentRole.Current)throw Invalid();
        var policy=budget.MailOutcomeHistory??throw Invalid();
        historyPlaintext=checked(historyPlaintext+historyLength);if(historyPlaintext>policy.MaximumPortableBytes)throw Invalid();
        // The original copied read already joined each offered chunk before
        // returning it. No native/async borrower receives this pure model.
        // Parent plaintext custody remains held independently until pack EOF.
        historyDecodeBytes=new byte[historyLength];historyBytes!.AsSpan(0,historyLength).CopyTo(historyDecodeBytes);
        if(actual.Header.Type==ProfileTransferAssetType.MailOutcomeBodyCoverage)
        {
            coverageModel=MailRestoreOutcomeHistoryCodec.DecodeCoverage(historyDecodeBytes,policy);
            await RetainCoverageAsync(coverageModel,target,token).ConfigureAwait(false);
            coverageModel=null;CryptographicOperations.ZeroMemory(historyDecodeBytes);historyDecodeBytes=null;
            CryptographicOperations.ZeroMemory(historyBytes);historyLength=0;historyItem=-1;historyRecord=-1;return;
        }
        historyModel=MailRestoreOutcomeHistoryCodec.Decode(historyDecodeBytes,policy);
        var b=historyModel.Binding;
        if(b.InstallationId!=manifest.Source.InstallationId||b.ProfileId!=manifest.Source.ProfileFingerprint||b.TargetEpoch!=manifest.Source.DatabaseEpoch)throw Invalid();
        for(var i=0;i<historyCount;i++)if(historyAttempts![i]==b.MainAttemptId)throw Invalid();
        if(SelectedBodyCoverage)RetainHistoryExpectations(historyModel,target);
        historyAttempts![historyCount++]=b.MainAttemptId;
        holds|=ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
        // Full synchronous syntax/target validation is the only model borrower.
        // Its aliases are severed before the next record receives this arena;
        // an exceptional/debt path retains the arena until actual input close.
        historyModel=null;CryptographicOperations.ZeroMemory(historyDecodeBytes);historyDecodeBytes=null;
        CryptographicOperations.ZeroMemory(historyBytes);historyLength=0;historyItem=-1;historyRecord=-1;
    }
    private void RetainHistoryExpectations(ProfileTransferMailOutcomeHistoryData model,ProfileTransferCapturePackTarget actualTarget)
    {
        var cells=coverageCells??throw Invalid();var attempts=coverageAttempts??throw Invalid();
        if(historyCount>=attempts.Length||model.Records.Count>cells.Length-coverageCellCount||coverageTerminal is not null)throw Invalid();
        var attempt=attempts[historyCount];attempt.First=coverageCellCount;attempt.Records=model.Records.Count;attempt.Acknowledged=model.FileAcks.Count;attempt.Target=actualTarget;
        for(var i=0;i<model.Records.Count;i++)
        {
            var actual=model.Records[i];var cell=cells[coverageCellCount++];cell.Type=actual.Type;cell.Length=actual.PlaintextLength;cell.Sha=actual.PlaintextSha256;cell.Token=actual.PublicationToken;
            foreach(var ack in model.FileAcks)if(ack.RecordIndex==i){cell.KnownAck=true;break;}
        }
    }
    private async Task RetainCoverageAsync(ProfileTransferMailOutcomeBodyCoverageData model,ProfileTransferCapturePackTarget actualTerminal,CancellationToken token)
    {
        RequireHistoryConsumer();if(!SelectedBodyCoverage||coverageTerminal is not null||coverageAttempts is null||coverageCells is null||
            model.Attempts.Count!=historyCount||model.HistoryPackItemId!=actualTerminal.ManifestItemId||model.HistoryPackNamespace!=actualTerminal.OperationNamespace||
            actualTerminal.RecordOrdinal!=historyCount)throw Invalid();
        long known=0,linked=0,linkedKnown=0;uint bodyGroup=0;
        for(var a=0;a<historyCount;a++)
        {
            token.ThrowIfCancellationRequested();var attempt=coverageAttempts[a];var projected=model.Attempts[a];
            if(projected.HistoryTarget!=attempt.Target||projected.Records.Count!=attempt.Records||await ReadTargetAsync(projected.HistoryTarget.TargetOrdinal).ConfigureAwait(false)!=projected.HistoryTarget)throw Invalid();
            known=checked(known+attempt.Acknowledged);
            for(var i=0;i<attempt.Records;i++)
            {
                var cell=coverageCells[attempt.First+i];var link=projected.Records[i];
                if(link.BodyTarget is not { } body)continue;
                if(body.Type!=(ProfileTransferAssetType)cell.Type||body.PlaintextLength!=cell.Length||body.PlaintextSha256!=cell.Sha||
                    await ReadTargetAsync(body.TargetOrdinal).ConfigureAwait(false)!=body)throw Invalid();
                if(bodyGroup==0)bodyGroup=body.PayloadGroup;else if(bodyGroup!=body.PayloadGroup)throw Invalid();
                var actualItem=-1;for(var m=0;m<manifest.Items.Count;m++)if(manifest.Items[m].ItemId==body.ManifestItemId){actualItem=m;break;}
                if(actualItem<0||coverageBodyItem>=0&&coverageBodyItem!=actualItem)throw Invalid();coverageBodyItem=actualItem;
                // One final source key/record may serve multiple authentic uses,
                // but repeated native publication tokens must agree on the same tuple.
                for(var prior=0;prior<attempt.First+i;prior++)
                    if(coverageCells[prior].Token==cell.Token&&coverageCells[prior].BodyTarget is { } previous&&previous!=body)throw Invalid();
                cell.BodyTarget=body;linked++;if(cell.KnownAck)linkedKnown++;
            }
        }
        var summary=model.Summary;
        if(summary.DeclaredIntentRecords!=coverageCellCount||summary.KnownDurableAckRecords!=known||summary.LinkedIntentRecords!=linked||summary.LinkedKnownDurableAckRecords!=linkedKnown)throw Invalid();
        coverageTerminal=actualTerminal;coverageSummary=summary;
    }
    private void CaptureBodyContentLimits(int item,ProfileTransferAssetPackHeader header,ProfileTransferAssetRecordHeader record,int bytes)
    {
        if(!SelectedBodyCoverage||header.Root!=ProfileTransferAssetRootKind.ManagedMailboxBlob)return;
        var policy=budget.MailOutcomeHistory?.BodyCoverage??throw Invalid();
        if(record.RecordOrdinal>=policy.MaximumBodyFiles||coverageBodyItem>=0&&coverageBodyItem!=item)throw Invalid();
        coverageBodyItem=item;coverageBodyPlaintext=checked(coverageBodyPlaintext+bytes);
        if(coverageBodyPlaintext>policy.MaximumBodyPlaintextBytes)throw Invalid();
    }
    private void CompleteBodyPackRecord(int item,ProfileTransferAssetPackHeader header,ProfileTransferAssetRecordSummary record)
    {
        if(!SelectedBodyCoverage||header.Root!=ProfileTransferAssetRootKind.ManagedMailboxBlob)return;
        var policy=budget.MailOutcomeHistory?.BodyCoverage??throw Invalid();
        if(coverageBodyItem>=0&&coverageBodyItem!=item||record.Header.RecordOrdinal!=coverageBodyRecords)throw Invalid();
        coverageBodyItem=item;coverageBodyRecords=checked(coverageBodyRecords+1);if(coverageBodyRecords>policy.MaximumBodyFiles)throw Invalid();
    }
    private void MarkHistoryPayloadClosed(int item)
    {
        if(!SelectedBodyCoverage)return;if(payload is not null||payloadRead is not null||currentItem>=0||FirstRetirementFailure is not null)throw Invalid();
        if(item==coverageHistoryItem)coverageHistoryClosed=true;if(item==coverageBodyItem)coverageBodyClosed=true;
    }
    private async Task FinalizeBodyCoverageAsync(CancellationToken token)
    {
        if(!SelectedBodyCoverage)return;
        RequireHistoryConsumer();if(coverageValidated||coverageTerminal is null||coverageSummary is null||coverageAttempts is null||
            coverageCells is null||coverageHistoryItem<0||!coverageHistoryClosed)throw Invalid();
        // The original target index traverses every registered pack/content/hash
        // and cached payload retirement before this final correspondence join.
        var bodyGroup=0u;long bodyCount=0,firstBody=-1;var bodyItem=-1;
        for(long t=0;t<targets;t++)
        {
            token.ThrowIfCancellationRequested();if(await ReadTargetAsync(t).ConfigureAwait(false) is not ProfileTransferCapturePackTarget target||target.Root!=ProfileTransferAssetRootKind.ManagedMailboxBlob)continue;
            if(bodyGroup==0){bodyGroup=target.PayloadGroup;firstBody=t;}else if(bodyGroup!=target.PayloadGroup||t!=checked(firstBody+bodyCount))throw Invalid();bodyCount++;
        }
        bodyItem=coverageBodyItem;
        if(bodyItem<0||!coverageBodyClosed||bodyCount!=coverageBodyRecords)throw Invalid();
        uint actualBodyGroup=0;
        for(uint g=1;g<=groups;g++)
        {
            var group=await ReadGroupAsync(g).ConfigureAwait(false);if(group.ManifestItemId!=manifest.Items[bodyItem].ItemId)continue;
            if(actualBodyGroup!=0||group.SourceId!=4||group.GroupKind!=ProfileTransferCaptureGroupKind.AssetPack||group.Selector!=ProfileTransferCaptureSelector.WholeItem||
                group.ManifestKind!=ProfileTransferPayloadKind.PortableAssetPack||group.PayloadSchema!=1||group.FirstLogicalOrdinal!=0||group.LogicalCount!=1)throw Invalid();actualBodyGroup=g;
        }
        if(actualBodyGroup==0||bodyGroup!=0&&bodyGroup!=actualBodyGroup)throw Invalid();
        var terminal=coverageTerminal;var first=historyCount==0?checked(terminal.TargetOrdinal-bodyCount):coverageAttempts[0].Target!.TargetOrdinal;
        if(terminal.TargetOrdinal!=checked(first+historyCount+bodyCount)||bodyCount>0&&firstBody!=checked(first+historyCount))throw Invalid();
        for(var a=0;a<historyCount;a++)if(coverageAttempts[a].Target is not { } actual||actual.TargetOrdinal!=checked(first+a)||actual.PayloadGroup!=terminal.PayloadGroup)throw Invalid();
        for(var i=0;i<coverageCellCount;i++)if(coverageCells[i].BodyTarget is { } body&&
            (!coverageBodyClosed||body.ManifestItemId!=manifest.Items[bodyItem].ItemId||body.TargetOrdinal<firstBody||body.TargetOrdinal>=checked(firstBody+bodyCount)))throw Invalid();
        coverageValidated=true;holds|=ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
    }
    private void RetireHistoryControls()
    {
        if(FirstRetirementFailure is not null)throw Invalid();
        coverageModel=null;coverageSummary=null;coverageTerminal=null;
        if(coverageAttempts is not null)Array.Clear(coverageAttempts);coverageAttempts=null;
        if(coverageCells is not null)Array.Clear(coverageCells);coverageCells=null;
        historyModel=null;if(historyDecodeBytes is not null)CryptographicOperations.ZeroMemory(historyDecodeBytes);historyDecodeBytes=null;
        if(historyBytes is not null)CryptographicOperations.ZeroMemory(historyBytes);historyBytes=null;
        if(historyAttempts is not null)Array.Clear(historyAttempts);historyAttempts=null;
    }
}
