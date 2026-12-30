// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Subscriptions;

public enum MailUnsubscribeLadderLevel
{
    L0_UnsupportedOrManualOnly = 0,
    L1_LocalRuleOrMuteOnly = 1,
    L2_MailtoUnsubscribeDraftReview = 2,
    L3_HttpsWebConfirmReview = 3,
    L4_Rfc8058OneClickPostConsent = 4,
    L5_ProviderVerifiedUnsubscribe = 5
}

public enum SubscriptionFutureActionKind
{
    None = 0,
    Unsubscribe = 1,
    MoveFuture = 2,
    Mute = 3
}

[Flags]
public enum SubscriptionCurrentMailActionKind
{
    None = 0,
    MarkRead = 1,
    Archive = 2,
    Trash = 4
}

public enum SubscriptionCombinedProviderObservation
{
    None = 0,
    Acknowledged = 1,
    PresentRead = 2,
    Held = 3
}

public sealed record SubscriptionCohortMessageRef(
    string MessageId,
    string AccountId,
    string AccountIncarnationId,
    string SourceFolderId,
    string ProviderFolderPath,
    bool IsProtected,
    bool IsAlreadyRead,
    bool IsDeletedOrMoved,
    long RowRevision);

public sealed record SubscriptionCombinedPreviewSnapshot(
    string CohortId,
    SubscriptionFutureActionKind FutureChoice,
    SubscriptionCurrentMailActionKind CurrentChoice,
    MailUnsubscribeLadderLevel LadderLevel,
    string MembershipFingerprintSha256,
    int TotalCount,
    int EligibleCount,
    int ProtectedCount,
    int SkippedCount,
    string FutureActionSummary,
    string CurrentActionSummary);

public sealed record SubscriptionCombinedCohortChunk(
    int ChunkOrdinal,
    string AccountId,
    IReadOnlyList<SubscriptionCohortMessageRef> Messages,
    int EstimatedEncodedBytes);

public sealed record SubscriptionChunkedExecutionPlan(
    bool Admitted,
    bool BackpressureRefused,
    string? RefusalReason,
    int TotalCohortRows,
    int ChunkCount,
    IReadOnlyList<SubscriptionCombinedCohortChunk> Chunks);

public sealed record SubscriptionCombinedLegReceipt(
    string CohortId,
    string BatchId,
    int MemberOrdinal,
    string OperationId,
    string? RequiredReadOperationId,
    bool IsImportedInert,
    SubscriptionCombinedProviderObservation ProviderObservation,
    bool TerminalKnown,
    bool RetirementKnown,
    bool LocalIsReadFlag,
    string? GenericStatus);

public sealed record SubscriptionPredecessorVerdict(
    bool Admitted,
    string? RefusalReason);

/// <summary>
/// Coordinates independent future subscription choices and current-mail actions with
/// frozen membership fingerprinting, §11.7 L0-L5 unsubscribe ladder classification,
/// bounded large-cohort chunking, and strict combined-queue predecessor custody.
/// </summary>
public static class MailSubscriptionCombinedActionCoordinator
{
    public const int MaximumFolderIdentityCharacters = 4096;
    public const int MaximumChunkRows = 256;
    public const int MaximumChunkEncodedBytes = 256 * 1024;
    public const int MaximumCohortRows = 1_000_000;

    public static MailUnsubscribeLadderLevel ClassifyUnsubscribeLadder(
        bool hasProviderVerifiedSupport,
        bool hasRfc8058OneClickPost,
        bool hasHttpsUnsubscribeUri,
        bool hasMailtoUnsubscribeUri,
        bool canApplyLocalRuleOrMute)
    {
        if (hasProviderVerifiedSupport)
            return MailUnsubscribeLadderLevel.L5_ProviderVerifiedUnsubscribe;
        if (hasRfc8058OneClickPost && hasHttpsUnsubscribeUri)
            return MailUnsubscribeLadderLevel.L4_Rfc8058OneClickPostConsent;
        if (hasHttpsUnsubscribeUri)
            return MailUnsubscribeLadderLevel.L3_HttpsWebConfirmReview;
        if (hasMailtoUnsubscribeUri)
            return MailUnsubscribeLadderLevel.L2_MailtoUnsubscribeDraftReview;
        if (canApplyLocalRuleOrMute)
            return MailUnsubscribeLadderLevel.L1_LocalRuleOrMuteOnly;
        return MailUnsubscribeLadderLevel.L0_UnsupportedOrManualOnly;
    }

