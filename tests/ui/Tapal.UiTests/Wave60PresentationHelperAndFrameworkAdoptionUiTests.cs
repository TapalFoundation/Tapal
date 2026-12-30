// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.UiTests;

public sealed class Wave60PresentationHelperAndFrameworkAdoptionUiTests
{
    [Fact]
    public void Presentation_teardown_helper_caps_sound_custody_right_rail_and_sameId_recovery_hold()
    {
        var svc = new TapalPresentationAndHelperCustodyService();

        var staleScope = svc.BindOperationPresentationScope("op-1", "LocalImport", initialEpoch: 5, observedEpochAfterCallback: 6, isEmlTypedImport: true, "Imported 10");
        Assert.False(staleScope.CallbackRechecked);
        Assert.Equal("Held stale presentation callback", staleScope.StatusText);

        var okScope = svc.BindOperationPresentationScope("op-1", "LocalImport", initialEpoch: 6, observedEpochAfterCallback: 6, isEmlTypedImport: true, "Imported 10");
        Assert.True(okScope.CallbackRechecked);
        Assert.Equal("Imported 10", okScope.StatusText);

        var stage3 = svc.EvaluateStage3AccessibilityAndTeardown(true, true, true, true, PresentationGateMode.ActiveLeaseEnforced, true);
        Assert.Equal("stage3_stageB_active_lease_verified", stage3.StatusCode);

        // Windows CredRead enforces strict 2560-byte cap; macOS Keychain admits up to 16 KiB.
        var winTooBig = svc.EvaluateHelperBackendMaterialization(HelperStorageBackendPlatform.WindowsCredentialManager, 3000, supportsTransaction: false, manualEntryDiscoveryReady: true);
        Assert.False(winTooBig.Admitted);
        var macOk = svc.EvaluateHelperBackendMaterialization(HelperStorageBackendPlatform.MacOsKeychain, 2048, supportsTransaction: false, manualEntryDiscoveryReady: true);
        Assert.True(macOk.Admitted);
        Assert.True(macOk.TruthfulFallbackDeclared);

        var secretBuf = "bearer-secret-payload"u8.ToArray();
        var cleanMcp = svc.EvaluateMcpInviteAndHelperRollbackSanitation(true, true, secretBuf, clearSecretsNow: true);
        Assert.True(cleanMcp.Admitted);
        Assert.All(secretBuf, static b => Assert.Equal((byte)0, b));

        Assert.False(svc.EvaluateNotificationSoundCustomization("chime.wav", isCustomImportedOnMacOs: true, macOsImportSandboxedCopyVerified: false, isAndroidRestoreOverride: false).Admitted);
        Assert.True(svc.EvaluateNotificationSoundCustomization("tapal-soft", false, false, true, androidOverrideRecoveredSafely: true).Admitted);

        var jlink = svc.LinkJournalEntryToTypedSource("j-1", "Mail", "msg-99", "acct-1");
        Assert.True(jlink.PreservesLocalOnlyPrivacy);

        var ordered = svc.OrderRightRailModulesAndResettablePrefs(
        [
            new(10, "calendar", "Calendar", true, false, false),
            new(2, "tasks", "Tasks", true, false, false)
        ]);
        Assert.Equal(new[] { "tasks", "calendar" }, ordered.Select(static x => x.ModuleKey));

        var conflict = svc.ResolveSameIdRecoveryNonDestructively("draft-1", "v1-A"u8, "v2-B"u8, closedEditorNativePublicationCapable: true);
        Assert.True(conflict.PreservedRecoveryABytes);
        Assert.True(conflict.PreservedRawDraftBBytes);
        Assert.Equal("preserve_both_A_and_B_for_non_destructive_user_choice", conflict.ResolutionStrategy);
    }

    [Fact]
    public void FrameworkWave30_sovereign_modes_i18n_RTL_and_FormRecoverySavedHistory_adopt_cleanly()
    {
        var svc = new TapalFrameworkWave30AdoptionService();

        var baseline = svc.EvaluateFreeOpenSourceClientBaseline();
        Assert.True(baseline.IsValid);
        Assert.Contains("tapal.core.mail", baseline.VerifiedCoreComponentIds);

        Assert.Equal(TapalCapabilityTier.DeferredQuarantined, svc.ClassifyCapabilityOwnership("apple-mail-mcp", requiresPrivateServer: false, isLegacyQuarantined: false));
        Assert.Equal(TapalCapabilityTier.FreeOpenSourceClient, svc.ClassifyCapabilityOwnership("direct-imap", requiresPrivateServer: false, isLegacyQuarantined: false));

        var toServer = svc.EvaluateSovereignModeTransition(SovereignHostingMode.LocalOnly, SovereignHostingMode.PersonalServer, userConfirmed: true, endpointValidated: true);
        Assert.True(toServer.IsAllowed);
        Assert.Equal(SovereignHostingMode.PersonalServer, toServer.ResultingMode);

        var outageRefusal = svc.EvaluateSovereignModeTransition(SovereignHostingMode.LocalOnly, SovereignHostingMode.PersonalServer, userConfirmed: true, endpointValidated: true, providerOutageActive: true);
        Assert.False(outageRefusal.IsAllowed);
        Assert.True(outageRefusal.PreservesLocalCoreWorkflows);

        var sampleDate = new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);
        var arProj = svc.ResolveTapalLocalizationProjection("ar", 3, sampleDate);
        Assert.Equal(LocaleTextDirection.RightToLeft, arProj.Direction);
        Assert.Equal("البريد الوارد", arProj.ResolvedTitle);
        Assert.False(arProj.IsFallbackUsed);

        var mlProj = svc.ResolveTapalLocalizationProjection("ml", 1, sampleDate);
        Assert.Equal(LocaleTextDirection.LeftToRight, mlProj.Direction);
        Assert.Equal("ഇൻബോക്സ്", mlProj.ResolvedTitle);

        Assert.Equal("ml", svc.PersistAndRestoreLanguagePreference("ml"));
        Assert.Equal("ml", svc.ReadPersistedLanguagePreference());

        var tokenParity = svc.EvaluatePresentationPreferencesAndDesignTokenParity(
            new SystemPresentationPreferencesSnapshot(ReducedMotion: true, ReducedTransparency: true, HighContrast: false),
            auditedThemeBrushCount: 128,
            fourTagLabelsOutsideScreenBounds: true,
            legacyDiagnosticsRedacted: true);
        Assert.True(tokenParity.Valid);

        var largeBatch = svc.AdvanceLargeFocusBatchBeyond50kLimit(125_000, concurrentSyncDeltaRows: 400, freezeReviewedBatchMembership: true);
        Assert.Equal(3, largeBatch.PageCount);
        Assert.True(largeBatch.PreservedStableBatchMembership);
    }

    [Fact]
    public void AppCompositionRoot_resolves_all_Wave60_domain_and_adoption_singletons()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tapal-w60-di-");
        try
        {
            using var provider = AppCompositionRoot.Build(tempRoot.FullName);
            Assert.NotNull(provider.GetRequiredService<AccountRegistryAndCredentialCustodyService>());
            Assert.NotNull(provider.GetRequiredService<MailProviderPimAndQueueCustodyService>());
            Assert.NotNull(provider.GetRequiredService<SubscriptionsImapAndProfileP3CustodyService>());
            Assert.NotNull(provider.GetRequiredService<TapalPresentationAndHelperCustodyService>());
            Assert.NotNull(provider.GetRequiredService<TapalFrameworkWave30AdoptionService>());
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
                Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }
}
