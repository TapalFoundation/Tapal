using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

public sealed partial class ImapSmtpSyncService
{
    // Only the bounded gateway may raise this wrapper. A store/admission
    // failure, even one that mentions provider identity, must still propagate
    // as an uncertain failed attempt rather than a held provider observation.
    private sealed class DestinationScanProviderObservationChangedException(
        ProviderMessageIdentityChangedException cause)
        : Exception("The retained IMAP destination mailbox changed during a bounded observation.", cause)
    {
    }

    // One selected interval only. No normal Sync/Search/Replay caller invokes
    // this while case selection, epoch restart, health and retirement remain
    // undefined. Reaching the exclusive high-water is not completion.
    internal async Task<ImapDestinationScanPageResult> ApplyObservedDestinationScanIntervalAsync(
        ImapSmtpAccountSettings settings,
        ImapDestinationScanIntent intent,
        ImapDestinationScanStart start,
        uint requestedAfterUid,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(intent.Request);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(start.Request);
        ArgumentNullException.ThrowIfNull(owner);
        if (store is not IImapMoveSeparationStore scanStore ||
            imapGateway is not IImapUidPageGateway pageGateway)
            throw new NotSupportedException("Exact IMAP destination scan admission requires its bound store and bounded UID-page gateway.");
        var writer = RequireAccountWriter();
        owner.RequireOwner(writer, settings.AccountId);
        var admitted = start.Request;
        if (settings.PreferPop3Import || settings.Imap is null ||
            admitted.AccountId != settings.AccountId ||
            admitted.MessageId != intent.Request.MessageId ||
            intent.Request.AccountId != settings.AccountId ||
            admitted.IntentScanToken != intent.ScanToken ||
            admitted.AdmittedWriterGeneration != intent.Request.WriterGeneration ||
            admitted.AdmittedWriterGeneration != settings.WriterGeneration ||
            string.IsNullOrWhiteSpace(intent.Request.DestinationFolderProviderPath) ||
            admitted.UidValidity == 0 || admitted.HighWaterExclusive <= 1 ||
            requestedAfterUid >= admitted.HighWaterExclusive - 1)
            throw new InvalidOperationException("The IMAP destination case has no exact incomplete UID interval under this account generation.");

        const int span = ImapUidPage.MaximumUidSpan;
        var path = intent.Request.DestinationFolderProviderPath;
        var folder = new RemoteMailFolder(
            StableId(settings.AccountId, "folder", path), path, path,
            WellKnownFolder.Custom, 0, 0, false);
        ImapUidPage page;
        // Retain the writer through all provider work, including cancellation
        // settlement. The store takes its own (non-nestable) retained operation
        // after this one ends. A concurrent owner close then fails closed.
        using (owner.RetainOperation(writer, settings.AccountId))
        {
            await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);
            var secret = await ReadSecretAsync(settings, cancellationToken);
            var cursor = new ImapUidPageCursor(settings.AccountId, path,
                admitted.UidValidity, admitted.HighWaterExclusive, requestedAfterUid);
            try
            {
                page = await pageGateway.FetchUidPageAsync(settings, secret, folder,
                    cursor, span, cancellationToken);
            }
            catch (ProviderMessageIdentityChangedException error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new DestinationScanProviderObservationChangedException(error);
            }
            RequireExactDestinationScanPage(settings, start, path, requestedAfterUid, span, page);
            // No other cooperating account generation can publish while this
            // owner is retained. Recheck after observing the provider anyway.
            await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);
        }

        return await ApplyAdmittedDestinationScanPageAsync(scanStore, settings, start,
            folder, page, owner, cancellationToken);
    }

    private async Task<ImapDestinationScanPageResult> ApplyAdmittedDestinationScanPageAsync(
        IImapMoveSeparationStore scanStore, ImapSmtpAccountSettings settings,
        ImapDestinationScanStart start, RemoteMailFolder folder, ImapUidPage page,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        var path = folder.ProviderPath;
        RequireExactDestinationScanPage(settings, start, path,
            page.RequestedAfterUid, page.RequestedUidSpan, page);
        var snapshots = new ProviderMessageSnapshot[page.Summaries.Count];
        for (var index = 0; index < snapshots.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = page.Summaries[index];
            snapshots[index] = new ProviderMessageSnapshot(ToSummary(settings, folder, summary),
                new RemoteMessageLocation(path, summary.ProviderMessageId, summary.UidValidity));
        }
        return await scanStore.ApplyUnselectedImapDestinationScanPageAsync(owner,
            new ImapDestinationScanPageRequest(start, path, page.RequestedAfterUid,
                page.RequestedUidSpan, page.NextCursor.ScannedThroughUid, snapshots), cancellationToken);
    }

    private static void RequireExactDestinationScanPage(ImapSmtpAccountSettings settings,
        ImapDestinationScanStart start, string path, uint requestedAfterUid,
        int requestedSpan, ImapUidPage? page)
    {
        var admitted = start.Request;
        var expectedThroughUid = (uint)Math.Min((ulong)admitted.HighWaterExclusive - 1,
            (ulong)requestedAfterUid + (uint)requestedSpan);
        if (page is null || page.RequestedAfterUid != requestedAfterUid ||
            page.RequestedUidSpan != requestedSpan ||
            page.NextCursor.AccountId != settings.AccountId ||
            page.NextCursor.FolderProviderPath != path ||
            page.NextCursor.UidValidity != admitted.UidValidity ||
            page.NextCursor.HighWaterExclusive != admitted.HighWaterExclusive ||
            page.NextCursor.ScannedThroughUid != expectedThroughUid)
            throw new InvalidDataException("The IMAP gateway did not return the exact admitted destination UID interval.");
    }
}
