// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave40Tap05MailListClosureTests
{
    [Fact]
    public async Task Grouped_MailingList_dimension_orders_verified_ListId_before_Unknown_in_SQLite_and_preserves_Sender_default()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w40-scratch", $"tapal-w40-tap05-sql-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w40-tap05";
            const string inboxId = "acct-w40-tap05-inbox";
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "Grouped Test", "user@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder(inboxId, accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            var baseTime = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            await SeedPublishedMessageAsync(store, accountId, inboxId, "msg-unknown", "zara@sender.example", "Direct Note", baseTime.AddMinutes(-1), "101", null);
            await SeedPublishedMessageAsync(store, accountId, inboxId, "msg-beta", "alice@sender.example", "Beta Digest", baseTime.AddMinutes(-2), "102", "beta.lists.example.org");
            await SeedPublishedMessageAsync(store, accountId, inboxId, "msg-alpha", "milan@sender.example", "Alpha Digest", baseTime.AddMinutes(-3), "103", "alpha.lists.example.org");

            IMailQueryWindowService windowService = store;

            var senderWindow = await windowService.ReadMailWindowAsync(
                new MailQueryWindowRequest(
                    new FolderMailQueryWindowScope(accountId, inboxId)
                    {
                        InboxMode = InboxPresentationMode.Grouped,
                        GroupedDimension = InboxGroupingDimension.Sender
                    },
                    TargetRawDepth: 50),
                CancellationToken.None);

            Assert.Equal(MailQueryWindowStatus.CompletePrefix, senderWindow.Status);
            Assert.Equal(["msg-beta", "msg-alpha", "msg-unknown"], senderWindow.Items.Select(x => x.Id).ToArray());

            var listWindow = await windowService.ReadMailWindowAsync(
                new MailQueryWindowRequest(
                    new FolderMailQueryWindowScope(accountId, inboxId)
                    {
                        InboxMode = InboxPresentationMode.Grouped,
                        GroupedDimension = InboxGroupingDimension.MailingList
                    },
                    TargetRawDepth: 50),
                CancellationToken.None);

            Assert.Equal(MailQueryWindowStatus.CompletePrefix, listWindow.Status);
            Assert.Equal(["msg-alpha", "msg-beta", "msg-unknown"], listWindow.Items.Select(x => x.Id).ToArray());
            Assert.Equal(InboxClassificationSource.VerifiedMimeListId, listWindow.Items[0].MailingListEvidence.Source);
            Assert.Equal("alpha.lists.example.org", listWindow.Items[0].MailingListEvidence.ObservedListId);
            Assert.Equal(InboxClassificationSource.VerifiedMimeListId, listWindow.Items[1].MailingListEvidence.Source);
            Assert.Equal("beta.lists.example.org", listWindow.Items[1].MailingListEvidence.ObservedListId);
            Assert.Equal(InboxClassificationSource.Unknown, listWindow.Items[2].MailingListEvidence.Source);
            Assert.Null(listWindow.Items[2].MailingListEvidence.ObservedListId);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ViewModel_Grouped_dimension_defaults_to_Sender_supports_Category_and_refuses_unknown_dimensions()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w40-tap05-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());

            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.Equal(InboxGroupingDimension.Sender, vm.SelectedGroupedMailboxDimension);
                Assert.True(vm.IsGroupedBySenderDimension);
                Assert.False(vm.IsGroupedByCategoryDimension);
                Assert.False(vm.IsGroupedByObservedListIdDimension);

                // Category grouping (CMP-002 / L3304) activates cleanly through the Grouped dimension toggle.
                vm.SetGroupedMailboxDimensionCommand.Execute("Category");
                Assert.Equal(InboxGroupingDimension.Category, vm.SelectedGroupedMailboxDimension);
                Assert.True(vm.IsGroupedByCategoryDimension);
                Assert.False(vm.IsGroupedBySenderDimension);

                // Unknown dimension names remain refused without throwing or switching away from the active dimension.
                vm.SetGroupedMailboxDimensionCommand.Execute("BogusDimension");
                Assert.Equal(InboxGroupingDimension.Category, vm.SelectedGroupedMailboxDimension);

                vm.SetGroupedMailboxDimensionCommand.Execute("Sender");
                Assert.Equal(InboxGroupingDimension.Sender, vm.SelectedGroupedMailboxDimension);

                // L2672 staged special-folder policy controls remain exposed and wired.
                Assert.NotNull(vm.ToggleSpecialFolderPolicyCommand);
                return true;
            });

            var summaryVerified = new MailMessageSummary(
                "m1", "acct", "inbox", "digest@example.org", ["you@example.com"], [], "Weekly Notes", "Preview",
                DateTimeOffset.UtcNow, IsRead: false, IsFlagged: false, HasAttachments: false, ThreadId: null)
            {
                MailingListEvidence = new InboxMailingListEvidence("news.example.org", InboxClassificationSource.VerifiedMimeListId)
            };
            var summaryUnknown = new MailMessageSummary(
                "m2", "acct", "inbox", "friend@example.org", ["you@example.com"], [], "Lunch", "Preview",
                DateTimeOffset.UtcNow.AddMinutes(-1), IsRead: true, IsFlagged: false, HasAttachments: false, ThreadId: null);

            var senderRow = new MessageRowViewModel(
                summaryVerified,
                inboxMode: InboxPresentationMode.Grouped,
                senderGroupStart: true,
                groupedDimension: InboxGroupingDimension.Sender);
            Assert.Equal("Sender group: digest@example.org", senderRow.InboxModeContext);

            var listRow = new MessageRowViewModel(
                summaryVerified,
                inboxMode: InboxPresentationMode.Grouped,
                groupedDimension: InboxGroupingDimension.MailingList,
                listGroupStart: true,
                listGroupLabel: "List group (verified MIME List-ID): news.example.org");
            Assert.Equal("List group (verified MIME List-ID): news.example.org", listRow.InboxModeContext);

            var unknownListRow = new MessageRowViewModel(
                summaryUnknown,
                inboxMode: InboxPresentationMode.Grouped,
                groupedDimension: InboxGroupingDimension.MailingList,
                listGroupStart: true,
                listGroupLabel: "List group: Unknown (no verified MIME List-ID; loaded prefix)");
            Assert.Equal("List group: Unknown (no verified MIME List-ID; loaded prefix)", unknownListRow.InboxModeContext);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task SeedPublishedMessageAsync(
        SqliteLocalMailStore store,
        string accountId,
        string folderId,
        string messageId,
        string from,
        string subject,
        DateTimeOffset date,
        string providerUid,
        string? listId)
    {
        var body = $"Body for {subject}";
        var listHeader = listId is null ? string.Empty : $"List-Id: <{listId}>\r\n";
        var rawMime =
            $"From: {from}\r\n" +
            $"To: user@example.com\r\n" +
            $"Subject: {subject}\r\n" +
            listHeader +
            $"\r\n{body}\r\n";

        var message = new MailMessage(
            Summary: new MailMessageSummary(
                Id: messageId,
                AccountId: accountId,
                FolderId: folderId,
                From: from,
                To: ["user@example.com"],
                Cc: [],
                Subject: subject,
                BodyPreview: body,
                Date: date,
                IsRead: false,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: $"thread-{messageId}",
                ProviderMessageId: providerUid),
            PlainTextBody: body,
            HtmlBody: $"<p>{body}</p>",
            Parts: [new MimePart("text/plain", null, body.Length, $"parts/{messageId}.txt")],
            Attachments: [],
            IsBodyTruncated: false);

        await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
        var loc = new RemoteMessageLocation("INBOX", providerUid, 1);
        await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(message, loc, null, CancellationToken.None);
        var admission = await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
            new ProviderContentFetchRequest(accountId, messageId, folderId, ProviderContentFetchRoute.Imap, providerUid, loc),
            CancellationToken.None);
        Assert.NotNull(admission.Ticket);
        using var content = await OwnedProviderContent.ParseAsync(Encoding.UTF8.GetBytes(rawMime), CancellationToken.None);
        using var write = await OwnedProviderContentWrite.CreateAsync(content, CancellationToken.None);
        await ((IProviderContentPublicationStore)store).ReplaceProviderContentAsync(
            accountId,
            admission.Ticket!.Token,
            write.Payload,
            CancellationToken.None);
    }

    private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = host.TrySubmitNormal(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
        {
            throw new InvalidOperationException($"Headless actor refused turn: {submission.Admission}");
        }

        Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt.Settlement);
        return await tcs.Task;
    }
}
