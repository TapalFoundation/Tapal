namespace Tapal.Core.Contracts;

// This observation is for a newly authorized mailbox. It does not prove continuity
// with a populated local account or authorize publication of a credential secret.
public interface IOAuthMailboxPrincipalAdmission
{
    Task<OAuthMailboxPrincipalAdmission> ObserveAsync(
        string providerId,
        string requestedMailboxAddress,
        string accessToken,
        CancellationToken cancellationToken);
}

public enum OAuthMailboxPrincipalAdmissionOutcome
{
    Observed,
    Unsupported,
    Uncertain,
    Mismatch
}

public enum OAuthMailboxPrincipalAdmissionIssue
{
    None,
    InvalidRequest,
    ProviderUnsupported,
    EndpointUnavailable,
    AuthorizationUnavailable,
    ProviderUnavailable,
    ResponseTooLarge,
    MalformedResponse,
    MissingIdentity,
    TransportFailure,
    MailboxMismatch
}

public sealed record OAuthMailboxPrincipalAdmission(
    OAuthMailboxPrincipalAdmissionOutcome Outcome,
    string ProviderId,
    string RequestedMailboxAddress,
    string? ObservedMailboxAddress,
    string? ProviderUserId,
    string? ObservedUserPrincipalName,
    OAuthMailboxPrincipalAdmissionIssue Issue);
