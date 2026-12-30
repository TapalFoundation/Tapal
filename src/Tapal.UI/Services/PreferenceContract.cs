using Tapal.Mcp;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

public enum PreferenceScope
{
    Device,
    Workspace,
    Account,
    Identity,
    Provider
}

public enum PreferenceCommitMode
{
    Immediate,
    ExplicitApply,
    PreviewThenApply
}

public enum PreferencePersistenceKind
{
    OwnerOnlyLocal,
    EncryptedLocal,
    SqlCipher,
    Provider
}

public enum PreferenceSynchronization
{
    LocalOnly,
    ProviderSynchronized
}

public enum PreferenceTransferPolicy
{
    NotAvailable,
    EncryptedDeviceTransfer,
    ProviderManaged
}

public enum PreferenceAuditPolicy
{
    ContentFree,
    Redacted,
    None
}

public enum PreferenceDataKind
{
    Preference,
    AccountPolicy,
    ProviderSelection,
    IdentityConfiguration,
    UserAuthoredCollection,
    HelperAuthorization
}

[Flags]
public enum PreferencePlatformAvailability
{
    None = 0,
    Windows = 1 << 0,
    MacOs = 1 << 1,
    IPhone = 1 << 2,
    IPad = 1 << 3,
    AndroidPhone = 1 << 4,
    AndroidTablet = 1 << 5,
    Linux = 1 << 6,
    // Shared-contract source availability, not a production release promise.
    AllDeclaredHosts = Windows | MacOs | IPhone | IPad | AndroidPhone | AndroidTablet | Linux
}

[Flags]
public enum PreferenceLifecycleCapability
{
    None = 0,
    CurrentValue = 1 << 0,
    Preview = 1 << 1,
    Apply = 1 << 2,
    Cancel = 1 << 3,
    Reset = 1 << 4,
    Restart = 1 << 5,
    Audit = 1 << 6,
    RedactedSupport = 1 << 7,
    Export = 1 << 8
}

public interface IPreferenceContract
{
    string Id { get; }

    Type ValueType { get; }

    object UntypedDefaultValue { get; }

    PreferenceScope Scope { get; }

    PreferenceCommitMode CommitMode { get; }

    PreferencePersistenceKind Persistence { get; }

    PreferenceSynchronization Synchronization { get; }

    PreferenceTransferPolicy TransferPolicy { get; }

    PreferenceOriginalRestorePolicy OriginalRestorePolicy { get; }

    PreferenceAuditPolicy AuditPolicy { get; }

    PreferencePlatformAvailability Platforms { get; }

    PreferenceLifecycleCapability Capabilities { get; }

    string AuditAction { get; }

    PreferenceDataKind DataKind { get; }
}

public sealed class PreferenceContract<T> : IPreferenceContract
    where T : notnull
{
    public PreferenceContract(
        string id,
        T defaultValue,
        PreferenceScope scope,
        PreferenceCommitMode commitMode,
        PreferencePersistenceKind persistence,
        PreferenceSynchronization synchronization,
        PreferenceTransferPolicy transferPolicy,
        PreferenceAuditPolicy auditPolicy,
        PreferencePlatformAvailability platforms,
        PreferenceLifecycleCapability capabilities,
        string auditAction,
        PreferenceDataKind dataKind = PreferenceDataKind.Preference,
        PreferenceOriginalRestorePolicy originalRestorePolicy = PreferenceOriginalRestorePolicy.Unavailable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(defaultValue);
        ArgumentException.ThrowIfNullOrWhiteSpace(auditAction);
        if (platforms == PreferencePlatformAvailability.None)
        {
            throw new ArgumentOutOfRangeException(nameof(platforms));
        }

        Id = id.Trim();
        DefaultValue = defaultValue;
        Scope = scope;
        CommitMode = commitMode;
        Persistence = persistence;
        Synchronization = synchronization;
        TransferPolicy = transferPolicy;
        AuditPolicy = auditPolicy;
        Platforms = platforms;
        Capabilities = capabilities;
        AuditAction = auditAction.Trim();
        DataKind = dataKind;
        OriginalRestorePolicy = originalRestorePolicy;
    }

    public string Id { get; }

    public T DefaultValue { get; }

    public Type ValueType => typeof(T);

    public object UntypedDefaultValue => DefaultValue;

    public PreferenceScope Scope { get; }

    public PreferenceCommitMode CommitMode { get; }

    public PreferencePersistenceKind Persistence { get; }

    public PreferenceSynchronization Synchronization { get; }

    public PreferenceTransferPolicy TransferPolicy { get; }

    public PreferenceOriginalRestorePolicy OriginalRestorePolicy { get; }

    public PreferenceAuditPolicy AuditPolicy { get; }

    public PreferencePlatformAvailability Platforms { get; }

    public PreferenceLifecycleCapability Capabilities { get; }

    public string AuditAction { get; }

    public PreferenceDataKind DataKind { get; }
}

public static class PreferenceContractCatalog
{
    public static PreferenceContract<AgentClient[]> HelperAuthorizations { get; } =
        new(
            "helper-authorizations",
            [],
            PreferenceScope.Workspace,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.Redacted,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Helper authorization changed",
            PreferenceDataKind.HelperAuthorization);

    public static IReadOnlyList<IPreferenceContract> Resettable { get; } =
    [
        AppearancePreferenceService.Contract,
        MailViewingPreferenceService.Contract,
        MailReminderPreferenceService.Contract,
        UndoSendWindowPreferenceService.Contract,
        NotificationPreferenceService.Contract,
        OnboardingStateStore.PrivacyContract,
        SenderPreferenceService.VacationReplyContract,
        CleaningPreferenceService.Contract,
        ShellLayoutPreferenceService.Contract,
        RightRailModulePreferenceService.Contract,
        DailyBriefPreferenceService.Contract,
        ContactMergeResolutionStore.Contract,
        SenderPreferenceService.SenderTrustContract,
        SenderPreferenceService.SenderNotificationContract,
        SenderPreferenceService.RemoteContentTrustContract
    ];

    public static IReadOnlyList<IPreferenceContract> DurableSettingsAndEntities { get; } =
    [
        .. Resettable,
        AccountConfigurationStore.SyncPolicyContract,
        AccountConfigurationStore.NotificationModeContract,
        AccountConfigurationStore.FocusNotificationModeContract,
        AccountConfigurationStore.SoundOverrideContract,
        AccountConfigurationStore.ContactFolderSelectionContract,
        AccountConfigurationStore.IdentityOverridesContract,
        MailRuleService.Contract,
        SavedSearchStore.Contract,
        ComposerTemplateService.Contract,
        LocalIdentityStore.Contract,
        HelperAuthorizations,
        HelperAccessPreferenceService.Contract
    ];
}
