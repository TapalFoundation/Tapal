// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tapal.App.Services;

internal enum CredentialRegistryV1ObservationStatus
{
    AbsentExactKey = 0,
    AuthenticatedActive = 1,
    AuthenticatedUpgradePending = 2,
    HeldUnsupportedOrCorrupt = 3,
    HeldConfigurationMismatch = 4
}

public enum CredentialSelectionTransitionKind
{
    InitialSelection = 0,
    ReconnectSameIdentity = 1,
    ProfileOrAuthChange = 2,
    UsernameOrPrincipalChange = 3,
    AccountRecreation = 4,
    MergeRoute = 5
}

internal sealed record CredentialRegistryV1Observation(
    CredentialRegistryV1ObservationStatus Status,
    string? AuthorityEpoch,
    ulong? Revision,
    string? DomainSeparatedDigest,
    bool MutatedStorage,
    string? RedactedDiagnosticCode);

public sealed record CredentialSelectionTransitionVerdict(
    bool IsAllowedWithoutExplicitReset,
    bool RequiresReviewedReselection,
    string? HoldCode);

/// <summary>
/// Non-mutating authenticated registry-v1 observation and participating/linked
/// credential selection reconciliation policy (<c>L1826</c>, <c>L1833</c>).
/// Never creates directories, keys, or promoted configuration revisions.
/// </summary>
internal static class AccountCredentialRegistryV1ObserverPolicy
{
    private static readonly byte[] ObservationDomain = "Tapal.AccountCredentialRegistryV1.Observation.v1\0"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static CredentialRegistryV1Observation ObserveCanonicalPayload(
        ReadOnlyMemory<byte>? payload,
        AccountConfigurationExactSchema2Observation configObservation,
        string? expectedDomainDigest = null)
    {
        if (configObservation.Status == AccountConfigurationExactSchema2ObservationStatus.HeldForReview)
        {
            return new(
                CredentialRegistryV1ObservationStatus.HeldConfigurationMismatch,
                null,
                null,
                null,
                MutatedStorage: false,
                RedactedDiagnosticCode: "config_observation_held_for_review");
        }

        if (payload is null)
        {
            return configObservation.Status == AccountConfigurationExactSchema2ObservationStatus.MissingUnproven
                ? new(CredentialRegistryV1ObservationStatus.AbsentExactKey, null, null, null, false, "registry_exact_key_absent")
                : new(CredentialRegistryV1ObservationStatus.AbsentExactKey, null, null, null, false, "registry_absent_with_authenticated_config");
        }

        try
        {
            AccountCredentialRegistryV1Codec.RequireCanonicalRegistryForObservation(payload.Value);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or NotSupportedException)
        {
            return new(
                CredentialRegistryV1ObservationStatus.HeldUnsupportedOrCorrupt,
                null,
                null,
                null,
                MutatedStorage: false,
                RedactedDiagnosticCode: "registry_canonical_validation_failed");
        }

        var domainDigest = ComputeDomainSeparatedDigest(payload.Value.Span);
        if (expectedDomainDigest is not null && !FixedDigestEquals(domainDigest, expectedDomainDigest))
        {
            return new(
                CredentialRegistryV1ObservationStatus.HeldUnsupportedOrCorrupt,
                null,
                null,
                domainDigest,
                MutatedStorage: false,
                RedactedDiagnosticCode: "registry_domain_digest_mismatch");
        }

        using var doc = JsonDocument.Parse(payload.Value, new JsonDocumentOptions { MaxDepth = 12 });
        var root = doc.RootElement;
        var phase = root.GetProperty("phase").GetString();
        var epoch = root.GetProperty("authorityEpoch").GetString();
        var revision = root.GetProperty("revision").GetUInt64();
        var configuration = root.GetProperty("configuration");
        var docRevision = configuration.GetProperty("documentRevision").GetString();
        var payloadDigest = configuration.GetProperty("payloadDigest").GetString();
        var configSchemaVersion = configuration.GetProperty("schemaVersion").GetUInt64();

        if (string.Equals(phase, "upgradePending", StringComparison.Ordinal))
        {
            if (configSchemaVersion != 2)
            {
                return new(
                    CredentialRegistryV1ObservationStatus.HeldConfigurationMismatch,
                    epoch,
                    revision,
                    domainDigest,
                    MutatedStorage: false,
                    RedactedDiagnosticCode: "upgrade_pending_expected_config_schema_2");
            }

            if (configObservation.Status == AccountConfigurationExactSchema2ObservationStatus.AuthenticatedSchema2 &&
                (!string.Equals(configObservation.DocumentRevision, docRevision, StringComparison.Ordinal) ||
                 !string.Equals(configObservation.PayloadDigest, payloadDigest, StringComparison.Ordinal)))
            {
                return new(
                    CredentialRegistryV1ObservationStatus.HeldConfigurationMismatch,
                    epoch,
                    revision,
                    domainDigest,
                    MutatedStorage: false,
                    RedactedDiagnosticCode: "upgrade_pending_config_digest_mismatch");
            }

            return new(
                CredentialRegistryV1ObservationStatus.AuthenticatedUpgradePending,
                epoch,
                revision,
                domainDigest,
                MutatedStorage: false,
                RedactedDiagnosticCode: null);
        }

        if (!string.Equals(phase, "active", StringComparison.Ordinal) || configSchemaVersion != 3)
        {
            return new(
                CredentialRegistryV1ObservationStatus.HeldUnsupportedOrCorrupt,
                epoch,
                revision,
                domainDigest,
                MutatedStorage: false,
                RedactedDiagnosticCode: "unexpected_active_registry_config_schema");
        }

        return new(
            CredentialRegistryV1ObservationStatus.AuthenticatedActive,
            epoch,
            revision,
            domainDigest,
            MutatedStorage: false,
            RedactedDiagnosticCode: null);
    }

