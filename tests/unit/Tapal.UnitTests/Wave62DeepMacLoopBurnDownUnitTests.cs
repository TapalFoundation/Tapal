// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Tapal.Core.Attachments;
using Tapal.Core.Chat;
using Tapal.Core.Contacts;
using Tapal.Core.Domain;
using Tapal.Core.Mail;
using Tapal.Core.Providers;
using Tapal.Core.Subscriptions;

namespace Tapal.UnitTests;

public sealed class Wave62DeepMacLoopBurnDownUnitTests
{
    [Fact]
    public void Subscriptions_L0_to_L5_ladder_independent_choices_frozen_drift_chunking_and_predecessor_custody()
    {
        Assert.Equal(
            MailUnsubscribeLadderLevel.L5_ProviderVerifiedUnsubscribe,
            MailSubscriptionCombinedActionCoordinator.ClassifyUnsubscribeLadder(true, true, true, true, true));
        Assert.Equal(
            MailUnsubscribeLadderLevel.L4_Rfc8058OneClickPostConsent,
            MailSubscriptionCombinedActionCoordinator.ClassifyUnsubscribeLadder(false, true, true, true, true));
        Assert.Equal(
            MailUnsubscribeLadderLevel.L3_HttpsWebConfirmReview,
            MailSubscriptionCombinedActionCoordinator.ClassifyUnsubscribeLadder(false, false, true, true, true));
        Assert.Equal(
            MailUnsubscribeLadderLevel.L2_MailtoUnsubscribeDraftReview,
            MailSubscriptionCombinedActionCoordinator.ClassifyUnsubscribeLadder(false, false, false, true, true));
        Assert.Equal(
            MailUnsubscribeLadderLevel.L1_LocalRuleOrMuteOnly,
            MailSubscriptionCombinedActionCoordinator.ClassifyUnsubscribeLadder(false, false, false, false, true));
        Assert.Equal(
            MailUnsubscribeLadderLevel.L0_UnsupportedOrManualOnly,
            MailSubscriptionCombinedActionCoordinator.ClassifyUnsubscribeLadder(false, false, false, false, false));

        var longFolder = new string('f', MailSubscriptionCombinedActionCoordinator.MaximumFolderIdentityCharacters);
        var cohort = new SubscriptionCohortMessageRef[]
        {
            new("m1", "acct-1", "inc-1", longFolder, longFolder, IsProtected: false, IsAlreadyRead: false, IsDeletedOrMoved: false, RowRevision: 1),
            new("m2", "acct-1", "inc-1", "inbox", "INBOX", IsProtected: true, IsAlreadyRead: false, IsDeletedOrMoved: false, RowRevision: 2),
            new("m3", "acct-1", "inc-1", "inbox", "INBOX", IsProtected: false, IsAlreadyRead: true, IsDeletedOrMoved: false, RowRevision: 3),
        };

        var preview = MailSubscriptionCombinedActionCoordinator.BuildFrozenPreview(
            "cohort-1",
            SubscriptionFutureActionKind.Unsubscribe,
            SubscriptionCurrentMailActionKind.MarkRead,
            MailUnsubscribeLadderLevel.L4_Rfc8058OneClickPostConsent,
            cohort);

        Assert.Equal(3, preview.TotalCount);
        Assert.Equal(1, preview.EligibleCount);
        Assert.Equal(1, preview.ProtectedCount);
        Assert.Equal(1, preview.SkippedCount);
        Assert.Contains("L4_Rfc8058OneClickPostConsent", preview.FutureActionSummary, StringComparison.Ordinal);
        Assert.False(MailSubscriptionCombinedActionCoordinator.RequiresRefreshForMembershipDrift(preview, cohort));

        var drifted = new[]
        {
            cohort[0] with { RowRevision = 9 },
            cohort[1],
            cohort[2]
        };
        Assert.True(MailSubscriptionCombinedActionCoordinator.RequiresRefreshForMembershipDrift(preview, drifted));

        // Large-cohort (>256) chunking across 300 messages preserves full 4096-char folder IDs cleanly.
        var largeCohort = Enumerable.Range(1, 300)
            .Select(i => new SubscriptionCohortMessageRef(
                $"msg-{i:D4}", "acct-1", "inc-1", "inbox", longFolder, false, false, false, i))
            .ToArray();
        var plan = MailSubscriptionCombinedActionCoordinator.PlanChunkedLargeCohort(
            "large-1", largeCohort, SubscriptionCurrentMailActionKind.MarkRead | SubscriptionCurrentMailActionKind.Archive);
        Assert.True(plan.Admitted);
        Assert.False(plan.BackpressureRefused);
        Assert.True(plan.ChunkCount >= 2);
        Assert.Equal(300, plan.Chunks.Sum(c => c.Messages.Count));

        // Combined queue predecessor requires matching Cohort/Batch/Ordinal + provider observation + terminal settlement.
        var readAck = new SubscriptionCombinedLegReceipt(
            "c1", "b1", 0, "markread-op1", null, false,
            SubscriptionCombinedProviderObservation.Acknowledged, true, true, true, "Completed");
        var moveValid = new SubscriptionCombinedLegReceipt(
            "c1", "b1", 0, "move-op1", "markread-op1", false,
            SubscriptionCombinedProviderObservation.None, false, false, false, null);
        Assert.True(MailSubscriptionCombinedActionCoordinator.EvaluateCombinedQueuePredecessor(readAck, moveValid).Admitted);

        var readLocalOnly = readAck with { ProviderObservation = SubscriptionCombinedProviderObservation.None };
        Assert.False(MailSubscriptionCombinedActionCoordinator.EvaluateCombinedQueuePredecessor(readLocalOnly, moveValid).Admitted);

        var inertMove = moveValid with { IsImportedInert = true };
        Assert.False(MailSubscriptionCombinedActionCoordinator.EvaluateCombinedQueuePredecessor(readAck, inertMove).Admitted);
    }

