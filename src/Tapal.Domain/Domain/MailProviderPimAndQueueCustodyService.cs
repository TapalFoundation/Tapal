// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers;
using System.Text;

namespace Tapal.Core.Domain;

public enum ImapHistoryPaginationAction
{
    Start = 1,
    Continue = 2,
    Stop = 3,
    Resume = 4
}

public sealed record ThunderbirdRootAdmissionResult(
    bool Admitted,
    string? ConfirmedRootId,
    string? RetainedObjectToken,
    bool ReadOnlyAddressBookWalAdmitted,
    string? RefusalCode);

public sealed record PickerStreamProvenanceRecord(
    string RunId,
    string OriginType,
    string? PrivateFilePath,
    string DisplayFileName,
    long StreamLengthBytes,
    string StreamSha256Hex,
    bool PreservesPolicyForeignKeys);

public sealed record AppleMailMigrationBoundaryPlan(
    bool Admitted,
    bool ExcludesMailAppAccountConfig,
    bool ExcludesEnvelopeIndex,
    bool HoldsMoveRulesUntilFolderMapped,
    string PartialRunIdentity,
    string? RefusalCode);

public sealed record GlobalStorageBoundarySnapshot(
    long RecoveryGeneration,
    string ExclusiveBlobRootId,
    bool NativeAliasAuthorityVerified,
    bool GenericBlobPathAvailable,
    string? AvailabilityDisclosure);

public sealed record LocalTaskBootstrapAndRecoveryVerdict(
    bool Admitted,
    bool HonorsTapalHomeOverride,
    bool StrandedExistingTaskData,
    bool PlaintextSqliteInspectable,
    string DispositionCode);

public sealed record ProviderTransportSecurityVerdict(
    bool Admitted,
    bool RedirectsDisallowed,
    bool CookiesDisabled,
    bool OriginPinned,
    string? RefusalCode);

public sealed record ReviewedProviderCompletionReceipt(
    string ReceiptId,
    string AccountId,
    string PrincipalId,
    string ReviewCycleId,
    string PreviousState,
    string NextState,
    bool PurposeBoundErasureTombstoneIssued);

public sealed record ImapSingleFolderHistoryState(
    string AccountId,
    string SelectedFolderPath,
    int PageSizeLimit,
    int FetchedHeadersCount,
    int NextCursorOffset,
    bool IsStopped,
    bool IsCompleted);

public sealed record PimAtomicCommitDecision(
    bool Admitted,
    bool RemoteDispatchCompletedBeforeLocalAck,
    bool PrincipalBound,
    bool RecurrenceFamilySafe,
    bool ForgedLocalCardRejected,
    string DispositionCode);

/// <summary>
/// Pure-software domain custody service for provider transport/MIME/PIM invariants, Thunderbird/Apple Mail/
/// PickerStream import provenance, single-folder IMAP history, POP3 UIDL gating, Graph MOVE/contact delta custody,
/// and held-send/IMAP-move queue reconciliation (Module G).
/// </summary>
public sealed class MailProviderPimAndQueueCustodyService
{
    public const int MaxRfc2047EncodedWordLength = 75;
    public const int MaxMimePhysicalLineOctets = 998;
    public const int DefaultImapHistoryPageLimit = 100;

    public ThunderbirdRootAdmissionResult ValidateThunderbirdRootAndSqliteAddressBook(
        string? confirmedRootPath,
        string? observedPreferenceRootPath,
        string? serverScopeKey,
        string? expectedServerScopeKey,
        string? retainedMboxObjectId,
        bool walReadOnlySnapshotClean,
        bool writableLockHeldElsewhere)
    {
        if (string.IsNullOrWhiteSpace(confirmedRootPath) ||
            !string.Equals(confirmedRootPath.Trim(), observedPreferenceRootPath?.Trim(), StringComparison.Ordinal))
        {
            return new(false, null, null, false, "thunderbird_changed_root_rejected");
        }

        if (!string.Equals(serverScopeKey?.Trim(), expectedServerScopeKey?.Trim(), StringComparison.Ordinal))
        {
            return new(false, null, null, false, "thunderbird_changed_server_scope_rejected");
        }

        if (string.IsNullOrWhiteSpace(retainedMboxObjectId))
        {
            return new(false, null, null, false, "missing_retained_mbox_object_binding");
        }

        if (!walReadOnlySnapshotClean || writableLockHeldElsewhere)
        {
            return new(false, null, retainedMboxObjectId.Trim(), false, "thunderbird_sqlite_wal_unsafe_hold");
        }

        return new(true, $"tb-root:{confirmedRootPath.Trim().Length}", retainedMboxObjectId.Trim(), true, null);
    }

