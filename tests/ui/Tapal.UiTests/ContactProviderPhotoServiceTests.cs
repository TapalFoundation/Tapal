using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class ContactProviderPhotoServiceTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("tapal-contact-photo-service-tests-").FullName;

    [Fact]
    public async Task Contact_provider_photo_service_caches_metadata_and_prunes_expired_files()
    {
        var fixture = await CreatePhotoFixtureAsync();
        var (account, contact) = await SeedIssuedGmailContactAsync(
            fixture, "gmail-photo", "contact-photo-cache", "Cache Photo",
            "people/cache-photo", "https://people.example.test/photo/cache-photo.jpg");
        var gmail = new FakeGmailContactPhotoClient(
            new ContactPhotoDownload(TinyPng(), "image/png"));
        var service = new ContactProviderPhotoService(
            gmail,
            new FakeGraphContactPhotoClient(),
            fixture.Platform.SecretStore,
            fixture.Platform,
            localStore: fixture.Store,
            configurationStore: fixture.Configuration);

        var result = await service.CacheProviderPhotoAsync(
            contact,
            account,
            CancellationToken.None);

        Assert.True(result.Succeeded, result.Detail);
        var photoPath = Assert.IsType<string>(result.CachedPhotoUri);
        var metadataPath = photoPath + ".json";
        Assert.True(File.Exists(photoPath));
        Assert.True(File.Exists(metadataPath));
        Assert.True(service.IsCachedProviderPhotoUri(photoPath));
        Assert.False(service.IsCachedProviderPhotoUri(Path.Combine(root, "outside-photo.png")));
        Assert.Equal("gmail-token", gmail.AccessToken);
        Assert.Equal("people/cache-photo", gmail.Contact?.ExternalUid);
        var encryptedMetadata = await File.ReadAllTextAsync(metadataPath);
        Assert.Contains("AES-256-GCM", encryptedMetadata, StringComparison.Ordinal);
        Assert.DoesNotContain("people/cache-photo", encryptedMetadata, StringComparison.Ordinal);
        Assert.DoesNotContain(account.AccountId, Path.GetRelativePath(root, photoPath), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(photoPath));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(metadataPath));
        }

        var prune = await service.PruneExpiredCachedPhotosAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, prune.RemovedPhotos);
        Assert.Equal(1, prune.RemovedMetadataFiles);
        Assert.False(File.Exists(photoPath));
        Assert.False(File.Exists(metadataPath));
    }

    [Fact]
    public async Task Age_prune_keeps_sidecar_when_the_photo_path_is_a_directory()
    {
        var platform = new LocalDevelopmentPlatformServices(root);
        var service = new ContactProviderPhotoService(
            new FakeGmailContactPhotoClient(
                new ContactPhotoDownload([0x89, 0x50, 0x4E, 0x47], "image/png")),
            new FakeGraphContactPhotoClient(),
            platform.SecretStore,
            platform);
        // This is a lexically valid cache entry with deliberately unauthenticated
        // sidecar bytes. The type conflict is refused before metadata or SQL reads.
        var cacheRoot = Path.Combine(platform.Paths.CacheDirectory, "contact-photos");
        var accountDirectory = Path.Combine(cacheRoot, new string('a', 64));
        var photoPath = Path.Combine(accountDirectory,
            $"{new string('b', 64)}.{new string('c', 32)}.png");
        var sidecarPath = photoPath + ".json";
        var sentinel = new byte[] { 0x61, 0x67, 0x65, 0x2D, 0x70, 0x72, 0x75, 0x6E, 0x65 };
        Directory.CreateDirectory(photoPath);
        await File.WriteAllBytesAsync(sidecarPath, sentinel);

        var result = await service.PruneExpiredCachedPhotosAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.True(result.CleanupIncomplete);
        Assert.True(result.RemainingFiles > 0);
        Assert.Equal(0, result.RemovedPhotos);
        Assert.Equal(0, result.RemovedMetadataFiles);
        Assert.True(Directory.Exists(photoPath));
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(sidecarPath));
    }

    [Fact]
    public async Task Contact_provider_photo_service_uses_refresh_aware_access_token_provider()
    {
        var fixture = await CreatePhotoFixtureAsync();
        var (account, contact) = await SeedIssuedGmailContactAsync(
            fixture, "gmail-photo", "contact-photo-refresh", "Refresh Photo",
            "people/refresh-photo", "https://people.example.test/photo/refresh-photo.jpg");
        var gmail = new FakeGmailContactPhotoClient(
            new ContactPhotoDownload(TinyPng(), "image/png"));
        var accessTokenProvider = new FakeAccessTokenProvider("refreshed-access-token");
        var service = new ContactProviderPhotoService(
            gmail,
            new FakeGraphContactPhotoClient(),
            fixture.Platform.SecretStore,
            fixture.Platform,
            accessTokenProvider,
            fixture.Store,
            fixture.Configuration);

        var result = await service.CacheProviderPhotoAsync(
            contact,
            account,
            CancellationToken.None);

        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal("gmail", accessTokenProvider.ProviderId);
        Assert.Equal(account.SecretName, accessTokenProvider.CredentialSecretName);
        Assert.Equal("refreshed-access-token", gmail.AccessToken);
    }

    [Fact]
    public async Task Contact_provider_photo_service_refuses_account_id_only_removal_and_retains_both_caches()
    {
        var fixture = await CreatePhotoFixtureAsync();
        var (removedAccount, removedContact) = await SeedIssuedGmailContactAsync(
            fixture, "gmail-photo-removed", "removed-photo", "Removed Photo",
            "people/removed", "https://people.example.test/photo/removed.jpg");
        var (retainedAccount, retainedContact) = await SeedIssuedGmailContactAsync(
            fixture, "gmail-photo-retained", "retained-photo", "Retained Photo",
            "people/retained", "https://people.example.test/photo/retained.jpg");
        var service = new ContactProviderPhotoService(
            new FakeGmailContactPhotoClient(new ContactPhotoDownload(TinyPng(), "image/png")),
            new FakeGraphContactPhotoClient(),
            fixture.Platform.SecretStore,
            fixture.Platform,
            localStore: fixture.Store,
            configurationStore: fixture.Configuration);

        var removedPhoto = await service.CacheProviderPhotoAsync(
            removedContact,
            removedAccount,
            CancellationToken.None);
        var retainedPhoto = await service.CacheProviderPhotoAsync(
            retainedContact,
            retainedAccount,
            CancellationToken.None);
        Assert.True(removedPhoto.Succeeded, removedPhoto.Detail);
        Assert.True(retainedPhoto.Succeeded, retainedPhoto.Detail);
        var removedPath = Assert.IsType<string>(removedPhoto.CachedPhotoUri);
        var retainedPath = Assert.IsType<string>(retainedPhoto.CachedPhotoUri);
        var removedBytes = await File.ReadAllBytesAsync(removedPath);
        var removedSidecar = await File.ReadAllBytesAsync(removedPath + ".json");
        var retainedBytes = await File.ReadAllBytesAsync(retainedPath);
        var retainedSidecar = await File.ReadAllBytesAsync(retainedPath + ".json");
        var removedBefore = await fixture.Store.ReadContactAsync(removedContact.Id, CancellationToken.None);
        var retainedBefore = await fixture.Store.ReadContactAsync(retainedContact.Id, CancellationToken.None);
        Assert.NotNull(removedBefore);
        Assert.NotNull(retainedBefore);

        // Account-ID-only removal has no private-decision/SQL/credential receipt.
        // The operation-bound positive cleanup remains separate pending work.
        var failure = await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.PruneAccountCachedPhotosAsync(removedAccount.AccountId, CancellationToken.None));

        Assert.Contains("operation-bound", failure.Message, StringComparison.Ordinal);
        Assert.Equal(removedBytes, await File.ReadAllBytesAsync(removedPath));
        Assert.Equal(removedSidecar, await File.ReadAllBytesAsync(removedPath + ".json"));
        Assert.Equal(retainedBytes, await File.ReadAllBytesAsync(retainedPath));
        Assert.Equal(retainedSidecar, await File.ReadAllBytesAsync(retainedPath + ".json"));
        var removedAfter = await fixture.Store.ReadContactAsync(removedContact.Id, CancellationToken.None);
        var retainedAfter = await fixture.Store.ReadContactAsync(retainedContact.Id, CancellationToken.None);
        Assert.NotNull(removedAfter);
        Assert.NotNull(retainedAfter);
        Assert.Equal(removedBefore?.PhotoUri, removedAfter?.PhotoUri);
        Assert.Equal(removedBefore?.ProviderPrincipalWitness, removedAfter?.ProviderPrincipalWitness);
        Assert.Equal(retainedBefore?.PhotoUri, retainedAfter?.PhotoUri);
        Assert.Equal(retainedBefore?.ProviderPrincipalWitness, retainedAfter?.ProviderPrincipalWitness);
    }

    [Fact]
    public async Task Contact_provider_photo_service_enforces_operation_prep_validation_before_custody_and_cancellation_ordering()
    {
        var fixture = await CreatePhotoFixtureAsync();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var validOperationId = Guid.NewGuid();
        var validGeneration = Guid.NewGuid().ToString("N");

        var noStoreService = new ContactProviderPhotoService(
            new FakeGmailContactPhotoClient(new ContactPhotoDownload(TinyPng(), "image/png")),
            new FakeGraphContactPhotoClient(),
            fixture.Platform.SecretStore,
            fixture.Platform);

        // Argument validation runs before missing-store checks and cancellation checks.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("", validOperationId, validGeneration, canceled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("  padded-account  ", validOperationId, validGeneration, canceled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("bad\naccount", validOperationId, validGeneration, canceled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync(new string('a', 4097), validOperationId, validGeneration, canceled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("acct-valid", Guid.Empty, validGeneration, canceled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("acct-valid", validOperationId, "not-hex", canceled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("acct-valid", validOperationId, Guid.NewGuid().ToString("D"), canceled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("acct-valid", validOperationId, new string('0', 32), canceled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("acct-valid", validOperationId, validGeneration.ToUpperInvariant(), canceled.Token));

        // Missing local store fails closed with NotSupportedException even before cancellation check.
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            noStoreService.PrepareAccountPhotoCleanupForOperationAsync("acct-valid", validOperationId, validGeneration, canceled.Token));

        var storeService = new ContactProviderPhotoService(
            new FakeGmailContactPhotoClient(new ContactPhotoDownload(TinyPng(), "image/png")),
            new FakeGraphContactPhotoClient(),
            fixture.Platform.SecretStore,
            fixture.Platform,
            localStore: fixture.Store,
            configurationStore: fixture.Configuration);

        Assert.False(storeService.SupportsOperationBoundPreparation);

        // Once arguments and stores are valid, cancellation precedes custody hold.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            storeService.PrepareAccountPhotoCleanupForOperationAsync("acct-valid", validOperationId, validGeneration, canceled.Token));

        var held = await Assert.ThrowsAsync<NotSupportedException>(() =>
            storeService.PrepareAccountPhotoCleanupForOperationAsync("acct-valid", validOperationId, validGeneration, CancellationToken.None));
        Assert.Contains("held", held.Message, StringComparison.OrdinalIgnoreCase);

        var cacheRoot = Path.Combine(fixture.Platform.Paths.CacheDirectory, "contact-photos");
        if (Directory.Exists(cacheRoot))
            Assert.Empty(Directory.GetFileSystemEntries(cacheRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Contact_provider_photo_service_preserves_legacy_tombstones_and_cache_bytes_on_held_prune_and_resume()
    {
        var fixture = await CreatePhotoFixtureAsync();
        var (account, contact) = await SeedIssuedGmailContactAsync(
            fixture, "gmail-photo-legacy", "legacy-photo", "Legacy Photo",
            "people/legacy", "https://people.example.test/photo/legacy.jpg");
        var service = new ContactProviderPhotoService(
            new FakeGmailContactPhotoClient(new ContactPhotoDownload(TinyPng(), "image/png")),
            new FakeGraphContactPhotoClient(),
            fixture.Platform.SecretStore,
            fixture.Platform,
            localStore: fixture.Store,
            configurationStore: fixture.Configuration);

        var cached = await service.CacheProviderPhotoAsync(contact, account, CancellationToken.None);
        Assert.True(cached.Succeeded, cached.Detail);
        var photoPath = Assert.IsType<string>(cached.CachedPhotoUri);
        var sidecarPath = photoPath + ".json";
        var cacheRoot = Path.Combine(fixture.Platform.Paths.CacheDirectory, "contact-photos");
        var accountSegment = Path.GetFileName(Path.GetDirectoryName(photoPath)!);
        var legacyMarkerPath = Path.Combine(cacheRoot, $".removed-{accountSegment}.pending");
        await File.WriteAllTextAsync(legacyMarkerPath, accountSegment);

        var photoBytesBefore = await File.ReadAllBytesAsync(photoPath);
        var sidecarBytesBefore = await File.ReadAllBytesAsync(sidecarPath);
        var markerBytesBefore = await File.ReadAllBytesAsync(legacyMarkerPath);
        var entriesBefore = Directory.GetFileSystemEntries(cacheRoot, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.PruneAccountCachedPhotosAsync("   ", canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.PruneAccountCachedPhotosAsync(account.AccountId, canceled.Token));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.PruneAccountCachedPhotosAsync(account.AccountId, CancellationToken.None));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ResumePendingAccountPhotoCleanupAsync(canceled.Token));
        var legacyHeld = await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.ResumePendingAccountPhotoCleanupAsync(CancellationToken.None));
        Assert.Contains("held", legacyHeld.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(photoBytesBefore, await File.ReadAllBytesAsync(photoPath));
        Assert.Equal(sidecarBytesBefore, await File.ReadAllBytesAsync(sidecarPath));
        Assert.Equal(markerBytesBefore, await File.ReadAllBytesAsync(legacyMarkerPath));
        var entriesAfter = Directory.GetFileSystemEntries(cacheRoot, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(entriesBefore, entriesAfter);

        var persistedContact = await fixture.Store.ReadContactAsync(contact.Id, CancellationToken.None);
        Assert.Equal(contact.PhotoUri, persistedContact?.PhotoUri);
        Assert.True(File.Exists(photoPath));
        Assert.NotNull(persistedContact?.ProviderPrincipalWitness);
    }

    private sealed record PhotoFixture(
        LocalDevelopmentPlatformServices Platform,
        SqliteLocalMailStore Store,
        AccountConfigurationStore Configuration);

    private async Task<PhotoFixture> CreatePhotoFixtureAsync()
    {
        var platform = new LocalDevelopmentPlatformServices(root);
        var store = new SqliteLocalMailStore(
            new TapalStoreOptions(
                Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                Path.Combine(platform.Paths.DataDirectory, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: true),
            platform.SecretStore);
        await store.InitializeAsync(CancellationToken.None);
        return new PhotoFixture(platform, store, new AccountConfigurationStore(platform, store));
    }

    private static async Task<(StoredImapSmtpAccount Account, Contact Contact)> SeedIssuedGmailContactAsync(
        PhotoFixture fixture, string accountId, string contactId,
        string displayName, string resourceId, string photoUri)
    {
        var subject = $"controlled-{accountId}-subject";
        var mailbox = $"{accountId}@example.com";
        var draft = NativeGmailAccount() with
        {
            AccountId = accountId,
            EmailAddress = mailbox,
            CredentialUserName = mailbox,
            SecretName = $"tapal.photo.fixture.{accountId}.oauth",
            GooglePrincipal = new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, subject)
        };
        await fixture.Platform.SecretStore.SaveAsync(draft.SecretName, "gmail-token", CancellationToken.None);
        StoredImapSmtpAccount issued;
        await using (var owner = await fixture.Configuration.AcquireAccountSyncLeaseAsync(
            accountId, CancellationToken.None))
        {
            using var provisioning = await fixture.Configuration.BeginGmailProvisioningAsync(
                draft, owner, CancellationToken.None);
            issued = provisioning.Account;
            await fixture.Configuration.SaveAsync(issued, CancellationToken.None, owner);
        }
        Assert.True(Guid.TryParseExact(issued.AccountIncarnationId, "N", out var incarnation));
        Assert.NotEqual(Guid.Empty, incarnation);
        Assert.True(Guid.TryParseExact(issued.WriterGeneration, "N", out var generation));
        Assert.NotEqual(Guid.Empty, generation);
        await fixture.Store.UpsertAccountAsync(new MailAccount(
            issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.Gmail, true)
        { AccountIncarnationId = issued.AccountIncarnationId }, CancellationToken.None);

        // The controlled provider boundary reports a complete People inventory.
        // The production importer, rather than this fixture, stamps the principal
        // witness and commits the linked contact under the actual account writer.
        var observed = new Contact(resourceId, displayName,
            ["photo.contact@example.com"], ExternalUid: resourceId, PhotoUri: photoUri);
        var client = new FakeObservedGmailContactClient(
            issued.EmailAddress, subject, observed);
        var importer = new GmailPersonalInformationSyncService(
            client, fixture.Store, fixture.Platform.SecretStore);
        var settings = new GmailAccountSettings(
            issued.AccountId, issued.DisplayName, issued.EmailAddress, issued.SecretName)
        {
            AccountIncarnationId = issued.AccountIncarnationId,
            WriterGeneration = issued.WriterGeneration,
            GooglePrincipal = issued.GooglePrincipal
        };
        await using (var owner = await fixture.Configuration.AcquireAccountSyncLeaseAsync(
            accountId, CancellationToken.None))
        {
            var imported = await importer.ImportMissingContactsAsync(
                settings, owner, fixture.Configuration.Writer, CancellationToken.None);
            Assert.Equal(1, imported.Inserted);
        }
        var page = await fixture.Store.ListContactsAsync(
            new ContactQuery(displayName, 10), new PageRequest(0, 10), CancellationToken.None);
        var contact = Assert.Single(page.Items, item => item.ExternalUid == resourceId);
        Assert.Equal(issued.AccountId, contact.SourceAccountId);
        Assert.NotNull(contact.ProviderPrincipalWitness);
        Assert.True(contact.ProviderPrincipalWitness.IsValidFor(contact));
        Assert.Equal(photoUri, contact.PhotoUri);
        Assert.NotEqual(contactId, contact.Id); // Provider import projects an account-scoped local ID.
        return (issued, contact);
    }

    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==");

    private static StoredImapSmtpAccount NativeGmailAccount() =>
        new(
            AccountId: "gmail-photo",
            DisplayName: "Gmail Photo",
            EmailAddress: "photo@example.com",
            ProviderProfileId: GmailProvider.Descriptor.Id,
            ImapHost: "gmail.googleapis.com",
            ImapPort: 443,
            ImapSecurity: MailTransportSecurity.SslTls,
            SmtpHost: "gmail.googleapis.com",
            SmtpPort: 443,
            SmtpSecurity: MailTransportSecurity.SslTls,
            AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
            CredentialUserName: "photo@example.com",
            SecretName: "gmail-photo-secret",
            MaxMessagesPerFolder: 100,
            DownloadBodies: true);

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class FakeGmailContactPhotoClient(ContactPhotoDownload download) : IGmailContactPhotoClient
    {
        public string? AccessToken { get; private set; }

        public Contact? Contact { get; private set; }

        public Task<ContactPhotoDownload> DownloadContactPhotoAsync(
            GmailAccountSettings settings,
            string accessToken,
            Contact contact,
            CancellationToken cancellationToken)
        {
            AccessToken = accessToken;
            Contact = contact;
            return Task.FromResult(download);
        }
    }

    private sealed class FakeObservedGmailContactClient(
        string mailbox, string subject, Contact contact) :
        IGmailPersonalInformationClient,
        IGmailCompleteContactImportClient,
        IGmailMailboxIdentityObservationClient,
        IGmailGoogleSubjectObservationClient
    {
        public Task<GmailMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
            string accessToken, CancellationToken cancellationToken)
        {
            RequireFixtureToken(accessToken);
            return Task.FromResult(new GmailMailboxIdentityObservation(
                GmailMailboxIdentityObservationOutcome.Observed, mailbox,
                GmailMailboxIdentityObservationIssue.None));
        }

        public Task<GmailGoogleSubjectObservation> ObserveGoogleSubjectAsync(
            string accessToken, CancellationToken cancellationToken)
        {
            RequireFixtureToken(accessToken);
            return Task.FromResult(new GmailGoogleSubjectObservation(
                GmailMailboxIdentityObservationOutcome.Observed, subject,
                GmailMailboxIdentityObservationIssue.None));
        }

        public Task<IReadOnlyList<Contact>> ListCompleteContactsForImportAsync(
            GmailAccountSettings settings, string accessToken,
            CancellationToken cancellationToken)
        {
            RequireFixtureToken(accessToken);
            if (settings.EmailAddress != mailbox || settings.GooglePrincipal?.Subject != subject)
                throw new InvalidOperationException("The controlled People observation is for another account.");
            return Task.FromResult<IReadOnlyList<Contact>>([contact]);
        }

        private static void RequireFixtureToken(string accessToken)
        {
            if (accessToken != "gmail-token")
                throw new InvalidOperationException("The controlled People observation has no matching test token.");
        }

        public Task<IReadOnlyList<CalendarEvent>> ListCalendarEventsAsync(
            GmailAccountSettings settings, string accessToken,
            GmailPimSyncOptions options, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Calendar observation is outside this fixture.");

        public Task<IReadOnlyList<Contact>> ListContactsAsync(
            GmailAccountSettings settings, string accessToken,
            GmailPimSyncOptions options, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Partial People observation is outside this fixture.");

        public Task<string?> UpsertCalendarEventAsync(
            GmailAccountSettings settings, string accessToken,
            CalendarEvent calendarEvent, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Provider writes are outside this fixture.");

        public Task DeleteCalendarEventAsync(
            GmailAccountSettings settings, string accessToken,
            string eventId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Provider writes are outside this fixture.");

        public Task<string?> UpsertContactAsync(
            GmailAccountSettings settings, string accessToken,
            Contact updated, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Provider writes are outside this fixture.");

        public Task DeleteContactAsync(
            GmailAccountSettings settings, string accessToken,
            string contactId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Provider writes are outside this fixture.");
    }

    private sealed class FakeGraphContactPhotoClient : IGraphContactPhotoClient
    {
        public Task<ContactPhotoDownload> DownloadContactPhotoAsync(
            GraphAccountSettings settings,
            string accessToken,
            Contact contact,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Graph is not used by this test.");
    }

    private sealed class FakeAccessTokenProvider(string accessToken) : IOAuthAccessTokenProvider
    {
        public string? ProviderId { get; private set; }

        public string? CredentialSecretName { get; private set; }

        public Task<string> GetAccessTokenAsync(
            string providerId,
            string credentialSecretName,
            CancellationToken cancellationToken)
        {
            ProviderId = providerId;
            CredentialSecretName = credentialSecretName;
            return Task.FromResult(accessToken);
        }
    }
}
