// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;

namespace Tapal.App.Services;

public sealed record MultiAccountCleaningTarget(
    string AccountId,
    string AccountIncarnationId,
    bool IsActiveMember,
    bool ProviderSupportsAction,
    string? ResolvedDestinationFolderOrLabel,
    int MatchedMessageCount,
    int ProtectedOrPinnedSkippedCount,
    bool ActionSucceeded = true,
    string? FailureReason = null);

public sealed record MultiAccountCleaningBatchOutcome(
    bool RequestedAllAccounts,
    bool InferredAllAccountSuccessFromLocalMatch,
    int SucceededAccountCount,
    int SkippedAccountCount,
    int FailedAccountCount,
    IReadOnlyList<string> AccountSummaries);

/// <summary>
/// Cross-account apply-to-all-matching coordinator (<c>L1479</c>, <c>CA-CURRENT-10</c>) verifying current membership,
/// account-specific folder/label resolution, provider capability checks, safe skips, and per-account receipts.
/// </summary>
public sealed class TapalMultiAccountCleaningBatchService
{
    public MultiAccountCleaningBatchOutcome EvaluateCrossAccountApply(IReadOnlyList<MultiAccountCleaningTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var summaries = new List<string>(targets.Count);
        var succeeded = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var target in targets)
        {
            if (target is null || string.IsNullOrWhiteSpace(target.AccountId) || string.IsNullOrWhiteSpace(target.AccountIncarnationId))
            {
                failed++;
                summaries.Add("Skipped target missing account or incarnation witness.");
                continue;
            }

            if (!target.IsActiveMember)
            {
                skipped++;
                summaries.Add($"{target.AccountId}: skipped (account no longer active member).");
                continue;
            }

            if (!target.ProviderSupportsAction || string.IsNullOrWhiteSpace(target.ResolvedDestinationFolderOrLabel))
            {
                skipped++;
                summaries.Add($"{target.AccountId}: safe-skipped (capability or destination folder/label unavailable).");
                continue;
            }

            if (!target.ActionSucceeded)
            {
                failed++;
                summaries.Add($"{target.AccountId}: failed ({target.FailureReason ?? "provider_error"}); partial counts preserved.");
                continue;
            }

            succeeded++;
            summaries.Add(
                $"{target.AccountId}: applied to {target.ResolvedDestinationFolderOrLabel} ({target.MatchedMessageCount} matched, {target.ProtectedOrPinnedSkippedCount} protected skipped).");
        }

        return new(
            RequestedAllAccounts: targets.Count > 1,
            InferredAllAccountSuccessFromLocalMatch: false,
            SucceededAccountCount: succeeded,
            SkippedAccountCount: skipped,
            FailedAccountCount: failed,
            AccountSummaries: summaries.AsReadOnly());
    }
}

public enum RawMimeProjectionState
{
    CompleteProjected = 0,
    RawRetainedPartial = 1,
    DiagnosticMimePartial = 2
}

public sealed record RawMimeSurfaceClassification(
    RawMimeProjectionState State,
    bool AllowsAutomationsOrBulkActions,
    bool TreatsZeroExposedAttachmentsAsVerifiedEmpty,
    bool TreatsMissingProjectionAsEmptyBody,
    bool ClaimsNonListStatus,
    bool OffersOriginalOnlyRecovery,
    string TruthfulUserNotice);

/// <summary>
/// Propagates <c>RawRetained</c> and diagnostic-MIME uncertainty across reader detail, Files, search,
/// and Cleaning Assistant (<c>L1780</c>) so missing projection never certifies an empty or safe message.
/// </summary>
public sealed class TapalRawMimeProjectionGuardService
{
    public RawMimeSurfaceClassification ClassifyAcrossSurfaces(
        RawMimeProjectionState state,
        int exposedAttachmentCount,
        bool hasCompleteParsedBody)
    {
        if (state == RawMimeProjectionState.CompleteProjected && hasCompleteParsedBody)
        {
            return new(
                state,
                AllowsAutomationsOrBulkActions: true,
                TreatsZeroExposedAttachmentsAsVerifiedEmpty: exposedAttachmentCount == 0,
                TreatsMissingProjectionAsEmptyBody: false,
                ClaimsNonListStatus: true,
                OffersOriginalOnlyRecovery: true,
                TruthfulUserNotice: "Complete MIME projection verified.");
        }

        return new(
            State: state == RawMimeProjectionState.CompleteProjected ? RawMimeProjectionState.RawRetainedPartial : state,
            AllowsAutomationsOrBulkActions: false,
            TreatsZeroExposedAttachmentsAsVerifiedEmpty: false,
            TreatsMissingProjectionAsEmptyBody: false,
            ClaimsNonListStatus: false,
            OffersOriginalOnlyRecovery: true,
            TruthfulUserNotice: "Partial raw/diagnostic MIME retained: missing body or 0 listed attachments are unverified; kept non-actionable; original-only recovery available.");
    }
}

