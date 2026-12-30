// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class Wave41TypedMessageLabelCommandsTests
{
    [Fact]
    public async Task UpdateMessageLabelWithEffect_and_VerifyExactSnapshot_enforce_incarnation_and_queue_contract()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-labels-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "tapal.db");

        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(databasePath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: false));
            await store.InitializeAsync(CancellationToken.None);

            var inc = Guid.NewGuid().ToString("N");
            await store.UpsertAccountAsync(
                new MailAccount("acct-lbl", "Label User", "lbl@example.test", MailProviderKind.Gmail, true) { AccountIncarnationId = inc },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-lbl-inbox", "acct-lbl", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0)],
                CancellationToken.None);
            await store.UpsertLabelsAsync(
                [new MailLabel("lbl-1", "acct-lbl", "Receipts", "#10b981", "Receipts")],
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary("msg-lbl-1", "acct-lbl", "folder-lbl-inbox", "billing@example.test", ["lbl@example.test"], [],
                        "Receipt", "Preview", DateTimeOffset.UtcNow, true, false, false, null, "18c0001"),
                    "Body", null, [], [], false),
                "raw/msg-lbl-1.eml", CancellationToken.None);

            var window = await ((IMailQueryWindowService)store).ReadMailWindowAsync(
                new MailQueryWindowRequest(new FolderMailQueryWindowScope("acct-lbl", "folder-lbl-inbox"), 10),
                CancellationToken.None);
            var token = Assert.Single(window.Items).LocalIncarnationToken!;

            var applyRequest = new MessageLabelEffectRequest(
                "acct-lbl", inc, "msg-lbl-1", token, "folder-lbl-inbox",
                new RemoteMessageLocation("INBOX", "18c0001"),
                "lbl-1", "Receipts", "Receipts", Apply: true);

            // Before Apply commits, absent snapshot matches Apply:false, while Apply:true is false and stale token is false.
            Assert.True(await store.VerifyExactMessageLabelSnapshotAsync(applyRequest with { Apply = false }, CancellationToken.None));
            Assert.False(await store.VerifyExactMessageLabelSnapshotAsync(applyRequest, CancellationToken.None));

            var staleRequest = applyRequest with { MessageLocalIncarnationToken = Guid.NewGuid().ToString("N") };
            Assert.False(await store.VerifyExactMessageLabelSnapshotAsync(staleRequest, CancellationToken.None));
            var staleEffect = await store.UpdateMessageLabelWithEffectAsync(staleRequest, CancellationToken.None);
            Assert.Equal(MessageLabelEffectDisposition.NoEffect, staleEffect.Disposition);
            Assert.False(staleEffect.MembershipChanged);

            var appliedEffect = await store.UpdateMessageLabelWithEffectAsync(applyRequest, CancellationToken.None);
            Assert.Equal(MessageLabelEffectDisposition.Committed, appliedEffect.Disposition);
            Assert.True(appliedEffect.MembershipChanged);
            Assert.True(await store.VerifyExactMessageLabelSnapshotAsync(applyRequest, CancellationToken.None));

            var removeRequest = applyRequest with { Apply = false };
            var removedEffect = await store.UpdateMessageLabelWithEffectAsync(removeRequest, CancellationToken.None);
            Assert.Equal(MessageLabelEffectDisposition.Committed, removedEffect.Disposition);
            Assert.True(removedEffect.MembershipChanged);
            Assert.True(await store.VerifyExactMessageLabelSnapshotAsync(removeRequest, CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