    [Fact]
    public void PeerChat_restore_normalizes_inert_identities_and_strips_sync_replay_and_credentials()
    {
        var imported = new ImportedPeerChatSnapshot(
            "foreign-ns-1",
            "foreign-acct-1",
            "foreign-keychain-secret",
            [new ImportedPeerChatConversationRecord("foreign-room-1", "foreign-acct-1", "Ops", "cursor-123")],
            [new ImportedPeerChatMessageRecord("foreign-msg-1", "foreign-room-1", "@alice:example.org", "Hello", DateTimeOffset.UtcNow)],
            [new ImportedPeerChatJournalLink("foreign-disp-99", "Meeting notes", "foreign-msg-1")]);

        var normalized = PeerChatRestoreIdentityNormalizer.NormalizeForInertImport(imported);

        Assert.True(normalized.IsInertImported);
        Assert.False(normalized.SyncPermitted);
        Assert.False(normalized.ReplayPermitted);
        Assert.False(normalized.CredentialBound);
        Assert.True(normalized.RequiresFreshConsentAndAuth);
        Assert.NotEqual("foreign-ns-1", normalized.LocalNamespaceId);
        Assert.NotEqual("foreign-acct-1", normalized.LocalAccountIncarnationId);
        Assert.NotEqual("foreign-room-1", Assert.Single(normalized.Conversations).LocalConversationIncarnationId);
        Assert.NotEqual("foreign-msg-1", Assert.Single(normalized.Messages).LocalMessageIncarnationId);
        Assert.False(Assert.Single(normalized.JournalLinks).HasAtomicityClaimAcrossStores);

        var emptySnapshot = imported with { Conversations = [], Messages = [] };
        Assert.Throws<InvalidDataException>(() => PeerChatRestoreIdentityNormalizer.NormalizeForInertImport(emptySnapshot));
    }

    [Fact]
    public void PeerChat_e2ee_boundary_isolates_security_layers_and_holds_on_membership_change()
    {
        var boundary = new PeerChatE2eeSessionBoundary();
        boundary.UpdateTransportAndStorageLayer(localSqlEncrypted: true, transportTlsVerified: true, accountAuthenticated: true);

        Assert.False(boundary.CanSendMessage(requireE2ee: true).Permitted);
        boundary.VerifyRoomE2eeKeys(membershipEpoch: 1);
        Assert.True(boundary.CanSendMessage(requireE2ee: true).Permitted);

        boundary.OnRoomMembershipChanged(newMembershipEpoch: 2);
        var held = boundary.CanSendMessage(requireE2ee: true);
        Assert.False(held.Permitted);
        Assert.Equal(PeerChatMessageE2eeStatus.MembershipChangedHold, held.Status);
        Assert.False(boundary.OutboundKeyShareValid);
    }

