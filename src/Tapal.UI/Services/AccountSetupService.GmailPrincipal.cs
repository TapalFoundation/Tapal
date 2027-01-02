using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

public sealed partial class AccountSetupService
{
    private async Task<AccountReconnectResult> ReconnectGmailOAuthCoreAsync(
        ProviderAccountWriterLease owner, StoredImapSmtpAccount account,
        ProviderDiscoveryResult discovery, CancellationToken cancellationToken, bool requestVacationPermission = false,
        Func<bool>? optionalPurposeCurrent = null)
    {
        if (AccountConfigurationStore.IsConnectionVerificationHeld(account) ||
            account.AccountIncarnationId is null || account.GooglePrincipal?.IsValid != true ||
            oauthAccessTokenProvider is null || oauthPrincipalAdmission is null ||
            oauthCredentialRevocationService is null || localMailStore is null)
            return new AccountReconnectResult(false,
                "This Gmail account has no verified stable Google subject or remains under restore hold. Its existing credential was retained for explicit recovery.",
                account.Health);
        var local = (await localMailStore.ListAccountsAsync(cancellationToken))
            .FirstOrDefault(item => item.Id == account.AccountId);
        if (requestVacationPermission && optionalPurposeCurrent?.Invoke() != true)
            return new AccountReconnectResult(false, "The Gmail permission review changed. No provider sign-in was started.", account.Health);
        if (local?.ProviderKind != MailProviderKind.Gmail ||
            local.AccountIncarnationId != account.AccountIncarnationId ||
            local.PrimaryAddress != account.EmailAddress)
            return new AccountReconnectResult(false,
                "The local Gmail account identity does not match this connection. No credential was changed.",
                account.Health);

        account = await configurationStore.RotateWriterGenerationAsync(account.AccountId, owner, cancellationToken)
            ?? throw new InvalidOperationException("The Gmail account was removed before reconnect.");
        if (requestVacationPermission && optionalPurposeCurrent?.Invoke() != true)
            return new AccountReconnectResult(false,
                "The local connection version was renewed, but the permission review changed. No Google sign-in was started. Check the account before reviewing again.", account.Health);
        var candidateName = $"mail.account.{account.AccountId}.oauth.candidate.{Guid.NewGuid():N}";
        var scopes = discovery.OAuthScopes.Concat(["openid", "email", "https://www.googleapis.com/auth/contacts", "https://www.googleapis.com/auth/calendar.events.readonly"])
            .Concat(requestVacationPermission ? new[] { GmailVacationReplyPolicy.SettingsScope } : Array.Empty<string>())
            .Distinct(StringComparer.Ordinal).ToArray();
        OAuthAuthorizationResult authorization;
        try
        {
            authorization = await oauthAuthorizationService!.AuthorizeAsync(
                new OAuthAuthorizationRequest("gmail", account.EmailAddress, scopes, candidateName),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!await TryDeleteLocalGmailCredentialAsync(candidateName))
                return CandidateCleanupHold(account);
            throw;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Authorization can fail after only part of the candidate tuple was saved.
            // Its custody is unproven, so retain it and give stable recovery guidance.
            return CandidateCleanupHold(account);
        }
        if (!authorization.Succeeded)
        {
            if (authorization.NoLocalCredentialWritten)
            {
                return new AccountReconnectResult(false,
                    authorization.ErrorMessage ?? "Secure Gmail sign-in did not complete. The previous credential remains selected.",
                    account.Health);
            }

            var candidateRemoved = await TryDeleteLocalGmailCredentialAsync(candidateName);
            return new AccountReconnectResult(false,
                (authorization.ErrorMessage ?? "Secure Gmail sign-in did not complete. The previous credential remains selected.") +
                (candidateRemoved ? string.Empty : " A candidate local credential may remain and needs cleanup review."),
                account.Health);
        }
        try
        {
            var token = await oauthAccessTokenProvider.GetAccessTokenAsync(
                "gmail", candidateName, cancellationToken);
            var observed = await oauthPrincipalAdmission.ObserveAsync(
                "gmail", account.EmailAddress, token, cancellationToken);
            var principal = account.GooglePrincipal ?? throw new InvalidOperationException(
                "The newly selected Google principal differs from this account.");
            if (observed.Outcome != OAuthMailboxPrincipalAdmissionOutcome.Observed ||
                observed.Issue != OAuthMailboxPrincipalAdmissionIssue.None ||
                !string.Equals(observed.ProviderUserId, principal.Subject, StringComparison.Ordinal) ||
                !string.Equals(observed.ObservedMailboxAddress, account.EmailAddress, StringComparison.Ordinal))
                throw new InvalidOperationException("The newly selected Google principal differs from this account.");
            if (requestVacationPermission)
            {
                var exact = oauthAccessTokenProvider is IOAuthAccessTokenScopeObserver scopeObserver
                    ? await scopeObserver.ObserveAccessTokenScopesAsync("gmail", candidateName, token, cancellationToken)
                    : OAuthAccessTokenScopeObservation.Unknown;
                if (!exact.IsProviderReportedForExactToken || !exact.ReportedScopes.Contains(
                        GmailVacationReplyPolicy.SettingsScope, StringComparer.Ordinal))
                    return new AccountReconnectResult(false,
                        "Google did not confirm basic-settings permission for this candidate token. The previous credential remains selected; the candidate is retained for cleanup review.", account.Health);
            }
        }
        catch (OperationCanceledException)
        {
            if (!await TryDeleteLocalGmailCredentialAsync(candidateName))
                return CandidateCleanupHold(account);
            throw;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var candidateRemoved = await TryDeleteLocalGmailCredentialAsync(candidateName);
            return new AccountReconnectResult(false,
                "Gmail sign-in selected a different or unverified Google subject. The previous credential remains selected." +
                (candidateRemoved ? string.Empty : " A candidate local credential may remain and needs cleanup review."),
                account.Health);
        }

        StoredImapSmtpAccount saved;
        try
        {
            saved = await UpdateExistingAccountAsync(owner, account,
                current => SyncHealthTimeline.WithHealthEvent(
                    current with { SecretName = candidateName },
                    HealthForCurrentPolicy(current, new SyncHealth(SyncHealthState.Ready,
                        current.Health?.LastSuccessfulSync, DateTimeOffset.UtcNow,
                        "Run sync to verify the renewed Gmail connection.", null)),
                    "Stable-subject Gmail sign-in renewed.", DateTimeOffset.UtcNow),
                cancellationToken);
        }
        catch
        {
            // A failed encrypted configuration write can have completed. The selected
            // secret must be read back before either credential is discarded.
            return new AccountReconnectResult(false,
                "Gmail sign-in was verified, but the saved credential selection needs review. Both local credentials were retained.",
                account.Health);
        }
        // The previous credential may still be selected by another configured
        // account. Retain it until shared, cross-process retirement can prove
        // that no account can select it during or after local deletion.
        return new AccountReconnectResult(true,
            requestVacationPermission
                ? "Google confirmed basic-settings permission for the same stable Google subject. Check Gmail and make a separate settings review. The previous local credential was retained for cleanup review."
                : "Gmail sign-in was renewed for the same stable Google subject. Run sync to verify provider access. The previous local credential was retained for cleanup review.",
            saved.Health, CredentialUpdated: true);
    }

    private Task<bool> TryDeleteLocalGmailCredentialAsync(string secretName)
    {
        // A candidate name can be selected by another configured account while
        // this account holds only its own writer. A configuration snapshot cannot
        // authorize deletion after its lock is released, and a partial three-part
        // secret deletion cannot be rolled back. Keep the candidate for review
        // until shared durable custody can prove and retain its retirement.
        _ = secretName;
        return Task.FromResult(false);
    }

    private static AccountReconnectResult CandidateCleanupHold(StoredImapSmtpAccount account) =>
        new(false,
            "Gmail sign-in stopped. The previous credential remains selected, but a candidate local credential may remain and needs cleanup review.",
            account.Health);
}
