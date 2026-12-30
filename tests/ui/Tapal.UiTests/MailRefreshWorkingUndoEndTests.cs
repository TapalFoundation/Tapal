// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.ComponentModel;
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
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class MailRefreshWorkingUndoEndTests
{
    [Fact]
    public async Task Refresh_sync_verified_reload_and_backlog_tail_all_gate_undo_until_complete()
    {
        var syncEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tailEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armingCompleted = false;

        await RefreshUndoFixture.RunAsync(
            onSyncAll: async token =>
            {
                syncEntered.TrySetResult(true);
                await WaitReleaseAsync(releaseSync, token);
                return new Dictionary<string, SyncHealth>();
            },
            onMailWindowRead: async (inner, request, token) =>
            {
                if (armingCompleted)
                {
                    queryEntered.TrySetResult(true);
                    await WaitReleaseAsync(releaseQuery, token);
                }

                return await inner.ReadMailWindowAsync(request, token);
            },
            onBacklogPageRead: async (inner, offset, limit, token) =>
            {
                if (armingCompleted)
                {
                    tailEntered.TrySetResult(true);
                    await WaitReleaseAsync(releaseTail, token);
                }

                return await inner.ListQueuedOperationSummaryPageAsync(offset, limit, token);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    viewModel.SelectedMessage = Assert.Single(viewModel.Messages, m => m.Id == "fixture-001");
                    return viewModel.ArchiveCommand.ExecuteAsync(null);
                });
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));
                var settleDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (DateTimeOffset.UtcNow < settleDeadline)
                {
                    if (await fixture.OnActorAsync(() => viewModel.MailLoading.IsReady))
                    {
                        break;
                    }
                    await Task.Delay(15);
                }

                armingCompleted = true;
                var refreshTask = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));

                await syncEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await fixture.OnActorAsync(() =>
                {
                    Assert.False(viewModel.CanUndoMessage);
                    Assert.False(viewModel.UndoCommand.CanExecute(null));
                });
                releaseSync.TrySetResult(true);

                await queryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                releaseQuery.TrySetResult(true);

                await tailEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                releaseTail.TrySetResult(true);

                await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    Assert.True(viewModel.CanUndoMessage);
                    return viewModel.UndoCommand.ExecuteAsync(null);
                });
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
            });
    }

    [Fact]
    public async Task Overlapping_refresh_and_faulted_producer_retirement_preserve_undo_ownership()
    {
        var syncCall = 0;
        var sync1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await RefreshUndoFixture.RunAsync(
            onSyncAll: async token =>
            {
                var call = Interlocked.Increment(ref syncCall);
                if (call == 1)
                {
                    sync1Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync1, token);
                    return new Dictionary<string, SyncHealth>();
                }

                if (call == 2)
                {
                    sync2Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync2, token);
                    return new Dictionary<string, SyncHealth>();
                }

                throw new InvalidOperationException("Simulated sync failure on third refresh.");
            },
            onMailWindowRead: null,
            onBacklogPageRead: null,
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    viewModel.SelectedMessage = Assert.Single(viewModel.Messages, m => m.Id == "fixture-001");
                    return viewModel.ArchiveCommand.ExecuteAsync(null);
                });
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                var refresh1 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var refresh2 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                releaseSync1.TrySetResult(true);
                try { await refresh1.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }

                // Older Refresh 1 finishing must NOT re-enable Undo while Refresh 2 is active.
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));

                releaseSync2.TrySetResult(true);
                await refresh2.WaitAsync(TimeSpan.FromSeconds(5));
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                // Faulted Refresh 3 retires cleanly and preserves existing Undo capability.
                try
                {
                    await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                }
                catch (InvalidOperationException)
                {
                }
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));
            });
    }

    [Fact]
    public async Task Refresh_undo_respects_headless_actor_affinity_search_scope_and_notification_faults()
    {
        var faultOnCanUndo = false;
        var observedFaultCount = 0;
        var syncInvocationCount = 0;

        await RefreshUndoFixture.RunAsync(
            onSyncAll: _ =>
            {
                Interlocked.Increment(ref syncInvocationCount);
                return Task.FromResult<IReadOnlyDictionary<string, SyncHealth>>(new Dictionary<string, SyncHealth>());
            },
            onMailWindowRead: null,
            onBacklogPageRead: null,
            async fixture =>
            {
                var viewModel = fixture.ViewModel;

                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    viewModel.SearchText = "Refresh";
                    return viewModel.SearchCommand.ExecuteAsync(null);
                });
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    viewModel.SelectedMessage = Assert.Single(viewModel.Messages, m => m.Id == "fixture-001");
                    return viewModel.ArchiveCommand.ExecuteAsync(null);
                });
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                // Off-actor Undo call refuses strictly via actor affinity without restoring the moved message.
                await Task.Run(async () =>
                {
                    await viewModel.UndoCommand.ExecuteAsync(null);
                });
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));
                var storeAfterOffActor = fixture.Services.GetRequiredService<ILocalMailStore>();
                var stillArchived = Assert.IsType<MailMessage>(
                    await storeAfterOffActor.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-archive", stillArchived.Summary.FolderId);
                Assert.Equal(0, Volatile.Read(ref syncInvocationCount));

                PropertyChangedEventHandler faultHandler = (_, args) =>
                {
                    if (args.PropertyName == nameof(viewModel.CanUndoMessage) && faultOnCanUndo)
                    {
                        Interlocked.Increment(ref observedFaultCount);
                        throw new InvalidOperationException("Simulated CanUndoMessage listener failure.");
                    }
                };
                await fixture.OnActorAsync(() =>
                {
                    Assert.True(viewModel.CanUndoMessage);
                    viewModel.PropertyChanged += faultHandler;
                    faultOnCanUndo = true;
                });
                try
                {
                    await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                }
                finally
                {
                    await fixture.OnActorAsync(() =>
                    {
                        faultOnCanUndo = false;
                        viewModel.PropertyChanged -= faultHandler;
                    });
                }

                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    Assert.True(observedFaultCount >= 1);
                    Assert.True(viewModel.CanUndoMessage);
                    return viewModel.UndoCommand.ExecuteAsync(null);
                });
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
            });
    }

    [Fact]
    public async Task Refresh_null_selected_account_resolves_to_first_configured_account_postimage_and_gates_undo()
    {
        var phase = 0;
        var sync1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tail1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var sync2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tail2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await RefreshUndoFixture.RunExtendedAsync(
            seedWorkAccount: false,
            seedSecondAccount: false,
            onSyncAll: async cancellationToken =>
            {
                var current = Interlocked.Increment(ref phase);
                if (current == 1)
                {
                    sync1Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync1, cancellationToken);
                }
                else if (current == 2)
                {
                    sync2Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync2, cancellationToken);
                }

                return new Dictionary<string, SyncHealth>();
            },
            onMailWindowRead: async (reader, request, cancellationToken) =>
            {
                var result = await reader.ReadMailWindowAsync(request, cancellationToken);
                if (Volatile.Read(ref phase) == 1 && !query1Entered.Task.IsCompleted)
                {
                    query1Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseQuery1, cancellationToken);
                }
                else if (Volatile.Read(ref phase) == 2 && !query2Entered.Task.IsCompleted)
                {
                    query2Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseQuery2, cancellationToken);
                }

                return result;
            },
            onListUnifiedInbox: async (query, page, cancellationToken) =>
            {
                var result = await query.ListUnifiedInboxAsync(page, cancellationToken);
                if (Volatile.Read(ref phase) == 1 && !query1Entered.Task.IsCompleted)
                {
                    query1Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseQuery1, cancellationToken);
                }
                else if (Volatile.Read(ref phase) == 2 && !query2Entered.Task.IsCompleted)
                {
                    query2Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseQuery2, cancellationToken);
                }

                return result;
            },
            onBacklogPageRead: async (store, offset, limit, cancellationToken) =>
            {
                var page = await store.ListQueuedOperationSummaryPageAsync(offset, limit, cancellationToken);
                if (Volatile.Read(ref phase) == 1 && !tail1Entered.Task.IsCompleted)
                {
                    tail1Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseTail1, cancellationToken);
                }
                else if (Volatile.Read(ref phase) == 2 && !tail2Entered.Task.IsCompleted)
                {
                    tail2Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseTail2, cancellationToken);
                }

                return page;
            },
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    Assert.False(viewModel.HasRealAccounts);
                    Assert.Equal("unified", viewModel.SelectedAccount?.Id);
                    viewModel.SelectedAccount = null;
                    viewModel.SelectedFolder = null;
                    Assert.Null(viewModel.SelectedAccount);
                    Assert.Null(viewModel.SelectedFolder);
                });

                var config = fixture.Services.GetRequiredService<AccountConfigurationStore>();
                var mailStore = fixture.Services.GetRequiredService<ILocalMailStore>();
                await RefreshUndoFixture.SeedAdditionalImapAccountAsync(
                    config, mailStore, "fixture-work", "Work", "work@example.com",
                    "fixture-inbox", "fixture-archive", "fixture-001", "Refresh startup postimage mail");

                var firstRefresh = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync1Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                releaseSync1.TrySetResult(true);

                await query1Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                releaseQuery1.TrySetResult(true);

                await tail1Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                releaseTail1.TrySetResult(true);
                await firstRefresh.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.WaitUntilOnActorAsync(() => viewModel.MailLoading.IsReady);

                await fixture.OnActorAsync(() =>
                {
                    Assert.True(viewModel.HasRealAccounts);
                    Assert.NotNull(viewModel.SelectedAccount);
                    Assert.True(viewModel.SelectedAccount!.IsUnified || viewModel.SelectedAccount.Id == "fixture-work");
                    Assert.Contains(viewModel.Accounts, a => a.Id == "fixture-work");
                    var target = Assert.Single(viewModel.Messages);
                    viewModel.SelectedMessage = target;
                });

                await fixture.WaitUntilOnActorAsync(() => viewModel.VisibleSelectedMessage?.Id == "fixture-001");
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ArchiveCommand.ExecuteAsync(null));

                await fixture.WaitUntilOnActorAsync(() => viewModel.CanUndoMessage);
                await fixture.OnActorAsync(() =>
                {
                    Assert.True(viewModel.CanUndoMessage);
                    viewModel.SelectedAccount = null;
                    viewModel.SelectedFolder = null;
                    Assert.Null(viewModel.SelectedAccount);
                });

                var gatedRefresh = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync2Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                releaseSync2.TrySetResult(true);

                await query2Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() =>
                {
                    Assert.NotNull(viewModel.SelectedAccount);
                    Assert.False(viewModel.CanUndoMessage);
                });
                releaseQuery2.TrySetResult(true);

                await tail2Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                releaseTail2.TrySetResult(true);
                await gatedRefresh.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.WaitUntilOnActorAsync(() => viewModel.CanUndoMessage);
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    Assert.True(viewModel.CanUndoMessage);
                    return viewModel.UndoCommand.ExecuteAsync(null);
                });

                var restored = Assert.IsType<MailMessage>(
                    await mailStore.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-inbox", restored.Summary.FolderId);
            });
    }

    [Fact]
    public async Task Refresh_equal_intent_and_account_folder_source_query_aba_supersession_prevent_stale_undo_reenable()
    {
        var call = 0;
        var syncEntered = new ConcurrentDictionary<int, TaskCompletionSource<bool>>();
        var syncRelease = new ConcurrentDictionary<int, TaskCompletionSource<bool>>();
        for (var i = 1; i <= 12; i++)
        {
            syncEntered[i] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            syncRelease[i] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        await RefreshUndoFixture.RunExtendedAsync(
            seedWorkAccount: true,
            seedSecondAccount: true,
            useLiveUiActor: true,
            onSyncAll: async cancellationToken =>
            {
                var current = Interlocked.Increment(ref call);
                if (syncEntered.TryGetValue(current, out var entered))
                {
                    entered.TrySetResult(true);
                }

                if (syncRelease.TryGetValue(current, out var release))
                {
                    await WaitReleaseAsync(release, cancellationToken);
                }

                return new Dictionary<string, SyncHealth>();
            },
            onMailWindowRead: null,
            onBacklogPageRead: null,
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    var work = Assert.Single(viewModel.Accounts, a => a.Id == "fixture-work");
                    viewModel.SelectedAccount = work;
                });
                await fixture.WaitUntilOnActorAsync(() =>
                    viewModel.SelectedAccount?.Id == "fixture-work" && viewModel.Messages.Count == 1);
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    var message = Assert.Single(viewModel.Messages);
                    viewModel.SelectedMessage = message;
                    return viewModel.ArchiveCommand.ExecuteAsync(null);
                });

                // 1) Equal-intent supersession: identical Refresh 2 overlaps active Refresh 1.
                var r1 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[1].Task.WaitAsync(TimeSpan.FromSeconds(10));
                var r2 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[2].Task.WaitAsync(TimeSpan.FromSeconds(10));

                syncRelease[1].TrySetResult(true);
                await r1.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));

                syncRelease[2].TrySetResult(true);
                await r2.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                // 2) Account ABA: Refresh 3 on work -> switch personal -> work -> Refresh 4.
                var r3 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[3].Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() =>
                {
                    var work = Assert.Single(viewModel.Accounts, a => a.Id == "fixture-work");
                    var personal = Assert.Single(viewModel.Accounts, a => a.Id == "fixture-personal");
                    viewModel.SelectedAccount = personal;
                    viewModel.SelectedAccount = work;
                });
                var r4 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[4].Task.WaitAsync(TimeSpan.FromSeconds(10));
                syncRelease[3].TrySetResult(true);
                await r3.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                syncRelease[4].TrySetResult(true);
                await r4.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                // 3) Folder ABA: Refresh 5 on Inbox -> Archive -> Inbox -> Refresh 6.
                var r5 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[5].Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() =>
                {
                    var inbox = Assert.Single(viewModel.Folders, f => f.Id == "fixture-inbox");
                    var archive = Assert.Single(viewModel.Folders, f => f.Id == "fixture-archive");
                    viewModel.SelectedFolder = archive;
                    viewModel.SelectedFolder = inbox;
                });
                var r6 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[6].Task.WaitAsync(TimeSpan.FromSeconds(10));
                syncRelease[5].TrySetResult(true);
                await r5.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                syncRelease[6].TrySetResult(true);
                await r6.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                // 4) Source ABA: Refresh 7 -> Unread source -> null -> Refresh 8.
                var r7 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[7].Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() =>
                {
                    var unreadSource = viewModel.MailboxSources.FirstOrDefault(s => s.FilterKind == MailboxSourceFilterKind.Unread);
                    if (unreadSource is not null)
                    {
                        viewModel.SelectedMailboxSource = unreadSource;
                        viewModel.SelectedMailboxSource = null;
                    }
                    else
                    {
                        viewModel.SearchText = "source-aba";
                        viewModel.SearchText = string.Empty;
                    }
                });
                var r8 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[8].Task.WaitAsync(TimeSpan.FromSeconds(10));
                syncRelease[7].TrySetResult(true);
                await r7.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                syncRelease[8].TrySetResult(true);
                await r8.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                // 5) Query ABA: Refresh 9 -> "alpha" -> "" -> Refresh 10.
                var r9 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[9].Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() =>
                {
                    viewModel.SearchText = "alpha";
                    viewModel.SearchText = string.Empty;
                });
                var r10 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await syncEntered[10].Task.WaitAsync(TimeSpan.FromSeconds(10));
                syncRelease[9].TrySetResult(true);
                await r9.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                syncRelease[10].TrySetResult(true);
                await r10.WaitAsync(TimeSpan.FromSeconds(10));

                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    Assert.True(viewModel.CanUndoMessage);
                    return viewModel.UndoCommand.ExecuteAsync(null);
                });

                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                var restored = Assert.IsType<MailMessage>(
                    await store.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-inbox", restored.Summary.FolderId);
            });
    }

    [Fact]
    public async Task Refresh_capacity_held_closed_entered_unreceived_cancellation_and_retirement_failure_preserve_undo()
    {
        var syncCall = 0;
        var nonOverlapRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nonOverlapEnteredTcs = Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var overlapRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlapEnteredTcs = Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var cancelTestMode = false;
        var throwTailMode = false;

        await RefreshUndoFixture.RunExtendedAsync(
            seedWorkAccount: true,
            seedSecondAccount: true,
            useLiveUiActor: true,
            onSyncAll: async cancellationToken =>
            {
                var current = Interlocked.Increment(ref syncCall);
                if (current <= 4)
                {
                    nonOverlapEnteredTcs[current - 1].TrySetResult(true);
                    await nonOverlapRelease.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    return new Dictionary<string, SyncHealth>();
                }

                if (current <= 8)
                {
                    overlapEnteredTcs[current - 5].TrySetResult(true);
                    await overlapRelease.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    return new Dictionary<string, SyncHealth>();
                }

                if (Volatile.Read(ref cancelTestMode))
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                return new Dictionary<string, SyncHealth>();
            },
            onMailWindowRead: null,
            onBacklogPageRead: async (store, offset, limit, cancellationToken) =>
            {
                if (Volatile.Read(ref throwTailMode))
                {
                    throw new InvalidOperationException("Simulated backlog retirement tail failure.");
                }

                return await store.ListQueuedOperationSummaryPageAsync(offset, limit, cancellationToken);
            },
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                await fixture.OnActorAsync(() =>
                {
                    var work = Assert.Single(viewModel.Accounts, a => a.Id == "fixture-work");
                    viewModel.SelectedAccount = work;
                });
                await fixture.WaitUntilOnActorAsync(() =>
                    viewModel.SelectedAccount?.Id == "fixture-work" && viewModel.Messages.Count == 1);
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    var message = Assert.Single(viewModel.Messages);
                    viewModel.SelectedMessage = message;
                    return viewModel.ArchiveCommand.ExecuteAsync(null);
                });

                // Subcase A: 4 non-overlapping refreshes (on personal account) saturate capacity -> 5th on work hits CapacityHeld.
                var nonOverlapTasks = new List<Task>();
                await fixture.OnActorAsync(() =>
                {
                    var personal = Assert.Single(viewModel.Accounts, a => a.Id == "fixture-personal");
                    viewModel.SelectedAccount = personal;
                });
                await fixture.WaitUntilOnActorAsync(() =>
                    viewModel.SelectedAccount?.Id == "fixture-personal" && !viewModel.MailLoading.IsLoading);
                for (var i = 0; i < 4; i++)
                {
                    nonOverlapTasks.Add(await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null)));
                    await nonOverlapEnteredTcs[i].Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                await fixture.OnActorAsync(() =>
                {
                    var work = Assert.Single(viewModel.Accounts, a => a.Id == "fixture-work");
                    viewModel.SelectedAccount = work;
                    Assert.True(viewModel.CanUndoMessage);
                });

                var capacityHeldOnWork = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await capacityHeldOnWork.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));
                nonOverlapRelease.TrySetResult(true);
                try
                {
                    await Task.WhenAll(nonOverlapTasks).WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException)
                {
                }

                // Subcase B: 4 OVERLAPPING refreshes on fixture-work saturate capacity -> 5th hits CapacityHeld; Undo must remain blocked until 1..4 retire.
                await fixture.WaitUntilOnActorAsync(() =>
                    viewModel.SelectedAccount?.Id == "fixture-work" && !viewModel.MailLoading.IsLoading);
                var overlapTasks = new List<Task>();
                for (var i = 0; i < 4; i++)
                {
                    overlapTasks.Add(await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null)));
                    await overlapEnteredTcs[i].Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));

                var fifthCapacityHeld = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fifthCapacityHeld.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));

                overlapRelease.TrySetResult(true);
                try
                {
                    await Task.WhenAll(overlapTasks).WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException)
                {
                }

                await fixture.WaitUntilOnActorAsync(() => viewModel.CanUndoMessage);

                // Subcase C: Cancellation and tail retirement failure preserve original archive work & Undo availability.
                Volatile.Write(ref cancelTestMode, true);
                var canceledRefresh = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                try
                {
                    await canceledRefresh.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException)
                {
                }

                Volatile.Write(ref cancelTestMode, false);
                Volatile.Write(ref throwTailMode, true);
                var tailFaultRefresh = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await Assert.ThrowsAsync<InvalidOperationException>(() => tailFaultRefresh.WaitAsync(TimeSpan.FromSeconds(10)));
                Volatile.Write(ref throwTailMode, false);

                var archivedBeforeUndo = Assert.IsType<MailMessage>(
                    await store.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-archive", archivedBeforeUndo.Summary.FolderId);

                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    Assert.True(viewModel.CanUndoMessage);
                    return viewModel.UndoCommand.ExecuteAsync(null);
                });

                var restored = Assert.IsType<MailMessage>(
                    await store.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-inbox", restored.Summary.FolderId);
            });
    }

    [Fact]
    public async Task Undo_preparation_and_restore_reentry_with_refresh_join_cleanly_without_corruption()
    {
        var interceptRead = false;
        var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreCalls = 0;
        var restoreEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRestore = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var syncPhase = 0;
        var sync1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await RefreshUndoFixture.RunExtendedAsync(
            seedWorkAccount: true,
            seedSecondAccount: false,
            onSyncAll: async cancellationToken =>
            {
                var current = Interlocked.Increment(ref syncPhase);
                if (current == 1)
                {
                    sync1Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync1, cancellationToken);
                }
                else if (current == 2)
                {
                    sync2Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync2, cancellationToken);
                }

                return new Dictionary<string, SyncHealth>();
            },
            onMailWindowRead: null,
            onBacklogPageRead: null,
            onReadMessage: async (queryService, messageId, cancellationToken) =>
            {
                if (Volatile.Read(ref interceptRead) && messageId == "fixture-001")
                {
                    Volatile.Write(ref interceptRead, false);
                    readEntered.TrySetResult(true);
                    await WaitReleaseAsync(releaseRead, cancellationToken);
                }

                return await queryService.ReadMessageAsync(messageId, cancellationToken);
            },
            onRestoreCommand: async (inner, method, args) =>
            {
                if (method.Name == nameof(IMailCommandService.CancelPendingOriginalImapMoveAndRestoreWithEffectAsync) ||
                    (method.Name == nameof(IMailCommandService.MoveMessageToFolderWithEffectAsync) &&
                     args is not null && args.Length >= 3 && string.Equals(args[2]?.ToString(), "fixture-inbox", StringComparison.Ordinal)))
                {
                    Interlocked.Increment(ref restoreCalls);
                    restoreEntered.TrySetResult(true);
                    await WaitReleaseAsync(releaseRestore, CancellationToken.None);
                }

                var task = (Task<MessageMoveEffectResult>)method.Invoke(inner, args)!;
                return await task;
            },
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    var message = Assert.Single(viewModel.Messages);
                    viewModel.SelectedMessage = message;
                    return viewModel.ArchiveCommand.ExecuteAsync(null);
                });

                // Phase 1: Start Undo and inject Refresh during Undo preparation (ReadMessageAsync).
                Volatile.Write(ref interceptRead, true);
                var prepUndoTask = await fixture.OnActorAsync(() => viewModel.UndoCommand.ExecuteAsync(null));
                await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                var reentryRefresh1 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync1Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                releaseRead.TrySetResult(true);
                await prepUndoTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, Volatile.Read(ref restoreCalls));

                releaseSync1.TrySetResult(true);
                await reentryRefresh1.WaitAsync(TimeSpan.FromSeconds(10));

                var stillArchived = Assert.IsType<MailMessage>(
                    await store.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-archive", stillArchived.Summary.FolderId);

                // Phase 2: Enter Undo restore and trigger Refresh while entered restore is active.
                var restoreUndoTask = await fixture.OnActorAsync(() =>
                {
                    Assert.True(viewModel.CanUndoMessage);
                    return viewModel.UndoCommand.ExecuteAsync(null);
                });
                await restoreEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                var reentryRefresh2 = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync2Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                releaseRestore.TrySetResult(true);
                await restoreUndoTask.WaitAsync(TimeSpan.FromSeconds(10));
                releaseSync2.TrySetResult(true);
                await reentryRefresh2.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.Equal(1, Volatile.Read(ref restoreCalls));
                var restored = Assert.IsType<MailMessage>(
                    await store.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-inbox", restored.Summary.FolderId);
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
            });
    }

    [Fact]
    public async Task Refresh_undo_unified_saved_account_scope_and_unrelated_account_or_undo_families()
    {
        var call = 0;
        var sync1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync3Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await RefreshUndoFixture.RunExtendedAsync(
            seedWorkAccount: true,
            seedSecondAccount: true,
            useLiveUiActor: true,
            onSyncAll: async cancellationToken =>
            {
                var current = Interlocked.Increment(ref call);
                if (current == 1)
                {
                    sync1Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync1, cancellationToken);
                }
                else if (current == 2)
                {
                    sync2Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync2, cancellationToken);
                }
                else if (current == 3)
                {
                    sync3Entered.TrySetResult(true);
                    await WaitReleaseAsync(releaseSync3, cancellationToken);
                }

                return new Dictionary<string, SyncHealth>();
            },
            onMailWindowRead: null,
            onBacklogPageRead: null,
            beforeInitialize: async services =>
            {
                var mailStore = services.GetRequiredService<ILocalMailStore>();
                var accounts = await mailStore.ListAccountsAsync(CancellationToken.None);
                var workAccount = Assert.Single(accounts, a => a.Id == "fixture-work");
                var definition = new SavedSearchDefinition(
                    Id: "ss-work-refresh-undo",
                    Name: "Work Refresh Undo",
                    SearchText: "Refresh",
                    From: string.Empty,
                    To: string.Empty,
                    After: string.Empty,
                    Before: string.Empty,
                    FolderId: null,
                    FolderName: null,
                    LabelId: null,
                    LabelName: null,
                    UnreadOnly: false,
                    FlaggedOnly: false,
                    HasAttachments: false)
                {
                    Importance = MailSearchImportance.Any,
                    VipContactsOnly = false,
                    AccountScope = new SavedSearchAccountScope(
                        workAccount.Id,
                        workAccount.AccountIncarnationId!,
                        workAccount.DisplayName)
                };
                await services.GetRequiredService<SavedSearchStore>().SaveAsync([definition], CancellationToken.None);
            },
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(() =>
                {
                    var work = Assert.Single(viewModel.Accounts, a => a.Id == "fixture-work");
                    viewModel.SelectedAccount = work;
                });
                await fixture.WaitUntilOnActorAsync(() =>
                    viewModel.SelectedAccount?.Id == "fixture-work" && viewModel.Messages.Count == 1);
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    var message = Assert.Single(viewModel.Messages);
                    viewModel.SelectedMessage = message;
                    return viewModel.ArchiveCommand.ExecuteAsync(null);
                });

                // 1) Unified Inbox scope overlaps fixture-work Inbox->Archive move.
                await fixture.OnActorAsync(() =>
                {
                    var unified = Assert.Single(viewModel.Accounts, a => a.IsUnified);
                    viewModel.SelectedAccount = unified;
                });
                var unifiedRefresh = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync1Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() => Assert.False(viewModel.CanUndoMessage));
                releaseSync1.TrySetResult(true);
                await unifiedRefresh.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.WaitUntilOnActorAsync(() => viewModel.CanUndoMessage);

                // 2) Saved-account scope for fixture-work overlaps fixture-work Undo.
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    var workSearch = Assert.Single(viewModel.SavedSearches, s => s.Name == "Work Refresh Undo");
                    viewModel.SelectedSavedSearch = workSearch;
                    return viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
                });
                var scopedRefresh = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync2Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(() =>
                {
                    Assert.False(viewModel.CanUndoMessage);
                    Assert.False(viewModel.CanUndoOriginalMailRulesMoves);
                    Assert.False(viewModel.CanUndoDailyBriefCorrection);
                });
                releaseSync2.TrySetResult(true);
                await scopedRefresh.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.WaitUntilOnActorAsync(() => viewModel.CanUndoMessage);

                // 3) Unrelated account (fixture-personal) Refresh does NOT block fixture-work Undo.
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Null(viewModel.ActiveSavedSearchAccountScope);
                    var personal = Assert.Single(viewModel.Accounts, a => a.Id == "fixture-personal");
                    viewModel.SelectedAccount = personal;
                    Assert.True(viewModel.CanUndoMessage);
                });
                await fixture.WaitUntilOnActorAsync(() =>
                    viewModel.SelectedAccount?.Id == "fixture-personal" && !viewModel.MailLoading.IsLoading);
                var personalRefresh = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await sync3Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    Assert.True(viewModel.CanUndoMessage);
                    return viewModel.UndoCommand.ExecuteAsync(null);
                });
                releaseSync3.TrySetResult(true);
                await personalRefresh.WaitAsync(TimeSpan.FromSeconds(10));

                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                var restored = Assert.IsType<MailMessage>(
                    await store.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-inbox", restored.Summary.FolderId);
            });
    }

    [Fact]
    public async Task Refresh_undo_rejects_detached_or_null_actor_handles_per_notice_errors_and_joins_dispose_cleanly()
    {
        // 1) Null-actor / detached construction never falls back to an unowned UI thread.
        await RefreshUndoFixture.RunExtendedAsync(
            seedWorkAccount: true,
            seedSecondAccount: false,
            bindStatusActor: false,
            onSyncAll: _ => Task.FromResult<IReadOnlyDictionary<string, SyncHealth>>(new Dictionary<string, SyncHealth>()),
            onMailWindowRead: null,
            onBacklogPageRead: null,
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await Task.Run(async () =>
                {
                    Assert.False(viewModel.CanUndoMessage);
                    await viewModel.RefreshCommand.ExecuteAsync(null);
                    await viewModel.UndoCommand.ExecuteAsync(null);
                }).WaitAsync(TimeSpan.FromSeconds(10));
            });

        // 2) Per-notice reentry/errors across Refresh+Undo transitions and DisposeAsync during active Refresh+Undo.
        var syncCall = 0;
        var activeRefreshEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActiveRefresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeReadEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActiveRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptRead = false;

        await RefreshUndoFixture.RunExtendedAsync(
            seedWorkAccount: true,
            seedSecondAccount: false,
            actorPendingCapacity: 4,
            bindStatusActor: true,
            onSyncAll: async cancellationToken =>
            {
                var current = Interlocked.Increment(ref syncCall);
                if (current == 2)
                {
                    activeRefreshEntered.TrySetResult(true);
                    await WaitReleaseAsync(releaseActiveRefresh, cancellationToken);
                }

                return new Dictionary<string, SyncHealth>();
            },
            onMailWindowRead: null,
            onBacklogPageRead: null,
            onReadMessage: async (queryService, messageId, cancellationToken) =>
            {
                if (Volatile.Read(ref interceptRead) && messageId == "fixture-001")
                {
                    Volatile.Write(ref interceptRead, false);
                    activeReadEntered.TrySetResult(true);
                    await WaitReleaseAsync(releaseActiveRead, cancellationToken);
                }

                return await queryService.ReadMessageAsync(messageId, cancellationToken);
            },
            body: async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.ExecuteCommandOnActorAsync(() =>
                {
                    var message = Assert.Single(viewModel.Messages);
                    viewModel.SelectedMessage = message;
                    return viewModel.ArchiveCommand.ExecuteAsync(null);
                });

                var noticeCount = 0;
                PropertyChangedEventHandler handler = (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.CanUndoMessage) &&
                        Interlocked.Increment(ref noticeCount) <= 5)
                    {
                        _ = viewModel.CanUndoMessage;
                        viewModel.SearchText = $"reentry-{noticeCount}";
                        throw new InvalidOperationException($"Simulated per-notice failure #{noticeCount}");
                    }
                };
                viewModel.PropertyChanged += handler;
                try
                {
                    await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                }
                finally
                {
                    viewModel.PropertyChanged -= handler;
                }

                Assert.True(Volatile.Read(ref noticeCount) >= 2);
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                await Task.Run(() => viewModel.UndoCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));
                var storeAfterOffActor = fixture.Services.GetRequiredService<ILocalMailStore>();
                var offActorArchived = Assert.IsType<MailMessage>(
                    await storeAfterOffActor.ReadMessageAsync("fixture-001", CancellationToken.None));
                Assert.Equal("fixture-archive", offActorArchived.Summary.FolderId);

                await Task.Run(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() => Assert.True(viewModel.CanUndoMessage));

                Volatile.Write(ref interceptRead, true);
                var activeUndo = await fixture.OnActorAsync(() => viewModel.UndoCommand.ExecuteAsync(null));
                await activeReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                var activeRefresh = await fixture.OnActorAsync(() => viewModel.RefreshCommand.ExecuteAsync(null));
                await activeRefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                var disposeStarted = await fixture.OnActorAsync(() => viewModel.DisposeAsync().AsTask());
                releaseActiveRead.TrySetResult(true);
                releaseActiveRefresh.TrySetResult(true);

                await disposeStarted.WaitAsync(TimeSpan.FromSeconds(10));
                try
                {
                    await Task.WhenAll(activeUndo, activeRefresh).WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException)
                {
                }

                fixture.Actor.StopNormalAdmission();
                Assert.Equal(
                    StatusActorAdmission.Closed,
                    fixture.Actor.TrySubmitNormal(() => { }).Admission);
            });
    }

    private static async Task WaitReleaseAsync(TaskCompletionSource<bool> release, CancellationToken token)
    {
        using var reg = token.Register(() => release.TrySetCanceled(token));
        await release.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
    }

    private sealed class ControlledSyncCoordinator(
        Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>> onSyncAll) : IBackgroundSyncCoordinator
    {
        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
            new ConcurrentDictionary<string, SyncHealth>();

        public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null));

        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
            onSyncAll(cancellationToken);

        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    public interface ICompositeTestMailStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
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
        IProviderContentPublicationRecoveryStore,
        IProviderContentAbandonmentStore,
        IProviderCommittedOriginalVerificationStore,
        ILocalJournalInitialMailSourceStore,
        IAccountRemovalGenerationStore,
        IProviderAccountWriterStore
    {
    }

    public class StoreTailProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private IMailQueryWindowService? innerWindow;
        private IMailQueryService? innerQuery;
        private Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onMailWindowRead;
        private Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onPage;
        private Func<IMailQueryService, string, CancellationToken, Task<MailMessage?>>? onReadMessage;
        private Func<IMailQueryService, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListUnifiedInbox;

        public static ICompositeTestMailStore Wrap(
            ILocalMailStore inner,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onMailWindowRead,
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onPage,
            Func<IMailQueryService, string, CancellationToken, Task<MailMessage?>>? onReadMessage = null,
            Func<IMailQueryService, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListUnifiedInbox = null)
        {
            var wrapped = Create<ICompositeTestMailStore, StoreTailProxy>();
            var proxy = (StoreTailProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.innerWindow = inner as IMailQueryWindowService;
            proxy.innerQuery = inner as IMailQueryService;
            proxy.onMailWindowRead = onMailWindowRead;
            proxy.onPage = onPage;
            proxy.onReadMessage = onReadMessage;
            proxy.onListUnifiedInbox = onListUnifiedInbox;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IMailQueryWindowService.ReadMailWindowAsync) &&
                onMailWindowRead is not null &&
                innerWindow is not null &&
                args is [MailQueryWindowRequest windowRequest, CancellationToken windowToken])
            {
                return onMailWindowRead(innerWindow, windowRequest, windowToken);
            }

            if (targetMethod.Name == nameof(IMailQueryService.ListUnifiedInboxAsync) &&
                onListUnifiedInbox is not null &&
                innerQuery is not null &&
                args is [PageRequest listPage, CancellationToken listToken])
            {
                return onListUnifiedInbox(innerQuery, listPage, listToken);
            }

            if (targetMethod.Name == nameof(ILocalMailStore.ListQueuedOperationSummaryPageAsync) &&
                onPage is not null &&
                args is [long offset, int limit, CancellationToken token])
            {
                return onPage(inner, offset, limit, token);
            }

            if (targetMethod.Name == nameof(IMailQueryService.ReadMessageAsync) &&
                onReadMessage is not null &&
                innerQuery is not null &&
                args is [string messageId, CancellationToken readToken])
            {
                return onReadMessage(innerQuery, messageId, readToken);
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

    public class MailCommandProxy : DispatchProxy
    {
        private IMailCommandService inner = null!;
        private Func<IMailCommandService, MethodInfo, object?[]?, Task<MessageMoveEffectResult>>? onRestoreCommand;

        public static IMailCommandService Wrap(
            IMailCommandService inner,
            Func<IMailCommandService, MethodInfo, object?[]?, Task<MessageMoveEffectResult>> onRestoreCommand)
        {
            var wrapped = Create<IMailCommandService, MailCommandProxy>();
            var proxy = (MailCommandProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.onRestoreCommand = onRestoreCommand;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (onRestoreCommand is not null &&
                (targetMethod.Name == nameof(IMailCommandService.CancelPendingOriginalImapMoveAndRestoreWithEffectAsync) ||
                 targetMethod.Name == nameof(IMailCommandService.MoveMessageToFolderWithEffectAsync)))
            {
                return onRestoreCommand(inner, targetMethod, args);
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

    private sealed class RefreshUndoFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor? actor;
        private readonly bool bindStatusActor;
        private readonly bool useLiveUiActor;

        private RefreshUndoFixture(
            string rootDirectory,
            ServiceProvider services,
            StatusPresentationHeadlessActor? actor,
            MainWindowViewModel viewModel,
            bool bindStatusActor,
            bool useLiveUiActor)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            this.actor = actor;
            ViewModel = viewModel;
            this.bindStatusActor = bindStatusActor;
            this.useLiveUiActor = useLiveUiActor;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public StatusPresentationHeadlessActor Actor => actor!;

        public Task OnActorAsync(Action action) =>
            useLiveUiActor
                ? TestLiveUiDispatcher.InvokeAsync<bool>(() => { action(); return true; })
                : ExecuteOnActorAsync(actor!, () => { action(); return true; });

        public Task<T> OnActorAsync<T>(Func<T> action) =>
            useLiveUiActor
                ? TestLiveUiDispatcher.InvokeAsync<T>(action)
                : ExecuteOnActorAsync(actor!, action);

        public async Task ExecuteCommandOnActorAsync(Func<Task> commandFactory)
        {
            if (useLiveUiActor)
            {
                var liveExecution = await TestLiveUiDispatcher.InvokeAsync<Task>(commandFactory);
                await liveExecution;
                return;
            }

            var execution = await ExecuteOnActorAsync(actor!, commandFactory);
            await execution;
        }

        public async Task WaitUntilOnActorAsync(Func<bool> condition, int timeoutSeconds = 5)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (await OnActorAsync(condition))
                {
                    return;
                }

                await Task.Delay(15);
            }

            Assert.True(await OnActorAsync(condition));
        }

        public static async Task RunAsync(
            Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>> onSyncAll,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onMailWindowRead,
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onBacklogPageRead,
            Func<RefreshUndoFixture, Task> body)
        {
            await using var fixture = await CreateAsync(onSyncAll, onMailWindowRead, onBacklogPageRead);
            await body(fixture);
        }

        public static async Task RunExtendedAsync(
            bool seedWorkAccount,
            bool seedSecondAccount,
            Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>> onSyncAll,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onMailWindowRead,
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onBacklogPageRead,
            Func<RefreshUndoFixture, Task> body,
            int actorPendingCapacity = 16,
            bool bindStatusActor = true,
            Func<IMailQueryService, string, CancellationToken, Task<MailMessage?>>? onReadMessage = null,
            Func<IMailCommandService, MethodInfo, object?[]?, Task<MessageMoveEffectResult>>? onRestoreCommand = null,
            Func<ServiceProvider, Task>? beforeInitialize = null,
            bool useLiveUiActor = false,
            Func<IMailQueryService, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListUnifiedInbox = null)
        {
            await using var fixture = await CreateExtendedAsync(
                seedWorkAccount, seedSecondAccount, actorPendingCapacity, bindStatusActor,
                onSyncAll, onMailWindowRead, onBacklogPageRead, onReadMessage, onRestoreCommand,
                beforeInitialize, useLiveUiActor, onListUnifiedInbox);
            await body(fixture);
        }

        private static Task<RefreshUndoFixture> CreateAsync(
            Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>> onSyncAll,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onMailWindowRead,
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onBacklogPageRead) =>
            CreateExtendedAsync(
                seedWorkAccount: true,
                seedSecondAccount: false,
                actorPendingCapacity: 16,
                bindStatusActor: true,
                onSyncAll,
                onMailWindowRead,
                onBacklogPageRead,
                onReadMessage: null,
                onRestoreCommand: null,
                beforeInitialize: null,
                useLiveUiActor: false,
                onListUnifiedInbox: null);

        private static async Task<RefreshUndoFixture> CreateExtendedAsync(
            bool seedWorkAccount,
            bool seedSecondAccount,
            int actorPendingCapacity,
            bool bindStatusActor,
            Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>> onSyncAll,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onMailWindowRead,
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onBacklogPageRead,
            Func<IMailQueryService, string, CancellationToken, Task<MailMessage?>>? onReadMessage,
            Func<IMailCommandService, MethodInfo, object?[]?, Task<MessageMoveEffectResult>>? onRestoreCommand,
            Func<ServiceProvider, Task>? beforeInitialize,
            bool useLiveUiActor,
            Func<IMailQueryService, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListUnifiedInbox)
        {
            if (useLiveUiActor)
            {
                TestLiveUiDispatcher.EnsureInitialized();
            }

            var actor = useLiveUiActor ? null : new StatusPresentationHeadlessActor(actorPendingCapacity);
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-refresh-undo-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var services = useLiveUiActor
                ? await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                    rootDirectory,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: true))
                : AppCompositionRoot.Build(
                    rootDirectory,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: false,
                    headlessPresentationActor: bindStatusActor ? actor!.Binding : null,
                    mcpPresentationHost: bindStatusActor ? actor : null);

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var innerStore = services.GetRequiredService<ILocalMailStore>();
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            if (seedWorkAccount)
            {
                await SeedAccountAsync(configuration, innerStore);
            }

            if (seedSecondAccount)
            {
                await SeedAdditionalImapAccountAsync(
                    configuration, innerStore, "fixture-personal", "Personal", "personal@example.com",
                    "fixture-personal-inbox", "fixture-personal-archive", "fixture-002", "Personal baseline mail");
            }

            if (beforeInitialize is not null)
            {
                await beforeInitialize(services);
            }

            var proxyStore = onMailWindowRead is not null || onBacklogPageRead is not null || onReadMessage is not null || onListUnifiedInbox is not null
                ? StoreTailProxy.Wrap(innerStore, onMailWindowRead, onBacklogPageRead, onReadMessage, onListUnifiedInbox)
                : null;
            var exposedStore = proxyStore ?? innerStore;
            var queryService = proxyStore ?? services.GetRequiredService<IMailQueryService>();
            var baseCommand = services.GetRequiredService<IMailCommandService>();
            var commandService = onRestoreCommand is not null
                ? MailCommandProxy.Wrap(baseCommand, onRestoreCommand)
                : baseCommand;
            var syncCoordinator = new ControlledSyncCoordinator(onSyncAll);

            MainWindowViewModel viewModel;
            if (useLiveUiActor)
            {
                var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
                viewModel = await TestLiveUiDispatcher.InvokeAsync<MainWindowViewModel>(() =>
                    CreateViewModel(services, exposedStore, queryService, commandService, syncCoordinator, actorBinding, null));
                var initTask = await TestLiveUiDispatcher.InvokeAsync<Task>(() => viewModel.InitializeAsync());
                await initTask;
                if (await TestLiveUiDispatcher.InvokeAsync<bool>(() => viewModel.IsFirstRunOnboardingActive))
                {
                    var skipTask = await TestLiveUiDispatcher.InvokeAsync<Task>(() => viewModel.SkipOnboardingCommand.ExecuteAsync(null));
                    await skipTask;
                }
            }
            else if (bindStatusActor)
            {
                viewModel = await ExecuteOnActorAsync(actor!, () =>
                    CreateViewModel(services, exposedStore, queryService, commandService, syncCoordinator, actor!.Binding, actor));
                var initTask = await ExecuteOnActorAsync(actor!, () => viewModel.InitializeAsync());
                await initTask;
                if (await ExecuteOnActorAsync(actor!, () => viewModel.IsFirstRunOnboardingActive))
                {
                    var skipTask = await ExecuteOnActorAsync(actor!, () => viewModel.SkipOnboardingCommand.ExecuteAsync(null));
                    await skipTask;
                }
            }
            else
            {
                viewModel = CreateViewModel(services, exposedStore, queryService, commandService, syncCoordinator, null, null);
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            }

            return new RefreshUndoFixture(rootDirectory, services, actor, viewModel, bindStatusActor, useLiveUiActor);
        }

        internal static async Task SeedAdditionalImapAccountAsync(
            AccountConfigurationStore configuration,
            ILocalMailStore store,
            string accountId,
            string displayName,
            string email,
            string inboxId,
            string archiveId,
            string messageId,
            string subject)
        {
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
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
                    From: "maya@example.com",
                    To: [email],
                    Cc: [],
                    Subject: subject,
                    BodyPreview: "Refresh gate body",
                    Date: new DateTimeOffset(DateTime.Today.AddHours(10)),
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: $"thread-{messageId}",
                    ProviderMessageId: messageId),
                PlainTextBody: "Refresh gate body",
                HtmlBody: "<p>Refresh gate body</p>",
                Parts: [new MimePart("text/plain", null, 17, $"parts/{messageId}.txt")],
                Attachments: [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                messageId,
                new MemoryStream(Encoding.UTF8.GetBytes($"From: maya@example.com\r\nTo: {email}\r\nSubject: {subject}\r\n\r\nRefresh gate body")),
                CancellationToken.None);
        }

        private static async Task SeedAccountAsync(AccountConfigurationStore configuration, ILocalMailStore store)
        {
            const string accountId = "fixture-work";
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: "Work",
                EmailAddress: "work@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "work@example.com",
                SecretName: "secret-fixture-work",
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
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("fixture-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("fixture-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);

            var message = new MailMessage(
                Summary: new MailMessageSummary(
                    Id: "fixture-001",
                    AccountId: issued.AccountId,
                    FolderId: "fixture-inbox",
                    From: "maya@example.com",
                    To: ["work@example.com"],
                    Cc: [],
                    Subject: "Refresh undo source mail",
                    BodyPreview: "Refresh gate body",
                    Date: DateTimeOffset.UtcNow.AddMinutes(-30),
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: "thread-fixture-001",
                    ProviderMessageId: "101"),
                PlainTextBody: "Refresh gate body",
                HtmlBody: "<p>Refresh gate body</p>",
                Parts: [new MimePart("text/plain", null, 17, "parts/fixture-001.txt")],
                Attachments: [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(message, "raw/fixture-001.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                "fixture-001",
                new MemoryStream(Encoding.UTF8.GetBytes("From: maya@example.com\r\nTo: work@example.com\r\nSubject: Refresh undo source mail\r\n\r\nRefresh gate body")),
                CancellationToken.None);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ILocalMailStore store,
            IMailQueryService queryService,
            IMailCommandService commandService,
            IBackgroundSyncCoordinator syncCoordinator,
            StatusPresentationActorBinding? statusPresentationActor,
            StatusPresentationHeadlessActor? mcpPresentationHost) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                queryService,
                commandService,
                services.GetRequiredService<IPersonalInformationService>(),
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
                syncCoordinator,
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: statusPresentationActor,
                mcpPresentationHost: mcpPresentationHost);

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
                throw new InvalidOperationException($"Headless presentation actor refused turn: {submission.Admission}.");
            }
            var outcome = await submission.Receipt.Settlement;
            Assert.Equal(StatusActorTurnOutcome.Completed, outcome);
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (useLiveUiActor)
                {
                    var liveDispose = await TestLiveUiDispatcher.InvokeAsync<Task>(() => ViewModel.DisposeAsync().AsTask());
                    await liveDispose;
                }
                else if (bindStatusActor && actor is not null)
                {
                    var tcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var submitted = actor.TrySubmitNormal(() =>
                    {
                        try { tcs.SetResult(ViewModel.DisposeAsync().AsTask()); }
                        catch (Exception ex) { tcs.SetException(ex); }
                    });
                    if (submitted.Admission == StatusActorAdmission.Accepted && submitted.Receipt is not null)
                    {
                        await submitted.Receipt.Settlement;
                        await await tcs.Task;
                    }
                    else
                    {
                        await ViewModel.DisposeAsync();
                    }
                }
                else
                {
                    await ViewModel.DisposeAsync();
                }
            }
            finally
            {
                await services.DisposeAsync();
                if (actor is not null)
                {
                    await actor.CloseAdmission();
                }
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
