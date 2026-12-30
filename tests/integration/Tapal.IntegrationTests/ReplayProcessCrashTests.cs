using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.App.Services;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

public sealed class ReplayProcessCrashTests
{
    [Fact]
    public async Task Killed_task_transaction_rolls_back_and_store_remains_writable()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-process-crash-").FullName;
        Process? child = null;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var committed = await store.SaveAsync(
                new LocalTaskDraft(null, "Committed before crash", string.Empty, LocalTaskStatus.Open),
                CancellationToken.None);
            var databasePath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");

            child = Process.Start(CreateTaskTransactionCrashHostStartInfo(databasePath));
            Assert.NotNull(child);
            var readyLine = await child.StandardOutput.ReadLineAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.StartsWith("TASK_TRANSACTION_OPEN ", readyLine, StringComparison.Ordinal);

            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(0, child.ExitCode);
            SqliteConnection.ClearAllPools();

            var reopened = new SqliteLocalTaskStore(
                new LocalDevelopmentPlatformServices(root),
                new LocalTaskStore(new LocalDevelopmentPlatformServices(root)),
                encryptAtRest: false);
            var recovered = await reopened.SearchAsync(
                new LocalTaskQuery(IncludeClosed: true),
                new PageRequest(0, 40),
                CancellationToken.None);
            Assert.Equal(1, recovered.Total);
            Assert.Equal(committed.Id, Assert.Single(recovered.Items).Id);
            Assert.DoesNotContain(recovered.Items, task => task.Id.StartsWith("interrupted-task-", StringComparison.Ordinal));