public enum MailExportRouteKind
{
    SelectedOriginalEmlRecovery = 0,
    LegacyAccountBound64MiBEml = 1,
    LoadedMboxBatchExport = 2
}

public sealed record MailExportRouteVerdict(
    MailExportRouteKind RouteKind,
    bool IsAdmitted,
    long MaxRouteBytes,
    bool RoutesBatchThroughSingleMessageRecovery,
    bool ClaimsLegacyRouteRecoversPlaintextOrOversizedRaw,
    string? RefusalReason = null);

/// <summary>
/// Enforces strict boundary separation between loaded-MBOX batch exports, legacy 64 MiB account-bound EML,
/// and selected-original EML recovery (<c>L1936</c>).
/// </summary>
public sealed class TapalMailExportPolicyGuardService
{
    public const long LegacyAccountEmlMaxBytes = 64L * 1024 * 1024;
    public const long SelectedOriginalEmlMaxBytes = 256L * 1024 * 1024;

    public MailExportRouteVerdict EvaluateRoute(
        MailExportRouteKind routeKind,
        int selectedRowCount,
        long totalPayloadBytes,
        bool hasAccountAndMessageIncarnationWitness,
        bool attemptingLegacyPlaintextOrOversizedClaim = false)
    {
        if (selectedRowCount <= 0 || totalPayloadBytes < 0)
        {
            return new(routeKind, false, 0, false, false, "invalid_export_selection_or_size");
        }

        if (routeKind == MailExportRouteKind.LoadedMboxBatchExport && !hasAccountAndMessageIncarnationWitness)
        {
            return new(routeKind, false, 0, RoutesBatchThroughSingleMessageRecovery: false,
                ClaimsLegacyRouteRecoversPlaintextOrOversizedRaw: false,
                RefusalReason: "batch_mbox_requires_per_row_incarnation_witness");
        }

        if (routeKind == MailExportRouteKind.SelectedOriginalEmlRecovery && selectedRowCount > 1)
        {
            return new(routeKind, false, SelectedOriginalEmlMaxBytes, RoutesBatchThroughSingleMessageRecovery: false,
                ClaimsLegacyRouteRecoversPlaintextOrOversizedRaw: false,
                RefusalReason: "cannot_route_multi_message_batch_through_single_message_recovery");
        }

        if (routeKind == MailExportRouteKind.LegacyAccountBound64MiBEml
            && (totalPayloadBytes > LegacyAccountEmlMaxBytes || attemptingLegacyPlaintextOrOversizedClaim))
        {
            return new(routeKind, false, LegacyAccountEmlMaxBytes, RoutesBatchThroughSingleMessageRecovery: false,
                ClaimsLegacyRouteRecoversPlaintextOrOversizedRaw: false,
                RefusalReason: "legacy_64mib_eml_cannot_claim_oversized_or_old_plaintext_recovery");
        }

        var maxBytes = routeKind switch
        {
            MailExportRouteKind.LegacyAccountBound64MiBEml => LegacyAccountEmlMaxBytes,
            MailExportRouteKind.SelectedOriginalEmlRecovery => SelectedOriginalEmlMaxBytes,
            _ => long.MaxValue
        };

        return new(routeKind, totalPayloadBytes <= maxBytes, maxBytes,
            RoutesBatchThroughSingleMessageRecovery: false,
            ClaimsLegacyRouteRecoversPlaintextOrOversizedRaw: false,
            RefusalReason: totalPayloadBytes <= maxBytes ? null : "export_budget_exceeded");
    }
}

public enum PickedImportRunLifecycleState
{
    NotStarted = 0,
    Running = 1,
    Completed = 2,
    HeldRemainder = 3,
    InterruptedRequiresFreshGrant = 4,
    Failed = 5
}

public sealed record PickedMboxStreamBudgetVerdict(
    bool WithinWholeFileBudget,
    bool IsCompleteEofDigestCertified,
    bool ZeroedTemporaryBuffers,
    bool HitCancellationIgnoringUncertaintyLimit,
    long WholeFileBytesConsumed,
    string? HeldReason = null);

public sealed record PickedMboxGrantRunReceipt(
    string RunId,
    string SourceGenerationId,
    PickedImportRunLifecycleState State,
    int ObservedRecordCount,
    int CommittedMessageWriteCount,
    bool InferredResumeFromUriSizeOrHash,
    bool RequiresNewGrantBeforeRetry,
    string SummaryNotice);

public sealed record PickedFolderStagingReceipt(
    bool IsAdmitted,
    bool VisiblyHeldNonlocalOrExpiringGrant,
    int VisitedEntries,
    int MaxDepthObserved,
    long StagedBytes,
    bool TemporaryStagingCleaned,
    string? RefusalReason = null);

