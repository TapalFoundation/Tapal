// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Release;

public enum PublicExportSignerKind
{
    SameUidLocalKey = 0,
    HashChainOnly = 1,
    DistinctPrincipalVerifiedSigner = 2
}

public enum PublicExportJournalTrustDisposition
{
    AdmittedDistinctSignerAndWitness = 0,
    HeldSameUidSignerForbidden = 1,
    HeldHashChainOnlyInsufficient = 2,
    HeldMissingExternalWitnessHead = 3,
    HeldNonMonotonicOrRollbackHead = 4,
    HeldDigestOrSignatureInvalid = 5,
    HeldSignerOutageOrRevokedKey = 6
}

public sealed record PublicExportJournalTrustRequest(
    PublicExportSignerKind SignerKind,
    string ExporterPrincipalId,
    string SignerPrincipalId,
    string SigningKeyId,
    bool IsSigningKeyRevokedOrUnavailable,
    bool HasOriginalVolumeReadbackVerification,
    string? ExternalWitnessAnchorId,
    long PreviousWitnessedSequence,
    long CurrentHeadSequence,
    string CanonicalReservationSha256,
    string OrderedEventHeadSha256,
    string FinalManifestSha256,
    string DetachedSignature);

public sealed record PublicExportJournalTrustVerdict(
    PublicExportJournalTrustDisposition Disposition,
    bool IsAuthenticatedAllowed,
    string? HoldReason);

/// <summary>
/// Enforces Tapal's distinct-signer + externally witnessed monotonic head trust model before
/// enabling <c>journal-authenticated</c> public-export claims (<c>L1973</c>). Refuses same-UID keys,
/// hash chains alone, unverified volume readback, key outage/revocation, and head rollbacks.
/// </summary>
public static class PublicExportJournalTrustPolicy
{
    public static PublicExportJournalTrustVerdict Evaluate(PublicExportJournalTrustRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.SignerKind == PublicExportSignerKind.HashChainOnly)
        {
            return new(
                PublicExportJournalTrustDisposition.HeldHashChainOnlyInsufficient,
                IsAuthenticatedAllowed: false,
                HoldReason: "hash_chain_alone_is_insufficient_for_journal_authenticated");
        }

        if (request.SignerKind == PublicExportSignerKind.SameUidLocalKey ||
            string.IsNullOrWhiteSpace(request.ExporterPrincipalId) ||
            string.IsNullOrWhiteSpace(request.SignerPrincipalId) ||
            string.Equals(request.ExporterPrincipalId.Trim(), request.SignerPrincipalId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new(
                PublicExportJournalTrustDisposition.HeldSameUidSignerForbidden,
                IsAuthenticatedAllowed: false,
                HoldReason: "same_uid_readable_key_cannot_authenticate_public_export_journal");
        }

        if (request.SignerKind != PublicExportSignerKind.DistinctPrincipalVerifiedSigner)
        {
            return new(
                PublicExportJournalTrustDisposition.HeldDigestOrSignatureInvalid,
                IsAuthenticatedAllowed: false,
                HoldReason: "unsupported_public_export_signer_kind");
        }

        if (string.IsNullOrWhiteSpace(request.SigningKeyId) || request.IsSigningKeyRevokedOrUnavailable)
        {
            return new(
                PublicExportJournalTrustDisposition.HeldSignerOutageOrRevokedKey,
                IsAuthenticatedAllowed: false,
                HoldReason: "distinct_signer_key_revoked_or_outage");
        }

        if (!request.HasOriginalVolumeReadbackVerification ||
            string.IsNullOrWhiteSpace(request.ExternalWitnessAnchorId))
        {
            return new(
                PublicExportJournalTrustDisposition.HeldMissingExternalWitnessHead,
                IsAuthenticatedAllowed: false,
                HoldReason: "missing_external_witness_anchor_or_original_volume_readback");
        }

        if (request.PreviousWitnessedSequence < 0 ||
            request.CurrentHeadSequence <= request.PreviousWitnessedSequence)
        {
            return new(
                PublicExportJournalTrustDisposition.HeldNonMonotonicOrRollbackHead,
                IsAuthenticatedAllowed: false,
                HoldReason: "external_witness_head_is_non_monotonic_or_rolled_back");
        }

        if (!IsLowerHexSha256(request.CanonicalReservationSha256) ||
            !IsLowerHexSha256(request.OrderedEventHeadSha256) ||
            !IsLowerHexSha256(request.FinalManifestSha256) ||
            string.IsNullOrWhiteSpace(request.DetachedSignature))
        {
            return new(
                PublicExportJournalTrustDisposition.HeldDigestOrSignatureInvalid,
                IsAuthenticatedAllowed: false,
                HoldReason: "invalid_reservation_event_head_manifest_digest_or_signature");
        }

        return new(
            PublicExportJournalTrustDisposition.AdmittedDistinctSignerAndWitness,
            IsAuthenticatedAllowed: true,
            HoldReason: null);
    }

    private static bool IsLowerHexSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}
