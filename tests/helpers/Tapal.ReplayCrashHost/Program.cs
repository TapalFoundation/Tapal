using Microsoft.Data.Sqlite;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

Tapal.Platform.Desktop.DesktopSqliteProvider.Configure();

if (args.Length == 2 && string.Equals(args[0], "--mail-relative-path-fixture", StringComparison.Ordinal))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = timeout.Token;
    var root = Path.GetFullPath(args[1]);
    var initialDirectory = Path.Combine(root, "initial-cwd");
    var laterDirectory = Path.Combine(root, "later-cwd");
    if (Directory.Exists(initialDirectory) || Directory.Exists(laterDirectory))
        throw new InvalidOperationException("Relative-path fixture requires unused synthetic directories.");
    Directory.CreateDirectory(initialDirectory);
    Directory.CreateDirectory(laterDirectory);
    var previousDirectory = Environment.CurrentDirectory;
    try
    {
        Environment.CurrentDirectory = initialDirectory;
        var relativeStore = new SqliteLocalMailStore(new TapalStoreOptions(
            Path.Combine("mail", "mail.db"), Path.Combine("mail", "blobs"), false, true));
        // Only this dedicated child process changes CWD; the parent never does.
        Environment.CurrentDirectory = laterDirectory;
        var account = new MailAccount("relative-account", "Synthetic relative-path account",
            "relative@example.invalid", MailProviderKind.ImapSmtp, true);
        await relativeStore.UpsertAccountAsync(account, token);
        await relativeStore.UpsertFoldersAsync(
            [new MailFolder("relative-inbox", account.Id, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)], token);
        var summary = new MailMessageSummary("relative-message", account.Id, "relative-inbox",
            "sender@example.invalid", ["relative@example.invalid"], [], "Synthetic relative-path message",
            "Synthetic preview", DateTimeOffset.UtcNow, false, false, false, null);
        await relativeStore.UpsertMessageAsync(new MailMessage(summary, "Synthetic body", null, [], [], false), "", token);
        const string expectedMime = "Subject: Synthetic relative-path message\r\n\r\nSynthetic relative-path MIME.";
        using (var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(expectedMime)))
            await relativeStore.SaveRawMimeAsync(summary.Id, content, token);
        var database = Path.Combine(initialDirectory, "mail", "mail.db");
        var blobRoot = Path.Combine(initialDirectory, "mail", "blobs");
        if (!File.Exists(database) || !Directory.Exists(blobRoot))
            throw new InvalidOperationException("Relative storage followed the later working directory.");
        if (Directory.EnumerateFileSystemEntries(laterDirectory).Any())
            throw new InvalidOperationException("The later working directory contains unexpected storage artifacts.");
        var fresh = new SqliteLocalMailStore(new TapalStoreOptions(database, blobRoot, false, true));
        var accounts = await fresh.ListAccountsAsync(token);
        if (accounts.Count != 1 || accounts[0] != account ||
            await fresh.ReadRawMimeAsync(summary.Id, token) != expectedMime)
            throw new InvalidOperationException("Fresh absolute-path reopen did not retain exact account and MIME content.");
        Console.WriteLine("MAIL_RELATIVE_PATH_RESULT " + JsonSerializer.Serialize(new
        {
            DatabasePath = database,
            BlobRoot = blobRoot,
            LaterDirectory = laterDirectory,
            LaterDirectoryEmpty = true,
            Account = account,
            MessageId = summary.Id,
            RawMime = expectedMime,
            FreshReopenMatched = true
        }));
        return 0;
    }
    finally
    {
        Environment.CurrentDirectory = previousDirectory;
    }
}


