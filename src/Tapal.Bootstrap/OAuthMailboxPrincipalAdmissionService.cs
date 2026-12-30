using Tapal.Core.Contracts;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.App.Composition;

// The fresh Graph OAuth path uses this bounded /me observation before selecting
// a candidate credential. It cannot establish continuity for legacy accounts.
public sealed class OAuthMailboxPrincipalAdmissionService : IOAuthMailboxPrincipalAdmission
{
    private readonly IGmailApiClient gmailClient;
    private readonly IGraphMailClient graphClient;

    public OAuthMailboxPrincipalAdmissionService(
        IGmailApiClient gmailClient,
        IGraphMailClient graphClient)
    {
        this.gmailClient = gmailClient;
        this.graphClient = graphClient;
    }

    public async Task<OAuthMailboxPrincipalAdmission> ObserveAsync(
        string providerId,
        string requestedMailboxAddress,
        string accessToken,
        CancellationToken cancellationToken)
    {
        // Do not fold local-part case, Gmail dots/plus tags, or Graph UPN into mail.
        // A rejected alias can be recovered explicitly; a false match can bind the
        // wrong browser principal to a local account.
        if (!IsBoundedMailboxAddress(requestedMailboxAddress) ||
            string.IsNullOrWhiteSpace(accessToken))
        {
            return Unresolved(providerId, requestedMailboxAddress,
                OAuthMailboxPrincipalAdmissionOutcome.Uncertain,
                OAuthMailboxPrincipalAdmissionIssue.InvalidRequest);
        }

        // This public composition service also accepts a caller-supplied bearer.
        // Do not let injected observers bypass the mobile host hold.
        if (HostOAuthInteractiveCapability.IsMobileUnavailable &&
            (providerId == "gmail" || providerId == "microsoft-graph"))
            HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
        return providerId switch
        {
            "gmail" when gmailClient is IGmailMailboxIdentityObservationClient gmailObserver &&
                         gmailClient is IGmailGoogleSubjectObservationClient googleObserver =>
                await ObserveGmailAsync(providerId, requestedMailboxAddress, accessToken,
                    gmailObserver, googleObserver, cancellationToken),
            "microsoft-graph" when graphClient is IGraphMailboxIdentityObservationClient graphObserver =>
                AdmitGraph(providerId, requestedMailboxAddress,
                    await graphObserver.ObserveCurrentMailboxIdentityAsync(accessToken, cancellationToken)),
            _ => Unresolved(providerId, requestedMailboxAddress,
                OAuthMailboxPrincipalAdmissionOutcome.Unsupported,
                OAuthMailboxPrincipalAdmissionIssue.ProviderUnsupported)
        };
    }

    private static async Task<OAuthMailboxPrincipalAdmission> ObserveGmailAsync(
        string providerId, string requested, string accessToken,
        IGmailMailboxIdentityObservationClient mailboxObserver,
        IGmailGoogleSubjectObservationClient subjectObserver,
        CancellationToken cancellationToken)
    {
        var mailbox = await mailboxObserver.ObserveCurrentMailboxIdentityAsync(accessToken, cancellationToken);
        if (mailbox.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            mailbox.Issue != GmailMailboxIdentityObservationIssue.None ||
            !string.Equals(mailbox.EmailAddress, requested, StringComparison.Ordinal))
            return AdmitGmail(providerId, requested, mailbox, null);
        var subject = await subjectObserver.ObserveGoogleSubjectAsync(accessToken, cancellationToken);
        return AdmitGmail(providerId, requested, mailbox, subject);
    }

    private static OAuthMailboxPrincipalAdmission AdmitGmail(
        string providerId,
        string requested,
        GmailMailboxIdentityObservation observation,
        GmailGoogleSubjectObservation? subject)
    {
        if (observation.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            observation.Issue != GmailMailboxIdentityObservationIssue.None)
        {
            return Unresolved(providerId, requested,
                observation.Outcome == GmailMailboxIdentityObservationOutcome.Unsupported
                    ? OAuthMailboxPrincipalAdmissionOutcome.Unsupported
                    : OAuthMailboxPrincipalAdmissionOutcome.Uncertain,
                MapGmailIssue(observation.Issue));
        }

        if (subject is null) return AdmitObserved(providerId, requested, observation.EmailAddress, null, null);
        if (subject.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            subject.Issue != GmailMailboxIdentityObservationIssue.None)
            return Unresolved(providerId, requested, OAuthMailboxPrincipalAdmissionOutcome.Uncertain,
                MapGmailIssue(subject.Issue));
        if (!new Tapal.Core.Contracts.GoogleOAuthPrincipal(
                Tapal.Core.Contracts.GoogleOAuthPrincipal.CanonicalIssuer, subject.Subject ?? string.Empty).IsValid)
            return Unresolved(providerId, requested, OAuthMailboxPrincipalAdmissionOutcome.Uncertain,
                OAuthMailboxPrincipalAdmissionIssue.MissingIdentity);
        return AdmitObserved(providerId, requested, observation.EmailAddress, subject.Subject, null);
    }

