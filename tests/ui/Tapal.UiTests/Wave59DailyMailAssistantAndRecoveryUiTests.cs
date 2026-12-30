// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.AI.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave59DailyMailAssistantAndRecoveryUiTests
{
    [Fact]
    public void AppCompositionRoot_registers_Firecrawl_AssistantBackbone_Recovery_and_DailyMail_services()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tapal-w59-ui-di-");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(tempRoot.FullName);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            using var provider = AppCompositionRoot.Build(tempRoot.FullName, platformServices: platform);

            var sanitizer = provider.GetRequiredService<TapalMailFirecrawlSanitizerService>();
            var firecrawl = provider.GetRequiredService<IFirecrawlEngine>();
            var unified = provider.GetRequiredService<TapalUnifiedAiClient>();
            var assistant = provider.GetRequiredService<TapalAssistantCapabilityBackboneService>();
            var recovery = provider.GetRequiredService<TapalUnfinishedWorkAndRecoveryCustodyService>();
            var daily = provider.GetRequiredService<TapalDailyMailAndCoreCustodyService>();

            Assert.Same(sanitizer.Engine, firecrawl);
            Assert.Same(firecrawl, unified.FirecrawlEngine);
            Assert.NotNull(assistant);
            Assert.NotNull(recovery);
            Assert.NotNull(daily);
            Assert.False(new AvaTextTransformConnector().Descriptor.IsEnabled);
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
                Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    [Fact]
    public void AssistantCapabilityBackbone_enforces_consent_shell_binding_Cleaning_order_and_Ava_retirement()
    {
        var assistant = new TapalAssistantCapabilityBackboneService();

        Assert.True(assistant.CanonicalAdaptiveShellBinding.UsesCanonicalAdaptiveShell);
        Assert.True(assistant.CanonicalAdaptiveShellBinding.SingleAssistantTreeRetained);
        Assert.True(assistant.RegisteredCapabilities.Count >= 6);

        Assert.False(assistant.TryRegisterCapability(
            new("mail.send.autonomous", AssistantModuleDomain.Mail, AssistantCapabilityKind.Apply, "SendService", false, false, true),
            out var autoRefusal));
        Assert.Equal("autonomous_dangerous_mutation_forbidden", autoRefusal);

        Assert.False(assistant.TryEvaluateInvocation("mail.draft.reply", userReviewConfirmed: false, aiEnabled: true, out var reviewErr));
        Assert.Equal("explicit_review_confirmation_required", reviewErr);
        Assert.True(assistant.TryEvaluateInvocation("mail.read.summary", userReviewConfirmed: false, aiEnabled: false, out _));

        // OS-local unavailable must NEVER fall back silently to remote private gateway without opt-in.
        var noFallback = assistant.EvaluateGatewayConsentRoute(
            new(ExplicitUserOptIn: false, AllowSilentFallbackFromLocal: true, "PrivateGateway", "acct-1", ["subject"], 0),
            osLocalAvailable: false);
        Assert.False(noFallback.Admitted);
        Assert.Equal("os_local_unavailable_no_silent_gateway_fallback", noFallback.RefusalCode);

        var cleaningPre = assistant.EvaluateCleaningEnrichment(false, "", true, true, "Promotions");
        Assert.False(cleaningPre.OptionalAiEnrichmentApplied);
        var cleaningOk = assistant.EvaluateCleaningEnrichment(true, "Newsletters", true, true, "Weekly Newsletters");
        Assert.True(cleaningOk.OptionalAiEnrichmentApplied);

        var meta = assistant.CreateMetadataDescriptor("apple-intelligence", true, "on-device-npu", null);
        Assert.True(meta.IsModelIdentityUnknown);
        Assert.Equal("0.2", meta.NegotiatedProtocolVersion);

        assistant.RegisterNativeSession("sess-1");
        Assert.True(assistant.TryEnterNativeCallback("sess-1"));
        Assert.False(assistant.TryRetireForeignNativeOwner("sess-1", out var hold));
        Assert.Equal("active_native_callbacks_in_flight", hold);
        assistant.ExitNativeCallback();
        Assert.True(assistant.TryRetireForeignNativeOwner("sess-1", out _));
        Assert.Equal(0, assistant.ActiveNativeSessionCount);
    }

    [Fact]
    public async Task AllMail_visibility_cohort_StatusText_actor_RightRail_and_L3022_source_assertion_pass()
    {
        var daily = new TapalDailyMailAndCoreCustodyService();

        var staged = daily.CreateStagedAllMailVisibility(
            includeSent: true,
            includeDrafts: false,
            includeSpam: false,
            includeTrash: false,
            activePageIndex: 3,
            policyCohortToken: "cohort-2026-12",
            preservedSelectedIds: ["msg-10", "msg-11"]);
        var updated = daily.ApplyAllMailVisibilityPreservingCohort(staged, true, true, false, false);
        Assert.Equal(3, updated.ActivePageIndex);
        Assert.Equal("cohort-2026-12", updated.PolicyCohortToken);
        Assert.Equal(["msg-10", "msg-11"], updated.PreservedSelectedMessageIds);
        var reset = daily.ResetAllMailVisibilityToDefaults(updated);
        Assert.False(reset.IncludeSent);
        Assert.Equal(["msg-10", "msg-11"], reset.PreservedSelectedMessageIds);

        var actor = new StatusPresentationHeadlessActor(pendingCapacity: 8);
        try
        {
            var token = await daily.PublishStatusOnHeadlessActorAsync(actor, "Synced 42 items");
            Assert.True(token >= 1);
            Assert.Equal("Synced 42 items", daily.CurrentStatusText);

            actor.StopNormalAdmission();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                daily.PublishStatusOnHeadlessActorAsync(actor, "Rejected after stop"));
        }
        finally
        {
            await actor.CloseAdmission();
            await actor.Completion;
        }

        var visibleRail = daily.GetRightRailOrderedVisibleModuleIds(RightRailModulePreferenceService.Defaults());
        Assert.Contains("mail", visibleRail);
        Assert.Contains("settings", visibleRail);

        // Verify L3022 rail-open source check references partial MainWindowViewModel.RightRailCustomization.cs.
        var appRoot = RepositoryRoot();
        var vmTests = File.ReadAllText(Path.Combine(appRoot, "tests", "ui", "Tapal.UiTests", "MainWindowViewModelTests.cs"));
        Assert.Contains("MainWindowViewModel.RightRailCustomization.cs", vmTests, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }
}
