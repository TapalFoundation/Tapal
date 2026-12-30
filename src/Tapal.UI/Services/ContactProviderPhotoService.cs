using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.App.Services;

public interface IContactProviderPhotoService
{
    Task<ContactProviderPhotoResult> CacheProviderPhotoAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken);

    Task<ContactPhotoPointerUpdateResult> TryPublishCachedPhotoAsync(
        Contact expectedContact,
        string cachedPhotoUri,
        CancellationToken cancellationToken) =>
        Task.FromException<ContactPhotoPointerUpdateResult>(new NotSupportedException("Conditional cached-photo publication is unavailable."));

    bool IsCachedProviderPhotoUri(string? photoUri);

    Task<ContactProviderPhotoPruneResult> PruneExpiredCachedPhotosAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken);

    Task<ContactProviderPhotoPruneResult> PruneAccountCachedPhotosAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task<ContactProviderPhotoPruneResult> ResumePendingAccountPhotoCleanupAsync(
        CancellationToken cancellationToken) =>
        Task.FromResult(new ContactProviderPhotoPruneResult(0, 0));
}

/// <summary>
/// Optional exact-operation photo-root preparation. Capability admission must
/// happen before an account-removal service starts persistent checkpoints.
/// </summary>
public interface IOperationBoundContactPhotoCleanupService
{
    bool SupportsOperationBoundPreparation { get; }

    Task<ContactProviderPhotoCleanupPreparationReceipt> PrepareAccountPhotoCleanupForOperationAsync(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken);
}

public sealed record ContactProviderPhotoResult(
    bool Succeeded,
    string StatusText,
    string Detail,
    string RecoveryAction,
    string? CachedPhotoUri,
    bool CanRetry);

public sealed record ContactProviderPhotoPruneResult(
    int RemovedPhotos,
    int RemovedMetadataFiles,
    bool CleanupIncomplete = false,
    int RemainingFiles = 0);

/// <summary>
/// A durable cache-root admission marker for one SQL removal intent. This is a
/// held checkpoint, not proof that contact pointers or cached files were removed.
/// </summary>
public sealed record ContactProviderPhotoCleanupPreparationReceipt(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    ContactProviderPhotoCleanupHold HeldStage);

public enum ContactProviderPhotoCleanupHold
{
    SqlPointerAndOperationBoundPhotoPruneRequired
}

