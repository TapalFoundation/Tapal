using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

// This is a capability for one already configured account lifetime, not an
// attachment download. A caller must disclose that starting it can perform a
// full provider sync and replay queued provider operations.
internal sealed class OriginalAccountSyncClaim
{
    private readonly record struct Connection(
        string AccountId, string AccountIncarnationId, string WriterGeneration,
        string ProviderProfileId, string EmailAddress,
        string ImapHost, int ImapPort, MailTransportSecurity ImapSecurity,
        string SmtpHost, int SmtpPort, MailTransportSecurity SmtpSecurity,
        MailAuthenticationKind AuthenticationKind, string CredentialUserName,
        string SecretName, int MaxMessagesPerFolder, bool DownloadBodies,
        SyncPolicy? SyncPolicy, ProviderContactFolderSelection? ContactFolderSelection,
        MicrosoftOAuthPrincipal? MicrosoftPrincipal, GoogleOAuthPrincipal? GooglePrincipal);

    private readonly Connection captured;

    private OriginalAccountSyncClaim(Connection captured) => this.captured = captured;

    internal string AccountId => captured.AccountId;
    internal string AccountIncarnationId => captured.AccountIncarnationId;

    internal static OriginalAccountSyncClaim? TryCapture(
        StoredImapSmtpAccount account, string sourceAccountId,
        string sourceAccountIncarnationId)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!string.Equals(account.AccountId, sourceAccountId, StringComparison.Ordinal) ||
            !string.Equals(account.AccountIncarnationId,
                sourceAccountIncarnationId, StringComparison.Ordinal) ||
            !CanonicalIncarnation(sourceAccountIncarnationId) ||
            !CanonicalGeneration(account.WriterGeneration) ||
            account.PendingRemoval is not null ||
            AccountConfigurationStore.IsConnectionVerificationHeld(account) ||
            !(account.SyncPolicy?.IsEnabled ?? true) ||
            account.ProviderProfileId == "gmail" && account.GooglePrincipal?.IsValid != true ||
            account.ProviderProfileId == "microsoft-graph" && account.MicrosoftPrincipal is null)
            return null;
        return new OriginalAccountSyncClaim(Snapshot(account));
    }

    internal bool Matches(StoredImapSmtpAccount current) =>
        current.PendingRemoval is null &&
        !AccountConfigurationStore.IsConnectionVerificationHeld(current) &&
        (current.SyncPolicy?.IsEnabled ?? true) &&
        captured == Snapshot(current);

    private static Connection Snapshot(StoredImapSmtpAccount account) => new(
        account.AccountId, account.AccountIncarnationId ?? string.Empty,
        account.WriterGeneration ?? string.Empty,
        account.ProviderProfileId, account.EmailAddress,
        account.ImapHost, account.ImapPort, account.ImapSecurity,
        account.SmtpHost, account.SmtpPort, account.SmtpSecurity,
        account.AuthenticationKind, account.CredentialUserName,
        account.SecretName, account.MaxMessagesPerFolder, account.DownloadBodies,
        account.SyncPolicy, account.ContactFolderSelection,
        account.MicrosoftPrincipal, account.GooglePrincipal);

    private static bool CanonicalIncarnation(string? value) =>
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(value, parsed.ToString("N"), StringComparison.Ordinal);

    private static bool CanonicalGeneration(string? value) =>
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(value, parsed.ToString("N"), StringComparison.Ordinal);
}

internal enum OriginalAccountSyncOutcome
{
    HeldOriginalChanged,
    HeldWriterBusy,
    HeldBeforeEffect,
    SettledAfterEffectAdmission,
    OutcomeUnknownAfterEffectAdmission
}

internal sealed record OriginalAccountSyncResult(
    OriginalAccountSyncOutcome Outcome, SyncHealth? Health,
    bool ProviderMayHaveStarted, bool ReplayMayHaveStarted,
    string Detail)
{
    internal const string EffectScope =
        "This starts a full account provider sync and may replay queued provider actions. " +
        "It is not an attachment-only or read-only download.";
}

public sealed partial class BackgroundSyncCoordinator
{
    private sealed class OriginalAccountStageMismatchException : Exception { }

    private sealed class OriginalAccountSyncExecution
    {
        internal bool StagedOriginal;
        internal bool ProviderMayHaveStarted;
        internal bool ReplayMayHaveStarted;
    }

