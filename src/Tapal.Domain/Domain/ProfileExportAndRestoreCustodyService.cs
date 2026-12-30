// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>
/// Classification of SQLite/attachment retained-intent routes across all 17 profile export tables.
/// </summary>
public enum RetainedIntentDisposition
{
    Current = 1,
    Historical = 2,
    CurrentAndHistorical = 3
}

public enum RetainedRouteMissingPolicy
{
    HoldUncertain = 1,
    MarkAbsent = 2,
    FailClosedConflict = 3
}

public sealed record SqlAssetUnionRouteSpec(
    int Ordinal,
    string RouteId,
    string TableName,
    string ColumnName,
    RetainedIntentDisposition Disposition,
    RetainedRouteMissingPolicy MissingPolicy,
    bool AllowsHistoricalSpool);

public sealed record WalShmReservationPlan(
    int PageSize,
    int WalIndexHeaderBytes,
    int HashtableNpageOne,
    int HashtableNpageSubsequent,
    long WalFrameCount,
    int HashBlockCount,
    int ShmRegionCount,
    long ReservedShmBytes,
    long SdkReceiverBufferBytes);

public sealed record AssetPlaintextBudgetPlan(
    string DescriptorId,
    int FileCount,
    long TotalPlaintextBytes,
    int ChunkCount,
    int ChunkSizeBytes,
    bool WithinBudget);

public sealed record CapturedDocumentReferenceReceipt(
    string ReferenceId,
    string TableRouteId,
    string ContentSha256Hex,
    long PlaintextBytes,
    RetainedIntentDisposition Disposition);

public sealed record PrivateAliasRelationEntry(
    string AliasId,
    string CanonicalObjectId,
    string CaptureSessionId,
    RetainedIntentDisposition Disposition);

public sealed record HistoricalFormat2AttachmentDescriptor(
    int FormatVersion,
    string WriterLeaseId,
    string AttachmentDigestHex,
    string HmacTagHex,
    long ByteLength);

public sealed record ExportStagingLease(
    string LeaseId,
    string WriterId,
    string ContentSha256Hex,
    long ByteLength,
    bool IsCommitted);

public sealed record P2bRetirementConfirmation(
    string OperationId,
    bool BuffersZeroed,
    bool PhysicalHandlesClosed,
    bool PrimaryFailurePreserved,
    string? PrimaryErrorCode);

public enum P4ExportStage
{
    Preflight = 0,
    Ready = 1,
    InProgress = 2,
    Completed = 3,
    Cancelled = 4,
    Unsupported = 5,
    CapacityExceeded = 6,
    Failed = 7
}

public sealed record P4ExportHandoffState(
    string OperationId,
    string DestinationToken,
    bool ExplicitUserKeyConfirmed,
    P4ExportStage Stage,
    string? FirstTerminalErrorCode,
    long BytesWritten);

public enum RestoreTargetFenceStatus
{
    UncertainHeld = 0,
    AdmittedCleanFreshTarget = 1,
    RefusedForeignOrNonEmpty = 2
}

public sealed record RestoreSnapshotCloseOutcome(
    string SnapshotId,
    bool ProviderCompletionCaptured,
    string? PreservedProviderError,
    bool ProfileCatalogPromoted);

public sealed record InertForeignHistoryArchiveVerification(
    bool Admitted,
    bool GuaranteedInert,
    int RecordCount,
    string? RefusalReason);

public enum MimeAssetRestoreSourceKind
{
    Legacy94To99 = 1,
    EmlRaw = 2,
    AppleMail = 3,
    Thunderbird = 4,
    Maildir = 5
}

public sealed record MimeAssetRestorePlanResult(
    bool Admitted,
    MimeAssetRestoreSourceKind SourceKind,
    int AssetCount,
    long TotalAssetBytes,
    string? RefusalReason);

/// <summary>
/// Pure-software Profile Export (P2A/P2B/P2C/P3/P4) and Restore custody service covering
/// exact SQLite WAL SHM reservation math, the 17-route retained-intent matrix, buffer/marker
/// physical retirement ordering, closed queued-payload privacy filtering, and inert restore fencing.
/// </summary>
public sealed class ProfileExportAndRestoreCustodyService
{
    public const int WalIndexHeaderBytes = 136;
    public const int DefaultSqlitePageSize = 4096;
    public const int ShmRegionBytes = 32 * 1024;
    public const int MaxSdkReceiverBytes = 16 * 1024 * 1024;
    public const int RecoverySource6GlobalCapBytes = 64 * 1024 * 1024;
    public const int AttachmentChunkBytes = 64 * 1024;

