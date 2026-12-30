using Tapal.App.Services;

namespace Tapal.UiTests;

public sealed class PreferenceContractTests
{
    private const PreferenceLifecycleCapability RequiredResetLifecycle =
        PreferenceLifecycleCapability.CurrentValue |
        PreferenceLifecycleCapability.Apply |
        PreferenceLifecycleCapability.Reset |
        PreferenceLifecycleCapability.Restart |
        PreferenceLifecycleCapability.Audit |
        PreferenceLifecycleCapability.RedactedSupport;

    [Fact]
    public void Resettable_catalog_has_unique_ids_and_complete_release_metadata()
    {
        var contracts = PreferenceContractCatalog.Resettable;

        Assert.Equal(15, contracts.Count);
        Assert.Contains(RightRailModulePreferenceService.Contract, contracts);
        Assert.Equal(
            contracts.Count,
            contracts.Select(contract => contract.Id).Distinct(StringComparer.Ordinal).Count());

        foreach (var contract in contracts)
        {
            var expectedScope = ReferenceEquals(contract, CleaningPreferenceService.Contract)
                ? PreferenceScope.Account
                : PreferenceScope.Device;
            Assert.Equal(expectedScope, contract.Scope);
            Assert.Equal(PreferenceSynchronization.LocalOnly, contract.Synchronization);
            Assert.Equal(PreferenceTransferPolicy.NotAvailable, contract.TransferPolicy);
            Assert.Equal(PreferenceAuditPolicy.ContentFree, contract.AuditPolicy);
            Assert.Equal(PreferencePlatformAvailability.AllDeclaredHosts, contract.Platforms);
            Assert.Equal(RequiredResetLifecycle, contract.Capabilities & RequiredResetLifecycle);
            Assert.False(string.IsNullOrWhiteSpace(contract.AuditAction));
            Assert.Equal(contract.ValueType, contract.UntypedDefaultValue.GetType());
        }
    }

    [Fact]
    public void Contracts_expose_the_same_typed_defaults_used_by_their_services()
    {
        Assert.Equal(AppearancePreferenceService.Defaults(), AppearancePreferenceService.Contract.DefaultValue);
        Assert.Equal(MailViewingPreferenceService.Defaults(), MailViewingPreferenceService.Contract.DefaultValue);
        Assert.Equal(MailReminderPreferenceService.Defaults(), MailReminderPreferenceService.Contract.DefaultValue);
        Assert.Equal(NotificationPreferenceService.Defaults(), NotificationPreferenceService.Contract.DefaultValue);
        Assert.Equal(PersistedPrivacyChoices.Defaults, OnboardingStateStore.PrivacyContract.DefaultValue);
        Assert.Equal(ShellLayoutPreferenceService.Defaults(), ShellLayoutPreferenceService.Contract.DefaultValue);
        Assert.Equal(DailyBriefPreferenceService.Defaults(), DailyBriefPreferenceService.Contract.DefaultValue);

        Assert.False(SenderPreferenceService.VacationReplyContract.DefaultValue.IsEnabled);
        Assert.True(SenderPreferenceService.VacationReplyContract.DefaultValue.DraftOnly);
        Assert.Empty(CleaningPreferenceService.Contract.DefaultValue.Preferences);
        Assert.Empty(SenderPreferenceService.SenderTrustContract.DefaultValue);
        Assert.Empty(SenderPreferenceService.SenderNotificationContract.DefaultValue);
        Assert.Empty(SenderPreferenceService.RemoteContentTrustContract.DefaultValue);
        Assert.Empty(ContactMergeResolutionStore.Contract.DefaultValue.Resolutions);
        Assert.Empty(LocalIdentityStore.Contract.DefaultValue);
    }