    public PickerStreamProvenanceRecord IssuePickerStreamProvenance(
        string stableRunId,
        string singleSegmentDisplayName,
        long streamByteLength,
        string contentSha256Hex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stableRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(singleSegmentDisplayName);
        if (streamByteLength <= 0)
            throw new ArgumentOutOfRangeException(nameof(streamByteLength));
        if (string.IsNullOrWhiteSpace(contentSha256Hex) || contentSha256Hex.Length != 64)
            throw new ArgumentException("Valid 64-char SHA-256 hex digest required.", nameof(contentSha256Hex));

        var sanitizedName = Path.GetFileName(singleSegmentDisplayName.Trim());
        return new PickerStreamProvenanceRecord(
            RunId: stableRunId.Trim(),
            OriginType: "PickerStream",
            PrivateFilePath: null, // Strictly null private host path for granted streams.
            DisplayFileName: string.IsNullOrWhiteSpace(sanitizedName) ? "import.mbox" : sanitizedName,
            StreamLengthBytes: streamByteLength,
            StreamSha256Hex: contentSha256Hex.ToLowerInvariant(),
            PreservesPolicyForeignKeys: true);
    }

    public AppleMailMigrationBoundaryPlan PlanAppleMailMigration(
        string selectedFolderId,
        bool exactFolderMappingResolved,
        string partialRunIdentity)
    {
        if (string.IsNullOrWhiteSpace(selectedFolderId) || string.IsNullOrWhiteSpace(partialRunIdentity))
            return new(false, true, true, true, string.Empty, "missing_apple_mail_source_identity");

        return new(
            Admitted: true,
            ExcludesMailAppAccountConfig: true,
            ExcludesEnvelopeIndex: true,
            HoldsMoveRulesUntilFolderMapped: !exactFolderMappingResolved,
            PartialRunIdentity: partialRunIdentity.Trim(),
            RefusalCode: null);
    }

    public GlobalStorageBoundarySnapshot AdmitGlobalStorageRecoveryBoundary(
        long recoveryGeneration,
        string exclusiveBlobRootId,
        bool nativeIdentityAndAliasVerified,
        bool callerWiredToGenericBlobPipeline)
    {
        if (recoveryGeneration <= 0 || string.IsNullOrWhiteSpace(exclusiveBlobRootId) || !nativeIdentityAndAliasVerified)
            throw new InvalidOperationException("Global storage boundary requires positive recovery generation, exclusive blob root, and native identity verification.");

        return new GlobalStorageBoundarySnapshot(
            RecoveryGeneration: recoveryGeneration,
            ExclusiveBlobRootId: exclusiveBlobRootId.Trim(),
            NativeAliasAuthorityVerified: true,
            GenericBlobPathAvailable: callerWiredToGenericBlobPipeline,
            AvailabilityDisclosure: callerWiredToGenericBlobPipeline
                ? "generic_blob_pipeline_active"
                : "generic_blob_pipeline_explicitly_held_unavailable");
    }

    public LocalTaskBootstrapAndRecoveryVerdict EvaluateLocalTaskBootstrapAndKeychainTransfer(
        bool hasInjectedPlatformServices,
        string? tapalHomeOverride,
        bool existingPlaintextTaskDbSchemaValid,
        bool existingWalShmConsistent,
        bool isIosDeviceOnlyKeychainTransfer)
    {
        var honorsHome = !string.IsNullOrWhiteSpace(tapalHomeOverride);
        if (!existingPlaintextTaskDbSchemaValid || !existingWalShmConsistent)
            return new(false, honorsHome, false, false, "plaintext_task_db_recovery_held");

        if (isIosDeviceOnlyKeychainTransfer)
            return new(true, honorsHome, false, true, "ios_device_only_keychain_explicitly_held_across_backup");

        return new(
            Admitted: true,
            HonorsTapalHomeOverride: honorsHome,
            StrandedExistingTaskData: false,
            PlaintextSqliteInspectable: true,
            DispositionCode: hasInjectedPlatformServices && honorsHome
                ? "native_bootstrap_reconciled_with_tapal_home"
                : "standard_task_storage_admitted");
    }