if (args.Length == 3 && string.Equals(args[0], "--mail-full-fixture", StringComparison.Ordinal))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = timeout.Token;
    var databasePath = Path.Combine(args[1], "mail.db");
    var options = new TapalStoreOptions(databasePath, Path.Combine(args[1], "blobs"), false, true);
    var mailFixtureStore = new SqliteLocalMailStore(options);
    var baseline = await mailFixtureStore.ReadMessageAsync(args[2], token)
        ?? throw new InvalidOperationException("The synthetic mail baseline is missing.");
    var baselineJson = JsonSerializer.Serialize(baseline);
    string nativeDatabasePath;
    long pageCount;
    await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false
    }.ToString()))
    {
        await connection.OpenAsync(token);
        nativeDatabasePath = SqlitePageLimitAutoExtension.DatabaseFilename(connection.Handle!);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA main.page_count;";
        pageCount = Convert.ToInt64(await command.ExecuteScalarAsync(token));
    }

    LocalStoreFailureException? failure = null;
    var extension = new SqlitePageLimitAutoExtension(nativeDatabasePath, pageCount);
    try
    {
        try
        {
            await mailFixtureStore.UpsertAccountAsync(new MailAccount(
                "disk-full-account", new string('X', 2 * 1024 * 1024),
                "capacity@example.invalid", MailProviderKind.ImapSmtp, true), token);
        }
        catch (LocalStoreFailureException exception)
        {
            failure = exception;
        }
    }
    finally
    {
        extension.Dispose();
    }

    if (extension.CallbackFailure is not null || extension.AffectedConnections == 0 || !extension.Unregistered)
        throw new InvalidOperationException($"Mail disk-full callback did not execute cleanly: {extension.CallbackFailure}");
    if (failure?.Kind != LocalStoreFailureKind.DiskFull ||
        failure.InnerException is not SqliteException { SqliteErrorCode: 13 })
        throw new InvalidOperationException("The public mail write did not translate a real SQLITE_FULL error.", failure);
    if (!failure.UserAction.Contains("free storage", StringComparison.OrdinalIgnoreCase) ||
        failure.Message.Contains(args[1], StringComparison.Ordinal) ||
        failure.UserAction.Contains(args[1], StringComparison.Ordinal))
        throw new InvalidOperationException("Mail disk-full action/redaction contract was not met.");

    var reopened = new SqliteLocalMailStore(options);
    if (JsonSerializer.Serialize(await reopened.ReadMessageAsync(args[2], token)) != baselineJson)
        throw new InvalidOperationException("The complete baseline mail was not retained after SQLITE_FULL.");
    var recovered = new MailAccount("capacity-recovered", "Saved after capacity recovery",
        "recovered@example.invalid", MailProviderKind.ImapSmtp, true);
    await reopened.UpsertAccountAsync(recovered, token);
    var fresh = new SqliteLocalMailStore(options);
    var accounts = await fresh.ListAccountsAsync(token);
    if (!accounts.Contains(recovered) || accounts.Any(account => account.Id == "disk-full-account") ||
        JsonSerializer.Serialize(await fresh.ReadMessageAsync(args[2], token)) != baselineJson)
        throw new InvalidOperationException("Fresh mail reopen did not preserve baseline/recovery or retained a failed write.");
    Console.WriteLine("MAIL_FULL_RESULT " + JsonSerializer.Serialize(new
    {
        SqliteErrorCode = ((SqliteException)failure.InnerException).SqliteErrorCode,
        FailureKind = failure.Kind.ToString(), failure.Message, failure.UserAction,
        extension.AffectedConnections, extension.CallbackFailure, extension.Unregistered,
        BaselinePreserved = true, FailedWriteAbsent = true, Recovered = recovered
    }));
    return 0;
}

if (args.Length == 3 && string.Equals(args[0], "--task-full-fixture", StringComparison.Ordinal))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = timeout.Token;
    var platform = new LocalDevelopmentPlatformServices(args[1]);
    var tasks = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
    var baseline = await tasks.GetAsync(args[2], token)
        ?? throw new InvalidOperationException("The synthetic disk-full baseline is missing.");
    var databasePath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");
    string nativeDatabasePath;
    long pageCount;
    await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false
    }.ToString()))
    {
        await connection.OpenAsync(token);
        nativeDatabasePath = SqlitePageLimitAutoExtension.DatabaseFilename(connection.Handle!);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA main.page_count;";
        pageCount = Convert.ToInt64(await command.ExecuteScalarAsync(token));
    }

    LocalStoreFailureException? failure = null;
    var attemptedWrites = 0;
    var extension = new SqlitePageLimitAutoExtension(nativeDatabasePath, pageCount);
    try
    {
        for (; attemptedWrites < 64 && failure is null; attemptedWrites++)
        {
            try
            {
                await tasks.SaveAsync(new LocalTaskDraft(null,
                    $"Synthetic capacity probe {attemptedWrites:D2}", new string('X', 8_000), LocalTaskStatus.Open), token);
            }
            catch (LocalStoreFailureException exception)
            {
                failure = exception;
            }
        }
    }
    finally
    {
        extension.Dispose();
    }

    if (extension.CallbackFailure is not null || extension.AffectedConnections == 0 || !extension.Unregistered)
        throw new InvalidOperationException($"Disk-full callback did not execute cleanly: {extension.CallbackFailure}");
    if (failure?.Kind != LocalStoreFailureKind.DiskFull ||
        failure.InnerException is not SqliteException { SqliteErrorCode: 13 })
        throw new InvalidOperationException("The public task save did not translate a real SQLITE_FULL error.", failure);
    if (!failure.UserAction.Contains("free storage", StringComparison.OrdinalIgnoreCase) ||
        failure.Message.Contains(args[1], StringComparison.Ordinal))
        throw new InvalidOperationException("Disk-full action/redaction contract was not met.");

    // Recovery uses entirely new unpooled connections with the exact callback
    // removed. No global extension reset or connection-pool intervention occurs.
    var reopened = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
    if (await reopened.GetAsync(baseline.Id, token) != baseline)
        throw new InvalidOperationException("The complete baseline task was not retained after SQLITE_FULL.");
    var recovered = await reopened.SaveAsync(new LocalTaskDraft(null,
        "Saved after capacity recovery", "Synthetic successful write after removing page cap", LocalTaskStatus.Open), token);
    var fresh = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
    if (await fresh.GetAsync(recovered.Id, token) != recovered || await fresh.GetAsync(baseline.Id, token) != baseline)
        throw new InvalidOperationException("A fresh store did not retain baseline and recovery writes.");
    Console.WriteLine("TASK_FULL_RESULT " + JsonSerializer.Serialize(new
    {
        SqliteErrorCode = ((SqliteException)failure.InnerException).SqliteErrorCode,
        FailureKind = failure.Kind.ToString(),
        failure.Message,
        failure.UserAction,
        extension.AffectedConnections,
        extension.CallbackFailure,
        extension.Unregistered,
        AttemptedWrites = attemptedWrites,
        BaselinePreserved = true,
        Recovered = recovered
    }));
    return 0;
}

