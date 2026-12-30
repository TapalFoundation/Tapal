// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Reflection;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Storage;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.Avalonia.Presentation;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave21WritingToolsAndNotificationsEndTests
{
    [Fact]
    public async Task AppCompositionRoot_resolves_Wave12D_uninstall_handoff_and_communications_ai_services()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w21-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await Wave21UiFixture.ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var planner = services.GetRequiredService<IAppUninstallPlanner>();
            var uninstallService = services.GetRequiredService<TapalUninstallPlanService>();
            var coordinator = services.GetRequiredService<IRetainedFileHandoffCoordinator>();
            var handoffAdapter = services.GetRequiredService<TapalRetainedAttachmentHandoffAdapter>();
            var commsAi = services.GetRequiredService<ITapalCommunicationsAiService>();

            Assert.NotNull(planner);
            Assert.NotNull(uninstallService);
            Assert.NotNull(coordinator);
            Assert.NotNull(handoffAdapter);
            Assert.NotNull(commsAi);
            Assert.Equal(64, PresentationTemplatePublication<object>.DefaultMaxOwnedChildren);

            var duplicate = new AppFootprintEntry(
                AppFootprintEntryKind.CacheDirectory,
                services.GetRequiredService<IPlatformServices>().Paths.CacheDirectory,
                IsRequiredForCleanUninstall: true,
                RequiresExplicitUserConfirmation: false,
                Description: "Duplicate cache");
            var inventory = uninstallService.CaptureCurrentInventory(extraServiceEntries: [duplicate]);
            Assert.Equal(4, inventory.Entries.Count);

            var refusedReset = uninstallService.BuildPlan(
                AppUninstallRetentionMode.FullCleanResetConfirmedWithoutBackup,
                requireEncryptedBackup: false);
            Assert.Equal(AppUninstallPlanStatus.MissingDestructiveConfirmation, refusedReset.Status);

            var allowedReset = uninstallService.BuildPlan(
                AppUninstallRetentionMode.FullCleanResetConfirmedWithoutBackup,
                requireEncryptedBackup: false,
                explicitDestructiveConfirmationToken: TapalUninstallPlanService.CreateDestructiveConfirmationToken());
            Assert.Equal(AppUninstallPlanStatus.Ready, allowedReset.Status);
            Assert.True(allowedReset.IsExecutable);

            var nowUtc = DateTimeOffset.UtcNow;
            var consent = new RetainedFileHandoffConsent("w21-nonce", nowUtc, TimeSpan.FromMinutes(5), 4096);
            var prepared = handoffAdapter.PrepareReviewedFile(
                "summary.pdf",
                512,
                "application/pdf",
                consent,
                requestExternalLaunch: true,
                nowUtc,
                _ => new DisposableFlag());
            Assert.Equal(RetainedFileHandoffDisposition.Prepared, prepared.Disposition);
            Assert.NotNull(prepared.LeaseId);
            Assert.Equal(1, handoffAdapter.ActiveLeaseCount);

            var launched = handoffAdapter.TryLaunch(prepared.LeaseId!, _ => { });
            Assert.Equal(RetainedFileHandoffDisposition.Launched, launched.Disposition);

            var disposed = handoffAdapter.TryDisposeLease(prepared.LeaseId!, out var err);
            Assert.Null(err);
            Assert.Equal(RetainedFileHandoffDisposition.AlreadyDisposed, handoffAdapter.TryDisposeLease(prepared.LeaseId!, out _).Disposition);
            Assert.Equal(RetainedFileHandoffPhase.Disposed, disposed.Phase);
            Assert.Equal(0, handoffAdapter.ActiveLeaseCount);

            await Assert.ThrowsAsync<ArgumentException>(() => commsAi.TransformTextStatelessAsync(
                new AiTextTransformRequest(AiTextTransformKind.Proofread, "   ", TapalUnifiedAiClient.OfflineOnlyRoutingPolicy)));
            var offlineNoRuntime = await commsAi.TransformTextStatelessAsync(
                new AiTextTransformRequest(AiTextTransformKind.Proofread, "Sample text.", TapalUnifiedAiClient.OfflineOnlyRoutingPolicy));
            Assert.False(offlineNoRuntime.Succeeded);
        }
        finally
        {
            await actor.CloseAdmission();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task L2799_writing_tools_local_ava_core_supports_modes_editable_preview_apply_only_to_body_and_no_auto_cloud()
    {
        var fakeLocalAi = new FakeCommunicationsAiService();
        var fakeGateway = new FakeGatewayClient { IsConfigured = true };
        await using var fixture = await Wave21UiFixture.CreateAsync(
            seedMailbox: true,
            communicationsAiService: fakeLocalAi,
            gatewayClient: fakeGateway);

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsAiEnabled);
            vm.ComposeNewCommand.Execute(null);
            vm.Composer.To = "alice@example.com";
            vm.Composer.Subject = "Design Review";
            vm.Composer.Body = "Initial rough draft text.";
            vm.Composer.Attachments.Add(new ComposerAttachmentViewModel("plan.txt", "text/plain", "hello"u8.ToArray()));
            vm.WritingToolsOperation = "proofread";
        });

        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsWritingToolsPreviewOpen);
            Assert.True(vm.CanApplyWritingToolsPreview);
            Assert.Equal("draft", vm.WritingToolsSourceKind);
            Assert.Equal("Initial rough draft text.", vm.Composer.Body);
            Assert.Contains("on device", vm.WritingToolsDisclosureSummary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("draft body only", vm.WritingToolsSourceScope, StringComparison.OrdinalIgnoreCase);
            vm.WritingToolsProposedText = "Polished and reviewed draft body.";
            vm.ApplyWritingToolsPreviewToDraftCommand.Execute(null);
            Assert.False(vm.IsWritingToolsPreviewOpen);
            Assert.Equal("Polished and reviewed draft body.", vm.Composer.Body);
            Assert.Equal("alice@example.com", vm.Composer.To);
            Assert.Equal("Design Review", vm.Composer.Subject);
            Assert.Single(vm.Composer.Attachments);
        });

        // Translate validates missing target language before invoking AI, then succeeds with "fr".
        await fixture.OnActorAsync(() =>
        {
            vm.WritingToolsOperation = "translate";
            vm.WritingToolsTargetLanguage = "   ";
        });
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        Assert.Empty(fakeLocalAi.Requests.Where(r => r.Kind == AiTextTransformKind.Translate));

        await fixture.OnActorAsync(() => vm.WritingToolsTargetLanguage = "fr");
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsWritingToolsPreviewOpen);
            Assert.Contains("fr", vm.WritingToolsProposedText, StringComparison.Ordinal);
            vm.DiscardWritingToolsPreviewCommand.Execute(null);
            Assert.False(vm.IsWritingToolsPreviewOpen);
            Assert.Equal("Polished and reviewed draft body.", vm.Composer.Body);
        });

        // Tone and length modes route with explicit option strings.
        await fixture.OnActorAsync(() =>
        {
            vm.WritingToolsOperation = "rewrite-tone";
            vm.WritingToolsTone = "friendly";
        });
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            vm.WritingToolsOperation = "rewrite-length";
            vm.WritingToolsLength = "shorter";
        });
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        Assert.Contains(fakeLocalAi.Requests, r => r.Kind == AiTextTransformKind.Rewrite && r.ToneOrStyle == "friendly");
        Assert.Contains(fakeLocalAi.Requests, r => r.Kind == AiTextTransformKind.Rewrite && r.ToneOrStyle == "shorter");

        // Switching drafts invalidates an earlier preview.
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsWritingToolsPreviewOpen);
            vm.ComposeNewCommand.Execute(null);
            Assert.False(vm.CanApplyWritingToolsPreview);
            vm.ApplyWritingToolsPreviewToDraftCommand.Execute(null);
            Assert.Equal(string.Empty, vm.Composer.Body);
            vm.CloseComposerCommand.Execute(null);
        });

        // Selected message produces read-only preview (cannot apply to draft).
        await fixture.SelectMessageAsync("msg-link-1");
        await fixture.OnActorAsync(() => vm.WritingToolsOperation = "proofread");
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsWritingToolsPreviewOpen);
            Assert.Equal("message", vm.WritingToolsSourceKind);
            Assert.False(vm.CanApplyWritingToolsPreview);
        });

        // Local unavailable never auto-switches to cloud gateway.
        Assert.Empty(fakeGateway.Requests);
    }

    [Fact]
    public async Task L2799_writing_tools_private_gateway_applies_system1_redaction_blocks_credentials_and_honors_ai_off()
    {
        var fakeGateway = new FakeGatewayClient { IsConfigured = true };
        await using var fixture = await Wave21UiFixture.CreateAsync(
            seedMailbox: true,
            communicationsAiService: null,
            gatewayClient: fakeGateway);

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            vm.ComposeNewCommand.Execute(null);
            vm.Composer.Body = "Local failure should never auto-route to cloud.";
            vm.WritingToolsUsePrivateGateway = false;
        });
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        Assert.Empty(fakeGateway.Requests);
        await fixture.OnActorAsync(() => Assert.Contains("unavailable", vm.WritingToolsStatus, StringComparison.OrdinalIgnoreCase));

        // Explicit opt-in enabled on composer, but gateway policy off => blocked before egress.
        await fixture.OnActorAsync(() =>
        {
            vm.WritingToolsUsePrivateGateway = true;
            vm.AllowPrivateServerGateway = false;
        });
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        Assert.Empty(fakeGateway.Requests);

        // Opt-in enabled + PII text => System-1 redacts email/phone before gateway egress.
        await fixture.OnActorAsync(() =>
        {
            vm.AllowPrivateServerGateway = true;
            vm.Composer.Body = "Contact bob@private.example or call +1 415 555 0199 tomorrow.";
        });
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        var sentGatewayReq = Assert.Single(fakeGateway.Requests);
        Assert.DoesNotContain("bob@private.example", sentGatewayReq.Text, StringComparison.Ordinal);
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.IsWritingToolsPreviewOpen);
            Assert.Contains("redacted", vm.WritingToolsDisclosureSummary, StringComparison.OrdinalIgnoreCase);
            vm.DiscardWritingToolsPreviewCommand.Execute(null);
        });

        // Mail auth credential line => fail-closed block with 0 additional gateway requests.
        await fixture.OnActorAsync(() => vm.Composer.Body = "Authorization: Bearer super-secret-token-value");
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        Assert.Single(fakeGateway.Requests);
        await fixture.OnActorAsync(() => Assert.Contains("blocked", vm.WritingToolsStatus, StringComparison.OrdinalIgnoreCase));

        // Assistant AI off => refused while manual drafting still works normally.
        await fixture.OnActorAsync(() => vm.IsAiEnabled = false);
        await await fixture.OnActorAsync(() => vm.RunWritingToolsTransformCommand.ExecuteAsync(null));
        Assert.Single(fakeGateway.Requests);
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("off", vm.WritingToolsStatus, StringComparison.OrdinalIgnoreCase);
            vm.Composer.Body = "Normal manual editing continues";
            Assert.Equal("Normal manual editing continues", vm.Composer.Body);
        });
    }

    [Fact]
    public async Task L2030_L2031_L2032_notifications_and_contact_merge_store_enforce_ordinal_casing_unknown_modes_and_blank_candidate_holds()
    {
        await using var fixture = await Wave21UiFixture.CreateAsync(seedMailbox: false);
        var services = fixture.Services;
        var config = services.GetRequiredService<AccountConfigurationStore>();
        var store = services.GetRequiredService<ILocalMailStore>();
        var receiptStore = services.GetRequiredService<NotificationReceiptStore>();
        var prefService = services.GetRequiredService<NotificationPreferenceService>();
        var platform = Assert.IsType<LocalDevelopmentPlatformServices>(services.GetRequiredService<IPlatformServices>());
        var vm = fixture.ViewModel;

        await Wave21UiFixture.SeedImapAccountAsync(services, "AccountA", "Upper@Example.com", NotificationAccountPolicy.Quiet);
        await Wave21UiFixture.SeedImapAccountAsync(services, "accounta", "lower@Example.com", NotificationAccountPolicy.UseGlobal);
        await Wave21UiFixture.SeedImapAccountAsync(services, "acct-unknown", "unknown@Example.com", "FutureUnknownMode");

        await prefService.SaveAsync(
            NotificationPreferenceService.Defaults() with
            {
                NotifyAccountHealth = true,
                NotifySendAndDraftFailures = true,
                NotifySecurityAlerts = true,
                NotifyDailyBrief = false
            },
            CancellationToken.None);

        await store.UpsertFoldersAsync([
            new("AccountA-inbox", "AccountA", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
            new("accounta-inbox", "accounta", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
            new("acct-unknown-inbox", "acct-unknown", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
        ], CancellationToken.None);

        await store.UpsertMessageAsync(
            new MailMessage(
                new MailMessageSummary(
                    "sec-upper", "AccountA", "AccountA-inbox",
                    "security@example.com", ["upper@example.com"], [],
                    "New sign-in to AccountA", "Sign-in alert", DateTimeOffset.UtcNow,
                    false, false, false, null, "sec-1"),
                "Sign-in alert", null, [], [], false),
            "raw/sec-upper.eml",
            CancellationToken.None);
        await store.UpsertMessageAsync(
            new MailMessage(
                new MailMessageSummary(
                    "sec-lower", "accounta", "accounta-inbox",
                    "security@example.com", ["lower@example.com"], [],
                    "New sign-in to accounta", "Sign-in alert", DateTimeOffset.UtcNow,
                    false, false, false, null, "sec-2"),
                "Sign-in alert", null, [], [], false),
            "raw/sec-lower.eml",
            CancellationToken.None);
        await store.UpsertMessageAsync(
            new MailMessage(
                new MailMessageSummary(
                    "sec-unknown", "acct-unknown", "acct-unknown-inbox",
                    "security@example.com", ["unknown@example.com"], [],
                    "New sign-in to acct-unknown", "Sign-in alert", DateTimeOffset.UtcNow,
                    false, false, false, null, "sec-3"),
                "Sign-in alert", null, [], [], false),
            "raw/sec-unknown.eml",
            CancellationToken.None);

        await await fixture.OnActorAsync(() => vm.CheckSecurityAttentionNotificationsAsync(false, CancellationToken.None));

        var receipts = await receiptStore.ListRecentAsync(30, CancellationToken.None);
        Assert.Contains(receipts, r => r.ReasonCode == NotificationReceiptReasonCode.AccountPolicy);
        Assert.Contains(receipts, r => r.ReasonCode == NotificationReceiptReasonCode.AccountScopeUnverified);
        Assert.Single(platform.Notifications); // Only "accounta" allowed!

        // Direct test of raw blank/whitespace candidate account ID guard in FilterAccountNotificationCandidatesAsync.
        var filterMethod = typeof(MainWindowViewModel)
            .GetMethod("FilterAccountNotificationCandidatesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(string));
        var currentPrefs = await prefService.LoadAsync(CancellationToken.None);
        var filterTask = (Task)filterMethod.Invoke(
            vm,
            [
                new[] { "ws-candidate" },
                new Func<string, IReadOnlyCollection<string>>(_ => ["   "]),
                new Func<string, string>(k => k),
                NotificationPolicyCategory.SecurityAttention,
                "mail",
                currentPrefs,
                NotificationAuthorizationStatus.Authorized,
                CancellationToken.None
            ])!;
        await filterTask;
        var filterResult = filterTask.GetType().GetProperty("Result")!.GetValue(filterTask)!;
        var eligible = (IReadOnlyList<string>)filterResult.GetType().GetProperty("Eligible")!.GetValue(filterResult)!;
        var heldCount = (int)filterResult.GetType().GetProperty("HeldCount")!.GetValue(filterResult)!;
        Assert.Empty(eligible);
        Assert.Equal(1, heldCount);

        // L2032 ContactMergeResolutionStore: "AccountA" vs "accounta" stay distinct under StringComparer.Ordinal.
        var mergeStore = services.GetRequiredService<ContactMergeResolutionStore>();
        var saved = await mergeStore.KeepSeparateWithProvenanceAsync(
            [
                new Contact("c-upper", "Upper Alice", ["alice@example.com"], SourceAccountId: "AccountA"),
                new Contact("c-lower", "Lower Alice", ["alice2@example.com"], SourceAccountId: "accounta")
            ],
            "Distinct case-sensitive accounts",
            CancellationToken.None);
        Assert.Equal(["AccountA", "accounta"], saved.SourceAccountIds.OrderBy(x => x, StringComparer.Ordinal));

        var reloaded = new ContactMergeResolutionStore(services.GetRequiredService<IPlatformServices>());
        var listed = await reloaded.ListAsync(CancellationToken.None);
        var row = Assert.Single(listed);
        Assert.Contains("AccountA", row.SourceAccountIds, StringComparer.Ordinal);
        Assert.Contains("accounta", row.SourceAccountIds, StringComparer.Ordinal);
    }

    private sealed class DisposableFlag : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeCommunicationsAiService : ITapalCommunicationsAiService
    {
        public List<AiTextTransformRequest> Requests { get; } = [];

        public Task<TapalUnifiedIntelligenceResult> SummarizeEmailThreadAsync(
            IReadOnlyList<MailMessageSummary> messages, AiRoutingPolicy? routing = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TapalUnifiedIntelligenceResult> DraftEmailReplyAsync(
            MailMessageSummary message, string plainTextBody, string? instruction = null, AiRoutingPolicy? routing = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TapalUnifiedIntelligenceResult> TriageEmailInboxAsync(
            IReadOnlyList<MailMessageSummary> messages, AiRoutingPolicy? routing = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TapalUnifiedIntelligenceResult> PrepareCalendarBriefAsync(
            IReadOnlyList<TapalCalendarEventInput> events, IReadOnlyList<MailMessageSummary>? relatedMail = null, AiRoutingPolicy? routing = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TapalUnifiedIntelligenceResult> SummarizeChatConversationAsync(
            string conversationTitle, IReadOnlyList<TapalChatTurnInput> turns, AiRoutingPolicy? routing = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TapalUnifiedIntelligenceResult> DraftChatReplyAsync(
            string conversationTitle, IReadOnlyList<TapalChatTurnInput> turns, string? instruction = null, AiRoutingPolicy? routing = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AiEmbeddingResponse> ComputeSemanticEmbeddingsAsync(
            IReadOnlyList<string> texts, AiRoutingPolicy? routing = null, int? expectedDimensions = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AiSafetyDecision> ScreenInboundSafetyAsync(string content, CancellationToken ct = default) =>
            Task.FromResult(new AiSafetyDecision(AiSafetyAction.Allow, AiSafetyRiskCategory.None, false, null, [], "ok", "ok"));

        public Task<AiSafetyDecision> ScreenCloudEgressSafetyAsync(string content, bool allowRedaction = true, CancellationToken ct = default) =>
            TapalSystem1SafetyGuard.Instance.EvaluateAsync(
                new AiSafetyCheckRequest(content, AiSafetyDirection.OutboundCloudPayload, AiBackendKind.CloudProvider, allowRedaction), ct);

        public Task<AiTextTransformResult> TransformTextStatelessAsync(AiTextTransformRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            var tag = request.Kind == AiTextTransformKind.Translate ? request.TargetLanguageTag : request.ToneOrStyle;
            return Task.FromResult(new AiTextTransformResult(
                Succeeded: true,
                WasCancelled: false,
                TransformedText: $"[{request.Kind}:{tag}] {request.InputText}",
                ExecutedBackend: AiBackendKind.LocalAvaCore,
                ModelProvenance: new ProviderModelProvenance("ava-core-local", "mock-v1", "mock-sha256"),
                Usage: null,
                Disclosure: new AiTextTransformDisclosure(
                    AiBackendKind.LocalAvaCore, true, false, false, "Local Ava Core"),
                ErrorCode: null,
                ErrorMessage: null));
        }
    }

    private sealed class FakeGatewayClient : ITapalGatewayClient
    {
        public bool IsConfigured { get; init; }
        public TapalGatewayClientOptions Options { get; } = new();
        public List<TapalGatewayTransformRequest> Requests { get; } = [];

        public Task<TapalGatewayProbeResult> ProbeReadinessAsync(CancellationToken ct = default) =>
            Task.FromResult(new TapalGatewayProbeResult(TapalGatewayStatus.Ready, "tapal-gw", "1.0", null, null, "ready"));

        public Task<TapalGatewayTransformResult> TransformTextAsync(TapalGatewayTransformRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(new TapalGatewayTransformResult(
                TapalGatewayStatus.Ready, request.RequestId ?? "req-1", request.Operation,
                $"Gateway edited: {request.Text}", true, [], "en", request.TargetLanguage, null, null, "ready"));
        }

        public void Dispose() { }
    }

    private sealed class Wave21UiFixture : IAsyncDisposable
    {
        private readonly string root;
        public ServiceProvider Services { get; }
        public StatusPresentationHeadlessActor Actor { get; }
        public MainWindowViewModel ViewModel { get; }

        private Wave21UiFixture(string root, ServiceProvider services, StatusPresentationHeadlessActor actor, MainWindowViewModel vm)
        {
            this.root = root;
            Services = services;
            Actor = actor;
            ViewModel = vm;
        }

        public static async Task<Wave21UiFixture> CreateAsync(
            bool seedMailbox,
            ITapalCommunicationsAiService? communicationsAiService = null,
            ITapalGatewayClient? gatewayClient = null)
        {
            var root = Path.Combine("/private/tmp", $"tapal-w21-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var actor = new StatusPresentationHeadlessActor();
            var services = await ExecuteOnActorAsync(actor, () =>
                AppCompositionRoot.Build(
                    root,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: false,
                    headlessPresentationActor: actor.Binding,
                    mcpPresentationHost: actor));

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            if (seedMailbox)
            {
                await SeedImapAccountAsync(services, "acct-w21", "w21@example.com", NotificationAccountPolicy.UseGlobal);
                await store.UpsertFoldersAsync(
                    [new MailFolder("acct-w21-inbox", "acct-w21", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                    CancellationToken.None);
                var msg = new MailMessage(
                    new MailMessageSummary(
                        "msg-link-1", "acct-w21", "acct-w21-inbox",
                        "sender@example.com", ["w21@example.com"], [],
                        "Project Update", "Message body to review.", DateTimeOffset.UtcNow,
                        true, false, false, null, "m1"),
                    "Message body to review.", null, [], [], false);
                await store.UpsertMessageAsync(msg, "raw/msg-link-1.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    "msg-link-1",
                    new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                        "From: sender@example.com\r\nTo: w21@example.com\r\nSubject: Project Update\r\n\r\nMessage body to review.\r\n")),
                    CancellationToken.None);
            }

            var vm = await ExecuteOnActorAsync(actor, () => new MainWindowViewModel(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                store,
                services.GetRequiredService<IMailCommandService>(),
                store,
                services.GetRequiredService<IMcpClientRegistry>(),
                services.GetRequiredService<HelperAccessCoordinator>(),
                services.GetRequiredService<McpConfigGenerator>(),
                services.GetRequiredService<McpConfigInstaller>(),
                services.GetRequiredService<IMcpAuditSink>(),
                services.GetRequiredService<IAiMailboxIntelligenceService>(),
                services.GetRequiredService<ICleaningAssistantService>(),
                services.GetRequiredService<CleaningOperationBatchStore>(),
                services.GetRequiredService<CleaningPreferenceService>(),
                services.GetRequiredService<ICleaningUnsubscribeService>(),
                services.GetRequiredService<CleaningUnsubscribeHistoryStore>(),
                services.GetRequiredService<AccountConfigurationStore>(),
                services.GetRequiredService<LocalIdentityStore>(),
                services.GetRequiredService<IContactProviderWritebackService>(),
                services.GetRequiredService<IContactProviderPhotoService>(),
                services.GetRequiredService<IContactProviderFolderService>(),
                services.GetRequiredService<AccountSetupService>(),
                services.GetRequiredService<AccountSettingsBackupService>(),
                services.GetRequiredService<DiagnosticsBundleService>(),
                services.GetRequiredService<MailRuleService>(),
                services.GetRequiredService<SavedSearchStore>(),
                services.GetRequiredService<AppearancePreferenceService>(),
                services.GetRequiredService<ShellLayoutPreferenceService>(),
                services.GetRequiredService<ComposerTemplateService>(),
                services.GetRequiredService<ComposerRecoveryService>(),
                services.GetRequiredService<MailReminderService>(),
                services.GetRequiredService<MailReminderPreferenceService>(),
                services.GetRequiredService<CalendarReminderNotificationService>(),
                services.GetRequiredService<MailViewingPreferenceService>(),
                services.GetRequiredService<NotificationPreferenceService>(),
                services.GetRequiredService<SenderPreferenceService>(),
                services.GetRequiredService<ContactMergeResolutionStore>(),
                services.GetRequiredService<IcsCalendarService>(),
                services.GetRequiredService<IProviderSetupDiagnosticsService>(),
                services.GetRequiredService<IBackgroundSyncCoordinator>(),
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor,
                assistantGatewayClient: gatewayClient,
                communicationsAiService: communicationsAiService));

            await await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                await await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }

            return new Wave21UiFixture(root, services, actor, vm);
        }

        public static async Task SeedImapAccountAsync(
            IServiceProvider services, string accountId, string email, string notificationMode)
        {
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            var draft = new StoredImapSmtpAccount(
                accountId, $"User {accountId}", email,
                "custom-imap-smtp", "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 587, MailTransportSecurity.StartTls,
                MailAuthenticationKind.AppPassword, email, $"secret-{accountId}",
                250, true)
            {
                NotificationMode = notificationMode,
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            using var prov = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            await config.SaveAsync(prov.Account, CancellationToken.None, owner);
            await store.UpsertAccountAsync(
                new MailAccount(prov.Account.AccountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = prov.Account.AccountIncarnationId
                },
                CancellationToken.None);
        }

        public async Task SelectMessageAsync(string messageId)
        {
            await OnActorAsync(() => ViewModel.OpenMailWorkspaceCommand.Execute(null));
            var listDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < listDeadline)
            {
                if (await OnActorAsync(() => ViewModel.Messages.Any(m => m.Id == messageId))) break;
                await Task.Delay(20);
            }
            var listDiag = await OnActorAsync(() =>
                $"hasMessage={ViewModel.Messages.Any(m => m.Id == messageId)}, messages={ViewModel.Messages.Count}, folders={ViewModel.Folders.Count}, accounts={ViewModel.Accounts.Count}, selectedAcct='{ViewModel.SelectedAccount?.Id}', selectedFolder='{ViewModel.SelectedFolder?.Id}', loading={ViewModel.MailLoading.IsLoading}, error='{ViewModel.MailLoading.Detail}', onboarding={ViewModel.IsFirstRunOnboardingActive}, status='{ViewModel.StatusText}'");
            Assert.True(await OnActorAsync(() => ViewModel.Messages.Any(m => m.Id == messageId)),
                $"Timed out waiting for message '{messageId}'. Diagnostics: {listDiag}");
            await OnActorAsync(() => ViewModel.SelectedMessage = ViewModel.Messages.Single(m => m.Id == messageId));
            var detailDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < detailDeadline)
            {
                if (await OnActorAsync(() => ViewModel.SelectedMessageDetail.MessageId == messageId)) break;
                await Task.Delay(20);
            }
            var detailDiag = await OnActorAsync(() =>
                $"detailId='{ViewModel.SelectedMessageDetail.MessageId}', selectedId='{ViewModel.SelectedMessage?.Id}', status='{ViewModel.StatusText}'");
            Assert.True(await OnActorAsync(() => ViewModel.SelectedMessageDetail.MessageId == messageId),
                $"Timed out waiting for detail '{messageId}'. Diagnostics: {detailDiag}");
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(Actor, action);
        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(Actor, () => { action(); return true; });

        public static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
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

        public async ValueTask DisposeAsync()
        {
            try
            {
                await await ExecuteOnActorAsync(Actor, () => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await Services.DisposeAsync();
                await Actor.CloseAdmission();
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }
    }
}