    [Fact]
    public void PeerCall_session_state_machine_enforces_transitions_permissions_and_track_revocation()
    {
        var call = new PeerCallSessionStateMachine("call-1", scheduledCalendarEventId: "evt-standup");
        call.EnterPrejoin("mic-default", "cam-default");
        Assert.False(call.TrySetTrackEnabled(CallMediaTrackKind.Microphone, true, out _));

        call.SetPermission(CallMediaTrackKind.Microphone, CallMediaPermissionState.Granted);
        call.SetPermission(CallMediaTrackKind.Camera, CallMediaPermissionState.Granted);
        Assert.True(call.TrySetTrackEnabled(CallMediaTrackKind.Microphone, true, out _));
        Assert.True(call.TrySetTrackEnabled(CallMediaTrackKind.Camera, true, out _));

        call.JoinAndConnect();
        call.MarkLive();
        call.SetPermission(CallMediaTrackKind.Camera, CallMediaPermissionState.Revoked);
        Assert.False(call.Current.CameraEnabled);
        Assert.True(call.Current.MicrophoneEnabled);
        Assert.Equal(PeerCallState.Live, call.Current.State);

        call.SetMuted(true);
        Assert.True(call.Current.Muted);
        call.MarkInterrupted("Network offline");
        Assert.Equal(PeerCallState.Interrupted, call.Current.State);
        call.EndCall();
        Assert.Equal(PeerCallState.Ended, call.Current.State);
        Assert.False(call.Current.MicrophoneEnabled);
    }

    [Fact]
    public void ProfileExport_p3_asset_union_census_and_noncreating_scanner_enforce_17_routes_opaque_ids_and_unknown_holds()
    {
        Assert.Equal(17, ProfileExportAssetUnionCensus.CanonicalRouteCount);
        Assert.Equal(17, ProfileExportAssetUnionCensus.CanonicalRoutes.Count);
        Assert.Equal(15, ProfileExportAssetUnionCensus.CanonicalRoutes.Select(r => r.TableName).Distinct().Count());

        var shaA = new string('a', 64);
        var shaB = new string('b', 64);
        var candidates = new[]
        {
            new ProfileExportAssetCandidate("route-01-message-blobs", "messages", "m1", 0, "message/rfc822", "cid-1", RetainedIntentDisposition.Current, "blobs/m1.eml", 1024, shaA),
            new ProfileExportAssetCandidate("route-03-attachments-content", "attachments", "att-1", 0, "application/pdf", "cid-2", RetainedIntentDisposition.Current, "blobs/att1.pdf", 1024, shaA),
            new ProfileExportAssetCandidate("route-10-contact-photo-uri", "contacts", "c1", 0, "image/png", "cid-3", RetainedIntentDisposition.Historical, "photos/c1.png", 512, shaB),
        };
        var managed = new[]
        {
            new ManagedRootEntry(ManagedAssetFamily.BlobRoot, "blobs/m1.eml", ManagedAssetEntryKind.Referenced, 1024, shaA),
            new ManagedRootEntry(ManagedAssetFamily.PhotoCache, "photos/c1.png", ManagedAssetEntryKind.Referenced, 512, shaB),
        };

        var admitted = ProfileExportAssetUnionCensus.BuildUnionCensus(candidates, managed);
        Assert.False(admitted.PublicationHeld);
        Assert.Equal(3, admitted.TotalReferenceCount);
        Assert.Equal(2, admitted.UniqueOpaqueAssetCount);
        Assert.Equal(["asset-0001", "asset-0002"], admitted.Assets.Select(a => a.OpaqueAssetId).ToArray());

        var withUnknown = managed.Append(
            new ManagedRootEntry(ManagedAssetFamily.BlobRoot, "blobs/stray.bin", ManagedAssetEntryKind.UnknownManagedArtifact, 99, shaB)).ToArray();
        var held = ProfileExportAssetUnionCensus.BuildUnionCensus(candidates, withUnknown);
        Assert.True(held.PublicationHeld);
        Assert.Equal(1, held.UnknownManagedArtifactCount);

        var tempDir = Directory.CreateTempSubdirectory("tapal-w62-p3-scan-");
        try
        {
            var missingSub = Path.Combine(tempDir.FullName, "nonexistent-root");
            var missingResult = ProfileExportManagedRootScanner.ScanExistingRoot(missingSub, ManagedAssetFamily.BlobRoot, new HashSet<string>());
            Assert.Equal(ManagedRootScanStatus.MissingRootHeld, missingResult.Status);
            Assert.False(Directory.Exists(missingSub));

            var realFile = Path.Combine(tempDir.FullName, "known.eml");
            File.WriteAllText(realFile, "eml-bytes");
            var scan = ProfileExportManagedRootScanner.ScanExistingRoot(
                tempDir.FullName, ManagedAssetFamily.BlobRoot, new HashSet<string>(["known.eml"], StringComparer.Ordinal));
            Assert.Equal(ManagedRootScanStatus.Completed, scan.Status);
            Assert.Equal(ManagedAssetEntryKind.Referenced, Assert.Single(scan.Entries).Kind);
        }
        finally
        {
            if (Directory.Exists(tempDir.FullName))
                Directory.Delete(tempDir.FullName, recursive: true);
        }
    }

