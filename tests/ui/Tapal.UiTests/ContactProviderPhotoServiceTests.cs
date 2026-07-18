using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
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
        var platform = new LocalDevelopmentPlatformServices(root);
        await platform.SecretStore.SaveAsync("gmail-photo-secret", "gmail-token", CancellationToken.None);
        var gmail = new FakeGmailContactPhotoClient(
            new ContactPhotoDownload([0x89, 0x50, 0x4E, 0x47], "image/png"));
        var service = new ContactProviderPhotoService(
            gmail,
            new FakeGraphContactPhotoClient(),
            platform.SecretStore,
            platform);

        var account = NativeGmailAccount();
        var result = await service.CacheProviderPhotoAsync(
            new Contact(
                "contact-photo-cache",
                "Cache Photo",
                ["cache.photo@example.com"],
                ExternalUid: "people/cache-photo",
                PhotoUri: "https://people.example.test/photo/cache-photo.jpg"),
            account,
            CancellationToken.None);

        Assert.True(result.Succeeded);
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
    public async Task Contact_provider_photo_service_uses_refresh_aware_access_token_provider()
    {
        var platform = new LocalDevelopmentPlatformServices(root);
        var gmail = new FakeGmailContactPhotoClient(
            new ContactPhotoDownload([0x89, 0x50, 0x4E, 0x47], "image/png"));
        var accessTokenProvider = new FakeAccessTokenProvider("refreshed-access-token");
        var service = new ContactProviderPhotoService(
            gmail,
            new FakeGraphContactPhotoClient(),
            platform.SecretStore,
            platform,
            accessTokenProvider);

        var result = await service.CacheProviderPhotoAsync(
            new Contact(
                "contact-photo-refresh",
                "Refresh Photo",
                ["refresh.photo@example.com"],
                ExternalUid: "people/refresh-photo"),
            NativeGmailAccount(),
            CancellationToken.None);

        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal("gmail", accessTokenProvider.ProviderId);
        Assert.Equal("gmail-photo-secret", accessTokenProvider.CredentialSecretName);
        Assert.Equal("refreshed-access-token", gmail.AccessToken);
    }

    [Fact]
    public async Task Contact_provider_photo_service_prunes_only_the_removed_account_cache()
    {
        var platform = new LocalDevelopmentPlatformServices(root);
        await platform.SecretStore.SaveAsync("gmail-photo-secret", "gmail-token", CancellationToken.None);
        var service = new ContactProviderPhotoService(
            new FakeGmailContactPhotoClient(new ContactPhotoDownload([0x89, 0x50, 0x4E, 0x47], "image/png")),
            new FakeGraphContactPhotoClient(),
            platform.SecretStore,
            platform);
        var removedAccount = NativeGmailAccount();
        var retainedAccount = NativeGmailAccount() with { AccountId = "gmail-photo-retained" };

        var removedPhoto = await service.CacheProviderPhotoAsync(
            new Contact("removed-photo", "Removed Photo", ["removed@example.com"], ExternalUid: "people/removed"),
            removedAccount,
            CancellationToken.None);
        var retainedPhoto = await service.CacheProviderPhotoAsync(
            new Contact("retained-photo", "Retained Photo", ["retained@example.com"], ExternalUid: "people/retained"),
            retainedAccount,
            CancellationToken.None);

        var result = await service.PruneAccountCachedPhotosAsync(
            removedAccount.AccountId,
            CancellationToken.None);

        Assert.Equal(1, result.RemovedPhotos);
        Assert.Equal(1, result.RemovedMetadataFiles);
        Assert.False(File.Exists(removedPhoto.CachedPhotoUri));
        Assert.False(File.Exists(removedPhoto.CachedPhotoUri + ".json"));
        Assert.True(File.Exists(retainedPhoto.CachedPhotoUri));
        Assert.True(File.Exists(retainedPhoto.CachedPhotoUri + ".json"));
    }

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
