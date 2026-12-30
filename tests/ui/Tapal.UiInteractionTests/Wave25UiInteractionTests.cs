// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Chat.Matrix;
using Innvt.Framework.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave25UiInteractionTests
{
    [AvaloniaFact]
    public async Task Live_MainWindow_brand_overlay_figma_bridge_modal_input_and_query_draft_preservation_pass()
    {
        await using var fixture = await Wave25InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        var overlay = vm.EvaluateTapalBrandOverlay();
        Assert.True(overlay.IsValid);
        Assert.True(overlay.LightContrastRatio >= 4.5);
        Assert.True(overlay.DarkContrastRatio >= 4.5);

        var digest = new string('d', 64);
        var roles = vm.DesignTokenBrandBridge.ParseCanonicalColorRolesJson(
            "{\"schemaVersion\":1,\"colours\":{\"accent.primary\":{\"light\":\"#0B57D0\",\"dark\":\"#7CACF8\"}}}");
        var bridge = vm.ValidateTapalFigmaBridge(
            [new DesignFigmaVariableBridgeEntry("accent.primary", "Col1", "Var1", "Dark", digest, DesignFeatureReviewTag.Approved)],
            roles,
            digest);
        Assert.True(bridge.IsValid);

        var modalClose = vm.EvaluateModalOverlayInput(new ModalOverlayInputRequest(
            IsModalVisible: true,
            HasConfiguredCloseHandler: true,
            HasPendingInFlightOperation: false,
            TargetIsInsideModal: false,
            IsPointerOverEditableControl: false,
            InputKind: ModalOverlayInputKind.Escape,
            PriorFocusedControlId: "mail-search-box"));
        Assert.True(modalClose.ShouldInvokeSynchronousClose);
        Assert.Equal("mail-search-box", modalClose.RestoreFocusToControlId);

        var c1 = new QueryCriteriaKey("work", "inbox", "quarterly", 1);
        var d1 = new EditableDraftSnapshot("cmp-1", "Preserved draft body", 3, HasUnsavedEdits: true);
        var q = vm.CreateInitialQueryPagingState(c1, d1);
        q = vm.ApplyQueryPageResult(q, c1, new QueryCursorToken("page-2", c1, 1), false);
        q = vm.UpdateQueryPagingCriteria(q, c1 with { FilterQuery = "annual" });
        Assert.True(q.WasCursorInvalidatedByCriteriaChange);
        Assert.Null(q.NextCursor);
        Assert.Equal("Preserved draft body", q.EditableDraft.RawText);
    }

    [AvaloniaFact]
    public async Task Live_MainWindow_PeerChat_Wave12H_12I_guards_outbox_search_and_calls_gate_honestly()
    {
        await using var fixture = await Wave25InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        var acct = new PeerChatAccountReference("e1", "tapal", "work", "inc-w");
        var conv = new PeerChatConversationReference(acct, "!dev:example.org", "r-inc");
        var now = DateTimeOffset.UtcNow;

        var entry = new PeerChatOutboxEntry(conv, "tx-100", PeerChatOutboxDeliveryState.Sending, now);
        var postAckFail = vm.ReconcilePeerChatOutboxAttempt(
            entry,
            new MatrixSendReceipt(MatrixSendOutcome.AcknowledgedWithCleanupFailure, "!dev:example.org", "tx-100", "$ev99",
                System.Net.HttpStatusCode.OK, null, null, new IOException("cleanup failed"), true),
            now);
        Assert.Equal(PeerChatOutboxDeliveryState.PostAckCleanupFailed, postAckFail.DeliveryState);
        Assert.Equal("$ev99", postAckFail.ProviderEventId);
        Assert.True(vm.PeerChatPolicyEngine.EvaluateOutboxRestartRecovery(postAckFail).IsAutomaticReplayForbidden);

        var callPrejoin = vm.EvaluatePeerChatCallPrejoin(new PeerChatCallPrejoinRequest(
            "work", "!dev:example.org", PeerChatCallTopology.Group,
            new PeerChatCallServerCapabilityReport(true, true, true, true, IsNativeMediaBackendBound: false, IsWebExperimentalOnly: true),
            RequestAudio: true, RequestVideo: true, RequestScreenShare: false,
            PeerChatMediaPermissionState.Granted, PeerChatMediaPermissionState.Denied, PeerChatMediaPermissionState.NotRequested,
            "mic-0", null, null,
            [new PeerChatMediaDeviceDescriptor("mic-0", PeerChatMediaDeviceKind.AudioInput, "Default Mic")]));
        Assert.False(callPrejoin.IsAdmitted);
        Assert.Equal("video_permission_denied", callPrejoin.RefusalReason);

        var readiness = vm.EvaluateOptionalModuleReadiness(
            isLocalAiOptedIn: true, hasAiConsent: true, isAvaCoreReady: false,
            isPeerChatOptedIn: true, hasPeerChatConsent: true, isMatrixTransportConfigured: true, hasNativeCallMediaBackend: false);
        Assert.Equal(2, readiness.Count);
        Assert.Contains(readiness, m => m.ModuleId == "innvt.framework.modules.chat" && m.IsBackendReady && !m.IsNativeParityQualified);
    }

    [AvaloniaFact]
    public async Task Live_MainWindow_Sovereign_portability_offline_merge_and_Unicode_EAI_workflows_pass()
    {
        await using var fixture = await Wave25InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        var snapshotProof = new AppPreTransitionSnapshotProof("snap-main", true, true, true, true, true, new string('e', 64));
        var plan = vm.EvaluateSovereignPortabilityPlan(
            SovereignBackupArtifactClass.PortableOpenFormatExit,
            "tapal-export-v1",
            3,
            isCopyFirstReadOnlySource: true,
            hasVerifiedPreview: true,
            attemptsSilentCredentialOrIdRebinding: false,
            unavailableEncryptedHistoryCount: 0,
            providerIdentityChangesOnExit: true,
            roomOwnershipHandoverRequired: false,
            snapshotProof);
        Assert.True(plan.IsAllowed);
        Assert.True(plan.PreservesOriginalsAndUnfinishedWork);

        var merge = vm.EvaluateOfflineMergeConflict(
            "m-42", "calendar",
            new SyncIncomingEventEnvelope("cal-1", 1, "c-tok-1", HasConcurrentLocalEdit: true),
            DateTimeOffset.UtcNow,
            isFinancialOrAuditDomain: false);
        Assert.Equal(SyncConflictKind.ConcurrentEdit, merge.ConflictKind);
        Assert.False(merge.UsedSilentLastWriteWins);

        var uniRefused = vm.EvaluateUnicodeMailSend("Tester", "उपयोगकर्ता@example.org", providerSupportsSmtpUtf8: false);
        Assert.False(uniRefused.CanSendOverProvider);
        Assert.True(uniRefused.RequiresSmtpUtf8);
    }

    private sealed class Wave25InteractionFixture : IAsyncDisposable
    {
        public string Root { get; }
        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Wave25InteractionFixture(string root, ServiceProvider services, MainWindowViewModel vm)
        {
            Root = root;
            Services = services;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Window.UpdateLayout();
        }

        public static async Task<Wave25InteractionFixture> CreateAsync()
        {
            var root = Path.Combine("/private/tmp", $"tapal-w25-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);

            const string accountId = "work";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var account = new StoredImapSmtpAccount(
                accountId, "Wave 25 Work", "self@example.com", "custom-imap-smtp",
                "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword, "self@example.com",
                $"mail.account.{accountId}.credential", 100, true,
                ProductionDefaults.DefaultSyncPolicy,
                new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null))
            { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };

            await using (var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            using (var prov = await config.BeginImapProvisioningAsync(account, owner, CancellationToken.None))
            {
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await mailStore.UpsertAccountAsync(new(accountId, prov.Account.DisplayName, prov.Account.EmailAddress,
                    MailProviderKind.ImapSmtp, true)
                { AccountIncarnationId = prov.Account.AccountIncarnationId }, CancellationToken.None);
            }

            await mailStore.UpsertFoldersAsync([
                new("inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
            ], CancellationToken.None);

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            if (vm.IsFirstRunOnboardingActive)
            {
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            }

            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline && vm.IsFirstRunOnboardingActive)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }

            return new Wave25InteractionFixture(root, services, vm);
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            await ViewModel.DisposeAsync();
            await Services.DisposeAsync();
            try { Directory.Delete(Root, true); } catch { }
        }
    }
}
