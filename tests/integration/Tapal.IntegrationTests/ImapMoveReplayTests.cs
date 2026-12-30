using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;

namespace Tapal.IntegrationTests;

public sealed class ImapMoveReplayTests
{
    private static readonly CancellationToken Token = CancellationToken.None;

    [Fact]
    public async Task Move_then_already_queued_flag_uses_acknowledged_destination_uid()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        // Queue flag against the persisted pre-move source alias so admission proves ownership after the move commits.
        await fixture.Service.QueueFlagAsync(fixture.Settings,
            new RemoteMessageLocation("INBOX", "42", 10), true, fixture.TargetId, Token);

        var result = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(2, result.Succeeded);
        var flag = Assert.Single(fixture.Server.FlagLocations);
        Assert.Equal("Archive", flag.FolderProviderPath);
        Assert.Equal("99", flag.ProviderMessageId);
        Assert.True(fixture.Server.Messages[("Archive", "99")].IsFlagged);
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
        await fixture.AssertLocalIdentityAsync("Archive", "99");
    }

    [Fact]
    public async Task Future_stale_flag_payload_after_store_reopen_resolves_persisted_move_identity()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        fixture.ReopenStore();
        // A stale UI snapshot is queued after the move completed and after reopening SQLite.
        await fixture.Service.QueueFlagAsync(fixture.Settings,
            new RemoteMessageLocation("INBOX", "42", 10), true, fixture.TargetId, Token);

        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        Assert.Equal("99", Assert.Single(fixture.Server.FlagLocations).ProviderMessageId);
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
        await fixture.AssertLocalIdentityAsync("Archive", "99");
    }

    [Fact]
    public async Task Restore_after_move_keeps_local_id_and_uses_each_new_remote_uid()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        fixture.ReopenStore();
        await fixture.Store.MoveMessageToFolderAsync(fixture.TargetId, fixture.FolderIds["INBOX"], Token);
        await fixture.Service.QueueRestoreAsync(fixture.Settings,
            new RemoteMessageLocation("Archive", "99", 20), "INBOX", fixture.TargetId, Token);
        await fixture.Service.QueueFlagAsync(fixture.Settings,
            new RemoteMessageLocation("INBOX", "42", 10), true, fixture.TargetId, Token);

        var result = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(2, result.Succeeded);
        Assert.Equal("Target message", fixture.Server.Messages[("INBOX", "100")].Subject);
        Assert.Equal("Unrelated destination message", fixture.Server.Messages[("Archive", "42")].Subject);
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
        Assert.Equal("100", Assert.Single(fixture.Server.FlagLocations).ProviderMessageId);
        await fixture.AssertLocalIdentityAsync("INBOX", "100");
    }

    [Fact]
    public async Task Acknowledged_move_without_mapping_blocks_followup_and_is_not_repeated()
    {
        using var fixture = await Fixture.CreateAsync();
        fixture.Server.ReturnMoveMapping = false;
        await fixture.QueueMoveAsync();
        await fixture.Service.QueueFlagAsync(fixture.Settings,
            new("Archive", "42", 20), true, fixture.TargetId, Token);

        await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);
        fixture.ReopenStore();
        await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(1, fixture.Server.MoveCalls);
        Assert.Empty(fixture.Server.FlagLocations);
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
        Assert.Contains(await fixture.Store.ListQueuedOperationsAsync(10, Token),
            operation => operation.MessageId == fixture.TargetId && (operation.RequiresReview || operation.HasConflict));
    }

    [Fact]
    public async Task Claimed_move_blocks_same_message_flag_but_allows_unrelated_message()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        var now = DateTimeOffset.UtcNow;
        var first = Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(
            fixture.Settings.AccountId, 1, "move-worker", now, now.AddMinutes(5), Token));
        Assert.Equal(MessageOperationKind.Move, first.Kind);
        await fixture.Service.QueueFlagAsync(fixture.Settings,
            new("Archive", "42", 20), true, fixture.TargetId, Token);
        var archive = await fixture.Store.ListMessagesAsync(fixture.Settings.AccountId,
            fixture.FolderIds["Archive"], new(0, 10), Token);
        var unrelated = Assert.Single(archive.Items, row => row.Subject == "Unrelated destination message");
        await fixture.Service.QueueFlagAsync(fixture.Settings,
            new("Archive", "42", 20), true, unrelated.Id, Token);

        var next = await fixture.Store.ClaimPendingOperationsAsync(
            fixture.Settings.AccountId, 10, "second-worker", DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(5), Token);

        Assert.Equal(unrelated.Id, Assert.Single(next).MessageId);
    }

    [Fact]
    public async Task Sync_after_move_reuses_local_row_and_keeps_downloaded_body()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);
        Assert.Equal("Body: Target message", (await fixture.Store.ReadMessageAsync(fixture.TargetId, Token))!.PlainTextBody?.TrimEnd('\r', '\n'));
        await fixture.QueueMoveAsync();
        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);

        fixture.ReopenStore();
        await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);
        await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);

        await fixture.AssertLocalIdentityAsync("Archive", "99");
        var rows = await fixture.Store.ListMessagesAsync(fixture.Settings.AccountId,
            fixture.FolderIds["Archive"], new(0, 10), Token);
        Assert.Equal(2, rows.Items.Count);
        var message = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync(fixture.TargetId, Token));
        Assert.Equal("Body: Target message", message.PlainTextBody?.TrimEnd('\r', '\n'));
        Assert.Equal("99", message.Summary.ProviderMessageId);
    }

    [Fact]
    public async Task Post_acknowledgement_commit_failure_does_not_repeat_move_or_mutate_old_uid()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        await fixture.Service.QueueFlagAsync(fixture.Settings,
            new("Archive", "42", 20), true, fixture.TargetId, Token);
        await fixture.ExecuteSqlAsync("""
            CREATE TRIGGER reject_move_identity BEFORE UPDATE OF provider_message_id ON messages
            WHEN NEW.provider_message_id = '99'
            BEGIN SELECT RAISE(ABORT, 'Synthetic post-ack identity commit failure'); END;
            """);

        await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);
        await fixture.ExecuteSqlAsync("DROP TRIGGER reject_move_identity;");
        fixture.ReopenStore();
        await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(1, fixture.Server.MoveCalls);
        Assert.Empty(fixture.Server.FlagLocations);
        Assert.True(fixture.Server.Messages.ContainsKey(("Archive", "99")));
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
        Assert.Contains(await fixture.Store.ListQueuedOperationsAsync(10, Token),
            operation => operation.MessageId == fixture.TargetId && (operation.RequiresReview || operation.HasConflict));
    }

    [Fact]
    public async Task Soft_delete_moves_to_trash_and_restore_uses_new_uid_without_touching_unrelated_trash()
    {
        using var fixture = await Fixture.CreateAsync(includeTrash: true);
        await fixture.Store.MoveMessageToFolderAsync(fixture.TargetId, fixture.FolderIds["Trash"], Token);
        await fixture.Service.QueueDeleteAsync(fixture.Settings, new("INBOX", "42", 10),
            permanent: false, fixture.TargetId, Token);

        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        await fixture.AssertLocalIdentityAsync("Trash", "99");
        Assert.Equal("Target message", fixture.Server.Messages[("Trash", "99")].Subject);
        await fixture.Store.MoveMessageToFolderAsync(fixture.TargetId, fixture.FolderIds["INBOX"], Token);
        await fixture.Service.QueueRestoreAsync(fixture.Settings, new("Trash", "99", 30),
            "INBOX", fixture.TargetId, Token);

        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        await fixture.AssertLocalIdentityAsync("INBOX", "100");
        Assert.Equal(2, fixture.Server.MoveCalls);
        Assert.Equal(0, fixture.Server.DeleteCalls);
        Assert.Equal("Unrelated trash message", fixture.Server.Messages[("Trash", "42")].Subject);
        Assert.False(fixture.Server.Messages[("Trash", "42")].IsFlagged);
        Assert.False(fixture.Server.Messages.ContainsKey(("Trash", "99")));
    }

    [Fact]
    public async Task Soft_delete_without_trash_conflicts_before_any_wire_mutation()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.Service.QueueDeleteAsync(fixture.Settings, new("INBOX", "42", 10),
            permanent: false, fixture.TargetId, Token);

        var replay = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);
        var second = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(1, replay.Conflicted);
        Assert.Equal(0, replay.Succeeded);
        Assert.Equal(0, second.Processed);
        Assert.Equal(0, fixture.Server.MoveCalls);
        Assert.Equal(0, fixture.Server.DeleteCalls);
        Assert.Equal("Target message", fixture.Server.Messages[("INBOX", "42")].Subject);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token)).HasConflict);
    }

    [Fact]
    public async Task Soft_delete_of_missing_source_conflicts_instead_of_succeeding_as_permanent_delete()
    {
        using var fixture = await Fixture.CreateAsync(includeTrash: true);
        fixture.Server.Messages.Remove(("INBOX", "42"));
        await fixture.Store.MoveMessageToFolderAsync(fixture.TargetId, fixture.FolderIds["Trash"], Token);
        await fixture.Service.QueueDeleteAsync(fixture.Settings, new("INBOX", "42", 10),
            permanent: false, fixture.TargetId, Token);

        var replay = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(1, replay.Conflicted);
        Assert.Equal(0, replay.Succeeded);
        Assert.Equal(0, fixture.Server.DeleteCalls);
        Assert.Equal("Unrelated trash message", fixture.Server.Messages[("Trash", "42")].Subject);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token)).HasConflict);
    }

    [Fact]
    public async Task Known_epoch_reset_preserves_old_body_and_blocks_queued_flag_from_reused_uid()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);
        await fixture.Service.QueueFlagAsync(fixture.Settings, new("INBOX", "42", 10),
            true, fixture.TargetId, Token);
        fixture.Server.Messages[("INBOX", "42")] = fixture.Server.Messages[("INBOX", "42")] with
        {
            Subject = "Different message after epoch reset",
            BodyPreview = "Different message after epoch reset",
            UidValidity = 11
        };

        fixture.ReopenStore();
        await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);
        var replay = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        var old = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync(fixture.TargetId, Token));
        Assert.Equal("Target message", old.Summary.Subject);
        Assert.Equal("Body: Target message", old.PlainTextBody?.TrimEnd('\r', '\n'));
        var rows = await fixture.Store.ListMessagesAsync(fixture.Settings.AccountId,
            fixture.FolderIds["INBOX"], new(0, 10), Token);
        var current = Assert.Single(rows.Items, row => row.Subject == "Different message after epoch reset");
        Assert.NotEqual(fixture.TargetId, current.Id);
        Assert.Equal(0, replay.Succeeded);
        Assert.Empty(fixture.Server.FlagLocations);
        Assert.False(fixture.Server.Messages[("INBOX", "42")].IsFlagged);
        Assert.Contains(await fixture.Store.ListQueuedOperationsAsync(10, Token),
            operation => operation.MessageId == fixture.TargetId && (operation.RequiresReview || operation.HasConflict));
    }

    [Fact]
    public async Task Legacy_queued_null_identity_requires_review_without_wire_mutation()
    {
        using var fixture = await Fixture.CreateAsync();
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            fixture.ConfigStore,
            fixture.Store,
            new QueuedMailOperation(
                "legacy-null-id", MessageOperationKind.MarkRead, fixture.Settings.AccountId, null,
                DateTimeOffset.UtcNow, ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.MarkRead,
                    new MarkReadMailOperation(new("INBOX", "42"), true)), AttemptCount: 1),
            Token);

        var replay = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(0, replay.Succeeded);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token)).RequiresReview);
        Assert.Empty(fixture.Server.FlagLocations);
        Assert.Equal(0, fixture.Server.MoveCalls);
        Assert.Equal(0, fixture.Server.DeleteCalls);
    }

    [Fact]
    public async Task Optional_local_id_after_move_resolves_exact_alias_to_original_local_id()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        fixture.ReopenStore();
        var queued = await fixture.Service.QueueFlagAsync(fixture.Settings,
            new("Archive", "99", 20), true, null, Token);

        Assert.Equal(fixture.TargetId, queued.MessageId);
        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        Assert.Equal("99", Assert.Single(fixture.Server.FlagLocations).ProviderMessageId);
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
    }

    [Fact]
    public async Task Optional_local_id_before_pending_move_joins_canonical_ordered_chain()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        var queued = await fixture.Service.QueueFlagAsync(fixture.Settings,
            new("INBOX", "42", 10), true, null, Token);

        Assert.Equal(fixture.TargetId, queued.MessageId);
        Assert.Equal(2, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        Assert.Equal("99", Assert.Single(fixture.Server.FlagLocations).ProviderMessageId);
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
    }

    [Fact]
    public async Task Optional_local_id_without_known_epoch_rejects_enqueue()
    {
        using var fixture = await Fixture.CreateAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.QueueFlagAsync(
            fixture.Settings, new("INBOX", "42"), true, null, Token));

        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        Assert.Empty(fixture.Server.FlagLocations);
    }

    [Fact]
    public async Task Legacy_cached_unknown_epoch_requires_review_without_rebinding_or_flagging()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);
        // Model an existing cache from before provider identity/epoch persistence was introduced.
        await fixture.ExecuteSqlAsync("DELETE FROM provider_message_aliases; DELETE FROM provider_message_locations;");
        fixture.ReopenStore();
        await fixture.Service.QueueFlagAsync(fixture.Settings, new("INBOX", "42"),
            true, fixture.TargetId, Token);

        var replay = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(0, replay.Succeeded);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token)).RequiresReview);
        Assert.Empty(fixture.Server.FlagLocations);
        var cached = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync(fixture.TargetId, Token));
        Assert.Equal("Body: Target message", cached.PlainTextBody?.TrimEnd('\r', '\n'));
        Assert.False(fixture.Server.Messages[("INBOX", "42")].IsFlagged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_move_rejects_missing_or_foreign_account_folder_before_changing_message(bool foreignAccount)
    {
        using var fixture = await Fixture.CreateAsync();
        const string destination = "foreign-or-missing-folder";
        if (foreignAccount)
        {
            await fixture.Store.UpsertAccountAsync(new("other-account", "Other", "other@example.com",
                MailProviderKind.ImapSmtp, true), Token);
            await fixture.Store.UpsertFoldersAsync([new(destination, "other-account", "Archive",
                WellKnownFolder.Archive, "Archive", 0, 0)], Token);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Store.MoveMessageToFolderAsync(fixture.TargetId, destination, Token));

        await fixture.AssertLocalIdentityAsync("INBOX", "42");
        var confirmed = await fixture.Store.ResolveProviderMessageLocationAsync(fixture.Settings.AccountId,
            fixture.TargetId, new("wrong", "999", 99), Token);
        Assert.Equal(new RemoteMessageLocation("INBOX", "42", 10), confirmed);
    }

    [Fact]
    public async Task Destination_sync_before_move_acknowledgement_does_not_capture_alias_or_duplicate_row()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        await fixture.Service.QueueFlagAsync(fixture.Settings, new("INBOX", "42", 10),
            true, fixture.TargetId, Token);
        var now = DateTimeOffset.UtcNow;
        var move = Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(fixture.Settings.AccountId,
            1, "move-worker", now, now.AddMinutes(5), Token));
        Assert.Equal(MessageOperationKind.Move, move.Kind);
        Assert.True(await fixture.Store.BeginClaimedProviderMoveAsync(move, "move-worker",
            new("INBOX", "42", 10), "Archive", now, Token));
        var acknowledged = await fixture.Server.MoveMessageAsync(fixture.Settings, "synthetic",
            new("INBOX", "42", 10), "Archive", Token);
        var destination = Assert.IsType<RemoteMessageLocation>(acknowledged.Destination);

        var sync = await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);
        Assert.True(await fixture.Store.CompleteClaimedProviderMoveAsync(move, "move-worker",
            destination, DateTimeOffset.UtcNow, Token));

        var replay = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(1, sync.NotAppliedMessageSummaries);
        Assert.Equal(1, fixture.Server.MoveCalls);
        Assert.Equal(1, replay.Succeeded);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        await fixture.AssertLocalIdentityAsync("Archive", "99");
        Assert.Equal("99", Assert.Single(fixture.Server.FlagLocations).ProviderMessageId);
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
        var rows = await fixture.Store.ListMessagesAsync(fixture.Settings.AccountId,
            fixture.FolderIds["Archive"], new(0, 10), Token);
        Assert.Equal(2, rows.Items.Count);
    }

    [Fact]
    public async Task Forged_other_account_operation_cannot_mutate_existing_local_message()
    {
        using var fixture = await Fixture.CreateAsync();
        var otherSettings = fixture.Settings with
        {
            AccountId = "other-account",
            DisplayName = "Other",
            EmailAddress = "other@example.com",
            Credential = fixture.Settings.Credential with { SecretName = "other-fixture-secret" }
        };
        (_, otherSettings) = await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
            fixture.Platform, fixture.Store, otherSettings, "synthetic", fixture.ConfigStore, cancellationToken: Token);
        await fixture.Service.QueueFlagAsync(otherSettings, new("INBOX", "42", 10), true, fixture.TargetId, Token);

        var replay = await fixture.Service.ReplayQueuedOperationsAsync(otherSettings, 10, Token);

        Assert.Equal(0, replay.Processed);
        Assert.Equal(0, replay.Succeeded);
        Assert.Empty(fixture.Server.FlagLocations);
        Assert.Empty(await fixture.Store.GetPendingOperationsAsync(10, Token));
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        var forged = Assert.Single(await fixture.Store.ListQueuedOperationSummariesAsync(10, Token),
            summary => summary.AccountId == otherSettings.AccountId);
        Assert.False(forged.IdentityAvailable);
        Assert.False(fixture.Server.Messages[("INBOX", "42")].IsFlagged);
    }

    [Fact]
    public async Task Expired_move_lease_after_remote_acknowledgement_quarantines_marker_and_blocks_followup()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        await fixture.Service.QueueFlagAsync(fixture.Settings, new("INBOX", "42", 10),
            true, fixture.TargetId, Token);
        var now = DateTimeOffset.UtcNow;
        var move = Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(fixture.Settings.AccountId,
            1, "crashed-worker", now, now.AddMinutes(1), Token));
        Assert.True(await fixture.Store.BeginClaimedProviderMoveAsync(move, "crashed-worker",
            new("INBOX", "42", 10), "Archive", now, Token));
        var acknowledged = await fixture.Server.MoveMessageAsync(fixture.Settings, "synthetic",
            new("INBOX", "42", 10), "Archive", Token);
        var destination = Assert.IsType<RemoteMessageLocation>(acknowledged.Destination);
        Assert.False(await fixture.Store.CompleteClaimedProviderMoveAsync(move, "wrong-worker",
            destination, now, Token));
        await fixture.ExecuteSqlAsync($"UPDATE operation_queue SET lease_expires_at_utc = '{DateTimeOffset.UtcNow.AddSeconds(-5):O}' WHERE id = '{move.Id}';");
        Assert.False(await fixture.Store.CompleteClaimedProviderMoveAsync(move, "crashed-worker",
            destination, now.AddMinutes(2), Token));

        fixture.ReopenStore();
        var claimed = await fixture.Store.ClaimPendingOperationsAsync(fixture.Settings.AccountId,
            10, "recovery-worker", now.AddMinutes(2), now.AddMinutes(3), Token);

        Assert.Empty(claimed);
        Assert.Equal(1, fixture.Server.MoveCalls);
        Assert.Empty(fixture.Server.FlagLocations);
        Assert.Contains(await fixture.Store.ListQueuedOperationsAsync(10, Token),
            operation => operation.Id == move.Id && operation.RequiresReview);
        await fixture.AssertLocalIdentityAsync("Archive", "42");
        Assert.True(fixture.Server.Messages.ContainsKey(("Archive", "99")));
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Proven_preflight_failure_requires_explicit_retry_after_reopen_then_preserves_dependent_uid_order(bool softDelete)
    {
        using var fixture = await Fixture.CreateAsync(includeTrash: softDelete);
        await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);
        var destination = softDelete ? "Trash" : "Archive";
        if (softDelete)
        {
            await fixture.Store.MoveMessageToFolderAsync(fixture.TargetId, fixture.FolderIds[destination], Token);
            await fixture.Service.QueueDeleteAsync(fixture.Settings, new("INBOX", "42", 10),
                permanent: false, fixture.TargetId, Token);
        }
        else
        {
            await fixture.QueueMoveAsync();
        }

        var move = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        await fixture.Service.QueueFlagAsync(fixture.Settings, new("INBOX", "42", 10),
            true, fixture.TargetId, Token);
        fixture.Server.BeforeMoveMutation = () => throw new ImapMoveNotStartedException(
            new InvalidOperationException("Synthetic preflight rejection"));

        var failed = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(1, failed.Failed);
        Assert.Equal(0, failed.Succeeded);
        Assert.Equal(0, fixture.Server.MoveCalls);
        Assert.Empty(fixture.Server.FlagLocations);
        fixture.ReopenStore();
        var reviewed = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token),
            operation => operation.Id == move.Id);
        Assert.True(reviewed.RequiresReview);
        Assert.Contains("move was not submitted", reviewed.LastError, StringComparison.Ordinal);
        Assert.Equal(new RemoteMessageLocation("INBOX", "42", 10),
            await fixture.Store.ResolveProviderMessageLocationAsync(fixture.Settings.AccountId,
                fixture.TargetId, new(destination, "999", 99), Token));
        await fixture.AssertLocalIdentityAsync(destination, "42");
        Assert.Equal("Body: Target message", (await fixture.Store.ReadMessageAsync(fixture.TargetId, Token))!.PlainTextBody?.TrimEnd('\r', '\n'));

        fixture.Server.BeforeMoveMutation = null;
        Assert.Equal(0, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Processed);
        Assert.True(await IntegrationAccountAdmissionHelper.RetryReviewedOperationAsync(fixture.Store, move.Id, Token));
        fixture.ReopenStore();

        var retried = await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(2, retried.Succeeded);
        Assert.Equal(0, retried.Failed);
        Assert.Equal(1, fixture.Server.MoveCalls);
        Assert.Equal(new RemoteMessageLocation(destination, "99", softDelete ? 30u : 20u),
            Assert.Single(fixture.Server.FlagLocations));
        Assert.False(fixture.Server.Messages[(destination, "42")].IsFlagged);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        await fixture.AssertLocalIdentityAsync(destination, "99");
        Assert.Equal("Body: Target message", (await fixture.Store.ReadMessageAsync(fixture.TargetId, Token))!.PlainTextBody?.TrimEnd('\r', '\n'));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discard_unblocks_dependent_source_flag_only_when_gateway_proves_move_not_started(bool provenPreflight)
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        var move = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        await fixture.Service.QueueFlagAsync(fixture.Settings, new("Archive", "42"), true, fixture.TargetId, Token);
        fixture.Server.BeforeMoveMutation = () =>
        {
            var failure = new IOException("Synthetic connection loss without an acknowledgement");
            if (provenPreflight)
            {
                throw new ImapMoveNotStartedException(failure);
            }

            // An unclassified transport failure cannot prove that the server did not mutate.
            throw failure;
        };

        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Failed);
        fixture.ReopenStore();
        Assert.True(await fixture.Store.CancelOperationAsync(move.Id, DateTimeOffset.UtcNow, Token));
        fixture.Server.BeforeMoveMutation = null;

        await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token);

        Assert.Equal(0, fixture.Server.MoveCalls);
        Assert.False(fixture.Server.Messages[("Archive", "42")].IsFlagged);
        await fixture.AssertLocalIdentityAsync("Archive", "42");
        if (provenPreflight)
        {
            Assert.Equal(new RemoteMessageLocation("INBOX", "42", 10), Assert.Single(fixture.Server.FlagLocations));
            Assert.True(fixture.Server.Messages[("INBOX", "42")].IsFlagged);
            Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        }
        else
        {
            Assert.Empty(fixture.Server.FlagLocations);
            Assert.False(fixture.Server.Messages[("INBOX", "42")].IsFlagged);
            await Assert.ThrowsAsync<ProviderMessageLocationUncertainException>(() =>
                fixture.Store.ResolveProviderMessageLocationAsync(fixture.Settings.AccountId,
                    fixture.TargetId, new("INBOX", "42", 10), Token));
        }
    }

    [Fact]
    public async Task Preflight_cancellation_rethrows_original_after_durable_review_and_marker_cleanup()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        var move = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cause = new OperationCanceledException("Synthetic gateway preflight cancellation", cancelled.Token);
        fixture.Server.BeforeMoveMutation = () => throw new ImapMoveNotStartedException(cause);

        // Keep the outer token live: this observes provider cancellation, not the lease runner's outer-token race.
        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token));

        Assert.Same(cause, thrown);
        Assert.Equal(cancelled.Token, thrown.CancellationToken);
        Assert.Equal(0, fixture.Server.MoveCalls);
        fixture.ReopenStore();
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token)).RequiresReview);
        Assert.Equal(new RemoteMessageLocation("INBOX", "42", 10),
            await fixture.Store.ResolveProviderMessageLocationAsync(fixture.Settings.AccountId,
                fixture.TargetId, new("Archive", "42", 20), Token));
        Assert.True(await IntegrationAccountAdmissionHelper.RetryReviewedOperationAsync(fixture.Store, move.Id, Token));
        fixture.Server.BeforeMoveMutation = null;
        Assert.Equal(1, (await fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, Token)).Succeeded);
        await fixture.AssertLocalIdentityAsync("Archive", "99");
    }

    [Fact]
    public async Task Outer_cancellation_waits_for_preflight_cleanup_before_replay_returns_and_store_reopens()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.Service.SyncAsync(fixture.Settings, new(true, 10, false), Token);
        await fixture.QueueMoveAsync();
        var move = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        using var outer = new CancellationTokenSource();
        using var context = new ReplayContinuationPump();
        var previous = SynchronizationContext.Current;
        var releasePreflight = new TaskCompletionSource();
        Task? preflight = null;
        Task<ProviderOperationReplaySummary>? replay = null;
        var preflightEntered = false;
        var completedBeforeCleanupWasReleased = false;
        fixture.Server.BeforeMoveMutationAsync = token =>
        {
            // BeginClaimedProviderMoveAsync has committed before the gateway is called.
            // Cancel here, before the runner installs its renewal delay, so the old
            // abandonment path completes inline without relying on timer scheduling.
            Assert.False(outer.IsCancellationRequested);
            outer.Cancel();
            preflightEntered = true;
            preflight = RejectAfterReleaseAsync(token);
            return preflight;
        };

        async Task RejectAfterReleaseAsync(CancellationToken token)
        {
            // Cleanup intentionally remains pending after the outer request is cancelled.
            await releasePreflight.Task;
            Assert.True(token.IsCancellationRequested);
            throw new ImapMoveNotStartedException(new OperationCanceledException(
                "Synthetic delayed preflight cancellation", token));
        }

        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            replay = fixture.Service.ReplayQueuedOperationsAsync(fixture.Settings, 10, outer.Token);
            context.RunUntil(() => preflightEntered);
            context.Drain();
            completedBeforeCleanupWasReleased = replay.IsCompleted;
            Assert.False(releasePreflight.Task.IsCompleted);
            Assert.False(preflight!.IsCompleted);
            Assert.Equal(0, fixture.Server.MoveCalls);
        }
        finally
        {
            try
            {
                // Release and pump even for the negative control, before disposing SQLite.
                context.CompleteOutside(() => releasePreflight.TrySetResult());
                if (preflight is not null)
                {
                    context.RunUntil(() => preflight.IsCompleted);
                    context.Drain();
                }

                if (replay is not null)
                {
                    context.RunUntil(() => replay.IsCompleted);
                }
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay!);
        Assert.Equal(outer.Token, cancellation.CancellationToken);
        Assert.False(completedBeforeCleanupWasReleased,
            "Replay returned while the gateway still owned incomplete preflight cleanup.");
        Assert.Equal(0, fixture.Server.MoveCalls);
        Assert.Empty(fixture.Server.FlagLocations);
        Assert.True(fixture.Server.Messages.ContainsKey(("INBOX", "42")));
        Assert.False(fixture.Server.Messages.ContainsKey(("Archive", "99")));
        fixture.ReopenStore();
        var reviewed = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        Assert.Equal(move.Id, reviewed.Id);
        Assert.True(reviewed.RequiresReview);
        Assert.Null(reviewed.ReplayLeaseExpiresAt);
        Assert.Equal(new RemoteMessageLocation("INBOX", "42", 10),
            await fixture.Store.ResolveProviderMessageLocationAsync(fixture.Settings.AccountId,
                fixture.TargetId, new("Archive", "999", 20), Token));
        await fixture.AssertLocalIdentityAsync("Archive", "42");
        Assert.Equal("Body: Target message", (await fixture.Store.ReadMessageAsync(fixture.TargetId, Token))!.PlainTextBody?.TrimEnd('\r', '\n'));
        Assert.True(await IntegrationAccountAdmissionHelper.RetryReviewedOperationAsync(fixture.Store, move.Id, Token));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("expired")]
    [InlineData("operation")]
    [InlineData("account")]
    [InlineData("message")]
    [InlineData("source-folder")]
    [InlineData("source-uid")]
    [InlineData("source-epoch")]
    [InlineData("unknown-source-epoch")]
    [InlineData("zero-source-epoch")]
    [InlineData("unknown-stored-epoch")]
    [InlineData("zero-stored-epoch")]
    [InlineData("destination")]
    [InlineData("marker-operation")]
    [InlineData("marker-destination")]
    [InlineData("not-processing")]
    public async Task Abort_preflight_move_rejects_invalid_fence_without_changing_persisted_state(string mismatch)
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        var now = DateTimeOffset.UtcNow;
        var operation = Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(fixture.Settings.AccountId,
            1, "move-worker", now, now.AddMinutes(5), Token));
        var source = new RemoteMessageLocation("INBOX", "42", 10);
        Assert.True(await fixture.Store.BeginClaimedProviderMoveAsync(operation, "move-worker", source, "Archive", now, Token));
        if (mismatch is "unknown-stored-epoch" or "zero-stored-epoch")
        {
            await fixture.ExecuteSqlAsync(mismatch == "unknown-stored-epoch"
                ? "UPDATE provider_message_locations SET uid_validity = NULL;"
                : "UPDATE provider_message_locations SET uid_validity = 0;");
        }

        if (mismatch == "marker-operation")
        {
            await fixture.ExecuteSqlAsync("UPDATE provider_message_locations SET pending_operation_id = 'another-operation' WHERE pending_operation_id IS NOT NULL;");
        }

        if (mismatch == "marker-destination")
        {
            await fixture.ExecuteSqlAsync("UPDATE provider_message_locations SET pending_destination_path = 'Trash' WHERE pending_operation_id IS NOT NULL;");
        }

        if (mismatch == "not-processing")
        {
            await fixture.ExecuteSqlAsync("UPDATE operation_queue SET status = 'pending';");
        }

        if (mismatch == "expired")
        {
            await fixture.ExecuteSqlAsync($"UPDATE operation_queue SET lease_expires_at_utc = '{DateTimeOffset.UtcNow.AddSeconds(-5):O}' WHERE id = '{operation.Id}';");
        }

        var submitted = mismatch switch
        {
            "operation" => operation with { Id = "another-operation" },
            "account" => operation with { AccountId = "another-account" },
            "message" => operation with { MessageId = "another-message" },
            _ => operation
        };
        source = mismatch switch
        {
            "source-folder" => new("Trash", "42", 10),
            "source-uid" => new("INBOX", "99", 10),
            "source-epoch" => new("INBOX", "42", 11),
            "unknown-source-epoch" => new("INBOX", "42"),
            "zero-source-epoch" => new("INBOX", "42", 0),
            _ => source
        };
        var before = await fixture.ReadMoveStateAsync();

        Assert.False(await fixture.Store.AbortClaimedProviderMoveAsync(submitted,
            mismatch == "owner" ? "other-worker" : "move-worker", source,
            mismatch == "destination" ? "Trash" : "Archive", "Synthetic preflight rejection",
            mismatch == "expired" ? now.AddMinutes(5) : now, Token));

        fixture.ReopenStore();
        Assert.Equal(before, await fixture.ReadMoveStateAsync());
        Assert.Equal(0, fixture.Server.MoveCalls);
        await Assert.ThrowsAsync<ProviderMessageLocationUncertainException>(() =>
            fixture.Store.ResolveProviderMessageLocationAsync(fixture.Settings.AccountId,
                fixture.TargetId, new("INBOX", "42", 10), Token));
    }

    [Fact]
    public async Task Abort_preflight_move_rolls_back_marker_clear_when_review_update_fails()
    {
        using var fixture = await Fixture.CreateAsync();
        await fixture.QueueMoveAsync();
        var now = DateTimeOffset.UtcNow;
        var operation = Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(fixture.Settings.AccountId,
            1, "move-worker", now, now.AddMinutes(5), Token));
        var source = new RemoteMessageLocation("INBOX", "42", 10);
        Assert.True(await fixture.Store.BeginClaimedProviderMoveAsync(operation, "move-worker", source, "Archive", now, Token));
        await fixture.ExecuteSqlAsync("""
            CREATE TRIGGER reject_preflight_review BEFORE UPDATE OF status ON operation_queue
            WHEN NEW.status = 'review_required'
            BEGIN SELECT RAISE(ABORT, 'Synthetic abort transaction failure'); END;
            """);
        var before = await fixture.ReadMoveStateAsync();

        await Assert.ThrowsAsync<SqliteException>(() => fixture.Store.AbortClaimedProviderMoveAsync(
            operation, "move-worker", source, "Archive", "Synthetic preflight rejection", now, Token));

        fixture.ReopenStore();
        Assert.Equal(before, await fixture.ReadMoveStateAsync());
        await Assert.ThrowsAsync<ProviderMessageLocationUncertainException>(() =>
            fixture.Store.ResolveProviderMessageLocationAsync(fixture.Settings.AccountId, fixture.TargetId, source, Token));
        await fixture.ExecuteSqlAsync("DROP TRIGGER reject_preflight_review;");
        Assert.True(await fixture.Store.AbortClaimedProviderMoveAsync(operation, "move-worker", source,
            "Archive", "Synthetic preflight rejection", now, Token));
        fixture.ReopenStore();
        var reviewed = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, Token));
        Assert.True(reviewed.RequiresReview);
        Assert.Equal(operation.Id, reviewed.Id);
        Assert.Equal(operation.AttemptCount, reviewed.AttemptCount);
        Assert.Equal("Synthetic preflight rejection", reviewed.LastError);
        Assert.Null(reviewed.ReplayLeaseExpiresAt);
        Assert.Equal(source, await fixture.Store.ResolveProviderMessageLocationAsync(
            fixture.Settings.AccountId, fixture.TargetId, new("Archive", "42", 20), Token));
        await fixture.AssertLocalIdentityAsync("Archive", "42");
        Assert.False(await fixture.Store.AbortClaimedProviderMoveAsync(operation, "move-worker", source,
            "Archive", "Repeated completion must not be accepted", now, Token));
    }

    private sealed class ReplayContinuationPump : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> work = new();

        public override void Post(SendOrPostCallback callback, object? state) => work.Add((callback, state));

        public void RunUntil(Func<bool> condition)
        {
            while (!condition())
            {
                if (!work.TryTake(out var item, TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Expected IMAP replay continuation did not arrive.");
                }

                item.Callback(item.State);
            }
        }

        public void Drain()
        {
            while (work.TryTake(out var item))
            {
                item.Callback(item.State);
            }
        }

        public void CompleteOutside(Action complete)
        {
            var previous = Current;
            SetSynchronizationContext(null);
            try { complete(); }
            finally { SetSynchronizationContext(previous); }
        }

        public void Dispose() => work.Dispose();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root;
        public LocalDevelopmentPlatformServices Platform { get; }
        public readonly StatefulImapServer Server = new();
        public ImapSmtpAccountSettings Settings { get; private set; } = new(
            "move-account", "Synthetic reader", "reader@example.com",
            new("imap.example.com", 993, MailTransportSecurity.SslTls),
            new("smtp.example.com", 587, MailTransportSecurity.StartTls), null,
            new(MailAuthenticationKind.AppPassword, "reader@example.com", "move-fixture-secret"));
        public SqliteLocalMailStore Store { get; private set; } = null!;
        public AccountConfigurationStore ConfigStore { get; private set; } = null!;
        public ImapSmtpSyncService Service { get; private set; } = null!;
        public string TargetId { get; private set; } = string.Empty;
        public Dictionary<string, string> FolderIds { get; private set; } = [];

        private Fixture()
        {
            root = Directory.CreateTempSubdirectory("tapal-imap-move-replay-").FullName;
            Platform = new LocalDevelopmentPlatformServices(root);
        }

        public static async Task<Fixture> CreateAsync(bool includeTrash = false)
        {
            var fixture = new Fixture();
            fixture.Server.IncludeTrash = includeTrash;
            fixture.ReopenStore();
            (fixture.ConfigStore, fixture.Settings) = await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
                fixture.Platform, fixture.Store, fixture.Settings, "synthetic", fixture.ConfigStore, cancellationToken: Token);
            await fixture.Service.SyncAsync(fixture.Settings, new(false, 0, false), Token);
            fixture.FolderIds = (await fixture.Store.ListFoldersAsync(fixture.Settings.AccountId, Token))
                .ToDictionary(folder => folder.ProviderPath ?? throw new InvalidOperationException("Missing provider folder path"), folder => folder.Id);
            var inbox = await fixture.Store.ListMessagesAsync(fixture.Settings.AccountId,
                fixture.FolderIds["INBOX"], new(0, 10), Token);
            fixture.TargetId = Assert.Single(inbox.Items).Id;
            return fixture;
        }

        public void ReopenStore()
        {
            Store = new SqliteLocalMailStore(new TapalStoreOptions(
                Path.Combine(root, "mail.db"), Path.Combine(root, "blobs"),
                EncryptAtRest: false, EnableFullTextSearch: true), Platform.SecretStore);
            ConfigStore = new AccountConfigurationStore(Platform, Store);
            Service = new ImapSmtpSyncService(Server, new NoSmtp(), new NoPop(), Store, Platform.SecretStore,
                accountWriterAdmission: ConfigStore);
        }

        public async Task ExecuteSqlAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "mail.db")}");
            await connection.OpenAsync(Token);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Token);
        }

        public async Task<string> ReadMoveStateAsync()
        {
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "mail.db")}");
            await connection.OpenAsync(Token);
            var state = new List<object[]>();
            foreach (var table in new[] { "operation_queue", "provider_message_locations", "provider_message_aliases", "messages" })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT * FROM {table} ORDER BY rowid;";
                await using var reader = await command.ExecuteReaderAsync(Token);
                while (await reader.ReadAsync(Token))
                {
                    var row = new object[reader.FieldCount + 1];
                    row[0] = table;
                    for (var index = 0; index < reader.FieldCount; index++)
                    {
                        row[index + 1] = reader.IsDBNull(index) ? "<null>" : reader.GetValue(index);
                    }

                    state.Add(row);
                }
            }

            return System.Text.Json.JsonSerializer.Serialize(state);
        }

        public async Task QueueMoveAsync()
        {
            await Store.MoveMessageToFolderAsync(TargetId, FolderIds["Archive"], Token);
            await Service.QueueMoveAsync(Settings, new("INBOX", "42", 10), "Archive", TargetId, Token);
        }

        public async Task AssertLocalIdentityAsync(string folderPath, string uid)
        {
            // Read through a new store instance: the result must be durable, not a service cache.
            ReopenStore();
            var rows = await Store.ListMessagesAsync(Settings.AccountId, FolderIds[folderPath], new(0, 10), Token);
            var target = Assert.Single(rows.Items, row => row.Subject == "Target message");
            Assert.Equal(TargetId, target.Id);
            Assert.Equal(uid, target.ProviderMessageId);
        }

        public void Dispose()
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class StatefulImapServer : IImapGateway, IImapRawMimeGateway, IImapTrashMoveGateway
    {
        public Dictionary<(string Folder, string Uid), RemoteMessageSummary> Messages { get; } = new()
        {
            [("INBOX", "42")] = Summary("Target message", 10),
            [("Archive", "42")] = Summary("Unrelated destination message", 20),
            [("Trash", "42")] = Summary("Unrelated trash message", 30)
        };
        public List<RemoteMessageLocation> FlagLocations { get; } = [];
        public Func<Task>? BeforeMoveAcknowledgement { get; set; }
        public Action? BeforeMoveMutation { get; set; }
        public Func<CancellationToken, Task>? BeforeMoveMutationAsync { get; set; }
        public bool IncludeTrash { get; set; }
        public int DeleteCalls { get; private set; }
        public bool ReturnMoveMapping { get; set; } = true;
        public int MoveCalls { get; private set; }
        private int nextUid = 99;

        private static RemoteMessageSummary Summary(string subject, uint epoch) => new(
            "42", null, "sender@example.com", ["reader@example.com"], [], subject, subject,
            DateTimeOffset.Parse("2026-09-01T12:00:00Z"), false, false, false, epoch);

        public Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
            ImapSmtpAccountSettings settings, string secret, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMailFolder>>(new RemoteMailFolder[] {
                new("INBOX", "Inbox", "INBOX", WellKnownFolder.Inbox, 1, 1, false),
                new("Archive", "Archive", "Archive", WellKnownFolder.Archive, 1, 1, false),
                new("Trash", "Trash", "Trash", WellKnownFolder.Trash, 1, 1, false)
            }.Where(folder => IncludeTrash || folder.Kind != WellKnownFolder.Trash).ToArray());

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMailFolder folder, int limit,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RemoteMessageSummary>>(
                Messages.Where(pair => pair.Key.Folder == folder.ProviderPath).Select(pair => pair.Value).Take(limit).ToArray());

        public Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMailFolder folder, int limit,
            RemoteMessageSearchQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<RemoteMessage?> FetchMessageAsync(ImapSmtpAccountSettings settings, string secret,
            RemoteMailFolder folder, string providerMessageId, CancellationToken cancellationToken) =>
            Task.FromResult<RemoteMessage?>(Messages.TryGetValue((folder.ProviderPath, providerMessageId), out var summary)
                ? new RemoteMessage(summary, "Body: " + summary.Subject, null,
                    System.Text.Encoding.UTF8.GetBytes("Subject: " + summary.Subject + "\r\n\r\nBody: " + summary.Subject), [], [])
                : null);

        public Task<ImapRawMimeContent> FetchRawMimeAsync(ImapSmtpAccountSettings settings, string secret,
            RemoteMessageLocation expected, CancellationToken cancellationToken)
        {
            if (!Messages.TryGetValue((expected.FolderProviderPath, expected.ProviderMessageId), out var msg))
            {
                throw new ProviderMessageNotFoundException("imap-smtp", "Synthetic server");
            }

            if (expected.UidValidity is { } epoch && msg.UidValidity != epoch)
            {
                throw new ProviderMessageIdentityChangedException("imap-smtp", "Synthetic server");
            }

            var rawMimeBytes = IntegrationAccountAdmissionHelper.BuildRawMimeBytes(
                msg.From,
                msg.To[0],
                msg.Subject,
                "Body: " + msg.Subject);
            return Task.FromResult(new ImapRawMimeContent(expected, rawMimeBytes));
        }

        public Task<RemoteMessageMoveResult> MoveMessageToTrashAsync(ImapSmtpAccountSettings settings, string secret,
            RemoteMessageLocation message, string destinationFolderProviderPath, CancellationToken cancellationToken) =>
            MoveMessageAsync(settings, secret, message, destinationFolderProviderPath, cancellationToken);

        public Task SaveDraftAsync(ImapSmtpAccountSettings settings, string secret, SendMailRequest draft,
            string draftsFolderProviderPath, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<RemoteMessageMoveResult> MoveMessageAsync(ImapSmtpAccountSettings settings, string secret,
            RemoteMessageLocation message, string destinationFolderProviderPath, CancellationToken cancellationToken)
        {
            if (BeforeMoveMutationAsync is { } preflight)
            {
                await preflight(cancellationToken);
            }

            BeforeMoveMutation?.Invoke();
            var key = (message.FolderProviderPath, message.ProviderMessageId);
            MoveCalls++;
            if (!Messages.Remove(key, out var value))
                throw new ProviderMessageNotFoundException("imap-smtp", "Synthetic server");
            var uid = (nextUid++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            uint epoch = destinationFolderProviderPath switch { "INBOX" => 10u, "Trash" => 30u, _ => 20u };
            Messages[(destinationFolderProviderPath, uid)] = value with { ProviderMessageId = uid, UidValidity = epoch };
            if (BeforeMoveAcknowledgement is { } beforeAcknowledgement) await beforeAcknowledgement();
            return new RemoteMessageMoveResult(
                ReturnMoveMapping ? new(destinationFolderProviderPath, uid, epoch) : null,
                value.UidValidity!.Value, epoch);
        }

        public Task DeleteMessageAsync(ImapSmtpAccountSettings settings, string secret,
            RemoteMessageLocation message, bool permanent, CancellationToken cancellationToken)
        {
            DeleteCalls++;
            if (!Messages.ContainsKey((message.FolderProviderPath, message.ProviderMessageId)))
                throw new ProviderMessageNotFoundException("imap-smtp", "Synthetic server");
            if (permanent) Messages.Remove((message.FolderProviderPath, message.ProviderMessageId));
            return Task.CompletedTask;
        }

        public Task SetMessageFlagsAsync(ImapSmtpAccountSettings settings, string secret,
            RemoteMessageLocation message, bool? isRead, bool? isFlagged, CancellationToken cancellationToken)
        {
            var key = (message.FolderProviderPath, message.ProviderMessageId);
            if (!Messages.TryGetValue(key, out var value))
                throw new ProviderMessageNotFoundException("imap-smtp", "Synthetic server");
            if (message.UidValidity is { } expectedEpoch && expectedEpoch != value.UidValidity)
                throw new ProviderMessageIdentityChangedException("imap-smtp", "Synthetic server");
            FlagLocations.Add(message);
            Messages[key] = value with { IsRead = isRead ?? value.IsRead, IsFlagged = isFlagged ?? value.IsFlagged };
            return Task.CompletedTask;
        }
    }

    private sealed class NoSmtp : ISmtpGateway
    {
        public Task<SendMailResult> SendAsync(ImapSmtpAccountSettings settings, string secret,
            SendMailRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoPop : IPop3Gateway
    {
        public Task<IReadOnlyList<RemoteMessage>> ImportMessagesAsync(ImapSmtpAccountSettings settings,
            string secret, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
