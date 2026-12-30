using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

// An authenticated connection observes only this configured sign-in attempt.
// It cannot identify the historical mailbox stored under a local account ID.
public interface IImapAuthenticationObservationGateway
{
    Task<ImapAuthenticationObservation> ObserveConfiguredAuthenticationAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken);
}

public enum ImapAuthenticationObservationOutcome
{
    Authenticated,
    Unsupported,
    Uncertain
}

public enum ImapAuthenticationObservationIssue
{
    None,
    MissingEndpoint,
    InvalidSettings,
    MissingCredential,
    InsecureTransport,
    AuthenticationUnavailable,
    TransportFailure,
    TimedOut
}

// Endpoint and login are the supplied configuration, not a server-attested
// principal. In particular, OAuth authorization may select another mailbox.
public sealed record ImapAuthenticationObservation(
    ImapAuthenticationObservationOutcome Outcome,
    ImapAuthenticationObservationIssue Issue,
    string? ConfiguredAccountId,
    MailServerEndpoint? ConfiguredEndpoint,
    string? SubmittedLogin);
