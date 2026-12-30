using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Microsoft.Win32.SafeHandles;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

// Contract metadata describes the persisted account value, including inherit.
public sealed record AccountNotificationSoundPreference(NotificationSoundSelection? Selection);

public sealed record StoredImapSmtpAccount(
    string AccountId,
    string DisplayName,
    string EmailAddress,
    string ProviderProfileId,
    string ImapHost,
    int ImapPort,
    MailTransportSecurity ImapSecurity,
    string SmtpHost,
    int SmtpPort,
    MailTransportSecurity SmtpSecurity,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName,
    string SecretName,
    int MaxMessagesPerFolder,
    bool DownloadBodies,
    SyncPolicy? SyncPolicy = null,
    SyncHealth? Health = null,
    IReadOnlyList<MailIdentity>? Identities = null,
    IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<SyncHealthTimelineEntry>? SyncHealthTimeline = null,
    ProviderContactFolderSelection? ContactFolderSelection = null,
    string NotificationMode = NotificationAccountPolicy.UseGlobal,
    string FocusNotificationMode = NotificationAccountPolicy.UseGlobal,
    NotificationSoundSelection? SoundOverride = null)
{
    public string? WriterGeneration { get; init; }
    public string? AccountIncarnationId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MailIdentityRecipientDefaults>? RecipientDefaults { get; init; }
    // Absent in pre-feature documents: retain their historical all-inclusive All Mail scope.
    // New account issuers set NewInstall before publication. This is an immutable
    // creation baseline; current user choices live with the SQL account row.
    public MailSpecialFolderViewPolicy? SpecialFolderBaseline { get; init; }
    // A restored explicit choice awaits this new account's first SQL materialization.
    // It does not redefine the user's Reset baseline from the original backup.
    public MailSpecialFolderViewPolicy? InitialSpecialFolderChoice { get; init; }
    public MicrosoftOAuthPrincipal? MicrosoftPrincipal { get; init; }
    public GoogleOAuthPrincipal? GooglePrincipal { get; init; }
    public bool RequiresConnectionVerification { get; init; }
    public PendingAccountRemoval? PendingRemoval { get; init; }
    // Retain fields written by a newer compatible account payload. A read of
    // an older array must not discard them on the next ordinary publication.
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed record ProviderContactFolderSelection(
    string Mode,
    string? FolderId,
    string? DisplayName)
{
    public const string AllFoldersMode = "all";
    public const string SpecificFolderMode = "folder";

    public static ProviderContactFolderSelection All =>
        new(AllFoldersMode, null, "All contact folders");

    public bool IsSpecificFolder =>
        string.Equals(Mode, SpecificFolderMode, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(FolderId);
}

// Inert observation from the same original locked account read. Existing account
// rows and their record equality are unchanged. A copied revision grants nothing.
public sealed record AccountIdentitySettingsRead(
    IReadOnlyList<StoredImapSmtpAccount> Accounts, string DocumentRevision);

public sealed class AccountIdentitySettingsChangedException : InvalidOperationException
{
    public AccountIdentitySettingsChangedException()
        : base("Identity settings changed. Reload settings before applying this captured input.") { }
}

public sealed record AccountIdentityOverrides(
    string? SignatureHtml,
    IReadOnlyList<string> Aliases)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipientIdentityId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipientCc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipientBcc { get; init; }
}

internal sealed class AccountConfigurationFreshOnlyConflictException : InvalidOperationException
{
    public AccountConfigurationFreshOnlyConflictException(string message) : base(message) { }
}

public static class SyncHealthTimeline
{
    private const int MaxTimelineEntries = 25;

    public static StoredImapSmtpAccount WithHealthEvent(
        StoredImapSmtpAccount account,
        SyncHealth health,
        string summary,
        DateTimeOffset occurredAt)
    {
        var entry = new SyncHealthTimelineEntry(
            occurredAt,
            health.State,
            summary,
            health.UserAction,
            health.NextRetryAt,
            health.RetryStatus);
        var timeline = new[] { entry }
            .Concat(account.SyncHealthTimeline ?? [])
            .OrderByDescending(item => item.OccurredAt)
            .Take(MaxTimelineEntries)
            .ToArray();

        return account with
        {
            Health = health,
            SyncHealthTimeline = timeline
        };
    }
}

public sealed partial class AccountConfigurationStore : IImapAccountWriterAdmission
{
    private const string EncryptionKeyName = "tapal.account-configuration.key.v1";
    private const string EncryptionContext = "Tapal.AccountConfiguration.v1";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(50);

    public static PreferenceContract<SyncPolicy> SyncPolicyContract { get; } =
        new(
            "account-sync-policy",
            ProductionDefaults.DefaultSyncPolicy,
            PreferenceScope.Account,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Account sync policy saved",
            PreferenceDataKind.AccountPolicy);

    public static PreferenceContract<string> NotificationModeContract { get; } =
        new(
            "account-notification-mode",
            NotificationAccountPolicy.UseGlobal,
            PreferenceScope.Account,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Account notification mode restored to global",
            PreferenceDataKind.AccountPolicy);

    public static PreferenceContract<string> FocusNotificationModeContract { get; } =
        new(
            "account-focus-notification-mode",
            NotificationAccountPolicy.UseGlobal,
            PreferenceScope.Account,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Account Focus notification mode restored to global",
            PreferenceDataKind.AccountPolicy);

    public static PreferenceContract<AccountNotificationSoundPreference> SoundOverrideContract { get; } =
        new(
            "account-notification-sound",
            new AccountNotificationSoundPreference(null),
            PreferenceScope.Account,
            PreferenceCommitMode.Immediate,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.MacOs |
            PreferencePlatformAvailability.IPhone |
            PreferencePlatformAvailability.IPad,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Account notification sound restored to device default",
            PreferenceDataKind.AccountPolicy);

    public static PreferenceContract<ProviderContactFolderSelection> ContactFolderSelectionContract { get; } =
        new(
            "provider-contact-folder-selection",
            ProviderContactFolderSelection.All,
            PreferenceScope.Provider,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Provider contact folder selection restored to all folders",
            PreferenceDataKind.ProviderSelection);

    public static PreferenceContract<AccountIdentityOverrides> IdentityOverridesContract { get; } =
        new(
            "account-identity-overrides",
            new AccountIdentityOverrides(null, []),
            PreferenceScope.Identity,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Account identity overrides saved",
            PreferenceDataKind.IdentityConfiguration);

    // Configured/requested native Gmail scope set. This is not proof that an
    // existing credential has Calendar consent; the selected provider read
    // must succeed before its paired local PIM observation can commit.
    private static readonly IReadOnlyList<string> GmailOAuthScopes =
    [
        "https://www.googleapis.com/auth/gmail.modify",
        "https://www.googleapis.com/auth/gmail.send",
        "https://www.googleapis.com/auth/gmail.compose",
        "https://www.googleapis.com/auth/contacts",
        "https://www.googleapis.com/auth/calendar.events.readonly",
        "openid",
        "email"
    ];

    private static readonly IReadOnlyList<string> MicrosoftOAuthScopes =
    [
        "offline_access",
        "User.Read",
        "Mail.ReadWrite",
        "Mail.Send",
        "Calendars.ReadWrite",
        "Contacts.ReadWrite"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string path;
    private readonly string lockPath;
    private readonly EncryptedPrivateJsonFileStore privateFileStore;
    private readonly AccountArrayDocumentOwner accountArrayDocumentOwner;
    private readonly EncryptedPrivateJsonFileStore archiveRemovalReservationStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private long notificationConfigurationEpoch;
    private int notificationConfigurationWriteInFlight;

    // Original account-document publication only; this does not observe other
    // processes or confer local SQL account/source ownership.
    internal long NotificationConfigurationEpoch => Interlocked.Read(ref notificationConfigurationEpoch);
    internal int NotificationConfigurationWriteInFlight => Volatile.Read(ref notificationConfigurationWriteInFlight);

    private readonly Func<Tapal.Providers.ImapSmtp.Sync.ImapSmtpSyncService>? futureRoutingProvider;

    public AccountConfigurationStore(IPlatformServices platformServices, ILocalMailStore? writerStore = null,
        Func<Tapal.Providers.ImapSmtp.Sync.ImapSmtpSyncService>? futureRoutingProvider = null)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "mail-accounts.json");
        lockPath = path + ".lock";
        this.writerStore = writerStore;
        // Lazy SAME singleton; constructor never resolves provider/account dependencies or starts work.
        this.futureRoutingProvider = futureRoutingProvider;
        if (writerStore is IQueueCreationIdentityIssuerBinding queueBinding)
            queueBinding.BindQueueCreationIdentityIssuer(this, Writer);
        privateFileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            EncryptionKeyName,
            EncryptionContext,
            actualProfileOwner: this);
        accountArrayDocumentOwner = new AccountArrayDocumentOwner(privateFileStore);
        archiveRemovalReservationStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "account-removal-archive-reservations.json"),
            "tapal.account-removal-archive-reservations.key.v1",
            "Tapal.AccountRemovalArchiveReservations.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlyList<StoredImapSmtpAccount>> ListAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<StoredImapSmtpAccount>> ListAsyncProfileDocumentCore1(CancellationToken cancellationToken) =>
        (await ReadIdentitySettingsProfileDocumentCoreAsync(cancellationToken)).Accounts;

    public Task<AccountIdentitySettingsRead> ReadIdentitySettingsAsync(CancellationToken cancellationToken) =>
        ProfileDocumentMutationOwnership.RunAsync(this,
            () => ReadIdentitySettingsProfileDocumentCoreAsync(cancellationToken), cancellationToken);

    private async Task<AccountIdentitySettingsRead> ReadIdentitySettingsProfileDocumentCoreAsync(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                return await ReadIdentitySettingsUnlockedAsync(cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task SaveAsync(StoredImapSmtpAccount account, CancellationToken cancellationToken,
        ProviderAccountWriterLease? owner = null, bool replaceWriterGeneration = false,
        bool requireAbsent = false)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(account, cancellationToken, owner, replaceWriterGeneration, requireAbsent), cancellationToken);

    private async Task SaveAsyncProfileDocumentCore2(StoredImapSmtpAccount account, CancellationToken cancellationToken,
        ProviderAccountWriterLease? owner = null, bool replaceWriterGeneration = false,
        bool requireAbsent = false)
    {
        using var operation = owner?.RetainOperation(Writer, account.AccountId);
        await RequireNoSqlRemovalIntentAsync(account.AccountId, cancellationToken);
        if (requireAbsent)
        {
            RequireConfigurationOwner(owner, account.AccountId);
            await RequireFreshBackupImportIdAsync(account.AccountId, cancellationToken);
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var document = await ReadDocumentUnlockedAsync(cancellationToken);
                RequireNoTerminalReceipt(document, account.AccountId);
                var accounts = document.Accounts.ToList();
                var index = accounts.FindIndex(item => item.AccountId == account.AccountId);
                if (requireAbsent && index >= 0)
                {
                    throw new AccountConfigurationFreshOnlyConflictException(
                        "Restored account settings cannot replace an existing configured account.");
                }
                account = AdmitConfigurationWrite(index >= 0 ? accounts[index] : null, account, owner, replaceWriterGeneration);
                RequireAdmittedCredentialSelection(accounts, index >= 0 ? accounts[index] : null, account);
                if (index >= 0)
                {
                    accounts[index] = account;
                }
                else
                {
                    accounts.Add(account);
                }

                // Archive reservation and Save use this same configuration process
                // lock. A reservation-only crash cannot let a new same-ID profile
                // publish before its SQL removal intent has been admitted.
                await RequireNoArchiveRemovalReservationUnlockedAsync(account.AccountId, cancellationToken);
                // Close the delayed ownerless-write gap. The SQL observation completes
                // before WriteAsync; no SQL transaction calls back into this lock.
                await RequireNoSqlRemovalIntentAsync(account.AccountId, cancellationToken);
                // Re-observe the fresh-only import ID under the configuration
                // process lock immediately before publication. The retained
                // account writer excludes the supported S21 issuer through save.
                if (requireAbsent)
                    await RequireFreshBackupImportIdAsync(account.AccountId, cancellationToken);
                await WriteDocumentAsync(document, document with { Accounts = accounts }, cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task RequireFreshBackupImportIdAsync(string accountId, CancellationToken cancellationToken)
    {
        if (writerStore is not IImapMoveSeparationStore intentStore)
            throw new AccountConfigurationFreshOnlyConflictException(
                "Restored account settings require a local store that can inspect retained IMAP intents.");
        if ((await writerStore.ListAccountsAsync(cancellationToken)).Any(current =>
                string.Equals(current.Id, accountId, StringComparison.Ordinal)) ||
            await intentStore.HasRetainedImapDestinationScanIntentAsync(accountId, cancellationToken))
        {
            throw new AccountConfigurationFreshOnlyConflictException(
                "Restored account settings cannot reuse an existing local account, archive, or retained IMAP intent ID.");
        }
    }

    public Task<bool> RemoveAsync(string accountId, CancellationToken cancellationToken,
        ProviderAccountWriterLease? owner = null)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RemoveAsyncProfileDocumentCore3(accountId, cancellationToken, owner), cancellationToken);

    private async Task<bool> RemoveAsyncProfileDocumentCore3(string accountId, CancellationToken cancellationToken,
        ProviderAccountWriterLease? owner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        using var operation = owner?.RetainOperation(Writer, accountId);
        RequireConfigurationOwner(owner, accountId);
        await RequireNoSqlRemovalIntentAsync(accountId, cancellationToken);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                // This held path only observes an existing row. Do not promote a
                // legacy array or repair writer generations while deciding a
                // request that cannot complete.
                var document = (await accountArrayDocumentOwner.ReadForRestoredObservationAsync(
                    cancellationToken))?.Document ?? EmptyUnprovenDocument();
                RequireNoTerminalReceipt(document, accountId);
                var accounts = document.Accounts.ToList();
                var index = accounts.FindIndex(account =>
                    string.Equals(account.AccountId, accountId, StringComparison.Ordinal));
                if (index < 0) return false;
                // A retained account writer proves only quiescence for this account.
                // This name-only route has no exact removal operation or credential,
                // photo, SQL/POP and immutable terminal-configuration receipts.
                // Keep the configured row until the operation-bound terminal path can
                // settle and publish all of those receipts together.
                throw new NotSupportedException(
                    "Configured account deletion requires exact-operation credential, photo, SQL/POP, and terminal-configuration receipts.");
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<StoredImapSmtpAccount?> UpdateAsync(
        string accountId,
        Func<StoredImapSmtpAccount, StoredImapSmtpAccount> update,
        CancellationToken cancellationToken, ProviderAccountWriterLease? owner = null, bool replaceWriterGeneration = false)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => UpdateAsyncProfileDocumentCore4(accountId, update, cancellationToken, owner, replaceWriterGeneration), cancellationToken);

    public Task<StoredImapSmtpAccount?> UpdateIdentitySettingsAsync(
        string accountId, string expectedDocumentRevision,
        Func<StoredImapSmtpAccount, StoredImapSmtpAccount> update, CancellationToken cancellationToken)
    {
        if (!IsCanonicalNonemptyGuid(expectedDocumentRevision))
            throw new AccountIdentitySettingsChangedException();
        return ProfileDocumentMutationOwnership.RunAsync(this,
            () => UpdateAsyncProfileDocumentCore4(accountId, update, cancellationToken,
                expectedIdentitySettingsRevision: expectedDocumentRevision), cancellationToken);
    }

    private async Task<StoredImapSmtpAccount?> UpdateAsyncProfileDocumentCore4(
        string accountId,
        Func<StoredImapSmtpAccount, StoredImapSmtpAccount> update,
        CancellationToken cancellationToken, ProviderAccountWriterLease? owner = null, bool replaceWriterGeneration = false,
        string? expectedIdentitySettingsRevision = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(update);
        using var operation = owner?.RetainOperation(Writer, accountId);
        await RequireNoSqlRemovalIntentAsync(accountId, cancellationToken);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var document = await ReadDocumentUnlockedAsync(cancellationToken);
                RequireNoTerminalReceipt(document, accountId);
                if (expectedIdentitySettingsRevision is not null &&
                    !string.Equals(document.DocumentRevision, expectedIdentitySettingsRevision, StringComparison.Ordinal))
                    throw new AccountIdentitySettingsChangedException();
                var accounts = document.Accounts.ToList();
                var index = accounts.FindIndex(account =>
                    string.Equals(account.AccountId, accountId, StringComparison.Ordinal));
                if (index < 0)
                {
                    return null;
                }

                if (accounts[index].PendingRemoval is not null)
                    throw new InvalidOperationException("A pending removal holds ordinary account configuration updates.");
                await RequireNoArchiveRemovalReservationUnlockedAsync(accountId, cancellationToken);

                // The callback receives a detached extension dictionary. Otherwise
                // it could mutate the just-read persisted fields in place before
                // admission compares and carries them forward.
                var callbackAccount = accounts[index].ExtensionData is { } extensionData
                    ? accounts[index] with { ExtensionData = new Dictionary<string, JsonElement>(extensionData) }
                    : accounts[index];
                var updated = update(callbackAccount);
                if (!string.Equals(updated.AccountId, accountId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("An account configuration update cannot change the account ID.");
                }

                updated = AdmitConfigurationWrite(accounts[index], updated, owner, replaceWriterGeneration);
                RequireAdmittedCredentialSelection(accounts, accounts[index], updated);
                if (ReferenceEquals(updated, accounts[index]))
                {
                    return accounts[index];
                }

                accounts[index] = updated;
                await RequireNoSqlRemovalIntentAsync(accountId, cancellationToken);
                await WriteDocumentAsync(document, document with { Accounts = accounts }, cancellationToken);
                return updated;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public ProviderAccountWriterLease? TryAcquireAccountSyncLease(string accountId) => Writer.TryAcquire(accountId);

    public Task<ProviderAccountWriterLease> AcquireAccountSyncLeaseAsync(string accountId, CancellationToken cancellationToken) =>
        Writer.AcquireAsync(accountId, cancellationToken);

    // A probe only. A recovery/lifecycle writer must retain Acquire's returned owner.
    public async Task WaitForAccountSyncQuiescenceAsync(string accountId, CancellationToken cancellationToken)
    {
        await using var owner = await AcquireAccountSyncLeaseAsync(accountId, cancellationToken);
    }

    private async Task<AccountConfigurationDocument> WriteDocumentAsync(
        AccountConfigurationDocument previous,
        AccountConfigurationDocument proposed,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref notificationConfigurationWriteInFlight);
        try
        {
            Interlocked.Increment(ref notificationConfigurationEpoch);
            return await WriteDocumentCoreAsync(previous, proposed, cancellationToken).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref notificationConfigurationWriteInFlight); }
    }

    private async Task<AccountConfigurationDocument> WriteDocumentCoreAsync(
        AccountConfigurationDocument previous,
        AccountConfigurationDocument proposed,
        CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await WriteDocumentAsyncWithOwnedBuffers(previous, proposed, cancellationToken, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        RequirePreservedDocumentState(previous, proposed);
        var published = proposed with
        {
            DocumentRevision = Guid.NewGuid().ToString("N"),
            Accounts = proposed.Accounts.OrderBy(item => item.DisplayName).ToArray()
        };
        if (!ConfigurationDocumentIsValid(published))
            throw new InvalidDataException("The proposed account configuration document is unsupported.");
        var currentPayload = await accountArrayDocumentOwner.ReadForRestoredObservationAsync(cancellationToken);
        RequireCurrentDocumentMatches(previous, currentPayload);
        var archiveReservations = await ReadArchiveReservationsUnlockedAsync(cancellationToken);
        if (archiveReservations.Reservations.Any(reservation =>
                published.Accounts.Any(account => account.AccountId == reservation.AccountId) ||
                published.TerminalRemovalReceipts.Any(receipt =>
                    receipt.AccountId == reservation.AccountId || receipt.OperationId == reservation.OperationId)))
            throw new InvalidDataException(
                "The configuration document conflicts with a retained archive-removal reservation.");
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        // Unexamined remnants from earlier writes stay held for a separately
        // reviewed private-root recovery path. This write owns only its new temp.
        var temporaryPath = Path.Combine(directory, $".mail-accounts.{Guid.NewGuid():N}.tmp");
        var bytes = await accountArrayDocumentOwner.EncryptForPublicationAsync(published, cancellationToken);

        try
        {
            if (bytes.Length > MaximumAccountConfigurationFileBytes)
                throw new InvalidDataException("The account configuration document exceeds its supported size.");
            await using (var streamOwner = OpenPrivateFileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var stream = streamOwner.Actual;
                try
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception body) { streamOwner.RecordBodyFailure(body); throw; }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
            RestrictFilePermissions(path);
            return published;
        }
        catch (Exception body)
        {
            if (ProfileMutationDomain.CurrentPhysicalResources is not null)
                ProfileMutationDomain.RecordCurrentBodyFailure(body);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private async Task<ProfileDocumentPhysicalScope<FileStream>> AcquireProcessLockAsync(CancellationToken cancellationToken)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ||
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()))
            throw new PlatformNotSupportedException("Account configuration ownership is unavailable on this platform.");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var streamOwner = OpenPrivateFileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous | FileOptions.WriteThrough,
                    beforePhysicalRetirement: ProfileMutationDomain.CaptureCurrentLowerPhysicalRetirementGuard());
                var stream = streamOwner.Actual;
                try
                {
                    if (!OperatingSystem.IsWindows())
                    {
                        var result = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                            ? FlockConfigurationAppleMobile(stream.SafeFileHandle, 2 | 4)
                            : FlockConfigurationUnix(stream.SafeFileHandle, 2 | 4);
                        if (result != 0)
                            throw new IOException("Could not acquire mandatory account configuration ownership.", Marshal.GetLastPInvokeError());
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    return streamOwner;
                }
                catch (Exception body)
                {
                    await streamOwner.CloseFailedAcquisitionAsync(body, ordinaryCleanupWasIgnored: true);
                    throw;
                }
            }
            catch (IOException exception) when (IsConfigurationLockContention(exception) && stopwatch.Elapsed < LockTimeout)
            {
                await Task.Delay(LockRetryDelay, cancellationToken);
            }
            catch (IOException exception) when (IsConfigurationLockContention(exception))
            {
                throw new TimeoutException(
                    "Tapal could not safely lock the account configuration. Close other Tapal instances and retry.",
                    exception);
            }
        }
    }

    private static bool IsConfigurationLockContention(IOException error)
    {
        var code = error.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 :
            OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() ? code == 35 : code == 11;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockConfigurationUnix(SafeFileHandle file, int operation);

    [DllImport("__Internal", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockConfigurationAppleMobile(SafeFileHandle file, int operation);

    private async Task<AccountConfigurationDocument> ReadDocumentUnlockedAsync(
        CancellationToken cancellationToken)
    {
        var payload = await accountArrayDocumentOwner.ReadForMutationAsync(cancellationToken);
        var document = payload?.Document ?? EmptyUnprovenDocument();
        if (payload?.IsLegacyArray == true ||
            document.Accounts.Any(account => account.WriterGeneration is null))
        {
            var accounts = document.Accounts.Select(account => account.WriterGeneration is null
                ? account with { WriterGeneration = Guid.NewGuid().ToString("N") } : account).ToArray();
            document = await WriteDocumentAsync(document, document with { Accounts = accounts }, cancellationToken);
        }
        return document;
    }

    private async Task<IReadOnlyList<StoredImapSmtpAccount>> ReadUnlockedAsync(
        CancellationToken cancellationToken) => (await ReadIdentitySettingsUnlockedAsync(cancellationToken)).Accounts;

    private async Task<AccountIdentitySettingsRead> ReadIdentitySettingsUnlockedAsync(CancellationToken cancellationToken)
    {
        var document = await ReadDocumentUnlockedAsync(cancellationToken);
        // Legacy restored-secret markers are effective holds without rotating a
        // generation or persisting a new hold while only the JSON lock is held.
        var accounts = document.Accounts.Select(account => IsConnectionVerificationHeld(account)
            ? account with { Health = ConnectionVerificationHoldHealth(account) } : account).ToArray();
        return new(accounts, document.DocumentRevision);
    }

    private static bool AccountsAreValid(StoredImapSmtpAccount[] accounts) =>
        accounts.All(account => account is not null && !string.IsNullOrWhiteSpace(account.AccountId) &&
            (account.WriterGeneration is null || Guid.TryParseExact(account.WriterGeneration, "N", out _)) &&
            (account.SoundOverride is null || account.SoundOverride.IsValid) &&
            RecipientDefaultsAreValid(account) &&
            (account.SpecialFolderBaseline is null ||
             account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.ExistingInstall ||
             account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall) &&
            PendingRemovalIsValid(account) &&
            (account.AccountIncarnationId is null || IsCanonicalAccountIncarnationId(account.AccountIncarnationId)) &&
            (account.ProviderProfileId != "microsoft-graph" || account.AccountIncarnationId is null ||
             account.MicrosoftPrincipal is not null) &&
            (account.MicrosoftPrincipal is null ||
             (account.ProviderProfileId == "microsoft-graph" && account.AccountIncarnationId is not null &&
              Guid.TryParseExact(account.MicrosoftPrincipal.TenantId, "D", out var tenant) && tenant != Guid.Empty &&
              account.MicrosoftPrincipal.TenantId == tenant.ToString("D") &&
              Guid.TryParseExact(account.MicrosoftPrincipal.UserObjectId, "D", out var user) && user != Guid.Empty &&
              account.MicrosoftPrincipal.UserObjectId == user.ToString("D") &&
              account.MicrosoftPrincipal.Issuer == $"https://login.microsoftonline.com/{tenant:D}/v2.0")) &&
            (account.GooglePrincipal is null ||
             (account.ProviderProfileId == "gmail" && account.AccountIncarnationId is not null &&
              account.GooglePrincipal.IsValid)) &&
            (account.ProviderProfileId != "gmail" || account.AccountIncarnationId is null ||
             account.GooglePrincipal is not null)) &&
        accounts.Select(account => account.AccountId).Distinct(StringComparer.Ordinal).Count() == accounts.Length &&
        accounts.Where(account => account.PendingRemoval is not null).Select(account => account.PendingRemoval!.OperationId)
            .Distinct().Count() == accounts.Count(account => account.PendingRemoval is not null) &&
        accounts.Where(account => account.AccountIncarnationId is not null).Select(account => account.AccountIncarnationId)
            .Distinct(StringComparer.Ordinal).Count() == accounts.Count(account => account.AccountIncarnationId is not null);

    private static bool IsCanonicalAccountIncarnationId(string value) =>
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private static ProfileDocumentPhysicalScope<FileStream> OpenPrivateFileStream(
        string filePath,
        FileMode mode,
        FileAccess access,
        FileShare share,
        int bufferSize,
        FileOptions options,
        Action? beforePhysicalRetirement = null)
    {
        var owner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
            new FileStream(filePath, mode, access, share, bufferSize, options), beforePhysicalRetirement);
        try
        {
            RestrictFilePermissions(filePath);
            return owner;
        }
        catch (Exception body)
        {
            owner.RecordBodyFailure(body);
            try { owner.Dispose(); }
            catch when (ProfileMutationDomain.CurrentPhysicalResources is null) { }
            throw;
        }
    }

    private static void RestrictFilePermissions(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public static ImapSmtpAccountSettings ToSettings(StoredImapSmtpAccount account) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            Imap: new MailServerEndpoint(account.ImapHost, account.ImapPort, account.ImapSecurity),
            Smtp: new MailServerEndpoint(account.SmtpHost, account.SmtpPort, account.SmtpSecurity),
            Pop3: null,
            Credential: new MailCredentialReference(
                account.AuthenticationKind,
                account.CredentialUserName,
                account.SecretName),
            PreferPop3Import: false,
            MaxMessagesPerFolder: account.MaxMessagesPerFolder)
        {
            WriterGeneration = account.WriterGeneration,
            AccountIncarnationId = account.AccountIncarnationId,
            InitialSpecialFolderPolicy = account.InitialSpecialFolderChoice ?? account.SpecialFolderBaseline ?? MailSpecialFolderViewPolicy.ExistingInstall,
            InitialSpecialFolderBaselineNewInstall = account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall
        };

    public static AccountProfile ToAccountProfile(StoredImapSmtpAccount account)
    {
        var syncPolicy = account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy with
        {
            HeaderBatchSize = account.MaxMessagesPerFolder,
            BodyDownloadLimitPerFolder = account.DownloadBodies ? 250 : 0,
            DownloadBodies = account.DownloadBodies
        };
        var identities = account.Identities is { Count: > 0 }
            ? account.Identities
            :
            [
                new MailIdentity(
                    Id: $"{account.AccountId}:primary",
                    AccountId: account.AccountId,
                    EmailAddress: account.EmailAddress,
                    DisplayName: account.DisplayName,
                    SignatureHtml: null)
            ];

        var providerKind = account.ProviderProfileId switch
        {
            "gmail" => MailProviderKind.Gmail,
            "microsoft-graph" or "godaddy-microsoft-365" => MailProviderKind.MicrosoftGraph,
            _ => MailProviderKind.ImapSmtp
        };
        var incoming = account.ProviderProfileId switch
        {
            "gmail" => new IncomingServerConfig("gmail.googleapis.com", 443, "TLS", "Gmail API"),
            "microsoft-graph" => new IncomingServerConfig("graph.microsoft.com", 443, "TLS", "Microsoft Graph"),
            _ => new IncomingServerConfig(
                account.ImapHost,
                account.ImapPort,
                account.ImapSecurity.ToString(),
                "IMAP")
        };
        var outgoing = account.ProviderProfileId switch
        {
            "gmail" => new OutgoingServerConfig("gmail.googleapis.com", 443, "TLS", RequiresAuthentication: true),
            "microsoft-graph" => new OutgoingServerConfig("graph.microsoft.com", 443, "TLS", RequiresAuthentication: true),
            _ => new OutgoingServerConfig(
                account.SmtpHost,
                account.SmtpPort,
                account.SmtpSecurity.ToString(),
                RequiresAuthentication: true)
        };
        var scopes = account.ProviderProfileId switch
        {
            "gmail" => GmailOAuthScopes,
            "microsoft-graph" => MicrosoftOAuthScopes,
            _ => []
        };

        return new AccountProfile(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            ProviderKind: providerKind,
            SetupFlow: account.AuthenticationKind switch
            {
                MailAuthenticationKind.OAuth2Bearer => AccountSetupFlow.OAuth,
                MailAuthenticationKind.AppPassword => AccountSetupFlow.AppPassword,
                _ => AccountSetupFlow.ManualPassword
            },
            Incoming: incoming,
            Outgoing: outgoing,
            Identities: identities,
            Aliases: account.Aliases ?? [],
            Credential: new ProviderCredentialRef(
                account.AuthenticationKind,
                account.CredentialUserName,
                account.SecretName,
                Scopes: scopes,
                ExpiresAt: null),
            SyncPolicy: syncPolicy,
            Health: account.Health ?? ProductionDefaults.NotConfiguredHealth);
    }
    private async Task<AccountConfigurationDocument> WriteDocumentAsyncWithOwnedBuffers(
        AccountConfigurationDocument previous, AccountConfigurationDocument proposed,
        CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        RequirePreservedDocumentState(previous, proposed);
        var published = proposed with
        {
            DocumentRevision = Guid.NewGuid().ToString("N"),
            Accounts = proposed.Accounts.OrderBy(item => item.DisplayName).ToArray()
        };
        if (!ConfigurationDocumentIsValid(published))
            throw new InvalidDataException("The proposed account configuration document is unsupported.");
        var currentPayload = await accountArrayDocumentOwner.ReadForRestoredObservationAsync(cancellationToken);
        RequireCurrentDocumentMatches(previous, currentPayload);
        var archiveReservations = await ReadArchiveReservationsUnlockedAsync(cancellationToken);
        if (archiveReservations.Reservations.Any(reservation =>
                published.Accounts.Any(account => account.AccountId == reservation.AccountId) ||
                published.TerminalRemovalReceipts.Any(receipt =>
                    receipt.AccountId == reservation.AccountId || receipt.OperationId == reservation.OperationId)))
            throw new InvalidDataException(
                "The configuration document conflicts with a retained archive-removal reservation.");
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        // Unexamined remnants from earlier writes stay held for a separately
        // reviewed private-root recovery path. This write owns only its new temp.
        var temporaryPath = Path.Combine(directory, $".mail-accounts.{Guid.NewGuid():N}.tmp");
        var bytes = await accountArrayDocumentOwner.EncryptForPublicationAsync(published, cancellationToken, buffers);

        try
        {
            if (bytes.Length > MaximumAccountConfigurationFileBytes)
                throw new InvalidDataException("The account configuration document exceeds its supported size.");
            await using (var streamOwner = OpenPrivateFileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var stream = streamOwner.Actual;
                try
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception body) { streamOwner.RecordBodyFailure(body); throw; }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
            RestrictFilePermissions(path);
            return published;
        }
        catch (Exception body)
        {
            if (ProfileMutationDomain.CurrentPhysicalResources is not null)
                ProfileMutationDomain.RecordCurrentBodyFailure(body);
            buffers.RecordBodyFailure(body);
            throw;
        }
        finally
        {
            buffers.Clear(bytes);
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

}