    [Fact]
    public void ProfileExport_custom_sound_validator_checks_wav_bounds_duration_and_platform_gate()
    {
        var tempDir = Directory.CreateTempSubdirectory("tapal-w62-wav-");
        try
        {
            var wavBytes = BuildMinimalWave(byteRate: 16_000, dataLength: 16_000);
            File.WriteAllBytes(Path.Combine(tempDir.FullName, "notify.wav"), wavBytes);

            var heldPlatform = ProfileExportCustomSoundValidator.ValidateExistingWavFile(tempDir.FullName, "notify.wav", platformSupportsCustomSoundImport: false);
            Assert.Equal(CustomSoundValidationStatus.UnsupportedPlatformHeld, heldPlatform.Status);

            var valid = ProfileExportCustomSoundValidator.ValidateExistingWavFile(tempDir.FullName, "notify.wav", platformSupportsCustomSoundImport: true);
            Assert.Equal(CustomSoundValidationStatus.Valid, valid.Status);
            Assert.Equal(1.0, valid.DurationSeconds, precision: 2);
            Assert.NotNull(valid.Sha256Hex);

            var longWav = BuildMinimalWave(byteRate: 16_000, dataLength: 16_000 * 35);
            File.WriteAllBytes(Path.Combine(tempDir.FullName, "toolong.wav"), longWav);
            var tooLong = ProfileExportCustomSoundValidator.ValidateExistingWavFile(tempDir.FullName, "toolong.wav", platformSupportsCustomSoundImport: true);
            Assert.Equal(CustomSoundValidationStatus.DurationExceededRefused, tooLong.Status);

            var traversal = ProfileExportCustomSoundValidator.ValidateExistingWavFile(tempDir.FullName, "../evil.wav", platformSupportsCustomSoundImport: true);
            Assert.Equal(CustomSoundValidationStatus.InvalidLeafRefused, traversal.Status);
        }
        finally
        {
            if (Directory.Exists(tempDir.FullName))
                Directory.Delete(tempDir.FullName, recursive: true);
        }
    }

    [Fact]
    public void ContactMessageHistoryService_enforces_account_incarnation_scope_merge_survivor_and_trust_badges()
    {
        var survivor = new ContactCardIdentityScope(
            "card-survivor", "acct-work", "inc-work-1", "Maya Primary", ["maya@work.example"], IsVip: false, IsSafeSender: true, IsBlockedSender: false);
        var mergedAlias = new ContactCardIdentityScope(
            "card-merged", "acct-work", "inc-work-1", "Maya Old", ["maya.alias@work.example"], IsVip: true, IsSafeSender: false, IsBlockedSender: false);
        var foreignCard = new ContactCardIdentityScope(
            "card-personal", "acct-personal", "inc-pers-1", "Maya Personal", ["maya@personal.example"], IsVip: false, IsSafeSender: false, IsBlockedSender: false);

        var messages = new[]
        {
            new ContactHistoryMessageRecord("m1", "mi1", "acct-work", "inc-work-1", "maya@work.example", ["me@work.example"], "Work 1", DateTimeOffset.UtcNow.AddHours(-2)),
            new ContactHistoryMessageRecord("m2", "mi2", "acct-work", "inc-work-1", "me@work.example", ["maya.alias@work.example"], "Work 2", DateTimeOffset.UtcNow.AddHours(-1)),
            new ContactHistoryMessageRecord("m3", "mi3", "acct-personal", "inc-pers-1", "maya@work.example", ["me@personal.example"], "Foreign Account Leak", DateTimeOffset.UtcNow),
        };

        var result = ContactMessageHistoryService.ResolveMergedSurvivorHistory(survivor, [mergedAlias], messages);
        Assert.False(result.InferredFromCardCount);
        Assert.Equal(ContactSenderTrustBadge.Vip, result.TrustBadge);
        Assert.Equal(2, result.MatchedMessageCount);
        Assert.Equal(["m2", "m1"], result.Items.Select(i => i.MessageId).ToArray());

        Assert.Throws<InvalidOperationException>(() =>
            ContactMessageHistoryService.ResolveMergedSurvivorHistory(survivor, [foreignCard], messages));
    }

