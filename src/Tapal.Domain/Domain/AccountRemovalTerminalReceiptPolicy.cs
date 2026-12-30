// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

public enum AccountRemovalTerminalMode
{
    DeleteLocalData = 0,
    KeepLocalArchive = 1
}

public enum AccountRemovalComponentStatus
{
    MissingUnproven = 0,
    HeldForReview = 1,
    VerifiedComplete = 2
}

public sealed record AccountRemovalComponentReceipts(
    AccountRemovalComponentStatus SqlStatus,
    string? SqlEvidenceDigest,
    AccountRemovalComponentStatus PopStatus,
    string? PopEvidenceDigest,
    AccountRemovalComponentStatus CredentialStatus,
    string? CredentialEvidenceDigest,
    AccountRemovalComponentStatus PhotoStatus,
    string? PhotoEvidenceDigest,
    AccountRemovalComponentStatus PrivateStorageStatus,
    string? PrivateStorageEvidenceDigest,
    bool HasLegacySampleOrForeignAssociationHold = false);

public sealed record AccountRemovalTerminalCandidate(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalTerminalMode Mode,
    string? AccountIncarnationId,
    string ReviewedProviderProfileId,
    string ReviewedPrimaryAddress,
    MailProviderKind? ReviewedProviderKind,
    string ReviewedWriterGeneration,
    string RemovalWriterGeneration,
    string WitnessProviderProfileId,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName,
    string SecretName,
    bool HasPrincipalSnapshot,
    MicrosoftOAuthPrincipal? MicrosoftPrincipal,
    GoogleOAuthPrincipal? GooglePrincipal,
    DateTimeOffset CompletedAtUtc);

public sealed record AccountRemovalTerminalReceiptVerdict(
    bool CanPublishTerminalReceipt,
    bool IsCompletionVerified,
    bool HeldForReview,
    string? SealedCompletionDigest,
    string? RefusalReason);

/// <summary>
/// Pure cross-store admission and sealed digest verification for terminal account-removal
/// configuration receipts (<c>L1796</c>, <c>L1859</c>, <c>L1860</c>, <c>L1866</c>).
/// Legacy receipts missing reviewed provider kind or principal snapshots remain held.
/// </summary>
public static class AccountRemovalTerminalReceiptPolicy
{
    private const int MaximumFieldCharacters = 4096;
    private static readonly byte[] DomainPrefix = "Tapal.AccountRemovalTerminalReceipt.v1\0"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static AccountRemovalTerminalReceiptVerdict EvaluatePublicationAdmission(
        AccountRemovalTerminalCandidate candidate,
        AccountRemovalComponentReceipts components)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(components);

        if (!TryValidateCandidate(candidate, out var candidateRefusal))
        {
            return new(false, false, true, null, candidateRefusal);
        }

        if (components.HasLegacySampleOrForeignAssociationHold)
        {
            return new(false, false, true, null, "legacy_sample_or_foreign_association_hold");
        }

        if (components.SqlStatus != AccountRemovalComponentStatus.VerifiedComplete ||
            !IsLowerHexDigest(components.SqlEvidenceDigest) ||
            components.PopStatus != AccountRemovalComponentStatus.VerifiedComplete ||
            !IsLowerHexDigest(components.PopEvidenceDigest) ||
            components.CredentialStatus != AccountRemovalComponentStatus.VerifiedComplete ||
            !IsLowerHexDigest(components.CredentialEvidenceDigest) ||
            components.PhotoStatus != AccountRemovalComponentStatus.VerifiedComplete ||
            !IsLowerHexDigest(components.PhotoEvidenceDigest) ||
            components.PrivateStorageStatus != AccountRemovalComponentStatus.VerifiedComplete ||
            !IsLowerHexDigest(components.PrivateStorageEvidenceDigest))
        {
            return new(false, false, true, null, "incomplete_or_held_component_receipt");
        }

