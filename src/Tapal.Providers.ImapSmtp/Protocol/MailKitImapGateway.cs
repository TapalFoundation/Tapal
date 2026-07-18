using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Mapping;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed class MailKitImapGateway : IImapGateway, IImapOperationReconciliationGateway, IImapOperationStateGateway
{
    public async Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            return [];
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);

        var folders = new List<RemoteMailFolder>();
        var supportsIdle = client.Capabilities.HasFlag(ImapCapabilities.Idle);
        if (client.PersonalNamespaces.Count > 0)
        {
            var personal = client.GetFolder(client.PersonalNamespaces[0]);
            foreach (var folder in await personal.GetSubfoldersAsync(StatusItems.Count | StatusItems.Unread, false, cancellationToken))
            {
                folders.Add(ToRemoteFolder(folder, supportsIdle));
            }
        }

        if (!folders.Any(folder => folder.Kind == Core.Domain.WellKnownFolder.Inbox) &&
            client.Inbox is { } inbox)
        {
            await inbox.StatusAsync(StatusItems.Count | StatusItems.Unread, cancellationToken);
            folders.Insert(0, ToRemoteFolder(inbox, supportsIdle));
        }

        await client.DisconnectAsync(true, cancellationToken);
        return folders;
    }

    public async Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMailFolder folder,
        int limit,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            return [];
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var mailFolder = await client.GetFolderAsync(folder.ProviderPath, cancellationToken);
        await mailFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        var count = mailFolder.Count;
        if (count == 0)
        {
            await client.DisconnectAsync(true, cancellationToken);
            return [];
        }

        var start = Math.Max(0, count - Math.Max(1, limit));
        var summaries = await mailFolder.FetchAsync(
            start,
            count - 1,
            MessageSummaryItems.UniqueId |
            MessageSummaryItems.Envelope |
            MessageSummaryItems.Flags |
            MessageSummaryItems.BodyStructure |
            MessageSummaryItems.InternalDate,
            cancellationToken);

        await client.DisconnectAsync(true, cancellationToken);
        return summaries
            .OrderByDescending(MessageDate)
            .Select(ToRemoteSummary)
            .ToArray();
    }

    public async Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMailFolder folder,
        int limit,
        RemoteMessageSearchQuery query,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            return [];
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var mailFolder = await client.GetFolderAsync(folder.ProviderPath, cancellationToken);
        await mailFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        var uids = await mailFolder.SearchAsync(ToMailKitSearchQuery(query), cancellationToken);
        if (uids.Count == 0)
        {
            await client.DisconnectAsync(true, cancellationToken);
            return [];
        }

        var summaries = await mailFolder.FetchAsync(
            uids,
            MessageSummaryItems.UniqueId |
            MessageSummaryItems.Envelope |
            MessageSummaryItems.Flags |
            MessageSummaryItems.BodyStructure |
            MessageSummaryItems.InternalDate,
            cancellationToken);

        await client.DisconnectAsync(true, cancellationToken);
        return summaries
            .Select(ToRemoteSummary)
            .Where(summary => !query.HasAttachments || summary.HasAttachments)
            .OrderByDescending(summary => summary.Date)
            .Take(Math.Max(1, limit))
            .ToArray();
    }

    public async Task<RemoteMessage?> FetchMessageAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMailFolder folder,
        string providerMessageId,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            return null;
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var mailFolder = await client.GetFolderAsync(folder.ProviderPath, cancellationToken);
        await mailFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        if (!UniqueId.TryParse(providerMessageId, out var uniqueId))
        {
            await client.DisconnectAsync(true, cancellationToken);
            return null;
        }

        var message = await mailFolder.GetMessageAsync(uniqueId, cancellationToken);
        var summary = await mailFolder.FetchAsync([uniqueId], MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.BodyStructure | MessageSummaryItems.InternalDate, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);

        return MimeMessageToRemote(message, summary.FirstOrDefault() is { } first ? ToRemoteSummary(first) : null);
    }

    public async Task SaveDraftAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        SendMailRequest draft,
        string draftsFolderProviderPath,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            throw new InvalidOperationException("IMAP endpoint is not configured.");
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var drafts = await client.GetFolderAsync(draftsFolderProviderPath, cancellationToken);
        await drafts.AppendAsync(MimeKitMessageMapper.ToMimeMessage(draft), MessageFlags.Draft, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    public async Task<bool> ContainsOperationIdentityAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        string operationIdentity,
        MessageOperationKind kind,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            return false;
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var specialFolder = kind == MessageOperationKind.SaveDraft
            ? SpecialFolder.Drafts
            : SpecialFolder.Sent;
        var folder = client.GetFolder(specialFolder);
        if (folder is null)
        {
            await client.DisconnectAsync(true, cancellationToken);
            return false;
        }

        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        var matches = await folder.SearchAsync(
            SearchQuery.Or(
                SearchQuery.HeaderContains(ProviderOperationIdentity.HeaderName, operationIdentity),
                SearchQuery.HeaderContains(
                    "Message-ID",
                    ProviderOperationIdentity.ToMessageId(operationIdentity))),
            cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
        return matches.Count > 0;
    }

    public async Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        ProviderOperationFallbackCriteria criteria,
        MessageOperationKind kind,
        CancellationToken cancellationToken)
    {
        const int candidateLimit = 20;
        if (settings.Imap is null)
        {
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var specialFolder = kind == MessageOperationKind.SaveDraft
            ? SpecialFolder.Drafts
            : SpecialFolder.Sent;
        var folder = client.GetFolder(specialFolder);
        if (folder is null)
        {
            await client.DisconnectAsync(true, cancellationToken);
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }

        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        SearchQuery query = SearchQuery.FromContains(criteria.SearchFrom);
        if (!string.IsNullOrWhiteSpace(criteria.SearchSubject))
        {
            query = query.And(SearchQuery.SubjectContains(criteria.SearchSubject));
        }

        var uids = await folder.SearchAsync(query, cancellationToken);
        if (uids.Count > candidateLimit)
        {
            await client.DisconnectAsync(true, cancellationToken);
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }

        var summaries = uids.Count == 0
            ? []
            : await folder.FetchAsync(
                uids,
                MessageSummaryItems.UniqueId |
                MessageSummaryItems.Envelope |
                MessageSummaryItems.Flags |
                MessageSummaryItems.BodyStructure |
                MessageSummaryItems.InternalDate,
                cancellationToken);
        var exactMatches = 0;
        foreach (var summary in summaries)
        {
            var message = await folder.GetMessageAsync(summary.UniqueId, cancellationToken);
            var remote = MimeMessageToRemote(message, ToRemoteSummary(summary));
            if (ProviderOperationFallbackFingerprint.Matches(
                    criteria,
                    remote.RawMime,
                    MessageDate(summary)))
            {
                exactMatches++;
                if (exactMatches > 1)
                {
                    break;
                }
            }
        }

        await client.DisconnectAsync(true, cancellationToken);
        return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: true);
    }

    public async Task<RemoteMessageState> GetMessageStateAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            throw new InvalidOperationException("IMAP endpoint is not configured.");
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var source = await client.GetFolderAsync(message.FolderProviderPath, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        var summaries = await source.FetchAsync(
            [ParseUniqueId(message.ProviderMessageId)],
            MessageSummaryItems.UniqueId | MessageSummaryItems.Flags,
            cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
        if (summaries.FirstOrDefault() is not { } summary)
        {
            return new RemoteMessageState(false, false, false, false);
        }

        var flags = summary.Flags.GetValueOrDefault();
        return new RemoteMessageState(
            Exists: true,
            IsRead: flags.HasFlag(MessageFlags.Seen),
            IsFlagged: flags.HasFlag(MessageFlags.Flagged),
            IsDeleted: flags.HasFlag(MessageFlags.Deleted));
    }

    public async Task MoveMessageAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            throw new InvalidOperationException("IMAP endpoint is not configured.");
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var source = await client.GetFolderAsync(message.FolderProviderPath, cancellationToken);
        IMailFolder destination;
        try
        {
            destination = await client.GetFolderAsync(destinationFolderProviderPath, cancellationToken);
        }
        catch (FolderNotFoundException exception)
        {
            throw new ProviderDestinationNotFoundException("imap-smtp", "The mail server", exception);
        }
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        var uniqueId = ParseUniqueId(message.ProviderMessageId);
        await EnsureMessageExistsAsync(source, uniqueId, cancellationToken);
        await source.MoveToAsync(uniqueId, destination, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    public async Task DeleteMessageAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        bool permanent,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            throw new InvalidOperationException("IMAP endpoint is not configured.");
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var source = await client.GetFolderAsync(message.FolderProviderPath, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        var uniqueId = ParseUniqueId(message.ProviderMessageId);
        await EnsureMessageExistsAsync(source, uniqueId, cancellationToken);
        await source.AddFlagsAsync(uniqueId, MessageFlags.Deleted, true, cancellationToken);
        if (permanent)
        {
            await source.ExpungeAsync(cancellationToken);
        }

        await client.DisconnectAsync(true, cancellationToken);
    }

    public async Task SetMessageFlagsAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            throw new InvalidOperationException("IMAP endpoint is not configured.");
        }

        using var client = new ImapClient();
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var source = await client.GetFolderAsync(message.FolderProviderPath, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        var uniqueId = ParseUniqueId(message.ProviderMessageId);
        await EnsureMessageExistsAsync(source, uniqueId, cancellationToken);

        if (isRead is not null)
        {
            if (isRead.Value)
            {
                await source.AddFlagsAsync(uniqueId, MessageFlags.Seen, true, cancellationToken);
            }
            else
            {
                await source.RemoveFlagsAsync(uniqueId, MessageFlags.Seen, true, cancellationToken);
            }
        }

        if (isFlagged is not null)
        {
            if (isFlagged.Value)
            {
                await source.AddFlagsAsync(uniqueId, MessageFlags.Flagged, true, cancellationToken);
            }
            else
            {
                await source.RemoveFlagsAsync(uniqueId, MessageFlags.Flagged, true, cancellationToken);
            }
        }

        await client.DisconnectAsync(true, cancellationToken);
    }

    private static async Task EnsureMessageExistsAsync(
        IMailFolder folder,
        UniqueId uniqueId,
        CancellationToken cancellationToken)
    {
        var summaries = await folder.FetchAsync(
            [uniqueId],
            MessageSummaryItems.UniqueId,
            cancellationToken);
        if (summaries.Count == 0)
        {
            throw new ProviderMessageNotFoundException("imap-smtp", "The mail server");
        }
    }

    private static async Task ConnectAndAuthenticateAsync(
        ImapClient client,
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken)
    {
        var endpoint = settings.Imap!;
        await client.ConnectAsync(endpoint.Host, endpoint.Port, MailKitSecurityMapper.ToMailKit(endpoint.Security), cancellationToken);
        await AuthenticateAsync(client, settings, secret, cancellationToken);
    }

    private static async Task AuthenticateAsync(
        ImapClient client,
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken)
    {
        if (settings.Credential.Kind == Core.Domain.MailAuthenticationKind.OAuth2Bearer)
        {
            await client.AuthenticateAsync(new SaslMechanismOAuth2(settings.Credential.UserName, secret), cancellationToken);
        }
        else
        {
            await client.AuthenticateAsync(settings.Credential.UserName, secret, cancellationToken);
        }
    }

    private static UniqueId ParseUniqueId(string value)
    {
        if (UniqueId.TryParse(value, out var uniqueId))
        {
            return uniqueId;
        }

        throw new InvalidOperationException($"'{value}' is not a valid IMAP UID.");
    }

    private static SearchQuery ToMailKitSearchQuery(RemoteMessageSearchQuery query)
    {
        var result = SearchQuery.All;

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            var text = query.Text.Trim();
            result = result.And(
                SearchQuery.SubjectContains(text)
                    .Or(SearchQuery.BodyContains(text))
                    .Or(SearchQuery.FromContains(text))
                    .Or(SearchQuery.ToContains(text))
                    .Or(SearchQuery.CcContains(text)));
        }

        if (!string.IsNullOrWhiteSpace(query.From))
        {
            result = result.And(SearchQuery.FromContains(query.From.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(query.To))
        {
            var to = query.To.Trim();
            result = result.And(SearchQuery.ToContains(to).Or(SearchQuery.CcContains(to)));
        }

        if (query.After is not null)
        {
            result = result.And(SearchQuery.DeliveredAfter(query.After.Value.ToDateTime(TimeOnly.MinValue)));
        }

        if (query.Before is not null)
        {
            result = result.And(SearchQuery.DeliveredBefore(query.Before.Value.AddDays(1).ToDateTime(TimeOnly.MinValue)));
        }

        if (query.UnreadOnly)
        {
            result = result.And(SearchQuery.NotSeen);
        }

        if (query.FlaggedOnly)
        {
            result = result.And(SearchQuery.Flagged);
        }

        return result;
    }

    private static RemoteMailFolder ToRemoteFolder(IMailFolder folder, bool supportsIdle) =>
        new(
            Id: folder.FullName,
            DisplayName: folder.Name,
            ProviderPath: folder.FullName,
            Kind: FolderNormalizer.Normalize(folder.Name, folder.FullName),
            TotalCount: folder.Count,
            UnreadCount: folder.Unread,
            SupportsIdle: supportsIdle);

    private static RemoteMessageSummary ToRemoteSummary(IMessageSummary summary)
    {
        var envelope = summary.Envelope;
        var from = envelope?.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty;
        var to = envelope?.To.Mailboxes.Select(mailbox => mailbox.Address).ToArray() ?? [];
        var cc = envelope?.Cc.Mailboxes.Select(mailbox => mailbox.Address).ToArray() ?? [];
        var subject = envelope?.Subject ?? string.Empty;
        var date = MessageDate(summary);
        var hasAttachments = summary.Attachments.Any();

        return new RemoteMessageSummary(
            ProviderMessageId: summary.UniqueId.ToString(),
            ThreadId: envelope?.MessageId,
            From: from,
            To: to,
            Cc: cc,
            Subject: subject,
            BodyPreview: string.Empty,
            Date: date,
            IsRead: summary.Flags?.HasFlag(MessageFlags.Seen) == true,
            IsFlagged: summary.Flags?.HasFlag(MessageFlags.Flagged) == true,
            HasAttachments: hasAttachments);
    }

    private static DateTimeOffset MessageDate(IMessageSummary summary)
    {
        var date = summary.Date;
        if (date != DateTimeOffset.MinValue)
        {
            return date;
        }

        var internalDate = summary.InternalDate.GetValueOrDefault(DateTimeOffset.MinValue);
        return internalDate != DateTimeOffset.MinValue
            ? internalDate
            : DateTimeOffset.UtcNow;
    }

    private static RemoteMessage MimeMessageToRemote(
        MimeKit.MimeMessage message,
        RemoteMessageSummary? summary)
    {
        using var raw = new MemoryStream();
        message.WriteTo(raw);

        var attachments = message.Attachments
            .OfType<MimeKit.MimePart>()
            .Select(part =>
            {
                if (part.Content is null)
                {
                    return new RemoteAttachment(
                        part.FileName ?? "attachment",
                        part.ContentType.MimeType,
                        []);
                }

                using var memory = new MemoryStream();
                part.Content.DecodeTo(memory);
                return new RemoteAttachment(
                    part.FileName ?? "attachment",
                    part.ContentType.MimeType,
                    memory.ToArray());
            })
            .ToArray();

        var remoteSummary = summary ?? new RemoteMessageSummary(
            ProviderMessageId: message.MessageId ?? Guid.NewGuid().ToString("N"),
            ThreadId: message.InReplyTo,
            From: message.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty,
            To: message.To.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
            Cc: message.Cc.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
            Subject: message.Subject ?? string.Empty,
            BodyPreview: message.TextBody?.Split('\n').FirstOrDefault() ?? string.Empty,
            Date: message.Date == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : message.Date,
            IsRead: false,
            IsFlagged: false,
            HasAttachments: attachments.Length > 0);

        return new RemoteMessage(
            Summary: remoteSummary,
            PlainTextBody: message.TextBody ?? string.Empty,
            HtmlBody: message.HtmlBody,
            RawMime: raw.ToArray(),
            Parts: [],
            Attachments: attachments);
    }
}
