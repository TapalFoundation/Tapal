// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.Text;
using Innvt.Framework.Abstractions.Media;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Abstractions.Storage;
using Innvt.Framework.Chat.Matrix;
using Innvt.Framework.Core.Media;
using Innvt.Framework.Core.Recovery;
using Innvt.Framework.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave24DailyDriverBatch8EndTests
{
    [Fact]
    public async Task AppCompositionRoot_resolves_Wave24_services_and_ViewModel_adoptions()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w24-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var retainedHandoff = services.GetRequiredService<TapalRetainedAttachmentHandoffAdapter>();
            var rasterPreview = services.GetRequiredService<TapalBoundedRasterPreviewService>();
            var formNoMain = services.GetRequiredService<TapalFormRecoveryNoMainService>();
            var peerGuard = services.GetRequiredService<TapalPeerChatAdvisoryGuardService>();
            var enterpriseChat = services.GetRequiredService<TapalChatEnterprisePolicyService>();
            var sovereign = services.GetRequiredService<TapalSovereignFoundationService>();
            var shellBudget = services.GetRequiredService<TapalShellAdaptiveBudgetService>();
            var shortcuts = services.GetRequiredService<TapalShortcutProfileService>();
            var briefHierarchy = services.GetRequiredService<TapalConnectedDailyBriefHierarchyService>();
            var bulkScope = services.GetRequiredService<TapalConversationAndBulkScopeService>();
            var personView = services.GetRequiredService<TapalPersonFocusedMailProjectionService>();
            var filesOrigin = services.GetRequiredService<TapalFilesTypedOriginProjectionService>();
            var altRoute = services.GetRequiredService<TapalAlternativeAccountRouteService>();
            var linkRep = services.GetRequiredService<TapalLinkReputationReviewService>();
            var readReceipts = services.GetRequiredService<TapalReadReceiptPolicyService>();
            var cloudHandoff = services.GetRequiredService<TapalLargeFileCloudHandoffService>();
            var senderEnrich = services.GetRequiredService<TapalSenderEnrichmentPolicyService>();
            var webhook = services.GetRequiredService<TapalOutboundWebhookPolicyService>();
            var sanitizer = services.GetRequiredService<TapalOutboundAttachmentMetadataSanitizer>();

            Assert.NotNull(shellBudget);
            Assert.NotNull(shortcuts);
            Assert.NotNull(briefHierarchy);
            Assert.NotNull(bulkScope);
            Assert.NotNull(personView);
            Assert.NotNull(filesOrigin);
            Assert.NotNull(altRoute);
            Assert.NotNull(linkRep);
            Assert.NotNull(readReceipts);
            Assert.NotNull(cloudHandoff);
            Assert.NotNull(senderEnrich);
            Assert.NotNull(webhook);
            Assert.NotNull(peerGuard);
            Assert.NotNull(enterpriseChat);
            Assert.NotNull(sovereign);

            // Verify retained-file platform policy fail-closed scan & desktop ambiguity handling.
            var auditScanDenied = retainedHandoff.EvaluateHostileReceivingAppAndScanPolicy(
                TapalAttachmentHandoffActionKind.ExternalOpen,
                RetainedFilePlatformKind.Desktop,
                isUiThreadOrControllerBound: true,
                requiresSameUserOwnership: true,
                requestsContentScanOrQuarantine: true,
                scanProviderAvailable: false,
                scanSucceeded: false,
                receiverAppTrusted: true);
            Assert.Equal(TapalAttachmentScanDisposition.UnavailableFailClosed, auditScanDenied.ScanDisposition);
            Assert.False(auditScanDenied.PlatformVerdict.IsAllowed);

            var auditHostile = retainedHandoff.EvaluateHostileReceivingAppAndScanPolicy(
                TapalAttachmentHandoffActionKind.ExternalOpen,
                RetainedFilePlatformKind.Desktop,
                isUiThreadOrControllerBound: true,
                requiresSameUserOwnership: true,
                requestsContentScanOrQuarantine: false,
                scanProviderAvailable: false,
                scanSucceeded: false,
                receiverAppTrusted: false,
                launchesNullableOrAmbiguousDesktopProcess: true);
            Assert.Equal(TapalAttachmentScanDisposition.HostileReceiverRefused, auditHostile.ScanDisposition);
            Assert.True(auditHostile.PlatformVerdict.PreservesEnteredUnknownOnAmbiguousLaunch);
            Assert.True(auditHostile.PreservesPreviewSaveOpenDistinction);

            var consent = new RetainedFileHandoffConsent("nonce-1", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), 1024);
            var blockedPrepare = retainedHandoff.PrepareAndEvaluateReviewedFile(
                "invoice.pdf",
                512,
                "application/pdf",
                consent,
                new RetainedFilePlatformDispatchPlan(
                    RetainedFilePlatformKind.Ios,
                    retainedHandoff.Capabilities,
                    IsUiThreadOrControllerBound: false,
                    RequiresSameUserOwnership: true,
                    RequestsContentScanOrQuarantine: false,
                    RequestsAndroidUriGrant: false,
                    LaunchesNullableOrAmbiguousDesktopProcess: false),
                DateTimeOffset.UtcNow,
                _ => new MemoryStream());
            Assert.Equal(RetainedFileHandoffDisposition.UnsupportedPlatform, blockedPrepare.Disposition);

            // Verify Wave 12G raster header inspection & 2-slot custody through both services.
            var png = BuildMinimalPngBytes(width: 2400, height: 1200);
            var previewPlan = rasterPreview.EvaluatePreviewHeader(png, png.Length, requestedMaxEdge: 1200);
            Assert.True(previewPlan.CanDecode);
            Assert.Equal(1200, previewPlan.Header!.TargetDecodeWidth);
            Assert.Equal(600, previewPlan.Header.TargetDecodeHeight);

            var sanitizerPlan = sanitizer.EvaluateRasterHeaderPlan(png, requestedMaxEdge: 2048);
            Assert.Equal(RasterDecodePlanStatus.Admitted, sanitizerPlan.Status);

            Assert.True(rasterPreview.TryAcquireDecodeSlot(new MemoryStream(), out var slot1));
            Assert.True(rasterPreview.TryAcquireDecodeSlot(new MemoryStream(), out var slot2));
            Assert.False(rasterPreview.TryAcquireDecodeSlot(new MemoryStream(), out _));
            Assert.Equal(BoundedRasterSlotState.Retired, rasterPreview.TryReleaseDecodeSlot(slot1!, out _));
            Assert.Equal(BoundedRasterSlotState.Retired, rasterPreview.TryReleaseDecodeSlot(slot2!, out _));

            // Verify FormRecoveryNoMainService standalone & on MainWindowViewModel.
            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            await ExecuteOnActorTaskAsync(actor, () => vm.InitializeAsync());
            var needsSkip = await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive);
            if (needsSkip)
            {
                await ExecuteOnActorTaskAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }

            await ExecuteOnActorAsync(actor, () =>
            {
                vm.IsHighContrastEnabled = true;
                var hcPolicy = vm.ResolvedHighContrastPolicy;
                Assert.True(hcPolicy.UseHighContrastClass);
                Assert.True(hcPolicy.UseSolidSurface);
                Assert.Equal(2.0, hcPolicy.StandardBorderThickness);
                Assert.Equal(4.0, hcPolicy.SelectedLeftBorderThickness);
                Assert.Equal(255, hcPolicy.RequiredSurfaceAlpha);
                Assert.True(hcPolicy.UsesSharedThemeWithoutMasterFork);
                Assert.Contains("TapalBrushHighContrastCanvas", vm.HighContrastDailyBriefMetricSurfaceDecision, StringComparison.Ordinal);

                var mainReceiver = new object();
                var heldBorrow = vm.RecordAccountSetupNoMainDisposition(
                    FormRecoveryNoMainRole.CloseWinning,
                    mainReceiver,
                    enteredObserverReceiver: new object(),
                    orderedAcknowledgement: "setup-close-ack",
                    hasActiveDerivedBorrowOrReader: true,
                    attemptRetire: true);
                Assert.False(heldBorrow.WasOriginalMainTaskCreated);
                Assert.False(heldBorrow.IsRetired);
                Assert.Equal("active_derived_borrow_or_reader_held", heldBorrow.DiagnosticCode);

                var retiredVm = vm.RecordAccountSetupNoMainDisposition(
                    FormRecoveryNoMainRole.RefusedBeforeMainEntry,
                    new object(),
                    orderedAcknowledgement: "setup-refused-ack",
                    hasActiveDerivedBorrowOrReader: false,
                    attemptRetire: true);
                Assert.False(retiredVm.WasOriginalMainTaskCreated);
                Assert.True(retiredVm.IsRetired);
            });

            var standaloneSession = new FormRecoverySession<string>(new object(), "draft");
            var standaloneAct = standaloneSession.CaptureSubmission(new object());
            var standaloneProof = formNoMain.PrebindNoMain(standaloneSession, standaloneAct, new object(), FormRecoveryNoMainRole.PreboundNeverEntered);
            var obs = formNoMain.ObserveParticipant(standaloneSession, standaloneAct, standaloneProof, orderedAcknowledgement: "ack-1");
            Assert.True(obs.IsRecorded);
            var fin = formNoMain.TryRetire(standaloneSession, standaloneAct, standaloneProof);
            Assert.True(fin.IsRetired);

            await ExecuteOnActorTaskAsync(actor, () => vm.DisposeAsync().AsTask());
        }
        finally
        {
            await actor.CloseAdmission();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void PeerChat_advisory_guards_integration_consent_and_enterprise_policies_enforce_boundaries()
    {
        var guard = new TapalPeerChatAdvisoryGuardService();

        var senderMismatch = guard.ValidateEncryptedReplacement(
            "!room1:example.org", "!room1:example.org",
            "@alice:example.org", "@mallory:example.org",
            "$orig", "$orig", "$rep",
            originalWasEncrypted: true, replacementIsEncrypted: true);
        Assert.False(senderMismatch.IsAllowed);
        Assert.Equal("GHSA-h97m-27fx-42rx", senderMismatch.AdvisoryId);

        var outerMismatch = guard.ValidateVerifiedSenderBinding("@spoof:example.org", "@alice:example.org", keyOwnershipVerified: true);
        Assert.False(outerMismatch.IsAllowed);
        Assert.Equal("GHSA-wfq4-36m3-9g42", outerMismatch.AdvisoryId);

        var missingKeys = guard.ValidateIdentityKeyBundle(new MatrixIdentityKeyBundle("@alice:example.org", "DEV", "ed", null, "msk"));
        Assert.False(missingKeys.IsAllowed);
        Assert.Equal("GHSA-45pr-7vv7-f64m", missingKeys.AdvisoryId);

        Assert.Throws<InvalidOperationException>(() => guard.RegisterScopedGrant(new ChatIntegrationGrant(
            "g-bad", "bot-1", "acct-1", "!room1:example.org", "Summary", "Members only", "Free self-host",
            "http://insecure.example.org", IsOwnerCredentialControlled: true)));

        _ = guard.RegisterScopedGrant(new ChatIntegrationGrant(
            "g-1", "summary-bot", "acct-1", "!room1:example.org",
            "Last 20 decrypted room messages", "Selected room participants & summary-bot service",
            "Self-hosted free service", "https://bot.example.org", IsOwnerCredentialControlled: true));

        var dispatchOk = guard.EvaluateIntegrationDispatch(
            "g-1", "acct-1", "!room1:example.org", "$evt-1", "https://bot.example.org",
            "@alice:example.org", "@alice:example.org", keyOwnershipVerified: true);
        Assert.True(dispatchOk.IsAllowed);
        Assert.False(dispatchOk.GrantsProviderOrAdminMutationAuthority);
        Assert.True(dispatchOk.RequiresOriginSandboxing);

        var dupEvent = guard.EvaluateIntegrationDispatch(
            "g-1", "acct-1", "!room1:example.org", "$evt-1", "https://bot.example.org",
            "@alice:example.org", "@alice:example.org", keyOwnershipVerified: true);
        Assert.False(dupEvent.IsAllowed);
        Assert.Equal("duplicate_or_missing_integration_event", dupEvent.RefusalReason);

        Assert.True(guard.RevokeGrant("g-1"));
        var revoked = guard.EvaluateIntegrationDispatch(
            "g-1", "acct-1", "!room1:example.org", "$evt-2", "https://bot.example.org",
            "@alice:example.org", "@alice:example.org", keyOwnershipVerified: true);
        Assert.False(revoked.IsAllowed);
        Assert.Equal("integration_grant_missing_or_revoked", revoked.RefusalReason);

        var enterprise = new TapalChatEnterprisePolicyService();
        var hiddenAuditRefused = enterprise.EvaluateCapabilityPolicy(new ChatEnterpriseCapabilityRequest(
            "audit-stream", "Enterprise-OSS", ChatPolicyScopeKind.ServerAdministration,
            HasOrganizationPolicy: true, HasServerAuthority: true,
            RequiresHiddenAuditing: true, ClaimsUniversalComplianceOrGuaranteedErasure: false,
            RequiresPaidProprietaryComponent: false, SupportsRequestedFeature: true));
        Assert.False(hiddenAuditRefused.IsAllowed);

        var proRefused = enterprise.EvaluateCapabilityPolicy(new ChatEnterpriseCapabilityRequest(
            "sso", "Proprietary-Pro", ChatPolicyScopeKind.ServerAdministration,
            HasOrganizationPolicy: true, HasServerAuthority: true,
            RequiresHiddenAuditing: false, ClaimsUniversalComplianceOrGuaranteedErasure: false,
            RequiresPaidProprietaryComponent: true, SupportsRequestedFeature: true));
        Assert.False(proRefused.IsAllowed);
    }

    [Fact]
    public void Sovereign_foundation_shell_budget_shortcuts_daily_brief_and_bulk_scope_work_cohesively()
    {
        var sovereign = new TapalSovereignFoundationService();
        Assert.True(sovereign.EvaluateDefaultTapalBaseline().IsValid);
        Assert.True(sovereign.GetAndValidateDefaultDomainInteropMatrix().IsValid);

        var blockedCollab = sovereign.EvaluateOfflineCollaborationTransition(
            new SovereignModeTransitionRequest(
                SovereignHostingMode.LocalOnly,
                SovereignHostingMode.Federated,
                HasExplicitUserConfirmation: false,
                HasValidatedEndpointOrLocalReturn: true),
            egressRequest: null,
            incomingEvent: null,
            DateTimeOffset.UtcNow,
            isFinancialOrAuditDomain: false,
            remoteEventRequestsMutationAuthority: false);
        Assert.False(blockedCollab.ModeSwitchAllowed);
        Assert.False(blockedCollab.UploadedLocalHistory);
        Assert.False(blockedCollab.ActivatedRestoredCredentialWithoutAuthority);
        Assert.True(blockedCollab.PreservedDraftsAndPendingIntents);
        Assert.False(blockedCollab.GrantsRemoteOrModelMutationAuthority);

        var remoteMutationBlocked = sovereign.EvaluateOfflineCollaborationTransition(
            new SovereignModeTransitionRequest(
                SovereignHostingMode.LocalOnly,
                SovereignHostingMode.PersonalServer,
                HasExplicitUserConfirmation: true,
                HasValidatedEndpointOrLocalReturn: true),
            egressRequest: null,
            incomingEvent: null,
            DateTimeOffset.UtcNow,
            isFinancialOrAuditDomain: true,
            remoteEventRequestsMutationAuthority: true);
        Assert.Equal(OfflineDomainOutcomeState.Conflict, remoteMutationBlocked.OutcomeState);
        Assert.False(remoteMutationBlocked.GrantsRemoteOrModelMutationAuthority);

        // Shell 5 width tiers + zero-width collapse + destination cap.
        var shellBudget = new TapalShellAdaptiveBudgetService();
        Assert.Equal(TapalShellWidthTier.Ultrawide, shellBudget.ClassifyWidthTier(1920));
        var tablet = shellBudget.ComputeLayoutBudget(768, 14, isRailCollapsed: true, useLabelledRail: false);
        Assert.Equal(TapalShellWidthTier.TabletSplit, tablet.WidthTier);
        Assert.True(tablet.UsesTabletOverlay);
        Assert.Equal(0.0, tablet.EffectiveContextRailWidthDip);
        Assert.Equal(5, tablet.VisiblePrimaryDestinationCount);
        Assert.Equal(9, tablet.OverflowDestinationCount);

        // Shortcuts 6 profiles + conflict preview + Settings search/return.
        var shortcuts = new TapalShortcutProfileService();
        Assert.Equal(6, Enum.GetValues<ShortcutProfileKind>().Length);
        shortcuts.SelectProfile(ShortcutProfileKind.AppleMail);
        Assert.Equal("Cmd+N", Assert.Single(shortcuts.GetBindings(), b => b.ActionId == "mail.compose").ActiveGesture);
        var conflict = shortcuts.PreviewRemap("mail.reply", "Cmd+N");
        Assert.False(conflict.CanApply);
        Assert.Equal("mail.compose", conflict.ConflictingActionId);
        Assert.False(shortcuts.TryApplyRemap("mail.delete", "D").CanApply);
        shortcuts.RecordSettingsReturnOrigin("inbox/work");
        Assert.NotEmpty(shortcuts.SearchSettingsSections("shortcut"));
        Assert.Equal("inbox/work", shortcuts.ConsumeSettingsReturnRoute());

        // Daily Brief calm no-urgency state invents zero urgency or mutations.
        var brief = new TapalConnectedDailyBriefHierarchyService();
        var calm = brief.ComposeHierarchy([], hasStaleOrDegradedAccountHealth: false);
        Assert.True(calm.IsCalmNoUrgency);
        Assert.Equal(0, calm.MutatedMailCount);
        Assert.Null(calm.DominantCard);

        // Conversation & bulk scope requires frozen preview + Cleaning routing for unsubscribe/junk.
        var convScope = new TapalConversationAndBulkScopeService();
        var snap = convScope.CaptureThreadToggleContinuity("thread-1", "m2", "draft-2", true,
            [new("att-1", "spec.pdf", "m2", "acct-1", "Spec v2")]);
        Assert.Equal("m2", convScope.ResolveFocusAfterThreadToggle(snap, ["m1", "m2"]));

        var receipt = convScope.EvaluateBulkActionScope(
            MailActionScopeKind.LoadedMailboxSlice,
            BulkMailOperationKind.Unsubscribe,
            [
                new("m1", "acct-1", "Inbox", "Promotions", IsProtectedMail: false, IsLoadedInCurrentView: true),
                new("m2", "acct-2", "Inbox", null, IsProtectedMail: true, IsLoadedInCurrentView: false)
            ]);
        Assert.True(receipt.RequiresFrozenPreview);
        Assert.True(receipt.RoutesToReviewedCleaningPath);
        Assert.Equal(1, receipt.ProtectedSkippedCount);
        Assert.Equal(1, receipt.VirtualUnloadedCount);
    }

    [Fact]
    public void PersonFocused_FilesTypedOrigins_and_direct_provider_privacy_policies_preserve_truthfulness()
    {
        var personSvc = new TapalPersonFocusedMailProjectionService();
        Assert.Equal(TapalMailViewMode.Classic, personSvc.DefaultMode);
        var now = DateTimeOffset.UtcNow;
        var personRes = personSvc.BuildProjection(
            TapalMailViewMode.PersonFocused,
            [
                new("m1", "acct-1", "t1", "Inbox", "Sam@Example.com", "Sam", "Design check", now.AddMinutes(-5), true),
                new("m2", "acct-2", "t2", "Inbox", "sam@example.com", "Sam", "Other account", now, true)
            ]);
        Assert.True(personRes.IsSupported);
        Assert.Equal(2, personRes.Groups.Count); // Cross-account correspondents stay strictly separated!

        var filesSvc = new TapalFilesTypedOriginProjectionService();
        var filesRes = filesSvc.BuildProjection(
        [
            new("sha-mail", "invite.ics", 400, FilesRecordOriginKind.MailMessage, "acct-1", "msg-1", "inc-1", false, false),
            new("sha-inferred", "invite.ics", 400, FilesRecordOriginKind.CalendarEvent, "acct-1", "msg-1", "inc-1", false, IsGenuinePimRecord: false),
            new("sha-real-cal", "agenda.pdf", 800, FilesRecordOriginKind.CalendarEvent, "acct-1", "evt-9", "inc-ev9", false, IsGenuinePimRecord: true)
        ]);
        Assert.False(filesRes.IsMailOnlyMode);
        Assert.Equal(1, filesRes.RejectedUnverifiedPimCount);
        Assert.Equal(2, filesRes.Rows.Count);

        var altRoute = new TapalAlternativeAccountRouteService();
        Assert.False(altRoute.TryConfigureAndAdmit(new("acct-1", "relay.tapal.invalid", 443, true, IsTapalHostedRelay: true, true, "OAuth", "None", "Free")).IsAllowed);
        Assert.False(altRoute.TryConfigureAndAdmit(new("acct-1", "imap.custom.org", 143, UsesTlsWithStrictCertificateValidation: false, false, true, "Password", "Direct", "None")).IsAllowed);
        Assert.True(altRoute.TryConfigureAndAdmit(new("acct-1", "imap.custom.org", 993, UsesTlsWithStrictCertificateValidation: true, false, true, "Password", "Direct only", "None")).IsAllowed);

        var linkRep = new TapalLinkReputationReviewService();
        var cleanUrl = TapalLinkReputationReviewService.MinimizeUrlForCheck("https://user:pass@example.org/path/page?token=secret#frag");
        Assert.Equal("https://example.org/path/page", cleanUrl);
        var noWarn = linkRep.EvaluateCheck(cleanUrl, "DirectCheck", "Free", true, true, true, true, false, false);
        Assert.Equal(LinkReputationStatus.NoKnownWarningNotGuaranteedSafe, noWarn.Status);
        Assert.False(noWarn.IsLabeledGuaranteedSafe);

        var receiptPolicy = new TapalReadReceiptPolicyService();
        Assert.Equal(ReadReceiptTruthState.Disabled, receiptPolicy.EvaluateIdentity("id-1", true, true, true).State);
        Assert.Equal(ReadReceiptTruthState.Unsupported, receiptPolicy.EvaluateIdentity("id-1", providerSupportsDirectMdn: false, true, true).State);
        receiptPolicy.SetEnabled("id-1", true);
        Assert.Equal(ReadReceiptTruthState.ObservedByProviderMdn, receiptPolicy.EvaluateIdentity("id-1", true, true, providerMdnObserved: true).State);

        var cloudHandoff = new TapalLargeFileCloudHandoffService();
        Assert.Equal(LargeFileHandoffStatus.ConnectorNotCertified, cloudHandoff.EvaluateHandoff("Drive", false, true, true, true, 100_000_000, "7d", "Free").Status);
        var offlineHeld = cloudHandoff.EvaluateHandoff("Nextcloud", true, true, isOnline: false, uploadCompleted: false, 100_000_000, "7d", "Self-host");
        Assert.False(offlineHeld.CanProceedToSend);
        Assert.True(offlineHeld.DraftPreservedForRecovery);

        var enrich = new TapalSenderEnrichmentPolicyService();
        Assert.False(enrich.ResolveForSender("x@example.org", false, "Clearbit", "acct-1", "Paid", true, true).UsesExternalLookup);
        enrich.EnableWithExplicitConsent(true);
        Assert.True(enrich.ResolveForSender("x@example.org", false, "Gravatar", "acct-1", "Free", true, true).UsesExternalLookup);
        enrich.RevokeAndClearCache();
        Assert.Equal(0, enrich.CachedEntryCount);

        var webhook = new TapalOutboundWebhookPolicyService();
        webhook.SetEnabled(true);
        var ssrfBlocked = webhook.EvaluateDispatch("http://192.168.1.50/hook", "mail.flagged", "v1", "acct-1", "Bearer my-secret", false, false, true, "None");
        Assert.False(ssrfBlocked.IsAllowed);
        Assert.Equal("ssrf_local_or_private_network_blocked", ssrfBlocked.RefusalReason);
        Assert.Contains("Bearer [REDACTED]", ssrfBlocked.RedactedPayloadPreview, StringComparison.Ordinal);
        webhook.RevokeAndDisable();
    }

    private static byte[] BuildMinimalPngBytes(int width, int height)
    {
        var bytes = new byte[33];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        bytes[4] = 0x0D; bytes[5] = 0x0A; bytes[6] = 0x1A; bytes[7] = 0x0A;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8, 4), 13);
        "IHDR"u8.CopyTo(bytes.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), (uint)height);
        bytes[24] = 8; bytes[25] = 6;
        return bytes;
    }

    private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub = host.TrySubmitNormal(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        Assert.Equal(StatusActorAdmission.Accepted, sub.Admission);
        await sub.Receipt!.Settlement;
        return await tcs.Task;
    }

    private static Task ExecuteOnActorAsync(StatusPresentationHeadlessActor host, Action action) =>
        ExecuteOnActorAsync<bool>(host, () => { action(); return true; });

    private static Task<T> ExecuteOnActorTaskAsync<T>(StatusPresentationHeadlessActor host, Func<Task<T>> asyncAction) =>
        ExecuteOnActorAsync<Task<T>>(host, asyncAction).Unwrap();

    private static Task ExecuteOnActorTaskAsync(StatusPresentationHeadlessActor host, Func<Task> asyncAction) =>
        ExecuteOnActorAsync<Task>(host, asyncAction).Unwrap();
}