if (args.Length == 3 && string.Equals(args[0], "--task-lifecycle-save", StringComparison.Ordinal))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    var platform = new LocalDevelopmentPlatformServices(args[1]);
    var tasks = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: true);
    Console.WriteLine("TASK_SAVE_READY");
    await Console.Out.FlushAsync();
    if (await Console.In.ReadLineAsync(timeout.Token) != "RELEASE") return 8;
    var saved = await tasks.SaveAsync(new LocalTaskDraft(
        null, $"Synthetic child task {args[2]}", $"Synthetic child notes {args[2]}", LocalTaskStatus.Open), timeout.Token);
    Console.WriteLine("TASK_SAVED " + JsonSerializer.Serialize(saved));
    return 0;
}

if (args.Length == 3 && string.Equals(args[0], "--task-lifecycle-owner", StringComparison.Ordinal))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    var backing = new LocalDevelopmentPlatformServices(args[1]);
    var platform = DispatchProxy.Create<IPlatformServices, LifecyclePlatformProxy>();
    var proxy = (LifecyclePlatformProxy)(object)platform;
    proxy.Paths = backing.Paths;
    proxy.Secrets = new LifecycleOwnerSecretStore(backing.SecretStore);
    var tasks = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: true);
    try
    {
        await tasks.SaveAsync(new LocalTaskDraft(
            null, "Synthetic interrupted owner task", "Must not survive a failed owner", LocalTaskStatus.Open), timeout.Token);
        Console.Error.WriteLine("The controlled owner unexpectedly completed its write.");
        return 9;
    }
    catch (LocalStoreFailureException exception) when (
        args[2] == "fail" && exception.InnerException?.Message == "Synthetic owner read failure.")
    {
        Console.WriteLine("TASK_OWNER_FAILED");
        return 0;
    }
}

if (args.Length == 4 && string.Equals(args[0], "--secret-create", StringComparison.Ordinal))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    ISecretStore secrets = new FileDevelopmentSecretStore(args[1]);
    Console.WriteLine("SECRET_CREATION_READY");
    await Console.Out.FlushAsync();
    if (!string.Equals(await Console.In.ReadLineAsync(timeout.Token), "RELEASE", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("Secret creation requires the test release barrier.");
        return 7;
    }

    var winner = await secrets.GetOrCreateAsync(args[2], args[3], timeout.Token);
    Console.WriteLine($"SECRET_CREATION_RESULT {winner}");
    await Console.Out.FlushAsync();
    return 0;
}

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
    var crashMailStore = new SqliteLocalMailStore(
        new TapalStoreOptions(
            Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
            Path.Combine(platform.Paths.DataDirectory, "blobs"),
            EncryptAtRest: false,
            EnableFullTextSearch: false),
        platform.SecretStore);
    await crashMailStore.InitializeAsync(CancellationToken.None);
    var configuration = new AccountConfigurationStore(platform, crashMailStore);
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
    await using var owner = await configuration.AcquireAccountSyncLeaseAsync(args[2], CancellationToken.None);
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
        CancellationToken.None,
        owner);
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
    var leaseMailStore = new SqliteLocalMailStore(
        new TapalStoreOptions(
            Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
            Path.Combine(platform.Paths.DataDirectory, "blobs"),
            EncryptAtRest: false,
            EnableFullTextSearch: false),
        platform.SecretStore);
    var configuration = new AccountConfigurationStore(platform, leaseMailStore);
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
    OperationReplayLease.CreateOwner("imap-smtp", args[2]),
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

