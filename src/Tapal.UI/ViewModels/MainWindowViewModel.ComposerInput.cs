using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private async void OnComposerPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        var originalContinuation = Composer.NotificationContinuation;
        bool Owns() => !disposed && originalContinuation?.Invoke() != false;
        if (!Owns()) return;
        composerPublicationSession.NoteContentChanged();
        if (forwardComposerMutationExpectation?.MatchesProperty(Composer, args.PropertyName) != true)
        {
            Interlocked.Increment(ref forwardPreparationVersion);
            Interlocked.Increment(ref forwardUnownedComposerChangeVersion);
        }
        if (args.PropertyName == nameof(ComposeDraftViewModel.Body) &&
            !string.IsNullOrWhiteSpace(composerInsertedSignature) &&
            !Composer.Body.EndsWith(composerInsertedSignature, StringComparison.Ordinal))
        {
            composerInsertedSignature = null;
        }

        if (!InvalidateComposerSendReview(Owns)) return;
        NotifyComposerReadinessChanged(Owns);
        if (!Owns()) return;
        var recoveryJoin = composerRefreshRecoveryJoin;
        var recoveryContinuation = recoveryJoin is null ? null : originalContinuation;
        var recovery = recoveryContinuation is not null && recoveryJoin is not null
            ? StartJoinedMailRefreshComposerRecovery(recoveryContinuation, recoveryJoin)
            : PersistComposerRecoveryAsync(CancellationToken.None);
        try { await recovery; }
        catch (Exception error) when (recoveryContinuation is not null && error is not OutOfMemoryException)
        {
            // The Refresh owner joins the actual save and observes its first failure.
            Debug.WriteLine($"Refresh composer recovery held: {error.GetType().Name}");
        }
        if (!Owns()) return;

        // The exact Reply owner has already captured its recipient and is
        // suppressing intermediate draft autosaves. A separate suggestion
        // lookup for a half-prepared To value would outlive that owner.
        if (args.PropertyName != nameof(ComposeDraftViewModel.To) ||
            Volatile.Read(ref replyPreparationMutationDepth) != 0)
        {
            return;
        }

        try
        {
            await RefreshRecipientSuggestionsAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Debug.WriteLine($"Recipient suggestions failed: {exception.GetType().Name}");
        }
    }

    private Task StartJoinedMailRefreshComposerRecovery(Func<bool> continuation, Action<Task> join)
    {
        var settlement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? firstFailure = null;
        try
        {
            // Retain the promise before any actual read/save or projection can
            // start. Failed join admission therefore owns no running recovery.
            join(settlement.Task);
            _ = CompleteJoinedMailRefreshComposerRecoveryAsync(continuation, settlement);
        }
        catch (Exception error)
        {
            firstFailure = error;
            try { settlement.TrySetResult(false); }
            catch (Exception cleanup) { firstFailure ??= cleanup; }
        }
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return settlement.Task;
    }

    private async Task CompleteJoinedMailRefreshComposerRecoveryAsync(
        Func<bool> continuation, TaskCompletionSource<bool> settlement)
    {
        Exception? firstFailure = null;
        try { await PersistComposerRecoveryAsync(CancellationToken.None, continuation); }
        catch (Exception error) { firstFailure = error; }
        finally
        {
            // The actual recovery method includes its accepted projection and
            // owned capture/gate retirement before this retained task settles.
            if (firstFailure is null) settlement.TrySetResult(true);
            else settlement.TrySetException(firstFailure);
        }
    }

    private void OnComposerAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        composerPublicationSession.NoteContentChanged();
        if (forwardComposerMutationExpectation?.MatchesAttachments(Composer, args) != true)
        {
            Interlocked.Increment(ref forwardPreparationVersion);
            Interlocked.Increment(ref forwardUnownedComposerChangeVersion);
        }
        InvalidateComposerSendReview();
        NotifyComposerReadinessChanged();
        _ = PersistComposerRecoveryAsync(CancellationToken.None);
    }

    private ComposerRecoveryCodec.Captured? BuildComposerRecoverySnapshot(bool includeEmpty = false)
    {
        if (IsDraftPublicationLocked || (!includeEmpty && !HasRecoverableComposerContent()))
        {
            return null;
        }

        // Bound the editor source before even allocating the attachment
        // reference array. The recovery codec owns and validates its byte copies.
        AdmitComposerRecoverySource();
        var source = new ComposerRecoverySnapshot(
            ComposerRecoveryService.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            Composer.From,
            Composer.To,
            Composer.Cc,
            Composer.Bcc,
            Composer.Subject,
            Composer.Body,
            Composer.Attachments
                .Select(attachment => new ComposerRecoveryAttachment(
                    attachment.FileName,
                    attachment.ContentType,
                    attachment.Content))
                .ToArray(),
            RecoveryId: composerRecoveryId) { RecipientDefaults = CaptureComposerRecipientDefaults() };
        try
        {
            // Capture before the caller's first await. The provisional source
            // borrows editor arrays only for this synchronous bounded copy.
            return CaptureActualComposerAttachments(source, CancellationToken.None);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidOperationException(
                "The composer exceeds secure recovery limits. Reduce text or attachments before closing; the existing recovery record was kept.", error);
        }
    }

    private void AdmitComposerRecoverySource()
    {
        const string limit = "The composer exceeds secure recovery limits. Reduce text or attachments before closing; the existing recovery record was kept.";
        var textCharacters = 0;
        foreach (var value in new[] { Composer.From, Composer.To, Composer.Cc, Composer.Bcc, Composer.Subject, Composer.Body })
        {
            if (value is null || value.Length > DraftRequestCapture.MaximumTextCharacters - textCharacters)
                throw new InvalidOperationException(limit);
            textCharacters += value.Length;
        }
        if (composerRecoveryId is null || composerRecoveryId.Length > DraftRequestCapture.MaximumReferenceCharacters ||
            composerRecoveryId.Length > DraftRequestCapture.MaximumTextCharacters - textCharacters ||
            Composer.From.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            Composer.Subject.Length > DraftRequestCapture.MaximumOrdinaryCharacters ||
            Composer.Attachments.Count > DraftRequestCapture.MaximumAttachments)
            throw new InvalidOperationException(limit);
        textCharacters += composerRecoveryId.Length;

        var attachmentBytes = 0;
        foreach (var attachment in Composer.Attachments)
        {
            if (attachment is null || attachment.Content is null ||
                attachment.FileName is null || attachment.FileName.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                attachment.ContentType is null || attachment.ContentType.Length > DraftRequestCapture.MaximumReferenceCharacters ||
                string.IsNullOrWhiteSpace(attachment.ContentType) ||
                attachment.FileName.Length > DraftRequestCapture.MaximumTextCharacters - textCharacters ||
                attachment.ContentType.Length > DraftRequestCapture.MaximumTextCharacters - textCharacters - attachment.FileName.Length ||
                attachment.Content.Length > DraftRequestCapture.MaximumAttachmentBytes ||
                attachment.Content.Length > DraftRequestCapture.MaximumAggregateAttachmentBytes - attachmentBytes)
                throw new InvalidOperationException(limit);
            textCharacters += attachment.FileName.Length + attachment.ContentType.Length;
            attachmentBytes += attachment.Content.Length;
        }
    }

    private bool HasRecoverableComposerContent() =>
        !string.IsNullOrWhiteSpace(Composer.To) ||
        !string.IsNullOrWhiteSpace(Composer.Cc) ||
        !string.IsNullOrWhiteSpace(Composer.Bcc) ||
        !string.IsNullOrWhiteSpace(Composer.Subject) ||
        !string.IsNullOrWhiteSpace(Composer.Body) ||
        Composer.Attachments.Count > 0;

    private const string ComposerRecipientLimitMessage =
        "Shorten To, Cc, or Bcc before saving or sending: use at most 1,024 recipients, 4,096 characters per address, and 4,194,304 characters across those fields.";

    private string? admittedComposerTo;
    private string? admittedComposerCc;
    private string? admittedComposerBcc;
    private bool admittedComposerRecipientsInitialized;
    private bool admittedComposerRecipientsWithinLimits;
    private int admittedComposerRecipientCount;

    private bool ComposerRecipientInputWithinLimits => TryAdmitComposerRecipientInput(out _);

    // Check the raw fields without splitting or allocating recipient strings.
    // Match the draft capture's delimiter/trim/count rules before readiness
    // getters or Send review construct any recipient collection.
    private bool TryAdmitComposerRecipientInput(out int count)
    {
        var to = Composer.To;
        var cc = Composer.Cc;
        var bcc = Composer.Bcc;
        if (admittedComposerRecipientsInitialized &&
            ReferenceEquals(to, admittedComposerTo) &&
            ReferenceEquals(cc, admittedComposerCc) &&
            ReferenceEquals(bcc, admittedComposerBcc))
        {
            count = admittedComposerRecipientCount;
            return admittedComposerRecipientsWithinLimits;
        }

        count = 0;
        var characters = 0;
        var withinLimits = AdmitComposerRecipientField(to, ref characters, ref count) &&
                           AdmitComposerRecipientField(cc, ref characters, ref count) &&
                           AdmitComposerRecipientField(bcc, ref characters, ref count);
        admittedComposerTo = to;
        admittedComposerCc = cc;
        admittedComposerBcc = bcc;
        admittedComposerRecipientsInitialized = true;
        admittedComposerRecipientsWithinLimits = withinLimits;
        admittedComposerRecipientCount = count;
        return withinLimits;
    }

    private static bool AdmitComposerRecipientField(string? input, ref int characters, ref int count) =>
        MailRecipientInput.AdmitField(input, ref characters, ref count);

    private static IReadOnlyList<string> SplitAddresses(string input) => MailRecipientInput.Split(input);

    private static IReadOnlyList<string> SplitAdmittedComposerAddresses(string input) => MailRecipientInput.Split(input);

    private IReadOnlyList<string> CurrentComposerRecipients()
    {
        if (!ComposerRecipientInputWithinLimits) return [];
        return SplitAdmittedComposerAddresses(Composer.To)
            .Concat(SplitAdmittedComposerAddresses(Composer.Cc))
            .Concat(SplitAdmittedComposerAddresses(Composer.Bcc))
            .ToArray();
    }

    private IReadOnlyList<string> InvalidComposerRecipients() =>
        CurrentComposerRecipients()
            .Where(address => !IsValidComposerRecipient(address))
            .ToArray();

    private static bool IsValidComposerRecipient(string value) => MailRecipientInput.IsValid(value);

    private static string RecipientCountLabel(int count) =>
        count == 1
            ? "1 recipient"
            : $"{count.ToString(CultureInfo.InvariantCulture)} recipients";

    private IReadOnlyList<string> BuildComposerSendWarnings()
    {
        if (!ComposerRecipientInputWithinLimits) return [ComposerRecipientLimitMessage];
        var warnings = new List<string>();
        var recipients = CurrentComposerRecipients()
            .Where(IsValidComposerRecipient)
            .ToArray();

        if (string.IsNullOrWhiteSpace(Composer.Subject))
        {
            warnings.Add("The subject is empty.");
        }

        if (!Composer.HasAttachments && ComposerBodyMentionsAttachment(Composer.Body))
        {
            warnings.Add("The message mentions an attachment, but no file is attached.");
        }

        var bccCount = SplitAdmittedComposerAddresses(Composer.Bcc).Count;
        if (bccCount > 0)
        {
            warnings.Add($"{RecipientCountLabel(bccCount)} will receive a blind copy.");
        }

        if (recipients.Length >= ComposerRecipientReviewThreshold)
        {
            warnings.Add($"This message will go to {RecipientCountLabel(recipients.Length)}.");
        }

        var recipientDomains = recipients
            .Select(ComposerAddressDomain)
            .Where(domain => domain is not null)
            .Select(domain => domain!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(domain => domain, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var senderDomain = ComposerAddressDomain(Composer.From);
        var externalDomains = senderDomain is null
            ? recipientDomains
            : recipientDomains
                .Where(domain => !string.Equals(domain, senderDomain, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        if (Composer.HasAttachments && externalDomains.Length > 0)
        {
            warnings.Add(
                $"{Composer.AttachmentSummary} will leave {senderDomain ?? "the sender domain"} for " +
                $"{CountPhrase(externalDomains.Length, "external domain", "external domains")}: " +
                $"{string.Join(", ", externalDomains.Take(3))}.");
        }

        if (recipientDomains.Length > 1)
        {
            warnings.Add(
                $"Recipients span {CountPhrase(recipientDomains.Length, "domain", "domains")}: " +
                $"{string.Join(", ", recipientDomains.Take(3))}.");
        }

        if (Composer.HasLargeAttachments)
        {
            warnings.Add("One or more large attachments may be rejected by the receiving service.");
        }

        return warnings;
    }

    private static string? ComposerAddressDomain(string value)
    {
        if (!IsValidComposerRecipient(value))
        {
            return null;
        }

        var address = new System.Net.Mail.MailAddress(value).Address;
        var separator = address.LastIndexOf('@');
        return separator < 0 || separator == address.Length - 1
            ? null
            : address[(separator + 1)..].ToLowerInvariant();
    }

    private static bool ComposerBodyMentionsAttachment(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        var normalized = body.ToLowerInvariant();
        return normalized.Contains("attach", StringComparison.Ordinal) ||
               normalized.Contains("enclos", StringComparison.Ordinal);
    }

    private void InvalidateComposerSendReview() => _ = InvalidateComposerSendReview(null);

    private bool InvalidateComposerSendReview(Func<bool>? continuation)
    {
        bool Owns() => !disposed && continuation?.Invoke() != false;
        if (!Owns()) return false;
        if (pendingComposerSendIntent is null && !IsComposerSendReviewOpen) return Owns();
        return ClearComposerSendReview(Owns) &&
            SetStatusText("Draft changed; review it again before sending", _ => Owns());
    }

    private void ClearComposerSendReview() => _ = ClearComposerSendReview(null);

    private bool ClearComposerSendReview(Func<bool>? continuation)
    {
        bool Owns() => !disposed && continuation?.Invoke() != false;
        if (!Owns()) return false;
        pendingComposerSendIntent = null;
        if (!TrySetIsComposerSendReviewOpenOwned(false, Owns) ||
            !TrySetComposerSendReviewDetailOwned(string.Empty, Owns) ||
            !TrySetComposerSendReviewConfirmLabelOwned("Send", Owns) || !Owns()) return false;
        ConfirmComposerSendReviewCommand.NotifyCanExecuteChanged();
        return Owns();
    }

    private static string CurrentRecipientToken(string input)
    {
        var comma = input.LastIndexOf(',');
        var semicolon = input.LastIndexOf(';');
        var index = Math.Max(comma, semicolon);
        return index < 0 ? input.Trim() : input[(index + 1)..].Trim();
    }

    private static int RecipientSuggestionRank(ContactViewModel contact, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return contact.Card is null ? 80 : Math.Max(0, 80 - contact.Card.RelatedMessageCount);
        }

        var normalizedQuery = query.Trim();
        if (contact.Contact.EmailAddresses.Any(email =>
                email.StartsWith(normalizedQuery, StringComparison.OrdinalIgnoreCase)))
        {
            return 0;
        }

        if (contact.DisplayName.StartsWith(normalizedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (contact.Contact.EmailAddresses.Any(email =>
                email.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase)))
        {
            return 2;
        }

        if (contact.DisplayName.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return 10;
    }

    private static bool IsRecipientSuggestionMatch(ContactViewModel contact, string query) =>
        string.IsNullOrWhiteSpace(query) || RecipientSuggestionRank(contact, query) < 10;

    private static string MergeRecipientAddress(string current, string email)
    {
        var normalizedEmail = email.Trim();
        if (string.IsNullOrWhiteSpace(normalizedEmail))
        {
            return current;
        }

        if (SplitAdmittedComposerAddresses(current).Any(address =>
                string.Equals(ExtractEmailAddress(address), normalizedEmail, StringComparison.OrdinalIgnoreCase)))
        {
            return current.Trim();
        }

        var comma = current.LastIndexOf(',');
        var semicolon = current.LastIndexOf(';');
        var index = Math.Max(comma, semicolon);
        if (index < 0)
        {
            return normalizedEmail;
        }

        var prefix = current[..(index + 1)].TrimEnd();
        return string.IsNullOrWhiteSpace(prefix)
            ? normalizedEmail
            : $"{prefix} {normalizedEmail}";
    }

    private static string ExtractEmailAddress(string value)
    {
        var trimmed = value.Trim();
        var open = trimmed.LastIndexOf('<');
        var close = trimmed.LastIndexOf('>');
        return open >= 0 && close > open
            ? trimmed[(open + 1)..close].Trim()
            : trimmed;
    }

    private static IReadOnlyList<string> NormalizeAliases(IEnumerable<string> aliases, string primaryAddress) =>
        MailRecipientInput.NormalizeAliases(aliases, primaryAddress);

    private static string PlainSignature(string? signatureHtml)
    {
        if (string.IsNullOrWhiteSpace(signatureHtml))
        {
            return string.Empty;
        }

        var normalized = signatureHtml
            .Replace("<br>", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("<br/>", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("<br />", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("</p>", "\n", StringComparison.OrdinalIgnoreCase);
        var builder = new StringBuilder(normalized.Length);
        var inTag = false;
        foreach (var character in normalized)
        {
            if (character == '<')
            {
                inTag = true;
                continue;
            }

            if (character == '>')
            {
                inTag = false;
                continue;
            }

            if (!inTag)
            {
                builder.Append(character);
            }
        }

        return System.Net.WebUtility.HtmlDecode(builder.ToString()).Trim();
    }

}
