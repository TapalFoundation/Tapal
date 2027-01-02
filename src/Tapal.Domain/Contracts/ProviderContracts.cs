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
    IReadOnlyList<string>? GrantedScopes = null,
    MicrosoftOAuthPrincipal? MicrosoftPrincipal = null,
    bool NoLocalCredentialWritten = false);

/// <summary>A tenant-qualified identity returned with a fresh Microsoft authorization code exchange.</summary>
public sealed record MicrosoftOAuthPrincipal(
    string TenantId, string UserObjectId, string Issuer, string? PairwiseSubject = null)
{
    public const string ConsumerTenantId = "9188040d-6c67-4c5b-b112-36a304b66dad";

    // An older saved principal has no subject and remains a valid local record,
    // but it cannot authorize consumer queued actions without fresh provisioning.
    public bool HasValidPairwiseSubject() => IsValidPairwiseSubject(PairwiseSubject);

    public static bool IsValidPairwiseSubject(string? subject) =>
        !string.IsNullOrEmpty(subject) && subject.Length <= 512 &&
        subject.All(character => character is >= '!' and <= '~');
}

/// <summary>The immutable Google Account subject observed through Google's OIDC UserInfo endpoint.</summary>
public sealed record GoogleOAuthPrincipal(string Issuer, string Subject)
{
    public const string CanonicalIssuer = "https://accounts.google.com";

    public bool IsValid => Issuer == CanonicalIssuer &&
        !string.IsNullOrEmpty(Subject) && Subject.Length <= 255 &&
        Subject.All(character => character is >= '!' and <= '~');
}

public interface IOAuthProviderAvailability
{
    bool IsProviderConfigured(string providerId);
}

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

    /// <summary>Deletes a candidate or superseded local secret without revoking the provider grant.</summary>
    Task DeleteLocalCredentialAsync(string credentialSecretName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Local-only OAuth credential disposal is unavailable.");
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
    DateTimeOffset CompletedAt)
{
    /// <summary>Null means this provider route has not reported content outcomes.</summary>
    public ProviderContentSyncOutcomes? ContentOutcomes { get; init; }

    /// <summary>In-memory positive checks; existing status text persists separately, without expanding account/archive wire.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ProviderReplyWatchCheckSummary? ReplyWatchChecks { get; init; }

    /// <summary>Provider summaries observed but not applied to the local store.</summary>
    public int NotAppliedMessageSummaries { get; init; }

    /// <summary>Message summaries whose provider label array was not verified, so saved labels were retained.</summary>
    public int UnverifiedMessageLabels { get; init; }

    /// <summary>Folder windows whose observed count is not a complete provider-label count.</summary>
    public int IncompleteMailboxWindows { get; init; }

    /// <summary>At least one account-scoped IMAP destination recovery intent was observed retained during this attempt. False is not proof that historical recovery completed.</summary>
    public bool HasRetainedImapDestinationScanIntent { get; init; }

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(AccountId);
        ArgumentOutOfRangeException.ThrowIfNegative(FoldersDiscovered);
        ArgumentOutOfRangeException.ThrowIfNegative(MessagesImported);
        ArgumentOutOfRangeException.ThrowIfNegative(IncompleteMailboxWindows);
        ArgumentOutOfRangeException.ThrowIfNegative(NotAppliedMessageSummaries);
        ArgumentOutOfRangeException.ThrowIfNegative(UnverifiedMessageLabels);
        if (UnverifiedMessageLabels > MessagesImported)
            throw new ArgumentException("Unverified label observations cannot exceed acknowledged message summaries.");
        ArgumentOutOfRangeException.ThrowIfNegative(BodiesDownloaded);
        ContentOutcomes?.Validate();
        ReplyWatchChecks?.Validate();
        if (ContentOutcomes is { } content && BodiesDownloaded != content.CompleteCommitted)
            throw new ArgumentException("Observed body counts must include only newly acknowledged complete content.");
    }
}

public sealed record ProviderOperationReplaySummary(
    int Processed,
    int Succeeded,
    int Failed,
    DateTimeOffset CompletedAt,
    int Conflicted = 0,
    bool HasHeldReview = false);