public class LifecyclePlatformProxy : DispatchProxy
{
    public AppDataPaths Paths { get; set; } = null!;
    public ISecretStore Secrets { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
    {
        "get_Paths" => Paths,
        "get_SecretStore" => Secrets,
        _ => throw new NotSupportedException($"Unexpected lifecycle helper platform call: {method?.Name}")
    };
}

internal sealed class LifecycleOwnerSecretStore(ISecretStore backing) : ISecretStore
{
    private bool observed;

    public async Task<string?> ReadAsync(string name, CancellationToken token)
    {
        if (!observed && name == "tapal.local-tasks.sqlite.key.v1")
        {
            observed = true;
            // Public Save has acquired database ownership before reaching this
            // single-owner read boundary. No competing read barrier is required.
            Console.WriteLine("TASK_OWNER_INSIDE_READ");
            await Console.Out.FlushAsync();
            if (await Console.In.ReadLineAsync(token) == "FAIL")
                throw new IOException("Synthetic owner read failure.");
            throw new InvalidOperationException("The controlled owner must be killed or explicitly failed.");
        }

        return await backing.ReadAsync(name, token);
    }

    public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token) =>
        backing.GetOrCreateAsync(name, candidate, token);
    public Task SaveAsync(string name, string value, CancellationToken token) => backing.SaveAsync(name, value, token);
    public Task DeleteAsync(string name, CancellationToken token) => backing.DeleteAsync(name, token);
}

internal sealed class SqlitePageLimitAutoExtension : IDisposable
{
    private readonly string databasePath;
    private readonly string pragma;
    private readonly EntryPoint callback;
    private readonly IntPtr callbackPointer;
    private int affectedConnections;
    private bool disposed;
    public int AffectedConnections => affectedConnections;
    public string? CallbackFailure { get; private set; }
    public bool Unregistered { get; private set; }

    public SqlitePageLimitAutoExtension(string databasePath, long pageCount)
    {
        if (pageCount <= 0) throw new ArgumentOutOfRangeException(nameof(pageCount));
        this.databasePath = databasePath;
        pragma = "PRAGMA main.max_page_count = " + pageCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";";
        callback = ApplyLimit;
        callbackPointer = Marshal.GetFunctionPointerForDelegate(callback);
        var result = Native.sqlite3_auto_extension(callbackPointer);
        if (result != 0) throw new InvalidOperationException($"Could not register the isolated SQLite test extension: {result}.");
    }

    public static string DatabaseFilename(SQLitePCL.sqlite3 handle) =>
        Marshal.PtrToStringUTF8(Native.sqlite3_db_filename(handle.DangerousGetHandle(), "main"))
        ?? throw new InvalidOperationException("SQLite did not expose the synthetic database filename.");

    private int ApplyLimit(IntPtr database, IntPtr errorMessage, IntPtr api)
    {
        // Never propagate a managed exception through SQLite's unmanaged frame.
        // The exact native filename was obtained from this synthetic database
        // before registration, so directory aliases do not widen the scope.
        try
        {
            var filename = Marshal.PtrToStringUTF8(Native.sqlite3_db_filename(database, "main"));
            if (!string.Equals(filename, databasePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return 0;
            var result = Native.sqlite3_exec(database, pragma, IntPtr.Zero, IntPtr.Zero, out var nativeError);
            try
            {
                if (result != 0)
                {
                    CallbackFailure = $"PRAGMA failed ({result}): {Marshal.PtrToStringUTF8(nativeError)}";
                    return result;
                }
            }
            finally
            {
                if (nativeError != IntPtr.Zero) Native.sqlite3_free(nativeError);
            }

            Interlocked.Increment(ref affectedConnections);
            return 0;
        }
        catch (Exception exception)
        {
            CallbackFailure = exception.GetType().Name + ": " + exception.Message;
            return 1;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            Unregistered = Native.sqlite3_cancel_auto_extension(callbackPointer) == 1;
        }
        finally
        {
            GC.KeepAlive(callback);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EntryPoint(IntPtr database, IntPtr errorMessage, IntPtr api);

    private static class Native
    {
        // Use the helper's bundled provider library on every supported host;
        // do not load the operating system's unrelated SQLite implementation.
        [DllImport("e_sqlcipher", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_auto_extension(IntPtr callback);
        [DllImport("e_sqlcipher", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_cancel_auto_extension(IntPtr callback);
        [DllImport("e_sqlcipher", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr sqlite3_db_filename(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string schema);
        [DllImport("e_sqlcipher", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
            IntPtr callback, IntPtr argument, out IntPtr errorMessage);
        [DllImport("e_sqlcipher", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void sqlite3_free(IntPtr memory);
    }
}
