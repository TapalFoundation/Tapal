// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
namespace Tapal.App.Services;

public sealed partial class AccountSetupService
{
    internal Task<AccountReconnectResult> AuthorizeNativeVacationObservedAsync(string accountId,
        CancellationToken cancellationToken, StoredImapSmtpAccount expectedAccount, AccountSetupActionSettlement original,
        Func<bool> stillCurrent, NativeVacationPermissionPurpose purpose)
    {
        var capability = GetInteractiveOAuthCapability();
        if (!capability.IsAvailable)
        {
            original.RefusedBeforeLease = true;
            return ReconnectInteractiveOAuthUnavailableAsync(cancellationToken, capability.UnavailableMessage);
        }
        return WithAccountLifecycleLeaseAsync(accountId, owner => ReconnectOAuthCoreAsync(owner, accountId,
            expectedAccount, cancellationToken, vacationPurpose: purpose, optionalPurposeCurrent: stillCurrent), cancellationToken, original);
    }
    internal Task<NativeVacationAccountResult> ReadNativeVacationObservedAsync(string accountId,
        string expectedIncarnation, MailProviderKind provider, Func<bool> stillCurrent,
        AccountSetupActionSettlement original, CancellationToken cancellationToken) =>
        WithAccountLifecycleLeaseAsync(accountId, _ => RunNativeVacationAsync(accountId, expectedIncarnation, provider,
            stillCurrent, null, null, cancellationToken), cancellationToken, original);
    internal Task<NativeVacationAccountResult> ChangeNativeVacationObservedAsync(NativeVacationObservation reviewed,
        NativeVacationChange change, Func<bool> stillCurrent, AccountSetupActionSettlement original, CancellationToken cancellationToken) =>
        WithAccountLifecycleLeaseAsync(reviewed.Account.AccountId, _ => RunNativeVacationAsync(reviewed.Account.AccountId,
            reviewed.Account.AccountIncarnationId!, change.Provider, stillCurrent, reviewed, change, cancellationToken), cancellationToken, original);