        var digest = ComputeCompletionEvidenceDigest(candidate, components);
        return new(true, true, false, digest, null);
    }

    public static AccountRemovalTerminalReceiptVerdict VerifySealedReceipt(
        AccountRemovalTerminalCandidate expectedPending,
        AccountRemovalTerminalCandidate persistedReceipt,
        AccountRemovalComponentReceipts components,
        string? persistedDigest)
    {
        ArgumentNullException.ThrowIfNull(expectedPending);
        ArgumentNullException.ThrowIfNull(persistedReceipt);
        ArgumentNullException.ThrowIfNull(components);

        var admission = EvaluatePublicationAdmission(persistedReceipt, components);
        if (!admission.CanPublishTerminalReceipt || admission.SealedCompletionDigest is null)
        {
            return admission;
        }

        if (!TryValidateCandidate(expectedPending, out var expectedRefusal))
        {
            return new(false, false, true, null, expectedRefusal);
        }

        if (!SameReviewedOperation(expectedPending, persistedReceipt))
        {
            return new(false, false, true, null, "terminal_receipt_identity_mismatch");
        }

        if (persistedDigest is null || !IsLowerHexDigest(persistedDigest))
        {
            return new(false, false, true, null, "malformed_sealed_completion_digest");
        }

        var computedBytes = StrictUtf8.GetBytes(admission.SealedCompletionDigest);
        var persistedBytes = StrictUtf8.GetBytes(persistedDigest);
        if (computedBytes.Length != persistedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(computedBytes, persistedBytes))
        {
            return new(false, false, true, null, "sealed_completion_digest_mismatch");
        }

        return new(true, true, false, admission.SealedCompletionDigest, null);
    }

    public static string ComputeCompletionEvidenceDigest(
        AccountRemovalTerminalCandidate candidate,
        AccountRemovalComponentReceipts components)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(components);
        if (!TryValidateCandidate(candidate, out var refusal))
        {
            throw new InvalidOperationException(refusal ?? "Invalid terminal receipt candidate.");
        }

        if (!IsLowerHexDigest(components.SqlEvidenceDigest) ||
            !IsLowerHexDigest(components.PopEvidenceDigest) ||
            !IsLowerHexDigest(components.CredentialEvidenceDigest) ||
            !IsLowerHexDigest(components.PhotoEvidenceDigest) ||
            !IsLowerHexDigest(components.PrivateStorageEvidenceDigest))
        {
            throw new InvalidOperationException("All component evidence digests must be canonical SHA-256 hex.");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(DomainPrefix);
        WriteText(hash, candidate.AccountId);
        WriteText(hash, candidate.OperationId.ToString("N"));
        WriteText(hash, candidate.LocalGeneration);
        WriteInt32(hash, (int)candidate.Mode);
        WriteOptionalText(hash, candidate.AccountIncarnationId);
        WriteText(hash, candidate.ReviewedProviderProfileId);
        WriteText(hash, candidate.ReviewedPrimaryAddress);
        WriteInt32(hash, (int)candidate.ReviewedProviderKind!.Value);
        WriteText(hash, candidate.ReviewedWriterGeneration);
        WriteText(hash, candidate.RemovalWriterGeneration);
        WriteText(hash, candidate.WitnessProviderProfileId);
        WriteInt32(hash, (int)candidate.AuthenticationKind);
        WriteText(hash, candidate.CredentialUserName);
        WriteText(hash, candidate.SecretName);
        WriteOptionalText(hash, candidate.MicrosoftPrincipal?.TenantId);
        WriteOptionalText(hash, candidate.MicrosoftPrincipal?.UserObjectId);
        WriteOptionalText(hash, candidate.MicrosoftPrincipal?.Issuer);
        WriteOptionalText(hash, candidate.MicrosoftPrincipal?.PairwiseSubject);
        WriteOptionalText(hash, candidate.GooglePrincipal?.Issuer);
        WriteOptionalText(hash, candidate.GooglePrincipal?.Subject);
        WriteInt64(hash, candidate.CompletedAtUtc.ToUniversalTime().Ticks);
        WriteInt32(hash, (int)components.SqlStatus);
        WriteText(hash, components.SqlEvidenceDigest!);
        WriteInt32(hash, (int)components.PopStatus);
        WriteText(hash, components.PopEvidenceDigest!);
        WriteInt32(hash, (int)components.CredentialStatus);
        WriteText(hash, components.CredentialEvidenceDigest!);
        WriteInt32(hash, (int)components.PhotoStatus);
        WriteText(hash, components.PhotoEvidenceDigest!);
        WriteInt32(hash, (int)components.PrivateStorageStatus);
        WriteText(hash, components.PrivateStorageEvidenceDigest!);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool TryValidateCandidate(AccountRemovalTerminalCandidate candidate, out string? refusalReason)
    {
        if (!IsBoundedText(candidate.AccountId) ||
            candidate.OperationId == Guid.Empty ||
            !IsCanonicalGuidString(candidate.LocalGeneration) ||
            !Enum.IsDefined(candidate.Mode) ||
            (candidate.AccountIncarnationId is not null && !IsCanonicalGuidString(candidate.AccountIncarnationId)) ||
            !IsBoundedText(candidate.ReviewedProviderProfileId) ||
            !IsBoundedText(candidate.ReviewedPrimaryAddress) ||
            !IsCanonicalGuidString(candidate.ReviewedWriterGeneration) ||
            !IsCanonicalGuidString(candidate.RemovalWriterGeneration) ||
            !IsBoundedText(candidate.WitnessProviderProfileId) ||
            !Enum.IsDefined(candidate.AuthenticationKind) ||
            !IsBoundedText(candidate.CredentialUserName) ||
            !IsBoundedText(candidate.SecretName) ||
            candidate.CompletedAtUtc == default)
        {
            refusalReason = "malformed_or_unbounded_candidate_fields";
            return false;
        }

        if (candidate.ReviewedProviderKind is null || !Enum.IsDefined(candidate.ReviewedProviderKind.Value))
        {
            refusalReason = "missing_legacy_reviewed_provider_kind_hold";
            return false;
        }

        if (!candidate.HasPrincipalSnapshot)
        {
            refusalReason = "missing_principal_snapshot_hold";
            return false;
        }

        if (candidate.MicrosoftPrincipal is { } ms &&
            (!IsBoundedText(ms.TenantId) || !IsBoundedText(ms.UserObjectId) || !IsBoundedText(ms.Issuer)))
        {
            refusalReason = "malformed_microsoft_principal_snapshot";
            return false;
        }

        if (candidate.GooglePrincipal is { } google && !google.IsValid)
        {
            refusalReason = "malformed_google_principal_snapshot";
            return false;
        }

        refusalReason = null;
        return true;
    }

    private static bool SameReviewedOperation(
        AccountRemovalTerminalCandidate left,
        AccountRemovalTerminalCandidate right) =>
        string.Equals(left.AccountId, right.AccountId, StringComparison.Ordinal) &&
        left.OperationId == right.OperationId &&
        string.Equals(left.LocalGeneration, right.LocalGeneration, StringComparison.Ordinal) &&
        left.Mode == right.Mode &&
        string.Equals(left.AccountIncarnationId, right.AccountIncarnationId, StringComparison.Ordinal) &&
        string.Equals(left.ReviewedProviderProfileId, right.ReviewedProviderProfileId, StringComparison.Ordinal) &&
        string.Equals(left.ReviewedPrimaryAddress, right.ReviewedPrimaryAddress, StringComparison.Ordinal) &&
        left.ReviewedProviderKind == right.ReviewedProviderKind &&
        string.Equals(left.ReviewedWriterGeneration, right.ReviewedWriterGeneration, StringComparison.Ordinal) &&
        string.Equals(left.RemovalWriterGeneration, right.RemovalWriterGeneration, StringComparison.Ordinal) &&
        string.Equals(left.WitnessProviderProfileId, right.WitnessProviderProfileId, StringComparison.Ordinal) &&
        left.AuthenticationKind == right.AuthenticationKind &&
        string.Equals(left.CredentialUserName, right.CredentialUserName, StringComparison.Ordinal) &&
        string.Equals(left.SecretName, right.SecretName, StringComparison.Ordinal) &&
        left.MicrosoftPrincipal == right.MicrosoftPrincipal &&
        left.GooglePrincipal == right.GooglePrincipal;

    private static bool IsBoundedText(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= MaximumFieldCharacters &&
        string.Equals(value.Trim(), value, StringComparison.Ordinal) &&
        !value.Any(char.IsControl);

    private static bool IsCanonicalGuidString(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.Length is 32 or 36 &&
        Guid.TryParse(value, out var parsed) &&
        parsed != Guid.Empty;

    private static bool IsLowerHexDigest(string? value) =>
        value is { Length: 64 } &&
        value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void WriteInt32(IncrementalHash hash, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        hash.AppendData(buffer);
    }

    private static void WriteInt64(IncrementalHash hash, long value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        hash.AppendData(buffer);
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
