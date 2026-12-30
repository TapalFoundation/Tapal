// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Presentation;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;

namespace Tapal.UiTests;

public sealed class Wave40CustomizationAndRailTests
{
    [Fact]
    public async Task Wave40_Customization_5Scopes_Search_ShortcutRemap_ReturnOrigin_and_OrderedRailAccessibility_work()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w40-scratch", $"tapal-w40-custom-{Guid.NewGuid():N}");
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

            // 1. All 5 CanonicalPreferenceScope badges exposed cleanly
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.Equal(5, vm.CanonicalPreferenceScopes.Count);
                var scopes = vm.CanonicalPreferenceScopes.Select(s => s.Scope).ToHashSet();
                Assert.Contains(CanonicalPreferenceScope.DeviceLocal, scopes);
                Assert.Contains(CanonicalPreferenceScope.AccountScoped, scopes);
                Assert.Contains(CanonicalPreferenceScope.SendingIdentityScoped, scopes);
                Assert.Contains(CanonicalPreferenceScope.ProviderCapabilityScoped, scopes);
                Assert.Contains(CanonicalPreferenceScope.SessionTransient, scopes);

                // Default SettingsSearchResults shows all sections with badges & descriptions
                Assert.True(vm.SettingsSearchResults.Count >= 6);
                vm.SettingsSearchQuery = "shortcut";
                Assert.Contains(vm.SettingsSearchResults, m => m.SectionId == "shortcuts" && m.Scope == CanonicalPreferenceScope.DeviceLocal);
                vm.ClearSettingsSearchCommand.Execute(null);
                Assert.Equal(string.Empty, vm.SettingsSearchQuery);
                return true;
            });

            // 2. Return-from-Settings origin capture + restore
            await ExecuteOnActorAsync(actor, () =>
            {
                vm.OpenCleaningCompanionCommand.Execute(null);
                Assert.True(vm.IsCleanSection);
                Assert.False(vm.CanReturnFromSettings);

                vm.ShowSettingsSectionCommand.Execute("general");
                Assert.True(vm.IsSettingsSection);
                Assert.True(vm.CanReturnFromSettings);
                Assert.Contains("Cleanup", vm.SettingsSearchReturnSummary, StringComparison.Ordinal);

                var notifMatch = vm.SettingsSearchResults.First(m => m.SectionId == "notifications");
                notifMatch.OpenCommand.Execute(notifMatch);
                Assert.True(vm.IsSettingsSection);

                vm.ReturnFromSettingsCommand.Execute(null);
                Assert.True(vm.IsCleanSection);
                return true;
            });

            // 3. Shortcut profiles, safe remap preview/apply, conflict & destructive review-bypass refusal, and reset
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.True(vm.ShortcutBindings.Count >= 8);
                vm.SelectAppleMailShortcutsCommand.Execute(null);
                Assert.Equal(ShortcutProfileKind.AppleMail, vm.ActiveShortcutProfile);
                Assert.Equal("Cmd+N", vm.ShortcutBindings.First(b => b.ActionId == "mail.compose").ActiveGesture);

                // Conflict refusal against mail.reply ("Cmd+R")
                var composeItem = vm.ShortcutBindings.First(b => b.ActionId == "mail.compose");
                vm.SelectShortcutForRemapCommand.Execute(composeItem);
                vm.ProposedShortcutGesture = "Cmd+R";
                vm.PreviewShortcutRemapCommand.Execute(null);
                Assert.False(vm.CanApplyShortcutRemap);
                Assert.False(vm.ApplyShortcutRemapCommand.CanExecute(null));
                Assert.Contains("Conflicts", vm.ShortcutRemapFeedback, StringComparison.Ordinal);

                // Sensitive / review-gated command refusal
                var sendItem = vm.ShortcutBindings.First(b => b.ActionId == "mail.send");
                Assert.False(sendItem.CanSelectForRemap);
                vm.SelectedShortcutActionId = sendItem.ActionId;
                vm.ProposedShortcutGesture = "F9";
                vm.PreviewShortcutRemapCommand.Execute(null);
                Assert.False(vm.CanApplyShortcutRemap);
                Assert.Contains("cannot be remapped", vm.ShortcutRemapFeedback, StringComparison.Ordinal);

                // Valid non-destructive remap preview + apply + reset
                vm.SelectShortcutForRemapCommand.Execute(composeItem);
                vm.ProposedShortcutGesture = "Ctrl+Alt+N";
                vm.PreviewShortcutRemapCommand.Execute(null);
                Assert.True(vm.CanApplyShortcutRemap);
                vm.ApplyShortcutRemapCommand.Execute(null);
                Assert.Equal("Ctrl+Alt+N", vm.ShortcutBindings.First(b => b.ActionId == "mail.compose").ActiveGesture);

                vm.ResetShortcutProfileCommand.Execute(null);
                Assert.Equal(ShortcutProfileKind.TapalDefault, vm.ActiveShortcutProfile);
                Assert.Equal("Ctrl+N", vm.ShortcutBindings.First(b => b.ActionId == "mail.compose").ActiveGesture);
                return true;
            });

            // 4. L2949: Ordered native accessible rail descriptors & mask honor live customization
            await ExecuteOnActorAsync(actor, () =>
            {
                var before = vm.GetOrderedAccessibleRightRailDescriptors().Select(d => d.Id).ToArray();
                Assert.Contains("journal", before);
                Assert.Contains("mail", before);
                return true;
            });

            await await ExecuteOnActorAsync(actor, () => vm.SetRightRailModuleHiddenAsync("journal", true, CancellationToken.None));
            await await ExecuteOnActorAsync(actor, () => vm.MoveRightRailModuleAsync("files", -1, CancellationToken.None));

            await ExecuteOnActorAsync(actor, () =>
            {
                var after = vm.GetOrderedAccessibleRightRailDescriptors().Select(d => d.Id).ToArray();
                Assert.DoesNotContain("journal", after);
                Assert.Contains("mail", after);
                Assert.Equal(0, vm.RightRailAccessibilityItemMask & (1 << 13)); // journal bit cleared
                Assert.NotEqual(0, vm.RightRailAccessibilityItemMask & (1 << 0)); // mail core kept
                return true;
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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