    public (bool Valid, string EncodedSubject, string? RefusalCode) EncodeBoundedGmailRfc2047Subject(
        string rawSubject,
        bool is7BitTextLeaf = true)
    {
        ArgumentNullException.ThrowIfNull(rawSubject);
        if (rawSubject.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return (false, string.Empty, "header_injection_control_chars_rejected");

        var trimmed = rawSubject.Trim();
        if (trimmed.Length == 0)
            return (false, string.Empty, "empty_subject");

        if (!is7BitTextLeaf)
            return (false, string.Empty, "text_leaf_requires_7bit_projection");

        var isAscii = trimmed.All(static ch => ch is >= (char)0x20 and <= (char)0x7E);
        if (isAscii && Encoding.ASCII.GetByteCount(trimmed) <= MaxMimePhysicalLineOctets)
            return (true, trimmed, null);

        // RFC 2047 UTF-8 Base64 chunking keeping each encoded-word <= 75 octets.
        var chunks = new List<string>();
        var current = new StringBuilder();
        var runeEnum = trimmed.EnumerateRunes();
        foreach (var rune in runeEnum)
        {
            var candidate = current.ToString() + rune.ToString();
            var b64Len = ((Encoding.UTF8.GetByteCount(candidate) + 2) / 3) * 4;
            var encodedWordLen = "=?UTF-8?B?".Length + b64Len + "?=".Length;
            if (encodedWordLen > MaxRfc2047EncodedWordLength && current.Length > 0)
            {
                chunks.Add($"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(current.ToString()))}?=");
                current.Clear();
            }

            current.Append(rune.ToString());
        }

        if (current.Length > 0)
            chunks.Add($"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(current.ToString()))}?=");

        var folded = string.Join("\r\n ", chunks);
        return (true, folded, null);
    }

    public ProviderTransportSecurityVerdict ValidateProviderTransportCustody(
        Uri endpointUri,
        string pinnedOriginAuthority,
        bool allowAutoRedirect,
        bool useCookies)
    {
        ArgumentNullException.ThrowIfNull(endpointUri);
        if (allowAutoRedirect || useCookies)
            return new(false, !allowAutoRedirect, !useCookies, false, "redirects_and_cookies_must_remain_disabled");

        if (!endpointUri.IsAbsoluteUri || !endpointUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return new(false, true, true, false, "https_pinned_origin_required");

        if (!string.Equals(endpointUri.Authority, pinnedOriginAuthority?.Trim(), StringComparison.OrdinalIgnoreCase))
            return new(false, true, true, false, "alternate_origin_rejected");

        return new(true, true, true, true, null);
    }

    public (bool Admitted, string Code) EvaluateGmailAndGraphReplayAndPimCustody(
        string? accountIncarnationId,
        string? principalSubject,
        string? expectedPrincipalSubject,
        string? queryScope,
        string? cursorQueryScope,
        long writerGeneration,
        long expectedWriterGeneration,
        bool isGraphMove = false,
        string? immutableItemId = null)
    {
        if (string.IsNullOrWhiteSpace(accountIncarnationId) || string.IsNullOrWhiteSpace(principalSubject))
            return (false, "null_or_malformed_principal_incarnation_hold");

        if (!string.Equals(principalSubject.Trim(), expectedPrincipalSubject?.Trim(), StringComparison.Ordinal))
            return (false, "principal_subject_mismatch");

        if (!string.Equals(queryScope?.Trim(), cursorQueryScope?.Trim(), StringComparison.Ordinal))
            return (false, "cursor_query_scope_mismatch");

        if (writerGeneration <= 0 || writerGeneration != expectedWriterGeneration)
            return (false, "writer_generation_mismatch");

        if (isGraphMove && string.IsNullOrWhiteSpace(immutableItemId))
            return (false, "graph_move_requires_immutable_rest_id");

        return (true, "provider_principal_and_generation_admitted");
    }

    public ReviewedProviderCompletionReceipt IssueReviewedProviderCompletionReceipt(
        string receiptId,
        string accountId,
        string principalId,
        string reviewCycleId,
        string previousState)
    {
        if (!string.Equals(previousState, "review_required", StringComparison.Ordinal))
            throw new InvalidOperationException("Reviewed completion receipt requires starting state 'review_required'.");

        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewCycleId);

        return new ReviewedProviderCompletionReceipt(
            ReceiptId: receiptId.Trim(),
            AccountId: accountId.Trim(),
            PrincipalId: principalId.Trim(),
            ReviewCycleId: reviewCycleId.Trim(),
            PreviousState: previousState,
            NextState: "completed",
            PurposeBoundErasureTombstoneIssued: true);
    }

    public ImapSingleFolderHistoryState AdvanceSingleFolderHistory(
        ImapSingleFolderHistoryState current,
        ImapHistoryPaginationAction action,
        int pageFetchedCount,
        bool reachedFolderStart)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (pageFetchedCount < 0 || pageFetchedCount > current.PageSizeLimit)
            throw new ArgumentOutOfRangeException(nameof(pageFetchedCount), "Fetched page exceeds configured bounded IMAP header limit.");

        return action switch
        {
            ImapHistoryPaginationAction.Stop => current with { IsStopped = true },
            ImapHistoryPaginationAction.Start or ImapHistoryPaginationAction.Resume =>
                current with { IsStopped = false },
            ImapHistoryPaginationAction.Continue when !current.IsStopped =>
                current with
                {
                    FetchedHeadersCount = checked(current.FetchedHeadersCount + pageFetchedCount),
                    NextCursorOffset = checked(current.NextCursorOffset + pageFetchedCount),
                    IsCompleted = reachedFolderStart
                },
            _ => current
        };
    }

