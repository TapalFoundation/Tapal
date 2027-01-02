using System.Reflection;

namespace Tapal.Core.Domain;

public enum AccountSetupFlow
{
    OAuth,
    AppPassword,
    ManualPassword,
    Pop3Import
}

public enum ProviderDiscoverySource
{
    BuiltInProfile,
    NativeOAuthProvider,
    ThunderbirdAutoconfig,
    WellKnownAutoconfig,
    MxGuess,
    Manual
}

public enum SyncHealthState
{
    NotConfigured,
    Ready,
    Syncing,
    Connected,
    Offline,
    AuthExpired,
    RateLimited,
    ServerRejected,
    NeedsAppPassword,
    ManualActionRequired,
    Faulted,
    Paused
}

public sealed record IncomingServerConfig(
    string Host,
    int Port,
    string Security,
    string Protocol,
    string? ProviderPathPrefix = null);

public sealed record OutgoingServerConfig(
    string Host,
    int Port,
    string Security,
    bool RequiresAuthentication);

public sealed record ProviderCredentialRef(
    MailAuthenticationKind Kind,
    string UserName,
    string SecretName,
    IReadOnlyList<string> Scopes,
    DateTimeOffset? ExpiresAt);

// UsePushWhenAvailable is retained for serialized-profile compatibility. The
// current background runtime polls; no provider activates push or IMAP IDLE.
public sealed record SyncPolicy(
    bool IsEnabled,
    int HeaderBatchSize,
    int BodyDownloadLimitPerFolder,
    bool DownloadBodies,
    bool DownloadAttachments,
    bool UsePushWhenAvailable,
    TimeSpan PollInterval);

public sealed record SyncHealth(
    SyncHealthState State,
    DateTimeOffset? LastSuccessfulSync,
    DateTimeOffset? LastAttemptAt,
    string? UserAction,
    string? LastError,
    DateTimeOffset? NextRetryAt = null,
    string? RetryStatus = null,
    int ConsecutiveFailureCount = 0)
{
    /// <summary>Attempt progress, not a publication receipt or current-content proof.</summary>
    public Tapal.Core.Contracts.ProviderSyncSummary? ProviderSyncProgress { get; init; }
}

public sealed record SyncHealthTimelineEntry(
    DateTimeOffset OccurredAt,
    SyncHealthState State,
    string Summary,
    string? UserAction,
    DateTimeOffset? NextRetryAt,
    string? RetryStatus);

public sealed record AccountProfile(
    string AccountId,
    string DisplayName,
    string EmailAddress,
    MailProviderKind ProviderKind,
    AccountSetupFlow SetupFlow,
    IncomingServerConfig? Incoming,
    OutgoingServerConfig? Outgoing,
    IReadOnlyList<MailIdentity> Identities,
    IReadOnlyList<string> Aliases,
    ProviderCredentialRef Credential,
    SyncPolicy SyncPolicy,
    SyncHealth Health);

public sealed record ProviderDiscoveryResult(
    string Id,
    string DisplayName,
    MailProviderKind PreferredProviderKind,
    AccountSetupFlow SetupFlow,
    ProviderDiscoverySource Source,
    IncomingServerConfig? Incoming,
    OutgoingServerConfig? Outgoing,
    IReadOnlyList<MailAuthenticationKind> SupportedAuthentication,
    IReadOnlyList<string> OAuthScopes,
    bool RequiresManualServerEntry,
    string UserAction,
    string Notes);

public static class ProductionDefaults
{
    // Keep these public defaults for source and binary compatibility. Runtime
    // diagnostics and protocol identity use the loaded build metadata below.
    public const string ProductVersion = "0.5.9";
    public const string ProductInformationalVersion = ProductVersion + "-alpha";

    private static readonly Assembly ProductAssembly = typeof(ProductionDefaults).Assembly;

    public static string CurrentProductVersion { get; } = ReadCurrentProductVersion();

    public static string CurrentProductInformationalVersion { get; } =
        ProductAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            is { Length: > 0 } label ? label : CurrentProductVersion;

    private static string ReadCurrentProductVersion()
    {
        var fileVersion = ProductAssembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        return Version.TryParse(fileVersion, out var version) && version.Build >= 0
            ? version.ToString(3)
            : "unavailable";
    }

    public static SyncPolicy DefaultSyncPolicy { get; } =
        new(
            IsEnabled: true,
            HeaderBatchSize: 500,
            BodyDownloadLimitPerFolder: 250,
            DownloadBodies: true,
            DownloadAttachments: false,
            UsePushWhenAvailable: false,
            PollInterval: TimeSpan.FromMinutes(5));

    public static SyncHealth NotConfiguredHealth { get; } =
        new(
            SyncHealthState.NotConfigured,
            LastSuccessfulSync: null,
            LastAttemptAt: null,
            UserAction: "Add an account to start syncing real mail.",
            LastError: null);
}
