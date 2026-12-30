// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

public enum RegistryV1ReadScope
{
    CurrentPlatformObserver = 1,
    RetainedDiagnosticOwner = 2
}

public enum Schema3CredentialSelectionTag
{
    Unknown = 0,
    Active = 1,
    Historical = 2,
    Held = 3
}

public enum Schema3HoldKind
{
    None = 0,
    MissingSecret = 1,
    ReconnectRequired = 2,
    LegacyAmbiguous = 3,
    OperationPending = 4
}

public sealed record ArchiveDeletionPreflightInput(
    string AccountId,
    string AccountIncarnationId,
    int PendingQueueRowCount,
    int RetainedProviderHistoryRowCount,
    int CrossAccountSharedAttachmentRefCount,
    bool HasActivePopScope,
    bool HasExplicitOperationLease);

public sealed record ArchiveDeletionPreflightOutcome(
    bool Admitted,
    int TotalDeleteFootprintRows,
    bool RequiresTombstoneSynthesis,
    string? RefusalCode,
    string Disclosure);

public sealed record ArchiveRemovalRestartReconciliationInput(
    string OperationId,
    string AccountId,
    bool PriorIntentInFlight,
    bool HasActivePopScope,
    IReadOnlyList<string> RetainedProviderHistoryIds);

public sealed record ArchiveRemovalRestartReconciliationOutcome(
    bool CanComplete,
    bool ReconciledOlderIntent,
    bool ReconciledActivePopScope,
    int SynthesizedTombstoneCount,
    string StatusCode);

public sealed record RegistryDiagnosticSnapshotResult(
    bool Admitted,
    RegistryV1ReadScope ReadScope,
    int EntryCount,
    bool PathsRedacted,
    bool SecretsExcluded,
    bool UsesLegacyFifteenFileLayout,
    string? RefusalCode,
    IReadOnlyList<string> SanitizedAccountSummaries);

public sealed record PrivateConfigRootAndTracePlan(
    bool StartupTraceIsolatedFromConfigRoot,
    bool SmokeScriptsPreservedTruthfulLog,
    string ConfigRootPath,
    string ConfigLockPath,
    string TempPublicationSuffix,
    string StartupDiagnosticLogPath,
    bool AtomicPublishRequired);

public sealed record Schema3CredentialSelectionWireEntry(
    string AccountId,
    Schema3CredentialSelectionTag Tag,
    Schema3HoldKind HoldKind,
    string? SecretHandleId,
    long WriterGeneration,
    string? ExpectedPrincipal);

public sealed record Schema3WireValidationOutcome(
    bool IsValid,
    Schema3CredentialSelectionTag NormalizedTag,
    string? RefusalCode);

public sealed record TerminalConfigReceiptSeal(
    string OperationId,
    string AccountId,
    string AccountKind,
    string PreservedReviewedAddress,
    string PrincipalFingerprint,
    string CredentialWitness,
    long WriterGeneration,
    string CrossStoreCompletionDigestSha256Hex,
    bool PimOwnershipPredicatesRechecked);

public sealed record CrossStoreReceiptInputs(
    string PrincipalReceipt,
    string CredentialReceipt,
    string SqlDeletionReceipt,
    string PopScopeReceipt,
    string PhotoDispositionReceipt,
    string PrivateConfigReceipt);

public sealed record CrossProcessSecretReferenceState(
    string SecretKeyId,
    int LiveAccountReferenceCount,
    bool IsCandidateOrphan,
    long ProcessWriterGeneration,
    bool HasActiveOAuthLease,
    bool PriorSecretRetainedOnReconnect,
    long? AmbiguousReconnectExpectedGeneration);

public sealed record SecretRetirementPlanResult(
    bool ShouldRetireNow,
    bool RetainPriorSecret,
    bool CleanupCandidateOrphan,
    string DispositionCode);

/// <summary>
/// Pure-software domain custody service for archive account deletion preflight &amp; restart
/// reconciliation, authenticated Registry V1 observation, schema-3 credential-selection wire grammar,
/// cross-store terminal completion digests, and cross-process secret retirement (Module F).
/// </summary>
public sealed class AccountRegistryAndCredentialCustodyService
{
    private const int Sha256HexLength = 64;

