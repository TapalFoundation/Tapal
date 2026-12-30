using Tapal.Core.Contracts;

namespace Tapal.App.Services;

public sealed partial class AccountSetupService
{
    private Task<bool> TryDeleteLocalGraphCredentialAsync(string secretName)
    {
        // Candidate selection is serialized per account, but another account
        // can independently select this name. Until configuration publication
        // and secret deletion share durable cross-process custody, retain the
        // candidate rather than risk deleting a selected OAuth tuple.
        _ = secretName;
        return Task.FromResult(false);
    }

    private static string GraphCandidateCleanupWarning(bool removed) =>
        removed ? string.Empty : " A candidate local Microsoft credential may remain and needs cleanup review.";

    private static AccountReconnectResult GraphCandidateCleanupHold(StoredImapSmtpAccount account) =>
        new(false,
            "Microsoft sign-in stopped. The previous credential remains selected, but a candidate local credential may remain and needs cleanup review.",
            account.Health);

    private async Task<IReadOnlyList<StoredImapSmtpAccount>?> TryReadGraphConfigurationAsync()
    {
        try
        {
            return await configurationStore.ListAsync(CancellationToken.None);
        }
        catch
        {
            return null;
        }
    }

    private static bool SameGraphAccountIdentity(StoredImapSmtpAccount expected, StoredImapSmtpAccount current) =>
        current.AccountId == expected.AccountId &&
        current.ProviderProfileId == "microsoft-graph" &&
        current.EmailAddress == expected.EmailAddress &&
        current.AuthenticationKind == expected.AuthenticationKind &&
        current.CredentialUserName == expected.CredentialUserName &&
        current.AccountIncarnationId == expected.AccountIncarnationId &&
        current.MicrosoftPrincipal == expected.MicrosoftPrincipal;

    private async Task<(AccountProvisioningResult Result, bool CandidateUnselectedAndRemoved)>
        ResolveAmbiguousGraphProvisioningAsync(
        StoredImapSmtpAccount expected, string candidateName)
    {
        var accounts = await TryReadGraphConfigurationAsync();
        if (accounts is null)
            return (new AccountProvisioningResult(false, null, null,
                "Microsoft sign-in was verified, but account publication could not be read back. The local credential was retained for review."), false);

        var current = accounts.FirstOrDefault(item => item.AccountId == expected.AccountId);
        if (current is not null && current.WriterGeneration == expected.WriterGeneration &&
            current.SecretName == candidateName &&
            SameGraphAccountIdentity(expected, current))
            return (new AccountProvisioningResult(true, AccountConfigurationStore.ToAccountProfile(current), null,
                "Microsoft account publication was confirmed by readback, but initial provider sync did not run. Run sync to verify provider access."), false);

        if (accounts.Any(item => item.SecretName == candidateName))
            return (new AccountProvisioningResult(false, null, null,
                "Microsoft account publication needs review. A saved account references the candidate credential, so it was retained."), false);

        var candidateRemoved = await TryDeleteLocalGraphCredentialAsync(candidateName);
        return (new AccountProvisioningResult(false, null, null,
            "Microsoft account publication did not select the candidate credential; no account was connected." +
            GraphCandidateCleanupWarning(candidateRemoved)), candidateRemoved);
    }

    private async Task<AccountReconnectResult> ResolveAmbiguousGraphReconnectAsync(
        StoredImapSmtpAccount previous, string candidateName)
    {
        var accounts = await TryReadGraphConfigurationAsync();
        if (accounts is null)
            return new AccountReconnectResult(false,
                "Microsoft sign-in was verified, but saved credential selection could not be read back. Both local credentials were retained for review.",
                previous.Health);

        var current = accounts.FirstOrDefault(item => item.AccountId == previous.AccountId);
        if (current is not null && SameGraphAccountIdentity(previous, current) &&
            current.SecretName == candidateName)
        {
            // The connection change creates a fresh writer generation inside the
            // configuration write. A failed write does not return that generation,
            // so readback cannot bind this selection to our attempted publication.
            // Retain both secrets and require review before another reconnect.
            return new AccountReconnectResult(false,
                "The renewed Microsoft credential is selected in saved settings, but Tapal could not confirm the exact reconnect write. Both local credentials were retained. Review the saved connection before retrying.",
                current.Health);
        }

        if (accounts.Any(item => item.SecretName == candidateName))
            return new AccountReconnectResult(false,
                "Saved Microsoft credential selection needs review. A saved account references the candidate credential, so both local credentials were retained.",
                current?.Health ?? previous.Health);

        var candidateRemoved = await TryDeleteLocalGraphCredentialAsync(candidateName);
        return new AccountReconnectResult(false,
            "The renewed Microsoft credential was not selected by configuration readback." +
            (current is not null && current.SecretName == previous.SecretName &&
             SameGraphAccountIdentity(previous, current)
                ? " The previous credential remains selected."
                : " The account connection changed and needs review.") +
            GraphCandidateCleanupWarning(candidateRemoved),
            current?.Health ?? previous.Health);
    }
}