    public (bool Admitted, string Code) EvaluatePop3UidlAdmission(
        bool accountExplicitlyEnrolledForUidlRawContent,
        string? uidlToken,
        bool hasRawMimeBytes)
    {
        if (!accountExplicitlyEnrolledForUidlRawContent)
            return (false, "pop3_unbound_import_rejected");

        if (string.IsNullOrWhiteSpace(uidlToken) || !hasRawMimeBytes)
            return (false, "pop3_missing_uidl_or_raw_mime");

        return (true, "pop3_uidl_raw_content_admitted");
    }

    public PimAtomicCommitDecision EvaluatePimAtomicObservationAndRemoteDispatch(
        bool remoteDispatchCompleted,
        bool principalBound,
        bool recurrenceParentPresent,
        bool forgedLocalOnlyCardDetected,
        bool contactDeleteHeldPendingProvider)
    {
        if (forgedLocalOnlyCardDetected)
            return new(false, remoteDispatchCompleted, principalBound, recurrenceParentPresent, true, "forged_local_only_card_rejected");

        if (!principalBound)
            return new(false, remoteDispatchCompleted, false, recurrenceParentPresent, false, "principal_binding_missing");

        if (!recurrenceParentPresent)
            return new(false, remoteDispatchCompleted, true, false, false, "absent_recurrence_parent_collision_hold");

        if (contactDeleteHeldPendingProvider || !remoteDispatchCompleted)
            return new(false, remoteDispatchCompleted, true, true, false, "held_until_remote_provider_dispatch_settles");

        return new(true, true, true, true, false, "pim_atomic_observation_committed");
    }

    public (bool Admitted, string Code) ValidateImapMoveSeparationAndHeldSendPredicates(
        long queueGeneration,
        long currentAccountQueueGeneration,
        bool hasProductionCaller,
        bool redundantSqlOwnerPredicateRemovedSafely)
    {
        if (!hasProductionCaller)
            return (false, "imap_move_separation_held_without_caller");

        if (queueGeneration <= 0 || queueGeneration != currentAccountQueueGeneration)
            return (false, "queue_generation_fence_mismatch");

        return (true, redundantSqlOwnerPredicateRemovedSafely
            ? "imap_move_and_held_send_owner_predicates_reconciled"
            : "held_send_predicates_retained_until_approval_review");
    }
}
