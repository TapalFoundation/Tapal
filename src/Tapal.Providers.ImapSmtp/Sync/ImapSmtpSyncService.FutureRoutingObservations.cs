// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

public sealed partial class ImapSmtpSyncService
{
    // The original selected account issuer owns this whole Task and calls Data
    // only after it has returned. No writer reacquisition, background loop or
    // SQL callback occurs inside the provider operation.
    public async Task<MailFutureRoutingProviderObservation> ObserveFutureRoutingWithRetainedWriterAsync(
        ImapSmtpAccountSettings settings, MailFutureListRoutingScope scope, MailFutureRoutingPageWindow? window,
        ProviderAccountWriterLease owner, ILocalMailStore actualStore, IImapAccountWriterAdmission actualIssuer,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(settings); ArgumentNullException.ThrowIfNull(owner);
        if (!ReferenceEquals(store,actualStore) || !ReferenceEquals(accountWriterAdmission,actualIssuer) ||
            !MailFutureRoutingLedgerStorageFormat.IsSupportedScope(scope) || settings.PreferPop3Import || settings.Imap is null ||
            settings.AccountId!=scope.AccountId || settings.AccountIncarnationId!=scope.AccountIncarnationId ||
            imapGateway is not IImapMailboxUidMetadataGateway metadata || imapGateway is not IImapUidPageGateway pages)
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        owner.RequireRetainedOperation(RequireAccountWriter(),scope.AccountId);
        var folder=new RemoteMailFolder(scope.SourceFolderProviderPath,scope.SourceFolderProviderPath,
            scope.SourceFolderProviderPath,WellKnownFolder.Custom,0,0,false);
        var destination=new RemoteMailFolder(scope.DestinationFolderProviderPath,scope.DestinationFolderProviderPath,
            scope.DestinationFolderProviderPath,WellKnownFolder.Custom,0,0,false);
        if (FolderId(settings,folder)!=scope.SourceFolderId || FolderId(settings,destination)!=scope.DestinationFolderId ||
            window is not null && (window.UidValidity==0 || window.HighWaterExclusive==0 || window.ScannedThroughUid>=window.HighWaterExclusive))
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        await accountWriterAdmission!.AdmitAsync(settings,owner,token).ConfigureAwait(false);
        var secret=await ReadSecretAsync(settings,token).ConfigureAwait(false);
        Task<ImapMailboxUidMetadataPair> actualMetadata=metadata.ObserveMailboxUidMetadataAsync(settings,secret,
            scope.SourceFolderProviderPath,scope.DestinationFolderProviderPath,token);
        var frontier=await actualMetadata.ConfigureAwait(false);
        if(frontier.AccountId!=scope.AccountId || frontier.Source.FolderProviderPath!=scope.SourceFolderProviderPath ||
            frontier.Destination.FolderProviderPath!=scope.DestinationFolderProviderPath)
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        // UIDNEXT is data/lower-bound only. This owner does not certify persistent
        // UIDs; MaxValue supplies no extendable exclusive-high-water cursor.
        if(frontier.Source.UidNext==uint.MaxValue || frontier.Destination.UidNext==uint.MaxValue)
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.UidUnavailable);
        if(window is null) return new(frontier.Source.UidValidity,frontier.Source.UidNext,
            frontier.Destination.UidValidity,frontier.Destination.UidNext,null);
        if(frontier.Source.UidValidity!=window.UidValidity || frontier.Source.UidNext<window.HighWaterExclusive)
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        var high=window.ScannedThroughUid==window.HighWaterExclusive-1 ? frontier.Source.UidNext : window.HighWaterExclusive;
        if(window.ScannedThroughUid==high-1) return new(frontier.Source.UidValidity,frontier.Source.UidNext,
            frontier.Destination.UidValidity,frontier.Destination.UidNext,null);
        var cursor=new ImapUidPageCursor(scope.AccountId,scope.SourceFolderProviderPath,window.UidValidity,high,window.ScannedThroughUid);
        Task<ImapUidPage> actualPage=pages.FetchUidPageAsync(settings,secret,folder,cursor,ImapUidPage.MaximumUidSpan,token);
        var page=await actualPage.ConfigureAwait(false);
        if(page.NextCursor.AccountId!=scope.AccountId || page.NextCursor.FolderProviderPath!=scope.SourceFolderProviderPath ||
            page.NextCursor.UidValidity!=window.UidValidity || page.NextCursor.HighWaterExclusive!=high ||
            page.RequestedAfterUid!=window.ScannedThroughUid || page.RequestedUidSpan!=ImapUidPage.MaximumUidSpan)
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        // The original gateway already owns MailKit/source allocations. This new
        // finite policy admits only subsequent mapping/snapshot destinations;
        // it is not a server SEARCH-work, upstream-allocation or heap theorem.
        var snapshotCount=page.Summaries.Count;
        if(snapshotCount is <0 or >256) throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.Capacity);
        long bytes=0,characters=0; var recipients=0;
        void Text(string? value)
        {
            token.ThrowIfCancellationRequested(); if(value is null) return;
            var length=Encoding.UTF8.GetByteCount(value);
            if(length>MailFutureRoutingLedgerLimits.MaximumProviderFieldBytes || value.Length>4096 ||
                length>MailFutureRoutingLedgerLimits.MaximumProviderPageTextBytes-bytes ||
                value.Length>MailFutureRoutingLedgerLimits.MaximumProviderPageTextCharacters-characters)
                throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.Capacity);
            bytes+=length; characters+=value.Length;
        }
        foreach(var item in page.Summaries)
        {
            Text(item.ProviderMessageId); Text(item.ThreadId); Text(item.From); Text(item.Subject);
            if(item.To.Count>MailFutureRoutingLedgerLimits.MaximumProviderPageRecipients-recipients ||
                item.Cc.Count>MailFutureRoutingLedgerLimits.MaximumProviderPageRecipients-recipients-item.To.Count)
                throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.Capacity);
            recipients+=item.To.Count+item.Cc.Count;
            foreach(var value in item.To) Text(value); foreach(var value in item.Cc) Text(value);
        }
        if(page.Summaries.Count!=snapshotCount) throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        var snapshots=new ProviderMessageSnapshot[snapshotCount];
        for(var i=0;i<snapshots.Length;i++)
        {
            token.ThrowIfCancellationRequested(); var summary=page.Summaries[i];
            snapshots[i]=new(ToSummary(settings,folder,summary with {BodyPreview=string.Empty}),
                new RemoteMessageLocation(folder.ProviderPath,summary.ProviderMessageId,summary.UidValidity));
        }
        await accountWriterAdmission.AdmitAsync(settings,owner,token).ConfigureAwait(false);
        return new(frontier.Source.UidValidity,frontier.Source.UidNext,frontier.Destination.UidValidity,
            frontier.Destination.UidNext,new(page.NextCursor.UidValidity,page.NextCursor.HighWaterExclusive,
                page.RequestedAfterUid,page.RequestedUidSpan,page.NextCursor.ScannedThroughUid,Array.AsReadOnly(snapshots)));
    }
    // File was acquired before this SAME selected account admission. The body
    // is the original claimed replay loop with one exact durable4 selector.
    public async Task<ProviderOperationReplaySummary> ReplayFutureOriginalWithRetainedWriterAsync(
        ImapSmtpAccountSettings settings,ProviderAccountWriterLease owner,ILocalMailStore actualStore,
        IImapAccountWriterAdmission actualIssuer,IQueueCreationIdentityAdmission account,
        IRetainedMailRuleDocumentAdmission document,string executionId,CancellationToken token)
    {
        if(!ReferenceEquals(store,actualStore) || !ReferenceEquals(accountWriterAdmission,actualIssuer) ||
            settings.PreferPop3Import || settings.Imap is null || account.Identity.AccountId!=settings.AccountId ||
            account.Identity.AccountIncarnationId!=settings.AccountIncarnationId || account.Identity.ProviderKind!=MailProviderKind.ImapSmtp ||
            !MailFutureRoutingLedgerStorageFormat.Identity(executionId))
            throw new MailFutureRoutingObservationRefusedException(MailFutureRoutingHold.SourceChanged);
        using var retained=owner.RetainOperation(RequireAccountWriter(),settings.AccountId);
        await accountWriterAdmission!.AdmitAsync(settings,owner,token).ConfigureAwait(false);
        return await ReplayQueuedOperationsCoreAsync(settings,1,owner,token,account,document,executionId).ConfigureAwait(false);
    }

}
