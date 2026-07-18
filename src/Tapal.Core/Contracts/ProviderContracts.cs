using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public sealed record ProviderCapabilities(
    bool SupportsThreading,
    bool SupportsLabels,
    bool SupportsServerSearch,
    bool SupportsIdle,
    bool SupportsDrafts,
    bool SupportsHtmlCompose,
    bool SupportsAttachments,
    bool SupportsCalendarInvites,
    bool SupportsContacts,
    bool SupportsPermanentDelete);

public sealed record ProviderDescriptor(
    string Id,
    string DisplayName,
    MailProviderKind Kind,
    ProviderCapabilities Capabilities,
    string Status);

public interface IMailProvider
{
    ProviderDescriptor Descriptor { get; }

    Task<IReadOnlyList<MailAccount>> DiscoverAccountsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<MailFolder>> DiscoverFoldersAsync(
        MailAccount account,
        CancellationToken cancellationToken);
}

public interface IProviderRegistry
{
    IReadOnlyList<ProviderDescriptor> Providers { get; }
}

public interface IProviderDiscoveryService
{
    ProviderDiscoveryResult Resolve(string emailAddressOrDomain);

    IReadOnlyList<ProviderDiscoveryResult> SupportedProviders { get; }
}

public sealed record OAuthAuthorizationRequest(
    string ProviderId,
    string EmailAddress,
    IReadOnlyList<string> Scopes,
    string CredentialSecretName,
    TimeSpan? Timeout = null);

public sealed record OAuthAuthorizationResult(
    bool Succeeded,
    string? AccessTokenSecretName,
    string? RefreshTokenSecretName,
    DateTimeOffset? ExpiresAt,
    string? ErrorMessage,
    IReadOnlyList<string>? GrantedScopes = null);

public interface IOAuthAuthorizationService
{
    Task<OAuthAuthorizationResult> AuthorizeAsync(
        OAuthAuthorizationRequest request,
        CancellationToken cancellationToken);
}

public interface IOAuthAccessTokenProvider
{
    Task<string> GetAccessTokenAsync(
        string providerId,
        string credentialSecretName,
        CancellationToken cancellationToken);

    Task<string> RefreshRejectedAccessTokenAsync(
        string providerId,
        string credentialSecretName,
        string rejectedAccessToken,
        CancellationToken cancellationToken) =>
        GetAccessTokenAsync(providerId, credentialSecretName, cancellationToken);
}

public sealed record OAuthCredentialRevocationResult(
    bool Succeeded,
    bool RemoteRevocationSupported,
    bool RemoteRevocationCompleted,
    string Message);

public interface IOAuthCredentialRevocationService
{
    Task<OAuthCredentialRevocationResult> RevokeAsync(
        string providerId,
        string credentialSecretName,
        CancellationToken cancellationToken);
}

public sealed record AccountProvisioningRequest(
    string DisplayName,
    string EmailAddress,
    ProviderDiscoveryResult Discovery,
    string CredentialUserName,
    string Secret,
    SyncPolicy SyncPolicy);

public sealed record AccountProvisioningResult(
    bool Succeeded,
    AccountProfile? Account,
    ProviderSyncSummary? InitialSync,
    string Message);

public interface IAccountProvisioningService
{
    Task<AccountProvisioningResult> ProvisionAsync(
        AccountProvisioningRequest request,
        CancellationToken cancellationToken);
}

public interface IBackgroundSyncCoordinator
{
    IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; }

    Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken);

    Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken);
}

public sealed record ProviderSyncSummary(
    string AccountId,
    int FoldersDiscovered,
    int MessagesImported,
    int BodiesDownloaded,
    DateTimeOffset CompletedAt);

public sealed record ProviderOperationReplaySummary(
    int Processed,
    int Succeeded,
    int Failed,
    DateTimeOffset CompletedAt,
    int Conflicted = 0);