    internal async Task<OriginalAccountSyncClaim?> CaptureOriginalAccountSyncClaimAsync(
        string accountId, string sourceAccountIncarnationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceAccountIncarnationId);
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => string.Equals(item.AccountId, accountId,
                StringComparison.Ordinal));
        return account is null ? null : OriginalAccountSyncClaim.TryCapture(
            account, accountId, sourceAccountIncarnationId);
    }

    internal async Task<OriginalAccountSyncResult> SyncOriginalAccountAsync(
        OriginalAccountSyncClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var gate = accountSyncGates.GetOrAdd(claim.AccountId,
            _ => new SemaphoreSlim(1, 1));
        var execution = new OriginalAccountSyncExecution();
        var acquired = false;
        try
        {
            await gate.WaitAsync(cancellationToken);
            acquired = true;
            var beforeLease = (await configurationStore.ListAsync(cancellationToken))
                .FirstOrDefault(item => string.Equals(item.AccountId,
                    claim.AccountId, StringComparison.Ordinal));
            if (beforeLease is null || !claim.Matches(beforeLease))
                return HeldOriginalChanged();

            await using var owner = configurationStore.TryAcquireAccountSyncLease(
                claim.AccountId);
            if (owner is null)
                return new(OriginalAccountSyncOutcome.HeldWriterBusy, null,
                    false, false,
                    "Another account writer owns this configuration. Retry after it settles. " +
                    OriginalAccountSyncResult.EffectScope);

            // The pre-lease observation is never an effect permit. Reread under
            // the retained provider writer, then verify once more inside and
            // after the staging configuration update before provider IO.
            var underLease = (await configurationStore.ListAsync(cancellationToken))
                .FirstOrDefault(item => string.Equals(item.AccountId,
                    claim.AccountId, StringComparison.Ordinal));
            if (underLease is null || !claim.Matches(underLease))
                return HeldOriginalChanged();

            var health = await SyncConfiguredAccountAsync(
                underLease, owner, cancellationToken, claim, execution);
            if (!execution.StagedOriginal)
                return HeldOriginalChanged();
            return execution.ProviderMayHaveStarted
                ? new OriginalAccountSyncResult(
                    OriginalAccountSyncOutcome.SettledAfterEffectAdmission, health,
                    true, execution.ReplayMayHaveStarted,
                    "The full account sync returned a health result. Reverify the original attachment before using any content. " +
                    OriginalAccountSyncResult.EffectScope)
                : new OriginalAccountSyncResult(
                    OriginalAccountSyncOutcome.HeldBeforeEffect, health,
                    false, false,
                    "Account sync stopped before provider work. Review the account state. " +
                    OriginalAccountSyncResult.EffectScope);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return OutcomeAfterException(execution,
                "The request was canceled. Acknowledged provider or queued effects are not undone.");
        }
        catch (OriginalAccountStageMismatchException)
        {
            return HeldOriginalChanged();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Original-account sync result needs review: {error.GetType().Name}");
            return OutcomeAfterException(execution,
                "The result could not be confirmed. Inspect account sync health before retrying.");
        }
        finally
        {
            if (acquired) gate.Release();
        }
    }

    private static OriginalAccountSyncResult HeldOriginalChanged() => new(
        OriginalAccountSyncOutcome.HeldOriginalChanged, null, false, false,
        "The configured account or its connection no longer matches the original source. " +
        "No provider work was started for this claim. " +
        OriginalAccountSyncResult.EffectScope);

    private static OriginalAccountSyncResult OutcomeAfterException(
        OriginalAccountSyncExecution execution, string detail) =>
        new(execution.ProviderMayHaveStarted
                ? OriginalAccountSyncOutcome.OutcomeUnknownAfterEffectAdmission
                : OriginalAccountSyncOutcome.HeldBeforeEffect,
            null, execution.ProviderMayHaveStarted, execution.ReplayMayHaveStarted,
            detail + " " + OriginalAccountSyncResult.EffectScope);

    private static SyncHealth OriginalAccountChangedHealth(
        string accountId, DateTimeOffset attemptedAt) => new(
        SyncHealthState.ManualActionRequired, null, attemptedAt,
        UserAction: "Recheck this account's original source before starting sync.",
        LastError: $"Original account configuration for '{accountId}' changed before provider work.");
}