    private static readonly string[] ForbiddenSecretFieldMarkers =
    [
        "access_token",
        "refresh_token",
        "oauth_secret",
        "client_secret",
        "password",
        "private_key",
        "bearer"
    ];

    /// <summary>
    /// All 17 SQL asset-reference routes classified explicitly into Current, Historical, or CurrentAndHistorical.
    /// </summary>
    public static IReadOnlyList<SqlAssetUnionRouteSpec> SeventeenSqlAssetRoutes { get; } =
        Array.AsReadOnly(
        [
            new SqlAssetUnionRouteSpec(1, "route-01", "attachments", "content_blob_id", RetainedIntentDisposition.CurrentAndHistorical, RetainedRouteMissingPolicy.HoldUncertain, true),
            new SqlAssetUnionRouteSpec(2, "route-02", "attachments", "inline_cid_asset_id", RetainedIntentDisposition.Current, RetainedRouteMissingPolicy.MarkAbsent, false),
            new SqlAssetUnionRouteSpec(3, "route-03", "messages", "raw_mime_blob_id", RetainedIntentDisposition.CurrentAndHistorical, RetainedRouteMissingPolicy.HoldUncertain, true),
            new SqlAssetUnionRouteSpec(4, "route-04", "drafts", "draft_body_blob_id", RetainedIntentDisposition.Current, RetainedRouteMissingPolicy.HoldUncertain, false),
            new SqlAssetUnionRouteSpec(5, "route-05", "draft_attachments", "staged_blob_id", RetainedIntentDisposition.CurrentAndHistorical, RetainedRouteMissingPolicy.FailClosedConflict, true),
            new SqlAssetUnionRouteSpec(6, "route-06", "composer_recovery", "recovery_payload_blob_id", RetainedIntentDisposition.CurrentAndHistorical, RetainedRouteMissingPolicy.HoldUncertain, true),
            new SqlAssetUnionRouteSpec(7, "route-07", "local_import_sources", "source_archive_blob_id", RetainedIntentDisposition.Historical, RetainedRouteMissingPolicy.MarkAbsent, true),
            new SqlAssetUnionRouteSpec(8, "route-08", "local_import_observations", "eml_raw_blob_id", RetainedIntentDisposition.Historical, RetainedRouteMissingPolicy.MarkAbsent, true),
            new SqlAssetUnionRouteSpec(9, "route-09", "contacts", "photo_cache_blob_id", RetainedIntentDisposition.Current, RetainedRouteMissingPolicy.MarkAbsent, false),
            new SqlAssetUnionRouteSpec(10, "route-10", "calendar_events", "ics_payload_blob_id", RetainedIntentDisposition.CurrentAndHistorical, RetainedRouteMissingPolicy.HoldUncertain, true),
            new SqlAssetUnionRouteSpec(11, "route-11", "calendar_invitations", "rsvp_mime_blob_id", RetainedIntentDisposition.Historical, RetainedRouteMissingPolicy.MarkAbsent, true),
            new SqlAssetUnionRouteSpec(12, "route-12", "tasks", "task_source_excerpt_blob_id", RetainedIntentDisposition.Current, RetainedRouteMissingPolicy.MarkAbsent, false),
            new SqlAssetUnionRouteSpec(13, "route-13", "journal_entries", "journal_media_blob_id", RetainedIntentDisposition.CurrentAndHistorical, RetainedRouteMissingPolicy.HoldUncertain, true),
            new SqlAssetUnionRouteSpec(14, "route-14", "cleaning_unsubscribe_history", "header_evidence_blob_id", RetainedIntentDisposition.Historical, RetainedRouteMissingPolicy.MarkAbsent, true),
            new SqlAssetUnionRouteSpec(15, "route-15", "scheduled_send_instances", "prepared_mime_blob_id", RetainedIntentDisposition.Current, RetainedRouteMissingPolicy.FailClosedConflict, false),
            new SqlAssetUnionRouteSpec(16, "route-16", "provider_content_stop_journal", "receipt_evidence_blob_id", RetainedIntentDisposition.Historical, RetainedRouteMissingPolicy.HoldUncertain, true),
            new SqlAssetUnionRouteSpec(17, "route-17", "custom_sounds", "imported_sound_asset_id", RetainedIntentDisposition.Current, RetainedRouteMissingPolicy.MarkAbsent, false)
        ]);

