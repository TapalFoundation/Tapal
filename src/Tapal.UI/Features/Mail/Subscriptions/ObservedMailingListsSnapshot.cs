// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Features.Mail.Subscriptions;

public enum ObservedMailingListsSort
{
    MostMessages,
    LeastRead,
    MostRecent,
    Name
}

// This copies display context from one actual local query result. Neither these
// records nor a saved List-ID confer authority to open or change a message.
public sealed record ObservedMailingListSource(
    string AccountId, string MessageId, string FolderId, string ObservedListId,
    string? LocalIncarnationToken, string SenderHeader,
    DateTimeOffset ReceivedAt, bool HasKnownDate);

public sealed class ObservedMailingList
{
    public string ListId { get; }
    public int MessageCount { get; }
    public int ReadCount { get; }
    public int UnreadCount => MessageCount - ReadCount;
    public double ReadRatio => (double)ReadCount / MessageCount;
    public int KnownDateCount { get; }
    public int UnknownDateCount => MessageCount - KnownDateCount;
    public DateTimeOffset? OldestKnownReceivedAt { get; }
    public DateTimeOffset? NewestKnownReceivedAt { get; }
    public int ReceivedInLast30Days { get; }
    public int ReceivedInLast90Days { get; }
    public IReadOnlyList<string> FolderIds { get; }
    public IReadOnlyList<string> SenderHeaders { get; }
    public IReadOnlyList<ObservedMailingListSource> Sources { get; }

    internal ObservedMailingList(string listId, IReadOnlyList<MailMessageSummary> messages,
        DateTimeOffset observedAt)
    {
        if (messages.Count == 0) throw new ArgumentException("A list needs observed mail.", nameof(messages));
        ListId = listId;
        MessageCount = messages.Count;
        ReadCount = messages.Count(message => message.IsRead);
        var dated = messages.Where(message => message.HasKnownDate).ToArray();
        KnownDateCount = dated.Length;
        OldestKnownReceivedAt = dated.Length == 0 ? null : dated.Min(message => message.Date);
        NewestKnownReceivedAt = dated.Length == 0 ? null : dated.Max(message => message.Date);
        var start30 = observedAt.AddDays(-30);
        var start90 = observedAt.AddDays(-90);
        ReceivedInLast30Days = dated.Count(message => message.Date >= start30 && message.Date <= observedAt);
        ReceivedInLast90Days = dated.Count(message => message.Date >= start90 && message.Date <= observedAt);
        FolderIds = Array.AsReadOnly(messages.Select(message => message.FolderId)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        SenderHeaders = Array.AsReadOnly(messages.Select(message => message.From)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        Sources = Array.AsReadOnly(messages.Select(message => new ObservedMailingListSource(
                message.AccountId, message.Id, message.FolderId, message.MailingListEvidence.ObservedListId!, message.LocalIncarnationToken,
                message.From, message.Date, message.HasKnownDate))
            .OrderByDescending(source => source.HasKnownDate)
            .ThenByDescending(source => source.ReceivedAt)
            .ThenBy(source => source.MessageId, StringComparer.Ordinal).ToArray());
    }
}

// A complete PREFIX is different from complete mailing-list classification.
// Unknown evidence stays visible in coverage, including when all saved mail fits.
internal sealed class ObservedMailingListsSnapshot
{
    internal string AccountId { get; }
    internal string AccountIncarnationId { get; }
    internal int RequestedDepth { get; }
    internal int MessagesChecked { get; }
    internal long TotalSavedMessages { get; }
    internal bool HasMoreSavedMessages { get; }
    internal int UnknownEvidenceCount { get; }
    internal DateTimeOffset ObservedAt { get; }
    internal IReadOnlyList<ObservedMailingList> Lists { get; }

    private ObservedMailingListsSnapshot(string accountId, string accountIncarnationId,
        int requestedDepth, int messagesChecked, long totalSavedMessages, bool hasMore,
        int unknownEvidenceCount, DateTimeOffset observedAt, ObservedMailingList[] lists)
    {
        AccountId = accountId;
        AccountIncarnationId = accountIncarnationId;
        RequestedDepth = requestedDepth;
        MessagesChecked = messagesChecked;
        TotalSavedMessages = totalSavedMessages;
        HasMoreSavedMessages = hasMore;
        UnknownEvidenceCount = unknownEvidenceCount;
        ObservedAt = observedAt;
        Lists = Array.AsReadOnly(lists);
    }

    internal static ObservedMailingListsSnapshot Capture(string accountId,
        string accountIncarnationId, int requestedDepth, MailQueryWindowResult window,
        DateTimeOffset observedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountIncarnationId);
        ArgumentNullException.ThrowIfNull(window);
        if (requestedDepth <= 0) throw new ArgumentOutOfRangeException(nameof(requestedDepth));
        if (window.Status != MailQueryWindowStatus.CompletePrefix || window.Items is null ||
            window.Total < 0 || window.RawRowsRead != window.Items.Count ||
            window.RawRowsRead != Math.Min((long)requestedDepth, window.Total) ||
            window.HasMore != (window.RawRowsRead < window.Total))
            throw new InvalidDataException("A complete original local-mail prefix is required.");

        // Copy before deriving any rows. The original store owns the snapshot;
        // this projection never stitches together independently read pages.
        var messages = window.Items.ToArray();
        if (messages.Length != window.RawRowsRead)
            throw new InvalidDataException("The original local-mail prefix changed during capture.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var groups = new Dictionary<string, List<MailMessageSummary>>(ObservedMailingListIdentity.Comparer);
        var unknown = 0;
        foreach (var message in messages)
        {
            if (message is null || !string.Equals(message.AccountId, accountId, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(message.Id) || !ids.Add(message.Id))
                throw new InvalidDataException("The observed local-mail account or row identity changed.");
            var evidence = message.MailingListEvidence;
            if (evidence is not { Source: InboxClassificationSource.VerifiedMimeListId,
                    ObservedListId: { } listId } || !ObservedMailingListIdentity.IsSupported(listId))
            {
                unknown++;
                continue;
            }
            // The existing selected-evidence relation owns syntax, raw-content
            // binding and invalidation. No second MIME or List-ID parser lives here.
            if (!groups.TryGetValue(listId, out var group))
                groups.Add(listId, group = new List<MailMessageSummary>());
            group.Add(message);
        }

        var lists = groups.OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ObservedMailingList(group.Key, group.Value, observedAt)).ToArray();
        return new ObservedMailingListsSnapshot(accountId, accountIncarnationId, requestedDepth,
            messages.Length, window.Total, window.HasMore, unknown, observedAt, lists);
    }

    internal IReadOnlyList<ObservedMailingList> Sort(ObservedMailingListsSort sort)
    {
        IOrderedEnumerable<ObservedMailingList> ordered = sort switch
        {
            ObservedMailingListsSort.MostMessages => Lists.OrderByDescending(row => row.MessageCount),
            ObservedMailingListsSort.LeastRead => Lists.OrderBy(row => row.ReadRatio),
            ObservedMailingListsSort.MostRecent => Lists.OrderByDescending(row => row.NewestKnownReceivedAt),
            ObservedMailingListsSort.Name => Lists.OrderBy(row => row.ListId, StringComparer.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(sort))
        };
        return Array.AsReadOnly(ordered.ThenBy(row => row.ListId, StringComparer.Ordinal).ToArray());
    }
}
