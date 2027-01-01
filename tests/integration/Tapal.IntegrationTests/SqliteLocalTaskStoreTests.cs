using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Lifecycle;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

public sealed class SqliteLocalTaskStoreTests
{
    [Fact]
    public async Task Legacy_encrypted_tasks_import_once_without_removing_recovery_source()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sqlite-task-migration-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var legacy = new LocalTaskStore(platform);
            var saved = await legacy.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Review migration board packet",
                    "Legacy encrypted notes",
                    LocalTaskStatus.InProgress,
                    DateTimeOffset.UtcNow.AddDays(2),
                    DateTimeOffset.UtcNow.AddDays(1),
                    "source-message",
                    "source-account",
                    "Board packet source",
                    "board@example.com"),
                CancellationToken.None);
            await legacy.ReplaceNativeReminderScheduleStateAsync(
                new Dictionary<string, DateTimeOffset>
                {
                    [saved.Id] = saved.ReminderAtUtc!.Value
                },
                DateTimeOffset.UtcNow,
                retainedTaskIds: null,
                CancellationToken.None);
            var legacyPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.json");
            var legacyBytes = await File.ReadAllBytesAsync(legacyPath, CancellationToken.None);

            var store = new SqliteLocalTaskStore(platform, legacy, encryptAtRest: false);
            var imported = await store.SearchAsync(
                new LocalTaskQuery("migration board"),
                new PageRequest(0, 40),
                CancellationToken.None);

            var task = Assert.Single(imported.Items);
            Assert.Equal(saved.Id, task.Id);
            Assert.Equal(saved.CreatedAtUtc, task.CreatedAtUtc);
            Assert.Equal(saved.SourceMessageId, task.SourceMessageId);
            Assert.Equal(saved.ReminderAtUtc, task.NativeReminderScheduledForUtc);
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath, CancellationToken.None));

            var restarted = new SqliteLocalTaskStore(platform, legacy, encryptAtRest: false);
            var all = await restarted.SearchAsync(
                new LocalTaskQuery(IncludeClosed: true),
                new PageRequest(0, 40),
                CancellationToken.None);
            Assert.Equal(1, all.Total);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Encrypted_task_database_rejects_plaintext_and_missing_key_without_rewrite()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sqlite-task-encryption-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: true);
            const string privateTitle = "Private SQLCipher task title";
            const string privateNotes = "Private SQLCipher task notes";
            await store.SaveAsync(
                new LocalTaskDraft(null, privateTitle, privateNotes, LocalTaskStatus.Open),
                CancellationToken.None);
            var path = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");
            var before = await File.ReadAllBytesAsync(path, CancellationToken.None);
            var raw = Encoding.UTF8.GetString(before);
            Assert.DoesNotContain("SQLite format 3", raw, StringComparison.Ordinal);
            Assert.DoesNotContain(privateTitle, raw, StringComparison.Ordinal);
            Assert.DoesNotContain(privateNotes, raw, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(path));
            }

            await platform.SecretStore.DeleteAsync(
                "tapal.local-tasks.sqlite.key.v1",
                CancellationToken.None);
            var reopened = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: true);
            var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                reopened.SearchAsync(
                    new LocalTaskQuery(),
                    new PageRequest(0, 40),
                    CancellationToken.None));
            Assert.Contains("left unchanged", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await File.ReadAllBytesAsync(path, CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Concurrent_crud_search_and_reminder_state_are_transactional()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sqlite-task-crud-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var reminderAt = DateTimeOffset.UtcNow.AddHours(2);
            var saves = Enumerable.Range(0, 32)
                .Select(index => store.SaveAsync(
                    new LocalTaskDraft(
                        null,
                        $"Board task {index:D2}",
                        index == 17 ? "needle notes" : "ordinary notes",
                        LocalTaskStatus.Open,
                        reminderAt.AddHours(1),
                        reminderAt,
                        SourceMessageSubject: index == 17 ? "Needle source" : null,
                        SourceSender: index == 17 ? "needle@example.com" : null),
                    CancellationToken.None));
            var saved = await Task.WhenAll(saves);
            Assert.Equal(32, saved.Select(task => task.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            var search = await store.SearchAsync(
                new LocalTaskQuery("needle"),
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.Equal(1, search.Total);
            Assert.Equal(saved[17].Id, Assert.Single(search.Items).Id);

            await store.ReplaceNativeReminderScheduleStateAsync(
                new Dictionary<string, DateTimeOffset> { [saved[17].Id] = reminderAt },
                DateTimeOffset.UtcNow,
                retainedTaskIds: null,
                CancellationToken.None);
            Assert.NotNull((await store.GetAsync(saved[17].Id, CancellationToken.None))?.NativeReminderScheduledAtUtc);
            await store.MarkRemindersNotifiedAsync(
                [saved[17].Id],
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            Assert.NotNull((await store.GetAsync(saved[17].Id, CancellationToken.None))?.ReminderNotifiedAtUtc);

            await store.SetStatusAsync(saved[0].Id, LocalTaskStatus.Completed, CancellationToken.None);
            var active = await store.SearchAsync(
                new LocalTaskQuery(),
                new PageRequest(0, 40),
                CancellationToken.None);
            var withClosed = await store.SearchAsync(
                new LocalTaskQuery(IncludeClosed: true),
                new PageRequest(0, 40),
                CancellationToken.None);
            Assert.Equal(31, active.Total);
            Assert.Equal(32, withClosed.Total);

            await store.DeleteAsync(saved[0].Id, CancellationToken.None);
            Assert.Null(await store.GetAsync(saved[0].Id, CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task One_hundred_thousand_tasks_remain_bounded_paged_and_fts_searchable()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sqlite-task-scale-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            await store.SearchAsync(
                new LocalTaskQuery(),
                new PageRequest(0, 1),
                CancellationToken.None);
            var path = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");
            SqliteRuntime.Initialize();
            await using (var connection = new SqliteConnection(
                             new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    PRAGMA journal_mode = WAL;
                    PRAGMA synchronous = NORMAL;
                    WITH RECURSIVE sequence(value) AS (
                        VALUES(0)
                        UNION ALL
                        SELECT value + 1 FROM sequence WHERE value < 99999
                    )
                    INSERT INTO local_tasks (
                        id, title, notes, status, created_at_utc, updated_at_utc,
                        due_at_utc, reminder_at_utc, completed_at_utc,
                        source_message_id, source_account_id, source_message_subject, source_sender,
                        writeback_review_state, writeback_provider_account_id,
                        reminder_notified_at_utc, native_scheduled_at_utc, native_scheduled_for_utc)
                    SELECT
                        printf('scale-task-%06d', value),
                        CASE WHEN value % 10000 = 5
                            THEN printf('Needle board task %06d', value)
                            ELSE printf('Ordinary task %06d', value) END,
                        CASE WHEN value % 10000 = 5 THEN 'phase two marker' ELSE 'ordinary notes' END,
                        CASE WHEN value % 10 = 0 THEN 'Completed' ELSE 'Open' END,
                        '2030-01-01T00:00:00.0000000+00:00',
                        printf('2030-01-%02dT00:00:00.0000000+00:00', (value % 28) + 1),
                        NULL, NULL, NULL, NULL, NULL,
                        CASE WHEN value % 10000 = 5 THEN 'Needle source packet' ELSE NULL END,
                        CASE WHEN value % 10000 = 5 THEN 'needle@example.com' ELSE NULL END,
                        'LocalOnly', NULL, NULL, NULL, NULL
                    FROM sequence;

                    INSERT INTO local_tasks_fts (
                        task_id, title, notes, source_subject, source_sender)
                    SELECT id, title, notes, source_message_subject, source_sender
                    FROM local_tasks;
                    """;
                var ingestTimer = Stopwatch.StartNew();
                await command.ExecuteNonQueryAsync();
                ingestTimer.Stop();
                Assert.True(
                    ingestTimer.Elapsed < TimeSpan.FromSeconds(30),
                    $"100k task fixture creation took {ingestTimer.Elapsed}.");
            }

            var memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
            var pageTimer = Stopwatch.StartNew();
            var firstPage = await store.SearchAsync(
                new LocalTaskQuery(),
                new PageRequest(0, 40),
                CancellationToken.None);
            var secondPage = await store.SearchAsync(
                new LocalTaskQuery(),
                new PageRequest(40, 40),
                CancellationToken.None);
            pageTimer.Stop();
            var searchTimer = Stopwatch.StartNew();
            var needle = await store.SearchAsync(
                new LocalTaskQuery("needle board"),
                new PageRequest(0, 40),
                CancellationToken.None);
            var crossField = await store.SearchAsync(
                new LocalTaskQuery("needle phase"),
                new PageRequest(0, 40),
                CancellationToken.None);
            searchTimer.Stop();
            var memoryAfter = GC.GetTotalMemory(forceFullCollection: true);

            Assert.Equal(90_000, firstPage.Total);
            Assert.Equal(40, firstPage.Items.Count);
            Assert.True(firstPage.HasMore);
            Assert.Equal(40, secondPage.Items.Count);
            Assert.Empty(firstPage.Items.Select(task => task.Id).Intersect(secondPage.Items.Select(task => task.Id)));
            Assert.Equal(10, needle.Total);
            Assert.All(needle.Items, task => Assert.Contains("Needle", task.Title, StringComparison.Ordinal));
            Assert.Equal(0, crossField.Total);
            Assert.Empty(crossField.Items);
            Assert.True(pageTimer.Elapsed < TimeSpan.FromSeconds(5), $"Task paging took {pageTimer.Elapsed}.");
            Assert.True(searchTimer.Elapsed < TimeSpan.FromSeconds(5), $"Task search took {searchTimer.Elapsed}.");
            Assert.True(
                memoryAfter - memoryBefore < 64L * 1024 * 1024,
                $"Bounded task queries retained {memoryAfter - memoryBefore:N0} bytes.");
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Malformed_task_wal_fails_closed_without_rewriting_recovery_evidence()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sqlite-task-wal-corrupt-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var saved = await store.SaveAsync(
                new LocalTaskDraft(null, "Preserve before malformed WAL", string.Empty, LocalTaskStatus.Open),
                CancellationToken.None);
            Assert.NotNull(saved);
            SqliteConnection.ClearAllPools();

            var databasePath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");
            var databaseBefore = await File.ReadAllBytesAsync(databasePath, CancellationToken.None);
            var walPath = databasePath + "-wal";
            var malformedWal = Encoding.ASCII.GetBytes("incomplete-wal");
            await File.WriteAllBytesAsync(walPath, malformedWal, CancellationToken.None);

            var reopened = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var exception = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                reopened.SearchAsync(
                    new LocalTaskQuery(),
                    new PageRequest(0, 40),
                    CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.Corrupt, exception.Kind);
            Assert.Equal(databaseBefore, await File.ReadAllBytesAsync(databasePath, CancellationToken.None));
            Assert.Equal(malformedWal, await File.ReadAllBytesAsync(walPath, CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Read_only_task_storage_fails_without_rewriting_database()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("tapal-sqlite-task-read-only-").FullName;
        string? databasePath = null;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            await store.SaveAsync(
                new LocalTaskDraft(null, "Preserve on read-only storage", string.Empty, LocalTaskStatus.Open),
                CancellationToken.None);
            SqliteConnection.ClearAllPools();

            databasePath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");
            var before = await File.ReadAllBytesAsync(databasePath, CancellationToken.None);
            File.SetUnixFileMode(databasePath, UnixFileMode.UserRead);

            var reopened = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var exception = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                reopened.SaveAsync(
                    new LocalTaskDraft(null, "Must not be written", string.Empty, LocalTaskStatus.Open),
                    CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.ReadOnly, exception.Kind);
            Assert.Equal(before, await File.ReadAllBytesAsync(databasePath, CancellationToken.None));
        }
        finally
        {
            if (databasePath is not null && File.Exists(databasePath))
            {
                File.SetUnixFileMode(databasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Sqlite_full_task_write_is_redacted_and_recovers_without_deleting_existing_data()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sqlite-task-full-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Process? child = null;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var baseline = await store.SaveAsync(
                new LocalTaskDraft(null, "Preserve before full storage", "Synthetic baseline notes", LocalTaskStatus.Open),
                timeout.Token);
            var databasePath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");

            // max_page_count belongs to a connection. The child installs an
            // exact-database native callback so every fresh production handle
            // receives the cap, without pooling or a product test-only seam.
            var hostAssembly = TestHostArtifacts.Require(TestHostArtifact.ReplayCrashHost);
            var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { hostAssembly, "--task-full-fixture", root, baseline.Id })
            {
                startInfo.ArgumentList.Add(argument);
            }

            child = Process.Start(startInfo);
            Assert.NotNull(child);
            var stdout = child.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = child.StandardError.ReadToEndAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(40));
            Assert.True(child.ExitCode == 0, await stderr);
            var line = Assert.Single((await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries),
                value => value.StartsWith("TASK_FULL_RESULT ", StringComparison.Ordinal));
            using var result = JsonDocument.Parse(line["TASK_FULL_RESULT ".Length..]);
            var evidence = result.RootElement;
            Assert.Equal(13, evidence.GetProperty("SqliteErrorCode").GetInt32());
            Assert.Equal("DiskFull", evidence.GetProperty("FailureKind").GetString());
            Assert.Contains("free storage", evidence.GetProperty("UserAction").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(root, evidence.GetProperty("Message").GetString(), StringComparison.Ordinal);
            Assert.True(evidence.GetProperty("AffectedConnections").GetInt32() > 0);
            Assert.Equal(JsonValueKind.Null, evidence.GetProperty("CallbackFailure").ValueKind);
            Assert.True(evidence.GetProperty("Unregistered").GetBoolean());
            Assert.True(evidence.GetProperty("BaselinePreserved").GetBoolean());
            var recovered = JsonSerializer.Deserialize<LocalTaskItem>(evidence.GetProperty("Recovered").GetRawText());
            Assert.NotNull(recovered);
            Assert.True(File.Exists(databasePath));

            var reopened = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            Assert.Equal(baseline, await reopened.GetAsync(baseline.Id, timeout.Token));
            Assert.Equal(recovered, await reopened.GetAsync(recovered.Id, timeout.Token));
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }

            child?.Dispose();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Legacy_v052_task_database_graduates_to_wave35_ledger_and_preserves_tasks()
    {
        SqliteRuntime.Initialize();
        var root = Directory.CreateTempSubdirectory("tapal-w68-task-legacy-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var taskDbPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");

            var seed = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var saved = await seed.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Preserve v0.5.2 task",
                    "Created before Wave 35 ledger",
                    LocalTaskStatus.InProgress,
                    DateTimeOffset.UtcNow.AddDays(3),
                    null,
                    null,
                    null,
                    null,
                    null),
                CancellationToken.None);
            SqliteConnection.ClearAllPools();

            // Simulate exact v0.5.2 on-disk state: no _innvt_schema_migrations table and PRAGMA user_version = 0.
            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder
                         {
                             DataSource = taskDbPath,
                             Pooling = false
                         }.ToString()))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = "DROP TABLE _innvt_schema_migrations; PRAGMA user_version = 0;";
                await cmd.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();

            var upgraded = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var loaded = await upgraded.GetAsync(saved.Id, CancellationToken.None);
            Assert.NotNull(loaded);
            Assert.Equal("Preserve v0.5.2 task", loaded!.Title);
            Assert.Equal(InnvtMigrationOutcome.Migrated, upgraded.LastMigrationReport?.Outcome);
            Assert.Equal(SqliteLocalTaskStore.CurrentTaskMigrationVersion, upgraded.LastMigrationReport?.FinalSchemaVersion);
            Assert.Null(upgraded.LastMigrationReport?.PreMigrationSnapshotPath);
            Assert.False(string.IsNullOrWhiteSpace(upgraded.LastMigrationReport?.PreMigrationSnapshotSha384));
            Assert.False(Directory.Exists(Path.Combine(platform.Paths.DataDirectory, "migration-snapshots")));

            SqliteConnection.ClearAllPools();
            await using (var verifyConn = new SqliteConnection(new SqliteConnectionStringBuilder
                         {
                             DataSource = taskDbPath,
                             Pooling = false,
                             Mode = SqliteOpenMode.ReadOnly
                         }.ToString()))
            {
                await verifyConn.OpenAsync();
                await using var verCmd = verifyConn.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version;";
                Assert.Equal(
                    SqliteLocalTaskStore.CurrentTaskMigrationVersion,
                    Convert.ToInt32(await verCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
            }

            SqliteConnection.ClearAllPools();

            // Subsequent open passes StartupCompatibility + sees UpToDate ledger cleanly.
            var reopened = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var reloaded = await reopened.GetAsync(saved.Id, CancellationToken.None);
            Assert.NotNull(reloaded);
            Assert.Equal("Preserve v0.5.2 task", reloaded!.Title);
            Assert.Equal(InnvtMigrationOutcome.UpToDate, reopened.LastMigrationReport?.Outcome);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Task_database_simulated_migration_failure_restores_snapshot_with_zero_data_loss()
    {
        SqliteRuntime.Initialize();
        var root = Directory.CreateTempSubdirectory("tapal-w68-task-fail-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var taskDbPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");

            var seed = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var saved = await seed.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Survive failed v6 migration",
                    "Rollback guard task",
                    LocalTaskStatus.InProgress,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null),
                CancellationToken.None);
            SqliteConnection.ClearAllPools();

            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder
                         {
                             DataSource = taskDbPath,
                             Pooling = false
                         }.ToString()))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = "DROP TABLE _innvt_schema_migrations; PRAGMA user_version = 0;";
                await cmd.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();

            var failing = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false)
            {
                BeforeTaskMigrationTestHook = ver => ver == 6 ? new InvalidOperationException("Simulated v6 task failure") : null
            };
            var failure = await Assert.ThrowsAsync<LocalStoreFailureException>(
                () => failing.SearchAsync(new LocalTaskQuery(), new PageRequest(0, 20), CancellationToken.None));

            Assert.Equal(LocalStoreFailureKind.MigrationFailedRestored, failure.Kind);
            Assert.Equal(InnvtMigrationOutcome.RestoredPreMigrationSnapshotAfterFailure, failing.LastMigrationReport?.Outcome);
            Assert.True(failing.LastMigrationReport?.RestoredFromSnapshot);

            SqliteConnection.ClearAllPools();

            var recovered = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var loaded = await recovered.GetAsync(saved.Id, CancellationToken.None);
            Assert.NotNull(loaded);
            Assert.Equal("Survive failed v6 migration", loaded!.Title);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Task_database_downgrade_refuses_future_user_version_cleanly()
    {
        SqliteRuntime.Initialize();
        var root = Directory.CreateTempSubdirectory("tapal-w68-task-downgrade-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var taskDbPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");

            var seed = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            _ = await seed.SearchAsync(new LocalTaskQuery(), new PageRequest(0, 20), CancellationToken.None);
            SqliteConnection.ClearAllPools();

            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder
                         {
                             DataSource = taskDbPath,
                             Pooling = false
                         }.ToString()))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = "PRAGMA user_version = 99;";
                await cmd.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();

            var olderStore = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: false);
            var failure = await Assert.ThrowsAsync<LocalStoreFailureException>(
                () => olderStore.SearchAsync(new LocalTaskQuery(), new PageRequest(0, 20), CancellationToken.None));

            Assert.Equal(LocalStoreFailureKind.DowngradeRequired, failure.Kind);
            Assert.True(failure.IsDowngradeRequired);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static void DeleteTemporaryRoot(string root)
    {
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
