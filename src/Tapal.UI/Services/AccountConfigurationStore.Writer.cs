using System.Runtime.CompilerServices;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore
{
    private readonly ILocalMailStore? writerStore;
    private readonly ConditionalWeakTable<ProviderAccountWriterLease, StoredImapSmtpAccount> provisioning = new();

    public ProviderAccountWriter Writer => writerStore is IProviderAccountWriterStore source && source.AccountWriter.IsBoundTo(writerStore)
        ? source.AccountWriter : throw new NotSupportedException("Account writers require the actual bound local store.");

    private void RequireConfigurationOwner(ProviderAccountWriterLease? owner, string accountId)
    {
        if (owner is null) throw new InvalidOperationException("Changing an account connection requires retained account ownership.");
        owner.RequireOwner(Writer, accountId);
    }

    private StoredImapSmtpAccount AdmitConfigurationWrite(StoredImapSmtpAccount? previous,
        StoredImapSmtpAccount next, ProviderAccountWriterLease? owner, bool replaceGeneration)
    {
        if (previous?.PendingRemoval is not null || next.PendingRemoval is not null)
            throw new InvalidOperationException("A pending removal holds ordinary account configuration writes.");
        if (next.MicrosoftPrincipal is not null &&
            (next.ProviderProfileId != "microsoft-graph" || next.AccountIncarnationId is null))
            throw new InvalidOperationException("A Microsoft principal requires a freshly bound Graph account incarnation.");
        if (next.ProviderProfileId == "microsoft-graph" && next.AccountIncarnationId is not null &&
            next.MicrosoftPrincipal is null)
            throw new InvalidOperationException("A Graph account incarnation requires its tenant-qualified principal.");
        if (previous is not null && previous.AccountIncarnationId != next.AccountIncarnationId)
            throw new InvalidOperationException("An account incarnation cannot be changed by a configuration write or settings restore.");
        if (previous is not null && previous.MicrosoftPrincipal != next.MicrosoftPrincipal)
            throw new InvalidOperationException("A Graph principal cannot be changed by a configuration write or reconnect.");
        if (next.GooglePrincipal is not null &&
            (next.ProviderProfileId != "gmail" || next.AccountIncarnationId is null || !next.GooglePrincipal.IsValid))
            throw new InvalidOperationException("A Google principal requires a freshly bound Gmail account incarnation.");
        if (next.ProviderProfileId == "gmail" && next.AccountIncarnationId is not null &&
            next.GooglePrincipal is null)
            throw new InvalidOperationException("A Gmail account incarnation requires its stable Google subject.");
        if (previous is not null && previous.GooglePrincipal != next.GooglePrincipal)
            throw new InvalidOperationException("A Google principal cannot be changed by a configuration write or reconnect.");
        if (previous is null && next.ExtensionData is { Count: > 0 })
            throw new InvalidOperationException(
                "A new account with unrecognized configuration fields requires review before publication.");
        if (previous?.ExtensionData is { Count: > 0 } unknownFields)
        {
            // Unknown account fields may describe a newer connection contract.
            // A same-connection metadata write carries the persisted fields;
            // changing that connection requires a newer binary to interpret them.
            if (!SameWriterConnection(previous, next))
                throw new InvalidOperationException(
                    "An account with unrecognized configuration fields cannot change its connection.");
            next = next with { ExtensionData = new Dictionary<string, System.Text.Json.JsonElement>(unknownFields) };
        }
        if (previous is null && next.AccountIncarnationId is not null &&
            (owner is null || !provisioning.TryGetValue(owner, out var initialIncarnation) ||
             initialIncarnation.AccountId != next.AccountId ||
             initialIncarnation.AccountIncarnationId != next.AccountIncarnationId ||
             !SameWriterConnection(initialIncarnation, next)))
            throw new InvalidOperationException("A new account incarnation requires its exact fresh provider provisioning scope.");
        // A metadata save or stale snapshot cannot release a restored connection.
        // Explicit verified clearance is a separate recovery transition.
        var held = (previous is not null && IsConnectionVerificationHeld(previous)) || IsConnectionVerificationHeld(next);
        if (held && (owner is not null || previous?.RequiresConnectionVerification == true) && !next.RequiresConnectionVerification)
            next = next with { RequiresConnectionVerification = true };
        if (held)
        {
            var heldHealth = ConnectionVerificationHoldHealth(next);
            if (next.Health != heldHealth) next = next with { Health = heldHealth };
        }
        var invalidates = previous is null || replaceGeneration || !SameWriterConnection(previous, next) ||
            previous.RequiresConnectionVerification != next.RequiresConnectionVerification ||
            (previous.SyncPolicy?.IsEnabled ?? true) != (next.SyncPolicy?.IsEnabled ?? true) ||
            !Equals(previous.ContactFolderSelection, next.ContactFolderSelection);
        if (!invalidates) return next.WriterGeneration == previous!.WriterGeneration
            ? next : next with { WriterGeneration = previous.WriterGeneration };
        RequireConfigurationOwner(owner, next.AccountId);
        var generation = !replaceGeneration && previous is null && owner is not null && provisioning.TryGetValue(owner, out var initial) &&
            SameWriterConnection(initial, next) ? initial.WriterGeneration : Guid.NewGuid().ToString("N");
        return next with { WriterGeneration = generation };
    }

    private static bool SameWriterConnection(StoredImapSmtpAccount first, StoredImapSmtpAccount second) =>
        first.AccountId == second.AccountId && first.ProviderProfileId == second.ProviderProfileId &&
        first.EmailAddress == second.EmailAddress && first.ImapHost == second.ImapHost && first.ImapPort == second.ImapPort &&
        first.ImapSecurity == second.ImapSecurity && first.SmtpHost == second.SmtpHost && first.SmtpPort == second.SmtpPort &&
        first.SmtpSecurity == second.SmtpSecurity && first.AuthenticationKind == second.AuthenticationKind &&
        first.CredentialUserName == second.CredentialUserName && first.SecretName == second.SecretName &&
        first.MicrosoftPrincipal == second.MicrosoftPrincipal && first.GooglePrincipal == second.GooglePrincipal;

    public Task<ImapProvisioningScope> BeginGraphProvisioningAsync(StoredImapSmtpAccount account,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => BeginGraphProvisioningAsyncProfileDocumentCore1(account, owner, cancellationToken), cancellationToken);

    private async Task<ImapProvisioningScope> BeginGraphProvisioningAsyncProfileDocumentCore1(StoredImapSmtpAccount account,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        using var operation = owner.RetainOperation(Writer, account.AccountId);
        await RequireNoSqlRemovalIntentAsync(account.AccountId, cancellationToken);
        if (account.ProviderProfileId != "microsoft-graph" || account.MicrosoftPrincipal is null ||
            account.AccountIncarnationId is not null || IsConnectionVerificationHeld(account) ||
            account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer)
            throw new InvalidOperationException("Fresh Graph provisioning requires an admitted Microsoft principal.");
        if ((await ReadAccountsWithTerminalFenceAsync(account.AccountId, cancellationToken)).Any(current => current.AccountId == account.AccountId) ||
            (await writerStore!.ListAccountsAsync(cancellationToken)).Any(current => current.Id == account.AccountId))
            throw new InvalidOperationException("Graph provisioning cannot replace an existing account or local archive.");
        var provisioned = account with
        {
            WriterGeneration = Guid.NewGuid().ToString("N"),
            AccountIncarnationId = Guid.NewGuid().ToString("N")
        };
        provisioning.Add(owner, provisioned);
        return new ImapProvisioningScope(provisioning, owner, provisioned);
    }

    public Task<ImapProvisioningScope> BeginGmailProvisioningAsync(StoredImapSmtpAccount account,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => BeginGmailProvisioningAsyncProfileDocumentCore2(account, owner, cancellationToken), cancellationToken);

    private async Task<ImapProvisioningScope> BeginGmailProvisioningAsyncProfileDocumentCore2(StoredImapSmtpAccount account,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        using var operation = owner.RetainOperation(Writer, account.AccountId);
        await RequireNoSqlRemovalIntentAsync(account.AccountId, cancellationToken);
        if (account.ProviderProfileId != "gmail" || account.GooglePrincipal?.IsValid != true ||
            account.AccountIncarnationId is not null || IsConnectionVerificationHeld(account) ||
            account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer)
            throw new InvalidOperationException("Fresh Gmail provisioning requires an admitted Google subject.");
        if ((await ReadAccountsWithTerminalFenceAsync(account.AccountId, cancellationToken)).Any(current => current.AccountId == account.AccountId) ||
            (await writerStore!.ListAccountsAsync(cancellationToken)).Any(current => current.Id == account.AccountId))
            throw new InvalidOperationException("Gmail provisioning cannot replace an existing account or local archive.");
        var provisioned = account with
        {
            WriterGeneration = Guid.NewGuid().ToString("N"),
            AccountIncarnationId = Guid.NewGuid().ToString("N")
        };
        provisioning.Add(owner, provisioned);
        return new ImapProvisioningScope(provisioning, owner, provisioned);
    }

    public Task<StoredImapSmtpAccount?> RotateWriterGenerationAsync(string accountId, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RotateWriterGenerationAsyncProfileDocumentCore3(accountId, owner, cancellationToken), cancellationToken);

    private Task<StoredImapSmtpAccount?> RotateWriterGenerationAsyncProfileDocumentCore3(string accountId, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken) =>
        UpdateAsync(accountId, current => current, cancellationToken, owner, replaceWriterGeneration: true);

    public Task<ImapProvisioningScope> BeginImapProvisioningAsync(StoredImapSmtpAccount account,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => BeginImapProvisioningAsyncProfileDocumentCore4(account, owner, cancellationToken), cancellationToken);

    private async Task<ImapProvisioningScope> BeginImapProvisioningAsyncProfileDocumentCore4(StoredImapSmtpAccount account,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        using var operation = owner.RetainOperation(Writer, account.AccountId);
        await RequireNoSqlRemovalIntentAsync(account.AccountId, cancellationToken);
        if (account.AccountIncarnationId is not null || IsConnectionVerificationHeld(account) ||
            account.ProviderProfileId is "gmail" or "microsoft-graph" ||
            !(account.SyncPolicy?.IsEnabled ?? true))
            throw new InvalidOperationException("Initial IMAP provisioning requires a fresh explicit account generation.");
        if ((await ReadAccountsWithTerminalFenceAsync(account.AccountId, cancellationToken)).Any(current => current.AccountId == account.AccountId) ||
            (await writerStore!.ListAccountsAsync(cancellationToken)).Any(current => current.Id == account.AccountId))
            throw new InvalidOperationException("Initial provisioning cannot replace an existing account or local archive.");
        var provisioned = account with
        {
            WriterGeneration = Guid.NewGuid().ToString("N"),
            AccountIncarnationId = Guid.NewGuid().ToString("N")
        };
        provisioning.Add(owner, provisioned);
        return new ImapProvisioningScope(provisioning, owner, provisioned);
    }

    public Task AdmitAsync(ImapSmtpAccountSettings settings, ProviderAccountWriterLease owner, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => AdmitAsyncProfileDocumentCore5(settings, owner, cancellationToken), cancellationToken);

    private async Task AdmitAsyncProfileDocumentCore5(ImapSmtpAccountSettings settings, ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        owner.RequireOwner(Writer, settings.AccountId);
        await RequireNoSqlRemovalIntentAsync(settings.AccountId, cancellationToken);
        if (!Guid.TryParseExact(settings.WriterGeneration, "N", out _) || settings.PreferPop3Import)
            throw new InvalidOperationException("This IMAP request has no current account writer generation.");
        var current = (await ReadAccountsWithTerminalFenceAsync(settings.AccountId, cancellationToken))
            .FirstOrDefault(account => account.AccountId == settings.AccountId);
        if (current?.PendingRemoval is not null)
            throw new InvalidOperationException("This account is held by a pending removal operation.");
        if (current is not null && IsConnectionVerificationHeld(current))
            throw new InvalidOperationException("This restored connection is held for explicit provider verification and local recovery. Updating credentials alone does not release the hold.");
        if (current is null)
        {
            if (!provisioning.TryGetValue(owner, out current))
                throw new InvalidOperationException("This account is no longer configured. Explicit initial provisioning is required.");
        }
        else
        {
            var local = (await writerStore!.ListAccountsAsync(cancellationToken)).FirstOrDefault(account => account.Id == settings.AccountId);
            if (local is null || !local.IsEnabled || local.ProviderKind != MailProviderKind.ImapSmtp ||
                local.PrimaryAddress != current.EmailAddress || local.AccountIncarnationId != current.AccountIncarnationId)
                throw new InvalidOperationException("This local IMAP account is missing, paused or no longer provider-backed. Explicit recovery is required.");
        }
        if (current is null) throw new InvalidOperationException("The account admission record is unavailable.");
        var expected = ToSettings(current);
        if (!(current.SyncPolicy?.IsEnabled ?? true) || current.ProviderProfileId is "gmail" or "microsoft-graph" ||
            expected.WriterGeneration != settings.WriterGeneration ||
            expected.AccountIncarnationId != settings.AccountIncarnationId ||
            expected.EmailAddress != settings.EmailAddress ||
            expected.DisplayName != settings.DisplayName || expected.MaxMessagesPerFolder != settings.MaxMessagesPerFolder ||
            expected.Imap != settings.Imap || expected.Smtp != settings.Smtp || settings.Pop3 is not null ||
            expected.Credential != settings.Credential)
            throw new InvalidOperationException("The account was paused or its connection generation changed. Refresh its settings before retrying.");
    }

    public static bool IsConnectionVerificationHeld(StoredImapSmtpAccount account) =>
        account.PendingRemoval is not null || account.RequiresConnectionVerification || account.SecretName ==
            AccountSettingsBackupService.RestoredSecretName(account.AccountId, account.AuthenticationKind);

    public static SyncHealth ConnectionVerificationHoldHealth(StoredImapSmtpAccount account) => account.PendingRemoval is not null
        ? PendingRemovalHoldHealth(account) : new(
        SyncHealthState.ManualActionRequired,
        account.Health?.LastSuccessfulSync,
        account.Health?.LastAttemptAt,
        UserAction: "This restored connection requires explicit provider verification and local recovery before syncing.",
        LastError: null,
        NextRetryAt: null,
        RetryStatus: "Connection held. Updating credentials or resuming sync does not release this hold.");

    public sealed class ImapProvisioningScope : IDisposable
    {
        private readonly ConditionalWeakTable<ProviderAccountWriterLease, StoredImapSmtpAccount> entries;
        private readonly ProviderAccountWriterLease owner;
        private int disposed;

        internal ImapProvisioningScope(ConditionalWeakTable<ProviderAccountWriterLease, StoredImapSmtpAccount> entries,
            ProviderAccountWriterLease owner, StoredImapSmtpAccount account)
        {
            this.entries = entries;
            this.owner = owner;
            Account = account;
        }

        public StoredImapSmtpAccount Account { get; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) entries.Remove(owner);
        }
    }
}
