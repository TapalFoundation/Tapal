// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.UiTests;

public sealed class Wave41GmailCategoryGroupedTests
{
    [Fact]
    public async Task ReadMailWindow_Grouped_Category_orders_canonical_categories_then_Unknown_and_isolates_invalid_or_conflict()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-gcat-sql-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "tapal.db");
        var accountIncarnation = Guid.NewGuid().ToString("N");
        var disabledIncarnation = Guid.NewGuid().ToString("N");
        var imapIncarnation = Guid.NewGuid().ToString("N");
        var writerGen = Guid.NewGuid().ToString("N");

        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(databasePath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: false));
            await store.InitializeAsync(CancellationToken.None);

            await store.UpsertAccountAsync(
                new MailAccount("acct-gmail", "Gmail", "gmail@example.test", MailProviderKind.Gmail, IsEnabled: true)
                { AccountIncarnationId = accountIncarnation },
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-gmail-off", "Disabled Gmail", "off@example.test", MailProviderKind.Gmail, IsEnabled: false)
                { AccountIncarnationId = disabledIncarnation },
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-imap", "IMAP", "imap@example.test", MailProviderKind.ImapSmtp, IsEnabled: true)
                { AccountIncarnationId = imapIncarnation },
                CancellationToken.None);

            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-gmail-inbox", "acct-gmail", "Inbox", WellKnownFolder.Inbox, "INBOX", 8, 0),
                    new MailFolder("folder-off-inbox", "acct-gmail-off", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0),
                    new MailFolder("folder-imap-inbox", "acct-imap", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0)
                ],
                CancellationToken.None);

            static string Hex64(int n) => n.ToString("x64");
            var baseTime = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

            (string Id, string Acct, string Folder, string ProvId, DateTimeOffset Date)[] seeds =
            [
                (Hex64(1), "acct-gmail", "folder-gmail-inbox", "p-personal", baseTime.AddMinutes(1)),
                (Hex64(2), "acct-gmail", "folder-gmail-inbox", "p-social", baseTime.AddMinutes(10)),
                (Hex64(3), "acct-gmail", "folder-gmail-inbox", "p-promotions", baseTime.AddMinutes(9)),
                (Hex64(4), "acct-gmail", "folder-gmail-inbox", "p-updates", baseTime.AddMinutes(8)),
                (Hex64(5), "acct-gmail", "folder-gmail-inbox", "p-forums", baseTime.AddMinutes(7)),
                (Hex64(6), "acct-gmail", "folder-gmail-inbox", "p-superseded-unknown", baseTime.AddMinutes(20)),
                (Hex64(7), "acct-gmail", "folder-gmail-inbox", "p-conflict", baseTime.AddMinutes(19)),
                (Hex64(8), "acct-gmail", "folder-gmail-inbox", "p-retired", baseTime.AddMinutes(18)),
                (Hex64(9), "acct-imap", "folder-imap-inbox", "p-imap", baseTime.AddMinutes(17)),
                (Hex64(10), "acct-gmail-off", "folder-off-inbox", "p-off", baseTime.AddMinutes(16))
            ];

            foreach (var seed in seeds)
            {
                await store.UpsertMessageAsync(
                    new MailMessage(
                        new MailMessageSummary(
                            seed.Id, seed.Acct, seed.Folder, "sender@example.test", ["gmail@example.test"], [],
                            $"Subject {seed.ProvId}", "Preview", seed.Date, true, false, false, null, seed.ProvId),
                        "Body", null, [], [], false),
                    $"raw/{seed.Id}.eml",
                    CancellationToken.None);
            }

            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await connection.OpenAsync();
                async Task InsertObsAsync(string msgId, string provId, string historyId, string state, string? categoryId)
                {
                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO gmail_category_observations (
                            message_id, format_version, account_id, account_incarnation_id,
                            message_row_incarnation, requested_provider_message_id, response_provider_message_id,
                            writer_generation, mailbox_email_address, credential_secret_name,
                            principal_issuer, principal_subject, history_id, observation_state, category_id)
                        SELECT m.id, 1, m.account_id, $inc, v.incarnation, $prov, $prov,
                               $writer, 'gmail@example.test', 'secret-gmail',
                               'https://accounts.google.com', 'sub-gmail', $hist, $state, $cat
                        FROM messages m
                        JOIN message_row_incarnations v ON v.message_id = m.id
                        WHERE m.id = $msgId;
                        """;
                    cmd.Parameters.AddWithValue("$msgId", msgId);
                    cmd.Parameters.AddWithValue("$inc", accountIncarnation);
                    cmd.Parameters.AddWithValue("$prov", provId);
                    cmd.Parameters.AddWithValue("$writer", writerGen);
                    cmd.Parameters.AddWithValue("$hist", historyId);
                    cmd.Parameters.AddWithValue("$state", state);
                    cmd.Parameters.AddWithValue("$cat", (object?)categoryId ?? DBNull.Value);
                    await cmd.ExecuteNonQueryAsync();
                }

                await InsertObsAsync(Hex64(1), "p-personal", "100", "Positive", "CATEGORY_PERSONAL");
                await InsertObsAsync(Hex64(2), "p-social", "100", "Positive", "CATEGORY_SOCIAL");
                await InsertObsAsync(Hex64(3), "p-promotions", "100", "Positive", "CATEGORY_PROMOTIONS");
                await InsertObsAsync(Hex64(4), "p-updates", "100", "Positive", "CATEGORY_UPDATES");
                await InsertObsAsync(Hex64(5), "p-forums", "100", "Positive", "CATEGORY_FORUMS");

                // Monotonic history: older Positive superseded by newer Unknown -> Unknown bucket.
                await InsertObsAsync(Hex64(6), "p-superseded-unknown", "100", "Positive", "CATEGORY_PERSONAL");
                await using (var updateUnknown = connection.CreateCommand())
                {
                    updateUnknown.CommandText = """
                        UPDATE gmail_category_observations
                        SET history_id = '200', observation_state = 'Unknown', category_id = NULL
                        WHERE message_id = $msgId;
                        """;
                    updateUnknown.Parameters.AddWithValue("$msgId", Hex64(6));
                    await updateUnknown.ExecuteNonQueryAsync();
                }

                // Equal-history conflict -> Conflict (category_id NULL) -> Unknown bucket.
                await InsertObsAsync(Hex64(7), "p-conflict", "150", "Positive", "CATEGORY_PROMOTIONS");
                await using (var conflictCmd = connection.CreateCommand())
                {
                    conflictCmd.CommandText = """
                        UPDATE gmail_category_observations
                        SET observation_state = 'Conflict', category_id = NULL
                        WHERE message_id = $msgId AND history_id = '150';
                        """;
                    conflictCmd.Parameters.AddWithValue("$msgId", Hex64(7));
                    await conflictCmd.ExecuteNonQueryAsync();
                }

                // Observation inserted before row incarnation replacement is purged automatically by triggers.
                await InsertObsAsync(Hex64(8), "p-retired", "100", "Positive", "CATEGORY_SOCIAL");

                // Deleting before re-upsert rotates message_row_incarnations and triggers purge of historical observation.
                await using (var deleteCmd = connection.CreateCommand())
                {
                    deleteCmd.CommandText = "DELETE FROM messages WHERE id = $msgId;";
                    deleteCmd.Parameters.AddWithValue("$msgId", Hex64(8));
                    await deleteCmd.ExecuteNonQueryAsync();
                }
            }

            // Re-upserting Hex64(8) creates a new row incarnation after trigger cleanup on historical observation.
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        Hex64(8), "acct-gmail", "folder-gmail-inbox", "sender@example.test", ["gmail@example.test"], [],
                        "Subject p-retired updated", "Preview", baseTime.AddMinutes(18), true, false, false, null, "p-retired"),
                    "Body updated", null, [], [], false),
                null,
                CancellationToken.None);

            var window = await ((IMailQueryWindowService)store).ReadMailWindowAsync(
                new MailQueryWindowRequest(
                    new UnifiedInboxMailQueryWindowScope
                    {
                        InboxMode = InboxPresentationMode.Grouped,
                        GroupedDimension = InboxGroupingDimension.Category
                    },
                    25),
                CancellationToken.None);

            Assert.Equal(MailQueryWindowStatus.CompletePrefix, window.Status);
            Assert.Equal(10, window.Items.Count);

            var orderedIds = window.Items.Select(x => x.Id).ToArray();
            string[] expectedIds =
            [
                Hex64(1), // CATEGORY_PERSONAL
                Hex64(2), // CATEGORY_SOCIAL
                Hex64(3), // CATEGORY_PROMOTIONS
                Hex64(4), // CATEGORY_UPDATES
                Hex64(5), // CATEGORY_FORUMS
                Hex64(6), // Unknown (superseded Positive at history 200)
                Hex64(7), // Conflict -> Unknown
                Hex64(8), // Retired incarnation -> Unknown
                Hex64(9), // Non-Gmail -> Unknown
                Hex64(10) // Disabled Gmail -> Unknown
            ];
            var actualDebug = string.Join(", ", window.Items.Select(x => $"{x.Id[^4..]}({x.Subject}:{x.CategoryEvidence.Source}:{x.CategoryEvidence.Key})"));
            Assert.True(expectedIds.SequenceEqual(orderedIds), $"Unexpected order: {actualDebug}");

            Assert.Equal("CATEGORY_PERSONAL", window.Items[0].CategoryEvidence.Key);
            Assert.Equal("CATEGORY_FORUMS", window.Items[4].CategoryEvidence.Key);
            for (var i = 5; i < window.Items.Count; i++)
            {
                Assert.NotEqual(InboxClassificationSource.VerifiedProviderCategory, window.Items[i].CategoryEvidence.Source);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task ViewModel_Grouped_Category_toggle_preserves_dimension_and_formats_group_headers()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-gcat-vm-{Guid.NewGuid():N}");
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
                vm.SetGroupedMailboxDimensionCommand.Execute("Category");
                Assert.Equal(InboxGroupingDimension.Category, vm.SelectedGroupedMailboxDimension);
                Assert.True(vm.IsGroupedByCategoryDimension);
                Assert.Contains("Gmail category", vm.GroupedDimensionExplanation, StringComparison.Ordinal);

                var personalSummary = new MailMessageSummary(
                    "m-personal", "acct-gmail", "inbox", "alice@example.test", ["me@example.test"], [],
                    "Personal hello", "Preview", DateTimeOffset.UtcNow, true, false, false, null)
                {
                    CategoryEvidence = new InboxCategoryEvidence("CATEGORY_PERSONAL", InboxClassificationSource.VerifiedProviderCategory)
                };
                var nonGmailSummary = new MailMessageSummary(
                    "m-imap", "acct-imap", "inbox", "bob@example.test", ["me@example.test"], [],
                    "IMAP promo label", "Preview", DateTimeOffset.UtcNow.AddMinutes(-1), true, false, false, null)
                {
                    CategoryEvidence = new InboxCategoryEvidence("CATEGORY_PROMOTIONS", InboxClassificationSource.VerifiedProviderCategory)
                };

                var verifiedRow = new MessageRowViewModel(
                    personalSummary,
                    inboxMode: InboxPresentationMode.Grouped,
                    hasGmailCategoryScope: true,
                    groupedDimension: InboxGroupingDimension.Category,
                    categoryGroupStart: true,
                    categoryGroupLabel: "Category group (Gmail, last locally observed): Personal");
                var unknownRow = new MessageRowViewModel(
                    nonGmailSummary,
                    inboxMode: InboxPresentationMode.Grouped,
                    hasGmailCategoryScope: false,
                    groupedDimension: InboxGroupingDimension.Category,
                    categoryGroupStart: true,
                    categoryGroupLabel: "Category group: Unknown (unverified or non-Gmail; loaded prefix)");

                Assert.Equal("Category group (Gmail, last locally observed): Personal", verifiedRow.InboxModeContext);
                Assert.Equal("Gmail category: Personal (last locally observed)", verifiedRow.ProviderCategoryContext);
                Assert.True(verifiedRow.HasProviderCategoryContext);

                Assert.Equal("Category group: Unknown (unverified or non-Gmail; loaded prefix)", unknownRow.InboxModeContext);
                Assert.Equal(string.Empty, unknownRow.ProviderCategoryContext);
                Assert.False(unknownRow.HasProviderCategoryContext);
                return true;
            });
        }
        finally
        {
            await actor.CloseAdmission();
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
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
            throw new InvalidOperationException($"Headless presentation actor refused turn: {submission.Admission}.");
        await submission.Receipt.Settlement;
        return await tcs.Task;
    }

    private static void DeleteDirectorySafe(string root)
    {
        try
        {
            if (Directory.Exists(root))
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