            var afterRecovery = await reopened.SaveAsync(
                new LocalTaskDraft(null, "Saved after crash recovery", string.Empty, LocalTaskStatus.Open),
                CancellationToken.None);
            Assert.NotNull(await reopened.GetAsync(afterRecovery.Id, CancellationToken.None));
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }

            child?.Dispose();
            SqliteConnection.ClearAllPools();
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
    }

    [Fact]
    public async Task Killed_account_configuration_write_preserves_last_document_and_recovers_lock_and_temp_file()
    {
        var root = Directory.CreateTempSubdirectory("tapal-account-config-process-crash-").FullName;
        const string interruptedAccountId = "acct-interrupted-write";
        Process? child = null;
        try
        {
            var configuration = CreateAccountConfigurationStore(new LocalDevelopmentPlatformServices(root));
            await using (var owner = await configuration.AcquireAccountSyncLeaseAsync("acct-existing", CancellationToken.None))
            {
                await configuration.SaveAsync(Account("acct-existing", "Existing Account"), CancellationToken.None, owner);
            }

            child = Process.Start(CreateAccountConfigurationCrashHostStartInfo(root, interruptedAccountId));
            Assert.NotNull(child);
            var readyLine = await child.StandardOutput.ReadLineAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("CRASH_WRITE_READY", readyLine);

            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var standardError = await child.StandardError.ReadToEndAsync(CancellationToken.None);
            Assert.NotEqual(0, child.ExitCode);
            Assert.Contains("Intentional account-configuration atomic-write crash test", standardError, StringComparison.Ordinal);

            var afterCrash = await configuration.ListAsync(CancellationToken.None);
            var existing = Assert.Single(afterCrash);
            Assert.Equal("acct-existing", existing.AccountId);
            Assert.DoesNotContain(afterCrash, account => account.AccountId == interruptedAccountId);
            var crashRemnants = TemporaryAccountConfigurationFiles(root)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            Assert.NotEmpty(crashRemnants);

            var recoveredConfiguration = CreateAccountConfigurationStore(new LocalDevelopmentPlatformServices(root));
            await using (var owner = await recoveredConfiguration.AcquireAccountSyncLeaseAsync("acct-recovered", CancellationToken.None))
            {
                await recoveredConfiguration.SaveAsync(
                    Account("acct-recovered", "Recovered Account"),
                    CancellationToken.None,
                    owner);
            }

            var recovered = await configuration.ListAsync(CancellationToken.None);
            Assert.Equal(2, recovered.Count);
            Assert.Contains(recovered, account => account.AccountId == "acct-existing");
            Assert.Contains(recovered, account => account.AccountId == "acct-recovered");
            Assert.DoesNotContain(recovered, account => account.AccountId == interruptedAccountId);
            Assert.Equal(
                crashRemnants,
                TemporaryAccountConfigurationFiles(root)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToArray());
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }

            child?.Dispose();
            SqliteConnection.ClearAllPools();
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
    }

    [Fact]
    public async Task Killed_process_releases_account_sync_lease_for_another_process()
    {
        var root = Directory.CreateTempSubdirectory("tapal-account-sync-process-lock-").FullName;
        const string accountId = "acct-cross-process-sync";
        Process? child = null;
        try
        {
            child = Process.Start(CreateAccountSyncLeaseHostStartInfo(root, accountId));
            Assert.NotNull(child);
            var lockedLine = await child.StandardOutput.ReadLineAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal($"LOCKED {accountId}", lockedLine);

            var configuration = CreateAccountConfigurationStore(new LocalDevelopmentPlatformServices(root));
            Assert.Null(configuration.TryAcquireAccountSyncLease(accountId));

            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await using var recovered = configuration.TryAcquireAccountSyncLease(accountId);
            Assert.NotNull(recovered);
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }

            child?.Dispose();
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
    }

    [Theory]
    [InlineData(MessageOperationKind.Archive, false)]
    [InlineData(MessageOperationKind.Send, true)]
    public async Task Killed_replay_process_recovers_idempotent_work_and_quarantines_uncertain_send(
        MessageOperationKind kind,
        bool expectsReview)
    {
        var root = Directory.CreateTempSubdirectory("tapal-replay-process-crash-").FullName;
        const string accountId = "acct-process-crash";
        var operationId = $"{kind.ToString().ToLowerInvariant()}-process-crash";
        var databasePath = Path.Combine(root, "tapal.db");
        var blobRoot = Path.Combine(root, "blobs");
        Process? child = null;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = CreateStore(databasePath, blobRoot);
            var settings = new ImapSmtpAccountSettings(
                AccountId: accountId,
                DisplayName: "Process Crash Account",
                EmailAddress: $"{accountId}@example.test",
                Imap: new MailServerEndpoint("imap.example.test", 993, MailTransportSecurity.SslTls),
                Smtp: new MailServerEndpoint("smtp.example.test", 587, MailTransportSecurity.StartTls),
                Pop3: null,
                Credential: new MailCredentialReference(
                    MailAuthenticationKind.BasicPassword,
                    $"{accountId}@example.test",
                    $"mail.account.{accountId}.credential"),
                MaxMessagesPerFolder: 100);
            var (configStore, _) = await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
                platform,
                store,
                settings,
                secretValue: $"secret-{accountId}",
                cancellationToken: CancellationToken.None);

            string payload;
            string? messageId;
            if (kind == MessageOperationKind.Archive)
            {
                messageId = "message-1";
                await store.UpsertFoldersAsync(
                    [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                    CancellationToken.None);
                var summary = new MailMessageSummary(
                    messageId,
                    accountId,
                    $"{accountId}-inbox",
                    "sender@example.test",
                    [$"{accountId}@example.test"],
                    [],
                    "Crash test message",
                    "Body preview",
                    DateTimeOffset.UtcNow,
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: null,
                    ProviderMessageId: "1");
                var ingest = await store.UpsertProviderMessageSummariesAsync(
                    [new ProviderMessageSnapshot(summary, new RemoteMessageLocation("INBOX", "1", 1))],
                    CancellationToken.None);
                Assert.Equal(1, ingest.Applied);
                payload = ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Archive,
                    new ArchiveMailOperation(new RemoteMessageLocation("INBOX", "1", 1), "Archive"));
            }
            else
            {
                messageId = null;
                payload = ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Send,
                    new SendMailRequest(
                        From: $"{accountId}@example.test",
                        To: ["recipient@example.test"],
                        Cc: [],
                        Bcc: [],
                        Subject: "Crash test send",
                        PlainTextBody: "Body",
                        HtmlBody: null,
                        Attachments: []));
            }

            await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
                configStore,
                store,
                new QueuedMailOperation(
                    operationId,
                    kind,
                    accountId,
                    messageId,
                    DateTimeOffset.UtcNow,
                    payload,
                    AttemptCount: 0),
                CancellationToken.None);

            const int leaseMilliseconds = 300;
            child = Process.Start(CreateCrashHostStartInfo(
                databasePath,
                blobRoot,
                accountId,
                operationId,
                leaseMilliseconds));
            Assert.NotNull(child);
            var claimedLine = await child.StandardOutput.ReadLineAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal($"CLAIMED {operationId}", claimedLine);

            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(0, child.ExitCode);
            await Task.Delay(leaseMilliseconds + 250);

            var reopened = CreateStore(databasePath, blobRoot);
            var recovered = await reopened.ClaimPendingOperationsAsync(
                accountId,
                1,
                "recovery-worker",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(1),
                CancellationToken.None);
            var visible = Assert.Single(await reopened.ListQueuedOperationsAsync(10, CancellationToken.None));

            if (expectsReview)
            {
                Assert.Empty(recovered);
                Assert.True(visible.RequiresReview);
                Assert.Contains("Review Sent or Drafts", visible.LastError, StringComparison.Ordinal);
            }
            else
            {
                var claimed = Assert.Single(recovered);
                Assert.Equal(operationId, claimed.Id);
                Assert.Equal(1, claimed.AttemptCount);
                Assert.Contains("Provider state must be verified", claimed.LastError, StringComparison.Ordinal);
                Assert.False(visible.RequiresReview);
            }
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }

            child?.Dispose();
            SqliteConnection.ClearAllPools();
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
    }

    private static AccountConfigurationStore CreateAccountConfigurationStore(
        LocalDevelopmentPlatformServices platform) =>
        new(
            platform,
            new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false),
                platform.SecretStore));

    private static SqliteLocalMailStore CreateStore(string databasePath, string blobRoot) =>
        new(
            new TapalStoreOptions(
                DatabasePath: databasePath,
                BlobRoot: blobRoot,
                EncryptAtRest: false,
                EnableFullTextSearch: true));

    private static ProcessStartInfo CreateCrashHostStartInfo(
        string databasePath,
        string blobRoot,
        string accountId,
        string operationId,
        int leaseMilliseconds)
    {
        var startInfo = CreateHostStartInfo();
        startInfo.ArgumentList.Add(databasePath);
        startInfo.ArgumentList.Add(blobRoot);
        startInfo.ArgumentList.Add(accountId);
        startInfo.ArgumentList.Add(operationId);
        startInfo.ArgumentList.Add(leaseMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return startInfo;
    }

    private static ProcessStartInfo CreateAccountSyncLeaseHostStartInfo(string root, string accountId)
    {
        var startInfo = CreateHostStartInfo();
        startInfo.ArgumentList.Add("--account-sync-lease");
        startInfo.ArgumentList.Add(root);
        startInfo.ArgumentList.Add(accountId);
        return startInfo;
    }

    private static ProcessStartInfo CreateAccountConfigurationCrashHostStartInfo(string root, string accountId)
    {
        var startInfo = CreateHostStartInfo();
        startInfo.ArgumentList.Add("--account-config-crash-write");
        startInfo.ArgumentList.Add(root);
        startInfo.ArgumentList.Add(accountId);
        return startInfo;
    }

    private static ProcessStartInfo CreateTaskTransactionCrashHostStartInfo(string databasePath)
    {
        var startInfo = CreateHostStartInfo();
        startInfo.ArgumentList.Add("--task-transaction-crash");
        startInfo.ArgumentList.Add(databasePath);
        return startInfo;
    }

    private static IEnumerable<string> TemporaryAccountConfigurationFiles(string root)
    {
        var configDirectory = Path.Combine(root, "config");
        return Directory.Exists(configDirectory)
            ? Directory.EnumerateFiles(
                configDirectory,
                ".mail-accounts.*.tmp",
                SearchOption.TopDirectoryOnly)
            : [];
    }

    private static StoredImapSmtpAccount Account(string accountId, string displayName) =>
        new(
            AccountId: accountId,
            DisplayName: displayName,
            EmailAddress: $"{accountId}@example.test",
            ProviderProfileId: "custom-imap-smtp",
            ImapHost: "imap.example.test",
            ImapPort: 993,
            ImapSecurity: Tapal.Providers.ImapSmtp.Configuration.MailTransportSecurity.SslTls,
            SmtpHost: "smtp.example.test",
            SmtpPort: 587,
            SmtpSecurity: Tapal.Providers.ImapSmtp.Configuration.MailTransportSecurity.StartTls,
            AuthenticationKind: MailAuthenticationKind.BasicPassword,
            CredentialUserName: $"{accountId}@example.test",
            SecretName: $"mail.account.{accountId}.credential",
            MaxMessagesPerFolder: 100,
            DownloadBodies: true,
            SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
            Health: ProductionDefaults.NotConfiguredHealth);

    private static ProcessStartInfo CreateHostStartInfo()
    {
        var hostAssembly = TestHostArtifacts.Require(TestHostArtifact.ReplayCrashHost);

        var startInfo = new ProcessStartInfo(
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(hostAssembly);
        return startInfo;
    }

}