public sealed partial class ContactProviderPhotoService : IContactProviderPhotoService,
    IOperationBoundContactPhotoCleanupService
{
    private const int MaxPhotoBytes = 5 * 1024 * 1024;
    private const long MaxAccountCacheBytes = 128L * 1024 * 1024;
    private const int MaxContactGenerations = 4;
    private const string CacheFolderName = "contact-photos";
    private const string RemovalMarkerName = ".tapal-removal-pending";
    private const string RemovalTombstonePrefix = ".removed-";
    private const string OperationRemovalIntentPrefix = "v2:";
    private static readonly SemaphoreSlim CacheMutationGate = new(1, 1);
    private static readonly TimeSpan DefaultPhotoCacheMaxAge = TimeSpan.FromDays(90);
    private static readonly JsonSerializerOptions CacheMetadataJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly IGmailContactPhotoClient gmailClient;
    private readonly ISecretStore secretStore;
    private readonly IPlatformServices platformServices;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;
    private readonly ILocalMailStore? localStore;
    private readonly AccountConfigurationStore? configurationStore;

    // SQL evidence alone cannot admit a photo-root hold while the private
    // decision and terminal account-removal custody protocols are unavailable.
    public bool SupportsOperationBoundPreparation => false;

    public ContactProviderPhotoService(
        IGmailContactPhotoClient gmailClient,
        IGraphContactPhotoClient graphClient,
        ISecretStore secretStore,
        IPlatformServices platformServices,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null,
        ILocalMailStore? localStore = null,
        AccountConfigurationStore? configurationStore = null)
    {
        this.gmailClient = gmailClient;
        ArgumentNullException.ThrowIfNull(graphClient);
        this.secretStore = secretStore;
        this.platformServices = platformServices;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
        this.localStore = localStore;
        this.configurationStore = configurationStore;
    }

    public bool IsCachedProviderPhotoUri(string? photoUri)
    {
        if (string.IsNullOrWhiteSpace(photoUri)) return false;
        try
        {
            if (!Path.IsPathFullyQualified(photoUri) ||
                photoUri.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return false;
            var path = Path.GetFullPath(photoUri);
            // The published form is a direct child of a direct hashed account
            // directory. Reject dot segments and other noncanonical spellings
            // before filesystem access, since a symlink followed by ".." can
            // resolve differently from lexical path normalization.
            if (!string.Equals(path, photoUri, StringComparison.Ordinal)) return false;
            var accountDirectory = Path.GetDirectoryName(path);
            if (accountDirectory is null ||
                !string.Equals(Path.GetDirectoryName(accountDirectory), Path.GetFullPath(CacheRoot()),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !IsLowerHex(Path.GetFileName(accountDirectory), 64) ||
                !IsPublishedPhotoFileName(Path.GetFileName(path)) ||
                !Directory.Exists(CacheRoot()) || IsReparsePoint(CacheRoot()) ||
                !Directory.Exists(accountDirectory) || IsReparsePoint(accountDirectory) ||
                !File.Exists(path) || IsReparsePoint(path) ||
                new FileInfo(path).Length is <= 0 or > MaxPhotoBytes) return false;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or
               PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task<ContactPhotoPointerUpdateResult> TryPublishCachedPhotoAsync(
        Contact expectedContact,
        string cachedPhotoUri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedContact);
        cancellationToken.ThrowIfCancellationRequested();
        if (LegacySamplePimIdentity.IsContactCandidate(expectedContact))
            return ContactPhotoPointerUpdateResult.SourceHeld;
        return await RunProfilePhotoMutationOrOriginalAsync(async () =>
        {
        if (!IsCachedProviderPhotoUri(cachedPhotoUri))
            return ContactPhotoPointerUpdateResult.StagedPhotoUnavailable;
        if (configurationStore is null || localStore is null ||
            !TryCaptureGmailContact(expectedContact, out var capturedContact))
            return ContactPhotoPointerUpdateResult.SourceHeld;

        ProviderAccountWriterLease? owner;
        try
        {
            owner = configurationStore.TryAcquireAccountSyncLease(capturedContact.SourceAccountId!);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ContactPhotoPointerUpdateResult.SourceHeld;
        }
        if (owner is null) return ContactPhotoPointerUpdateResult.SourceHeld;
        await using (owner)
        {
            return await RunProfilePhotoAccountOperationOrOriginalAsync(owner, configurationStore,
                capturedContact.SourceAccountId!, async () =>
            {
            // The account owner precedes the cache lock, matching account-removal
            // ordering. Keep both through the exact conditional SQL pointer write.
            await CacheMutationGate.WaitAsync(cancellationToken);
            try
            {
                await using var cacheFileLock = await AcquireCacheFileLockAsync(cancellationToken);
                using var cacheExecution = cacheFileLock is ProfileOwnedDatabaseLease actualOwnedCache
                    ? actualOwnedCache.EnterExecution() : null;
                if (!IsCachedProviderPhotoUri(cachedPhotoUri))
                    return ContactPhotoPointerUpdateResult.StagedPhotoUnavailable;
                var metadata = await ReadCacheMetadataAsync(cachedPhotoUri, cancellationToken);
                if (metadata is null || !await HasVerifiedPhotoContentAsync(cachedPhotoUri, metadata, cancellationToken) ||
                    !string.Equals(metadata.ContactId, capturedContact.Id, StringComparison.Ordinal) ||
                    !string.Equals(metadata.AccountId, capturedContact.SourceAccountId, StringComparison.Ordinal) ||
                    !string.Equals(metadata.ExternalUid, capturedContact.ExternalUid, StringComparison.Ordinal) ||
                    !MetadataBelongsToDirectory(metadata, Path.GetDirectoryName(cachedPhotoUri)!) ||
                    HasDirectoryEntry(TombstonePath(AccountCacheSegment(metadata.AccountId))))
                    return ContactPhotoPointerUpdateResult.SourceHeld;

                var currentAccount = await ReadCurrentGmailPhotoSourceAsync(capturedContact, null, cancellationToken);
                if (currentAccount is null || metadata.ProviderProfileId != GmailProvider.Descriptor.Id ||
                    metadata.AccountIncarnationId != currentAccount.AccountIncarnationId ||
                    metadata.WriterGeneration != currentAccount.WriterGeneration ||
                    metadata.ProviderPrincipalWitness != capturedContact.ProviderPrincipalWitness ||
                    metadata.SourcePhotoUri != capturedContact.PhotoUri)
                    return ContactPhotoPointerUpdateResult.SourceHeld;

                // SQL compares the entire observed card, including the Google
                // principal witness. An exception after its commit is uncertain;
                // the staged image and metadata remain available for review.
                return await localStore.TryReplaceContactPhotoAsync(
                    capturedContact, cachedPhotoUri, cancellationToken);
            }
            finally
            {
                CacheMutationGate.Release();
            }
            });
        }
        }, cancellationToken);
    }

    public async Task<ContactProviderPhotoResult> CacheProviderPhotoAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentNullException.ThrowIfNull(account);
        cancellationToken.ThrowIfCancellationRequested();
        if (LegacySamplePimIdentity.IsContactCandidate(contact) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(account.AccountId))
            return PhotoSourceHold("This contact or account ID needs legacy sample review. No provider photo request was sent.");
        if (account.ProviderProfileId == GraphProvider.Descriptor.Id)
            return PhotoSourceHold(
                "Microsoft Graph photo fetch is held because this contact has no verified tenant/user and provider-resource ownership witness. No provider photo request was sent.");
        if (account.ProviderProfileId != GmailProvider.Descriptor.Id ||
            account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer)
            return PhotoSourceHold("Choose a verified native Gmail connection before fetching a provider photo. No provider photo request was sent.");
        if (configurationStore is null || localStore is null ||
            localStore is not IAccountRemovalSqlIntentStore ||
            !TryCaptureGmailContact(contact, out var capturedContact))
            return PhotoSourceHold("The current Gmail connection and linked contact cannot be verified. No provider photo request was sent.");

        return await RunProfilePhotoMutationOrOriginalAsync(async () =>
        {
        ProviderAccountWriterLease? owner;
        try
        {
            owner = configurationStore.TryAcquireAccountSyncLease(account.AccountId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return PhotoSourceHold("Account ownership is unavailable. No provider photo request was sent.");
        }
        if (owner is null)
            return PhotoSourceHold("Another account operation is in progress. No provider photo request was sent.");

        string? stagedPath = null;
        try
        {
            await using (owner)
            {
                return await RunProfilePhotoAccountOperationOrOriginalAsync(owner, configurationStore,
                    account.AccountId, async () =>
                {
                var currentAccount = await ReadCurrentGmailPhotoSourceAsync(capturedContact, account, cancellationToken);
                if (currentAccount is null)
                    return PhotoSourceHold("The Gmail account or linked contact changed before the photo request. Refresh both and review again.");

                string? token;
                try
                {
                    HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
                    token = oauthAccessTokenProvider is null
                        ? await secretStore.ReadAsync(currentAccount.SecretName, cancellationToken)
                        : await oauthAccessTokenProvider.GetAccessTokenAsync(
                            currentAccount.ProviderProfileId, currentAccount.SecretName, cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return PhotoSourceHold("The provider session refresh timed out before a photo request could be confirmed. Review the account before trying again.");
                }
                catch (MobileOAuthProviderUnavailableException) when (HostOAuthInteractiveCapability.IsMobileUnavailable)
                {
                    return new ContactProviderPhotoResult(false, "Contact photo unavailable on this mobile build",
                        HostOAuthInteractiveCapability.MobileProviderAccessUnavailableMessage,
                        "Use Tapal on a supported desktop host until mobile provider access is available.", null, false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    return new ContactProviderPhotoResult(false, "Contact photo fetch needs reconnect",
                        "The saved provider session could not be refreshed.",
                        "Reconnect this account in Settings > Accounts, then fetch the provider photo again.", null, false);
                }
                if (string.IsNullOrWhiteSpace(token))
                    return new ContactProviderPhotoResult(false, "Contact photo fetch needs reconnect",
                        "The verified Gmail account has no available OAuth token.",
                        "Reconnect this account in Settings > Accounts, then fetch the provider photo again.", null, false);

                try
                {
                    currentAccount = await ReadCurrentGmailPhotoSourceAsync(capturedContact, account, cancellationToken);
                    if (currentAccount is null)
                        return PhotoSourceHold("The Gmail account or linked contact changed while its session was refreshed. No photo request was sent.");

                    var download = await gmailClient.DownloadContactPhotoAsync(
                        ToGmailSettings(currentAccount), token, capturedContact, cancellationToken);
                    if (download.Bytes.Length == 0)
                        return new ContactProviderPhotoResult(false, "Contact photo unavailable",
                            "Provider returned an empty photo response.",
                            "Keep the initials avatar or refresh contacts before trying again.", null, true);
                    if (download.Bytes.Length > MaxPhotoBytes)
                        return new ContactProviderPhotoResult(false, "Contact photo too large",
                            $"Provider photo is {download.Bytes.Length.ToString("N0")} bytes; Tapal caches contact photos up to 5 MB.",
                            "Keep the initials avatar. Large provider photos are not cached locally.", null, false);

                    // Own the admitted bytes even if another client retained its array.
                    var photoBytes = download.Bytes.ToArray();
                    try
                    {
                        var contentType = ContactPhotoImageAdmission.Admit(photoBytes, download.ContentType);
                        currentAccount = await ReadCurrentGmailPhotoSourceAsync(capturedContact, account, cancellationToken);
                        if (currentAccount is null)
                            return PhotoSourceHold("The Gmail account or linked contact changed while the photo was downloaded. No local photo was published.");
                        var cachedPath = await SavePhotoAsync(capturedContact, currentAccount,
                            new ContactPhotoDownload(photoBytes, contentType), cancellationToken);
                        stagedPath = cachedPath;
                        if (await ReadCurrentGmailPhotoSourceAsync(capturedContact, account, cancellationToken) is null)
                            return PhotoSourceHold("The photo was staged, but its account or contact changed before publication. The staged file was retained for review.", cachedPath);
                        return new ContactProviderPhotoResult(true, "Contact photo cached",
                            $"Cached provider photo for {capturedContact.DisplayName} from {currentAccount.DisplayName}.",
                            "The local photo is ready for the contact update. Provider address books and mail were not changed.",
                            cachedPath, false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(photoBytes);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return PhotoSourceHold(stagedPath is null
                        ? "The photo fetch or source check timed out. No contact photo pointer was updated by this request. Review before retrying."
                        : "The photo was staged, but final source ownership timed out. The staged file was retained for review.",
                        stagedPath);
                }
                catch (ContactPhotoSizeExceededException)
                {
                    return new ContactProviderPhotoResult(false, "Contact photo too large",
                        "Provider photo exceeds Tapal's 5 MB download limit.",
                        "Keep the initials avatar. Large provider photos are not cached locally.", null, false);
                }
                catch (ContactPhotoContentRejectedException)
                {
                    return new ContactProviderPhotoResult(false, "Contact photo unsupported",
                        "Provider returned content that Tapal could not confirm as a supported image.",
                        "Keep the current avatar or refresh contacts before trying again.", null, false);
                }
                catch (ContactPhotoCacheCapacityException)
                {
                    return new ContactProviderPhotoResult(false, "Contact photo cache is full",
                        "Tapal could not safely add another cached photo for this account or contact.",
                        "Keep the current avatar. Old unused generations can be retired after their grace period.", null, false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (stagedPath is not null)
                        return PhotoSourceHold("The photo was staged, but its current source could not be verified. The staged file was retained for review.", stagedPath);
                    var recovery = ClassifyRecovery(exception.Message);
                    return new ContactProviderPhotoResult(false, recovery.StatusText,
                        "Tapal could not verify the photo fetch or current account/contact state.",
                        recovery.RecoveryAction, null, recovery.CanRetry);
                }
                });
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return PhotoSourceHold(stagedPath is null
                ? "The current Gmail account or linked contact check timed out. Review both before fetching a photo."
                : "The photo was staged, but final source ownership timed out. The staged file was retained for review.",
                stagedPath);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return PhotoSourceHold(stagedPath is null
                ? "The current Gmail account or linked contact could not be read safely. Review both before fetching a photo."
                : "The photo was staged, but final source ownership could not be confirmed. The staged file was retained for review.",
                stagedPath);
        }
        }, cancellationToken);
    }

    private static ContactProviderPhotoResult PhotoSourceHold(string detail, string? stagedPath = null) =>
        new(false, "Contact photo source held", detail,
            stagedPath is null
                ? "Refresh the account and linked contact from the verified Google sign-in before fetching again."
                : "The staged photo remains on disk. Review the current account and contact before another fetch or pointer update.",
            stagedPath, false);

    private static bool TryCaptureGmailContact(Contact contact, out Contact captured)
    {
        captured = contact;
        if (string.IsNullOrWhiteSpace(contact.Id) || contact.Id.Length > 4096 ||
            contact.EmailAddresses is null || contact.EmailAddresses.Count > 256 ||
            string.IsNullOrWhiteSpace(contact.SourceAccountId) ||
            string.IsNullOrWhiteSpace(contact.PhotoUri) || contact.PhotoUri.Length > 4096 ||
            contact.ProviderPrincipalWitness is not { } witness || !witness.IsValidFor(contact))
            return false;
        captured = contact with { EmailAddresses = contact.EmailAddresses.ToArray() };
        return true;
    }

    private async Task<StoredImapSmtpAccount?> ReadCurrentGmailPhotoSourceAsync(
        Contact capturedContact,
        StoredImapSmtpAccount? reviewedAccount,
        CancellationToken cancellationToken)
    {
        var accountId = capturedContact.SourceAccountId;
        if (LegacySamplePimIdentity.IsContactCandidate(capturedContact) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(accountId)) return null;
        if (configurationStore is null || localStore is not IAccountRemovalSqlIntentStore intents ||
            string.IsNullOrWhiteSpace(accountId)) return null;
        if (await intents.ObserveAccountRemovalSqlIntentAsync(accountId, cancellationToken) is not null)
            return null;
        var current = (await configurationStore.ListAsync(cancellationToken))
            .SingleOrDefault(item => string.Equals(item.AccountId, accountId, StringComparison.Ordinal));
        if (current is null || !IsVerifiedGmailConnection(current) ||
            (reviewedAccount is not null && !SameGmailConnection(reviewedAccount, current)))
            return null;
        var localAccount = (await localStore.ListAccountsAsync(cancellationToken))
            .SingleOrDefault(item => string.Equals(item.Id, accountId, StringComparison.Ordinal));
        if (localAccount?.ProviderKind != MailProviderKind.Gmail || !localAccount.IsEnabled ||
            localAccount.AccountIncarnationId != current.AccountIncarnationId ||
            localAccount.PrimaryAddress != current.EmailAddress)
            return null;
        var persisted = await localStore.ReadContactAsync(capturedContact.Id, cancellationToken);
        if (persisted is null || LegacySamplePimIdentity.IsContactCandidate(persisted) ||
            !SameContactSnapshot(capturedContact, persisted) ||
            !GmailWitnessMatches(capturedContact, current))
            return null;
        return current;
    }

    private static bool IsVerifiedGmailConnection(StoredImapSmtpAccount account) =>
        account.ProviderProfileId == GmailProvider.Descriptor.Id &&
        account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer &&
        account.GooglePrincipal?.IsValid == true &&
        Guid.TryParseExact(account.AccountIncarnationId, "N", out var incarnation) &&
        incarnation != Guid.Empty &&
        Guid.TryParseExact(account.WriterGeneration, "N", out var generation) &&
        generation != Guid.Empty &&
        !AccountConfigurationStore.IsConnectionVerificationHeld(account) &&
        account.SyncPolicy?.IsEnabled != false;

    private static bool SameGmailConnection(StoredImapSmtpAccount reviewed, StoredImapSmtpAccount current) =>
        reviewed.ProviderProfileId == current.ProviderProfileId &&
        reviewed.AuthenticationKind == current.AuthenticationKind &&
        reviewed.AccountId == current.AccountId &&
        reviewed.EmailAddress == current.EmailAddress &&
        reviewed.SecretName == current.SecretName &&
        reviewed.WriterGeneration == current.WriterGeneration &&
        reviewed.AccountIncarnationId == current.AccountIncarnationId &&
        reviewed.GooglePrincipal == current.GooglePrincipal;

    private static bool GmailWitnessMatches(Contact contact, StoredImapSmtpAccount account) =>
        contact.ProviderPrincipalWitness is { } witness && witness.IsValidFor(contact) &&
        witness.AccountId == account.AccountId &&
        witness.AccountIncarnationId == account.AccountIncarnationId &&
        witness.Issuer == account.GooglePrincipal?.Issuer &&
        witness.Subject == account.GooglePrincipal.Subject;

    private static bool SameContactSnapshot(Contact first, Contact second) =>
        first.Id == second.Id && first.DisplayName == second.DisplayName &&
        first.Organization == second.Organization && first.Notes == second.Notes &&
        first.IsFavorite == second.IsFavorite && first.ExternalUid == second.ExternalUid &&
        first.PhotoUri == second.PhotoUri && first.SourceAccountId == second.SourceAccountId &&
        first.ProviderPrincipalWitness == second.ProviderPrincipalWitness &&
        first.EmailAddresses is not null && second.EmailAddresses is not null &&
        first.EmailAddresses.SequenceEqual(second.EmailAddresses, StringComparer.Ordinal);

    public async Task<ContactProviderPhotoPruneResult> PruneExpiredCachedPhotosAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken)
    {
        if (maxAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge));
        }

        return await RunProfilePhotoMutationOrOriginalAsync(async () =>
        {
        await CacheMutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var cacheFileLock = await AcquireCacheFileLockAsync(cancellationToken);
            using var cacheExecution = cacheFileLock is ProfileOwnedDatabaseLease actualOwnedCache
                ? actualOwnedCache.EnterExecution() : null;
            return await PruneExpiredCachedPhotosCoreAsync(maxAge, cancellationToken);
        }
        finally
        {
            CacheMutationGate.Release();
        }
        }, cancellationToken);
    }

    private async Task<ContactProviderPhotoPruneResult> PruneExpiredCachedPhotosCoreAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken,
        string? onlyDirectory = null)
    {
        var root = CacheRoot();
        var rootPresence = ObserveAgePrunePath(root);
        if (rootPresence == AgePrunePathPresence.Absent)
            return new ContactProviderPhotoPruneResult(0, 0);
        if (rootPresence == AgePrunePathPresence.Unknown || !Directory.Exists(root))
            return new ContactProviderPhotoPruneResult(0, 0, CleanupIncomplete: true, RemainingFiles: 1);
        if (IsReparsePoint(root))
            return new ContactProviderPhotoPruneResult(0, 0, CleanupIncomplete: true, RemainingFiles: 1);

        // Age pruning is not an operation-bound remover. A retained root
        // removal marker must never be consumed through its transient SQL
        // reference check, even after PIM rows have been deleted.
        var rootIntents = await ReadAgePruneRootIntentsAsync(root, cancellationToken);
        if (rootIntents.HoldAll)
            return new ContactProviderPhotoPruneResult(0, 0, CleanupIncomplete: true, RemainingFiles: 1);

        var cutoffUtc = DateTimeOffset.UtcNow.Subtract(maxAge);
        var removedPhotos = 0;
        var removedMetadata = 0;
        var incomplete = false;
        var remaining = 0;
        IEnumerable<string> directories = onlyDirectory is null
            ? Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly)
            : [onlyDirectory];
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsOwnedCacheDirectory(directory))
            {
                incomplete = true;
                remaining++;
                continue;
            }
            var directoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
            if (rootIntents.AccountSegments.Contains(directoryName) ||
                HasAgePruneDirectoryMarker(directory))
            {
                incomplete = true;
                remaining++;
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .OrderBy(file => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Path.GetFileName(file) == RemovalMarkerName || IsReparsePoint(file))
                {
                    if (IsReparsePoint(file))
                    {
                        incomplete = true;
                        remaining++;
                    }

                    continue;
                }

                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    var photoPath = file[..^".json".Length];
                    var photoPresence = ObserveAgePrunePath(photoPath);
                    if (photoPresence == AgePrunePathPresence.Unknown)
                    {
                        incomplete = true;
                        remaining++;
                        continue;
                    }
                    if (photoPresence == AgePrunePathPresence.Present && !File.Exists(photoPath))
                    {
                        // A directory or an uncertain regular-file observation is
                        // not proof that the companion photo has gone away.
                        incomplete = true;
                        remaining++;
                        continue;
                    }
                    if (photoPresence == AgePrunePathPresence.Absent)
                    {
                        if (HasDirectoryEntry(photoPath) || HasAtomicPhotoTemporaryEntries(photoPath))
                        {
                            incomplete = true;
                            remaining++;
                            continue;
                        }
                        var metadata = await ReadCacheMetadataAsync(photoPath, cancellationToken);
                        if (metadata is null || !MetadataBelongsToDirectory(metadata, directory) ||
                            AgePruneDirectoryHeldForRemoval(directory, metadata, rootIntents))
                        {
                            incomplete = true;
                            remaining++;
                            continue;
                        }

                        var metadataReferenced = await IsReferencedAsync(photoPath, cancellationToken);
                        if (metadataReferenced is null)
                        {
                            incomplete = true;
                            remaining++;
                        }
                        else if (metadataReferenced.Value)
                        {
                            incomplete = true;
                            remaining++;
                        }
                        else if (TryDelete(file))
                        {
                            removedMetadata++;
                        }
                        else if (ObserveAgePrunePath(file) != AgePrunePathPresence.Absent)
                        {
                            incomplete = true;
                            remaining++;
                        }
                    }

                    continue;
                }

                var isTemporary = TryGetAtomicPhotoTemporaryTarget(file, out var targetPhotoPath);
                var photoMetadata = await ReadCacheMetadataAsync(
                    isTemporary ? targetPhotoPath : file, cancellationToken);
                if (photoMetadata is null || !MetadataBelongsToDirectory(photoMetadata, directory) ||
                    AgePruneDirectoryHeldForRemoval(directory, photoMetadata, rootIntents))
                {
                    incomplete = true;
                    remaining++;
                    continue;
                }

                if (photoMetadata.CachedAtUtc > cutoffUtc)
                {
                    continue;
                }

                if (!await HasVerifiedPhotoContentAsync(file, photoMetadata, cancellationToken))
                {
                    incomplete = true;
                    remaining++;
                    continue;
                }

                var referenced = await IsReferencedAsync(file, cancellationToken);
                if (referenced is null)
                {
                    incomplete = true;
                    remaining++;
                    continue;
                }

                if (referenced.Value)
                {
                    remaining++;
                    continue;
                }

                if (TryDelete(file))
                {
                    removedPhotos++;
                    if (!isTemporary)
                    {
                        if (TryDelete(MetadataPath(file)))
                        {
                            removedMetadata++;
                        }
                        else if (ObserveAgePrunePath(MetadataPath(file)) != AgePrunePathPresence.Absent)
                        {
                            incomplete = true;
                            remaining++;
                        }
                    }
                }
                else if (ObserveAgePrunePath(file) != AgePrunePathPresence.Absent)
                {
                    incomplete = true;
                    remaining++;
                }
            }
        }

        return new ContactProviderPhotoPruneResult(removedPhotos, removedMetadata, incomplete, remaining);
    }

    private enum AgePrunePathPresence
    {
        Present,
        Absent,
        Unknown
    }

    // File.Exists/Directory.Exists report false for some access and I/O failures.
    // Only an exact missing-entry exception can settle an age-prune
    // candidate as absent; uncertainty must remain visible in the result.
    private static AgePrunePathPresence ObserveAgePrunePath(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return AgePrunePathPresence.Present;
        }
        catch (FileNotFoundException)
        {
            return AgePrunePathPresence.Absent;
        }
        catch (DirectoryNotFoundException)
        {
            // A missing parent and a wrong-type ancestor are not distinguishable
            // here. Neither establishes that this exact cache entry is gone.
            return AgePrunePathPresence.Unknown;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
               System.Security.SecurityException)
        {
            return AgePrunePathPresence.Unknown;
        }
    }

    private sealed record AgePruneRootIntents(
        HashSet<string> AccountSegments, bool HasAny, bool HoldAll);

    private static bool HasAgePruneDirectoryMarker(string directory)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly)
                .Any(entry => Path.GetFileName(entry).StartsWith(RemovalMarkerName,
                    StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
               ArgumentException or NotSupportedException)
        {
            // An uncertain directory listing cannot prove absence of a marker.
            return true;
        }
    }

    private static bool AgePruneDirectoryHeldForRemoval(
        string directory, ContactProviderPhotoCacheMetadata metadata,
        AgePruneRootIntents intents)
    {
        if (!intents.HasAny) return false;
        var segment = AccountCacheSegment(metadata.AccountId);
        if (intents.AccountSegments.Contains(segment)) return true;
        // A sanitized legacy directory can collide across account IDs or
        // aliases. Keep it when any root cleanup intent is present; unrelated
        // new hashed directories retain their ordinary age-prune behavior.
        return !string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
            segment, StringComparison.Ordinal);
    }

    private static async Task<AgePruneRootIntents> ReadAgePruneRootIntentsAsync(
        string root, CancellationToken cancellationToken)
    {
        var segments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasAny = false;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(entry);
                if (!name.StartsWith(RemovalTombstonePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                hasAny = true;
                if (segments.Count >= 4096 ||
                    !name.StartsWith(RemovalTombstonePrefix, StringComparison.Ordinal) ||
                    !name.EndsWith(".pending", StringComparison.Ordinal) ||
                    name.Length != RemovalTombstonePrefix.Length + 64 + ".pending".Length)
                    return new AgePruneRootIntents(segments, true, true);
                var segment = name[RemovalTombstonePrefix.Length..^".pending".Length];
                if (!IsLowerHex(segment, 64) || IsReparsePoint(entry))
                    return new AgePruneRootIntents(segments, true, true);

                // A root marker contains only bounded ASCII identity data. A
                // native regular-file read holds on a linked or special leaf;
                // changed/malformed content never becomes an unmarked account.
                using var source = RegularFileSource.OpenRead(entry, 197, cancellationToken,
                    SourceDirectoryLinkPolicy.Reject);
                if (source.Length is not (64 or 128 or 197))
                    return new AgePruneRootIntents(segments, true, true);
                var bytes = new byte[(int)source.Length];
                await source.ReadExactlyAsync(bytes, cancellationToken);
                if (source.ReadByte() != -1 || bytes.Any(value => value is < 33 or > 126))
                    return new AgePruneRootIntents(segments, true, true);
                var content = Encoding.ASCII.GetString(bytes);
                if (content.StartsWith(OperationRemovalIntentPrefix, StringComparison.Ordinal))
                {
                    var parts = content.Split(':');
                    if (source.Length != 197 || parts.Length != 5 || parts[0] != "v2" ||
                        parts[1] != segment || !IsLowerHex(parts[2], 64) ||
                        !Guid.TryParseExact(parts[3], "N", out var operation) || operation == Guid.Empty ||
                        operation.ToString("N") != parts[3] ||
                        !Guid.TryParseExact(parts[4], "N", out var generation) || generation == Guid.Empty ||
                        generation.ToString("N") != parts[4])
                        return new AgePruneRootIntents(segments, true, true);
                }
                else if (content.Length is not (64 or 128) ||
                         !string.Equals(content[..64], segment, StringComparison.Ordinal) ||
                         (content.Length == 128 && !IsLowerHex(content[64..], 64)))
                    return new AgePruneRootIntents(segments, true, true);

                segments.Add(segment);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
               ArgumentException or NotSupportedException)
        {
            return new AgePruneRootIntents(segments, true, true);
        }

        return new AgePruneRootIntents(segments, hasAny, false);
    }

    /// <summary>
    /// The old account-ID-only retirement path is held before marker publication
    /// or file deletion. Ordinary age-based cache pruning is separate.
    /// </summary>
    public async Task<ContactProviderPhotoPruneResult> PruneAccountCachedPhotosAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        RequireAccountPhotoRemovalCustody(cancellationToken);
        await CacheMutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var cacheFileLock = await AcquireCacheFileLockAsync(cancellationToken);
            var root = CacheRoot();
            Directory.CreateDirectory(root);
            if (IsReparsePoint(root))
                return new ContactProviderPhotoPruneResult(0, 0, CleanupIncomplete: true, RemainingFiles: 1);
            var segment = AccountCacheSegment(accountId);
            var legacySegment = SafeSegment(accountId);
            var accountDirectories = new[]
            {
                Path.Combine(root, segment),
                Path.Combine(root, legacySegment)
            }.Distinct(StringComparer.Ordinal).Where(directory => IsUnderDirectory(directory, root)).ToArray();

            // Publish the resumable root intent before any directory marker. Its
            // second hash identifies the legacy directory without retaining the
            // account ID or the legacy directory name in plaintext.
            var tombstone = segment + StableId("tapal-contact-photo-legacy-directory", legacySegment);
            if (!await EnsureOwnedCacheIntentAsync(TombstonePath(segment), tombstone,
                    cancellationToken, legacyContent: segment))
                return new ContactProviderPhotoPruneResult(0, 0, CleanupIncomplete: true, RemainingFiles: 1);

            foreach (var directory in accountDirectories.Where(Directory.Exists))
            {
                if (IsOwnedCacheDirectory(directory))
                {
                    if (!await EnsureOwnedCacheIntentAsync(
                            Path.Combine(directory, RemovalMarkerName), segment, cancellationToken))
                        return new ContactProviderPhotoPruneResult(0, 0, CleanupIncomplete: true, RemainingFiles: 1);
                }
            }

            return await PruneAccountDirectoriesCoreAsync(
                accountDirectories.Select(directory => (Directory: directory, AccountSegment: segment)),
                cancellationToken);
        }
        finally
        {
            CacheMutationGate.Release();
        }
    }

    /// <summary>
    /// Retain an exact-operation cache-root marker after SQL removal admission.
    /// The marker blocks new photo publication and is never interpreted as a
    /// completed prune. Legacy account-ID-only markers cannot be adopted by this
    /// operation. File deletion remains held until an operation-bound SQL pointer
    /// mutation and recovery contract can be reconciled. Current calls hold
    /// before cache-root access until that cross-store custody exists.
    /// </summary>
    public async Task<ContactProviderPhotoCleanupPreparationReceipt> PrepareAccountPhotoCleanupForOperationAsync(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accountId) || accountId.Length > 4096 ||
            accountId.Trim() != accountId || accountId.Any(char.IsControl) ||
            operationId == Guid.Empty ||
            !Guid.TryParseExact(expectedLocalGeneration, "N", out var generation) ||
            generation == Guid.Empty || generation.ToString("N") != expectedLocalGeneration)
            throw new ArgumentException("Exact bounded account, operation, and local generation are required.");
        if (localStore is not IAccountRemovalSqlIntentStore sqlIntentStore ||
            localStore is not IAccountRemovalSqlEvidenceStore sqlEvidenceStore)
            throw new NotSupportedException(
                "Exact-operation SQL removal evidence is required for contact-photo cleanup.");
        RequireAccountPhotoRemovalCustody(cancellationToken);

        await CacheMutationGate.WaitAsync(cancellationToken);
        try
        {
            var root = CacheRoot();
            Directory.CreateDirectory(root);
            if (IsReparsePoint(root))
                throw new IOException("The contact-photo cache root is not an owned directory.");
            await using var cacheFileLock = await AcquireCacheFileLockAsync(cancellationToken);
            if (IsReparsePoint(root))
                throw new IOException("The contact-photo cache root changed while cleanup was admitted.");

            // This first read supplies the persisted mode, which the photo API
            // does not receive. Only the subsequent transaction-local evidence
            // observation can admit a marker; a raw stage is not sufficient.
            var observed = await sqlIntentStore.ObserveAccountRemovalSqlIntentAsync(
                accountId, operationId, expectedLocalGeneration, cancellationToken);
            if (observed is null || observed.AccountId != accountId ||
                observed.OperationId != operationId ||
                observed.LocalGeneration != expectedLocalGeneration)
                throw new InvalidOperationException("The matching SQL removal operation is not at its admitted cleanup stage.");
            var evidence = await sqlEvidenceStore.ObserveAccountRemovalSqlEvidenceAsync(
                new AccountRemovalSqlIntentStart(accountId, operationId,
                    expectedLocalGeneration, observed.Mode), cancellationToken);
            var intent = evidence.Intent;
            if (evidence.State != AccountRemovalSqlRecoveryState.MutationAdmitted ||
                evidence.AccountId != accountId || evidence.OperationId != operationId ||
                evidence.LocalGeneration != expectedLocalGeneration ||
                evidence.Mode != observed.Mode || intent is null ||
                intent.AccountId != accountId || intent.OperationId != operationId ||
                intent.LocalGeneration != expectedLocalGeneration ||
                intent.Mode != observed.Mode || intent.IsSealed ||
                intent.Stage != AccountRemovalSqlStage.MutationAdmitted)
                throw new InvalidOperationException("The matching SQL removal operation is not at its admitted cleanup stage.");
            if (IsReparsePoint(root))
                throw new IOException("The contact-photo cache root changed while SQL admission was observed.");

            var segment = AccountCacheSegment(accountId);
            var legacyHash = StableId("tapal-contact-photo-legacy-directory", SafeSegment(accountId));
            var content = $"{OperationRemovalIntentPrefix}{segment}:{legacyHash}:{operationId:N}:{expectedLocalGeneration}";
            if (!await EnsureOwnedCacheIntentAsync(TombstonePath(segment), content, cancellationToken))
                throw new IOException("The contact-photo cache has a conflicting or uncertain removal intent; no photo files were removed by this operation.");

            return new ContactProviderPhotoCleanupPreparationReceipt(accountId, operationId,
                expectedLocalGeneration,
                ContactProviderPhotoCleanupHold.SqlPointerAndOperationBoundPhotoPruneRequired);
        }
        finally
        {
            CacheMutationGate.Release();
        }
    }

    private static void RequireAccountPhotoRemovalCustody(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // An account-ID-only prune has no operation witness, and SQL mutation
        // admission alone cannot bind a new photo marker to private decisions,
        // credential retirement and terminal recovery. Retain all cache bytes.
        throw new NotSupportedException(
            "Account-scoped photo removal is held until operation-bound private and photo custody can be recovered.");
    }

    private static void RequireLegacyPhotoCleanupCustody(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Historical markers have no operation or account-generation witness.
        // A transient missing SQL photo pointer cannot authorize deletion.
        throw new NotSupportedException(
            "Legacy contact-photo cleanup is held until account-removal custody and recovery can be verified.");
    }

    public async Task<ContactProviderPhotoPruneResult> ResumePendingAccountPhotoCleanupAsync(
        CancellationToken cancellationToken)
    {
        RequireLegacyPhotoCleanupCustody(cancellationToken);
        await CacheMutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var cacheFileLock = await AcquireCacheFileLockAsync(cancellationToken);
            var root = CacheRoot();
            if (!Directory.Exists(root))
            {
                return new ContactProviderPhotoPruneResult(0, 0);
            }
            if (IsReparsePoint(root))
                return new ContactProviderPhotoPruneResult(0, 0, CleanupIncomplete: true, RemainingFiles: 1);

            var directories = new List<(string Directory, string AccountSegment)>();
            var validTombstones = new HashSet<string>(StringComparer.Ordinal);
            var legacyDirectoryOwners = new Dictionary<string, string?>(StringComparer.Ordinal);
            var orphanMarkers = 0;
            var ambiguousLegacyDirectories = 0;
            var invalidRootIntents = 0;
            var blockedLegacyDirectories = 0;
            foreach (var tombstone in Directory.EnumerateFileSystemEntries(root,
                $"{RemovalTombstonePrefix}*.pending", SearchOption.TopDirectoryOnly))
            {
                // Operation-bound v2 roots intentionally cannot enter this legacy
                // account-ID-only recovery path. Count them as held until an
                // exact-operation recovery API can reconcile SQL and cache state.
                if (Directory.Exists(tombstone) || IsReparsePoint(tombstone) ||
                    new FileInfo(tombstone).Length is not (64 or 128))
                {
                    invalidRootIntents++;
                    continue;
                }

                var name = Path.GetFileName(tombstone);
                var segment = name[RemovalTombstonePrefix.Length..^".pending".Length];
                var recordedSegment = await File.ReadAllTextAsync(tombstone, cancellationToken);
                if (segment.Length == 64 && segment.All(Uri.IsHexDigit) &&
                    (recordedSegment.Length is 64 or 128) &&
                    string.Equals(segment, recordedSegment[..64], StringComparison.Ordinal) &&
                    (recordedSegment.Length == 64 || recordedSegment[64..].All(Uri.IsHexDigit)))
                {
                    validTombstones.Add(segment);
                    directories.Add((Path.Combine(root, segment), segment));
                    if (recordedSegment.Length == 128)
                    {
                        var legacyHash = recordedSegment[64..];
                        if (legacyDirectoryOwners.TryGetValue(legacyHash, out var priorOwner) &&
                            !string.Equals(priorOwner, segment, StringComparison.Ordinal))
                        {
                            // Different account IDs can sanitize to the same
                            // legacy directory name. Do not choose one owner.
                            legacyDirectoryOwners[legacyHash] = null;
                        }
                        else if (!legacyDirectoryOwners.ContainsKey(legacyHash))
                        {
                            legacyDirectoryOwners.Add(legacyHash, segment);
                        }
                    }
                }
                else
                {
                    invalidRootIntents++;
                }
            }

            foreach (var directory in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly))
            {
                var directoryHash = StableId(
                    "tapal-contact-photo-legacy-directory",
                    Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)));
                if (!Directory.Exists(directory) || !IsOwnedCacheDirectory(directory))
                {
                    if (legacyDirectoryOwners.ContainsKey(directoryHash))
                    {
                        blockedLegacyDirectories++;
                    }

                    continue;
                }

                if (legacyDirectoryOwners.TryGetValue(directoryHash, out var legacyOwner))
                {
                    if (legacyOwner is null)
                    {
                        ambiguousLegacyDirectories++;
                    }
                    else
                    {
                        directories.Add((directory, legacyOwner));
                    }
                }

                var marker = Path.Combine(directory, RemovalMarkerName);
                if (!HasDirectoryEntry(marker))
                {
                    continue;
                }

                if (IsReparsePoint(marker) || new FileInfo(marker).Length != 64)
                {
                    if (!directories.Any(item => string.Equals(item.Directory, directory, StringComparison.Ordinal)))
                    {
                        orphanMarkers++;
                    }

                    continue;
                }

                var segment = await File.ReadAllTextAsync(marker, cancellationToken);
                if (segment.Length == 64 && segment.All(Uri.IsHexDigit) &&
                    validTombstones.Contains(segment))
                {
                    directories.Add((directory, segment));
                }
                else if (segment.Length == 64 && segment.All(Uri.IsHexDigit))
                {
                    // The prior publication order could leave a directory
                    // marker before the root intent. Keep its files and report
                    // the pending removal rather than inferring account state.
                    orphanMarkers++;
                }
                else if (!directories.Any(item => string.Equals(item.Directory, directory, StringComparison.Ordinal)))
                {
                    orphanMarkers++;
                }
            }

            var result = await PruneAccountDirectoriesCoreAsync(directories, cancellationToken);
            var unresolvedDirectories = orphanMarkers + ambiguousLegacyDirectories +
                invalidRootIntents + blockedLegacyDirectories;
            return unresolvedDirectories == 0 ? result : result with
            {
                CleanupIncomplete = true,
                RemainingFiles = result.RemainingFiles + unresolvedDirectories
            };
        }
        finally
        {
            CacheMutationGate.Release();
        }
    }

    private async Task<string> SavePhotoAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        ContactPhotoDownload download,
        CancellationToken cancellationToken)
    {
        await CacheMutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var cacheFileLock = await AcquireCacheFileLockAsync(cancellationToken);
            using var cacheExecution = cacheFileLock is ProfileOwnedDatabaseLease actualOwnedCache
                ? actualOwnedCache.EnterExecution() : null;
            if (IsReparsePoint(CacheRoot()))
                throw new IOException("The contact-photo cache root is not an owned directory.");
            var accountSegment = AccountCacheSegment(account.AccountId);
            var directory = Path.Combine(CacheRoot(), accountSegment);
            if (HasDirectoryEntry(TombstonePath(accountSegment)))
            {
                throw new InvalidOperationException("This account's photo cache has been retired.");
            }

            Directory.CreateDirectory(directory);
            if (!IsOwnedCacheDirectory(directory))
                throw new IOException("The contact-photo account cache is not an owned directory.");

            if (localStore is not null)
            {
                await PruneExpiredCachedPhotosCoreAsync(TimeSpan.FromDays(1), cancellationToken, directory);
            }

            var stem = StableId(account.AccountId, contact.ExternalUid ?? contact.Id, contact.PrimaryEmail());
            var existingPhotoFiles = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .Where(file => !file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                               Path.GetFileName(file) != RemovalMarkerName)
                .ToArray();
            if (existingPhotoFiles.Any(IsReparsePoint) ||
                existingPhotoFiles.Count(file => Path.GetFileName(file).StartsWith(stem + ".", StringComparison.Ordinal))
                    >= MaxContactGenerations ||
                existingPhotoFiles.Sum(file => new FileInfo(file).Length) + download.Bytes.Length > MaxAccountCacheBytes)
            {
                throw new ContactPhotoCacheCapacityException();
            }

            var fileName = $"{stem}.{Guid.NewGuid():N}{ExtensionFor(download.ContentType)}";
            var path = Path.Combine(directory, fileName);
            if (HasDirectoryEntry(path) || HasDirectoryEntry(MetadataPath(path)))
                throw new IOException("The contact-photo cache target already exists.");
            var now = DateTimeOffset.UtcNow;
            var metadata = new ContactProviderPhotoCacheMetadata(
                AccountId: account.AccountId,
                ProviderProfileId: account.ProviderProfileId,
                ContactId: contact.Id,
                ExternalUid: contact.ExternalUid,
                ContentType: download.ContentType,
                ByteLength: download.Bytes.Length,
                CachedAtUtc: now,
                ExpiresAtUtc: now.Add(DefaultPhotoCacheMaxAge),
                ContentSha256: Convert.ToHexStringLower(SHA256.HashData(download.Bytes)),
                AccountIncarnationId: account.AccountIncarnationId,
                WriterGeneration: account.WriterGeneration,
                ProviderPrincipalWitness: contact.ProviderPrincipalWitness,
                SourcePhotoUri: contact.PhotoUri);

            // The authenticated intent precedes image publication. A crash may
            // leave metadata alone, but never a completed image without its
            // creation evidence. The final move must not replace an existing file.
            await MetadataStore(path).SaveAsync(
                metadata,
                AppJsonSerializer.TypeInfo<ContactProviderPhotoCacheMetadata>(CacheMetadataJsonOptions),
                cancellationToken);
            if (!File.Exists(MetadataPath(path)))
                throw new IOException("Contact-photo metadata publication was not confirmed.");
            await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                path, download.Bytes, cancellationToken);

            return path;
        }
        finally
        {
            CacheMutationGate.Release();
        }
    }

    private async Task<ContactProviderPhotoPruneResult> PruneAccountDirectoriesCoreAsync(
        IEnumerable<(string Directory, string AccountSegment)> directories,
        CancellationToken cancellationToken)
    {
        var removedPhotos = 0;
        var removedMetadata = 0;
        var incomplete = false;
        var remaining = 0;
        foreach (var (directory, accountSegment) in directories.DistinctBy(item => item.Directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(directory))
            {
                if (HasDirectoryEntry(directory))
                {
                    incomplete = true;
                    remaining++;
                }

                continue;
            }

            if (!IsOwnedCacheDirectory(directory))
            {
                incomplete = true;
                remaining++;
                continue;
            }

            var marker = Path.Combine(directory, RemovalMarkerName);
            var remainingBeforeDirectory = remaining;
            try
            {
                if (HasDirectoryEntry(marker) &&
                    !await HasMatchingCacheIntentAsync(marker, accountSegment, cancellationToken))
                {
                    incomplete = true;
                    remaining++;
                    continue;
                }
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                    .OrderBy(file => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Path.GetFileName(file) == RemovalMarkerName)
                    {
                        continue;
                    }

                    if (IsReparsePoint(file))
                    {
                        incomplete = true;
                        remaining++;
                        continue;
                    }

                    var isMetadata = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
                    var temporaryTarget = string.Empty;
                    var isTemporary = !isMetadata &&
                        TryGetAtomicPhotoTemporaryTarget(file, out temporaryTarget);
                    var photoPath = isMetadata ? file[..^".json".Length] :
                        isTemporary ? temporaryTarget : file;
                    var metadata = await ReadCacheMetadataAsync(photoPath, cancellationToken);
                    if (metadata is null || AccountCacheSegment(metadata.AccountId) != accountSegment)
                    {
                        incomplete = true;
                        remaining++;
                        continue;
                    }

                    if (isMetadata && HasDirectoryEntry(photoPath))
                    {
                        incomplete = true;
                        remaining++;
                        continue;
                    }
                    if (isMetadata && HasAtomicPhotoTemporaryEntries(photoPath))
                    {
                        incomplete = true;
                        remaining++;
                        continue;
                    }

                    if (!isMetadata &&
                        !await HasVerifiedPhotoContentAsync(file, metadata, cancellationToken))
                    {
                        incomplete = true;
                        remaining++;
                        continue;
                    }

                    var referenced = await IsReferencedAsync(isMetadata ? photoPath : file, cancellationToken);
                    if (referenced is null || referenced.Value)
                    {
                        incomplete = true;
                        remaining++;
                        continue;
                    }

                    if (TryDelete(file))
                    {
                        if (isMetadata)
                        {
                            removedMetadata++;
                        }
                        else
                        {
                            removedPhotos++;
                        }
                    }
                    else if (File.Exists(file))
                    {
                        incomplete = true;
                        remaining++;
                    }
                }

                if (Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly)
                    .Any(entry => Path.GetFileName(entry) != RemovalMarkerName))
                {
                    incomplete = true;
                    if (remaining == remainingBeforeDirectory) remaining++;
                    continue;
                }

                if (HasDirectoryEntry(marker) &&
                    !await HasMatchingCacheIntentAsync(marker, accountSegment, cancellationToken))
                {
                    incomplete = true;
                    remaining++;
                    continue;
                }
                TryDelete(marker);
                Directory.Delete(directory, recursive: false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                incomplete = true;
                if (remaining == remainingBeforeDirectory) remaining++;
                if (Directory.Exists(directory))
                {
                    if (!await EnsureOwnedCacheIntentAsync(marker, accountSegment, cancellationToken))
                        remaining++;
                }
            }
        }

        return new ContactProviderPhotoPruneResult(removedPhotos, removedMetadata, incomplete, remaining);
    }

    private async Task<bool?> IsReferencedAsync(string photoPath, CancellationToken cancellationToken)
    {
        if (localStore is null)
        {
            return null;
        }

        try
        {
            return await localStore.IsContactPhotoReferencedAsync(photoPath, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<bool> HasVerifiedPhotoContentAsync(
        string photoPath,
        ContactProviderPhotoCacheMetadata metadata,
        CancellationToken cancellationToken)
    {
        if (metadata.ContentSha256 is null || IsReparsePoint(photoPath)) return false;
        try
        {
            await using var stream = new FileStream(photoPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != metadata.ByteLength || stream.Length is <= 0 or > MaxPhotoBytes)
                return false;
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return string.Equals(Convert.ToHexStringLower(hash), metadata.ContentSha256,
                StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryGetAtomicPhotoTemporaryTarget(string temporaryPath, out string targetPath)
    {
        targetPath = string.Empty;
        var name = Path.GetFileName(temporaryPath);
        if (!name.StartsWith(".", StringComparison.Ordinal) ||
            !name.EndsWith(".tmp", StringComparison.Ordinal)) return false;
        var withoutSuffix = name[..^".tmp".Length];
        var tokenSeparator = withoutSuffix.LastIndexOf('.');
        if (tokenSeparator <= 1 ||
            !Guid.TryParseExact(withoutSuffix[(tokenSeparator + 1)..], "N", out _)) return false;
        var targetName = withoutSuffix[1..tokenSeparator];
        if (targetName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
        targetPath = Path.Combine(Path.GetDirectoryName(temporaryPath)!, targetName);
        return true;
    }

    private static bool HasAtomicPhotoTemporaryEntries(string photoPath)
    {
        var directory = Path.GetDirectoryName(photoPath)!;
        try
        {
            return Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly)
                .Any(entry => TryGetAtomicPhotoTemporaryTarget(entry, out var target) &&
                              string.Equals(target, photoPath, OperatingSystem.IsWindows()
                                  ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A failed listing is not evidence that no unfinished writer exists.
            return true;
        }
    }

    private static async Task<bool> EnsureOwnedCacheIntentAsync(
        string path, string content, CancellationToken cancellationToken, string? legacyContent = null)
    {
        if (HasDirectoryEntry(path))
            return await HasMatchingCacheIntentAsync(path, content, cancellationToken, legacyContent);
        try
        {
            await OwnerOnlyFileWriter.WriteAllBytesAtomicCreateNewAsync(
                path, Encoding.ASCII.GetBytes(content), cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<bool> HasMatchingCacheIntentAsync(
        string path, string content, CancellationToken cancellationToken, string? legacyContent = null)
    {
        if (IsReparsePoint(path) || !File.Exists(path)) return false;
        try
        {
            var length = new FileInfo(path).Length;
            if (length != content.Length && (legacyContent is null || length != legacyContent.Length))
                return false;
            var current = await File.ReadAllTextAsync(path, cancellationToken);
            return string.Equals(current, content, StringComparison.Ordinal) ||
                   legacyContent is not null && string.Equals(current, legacyContent, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsOwnedCacheDirectory(string directory) =>
        !IsReparsePoint(CacheRoot()) && IsUnderDirectory(directory, CacheRoot()) &&
        !IsReparsePoint(directory);

    private static bool MetadataBelongsToDirectory(
        ContactProviderPhotoCacheMetadata metadata,
        string directory)
    {
        var segment = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        return string.Equals(segment, AccountCacheSegment(metadata.AccountId), StringComparison.Ordinal) ||
               string.Equals(segment, SafeSegment(metadata.AccountId), StringComparison.Ordinal);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private string TombstonePath(string accountSegment) =>
        Path.Combine(CacheRoot(), $"{RemovalTombstonePrefix}{accountSegment}.pending");

    private static bool HasDirectoryEntry(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent)) return false;
        var name = Path.GetFileName(path);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return Directory.EnumerateFileSystemEntries(parent, name, SearchOption.TopDirectoryOnly)
            .Any(entry => string.Equals(Path.GetFileName(entry), name, comparison));
    }

    private async Task<IAsyncDisposable> AcquireCacheFileLockAsync(CancellationToken cancellationToken)
    {
        PhotoSource? source; lock (profilePhotoGate) source = profilePhotoSource;
        if (source is null)
            return await LocalDatabaseLease.AcquireAsync(Path.Combine(CacheRoot(), "contact-photo-cache"), cancellationToken);
        var frame = currentPhoto.Value;
        if (frame is null || !frame.Live || !ReferenceEquals(frame.Source, source) || frame.Mutation is null)
            throw PhotoHeld();
        // The actual Data factory reserves its own nested writer/physical slot
        // before native acquisition. Never pass the encompassing Photo loan.
        return await ProfileOwnedDatabaseLease.AcquireAsync(Path.Combine(CacheRoot(), "contact-photo-cache"),
            source.ActualParticipant, this, cancellationToken).ConfigureAwait(false);
    }

    internal static JsonSerializerOptions PhotoCaptureJsonOptions => CacheMetadataJsonOptions;
    internal static bool IsValidPhotoCaptureMetadata(ContactProviderPhotoCacheMetadata actual) => IsValidCacheMetadata(actual);

    private string CacheRoot() =>
        Path.Combine(platformServices.Paths.CacheDirectory, CacheFolderName);

    private static string MetadataPath(string photoPath) => $"{photoPath}.json";

    private async Task<ContactProviderPhotoCacheMetadata?> ReadCacheMetadataAsync(
        string photoPath,
        CancellationToken cancellationToken)
    {
        var metadataPath = MetadataPath(photoPath);
        if (!File.Exists(metadataPath))
        {
            return null;
        }

        try
        {
            var metadata = await MetadataStore(photoPath).LoadAsync<ContactProviderPhotoCacheMetadata>(
                AppJsonSerializer.TypeInfo<ContactProviderPhotoCacheMetadata>(CacheMetadataJsonOptions),
                IsValidCacheMetadata,
                cancellationToken);
            return metadata;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private EncryptedPrivateJsonFileStore MetadataStore(string photoPath)
    {
        var relativePath = Path.GetRelativePath(CacheRoot(), photoPath)
            .Replace('\\', '/');
        return new EncryptedPrivateJsonFileStore(
            platformServices,
            MetadataPath(photoPath),
            "tapal.contact-photo-cache-metadata.key.v1",
            $"tapal.contact-photo-cache-metadata.v1:{relativePath}");
    }

    private static bool IsValidCacheMetadata(ContactProviderPhotoCacheMetadata metadata) =>
        !string.IsNullOrWhiteSpace(metadata.AccountId) &&
        !string.IsNullOrWhiteSpace(metadata.ProviderProfileId) &&
        !string.IsNullOrWhiteSpace(metadata.ContactId) &&
        !string.IsNullOrWhiteSpace(metadata.ContentType) &&
        metadata.ByteLength is > 0 and <= MaxPhotoBytes &&
        (metadata.ContentSha256 is null ||
         (metadata.ContentSha256.Length == 64 && metadata.ContentSha256.All(character =>
             character is >= '0' and <= '9' or >= 'a' and <= 'f'))) &&
        metadata.ExpiresAtUtc >= metadata.CachedAtUtc &&
        (metadata.SourcePhotoUri is null || metadata.SourcePhotoUri.Length <= 4096);

    private static string AccountCacheSegment(string accountId) =>
        StableId("tapal-contact-photo-account", accountId, string.Empty);

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsPublishedPhotoFileName(string name)
    {
        var parts = name.Split('.');
        return parts.Length == 3 && IsLowerHex(parts[0], 64) && IsLowerHex(parts[1], 32) &&
               parts[2] is "jpg" or "png" or "gif" or "webp" or "bmp";
    }

    private static bool IsLowerHex(string value, int length) =>
        value.Length == length && value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsUnderDirectory(string path, string directory)
    {
        var normalizedPath = Path.GetFullPath(path);
        var normalizedDirectory = Path.GetFullPath(directory);
        if (!normalizedDirectory.EndsWith(Path.DirectorySeparatorChar))
        {
            normalizedDirectory += Path.DirectorySeparatorChar;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return normalizedPath.StartsWith(normalizedDirectory, comparison);
    }

    private static string ExtensionFor(string contentType) =>
        contentType.Trim().ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/bmp" => ".bmp",
            _ => ".jpg"
        };

    private static string SafeSegment(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(Path.GetInvalidFileNameChars().Contains(character) ? '-' : character);
        }

        var segment = builder.ToString();
        return segment is "" or "." or ".."
            ? AccountCacheSegment(value)
            : segment;
    }

    private static string StableId(params string[] values)
    {
        var input = string.Join("|", values.Where(value => !string.IsNullOrWhiteSpace(value)));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static ContactProviderPhotoRecovery ClassifyRecovery(string message)
    {
        var lower = message.ToLowerInvariant();
        if (lower.Contains("401", StringComparison.Ordinal) ||
            lower.Contains("403", StringComparison.Ordinal) ||
            lower.Contains("unauthorized", StringComparison.Ordinal) ||
            lower.Contains("consent", StringComparison.Ordinal))
        {
            return new ContactProviderPhotoRecovery(
                "Contact photo fetch needs reconnect",
                "Provider rejected the saved credential or contact-photo permission. Reconnect the account, then fetch the photo again.",
                false);
        }

        if (lower.Contains("404", StringComparison.Ordinal) ||
            lower.Contains("not found", StringComparison.Ordinal) ||
            lower.Contains("no gmail contact photo url", StringComparison.Ordinal) ||
            lower.Contains("no supported secure google contact photo url", StringComparison.Ordinal))
        {
            return new ContactProviderPhotoRecovery(
                "Contact photo unavailable",
                "Provider did not return a contact photo for this card. Tapal will keep the initials avatar.",
                false);
        }

        if (lower.Contains("429", StringComparison.Ordinal) ||
            lower.Contains("rate limit", StringComparison.Ordinal) ||
            lower.Contains("quota", StringComparison.Ordinal) ||
            lower.Contains("throttle", StringComparison.Ordinal))
        {
            return new ContactProviderPhotoRecovery(
                "Contact photo fetch paused by provider",
                "Provider throttled contact-photo fetches. Wait for the provider retry window, then fetch again.",
                true);
        }

        return new ContactProviderPhotoRecovery(
            "Contact photo fetch failed",
            "Tapal kept the existing avatar. If this looks transient, try fetching the photo again.",
            true);
    }

    private static GmailAccountSettings ToGmailSettings(StoredImapSmtpAccount account) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            CredentialSecretName: account.SecretName,
            MaxMessagesPerLabel: Math.Clamp(account.MaxMessagesPerFolder, 25, 500))
        {
            AccountIncarnationId = account.AccountIncarnationId,
            GooglePrincipal = account.GooglePrincipal,
            WriterGeneration = account.WriterGeneration
        };


}

public sealed record ContactProviderPhotoRecovery(
    string StatusText,
    string RecoveryAction,
    bool CanRetry);

internal sealed class ContactPhotoCacheCapacityException : Exception
{
}

public sealed record ContactProviderPhotoCacheMetadata(
    string AccountId,
    string ProviderProfileId,
    string ContactId,
    string? ExternalUid,
    string ContentType,
    int ByteLength,
    DateTimeOffset CachedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string? ContentSha256 = null,
    string? AccountIncarnationId = null,
    string? WriterGeneration = null,
    ContactProviderPrincipalWitness? ProviderPrincipalWitness = null,
    string? SourcePhotoUri = null);

internal static class ContactProviderPhotoContactExtensions
{
    public static string PrimaryEmail(this Contact contact) =>
        contact.EmailAddresses.FirstOrDefault() ?? string.Empty;
}