    private async Task<NativeVacationAccountResult> RunNativeVacationAsync(string accountId, string expectedIncarnation,
        MailProviderKind provider, Func<bool> stillCurrent, NativeVacationObservation? reviewed,
        NativeVacationChange? change, CancellationToken cancellationToken)
    {
        var writeEntered = false; NativeVacationSettings? returned = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!stillCurrent()) return Held("account-changed", "The account or input changed. Check its settings again before reviewing.");
            var capability = GetInteractiveOAuthCapability();
            if (!capability.IsAvailable) return Held("host-unavailable", capability.UnavailableMessage);
            var gmail = provider == MailProviderKind.Gmail;
            var graph = provider == MailProviderKind.MicrosoftGraph;
            var providerId = gmail ? "gmail" : "microsoft-graph";
            if ((!gmail && !graph) || gmail && gmailVacationReplyClient is null || graph && graphAutomaticReplyClient is null ||
                oauthAccessTokenProvider is null || oauthPrincipalAdmission is null || localMailStore is null)
                return Held("build-unavailable", "Automatic-reply settings are unavailable for this provider or build. Your local draft remains available.");
            var account = (await configurationStore.ListAsync(cancellationToken)).SingleOrDefault(
                item => string.Equals(item.AccountId, accountId, StringComparison.Ordinal));
            if (!stillCurrent() || account is null || account.ProviderProfileId != providerId ||
                account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer || string.IsNullOrWhiteSpace(expectedIncarnation) ||
                account.AccountIncarnationId != expectedIncarnation ||
                gmail && account.GooglePrincipal?.IsValid != true || graph && account.MicrosoftPrincipal is null ||
                string.IsNullOrWhiteSpace(account.WriterGeneration) || AccountConfigurationStore.IsConnectionVerificationHeld(account) ||
                !(account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy).IsEnabled ||
                reviewed is not null && (!HasSameAccountConnection(reviewed.Account, account) || reviewed.Settings.Provider != provider))
                return Held("connection-held", "Select the same verified, enabled connection. Restored or changed connections need review first.");
            var local = (await localMailStore.ListAccountsAsync(cancellationToken)).SingleOrDefault(
                item => string.Equals(item.Id, accountId, StringComparison.Ordinal));
            if (!stillCurrent() || local?.ProviderKind != provider || local.AccountIncarnationId != expectedIncarnation || local.PrimaryAddress != account.EmailAddress)
                return Held("local-identity-held", "The saved and local account identities differ. No settings change was entered.");
            var token = await oauthAccessTokenProvider.GetAccessTokenAsync(providerId, account.SecretName, cancellationToken);
            if (!stillCurrent()) return Held("account-changed", "The account changed before its settings check.");
            if (!await ObserveNativeVacationPrincipalAsync(account, provider, token, stillCurrent, cancellationToken))
                return Held("principal-held", "The provider did not confirm this account's original identity. No settings change was entered.");
            var scopes = oauthAccessTokenProvider is IOAuthAccessTokenScopeObserver observer
                ? await observer.ObserveAccessTokenScopesAsync(providerId, account.SecretName, token, cancellationToken)
                : OAuthAccessTokenScopeObservation.Unknown;
            if (!stillCurrent()) return Held("account-changed", "The account changed before its settings check.");
            var canWrite = scopes.IsProviderReportedForExactToken && scopes.ReportedScopes.Contains(
                gmail ? GmailVacationReplyPolicy.SettingsScope : GraphAutomaticReplyPolicy.WriteScope, StringComparer.Ordinal);
            var canReadGraph = canWrite || scopes.IsProviderReportedForExactToken &&
                scopes.ReportedScopes.Contains(GraphAutomaticReplyPolicy.ReadScope, StringComparer.Ordinal);
            if (graph && !canReadGraph)
                return Held(scopes.IsProviderReportedForExactToken ? "read-permission-needed" : "read-permission-unknown",
                    "Microsoft's separate mailbox-settings read permission has not been confirmed for this token.");
            if (change is not null && !canWrite)
                return Held("scope-held", "The separate settings-change permission has not been confirmed for this token.");
            var gmailAccount = gmail ? new GmailAccountSettings(account.AccountId, account.DisplayName, account.EmailAddress, account.SecretName)
            { AccountIncarnationId = account.AccountIncarnationId, GooglePrincipal = account.GooglePrincipal, WriterGeneration = account.WriterGeneration } : null;
            var graphAccount = graph ? new GraphAccountSettings(account.AccountId, account.DisplayName, account.EmailAddress, account.SecretName)
            { AccountIncarnationId = account.AccountIncarnationId, MicrosoftPrincipal = account.MicrosoftPrincipal, WriterGeneration = account.WriterGeneration } : null;
            var observed = await ReadSettingsAsync();
            var observation = new NativeVacationObservation(account, observed, canWrite);
            if (change is null) return new(provider, NativeVacationAccountOutcome.Observed,
                "Provider settings were observed; reply delivery was not checked.", observation, DetailKey: "observed-status");
            if (!IsSupportedChange(reviewed!.Settings, change))
                return Held("request-held", "This change does not match the supported reviewed schedule or turn-off action.");
            if (observed != reviewed!.Settings) return new(provider, NativeVacationAccountOutcome.Held,
                "Provider settings changed after review. No update was sent.", observation, DetailKey: "remote-changed");
            var current = (await configurationStore.ListAsync(cancellationToken)).SingleOrDefault(
                item => string.Equals(item.AccountId, accountId, StringComparison.Ordinal));
            if (current is null || !HasSameAccountConnection(account, current) || !stillCurrent())
                return Held("before-update-held", "The connection or input changed before the update. No update was sent.");
            cancellationToken.ThrowIfCancellationRequested();
            // A client comparison is not a provider-side conditional write or delivery proof.
            writeEntered = true;
            returned = change switch
            {
                NativeVacationChange.Gmail g when gmail => new NativeVacationSettings.Gmail(
                    await gmailVacationReplyClient!.WriteVacationReplyAsync(gmailAccount!, token, g.Settings, cancellationToken)),
                NativeVacationChange.Graph g when graph => new NativeVacationSettings.Graph(
                    await graphAutomaticReplyClient!.WriteAutomaticRepliesAsync(graphAccount!, token, g.Update, cancellationToken)),
                _ => throw new InvalidOperationException("The reviewed settings provider changed.")
            };
            var readback = await ReadSettingsAsync();
            var matches = MatchesChange(returned, change) && MatchesChange(readback, change);
            return new(provider, matches ? NativeVacationAccountOutcome.Changed : NativeVacationAccountOutcome.ReturnedNeedsReview,
                matches ? "The provider returned and read back the requested change. Reply delivery was not checked."
                    : "The provider returned an update; settings differ and need review.", new(account, readback, canWrite), returned,
                DetailKey: matches ? "changed" : "readback-held");

