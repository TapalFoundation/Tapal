using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class AccountConfigurationStoreTests
{
    [Fact]
    public async Task Independent_store_instances_preserve_concurrent_saves_and_removals()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var stores = await Task.WhenAll(Enumerable.Range(0, 24)
            .Select(_ => fixture.CreateIndependentStoreAsync()));
        Directory.CreateDirectory(fixture.Platform.Paths.ConfigDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Platform.Paths.ConfigDirectory, ".mail-accounts.interrupted.tmp"),
            "incomplete");

        await Task.WhenAll(stores.Select((store, index) =>
            fixture.SaveAsync(store, Account(index), CancellationToken.None)));

        var saved = await stores[0].ListAsync(CancellationToken.None);
        Assert.Equal(24, saved.Count);
        Assert.Equal(24, saved.Select(account => account.AccountId).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(
            TemporaryFiles(fixture.Platform.Paths.ConfigDirectory),
            path => !path.EndsWith(".mail-accounts.interrupted.tmp", StringComparison.Ordinal));

        var configurationPath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "mail-accounts.json");
        var encrypted = await File.ReadAllTextAsync(configurationPath);
        using var envelope = JsonDocument.Parse(encrypted);
        Assert.Equal("AES-256-GCM", envelope.RootElement.GetProperty("algorithm").GetString());
        Assert.DoesNotContain("account-00@example.com", encrypted, StringComparison.Ordinal);
        Assert.DoesNotContain("imap.example.com", encrypted, StringComparison.Ordinal);
        AssertOwnerOnly(configurationPath);
        AssertOwnerOnly(configurationPath + ".lock");

        await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
                fixture.RemoveAsync(stores[index], $"account-{index:D2}", CancellationToken.None));
            Assert.Contains("exact-operation", error.Message, StringComparison.OrdinalIgnoreCase);
        }));

        var remaining = await stores[^1].ListAsync(CancellationToken.None);
        Assert.Equal(24, remaining.Count);
        Assert.DoesNotContain(
            TemporaryFiles(fixture.Platform.Paths.ConfigDirectory),
            path => !path.EndsWith(".mail-accounts.interrupted.tmp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lock_wait_honors_cancellation_and_preserves_existing_configuration()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var store = new AccountConfigurationStore(fixture.Platform, fixture.LocalStore);
        await fixture.SaveAsync(store, Account(1), CancellationToken.None);

        var lockPath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "mail-accounts.json.lock");
        var second = await fixture.CreateIndependentStoreAsync();
        await using var owner = await second.AcquireAccountSyncLeaseAsync("account-02", CancellationToken.None);
        await using (new FileStream(
                         lockPath,
                         FileMode.OpenOrCreate,
                         FileAccess.ReadWrite,
                         FileShare.None,
                         bufferSize: 1,
                         FileOptions.Asynchronous))
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                second.SaveAsync(Account(2), cancellation.Token, owner));
        }

        var accounts = await store.ListAsync(CancellationToken.None);
        var existing = Assert.Single(accounts);
        Assert.Equal("account-01", existing.AccountId);
        Assert.Empty(TemporaryFiles(fixture.Platform.Paths.ConfigDirectory));
    }

    [Fact]
    public async Task Legacy_account_without_notification_mode_defaults_to_global()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        Directory.CreateDirectory(fixture.Platform.Paths.ConfigDirectory);
        var account = Account(1);
        var legacy = JsonSerializer.Serialize(new[]
        {
            new
            {
                account.AccountId,
                account.DisplayName,
                account.EmailAddress,
                account.ProviderProfileId,
                account.ImapHost,
                account.ImapPort,
                account.ImapSecurity,
                account.SmtpHost,
                account.SmtpPort,
                account.SmtpSecurity,
                account.AuthenticationKind,
                account.CredentialUserName,
                account.SecretName,
                account.MaxMessagesPerFolder,
                account.DownloadBodies,
                account.SyncPolicy,
                account.Health
            }
        });
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Platform.Paths.ConfigDirectory, "mail-accounts.json"),
            legacy);

        var restored = Assert.Single(
            await new AccountConfigurationStore(fixture.Platform, fixture.LocalStore).ListAsync(CancellationToken.None));

        Assert.Equal(NotificationAccountPolicy.UseGlobal, restored.NotificationMode);
        Assert.Equal(NotificationAccountPolicy.UseGlobal, restored.FocusNotificationMode);
        var migrated = await File.ReadAllTextAsync(
            Path.Combine(fixture.Platform.Paths.ConfigDirectory, "mail-accounts.json"));
        Assert.Contains("AES-256-GCM", migrated, StringComparison.Ordinal);
        Assert.DoesNotContain(account.EmailAddress, migrated, StringComparison.Ordinal);
        Assert.DoesNotContain(account.ImapHost, migrated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tampered_or_keyless_configuration_is_retained_and_cannot_be_overwritten()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var store = new AccountConfigurationStore(fixture.Platform, fixture.LocalStore);
        await fixture.SaveAsync(store, Account(1), CancellationToken.None);
        var configurationPath = Path.Combine(fixture.Platform.Paths.ConfigDirectory, "mail-accounts.json");
        var original = await File.ReadAllTextAsync(configurationPath);
        var envelope = JsonSerializer.Deserialize<EncryptedPrivateJsonDocument>(
            original,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(envelope);
        var tampered = envelope with
        {
            Ciphertext = (envelope.Ciphertext[0] == 'A' ? 'B' : 'A') + envelope.Ciphertext[1..]
        };
        var tamperedText = JsonSerializer.Serialize(tampered);
        await File.WriteAllTextAsync(configurationPath, tamperedText);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.ListAsync(CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.SaveAsync(store, Account(2), CancellationToken.None));
        Assert.Equal(tamperedText, await File.ReadAllTextAsync(configurationPath));

        await File.WriteAllTextAsync(configurationPath, original);
        await fixture.Platform.SecretStore.DeleteAsync(
            "tapal.account-configuration.key.v1",
            CancellationToken.None);
        var reloadStore = await fixture.CreateIndependentStoreAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reloadStore.ListAsync(CancellationToken.None));
        Assert.Equal(original, await File.ReadAllTextAsync(configurationPath));
    }

    private static IEnumerable<string> TemporaryFiles(string configDirectory) =>
        Directory.Exists(configDirectory)
            ? Directory.EnumerateFiles(configDirectory, ".mail-accounts.*.tmp", SearchOption.TopDirectoryOnly)
            : [];

    private static void AssertOwnerOnly(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path));
        }
    }

    private static StoredImapSmtpAccount Account(int index) =>
        new(
            AccountId: $"account-{index:D2}",
            DisplayName: $"Account {index:D2}",
            EmailAddress: $"account-{index:D2}@example.com",
            ProviderProfileId: "custom-imap-smtp",
            ImapHost: "imap.example.com",
            ImapPort: 993,
            ImapSecurity: MailTransportSecurity.SslTls,
            SmtpHost: "smtp.example.com",
            SmtpPort: 587,
            SmtpSecurity: MailTransportSecurity.StartTls,
            AuthenticationKind: MailAuthenticationKind.BasicPassword,
            CredentialUserName: $"account-{index:D2}@example.com",
            SecretName: $"mail.account.account-{index:D2}.credential",
            MaxMessagesPerFolder: 100,
            DownloadBodies: true,
            SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
            Health: ProductionDefaults.NotConfiguredHealth);

    private sealed class StoreFixture : IAsyncDisposable
    {
        private readonly string root;

        private StoreFixture(LocalDevelopmentPlatformServices platform, SqliteLocalMailStore localStore, string root)
        {
            this.root = root;
            Platform = platform;
            LocalStore = localStore;
        }

        public LocalDevelopmentPlatformServices Platform { get; }

        public SqliteLocalMailStore LocalStore { get; }

        public static async Task<StoreFixture> CreateAsync()
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                $"tapal-account-config-tests-{Guid.NewGuid():N}");
            var platform = new LocalDevelopmentPlatformServices(root);
            var localStore = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                platform.SecretStore);
            await localStore.InitializeAsync(CancellationToken.None);
            return new StoreFixture(platform, localStore, root);
        }

        public async Task<AccountConfigurationStore> CreateIndependentStoreAsync()
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(Platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(Platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                Platform.SecretStore);
            await store.InitializeAsync(CancellationToken.None);
            return new AccountConfigurationStore(Platform, store);
        }

        public async Task SaveAsync(AccountConfigurationStore store, StoredImapSmtpAccount account, CancellationToken cancellationToken)
        {
            await using var owner = await store.AcquireAccountSyncLeaseAsync(account.AccountId, cancellationToken);
            await store.SaveAsync(account, cancellationToken, owner);
        }

        public async Task<bool> RemoveAsync(AccountConfigurationStore store, string accountId, CancellationToken cancellationToken)
        {
            await using var owner = await store.AcquireAccountSyncLeaseAsync(accountId, cancellationToken);
            return await store.RemoveAsync(accountId, cancellationToken, owner);
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
            return ValueTask.CompletedTask;
        }
    }
}
