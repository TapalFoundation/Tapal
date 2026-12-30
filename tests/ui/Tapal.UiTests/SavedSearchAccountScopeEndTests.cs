// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class SavedSearchAccountScopeEndTests
{
    [Fact]
    public async Task Saved_search_account_scope_roundtrips_across_restart_and_filters_to_original_account()
    {
        var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-saved-scope-end-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDirectory);
        try
        {
            string workIncarnation;
            string workSearchId = string.Empty;
            string allSearchId = string.Empty;

            await using (var first = await SavedSearchFixture.CreateAsync(rootDirectory, seedAccounts: true))
            {
                var viewModel = first.ViewModel;
                var workAccount = Assert.Single(viewModel.Accounts, account => account.Id == "acct-work");
                var personalAccount = Assert.Single(viewModel.Accounts, account => account.Id == "acct-personal");
                workIncarnation = Assert.IsType<string>(workAccount.AccountIncarnationId);

                await first.OnActorAsync(async () =>
                {
                    viewModel.SelectedAccount = workAccount;
                    viewModel.SearchText = "Budget";
                    Assert.False(viewModel.SaveSearchForCurrentAccount);
                    Assert.Contains("workspace", viewModel.SavedSearchSaveAccountScopeDetail, StringComparison.OrdinalIgnoreCase);

                    viewModel.SavedSearchName = "Workspace Budget";
                    await viewModel.SaveSearchCommand.ExecuteAsync(null);
                    var savedWorkspace = Assert.Single(viewModel.SavedSearches, s => s.Name == "Workspace Budget");
                    allSearchId = savedWorkspace.Id;
                    Assert.Null(savedWorkspace.AccountScope);

                    viewModel.SaveSearchForCurrentAccount = true;
                    Assert.Contains("Work", viewModel.SavedSearchSaveAccountScopeDetail, StringComparison.Ordinal);
                    viewModel.SavedSearchName = "Work Budget";
                    await viewModel.SaveSearchCommand.ExecuteAsync(null);
                    var savedWork = Assert.Single(viewModel.SavedSearches, s => s.Name == "Work Budget");
                    workSearchId = savedWork.Id;
                    Assert.NotNull(savedWork.AccountScope);
                    Assert.Equal("acct-work", savedWork.AccountScope!.AccountId);
                    Assert.Equal(workIncarnation, savedWork.AccountScope.AccountIncarnationId);

                    viewModel.SelectedAccount = personalAccount;
                    viewModel.SelectedSavedSearch = savedWork;
                    await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                    await viewModel.SearchCommand.ExecuteAsync(null);

                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);
                    var hit = Assert.Single(viewModel.VisibleMessages);
                    Assert.Equal("Budget work Q4", hit.Subject);

                    await viewModel.RemoveSearchChipCommand.ExecuteAsync("account");
                    Assert.Null(viewModel.ActiveSavedSearchAccountScope);
                    await viewModel.SearchCommand.ExecuteAsync(null);
                    Assert.Equal(2, viewModel.VisibleMessages.Count);
                });
            }

            await using (var restarted = await SavedSearchFixture.CreateAsync(rootDirectory, seedAccounts: false))
            {
                var viewModel = restarted.ViewModel;
                var stored = await restarted.Services.GetRequiredService<SavedSearchStore>().LoadAsync(CancellationToken.None);
                Assert.Equal(2, stored.Count);

                var restoredAll = Assert.Single(viewModel.SavedSearches, s => s.Id == allSearchId);
                var restoredWork = Assert.Single(viewModel.SavedSearches, s => s.Id == workSearchId);
                Assert.Null(restoredAll.AccountScope);
                Assert.Equal("acct-work", restoredWork.AccountScope?.AccountId);
                Assert.Equal(workIncarnation, restoredWork.AccountScope?.AccountIncarnationId);

                await restarted.OnActorAsync(async () =>
                {
                    viewModel.SelectedAccount = Assert.Single(viewModel.Accounts, a => a.Id == "acct-personal");
                    viewModel.SelectedSavedSearch = restoredWork;
                    await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                    await viewModel.SearchCommand.ExecuteAsync(null);

                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);
                    var onlyWork = Assert.Single(viewModel.VisibleMessages);
                    Assert.Equal("Budget work Q4", onlyWork.Subject);
                });
            }
        }
        finally
        {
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

    [Fact]
    public async Task Saved_search_rename_duplicate_and_update_filters_retain_original_account_scope()
    {
        await SavedSearchFixture.RunAsync(seedAccounts: true, async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var workAccount = Assert.Single(viewModel.Accounts, account => account.Id == "acct-work");

            await fixture.OnActorAsync(async () =>
            {
                viewModel.SelectedAccount = workAccount;
                viewModel.SearchText = "Budget";
                viewModel.SaveSearchForCurrentAccount = true;
                viewModel.SavedSearchName = "Work Budget";
                await viewModel.SaveSearchCommand.ExecuteAsync(null);

                var original = Assert.Single(viewModel.SavedSearches, s => s.Name == "Work Budget");
                viewModel.SelectedSavedSearch = original;

                viewModel.SavedSearchName = "Work Budget Renamed";
                await viewModel.RenameSelectedSavedSearchCommand.ExecuteAsync(null);
                var renamed = Assert.Single(viewModel.SavedSearches, s => s.Id == original.Id);
                Assert.Equal("Work Budget Renamed", renamed.Name);
                Assert.Equal(original.AccountScope, renamed.AccountScope);

                viewModel.SelectedSavedSearch = renamed;
                viewModel.SavedSearchName = "Work Budget Copy";
                await viewModel.DuplicateSelectedSavedSearchCommand.ExecuteAsync(null);
                var copy = Assert.Single(viewModel.SavedSearches, s => s.Name == "Work Budget Copy");
                Assert.NotEqual(renamed.Id, copy.Id);
                Assert.Equal(original.AccountScope, copy.AccountScope);

                viewModel.SelectedSavedSearch = renamed;
                viewModel.AdvancedSearchSubject = "Budget";
                viewModel.AdvancedSearchFlaggedOnly = true;
                await viewModel.UpdateSelectedSavedSearchFiltersCommand.ExecuteAsync(null);
                var updated = Assert.Single(viewModel.SavedSearches, s => s.Id == original.Id);
                Assert.Equal("Budget", updated.Subject);
                Assert.True(updated.FlaggedOnly);
                Assert.Equal(original.AccountScope, updated.AccountScope);
            });
        });
    }

    [Fact]
    public async Task Explicit_search_command_executes_advanced_filter_and_refuses_invalid_dates()
    {
        await SavedSearchFixture.RunAsync(seedAccounts: true, async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var workAccount = Assert.Single(viewModel.Accounts, account => account.Id == "acct-work");

            await fixture.OnActorAsync(async () =>
            {
                viewModel.SelectedAccount = workAccount;
                Assert.True(viewModel.HasRealAccounts);
                Assert.True(viewModel.SearchCommand.CanExecute(null));

                viewModel.AdvancedSearchFrom = "finance@example.com";
                await viewModel.SearchCommand.ExecuteAsync(null);
                Assert.False(viewModel.MailLoading.IsError);
                var matched = Assert.Single(viewModel.VisibleMessages);
                Assert.Equal("Budget work Q4", matched.Subject);

                viewModel.AdvancedSearchAfter = "not-a-valid-date";
                await viewModel.SearchCommand.ExecuteAsync(null);
                Assert.True(viewModel.MailLoading.IsError);
                Assert.Contains("After", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("not-a-valid-date", viewModel.AdvancedSearchAfter);
                Assert.Empty(viewModel.VisibleMessages);

                viewModel.AdvancedSearchAfter = string.Empty;
                viewModel.AdvancedSearchBefore = "bad-before-date";
                await viewModel.SearchCommand.ExecuteAsync(null);
                Assert.True(viewModel.MailLoading.IsError);
                Assert.Contains("Before", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("bad-before-date", viewModel.AdvancedSearchBefore);

                var later = new DateOnly(2026, 12, 10).ToString("d", CultureInfo.CurrentCulture);
                var earlier = new DateOnly(2026, 12, 1).ToString("d", CultureInfo.CurrentCulture);
                viewModel.AdvancedSearchAfter = later;
                viewModel.AdvancedSearchBefore = earlier;
                await viewModel.SearchCommand.ExecuteAsync(null);
                Assert.True(viewModel.MailLoading.IsError);
                Assert.Contains("After", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);

                var validStart = DateOnly.FromDateTime(DateTime.Today.AddDays(-5)).ToString("d", CultureInfo.CurrentCulture);
                var validEnd = DateOnly.FromDateTime(DateTime.Today.AddDays(5)).ToString("d", CultureInfo.CurrentCulture);
                viewModel.AdvancedSearchAfter = validStart;
                viewModel.AdvancedSearchBefore = validEnd;
                await viewModel.SearchCommand.ExecuteAsync(null);
                Assert.False(viewModel.MailLoading.IsError);
                Assert.Equal("Budget work Q4", Assert.Single(viewModel.VisibleMessages).Subject);
            });
        });
    }

    [Fact]
    public async Task Saved_search_importance_and_vip_roundtrip_rename_duplicate_and_use_destination_contacts()
    {
        var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-saved-vip-imp-end-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDirectory);
        try
        {
            string savedId = string.Empty;
            string workIncarnation;

            await using (var first = await SavedSearchFixture.CreateAsync(rootDirectory, seedAccounts: true))
            {
                var viewModel = first.ViewModel;
                var store = first.Services.GetRequiredService<ILocalMailStore>();
                var workAccount = Assert.Single(viewModel.Accounts, a => a.Id == "acct-work");
                workIncarnation = Assert.IsType<string>(workAccount.AccountIncarnationId);

                await store.UpsertContactsAsync(
                    [new Contact("contact-vip-origin", "Origin VIP", ["origin-vip@example.com"], IsFavorite: true, SourceAccountId: "acct-work")],
                    CancellationToken.None);
                await SeedWorkProviderMessageWithImportanceAsync(
                    store,
                    "acct-work",
                    "work@example.com",
                    "msg-work-vip-origin",
                    "Origin VIP high alert",
                    "origin-vip@example.com",
                    "Urgent follow-up",
                    "high",
                    "211");

                await first.OnActorAsync(async () =>
                {
                    viewModel.SelectedAccount = workAccount;
                    viewModel.AdvancedSearchImportance = MailSearchImportance.High;
                    viewModel.AdvancedSearchVipContactsOnly = true;
                    viewModel.SaveSearchForCurrentAccount = true;
                    viewModel.SavedSearchName = "Work High VIP";
                    await viewModel.SaveSearchCommand.ExecuteAsync(null);

                    var saved = Assert.Single(viewModel.SavedSearches, s => s.Name == "Work High VIP");
                    savedId = saved.Id;
                    Assert.Equal(MailSearchImportance.High, saved.Importance);
                    Assert.True(saved.VipContactsOnly);
                    Assert.Equal("acct-work", saved.AccountScope?.AccountId);
                    Assert.Equal(workIncarnation, saved.AccountScope?.AccountIncarnationId);

                    // Mutate live form controls without updating the saved search.
                    viewModel.AdvancedSearchImportance = MailSearchImportance.Low;
                    viewModel.AdvancedSearchVipContactsOnly = false;
                    viewModel.SearchText = "mutated-unsaved";

                    Assert.Equal(MailSearchImportance.High, saved.Importance);
                    Assert.True(saved.VipContactsOnly);
                    Assert.Equal("acct-work", saved.AccountScope?.AccountId);
                });
            }

            await using (var restarted = await SavedSearchFixture.CreateAsync(rootDirectory, seedAccounts: false))
            {
                var viewModel = restarted.ViewModel;
                var store = restarted.Services.GetRequiredService<ILocalMailStore>();
                var persisted = await restarted.Services.GetRequiredService<SavedSearchStore>().LoadAsync(CancellationToken.None);
                var savedRecord = Assert.Single(persisted, s => s.Id == savedId);
                Assert.Equal(MailSearchImportance.High, savedRecord.Importance);
                Assert.True(savedRecord.VipContactsOnly);

                // Replace the old VIP contact with a destination-local favorite Contact and new high-importance mail.
                await store.DeleteContactsAsync(["contact-vip-origin"], CancellationToken.None);
                await store.UpsertContactsAsync(
                    [new Contact("contact-vip-dest", "Destination VIP", ["dest-vip@example.com"], IsFavorite: true, SourceAccountId: "acct-work")],
                    CancellationToken.None);
                await SeedWorkProviderMessageWithImportanceAsync(
                    store,
                    "acct-work",
                    "work@example.com",
                    "msg-work-vip-dest",
                    "Destination VIP high brief",
                    "dest-vip@example.com",
                    "Important destination briefing",
                    "high",
                    "212");

                await restarted.OnActorAsync(async () =>
                {
                    var restored = Assert.Single(viewModel.SavedSearches, s => s.Id == savedId);
                    Assert.Equal(MailSearchImportance.High, restored.Importance);
                    Assert.True(restored.VipContactsOnly);
                    Assert.Equal("acct-work", restored.AccountScope?.AccountId);

                    viewModel.SelectedSavedSearch = restored;
                    viewModel.SavedSearchName = "Work High VIP Renamed";
                    await viewModel.RenameSelectedSavedSearchCommand.ExecuteAsync(null);
                    var renamed = Assert.Single(viewModel.SavedSearches, s => s.Id == restored.Id);
                    Assert.Equal("Work High VIP Renamed", renamed.Name);
                    Assert.Equal(MailSearchImportance.High, renamed.Importance);
                    Assert.True(renamed.VipContactsOnly);
                    Assert.Equal(restored.AccountScope, renamed.AccountScope);

                    viewModel.SelectedSavedSearch = renamed;
                    viewModel.SavedSearchName = "Work High VIP Copy";
                    await viewModel.DuplicateSelectedSavedSearchCommand.ExecuteAsync(null);
                    var copy = Assert.Single(viewModel.SavedSearches, s => s.Name == "Work High VIP Copy");
                    Assert.NotEqual(renamed.Id, copy.Id);
                    Assert.Equal(MailSearchImportance.High, copy.Importance);
                    Assert.True(copy.VipContactsOnly);
                    Assert.Equal(restored.AccountScope, copy.AccountScope);

                    viewModel.SelectedSavedSearch = copy;
                    await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                    await viewModel.SearchCommand.ExecuteAsync(null);

                    Assert.False(viewModel.MailLoading.IsError);
                    var matched = Assert.Single(viewModel.VisibleMessages);
                    Assert.Equal("Destination VIP high brief", matched.Subject);
                });
            }
        }
        finally
        {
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

    [Fact]
    public async Task Saved_search_source_entry_non_widening_late_chip_removal_and_imported_conflict_hold()
    {
        TaskCompletionSource<bool>? slowSearchEntered = null;
        TaskCompletionSource<bool>? releaseSlowSearch = null;
        var gateNextSearch = false;
        var searchCallCount = 0;

        await SavedSearchProxyFixture.RunAsync(
            seedExtras: true,
            onSearchAsync: async (inner, query, page, token) =>
            {
                Interlocked.Increment(ref searchCallCount);
                if (gateNextSearch)
                {
                    gateNextSearch = false;
                    slowSearchEntered?.TrySetResult(true);
                    await releaseSlowSearch!.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    return await inner.SearchAsync(query, page, CancellationToken.None);
                }

                return await inner.SearchAsync(query, page, token);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                var workAccount = Assert.Single(viewModel.Accounts, a => a.Id == "acct-work");
                var personalAccount = Assert.Single(viewModel.Accounts, a => a.Id == "acct-personal");

                SavedSearchViewModel? workScoped = null;
                await fixture.OnActorAsync(async () =>
                {
                    viewModel.SelectedAccount = workAccount;
                    viewModel.AdvancedSearchSubject = "Budget";
                    viewModel.SaveSearchForCurrentAccount = true;
                    viewModel.SavedSearchName = "Work Scoped Source";
                    await viewModel.SaveSearchCommand.ExecuteAsync(null);
                    workScoped = Assert.Single(viewModel.SavedSearches, s => s.Name == "Work Scoped Source");

                    await viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null);
                    viewModel.SelectedAccount = personalAccount;
                    await viewModel.SearchCommand.ExecuteAsync(null);
                });

                var appliedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                PropertyChangedEventHandler? onPropertyChanged = null;
                onPropertyChanged = (_, e) =>
                {
                    if (string.Equals(viewModel.StatusText, "Smart mailbox: Work Scoped Source", StringComparison.Ordinal) &&
                        string.Equals(viewModel.ActiveSavedSearchAccountScope?.AccountId, "acct-work", StringComparison.Ordinal))
                    {
                        appliedTcs.TrySetResult(true);
                    }
                };

                await fixture.OnActorAsync(() =>
                {
                    viewModel.PropertyChanged += onPropertyChanged;
                    var sourceItem = Assert.Single(viewModel.MailboxSources, s => s.SavedSearchId == workScoped!.Id);
                    viewModel.SelectedMailboxSource = sourceItem;
                    if (string.Equals(viewModel.StatusText, "Smart mailbox: Work Scoped Source", StringComparison.Ordinal) &&
                        string.Equals(viewModel.ActiveSavedSearchAccountScope?.AccountId, "acct-work", StringComparison.Ordinal))
                    {
                        appliedTcs.TrySetResult(true);
                    }
                });
                await appliedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => viewModel.PropertyChanged -= onPropertyChanged);

                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);

                    // Switching SelectedAccount and SelectedFolder does not widen ActiveSavedSearchAccountScope.
                    viewModel.SelectedAccount = personalAccount;
                });

                var personalFoldersDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
                var personalFoldersLoaded = false;
                while (DateTimeOffset.UtcNow < personalFoldersDeadline && !personalFoldersLoaded)
                {
                    await fixture.OnActorAsync(() =>
                    {
                        personalFoldersLoaded = viewModel.Folders.Any(f => f.Id == "acct-personal-archive") &&
                            !viewModel.MailLoading.IsLoading;
                    });
                    if (!personalFoldersLoaded)
                    {
                        await Task.Delay(25);
                    }
                }
                Assert.True(personalFoldersLoaded, "Timed out waiting for Personal account folders to load.");

                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);
                    var personalArchiveFolder = Assert.Single(viewModel.Folders, f => f.Id == "acct-personal-archive");
                    viewModel.SelectedFolder = personalArchiveFolder;
                });

                var folderSwitchDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
                var folderSwitchSettled = false;
                while (DateTimeOffset.UtcNow < folderSwitchDeadline && !folderSwitchSettled)
                {
                    await fixture.OnActorAsync(() =>
                    {
                        folderSwitchSettled = !viewModel.MailLoading.IsLoading;
                    });
                    if (!folderSwitchSettled)
                    {
                        await Task.Delay(25);
                    }
                }

                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);
                    Assert.DoesNotContain(viewModel.VisibleMessages, m => m.AccountId == "acct-personal");

                    var unifiedAccount = Assert.Single(viewModel.Accounts, a => a.IsUnified);
                    viewModel.SelectedAccount = unifiedAccount;
                });

                var workFoldersDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
                var workFoldersLoaded = false;
                while (DateTimeOffset.UtcNow < workFoldersDeadline && !workFoldersLoaded)
                {
                    await fixture.OnActorAsync(() =>
                    {
                        workFoldersLoaded = viewModel.AdvancedSearchFolders.Any(f => f.FolderId == "acct-work-inbox") &&
                            !viewModel.MailLoading.IsLoading;
                    });
                    if (!workFoldersLoaded)
                    {
                        await Task.Delay(25);
                    }
                }
                Assert.True(workFoldersLoaded, "Timed out waiting for Unified AdvancedSearchFolders to include acct-work-inbox.");

                await fixture.OnActorAsync(async () =>
                {
                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);
                    var validStart = DateOnly.FromDateTime(DateTime.Today.AddDays(-5)).ToString("d", CultureInfo.CurrentCulture);
                    var validEnd = DateOnly.FromDateTime(DateTime.Today.AddDays(5)).ToString("d", CultureInfo.CurrentCulture);
                    viewModel.AdvancedSearchSubject = "Budget";
                    viewModel.AdvancedSearchAfter = validStart;
                    viewModel.AdvancedSearchBefore = validEnd;
                    viewModel.SelectedAdvancedSearchFolder = Assert.Single(viewModel.AdvancedSearchFolders, f => f.FolderId == "acct-work-inbox");
                    viewModel.SelectedAdvancedSearchLabel = Assert.Single(viewModel.AdvancedSearchLabels, l => l.Id == "lbl-work");
                    viewModel.AdvancedSearchHasOpenReminder = true;
                    await viewModel.SearchCommand.ExecuteAsync(null);

                    Assert.False(viewModel.MailLoading.IsError);
                    var hit = Assert.Single(viewModel.VisibleMessages);
                    Assert.Equal("Budget work Q4", hit.Subject);

                    // Restore clean scoped search baseline at Unified account before slow-search chip-removal check.
                    viewModel.SelectedSavedSearch = workScoped;
                    await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);
                });

                // Gate a slow scoped search, remove the account chip before the slow search returns,
                // then release the slow search and confirm old ActiveSavedSearchAccountScope is NOT reapplied.
                slowSearchEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                releaseSlowSearch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                gateNextSearch = true;

                var slowSearchStartedTcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                await fixture.OnActorAsync(() =>
                {
                    slowSearchStartedTcs.SetResult(viewModel.SearchCommand.ExecuteAsync(null));
                });
                var slowSearchTask = await slowSearchStartedTcs.Task;

                await slowSearchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                await fixture.OnActorAsync(async () =>
                {
                    await viewModel.RemoveSearchChipCommand.ExecuteAsync("account");
                    Assert.Null(viewModel.ActiveSavedSearchAccountScope);
                    Assert.Contains(viewModel.VisibleMessages, m => m.Subject == "Budget work Q4");
                    Assert.Contains(viewModel.VisibleMessages, m => m.Subject == "Budget personal trip");
                });

                releaseSlowSearch.TrySetResult(true);
                await slowSearchTask.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(async () =>
                {
                    Assert.Null(viewModel.ActiveSavedSearchAccountScope);
                    Assert.Contains(viewModel.VisibleMessages, m => m.Subject == "Budget work Q4");
                    Assert.Contains(viewModel.VisibleMessages, m => m.Subject == "Budget personal trip");

                    // Re-apply scoped search and enable ImportedOnly -> holds with account.import-conflict.
                    viewModel.SelectedSavedSearch = workScoped;
                    await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);

                    var callsBeforeConflict = Volatile.Read(ref searchCallCount);
                    viewModel.AdvancedSearchImportedOnly = true;
                    await viewModel.SearchCommand.ExecuteAsync(null);
                    Assert.Equal(callsBeforeConflict, Volatile.Read(ref searchCallCount));
                    Assert.True(viewModel.MailLoading.IsError);
                    Assert.Equal("Search could not be completed", viewModel.StatusText);

                    await viewModel.RemoveSearchChipCommand.ExecuteAsync("subject");
                    Assert.Equal(callsBeforeConflict, Volatile.Read(ref searchCallCount));
                    Assert.True(viewModel.MailLoading.IsError);
                    Assert.Contains("An account-only view cannot also select local imports", viewModel.MailLoading.Detail, StringComparison.Ordinal);
                });
            });
    }

    [Fact]
    public async Task Subject_field_hold_intent_and_equal_aba_nested_or_debounce_edits_block_obsolete_publication()
    {
        var slowEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchCallCount = 0;

        await SavedSearchProxyFixture.RunAsync(
            seedExtras: false,
            onSearchAsync: async (inner, query, page, token) =>
            {
                var current = Interlocked.Increment(ref searchCallCount);
                if (current >= 1 && string.Equals(query.Subject, "Budget", StringComparison.Ordinal))
                {
                    slowEntered.TrySetResult(true);
                    await releaseSlow.Task.WaitAsync(token);
                }

                return await inner.SearchAsync(query, page, token);
            },
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                await SeedWorkProviderMessageWithImportanceAsync(
                    store, "acct-work", "work@example.com", "msg-subj-budget",
                    "Budget Q4", "finance@example.com", "Q4 review", "normal", "311");
                await SeedWorkProviderMessageWithImportanceAsync(
                    store, "acct-work", "work@example.com", "msg-subj-alpha",
                    "Alpha Plan", "ops@example.com", "Alpha review", "normal", "312");
                await SeedWorkProviderMessageWithImportanceAsync(
                    store, "acct-work", "work@example.com", "msg-subj-decoy",
                    "Weekly Sync", "budget-sender@example.com", "Contains Budget Q4 in body only", "normal", "313");

                await fixture.OnActorAsync(() =>
                {
                    var work = Assert.Single(viewModel.Accounts, a => a.Id == "acct-work");
                    viewModel.SelectedAccount = work;

                    viewModel.AdvancedSearchSubject = "Budget";
                    Assert.True(viewModel.MailLoading.IsError);
                    Assert.Contains("Run Search", viewModel.MailLoading.Detail, StringComparison.Ordinal);
                    Assert.Empty(viewModel.VisibleMessages);
                    Assert.Contains(viewModel.ActiveSearchChips, chip => chip.Key == "subject" && chip.Value == "Budget");

                    var nestedTriggered = false;
                    PropertyChangedEventHandler nestedHandler = (_, args) =>
                    {
                        if (!nestedTriggered && args.PropertyName == nameof(MainWindowViewModel.AdvancedSearchSubject))
                        {
                            nestedTriggered = true;
                            viewModel.AdvancedSearchSubject = "Budget";
                        }
                    };
                    viewModel.PropertyChanged += nestedHandler;
                    try
                    {
                        viewModel.AdvancedSearchSubject = "Alpha";
                    }
                    finally
                    {
                        viewModel.PropertyChanged -= nestedHandler;
                    }

                    Assert.True(nestedTriggered);
                    Assert.Equal("Budget", viewModel.AdvancedSearchSubject);

                    viewModel.AdvancedSearchSubject = "Alpha";
                    var debouncedTask = viewModel.SearchCommand.ExecuteAsync(null);
                    viewModel.AdvancedSearchSubject = "Beta";
                    viewModel.AdvancedSearchSubject = "Alpha";
                    return debouncedTask;
                });

                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCallCount));
                    Assert.True(viewModel.MailLoading.IsError);
                    viewModel.AdvancedSearchSubject = "Budget";
                });

                var startedTcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                await fixture.OnActorAsync(() =>
                {
                    startedTcs.SetResult(viewModel.SearchCommand.ExecuteAsync(null));
                });
                var inFlightTask = await startedTcs.Task;
                await slowEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(() => viewModel.AdvancedSearchFrom = "nobody@example.com");
                releaseSlow.TrySetResult(true);
                await inFlightTask.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(() =>
                {
                    Assert.True(viewModel.MailLoading.IsError);
                    Assert.Empty(viewModel.VisibleMessages);
                });
            });
    }

    [Fact]
    public async Task Removing_only_subject_chip_cancels_prior_flight_preserves_other_facets_and_all_mail_return_fault_retain_behavior()
    {
        var priorCanceled = false;
        var throwTransientFault = false;
        var slowSubjectEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowSubject = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifiedRequests = new List<MailSearchQuery>();

        await SavedSearchProxyFixture.RunAsync(
            seedExtras: false,
            onSearchAsync: async (inner, query, page, token) =>
            {
                if (Volatile.Read(ref throwTransientFault))
                {
                    Volatile.Write(ref throwTransientFault, false);
                    throw new InvalidOperationException("Simulated transient Subject search store fault.");
                }

                if (string.Equals(query.Subject, "Monthly", StringComparison.Ordinal))
                {
                    slowSubjectEntered.TrySetResult(true);
                    try
                    {
                        await releaseSlowSubject.Task.WaitAsync(token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        Volatile.Write(ref priorCanceled, true);
                        throw;
                    }
                }

                var pageResult = await inner.SearchAsync(query, page, token);
                lock (verifiedRequests)
                {
                    verifiedRequests.Add(query);
                }

                return pageResult;
            },
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                await store.UpsertContactsAsync(
                    [new Contact("contact-vip-subj", "VIP Sender", ["vip@example.com"], IsFavorite: true, SourceAccountId: "acct-work")],
                    CancellationToken.None);

                await SeedWorkProviderMessageWithImportanceAsync(
                    store, "acct-work", "work@example.com", "msg-subj-match-other",
                    "Quarterly update", "vip@example.com", "review checklist", "high", "411", isFlagged: true);
                await SeedWorkProviderMessageWithImportanceAsync(
                    store, "acct-work", "work@example.com", "msg-subj-extra-other",
                    "Annual roadmap", "vip@example.com", "review checklist", "high", "412", isFlagged: true);

                var afterText = DateOnly.FromDateTime(DateTime.Today.AddDays(-1)).ToString("d", CultureInfo.CurrentCulture);
                var beforeText = DateOnly.FromDateTime(DateTime.Today.AddDays(1)).ToString("d", CultureInfo.CurrentCulture);

                await fixture.OnActorAsync(async () =>
                {
                    var work = Assert.Single(viewModel.Accounts, a => a.Id == "acct-work");
                    viewModel.SelectedAccount = work;

                    viewModel.SearchText = "review";
                    viewModel.SaveSearchForCurrentAccount = true;
                    viewModel.SavedSearchName = "Scoped Facet Preserve";
                    await viewModel.SaveSearchCommand.ExecuteAsync(null);
                    var scopedSearch = Assert.Single(viewModel.SavedSearches, s => s.Name == "Scoped Facet Preserve");
                    viewModel.SelectedSavedSearch = scopedSearch;
                    await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);

                    viewModel.AdvancedSearchFrom = "vip@example.com";
                    viewModel.AdvancedSearchTo = "work@example.com";
                    viewModel.AdvancedSearchAfter = afterText;
                    viewModel.AdvancedSearchBefore = beforeText;
                    var inboxFilter = viewModel.AdvancedSearchFolders.FirstOrDefault(f => f.FolderId == "acct-work-inbox");
                    if (inboxFilter is not null)
                    {
                        viewModel.SelectedAdvancedSearchFolder = inboxFilter;
                    }

                    viewModel.AdvancedSearchUnreadOnly = true;
                    viewModel.AdvancedSearchFlaggedOnly = true;
                    viewModel.AdvancedSearchImportance = MailSearchImportance.High;
                    viewModel.AdvancedSearchVipContactsOnly = true;
                    viewModel.AdvancedSearchSubject = "Monthly";
                });

                var slowStartedTcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                await fixture.OnActorAsync(() =>
                {
                    slowStartedTcs.SetResult(viewModel.SearchCommand.ExecuteAsync(null));
                });
                var slowFlight = await slowStartedTcs.Task;
                await slowSubjectEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.OnActorAsync(async () =>
                {
                    await viewModel.RemoveSearchChipCommand.ExecuteAsync("subject");
                    releaseSlowSubject.TrySetResult(true);
                });

                try
                {
                    await slowFlight.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException)
                {
                }

                await fixture.OnActorAsync(async () =>
                {
                    Assert.True(Volatile.Read(ref priorCanceled));
                    Assert.Equal(string.Empty, viewModel.AdvancedSearchSubject);
                    Assert.Equal("review", viewModel.SearchText);
                    Assert.Equal("vip@example.com", viewModel.AdvancedSearchFrom);
                    Assert.Equal("work@example.com", viewModel.AdvancedSearchTo);
                    Assert.Equal(afterText, viewModel.AdvancedSearchAfter);
                    Assert.Equal(beforeText, viewModel.AdvancedSearchBefore);
                    Assert.True(viewModel.AdvancedSearchUnreadOnly);
                    Assert.True(viewModel.AdvancedSearchFlaggedOnly);
                    Assert.Equal(MailSearchImportance.High, viewModel.AdvancedSearchImportance);
                    Assert.True(viewModel.AdvancedSearchVipContactsOnly);
                    Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);
                    Assert.False(viewModel.MailLoading.IsError);
                    Assert.Equal(2, viewModel.VisibleMessages.Count);
                    lock (verifiedRequests)
                    {
                        Assert.Contains(verifiedRequests, q =>
                            string.IsNullOrEmpty(q.Subject) &&
                            q.Query == "review" &&
                            q.From == "vip@example.com" &&
                            q.VipContactsOnly &&
                            q.Importance == MailSearchImportance.High);
                    }

                    viewModel.AdvancedSearchSubject = "Quarterly";
                    await viewModel.SearchCommand.ExecuteAsync(null);
                    Assert.Single(viewModel.VisibleMessages);

                    await viewModel.ShowAllMailCommand.ExecuteAsync(null);
                    await viewModel.RestorePreviousMailViewCommand.ExecuteAsync(null);
                    Assert.Equal("Quarterly", viewModel.AdvancedSearchSubject);
                    Assert.False(viewModel.MailLoading.IsError);
                    Assert.Single(viewModel.VisibleMessages);

                    Volatile.Write(ref throwTransientFault, true);
                    await viewModel.SearchCommand.ExecuteAsync(null);
                    Assert.Equal("Search could not be completed", viewModel.StatusText);
                    Assert.Empty(viewModel.VisibleMessages);
                    Assert.Equal("Quarterly", viewModel.AdvancedSearchSubject);

                    await viewModel.SearchCommand.ExecuteAsync(null);
                    Assert.False(viewModel.MailLoading.IsError);
                    Assert.True(viewModel.MailLoading.IsReady);
                    Assert.Single(viewModel.VisibleMessages);
                });
            });
    }

    private static async Task SeedWorkProviderMessageWithImportanceAsync(
        ILocalMailStore store,
        string accountId,
        string accountEmail,
        string messageId,
        string subject,
        string from,
        string body,
        string importanceHeader,
        string providerUid,
        bool isFlagged = false)
    {
        var message = new MailMessage(
            Summary: new MailMessageSummary(
                Id: messageId,
                AccountId: accountId,
                FolderId: $"{accountId}-inbox",
                From: from,
                To: [accountEmail],
                Cc: [],
                Subject: subject,
                BodyPreview: body,
                Date: new DateTimeOffset(DateTime.Today.AddHours(11)),
                IsRead: false,
                IsFlagged: isFlagged,
                HasAttachments: false,
                ThreadId: $"thread-{messageId}",
                ProviderMessageId: providerUid),
            PlainTextBody: body,
            HtmlBody: $"<p>{body}</p>",
            Parts: [new MimePart("text/plain", null, body.Length, $"parts/{messageId}.txt")],
            Attachments: [],
            IsBodyTruncated: false);
        var rawMime =
            $"From: {from}\r\n" +
            $"To: {accountEmail}\r\n" +
            $"Subject: {subject}\r\n" +
            $"Importance: {importanceHeader}\r\n" +
            $"\r\n{body}\r\n";

        await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
        var loc = new RemoteMessageLocation("INBOX", providerUid, 1);
        await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(message, loc, null, CancellationToken.None);
        var admission = await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
            new ProviderContentFetchRequest(accountId, messageId, $"{accountId}-inbox", ProviderContentFetchRoute.Imap, providerUid, loc),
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

    private sealed class SavedSearchFixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;

        private SavedSearchFixture(ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public static async Task RunAsync(bool seedAccounts, Func<SavedSearchFixture, Task> body)
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-saved-scope-single-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                await using var fixture = await CreateAsync(root, seedAccounts);
                await body(fixture);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }

        public static async Task<SavedSearchFixture> CreateAsync(string rootDirectory, bool seedAccounts)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true));

            if (seedAccounts)
            {
                await SeedTwoImapAccountsAsync(services);
            }

            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                viewModel = services.GetRequiredService<MainWindowViewModel>();
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            return new SavedSearchFixture(services, viewModel);
        }

        private static async Task SeedTwoImapAccountsAsync(ServiceProvider services)
        {
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();

            await ProvisionAccountAsync(configuration, store,
                "acct-work", "Work", "work@example.com",
                "msg-work-budget", "Budget work Q4", "finance@example.com", "Q4 work budget review",
                "201");
            await ProvisionAccountAsync(configuration, store,
                "acct-personal", "Personal", "personal@example.com",
                "msg-personal-budget", "Budget personal trip", "travel@example.com", "Personal trip budget notes",
                "301");
        }

        private static async Task ProvisionAccountAsync(
            AccountConfigurationStore configuration,
            ILocalMailStore store,
            string accountId,
            string displayName,
            string email,
            string messageId,
            string subject,
            string from,
            string body,
            string uid)
        {
            var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            try
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: displayName,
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

                var inboxId = $"{accountId}-inbox";
                var archiveId = $"{accountId}-archive";
                await store.UpsertAccountAsync(
                    new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
                await store.UpsertFoldersAsync(
                    [
                        new MailFolder(inboxId, issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                        new MailFolder(archiveId, issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                    ],
                    CancellationToken.None);

                var message = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: messageId,
                        AccountId: issued.AccountId,
                        FolderId: inboxId,
                        From: from,
                        To: [email],
                        Cc: [],
                        Subject: subject,
                        BodyPreview: body,
                        Date: new DateTimeOffset(DateTime.Today.AddHours(10)),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{messageId}",
                        ProviderMessageId: uid),
                    PlainTextBody: body,
                    HtmlBody: $"<p>{body}</p>",
                    Parts: [new MimePart("text/plain", null, body.Length, $"parts/{messageId}.txt")],
                    Attachments: [],
                    IsBodyTruncated: false);
                await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    messageId,
                    new MemoryStream(Encoding.UTF8.GetBytes($"From: {from}\r\nTo: {email}\r\nSubject: {subject}\r\n\r\n{body}")),
                    CancellationToken.None);
            }
            finally
            {
                await owner.DisposeAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await services.DisposeAsync();
            }
        }
    }

    public interface ISavedSearchCompositeStore :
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

    public class SavedSearchStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync;

        public static ISavedSearchCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync)
        {
            var wrapped = Create<ISavedSearchCompositeStore, SavedSearchStoreProxy>();
            var proxy = (SavedSearchStoreProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.onSearchAsync = onSearchAsync;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IMailQueryService.SearchAsync) &&
                onSearchAsync is not null &&
                args is [MailSearchQuery query, PageRequest page, CancellationToken token])
            {
                return onSearchAsync(inner, query, page, token);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    private sealed class SavedSearchProxyFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private int disposed;

        private SavedSearchProxyFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public Task OnActorAsync(Action action) =>
            TestLiveUiDispatcher.InvokeAsync(() =>
            {
                action();
                return true;
            });

        public static async Task RunAsync(
            bool seedExtras,
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync,
            Func<SavedSearchProxyFixture, Task> body)
        {
            await using var fixture = await CreateAsync(seedExtras, onSearchAsync);
            await body(fixture);
        }

        private static async Task<SavedSearchProxyFixture> CreateAsync(
            bool seedExtras,
            Func<IMailQueryService, MailSearchQuery, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onSearchAsync)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-saved-proxy-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true));

            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            await SeedAccountAsync(configuration, store,
                "acct-work", "Work", "work@example.com",
                "msg-work-budget", "Budget work Q4", "finance@example.com", "Q4 work budget review", "201");
            await SeedAccountAsync(configuration, store,
                "acct-personal", "Personal", "personal@example.com",
                "msg-personal-budget", "Budget personal trip", "travel@example.com", "Personal trip budget notes", "301");

            if (seedExtras)
            {
                await store.UpsertLabelsAsync(
                    [new MailLabel("lbl-work", "acct-work", "WorkProject", "#2563eb", "WorkProject")],
                    CancellationToken.None);
                await store.UpsertMessageLabelsAsync("msg-work-budget", ["lbl-work"], CancellationToken.None);

                // Additional work Budget messages missing each conjunctive filter to prove strict AND behavior.
                await SeedExtraWorkMessageAsync(store, "msg-work-nolabel", "acct-work-inbox", "Budget draft no label", "other@example.com", "202");
                await SeedExtraWorkMessageAsync(store, "msg-work-noreminder", "acct-work-inbox", "Budget draft no reminder", "other@example.com", "203");
                await store.UpsertMessageLabelsAsync("msg-work-noreminder", ["lbl-work"], CancellationToken.None);
                await SeedExtraWorkMessageAsync(store, "msg-work-archived", "acct-work-archive", "Budget archived", "finance@example.com", "204");
                await store.UpsertMessageLabelsAsync("msg-work-archived", ["lbl-work"], CancellationToken.None);

                var reminders = services.GetRequiredService<MailReminderService>();
                await reminders.SaveAsync(
                    "msg-work-budget",
                    "acct-work",
                    "Budget work Q4",
                    "finance@example.com",
                    MailReminderKind.FollowUp,
                    DateTimeOffset.UtcNow.AddDays(2),
                    "Follow up on Q4 budget",
                    CancellationToken.None);
                await reminders.SaveAsync(
                    "msg-work-nolabel",
                    "acct-work",
                    "Budget draft no label",
                    "other@example.com",
                    MailReminderKind.FollowUp,
                    DateTimeOffset.UtcNow.AddDays(2),
                    "Follow up",
                    CancellationToken.None);
                await reminders.SaveAsync(
                    "msg-work-archived",
                    "acct-work",
                    "Budget archived",
                    "finance@example.com",
                    MailReminderKind.FollowUp,
                    DateTimeOffset.UtcNow.AddDays(2),
                    "Follow up",
                    CancellationToken.None);
            }

            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                var wrapped = SavedSearchStoreProxy.Wrap(store, onSearchAsync);
                var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
                viewModel = CreateViewModel(services, wrapped, actorBinding);
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            return new SavedSearchProxyFixture(rootDirectory, services, viewModel);
        }

        private static async Task SeedExtraWorkMessageAsync(
            ILocalMailStore store,
            string messageId,
            string folderId,
            string subject,
            string from,
            string uid)
        {
            var message = new MailMessage(
                Summary: new MailMessageSummary(
                    Id: messageId,
                    AccountId: "acct-work",
                    FolderId: folderId,
                    From: from,
                    To: ["work@example.com"],
                    Cc: [],
                    Subject: subject,
                    BodyPreview: subject,
                    Date: new DateTimeOffset(DateTime.Today.AddHours(9)),
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: $"thread-{messageId}",
                    ProviderMessageId: uid),
                PlainTextBody: subject,
                HtmlBody: $"<p>{subject}</p>",
                Parts: [new MimePart("text/plain", null, subject.Length, $"parts/{messageId}.txt")],
                Attachments: [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
        }

        private static async Task SeedAccountAsync(
            AccountConfigurationStore configuration,
            ILocalMailStore store,
            string accountId,
            string displayName,
            string email,
            string messageId,
            string subject,
            string from,
            string body,
            string uid)
        {
            var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            try
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: displayName,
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

                var inboxId = $"{accountId}-inbox";
                var archiveId = $"{accountId}-archive";
                await store.UpsertAccountAsync(
                    new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
                await store.UpsertFoldersAsync(
                    [
                        new MailFolder(inboxId, issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                        new MailFolder(archiveId, issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                    ],
                    CancellationToken.None);

                var message = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: messageId,
                        AccountId: issued.AccountId,
                        FolderId: inboxId,
                        From: from,
                        To: [email],
                        Cc: [],
                        Subject: subject,
                        BodyPreview: body,
                        Date: new DateTimeOffset(DateTime.Today.AddHours(10)),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{messageId}",
                        ProviderMessageId: uid),
                    PlainTextBody: body,
                    HtmlBody: $"<p>{body}</p>",
                    Parts: [new MimePart("text/plain", null, body.Length, $"parts/{messageId}.txt")],
                    Attachments: [],
                    IsBodyTruncated: false);
                await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    messageId,
                    new MemoryStream(Encoding.UTF8.GetBytes($"From: {from}\r\nTo: {email}\r\nSubject: {subject}\r\n\r\n{body}")),
                    CancellationToken.None);
            }
            finally
            {
                await owner.DisposeAsync();
            }
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ISavedSearchCompositeStore store,
            StatusPresentationActorBinding actorBinding) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                store,
                services.GetRequiredService<IMailCommandService>(),
                store,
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
                services.GetRequiredService<IBackgroundSyncCoordinator>(),
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                attachmentMemoryService: store,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actorBinding);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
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