    private static OAuthMailboxPrincipalAdmission AdmitGraph(
        string providerId,
        string requested,
        GraphMailboxIdentityObservation observation)
    {
        if (observation.Outcome != GraphMailboxIdentityObservationOutcome.Observed ||
            observation.Issue != GraphMailboxIdentityObservationIssue.None)
        {
            return Unresolved(providerId, requested,
                observation.Outcome == GraphMailboxIdentityObservationOutcome.Unsupported
                    ? OAuthMailboxPrincipalAdmissionOutcome.Unsupported
                    : OAuthMailboxPrincipalAdmissionOutcome.Uncertain,
                MapGraphIssue(observation.Issue));
        }

        // Graph mail is the mailbox address. Its UPN can differ and never repairs
        // a missing mail value. The id lacks issuer/tenant binding at this boundary.
        if (!IsBoundedOpaqueId(observation.ProviderUserId) ||
            (observation.UserPrincipalName is not null &&
             !IsBoundedPrincipalName(observation.UserPrincipalName)))
        {
            return Unresolved(providerId, requested,
                OAuthMailboxPrincipalAdmissionOutcome.Uncertain,
                OAuthMailboxPrincipalAdmissionIssue.MissingIdentity);
        }

        return AdmitObserved(providerId, requested, observation.Mail,
            observation.ProviderUserId, observation.UserPrincipalName);
    }

    private static OAuthMailboxPrincipalAdmission AdmitObserved(
        string providerId,
        string requested,
        string? observed,
        string? providerUserId,
        string? userPrincipalName)
    {
        if (!IsBoundedMailboxAddress(observed))
        {
            return Unresolved(providerId, requested,
                OAuthMailboxPrincipalAdmissionOutcome.Uncertain,
                OAuthMailboxPrincipalAdmissionIssue.MissingIdentity);
        }

        var matches = string.Equals(requested, observed, StringComparison.Ordinal);
        return new OAuthMailboxPrincipalAdmission(
            matches
                ? OAuthMailboxPrincipalAdmissionOutcome.Observed
                : OAuthMailboxPrincipalAdmissionOutcome.Mismatch,
            providerId,
            requested,
            observed,
            providerUserId,
            userPrincipalName,
            matches
                ? OAuthMailboxPrincipalAdmissionIssue.None
                : OAuthMailboxPrincipalAdmissionIssue.MailboxMismatch);
    }

    private static OAuthMailboxPrincipalAdmission Unresolved(
        string providerId,
        string requested,
        OAuthMailboxPrincipalAdmissionOutcome outcome,
        OAuthMailboxPrincipalAdmissionIssue issue) =>
        new(outcome, providerId, requested, null, null, null, issue);

    private static OAuthMailboxPrincipalAdmissionIssue MapGmailIssue(GmailMailboxIdentityObservationIssue issue) =>
        issue switch
        {
            GmailMailboxIdentityObservationIssue.EndpointUnavailable => OAuthMailboxPrincipalAdmissionIssue.EndpointUnavailable,
            GmailMailboxIdentityObservationIssue.AuthorizationUnavailable => OAuthMailboxPrincipalAdmissionIssue.AuthorizationUnavailable,
            GmailMailboxIdentityObservationIssue.ProviderUnavailable => OAuthMailboxPrincipalAdmissionIssue.ProviderUnavailable,
            GmailMailboxIdentityObservationIssue.ResponseTooLarge => OAuthMailboxPrincipalAdmissionIssue.ResponseTooLarge,
            GmailMailboxIdentityObservationIssue.MalformedResponse => OAuthMailboxPrincipalAdmissionIssue.MalformedResponse,
            GmailMailboxIdentityObservationIssue.MissingIdentity => OAuthMailboxPrincipalAdmissionIssue.MissingIdentity,
            GmailMailboxIdentityObservationIssue.TransportFailure => OAuthMailboxPrincipalAdmissionIssue.TransportFailure,
            _ => OAuthMailboxPrincipalAdmissionIssue.MissingIdentity
        };

    private static OAuthMailboxPrincipalAdmissionIssue MapGraphIssue(GraphMailboxIdentityObservationIssue issue) =>
        issue switch
        {
            GraphMailboxIdentityObservationIssue.EndpointUnavailable => OAuthMailboxPrincipalAdmissionIssue.EndpointUnavailable,
            GraphMailboxIdentityObservationIssue.AuthorizationUnavailable => OAuthMailboxPrincipalAdmissionIssue.AuthorizationUnavailable,
            GraphMailboxIdentityObservationIssue.ProviderUnavailable => OAuthMailboxPrincipalAdmissionIssue.ProviderUnavailable,
            GraphMailboxIdentityObservationIssue.ResponseTooLarge => OAuthMailboxPrincipalAdmissionIssue.ResponseTooLarge,
            GraphMailboxIdentityObservationIssue.MalformedResponse => OAuthMailboxPrincipalAdmissionIssue.MalformedResponse,
            GraphMailboxIdentityObservationIssue.MissingIdentity => OAuthMailboxPrincipalAdmissionIssue.MissingIdentity,
            GraphMailboxIdentityObservationIssue.TransportFailure => OAuthMailboxPrincipalAdmissionIssue.TransportFailure,
            _ => OAuthMailboxPrincipalAdmissionIssue.MissingIdentity
        };

    private static bool IsBoundedMailboxAddress(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 320)
        {
            return false;
        }

        var at = value.IndexOf('@');
        return at > 0 && at == value.LastIndexOf('@') && at < value.Length - 1 &&
               !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);
    }

    private static bool IsBoundedOpaqueId(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 256 &&
        !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);

    private static bool IsBoundedPrincipalName(string value) =>
        value.Length > 0 && value.Length <= 320 &&
        !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);
}
