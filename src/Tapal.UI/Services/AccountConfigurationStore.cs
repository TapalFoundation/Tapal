using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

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
    string FocusNotificationMode = NotificationAccountPolicy.UseGlobal);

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

public sealed class AccountConfigurationStore
{
    private const string EncryptionKeyName = "tapal.account-configuration.key.v1";
    private const string EncryptionContext = "Tapal.AccountConfiguration.v1";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan SyncQuiescenceTimeout = TimeSpan.FromMinutes(5);

    private static readonly IReadOnlyList<string> GmailOAuthScopes =
    [
        "https://www.googleapis.com/auth/gmail.modify",
        "https://www.googleapis.com/auth/gmail.send",
        "https://www.googleapis.com/auth/gmail.compose",
        "https://www.googleapis.com/auth/contacts"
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
    private readonly string syncLockDirectory;
    private readonly EncryptedPrivateJsonFileStore privateFileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public AccountConfigurationStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "mail-accounts.json");
        lockPath = path + ".lock";
        syncLockDirectory = Path.Combine(platformServices.Paths.ConfigDirectory, "account-sync-locks");
        privateFileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            EncryptionKeyName,
            EncryptionContext);
    }

    public async Task<IReadOnlyList<StoredImapSmtpAccount>> ListAsync(CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            return await ReadUnlockedAsync(cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task SaveAsync(StoredImapSmtpAccount account, CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            var accounts = (await ReadUnlockedAsync(cancellationToken)).ToList();
            var index = accounts.FindIndex(item => item.AccountId == account.AccountId);
            if (index >= 0)
            {
                accounts[index] = account;
            }
            else
            {
                accounts.Add(account);
            }

            await WriteAsync(accounts, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<bool> RemoveAsync(string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            var accounts = (await ReadUnlockedAsync(cancellationToken)).ToList();
            var removed = accounts.RemoveAll(account =>
                string.Equals(account.AccountId, accountId, StringComparison.Ordinal)) > 0;
            if (!removed)
            {
                return false;
            }

            await WriteAsync(accounts, cancellationToken);
            return true;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<StoredImapSmtpAccount?> UpdateAsync(
        string accountId,
        Func<StoredImapSmtpAccount, StoredImapSmtpAccount> update,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(update);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            var accounts = (await ReadUnlockedAsync(cancellationToken)).ToList();
            var index = accounts.FindIndex(account =>
                string.Equals(account.AccountId, accountId, StringComparison.Ordinal));
            if (index < 0)
            {
                return null;
            }

            var updated = update(accounts[index]);
            if (!string.Equals(updated.AccountId, accountId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("An account configuration update cannot change the account ID.");
            }

            if (ReferenceEquals(updated, accounts[index]))
            {
                return accounts[index];
            }

            accounts[index] = updated;
            await WriteAsync(accounts, cancellationToken);
            return updated;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public FileStream? TryAcquireAccountSyncLease(string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        Directory.CreateDirectory(syncLockDirectory);
        try
        {
            return OpenPrivateFileStream(
                AccountSyncLockPath(accountId),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public async Task WaitForAccountSyncQuiescenceAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var lease = TryAcquireAccountSyncLease(accountId);
            if (lease is not null)
            {
                return;
            }

            if (stopwatch.Elapsed >= SyncQuiescenceTimeout)
            {
                throw new TimeoutException(
                    "Tapal is still finishing work for this account in another window. Close that window or wait for sync to finish, then retry.");
            }

            await Task.Delay(LockRetryDelay, cancellationToken);
        }
    }

    private async Task WriteAsync(
        IReadOnlyCollection<StoredImapSmtpAccount> accounts,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        DeleteStaleTemporaryFiles(directory);
        var temporaryPath = Path.Combine(directory, $".mail-accounts.{Guid.NewGuid():N}.tmp");
        var orderedAccounts = accounts.OrderBy(item => item.DisplayName).ToArray();
        var bytes = await privateFileStore.EncryptToUtf8JsonAsync(
            orderedAccounts,
            AppJsonSerializer.TypeInfo<StoredImapSmtpAccount[]>(JsonOptions),
            cancellationToken);

        try
        {
            await using (var stream = OpenPrivateFileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
            RestrictFilePermissions(path);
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

    private static void DeleteStaleTemporaryFiles(string directory)
    {
        foreach (var stalePath in Directory.EnumerateFiles(
                     directory,
                     ".mail-accounts.*.tmp",
                     SearchOption.TopDirectoryOnly))
        {
            try
            {
                File.Delete(stalePath);
            }
            catch (IOException)
            {
                // A stale file is harmless; the next successful mutation retries cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Keep the existing configuration usable when cleanup permissions are narrower.
            }
        }
    }

    private async Task<FileStream> AcquireProcessLockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return OpenPrivateFileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
            }
            catch (IOException) when (stopwatch.Elapsed < LockTimeout)
            {
                await Task.Delay(LockRetryDelay, cancellationToken);
            }
            catch (IOException exception)
            {
                throw new TimeoutException(
                    "Tapal could not safely lock the account configuration. Close other Tapal instances and retry.",
                    exception);
            }
        }
    }

    private async Task<IReadOnlyList<StoredImapSmtpAccount>> ReadUnlockedAsync(
        CancellationToken cancellationToken)
    {
        var accounts = await privateFileStore.LoadAsync<StoredImapSmtpAccount[]>(
            AppJsonSerializer.TypeInfo<StoredImapSmtpAccount[]>(JsonOptions),
            AccountsAreValid,
            (legacyAccounts, token) => WriteAsync(legacyAccounts, token),
            cancellationToken);
        return accounts ?? [];
    }

    private static bool AccountsAreValid(StoredImapSmtpAccount[] accounts) =>
        accounts.All(account => account is not null && !string.IsNullOrWhiteSpace(account.AccountId)) &&
        accounts.Select(account => account.AccountId).Distinct(StringComparer.Ordinal).Count() == accounts.Length;

    private static FileStream OpenPrivateFileStream(
        string filePath,
        FileMode mode,
        FileAccess access,
        FileShare share,
        int bufferSize,
        FileOptions options)
    {
        var stream = new FileStream(filePath, mode, access, share, bufferSize, options);
        try
        {
            RestrictFilePermissions(filePath);
            return stream;
        }
        catch
        {
            stream.Dispose();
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

    private string AccountSyncLockPath(string accountId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(accountId));
        return Path.Combine(syncLockDirectory, $"{Convert.ToHexStringLower(digest.AsSpan(0, 16))}.lock");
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
            MaxMessagesPerFolder: account.MaxMessagesPerFolder);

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
}
