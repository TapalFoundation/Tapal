// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

public sealed record PreparedSendCredentialProvenance(
    string OperationId,
    string AccountId,
    string AccountIncarnationId,
    string WriterGeneration,
    string ProviderProfileId,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName,
    string BaseSecretName,
    string? PrincipalFingerprint = null,
    string? ScheduledSendToken = null);

public enum PreparedSendContinuationDisposition
{
    AllowExactContinuation = 0,
    HoldRequireReviewAndCopy = 1,
    RefuseMalformed = 2
}

public sealed record PreparedSendContinuationVerdict(
    PreparedSendContinuationDisposition Disposition,
    bool RetainOriginalMarker,
    string? ProvenanceDigest,
    string? Reason);

/// <summary>
/// Durable selected-credential provenance verification for prepared Undo Send and
/// scheduled Send recovery (<c>L2605</c>). Credential or incarnation drift holds
/// automatic continuation for copy/review while preserving the original marker.
/// </summary>
public static class PreparedSendCredentialProvenancePolicy
{
    private const int MaximumFieldCharacters = 4096;
    private static readonly byte[] DomainPrefix = "Tapal.PreparedSendCredentialProvenance.v1\0"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string ComputeProvenanceDigest(PreparedSendCredentialProvenance provenance)
    {
        ArgumentNullException.ThrowIfNull(provenance);
        if (!TryValidate(provenance, out var reason))
        {
            throw new ArgumentException(reason ?? "Invalid prepared-send credential provenance.", nameof(provenance));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(DomainPrefix);
        WriteText(hash, provenance.OperationId);
        WriteText(hash, provenance.AccountId);
        WriteText(hash, provenance.AccountIncarnationId);
        WriteText(hash, provenance.WriterGeneration);
        WriteText(hash, provenance.ProviderProfileId);
        WriteInt32(hash, (int)provenance.AuthenticationKind);
        WriteText(hash, provenance.CredentialUserName);
        WriteText(hash, provenance.BaseSecretName);
        WriteOptionalText(hash, provenance.PrincipalFingerprint);
        WriteOptionalText(hash, provenance.ScheduledSendToken);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static PreparedSendContinuationVerdict EvaluateRecoveryContinuation(
        PreparedSendCredentialProvenance original,
        string? expectedDigest,
        PreparedSendCredentialProvenance? currentSelected)
    {
        ArgumentNullException.ThrowIfNull(original);

        if (!TryValidate(original, out var originalReason))
        {
            return new(PreparedSendContinuationDisposition.RefuseMalformed, true, null, originalReason);
        }

        if (!IsLowerHexDigest(expectedDigest))
        {
            return new(PreparedSendContinuationDisposition.RefuseMalformed, true, null, "malformed_expected_provenance_digest");
        }

        var originalDigest = ComputeProvenanceDigest(original);
        if (!FixedEqualsUtf8(originalDigest, expectedDigest!))
        {
            return new(
                PreparedSendContinuationDisposition.HoldRequireReviewAndCopy,
                RetainOriginalMarker: true,
                ProvenanceDigest: originalDigest,
                Reason: "original_provenance_digest_mismatch");
        }

        if (currentSelected is null)
        {
            return new(
                PreparedSendContinuationDisposition.HoldRequireReviewAndCopy,
                RetainOriginalMarker: true,
                ProvenanceDigest: originalDigest,
                Reason: "selected_account_or_credential_absent");
        }

        if (!TryValidate(currentSelected, out var currentReason))
        {
            return new(
                PreparedSendContinuationDisposition.HoldRequireReviewAndCopy,
                RetainOriginalMarker: true,
                ProvenanceDigest: originalDigest,
                Reason: currentReason ?? "malformed_current_selected_credential");
        }

        if (!SameCredentialProvenance(original, currentSelected))
        {
            return new(
                PreparedSendContinuationDisposition.HoldRequireReviewAndCopy,
                RetainOriginalMarker: true,
                ProvenanceDigest: originalDigest,
                Reason: "credential_or_account_generation_changed");
        }

        return new(
            PreparedSendContinuationDisposition.AllowExactContinuation,
            RetainOriginalMarker: true,
            ProvenanceDigest: originalDigest,
            Reason: null);
    }

    private static bool SameCredentialProvenance(
        PreparedSendCredentialProvenance left,
        PreparedSendCredentialProvenance right) =>
        string.Equals(left.AccountId, right.AccountId, StringComparison.Ordinal) &&
        string.Equals(left.AccountIncarnationId, right.AccountIncarnationId, StringComparison.Ordinal) &&
        string.Equals(left.WriterGeneration, right.WriterGeneration, StringComparison.Ordinal) &&
        string.Equals(left.ProviderProfileId, right.ProviderProfileId, StringComparison.Ordinal) &&
        left.AuthenticationKind == right.AuthenticationKind &&
        string.Equals(left.CredentialUserName, right.CredentialUserName, StringComparison.Ordinal) &&
        string.Equals(left.BaseSecretName, right.BaseSecretName, StringComparison.Ordinal) &&
        string.Equals(left.PrincipalFingerprint, right.PrincipalFingerprint, StringComparison.Ordinal);

    private static bool TryValidate(PreparedSendCredentialProvenance value, out string? reason)
    {
        if (!IsBoundedNonControl(value.OperationId) ||
            !IsBoundedNonControl(value.AccountId) ||
            !IsCanonicalGuid(value.AccountIncarnationId) ||
            !IsCanonicalGuid(value.WriterGeneration) ||
            !IsBoundedNonControl(value.ProviderProfileId) ||
            !Enum.IsDefined(value.AuthenticationKind) ||
            !IsBoundedNonControl(value.CredentialUserName) ||
            !IsBoundedNonControl(value.BaseSecretName))
        {
            reason = "malformed_credential_provenance_field";
            return false;
        }

        if (value.PrincipalFingerprint is not null && !IsBoundedNonControl(value.PrincipalFingerprint))
        {
            reason = "malformed_principal_fingerprint";
            return false;
        }

        if (value.ScheduledSendToken is not null && !ScheduledSendIdentity.IsCanonicalId(value.ScheduledSendToken))
        {
            reason = "noncanonical_scheduled_send_token";
            return false;
        }

        reason = null;
        return true;
    }

    private static bool FixedEqualsUtf8(string left, string right)
    {
        var a = StrictUtf8.GetBytes(left);
        var b = StrictUtf8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static bool IsBoundedNonControl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= MaximumFieldCharacters &&
        string.Equals(value.Trim(), value, StringComparison.Ordinal) &&
        !value.Any(char.IsControl);

    private static bool IsCanonicalGuid(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.Length is 32 or 36 &&
        Guid.TryParse(value, out var parsed) &&
        parsed != Guid.Empty;

    private static bool IsLowerHexDigest(string? value) =>
        value is { Length: 64 } &&
        value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void WriteInt32(IncrementalHash hash, int value)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, value);
        hash.AppendData(len);
    }

    private static void WriteOptionalText(IncrementalHash hash, string? value)
    {
        if (value is null)
        {
            WriteInt32(hash, -1);
            return;
        }
        WriteText(hash, value);
    }

    private static void WriteText(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        WriteInt32(hash, bytes.Length);
        hash.AppendData(bytes);
    }
}
