// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class Wave60AccountRegistryAndProviderCustodyUnitTests
{
    private static readonly string Digest64 = new('e', 64);

    [Fact]
    public void AccountRegistryV1_schema3_cross_store_digest_and_secret_retirement_enforce_custody()
    {
        var svc = new AccountRegistryAndCredentialCustodyService();

        var holdQueue = svc.PreflightArchiveAccountDeletion(
            new("acct-1", "inc-1", PendingQueueRowCount: 2, RetainedProviderHistoryRowCount: 4, CrossAccountSharedAttachmentRefCount: 0, HasActivePopScope: true, HasExplicitOperationLease: true));
        Assert.False(holdQueue.Admitted);
        Assert.Equal("pending_queue_rows_hold", holdQueue.RefusalCode);

        var preflightOk = svc.PreflightArchiveAccountDeletion(
            new("acct-1", "inc-1", PendingQueueRowCount: 0, RetainedProviderHistoryRowCount: 3, CrossAccountSharedAttachmentRefCount: 1, HasActivePopScope: true, HasExplicitOperationLease: true));
        Assert.True(preflightOk.Admitted);
        Assert.Equal(4, preflightOk.TotalDeleteFootprintRows);
        Assert.True(preflightOk.RequiresTombstoneSynthesis);

        Assert.False(svc.TryAdmitOperationScopedRemovalEntry("DirectSqlDelete", null, isLegacyDirectSqlEntry: true, out var legacyErr));
        Assert.Equal("legacy_direct_removal_entry_blocked", legacyErr);
        Assert.True(svc.TryAdmitOperationScopedRemovalEntry("OperationRemovalCoordinator", "lease-77", isLegacyDirectSqlEntry: false, out _));

        var reconcile = svc.ReconcileArchiveRemovalRestartProtocol(
            new("op-9", "acct-1", PriorIntentInFlight: true, HasActivePopScope: true, ["hist-1", "hist-2", "hist-1"]));
        Assert.True(reconcile.CanComplete);
        Assert.True(reconcile.ReconciledOlderIntent);
        Assert.Equal(3, reconcile.SynthesizedTombstoneCount);

        var diagRejected = svc.EvaluateAuthenticatedRegistryV1Observation(
            RegistryV1ReadScope.CurrentPlatformObserver,
            matchesCurrentFrameworkOwnership: false,
            usesLegacyFifteenFileLayout: true,
            [("work", "gmail", "secret-token")]);
        Assert.False(diagRejected.Admitted);
        Assert.Equal("stale_fifteen_file_v2_proposal_rejected", diagRejected.RefusalCode);

        var diagOk = svc.EvaluateAuthenticatedRegistryV1Observation(
            RegistryV1ReadScope.CurrentPlatformObserver,
            matchesCurrentFrameworkOwnership: true,
            usesLegacyFifteenFileLayout: false,
            [("primary", "gmail", "token-secret")]);
        Assert.True(diagOk.Admitted);
        Assert.True(diagOk.PathsRedacted);
        Assert.DoesNotContain("token-secret", diagOk.SanitizedAccountSummaries[0], StringComparison.Ordinal);

        var tracePlan = svc.PlanPrivateConfigRootAndIsolatedStartupTrace("Tapal/config", "startup.log");
        Assert.True(tracePlan.StartupTraceIsolatedFromConfigRoot);
        Assert.True(tracePlan.AtomicPublishRequired);

        var badWire = svc.ValidateSchema3CredentialSelection(
            new("acct-1", Schema3CredentialSelectionTag.Held, Schema3HoldKind.None, null, 2, null));
        Assert.False(badWire.IsValid);
        Assert.Equal("schema3_held_requires_explicit_hold_kind", badWire.RefusalCode);

        var goodWire = svc.ValidateSchema3CredentialSelection(
            new("acct-1", Schema3CredentialSelectionTag.Active, Schema3HoldKind.None, "sec-1", 4, "user@example.com"));
        Assert.True(goodWire.IsValid);

        var receipts = new CrossStoreReceiptInputs("p1", "c1", "s1", "pop1", "ph1", "cfg1");
        Assert.Throws<InvalidOperationException>(() =>
            svc.SealTerminalConfigurationReceipt("op-1", "acct-1", "gmail", "user@example.com", "fp-1", "wit-1", 2, receipts, "wit-A", "wit-B"));
        var seal = svc.SealTerminalConfigurationReceipt("op-1", "acct-1", "gmail", "user@example.com", "fp-1", "wit-1", 2, receipts, "wit-A", "wit-A");
        Assert.True(seal.PimOwnershipPredicatesRechecked);
        Assert.Equal(64, seal.CrossStoreCompletionDigestSha256Hex.Length);

        var retained = svc.EvaluateCrossProcessSecretRetirement(
            new("sec-shared", LiveAccountReferenceCount: 2, IsCandidateOrphan: false, ProcessWriterGeneration: 5, HasActiveOAuthLease: false, PriorSecretRetainedOnReconnect: true, AmbiguousReconnectExpectedGeneration: null));
        Assert.False(retained.ShouldRetireNow);
        Assert.True(retained.RetainPriorSecret);

        var mismatchGen = svc.EvaluateCrossProcessSecretRetirement(
            new("sec-graph", LiveAccountReferenceCount: 0, IsCandidateOrphan: true, ProcessWriterGeneration: 7, HasActiveOAuthLease: false, PriorSecretRetainedOnReconnect: true, AmbiguousReconnectExpectedGeneration: 7),
            observedReadbackGeneration: 6);
        Assert.False(mismatchGen.ShouldRetireNow);
        Assert.Equal("ambiguous_reconnect_generation_mismatch_hold", mismatchGen.DispositionCode);

        var retireOk = svc.EvaluateCrossProcessSecretRetirement(
            new("sec-graph", LiveAccountReferenceCount: 0, IsCandidateOrphan: true, ProcessWriterGeneration: 7, HasActiveOAuthLease: false, PriorSecretRetainedOnReconnect: true, AmbiguousReconnectExpectedGeneration: 7),
            observedReadbackGeneration: 7);
        Assert.True(retireOk.ShouldRetireNow);
        Assert.True(retireOk.CleanupCandidateOrphan);
    }

    [Fact]
    public void MailProvider_RFC2047_transport_IMAP_history_POP3_UIDL_and_PIM_custody_enforce_contracts()
    {
        var svc = new MailProviderPimAndQueueCustodyService();

        Assert.False(svc.ValidateThunderbirdRootAndSqliteAddressBook("r1", "r2", "srv", "srv", "obj-1", true, false).Admitted);
        Assert.True(svc.ValidateThunderbirdRootAndSqliteAddressBook("r1", "r1", "srv", "srv", "obj-1", true, false).ReadOnlyAddressBookWalAdmitted);

        var picker = svc.IssuePickerStreamProvenance("run-55", "../archive.mbox", 2048, Digest64);
        Assert.Null(picker.PrivateFilePath);
        Assert.Equal("PickerStream", picker.OriginType);
        Assert.Equal("archive.mbox", picker.DisplayFileName);

        var apple = svc.PlanAppleMailMigration("folder-1", exactFolderMappingResolved: false, partialRunIdentity: "run-am-1");
        Assert.True(apple.ExcludesMailAppAccountConfig);
        Assert.True(apple.ExcludesEnvelopeIndex);
        Assert.True(apple.HoldsMoveRulesUntilFolderMapped);

        var blobBoundary = svc.AdmitGlobalStorageRecoveryBoundary(3, "blob-root-1", nativeIdentityAndAliasVerified: true, callerWiredToGenericBlobPipeline: false);
        Assert.False(blobBoundary.GenericBlobPathAvailable);

        var taskBoot = svc.EvaluateLocalTaskBootstrapAndKeychainTransfer(true, "/isolated/home", true, true, isIosDeviceOnlyKeychainTransfer: false);
        Assert.True(taskBoot.Admitted);
        Assert.True(taskBoot.HonorsTapalHomeOverride);

        var (subjOk, encodedSubj, _) = svc.EncodeBoundedGmailRfc2047Subject(new string('മ', 40), is7BitTextLeaf: true);
        Assert.True(subjOk);
        Assert.StartsWith("=?UTF-8?B?", encodedSubj, StringComparison.Ordinal);
        Assert.All(encodedSubj.Split("\r\n "), static line => Assert.True(line.Length <= MailProviderPimAndQueueCustodyService.MaxRfc2047EncodedWordLength));
        Assert.False(svc.EncodeBoundedGmailRfc2047Subject("bad\r\nBcc: evil@example.com").Valid);

        Assert.False(svc.ValidateProviderTransportCustody(new("https://evil.example/v1"), "graph.microsoft.com", false, false).Admitted);
        Assert.True(svc.ValidateProviderTransportCustody(new("https://graph.microsoft.com/v1.0/me"), "graph.microsoft.com", false, false).OriginPinned);

        Assert.False(svc.EvaluateGmailAndGraphReplayAndPimCustody(null, "sub", "sub", "q1", "q1", 1, 1).Admitted);
        Assert.True(svc.EvaluateGmailAndGraphReplayAndPimCustody("inc-1", "sub-1", "sub-1", "q1", "q1", 3, 3, isGraphMove: true, immutableItemId: "AAkALg==").Admitted);

        var revReceipt = svc.IssueReviewedProviderCompletionReceipt("rcp-1", "acct-1", "prin-1", "cyc-1", "review_required");
        Assert.Equal("completed", revReceipt.NextState);
        Assert.True(revReceipt.PurposeBoundErasureTombstoneIssued);

        var imapState = new ImapSingleFolderHistoryState("acct-1", "INBOX/Archive", 100, 0, 0, IsStopped: false, IsCompleted: false);
        imapState = svc.AdvanceSingleFolderHistory(imapState, ImapHistoryPaginationAction.Continue, 50, reachedFolderStart: false);
        Assert.Equal(50, imapState.FetchedHeadersCount);
        imapState = svc.AdvanceSingleFolderHistory(imapState, ImapHistoryPaginationAction.Stop, 0, reachedFolderStart: false);
        Assert.True(imapState.IsStopped);

        Assert.False(svc.EvaluatePop3UidlAdmission(false, "uidl-1", true).Admitted);
        Assert.True(svc.EvaluatePop3UidlAdmission(true, "uidl-1", true).Admitted);

        Assert.False(svc.EvaluatePimAtomicObservationAndRemoteDispatch(true, true, true, forgedLocalOnlyCardDetected: true, false).Admitted);
        Assert.True(svc.EvaluatePimAtomicObservationAndRemoteDispatch(true, true, true, forgedLocalOnlyCardDetected: false, false).Admitted);
        Assert.True(svc.ValidateImapMoveSeparationAndHeldSendPredicates(4, 4, hasProductionCaller: true, redundantSqlOwnerPredicateRemovedSafely: false).Admitted);
    }

    [Fact]
    public void Subscriptions_RFC8058_DKIM_alignment_Source9_lower_custody_and_RecoveryVFS_hold()
    {
        var svc = new SubscriptionsImapAndProfileP3CustodyService();

        Assert.False(svc.AdmitBoundedImapStateReaderFlight(false, true, 1024).Admitted);
        Assert.True(svc.AdmitBoundedImapStateReaderFlight(true, true, 4096).Admitted);

        var unauthOneClick = svc.EvaluateAuthenticatedOneClickUnsubscribe(
            "<https://lists.example.org/unsub?id=42>",
            "List-Unsubscribe=One-Click",
            dkimSignaturePassed: false,
            dkimAlignedWithFromDomain: false,
            spfOrDmarcAligned: true);
        Assert.False(unauthOneClick.Eligible);
        Assert.Equal("unauthenticated_or_unaligned_dkim_held", unauthOneClick.ReasonCode);

        var validOneClick = svc.EvaluateAuthenticatedOneClickUnsubscribe(
            "<mailto:unsub@example.org>, <https://lists.example.org/unsub?id=42>",
            "List-Unsubscribe=One-Click",
            dkimSignaturePassed: true,
            dkimAlignedWithFromDomain: true,
            spfOrDmarcAligned: true);
        Assert.True(validOneClick.Eligible);
        Assert.Equal("https://lists.example.org/unsub?id=42", validOneClick.UnsubscribeHttpsUri);

        // Primary failure A must survive cleanup failure B across all key-acquisition backends.
        var orderedFail = svc.ExecutePreOwnedKeyAndLowerDependencyChain(
            SecretBackendKind.MacOsKeychain,
            preAllocateBuffersAndGate: () => true,
            acquireNativeSecretOrHandle: () => throw new InvalidOperationException("primary_keychain_error_A"),
            bindSqlChildBeforeLifecycle: () => true,
            cachedPhysicalCleanup: () => throw new InvalidOperationException("cleanup_error_B"));
        Assert.False(orderedFail.Succeeded);
        Assert.Equal("primary_keychain_error_A", orderedFail.PrimaryErrorCode);
        Assert.Equal("cleanup_error_B", orderedFail.CleanupErrorCode);
        Assert.True(orderedFail.PrimaryFailurePreservedOverCleanup);

        var source9Ok = svc.ExecutePreOwnedKeyAndLowerDependencyChain(
            SecretBackendKind.LinuxSecretService,
            () => true, () => true, () => true, () => true);
        Assert.True(source9Ok.Succeeded);
        Assert.True(source9Ok.NativeBeforeSqlBeforeLifecycleOrdered);

        var photo = svc.EvaluatePhotoCanonicalDeferredSidecar("https://photos.example/avatar.jpg", true, true);
        Assert.True(photo.Admitted);
        Assert.True(photo.SourcePhotoUriNonEmpty);

        Assert.False(svc.EvaluateRecoveryVfsNativeRootRetirement("sqlcipher-4.19.0", true, readOnlyVfsMode: false, allCursorHandlesClosed: true).Admitted);
        Assert.True(svc.EvaluateRecoveryVfsNativeRootRetirement("sqlcipher-4.19.0", true, readOnlyVfsMode: true, allCursorHandlesClosed: true).NativeRootRetiredCleanly);
    }
}