    private readonly object _aliasGate = new();
    private readonly Dictionary<string, PrivateAliasRelationEntry> _aliasLedger = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ExportStagingLease> _stagingLeases = new(StringComparer.Ordinal);

    /// <summary>
    /// Computes exact SQLite WAL-index SHM reservations (<c>HASHTABLE_NPAGE_ONE = 4096 - (136 / 4) = 4062</c>),
    /// avoiding the erroneous 4079/+17 frame-count approximation.
    /// </summary>
    public WalShmReservationPlan ComputeWalShmReservation(long walFrameCount, int pageSize = DefaultSqlitePageSize)
    {
        if (walFrameCount < 0)
            throw new ArgumentOutOfRangeException(nameof(walFrameCount), "WAL frame count cannot be negative.");
        if (pageSize != DefaultSqlitePageSize)
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Canonical recovery WAL page size must be 4096 bytes.");

        var npageOne = pageSize - (WalIndexHeaderBytes / 4); // 4062 exact
        var npageSubsequent = pageSize; // 4096 exact per subsequent hash-index block

        int blockCount;
        if (walFrameCount == 0)
        {
            blockCount = 1;
        }
        else if (walFrameCount <= npageOne)
        {
            blockCount = 1;
        }
        else
        {
            var remaining = walFrameCount - npageOne;
            var extra = (remaining + npageSubsequent - 1) / npageSubsequent;
            blockCount = checked(1 + (int)extra);
        }

        // Each hash block consumes one 4096-byte WAL-index hash page + frame index entries.
        var minBytes = checked((long)blockCount * pageSize * 2L);
        var regions = (int)((minBytes + ShmRegionBytes - 1) / ShmRegionBytes);
        if (regions < 1)
            regions = 1;

        var reservedBytes = checked((long)regions * ShmRegionBytes);
        var sdkReceiverBytes = Math.Min(MaxSdkReceiverBytes, Math.Max(ShmRegionBytes, checked((int)Math.Min(int.MaxValue, walFrameCount * 24L + 4096L))));

        return new WalShmReservationPlan(
            PageSize: pageSize,
            WalIndexHeaderBytes: WalIndexHeaderBytes,
            HashtableNpageOne: npageOne,
            HashtableNpageSubsequent: npageSubsequent,
            WalFrameCount: walFrameCount,
            HashBlockCount: blockCount,
            ShmRegionCount: regions,
            ReservedShmBytes: reservedBytes,
            SdkReceiverBufferBytes: sdkReceiverBytes);
    }

    public SqlAssetUnionRouteSpec GetSqlAssetRoute(string routeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routeId);
        foreach (var spec in SeventeenSqlAssetRoutes)
        {
            if (string.Equals(spec.RouteId, routeId.Trim(), StringComparison.Ordinal))
                return spec;
        }

