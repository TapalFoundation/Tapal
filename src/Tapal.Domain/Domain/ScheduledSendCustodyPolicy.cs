// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

public enum ScheduledSendSidecarDisposition
{
    CanonicalActive37Bytes = 0,
    LegacyBackfillRawRetained = 1,
    InvalidOrOversizedHeld = 2
}

public static class ScheduledSendSidecarRetentionPolicy
{
    public const int CanonicalAsciiLength = 37;
    public const int MaximumLegacySidecarBytes = 16 * 1024;

    public static ScheduledSendSidecarDisposition ClassifySidecarId(string? rowId)
    {
        if (string.IsNullOrWhiteSpace(rowId))
            return ScheduledSendSidecarDisposition.InvalidOrOversizedHeld;

        if (ScheduledSendIdentity.IsCanonicalId(rowId))
            return ScheduledSendSidecarDisposition.CanonicalActive37Bytes;

        var utf8Bytes = Encoding.UTF8.GetByteCount(rowId);
        return utf8Bytes <= MaximumLegacySidecarBytes
            ? ScheduledSendSidecarDisposition.LegacyBackfillRawRetained
            : ScheduledSendSidecarDisposition.InvalidOrOversizedHeld;
    }

    public static string CreateScrubbedNonReuseWitness(string rawId, byte[] profilePepper)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawId);
        ArgumentNullException.ThrowIfNull(profilePepper);
        if (profilePepper.Length < 16)
            throw new ArgumentException("Profile witness pepper must be at least 16 bytes.", nameof(profilePepper));

        var rawBytes = Encoding.UTF8.GetBytes(rawId);
        using var hmac = new HMACSHA256(profilePepper);
        return "scrubbed-send-v1:" + Convert.ToHexString(hmac.ComputeHash(rawBytes)).ToLowerInvariant();
    }
}

public enum ScheduledSendContinuationDisposition
{
    AdmittedExactProvenance = 0,
    HeldCredentialOrGenerationMismatch = 1
}

public sealed record ScheduledSendCredentialProvenance(
    string AccountId,
    string AccountIncarnationId,
    string ProviderPrincipal,
    string SecretName,
    long WriterGeneration);

public sealed record ScheduledSendContinuationDecision(
    ScheduledSendContinuationDisposition Disposition,
    bool AllowsAutomaticContinuation,
    string? HoldReason);

/// <summary>
/// Requires exact original account, incarnation, provider principal, secret name, and
/// writer generation before automatically resuming absent-row Undo Send / Send Later work.
/// </summary>
public static class ScheduledSendCredentialProvenanceGuard
{
    public static ScheduledSendContinuationDecision EvaluateContinuation(
        ScheduledSendCredentialProvenance original,
        ScheduledSendCredentialProvenance current)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(current);

        if (string.IsNullOrWhiteSpace(original.SecretName) ||
            original.WriterGeneration <= 0 ||
            !string.Equals(original.AccountId, current.AccountId, StringComparison.Ordinal) ||
            !string.Equals(original.AccountIncarnationId, current.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(original.ProviderPrincipal, current.ProviderPrincipal, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(original.SecretName, current.SecretName, StringComparison.Ordinal) ||
            original.WriterGeneration != current.WriterGeneration)
        {
            return new(
                ScheduledSendContinuationDisposition.HeldCredentialOrGenerationMismatch,
                AllowsAutomaticContinuation: false,
                "Prepared send credential provenance or writer generation changed; holding automatic replay for explicit user review or copy.");
        }

        return new(ScheduledSendContinuationDisposition.AdmittedExactProvenance, true, null);
    }
}