    [Fact]
    public void Durable_catalog_distinguishes_preferences_from_user_authored_entities()
    {
        var contracts = PreferenceContractCatalog.DurableSettingsAndEntities;

        Assert.Equal(27, contracts.Count);
        Assert.Equal(
            contracts.Count,
            contracts.Select(contract => contract.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(PreferenceContractCatalog.Resettable, contract => Assert.Contains(contract, contracts));

        Assert.Equal(PreferenceScope.Account, AccountConfigurationStore.SyncPolicyContract.Scope);
        Assert.Equal(PreferenceScope.Provider, AccountConfigurationStore.ContactFolderSelectionContract.Scope);
        Assert.Equal(PreferenceScope.Identity, AccountConfigurationStore.IdentityOverridesContract.Scope);
        Assert.Equal(PreferenceDataKind.AccountPolicy, AccountConfigurationStore.NotificationModeContract.DataKind);
        Assert.Equal(PreferenceDataKind.ProviderSelection, AccountConfigurationStore.ContactFolderSelectionContract.DataKind);
        Assert.Equal(PreferenceDataKind.IdentityConfiguration, AccountConfigurationStore.IdentityOverridesContract.DataKind);
        Assert.Equal(PreferenceDataKind.HelperAuthorization, PreferenceContractCatalog.HelperAuthorizations.DataKind);
        Assert.False(PreferenceContractCatalog.HelperAuthorizations.Capabilities.HasFlag(PreferenceLifecycleCapability.Reset));
        Assert.Contains(HelperAccessPreferenceService.Contract, contracts);
        Assert.Equal(PreferenceDataKind.HelperAuthorization, HelperAccessPreferenceService.Contract.DataKind);
        Assert.False(HelperAccessPreferenceService.Contract.DefaultValue.AllowHelpers);
        Assert.False(HelperAccessPreferenceService.Contract.Capabilities.HasFlag(PreferenceLifecycleCapability.Reset));
        Assert.DoesNotContain(HelperAccessPreferenceService.Contract, PreferenceContractCatalog.Resettable);

        var userAuthored = contracts
            .Where(contract => contract.DataKind == PreferenceDataKind.UserAuthoredCollection)
            .ToArray();
        Assert.Equal(3, userAuthored.Length);
        Assert.All(userAuthored, contract =>
        {
            Assert.Equal(PreferenceScope.Workspace, contract.Scope);
            Assert.False(contract.Capabilities.HasFlag(PreferenceLifecycleCapability.Reset));
        });
        Assert.True(MailRuleService.Contract.Capabilities.HasFlag(PreferenceLifecycleCapability.Export));
        Assert.False(SavedSearchStore.Contract.Capabilities.HasFlag(PreferenceLifecycleCapability.Export));
        Assert.False(ComposerTemplateService.Contract.Capabilities.HasFlag(PreferenceLifecycleCapability.Export));
    }

    [Fact]
    public void Contract_commit_and_storage_modes_match_current_behavior()
    {
        Assert.Equal(PreferenceCommitMode.Immediate, AppearancePreferenceService.Contract.CommitMode);
        Assert.Equal(PreferenceCommitMode.Immediate, MailViewingPreferenceService.Contract.CommitMode);
        Assert.Equal(PreferenceCommitMode.ExplicitApply, MailReminderPreferenceService.Contract.CommitMode);
        Assert.Equal(PreferenceCommitMode.PreviewThenApply, NotificationPreferenceService.Contract.CommitMode);
        Assert.Equal(PreferenceCommitMode.Immediate, OnboardingStateStore.PrivacyContract.CommitMode);
        Assert.Equal(PreferenceCommitMode.ExplicitApply, SenderPreferenceService.VacationReplyContract.CommitMode);
        Assert.Equal(PreferenceCommitMode.Immediate, ShellLayoutPreferenceService.Contract.CommitMode);
        Assert.Equal(PreferenceCommitMode.ExplicitApply, DailyBriefPreferenceService.Contract.CommitMode);
        Assert.Equal(PreferenceCommitMode.ExplicitApply, SenderPreferenceService.SenderTrustContract.CommitMode);

        Assert.Equal(PreferencePersistenceKind.OwnerOnlyLocal, AppearancePreferenceService.Contract.Persistence);
        Assert.Equal(PreferencePersistenceKind.OwnerOnlyLocal, NotificationPreferenceService.Contract.Persistence);
        Assert.Equal(PreferencePersistenceKind.OwnerOnlyLocal, ShellLayoutPreferenceService.Contract.Persistence);
        Assert.Equal(PreferencePersistenceKind.EncryptedLocal, DailyBriefPreferenceService.Contract.Persistence);
        Assert.Equal(PreferencePersistenceKind.EncryptedLocal, SenderPreferenceService.RemoteContentTrustContract.Persistence);
        Assert.Equal(PreferencePersistenceKind.EncryptedLocal, MailReminderPreferenceService.Contract.Persistence);
        Assert.Equal(PreferencePersistenceKind.EncryptedLocal, SenderPreferenceService.VacationReplyContract.Persistence);

        Assert.True(NotificationPreferenceService.Contract.Capabilities.HasFlag(PreferenceLifecycleCapability.Cancel));
        Assert.False(AppearancePreferenceService.Contract.Capabilities.HasFlag(PreferenceLifecycleCapability.Cancel));
    }

    [Fact]
    public void Contract_rejects_missing_identity_or_platform_availability()
    {
        Assert.Throws<ArgumentException>(() => new PreferenceContract<string>(
            string.Empty,
            "default",
            PreferenceScope.Device,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.OwnerOnlyLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.Reset,
            "Reset"));

        Assert.Throws<ArgumentOutOfRangeException>(() => new PreferenceContract<string>(
            "test",
            "default",
            PreferenceScope.Device,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.OwnerOnlyLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.None,
            PreferenceLifecycleCapability.Reset,
            "Reset"));
    }
}