    public static SubscriptionCombinedPreviewSnapshot BuildFrozenPreview(
        string cohortId,
        SubscriptionFutureActionKind futureChoice,
        SubscriptionCurrentMailActionKind currentChoice,
        MailUnsubscribeLadderLevel ladderLevel,
        IReadOnlyList<SubscriptionCohortMessageRef> messages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cohortId);
        ArgumentNullException.ThrowIfNull(messages);

        if (messages.Count > MaximumCohortRows)
        {
            throw new ArgumentOutOfRangeException(
                nameof(messages),
                $"Subscription cohort exceeds maximum {MaximumCohortRows} rows.");
        }

        if ((currentChoice & SubscriptionCurrentMailActionKind.Archive) != 0 &&
            (currentChoice & SubscriptionCurrentMailActionKind.Trash) != 0)
        {
            throw new ArgumentException(
                "Current-mail Archive and Trash cannot be selected in the same action.",
                nameof(currentChoice));
        }

        var eligible = 0;
        var protectedCount = 0;
        var skipped = 0;

        foreach (var msg in messages)
        {
            ValidateMessageRef(msg);
            if (msg.IsProtected)
            {
                protectedCount++;
                continue;
            }

            if (msg.IsDeletedOrMoved ||
                (currentChoice == SubscriptionCurrentMailActionKind.MarkRead && msg.IsAlreadyRead))
            {
                skipped++;
                continue;
            }

            if (currentChoice != SubscriptionCurrentMailActionKind.None ||
                futureChoice != SubscriptionFutureActionKind.None)
            {
                eligible++;
            }
            else
            {
                skipped++;
            }
        }

        var fingerprint = ComputeMembershipFingerprintSha256(messages);
        var futureSummary = futureChoice switch
        {
            SubscriptionFutureActionKind.None => "Future mail: no subscription or routing change.",
            SubscriptionFutureActionKind.Unsubscribe => $"Future mail: unsubscribe via {ladderLevel} (does not modify existing messages).",
            SubscriptionFutureActionKind.MoveFuture => "Future mail: route newly arriving messages to chosen folder (preserves existing messages).",
            SubscriptionFutureActionKind.Mute => "Future mail: mute future arrivals locally (preserves existing messages).",
            _ => throw new ArgumentOutOfRangeException(nameof(futureChoice), futureChoice, null)
        };

        var currentSummary = currentChoice == SubscriptionCurrentMailActionKind.None
            ? "Existing mail: unchanged (0 messages modified)."
            : $"Existing mail ({currentChoice}): {eligible} eligible, {protectedCount} protected, {skipped} skipped.";

