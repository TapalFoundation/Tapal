using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class TaskListLifecycleTests
{
    private const string TaskKeyName = "tapal.local-tasks.sqlite.key.v1";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Encrypted_list_returns_all_501_rows_and_excludes_a_writer_during_its_second_page()
    {
        // This proves second-page exclusion and complete pagination, not the absence
        // of a release/reacquire gap between pages in a different implementation.
        var root = Directory.CreateTempSubdirectory("tapal-task-list-pages-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var writerCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var token = timeout.Token;
        PausingSecretStore? secrets = null;
        Task<IReadOnlyList<LocalTaskItem>>? listing = null;
        Task<LocalTaskItem>? writing = null;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var seedStore = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: true);
            var seed = await seedStore.SaveAsync(new LocalTaskDraft(
                null, "Synthetic pagination task", "Synthetic pagination notes", LocalTaskStatus.Open), token);
            var database = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");
            var key = await platform.SecretStore.ReadAsync(TaskKeyName, token);
            Assert.False(string.IsNullOrWhiteSpace(key));
            await SeedClonesAsync(database, key!, seed.Id, token);

            secrets = new PausingSecretStore(platform.SecretStore);
            var observedPlatform = DispatchProxy.Create<IPlatformServices, ListPlatformProxy>();
            var proxy = (ListPlatformProxy)(object)observedPlatform;
            proxy.Inner = platform;
            proxy.Secrets = secrets;
            var reader = new SqliteLocalTaskStore(
                observedPlatform, new LocalTaskStore(observedPlatform), encryptAtRest: true);
            listing = reader.ListAsync(includeClosed: true, token);
            await secrets.SecondPageRead.Task.WaitAsync(Limit, token);
            Assert.Equal(3, secrets.TaskKeyReads);
            Assert.False(listing.IsCompleted);

            var otherPlatform = new LocalDevelopmentPlatformServices(root);
            var writer = new SqliteLocalTaskStore(
                otherPlatform, new LocalTaskStore(otherPlatform), encryptAtRest: true);
            writing = writer.SaveAsync(new LocalTaskDraft(
                null, "Canceled competing task", "Must not persist", LocalTaskStatus.Open), writerCancellation.Token);
            Assert.False(writing.IsCompleted);
            writerCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Limit));
            Assert.False(listing.IsCompleted);

            secrets.Release.TrySetResult();
            var items = await listing.WaitAsync(Limit, token);
            var expectedIds = Enumerable.Range(1, 500).Select(CloneId).Append(seed.Id).Order(StringComparer.Ordinal);
            Assert.Equal(501, items.Count);
            Assert.Equal(501, items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(expectedIds, items.Select(item => item.Id).Order(StringComparer.Ordinal));
            Assert.All(items, item =>
            {
                Assert.Equal(seed.Title, item.Title);
                Assert.Equal(seed.Notes, item.Notes);
                Assert.Equal(seed.Status, item.Status);
            });
            Assert.Equal(seed, Assert.Single(items, item => item.Id == seed.Id));
            Assert.DoesNotContain(items, item => item.Title == "Canceled competing task");

            var reopened = await writer.ListAsync(includeClosed: true, token).WaitAsync(Limit, token);
            Assert.Equal(items.OrderBy(item => item.Id, StringComparer.Ordinal),
                reopened.OrderBy(item => item.Id, StringComparer.Ordinal));
        }
        finally
        {
            writerCancellation.Cancel();
            timeout.Cancel();
            secrets?.Release.TrySetResult();
            await Task.WhenAll(ObserveDuringCleanupAsync(writing), ObserveDuringCleanupAsync(listing));
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CloneId(int value) => $"pagination-clone-{value:D4}";

    private static async Task SeedClonesAsync(
        string path, string key, string seedId, CancellationToken cancellationToken)
    {
        // Fixture-only raw writes finish before either contested public operation starts.
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using (var unlock = connection.CreateCommand())
        {
            unlock.CommandText = $"PRAGMA key = '{key.Replace("'", "''", StringComparison.Ordinal)}';";
            await unlock.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            WITH RECURSIVE sequence(value) AS (
                VALUES(1) UNION ALL SELECT value + 1 FROM sequence WHERE value < 500
            )
            INSERT INTO local_tasks (
                id, title, notes, status, created_at_utc, updated_at_utc,
                due_at_utc, reminder_at_utc, completed_at_utc,
                source_message_id, source_account_id, source_message_subject, source_sender,
                writeback_review_state, writeback_provider_account_id,
                reminder_notified_at_utc, native_scheduled_at_utc, native_scheduled_for_utc)
            SELECT printf('pagination-clone-%04d', value), title, notes, status,
                created_at_utc, updated_at_utc, due_at_utc, reminder_at_utc, completed_at_utc,
                source_message_id, source_account_id, source_message_subject, source_sender,
                writeback_review_state, writeback_provider_account_id,
                reminder_notified_at_utc, native_scheduled_at_utc, native_scheduled_for_utc
            FROM sequence CROSS JOIN local_tasks WHERE id = $seed;

            INSERT INTO local_tasks_fts (task_id, title, notes, source_subject, source_sender)
            SELECT id, title, notes, source_message_subject, source_sender
            FROM local_tasks WHERE id <> $seed;
            """;
        command.Parameters.AddWithValue("$seed", seedId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task ObserveDuringCleanupAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(Limit);
        }
        catch (Exception) when (task.IsCompleted)
        {
            // Test assertions report operation failures; cleanup observes every task.
        }
    }

    private sealed class PausingSecretStore(ISecretStore inner) : ISecretStore
    {
        private int taskKeyReads;
        public int TaskKeyReads => Volatile.Read(ref taskKeyReads);
        public TaskCompletionSource SecondPageRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
        {
            if (name == TaskKeyName && Interlocked.Increment(ref taskKeyReads) == 3)
            {
                // Fresh wrapper: initialize, first page, then second page.
                SecondPageRead.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return await inner.ReadAsync(name, cancellationToken);
        }

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken) =>
            inner.SaveAsync(name, secret, cancellationToken);

        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken) =>
            inner.GetOrCreateAsync(name, candidate, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
            inner.DeleteAsync(name, cancellationToken);
    }

    public class ListPlatformProxy : DispatchProxy
    {
        public IPlatformServices Inner { get; set; } = null!;
        public ISecretStore Secrets { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "get_SecretStore")
            {
                return Secrets;
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }
    }
}
