// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

public sealed record CleanupNotificationAdmissionInput(
    string BatchId,
    string AccountId,
    string? AccountIncarnationId,
    string? SourceScopeFingerprint,
    bool HasSourceScope,
    bool IsQuietOrFocusSuppressed,
    bool AccountConfiguredInCurrentProfile,
    string? CurrentProfileAccountIncarnationId,
    string SenderGroupKey,
    bool IsHistoricalImportOrUnscopedBatch,
    int RequestedCount,
    int ResolvedCount,
    int AttentionCount);

public sealed record CleanupNotificationIdentityVerdict(
    bool ShouldEmitNativeNotification,
    bool HeldForReview,
    string? CanonicalDeduplicationKey,
    string RedactedSummaryTitle,
    string? HoldReason);

/// <summary>
/// Incarnation-bound cleanup notification admission, privacy redaction, and deduplication
/// policy (<c>L2199</c>). Unscoped historical batches, unconfigured accounts, and cross-incarnation
/// config drift stay fail-closed without leaking sender addresses, subjects, or private paths.
/// </summary>
public static class CleanupNotificationIdentityPolicy
{
    private const int MaximumFieldCharacters = 1024;
    private static readonly byte[] DomainPrefix = "Tapal.CleanupNotificationIdentity.v1\0"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static CleanupNotificationIdentityVerdict Evaluate(CleanupNotificationAdmissionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!IsBoundedNonControl(input.BatchId) ||
            !IsBoundedNonControl(input.AccountId) ||
            !IsBoundedNonControl(input.SenderGroupKey) ||
            input.RequestedCount < 0 ||
            input.ResolvedCount < 0 ||
            input.AttentionCount < 0)
        {
            return new(false, true, null, "Cleanup status held", "malformed_cleanup_notification_input");
        }

        if (input.IsHistoricalImportOrUnscopedBatch ||
            !input.HasSourceScope ||
            !IsBoundedNonControl(input.SourceScopeFingerprint))
        {
            return new(false, true, null, "Cleanup status held", "missing_or_historical_source_scope");
        }

        if (!input.AccountConfiguredInCurrentProfile)
        {
            return new(false, true, null, "Cleanup status held", "account_absent_from_current_profile");
        }

        if (!IsCanonicalNonEmptyGuid(input.AccountIncarnationId) ||
            !IsCanonicalNonEmptyGuid(input.CurrentProfileAccountIncarnationId))
        {
            return new(false, true, null, "Cleanup status held", "missing_account_incarnation_witness");
        }

        if (!string.Equals(input.AccountIncarnationId, input.CurrentProfileAccountIncarnationId, StringComparison.Ordinal))
        {
            return new(false, true, null, "Cleanup status held", "account_incarnation_mismatch");
        }

        var dedupKey = ComputeDeduplicationKey(
            input.AccountId,
            input.AccountIncarnationId!,
            input.SourceScopeFingerprint!,
            input.SenderGroupKey,
            input.BatchId);

        if (input.IsQuietOrFocusSuppressed)
        {
            return new(false, false, dedupKey, "Cleanup completed silently", "suppressed_by_quiet_or_focus_policy");
        }

        var summary = input.AttentionCount > 0
            ? $"Mailbox cleanup needs review ({input.AttentionCount} item(s))"
            : $"Mailbox cleanup completed ({input.ResolvedCount} of {input.RequestedCount} item(s))";
        return new(true, false, dedupKey, summary, null);
    }

    public static string ComputeDeduplicationKey(
        string accountId,
        string accountIncarnationId,
        string sourceScopeFingerprint,
        string senderGroupKey,
        string batchId)
    {
        if (!IsBoundedNonControl(accountId) ||
            !IsCanonicalNonEmptyGuid(accountIncarnationId) ||
            !IsBoundedNonControl(sourceScopeFingerprint) ||
            !IsBoundedNonControl(senderGroupKey) ||
            !IsBoundedNonControl(batchId))
        {
            throw new ArgumentException("Canonical bounded notification identity fields are required.");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(DomainPrefix);
        WriteText(hash, accountId);
        WriteText(hash, accountIncarnationId);
        WriteText(hash, sourceScopeFingerprint);
        WriteText(hash, senderGroupKey);
        WriteText(hash, batchId);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool IsBoundedNonControl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= MaximumFieldCharacters &&
        string.Equals(value.Trim(), value, StringComparison.Ordinal) &&
        !value.Any(char.IsControl);

    private static bool IsCanonicalNonEmptyGuid(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.Length is 32 or 36 &&
        Guid.TryParse(value, out var parsed) &&
        parsed != Guid.Empty;

    private static void WriteText(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
        hash.AppendData(len);
        hash.AppendData(bytes);
    }
}