        return new SubscriptionCombinedPreviewSnapshot(
            cohortId.Trim(),
            futureChoice,
            currentChoice,
            ladderLevel,
            fingerprint,
            messages.Count,
            eligible,
            protectedCount,
            skipped,
            futureSummary,
            currentSummary);
    }

    public static bool RequiresRefreshForMembershipDrift(
        SubscriptionCombinedPreviewSnapshot frozen,
        IReadOnlyList<SubscriptionCohortMessageRef> latest)
    {
        ArgumentNullException.ThrowIfNull(frozen);
        ArgumentNullException.ThrowIfNull(latest);

        if (latest.Count != frozen.TotalCount)
            return true;

        foreach (var msg in latest)
            ValidateMessageRef(msg);

        var latestHash = ComputeMembershipFingerprintSha256(latest);
        return !string.Equals(frozen.MembershipFingerprintSha256, latestHash, StringComparison.Ordinal);
    }

    public static SubscriptionChunkedExecutionPlan PlanChunkedLargeCohort(
        string cohortId,
        IReadOnlyList<SubscriptionCohortMessageRef> messages,
        SubscriptionCurrentMailActionKind actions,
        int maxChunkRows = MaximumChunkRows,
        int maxChunkEncodedBytes = MaximumChunkEncodedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cohortId);
        ArgumentNullException.ThrowIfNull(messages);

        if (maxChunkRows <= 0 || maxChunkRows > MaximumChunkRows)
        {
            return new SubscriptionChunkedExecutionPlan(
                Admitted: false,
                BackpressureRefused: true,
                RefusalReason: $"Chunk row budget must be between 1 and {MaximumChunkRows}.",
                TotalCohortRows: messages.Count,
                ChunkCount: 0,
                Chunks: []);
        }

        if (maxChunkEncodedBytes <= 0 || maxChunkEncodedBytes > MaximumChunkEncodedBytes)
        {
            return new SubscriptionChunkedExecutionPlan(
                Admitted: false,
                BackpressureRefused: true,
                RefusalReason: $"Chunk byte budget must be between 1 and {MaximumChunkEncodedBytes}.",
                TotalCohortRows: messages.Count,
                ChunkCount: 0,
                Chunks: []);
        }

        if (messages.Count > MaximumCohortRows)
        {
            return new SubscriptionChunkedExecutionPlan(
                Admitted: false,
                BackpressureRefused: true,
                RefusalReason: $"Cohort exceeds maximum supported limit of {MaximumCohortRows} messages.",
                TotalCohortRows: messages.Count,
                ChunkCount: 0,
                Chunks: []);
        }

        if (actions == SubscriptionCurrentMailActionKind.None || messages.Count == 0)
        {
            return new SubscriptionChunkedExecutionPlan(
                Admitted: true,
                BackpressureRefused: false,
                RefusalReason: null,
                TotalCohortRows: messages.Count,
                ChunkCount: 0,
                Chunks: []);
        }

        var chunks = new List<SubscriptionCombinedCohortChunk>();
        var byAccount = messages
            .Where(static m => !m.IsProtected && !m.IsDeletedOrMoved)
            .GroupBy(static m => m.AccountId, StringComparer.Ordinal)
            .OrderBy(static g => g.Key, StringComparer.Ordinal);

        var ordinal = 0;
        foreach (var group in byAccount)
        {
            var currentBatch = new List<SubscriptionCohortMessageRef>(Math.Min(maxChunkRows, 64));
            var currentBytes = 0;

            foreach (var msg in group.OrderBy(static m => m.MessageId, StringComparer.Ordinal))
            {
                ValidateMessageRef(msg);
                var estimatedBytes = EstimateEncodedRowBytes(msg);
                if (estimatedBytes > maxChunkEncodedBytes)
                {
                    return new SubscriptionChunkedExecutionPlan(
                        Admitted: false,
                        BackpressureRefused: true,
                        RefusalReason: $"Message {msg.MessageId} exceeds per-chunk byte budget ({estimatedBytes} > {maxChunkEncodedBytes}).",
                        TotalCohortRows: messages.Count,
                        ChunkCount: 0,
                        Chunks: []);
                }

                if (currentBatch.Count > 0 &&
                    (currentBatch.Count >= maxChunkRows || currentBytes + estimatedBytes > maxChunkEncodedBytes))
                {
                    chunks.Add(new SubscriptionCombinedCohortChunk(
                        ordinal++,
                        group.Key,
                        currentBatch.ToArray(),
                        currentBytes));
                    currentBatch.Clear();
                    currentBytes = 0;
                }

                currentBatch.Add(msg);
                currentBytes += estimatedBytes;
            }

            if (currentBatch.Count > 0)
            {
                chunks.Add(new SubscriptionCombinedCohortChunk(
                    ordinal++,
                    group.Key,
                    currentBatch.ToArray(),
                    currentBytes));
            }
        }

        return new SubscriptionChunkedExecutionPlan(
            Admitted: true,
            BackpressureRefused: false,
            RefusalReason: null,
            TotalCohortRows: messages.Count,
            ChunkCount: chunks.Count,
            Chunks: chunks);
    }

    public static SubscriptionPredecessorVerdict EvaluateCombinedQueuePredecessor(
        SubscriptionCombinedLegReceipt readLeg,
        SubscriptionCombinedLegReceipt moveLeg)
    {
        ArgumentNullException.ThrowIfNull(readLeg);
        ArgumentNullException.ThrowIfNull(moveLeg);

        if (readLeg.IsImportedInert || moveLeg.IsImportedInert)
            return new(false, "Imported inert subscription cohorts cannot execute queued provider mutations.");

        if (!string.Equals(readLeg.CohortId, moveLeg.CohortId, StringComparison.Ordinal) ||
            !string.Equals(readLeg.BatchId, moveLeg.BatchId, StringComparison.Ordinal) ||
            readLeg.MemberOrdinal != moveLeg.MemberOrdinal ||
            readLeg.MemberOrdinal < 0)
        {
            return new(false, "Combined-action leg identity mismatch (cohort, batch, or member ordinal).");
        }

        if (string.IsNullOrWhiteSpace(moveLeg.RequiredReadOperationId) ||
            !string.Equals(moveLeg.RequiredReadOperationId, readLeg.OperationId, StringComparison.Ordinal))
        {
            return new(false, "Move leg must reference the exact matching Read operation ID.");
        }

        if (readLeg.ProviderObservation is not (SubscriptionCombinedProviderObservation.Acknowledged or SubscriptionCombinedProviderObservation.PresentRead))
            return new(false, "Read leg lacks provider Acknowledged/PresentRead confirmation; local flags or timestamps cannot substitute.");

        if (!readLeg.TerminalKnown || !readLeg.RetirementKnown)
            return new(false, "Read leg terminal settlement and physical retirement are incomplete.");

        return new(true, null);
    }

    private static void ValidateMessageRef(SubscriptionCohortMessageRef msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        ArgumentException.ThrowIfNullOrWhiteSpace(msg.MessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(msg.AccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(msg.AccountIncarnationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(msg.SourceFolderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(msg.ProviderFolderPath);

        if (msg.SourceFolderId.Length > MaximumFolderIdentityCharacters ||
            msg.ProviderFolderPath.Length > MaximumFolderIdentityCharacters)
        {
            throw new ArgumentException(
                $"Folder identity exceeds {MaximumFolderIdentityCharacters} character maximum.",
                nameof(msg));
        }
    }

    private static int EstimateEncodedRowBytes(SubscriptionCohortMessageRef msg) =>
        Encoding.UTF8.GetByteCount(msg.MessageId) +
        Encoding.UTF8.GetByteCount(msg.AccountId) +
        Encoding.UTF8.GetByteCount(msg.AccountIncarnationId) +
        Encoding.UTF8.GetByteCount(msg.SourceFolderId) +
        Encoding.UTF8.GetByteCount(msg.ProviderFolderPath) +
        64;

    private static string ComputeMembershipFingerprintSha256(IReadOnlyList<SubscriptionCohortMessageRef> messages)
    {
        var sorted = messages
            .OrderBy(static m => m.AccountId, StringComparer.Ordinal)
            .ThenBy(static m => m.MessageId, StringComparer.Ordinal)
            .ThenBy(static m => m.SourceFolderId, StringComparer.Ordinal)
            .ThenBy(static m => m.ProviderFolderPath, StringComparer.Ordinal)
            .ToArray();

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var msg in sorted)
        {
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{msg.AccountId}\t{msg.AccountIncarnationId}\t{msg.MessageId}\t{msg.SourceFolderId}\t{msg.ProviderFolderPath}\t{msg.RowRevision}\t{(msg.IsProtected ? 1 : 0)}\t{(msg.IsAlreadyRead ? 1 : 0)}\t{(msg.IsDeletedOrMoved ? 1 : 0)}\n");
            sha.AppendData(Encoding.UTF8.GetBytes(line));
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}
