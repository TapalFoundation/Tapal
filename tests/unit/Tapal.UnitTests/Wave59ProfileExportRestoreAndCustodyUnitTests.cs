// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class Wave59ProfileExportRestoreAndCustodyUnitTests
{
    private static readonly string DigestA = new('a', 64);
    private static readonly string DigestB = new('b', 64);

    [Fact]
    public void ProfileExport_WAL_SHM_reservation_enforces_exact_136_byte_header_and_4062_npage_one()
    {
        var svc = new ProfileExportAndRestoreCustodyService();

        var singleBlock = svc.ComputeWalShmReservation(4062);
        Assert.Equal(136, singleBlock.WalIndexHeaderBytes);
        Assert.Equal(4062, singleBlock.HashtableNpageOne);
        Assert.Equal(4096, singleBlock.HashtableNpageSubsequent);
        Assert.Equal(1, singleBlock.HashBlockCount);
        Assert.Equal(1, singleBlock.ShmRegionCount);
        Assert.Equal(32 * 1024L, singleBlock.ReservedShmBytes);

        // Frame 4063 overflows hash block 1 (strictly 4062, NOT the bogus 4079 estimate).
        var twoBlocks = svc.ComputeWalShmReservation(4063);
        Assert.Equal(2, twoBlocks.HashBlockCount);
        Assert.True(twoBlocks.SdkReceiverBufferBytes >= 32 * 1024L);
    }

    [Fact]
    public void Seventeen_SQL_routes_asset_union_budget_alias_ledger_and_format2_staging_enforce_custody()
    {
        var svc = new ProfileExportAndRestoreCustodyService();
        Assert.Equal(17, ProfileExportAndRestoreCustodyService.SeventeenSqlAssetRoutes.Count);
        Assert.Equal(RetainedIntentDisposition.CurrentAndHistorical, svc.GetSqlAssetRoute("route-01").Disposition);
        Assert.Throws<KeyNotFoundException>(() => svc.GetSqlAssetRoute("route-99"));

        var budget = svc.PlanAssetPlaintextBudget("desc-1", [65_536, 100]);
        Assert.Equal(2, budget.FileCount);
        Assert.Equal(65_636, budget.TotalPlaintextBytes);
        Assert.Equal(2, budget.ChunkCount);
        Assert.True(budget.WithinBudget);

        Assert.True(svc.TryReceiveCapturedDocumentReference("ref-1", "route-03", DigestA, 2048, out var docReceipt, out _));
        Assert.NotNull(docReceipt);
        Assert.Equal(RetainedIntentDisposition.CurrentAndHistorical, docReceipt.Disposition);
        Assert.False(svc.TryReceiveCapturedDocumentReference("ref-bad", "route-99", DigestA, 10, out _, out _));

        Assert.True(svc.TryRecordPrivateAliasRelation(new("alias-1", "obj-1", "sess-1", RetainedIntentDisposition.Current), out _));
        Assert.False(svc.TryRecordPrivateAliasRelation(new("alias-1", "obj-OTHER", "sess-1", RetainedIntentDisposition.Current), out var conflict));
        Assert.Equal("alias_canonical_object_mismatch", conflict);

        var validFmt2 = new HistoricalFormat2AttachmentDescriptor(2, "lease-1", DigestA, DigestB, 4096);
        Assert.True(svc.ValidateFormat2HistoricalAttachment(validFmt2, out _));
        Assert.False(svc.ValidateFormat2HistoricalAttachment(validFmt2 with { FormatVersion = 1 }, out _));

        var bytes = Encoding.UTF8.GetBytes("attachment-bytes");
        var expectedSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var lease = svc.BeginWriterDerivedStagingLease("writer-1", bytes);
        Assert.Throws<InvalidDataException>(() => svc.CommitWriterDerivedStagingLease(lease.LeaseId, DigestB));
        Assert.True(svc.CommitWriterDerivedStagingLease(lease.LeaseId, expectedSha).IsCommitted);
    }

    [Fact]
    public void Physical_custody_failure_preservation_buffer_zeroing_marker_ownership_and_P4_restore_gates_hold()
    {
        var svc = new ProfileExportAndRestoreCustodyService();

        var primaryEx = Assert.Throws<InvalidOperationException>(() =>
            ProfileExportAndRestoreCustodyService.ExecutePreservingPrimaryFailure(
                () => throw new InvalidOperationException("primary-A"),
                () => throw new IOException("cleanup-B")));
        Assert.Equal("primary-A", primaryEx.Message);

        var buf = new byte[128];
        Array.Fill(buf, (byte)'Z');
        using (var ms = new MemoryStream(buf))
        {
            var observedChunks = 0;
            var ret = svc.ReadAttachmentChunksWithZeroedBuffer(ms, _ => observedChunks++, out var failMsg);
            Assert.Null(failMsg);
            Assert.Equal(1, observedChunks);
            Assert.True(ret.BuffersZeroed);
            Assert.True(ret.PhysicalHandlesClosed);
        }

        var markerOwner = new ProfileExportAndRestoreCustodyService.NativeMarkerPreRegistrationOwner();
        var marker = new object();
        markerOwner.PreRegisterMarker(marker);
        Assert.True(markerOwner.IsExactMarkerRegistered(marker));
        Assert.Throws<InvalidOperationException>(() => markerOwner.PreRegisterMarker(new object()));
        var released = false;
        markerOwner.JoinAndRetire(() => released = true);
        Assert.True(released);
        Assert.False(markerOwner.IsExactMarkerRegistered(marker));

        Assert.True(svc.TryAdmitRecoverySource6Budget(ProfileExportAndRestoreCustodyService.RecoverySource6GlobalCapBytes, out _));
        Assert.False(svc.TryAdmitRecoverySource6Budget(ProfileExportAndRestoreCustodyService.RecoverySource6GlobalCapBytes + 1, out _));

        var rawQueued = new ProfileTransferQueuedPayload(
            ProfileTransferQueuedKind.Send,
            ProfileTransferQueuedFamily.Mail,
            ProfileTransferQueuedValue.Object(
            [
                new ProfileTransferQueuedField("messageId", ProfileTransferQueuedValue.String("msg-1")),
                new ProfileTransferQueuedField("access_token", ProfileTransferQueuedValue.String("secret-token-value")),
                new ProfileTransferQueuedField("refresh_token", ProfileTransferQueuedValue.String("refresh-secret-value"))
            ]));
        var filtered = svc.FilterQueuedPayloadPrivacy(rawQueued);
        var tokenField = Assert.Single(filtered.Content.Fields, f => f.Name == "access_token");
        Assert.Equal("[REDACTED]", tokenField.Value.Text);
        var msgField = Assert.Single(filtered.Content.Fields, f => f.Name == "messageId");
        Assert.Equal("msg-1", msgField.Value.Text);

        var p4Unconfirmed = new P4ExportHandoffState("op-1", "dest-1", ExplicitUserKeyConfirmed: false, P4ExportStage.Preflight, null, 0);
        Assert.Throws<InvalidOperationException>(() => svc.AdvanceP4ExportHandoff(p4Unconfirmed, P4ExportStage.Ready));
        var p4Failed = svc.AdvanceP4ExportHandoff(p4Unconfirmed with { ExplicitUserKeyConfirmed = true }, P4ExportStage.Failed, "disk_full");
        var p4AfterClose = svc.AdvanceP4ExportHandoff(p4Failed, P4ExportStage.Completed, "late_close");
        Assert.Equal(P4ExportStage.Failed, p4AfterClose.Stage);
        Assert.Equal("disk_full", p4AfterClose.FirstTerminalErrorCode);

        var snapHeld = svc.CloseRestoreSnapshotBeforePromotion("snap-1", providerWorkCompleted: false, "network_drop");
        Assert.False(snapHeld.ProfileCatalogPromoted);
        Assert.Equal(RestoreTargetFenceStatus.AdmittedCleanFreshTarget, svc.EvaluateFreshTargetRestoreFence(true, true, true));
        Assert.Equal(RestoreTargetFenceStatus.UncertainHeld, svc.EvaluateFreshTargetRestoreFence(false, true, true));
        Assert.Equal(RestoreTargetFenceStatus.RefusedForeignOrNonEmpty, svc.EvaluateFreshTargetRestoreFence(true, false, true));

        Assert.False(svc.VerifyInertForeignHistoryArchive("mbox", true, containsRunnableQueueEntries: true, 10).Admitted);
        Assert.True(svc.VerifyInertForeignHistoryArchive("eml", true, containsRunnableQueueEntries: false, 10).GuaranteedInert);
        Assert.True(svc.PlanAuthenticatedMimeAssetRestore(MimeAssetRestoreSourceKind.Thunderbird, 12, 4096, true).Admitted);
    }

    [Fact]
    public async Task Subscriptions_overview_operational_mute_CAS_current_actions_and_L2_manual_web_enforce_custody()
    {
        var svc = new MailSubscriptionsControlAndMuteService();

        var lens = svc.FilterLensItems(
        [
            new("acct-1", "news.example", "News", MailSubscriptionLensState.Active, 12, 3, 2, true),
            new("acct-1", "digest.example", "Digest", MailSubscriptionLensState.Muted, 5, 1, 10, true),
            new("acct-2", "", "MissingListId", MailSubscriptionLensState.Active, 99, 0, 1, false)
        ],
        MailSubscriptionLensState.Active,
        "acct-1");
        Assert.Single(lens);
        Assert.Equal("news.example", lens[0].VerifiedListId);

        Assert.True(svc.AdmitAuthenticNewArrivalRouting(MailIntakeClassificationKind.AuthenticNewArrival, true, true));
        Assert.False(svc.AdmitAuthenticNewArrivalRouting(MailIntakeClassificationKind.HistoricalBackfill, true, true));

        // Account + List-ID operational mute uses revision CAS and preserves NeedsSettings when inactive.
        var muteDraft = svc.ApplyAccountListOperationalMute("acct-1", "news.example", expectedRevision: 0, suppressNotifications: true, reducePrimaryInboxVisibility: true, configuredOwnerActive: false);
        Assert.True(muteDraft.Succeeded);
        Assert.Equal("NeedsSettings", muteDraft.StatusLabel);
        var staleCas = svc.ApplyAccountListOperationalMute("acct-1", "news.example", expectedRevision: 0, suppressNotifications: false, reducePrimaryInboxVisibility: false, configuredOwnerActive: true);
        Assert.False(staleCas.Succeeded);
        Assert.Equal("revision_cas_conflict", staleCas.RefusalCode);
        Assert.Single(svc.GetDiscoverableMutedPolicies("acct-1"));

        var holdOrder = svc.ValidateCurrentActionsOrder(MailSubscriptionCurrentActions.MarkReadAndMove, readCommittedBeforeMove: false, accountHasRemovalReadDebt: false, coldRestartUnconfirmedRow: false);
        Assert.False(holdOrder.Admitted);
        Assert.Equal(MailSubscriptionCurrentActions.MarkRead, holdOrder.EffectiveActions);

        var okNote = svc.BuildReadMoveOutcomeNotification("acct-1", 4, 4, rowAccountScopeValidated: true, ackUncertainHeld: true);
        Assert.True(okNote.EligibleToNotify);
        Assert.Contains("uncertainty retained", okNote.SummaryText, StringComparison.OrdinalIgnoreCase);

        var validWeb = svc.EvaluateManualWebUnsubscribe(
            new("acct-1", "msg-1", "inc-1", "inc-1", "https://unsubscribe.example.org/optout?id=1", "example.org"),
            currentAccountIncarnationId: "inc-1");
        Assert.True(validWeb.AdmittedToOpen);
        Assert.Equal("https://unsubscribe.example.org/optout?id=1", validWeb.NormalizedHttpsUri);

        var badWeb = svc.EvaluateManualWebUnsubscribe(
            new("acct-1", "msg-1", "inc-1", "inc-1", "http://127.0.0.1/optout", "localhost"),
            currentAccountIncarnationId: "inc-1");
        Assert.False(badWeb.AdmittedToOpen);

        Assert.Equal(ManualWebUnsubscribeOutcomeKind.Opened, svc.RecordManualWebOutcome("acct-1", "msg-1", ManualWebUnsubscribeOutcomeKind.Opened));
        Assert.NotEqual(ManualWebUnsubscribeOutcomeKind.Confirmed, svc.GetManualWebOutcome("acct-1", "msg-1"));

        var firstErr = await svc.ExecuteNarrowWorkerReadPreservingFirstErrorAsync<int>(
            _ => throw new InvalidOperationException("first-worker-fault"),
            CancellationToken.None);
        Assert.False(firstErr.Succeeded);
        Assert.False(firstErr.CancelledByCaller);
        Assert.IsType<InvalidOperationException>(firstErr.FirstError);
    }
}
