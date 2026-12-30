// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Core.Contacts;

public enum ContactSenderTrustBadge
{
    Neutral = 0,
    Vip = 1,
    SafeSender = 2,
    BlockedSender = 3
}

public sealed record ContactCardIdentityScope(
    string CardId,
    string AccountId,
    string AccountIncarnationId,
    string DisplayName,
    IReadOnlyList<string> EmailAddresses,
    bool IsVip,
    bool IsSafeSender,
    bool IsBlockedSender);

public sealed record ContactHistoryMessageRecord(
    string MessageId,
    string MessageIncarnation,
    string AccountId,
    string AccountIncarnationId,
    string FromEmail,
    IReadOnlyList<string> ToEmails,
    string Subject,
    DateTimeOffset ReceivedAtUtc);

public sealed record ContactAccountHistoryItem(
    string MessageId,
    string MessageIncarnation,
    string AccountId,
    string MatchedAddress,
    string Subject,
    DateTimeOffset ReceivedAtUtc);

public sealed record ContactAccountHistoryResult(
    string AccountId,
    string AccountIncarnationId,
    string SurvivorCardId,
    ContactSenderTrustBadge TrustBadge,
    bool InferredFromCardCount,
    int MatchedMessageCount,
    IReadOnlyList<ContactAccountHistoryItem> Items);

/// <summary>
/// Builds strictly account-incarnation-scoped contact-card message history and survivor merge
/// history from verified message identities, never inferring message history from card counts.
/// </summary>
public static class ContactMessageHistoryService
{
    public static ContactSenderTrustBadge ClassifyTrustBadge(ContactCardIdentityScope card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (card.IsBlockedSender) return ContactSenderTrustBadge.BlockedSender;
        if (card.IsVip) return ContactSenderTrustBadge.Vip;
        if (card.IsSafeSender) return ContactSenderTrustBadge.SafeSender;
        return ContactSenderTrustBadge.Neutral;
    }

    public static ContactAccountHistoryResult BuildAccountScopedHistory(
        ContactCardIdentityScope card,
        IReadOnlyList<ContactHistoryMessageRecord> messages) =>
        ResolveMergedSurvivorHistory(card, [], messages);

    public static ContactAccountHistoryResult ResolveMergedSurvivorHistory(
        ContactCardIdentityScope survivor,
        IReadOnlyList<ContactCardIdentityScope> mergedCards,
        IReadOnlyList<ContactHistoryMessageRecord> messages)
    {
        ArgumentNullException.ThrowIfNull(survivor);
        ArgumentNullException.ThrowIfNull(mergedCards);
        ArgumentNullException.ThrowIfNull(messages);

        if (string.IsNullOrWhiteSpace(survivor.AccountId) || string.IsNullOrWhiteSpace(survivor.AccountIncarnationId))
            throw new ArgumentException("Survivor contact card requires exact account and incarnation identity.", nameof(survivor));

        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectSameAccountAddresses(survivor, survivor.AccountId, survivor.AccountIncarnationId, aliases);

        var isBlocked = survivor.IsBlockedSender;
        var isVip = survivor.IsVip;
        var isSafe = survivor.IsSafeSender;

        foreach (var merged in mergedCards)
        {
            if (!string.Equals(merged.AccountId, survivor.AccountId, StringComparison.Ordinal) ||
                !string.Equals(merged.AccountIncarnationId, survivor.AccountIncarnationId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Cannot merge contact cards from a different account or incarnation.");
            }

            CollectSameAccountAddresses(merged, survivor.AccountId, survivor.AccountIncarnationId, aliases);
            isBlocked |= merged.IsBlockedSender;
            isVip |= merged.IsVip;
            isSafe |= merged.IsSafeSender;
        }

        var badge = isBlocked ? ContactSenderTrustBadge.BlockedSender :
            isVip ? ContactSenderTrustBadge.Vip :
            isSafe ? ContactSenderTrustBadge.SafeSender : ContactSenderTrustBadge.Neutral;

        var matched = new List<ContactAccountHistoryItem>();
        var seenMessageKeys = new HashSet<(string MessageId, string Incarnation)>();

        foreach (var msg in messages)
        {
            if (string.IsNullOrWhiteSpace(msg.MessageId) || string.IsNullOrWhiteSpace(msg.MessageIncarnation))
                continue;
            if (!string.Equals(msg.AccountId, survivor.AccountId, StringComparison.Ordinal) ||
                !string.Equals(msg.AccountIncarnationId, survivor.AccountIncarnationId, StringComparison.Ordinal))
            {
                continue;
            }

            string? matchedAddr = null;
            var normalizedFrom = msg.FromEmail.Trim();
            if (aliases.Contains(normalizedFrom))
            {
                matchedAddr = normalizedFrom;
            }
            else
            {
                foreach (var recipient in msg.ToEmails)
                {
                    var normalizedTo = recipient.Trim();
                    if (aliases.Contains(normalizedTo))
                    {
                        matchedAddr = normalizedTo;
                        break;
                    }
                }
            }

            if (matchedAddr is null)
                continue;

            if (seenMessageKeys.Add((msg.MessageId, msg.MessageIncarnation)))
            {
                matched.Add(new ContactAccountHistoryItem(
                    msg.MessageId,
                    msg.MessageIncarnation,
                    msg.AccountId,
                    matchedAddr,
                    msg.Subject,
                    msg.ReceivedAtUtc));
            }
        }

        matched.Sort(static (left, right) => right.ReceivedAtUtc.CompareTo(left.ReceivedAtUtc));

        return new ContactAccountHistoryResult(
            survivor.AccountId,
            survivor.AccountIncarnationId,
            survivor.CardId,
            badge,
            InferredFromCardCount: false,
            matched.Count,
            matched);
    }

    private static void CollectSameAccountAddresses(
        ContactCardIdentityScope card,
        string accountId,
        string accountIncarnationId,
        HashSet<string> destination)
    {
        if (!string.Equals(card.AccountId, accountId, StringComparison.Ordinal) ||
            !string.Equals(card.AccountIncarnationId, accountIncarnationId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Contact card scope mismatch.");
        }

        foreach (var address in card.EmailAddresses)
        {
            if (!string.IsNullOrWhiteSpace(address))
                destination.Add(address.Trim());
        }
    }
}
