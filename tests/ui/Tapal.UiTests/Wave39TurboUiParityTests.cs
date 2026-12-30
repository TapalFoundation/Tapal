// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;

namespace Tapal.UiTests;

public sealed class Wave39TurboUiParityTests
{
    [Fact]
    public async Task Wave39_Sovereign_QuickActions_NewSender_Customization_ReadFeedback_and_PeerChatReadiness_work_end_to_end()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w39-ui-{Guid.NewGuid():N}");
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

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());

            // B1: Sovereign Open-Source Modes (TAPAL-SOVEREIGN-OPEN-SOURCE-MODES-1)
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.True(vm.IsLocalOnlyHostingMode);
                Assert.False(vm.IsPersonalServerHostingMode);

                // Must fail closed without HTTPS origin + confirmation
                vm.SelectPersonalServerHostingModeCommand.Execute(null);
                Assert.True(vm.IsLocalOnlyHostingMode);
                Assert.Contains("https://", vm.SovereignHostingModeStatus, StringComparison.Ordinal);

                // Validated HTTPS + explicit confirmation transitions cleanly, and returns to LocalOnly
                vm.SovereignHostingTargetEndpoint = "https://mail-node.example.org";
                vm.IsSovereignModeSwitchConfirmed = true;
                vm.SelectPersonalServerHostingModeCommand.Execute(null);
                Assert.True(vm.IsPersonalServerHostingMode);

                vm.SelectLocalOnlyHostingModeCommand.Execute(null);
                Assert.True(vm.IsLocalOnlyHostingMode);
                return true;
            });

            // B2: Local Quick Action Macro Builder (DESIGN-TAPAL-QUICK-ACTIONS)
            await ExecuteOnActorAsync(actor, () =>
            {
                vm.QuickActionNameInput = "Triage Archive";
                vm.CreateSafeQuickActionMacroCommand.Execute(null);
                Assert.Single(vm.QuickActionMacros);
                Assert.True(vm.HasSelectedQuickActionMacro);
                Assert.Contains("Archive", vm.QuickActionPreviewText, StringComparison.Ordinal);
                return true;
            });

            await vm.DryRunSelectedQuickActionCommand.ExecuteAsync(null);
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.NotNull(vm.LastQuickActionExecutionResult);
                Assert.True(vm.LastQuickActionExecutionResult!.WasDryRun);
                Assert.True(vm.LastQuickActionExecutionResult.BlockedForReview);
                return true;
            });

            // Must fail closed before approval
            await vm.ExecuteReviewedQuickActionCommand.ExecuteAsync(null);
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.NotNull(vm.LastQuickActionExecutionResult);
                Assert.True(vm.LastQuickActionExecutionResult!.BlockedForReview);
                Assert.False(vm.LastQuickActionExecutionResult.Executed);

                vm.AcknowledgeSelectedQuickActionReviewCommand.Execute(null);
                Assert.True(vm.SelectedQuickActionMacro!.HasReviewedSensitiveConsequences);
                return true;
            });

            // After approval with no selected message, executes selection guard cleanly without mutating
            await vm.ExecuteReviewedQuickActionCommand.ExecuteAsync(null);
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.NotNull(vm.LastQuickActionExecutionResult);
                Assert.False(vm.LastQuickActionExecutionResult!.BlockedForReview);
                Assert.False(vm.LastQuickActionExecutionResult.WasDryRun);
                Assert.Single(vm.LastQuickActionExecutionResult.StepReceipts);
                Assert.Contains("Select at least one message", vm.LastQuickActionExecutionResult.StepReceipts[0].Detail, StringComparison.Ordinal);
                return true;
            });

            // B3: New Sender Screening & Consequence Preview (DESIGN-TAPAL-NEW-SENDER)
            await ExecuteOnActorAsync(actor, () =>
            {
                vm.NewSenderAddressInput = "newsletter@example.org";
                vm.PreviewBlockNewSenderCommand.Execute(null);
                Assert.True(vm.HasPendingNewSenderPreview);
                Assert.Contains("newsletter@example.org", vm.PendingNewSenderPreviewSummary, StringComparison.Ordinal);

                vm.ApplyPendingNewSenderDecisionCommand.Execute(null);
                Assert.Single(vm.FilteredManagedNewSenders);

                vm.SelectedManagedNewSender = vm.FilteredManagedNewSenders[0];
                vm.RecoverSelectedManagedNewSenderCommand.Execute(null);
                Assert.Empty(vm.FilteredManagedNewSenders);
                return true;
            });

            // B4: Shortcut Profiles & Post-Action Auto-Advance (DESIGN-TAPAL-CUSTOMIZATION)
            await ExecuteOnActorAsync(actor, () =>
            {
                vm.SelectAppleMailShortcutsCommand.Execute(null);
                Assert.Equal(ShortcutProfileKind.AppleMail, vm.ActiveShortcutProfile);
                vm.ResetShortcutProfileCommand.Execute(null);
                Assert.Equal(ShortcutProfileKind.TapalDefault, vm.ActiveShortcutProfile);

                vm.ChooseAutoAdvanceNextOlderCommand.Execute(null);
                Assert.Equal(AutoAdvanceBehavior.NextOlder, vm.AutoAdvancePreference.DefaultBehavior);
                vm.ResetAutoAdvanceChoiceCommand.Execute(null);
                Assert.Equal(AutoAdvanceBehavior.StayOnList, vm.AutoAdvancePreference.DefaultBehavior);
                return true;
            });

            // B5: QueryReadFeedbackBanner Visibility Transitions (TAP-05 / TAP-19)
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.False(vm.IsMailQueryFeedbackBannerVisible);
                Assert.False(vm.IsFilesQueryFeedbackBannerVisible);

                vm.BeginMailQueryRead(hasActiveFilter: false);
                Assert.True(vm.IsMailQueryFeedbackBannerVisible);
                vm.CompleteMailQueryRead(QueryReadCoverageKind.Complete, acceptedRowCount: 5, hasActiveFilter: false);
                Assert.False(vm.IsMailQueryFeedbackBannerVisible);

                vm.FailFilesQueryRead("Offline partial files read");
                Assert.True(vm.IsFilesQueryFeedbackBannerVisible);
                vm.CancelFilesQueryRead(canRetryRead: true);
                Assert.True(vm.IsFilesQueryFeedbackBannerVisible);
                vm.CompleteFilesQueryRead(QueryReadCoverageKind.Complete, acceptedRowCount: 2);
                Assert.False(vm.IsFilesQueryFeedbackBannerVisible);
                return true;
            });

            // B6: PeerChat E2EE Trust, Key Backup & Calls Prejoin Fail-Closed Readiness
            await ExecuteOnActorAsync(actor, () =>
            {
                vm.EvaluatePeerChatPrejoinReadinessCommand.Execute(null);
                Assert.Contains("fail-closed", vm.PeerChatE2eeTrustSummary, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Key backup held", vm.PeerChatKeyBackupStatus, StringComparison.Ordinal);
                Assert.Contains("CallsUnavailable", vm.PeerChatCallsReadinessSummary, StringComparison.Ordinal);
                Assert.Contains("ScreenShareEnabled=False", vm.PeerChatScreenShareGuardSummary, StringComparison.Ordinal);
                return true;
            });
        }
        finally
        {
            await actor.CloseAdmission();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void Axaml_views_and_website_routes_expose_all_Wave39_parity_controls()
    {
        var reposRoot = FindRepositoriesRoot();
        var mainWindowPath = Path.Combine(reposRoot, "App", "src", "Tapal.UI", "Views", "MainWindow.axaml");
        var peerChatPath = Path.Combine(reposRoot, "App", "src", "Tapal.UI", "Features", "Chat", "PeerChatWorkspaceView.axaml");

        var mainWindow = File.ReadAllText(mainWindowPath);
        var peerChat = File.ReadAllText(peerChatPath);

        foreach (var marker in new[]
        {
            "x:Name=\"MailQueryReadFeedbackBanner\"",
            "x:Name=\"FilesQueryReadFeedbackBanner\"",
            "x:Name=\"ShortcutProfileSettingsCard\"",
            "x:Name=\"AutoAdvanceSettingsCard\"",
            "x:Name=\"QuickActionsMacroBuilderCard\"",
            "x:Name=\"NewSenderScreeningCard\"",
            "x:Name=\"SovereignHostingModeCard\""
        })
        {
            Assert.Contains(marker, mainWindow, StringComparison.Ordinal);
        }

        Assert.Contains("x:Name=\"PeerChatReadinessExpander\"", peerChat, StringComparison.Ordinal);
        Assert.Contains("EvaluatePeerChatPrejoinReadinessCommand", peerChat, StringComparison.Ordinal);

        var websiteRoot = Path.Combine(reposRoot, "Website");
        if (Directory.Exists(websiteRoot))
        {
            foreach (var relRoute in new[]
            {
                "src/app/(marketing)/page.tsx",
                "src/app/(marketing)/features/page.tsx",
                "src/app/(marketing)/download/page.tsx",
                "src/app/(marketing)/free-and-open-source/page.tsx",
                "src/app/(marketing)/help/get-started/page.tsx",
                "src/app/(legal)/privacy/page.tsx",
                "src/app/(legal)/terms/page.tsx",
                "src/app/(legal)/legal/page.tsx"
            })
            {
                Assert.True(File.Exists(Path.Combine(websiteRoot, relRoute)), $"Missing Website route {relRoute}");
            }
        }
    }

    private static string FindRepositoriesRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var appUi = Path.Combine(current.FullName, "App", "src", "Tapal.UI");
            if (Directory.Exists(appUi))
            {
                return current.FullName;
            }

            if (File.Exists(Path.Combine(current.FullName, "Tapal.slnx"))
                || File.Exists(Path.Combine(current.FullName, "Tapal.sln")))
            {
                return current.Parent!.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal Repositories root.");
    }

    private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = host.TrySubmitNormal(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
        {
            throw new InvalidOperationException($"Headless actor refused turn: {submission.Admission}");
        }

        Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt.Settlement);
        return await tcs.Task;
    }
}