            async Task<NativeVacationSettings> ReadSettingsAsync() => gmail
                ? new NativeVacationSettings.Gmail(await gmailVacationReplyClient!.ReadVacationReplyAsync(gmailAccount!, token, cancellationToken))
                : new NativeVacationSettings.Graph(await graphAutomaticReplyClient!.ReadAutomaticRepliesAsync(graphAccount!, token, cancellationToken));
            bool IsSupportedChange(NativeVacationSettings source, NativeVacationChange requested) => (source, requested) switch
            {
                (NativeVacationSettings.Gmail g, NativeVacationChange.Gmail r) =>
                    GmailVacationReplyPolicy.IsBoundedSettings(r.Settings) &&
                    (r.Settings.IsEnabled ? GmailVacationReplyPolicy.IsSupportedScheduled(r.Settings, DateTimeOffset.UtcNow) :
                        r.Settings == (g.Value with { IsEnabled = false })),
                (NativeVacationSettings.Graph g, NativeVacationChange.Graph r) =>
                    GraphAutomaticReplyPolicy.IsSupportedUpdate(r.Update, DateTimeOffset.UtcNow) &&
                    (account.MicrosoftPrincipal?.TenantId != MicrosoftOAuthPrincipal.ConsumerTenantId || !r.Update.ReplaceInternalMessage) &&
                    (r.Update.DisableOnly ? r.Update.Requested == (g.Value with { Status = GraphAutomaticReplyStatus.Disabled }) :
                        (r.Update.ReplaceInternalMessage || r.Update.Requested.InternalReplyMessage == g.Value.InternalReplyMessage) &&
                        (r.Update.ReplaceExternalMessage || r.Update.Requested.ExternalReplyMessage == g.Value.ExternalReplyMessage)),
                _ => false
            };
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Actual returned settings survive readback/cancellation failure. NEVER repeat an uncertain mutation.
            return new(provider, returned is not null ? NativeVacationAccountOutcome.ReturnedNeedsReview :
                    writeEntered ? NativeVacationAccountOutcome.UnknownAfterWrite : NativeVacationAccountOutcome.Held,
                returned is not null ? "The provider returned an update; readback did not finish." :
                    writeEntered ? "The update outcome is unknown. Check current settings before another change." :
                    "Settings could not be checked; the local draft is retained.",
                ReturnedSettings: returned, Failure: error, DetailKey: returned is not null ? "readback-held" :
                    writeEntered ? "unknown" : error is OperationCanceledException ? "cancelled" : "read-failed");
        }
        NativeVacationAccountResult Held(string key, string message) => new(provider, NativeVacationAccountOutcome.Held, message, DetailKey: key);
    }

    private async Task<bool> ObserveNativeVacationPrincipalAsync(StoredImapSmtpAccount account, MailProviderKind provider,
        string token, Func<bool> stillCurrent, CancellationToken cancellationToken)
    {
        var identity = await oauthPrincipalAdmission!.ObserveAsync(account.ProviderProfileId, account.EmailAddress, token, cancellationToken);
        if (!stillCurrent() || identity.Outcome != OAuthMailboxPrincipalAdmissionOutcome.Observed || identity.Issue != OAuthMailboxPrincipalAdmissionIssue.None ||
            !string.Equals(identity.ObservedMailboxAddress, account.EmailAddress, StringComparison.Ordinal)) return false;
        if (provider == MailProviderKind.Gmail)
            return string.Equals(identity.ProviderUserId, account.GooglePrincipal!.Subject, StringComparison.Ordinal);
        var principal = account.MicrosoftPrincipal!;
        if (!Guid.TryParseExact(principal.TenantId, "D", out var tenant) || tenant == Guid.Empty ||
            !Guid.TryParseExact(principal.UserObjectId, "D", out var user) || user == Guid.Empty ||
            !string.Equals(principal.Issuer, $"https://login.microsoftonline.com/{tenant:D}/v2.0", StringComparison.Ordinal) ||
            !string.Equals(identity.ProviderUserId, principal.UserObjectId, StringComparison.OrdinalIgnoreCase)) return false;
        if (principal.TenantId == MicrosoftOAuthPrincipal.ConsumerTenantId)
        {
            if (!principal.HasValidPairwiseSubject() || graphAutomaticReplyClient is not IGraphUserInfoSubjectObservationClient personal) return false;
            var subject = await personal.ObserveUserInfoSubjectAsync(token, cancellationToken);
            return stillCurrent() && subject.IsObserved && string.Equals(subject.PairwiseSubject, principal.PairwiseSubject, StringComparison.Ordinal);
        }
        if (graphAutomaticReplyClient is not IGraphTenantUserObservationClient organization) return false;
        var observed = await organization.ObserveTenantUserAsync(token, cancellationToken);
        return stillCurrent() && observed.IsObserved && string.Equals(observed.TenantId, principal.TenantId, StringComparison.Ordinal) &&
            string.Equals(observed.UserObjectId, principal.UserObjectId, StringComparison.Ordinal);
    }
    private static bool MatchesChange(NativeVacationSettings observed, NativeVacationChange change) => (observed, change) switch
    {
        (NativeVacationSettings.Gmail g, NativeVacationChange.Gmail r) => g.Value == r.Settings,
        (NativeVacationSettings.Graph g, NativeVacationChange.Graph r) => GraphAutomaticReplyPolicy.MatchesUpdate(g.Value, r.Update),
        _ => false
    };
}