    [Fact]
    public void LocalAttachmentContentSearchGuard_requires_consent_strips_html_and_holds_opaque_and_oversized()
    {
        var candidates = new[]
        {
            new LocalAttachmentSearchCandidate("a1", "notes.html", "text/html", false, Encoding.UTF8.GetBytes("<script>invoiceScript()</script><p>Quarterly Invoice Due</p>")),
            new LocalAttachmentSearchCandidate("a2", "smime.p7m", "application/pkcs7-mime", true, Encoding.UTF8.GetBytes("Quarterly Invoice Secret")),
            new LocalAttachmentSearchCandidate("a3", "big.txt", "text/plain", false, new byte[LocalAttachmentContentSearchGuard.MaximumInspectableBytes + 1]),
            new LocalAttachmentSearchCandidate("a4", "photo.png", "image/png", false, [1, 2, 3, 4]),
        };

        var noConsent = LocalAttachmentContentSearchGuard.Search(new("Quarterly", false, candidates));
        Assert.Equal(LocalAttachmentSearchDisposition.ConsentRequired, noConsent.OverallDisposition);
        Assert.Equal(0, noConsent.MatchedCount);

        var consented = LocalAttachmentContentSearchGuard.Search(new("Quarterly", true, candidates));
        Assert.Equal(LocalAttachmentSearchDisposition.Matched, consented.OverallDisposition);
        Assert.Equal(1, consented.MatchedCount);
        Assert.Equal(3, consented.UnsupportedOrHeldCount);
        Assert.DoesNotContain("invoiceScript", consented.Entries[0].Snippet!, StringComparison.Ordinal);
        Assert.Equal(LocalAttachmentSearchDisposition.RefusedEncryptedOrOpaque, consented.Entries[1].Disposition);
        Assert.Equal(LocalAttachmentSearchDisposition.OversizedUnsupported, consented.Entries[2].Disposition);
        Assert.Equal(LocalAttachmentSearchDisposition.UnsupportedMediaType, consented.Entries[3].Disposition);
    }

    [Fact]
    public void OutboundAttachmentCustodyPool_isolates_caller_mutation_and_enforces_aggregate_budget()
    {
        var pool = new OutboundAttachmentCustodyPool(aggregateBudgetBytes: 1024, maxSinglePayloadBytes: 600);
        var callerArray = new byte[] { 10, 20, 30, 40 };

        Assert.True(pool.TryCaptureImmutableSnapshot(callerArray, "application/pdf", "a.pdf", out var lease1, out _));
        Assert.NotNull(lease1);
        callerArray[0] = 99;
        Assert.Equal((byte)10, lease1!.ImmutablePayload[0]);
        Assert.Equal(4, pool.CurrentReservedBytes);

        var oversize = new byte[700];
        Assert.False(pool.TryCaptureImmutableSnapshot(oversize, "application/pdf", "big.pdf", out _, out var singleErr));
        Assert.NotNull(singleErr);

        var halfA = new byte[600];
        Assert.True(pool.TryCaptureImmutableSnapshot(halfA, "application/pdf", "h1.pdf", out var lease2, out _));
        Assert.False(pool.TryCaptureImmutableSnapshot(halfA, "application/pdf", "h2.pdf", out _, out var aggErr));
        Assert.Contains("Aggregate", aggErr!, StringComparison.Ordinal);

        lease1.Dispose();
        lease2!.Dispose();
        Assert.Equal(0, pool.CurrentReservedBytes);
    }