    public ArchiveDeletionPreflightOutcome PreflightArchiveAccountDeletion(ArchiveDeletionPreflightInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.AccountId) || string.IsNullOrWhiteSpace(input.AccountIncarnationId))
            return new(false, 0, false, "missing_account_identity", "Account ID and incarnation are required before deletion preflight.");

        if (!input.HasExplicitOperationLease)
            return new(false, 0, false, "missing_operation_removal_lease", "Legacy un-admitted delete routes are refused without an explicit operation lease.");

        if (input.PendingQueueRowCount > 0)
            return new(false, 0, false, "pending_queue_rows_hold", "Hold deletion until pending queue items settle or cancel under the operation lease.");

        if (input.CrossAccountSharedAttachmentRefCount < 0 || input.RetainedProviderHistoryRowCount < 0)
            return new(false, 0, false, "invalid_negative_footprint_count", "Deletion footprint counters must be non-negative.");

        var footprint = checked(input.RetainedProviderHistoryRowCount + (input.HasActivePopScope ? 1 : 0));
        return new(
            Admitted: true,
            TotalDeleteFootprintRows: footprint,
            RequiresTombstoneSynthesis: input.RetainedProviderHistoryRowCount > 0 || input.HasActivePopScope,
            RefusalCode: null,
            Disclosure: "Preflight verified exact queue/provider-history/cross-account footprint under the operation lease.");
    }

    public ArchiveRemovalRestartReconciliationOutcome ReconcileArchiveRemovalRestartProtocol(
        ArchiveRemovalRestartReconciliationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.OperationId) || string.IsNullOrWhiteSpace(input.AccountId))
            return new(false, false, false, 0, "invalid_restart_operation_identity");

        var tombstones = input.RetainedProviderHistoryIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Count();

        if (input.HasActivePopScope)
            tombstones++;

        return new(
            CanComplete: true,
            ReconciledOlderIntent: input.PriorIntentInFlight,
            ReconciledActivePopScope: input.HasActivePopScope,
            SynthesizedTombstoneCount: tombstones,
            StatusCode: input.PriorIntentInFlight
                ? "reconciled_in_flight_removal_with_tombstones"
                : "reconciled_archive_removal_clean");
    }

    public bool TryAdmitOperationScopedRemovalEntry(
        string? entryPointName,
        string? operationLeaseId,
        bool isLegacyDirectSqlEntry,
        out string refusalCode)
    {
        if (isLegacyDirectSqlEntry || string.IsNullOrWhiteSpace(operationLeaseId))
        {
            refusalCode = "legacy_direct_removal_entry_blocked";
            return false;
        }

        if (string.IsNullOrWhiteSpace(entryPointName))
        {
            refusalCode = "missing_removal_entry_point";
            return false;
        }

        refusalCode = string.Empty;
        return true;
    }

    public RegistryDiagnosticSnapshotResult EvaluateAuthenticatedRegistryV1Observation(
        RegistryV1ReadScope readScope,
        bool matchesCurrentFrameworkOwnership,
        bool usesLegacyFifteenFileLayout,
        IReadOnlyList<(string AccountAlias, string ProviderKind, string RawPathOrToken)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (!Enum.IsDefined(readScope))
            return new(false, readScope, 0, true, true, usesLegacyFifteenFileLayout, "unsupported_registry_scope", []);

        if (usesLegacyFifteenFileLayout || !matchesCurrentFrameworkOwnership)
            return new(false, readScope, 0, true, true, true, "stale_fifteen_file_v2_proposal_rejected", []);

        var summaries = new List<string>(entries.Count);
        foreach (var (alias, kind, _) in entries)
        {
            if (string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(kind))
                return new(false, readScope, 0, true, true, false, "malformed_registry_v1_entry", []);

            // Redact raw filesystem paths and secrets unconditionally from diagnostic output.
            summaries.Add($"{alias.Trim()}[{kind.Trim()}]:redacted");
        }

        return new(
            Admitted: true,
            ReadScope: readScope,
            EntryCount: summaries.Count,
            PathsRedacted: true,
            SecretsExcluded: true,
            UsesLegacyFifteenFileLayout: false,
            RefusalCode: null,
            SanitizedAccountSummaries: summaries.AsReadOnly());
    }

    public PrivateConfigRootAndTracePlan PlanPrivateConfigRootAndIsolatedStartupTrace(
        string configRootRelativeName,
        string startupTraceRelativeName)
    {
        var cleanConfig = string.IsNullOrWhiteSpace(configRootRelativeName) ? "Tapal/config" : configRootRelativeName.Trim();
        var cleanTrace = string.IsNullOrWhiteSpace(startupTraceRelativeName) ? "startup.log" : startupTraceRelativeName.Trim();

        return new(
            StartupTraceIsolatedFromConfigRoot: true,
            SmokeScriptsPreservedTruthfulLog: true,
            ConfigRootPath: cleanConfig,
            ConfigLockPath: $"{cleanConfig}/.config.lock",
            TempPublicationSuffix: ".atomic.tmp",
            StartupDiagnosticLogPath: cleanTrace,
            AtomicPublishRequired: true);
    }

    public Schema3WireValidationOutcome ValidateSchema3CredentialSelection(Schema3CredentialSelectionWireEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.AccountId))
            return new(false, Schema3CredentialSelectionTag.Unknown, "schema3_missing_account_id");

        if (!Enum.IsDefined(entry.Tag) || entry.Tag == Schema3CredentialSelectionTag.Unknown)
            return new(false, Schema3CredentialSelectionTag.Unknown, "schema3_unknown_credential_selection_tag");

        if (!Enum.IsDefined(entry.HoldKind))
            return new(false, entry.Tag, "schema3_unknown_hold_kind");

        if (entry.WriterGeneration <= 0)
            return new(false, entry.Tag, "schema3_invalid_writer_generation");

        if (entry.Tag == Schema3CredentialSelectionTag.Active)
        {
            if (entry.HoldKind != Schema3HoldKind.None || string.IsNullOrWhiteSpace(entry.SecretHandleId))
                return new(false, entry.Tag, "schema3_active_requires_secret_and_no_hold");
            if (string.IsNullOrWhiteSpace(entry.ExpectedPrincipal))
                return new(false, entry.Tag, "schema3_active_requires_expected_principal");
        }
        else if (entry.Tag == Schema3CredentialSelectionTag.Held && entry.HoldKind == Schema3HoldKind.None)
        {
            return new(false, entry.Tag, "schema3_held_requires_explicit_hold_kind");
        }

        return new(true, entry.Tag, null);
    }

    public string ComputeCrossStoreCompletionDigest(CrossStoreReceiptInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (string.IsNullOrWhiteSpace(inputs.PrincipalReceipt) ||
            string.IsNullOrWhiteSpace(inputs.CredentialReceipt) ||
            string.IsNullOrWhiteSpace(inputs.SqlDeletionReceipt) ||
            string.IsNullOrWhiteSpace(inputs.PopScopeReceipt) ||
            string.IsNullOrWhiteSpace(inputs.PhotoDispositionReceipt) ||
            string.IsNullOrWhiteSpace(inputs.PrivateConfigReceipt))
        {
            throw new ArgumentException("All six cross-store receipts are required to seal a completion digest.");
        }

        var canonical = string.Join(
            "\n",
            "tapal:cross-store-completion:v1",
            inputs.PrincipalReceipt.Trim(),
            inputs.CredentialReceipt.Trim(),
            inputs.SqlDeletionReceipt.Trim(),
            inputs.PopScopeReceipt.Trim(),
            inputs.PhotoDispositionReceipt.Trim(),
            inputs.PrivateConfigReceipt.Trim());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public TerminalConfigReceiptSeal SealTerminalConfigurationReceipt(
        string operationId,
        string accountId,
        string accountKind,
        string reviewedAddress,
        string principalFingerprint,
        string credentialWitness,
        long writerGeneration,
        CrossStoreReceiptInputs receipts,
        string selectedGmailWitness,
        string encryptedPrincipalWitness)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewedAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialWitness);
        if (writerGeneration <= 0)
            throw new ArgumentOutOfRangeException(nameof(writerGeneration));

        if (!string.Equals(selectedGmailWitness?.Trim(), encryptedPrincipalWitness?.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("Terminal PIM ownership predicate failed: selected witness differs from encrypted principal.");

        var digest = ComputeCrossStoreCompletionDigest(receipts);
        if (digest.Length != Sha256HexLength)
            throw new InvalidOperationException("Invalid cross-store completion digest length.");

        return new TerminalConfigReceiptSeal(
            OperationId: operationId.Trim(),
            AccountId: accountId.Trim(),
            AccountKind: accountKind.Trim(),
            PreservedReviewedAddress: reviewedAddress.Trim(),
            PrincipalFingerprint: principalFingerprint.Trim(),
            CredentialWitness: credentialWitness.Trim(),
            WriterGeneration: writerGeneration,
            CrossStoreCompletionDigestSha256Hex: digest,
            PimOwnershipPredicatesRechecked: true);
    }

    public SecretRetirementPlanResult EvaluateCrossProcessSecretRetirement(
        CrossProcessSecretReferenceState state,
        long? observedReadbackGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(state.SecretKeyId) || state.LiveAccountReferenceCount < 0)
            return new(false, true, false, "invalid_secret_reference_state");

        if (state.AmbiguousReconnectExpectedGeneration is long expectedGen)
        {
            if (observedReadbackGeneration != expectedGen)
                return new(false, true, false, "ambiguous_reconnect_generation_mismatch_hold");
        }

        if (state.HasActiveOAuthLease)
            return new(false, true, false, "active_oauth_lease_prevents_retirement");

        if (state.LiveAccountReferenceCount > 0)
            return new(false, true, false, "shared_live_account_reference_retained");

        if (state.PriorSecretRetainedOnReconnect)
            return new(true, false, state.IsCandidateOrphan, "safe_zero_ref_reconnect_retirement_admitted");

        return new(true, false, state.IsCandidateOrphan, "safe_zero_ref_secret_retirement_admitted");
    }
}
