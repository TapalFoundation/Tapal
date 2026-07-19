using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

SqliteRuntime.ConfigureProvider(SQLitePCL.Batteries_V2.Init);

if (args.Length == 2 && string.Equals(args[0], "--task-transaction-crash", StringComparison.Ordinal))
{
    SqliteRuntime.Initialize();
    await using var connection = new SqliteConnection(
        new SqliteConnectionStringBuilder
        {
            DataSource = args[1],
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
    await connection.OpenAsync();
    await using (var settings = connection.CreateCommand())
    {
        settings.CommandText = """
            PRAGMA busy_timeout = 10000;
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA wal_autocheckpoint = 0;
            PRAGMA cache_size = 10;
            """;
        await settings.ExecuteNonQueryAsync();
    }

    await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
    for (var index = 0; index < 256; index++)
    {
        var id = $"interrupted-task-{index:D3}";
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO local_tasks (
                id, title, notes, status, created_at_utc, updated_at_utc,
                due_at_utc, reminder_at_utc, completed_at_utc,
                source_message_id, source_account_id, source_message_subject, source_sender,
                writeback_review_state, writeback_provider_account_id,
                reminder_notified_at_utc, native_scheduled_at_utc, native_scheduled_for_utc)
            VALUES (
                $id, $title, $notes, 'Open', $createdAt, $updatedAt,
                NULL, NULL, NULL, NULL, NULL, NULL, NULL,
                'LocalOnly', NULL, NULL, NULL, NULL);

            INSERT INTO local_tasks_fts (task_id, title, notes, source_subject, source_sender)
            VALUES ($id, $title, $notes, NULL, NULL);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$title", $"Interrupted task {index:D3}");
        command.Parameters.AddWithValue("$notes", new string('X', 8_000));
        command.Parameters.AddWithValue("$createdAt", "2030-01-01T00:00:00.0000000+00:00");
        command.Parameters.AddWithValue("$updatedAt", "2030-01-01T00:00:00.0000000+00:00");
        await command.ExecuteNonQueryAsync();
    }

    var walPath = args[1] + "-wal";
    if (!File.Exists(walPath) || new FileInfo(walPath).Length <= 32)
    {
        Console.Error.WriteLine("The uncommitted task transaction did not reach the WAL.");
        return 6;
    }

    Console.WriteLine($"TASK_TRANSACTION_OPEN {new FileInfo(walPath).Length}");
    await Console.Out.FlushAsync();
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}

if (args.Length == 3 && string.Equals(args[0], "--account-config-crash-write", StringComparison.Ordinal))
{
    var platform = new LocalDevelopmentPlatformServices(args[1]);
    var configuration = new AccountConfigurationStore(platform);
    var configDirectory = platform.Paths.ConfigDirectory;
    using var monitorCancellation = new CancellationTokenSource();
    var crashMonitor = Task.Run(async () =>
    {
        while (!monitorCancellation.IsCancellationRequested)
        {
            if (Directory.Exists(configDirectory) &&
                Directory.EnumerateFiles(
                    configDirectory,
                    ".mail-accounts.*.tmp",
                    SearchOption.TopDirectoryOnly).Any())
            {
                Environment.FailFast("Intentional account-configuration atomic-write crash test.");
            }

            await Task.Delay(1, monitorCancellation.Token);
        }
    });

    Console.WriteLine("CRASH_WRITE_READY");
    await Console.Out.FlushAsync();
    await configuration.SaveAsync(
        new StoredImapSmtpAccount(
            AccountId: args[2],
            DisplayName: new string('X', 16 * 1024 * 1024),
            EmailAddress: "crash-write@example.test",
            ProviderProfileId: "custom-imap-smtp",
            ImapHost: "imap.example.test",
            ImapPort: 993,
            ImapSecurity: MailTransportSecurity.SslTls,
            SmtpHost: "smtp.example.test",
            SmtpPort: 587,
            SmtpSecurity: MailTransportSecurity.StartTls,
            AuthenticationKind: MailAuthenticationKind.BasicPassword,
            CredentialUserName: "crash-write@example.test",
            SecretName: "mail.account.crash-write.credential",
            MaxMessagesPerFolder: 100,
            DownloadBodies: true,
            SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
            Health: ProductionDefaults.NotConfiguredHealth),
        CancellationToken.None);
    monitorCancellation.Cancel();
    try
    {
        await crashMonitor;
    }
    catch (OperationCanceledException)
    {
    }

    Console.Error.WriteLine("The account configuration write completed before the crash boundary was observed.");
    return 5;
}

if (args.Length == 3 && string.Equals(args[0], "--account-sync-lease", StringComparison.Ordinal))
{
    var platform = new LocalDevelopmentPlatformServices(args[1]);
    var configuration = new AccountConfigurationStore(platform);
    await using var syncLease = configuration.TryAcquireAccountSyncLease(args[2]);
    if (syncLease is null)
    {
        Console.Error.WriteLine("The requested account sync lease could not be acquired.");
        return 4;
    }

    Console.WriteLine($"LOCKED {args[2]}");
    await Console.Out.FlushAsync();
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}

if (args.Length != 5 ||
    !int.TryParse(args[4], out var leaseMilliseconds) ||
    leaseMilliseconds < 50)
{
    Console.Error.WriteLine("Usage: Tapal.ReplayCrashHost <database> <blobs> <account> <operation> <lease-ms>");
    return 2;
}

var store = new SqliteLocalMailStore(
    new TapalStoreOptions(
        DatabasePath: args[0],
        BlobRoot: args[1],
        EncryptAtRest: false,
        EnableFullTextSearch: true));
var claimedAt = DateTimeOffset.UtcNow;
var claimed = await store.ClaimPendingOperationsAsync(
    args[2],
    1,
    $"crash-host:{Environment.ProcessId}",
    claimedAt,
    claimedAt.AddMilliseconds(leaseMilliseconds),
    CancellationToken.None);
if (claimed.Count != 1 || !string.Equals(claimed[0].Id, args[3], StringComparison.Ordinal))
{
    Console.Error.WriteLine("The requested operation could not be claimed.");
    return 3;
}

Console.WriteLine($"CLAIMED {claimed[0].Id}");
await Console.Out.FlushAsync();
await Task.Delay(Timeout.InfiniteTimeSpan);
return 0;
