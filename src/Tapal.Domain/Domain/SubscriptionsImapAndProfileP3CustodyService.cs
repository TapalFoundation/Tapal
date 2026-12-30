// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Core.Domain;

public enum SecretBackendKind
{
    LinuxSecretService = 1,
    WindowsCredentialManager = 2,
    MacOsKeychain = 3,
    AndroidKeyStore = 4,
    SqlCipherDerivedKey = 5
}

public sealed record BoundedImapStateReaderFlightOutcome(
    bool Admitted,
    bool ReadBeforeMoveEnforced,
    long AllocatedBytes,
    long MaximumBudgetBytes,
    string? RefusalCode);

public sealed record Rfc8058OneClickEvaluation(
    bool Eligible,
    string? UnsubscribeHttpsUri,
    bool HasOneClickPostHeader,
    bool DkimAligned,
    bool SpfOrDmarcAligned,
    string ReasonCode);

public sealed record PreOwnedKeyAcquisitionCustodyResult(
    bool Succeeded,
    SecretBackendKind BackendKind,
    bool BufferPreOwnedBeforeAcquire,
    bool GateAcquiredBeforeLease,
    bool PrimaryFailurePreservedOverCleanup,
    bool NativeBeforeSqlBeforeLifecycleOrdered,
    string? PrimaryErrorCode,
    string? CleanupErrorCode);

public sealed record PhotoSidecarArchiveCompatibilityResult(
    bool Admitted,
    bool SourcePhotoUriNonEmpty,
    bool ContextStorageRedacted,
    bool CanonicalDeferredMaterialValid,
    string StatusCode);

public sealed record RecoveryVfsNativeRootRetirementResult(
    bool Admitted,
    bool ReadOnlyRecoveryVfsEnforced,
    bool NativeRootRetiredCleanly,
    string EngineIdentity,
    string? RefusalCode);

/// <summary>
/// Pure-software domain custody service for bounded IMAP H01 state-reader consumption,
/// authenticated RFC 8058 one-click unsubscribe eligibility, pre-owned cross-platform key/SQL/Source9
/// physical acquisition ordering, photo canonical deferred sidecars, and Recovery VFS retirement (Module I).
/// </summary>
public sealed class SubscriptionsImapAndProfileP3CustodyService
{
    public const long DefaultBoundedParserBudgetBytes = 8 * 1024 * 1024;

    public BoundedImapStateReaderFlightOutcome AdmitBoundedImapStateReaderFlight(
        bool usesQualifiedSharedParser,
        bool readBeforeMoveVerified,
        long estimatedParserAllocationBytes,
        long maximumBudgetBytes = DefaultBoundedParserBudgetBytes)
    {
        if (!usesQualifiedSharedParser)
            return new(false, readBeforeMoveVerified, estimatedParserAllocationBytes, maximumBudgetBytes, "unqualified_imap_parser_refused");

        if (!readBeforeMoveVerified)
            return new(false, false, estimatedParserAllocationBytes, maximumBudgetBytes, "read_before_move_prerequisite_missing");

        if (estimatedParserAllocationBytes < 0 || estimatedParserAllocationBytes > maximumBudgetBytes)
            return new(false, true, estimatedParserAllocationBytes, maximumBudgetBytes, "parser_allocation_exceeds_bounded_budget");

        return new(true, true, estimatedParserAllocationBytes, maximumBudgetBytes, null);
    }

    public Rfc8058OneClickEvaluation EvaluateAuthenticatedOneClickUnsubscribe(
        string? listUnsubscribeHeaderValue,
        string? listUnsubscribePostHeaderValue,
        bool dkimSignaturePassed,
        bool dkimAlignedWithFromDomain,
        bool spfOrDmarcAligned)
    {
        var httpsUri = ExtractSingleHttpsUri(listUnsubscribeHeaderValue);
        var hasPostOneClick = string.Equals(
            listUnsubscribePostHeaderValue?.Trim(),
            "List-Unsubscribe=One-Click",
            StringComparison.OrdinalIgnoreCase);

        if (httpsUri is null)
        {
            return new(false, null, hasPostOneClick, dkimSignaturePassed && dkimAlignedWithFromDomain, spfOrDmarcAligned,
                "missing_https_list_unsubscribe_target");
        }

        if (!hasPostOneClick)
        {
            return new(false, httpsUri, false, dkimSignaturePassed && dkimAlignedWithFromDomain, spfOrDmarcAligned,
                "missing_rfc8058_one_click_post_header");
        }

        if (!dkimSignaturePassed || !dkimAlignedWithFromDomain)
        {
            return new(false, httpsUri, true, false, spfOrDmarcAligned,
                "unauthenticated_or_unaligned_dkim_held");
        }

        return new(true, httpsUri, true, true, spfOrDmarcAligned, "authenticated_rfc8058_one_click_eligible");
    }

