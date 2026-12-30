// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;

namespace Tapal.App.Services;

public sealed record AcceptedSourceGrantClassification(
    bool IsAdmitted,
    bool DistinctFromTypedPath,
    string SourceKind,
    string AccessClassification,
    bool MustDisposeOwnedStreamOnCancelOrReplace);

public sealed record StaleAttachmentOutcomeNotice(
    bool ShouldPublishToNoticeList,
    int AcknowledgedCount,
    int SkippedCount,
    bool PathFree,
    bool WroteGlobalStatusOnSupersededDraft,
    string NoticeSummary);

public sealed record RecoveryRestoreHeadlineVerdict(
    bool IsOperationOwnedHeadlineAdmitted,
    bool PreservedNewerDraftHeadline,
    bool PreventedRecursiveResetCycle,
    string? HeadlineKey);

public sealed record CalendarExportSaveVerification(
    bool IsVerifiedSuccess,
    bool ExactByteAndEofMatch,
    bool PrivateFileRetained,
    bool PathFreeCopyPreserved,
    string OutcomeStatusKey);

public sealed record ImportedSoundLibraryAdmissionVerdict(
    bool IsAdmitted,
    bool ReusedExistingBytes,
    bool BlockedByUnresolvedPendingReference,
    int CurrentSoundCount,
    long TotalBytes,
    string? HoldReason);

public sealed record ReplyDeadlineProtectedRecoveryVerdict(
    bool IsCheckpointAdmitted,
    bool RestoredInertRequiresFreshReobservation,
    bool CanConsumeCheckpointOnCancelOrClose,
    long SchemaGeneration,
    string? RefusalReason);

/// <summary>
/// Owns short-lived accepted storage-object custody (<c>L2037</c>), stale accepted/typed intake
/// outcome notices (<c>L2045</c>), operation-owned recovery-restore headlines (<c>L2064</c>),
/// direct calendar Save grant/EOF verification (<c>L2094</c>), bounded 8-sound/16 MiB imported-sound
/// lifecycle (<c>L2752</c>), and typed reply-deadline protected recovery compatibility (<c>L3409</c>).
/// </summary>
public sealed class TapalAttachmentExportAndSoundCustodyService
{
    public const int MaxRetainedImportedSounds = 8;
    public const long MaxRetainedImportedSoundBytes = 16L * 1024 * 1024;
    public const int MaxResetHeadlineRecursionDepth = 2;

    public AcceptedSourceGrantClassification ClassifyAcceptedStorageSource(
        bool isFromPickerOrDropGrant,
        bool hasLocalPath,
        bool canOpenReadStream)
    {
        if (!isFromPickerOrDropGrant)
        {
            return new(canOpenReadStream, false, "TypedPath", "TypedPathSeparateRoute", false);
        }

        if (!canOpenReadStream)
        {
            return new(false, true, "AcceptedStorageGrant", "NonlocalUnreadableGrantRefused", true);
        }

        return new(
            IsAdmitted: true,
            DistinctFromTypedPath: true,
            SourceKind: "AcceptedStorageGrant",
            AccessClassification: hasLocalPath ? "LocalGrantOwnedStream" : "NonlocalStreamGranted",
            MustDisposeOwnedStreamOnCancelOrReplace: true);
    }

    public StaleAttachmentOutcomeNotice BuildStaleAcceptedOrTypedOutcomeNotice(
        long capturedComposerEpoch,
        long currentComposerEpoch,
        bool dataContextMatches,
        bool isCancelledOrSuperseded,
        int acknowledgedAdds,
        int skippedCount)
    {
        var stale = !dataContextMatches || isCancelledOrSuperseded || capturedComposerEpoch != currentComposerEpoch;
        if (!stale)
        {
            return new(
                false,
                Math.Max(0, acknowledgedAdds),
                Math.Max(0, skippedCount),
                PathFree: true,
                WroteGlobalStatusOnSupersededDraft: false,
                NoticeSummary: $"Added {Math.Max(0, acknowledgedAdds)} item(s); skipped {Math.Max(0, skippedCount)}.");
        }

        return new(
            ShouldPublishToNoticeList: true,
            AcknowledgedCount: Math.Max(0, acknowledgedAdds),
            SkippedCount: Math.Max(0, skippedCount),
            PathFree: true,
            WroteGlobalStatusOnSupersededDraft: false,
            NoticeSummary: $"Stopped stale attachment intake ({Math.Max(0, acknowledgedAdds)} admitted, {Math.Max(0, skippedCount)} skipped).");
    }

