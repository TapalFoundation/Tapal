using System.Globalization;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static string BuildMessageAccessibilitySummary(
        MailMessage message,
        int threadMessageCount)
    {
        if (!message.HasUsableProjection)
            return $"Message from {message.Summary.From} titled {message.Summary.Subject}. Content and attachment availability need review.";
        var unread = message.Summary.IsRead ? "read" : "unread";
        var attachment = message.Attachments.Count == 0
            ? "no attachments"
            : $"{message.Attachments.Count} attachment(s)";
        var thread = threadMessageCount > 1
            ? $"{threadMessageCount} messages in this conversation"
            : "single message";
        return $"{unread} message from {message.Summary.From} titled {message.Summary.Subject}; {attachment}; {thread}.";
    }

    private static string BuildReaderSummaryPreview(MailMessage message, string displayBody)
    {
        if (!message.HasUsableProjection) return UnavailableMessageContentText;
        var source = string.IsNullOrWhiteSpace(displayBody)
            ? message.Summary.BodyPreview
            : displayBody;
        source = NormalizePreviewText(source);
        if (string.IsNullOrWhiteSpace(source))
        {
            return "No preview text is available for this message.";
        }

        var sentenceEnd = source.IndexOfAny(['.', '!', '?']);
        var preferredLength = sentenceEnd is >= 80 and <= 220
            ? sentenceEnd + 1
            : Math.Min(source.Length, 220);
        var preview = source[..preferredLength].Trim();
        return preview.Length < source.Length
            ? $"{preview.TrimEnd('.', '!', '?')}..."
            : preview;
    }

    private static string BuildReaderSummaryMetadata(
        MailMessage message,
        IReadOnlyList<MessageLabelViewModel> labels,
        int threadMessageCount)
    {
        var parts = new List<string>
        {
            message.Summary.IsRead ? "Read" : "Unread"
        };
        if (!message.HasUsableProjection) parts.Add("Content availability needs review");
        else if (message.Attachments.Count > 0)
        {
            parts.Add(CountPhrase(message.Attachments.Count, "attachment", "attachments"));
        }

        if (labels.Count > 0)
        {
            parts.Add($"Labels: {string.Join(", ", labels.Take(3).Select(label => label.Name))}");
        }

        if (threadMessageCount > 1)
        {
            parts.Add($"{threadMessageCount.ToString(CultureInfo.InvariantCulture)} messages in conversation");
        }

        return string.Join(" | ", parts);
    }

    private static string NormalizePreviewText(string value) =>
        string.Join(
            " ",
            value
                .ReplaceLineEndings(" ")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private async Task<IReadOnlyDictionary<string, string>> BuildMessageListSmartAddressLookupAsync(
        IReadOnlyCollection<MailMessageSummary> summaries,
        CancellationToken cancellationToken)
    {
        // The 2500 ms fallback is a presentation deadline, not the lifetime
        // of the actual local contact read. Register that read before it is
        // launched so page/VM close joins it even after raw names are shown.
        var registration = mailListSmartAddressReads.TryRegister(
            out var admissionClosed);
        if (registration is null)
        {
            if (admissionClosed)
                throw new OperationCanceledException(
                    "The mailbox source is closing its local reads.", cancellationToken);
            TraceMailLoad("smart address lookup capacity held; using raw addresses");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        Task<IReadOnlyDictionary<string, string>> lookupTask;
        CancellationTokenSource? readCancellation = null;
        try
        {
            // The page may retire at the 2500 ms fallback. Keep this linked
            // cancellation source alive with the real local read until it
            // settles, including during VM close.
            var ownedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                mailListSmartAddressReads.CloseToken);
            readCancellation = ownedCancellation;
            lookupTask = Task.Run(async () =>
            {
                using (registration)
                using (ownedCancellation)
                    return await BuildSmartAddressLookupAsync(
                            summaries, ownedCancellation.Token)
                        .ConfigureAwait(false);
            });
        }
        catch
        {
            readCancellation?.Dispose();
            registration.Dispose();
            throw;
        }
        // Observe every actual task immediately, including a cancellation
        // that wins the timeout branch before this wrapper can await it.
        _ = lookupTask.ContinueWith(
            static task => { _ = task.Exception; },
            TaskContinuationOptions.OnlyOnFaulted);
        var timeoutTask = Task.Delay(TimeSpan.FromMilliseconds(2500), cancellationToken);
        var completedTask = await Task.WhenAny(lookupTask, timeoutTask);
        if (completedTask == lookupTask)
        {
            return await lookupTask;
        }

        cancellationToken.ThrowIfCancellationRequested();
        TraceMailLoad("smart address lookup timed out; using raw addresses");
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyDictionary<string, string>> BuildSmartAddressLookupAsync(
        IEnumerable<MailMessageSummary> summaries,
        CancellationToken cancellationToken)
    {
        if (!UseSmartAddresses)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var addresses = summaries
            .SelectMany(SummaryAddresses)
            .Select(SenderPreferenceService.NormalizeEmail)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToArray();
        var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (addresses.Length == 0)
        {
            return lookup;
        }

        if (addresses.Length > 1)
        {
            var requested = new HashSet<string>(addresses, StringComparer.OrdinalIgnoreCase);
            TraceMailLoad($"smart address bulk contact query start; addresses={addresses.Length}");
            var bulkContacts = await localStore.ListContactsAsync(
                new ContactQuery(string.Empty, 500),
                new PageRequest(0, 500),
                cancellationToken);
            TraceMailLoad($"smart address bulk contact query complete; contacts={bulkContacts.Items.Count}; hasMore={bulkContacts.HasMore}");
            foreach (var contact in bulkContacts.Items)
            {
                var displayName = contact.DisplayName.Trim();
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    continue;
                }

                foreach (var email in contact.EmailAddresses)
                {
                    var normalized = SenderPreferenceService.NormalizeEmail(email);
                    if (string.IsNullOrWhiteSpace(normalized) ||
                        !requested.Contains(normalized) ||
                        lookup.ContainsKey(normalized) ||
                        string.Equals(displayName, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    lookup[normalized] = displayName;
                }
            }

            if (!bulkContacts.HasMore || lookup.Count == addresses.Length)
            {
                return lookup;
            }
        }

        for (var index = 0; index < addresses.Length; index++)
        {
            var address = addresses[index];
            if (lookup.ContainsKey(address))
            {
                continue;
            }

            TraceMailLoad($"smart address contact query start; index={index + 1}; total={addresses.Length}");
            var contacts = await localStore.ListContactsAsync(
                new ContactQuery(address, 1),
                new PageRequest(0, 1),
                cancellationToken);
            TraceMailLoad($"smart address contact query complete; index={index + 1}; total={addresses.Length}");
            var contact = contacts.Items.FirstOrDefault(candidate =>
                candidate.EmailAddresses.Any(email =>
                    string.Equals(
                        SenderPreferenceService.NormalizeEmail(email),
                        address,
                        StringComparison.OrdinalIgnoreCase)));
            var displayName = contact?.DisplayName.Trim();
            if (!string.IsNullOrWhiteSpace(displayName) &&
                !string.Equals(displayName, address, StringComparison.OrdinalIgnoreCase))
            {
                lookup[address] = displayName;
            }
        }

        return lookup;
    }

    private static IEnumerable<string> SummaryAddresses(MailMessageSummary summary)
    {
        yield return summary.From;
        foreach (var address in summary.To)
        {
            yield return address;
        }

        foreach (var address in summary.Cc)
        {
            yield return address;
        }
    }

    private static string FormatSmartAddress(
        string address,
        IReadOnlyDictionary<string, string> lookup)
    {
        var normalized = SenderPreferenceService.NormalizeEmail(address);
        return !string.IsNullOrWhiteSpace(normalized) && lookup.TryGetValue(normalized, out var displayName)
            ? displayName
            : address.Trim();
    }

    private static string FormatSmartAddressDetail(
        string address,
        IReadOnlyDictionary<string, string> lookup)
    {
        var normalized = SenderPreferenceService.NormalizeEmail(address);
        if (!string.IsNullOrWhiteSpace(normalized) && lookup.TryGetValue(normalized, out var displayName))
        {
            return $"{displayName} <{normalized}>";
        }

        return address.Trim();
    }

    private static string FormatSmartAddressList(
        IReadOnlyList<string> addresses,
        IReadOnlyDictionary<string, string> lookup) =>
        string.Join(", ", addresses.Select(address => FormatSmartAddressDetail(address, lookup)));

    private async Task RefreshSelectedMessageSmartAddressDisplayAsync(CancellationToken cancellationToken)
    {
        if (mailContentActorHandoffUnavailable) return;
        if (mailContentSmartAddressFlights is not null)
        {
            await RefreshSelectedMessageSmartAddressDisplayOwnedAsync(cancellationToken);
            return;
        }
        await RefreshSelectedMessageSmartAddressDisplayUnboundAsync(cancellationToken);
    }

    private async Task RefreshSelectedMessageSmartAddressDisplayUnboundAsync(
        CancellationToken cancellationToken)
    {
        var selected = SelectedMessage?.Summary;
        var detail = SelectedMessageDetail;
        var readerGeneration = mailWorkspaceSession.ReaderGeneration;
        var rowIntent = selectedMessageSetterRevision;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var detailIntent = selectedMessageDetailSetterRevision;
        if (disposed || cancellationToken.IsCancellationRequested || selected is null ||
            string.IsNullOrWhiteSpace(selected.LocalIncarnationToken) ||
            string.IsNullOrWhiteSpace(detail.AccountId) ||
            string.IsNullOrWhiteSpace(detail.LocalIncarnationToken) ||
            !string.Equals(detail.AccountId, selected.AccountId, StringComparison.Ordinal) ||
            !string.Equals(detail.MessageId, selected.Id, StringComparison.Ordinal) ||
            !string.Equals(detail.LocalIncarnationToken, selected.LocalIncarnationToken,
                StringComparison.Ordinal))
        {
            return;
        }

        var smartAddressLookup = await BuildSmartAddressLookupAsync([selected], cancellationToken);
        if (disposed || cancellationToken.IsCancellationRequested ||
            readerGeneration != mailWorkspaceSession.ReaderGeneration ||
            rowIntent != selectedMessageSetterRevision ||
            accountIntent != selectedAccountSelectionIntentRevision ||
            detailIntent != selectedMessageDetailSetterRevision ||
            !ReferenceEquals(SelectedMessageDetail, detail) ||
            !string.Equals(SelectedMessage?.AccountId, selected.AccountId, StringComparison.Ordinal) ||
            !string.Equals(SelectedMessage?.Id, selected.Id, StringComparison.Ordinal) ||
            !string.Equals(SelectedMessage?.Summary.LocalIncarnationToken,
                selected.LocalIncarnationToken, StringComparison.Ordinal))
        {
            return;
        }

        var originalStorageRevision = selectedMessageDetailStorageRevision;
        var candidate = BuildSmartAddressDetail(detail, smartAddressLookup);
        SelectedMessageDetailStoreAdmission storeAdmission = default;
        bool OwnsTransition() => !disposed && !cancellationToken.IsCancellationRequested &&
            readerGeneration == mailWorkspaceSession.ReaderGeneration &&
            rowIntent == selectedMessageSetterRevision && accountIntent == selectedAccountSelectionIntentRevision &&
            (ReferenceEquals(selectedMessageDetail, detail) &&
                selectedMessageDetailStorageRevision == originalStorageRevision &&
                selectedMessageDetailSetterRevision ==
                    (storeAdmission.SetterRevision == 0 ? detailIntent : storeAdmission.SetterRevision) &&
                (storeAdmission.SetterRevision == 0 || storeAdmission.SetterRevision == detailIntent + 1) ||
             ReferenceEquals(selectedMessageDetail, candidate) &&
                selectedMessageDetailStorageRevision == originalStorageRevision + 1 &&
                storeAdmission.SetterRevision == detailIntent + 1 &&
                selectedMessageDetailSetterRevision == storeAdmission.SetterRevision);
        if (TryStoreSelectedMessageDetail(candidate, OwnsTransition, advancePresentation: null,
                takeRejectedResources: false, out storeAdmission) !=
            SelectedMessageDetailStoreResult.CommittedCurrent || !OwnsTransition()) return;
        if (Volatile.Read(ref verifiedMailReaderReceipt) is { } priorReader &&
            ReferenceEquals(priorReader.Completion.VerifiedDetail, detail) &&
            priorReader.DetailStorageRevision == originalStorageRevision)
        {
            bool OwnsSuccessor() => OwnsTransition() &&
                ReferenceEquals(selectedMessageDetail, candidate) &&
                selectedMessageDetailStorageRevision == originalStorageRevision + 1;
            _ = TryAdoptVerifiedMailReaderDetailSuccessor(detail, candidate,
                originalStorageRevision, OwnsSuccessor);
        }
    }

    private static MessageDetailViewModel BuildSmartAddressDetail(
        MessageDetailViewModel detail,
        IReadOnlyDictionary<string, string> smartAddressLookup) =>
        new MessageDetailViewModel(
            messageId: detail.MessageId,
            subject: detail.Subject,
            from: detail.From,
            fromDisplay: FormatSmartAddress(detail.From, smartAddressLookup),
            to: detail.To,
            toDisplay: FormatSmartAddressList(SplitAddresses(detail.To), smartAddressLookup),
            cc: detail.Cc,
            ccDisplay: FormatSmartAddressList(SplitAddresses(detail.Cc), smartAddressLookup),
            dateLabel: detail.DateLabel,
            plainTextBody: detail.PlainTextBody,
            safeHtmlText: detail.SafeHtmlText,
            displayBody: detail.DisplayBody,
            summaryPreview: detail.SummaryPreview,
            summaryMetadata: detail.SummaryMetadata,
            printableText: detail.PrintableText,
            messageHeaders: detail.MessageHeaders,
            rawSource: detail.RawSource,
            accessibilitySummary: detail.AccessibilitySummary,
            links: detail.Links,
            remoteImages: detail.RemoteImages,
            attachments: detail.Attachments,
            threadMessages: detail.ThreadMessages,
            labels: detail.Labels,
            contentObservation: detail.ContentObservation,
            hasUsableProjection: detail.HasUsableProjection,
            htmlDisplayLimited: detail.HtmlDisplayLimited,
            interactiveContentLimited: detail.InteractiveContentLimited)
        {
            AccountId = detail.AccountId,
            LocalIncarnationToken = detail.LocalIncarnationToken,
            RecordedImportance = detail.RecordedImportance,
            RemoteContentWitness = detail.RemoteContentWitness,
            RemoteContentLineage = detail.RemoteContentLineage,
            RawMimeStatus = detail.RawMimeStatus,
            RawPointerWitness = detail.RawPointerWitness,
            SelectedOriginalContentWitness = detail.SelectedOriginalContentWitness,
            SelectedOriginalAccountIncarnationId = detail.SelectedOriginalAccountIncarnationId,
            LocalArchiveSource = detail.LocalArchiveSource
        };

}