/// <summary>
/// Implements picked-MBOX whole-file byte & elapsed-time budgets (<c>L2060</c>), one-shot grant binding
/// without filename/URI/hash resume inference (<c>L2061</c>), source-observation vs write-commit reconciliation
/// (<c>L2062</c>), and bounded folder child-enumeration / staging (<c>L2065</c>).
/// </summary>
public sealed class TapalPickedImportBudgetAndProvenanceService
{
    public const long DefaultMaxWholeMboxBytes = 512L * 1024 * 1024;
    public const long DefaultPerRecordMaxBytes = 96L * 1024 * 1024;
    public const int DefaultMaxFolderEntries = 4096;
    public const int DefaultMaxFolderDepth = 8;
    public const long DefaultMaxFolderStagingBytes = 256L * 1024 * 1024;

    public PickedMboxStreamBudgetVerdict EvaluatePickedMboxStreamRead(
        long consumedBytes,
        TimeSpan elapsed,
        TimeSpan uncertaintyTimeLimit,
        bool reachedCleanEof,
        bool providerIgnoredCancellation,
        Span<byte> temporaryChunkBuffer,
        long maxWholeFileBytes = DefaultMaxWholeMboxBytes)
    {
        CryptographicOperations.ZeroMemory(temporaryChunkBuffer);

        if (consumedBytes < 0 || consumedBytes > maxWholeFileBytes)
        {
            return new(false, IsCompleteEofDigestCertified: false, ZeroedTemporaryBuffers: true,
                HitCancellationIgnoringUncertaintyLimit: false, consumedBytes, "whole_file_byte_budget_exceeded");
        }

        if (providerIgnoredCancellation || elapsed > uncertaintyTimeLimit)
        {
            return new(false, IsCompleteEofDigestCertified: false, ZeroedTemporaryBuffers: true,
                HitCancellationIgnoringUncertaintyLimit: true, consumedBytes, "elapsed_uncertainty_limit_reached");
        }

        return new(
            WithinWholeFileBudget: true,
            IsCompleteEofDigestCertified: reachedCleanEof,
            ZeroedTemporaryBuffers: true,
            HitCancellationIgnoringUncertaintyLimit: false,
            WholeFileBytesConsumed: consumedBytes,
            HeldReason: reachedCleanEof ? null : "eof_incomplete_digest_held");
    }

    public PickedMboxGrantRunReceipt ReconcileGrantRunAndCommits(
        string runId,
        string sourceGenerationId,
        bool hasActiveOneShotStreamGrant,
        bool priorRunCrashedOrGrantExpired,
        bool attemptsResumeByNameUriSizeOrPartialHash,
        int observedRecordCount,
        int committedMessageWriteCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceGenerationId);

        if (attemptsResumeByNameUriSizeOrPartialHash || priorRunCrashedOrGrantExpired || !hasActiveOneShotStreamGrant)
        {
            return new(
                runId,
                sourceGenerationId,
                PickedImportRunLifecycleState.InterruptedRequiresFreshGrant,
                observedRecordCount,
                committedMessageWriteCount,
                InferredResumeFromUriSizeOrHash: false,
                RequiresNewGrantBeforeRetry: true,
                SummaryNotice: "Import run Interrupted: request a fresh picker grant and start a new run; resume by URI/name/size/partial-hash forbidden.");
        }

        var reconciledCommits = Math.Min(observedRecordCount, Math.Max(0, committedMessageWriteCount));
        var hasUncommittedObservations = observedRecordCount > reconciledCommits;
        var state = hasUncommittedObservations
            ? PickedImportRunLifecycleState.HeldRemainder
            : PickedImportRunLifecycleState.Completed;

        return new(
            runId,
            sourceGenerationId,
            state,
            observedRecordCount,
            reconciledCommits,
            InferredResumeFromUriSizeOrHash: false,
            RequiresNewGrantBeforeRetry: false,
            SummaryNotice: hasUncommittedObservations
                ? $"Committed {reconciledCommits} of {observedRecordCount} observed MBOX records; unconfirmed remainder held."
                : $"Verified commit of all {reconciledCommits} observed MBOX records.");
    }

    public PickedFolderStagingReceipt EvaluatePickedFolderEnumeration(
        bool isLocalGrantDurable,
        int entryCount,
        int depth,
        long totalBytes,
        bool stagingCleaned)
    {
        if (!isLocalGrantDurable)
        {
            return new(false, VisiblyHeldNonlocalOrExpiringGrant: true, entryCount, depth, totalBytes,
                stagingCleaned, "nonlocal_or_expiring_folder_grant_visibly_held");
        }

        if (entryCount > DefaultMaxFolderEntries || depth > DefaultMaxFolderDepth || totalBytes > DefaultMaxFolderStagingBytes)
        {
            return new(false, VisiblyHeldNonlocalOrExpiringGrant: false, entryCount, depth, totalBytes,
                stagingCleaned, "folder_staging_entry_depth_or_byte_budget_exceeded");
        }

        return new(true, VisiblyHeldNonlocalOrExpiringGrant: false, entryCount, depth, totalBytes,
            stagingCleaned, null);
    }
}