    public RecoveryRestoreHeadlineVerdict AdmitRecoveryRestoreHeadline(
        long capturedOperationRevision,
        long currentOperationRevision,
        long resetCallbackDepth,
        bool newerDraftTookOwnership,
        string candidateHeadlineKey)
    {
        if (resetCallbackDepth > MaxResetHeadlineRecursionDepth)
        {
            return new(false, true, true, null);
        }

        if (newerDraftTookOwnership || capturedOperationRevision != currentOperationRevision || string.IsNullOrWhiteSpace(candidateHeadlineKey))
        {
            return new(false, true, false, null);
        }

        return new(true, false, false, candidateHeadlineKey);
    }

    public CalendarExportSaveVerification VerifyCalendarExportSaveCopy(
        bool writeFlushedAndDisposed,
        bool exactByteAndEofReadbackMatched,
        bool hasUserAccessibleDestination,
        bool containsRawFilePathInStatusOrAccessibility)
    {
        if (containsRawFilePathInStatusOrAccessibility || !hasUserAccessibleDestination)
        {
            return new(false, exactByteAndEofReadbackMatched, true, !containsRawFilePathInStatusOrAccessibility, "calendar.export.save.held");
        }

        var verified = writeFlushedAndDisposed && exactByteAndEofReadbackMatched;
        return new(
            IsVerifiedSuccess: verified,
            ExactByteAndEofMatch: exactByteAndEofReadbackMatched,
            PrivateFileRetained: true,
            PathFreeCopyPreserved: true,
            OutcomeStatusKey: verified ? "calendar.export.save.verified" : "calendar.export.save.unconfirmed");
    }

    public ImportedSoundLibraryAdmissionVerdict AdmitImportedSoundAsset(
        string contentSha256Hex,
        long assetBytes,
        int retainedSoundCount,
        long currentTotalBytes,
        bool hasMalformedRetainedEntry,
        bool hasDuplicateByteHashInLibrary,
        bool hasCompletePendingRequestObservation,
        bool newReferenceAdmissionSerialized)
    {
        if (string.IsNullOrWhiteSpace(contentSha256Hex) || assetBytes <= 0)
        {
            return new(false, false, true, retainedSoundCount, currentTotalBytes, "invalid_sound_payload");
        }

        if (hasMalformedRetainedEntry || !hasCompletePendingRequestObservation || !newReferenceAdmissionSerialized)
        {
            return new(false, false, true, retainedSoundCount, currentTotalBytes, "pending_request_observation_or_malformed_entry_hold");
        }

        if (hasDuplicateByteHashInLibrary)
        {
            return new(true, true, false, retainedSoundCount, currentTotalBytes, null);
        }

        if (retainedSoundCount >= MaxRetainedImportedSounds ||
            currentTotalBytes + assetBytes > MaxRetainedImportedSoundBytes)
        {
            return new(false, false, false, retainedSoundCount, currentTotalBytes, "imported_sound_quota_8_or_16mib_reached");
        }

        return new(true, false, false, retainedSoundCount + 1, currentTotalBytes + assetBytes, null);
    }

    public ReplyDeadlineProtectedRecoveryVerdict EvaluateReplyDeadlineProtectedRecovery(
        bool checkpointedBeforeDomainEntry,
        bool hasValidWatchAndVersionAndCultureAndTimezone,
        bool isRestoredState,
        bool freshCurrentWatchReobserved,
        bool cancelReadbackAndRetirementVerified,
        long currentSchemaGeneration)
    {
        if (!hasValidWatchAndVersionAndCultureAndTimezone || !checkpointedBeforeDomainEntry)
        {
            return new(false, true, false, currentSchemaGeneration, "missing_pre_domain_checkpoint_or_context");
        }

        if (isRestoredState && !freshCurrentWatchReobserved)
        {
            return new(
                IsCheckpointAdmitted: true,
                RestoredInertRequiresFreshReobservation: true,
                CanConsumeCheckpointOnCancelOrClose: false,
                SchemaGeneration: currentSchemaGeneration,
                RefusalReason: "restored_deadline_inert_until_fresh_watch_reobserved");
        }

        return new(
            IsCheckpointAdmitted: true,
            RestoredInertRequiresFreshReobservation: false,
            CanConsumeCheckpointOnCancelOrClose: cancelReadbackAndRetirementVerified,
            SchemaGeneration: currentSchemaGeneration,
            RefusalReason: cancelReadbackAndRetirementVerified ? null : "cancel_readback_and_retirement_unconfirmed");
    }
}
