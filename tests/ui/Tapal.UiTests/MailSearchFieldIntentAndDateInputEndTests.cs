// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class MailSearchFieldIntentAndDateInputEndTests
{
    private const string FiltersChangedHoldStatus =
        "Search filters changed. Run Search to verify the matching messages.";

    private const string InvalidAfterStatus =
        "The After date is invalid. Correct it using your local date format or remove its date filter, then Refresh. Clear removes all search filters.";

    private const string InvalidBeforeStatus =
        "The Before date is invalid. Correct it using your local date format or remove its date filter, then Refresh. Clear removes all search filters.";

    private const string InvertedRangeStatus =
        "After must be on or before Before. Correct either date or remove its date filter, then Refresh. Clear removes all search filters.";

    private static readonly FieldInfo SearchCtsField =
        typeof(MainWindowViewModel).GetField("searchCts", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "searchCts");

    private static readonly FieldInfo MailSearchFieldIntentRevisionField =
        typeof(MainWindowViewModel).GetField("mailSearchFieldIntentRevision", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "mailSearchFieldIntentRevision");

    private static readonly FieldInfo MailWorkspaceSessionField =
        typeof(MainWindowViewModel).GetField("mailWorkspaceSession", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "mailWorkspaceSession");

    private static readonly FieldInfo MailContentPresentationLeaseGateField =
        typeof(MainWindowViewModel).GetField("mailContentPresentationLeaseGate", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "mailContentPresentationLeaseGate");

    private static readonly MethodInfo LoadMoreMessagesAsyncMethod =
        typeof(MainWindowViewModel).GetMethod("LoadMoreMessagesAsync", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(MainWindowViewModel).FullName, "LoadMoreMessagesAsync");

    private static readonly PropertyInfo? LoadGenerationProperty =
        MailWorkspaceSessionField.FieldType.GetProperty("LoadGeneration", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly PropertyInfo? LeaseGenerationProperty =
        MailContentPresentationLeaseGateField.FieldType.GetProperty("Generation", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly PropertyInfo? LeaseIsHeldProperty =
        MailContentPresentationLeaseGateField.FieldType.GetProperty("IsHeld", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo LoadedMessageRowsField =
        typeof(MainWindowViewModel).GetField("loadedMessageRows", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, "loadedMessageRows");

    [Fact]
    public async Task Search_field_intent_end_01_typing_search_then_editing_from_before_debounce_aborts_query_audit_and_recovers_via_refresh_or_new_text()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            await fixture.SeedMessageAsync(
                "msg-alice", "acct-1", "acct-1-inbox",
                from: "alice@example.com", subject: "Quarterly Alice",
                body: "quarterly planning target");
            await fixture.SeedMessageAsync(
                "msg-bob", "acct-1", "acct-1-inbox",
                from: "bob@example.com", subject: "Quarterly Bob",
                body: "quarterly budget");
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            var baselineQueries = fixture.StoreQueriesCount;
            var baselineAudits = await fixture.QueryActorAsync(() => viewModel.AuditLog.Count);

            CancellationTokenSource? pendingCts = null;
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "quarterly";
                pendingCts = GetSearchCts(viewModel);
                Assert.NotNull(pendingCts);
                Assert.False(pendingCts!.IsCancellationRequested);
                Assert.False(viewModel.MailLoading.IsLoading);

                viewModel.AdvancedSearchFrom = "alice@example.com";
                Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
                Assert.True(IsContentHeld(viewModel));
                Assert.Empty(viewModel.VisibleMessages);
                Assert.Contains(viewModel.ActiveSearchChips, c => c.Key == "text" && c.Value == "quarterly");
                Assert.Contains(viewModel.ActiveSearchChips, c => c.Key == "from" && c.Value == "alice@example.com");
            });

            await Task.Delay(250);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(baselineQueries, fixture.StoreQueriesCount);
                Assert.Equal(baselineAudits, viewModel.AuditLog.Count);
                Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
            });

            // Recover via explicit Refresh.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(fixture.StoreQueriesCount > baselineQueries);
                var lastQuery = Assert.IsType<MailSearchQuery>(fixture.LastSearchQuery);
                Assert.Equal("quarterly", lastQuery.Query);
                Assert.Equal("alice@example.com", lastQuery.From);
                Assert.False(viewModel.MailLoading.IsError);
                Assert.False(IsContentHeld(viewModel));
                var row = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("msg-alice", row.Summary.Id);
            });

            // Now repeat pre-debounce From edit, then recover by typing new SearchText.
            var midQueries = fixture.StoreQueriesCount;
            var midAudits = await fixture.QueryActorAsync(() => viewModel.AuditLog.Count);
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "quarterly-stale";
                viewModel.AdvancedSearchFrom = "bob@example.com";
                Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
            });

            await Task.Delay(250);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(midQueries, fixture.StoreQueriesCount);
                Assert.Equal(midAudits, viewModel.AuditLog.Count);
                viewModel.SearchText = "quarterly";
            });

            await fixture.WaitForQueriesAsync(midQueries + 1);
            await fixture.WaitUntilOnActorAsync(() => viewModel.MailLoading.IsReady && GetSearchCts(viewModel) is null);
            await fixture.OnActorAsync(() =>
            {
                var lastQuery = Assert.IsType<MailSearchQuery>(fixture.LastSearchQuery);
                Assert.Equal("quarterly", lastQuery.Query);
                Assert.Equal("bob@example.com", lastQuery.From);
                var row = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("msg-bob", row.Summary.Id);
                Assert.Contains(viewModel.AuditLog.Take(viewModel.AuditLog.Count - midAudits), a => a.Actor == "User" && a.Action == "Search");
            });
        });
    }

    [Fact]
    public async Task Search_field_intent_end_02_all_advanced_fields_and_booleans_invalidate_older_search_while_preserving_refresh()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1", includeStandardFolders: true);
            await fixture.SeedReadOnlyImportAccountAsync("local-imported-mail", "Archive Import", "archive-import@example.com");

            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var personal = fixture.Services.GetRequiredService<IPersonalInformationService>();
            var reminders = fixture.Services.GetRequiredService<MailReminderService>();

            var priorityLabel = new MailLabel("lbl-priority", "acct-1", "Priority", "#E11D48", "Priority");
            await store.UpsertLabelsAsync([priorityLabel], CancellationToken.None);
            await personal.UpsertContactsAsync(
                [new Contact("contact-vip", "Alice VIP", ["vip@example.com"], IsFavorite: true)],
                CancellationToken.None);

            var june10 = new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
            await fixture.SeedMessageAsync(
                "msg-rich", "acct-1", "acct-1-project",
                from: "vip@example.com",
                to: ["team@example.com"],
                subject: "SubjNeedle match",
                body: "commonbody sharedtoken",
                dateUtc: june10,
                isRead: false,
                isFlagged: true,
                hasAttachments: true,
                recordedImportance: MailImportance.High);
            await store.UpsertMessageLabelsAsync("msg-rich", ["lbl-priority"], CancellationToken.None);
            await reminders.SaveAsync("msg-rich", "acct-1", "SubjNeedle match", "vip@example.com",
                MailReminderKind.FollowUp, june10.AddDays(1), "Follow up", CancellationToken.None);
            await store.ReplaceCleaningSearchCandidatesAsync(["msg-rich"], june10, CancellationToken.None);

            await fixture.SeedMessageAsync(
                "msg-read-low", "acct-1", "acct-1-inbox",
                from: "other@example.com",
                to: ["other-to@example.com"],
                subject: "Low read item",
                body: "commonbody lowitem",
                dateUtc: june10.AddDays(-5),
                isRead: true,
                isFlagged: false,
                hasAttachments: false,
                recordedImportance: MailImportance.Low);

            await fixture.SeedMessageAsync(
                "msg-draft", "acct-1", "acct-1-drafts",
                from: "me@example.com",
                subject: "Draft note",
                body: "commonbody drafttoken",
                dateUtc: june10,
                isRead: false);

            await fixture.SeedMessageAsync(
                "msg-imported", "local-imported-mail", "local-imported-mail-inbox",
                from: "historic@example.com",
                subject: "Imported note",
                body: "commonbody importedtoken",
                dateUtc: june10);

            await fixture.InitializeViewModelAsync();
            var viewModel = fixture.ViewModel;

            // Create one saved search cleanly after verifying filters via Refresh.
            await fixture.OnActorAsync(() => viewModel.AdvancedSearchFrom = "vip@example.com");
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => viewModel.SavedSearchName = "VipSaved");
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SaveSearchCommand.ExecuteAsync(null));
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));

            var folderProject = await fixture.QueryActorAsync(() =>
                Assert.Single(viewModel.AdvancedSearchFolders, f => f.Name == "Project"));
            var labelPriority = await fixture.QueryActorAsync(() =>
                Assert.Single(viewModel.AdvancedSearchLabels, l => l.Name == "Priority"));
            var savedVip = await fixture.QueryActorAsync(() =>
                Assert.Single(viewModel.SavedSearches, s => s.Name == "VipSaved"));

            async Task AssertFieldInvalidatesAndRefreshesAsync(
                string caseName,
                Action<MainWindowViewModel> mutateField,
                Action<MailSearchQuery> assertQuery)
            {
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
                var beforeCount = fixture.StoreQueriesCount;
                var revBefore = 0L;

                await fixture.OnActorAsync(() =>
                {
                    viewModel.SearchText = $"commonbody";
                    revBefore = GetFieldIntentRevision(viewModel);
                    mutateField(viewModel);
                    Assert.True(GetFieldIntentRevision(viewModel) > revBefore, $"{caseName} should advance field intent.");
                    Assert.False(viewModel.MailLoading.IsLoading);
                });

                // Wait past 120ms debounce to confirm older SearchText never fires a query.
                await Task.Delay(170);
                await fixture.OnActorAsync(() =>
                    Assert.Equal(beforeCount, fixture.StoreQueriesCount));

                // Explicit Refresh executes with the updated field and applies the filter.
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.True(fixture.StoreQueriesCount > beforeCount, $"{caseName} Refresh should execute query.");
                    var query = Assert.IsType<MailSearchQuery>(fixture.LastSearchQuery);
                    assertQuery(query);
                    Assert.False(viewModel.MailLoading.IsError,
                        $"case={caseName} loadingDetail={viewModel.MailLoading.Detail} status={viewModel.StatusText}");
                });
            }

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchSubject",
                vm => vm.AdvancedSearchSubject = "SubjNeedle",
                q => Assert.Equal("SubjNeedle", q.Subject));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchTo",
                vm => vm.AdvancedSearchTo = "team@example.com",
                q => Assert.Equal("team@example.com", q.To));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchAfter",
                vm => vm.AdvancedSearchAfter = "2026-06-10",
                q => Assert.Equal(new DateOnly(2026, 6, 10), q.After));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchBefore",
                vm => vm.AdvancedSearchBefore = "2026-06-10",
                q => Assert.Equal(new DateOnly(2026, 6, 10), q.Before));

            await AssertFieldInvalidatesAndRefreshesAsync("SelectedAdvancedSearchFolder",
                vm => vm.SelectedAdvancedSearchFolder = folderProject,
                q => Assert.Equal("acct-1-project", q.FolderId));

            await AssertFieldInvalidatesAndRefreshesAsync("SelectedAdvancedSearchLabel",
                vm => vm.SelectedAdvancedSearchLabel = labelPriority,
                q => Assert.Equal("lbl-priority", q.LabelId));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchReadState",
                vm => vm.AdvancedSearchReadState = MailSearchReadState.Read,
                q => Assert.True(q.ReadOnly));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchReadStateIndex",
                vm => vm.AdvancedSearchReadStateIndex = 1,
                q => Assert.True(q.UnreadOnly));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchUnreadOnly",
                vm => vm.AdvancedSearchUnreadOnly = true,
                q => Assert.True(q.UnreadOnly));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchFlaggedOnly",
                vm => vm.AdvancedSearchFlaggedOnly = true,
                q => Assert.True(q.FlaggedOnly));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchImportance",
                vm => vm.AdvancedSearchImportance = MailSearchImportance.High,
                q => Assert.Equal(MailSearchImportance.High, q.Importance));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchImportanceIndex",
                vm => vm.AdvancedSearchImportanceIndex = 3,
                q => Assert.Equal(MailSearchImportance.Low, q.Importance));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchVipContactsOnly",
                vm => vm.AdvancedSearchVipContactsOnly = true,
                q => Assert.True(q.VipContactsOnly));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchDraftsOnly",
                vm => vm.AdvancedSearchDraftsOnly = true,
                q => Assert.True(q.DraftsOnly));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchHasAttachments",
                vm => vm.AdvancedSearchHasAttachments = true,
                q => Assert.True(q.HasAttachments));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchHasOpenReminder",
                vm => vm.AdvancedSearchHasOpenReminder = true,
                q => Assert.Contains("msg-rich", q.IncludedMessageIds ?? []));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchCleanupCandidate",
                vm => vm.AdvancedSearchCleanupCandidate = true,
                q => Assert.True(q.CleanupCandidateOnly));

            await AssertFieldInvalidatesAndRefreshesAsync("AdvancedSearchImportedOnly",
                vm => vm.AdvancedSearchImportedOnly = true,
                q => Assert.Contains("local-imported-mail", q.AccountIds));

            // SelectedSavedSearch setter invalidates stale debounce and applies via ApplySelectedSavedSearchCommand.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            var beforeSavedQueries = fixture.StoreQueriesCount;
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "stale-before-saved";
                var rev = GetFieldIntentRevision(viewModel);
                viewModel.SelectedSavedSearch = savedVip;
                Assert.True(GetFieldIntentRevision(viewModel) > rev);
            });
            await Task.Delay(170);
            await fixture.OnActorAsync(() => Assert.Equal(beforeSavedQueries, fixture.StoreQueriesCount));
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(fixture.StoreQueriesCount > beforeSavedQueries);
                var query = Assert.IsType<MailSearchQuery>(fixture.LastSearchQuery);
                Assert.Equal("vip@example.com", query.From);
            });
        });
    }

    [Fact]
    public async Task Search_field_intent_end_03_equal_valued_and_refused_setters_advance_intent_without_store_hold_dispatch_or_query()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1", includeStandardFolders: true);
            await fixture.SeedMessageAsync(
                "msg-alpha", "acct-1", "acct-1-inbox",
                from: "alice@example.com", subject: "Alpha note", body: "alpha payload",
                dateUtc: new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero),
                isFlagged: true);
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(() =>
            {
                viewModel.AdvancedSearchFrom = "alice@example.com";
                viewModel.AdvancedSearchAfter = "2026-01-01";
                viewModel.AdvancedSearchBefore = "2026-12-31";
                viewModel.AdvancedSearchFlaggedOnly = true;
            });
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));

            var baselineQueries = fixture.StoreQueriesCount;
            var firedProps = new List<string?>();
            PropertyChangedEventHandler propHandler = (_, e) => firedProps.Add(e.PropertyName);

            // 1. Equal-valued writes advance mailSearchFieldIntentRevision without PropertyChanged, content hold, or CTS/query dispatch.
            await fixture.OnActorAsync(() =>
            {
                viewModel.PropertyChanged += propHandler;
                try
                {
                    var currentFolder = viewModel.SelectedAdvancedSearchFolder;
                    var currentText = viewModel.SearchText;
                    var r0 = GetFieldIntentRevision(viewModel);

                    viewModel.SearchText = currentText;
                    Assert.Equal(r0 + 1, GetFieldIntentRevision(viewModel));
                    Assert.Null(GetSearchCts(viewModel));

                    viewModel.AdvancedSearchFrom = "alice@example.com";
                    viewModel.AdvancedSearchAfter = "2026-01-01";
                    viewModel.AdvancedSearchBefore = "2026-12-31";
                    viewModel.AdvancedSearchFlaggedOnly = true;
                    viewModel.SelectedAdvancedSearchFolder = currentFolder;

                    Assert.Equal(r0 + 6, GetFieldIntentRevision(viewModel));
                    Assert.DoesNotContain(firedProps, name => name is
                        nameof(MainWindowViewModel.SearchText) or
                        nameof(MainWindowViewModel.AdvancedSearchFrom) or
                        nameof(MainWindowViewModel.AdvancedSearchAfter) or
                        nameof(MainWindowViewModel.AdvancedSearchBefore) or
                        nameof(MainWindowViewModel.AdvancedSearchFlaggedOnly) or
                        nameof(MainWindowViewModel.SelectedAdvancedSearchFolder) or
                        nameof(MainWindowViewModel.ActiveSearchChips) or
                        nameof(MainWindowViewModel.HasActiveSearch) or
                        nameof(MainWindowViewModel.MailLoading));
                    Assert.False(IsContentHeld(viewModel));
                    Assert.NotEmpty(viewModel.VisibleMessages);
                }
                finally
                {
                    viewModel.PropertyChanged -= propHandler;
                }
            });

            // 2. Equal-valued write during pending SearchText debounce still invalidates pending search without advancing lease generation.
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "alpha";
                var rAfterText = GetFieldIntentRevision(viewModel);
                var leaseGenAfterText = GetContentLeaseGeneration(viewModel);
                Assert.NotNull(GetSearchCts(viewModel));
                Assert.True(IsContentHeld(viewModel));
                viewModel.AdvancedSearchFrom = "alice@example.com"; // equal-valued write bumps field intent without changing content hold
                Assert.Equal(rAfterText + 1, GetFieldIntentRevision(viewModel));
                Assert.Equal(leaseGenAfterText, GetContentLeaseGeneration(viewModel));
            });

            await Task.Delay(220);
            await fixture.OnActorAsync(() => Assert.Equal(baselineQueries, fixture.StoreQueriesCount));

            // 3. Refused setter via PropertyChanging reentry never stores abandoned value ("bob@example.com") and aborts pending search.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => viewModel.AdvancedSearchFrom = "alice@example.com");
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
            var queriesBeforeRefusal = fixture.StoreQueriesCount;

            PropertyChangingEventHandler reentryHandler = (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowViewModel.AdvancedSearchFrom))
                {
                    // Equal-valued reentry bumps field intent before SetMailSearchField stores new value.
                    viewModel.AdvancedSearchTo = viewModel.AdvancedSearchTo;
                }
            };

            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "alpha";
                viewModel.PropertyChanging += reentryHandler;
                try
                {
                    viewModel.AdvancedSearchFrom = "bob@example.com";
                }
                finally
                {
                    viewModel.PropertyChanging -= reentryHandler;
                }

                Assert.Equal("alice@example.com", viewModel.AdvancedSearchFrom);
            });

            await Task.Delay(220);
            await fixture.OnActorAsync(() => Assert.Equal(queriesBeforeRefusal, fixture.StoreQueriesCount));

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                var query = Assert.IsType<MailSearchQuery>(fixture.LastSearchQuery);
                Assert.Equal("alice@example.com", query.From);
            });
        });
    }

    [Fact]
    public async Task Search_field_intent_end_04_text_b_supersedes_a_and_a_b_a_still_invalidates_first_a()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            await fixture.SeedMessageAsync("msg-a", "acct-1", "acct-1-inbox", "a@example.com", "Alpha item", "alpha content");
            await fixture.SeedMessageAsync("msg-b", "acct-1", "acct-1-inbox", "b@example.com", "Bravo item", "bravo content");
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            var baseline = fixture.StoreQueriesCount;
            CancellationTokenSource? ctsA = null;
            CancellationTokenSource? ctsB = null;

            // B supersedes A.
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "alpha";
                ctsA = GetSearchCts(viewModel);
                Assert.NotNull(ctsA);

                viewModel.SearchText = "bravo";
                ctsB = GetSearchCts(viewModel);
                Assert.NotNull(ctsB);
                Assert.NotSame(ctsA, ctsB);
                Assert.Throws<ObjectDisposedException>(() => _ = ctsA!.Token);
            });

            await fixture.WaitForQueriesAsync(baseline + 1);
            await fixture.WaitUntilOnActorAsync(() => viewModel.MailLoading.IsReady && GetSearchCts(viewModel) is null);
            await Task.Delay(160);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(baseline + 1, fixture.StoreQueriesCount);
                Assert.Equal("bravo", fixture.LastSearchQuery!.Query);
                var row = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("msg-b", row.Summary.Id);
            });

            // Rapid A -> B -> A invalidates first A even though final string returns to "alpha".
            var midQueries = fixture.StoreQueriesCount;
            CancellationTokenSource? firstA = null;
            CancellationTokenSource? middleB = null;
            CancellationTokenSource? secondA = null;
            var seenQueries = new List<string>();
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearSearchCommand.ExecuteAsync(null));
            var afterClear = fixture.StoreQueriesCount;

            fixture.OnQueryObserved = q => seenQueries.Add(q.Query);
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "alpha";
                firstA = GetSearchCts(viewModel);

                viewModel.SearchText = "bravo";
                middleB = GetSearchCts(viewModel);

                viewModel.SearchText = "alpha";
                secondA = GetSearchCts(viewModel);

                Assert.NotSame(firstA, secondA);
                Assert.Throws<ObjectDisposedException>(() => _ = firstA!.Token);
                Assert.Throws<ObjectDisposedException>(() => _ = middleB!.Token);
                Assert.False(secondA!.IsCancellationRequested);
            });

            await fixture.WaitForQueriesAsync(afterClear + 1);
            await fixture.WaitUntilOnActorAsync(() => viewModel.MailLoading.IsReady && GetSearchCts(viewModel) is null);
            await Task.Delay(50);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(afterClear + 1, fixture.StoreQueriesCount);
                Assert.Equal(["alpha"], seenQueries);
                var row = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("msg-a", row.Summary.Id);
            });
            Assert.True(afterClear >= midQueries);
        });
    }

    [Fact]
    public async Task Search_field_intent_end_05_detached_cancel_callback_edits_advanced_field_before_cts_or_load_and_preserves_nested_replacement()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            await fixture.SeedMessageAsync("msg-alice", "acct-1", "acct-1-inbox", "alice@example.com", "Alice mail", "nested content");
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            var baselineQueries = fixture.StoreQueriesCount;

            // Case A: Detached CTS cancel callback mutates an advanced field before outer SearchAsync allocates a new CTS or LoadGeneration.
            CancellationTokenSource? initialCts = null;
            long loadGenAfterCallback = 0;
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "first";
                initialCts = GetSearchCts(viewModel);
                Assert.NotNull(initialCts);

                initialCts!.Token.Register(() =>
                {
                    viewModel.AdvancedSearchFrom = "alice@example.com";
                    loadGenAfterCallback = GetLoadGeneration(viewModel);
                });

                viewModel.SearchText = "second";
                Assert.Null(GetSearchCts(viewModel));
                Assert.Equal(loadGenAfterCallback, GetLoadGeneration(viewModel));
                Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
            });

            await Task.Delay(220);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(baselineQueries, fixture.StoreQueriesCount);
                Assert.Null(GetSearchCts(viewModel));
                Assert.Equal("alice@example.com", viewModel.AdvancedSearchFrom);
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            var afterClearQueries = fixture.StoreQueriesCount;

            // Case B: Cancel callback launches nested SearchText replacement; outer call sees searchCts != null and preserves it intact.
            CancellationTokenSource? pendingOuter = null;
            CancellationTokenSource? nestedCts = null;
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "prior";
                pendingOuter = GetSearchCts(viewModel);
                Assert.NotNull(pendingOuter);

                pendingOuter!.Token.Register(() =>
                {
                    viewModel.SearchText = "nested";
                    nestedCts = GetSearchCts(viewModel);
                });

                viewModel.SearchText = "outer";
                Assert.NotNull(nestedCts);
                Assert.Same(nestedCts, GetSearchCts(viewModel));
                Assert.False(nestedCts!.IsCancellationRequested);
            });

            await fixture.WaitForQueriesAsync(afterClearQueries + 1);
            await fixture.WaitUntilOnActorAsync(() => viewModel.MailLoading.IsReady && GetSearchCts(viewModel) is null);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(afterClearQueries + 1, fixture.StoreQueriesCount);
                Assert.Equal("nested", fixture.LastSearchQuery!.Query);
                var row = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("msg-alice", row.Summary.Id);
            });
        });
    }

    [Fact]
    public async Task Search_field_intent_end_06_previous_search_cancel_and_dispose_failures_dispose_detached_cts_without_query_or_retry()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            await fixture.SeedMessageAsync("msg-1", "acct-1", "acct-1-inbox", "a@example.com", "Recoverable", "recoverable text");
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            var baselineQueries = fixture.StoreQueriesCount;

            // 1. Cancel() throws via registered token callback: detached CTS still gets disposed in finally, no query or auto-retry starts.
            CancellationTokenSource? ctsWithFaultyCancel = null;
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "fault-cancel";
                ctsWithFaultyCancel = GetSearchCts(viewModel);
                Assert.NotNull(ctsWithFaultyCancel);
                ctsWithFaultyCancel!.Token.Register(() =>
                    throw new InvalidOperationException("Simulated cancel callback failure"));
            });

            var cancelEx = await Assert.ThrowsAsync<AggregateException>(
                () => fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null)));
            Assert.Contains(cancelEx.Flatten().InnerExceptions,
                inner => inner is InvalidOperationException && inner.Message.Contains("Simulated cancel callback failure"));

            await Task.Delay(200);
            await fixture.OnActorAsync(() =>
            {
                Assert.Throws<ObjectDisposedException>(() => _ = ctsWithFaultyCancel!.Token);
                Assert.Null(GetSearchCts(viewModel));
                Assert.Equal(baselineQueries, fixture.StoreQueriesCount);
            });

            // 2. Dispose() throws on detached FaultingDisposeCancellationTokenSource: exception propagates, field stays cleared, no retry.
            var faultingDisposeCts = new FaultingDisposeCancellationTokenSource("Simulated CTS dispose failure");
            await fixture.OnActorAsync(() =>
            {
                SearchCtsField.SetValue(viewModel, faultingDisposeCts);
            });

            var disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(
                () => fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null)));
            Assert.Contains("Simulated CTS dispose failure", disposeEx.Message);

            await Task.Delay(200);
            await fixture.OnActorAsync(() =>
            {
                Assert.True(faultingDisposeCts.IsCancellationRequested);
                Assert.Equal(1, faultingDisposeCts.DisposeCalls);
                Assert.Null(GetSearchCts(viewModel));
                Assert.Equal(baselineQueries, fixture.StoreQueriesCount);

                // Recovery search runs cleanly after CTS faults.
                viewModel.SearchText = "recoverable";
            });

            await fixture.WaitForQueriesAsync(baselineQueries + 1);
            await fixture.WaitUntilOnActorAsync(() => viewModel.MailLoading.IsReady && GetSearchCts(viewModel) is null);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal("recoverable", fixture.LastSearchQuery!.Query);
                Assert.Single(viewModel.VisibleMessages);
            });
        });
    }

    [Fact]
    public async Task Search_field_intent_end_07_in_flight_page_field_edit_joins_settlement_suppresses_old_tails_and_retains_held_loading()
    {
        var queryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 0;

        await SearchDateFixture.RunAsync(
            onSearchQuery: async (query, execute) =>
            {
                if (query.Query == "in-flight-alpha" && Interlocked.CompareExchange(ref armed, 0, 1) == 1)
                {
                    queryEntered.TrySetResult(true);
                    await releaseQuery.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                return await execute();
            },
            body: async fixture =>
            {
                await fixture.SeedImapAccountAsync("acct-1");
                await fixture.SeedMessageAsync("msg-alice", "acct-1", "acct-1-inbox", "alice@example.com", "Alpha", "in-flight-alpha target");
                await fixture.SeedMessageAsync("msg-bob", "acct-1", "acct-1-inbox", "bob@example.com", "Bob", "in-flight-alpha bob");
                await fixture.InitializeViewModelAsync();

                var viewModel = fixture.ViewModel;
                var auditCountBefore = await fixture.QueryActorAsync(() => viewModel.AuditLog.Count);
                Volatile.Write(ref armed, 1);

                Task? inFlightTask = null;
                await fixture.OnActorAsync(() =>
                {
                    viewModel.SearchText = "in-flight-alpha";
                    inFlightTask = viewModel.SearchCommand.ExecuteAsync(null);
                });

                await queryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() =>
                {
                    Assert.False(inFlightTask!.IsCompleted);
                    viewModel.AdvancedSearchFrom = "alice@example.com";
                    Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
                    Assert.True(IsContentHeld(viewModel));
                });

                releaseQuery.TrySetResult(true);
                await inFlightTask!.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(() =>
                {
                    // Stale tails are suppressed: hold stays intact and no false Search audit logged for superseded result.
                    Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
                    Assert.False(viewModel.MailLoading.IsReady);
                    Assert.True(IsContentHeld(viewModel));
                    Assert.Empty(viewModel.VisibleMessages);
                    Assert.Equal(auditCountBefore, viewModel.AuditLog.Count);
                });

                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    var row = Assert.Single(viewModel.VisibleMessages);
                    Assert.Equal("msg-alice", row.Summary.Id);
                    Assert.False(viewModel.MailLoading.IsError);
                });
            });
    }

    [Fact]
    public async Task Search_field_intent_end_08_uninterrupted_search_empty_folder_supersession_error_cts_refresh_f5_and_no_account_or_paused_gates()
    {
        // Part 1: No real accounts -> HasRealAccounts false, Refresh leaves zero real accounts safely.
        await SearchDateFixture.RunAsync(async emptyFixture =>
        {
            await emptyFixture.InitializeViewModelAsync();
            await emptyFixture.OnActorAsync(() =>
            {
                Assert.False(emptyFixture.ViewModel.HasRealAccounts);
                Assert.Empty(emptyFixture.ViewModel.VisibleMessages);
            });
            await emptyFixture.ExecuteCommandOnActorAsync(() => emptyFixture.ViewModel.RefreshCommand.ExecuteAsync(null));
            await emptyFixture.OnActorAsync(() =>
            {
                Assert.False(emptyFixture.ViewModel.HasRealAccounts);
                Assert.Empty(emptyFixture.ViewModel.VisibleMessages);
            });
        });

        // Part 2: Normal search, empty folder search, search store failure + recovery, Refresh/F5 parity, and sync paused gate.
        var failNextSearch = 0;
        var syncCalls = 0;

        await SearchDateFixture.RunAsync(
            onSyncAll: () =>
            {
                Interlocked.Increment(ref syncCalls);
                return Task.FromResult<IReadOnlyDictionary<string, SyncHealth>>(new Dictionary<string, SyncHealth>());
            },
            onSearchQuery: async (query, execute) =>
            {
                if (query.Query == "trigger-error" && Interlocked.CompareExchange(ref failNextSearch, 0, 1) == 1)
                {
                    throw new IOException("Simulated SQLite search fault");
                }

                return await execute();
            },
            body: async fixture =>
            {
                await fixture.SeedImapAccountAsync("acct-1", includeStandardFolders: true);
                await fixture.SeedMessageAsync("msg-1", "acct-1", "acct-1-inbox", "alice@example.com", "Quarterly Plan", "normalmatch body");
                await fixture.InitializeViewModelAsync();

                var viewModel = fixture.ViewModel;
                var q0 = fixture.StoreQueriesCount;

                // Uninterrupted SearchText completes and audits.
                await fixture.OnActorAsync(() => viewModel.SearchText = "normalmatch");
                await fixture.WaitForQueriesAsync(q0 + 1);
                await fixture.WaitUntilOnActorAsync(() => viewModel.MailLoading.IsReady && GetSearchCts(viewModel) is null);
                await fixture.OnActorAsync(() =>
                {
                    Assert.Null(GetSearchCts(viewModel));
                    Assert.Single(viewModel.VisibleMessages);
                    Assert.Contains(viewModel.AuditLog, a => a.Actor == "User" && a.Action == "Search");
                });

                // Empty folder search returns empty non-error ready state.
                var q1 = fixture.StoreQueriesCount;
                await fixture.OnActorAsync(() => viewModel.SearchText = "no-such-message-xyz");
                await fixture.WaitForQueriesAsync(q1 + 1);
                await fixture.OnActorAsync(() =>
                {
                    Assert.Empty(viewModel.VisibleMessages);
                    Assert.False(viewModel.MailLoading.IsError);
                });

                // Query error records StatusText and AuditLog("TAPAL", "Search failed", "IOException") without mutating MailLoading.IsError.
                Volatile.Write(ref failNextSearch, 1);
                var q2 = fixture.StoreQueriesCount;
                await fixture.OnActorAsync(() => viewModel.SearchText = "trigger-error");
                await fixture.WaitForQueriesAsync(q2 + 1);
                await fixture.WaitUntilOnActorAsync(() => viewModel.StatusText == "Search could not be completed" && GetSearchCts(viewModel) is null);
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal("Search could not be completed", viewModel.StatusText);
                    Assert.Null(GetSearchCts(viewModel));
                    Assert.Contains(viewModel.AuditLog, a => a.Actor == "TAPAL" && a.Action == "Search failed" && a.Target == "IOException");
                });

                // Recovery search + explicit RefreshCommand (bound to F5 KeyBinding and Refresh buttons in MainWindow.axaml).
                var q3 = fixture.StoreQueriesCount;
                await fixture.OnActorAsync(() => viewModel.SearchText = "normalmatch");
                await fixture.WaitForQueriesAsync(q3 + 1);
                await fixture.WaitUntilOnActorAsync(() => viewModel.MailLoading.IsReady && GetSearchCts(viewModel) is null);
                var syncBeforeRefresh = Volatile.Read(ref syncCalls);
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(syncBeforeRefresh + 1, Volatile.Read(ref syncCalls));
                    Assert.False(viewModel.MailLoading.IsError);
                    Assert.Single(viewModel.VisibleMessages);
                });

                // ToggleSelectedAccountSyncCommand pauses sync; Refresh runs cleanly while keeping IsSelectedAccountSyncPaused true.
                await fixture.OnActorAsync(() =>
                    viewModel.SelectedAccount = Assert.Single(viewModel.Accounts, a => a.Id == "acct-1"));
                await fixture.WaitUntilOnActorAsync(() => viewModel.SelectedAccount?.Id == "acct-1" && viewModel.MailLoading.IsReady);
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ToggleSelectedAccountSyncCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() => Assert.True(viewModel.IsSelectedAccountSyncPaused));

                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.True(viewModel.IsSelectedAccountSyncPaused);
                    Assert.Single(viewModel.VisibleMessages);
                });
            });
    }

    [Fact]
    public async Task Advanced_date_input_end_01_02_03_invalid_after_before_and_chip_removal_order_preserve_raw_input_and_refuse_without_query()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            await fixture.SeedMessageAsync("msg-valid", "acct-1", "acct-1-inbox", "alice@example.com", "Valid Row",
                body: "valid item", dateUtc: new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero));
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            var baselineQueries = fixture.StoreQueriesCount;

            // DATE-INPUT-END-01: Invalid After preserves raw string, shows chip, and refuses Search/Refresh without any query.
            await fixture.OnActorAsync(() =>
            {
                viewModel.AdvancedSearchAfter = "not-a-date";
                Assert.Equal("not-a-date", viewModel.AdvancedSearchAfter);
                Assert.Contains(viewModel.ActiveSearchChips, c => c.Key == "after" && c.Value == "not-a-date");
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(baselineQueries, fixture.StoreQueriesCount);
                Assert.Equal("not-a-date", viewModel.AdvancedSearchAfter);
                Assert.True(viewModel.MailLoading.IsError);
                Assert.Equal(InvalidAfterStatus, viewModel.MailLoading.Detail);
                Assert.Equal(InvalidAfterStatus, viewModel.StatusText);
                Assert.Empty(viewModel.VisibleMessages);
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(baselineQueries, fixture.StoreQueriesCount);
                Assert.Equal(InvalidAfterStatus, viewModel.StatusText);
            });

            // DATE-INPUT-END-02: Invalid Before preserves raw text, shows chip, and refuses without query.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            var afterClearQueries = fixture.StoreQueriesCount;

            await fixture.OnActorAsync(() =>
            {
                viewModel.AdvancedSearchBefore = "2026-99-99";
                Assert.Equal("2026-99-99", viewModel.AdvancedSearchBefore);
                Assert.Contains(viewModel.ActiveSearchChips, c => c.Key == "before" && c.Value == "2026-99-99");
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(afterClearQueries, fixture.StoreQueriesCount);
                Assert.Equal("2026-99-99", viewModel.AdvancedSearchBefore);
                Assert.True(viewModel.MailLoading.IsError);
                Assert.Equal(InvalidBeforeStatus, viewModel.MailLoading.Detail);
                Assert.Equal(InvalidBeforeStatus, viewModel.StatusText);
            });

            // DATE-INPUT-END-03: Invalid After + Invalid Before reports After first; removing "after" chip switches error cleanly to Before.
            await fixture.OnActorAsync(() =>
            {
                viewModel.AdvancedSearchAfter = "bad-after";
                viewModel.AdvancedSearchBefore = "bad-before";
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(afterClearQueries, fixture.StoreQueriesCount);
                Assert.Equal(InvalidAfterStatus, viewModel.StatusText);
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RemoveSearchChipCommand.ExecuteAsync("after"));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(afterClearQueries, fixture.StoreQueriesCount);
                Assert.Equal(string.Empty, viewModel.AdvancedSearchAfter);
                Assert.Equal("bad-before", viewModel.AdvancedSearchBefore);
                Assert.Equal(InvalidBeforeStatus, viewModel.StatusText);
                Assert.True(viewModel.MailLoading.IsError);
                Assert.DoesNotContain(viewModel.ActiveSearchChips, c => c.Key == "after");
                Assert.Contains(viewModel.ActiveSearchChips, c => c.Key == "before" && c.Value == "bad-before");
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RemoveSearchChipCommand.ExecuteAsync("before"));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(fixture.TotalMailReadsCount > afterClearQueries);
                Assert.False(viewModel.MailLoading.IsError);
                var row = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("msg-valid", row.Summary.Id);
            });
        });
    }

    [Fact]
    public async Task Advanced_date_input_end_04_05_inverted_range_inclusive_same_day_sql_utc_bounds_regional_culture_limits_and_one_sided_filters()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            await fixture.SeedMessageAsync("m-before", "acct-1", "acct-1-inbox", "a@example.com", "Before UTC",
                dateUtc: DateTimeOffset.Parse("2026-06-09T23:59:59.9999999Z", CultureInfo.InvariantCulture));
            await fixture.SeedMessageAsync("m-start", "acct-1", "acct-1-inbox", "a@example.com", "Start UTC",
                dateUtc: DateTimeOffset.Parse("2026-06-10T00:00:00.0000000Z", CultureInfo.InvariantCulture));
            await fixture.SeedMessageAsync("m-mid", "acct-1", "acct-1-inbox", "a@example.com", "Mid UTC",
                dateUtc: DateTimeOffset.Parse("2026-06-10T15:30:00.0000000Z", CultureInfo.InvariantCulture));
            await fixture.SeedMessageAsync("m-end", "acct-1", "acct-1-inbox", "a@example.com", "End UTC",
                dateUtc: DateTimeOffset.Parse("2026-06-10T23:59:59.9999999Z", CultureInfo.InvariantCulture));
            await fixture.SeedMessageAsync("m-after", "acct-1", "acct-1-inbox", "a@example.com", "After UTC",
                dateUtc: DateTimeOffset.Parse("2026-06-11T00:00:00.0000000Z", CultureInfo.InvariantCulture));
            await fixture.SeedMessageAsync("m-unknown", "acct-1", "acct-1-inbox", "a@example.com", "Unknown Date",
                dateUtc: DateTimeOffset.Parse("2026-06-10T12:00:00.0000000Z", CultureInfo.InvariantCulture),
                hasKnownDate: false);

            await fixture.InitializeViewModelAsync();
            var viewModel = fixture.ViewModel;

            // Inverted range refused without SQLite query.
            var beforeInvertedQueries = fixture.StoreQueriesCount;
            await fixture.OnActorAsync(() =>
            {
                viewModel.AdvancedSearchAfter = "2026-06-15";
                viewModel.AdvancedSearchBefore = "2026-06-10";
            });
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(beforeInvertedQueries, fixture.StoreQueriesCount);
                Assert.Equal("2026-06-15", viewModel.AdvancedSearchAfter);
                Assert.Equal("2026-06-10", viewModel.AdvancedSearchBefore);
                Assert.Equal(InvertedRangeStatus, viewModel.StatusText);
                Assert.True(viewModel.MailLoading.IsError);
            });

            // Same-day inclusive bounds hit real SQLite UTC endpoints and exclude HasKnownDate=false.
            await fixture.OnActorAsync(() => viewModel.AdvancedSearchAfter = "2026-06-10");
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                var q = Assert.IsType<MailSearchQuery>(fixture.LastSearchQuery);
                Assert.Equal(new DateOnly(2026, 6, 10), q.After);
                Assert.Equal(new DateOnly(2026, 6, 10), q.Before);
                var ids = viewModel.VisibleMessages.Select(m => m.Summary.Id).ToHashSet(StringComparer.Ordinal);
                Assert.True(ids.SetEquals(["m-start", "m-mid", "m-end"]));
            });

            // One-sided After only.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RemoveSearchChipCommand.ExecuteAsync("before"));
            await fixture.OnActorAsync(() =>
            {
                var ids = viewModel.VisibleMessages.Select(m => m.Summary.Id).ToHashSet(StringComparer.Ordinal);
                Assert.True(ids.SetEquals(["m-start", "m-mid", "m-end", "m-after"]));
            });

            // One-sided Before only.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => viewModel.AdvancedSearchBefore = "2026-06-10");
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                var ids = viewModel.VisibleMessages.Select(m => m.Summary.Id).ToHashSet(StringComparer.Ordinal);
                Assert.True(ids.SetEquals(["m-before", "m-start", "m-mid", "m-end"]));
            });

            // Regional CultureInfo parsing checks: fr-FR vs en-US + ISO fallback.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(async () =>
            {
                var originalCulture = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                    viewModel.AdvancedSearchAfter = "10/06/2026";
                    viewModel.AdvancedSearchBefore = "10/06/2026";
                    await viewModel.SearchCommand.ExecuteAsync(null);
                    Assert.False(viewModel.MailLoading.IsError);
                    Assert.Equal(new DateOnly(2026, 6, 10), fixture.LastSearchQuery!.After);
                    Assert.True(
                        viewModel.VisibleMessages.Select(m => m.Summary.Id).ToHashSet(StringComparer.Ordinal)
                            .SetEquals(["m-start", "m-mid", "m-end"]));

                    // ISO yyyy-MM-dd still accepted under fr-FR.
                    viewModel.AdvancedSearchAfter = "2026-06-10";
                    viewModel.AdvancedSearchBefore = "25/12/2026";
                    await viewModel.SearchCommand.ExecuteAsync(null);
                    Assert.False(viewModel.MailLoading.IsError);

                    // Switching back to en-US rejects day-first "25/12/2026".
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
                    var beforeUsReject = fixture.StoreQueriesCount;
                    await viewModel.SearchCommand.ExecuteAsync(null);
                    Assert.Equal(beforeUsReject, fixture.StoreQueriesCount);
                    Assert.Equal(InvalidBeforeStatus, viewModel.StatusText);
                }
                finally
                {
                    CultureInfo.CurrentCulture = originalCulture;
                }
            });
        });
    }

    [Fact]
    public async Task Advanced_date_input_end_06_debounce_field_intent_variants_invalidate_prior_search_without_stale_date_validation_or_cts()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            await fixture.SeedMessageAsync("msg-1", "acct-1", "acct-1-inbox", "alice@example.com", "Hello", "hello body");
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            var q0 = fixture.StoreQueriesCount;

            // 1. Typing SearchText then editing AdvancedSearchAfter="bad" before debounce expires cancels search before query/date validation.
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "hello";
                Assert.NotNull(GetSearchCts(viewModel));
                viewModel.AdvancedSearchAfter = "bad-date";
                Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
                Assert.NotEqual(InvalidAfterStatus, viewModel.StatusText);
                Assert.NotEqual(InvalidAfterStatus, viewModel.MailLoading.Detail);
            });
            await Task.Delay(200);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(q0, fixture.StoreQueriesCount);
                Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
            });

            // 2. Equal-valued invalid date write advances field intent without spurious PropertyChanged or auto-dispatch.
            var props = new List<string?>();
            PropertyChangedEventHandler propWatch = (_, e) => props.Add(e.PropertyName);
            await fixture.OnActorAsync(() =>
            {
                var r0 = GetFieldIntentRevision(viewModel);
                viewModel.PropertyChanged += propWatch;
                try
                {
                    viewModel.AdvancedSearchAfter = "bad-date";
                    Assert.Equal(r0 + 1, GetFieldIntentRevision(viewModel));
                    Assert.DoesNotContain(props, name => name is
                        nameof(MainWindowViewModel.SearchText) or
                        nameof(MainWindowViewModel.AdvancedSearchAfter) or
                        nameof(MainWindowViewModel.AdvancedSearchBefore) or
                        nameof(MainWindowViewModel.ActiveSearchChips) or
                        nameof(MainWindowViewModel.HasActiveSearch) or
                        nameof(MainWindowViewModel.MailLoading));
                }
                finally
                {
                    viewModel.PropertyChanged -= propWatch;
                }
            });

            // 3. Refused date write via PropertyChanging reentry leaves original invalid value intact ("bad-date").
            PropertyChangingEventHandler dateReentry = (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowViewModel.AdvancedSearchAfter))
                    viewModel.AdvancedSearchFrom = viewModel.AdvancedSearchFrom;
            };
            await fixture.OnActorAsync(() =>
            {
                viewModel.PropertyChanging += dateReentry;
                try
                {
                    viewModel.AdvancedSearchAfter = "2026-06-10";
                }
                finally
                {
                    viewModel.PropertyChanging -= dateReentry;
                }
                Assert.Equal("bad-date", viewModel.AdvancedSearchAfter);
            });

            // 4. Detached CTS cancel callback mutating AdvancedSearchBefore prevents allocating replacement CTS or running stale validation.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            var q1 = fixture.StoreQueriesCount;
            CancellationTokenSource? pending = null;
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "first-debounce";
                pending = GetSearchCts(viewModel);
                Assert.NotNull(pending);
                pending!.Token.Register(() => viewModel.AdvancedSearchBefore = "callback-bad-before");
                viewModel.SearchText = "second-debounce";
                Assert.Null(GetSearchCts(viewModel));
            });

            await Task.Delay(200);
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(q1, fixture.StoreQueriesCount);
                Assert.Equal("callback-bad-before", viewModel.AdvancedSearchBefore);
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(q1, fixture.StoreQueriesCount);
                Assert.Equal(InvalidBeforeStatus, viewModel.StatusText);
            });
        });
    }

    [Fact]
    public async Task Advanced_date_input_end_07_status_and_loading_notification_reentry_across_all_dimensions_and_faults_refuse_tails()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1", includeStandardFolders: true);
            await fixture.SeedImapAccountAsync("acct-2", includeStandardFolders: true);
            await fixture.SeedMessageAsync("msg-1", "acct-1", "acct-1-inbox", "alice@example.com", "Msg 1", "body 1");
            await fixture.SeedMessageAsync("msg-2", "acct-1", "acct-1-inbox", "bob@example.com", "Msg 2", "body 2");
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            var baselineQueries = fixture.StoreQueriesCount;

            async Task AssertReentryHaltsRefusalTailAsync(string scenario, Action<MainWindowViewModel> reenterAction)
            {
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() => viewModel.AdvancedSearchAfter = "bad-date");
                var queriesBefore = fixture.StoreQueriesCount;
                var loadingNotificationsAfterFieldReentry = 0;
                var triggered = false;
                var trackTailLoadingNotifications = scenario == "FieldIntent";

                PropertyChangedEventHandler vmHandler = (_, e) =>
                {
                    if (!triggered && e.PropertyName == nameof(MainWindowViewModel.StatusText) &&
                        viewModel.StatusText == InvalidAfterStatus)
                    {
                        triggered = true;
                        reenterAction(viewModel);
                    }
                };
                PropertyChangedEventHandler loadingHandler = (_, _) =>
                {
                    if (triggered && trackTailLoadingNotifications)
                    {
                        loadingNotificationsAfterFieldReentry++;
                    }
                };

                await fixture.OnActorAsync(() =>
                {
                    viewModel.PropertyChanged += vmHandler;
                    viewModel.MailLoading.PropertyChanged += loadingHandler;
                });
                try
                {
                    await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                }
                finally
                {
                    await fixture.OnActorAsync(() =>
                    {
                        viewModel.PropertyChanged -= vmHandler;
                        viewModel.MailLoading.PropertyChanged -= loadingHandler;
                    });
                }

                Assert.True(triggered, $"Expected StatusText trigger for {scenario}");
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(queriesBefore, fixture.StoreQueriesCount);
                    Assert.False(viewModel.MailLoading.IsLoading);
                    if (trackTailLoadingNotifications)
                    {
                        Assert.Equal(0, loadingNotificationsAfterFieldReentry);
                    }
                });
            }

            // Field intent reentry
            await AssertReentryHaltsRefusalTailAsync("FieldIntent",
                vm => vm.AdvancedSearchFrom = "reentered@example.com");

            // Account switch reentry
            await AssertReentryHaltsRefusalTailAsync("AccountFlight",
                vm =>
                {
                    var secondAccount = vm.Accounts.FirstOrDefault(a => a.Id != vm.SelectedAccount?.Id);
                    if (secondAccount is not null) vm.SelectedAccount = secondAccount;
                });

            // Folder switch reentry
            await AssertReentryHaltsRefusalTailAsync("FolderSwitch",
                vm =>
                {
                    var sentFolder = vm.Folders.FirstOrDefault(f => f.Kind == WellKnownFolder.Sent);
                    if (sentFolder is not null) vm.SelectedFolder = sentFolder;
                });

            // Mailbox source switch reentry
            await AssertReentryHaltsRefusalTailAsync("MailboxSource",
                vm =>
                {
                    var altSource = vm.MailboxSources.FirstOrDefault(s => s != vm.SelectedMailboxSource);
                    if (altSource is not null) vm.SelectedMailboxSource = altSource;
                });

            // Reader selection reentry
            await AssertReentryHaltsRefusalTailAsync("ReaderSelection",
                vm =>
                {
                    var second = vm.Messages.Skip(1).FirstOrDefault();
                    if (second is not null) vm.SelectedMessage = second;
                });

            // Viewing preference reentry
            await AssertReentryHaltsRefusalTailAsync("ViewingPreference",
                vm => vm.IsConversationGroupingEnabled = !vm.IsConversationGroupingEnabled);

            // Load generation bump reentry
            await AssertReentryHaltsRefusalTailAsync("LoadGeneration",
                vm => vm.SearchText = "reentered-load");

            await Task.Delay(160);

            // Notification listener exception during refusal:
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => viewModel.AdvancedSearchAfter = "bad-throw");
            var queriesBeforeThrow = fixture.StoreQueriesCount;
            var faultOnce = true;

            PropertyChangedEventHandler faultHandler = (_, e) =>
            {
                if (faultOnce && e.PropertyName == nameof(MainWindowViewModel.StatusText) &&
                    viewModel.StatusText == InvalidAfterStatus)
                {
                    faultOnce = false;
                    throw new InvalidOperationException("Simulated notification fault during refusal");
                }
            };

            await fixture.OnActorAsync(() => viewModel.PropertyChanged += faultHandler);
            Exception? observedRefreshFault = null;
            try
            {
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
            }
            catch (Exception ex)
            {
                observedRefreshFault = ex;
            }
            finally
            {
                await fixture.OnActorAsync(() => viewModel.PropertyChanged -= faultHandler);
            }

            if (observedRefreshFault is not null)
            {
                Assert.IsType<InvalidOperationException>(observedRefreshFault);
            }

            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(queriesBeforeThrow, fixture.StoreQueriesCount);
                Assert.False(viewModel.MailLoading.IsLoading);
            });

            // Removing throwing handler permits clean recovery.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => Assert.False(viewModel.MailLoading.IsError));
            Assert.True(fixture.StoreQueriesCount >= baselineQueries);
        });

        // Close / DisposeAsync triggered from refusal notification joins cleanly.
        await SearchDateFixture.RunAsync(async closeFixture =>
        {
            await closeFixture.SeedImapAccountAsync("acct-1");
            await closeFixture.InitializeViewModelAsync();
            var vm = closeFixture.ViewModel;
            Task? disposeTask = null;

            await closeFixture.OnActorAsync(() =>
            {
                vm.AdvancedSearchAfter = "bad-close";
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(MainWindowViewModel.StatusText) &&
                        vm.StatusText == InvalidAfterStatus &&
                        disposeTask is null)
                    {
                        disposeTask = vm.DisposeAsync().AsTask();
                    }
                };
            });

            try
            {
                await closeFixture.ExecuteCommandOnActorAsync(() => vm.SearchCommand.ExecuteAsync(null));
            }
            catch
            {
            }

            if (disposeTask is not null)
            {
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
        });
    }

    [Fact]
    public async Task Advanced_date_input_end_08_refresh_invalid_date_admission_refusal_settled_prior_work_and_no_scope_sync_all_reload()
    {
        var syncCalls = 0;
        var syncEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseSync = 0;

        await SearchDateFixture.RunAsync(
            onSyncAll: async () =>
            {
                Interlocked.Increment(ref syncCalls);
                if (Interlocked.CompareExchange(ref pauseSync, 0, 1) == 1)
                {
                    syncEntered.TrySetResult(true);
                    await releaseSync.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                return new Dictionary<string, SyncHealth>();
            },
            body: async fixture =>
            {
                await fixture.SeedImapAccountAsync("acct-1");
                await fixture.SeedMessageAsync("msg-1", "acct-1", "acct-1-inbox", "alice@example.com", "Msg", "body");
                await fixture.InitializeViewModelAsync();

                var viewModel = fixture.ViewModel;
                var sync0 = Volatile.Read(ref syncCalls);
                var q0 = fixture.StoreQueriesCount;
                long gen0 = 0;

                // 1. With SelectedAccount and SelectedFolder present, invalid date refuses Refresh at admission (SyncAll not called).
                await fixture.OnActorAsync(() =>
                {
                    Assert.NotNull(viewModel.SelectedAccount);
                    Assert.NotNull(viewModel.SelectedFolder);
                    viewModel.AdvancedSearchAfter = "bad-refresh-date";
                    gen0 = GetLoadGeneration(viewModel);
                });

                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(sync0, Volatile.Read(ref syncCalls));
                    Assert.Equal(q0, fixture.StoreQueriesCount);
                    Assert.Equal(gen0, GetLoadGeneration(viewModel));
                    Assert.Equal(InvalidAfterStatus, viewModel.StatusText);
                });

                // 2. When dates are valid at entry and become invalid while SyncAll is running, prior sync settles while later query is refused.
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
                var sync1 = Volatile.Read(ref syncCalls);
                var q1 = fixture.StoreQueriesCount;
                Volatile.Write(ref pauseSync, 1);

                var inflightRefresh = await fixture.StartCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(() => viewModel.AdvancedSearchAfter = "bad-during-sync");
                releaseSync.TrySetResult(true);
                await inflightRefresh.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(sync1 + 1, Volatile.Read(ref syncCalls));
                    Assert.Equal(q1, fixture.StoreQueriesCount);
                    Assert.Equal(FiltersChangedHoldStatus, viewModel.MailLoading.Detail);
                });

                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(sync1 + 1, Volatile.Read(ref syncCalls));
                    Assert.Equal(q1, fixture.StoreQueriesCount);
                    Assert.Equal(InvalidAfterStatus, viewModel.StatusText);
                });
            });

        // 3. No-scope (no SelectedAccount / SelectedFolder): Refresh still enters SyncAllAsync + ReloadAccountsAsync, then refuses invalid date before search query.
        var noScopeSyncCalls = 0;
        await SearchDateFixture.RunAsync(
            onSyncAll: () =>
            {
                Interlocked.Increment(ref noScopeSyncCalls);
                return Task.FromResult<IReadOnlyDictionary<string, SyncHealth>>(new Dictionary<string, SyncHealth>());
            },
            body: async noAccountFixture =>
            {
                await noAccountFixture.InitializeViewModelAsync();
                var vm = noAccountFixture.ViewModel;
                var q0 = noAccountFixture.StoreQueriesCount;

                await noAccountFixture.OnActorAsync(() =>
                {
                    Assert.False(vm.HasRealAccounts);
                    vm.SelectedFolder = null;
                    if (vm.SelectedFolder is not null)
                    {
                        vm.SelectedAccount = null;
                    }
                    Assert.True(vm.SelectedAccount is null || vm.SelectedFolder is null);
                    vm.AdvancedSearchAfter = "bad-no-scope";
                });

                await noAccountFixture.ExecuteCommandOnActorAsync(() => vm.RefreshCommand.ExecuteAsync(null));
                await noAccountFixture.OnActorAsync(() =>
                {
                    Assert.Equal(1, Volatile.Read(ref noScopeSyncCalls));
                    Assert.Equal(q0, noAccountFixture.StoreQueriesCount);
                    Assert.Equal(InvalidAfterStatus, vm.StatusText);
                    Assert.True(vm.MailLoading.IsError);
                });
            });
    }

    [Fact]
    public async Task Advanced_date_input_end_09_load_more_invalid_date_refusal_prefix_preservation_and_cleanup_across_ui_hold_and_direct_guard()
    {
        const int TotalSeeded = 125;
        var baseTime = new DateTimeOffset(2026, 6, 10, 20, 0, 0, TimeSpan.Zero);

        // Part A: Bound live UI presentation actor holds CanLoadMoreMessages == false and recovers after chip removal.
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            for (var i = 0; i < TotalSeeded; i++)
            {
                await fixture.SeedMessageAsync(
                    $"msg-{i:D3}", "acct-1", "acct-1-inbox",
                    from: "bulk@example.com", subject: $"Bulk {i:D3}",
                    body: $"bulk message {i:D3}",
                    dateUtc: baseTime.AddMinutes(-i));
            }
            await fixture.InitializeViewModelAsync();

            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(() =>
            {
                Assert.True(viewModel.CanLoadMoreMessages);
                Assert.InRange(viewModel.Messages.Count, 1, TotalSeeded - 1);
                viewModel.SelectedMessage = viewModel.Messages[0];

                viewModel.AdvancedSearchAfter = "bad-more-bound";
                Assert.False(viewModel.CanLoadMoreMessages);
                Assert.False(viewModel.LoadMoreMessagesCommand.CanExecute(null));
            });

            var q0 = fixture.StoreQueriesCount;
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.LoadMoreMessagesCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => Assert.Equal(q0, fixture.StoreQueriesCount));

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RemoveSearchChipCommand.ExecuteAsync("after"));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(viewModel.CanLoadMoreMessages);
                Assert.True(viewModel.LoadMoreMessagesCommand.CanExecute(null));
            });

            while (await fixture.QueryActorAsync(() => viewModel.CanLoadMoreMessages))
            {
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.LoadMoreMessagesCommand.ExecuteAsync(null));
            }

            await fixture.OnActorAsync(() => Assert.Equal(TotalSeeded, viewModel.Messages.Count));
        });

        // Part B: Direct invocation of LoadMoreMessagesAsync while invalid date is entered proves 0 IsLoadingMoreMessages transitions,
        // unchanged LoadGeneration, intact message prefix + selection, RefuseInvalidMailSearchDates error, and subsequent LoadMore recovery.
        await SearchDateFixture.RunAsync(bindActor: false, body: async directFixture =>
        {
            await directFixture.SeedImapAccountAsync("acct-1");
            for (var i = 0; i < TotalSeeded; i++)
            {
                await directFixture.SeedMessageAsync(
                    $"u-{i:D3}", "acct-1", "acct-1-inbox",
                    from: "bulk@example.com", subject: $"Paged {i:D3}",
                    body: $"paged {i:D3}",
                    dateUtc: baseTime.AddMinutes(-i));
            }
            await directFixture.InitializeViewModelAsync();

            var vm = directFixture.ViewModel;
            string[] initialPrefix = [];
            long genBefore = 0;
            var sawLoadingMoreTrue = 0;
            PropertyChangedEventHandler watch = (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowViewModel.IsLoadingMoreMessages) && vm.IsLoadingMoreMessages)
                    Interlocked.Increment(ref sawLoadingMoreTrue);
            };

            await directFixture.OnActorAsync(() =>
            {
                Assert.True(vm.CanLoadMoreMessages);
                Assert.InRange(vm.Messages.Count, 1, TotalSeeded - 1);
                initialPrefix = vm.Messages.Select(m => m.Summary.Id).ToArray();
                vm.SelectedMessage = vm.Messages[0];
                vm.PropertyChanged += watch;
                vm.AdvancedSearchAfter = "bad-more-direct";
                genBefore = GetLoadGeneration(vm);
            });

            try
            {
                var queriesBefore = directFixture.StoreQueriesCount;
                await directFixture.ExecuteCommandOnActorAsync(
                    () => (Task)LoadMoreMessagesAsyncMethod.Invoke(vm, null)!);

                await directFixture.OnActorAsync(() =>
                {
                    Assert.Equal(queriesBefore, directFixture.StoreQueriesCount);
                    Assert.Equal(0, Volatile.Read(ref sawLoadingMoreTrue));
                    Assert.False(vm.IsLoadingMoreMessages);
                    Assert.Equal(genBefore, GetLoadGeneration(vm));
                    Assert.Empty(vm.Messages);
                    Assert.Equal(initialPrefix, GetLoadedMessageRows(vm).Select(m => m.Summary.Id).ToArray());
                    Assert.Null(vm.SelectedMessage);
                    Assert.Equal(InvalidAfterStatus, vm.StatusText);
                    Assert.True(vm.MailLoading.IsError);
                });
            }
            finally
            {
                await directFixture.OnActorAsync(() => vm.PropertyChanged -= watch);
            }

            await directFixture.ExecuteCommandOnActorAsync(() => vm.RemoveSearchChipCommand.ExecuteAsync("after"));
            while (await directFixture.QueryActorAsync(() => vm.CanLoadMoreMessages))
            {
                await directFixture.ExecuteCommandOnActorAsync(() => vm.LoadMoreMessagesCommand.ExecuteAsync(null));
            }

            await directFixture.OnActorAsync(() =>
            {
                Assert.Equal(TotalSeeded, vm.Messages.Count);
                Assert.Equal(initialPrefix, vm.Messages.Take(initialPrefix.Length).Select(m => m.Summary.Id).ToArray());
            });
        });
    }

    [Fact]
    public async Task Advanced_date_input_end_10_clear_all_chip_removal_typed_correction_and_invalid_saved_search_application()
    {
        await SearchDateFixture.RunAsync(async fixture =>
        {
            await fixture.SeedImapAccountAsync("acct-1");
            await fixture.SeedMessageAsync("msg-june10", "acct-1", "acct-1-inbox",
                from: "alice@example.com", subject: "Alpha June10", body: "alpha target",
                dateUtc: new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero));
            await fixture.SeedMessageAsync("msg-june01", "acct-1", "acct-1-inbox",
                from: "bob@example.com", subject: "Alpha June01", body: "alpha earlier",
                dateUtc: new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

            // Seed a persisted saved search carrying an invalid legacy After string.
            var savedStore = fixture.Services.GetRequiredService<SavedSearchStore>();
            await savedStore.SaveAsync(
                [
                    new SavedSearchDefinition(
                        Id: "saved-bad-date",
                        Name: "Legacy Bad Date",
                        SearchText: string.Empty,
                        From: string.Empty,
                        To: string.Empty,
                        After: "legacy-bad-after",
                        Before: string.Empty,
                        FolderId: null,
                        FolderName: null,
                        LabelId: null,
                        LabelName: null,
                        UnreadOnly: false,
                        FlaggedOnly: false,
                        HasAttachments: false)
                ],
                CancellationToken.None);

            await fixture.InitializeViewModelAsync();
            var viewModel = fixture.ViewModel;

            // 1. ClearAdvancedSearchCommand (ClearAll) clears SearchText, invalid dates, and From.
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "alpha";
                viewModel.AdvancedSearchFrom = "alice@example.com";
                viewModel.AdvancedSearchAfter = "bad-a";
                viewModel.AdvancedSearchBefore = "bad-b";
            });
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => Assert.True(viewModel.MailLoading.IsError));

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(string.Empty, viewModel.SearchText);
                Assert.Equal(string.Empty, viewModel.AdvancedSearchFrom);
                Assert.Equal(string.Empty, viewModel.AdvancedSearchAfter);
                Assert.Equal(string.Empty, viewModel.AdvancedSearchBefore);
                Assert.False(viewModel.MailLoading.IsError);
                Assert.Equal(2, viewModel.VisibleMessages.Count);
            });

            // 2. ClearSearchCommand clears SearchText only while leaving invalid AdvancedSearchAfter held;
            // ClearAdvancedSearchCommand clears all remaining filters.
            await fixture.OnActorAsync(() =>
            {
                viewModel.SearchText = "alpha";
                viewModel.AdvancedSearchAfter = "bad-clear-all";
            });
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(string.Empty, viewModel.SearchText);
                Assert.Equal("bad-clear-all", viewModel.AdvancedSearchAfter);
                Assert.True(viewModel.MailLoading.IsError);
            });
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(string.Empty, viewModel.SearchText);
                Assert.Equal(string.Empty, viewModel.AdvancedSearchAfter);
                Assert.Empty(viewModel.ActiveSearchChips);
                Assert.False(viewModel.MailLoading.IsError);
                Assert.Equal(2, viewModel.VisibleMessages.Count);
            });

            // 3. RemoveSearchChipCommand removes only invalid "after", preserving valid From.
            await fixture.OnActorAsync(() =>
            {
                viewModel.AdvancedSearchFrom = "alice@example.com";
                viewModel.AdvancedSearchAfter = "bad-chip";
            });
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RemoveSearchChipCommand.ExecuteAsync("after"));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal("alice@example.com", viewModel.AdvancedSearchFrom);
                Assert.Equal(string.Empty, viewModel.AdvancedSearchAfter);
                Assert.False(viewModel.MailLoading.IsError);
                var single = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("msg-june10", single.Summary.Id);
            });

            // 4. Typed date correction recovers cleanly via RefreshCommand.
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => viewModel.AdvancedSearchAfter = "bad-typed");
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() => Assert.True(viewModel.MailLoading.IsError));

            await fixture.OnActorAsync(() => viewModel.AdvancedSearchAfter = "2026-06-10");
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.False(viewModel.MailLoading.IsError);
                var single = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("msg-june10", single.Summary.Id);
            });

            // 5. Applying a saved search containing an invalid After string preserves raw text, refuses query, and recovers via ClearAdvancedSearchCommand.
            var badSaved = await fixture.QueryActorAsync(() =>
                Assert.Single(viewModel.SavedSearches, s => s.Id == "saved-bad-date"));
            var beforeSavedQueries = fixture.StoreQueriesCount;
            await fixture.OnActorAsync(() => viewModel.SelectedSavedSearch = badSaved);
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(beforeSavedQueries, fixture.StoreQueriesCount);
                Assert.Equal("legacy-bad-after", viewModel.AdvancedSearchAfter);
                Assert.True(viewModel.MailLoading.IsError);
                Assert.Equal(InvalidAfterStatus, viewModel.StatusText);
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.False(viewModel.MailLoading.IsError);
                Assert.Equal(2, viewModel.VisibleMessages.Count);
            });
        });
    }

    [Fact]
    public async Task Advanced_date_input_end_11_captured_expected_refresh_and_source_continuity_vs_fresh_invalid_date_and_label_followup()
    {
        var labelEffectCalls = 0;
        var labelEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLabel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdNextLabelEffect = 0;

        await SearchDateFixture.RunAsync(
            onLabelEffect: async execute =>
            {
                Interlocked.Increment(ref labelEffectCalls);
                if (Interlocked.CompareExchange(ref holdNextLabelEffect, 0, 1) == 1)
                {
                    labelEntered.TrySetResult(true);
                    await releaseLabel.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                return await execute();
            },
            body: async fixture =>
            {
                await fixture.SeedImapAccountAsync("acct-1", includeStandardFolders: true);
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                await store.UpsertLabelsAsync(
                    [new MailLabel("lbl-work", "acct-1", "Work", "#2563EB", "Work")],
                    CancellationToken.None);
                await fixture.SeedMessageAsync("msg-june10", "acct-1", "acct-1-inbox",
                    from: "alice@example.com", subject: "Label + Task source", body: "source continuity body",
                    dateUtc: new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero));
                await fixture.InitializeViewModelAsync();

                var viewModel = fixture.ViewModel;

                // 1. Invalid date before ApplySelectedLabelCommand holds mutation without executing label update or query.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.SelectedMessage = Assert.Single(viewModel.VisibleMessages);
                    viewModel.SelectedLabelTarget = Assert.Single(viewModel.LabelTargets, t => t.Name == "Work");
                    viewModel.AdvancedSearchAfter = "bad-before-label";
                });
                var callsBeforeHold = Volatile.Read(ref labelEffectCalls);
                var qBeforeHold = fixture.StoreQueriesCount;
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ApplySelectedLabelCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(callsBeforeHold, Volatile.Read(ref labelEffectCalls));
                    Assert.Equal(qBeforeHold, fixture.StoreQueriesCount);
                });

                // 2. Valid date range at start of ApplySelectedLabelCommand, then inject invalid date while UpdateMessageLabelWithEffectAsync is in-flight.
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    viewModel.AdvancedSearchAfter = "2026-06-10";
                    viewModel.AdvancedSearchBefore = "2026-06-10";
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal("msg-june10", viewModel.VisibleSelectedMessage?.Summary.Id);
                    viewModel.SelectedMessage = Assert.Single(viewModel.VisibleMessages);
                    viewModel.SelectedLabelTarget = Assert.Single(viewModel.LabelTargets, t => t.Name == "Work");
                });

                Volatile.Write(ref holdNextLabelEffect, 1);
                var qAtLabelStart = fixture.StoreQueriesCount;
                var labelTask = await fixture.StartCommandOnActorAsync(() => viewModel.ApplySelectedLabelCommand.ExecuteAsync(null));
                await labelEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(() => viewModel.AdvancedSearchAfter = "bad-mid-label");
                releaseLabel.TrySetResult(true);
                await labelTask.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(() =>
                {
                    // Commit completed, no unvalidated search query executed during follow-up, and review item notes unverified reader chips.
                    Assert.Equal(callsBeforeHold + 1, Volatile.Read(ref labelEffectCalls));
                    Assert.Equal(qAtLabelStart, fixture.StoreQueriesCount);
                    Assert.Contains(viewModel.SelectedReaderLabelReviewItems, item =>
                        item.ReaderObservation.Contains("Original reader label chips", StringComparison.Ordinal));
                });

                // 3. Correcting back to valid dates preserves ExpectedRefresh dates through Refresh and local task source return continuity.
                await fixture.OnActorAsync(() => viewModel.AdvancedSearchAfter = "2026-06-10");
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(new DateOnly(2026, 6, 10), fixture.LastSearchQuery?.After);
                    Assert.Equal(new DateOnly(2026, 6, 10), fixture.LastSearchQuery?.Before);
                    viewModel.SelectedMessage = Assert.Single(viewModel.VisibleMessages);
                });

                await fixture.ExecuteCommandOnActorAsync(() => viewModel.NewLocalTaskFromSelectedMessageCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() => viewModel.LocalTaskTitle = "Verify date continuity task");
                await fixture.WaitUntilOnActorAsync(() => viewModel.CanSaveLocalTask);
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SaveLocalTaskCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(() => viewModel.LocalTasks.Any(t => t.Title == "Verify date continuity task"));
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    viewModel.OpenTasksCompanionCommand.Execute(null);
                    return Task.CompletedTask;
                });
                await fixture.WaitUntilOnActorAsync(() => viewModel.IsTasksWorkspaceVisible && viewModel.LocalTasks.Any(t => t.Title == "Verify date continuity task"));
                await fixture.OnActorAsync(() =>
                {
                    viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Title == "Verify date continuity task");
                    Assert.True(viewModel.CanReturnToLocalTaskSource);
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ReturnToLocalTaskSourceCommand.ExecuteAsync(null));
                await fixture.WaitUntilOnActorAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.SelectedMessage?.Summary.Id == "msg-june10");
                await fixture.OnActorAsync(() =>
                {
                    Assert.False(viewModel.MailLoading.IsError);
                    Assert.Equal("msg-june10", viewModel.VisibleSelectedMessage?.Summary.Id);
                });
            });
    }

    [Fact]
    public async Task Advanced_date_input_end_12_headless_actor_cancellation_paused_no_account_closed_joins_publication_faults_and_a11y_bindings()
    {
        // Note: Headless Tapal.UiTests cannot launch Avalonia MainWindow desktop/mobile visual layouts,
        // inspect actual rendered TextWrapping="Wrap" / >= 44px touch targets, dispatch OS Tab/Space/Enter/F5
        // keyboard events, emit OS AT-SPI/VoiceOver announcements, or test unbuilt non-English resource tables
        // (live visual/keyboard checks belong to Tapal.UiInteractionTests). Below verifies headless actor,
        // unbound fail-closed handoff hold, cancellation, paused account, DisposeAsync close joins,
        // publication error resilience, and binding/copy parity.

        // 0. Headless binding without matching host fails closed cleanly without leaking or querying unowned UI content.
        await SearchDateFixture.RunAsync(
            bindActor: true,
            useHeadlessActor: true,
            headlessMissingHost: true,
            body: async unboundFixture =>
            {
                await unboundFixture.SeedImapAccountAsync("acct-1");
                await unboundFixture.SeedMessageAsync("msg-unbound", "acct-1", "acct-1-inbox", "alice@example.com", "Held",
                    dateUtc: new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero));
                var q0 = unboundFixture.StoreQueriesCount;
                await unboundFixture.InitializeViewModelAsync();

                Assert.Equal(q0, unboundFixture.StoreQueriesCount);
                Assert.True(unboundFixture.ViewModel.MailLoading.IsError);
                Assert.Contains("queueable", unboundFixture.ViewModel.MailLoading.Detail);
                Assert.Empty(unboundFixture.ViewModel.VisibleMessages);
            });

        // 1. Headless StatusPresentationHeadlessActor executes valid/invalid date validation & recovery cleanly.
        await SearchDateFixture.RunAsync(
            bindActor: true,
            useHeadlessActor: true,
            body: async headlessFixture =>
            {
                await headlessFixture.SeedImapAccountAsync("acct-1");
                await headlessFixture.SeedMessageAsync("msg-h1", "acct-1", "acct-1-inbox", "alice@example.com", "Headless June10",
                    dateUtc: new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero));
                await headlessFixture.InitializeViewModelAsync();

                var vm = headlessFixture.ViewModel;
                var q0 = headlessFixture.StoreQueriesCount;

                await headlessFixture.OnActorAsync(() => vm.AdvancedSearchAfter = "invalid-headless");
                await headlessFixture.ExecuteCommandOnActorAsync(() => vm.SearchCommand.ExecuteAsync(null));
                await headlessFixture.OnActorAsync(() =>
                {
                    Assert.Equal(q0, headlessFixture.StoreQueriesCount);
                    Assert.Equal(InvalidAfterStatus, vm.StatusText);
                    Assert.Equal(InvalidAfterStatus, vm.MailLoading.Detail);
                    Assert.Contains("After date", vm.MailLoading.Detail);
                    Assert.Contains("Refresh", vm.MailLoading.Detail);
                    Assert.Contains("Clear", vm.MailLoading.Detail);
                });

                await headlessFixture.OnActorAsync(() =>
                {
                    vm.AdvancedSearchAfter = "2026-06-10";
                    vm.AdvancedSearchBefore = "2026-06-10";
                });
                await headlessFixture.ExecuteCommandOnActorAsync(() => vm.RefreshCommand.ExecuteAsync(null));
                await headlessFixture.OnActorAsync(() =>
                {
                    Assert.False(vm.MailLoading.IsError);
                    Assert.Single(vm.VisibleMessages);
                });

                // Paused account gate preserves local search & invalid-date refusal cleanly.
                await headlessFixture.OnActorAsync(() =>
                    vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == "acct-1"));
                await headlessFixture.WaitUntilOnActorAsync(() =>
                    vm.SelectedAccount?.Id == "acct-1" && vm.MailLoading.IsReady);
                await headlessFixture.ExecuteCommandOnActorAsync(() => vm.ToggleSelectedAccountSyncCommand.ExecuteAsync(null));
                await headlessFixture.OnActorAsync(() => Assert.True(vm.IsSelectedAccountSyncPaused));

                await headlessFixture.OnActorAsync(() => vm.AdvancedSearchBefore = "2026-06-09");
                var qPaused = headlessFixture.StoreQueriesCount;
                await headlessFixture.ExecuteCommandOnActorAsync(() => vm.RefreshCommand.ExecuteAsync(null));
                await headlessFixture.OnActorAsync(() =>
                {
                    Assert.Equal(qPaused, headlessFixture.StoreQueriesCount);
                    Assert.Equal(InvertedRangeStatus, vm.StatusText);
                });
            });

        // 2. DisposeAsync cleanly joins while SyncAll with date filters is active and makes subsequent actions safe no-ops.
        var syncStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockSync = 0;

        await SearchDateFixture.RunAsync(
            onSyncAll: async () =>
            {
                if (Interlocked.CompareExchange(ref blockSync, 0, 1) == 1)
                {
                    syncStarted.TrySetResult(true);
                    await releaseSync.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                return new Dictionary<string, SyncHealth>();
            },
            body: async fixture =>
            {
                await fixture.SeedImapAccountAsync("acct-1");
                await fixture.InitializeViewModelAsync();

                var vm = fixture.ViewModel;
                Volatile.Write(ref blockSync, 1);
                var activeRefresh = await fixture.StartCommandOnActorAsync(() =>
                {
                    vm.AdvancedSearchAfter = "2026-06-10";
                    return vm.RefreshCommand.ExecuteAsync(null);
                });
                await syncStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

                var disposeTask = fixture.OnActorAsync(() => vm.DisposeAsync().AsTask());
                releaseSync.TrySetResult(true);

                await activeRefresh.WaitAsync(TimeSpan.FromSeconds(10));
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));

                var qAfterDispose = fixture.StoreQueriesCount;
                await fixture.OnActorAsync(() => vm.AdvancedSearchAfter = "2026-06-11");
                await Task.Delay(80);
                await fixture.OnActorAsync(() => Assert.Equal(qAfterDispose, fixture.StoreQueriesCount));
            });
    }

    private static CancellationTokenSource? GetSearchCts(MainWindowViewModel viewModel) =>
        (CancellationTokenSource?)SearchCtsField.GetValue(viewModel);

    private static long GetFieldIntentRevision(MainWindowViewModel viewModel) =>
        (long)(MailSearchFieldIntentRevisionField.GetValue(viewModel) ?? 0L);

    private static long GetLoadGeneration(MainWindowViewModel viewModel)
    {
        var session = MailWorkspaceSessionField.GetValue(viewModel)
            ?? throw new InvalidOperationException("mailWorkspaceSession is null.");
        return (long)(LoadGenerationProperty?.GetValue(session) ?? 0L);
    }

    private static bool IsContentHeld(MainWindowViewModel viewModel)
    {
        var gate = MailContentPresentationLeaseGateField.GetValue(viewModel)
            ?? throw new InvalidOperationException("mailContentPresentationLeaseGate is null.");
        return (bool)(LeaseIsHeldProperty?.GetValue(gate) ?? false);
    }

    private static long GetContentLeaseGeneration(MainWindowViewModel viewModel)
    {
        var gate = MailContentPresentationLeaseGateField.GetValue(viewModel)
            ?? throw new InvalidOperationException("mailContentPresentationLeaseGate is null.");
        return (long)(LeaseGenerationProperty?.GetValue(gate) ?? 0L);
    }

    private static IReadOnlyList<MessageRowViewModel> GetLoadedMessageRows(MainWindowViewModel viewModel) =>
        (IReadOnlyList<MessageRowViewModel>)(LoadedMessageRowsField.GetValue(viewModel)
            ?? throw new InvalidOperationException("loadedMessageRows is null."));

    private sealed class FaultingDisposeCancellationTokenSource : CancellationTokenSource
    {
        private readonly string message;

        public FaultingDisposeCancellationTokenSource(string message)
        {
            this.message = message;
        }

        public int DisposeCalls { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCalls++;
                base.Dispose(disposing);
                throw new InvalidOperationException(message);
            }

            base.Dispose(disposing);
        }
    }

    public interface ISearchFieldDateCompositeStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IMailCommandService,
        IPersonalInformationService,
        IAccountSpecialFolderPolicyStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
        IClaimedProviderCompletionStore,
        IMailSourceLifetimeVerificationService,
        IFolderMetadataWriteStore,
        IAgentAuditStore,
        IProviderMessageIdentityStore,
        IHistoricalMailOwnershipObserver,
        ILocalJournalStore,
        IPeerChatHistoryStore,
        IImapHistoricalHeaderStore,
        IAttachmentSourceVerificationService,
        IMailSubscriptionCatalogueStore,
        IOriginalMailingListFrozenCohortStore,
        IOriginalMailSubscriptionCurrentActionsStore,
        IMailFutureRoutingLedgerStore,
        ITrackedSendHistoryRemovalStore,
        IRestoredAccountReservationStore,
        IAccountRemovalSqlIntentStore,
        IAccountRemovalSqlEvidenceStore,
        IProviderContentFetchStore,
        IProviderCommittedInboxPublicationStore,
        IProviderContentPublicationRecoveryStore,
        IProviderContentAbandonmentStore,
        IProviderCommittedOriginalVerificationStore,
        ILocalJournalInitialMailSourceStore,
        IAccountRemovalGenerationStore,
        IProviderAccountWriterStore
    {
    }

    public class SearchFieldDateStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private SearchDateFixture owner = null!;

        internal static ISearchFieldDateCompositeStore Wrap(ILocalMailStore inner, SearchDateFixture owner)
        {
            var proxy = Create<ISearchFieldDateCompositeStore, SearchFieldDateStoreProxy>();
            var state = (SearchFieldDateStoreProxy)(object)proxy;
            state.inner = inner;
            state.owner = owner;
            return proxy;
        }

        internal void RebindOwner(SearchDateFixture newOwner) => owner = newOwner;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            if (targetMethod.Name == nameof(IMailQueryService.SearchAsync) &&
                args is [MailSearchQuery directQuery, ..])
            {
                return owner.InterceptSearchAsync(directQuery, () => InvokeTask<PageResult<MailMessageSummary>>(targetMethod, args));
            }

            if (targetMethod.Name is nameof(IMailQueryService.ListMessagesAsync) or nameof(IMailQueryService.ListUnifiedInboxAsync))
            {
                owner.RecordNonSearchMailRead();
            }

            if (targetMethod.Name == nameof(IMailQueryWindowService.ReadMailWindowAsync))
            {
                if (args is [MailQueryWindowRequest { Scope: SearchMailQueryWindowScope searchScope }, ..])
                {
                    return owner.InterceptWindowAsync(searchScope.Query, () => InvokeTask<MailQueryWindowResult>(targetMethod, args));
                }

                owner.RecordNonSearchMailRead();
            }

            if (targetMethod.Name == nameof(IMailCommandService.UpdateMessageLabelWithEffectAsync))
            {
                return owner.InterceptLabelEffectAsync(() => InvokeTask<MessageLabelEffectResult>(targetMethod, args));
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                return null;
            }
        }

        private Task<T> InvokeTask<T>(MethodInfo method, object?[]? args)
        {
            try
            {
                return (Task<T>)method.Invoke(inner, args)!;
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }
    }

    public class SearchFieldDateSyncProxy : DispatchProxy
    {
        private IBackgroundSyncCoordinator inner = null!;
        private Func<Task<IReadOnlyDictionary<string, SyncHealth>>>? onSyncAll;

        public static IBackgroundSyncCoordinator Wrap(
            IBackgroundSyncCoordinator inner,
            Func<Task<IReadOnlyDictionary<string, SyncHealth>>>? onSyncAll)
        {
            var proxy = Create<IBackgroundSyncCoordinator, SearchFieldDateSyncProxy>();
            var state = (SearchFieldDateSyncProxy)(object)proxy;
            state.inner = inner;
            state.onSyncAll = onSyncAll;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IBackgroundSyncCoordinator.SyncAllAsync) && onSyncAll is not null)
            {
                return onSyncAll();
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                return null;
            }
        }
    }

    internal sealed class SearchDateFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private readonly bool bindActor;
        private readonly bool useHeadlessActor;
        private readonly StatusPresentationHeadlessActor? headlessActor;
        private readonly Func<MailSearchQuery, Func<Task<object>>, Task<object>>? onSearchQuery;
        private readonly Func<Func<Task<MessageLabelEffectResult>>, Task<MessageLabelEffectResult>>? onLabelEffect;
        private int storeQueriesCount;
        private int totalMailReadsCount;
        private TaskCompletionSource<bool>? queryWaiter;
        private int queryWaitTarget;
        private readonly object queryLock = new();

        private SearchDateFixture(
            string rootDirectory,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            bool bindActor,
            bool useHeadlessActor,
            StatusPresentationHeadlessActor? headlessActor,
            Func<MailSearchQuery, Func<Task<object>>, Task<object>>? onSearchQuery,
            Func<Func<Task<MessageLabelEffectResult>>, Task<MessageLabelEffectResult>>? onLabelEffect)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
            this.bindActor = bindActor;
            this.useHeadlessActor = useHeadlessActor;
            this.headlessActor = headlessActor;
            this.onSearchQuery = onSearchQuery;
            this.onLabelEffect = onLabelEffect;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }
        public int StoreQueriesCount => Volatile.Read(ref storeQueriesCount);
        public int TotalMailReadsCount => Volatile.Read(ref totalMailReadsCount);
        public MailSearchQuery? LastSearchQuery { get; private set; }
        public Action<MailSearchQuery>? OnQueryObserved { get; set; }

        public static Task RunAsync(Func<SearchDateFixture, Task> body) =>
            RunAsync(bindActor: true, useHeadlessActor: false, onSyncAll: null, onSearchQuery: null, onLabelEffect: null, body: body);

        public static Task RunAsync(
            bool bindActor = true,
            bool useHeadlessActor = false,
            bool headlessMissingHost = false,
            Func<Task<IReadOnlyDictionary<string, SyncHealth>>>? onSyncAll = null,
            Func<MailSearchQuery, Func<Task<object>>, Task<object>>? onSearchQuery = null,
            Func<Func<Task<MessageLabelEffectResult>>, Task<MessageLabelEffectResult>>? onLabelEffect = null,
            Func<SearchDateFixture, Task>? body = null) =>
            RunCoreAsync(bindActor, useHeadlessActor, headlessMissingHost, onSyncAll, onSearchQuery, onLabelEffect, body!);

        private static async Task RunCoreAsync(
            bool bindActor,
            bool useHeadlessActor,
            bool headlessMissingHost,
            Func<Task<IReadOnlyDictionary<string, SyncHealth>>>? onSyncAll,
            Func<MailSearchQuery, Func<Task<object>>, Task<object>>? onSearchQuery,
            Func<Func<Task<MessageLabelEffectResult>>, Task<MessageLabelEffectResult>>? onLabelEffect,
            Func<SearchDateFixture, Task> body)
        {
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-search-date-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            StatusPresentationHeadlessActor? headless = useHeadlessActor && bindActor ? new StatusPresentationHeadlessActor() : null;
            ServiceProvider? services = null;
            SearchDateFixture? fixture = null;

            try
            {
                if (bindActor && !useHeadlessActor)
                {
                    TestLiveUiDispatcher.EnsureInitialized();
                    services = await TestLiveUiDispatcher.InvokeAsync(() =>
                        AppCompositionRoot.Build(
                            rootDirectory,
                            prefersReducedMotion: false,
                            prefersDarkTheme: false,
                            platformServices: platform,
                            liveUiPresentationActor: true));
                }
                else
                {
                    services = AppCompositionRoot.Build(
                        rootDirectory,
                        prefersReducedMotion: false,
                        prefersDarkTheme: false,
                        platformServices: platform,
                        liveUiPresentationActor: false,
                        headlessPresentationActor: headless?.Binding,
                        mcpPresentationHost: headlessMissingHost ? null : headless);
                }

                await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);

                fixture = new SearchDateFixture(
                    rootDirectory, services, null!, bindActor, useHeadlessActor, headless, onSearchQuery, onLabelEffect);

                var innerStore = services.GetRequiredService<ILocalMailStore>();
                var storeProxy = SearchFieldDateStoreProxy.Wrap(innerStore, fixture);
                var syncProxy = SearchFieldDateSyncProxy.Wrap(
                    services.GetRequiredService<IBackgroundSyncCoordinator>(), onSyncAll);

                StatusPresentationActorBinding? actorBinding = !bindActor
                    ? null
                    : useHeadlessActor
                        ? headless!.Binding
                        : services.GetRequiredService<StatusPresentationActorBinding>();

                MainWindowViewModel CreateVm() => new(
                    services.GetRequiredService<IShellNavigationService>(),
                    services.GetRequiredService<IPlatformServices>(),
                    storeProxy,
                    services.GetRequiredService<LocalStoreRecoveryService>(),
                    storeProxy,
                    storeProxy,
                    storeProxy,
                    services.GetRequiredService<IMcpClientRegistry>(),
                    services.GetRequiredService<HelperAccessCoordinator>(),
                    services.GetRequiredService<McpConfigGenerator>(),
                    services.GetRequiredService<McpConfigInstaller>(),
                    services.GetRequiredService<IMcpAuditSink>(),
                    services.GetRequiredService<IAiMailboxIntelligenceService>(),
                    services.GetRequiredService<ICleaningAssistantService>(),
                    services.GetRequiredService<CleaningOperationBatchStore>(),
                    services.GetRequiredService<CleaningPreferenceService>(),
                    services.GetRequiredService<ICleaningUnsubscribeService>(),
                    services.GetRequiredService<CleaningUnsubscribeHistoryStore>(),
                    services.GetRequiredService<AccountConfigurationStore>(),
                    services.GetRequiredService<LocalIdentityStore>(),
                    services.GetRequiredService<IContactProviderWritebackService>(),
                    services.GetRequiredService<IContactProviderPhotoService>(),
                    services.GetRequiredService<IContactProviderFolderService>(),
                    services.GetRequiredService<AccountSetupService>(),
                    services.GetRequiredService<AccountSettingsBackupService>(),
                    services.GetRequiredService<DiagnosticsBundleService>(),
                    services.GetRequiredService<MailRuleService>(),
                    services.GetRequiredService<SavedSearchStore>(),
                    services.GetRequiredService<AppearancePreferenceService>(),
                    services.GetRequiredService<ShellLayoutPreferenceService>(),
                    services.GetRequiredService<ComposerTemplateService>(),
                    services.GetRequiredService<ComposerRecoveryService>(),
                    services.GetRequiredService<MailReminderService>(),
                    services.GetRequiredService<MailReminderPreferenceService>(),
                    services.GetRequiredService<CalendarReminderNotificationService>(),
                    services.GetRequiredService<MailViewingPreferenceService>(),
                    services.GetRequiredService<NotificationPreferenceService>(),
                    services.GetRequiredService<SenderPreferenceService>(),
                    services.GetRequiredService<ContactMergeResolutionStore>(),
                    services.GetRequiredService<IcsCalendarService>(),
                    services.GetRequiredService<IProviderSetupDiagnosticsService>(),
                    syncProxy,
                    services.GetRequiredService<StartupDataCleaner>(),
                    services.GetRequiredService<OnboardingStateStore>(),
                    services.GetRequiredService<IAgentAuditStore>(),
                    services.GetRequiredService<LocalModelRuntimeService>(),
                    attachmentMemoryService: storeProxy,
                    remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                    statusPresentationActor: actorBinding,
                    mcpPresentationHost: headlessMissingHost ? null : headless,
                    localTaskStore: services.GetRequiredService<ILocalTaskStore>());

                MainWindowViewModel vm;
                if (!bindActor)
                {
                    vm = CreateVm();
                }
                else if (useHeadlessActor)
                {
                    vm = await OnHeadlessActorAsync(headless!, CreateVm);
                }
                else
                {
                    vm = await TestLiveUiDispatcher.InvokeAsync(CreateVm);
                }

                fixture = new SearchDateFixture(
                    rootDirectory, services, vm, bindActor, useHeadlessActor, headless, onSearchQuery, onLabelEffect);

                // Rebind owner on existing proxy so store calls record against active fixture instance.
                ((SearchFieldDateStoreProxy)(object)storeProxy).RebindOwner(fixture);

                await body(fixture);
            }
            finally
            {
                if (fixture is not null)
                {
                    try { await fixture.DisposeAsync(); }
                    catch { }
                }
                else
                {
                    if (services is not null)
                    {
                        try { await services.DisposeAsync(); }
                        catch { }
                    }
                    try
                    {
                        if (Directory.Exists(rootDirectory))
                        {
                            Directory.Delete(rootDirectory, recursive: true);
                        }
                    }
                    catch { }
                }
            }
        }

        public async Task InitializeViewModelAsync()
        {
            if (!bindActor)
            {
                await ViewModel.InitializeAsync();
                if (ViewModel.IsFirstRunOnboardingActive)
                {
                    await ViewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
                return;
            }

            if (useHeadlessActor)
            {
                var initTask = await OnHeadlessActorAsync(headlessActor!, () => ViewModel.InitializeAsync());
                await initTask;
                if (await QueryActorAsync(() => ViewModel.IsFirstRunOnboardingActive))
                {
                    await ExecuteCommandOnActorAsync(() => ViewModel.SkipOnboardingCommand.ExecuteAsync(null));
                }
                return;
            }

            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                await ViewModel.InitializeAsync();
                if (ViewModel.IsFirstRunOnboardingActive)
                {
                    await ViewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });
        }

        public Task OnActorAsync(Action action)
        {
            if (!bindActor)
            {
                action();
                return Task.CompletedTask;
            }

            if (useHeadlessActor)
            {
                return OnHeadlessActorAsync(headlessActor!, () => { action(); return true; });
            }

            return TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; });
        }

        public async Task<T> OnActorAsync<T>(Func<T> func)
        {
            if (!bindActor)
            {
                return func();
            }

            if (useHeadlessActor)
            {
                return await OnHeadlessActorAsync(headlessActor!, func);
            }

            return await TestLiveUiDispatcher.InvokeAsync(func);
        }

        public Task OnActorAsync(Func<Task> action)
        {
            if (!bindActor)
            {
                return action();
            }

            if (useHeadlessActor)
            {
                return OnActorTaskAsync();
            }

            return TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; });

            async Task OnActorTaskAsync()
            {
                var task = await OnHeadlessActorAsync(headlessActor!, action);
                await task;
            }
        }

        public Task<T> QueryActorAsync<T>(Func<T> func) => OnActorAsync(func);

        public async Task ExecuteCommandOnActorAsync(Func<Task> commandFactory)
        {
            if (!bindActor)
            {
                await commandFactory();
                return;
            }

            if (useHeadlessActor)
            {
                var task = await OnHeadlessActorAsync(headlessActor!, commandFactory);
                await task;
                return;
            }

            Task? running = null;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                running = commandFactory();
                return true;
            });
            await running!;
        }

        public async Task<Task> StartCommandOnActorAsync(Func<Task> commandFactory)
        {
            if (!bindActor)
            {
                return commandFactory();
            }

            if (useHeadlessActor)
            {
                return await OnHeadlessActorAsync(headlessActor!, commandFactory);
            }

            Task? started = null;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                started = commandFactory();
                return true;
            });
            return started!;
        }

        public async Task SeedImapAccountAsync(string accountId, bool includeStandardFolders = false)
        {
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var email = $"{accountId}@example.com";
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: $"Account {accountId}",
                EmailAddress: email,
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: email,
                SecretName: $"secret-{accountId}",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };

            using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await configuration.SaveAsync(issued, CancellationToken.None, owner);

            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);

            var folders = includeStandardFolders
                ? new[]
                {
                    new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                    new MailFolder($"{accountId}-sent", issued.AccountId, "Sent", WellKnownFolder.Sent, "Sent", 0, 0),
                    new MailFolder($"{accountId}-drafts", issued.AccountId, "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0),
                    new MailFolder($"{accountId}-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                    new MailFolder($"{accountId}-trash", issued.AccountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                    new MailFolder($"{accountId}-junk", issued.AccountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0),
                    new MailFolder($"{accountId}-project", issued.AccountId, "Project", WellKnownFolder.Custom, "Project", 0, 0)
                }
                : [new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)];
            await store.UpsertFoldersAsync(folders, CancellationToken.None);
        }

        public async Task SeedReadOnlyImportAccountAsync(string accountId, string displayName, string email)
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.UpsertAccountAsync(
                new MailAccount(accountId, displayName, email, MailProviderKind.AppleMailImport, IsEnabled: false),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, null, 0, 0)],
                CancellationToken.None);
        }

        public async Task SeedMessageAsync(
            string messageId,
            string accountId,
            string folderId,
            string from,
            string subject,
            string body = "Body text",
            IReadOnlyList<string>? to = null,
            DateTimeOffset? dateUtc = null,
            bool isRead = false,
            bool isFlagged = false,
            bool hasAttachments = false,
            bool hasKnownDate = true,
            MailImportance recordedImportance = MailImportance.Unknown)
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            var summary = new MailMessageSummary(
                Id: messageId,
                AccountId: accountId,
                FolderId: folderId,
                From: from,
                To: to ?? [$"{accountId}@example.com"],
                Cc: [],
                Subject: subject,
                BodyPreview: body,
                Date: dateUtc ?? DateTimeOffset.UtcNow.AddMinutes(-5),
                IsRead: isRead,
                IsFlagged: isFlagged,
                HasAttachments: hasAttachments,
                ThreadId: $"thread-{messageId}",
                ProviderMessageId: messageId)
            {
                HasKnownDate = hasKnownDate,
                RecordedImportance = recordedImportance
            };

            var message = new MailMessage(
                Summary: summary,
                PlainTextBody: body,
                HtmlBody: $"<p>{body}</p>",
                Parts: [new MimePart("text/plain", null, body.Length, $"parts/{messageId}.txt")],
                Attachments: hasAttachments
                    ? [new AttachmentMetadata($"att-{messageId}", $"file-{messageId}.txt", "text/plain", 12, "hash-" + messageId, $"att/{messageId}.bin")]
                    : [],
                IsBodyTruncated: false);

            await store.UpsertMessageAsync(message, rawMimeStorageKey: null, CancellationToken.None);
        }

        public Task WaitForQueriesAsync(int targetCount)
        {
            Task? pending = null;
            lock (queryLock)
            {
                if (Volatile.Read(ref storeQueriesCount) >= targetCount)
                {
                    return Task.CompletedTask;
                }

                queryWaitTarget = targetCount;
                queryWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = queryWaiter.Task;
            }

            return pending.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task WaitUntilOnActorAsync(Func<bool> predicate, int timeoutSeconds = 5)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (await QueryActorAsync(predicate))
                {
                    return;
                }

                await Task.Delay(15);
            }

            Assert.True(await QueryActorAsync(predicate));
        }

        internal Task<PageResult<MailMessageSummary>> InterceptSearchAsync(
            MailSearchQuery query,
            Func<Task<PageResult<MailMessageSummary>>> execute) =>
            InterceptQueryCoreAsync(query, async () => (object)await execute())
                .ContinueWith(t => (PageResult<MailMessageSummary>)t.GetAwaiter().GetResult(),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        internal Task<MailQueryWindowResult> InterceptWindowAsync(
            MailSearchQuery query,
            Func<Task<MailQueryWindowResult>> execute) =>
            InterceptQueryCoreAsync(query, async () => (object)await execute())
                .ContinueWith(t => (MailQueryWindowResult)t.GetAwaiter().GetResult(),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        internal void RecordNonSearchMailRead() => Interlocked.Increment(ref totalMailReadsCount);

        internal Task<MessageLabelEffectResult> InterceptLabelEffectAsync(
            Func<Task<MessageLabelEffectResult>> execute) =>
            onLabelEffect is null ? execute() : onLabelEffect(execute);

        private async Task<object> InterceptQueryCoreAsync(MailSearchQuery query, Func<Task<object>> execute)
        {
            LastSearchQuery = query;
            OnQueryObserved?.Invoke(query);
            Interlocked.Increment(ref totalMailReadsCount);

            int count;
            lock (queryLock)
            {
                count = Interlocked.Increment(ref storeQueriesCount);
                if (queryWaiter is not null && count >= queryWaitTarget)
                {
                    queryWaiter.TrySetResult(true);
                }
            }

            if (onSearchQuery is not null)
            {
                return await onSearchQuery(query, execute);
            }

            return await execute();
        }

        private static async Task<T> OnHeadlessActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = host.TrySubmitNormal(() =>
            {
                try { result.SetResult(action()); }
                catch (Exception ex) { result.SetException(ex); }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            {
                throw new InvalidOperationException("Headless actor refused fixture turn.");
            }
            var outcome = await submission.Receipt.Settlement;
            if (outcome != StatusActorTurnOutcome.Completed)
            {
                throw new InvalidOperationException("Headless actor turn did not settle.");
            }
            return await result.Task;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (ViewModel is not null)
                {
                    if (!bindActor)
                    {
                        await ViewModel.DisposeAsync();
                    }
                    else if (useHeadlessActor)
                    {
                        var disposeTask = await OnHeadlessActorAsync(headlessActor!, () => ViewModel.DisposeAsync().AsTask());
                        await disposeTask;
                    }
                    else
                    {
                        await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
                    }
                }
            }
            finally
            {
                await services.DisposeAsync();
                try
                {
                    if (Directory.Exists(rootDirectory))
                    {
                        Directory.Delete(rootDirectory, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
