// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave42TaskConditionalStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conditional_non_save_mutations_enforce_exact_row_and_preserve_source_incarnation(bool useSqlite)
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w42-task-cond-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var jsonStore = new LocalTaskStore(platform);
            ILocalTaskStore store = useSqlite
                ? new SqliteLocalTaskStore(platform, jsonStore, encryptAtRest: true)
                : jsonStore;
            var conditional = Assert.IsAssignableFrom<ILocalTaskConditionalMutationStore>(store);

            // Legacy un-stamped task retains null source incarnation stamps across edits.
            var legacyCreated = await store.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Legacy un-stamped task",
                    "Created before incarnation stamps",
                    LocalTaskStatus.Open,
                    SourceMessageId: "msg-legacy-1",
                    SourceAccountId: "acct-legacy",
                    SourceMessageSubject: "Old thread",
                    SourceSender: "old@example.com"),
                CancellationToken.None);
            Assert.Null(legacyCreated.SourceAccountIncarnationId);
            Assert.Null(legacyCreated.SourceMessageLocalIncarnationToken);

            // Stamped task captures exact 4-part source identity and preserves it through same-source edit.
            var stamped = await store.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Stamped source task",
                    "Initial notes",
                    LocalTaskStatus.Open,
                    DueAtUtc: DateTimeOffset.UtcNow.AddDays(2),
                    ReminderAtUtc: DateTimeOffset.UtcNow.AddDays(1),
                    SourceMessageId: "msg-src-1",
                    SourceAccountId: "acct-src",
                    SourceMessageSubject: "Quarterly contract",
                    SourceSender: "legal@example.com",
                    CreationOperationId: Guid.NewGuid().ToString("N"))
                {
                    SourceAccountIncarnationId = "acct-inc-001",
                    SourceMessageLocalIncarnationToken = "msg-inc-001"
                },
                CancellationToken.None);

            Assert.Equal("acct-inc-001", stamped.SourceAccountIncarnationId);
            Assert.Equal("msg-inc-001", stamped.SourceMessageLocalIncarnationToken);

            // Same-source content update preserves source incarnation stamps without needing them re-supplied.
            var editedSameSource = await store.SaveAsync(
                new LocalTaskDraft(
                    stamped.Id,
                    "Stamped source task updated",
                    "Updated notes",
                    LocalTaskStatus.Open,
                    DueAtUtc: stamped.DueAtUtc,
                    ReminderAtUtc: stamped.ReminderAtUtc,
                    SourceMessageId: stamped.SourceMessageId,
                    SourceAccountId: stamped.SourceAccountId,
                    SourceMessageSubject: stamped.SourceMessageSubject,
                    SourceSender: stamped.SourceSender),
                CancellationToken.None);
            Assert.Equal("acct-inc-001", editedSameSource.SourceAccountIncarnationId);
            Assert.Equal("msg-inc-001", editedSameSource.SourceMessageLocalIncarnationToken);

            // Conditional writeback review succeeds with current snapshot; stale prior snapshot is refused.
            var staleSnapshot = stamped;
            Assert.Null(await conditional.TryRequestWritebackReviewIfCurrentAsync(
                staleSnapshot,
                "acct-src",
                CancellationToken.None));

            var reviewRequested = await conditional.TryRequestWritebackReviewIfCurrentAsync(
                editedSameSource,
                "acct-src",
                CancellationToken.None);
            Assert.NotNull(reviewRequested);
            Assert.Equal(TaskWritebackReviewState.ReviewRequested, reviewRequested!.WritebackReviewState);
            Assert.Equal("acct-src", reviewRequested.WritebackProviderAccountId);
            Assert.Equal("acct-inc-001", reviewRequested.SourceAccountIncarnationId);

            // Conditional keep-local clears writeback review atomically only for exact current snapshot.
            Assert.Null(await conditional.TryKeepLocalIfCurrentAsync(editedSameSource, CancellationToken.None));
            var keptLocal = await conditional.TryKeepLocalIfCurrentAsync(reviewRequested, CancellationToken.None);
            Assert.NotNull(keptLocal);
            Assert.Equal(TaskWritebackReviewState.LocalOnly, keptLocal!.WritebackReviewState);
            Assert.Null(keptLocal.WritebackProviderAccountId);

            // Conditional status transition: Completed -> Open, rejecting stale snapshot.
            Assert.Null(await conditional.TrySetStatusIfCurrentAsync(
                reviewRequested,
                LocalTaskStatus.Completed,
                CancellationToken.None));
            var completed = await conditional.TrySetStatusIfCurrentAsync(
                keptLocal,
                LocalTaskStatus.Completed,
                CancellationToken.None);
            Assert.NotNull(completed);
            Assert.Equal(LocalTaskStatus.Completed, completed!.Status);
            Assert.NotNull(completed.CompletedAtUtc);

            var reopened = await conditional.TrySetStatusIfCurrentAsync(
                completed,
                LocalTaskStatus.Open,
                CancellationToken.None);
            Assert.NotNull(reopened);
            Assert.Equal(LocalTaskStatus.Open, reopened!.Status);
            Assert.Null(reopened.CompletedAtUtc);

            // Changing source clears old incarnation stamps so old link cannot be falsely trusted.
            var detached = await store.SaveAsync(
                new LocalTaskDraft(
                    reopened.Id,
                    reopened.Title,
                    reopened.Notes,
                    LocalTaskStatus.Open),
                CancellationToken.None);
            Assert.Null(detached.SourceMessageId);
            Assert.Null(detached.SourceAccountIncarnationId);
            Assert.Null(detached.SourceMessageLocalIncarnationToken);

            // Conditional delete refuses stale snapshot and succeeds only on exact live row.
            Assert.False(await conditional.TryDeleteIfCurrentAsync(reopened, CancellationToken.None));
            Assert.True(await conditional.TryDeleteIfCurrentAsync(detached, CancellationToken.None));
            Assert.Null(await store.GetAsync(detached.Id, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }
}
