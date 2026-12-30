// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Localization;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UiTests;

public sealed class Wave28AutoCcBccAndCrossSurfaceEndTests
{
    [Fact]
    public async Task AutoCcBcc_and_Subject_Importance_localization_and_cache_stability_preserve_contracts()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w28-ccbcc-{Guid.NewGuid():N}");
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

            // L2678 Refinement A & B: valid empty/defaults, over-bound & invalid address rejection, immutable Body/Subject stability.
            Assert.True(MailRecipientInput.AreValidDefaults(string.Empty, string.Empty));
            Assert.True(MailRecipientInput.AreValidDefaults("cc@example.org", "bcc@example.org"));
            var overBound = string.Join(",", Enumerable.Range(0, 1200).Select(i => $"u{i}@example.org"));
            Assert.False(MailRecipientInput.AreValidDefaults(overBound, string.Empty));
            Assert.False(MailRecipientInput.AreValidDefaults("not-an-address@@example.org", string.Empty));

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.Equal(MailSearchQuery.MaximumSubjectCharacters, vm.SearchSubjectMaximumLength);
                vm.Composer.Subject = "Quarterly Plan";
                vm.Composer.Body = "Unchanged recipient cache body edit";
                Assert.Equal(string.Empty, vm.ComposerRecipientDefaultsPreviewCc);
                Assert.Equal(string.Empty, vm.ComposerRecipientDefaultsPreviewBcc);
                return true;
            });

            // L2706: Locale transitions (en, en-Latn explicit LTR, ar-Arab explicit RTL, fr fallback) preserve direction & keys.
            var en = TapalLocalizationResources.Create("en", AppearancePreferenceReadState.Current);
            var enLatn = TapalLocalizationResources.Create("en-Latn", AppearancePreferenceReadState.Current);
            var ar = TapalLocalizationResources.Create("ar-Arab", AppearancePreferenceReadState.Current);
            var frFallback = TapalLocalizationResources.Create("fr", AppearancePreferenceReadState.Current);

            Assert.Equal(LocaleTextDirection.Unspecified, en.ScriptDirection.Direction);
            Assert.False(en.IsRightToLeft);
            Assert.Equal(LocaleTextDirection.LeftToRight, enLatn.ScriptDirection.Direction);
            Assert.Equal(LocaleTextDirection.RightToLeft, ar.ScriptDirection.Direction);
            Assert.True(ar.IsRightToLeft);
            Assert.False(string.IsNullOrWhiteSpace(en["mail.search.importance.high"].Text));
            Assert.False(string.IsNullOrWhiteSpace(frFallback["mail.search.importance.high"].Text));
            Assert.DoesNotContain("{0}", en["mail.shell.compose.name"].Text, StringComparison.Ordinal);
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

    [Theory]
    [InlineData(390.0, TapalShellWidthTier.PhoneCompact, true, true)]
    [InlineData(768.0, TapalShellWidthTier.TabletSplit, false, false)]
    [InlineData(1280.0, TapalShellWidthTier.DesktopWide, false, false)]
    public void Cross_surface_adaptive_layout_matrix_covers_phone_tablet_and_desktop_end_gates(
        double widthDip,
        TapalShellWidthTier expectedTier,
        bool expectedZeroCollapsedRail,
        bool expectedPhoneMenu)
    {
        var budgetService = new TapalShellAdaptiveBudgetService();
        var plan = budgetService.ComputeLayoutBudget(
            windowWidthDip: widthDip,
            totalEligibleDestinations: 9,
            isRailCollapsed: false,
            useLabelledRail: !expectedPhoneMenu);

        Assert.Equal(expectedTier, plan.WidthTier);
        Assert.Equal(expectedZeroCollapsedRail, plan.IsZeroWidthCollapsedRail);
        Assert.Equal(expectedPhoneMenu, plan.UsesPhoneAppMenu);
        Assert.True(plan.VisiblePrimaryDestinationCount > 0);
        Assert.True(plan.OverflowDestinationCount > 0);

        // Validates continuity across L1486, L2801, L2816, L2836, L2841, L2858, L2888 posture rows.
        var multiDevice = new TapalMultiDeviceSurfaceCoordinator();
        var candidate = new ContinuityTransportRouteCandidate("cross-surface", "issuer-w28", 1, $"dev-{expectedTier}", "acct-1", true);
        Assert.Equal(ContinuityTransportRoutePhase.RouteCandidateRegistered, multiDevice.RegisterTransportRoute(candidate).Phase);
        var locked = multiDevice.TryAcceptTransportRoute("cross-surface", "issuer-w28", 1,
            new ContinuityRecipientIdentity($"dev-{expectedTier}", "acct-1", true, true), isDeviceUnlocked: false);
        Assert.Equal(ContinuityTransportRoutePhase.AcceptedByAuthenticatedRecipient, locked.Phase);
        Assert.False(locked.CanRevealPrivateProjection);
        Assert.Equal(ContinuityTransportRoutePhase.Retired, multiDevice.RetireTransportRoute("cross-surface").Phase);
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
