// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum TapalMailViewMode
{
    Classic = 0,
    PersonFocused = 1
}

public sealed record PersonFocusedMessageInput(
    string MessageId,
    string AccountId,
    string ThreadId,
    string FolderName,
    string SenderAddress,
    string SenderDisplayName,
    string Subject,
    DateTimeOffset ReceivedAtUtc,
    bool HasVerifiedLocalIdentity);

public sealed record PersonConversationGroup(
    string CorrespondentKey,
    string AccountId,
    string DisplayName,
    IReadOnlyList<PersonFocusedMessageInput> OrderedMessages,
    string SourceMessageReturnTarget,
    bool PreservesAccountBoundary);

public sealed record PersonFocusedProjectionResult(
    TapalMailViewMode ActiveMode,
    bool IsSupported,
    string? HeldReason,
    IReadOnlyList<PersonConversationGroup> Groups,
    string ProvenanceDisclosure);

/// <summary>
/// Optional local person-focused mail view over existing provider messages while preserving
/// <see cref="TapalMailViewMode.Classic"/> as default, strict per-account separation, exact thread/time
/// ordering, source-message return, and explicit non-chat/no-Tapal-relay truth.
/// </summary>
public sealed class TapalPersonFocusedMailProjectionService
{
    public TapalMailViewMode DefaultMode => TapalMailViewMode.Classic;

    public PersonFocusedProjectionResult BuildProjection(
        TapalMailViewMode requestedMode,
        IReadOnlyList<PersonFocusedMessageInput> messages,
        string? folderFilter = null,
        string? searchQuery = null)
    {
        ArgumentNullException.ThrowIfNull(messages);

        if (requestedMode == TapalMailViewMode.Classic)
        {
            return new PersonFocusedProjectionResult(
                TapalMailViewMode.Classic,
                IsSupported: true,
                HeldReason: null,
                Groups: Array.Empty<PersonConversationGroup>(),
                ProvenanceDisclosure: "Classic mailbox list active (default). No chat or Tapal relay implied.");
        }

        if (messages.Any(static m => !m.HasVerifiedLocalIdentity || string.IsNullOrWhiteSpace(m.AccountId) || string.IsNullOrWhiteSpace(m.MessageId)))
        {
            return new PersonFocusedProjectionResult(
                TapalMailViewMode.PersonFocused,
                IsSupported: false,
                HeldReason: "unverified_message_or_account_identity_held",
                Groups: Array.Empty<PersonConversationGroup>(),
                ProvenanceDisclosure: "Person-focused view held fail-closed until all messages have verified account and message identities.");
        }

        var filtered = messages.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(folderFilter))
        {
            filtered = filtered.Where(m => string.Equals(m.FolderName, folderFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            filtered = filtered.Where(m =>
                m.Subject.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                m.SenderAddress.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                m.SenderDisplayName.Contains(searchQuery, StringComparison.OrdinalIgnoreCase));
        }

        // Partition by (AccountId, normalized SenderAddress) so cross-account messages never merge.
        var groups = filtered
            .GroupBy(static m => $"{m.AccountId}|{m.SenderAddress.Trim().ToLowerInvariant()}", StringComparer.Ordinal)
            .Select(g =>
            {
                var ordered = g.OrderByDescending(static m => m.ReceivedAtUtc)
                    .ThenBy(static m => m.ThreadId, StringComparer.Ordinal)
                    .ThenBy(static m => m.MessageId, StringComparer.Ordinal)
                    .ToArray();
                var latest = ordered[0];
                return new PersonConversationGroup(
                    CorrespondentKey: g.Key,
                    AccountId: latest.AccountId,
                    DisplayName: string.IsNullOrWhiteSpace(latest.SenderDisplayName) ? latest.SenderAddress : latest.SenderDisplayName,
                    OrderedMessages: ordered,
                    SourceMessageReturnTarget: $"{latest.AccountId}:{latest.MessageId}",
                    PreservesAccountBoundary: true);
            })
            .OrderByDescending(static g => g.OrderedMessages[0].ReceivedAtUtc)
            .ToArray();

        return new PersonFocusedProjectionResult(
            TapalMailViewMode.PersonFocused,
            IsSupported: true,
            HeldReason: null,
            Groups: groups,
            ProvenanceDisclosure: "Local view over existing provider messages only; does not imply chat, shared-team state, or a Tapal relay.");
    }
}