    internal static string ComputeDomainSeparatedDigest(ReadOnlySpan<byte> canonicalPayload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(ObservationDomain);
        hash.AppendData(canonicalPayload);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static CredentialSelectionTransitionVerdict EvaluateSelectionTransition(
        CredentialSelectionTransitionKind transition,
        string accountId,
        string? existingIncarnationId,
        string? candidateIncarnationId,
        string existingProfileId,
        string candidateProfileId,
        string existingAuthKind,
        string candidateAuthKind,
        string existingPrincipalKey,
        string candidatePrincipalKey)
    {
        if (!Enum.IsDefined(transition) ||
            string.IsNullOrWhiteSpace(accountId) ||
            string.IsNullOrWhiteSpace(candidateProfileId) ||
            string.IsNullOrWhiteSpace(candidateAuthKind) ||
            string.IsNullOrWhiteSpace(candidatePrincipalKey))
        {
            return new(false, true, "malformed_credential_transition_input");
        }

        if (transition == CredentialSelectionTransitionKind.InitialSelection)
        {
            return string.IsNullOrWhiteSpace(candidateIncarnationId)
                ? new(false, true, "missing_initial_account_incarnation")
                : new(true, false, null);
        }

        if (transition == CredentialSelectionTransitionKind.ReconnectSameIdentity)
        {
            if (string.IsNullOrWhiteSpace(existingIncarnationId) ||
                !string.Equals(existingIncarnationId, candidateIncarnationId, StringComparison.Ordinal) ||
                !string.Equals(existingProfileId, candidateProfileId, StringComparison.Ordinal) ||
                !string.Equals(existingAuthKind, candidateAuthKind, StringComparison.Ordinal) ||
                !string.Equals(existingPrincipalKey, candidatePrincipalKey, StringComparison.Ordinal))
            {
                return new(false, true, "reconnect_identity_or_profile_changed");
            }

            return new(true, false, null);
        }

        return transition switch
        {
            CredentialSelectionTransitionKind.ProfileOrAuthChange => new(false, true, "profile_or_auth_change_requires_reviewed_reselection"),
            CredentialSelectionTransitionKind.UsernameOrPrincipalChange => new(false, true, "username_or_principal_change_requires_reviewed_reselection"),
            CredentialSelectionTransitionKind.AccountRecreation => new(false, true, "account_recreation_cannot_reuse_prior_selection"),
            CredentialSelectionTransitionKind.MergeRoute => new(false, true, "merge_route_requires_reviewed_reselection"),
            _ => new(false, true, "unsupported_credential_transition")
        };
    }

    /// <summary>
    /// Full participating/linked identity and first-selection transition reconciliation (<c>L1826</c>):
    /// validates old and proposed typed configuration, prior-anchored transition evidence, codec matrix
    /// non-relaxation, non-inference from absent state, and explicit unsupported merge disposition.
    /// </summary>
    internal static CredentialSelectionTransitionVerdict ReconcileCredentialSelectionTransition(
        CredentialSelectionTransitionEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        var baseVerdict = EvaluateSelectionTransition(
            evidence.Transition,
            evidence.AccountId,
            evidence.ExistingIncarnationId,
            evidence.CandidateIncarnationId,
            evidence.ExistingProfileId,
            evidence.CandidateProfileId,
            evidence.ExistingAuthKind,
            evidence.CandidateAuthKind,
            evidence.ExistingPrincipalKey,
            evidence.CandidatePrincipalKey);

        if (evidence.RelaxesCodecMatrix)
        {
            return new(false, true, "codec_matrix_relaxation_forbidden");
        }

        if (evidence.RegistryObservation.Status is CredentialRegistryV1ObservationStatus.HeldUnsupportedOrCorrupt
            or CredentialRegistryV1ObservationStatus.HeldConfigurationMismatch)
        {
            return new(false, true, evidence.RegistryObservation.RedactedDiagnosticCode ?? "registry_state_held");
        }

        if (evidence.Transition == CredentialSelectionTransitionKind.MergeRoute)
        {
            return new(
                false,
                true,
                evidence.HasPriorAnchoredTransitionEvidence
                    ? "merge_route_requires_reviewed_reselection"
                    : "merge_route_unsupported_without_prior_anchor");
        }

        if (evidence.Transition == CredentialSelectionTransitionKind.InitialSelection)
        {
            if (evidence.InferredFreshIncarnationFromMissingState &&
                evidence.RegistryObservation.Status == CredentialRegistryV1ObservationStatus.AbsentExactKey)
            {
                return new(false, true, "cannot_infer_fresh_incarnation_from_missing_state");
            }

            return baseVerdict;
        }

        if (evidence.Transition == CredentialSelectionTransitionKind.ReconnectSameIdentity)
        {
            if (!baseVerdict.IsAllowedWithoutExplicitReset)
                return baseVerdict;

            if (!evidence.HasPriorAnchoredTransitionEvidence ||
                !evidence.HasTypedOldAndProposedConfigurations)
            {
                return new(false, true, "missing_prior_anchored_transition_evidence");
            }

            return new(true, false, null);
        }

        if (evidence.Transition is CredentialSelectionTransitionKind.ProfileOrAuthChange
            or CredentialSelectionTransitionKind.UsernameOrPrincipalChange)
        {
            if (!evidence.HasTypedOldAndProposedConfigurations ||
                !evidence.HasPriorAnchoredTransitionEvidence)
            {
                return new(false, true, "missing_old_proposed_config_or_prior_anchor");
            }

            return new(
                IsAllowedWithoutExplicitReset: false,
                RequiresReviewedReselection: true,
                HoldCode: evidence.Transition == CredentialSelectionTransitionKind.ProfileOrAuthChange
                    ? "profile_or_auth_change_reviewed_transition_required"
                    : "username_or_principal_change_reviewed_transition_required");
        }

        if (evidence.Transition == CredentialSelectionTransitionKind.AccountRecreation)
        {
            if (string.IsNullOrWhiteSpace(evidence.CandidateIncarnationId) ||
                string.Equals(evidence.ExistingIncarnationId, evidence.CandidateIncarnationId, StringComparison.Ordinal))
            {
                return new(false, true, "account_recreation_requires_distinct_incarnation");
            }

            if (!evidence.HasPriorAnchoredTransitionEvidence)
            {
                return new(false, true, "account_recreation_requires_prior_removal_witness");
            }

            return new(false, true, "account_recreation_reviewed_reselection_required");
        }

        return baseVerdict;
    }

    private static bool FixedDigestEquals(string computed, string expected)
    {
        if (expected.Length != 64 || !expected.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            return false;
        }

        var left = StrictUtf8.GetBytes(computed);
        var right = StrictUtf8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}

internal sealed record CredentialSelectionTransitionEvidence(
    CredentialSelectionTransitionKind Transition,
    string AccountId,
    string? ExistingIncarnationId,
    string? CandidateIncarnationId,
    string ExistingProfileId,
    string CandidateProfileId,
    string ExistingAuthKind,
    string CandidateAuthKind,
    string ExistingPrincipalKey,
    string CandidatePrincipalKey,
    CredentialRegistryV1Observation RegistryObservation,
    bool HasTypedOldAndProposedConfigurations,
    bool HasPriorAnchoredTransitionEvidence,
    bool InferredFreshIncarnationFromMissingState = false,
    bool RelaxesCodecMatrix = false);
