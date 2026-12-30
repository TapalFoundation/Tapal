// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed record CleaningSavedChoiceRecord(
    string ChoiceId,
    string AccountId,
    string AccountIncarnationId,
    string SenderOrListKey,
    string ActionKind,
    long WriterGeneration,
    bool IsRetiredForAccountRemoval,
    DateTimeOffset RecordedAtUtc);

public sealed record CleaningSavedChoiceMutationResult(
    bool IsCommitted,
    long NewGeneration,
    CleaningSavedChoiceRecord? Choice,
    CleaningSavedChoiceRecord? UndoPreviousChoice,
    string? RefusalReason);

public sealed record CleaningProviderBatchReceipt(
    MailProviderKind ProviderKind,
    string CapabilityTruthLabel,
    int RequestedCount,
    int CommittedCount,
    int ProvenNoEffectCount,
    int UnconfirmedCount,
    bool PreservesZeroCopiedMailContent);

/// <summary>
/// Cleaning saved-choice CAS/generation/undo/reset/account-removal lifecycle coordinator
/// (<c>L2557</c>, <c>L1494</c>, <c>L1523</c>, <c>L2729</c>) with stale-scan membership validation.
/// </summary>
public sealed class TapalCleaningSavedChoiceLifecycleService
{
    public const int MaxRetainedHistoryChoices = 2048;

    public CleaningSavedChoiceMutationResult SaveOrUndoChoice(
        CleaningSavedChoiceRecord candidate,
        long expectedWriterGeneration,
        CleaningSavedChoiceRecord? previousChoice,
        IReadOnlySet<string> currentScanValidKeys)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(currentScanValidKeys);

        if (candidate.WriterGeneration != expectedWriterGeneration)
        {
            return new(false, expectedWriterGeneration, null, null, "nonparticipating_older_writer_rejected");
        }

        if (string.IsNullOrWhiteSpace(candidate.AccountId) ||
            string.IsNullOrWhiteSpace(candidate.AccountIncarnationId) ||
            !currentScanValidKeys.Contains(candidate.SenderOrListKey))
        {
            return new(false, expectedWriterGeneration, null, null, "stale_scan_or_missing_account_witness");
        }

        var committed = candidate with { WriterGeneration = expectedWriterGeneration + 1 };
        return new(true, committed.WriterGeneration, committed, previousChoice, null);
    }

    public IReadOnlyList<CleaningSavedChoiceRecord> ApplyAccountRemovalRetention(
        IReadOnlyList<CleaningSavedChoiceRecord> records,
        string removedAccountId,
        string removedAccountIncarnationId,
        bool eraseChoiceHistory)
    {
        ArgumentNullException.ThrowIfNull(records);

        if (eraseChoiceHistory)
        {
            return records
                .Where(r => !(string.Equals(r.AccountId, removedAccountId, StringComparison.Ordinal) &&
                              string.Equals(r.AccountIncarnationId, removedAccountIncarnationId, StringComparison.Ordinal)))
                .Take(MaxRetainedHistoryChoices)
                .ToArray();
        }

        return records.Select(r =>
            string.Equals(r.AccountId, removedAccountId, StringComparison.Ordinal) &&
            string.Equals(r.AccountIncarnationId, removedAccountIncarnationId, StringComparison.Ordinal)
                ? r with { IsRetiredForAccountRemoval = true }
                : r)
            .Take(MaxRetainedHistoryChoices)
            .ToArray();
    }

    public CleaningProviderBatchReceipt CreateProviderCapabilityReceipt(
        MailProviderKind providerKind,
        int committed,
        int noEffect,
        int unconfirmed)
    {
        var label = providerKind switch
        {
            MailProviderKind.Gmail => "Gmail API labels/archive/trash batch execution with per-row receipt",
            MailProviderKind.MicrosoftGraph => "Graph folder move/delete batch execution with per-row receipt",
            MailProviderKind.ImapSmtp => "IMAP UIDPLUS/MOVE batch execution with capability fallback",
            _ => "Local-only SQLCipher index batch execution (no remote server effect)"
        };

        return new CleaningProviderBatchReceipt(
            providerKind,
            label,
            checked(committed + noEffect + unconfirmed),
            committed,
            noEffect,
            unconfirmed,
            PreservesZeroCopiedMailContent: true);
    }
}