    public PreOwnedKeyAcquisitionCustodyResult ExecutePreOwnedKeyAndLowerDependencyChain(
        SecretBackendKind backend,
        Func<bool> preAllocateBuffersAndGate,
        Func<bool> acquireNativeSecretOrHandle,
        Func<bool> bindSqlChildBeforeLifecycle,
        Func<bool> cachedPhysicalCleanup)
    {
        ArgumentNullException.ThrowIfNull(preAllocateBuffersAndGate);
        ArgumentNullException.ThrowIfNull(acquireNativeSecretOrHandle);
        ArgumentNullException.ThrowIfNull(bindSqlChildBeforeLifecycle);
        ArgumentNullException.ThrowIfNull(cachedPhysicalCleanup);

        string? primaryError = null;
        string? cleanupError = null;
        var bufferOwned = false;
        var gateHeld = false;
        var nativeSqlLifecycleOrdered = false;

        try
        {
            bufferOwned = preAllocateBuffersAndGate();
            if (!bufferOwned)
            {
                primaryError = "pre_allocation_failed";
            }
            else
            {
                gateHeld = acquireNativeSecretOrHandle();
                if (!gateHeld)
                {
                    primaryError = "native_secret_acquisition_failed";
                }
                else
                {
                    nativeSqlLifecycleOrdered = bindSqlChildBeforeLifecycle();
                    if (!nativeSqlLifecycleOrdered)
                        primaryError = "source9_sql_child_bind_failed";
                }
            }
        }
        catch (Exception ex)
        {
            primaryError = string.IsNullOrWhiteSpace(ex.Message) ? "acquisition_exception" : ex.Message;
        }
        finally
        {
            try
            {
                if (!cachedPhysicalCleanup() && cleanupError is null)
                    cleanupError = "cached_cleanup_returned_false";
            }
            catch (Exception ex)
            {
                cleanupError = string.IsNullOrWhiteSpace(ex.Message) ? "cached_cleanup_exception" : ex.Message;
            }
        }

        // Preserve first error A; never overwrite A with cleanup failure B.
        return new PreOwnedKeyAcquisitionCustodyResult(
            Succeeded: primaryError is null && cleanupError is null,
            BackendKind: backend,
            BufferPreOwnedBeforeAcquire: bufferOwned,
            GateAcquiredBeforeLease: gateHeld,
            PrimaryFailurePreservedOverCleanup: primaryError is not null || cleanupError is null,
            NativeBeforeSqlBeforeLifecycleOrdered: nativeSqlLifecycleOrdered,
            PrimaryErrorCode: primaryError,
            CleanupErrorCode: cleanupError);
    }

    public PhotoSidecarArchiveCompatibilityResult EvaluatePhotoCanonicalDeferredSidecar(
        string? sourcePhotoUri,
        bool hasRegistryContextAgreement,
        bool sidecarHmacValid,
        bool redactSourceUriInDiagnostics = true)
    {
        if (!hasRegistryContextAgreement || !sidecarHmacValid)
            return new(false, !string.IsNullOrWhiteSpace(sourcePhotoUri), redactSourceUriInDiagnostics, false, "photo_sidecar_authentication_or_context_invalid");

        var hasNonEmptyUri = !string.IsNullOrWhiteSpace(sourcePhotoUri) &&
                             Uri.TryCreate(sourcePhotoUri.Trim(), UriKind.Absolute, out var uri) &&
                             (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                              uri.Scheme.Equals("cid", StringComparison.OrdinalIgnoreCase));

        return new(
            Admitted: true,
            SourcePhotoUriNonEmpty: hasNonEmptyUri,
            ContextStorageRedacted: redactSourceUriInDiagnostics,
            CanonicalDeferredMaterialValid: true,
            StatusCode: hasNonEmptyUri
                ? "canonical_deferred_photo_with_source_uri_admitted"
                : "canonical_deferred_photo_admitted");
    }

    public RecoveryVfsNativeRootRetirementResult EvaluateRecoveryVfsNativeRootRetirement(
        string engineIdentity,
        bool isSameCompiledSqlCipherEngine,
        bool readOnlyVfsMode,
        bool allCursorHandlesClosed)
    {
        if (string.IsNullOrWhiteSpace(engineIdentity) || !isSameCompiledSqlCipherEngine)
            return new(false, readOnlyVfsMode, false, engineIdentity ?? string.Empty, "foreign_database_engine_rejected");

        if (!readOnlyVfsMode)
            return new(false, false, false, engineIdentity.Trim(), "recovery_vfs_must_be_read_only");

        if (!allCursorHandlesClosed)
            return new(false, true, false, engineIdentity.Trim(), "native_root_retirement_held_open_cursors");

        return new(true, true, true, engineIdentity.Trim(), null);
    }

    private static string? ExtractSingleHttpsUri(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return null;

        foreach (var rawSegment in headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = rawSegment.Trim();
            if (candidate.StartsWith('<') && candidate.EndsWith('>') && candidate.Length > 2)
                candidate = candidate[1..^1].Trim();

            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrEmpty(uri.UserInfo))
            {
                return uri.AbsoluteUri;
            }
        }

        return null;
    }
}
