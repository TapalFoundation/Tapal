using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Mapping;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed partial class MailKitImapGateway : IImapGateway, IImapUidPageGateway, IImapOperationReconciliationGateway, IImapOperationStateGateway, IImapTrashMoveGateway
{
    internal X509Certificate2? TrustedLoopbackServerCertificateForTests { get; init; }

    private ImapClient CreateImapClient(MailServerEndpoint endpoint, IProtocolLogger? logger = null)
    {
        var client = logger is null ? new ImapClient() : new ImapClient(logger);
        if (TrustedLoopbackServerCertificateForTests is { } trustedCert && IsLoopbackHost(endpoint.Host))
        {
            client.CheckCertificateRevocation = false;
            var expectedSha256 = trustedCert.GetCertHash(HashAlgorithmName.SHA256);
            client.ServerCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
                certificate is not null &&
                (sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
                CryptographicOperations.FixedTimeEquals(
                    certificate.GetCertHash(HashAlgorithmName.SHA256),
                    expectedSha256);
        }

        return client;
    }

    internal static ImapBoundedParserAdmissionGuard CreateBoundedParserGuard() => new();

    internal static void AdmitBoundedFolderPath(string? folderProviderPath)
    {
        var guard = new ImapBoundedParserAdmissionGuard();
        var decision = guard.TryAdmitFolderName(folderProviderPath);
        if (!decision.IsAdmitted)
        {
            throw new InvalidDataException(
                decision.RefusalReason ?? "IMAP folder path exceeds bounded parser admission rules.");
        }
    }

    private static bool IsLoopbackHost(string? host) =>
        string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
        string.Equals(host, "::1", StringComparison.Ordinal) ||
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
    public async Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken)
    {
        if (settings.Imap is null)
        {
            return [];
        }

        // Product descriptor/work bounds, not a streaming limit on MailKit's LIST parser.
        const int maximumPersonalNamespaces = 64;
        const int maximumListedFolders = 4096;
        const int maximumPathCharacters = 4096;
        const int maximumNameCharacters = 1024;
        const int maximumDescriptorTextBytes = 4 * 1024 * 1024;
        cancellationToken.ThrowIfCancellationRequested();
        using var client = CreateImapClient(settings.Imap);
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);

        if (client.PersonalNamespaces.Count > maximumPersonalNamespaces)
            throw new InvalidDataException("The IMAP personal namespace list exceeds the supported discovery limit.");
        var personalNamespaces = client.PersonalNamespaces.ToArray();
        var folders = new List<RemoteMailFolder>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var supportsIdle = client.Capabilities.HasFlag(ImapCapabilities.Idle);
        var listedCount = 0;
        var descriptorTextBytes = 0;
        foreach (var personal in personalNamespaces)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (personal.Path.Length > maximumPathCharacters)
                throw new InvalidDataException("An IMAP personal namespace path exceeds the supported discovery limit.");
            // The selected MailKit wildcard API includes nested descendants. Request
            // status only after filtering containers that the sync caller cannot open.
            var listed = await client.GetFoldersAsync(personal, StatusItems.None, false, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (listed.Count > maximumListedFolders - listedCount)
                throw new InvalidDataException("The IMAP folder list exceeds the supported discovery limit.");
            listedCount += listed.Count; // Includes containers and duplicates; no unbounded extra walk.
            foreach (var folder in listed)
            {
                if (await CaptureSelectableFolderAsync(folder) is { } captured)
                    folders.Add(captured);
            }
        }

        // Preserve the actual Inbox when no personal namespace includes its exact path.
        // A lexical nested name cannot replace the client's original Inbox route.
        if (client.Inbox is { } inbox && !seenPaths.Contains(inbox.FullName))
        {
            if (!inbox.CanOpen)
                throw new InvalidDataException("The original IMAP Inbox is unavailable for folder discovery.");
            if (folders.Count == maximumListedFolders)
                throw new InvalidDataException("The IMAP Inbox would exceed the supported discovery limit.");
            if (await CaptureSelectableFolderAsync(inbox) is { } captured)
                folders.Insert(0, captured);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var result = Array.AsReadOnly(folders.ToArray());
        await client.DisconnectAsync(true, cancellationToken);
        return result; // The original using also disposes before the encompassing Task returns.

        async Task<RemoteMailFolder?> CaptureSelectableFolderAsync(IMailFolder folder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!folder.CanOpen) return null; // NoSelect/NonExistent containers still had their descendants listed.
            var path = folder.FullName;
            var name = folder.Name;
            if (string.IsNullOrEmpty(path) || path.Length > maximumPathCharacters || name.Length > maximumNameCharacters)
                throw new InvalidDataException("An IMAP folder descriptor exceeds the supported discovery limit.");
            if (!seenPaths.Add(path)) return null; // Keep the first immutable descriptor for the same exact route.
            var textBytes = checked(System.Text.Encoding.UTF8.GetByteCount(path) + System.Text.Encoding.UTF8.GetByteCount(name));
            if (textBytes > maximumDescriptorTextBytes - descriptorTextBytes)
                throw new InvalidDataException("The IMAP folder descriptor text exceeds the supported discovery limit.");
            descriptorTextBytes += textBytes;
            await folder.StatusAsync(StatusItems.Count | StatusItems.Unread, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!folder.CanOpen || path != folder.FullName || name != folder.Name)
                throw new InvalidDataException("An IMAP folder changed during its original status read.");
            return ToRemoteFolder(folder, supportsIdle);
        }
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

        AdmitBoundedFolderPath(folder.ProviderPath);
        using var client = CreateImapClient(settings.Imap);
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

        var uidValidity = mailFolder.UidValidity;
        await client.DisconnectAsync(true, cancellationToken);
        return summaries
            .OrderByDescending(MessageDate)
            .Select(summary => ToRemoteSummary(summary, uidValidity))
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
        ArgumentNullException.ThrowIfNull(query);
        if (limit is < 1 or > Tapal.Data.Store.ProviderSummaryIngestResult.MaximumBatchSize)
            throw new ArgumentOutOfRangeException(nameof(limit), "The IMAP search limit must be between 1 and 100,000.");
        if (settings.Imap is null)
        {
            return [];
        }

        AdmitBoundedFolderPath(folder.ProviderPath);
        using var client = CreateImapClient(settings.Imap);
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var mailFolder = await client.GetFolderAsync(folder.ProviderPath, cancellationToken);
        await mailFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        const int pageSize = 256;
        var count = mailFolder.Count;
        var uidValidity = mailFolder.UidValidity;
        var uidNext = mailFolder.UidNext;
        if (count < 0 || uidValidity == 0 || uidNext is not { IsValid: true })
            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");

        var changed = false;
        var pageStart = -1;
        var pageEnd = -1;
        void FolderChanged(object? sender, EventArgs args) => changed = true;
        void GuardFetchedSummary(object? sender, MessageSummaryFetchedEventArgs args)
        {
            // MailKit may include unsolicited FETCH summaries. Stop while parsing,
            // allowing at most this sequence page plus one rejected summary.
            if (args.Message.Index < pageStart || args.Message.Index > pageEnd)
                throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
        }
        void RequireUnchanged()
        {
            if (changed || mailFolder.Count != count || mailFolder.UidValidity != uidValidity || mailFolder.UidNext != uidNext)
                throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
        }

        var selected = new PriorityQueue<(RemoteMessageSummary Summary, int Index), (DateTimeOffset Date, int ReverseIndex)>();
        var serverQuery = ToMailKitSearchQuery(query);
        mailFolder.CountChanged += FolderChanged;
        mailFolder.UidValidityChanged += FolderChanged;
        mailFolder.UidNextChanged += FolderChanged;
        mailFolder.MessageExpunged += FolderChanged;
        mailFolder.MessagesVanished += FolderChanged;
        mailFolder.MessageSummaryFetched += GuardFetchedSummary;
        try
        {
            uint previousUid = 0;
            for (var start = 0; start < count;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireUnchanged();
                pageStart = start;
                pageEnd = start + Math.Min(pageSize, count - start) - 1;
                var page = await mailFolder.FetchAsync(pageStart, pageEnd, MessageSummaryItems.UniqueId, cancellationToken);
                RequireUnchanged();
                var pageCount = pageEnd - pageStart + 1;
                if (page.Count != pageCount)
                    throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");

                var pageUids = new UniqueId[pageCount];
                var indexes = new Dictionary<UniqueId, int>(pageCount);
                foreach (var summary in page)
                {
                    var offset = summary.Index - pageStart;
                    if (offset < 0 || offset >= pageCount || !summary.UniqueId.IsValid ||
                        summary.UniqueId.Id >= uidNext.Value.Id || pageUids[offset].IsValid ||
                        !indexes.TryAdd(summary.UniqueId, summary.Index))
                        throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                    pageUids[offset] = summary.UniqueId;
                }
                foreach (var uid in pageUids)
                {
                    if (!uid.IsValid || uid.Id <= previousUid)
                        throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                    previousUid = uid.Id;
                }

                // Search actual UIDs in a bounded sequence page, not numeric UID
                // ranges: sparse/deleted UID space does not cause empty scans.
                var matches = await mailFolder.SearchAsync(pageUids, serverQuery, cancellationToken);
                RequireUnchanged();
                if (matches.Count > pageCount)
                    throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                var wanted = new HashSet<UniqueId>();
                foreach (var uid in matches)
                {
                    if (!indexes.ContainsKey(uid) || !wanted.Add(uid))
                        throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                }
                if (wanted.Count > 0)
                {
                    var summaries = await mailFolder.FetchAsync(matches,
                        MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags |
                        MessageSummaryItems.BodyStructure | MessageSummaryItems.InternalDate, cancellationToken);
                    RequireUnchanged();
                    if (summaries.Count > pageCount)
                        throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                    var received = new HashSet<UniqueId>();
                    foreach (var summary in summaries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!summary.UniqueId.IsValid || !indexes.TryGetValue(summary.UniqueId, out var index) || index != summary.Index)
                            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                        if (!wanted.Contains(summary.UniqueId)) continue;
                        if (!received.Add(summary.UniqueId))
                            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                        const MessageSummaryItems required = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
                            MessageSummaryItems.Flags | MessageSummaryItems.BodyStructure | MessageSummaryItems.InternalDate;
                        if ((summary.Fields & required) != required)
                            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                        var mapped = ToRemoteSummary(summary, uidValidity);
                        if (query.HasAttachments && !mapped.HasAttachments) continue;
                        var item = (mapped, index);
                        var priority = (mapped.Date, -index);
                        if (selected.Count < limit) selected.Enqueue(item, priority);
                        else selected.EnqueueDequeue(item, priority);
                    }
                    if (received.Count != wanted.Count)
                        throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                }
                start = pageEnd + 1;
            }

            // STATUS is not valid on an open MailKit folder. Verify unchanged while
            // still open, unsubscribe from live open-folder events before closing
            // (CloseAsync resets MailKit's local folder counters and StatusAsync
            // repopulates them), then re-verify epoch, UIDNEXT, and message count.
            RequireUnchanged();
            mailFolder.CountChanged -= FolderChanged;
            mailFolder.UidValidityChanged -= FolderChanged;
            mailFolder.UidNextChanged -= FolderChanged;
            mailFolder.MessageExpunged -= FolderChanged;
            mailFolder.MessagesVanished -= FolderChanged;
            mailFolder.MessageSummaryFetched -= GuardFetchedSummary;
            await mailFolder.CloseAsync(false, cancellationToken);
            await mailFolder.StatusAsync(StatusItems.Count | StatusItems.UidValidity | StatusItems.UidNext, cancellationToken);
            if (mailFolder.Count != count || mailFolder.UidValidity != uidValidity || mailFolder.UidNext != uidNext)
                throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
        }
        finally
        {
            mailFolder.CountChanged -= FolderChanged;
            mailFolder.UidValidityChanged -= FolderChanged;
            mailFolder.UidNextChanged -= FolderChanged;
            mailFolder.MessageExpunged -= FolderChanged;
            mailFolder.MessagesVanished -= FolderChanged;
            mailFolder.MessageSummaryFetched -= GuardFetchedSummary;
        }
        await client.DisconnectAsync(true, cancellationToken);
        return selected.UnorderedItems
            .OrderByDescending(item => item.Element.Summary.Date)
            .ThenBy(item => item.Element.Index)
            .Select(item => item.Element.Summary)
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

        byte[]? rawBytes = null;
        IReadOnlyList<RemoteAttachment>? attachments = null;
        try
        {
            RemoteMessage remote;
            AdmitBoundedFolderPath(folder.ProviderPath);
            using (var client = CreateImapClient(settings.Imap))
            {
                await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
                var mailFolder = await client.GetFolderAsync(folder.ProviderPath, cancellationToken);
                await mailFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

                if (!UniqueId.TryParse(providerMessageId, out var uniqueId) || !uniqueId.IsValid)
                {
                    await client.DisconnectAsync(true, cancellationToken);
                    return null;
                }

                var uidValidity = mailFolder.UidValidity;
                if (uidValidity == 0)
                    throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                var summaries = await mailFolder.FetchAsync([uniqueId], MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.BodyStructure | MessageSummaryItems.InternalDate, cancellationToken);
                IMessageSummary? matching = null;
                foreach (var candidate in summaries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (candidate.UniqueId != uniqueId) continue;
                    if (matching is not null)
                        throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                    matching = candidate;
                }
                if (mailFolder.UidValidity != uidValidity)
                    throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
                if (matching is null)
                {
                    await client.DisconnectAsync(true, cancellationToken);
                    return null;
                }

                await using (var source = await mailFolder.GetStreamAsync(uniqueId, cancellationToken))
                    rawBytes = await MailKitRawMessageCapture.ReadAsync(source,
                        MailKitRawMessageCapture.MaximumMessageBytes, cancellationToken);
                if (mailFolder.UidValidity != uidValidity)
                    throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");

                using (var input = new MemoryStream(rawBytes, writable: false))
                using (var message = await MimeKit.MimeMessage.LoadAsync(input, cancellationToken))
                {
                    attachments = await MailKitRawMessageCapture.ReadAttachmentsAsync(message,
                        ProviderContentPayloadLimits.MaximumAttachments,
                        ProviderContentPayloadLimits.MaximumAggregateAttachmentBytes, cancellationToken);
                    remote = new RemoteMessage(ToRemoteSummary(matching, uidValidity),
                        message.TextBody ?? string.Empty, message.HtmlBody, rawBytes, [], attachments);
                }
                await client.DisconnectAsync(true, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return remote;
        }
        catch
        {
            if (rawBytes is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(rawBytes);
            MailKitRawMessageCapture.ClearAttachments(attachments);
            throw;
        }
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

        using var captured = OutboundMimeRequestCapture.Capture(draft, cancellationToken);
        using var client = CreateImapClient(settings.Imap);
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var drafts = await client.GetFolderAsync(draftsFolderProviderPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var message = MimeKitMessageMapper.ToMimeMessage(captured.Request);
        await drafts.AppendAsync(message, MessageFlags.Draft, cancellationToken);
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

        using var client = CreateImapClient(settings.Imap);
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

    public Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        ProviderOperationFallbackCriteria criteria,
        MessageOperationKind kind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The previous fallback fingerprints MimeKit's parsed-and-reserialized
        // message, whereas the bounded IMAP capability captures its raw stream.
        // Substituting that stream would silently change exact-match meaning.
        // Hold review-required operations until a canonicalization contract
        // and a pre-parse size limit can be established for this provider.
        return Task.FromResult(new ProviderOperationFallbackMatchResult(0, SearchComplete: false));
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

        AdmitBoundedFolderPath(message.FolderProviderPath);
        var requiredReadLimit = Tapal.Data.Store.OperationReplayCompletionFlight.TakeRequiredSubscriptionReadResponseLimit(
            MailProviderKind.ImapSmtp, message.ProviderMessageId, message);
        using var client = requiredReadLimit is { } limit
            ? CreateImapClient(settings.Imap, new RequiredReadProtocolPreflight(limit))
            : CreateImapClient(settings.Imap);
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var source = await client.GetFolderAsync(message.FolderProviderPath, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        ValidateUidValidity(source, message);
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
            IsDeleted: flags.HasFlag(MessageFlags.Deleted))
        {
            HasPositiveReadObservation = requiredReadLimit is not null && summaries.Count == 1 &&
                summary.UniqueId == ParseUniqueId(message.ProviderMessageId) &&
                summary.Flags is not null && flags.HasFlag(MessageFlags.Seen)
        };
    }

    // Negative preflight only for the actual owned Read prerequisite. It does
    // not parse or grant IMAP state, retain wire/URI/authentication content, or
    // change any normal unscoped gateway call. Literal LIST/folder responses or
    // unrelated parenthesized text may conservatively hold this purpose.
    private sealed class RequiredReadProtocolPreflight(int maximumWireBytes) : IProtocolLogger
    {
        private readonly object gate = new();
        private int wireBytes, openings;
        private bool failed;
        public IAuthenticationSecretDetector? AuthenticationSecretDetector { get => null; set { } }
        public void LogConnect(Uri uri) { }
        public void Dispose() { } // Owns no content, file, logger sink or native resource.
        public void LogClient(byte[] buffer, int offset, int count) => Observe(buffer, offset, count, server: false);
        public void LogServer(byte[] buffer, int offset, int count) => Observe(buffer, offset, count, server: true);
        private void Observe(byte[] buffer, int offset, int count, bool server)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (offset < 0 || count < 0 || offset > buffer.Length - count)
                throw new ArgumentOutOfRangeException(nameof(count));
            lock (gate)
            {
                if (failed || maximumWireBytes != MailSubscriptionCurrentActionsFormat.MaximumRequiredReadVerificationResponseBytes ||
                    count > maximumWireBytes - wireBytes)
                { failed = true; throw Held(); }
                wireBytes += count;
                if (!server) return;
                foreach (var value in buffer.AsSpan(offset, count))
                {
                    // Reject at the brace, BEFORE MailKit can derive/rent any
                    // advertised literal length, including literal8/non-sync
                    // and its lenient malformed/fragmented header variants.
                    if (value == (byte)'{') { failed = true; throw Held(); }
                    // TOTAL openings, deliberately not quote-aware depth. No
                    // closing byte can hide a recursive BODYSTRUCTURE prefix.
                    if (value == (byte)'(' && ++openings > 64)
                    { failed = true; throw Held(); }
                }
            }
        }
        private static IOException Held() => new("The required Read response exceeds its bounded protocol scope.");
    }

    public Task<RemoteMessageMoveResult> MoveMessageAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        CancellationToken cancellationToken) =>
        MoveMessageCoreAsync(settings, secret, message, destinationFolderProviderPath,
            requireTrash: false, cancellationToken: cancellationToken);

    public Task<RemoteMessageMoveResult> MoveMessageToTrashAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        CancellationToken cancellationToken) =>
        MoveMessageCoreAsync(settings, secret, message, destinationFolderProviderPath,
            requireTrash: true, cancellationToken: cancellationToken);

    private async Task<RemoteMessageMoveResult> MoveMessageCoreAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        bool requireTrash,
        CancellationToken cancellationToken)
    {
        using var client = settings.Imap is { } endpoint
            ? CreateImapClient(endpoint)
            : throw new ImapMoveNotStartedException(new InvalidOperationException("IMAP endpoint is not configured."));
        IMailFolder source;
        IMailFolder destination;
        UniqueId uniqueId;
        uint sourceUidValidity;
        try
        {
            await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
            if (!client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
            {
                throw new NotSupportedException(
                    "Moving messages requires IMAP UIDPLUS so Tapal can preserve the destination identity.");
            }
            source = await client.GetFolderAsync(message.FolderProviderPath, cancellationToken);
            await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            ValidateUidValidity(source, message);
            uniqueId = ParseUniqueId(message.ProviderMessageId);
            await EnsureMessageExistsAsync(source, uniqueId, cancellationToken);
            sourceUidValidity = source.UidValidity;
            // Resolve the destination after source preflight, on the connection
            // that will submit MOVE, to narrow the lookup-to-MOVE interval.
            try
            {
                destination = await client.GetFolderAsync(destinationFolderProviderPath, cancellationToken);
            }
            catch (FolderNotFoundException exception)
            {
                throw new ProviderDestinationNotFoundException("imap-smtp", "The mail server", exception);
            }
            if (requireTrash &&
                (ClassifyFolder(destination) != WellKnownFolder.Trash ||
                 !string.Equals(destination.FullName, destinationFolderProviderPath,
                     StringComparison.Ordinal)))
                throw new ProviderDestinationNotFoundException("imap-smtp", "The mail server");
        }
        catch (Exception exception)
        {
            throw new ImapMoveNotStartedException(exception);
        }

        // Everything from this invocation onward may have changed the server, including
        // a COPY that succeeds before its STORE/EXPUNGE fallback fails. Never wrap it.
        var destinationUid = await source.MoveToAsync(uniqueId, destination, cancellationToken);
        var destinationValidity = destinationUid is { Validity: > 0 } mapped ? mapped.Validity : (uint?)null;
        var location = destinationUid is { IsValid: true } uid && destinationValidity is not null
            ? new RemoteMessageLocation(destination.FullName, uid.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), destinationValidity)
            : null;
        var result = new RemoteMessageMoveResult(location, sourceUidValidity, destinationValidity);

        // MOVE is already acknowledged. A failed LOGOUT must not discard COPYUID
        // and turn the completed mutation into an apparently retryable operation.
        try
        {
            await client.DisconnectAsync(true, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or ProtocolException or CommandException or OperationCanceledException)
        {
        }

        return result;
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

        AdmitBoundedFolderPath(message.FolderProviderPath);
        using var client = CreateImapClient(settings.Imap);
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        if (permanent && !client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
        {
            throw new NotSupportedException(
                "Permanent deletion requires IMAP UIDPLUS so Tapal can remove only the selected message.");
        }

        var source = await client.GetFolderAsync(message.FolderProviderPath, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        ValidateUidValidity(source, message);
        var uniqueId = ParseUniqueId(message.ProviderMessageId);
        await EnsureMessageExistsAsync(source, uniqueId, cancellationToken);
        await source.AddFlagsAsync(uniqueId, MessageFlags.Deleted, true, cancellationToken);
        if (permanent)
        {
            await source.ExpungeAsync([uniqueId], cancellationToken);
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

        AdmitBoundedFolderPath(message.FolderProviderPath);
        using var client = CreateImapClient(settings.Imap);
        await ConnectAndAuthenticateAsync(client, settings, secret, cancellationToken);
        var source = await client.GetFolderAsync(message.FolderProviderPath, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        ValidateUidValidity(source, message);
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

    private static void ValidateUidValidity(IMailFolder folder, RemoteMessageLocation message)
    {
        if (message.UidValidity is { } expected && expected != folder.UidValidity)
        {
            throw new ProviderMessageIdentityChangedException("imap-smtp", "The mail server");
        }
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
        MailKitSecurityMapper.RequireSecureConnection(client.IsSecure, client.IsEncrypted);
        await AuthenticateAsync(client, settings, secret, cancellationToken);
    }

    private static async Task AuthenticateAsync(
        ImapClient client,
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken)
    {
        MailKitSecurityMapper.RequireSecureConnection(client.IsSecure, client.IsEncrypted);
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
            Kind: ClassifyFolder(folder),
            TotalCount: folder.Count,
            UnreadCount: folder.Unread,
            SupportsIdle: supportsIdle);

    private static WellKnownFolder ClassifyFolder(IMailFolder folder)
    {
        var attributes = folder.Attributes;
        const FolderAttributes conflictingTrashRoles =
            FolderAttributes.Inbox | FolderAttributes.Sent | FolderAttributes.Drafts |
            FolderAttributes.Junk | FolderAttributes.Archive | FolderAttributes.All |
            FolderAttributes.Flagged | FolderAttributes.Important |
            FolderAttributes.NoSelect | FolderAttributes.NonExistent;
        if (attributes.HasFlag(FolderAttributes.Trash) &&
            (attributes & conflictingTrashRoles) == 0)
        {
            return WellKnownFolder.Trash;
        }

        if (attributes.HasFlag(FolderAttributes.Sent)) return WellKnownFolder.Sent;
        if (attributes.HasFlag(FolderAttributes.Drafts)) return WellKnownFolder.Drafts;
        if (attributes.HasFlag(FolderAttributes.Junk)) return WellKnownFolder.Junk;
        if (attributes.HasFlag(FolderAttributes.Archive)) return WellKnownFolder.Archive;
        if (attributes.HasFlag(FolderAttributes.All)) return WellKnownFolder.AllMail;
        if (attributes.HasFlag(FolderAttributes.Inbox)) return WellKnownFolder.Inbox;

        // A lexical name is useful for presentation, but it cannot authorize
        // a destructive Delete destination without the server's Trash flag.
        var inferred = FolderNormalizer.Normalize(folder.Name, folder.FullName);
        return inferred == WellKnownFolder.Trash ? WellKnownFolder.Custom : inferred;
    }

    private static RemoteMessageSummary ToRemoteSummary(IMessageSummary summary, uint uidValidity)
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
            HasAttachments: hasAttachments,
            UidValidity: uidValidity == 0 ? null : uidValidity);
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

}
