using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed partial class MailKitImapGateway
{
    public async Task<ImapUidPage> FetchUidPageAsync(ImapSmtpAccountSettings settings, string secret,
        RemoteMailFolder folder, ImapUidPageCursor? cursor, int maximumUidSpan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(folder);
        if (maximumUidSpan is < 1 or > ImapUidPage.MaximumUidSpan)
            throw new ArgumentOutOfRangeException(nameof(maximumUidSpan));
        if (string.IsNullOrEmpty(folder.ProviderPath) || settings.Imap is null)
            throw new InvalidOperationException("A bounded UID page requires a selectable IMAP mailbox.");
        if (cursor is not null &&
            (cursor.AccountId != settings.AccountId || cursor.FolderProviderPath != folder.ProviderPath || cursor.ReachedHighWater))
            throw new InvalidOperationException("The IMAP UID cursor does not identify this incomplete account mailbox scan.");

        cancellationToken.ThrowIfCancellationRequested();
        using var client = CreateImapClient(settings.Imap);
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var mailFolder = await client.GetFolderAsync(folder.ProviderPath, cancellationToken);
        await mailFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        var observed = CaptureExactMailboxUidMetadata(mailFolder, folder.ProviderPath);
        var uidValidity = observed.UidValidity;
        var highWaterExclusive = cursor?.HighWaterExclusive ?? observed.UidNext;
        if (cursor is not null && (cursor.UidValidity != uidValidity || observed.UidNext < highWaterExclusive))
            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
        var afterUid = cursor?.ScannedThroughUid ?? 0;
        var throughUid = (uint)Math.Min((ulong)highWaterExclusive - 1, (ulong)afterUid + (uint)maximumUidSpan);

        var changedEpochOrExpunged = false;
        void FolderChanged(object? sender, EventArgs args) => changedEpochOrExpunged = true;
        void RequireStable() =>
            RequireExactMailboxUidMetadata(mailFolder, folder.ProviderPath, uidValidity, highWaterExclusive,
                changedEpochOrExpunged);

        var mapped = new List<(uint Uid, RemoteMessageSummary Summary)>();
        mailFolder.UidValidityChanged += FolderChanged;
        mailFolder.MessageExpunged += FolderChanged;
        mailFolder.MessagesVanished += FolderChanged;
        try
        {
            if (throughUid > afterUid)
            {
                // A numeric UID interval, never a shifting sequence offset. The
                // range contains at most maximumUidSpan possible UIDs even when
                // the mailbox has millions of sparse/deleted prior UIDs.
                var range = new UniqueIdRange(uidValidity, afterUid + 1, throughUid);
                var matches = await mailFolder.SearchAsync(range, SearchQuery.All, cancellationToken);
                RequireStable();
                if (matches.Count > maximumUidSpan)
                    throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                var wanted = new HashSet<UniqueId>();
                foreach (var uid in matches)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!uid.IsValid || (uid.Validity != 0 && uid.Validity != uidValidity) ||
                        uid.Id <= afterUid || uid.Id > throughUid || !wanted.Add(uid))
                        throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                }

                if (wanted.Count > 0)
                {
                    // A server may split one requested summary across several
                    // FETCH responses. Bound event work without assuming one
                    // event per UID.
                    var observedFetchEvents = 0;
                    var maximumFetchEvents = checked(maximumUidSpan * 8);
                    void GuardFetchedSummary(object? sender, MessageSummaryFetchedEventArgs args)
                    {
                        // MailKit documents unsolicited FETCH summaries. Reject
                        // one as soon as it is parsed, before it can enter a page.
                        if (++observedFetchEvents > maximumFetchEvents ||
                            !args.Message.UniqueId.IsValid ||
                            (args.Message.UniqueId.Validity != 0 && args.Message.UniqueId.Validity != uidValidity) ||
                            !wanted.Contains(args.Message.UniqueId))
                            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                    }

                    mailFolder.MessageSummaryFetched += GuardFetchedSummary;
                    try
                    {
                        const MessageSummaryItems required = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
                            MessageSummaryItems.Flags | MessageSummaryItems.BodyStructure | MessageSummaryItems.InternalDate;
                        var fetched = await mailFolder.FetchAsync(matches, required, cancellationToken);
                        RequireStable();
                        if (fetched.Count != wanted.Count)
                            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                        var received = new HashSet<UniqueId>();
                        foreach (var summary in fetched)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!summary.UniqueId.IsValid ||
                                (summary.UniqueId.Validity != 0 && summary.UniqueId.Validity != uidValidity) ||
                                !wanted.Contains(summary.UniqueId) ||
                                !received.Add(summary.UniqueId) || (summary.Fields & required) != required)
                                throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                            mapped.Add((summary.UniqueId.Id, ToRemoteSummary(summary, uidValidity)));
                        }
                        if (received.Count != wanted.Count)
                            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                        mapped.Sort((left, right) => left.Uid.CompareTo(right.Uid));
                    }
                    finally
                    {
                        mailFolder.MessageSummaryFetched -= GuardFetchedSummary;
                    }
                }
            }

            RequireStable();
            // STATUS is unavailable while MailKit keeps this folder open. A
            // fresh post-close observation fences the returned epoch/high-water.
            await mailFolder.CloseAsync(false, cancellationToken);
            await mailFolder.StatusAsync(StatusItems.UidValidity | StatusItems.UidNext, cancellationToken);
            RequireStable();
        }
        finally
        {
            mailFolder.UidValidityChanged -= FolderChanged;
            mailFolder.MessageExpunged -= FolderChanged;
            mailFolder.MessagesVanished -= FolderChanged;
        }

        await client.DisconnectAsync(true, cancellationToken);
        var summaries = new RemoteMessageSummary[mapped.Count];
        for (var index = 0; index < summaries.Length; index++) summaries[index] = mapped[index].Summary;
        return new ImapUidPage(new ImapUidPageCursor(settings.AccountId, folder.ProviderPath, uidValidity,
            highWaterExclusive, throughUid), afterUid, maximumUidSpan, summaries);
    }
}