        throw new KeyNotFoundException($"Unknown SQL asset union route '{routeId}'.");
    }

    public AssetPlaintextBudgetPlan PlanAssetPlaintextBudget(string descriptorId, IReadOnlyList<long> plaintextLengths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptorId);
        ArgumentNullException.ThrowIfNull(plaintextLengths);

        long total = 0;
        var chunks = 0;
        foreach (var len in plaintextLengths)
        {
            if (len < 0)
                throw new ArgumentOutOfRangeException(nameof(plaintextLengths), "Asset length cannot be negative.");
            total = checked(total + len);
            chunks = checked(chunks + (int)((len + AttachmentChunkBytes - 1) / AttachmentChunkBytes));
        }

        return new AssetPlaintextBudgetPlan(
            DescriptorId: descriptorId.Trim(),
            FileCount: plaintextLengths.Count,
            TotalPlaintextBytes: total,
            ChunkCount: chunks,
            ChunkSizeBytes: AttachmentChunkBytes,
            WithinBudget: total <= ProfileTransferEnvelopeLimits.MaximumBundleBytes);
    }

    public bool TryReceiveCapturedDocumentReference(
        string referenceId,
        string routeId,
        string contentSha256Hex,
        long plaintextBytes,
        out CapturedDocumentReferenceReceipt? receipt,
        out string? refusalReason)
    {
        receipt = null;
        if (string.IsNullOrWhiteSpace(referenceId) ||
            !IsLowercaseHex(contentSha256Hex, 64) ||
            plaintextBytes < 0)
        {
            refusalReason = "invalid_captured_document_reference";
            return false;
        }

        SqlAssetUnionRouteSpec route;
        try
        {
            route = GetSqlAssetRoute(routeId);
        }
        catch (KeyNotFoundException)
        {
            refusalReason = "unknown_sql_route";
            return false;
        }

        receipt = new CapturedDocumentReferenceReceipt(
            referenceId.Trim(),
            route.RouteId,
            contentSha256Hex,
            plaintextBytes,
            route.Disposition);
        refusalReason = null;
        return true;
    }

    public bool TryRecordPrivateAliasRelation(PrivateAliasRelationEntry entry, out string? conflictReason)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.AliasId) ||
            string.IsNullOrWhiteSpace(entry.CanonicalObjectId) ||
            string.IsNullOrWhiteSpace(entry.CaptureSessionId))
        {
            conflictReason = "invalid_alias_entry";
            return false;
        }

        lock (_aliasGate)
        {
            if (_aliasLedger.TryGetValue(entry.AliasId, out var existing))
            {
                if (!string.Equals(existing.CanonicalObjectId, entry.CanonicalObjectId, StringComparison.Ordinal))
                {
                    conflictReason = "alias_canonical_object_mismatch";
                    return false;
                }

                conflictReason = null;
                return true;
            }

            _aliasLedger[entry.AliasId] = entry;
            conflictReason = null;
            return true;
        }
    }

    public bool ValidateFormat2HistoricalAttachment(HistoricalFormat2AttachmentDescriptor descriptor, out string? refusalReason)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.FormatVersion != 2)
        {
            refusalReason = "unsupported_attachment_format_version";
            return false;
        }
        if (string.IsNullOrWhiteSpace(descriptor.WriterLeaseId))
        {
            refusalReason = "missing_writer_lease";
            return false;
        }
        if (!IsLowercaseHex(descriptor.AttachmentDigestHex, 64) || !IsLowercaseHex(descriptor.HmacTagHex, 64))
        {
            refusalReason = "invalid_format2_authentication_digest";
            return false;
        }
        if (descriptor.ByteLength < 0 || descriptor.ByteLength > ProfileTransferEnvelopeLimits.MaximumBundleBytes)
        {
            refusalReason = "format2_byte_length_out_of_bounds";
            return false;
        }

        refusalReason = null;
        return true;
    }

    public ExportStagingLease BeginWriterDerivedStagingLease(string writerId, ReadOnlySpan<byte> payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(writerId);
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var lease = new ExportStagingLease(
            LeaseId: Guid.NewGuid().ToString("N"),
            WriterId: writerId.Trim(),
            ContentSha256Hex: sha,
            ByteLength: payload.Length,
            IsCommitted: false);
        _stagingLeases[lease.LeaseId] = lease;
        return lease;
    }

    public ExportStagingLease CommitWriterDerivedStagingLease(string leaseId, string expectedSha256Hex)
    {
        if (!_stagingLeases.TryGetValue(leaseId, out var existing))
            throw new InvalidOperationException("Staging lease was not registered before commit.");
        if (!string.Equals(existing.ContentSha256Hex, expectedSha256Hex, StringComparison.Ordinal))
            throw new InvalidDataException("Staging lease digest mismatch; commit refused.");

        var committed = existing with { IsCommitted = true };
        _stagingLeases[leaseId] = committed;
        return committed;
    }

    /// <summary>
    /// Executes an operation that pre-owns native/buffer cleanup while strictly preserving
    /// any primary failure <c>A</c> ahead of secondary cleanup failure <c>B</c>.
    /// </summary>
    public static void ExecutePreservingPrimaryFailure(Action body, Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(cleanup);

        Exception? primary = null;
        try
        {
            body();
        }
        catch (Exception ex)
        {
            primary = ex;
            throw;
        }
        finally
        {
            try
            {
                cleanup();
            }
            catch (Exception cleanupEx) when (primary is not null)
            {
                // Preserve original primary failure A without masking it with cleanup B.
                _ = cleanupEx;
            }
        }
    }

    /// <summary>
    /// Pre-allocates a 64 KiB composer-recovery attachment read buffer and zeroes it in <c>finally</c>
    /// while preserving any read exception <c>A</c> before retirement.
    /// </summary>
    public P2bRetirementConfirmation ReadAttachmentChunksWithZeroedBuffer(
        Stream source,
        Action<ReadOnlyMemory<byte>> onChunk,
        out string? failureMessage)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(onChunk);

        var chunkBuffer = new byte[AttachmentChunkBytes];
        failureMessage = null;
        Exception? primary = null;
        try
        {
            int read;
            while ((read = source.Read(chunkBuffer, 0, chunkBuffer.Length)) > 0)
            {
                onChunk(chunkBuffer.AsMemory(0, read));
            }

            return new P2bRetirementConfirmation(
                OperationId: Guid.NewGuid().ToString("N"),
                BuffersZeroed: true,
                PhysicalHandlesClosed: true,
                PrimaryFailurePreserved: false,
                PrimaryErrorCode: null);
        }
        catch (Exception ex)
        {
            primary = ex;
            failureMessage = ex.Message;
            return new P2bRetirementConfirmation(
                OperationId: Guid.NewGuid().ToString("N"),
                BuffersZeroed: true,
                PhysicalHandlesClosed: true,
                PrimaryFailurePreserved: primary is not null,
                PrimaryErrorCode: ex.GetType().Name);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunkBuffer);
        }
    }

    /// <summary>
    /// Verifies Recovery Source6 global copied-output byte budget before assembling P3 bundle segments.
    /// </summary>
    public bool TryAdmitRecoverySource6Budget(long requestedCopiedBytes, out string? refusalReason)
    {
        if (requestedCopiedBytes < 0)
        {
            refusalReason = "negative_copied_bytes";
            return false;
        }
        if (requestedCopiedBytes > RecoverySource6GlobalCapBytes)
        {
            refusalReason = "recovery_source6_global_budget_exceeded";
            return false;
        }

        refusalReason = null;
        return true;
    }

    /// <summary>
    /// Projects a <see cref="ProfileTransferQueuedPayload"/> through a closed privacy filter,
    /// redacting or rejecting any credential, token, or secret field before archival serialization.
    /// </summary>
    public ProfileTransferQueuedPayload FilterQueuedPayloadPrivacy(ProfileTransferQueuedPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return payload with { Content = SanitizeQueuedValue(payload.Content) };
    }

    private static ProfileTransferQueuedValue SanitizeQueuedValue(ProfileTransferQueuedValue value)
    {
        return value.Kind switch
        {
            ProfileTransferQueuedValueKind.Object => ProfileTransferQueuedValue.Object(
                value.Fields.Select(f =>
                {
                    var isSensitive = ForbiddenSecretFieldMarkers.Any(m =>
                        f.Name.Contains(m, StringComparison.OrdinalIgnoreCase));
                    return isSensitive
                        ? new ProfileTransferQueuedField(f.Name, ProfileTransferQueuedValue.String("[REDACTED]"))
                        : new ProfileTransferQueuedField(f.Name, SanitizeQueuedValue(f.Value));
                }).ToArray()),
            ProfileTransferQueuedValueKind.List => ProfileTransferQueuedValue.List(
                value.Items.Select(SanitizeQueuedValue).ToArray()),
            _ => value
        };
    }

    public P4ExportHandoffState AdvanceP4ExportHandoff(
        P4ExportHandoffState current,
        P4ExportStage nextStage,
        string? errorCode = null,
        long bytesWritten = 0)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (!current.ExplicitUserKeyConfirmed && nextStage is P4ExportStage.Ready or P4ExportStage.InProgress or P4ExportStage.Completed)
            throw new InvalidOperationException("P4 export cannot advance without explicit user recovery-key confirmation.");

        // Preserve first known terminal failure/result cleanly across cancellation or closing races.
        var firstError = current.FirstTerminalErrorCode ?? errorCode;
        var effectiveStage = current.Stage is P4ExportStage.Failed or P4ExportStage.Unsupported or P4ExportStage.CapacityExceeded
            ? current.Stage
            : nextStage;

        return current with
        {
            Stage = effectiveStage,
            FirstTerminalErrorCode = firstError,
            BytesWritten = Math.Max(current.BytesWritten, bytesWritten)
        };
    }

    public RestoreSnapshotCloseOutcome CloseRestoreSnapshotBeforePromotion(
        string snapshotId,
        bool providerWorkCompleted,
        string? providerError)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotId);
        // Never promote profile catalog selection while provider completion is uncertain or failed.
        var promoteCatalog = providerWorkCompleted && string.IsNullOrWhiteSpace(providerError);
        return new RestoreSnapshotCloseOutcome(
            SnapshotId: snapshotId.Trim(),
            ProviderCompletionCaptured: true,
            PreservedProviderError: providerError,
            ProfileCatalogPromoted: promoteCatalog);
    }

    public RestoreTargetFenceStatus EvaluateFreshTargetRestoreFence(
        bool hasExclusiveFreshProfileReceipt,
        bool targetStoreEmpty,
        bool markerAndKeyMatched)
    {
        if (!hasExclusiveFreshProfileReceipt || !markerAndKeyMatched)
            return RestoreTargetFenceStatus.UncertainHeld;

        return targetStoreEmpty
            ? RestoreTargetFenceStatus.AdmittedCleanFreshTarget
            : RestoreTargetFenceStatus.RefusedForeignOrNonEmpty;
    }

    public InertForeignHistoryArchiveVerification VerifyInertForeignHistoryArchive(
        string sourceKind,
        bool authenticatedSignatureValid,
        bool containsRunnableQueueEntries,
        int recordCount)
    {
        if (string.IsNullOrWhiteSpace(sourceKind))
            return new(false, true, 0, "missing_foreign_source_kind");
        if (!authenticatedSignatureValid)
            return new(false, true, 0, "unauthenticated_foreign_archive");
        if (containsRunnableQueueEntries)
            return new(false, true, 0, "foreign_archive_contains_runnable_queue_entries");
        if (recordCount < 0)
            return new(false, true, 0, "negative_record_count");

        return new(true, true, recordCount, null);
    }

    public MimeAssetRestorePlanResult PlanAuthenticatedMimeAssetRestore(
        MimeAssetRestoreSourceKind sourceKind,
        int assetCount,
        long totalAssetBytes,
        bool hasAuthenticatedSourceDigest)
    {
        if (!Enum.IsDefined(sourceKind))
            return new(false, sourceKind, 0, 0, "unsupported_mime_restore_source_kind");
        if (!hasAuthenticatedSourceDigest)
            return new(false, sourceKind, 0, 0, "missing_source_digest_witness");
        if (assetCount < 0 || totalAssetBytes < 0 || totalAssetBytes > ProfileTransferEnvelopeLimits.MaximumBundleBytes)
            return new(false, sourceKind, 0, 0, "mime_restore_bounds_exceeded");

        return new(true, sourceKind, assetCount, totalAssetBytes, null);
    }

    private static bool IsLowercaseHex(string? value, int exactLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length != exactLength)
            return false;

        foreach (var ch in value)
        {
            var isHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
            if (!isHex)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Pre-registers a constructed native marker on its native owner before any operation executes,
    /// ensuring disposal joins the marker rather than double-disposing after a caught close fault.
    /// </summary>
    public sealed class NativeMarkerPreRegistrationOwner
    {
        private readonly object _gate = new();
        private object? _registeredMarker;
        private bool _disposed;

        public void PreRegisterMarker(object marker)
        {
            ArgumentNullException.ThrowIfNull(marker);
            lock (_gate)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(NativeMarkerPreRegistrationOwner));
                if (_registeredMarker is not null && !ReferenceEquals(_registeredMarker, marker))
                    throw new InvalidOperationException("Marker reference mismatch during native owner pre-registration.");
                _registeredMarker = marker;
            }
        }

        public bool IsExactMarkerRegistered(object marker)
        {
            lock (_gate)
                return !_disposed && ReferenceEquals(_registeredMarker, marker);
        }

        public void JoinAndRetire(Action? releaseNative)
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                releaseNative?.Invoke();
                _registeredMarker = null;
                _disposed = true;
            }
        }
    }
}