    [Fact]
    public void ScheduledSendCustody_GraphOrigin_MicrosoftToDo_and_EncryptedMailRoadmap_enforce_fail_closed_policies()
    {
        // Scheduled-send retention & provenance (L2608, L2634).
        Assert.Equal(
            ScheduledSendSidecarDisposition.CanonicalActive37Bytes,
            ScheduledSendSidecarRetentionPolicy.ClassifySidecarId("send-0123456789abcdef0123456789abcdef"));
        Assert.Equal(
            ScheduledSendSidecarDisposition.LegacyBackfillRawRetained,
            ScheduledSendSidecarRetentionPolicy.ClassifySidecarId("legacy-raw-user@example.test-id"));
        var pepper = Enumerable.Range(1, 32).Select(static b => (byte)b).ToArray();
        var witness = ScheduledSendSidecarRetentionPolicy.CreateScrubbedNonReuseWitness("legacy-raw-id", pepper);
        Assert.StartsWith("scrubbed-send-v1:", witness, StringComparison.Ordinal);

        var orig = new ScheduledSendCredentialProvenance("a1", "inc-1", "u@example.com", "sec-1", 10);
        Assert.True(ScheduledSendCredentialProvenanceGuard.EvaluateContinuation(orig, orig).AllowsAutomaticContinuation);
        Assert.False(ScheduledSendCredentialProvenanceGuard.EvaluateContinuation(orig, orig with { WriterGeneration = 11 }).AllowsAutomaticContinuation);
        Assert.False(ScheduledSendCredentialProvenanceGuard.EvaluateContinuation(orig, orig with { SecretName = "sec-2" }).AllowsAutomaticContinuation);

        // Graph origin custody (L1791).
        Assert.True(GraphOriginCustodyPolicy.ValidateOriginEndpoint(
            new Uri("https://graph.microsoft.com/v1.0/me"), GraphTransportCustodyMode.AppOwnedFactory).Admitted);
        Assert.False(GraphOriginCustodyPolicy.ValidateOriginEndpoint(
            new Uri("https://evil.example.test/v1.0/me"), GraphTransportCustodyMode.AppOwnedFactory).Admitted);
        Assert.False(GraphOriginCustodyPolicy.ValidateResponseOrigin(
            new Uri("https://graph.microsoft.com/v1.0/me"), 302, null, GraphTransportCustodyMode.AppOwnedFactory).Admitted);

        // Microsoft To Do Connected App policy (L3006, L3007).
        var binding = new MicrosoftToDoConnectionBinding("conn-1", "a1", "inc-1", "u@outlook.com", "sec-todo", true, true, false);
        Assert.True(MicrosoftToDoReadOnlyConnectionPolicy.ValidateReadAdmission(binding).Admitted);
        Assert.False(MicrosoftToDoReadOnlyConnectionPolicy.ValidateReadAdmission(binding with { HasSeparateTasksReadScope = false }).Admitted);
        Assert.False(MicrosoftToDoReadOnlyConnectionPolicy.ValidateReadAdmission(binding with { IsMobileHost = true }).Admitted);

        var section = MicrosoftToDoReadOnlyConnectionPolicy.BuildContextualSection(
            "Microsoft To Do", ConnectedAppFreshnessState.Throttled429Partial,
            [new ConnectedToDoTaskItem("conn-1", "list-1", "t-1", "Pay tax", false, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow);
        Assert.Equal("Connected Apps", section.SectionLabel);
        Assert.False(section.MergedIntoLocalMailHits);
        var disconnect = MicrosoftToDoReadOnlyConnectionPolicy.DisconnectLocally(binding, secretRetiredLocally: true, DateTimeOffset.UtcNow);
        Assert.True(disconnect.LocalDisconnectRecorded);
        Assert.False(disconnect.RemoteConsentRevoked);

        // Encrypted mail S/MIME & OpenPGP roadmap disposition + doc parity (L1572).
        var smime = EncryptedMailRoadmapDispositionPolicy.Classify("application/pkcs7-mime", ["smime.p7m"]);
        Assert.Equal(EncryptedMailProtectionKind.SmimeMimeOrAttachment, smime.ProtectionKind);
        Assert.True(smime.PreservedAsOpaquePayload);
        Assert.False(smime.AllowAiSummary);
        Assert.False(smime.AllowSearchIndexing);
        Assert.False(smime.AllowDiagnosticExport);
        Assert.False(smime.AllowMcpBodyRead);
        Assert.False(smime.AllowOutgoingSignOrEncrypt);

        var roadmapDoc = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "release", "encrypted-mail.md"));
        Assert.Contains("Explicit Provider Fallback", roadmapDoc, StringComparison.Ordinal);
        Assert.Contains("application/pkcs7-mime", roadmapDoc, StringComparison.Ordinal);
    }

    private static byte[] BuildMinimalWave(int byteRate, int dataLength)
    {
        var total = 44 + dataLength;
        var bytes = new byte[total];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(total - 8));
        Encoding.ASCII.GetBytes("WAVE").CopyTo(bytes, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(bytes, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22, 2), 1); // Mono
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), 8000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(bytes, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40, 4), (uint)dataLength);
        return bytes;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not locate Tapal repository root.");
    }
}
