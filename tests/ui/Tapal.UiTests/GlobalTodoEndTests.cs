// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Localization;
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

[CollectionDefinition("TapalGlobalTodoAndCalendarDayEndSequential", DisableParallelization = true)]
public sealed class TapalGlobalTodoAndCalendarDayEndCollection;

[Collection("TapalGlobalTodoAndCalendarDayEndSequential")]
public sealed class GlobalTodoEndTests
{
    public interface IGlobalTodoTaskCompositeStore :
        ILocalTaskStore,
        ILocalTaskListStore,
        ILocalTaskConditionalMutationStore,
        ILocalTaskReminderNotificationCommitStore,
        ILocalTaskReferenceStore
    {
    }

    public class GlobalTodoTaskStoreProxy : DispatchProxy
    {
        private ILocalTaskStore inner = null!;
        private Func<LocalTaskQuery, PageRequest, CancellationToken, Task<LocalTaskWorkspacePage>>? onSearchTaskLists;
        private Func<LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveReference;
        private Func<LocalTaskItem?, LocalTaskDraft, CancellationToken, Task<LocalTaskWorkspaceSave>>? onSaveTaskWithLists;
        private Func<LocalTaskItem, LocalTaskStatus, CancellationToken, Task<LocalTaskItem?>>? onTrySetStatusIfCurrent;
        private Action<string>? onMethodCalled;

        public static IGlobalTodoTaskCompositeStore Wrap(
            ILocalTaskStore inner,
            Func<LocalTaskQuery, PageRequest, CancellationToken, Task<LocalTaskWorkspacePage>>? onSearchTaskLists = null,
            Func<LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveReference = null,
            Func<LocalTaskItem?, LocalTaskDraft, CancellationToken, Task<LocalTaskWorkspaceSave>>? onSaveTaskWithLists = null,
            Func<LocalTaskItem, LocalTaskStatus, CancellationToken, Task<LocalTaskItem?>>? onTrySetStatusIfCurrent = null,
            Action<string>? onMethodCalled = null)
        {
            var proxy = Create<IGlobalTodoTaskCompositeStore, GlobalTodoTaskStoreProxy>();
            var state = (GlobalTodoTaskStoreProxy)(object)proxy;
            state.inner = inner;
            state.onSearchTaskLists = onSearchTaskLists;
            state.onObserveReference = onObserveReference;
            state.onSaveTaskWithLists = onSaveTaskWithLists;
            state.onTrySetStatusIfCurrent = onTrySetStatusIfCurrent;
            state.onMethodCalled = onMethodCalled;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            onMethodCalled?.Invoke(targetMethod.Name);

            if (targetMethod.Name == nameof(ILocalTaskListStore.SearchTaskListsAsync) &&
                onSearchTaskLists is not null &&
                args is [LocalTaskQuery query, PageRequest page, CancellationToken ct])
            {
                return onSearchTaskLists(query, page, ct);
            }

            if (targetMethod.Name == nameof(ILocalTaskReferenceStore.ObserveReferenceAsync) &&
                onObserveReference is not null &&
                args is [LocalTaskReference reference, CancellationToken ctObserve])
            {
                return onObserveReference(reference, ctObserve);
            }

            if (targetMethod.Name == nameof(ILocalTaskListStore.SaveTaskWithListsAsync) &&
                onSaveTaskWithLists is not null &&
                args is [var expectedObj, LocalTaskDraft draft, CancellationToken ctSave])
            {
                return onSaveTaskWithLists(expectedObj as LocalTaskItem, draft, ctSave);
            }

            if (targetMethod.Name == nameof(ILocalTaskConditionalMutationStore.TrySetStatusIfCurrentAsync) &&
                onTrySetStatusIfCurrent is not null &&
                args is [LocalTaskItem expectedItem, LocalTaskStatus status, CancellationToken ctStatus])
            {
                return onTrySetStatusIfCurrent(expectedItem, status, ctStatus);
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

    public interface IGlobalTodoMailCompositeStore :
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

    public class GlobalTodoMailStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IMailSourceLifetimeVerificationService, MailSourceLifetimeClaim, CancellationToken, Task<MailSourceLifetimeVerificationReceipt>>? onVerifyMailSourceLifetime;
        private Action<string>? onMethodCalled;

        public static IGlobalTodoMailCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IMailSourceLifetimeVerificationService, MailSourceLifetimeClaim, CancellationToken, Task<MailSourceLifetimeVerificationReceipt>>? onVerifyMailSourceLifetime = null,
            Action<string>? onMethodCalled = null)
        {
            var proxy = Create<IGlobalTodoMailCompositeStore, GlobalTodoMailStoreProxy>();
            var state = (GlobalTodoMailStoreProxy)(object)proxy;
            state.inner = inner;
            state.onVerifyMailSourceLifetime = onVerifyMailSourceLifetime;
            state.onMethodCalled = onMethodCalled;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            onMethodCalled?.Invoke(targetMethod.Name);

            if (targetMethod.Name == nameof(IMailSourceLifetimeVerificationService.VerifyMailSourceLifetimeAsync) &&
                onVerifyMailSourceLifetime is not null &&
                args is [MailSourceLifetimeClaim claim, CancellationToken ctVerify])
            {
                return onVerifyMailSourceLifetime((IMailSourceLifetimeVerificationService)inner, claim, ctVerify);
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

    [Fact]
    public async Task Global_todo_opens_from_startup_without_mail_accounts_supports_views_priorities_and_single_template_mutual_exclusion()
    {
        await TodoFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();

            var todayDue = DateTimeOffset.UtcNow.Date.AddHours(12);
            var upcomingDue = DateTimeOffset.UtcNow.Date.AddDays(4).AddHours(12);

            _ = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Inbox unscheduled todo", "No due date", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N"))
                {
                    Priority = LocalTaskPriority.Low
                },
                CancellationToken.None);
            _ = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Today high todo", "Due today", LocalTaskStatus.Open,
                    DueAtUtc: new DateTimeOffset(todayDue, TimeSpan.Zero),
                    CreationOperationId: Guid.NewGuid().ToString("N"))
                {
                    Priority = LocalTaskPriority.High
                },
                CancellationToken.None);
            _ = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Upcoming normal todo", "Due later", LocalTaskStatus.Open,
                    DueAtUtc: new DateTimeOffset(upcomingDue, TimeSpan.Zero),
                    CreationOperationId: Guid.NewGuid().ToString("N"))
                {
                    Priority = LocalTaskPriority.Normal
                },
                CancellationToken.None);
            _ = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Done archived todo", "Already finished", LocalTaskStatus.Completed,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                Assert.False(viewModel.HasRealAccounts);
                Assert.True(viewModel.SelectedAccount is null || viewModel.SelectedAccount.IsUnified);
                Assert.Null(viewModel.SelectedMessage);
                Assert.True(viewModel.CanOpenTasksWorkspace);

                viewModel.OpenTasksCompanionCommand.Execute(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);

                Assert.True(viewModel.IsTasksSection);
                Assert.True(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.IsTasksCompanionVisible);
                Assert.Equal("inbox", viewModel.SelectedLocalTaskView);
                Assert.Equal(3, viewModel.LocalTasks.Count);

                viewModel.SelectLocalTaskViewCommand.Execute("today");
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                Assert.Equal("today", viewModel.SelectedLocalTaskView);
                Assert.Single(viewModel.LocalTasks, t => t.Title == "Today high todo");

                viewModel.SelectLocalTaskViewCommand.Execute("upcoming");
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                Assert.Equal("upcoming", viewModel.SelectedLocalTaskView);
                Assert.Contains(viewModel.LocalTasks, t => t.Title == "Upcoming normal todo");

                viewModel.SelectLocalTaskViewCommand.Execute("completed");
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                Assert.Equal("completed", viewModel.SelectedLocalTaskView);
                Assert.Single(viewModel.LocalTasks, t => t.Title == "Done archived todo");

                viewModel.SelectLocalTaskViewCommand.Execute("inbox");
                viewModel.LocalTaskPriorityFilter = LocalTaskPriority.High;
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                Assert.Single(viewModel.LocalTasks, t => t.Title == "Today high todo");

                viewModel.LocalTaskPriorityFilter = null;
                viewModel.NewLocalTaskCommand.Execute(null);
                viewModel.LocalTaskTitle = "Startup no-account todo";
                viewModel.LocalTaskNotes = "Created without any email account";
                viewModel.SelectedLocalTaskPriority = LocalTaskPriority.High;
                await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);

                var persisted = await taskStore.ListAsync(includeClosed: false, CancellationToken.None);
                Assert.Contains(persisted, t => t.Title == "Startup no-account todo");

                // Single shared Task template mutual exclusion: full workspace vs companion pane.
                viewModel.OpenMailWorkspaceCommand.Execute(null);
                viewModel.SelectedCompanionItem = Assert.Single(
                    viewModel.CompanionRailItems,
                    item => item.Kind == CompanionRailKind.Tasks);
                Assert.False(viewModel.IsTasksWorkspaceVisible);
                Assert.True(viewModel.IsTasksCompanionVisible);

                viewModel.OpenTasksCompanionCommand.Execute(null);
                Assert.True(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.IsTasksCompanionVisible);
            });
        });
    }

    [Fact]
    public async Task Calendar_day_filters_due_tasks_clears_back_to_full_list_and_creates_midnight_draft()
    {
        await TodoFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();

            var today = DateOnly.FromDateTime(DateTime.Now);
            var todayDueUtc = new DateTimeOffset(today.ToDateTime(new TimeOnly(9, 0)), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now)).ToUniversalTime();
            var futureDay = today.AddDays(5);
            var futureDueUtc = new DateTimeOffset(futureDay.ToDateTime(new TimeOnly(9, 0)), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now)).ToUniversalTime();

            await store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent(
                        "cal-day-evt",
                        null,
                        "Today kickoff",
                        todayDueUtc,
                        todayDueUtc.AddHours(1),
                        null,
                        null,
                        [])
                ],
                CancellationToken.None);

            var taskToday = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Task due on calendar day", "Due today", LocalTaskStatus.Open,
                    DueAtUtc: todayDueUtc,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);
            _ = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Task due another week", "Different day", LocalTaskStatus.Open,
                    DueAtUtc: futureDueUtc,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                await fixture.OpenCalendarDayReadyAsync();

                var daySnapshot = viewModel.CalendarWorkspaceSnapshot;
                Assert.NotNull(daySnapshot);
                Assert.True(viewModel.ShowCalendarDayTasksCommand.CanExecute(daySnapshot));
                await viewModel.ShowCalendarDayTasksCommand.ExecuteAsync(daySnapshot);
                await WaitUntilAsync(() =>
                    viewModel.HasLocalTaskCalendarDay &&
                    viewModel.LocalTasks.Count == 1 &&
                    viewModel.LocalTasks[0].Id == taskToday.Id);

                Assert.True(viewModel.IsTasksWorkspaceVisible);
                Assert.True(viewModel.HasLocalTaskCalendarDay);
                Assert.False(string.IsNullOrWhiteSpace(viewModel.LocalTaskCalendarDayCaption));
                var filtered = Assert.Single(viewModel.LocalTasks);
                Assert.Equal(taskToday.Id, filtered.Id);

                Assert.True(viewModel.CanClearLocalTaskCalendarDay);
                viewModel.ClearLocalTaskCalendarDayCommand.Execute(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                Assert.False(viewModel.HasLocalTaskCalendarDay);
                Assert.Equal(2, viewModel.LocalTasks.Count);

                // Navigate to next calendar day and create an unsaved 00:00 draft.
                await fixture.OpenCalendarDayReadyAsync();
                var nextAction = viewModel.CalendarWorkspaceSnapshot?.Next;
                Assert.NotNull(nextAction);
                await viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(nextAction!.Intent);

                var nextSnapshot = viewModel.CalendarWorkspaceSnapshot;
                Assert.NotNull(nextSnapshot);
                var expectedDate = today.AddDays(1);
                var initialStoreCount = (await taskStore.ListAsync(includeClosed: true, CancellationToken.None)).Count;

                Assert.True(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(nextSnapshot));
                await viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(nextSnapshot);

                Assert.True(viewModel.IsTasksWorkspaceVisible);
                Assert.Equal(
                    expectedDate.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                    viewModel.LocalTaskDueAt);
                Assert.Equal(
                    initialStoreCount,
                    (await taskStore.ListAsync(includeClosed: true, CancellationToken.None)).Count);

                viewModel.LocalTaskTitle = "Midnight calendar day draft saved";
                await WaitUntilAsync(() => viewModel.CanSaveLocalTask);
                await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);

                var savedRow = Assert.Single(viewModel.LocalTasks, t => t.Title == "Midnight calendar day draft saved");
                viewModel.SelectedLocalTask = savedRow;
                Assert.True(viewModel.OpenLocalTaskDueDayCommand.CanExecute(null));
                await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
                Assert.True(viewModel.IsCalendarWorkspaceVisible);
            });
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-01:
    // Communication menu & rail open To-do after startup without mail account/selection;
    // Inbox/Today/Upcoming/Completed, priority/list filter & 40-row paging share one local query owner.
    [Fact]
    public async Task End01_Menu_and_tasks_rail_open_after_startup_with_list_priority_filtering_and_40_row_paging()
    {
        var recordedQueries = new List<(LocalTaskQuery Query, PageRequest Page)>();

        await using var fixture = await TodoFixture.CreateAsync(
            onSearchTaskLists: (inner, query, page, ct) =>
            {
                recordedQueries.Add((query, page));
                return ((ILocalTaskListStore)inner).SearchTaskListsAsync(query, page, ct);
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var listStore = Assert.IsAssignableFrom<ILocalTaskListStore>(taskStore);

        var focusList = await listStore.CreateTaskListAsync(new LocalTaskListDraft("Focus", Guid.NewGuid().ToString("N")), CancellationToken.None);
        var backlogList = await listStore.CreateTaskListAsync(new LocalTaskListDraft("Backlog", Guid.NewGuid().ToString("N")), CancellationToken.None);

        var zone = TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date);
        var todayDue = new DateTimeOffset(today.ToDateTime(new TimeOnly(11, 0)), zone.GetUtcOffset(today.ToDateTime(new TimeOnly(11, 0)))).ToUniversalTime();
        var upcomingDue = new DateTimeOffset(today.AddDays(5).ToDateTime(new TimeOnly(11, 0)), zone.GetUtcOffset(today.AddDays(5).ToDateTime(new TimeOnly(11, 0)))).ToUniversalTime();

        for (var i = 0; i < 43; i++)
        {
            var savedFocus = await listStore.SaveTaskWithListsAsync(
                null,
                new LocalTaskDraft(null, $"Paged focus task {i:D2}", "Body", LocalTaskStatus.Open,
                    DueAtUtc: i == 0 ? todayDue : upcomingDue,
                    CreationOperationId: Guid.NewGuid().ToString("N"))
                {
                    Priority = LocalTaskPriority.High,
                    ListAssignment = new LocalTaskListAssignment(focusList.Id, focusList)
                },
                CancellationToken.None);
            if (savedFocus.Lists is not null)
            {
                focusList = savedFocus.Lists.Single(l => l.Id == focusList.Id);
            }
        }

        var savedBacklog = await listStore.SaveTaskWithListsAsync(
            null,
            new LocalTaskDraft(null, "Backlog medium task", "Other list", LocalTaskStatus.Open,
                DueAtUtc: upcomingDue,
                CreationOperationId: Guid.NewGuid().ToString("N"))
            {
                Priority = LocalTaskPriority.Normal,
                ListAssignment = new LocalTaskListAssignment(backlogList.Id, backlogList)
            },
            CancellationToken.None);
        if (savedBacklog.Lists is not null)
        {
            backlogList = savedBacklog.Lists.Single(l => l.Id == backlogList.Id);
            focusList = savedBacklog.Lists.Single(l => l.Id == focusList.Id);
        }

        _ = await listStore.SaveTaskWithListsAsync(
            null,
            new LocalTaskDraft(null, "Finished focus task", "Completed", LocalTaskStatus.Completed,
                CreationOperationId: Guid.NewGuid().ToString("N"))
            {
                Priority = LocalTaskPriority.Low,
                ListAssignment = new LocalTaskListAssignment(focusList.Id, focusList)
            },
            CancellationToken.None);

        await fixture.OnActorAsync(async () =>
        {
            Assert.False(viewModel.HasRealAccounts);
            Assert.Null(viewModel.SelectedMessage);

            // Open via communication menu navigation item ("tasks") first.
            var tasksNav = viewModel.NavigationItems.First(i => i.Section == ShellSection.Tasks);
            viewModel.SelectedNavigationItem = tasksNav;
            await WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && viewModel.LocalTasks.Count == 40);
            Assert.Equal("To-do", tasksNav.Title);
            Assert.True(viewModel.CanLoadMoreLocalTasks);
            Assert.Equal(40, recordedQueries[^1].Page.Limit);

            // Page 2 appends remaining 4 active rows via LoadMoreLocalTasksCommand.
            await viewModel.LoadMoreLocalTasksCommand.ExecuteAsync(null);
            Assert.Equal(44, viewModel.LocalTasks.Count);
            Assert.False(viewModel.CanLoadMoreLocalTasks);

            // Return to Mail and re-open via Tasks rail slot.
            viewModel.OpenMailWorkspaceCommand.Execute(null);
            Assert.True(viewModel.TryRunNativeAccessibilityAction("rail-open-tasks"));
            await viewModel.WaitForCompanionLoadAsync();
            await WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && !viewModel.IsTasksLoadingState);

            // List & Priority filters compose in the same query owner.
            viewModel.LocalTaskListFilter = new LocalTaskListFilter(focusList.Id);
            viewModel.LocalTaskPriorityFilter = LocalTaskPriority.High;
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            Assert.Equal(40, viewModel.LocalTasks.Count);
            Assert.True(viewModel.CanLoadMoreLocalTasks);
            Assert.Equal(focusList.Id, recordedQueries[^1].Query.List?.ListId);
            Assert.Equal(LocalTaskPriority.High, recordedQueries[^1].Query.Priority);

            await viewModel.LoadMoreLocalTasksCommand.ExecuteAsync(null);
            Assert.Equal(43, viewModel.LocalTasks.Count);
            Assert.False(viewModel.CanLoadMoreLocalTasks);

            viewModel.SelectLocalTaskViewCommand.Execute("today");
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.LocalTasks.Count == 1);
            Assert.Equal("Paged focus task 00", Assert.Single(viewModel.LocalTasks).Title);

            viewModel.SelectLocalTaskViewCommand.Execute("upcoming");
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.LocalTasks.Count == 40);

            viewModel.LocalTaskPriorityFilter = null;
            viewModel.SelectLocalTaskViewCommand.Execute("completed");
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.LocalTasks.Count == 1);
            Assert.Equal("Finished focus task", Assert.Single(viewModel.LocalTasks).Title);
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-02:
    // All 14 original rail IDs, kinds, native slots, commands, sorted ordinals, saved rail config,
    // and all ShellSection / RightRailModuleKind enum values keep their exact meanings.
    [Fact]
    public async Task End02_Right_rail_fourteen_modules_enum_ordinals_native_actions_and_preferences_remain_unchanged()
    {
        var expectedModules = new (RightRailModuleKind Kind, string Id, string NativeActionId, string GroupId, bool Locked)[]
        {
            (RightRailModuleKind.Mail, "mail", "rail-open-mail", "mail-cleanup", true),
            (RightRailModuleKind.Cleanup, "cleanup", "rail-open-cleaning", "mail-cleanup", true),
            (RightRailModuleKind.Calendar, "calendar", "rail-open-calendar", "people", false),
            (RightRailModuleKind.Journal, "journal", "rail-open-journal", "people", false),
            (RightRailModuleKind.Contacts, "contacts", "rail-open-contacts", "people", false),
            (RightRailModuleKind.Tasks, "tasks", "rail-open-tasks", "follow-through", false),
            (RightRailModuleKind.Files, "files", "rail-open-files", "assist", false),
            (RightRailModuleKind.Assistant, "assistant", "rail-open-ai", "assist", false),
            (RightRailModuleKind.MailSetup, "mail-setup", "rail-open-providers", "setup-support", true),
            (RightRailModuleKind.Helpers, "helpers", "rail-open-agents", "setup-support", false),
            (RightRailModuleKind.Activity, "activity", "rail-open-audit", "setup-support", false),
            (RightRailModuleKind.Settings, "settings", "rail-open-settings", "setup-support", true),
            (RightRailModuleKind.Commands, "commands", "rail-open-command", "setup-support", true),
            (RightRailModuleKind.Shortcuts, "shortcuts", "rail-open-shortcuts", "setup-support", false)
        };

        Assert.Equal(14, RightRailModuleCatalog.All.Count);
        for (var i = 0; i < expectedModules.Length; i++)
        {
            var actual = RightRailModuleCatalog.All[i];
            var expected = expectedModules[i];
            Assert.Equal(expected.Kind, actual.Kind);
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.NativeActionId, actual.NativeActionId);
            Assert.Equal(expected.GroupId, actual.GroupId);
            Assert.Equal(expected.Locked, actual.IsLockedCore);
            Assert.Same(actual, RightRailModuleCatalog.FindByNativeAction(expected.NativeActionId));
        }

        Assert.Equal(14, Enum.GetValues<RightRailModuleKind>().Length);
        Assert.Equal(0, (int)ShellSection.Inbox);
        Assert.Equal(1, (int)ShellSection.Clean);
        Assert.Equal(2, (int)ShellSection.Providers);
        Assert.Equal(3, (int)ShellSection.Audit);
        Assert.Equal(4, (int)ShellSection.Settings);
        Assert.Equal(5, (int)ShellSection.Calendar);
        Assert.Equal(6, (int)ShellSection.Journal);
        Assert.Equal(7, (int)ShellSection.Chat);
        Assert.Equal(8, (int)ShellSection.Tasks);
        Assert.Equal("tasks", ShellModuleCatalog.CommunicationIdForSection(ShellSection.Tasks));

        await TodoFixture.RunAsync(async fixture =>
        {
            var prefs = new RightRailModulePreferenceService(fixture.Services.GetRequiredService<IPlatformServices>());
            var defaults = RightRailModulePreferenceService.Defaults();
            Assert.Equal(14, defaults.ModuleOrder.Length);
            Assert.Contains("tasks", defaults.ModuleOrder);
            Assert.Equal("tasks", defaults.ModuleOrder[5]);

            var normalized = RightRailModulePreferenceService.Normalize(new RightRailModulePreferenceDocument(
                RightRailModulePreferenceService.CurrentSchemaVersion,
                defaults.ModuleOrder,
                [],
                RightRailModulePreferenceService.ExpandedStartupMode));
            Assert.Equal(defaults.ModuleOrder, normalized.ModuleOrder);

            var (loaded, held) = await prefs.LoadWithStatusAsync(CancellationToken.None);
            Assert.False(held);
            Assert.Equal(defaults.ModuleOrder, loaded.ModuleOrder);

            await fixture.OnActorAsync(() =>
            {
                Assert.True(fixture.ViewModel.IsTasksRailItemVisible);
                Assert.True(fixture.ViewModel.TryRunNativeAccessibilityAction("rail-open-tasks"));
                Assert.True(fixture.ViewModel.IsTasksWorkspaceVisible);
                return Task.CompletedTask;
            });
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-03:
    // Primary To-do and Mail/Journal Tasks companion never render simultaneously; one shared
    // DataTemplate LocalTaskWorkspaceContent binds the same MainWindowViewModel DataContext.
    [Fact]
    public async Task End03_Primary_and_companion_todo_are_mutually_exclusive_around_one_shared_resource_template()
    {
        var mainWindowXaml = File.ReadAllText(Path.Combine(FindAppRepositoryRoot(), "src", "Tapal.UI", "Views", "MainWindow.axaml"));
        Assert.Contains("<DataTemplate x:Key=\"LocalTaskWorkspaceContent\" x:DataType=\"vm:MainWindowViewModel\">", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("IsActive=\"{Binding IsTasksWorkspaceVisible}\"", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("ContentControl Content=\"{Binding}\" ContentTemplate=\"{StaticResource LocalTaskWorkspaceContent}\"", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("IsActive=\"{Binding IsTasksCompanionVisible}\"", mainWindowXaml, StringComparison.Ordinal);
        Assert.Contains("DeferredTemplate=\"{StaticResource LocalTaskWorkspaceContent}\"", mainWindowXaml, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(mainWindowXaml, "x:Key=\"LocalTaskWorkspaceContent\""));

        await TodoFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                Assert.False(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.IsTasksCompanionVisible);

                var tasksCompanion = Assert.Single(viewModel.CompanionRailItems, i => i.Kind == CompanionRailKind.Tasks);
                viewModel.SelectedCompanionItem = tasksCompanion;
                Assert.False(viewModel.IsTasksWorkspaceVisible);
                Assert.True(viewModel.IsTasksCompanionVisible);
                Assert.False(viewModel.IsTasksWorkspaceVisible && viewModel.IsTasksCompanionVisible);

                viewModel.OpenTasksCompanionCommand.Execute(null);
                Assert.True(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.IsTasksCompanionVisible);
                Assert.False(viewModel.IsTasksWorkspaceVisible && viewModel.IsTasksCompanionVisible);

                viewModel.OpenJournalWorkspaceCommand.Execute(null);
                viewModel.SelectedCompanionItem = tasksCompanion;
                Assert.True(viewModel.IsJournalWorkspaceVisible);
                Assert.False(viewModel.IsTasksWorkspaceVisible);
                Assert.True(viewModel.IsTasksCompanionVisible);

                viewModel.OpenMailWorkspaceCommand.Execute(null);
                Assert.False(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.IsTasksCompanionVisible);
                await Task.CompletedTask;
            });
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-04:
    // Repeated To-do rail or menu entry retains dirty unsaved editor, selected task, list/priority
    // filters, and verified-page refusal without resetting the editor or refreshing over edits.
    [Fact]
    public async Task End04_Repeated_todo_rail_or_menu_entry_preserves_dirty_editor_selection_filters_and_cache()
    {
        var searchCalls = 0;

        await using var fixture = await TodoFixture.CreateAsync(
            onSearchTaskLists: (inner, query, page, ct) =>
            {
                Interlocked.Increment(ref searchCalls);
                return ((ILocalTaskListStore)inner).SearchTaskListsAsync(query, page, ct);
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var listStore = Assert.IsAssignableFrom<ILocalTaskListStore>(taskStore);
        var teamList = await listStore.CreateTaskListAsync(new LocalTaskListDraft("Team", Guid.NewGuid().ToString("N")), CancellationToken.None);
        var saved = await taskStore.SaveAsync(
            new LocalTaskDraft(null, "Original saved task", "Notes", LocalTaskStatus.Open, CreationOperationId: Guid.NewGuid().ToString("N"))
            {
                Priority = LocalTaskPriority.High,
                ListAssignment = new LocalTaskListAssignment(teamList.Id, teamList)
            },
            CancellationToken.None);

        await fixture.OnActorAsync(async () =>
        {
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.LocalTasks.Count == 1);

            viewModel.LocalTaskListFilter = new LocalTaskListFilter(teamList.Id);
            viewModel.LocalTaskPriorityFilter = LocalTaskPriority.High;
            viewModel.LocalTaskSearchText = "Original";
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);

            var row = Assert.Single(viewModel.LocalTasks, t => t.Id == saved.Id);
            viewModel.SelectedLocalTask = row;
            viewModel.LocalTaskTitle = "Edited unsaved dirty title";
            Assert.False(viewModel.CanQuickAddLocalTask);

            var countBefore = Volatile.Read(ref searchCalls);
            var tasksNav = viewModel.NavigationItems.First(n => n.Section == ShellSection.Tasks);

            Assert.True(viewModel.TryRunNativeAccessibilityAction("rail-open-tasks"));
            viewModel.OpenTasksCompanionCommand.Execute(null);
            viewModel.SelectedNavigationItem = tasksNav;
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);

            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.Same(row, viewModel.SelectedLocalTask);
            Assert.Equal("Edited unsaved dirty title", viewModel.LocalTaskTitle);
            Assert.False(viewModel.CanQuickAddLocalTask);
            Assert.Equal(teamList.Id, viewModel.LocalTaskListFilter?.ListId);
            Assert.Equal(LocalTaskPriority.High, viewModel.LocalTaskPriorityFilter);
            Assert.Equal("Original", viewModel.LocalTaskSearchText);
            Assert.Equal(countBefore, Volatile.Read(ref searchCalls));
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-05:
    // Equal Tasks navigation assignment during navigation notification advances intent and refuses
    // the superseded primary loader, including the default navigation setter route.
    [Fact]
    public async Task End05_Equal_tasks_navigation_assignment_during_notification_advances_intent_and_refuses_superseded_loader()
    {
        var searchCalls = 0;

        await using var fixture = await TodoFixture.CreateAsync(
            onSearchTaskLists: (inner, query, page, ct) =>
            {
                Interlocked.Increment(ref searchCalls);
                return ((ILocalTaskListStore)inner).SearchTaskListsAsync(query, page, ct);
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        _ = await taskStore.SaveAsync(
            new LocalTaskDraft(null, "Should stay unpublished on superseded route", "Body", LocalTaskStatus.Open,
                CreationOperationId: Guid.NewGuid().ToString("N")),
            CancellationToken.None);

        await fixture.OnActorAsync(async () =>
        {
            var tasksNav = viewModel.NavigationItems.First(n => n.Section == ShellSection.Tasks);

            // 1. Default SelectedNavigationItem setter route with equal re-assignment inside SelectedSectionTitle notification.
            var firedSetter = false;
            PropertyChangedEventHandler? onSetterChanged = null;
            onSetterChanged = (_, args) =>
            {
                if (!firedSetter && args.PropertyName == nameof(MainWindowViewModel.SelectedSectionTitle))
                {
                    firedSetter = true;
                    viewModel.PropertyChanged -= onSetterChanged;
                    viewModel.SelectedNavigationItem = tasksNav;
                }
            };
            viewModel.PropertyChanged += onSetterChanged;
            searchCalls = 0;
            viewModel.SelectedNavigationItem = tasksNav;
            await WaitUntilAsync(() => firedSetter);
            await Task.Delay(50);

            Assert.True(firedSetter);
            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.Empty(viewModel.LocalTasks);

            // 2. OpenTasksCompanionCommand route with equal navigation assignment inside SelectedSectionTitle notification.
            viewModel.OpenMailWorkspaceCommand.Execute(null);
            var firedCommand = false;
            PropertyChangedEventHandler? onCommandChanged = null;
            onCommandChanged = (_, args) =>
            {
                if (!firedCommand && args.PropertyName == nameof(MainWindowViewModel.SelectedSectionTitle))
                {
                    firedCommand = true;
                    viewModel.PropertyChanged -= onCommandChanged;
                    viewModel.SelectedNavigationItem = tasksNav;
                }
            };
            viewModel.PropertyChanged += onCommandChanged;
            searchCalls = 0;
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => firedCommand);
            await Task.Delay(50);

            Assert.True(firedCommand);
            Assert.Equal(0, Volatile.Read(ref searchCalls));
            Assert.Empty(viewModel.LocalTasks);
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-06:
    // Selecting another companion during To-do navigation setter PropertyChanging or final
    // notifications refuses the old navigation/pane transfer; no stale Tasks entry overwrites it.
    [Fact]
    public async Task End06_Companion_change_during_todo_navigation_notifications_refuses_stale_tasks_transfer()
    {
        await TodoFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;

            await fixture.OnActorAsync(async () =>
            {
                var filesCompanion = viewModel.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Files);
                var contactsCompanion = viewModel.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Contacts);

                // Case 1: PropertyChanging selects Files while OpenTasksCompanion runs.
                var interceptChanging = true;
                PropertyChangingEventHandler? onChanging = null;
                onChanging = (_, args) =>
                {
                    if (interceptChanging && args.PropertyName == nameof(MainWindowViewModel.SelectedNavigationItem))
                    {
                        interceptChanging = false;
                        viewModel.PropertyChanging -= onChanging;
                        viewModel.SelectedCompanionItem = filesCompanion;
                    }
                };
                viewModel.PropertyChanging += onChanging;
                viewModel.OpenTasksCompanionCommand.Execute(null);

                Assert.Same(filesCompanion, viewModel.SelectedCompanionItem);
                Assert.True(viewModel.IsFilesInspector);
                Assert.False(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.IsTasksCompanionVisible);

                // Case 2: PropertyChanged selects Contacts while OpenTasksCompanion runs.
                viewModel.OpenMailWorkspaceCommand.Execute(null);
                var interceptChanged = true;
                PropertyChangedEventHandler? onChanged = null;
                onChanged = (_, args) =>
                {
                    if (interceptChanged && args.PropertyName == nameof(MainWindowViewModel.SelectedNavigationItem))
                    {
                        interceptChanged = false;
                        viewModel.PropertyChanged -= onChanged;
                        viewModel.SelectedCompanionItem = contactsCompanion;
                    }
                };
                viewModel.PropertyChanged += onChanged;
                viewModel.OpenTasksCompanionCommand.Execute(null);
                await Task.Delay(40);

                Assert.Same(contactsCompanion, viewModel.SelectedCompanionItem);
                Assert.True(viewModel.IsContactsInspector);
                Assert.False(viewModel.IsTasksCompanionVisible);
            });
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-07:
    // Opening Contacts, Files, or AI from primary To-do intentionally returns to Mail;
    // selecting another pane or equal Mail assignment in callbacks cannot be overwritten.
    [Fact]
    public async Task End07_Opening_contacts_files_or_ai_from_primary_todo_returns_to_mail_and_honors_newer_callbacks()
    {
        await TodoFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;

            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenTasksCompanionCommand.Execute(null);
                Assert.True(viewModel.IsTasksWorkspaceVisible);
                viewModel.OpenContactsCompanionCommand.Execute(null);
                Assert.Equal(ShellSection.Inbox, viewModel.SelectedNavigationItem.Section);
                Assert.True(viewModel.IsContactsInspector);
                Assert.False(viewModel.IsTasksSection);

                viewModel.OpenTasksCompanionCommand.Execute(null);
                viewModel.OpenFilesCompanionCommand.Execute(null);
                Assert.Equal(ShellSection.Inbox, viewModel.SelectedNavigationItem.Section);
                Assert.True(viewModel.IsFilesInspector);
                Assert.False(viewModel.IsTasksSection);

                viewModel.OpenTasksCompanionCommand.Execute(null);
                viewModel.OpenAiCompanionCommand.Execute(null);
                Assert.Equal(ShellSection.Inbox, viewModel.SelectedNavigationItem.Section);
                Assert.True(viewModel.IsAiInspector);
                Assert.False(viewModel.IsTasksSection);

                // Callback overrides with another companion during OpenFilesCompanion from primary To-do.
                viewModel.OpenTasksCompanionCommand.Execute(null);
                var contactsCompanion = viewModel.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Contacts);
                var overrodePane = false;
                PropertyChangedEventHandler? onNavChanged = null;
                onNavChanged = (_, args) =>
                {
                    if (!overrodePane && args.PropertyName == nameof(MainWindowViewModel.SelectedNavigationItem))
                    {
                        overrodePane = true;
                        viewModel.PropertyChanged -= onNavChanged;
                        viewModel.SelectedCompanionItem = contactsCompanion;
                    }
                };
                viewModel.PropertyChanged += onNavChanged;
                viewModel.OpenFilesCompanionCommand.Execute(null);
                Assert.True(overrodePane);
                Assert.True(viewModel.IsContactsInspector);
                Assert.False(viewModel.IsFilesInspector);

                // Callback re-assigns equal Mail navigation during OpenAiCompanion from primary To-do.
                viewModel.OpenTasksCompanionCommand.Execute(null);
                var mailNav = viewModel.NavigationItems.First(n => n.Section == ShellSection.Inbox);
                var overrodeMail = false;
                PropertyChangedEventHandler? onMailNavChanged = null;
                onMailNavChanged = (_, args) =>
                {
                    if (!overrodeMail && args.PropertyName == nameof(MainWindowViewModel.SelectedNavigationItem))
                    {
                        overrodeMail = true;
                        viewModel.PropertyChanged -= onMailNavChanged;
                        viewModel.SelectedNavigationItem = mailNav;
                    }
                };
                viewModel.PropertyChanged += onMailNavChanged;
                viewModel.OpenAiCompanionCommand.Execute(null);
                Assert.True(overrodeMail);
                Assert.Equal(ShellSection.Inbox, viewModel.SelectedNavigationItem.Section);
                Assert.False(viewModel.IsAiInspector);
                await Task.CompletedTask;
            });
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-08:
    // A Task read admitted in Mail or Journal is refused if To-do primary begins before publication
    // even when the same retained Tasks pane remains selected.
    [Fact]
    public async Task End08_Companion_task_read_admitted_in_mail_or_journal_is_refused_if_todo_primary_starts_before_publication()
    {
        var gateStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callIndex = 0;

        await using var fixture = await TodoFixture.CreateAsync(
            onSearchTaskLists: async (inner, query, page, ct) =>
            {
                var current = Interlocked.Increment(ref callIndex);
                if (current == 1)
                {
                    gateStarted.TrySetResult(true);
                    await gateRelease.Task.WaitAsync(ct);
                    return new LocalTaskWorkspacePage(
                        new PageResult<LocalTaskItem>(
                            [
                                new LocalTaskItem(
                                    "stale-companion-id",
                                    "STALE COMPANION ROW",
                                    "Must be refused",
                                    LocalTaskStatus.Open,
                                    DateTimeOffset.UtcNow,
                                    DateTimeOffset.UtcNow)
                            ],
                            0,
                            page.Limit,
                            1,
                            false),
                        Array.Empty<LocalTaskList>());
                }

                return await ((ILocalTaskListStore)inner).SearchTaskListsAsync(query, page, ct);
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        _ = await taskStore.SaveAsync(
            new LocalTaskDraft(null, "PRIMARY FRESH ROW", "Actual DB row", LocalTaskStatus.Open,
                CreationOperationId: Guid.NewGuid().ToString("N")),
            CancellationToken.None);

        await fixture.OnActorAsync(async () =>
        {
            var tasksCompanion = Assert.Single(viewModel.CompanionRailItems, c => c.Kind == CompanionRailKind.Tasks);
            viewModel.OpenJournalWorkspaceCommand.Execute(null);
            viewModel.SelectedCompanionItem = tasksCompanion;
            var companionTask = viewModel.WaitForCompanionLoadAsync();

            await gateStarted.Task;
            Assert.Same(tasksCompanion, viewModel.SelectedCompanionItem);

            // Switch to To-do primary while retaining the exact same SelectedCompanionItem (Tasks)!
            viewModel.OpenTasksCompanionCommand.Execute(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.Same(tasksCompanion, viewModel.SelectedCompanionItem);

            await WaitUntilAsync(() => viewModel.LocalTasks.Any(t => t.Title == "PRIMARY FRESH ROW"));
            gateRelease.TrySetResult(true);
            await companionTask;
            await Task.Delay(30);

            var sole = Assert.Single(viewModel.LocalTasks);
            Assert.Equal("PRIMARY FRESH ROW", sole.Title);
            Assert.DoesNotContain(viewModel.LocalTasks, t => t.Title == "STALE COMPANION ROW");
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-09:
    // Journal Choose task & verified saved task links remain companion loans under Journal
    // navigation with exact read/publication receipt and typed reference claims; no global To-do transfer.
    [Fact]
    public async Task End09_Journal_choose_task_and_verified_saved_links_remain_companion_loans()
    {
        await TodoFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
            var journalStore = Assert.IsAssignableFrom<ILocalJournalStore>(fixture.Services.GetRequiredService<ILocalMailStore>());
            var today = DateOnly.FromDateTime(DateTime.Today);

            var linkedTask = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Journal companion loan task", "Body", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);
            _ = await taskStore.SaveAsync(
                new LocalTaskDraft(null, "Unlinked distracting task", "Body", LocalTaskStatus.Open,
                    CreationOperationId: Guid.NewGuid().ToString("N")),
                CancellationToken.None);

            var entry = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Daily planning", "Linked work note"),
                CancellationToken.None)).Entry!;
            Assert.Equal(
                JournalMutationDisposition.Acknowledged,
                (await journalStore.LinkJournalTaskReferenceAsync(
                    entry.Version,
                    new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(linkedTask)!),
                    CancellationToken.None)).Disposition);

            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenJournalWorkspaceCommand.Execute(null);
                await WaitUntilAsync(() => viewModel.IsJournalWorkspaceVisible && viewModel.Journal.Entries.Count == 1);

                await viewModel.OpenJournalEntryCommand.ExecuteAsync(viewModel.Journal.Entries[0]);
                Assert.True(viewModel.CanChooseJournalTask);

                viewModel.ChooseJournalTaskCommand.Execute(null);
                await viewModel.WaitForCompanionLoadAsync();
                Assert.True(viewModel.IsJournalWorkspaceVisible);
                Assert.Equal(ShellSection.Journal, viewModel.SelectedNavigationItem.Section);
                Assert.True(viewModel.IsTasksCompanionVisible);
                Assert.False(viewModel.IsTasksWorkspaceVisible);
                Assert.False(viewModel.HasJournalTaskWorkspace);

                var linkedSource = Assert.Single(viewModel.Journal.Sources);
                await viewModel.OpenJournalSourceCommand.ExecuteAsync(linkedSource);
                await WaitUntilAsync(() => viewModel.HasJournalTaskWorkspace && viewModel.LocalTasks.Count == 1);

                Assert.Equal(ShellSection.Journal, viewModel.SelectedNavigationItem.Section);
                Assert.True(viewModel.IsJournalWorkspaceVisible);
                Assert.True(viewModel.IsTasksCompanionVisible);
                Assert.False(viewModel.IsTasksWorkspaceVisible);
                Assert.True(viewModel.HasJournalTaskWorkspace);
                Assert.Equal(linkedTask.Id, Assert.Single(viewModel.LocalTasks).Id);
            });
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-10:
    // Mail and Journal typed task source return retain exact origin checks and deliberate destination
    // handoffs; deleted/replaced/unverified source identities remain held cleanly.
    [Fact]
    public async Task End10_Mail_and_journal_typed_task_source_return_verify_origin_handoff_and_hold_missing_sources()
    {
        var forceObserveNull = false;
        var forceMailSourceHeld = false;
        (MailAccount Account, MailMessage First, MailMessage Second) seeded = default;

        await using var fixture = await TodoFixture.CreateAsync(
            beforeInitialize: async services => seeded = await SeedProvisionedMailboxAsync(services),
            onObserveReference: (inner, reference, ct) =>
                forceObserveNull
                    ? Task.FromResult<LocalTaskItem?>(null)
                    : ((ILocalTaskReferenceStore)inner).ObserveReferenceAsync(reference, ct),
            onVerifyMailSourceLifetime: (inner, claim, ct) =>
                forceMailSourceHeld
                    ? Task.FromResult(new MailSourceLifetimeVerificationReceipt(MailSourceLifetimeVerificationStatus.Held))
                    : inner.VerifyMailSourceLifetimeAsync(claim, ct));

        var viewModel = fixture.ViewModel;
        var mailStore = fixture.Services.GetRequiredService<ILocalMailStore>();
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var journalStore = Assert.IsAssignableFrom<ILocalJournalStore>(mailStore);
        var (account, msgOne, msgTwo) = seeded;

        var note = (await journalStore.CreateJournalEntryAsync(
            Guid.NewGuid().ToString("N"),
            new JournalEntryDraft(DateOnly.FromDateTime(DateTime.Today), "Source check note", "Body"),
            CancellationToken.None)).Entry!;

        // Save legacy/unverified-source task (missing local message incarnation token).
        var unverifiedMailTask = await taskStore.SaveAsync(
            new LocalTaskDraft(
                null,
                "Legacy unverified mail source task",
                "Missing incarnation token",
                LocalTaskStatus.Open,
                SourceMessageId: msgOne.Summary.Id,
                SourceAccountId: account.Id,
                SourceMessageSubject: msgOne.Summary.Subject,
                SourceSender: msgOne.Summary.From,
                CreationOperationId: Guid.NewGuid().ToString("N")),
            CancellationToken.None);

        await fixture.OnActorAsync(async () =>
        {
            await WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.Messages.Count >= 2);
            var targetRow = viewModel.Messages.First(m => m.Id == msgTwo.Summary.Id);
            viewModel.SelectedMessage = targetRow;
            await WaitUntilAsync(() => viewModel.SelectedMessage?.Id == msgTwo.Summary.Id && viewModel.SelectedMessageDetail.HasUsableProjection);

            // Capture verified Mail source link in Mail context, save task, then switch to primary To-do.
            await viewModel.NewLocalTaskFromSelectedMessageCommand.ExecuteAsync(null);
            viewModel.LocalTaskTitle = "Verified mail-linked todo";
            await WaitUntilAsync(() => viewModel.CanSaveLocalTask);
            await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => viewModel.LocalTasks.Any(t => t.Title == "Verified mail-linked todo"));

            viewModel.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && viewModel.LocalTasks.Any(t => t.Title == "Verified mail-linked todo"));

            var verifiedTaskRow = viewModel.LocalTasks.Single(t => t.Title == "Verified mail-linked todo");
            Assert.Equal(
                JournalMutationDisposition.Acknowledged,
                (await journalStore.LinkJournalTaskReferenceAsync(
                    note.Version,
                    new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(verifiedTaskRow.Item)!),
                    CancellationToken.None)).Disposition);

            viewModel.SelectedLocalTask = verifiedTaskRow;
            Assert.True(viewModel.CanReturnToLocalTaskSource);
            await viewModel.ReturnToLocalTaskSourceCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.SelectedMessage?.Id == msgTwo.Summary.Id);

            // Unverified legacy Mail source link refuses CanReturnToLocalTaskSource.
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Id == unverifiedMailTask.Id);
            Assert.False(viewModel.CanReturnToLocalTaskSource);

            // Missing/revoked Mail source stays held on primary To-do with honest status.
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Title == "Verified mail-linked todo");
            forceMailSourceHeld = true;
            await viewModel.ReturnToLocalTaskSourceCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.False(viewModel.IsInboxMailLayoutVisible);
            forceMailSourceHeld = false;

            // Journal link from primary To-do: when task identity missing/replaced, stays held; when verified, hands off cleanly.
            forceObserveNull = true;
            Assert.True(viewModel.CanFindTaskJournalNotes);
            await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.False(viewModel.IsJournalWorkspaceVisible);

            forceObserveNull = false;
            await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => viewModel.IsJournalWorkspaceVisible && viewModel.HasJournalLinkedSourceQuery);
            Assert.Single(viewModel.Journal.Entries, e => e.Title == "Source check note");
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-12:
    // Back to Mail retains existing Mail reader state and local task draft fields, closes only the
    // selected companion through the original route, and never implicitly saves or discards a draft.
    [Fact]
    public async Task End12_Back_to_mail_preserves_mail_reader_state_and_unsaved_task_draft_without_implicit_save_or_discard()
    {
        var storeMutated = false;
        (MailAccount Account, MailMessage First, MailMessage Second) seeded = default;

        await using var fixture = await TodoFixture.CreateAsync(
            beforeInitialize: async services => seeded = await SeedProvisionedMailboxAsync(services),
            onTaskMethodCalled: name =>
            {
                if (name is nameof(ILocalTaskStore.SaveAsync) or nameof(ILocalTaskListStore.SaveTaskWithListsAsync) or nameof(ILocalTaskStore.DeleteAsync))
                {
                    storeMutated = true;
                }
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var (_, _, msgTwo) = seeded;

        await fixture.OnActorAsync(async () =>
        {
            await WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.Messages.Count >= 2);

            viewModel.SelectedMessage = viewModel.Messages.First(m => m.Id == msgTwo.Summary.Id);
            await WaitUntilAsync(() =>
                viewModel.SelectedMessage?.Id == msgTwo.Summary.Id &&
                viewModel.SelectedMessageDetail.HasUsableProjection);

            viewModel.OpenTasksCompanionCommand.Execute(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);

            viewModel.NewLocalTaskCommand.Execute(null);
            viewModel.LocalTaskTitle = "Unsaved task across Back to Mail";
            viewModel.LocalTaskNotes = "Must stay locally without Save or Discard";
            viewModel.LocalTaskDueAt = "2026-12-20 09:00";

            storeMutated = false;
            viewModel.OpenMailWorkspaceCommand.Execute(null);

            Assert.True(viewModel.IsInboxMailLayoutVisible);
            Assert.False(viewModel.IsTasksWorkspaceVisible);
            Assert.False(viewModel.IsTasksCompanionVisible);
            Assert.Null(viewModel.SelectedCompanionItem);
            Assert.Equal(msgTwo.Summary.Id, viewModel.SelectedMessage?.Id);
            Assert.True(viewModel.SelectedMessageDetail.HasUsableProjection);

            Assert.True(viewModel.IsLocalTaskEditorOpen);
            Assert.Equal("Unsaved task across Back to Mail", viewModel.LocalTaskTitle);
            Assert.Equal("Must stay locally without Save or Discard", viewModel.LocalTaskNotes);
            Assert.Equal("2026-12-20 09:00", viewModel.LocalTaskDueAt);
            Assert.Null(viewModel.SelectedLocalTask);
            Assert.False(storeMutated);
            Assert.Empty(await taskStore.ListAsync(includeClosed: true, CancellationToken.None));
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-13:
    // Edit/save/complete/reopen/list actions keep current actor, query/editor/row/pane/navigation
    // witnesses & conditional storage receipts; stale A->B->A route change during await refuses presentation.
    [Fact]
    public async Task End13_Task_mutations_and_lists_keep_witnesses_conditional_receipts_and_refuse_aba_route_changes()
    {
        var statusGateStarted = default(TaskCompletionSource<bool>);
        var statusGateRelease = default(TaskCompletionSource<bool>);
        var statusCalls = 0;

        await using var fixture = await TodoFixture.CreateAsync(
            onTrySetStatusIfCurrent: async (inner, expected, status, ct) =>
            {
                Interlocked.Increment(ref statusCalls);
                if (statusGateStarted is { } started && statusGateRelease is { } release)
                {
                    started.TrySetResult(true);
                    await release.Task.WaitAsync(ct);
                }

                return await ((ILocalTaskConditionalMutationStore)inner).TrySetStatusIfCurrentAsync(expected, status, ct);
            });

        var viewModel = fixture.ViewModel;

        await fixture.OnActorAsync(async () =>
        {
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && !viewModel.IsTasksLoadingState);

            // List lifecycle: Create -> Rename -> Confirm Remove.
            viewModel.LocalTaskListName = "Alpha List";
            Assert.True(viewModel.CanCreateLocalTaskList);
            await viewModel.CreateLocalTaskListCommand.ExecuteAsync(null);
            Assert.Contains(viewModel.LocalTaskListChoices, l => l.Label == "Alpha List");

            viewModel.LocalTaskListFilter = new LocalTaskListFilter(
                viewModel.LocalTaskListChoices.First(l => l.Label == "Alpha List").Id);
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.CanManageLocalTaskLists);
            viewModel.LocalTaskListName = "Alpha Renamed";
            await viewModel.RenameLocalTaskListCommand.ExecuteAsync(null);
            Assert.Contains(viewModel.LocalTaskListChoices, l => l.Label == "Alpha Renamed");

            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.CanReviewRemoveLocalTaskList);
            Assert.True(viewModel.CanReviewRemoveLocalTaskList);

            viewModel.ReviewRemoveLocalTaskListCommand.Execute(null);
            Assert.True(viewModel.CanConfirmRemoveLocalTaskList);
            await viewModel.ConfirmRemoveLocalTaskListCommand.ExecuteAsync(null);
            Assert.DoesNotContain(viewModel.LocalTaskListChoices, l => l.Label == "Alpha Renamed");
            viewModel.LocalTaskListFilter = null;
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);

            // Conditional Create -> Complete -> Reopen via ILocalTaskConditionalMutationStore.
            viewModel.NewLocalTaskCommand.Execute(null);
            viewModel.LocalTaskTitle = "Conditional mutation witness task";
            await WaitUntilAsync(() => viewModel.CanSaveLocalTask);
            await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => viewModel.LocalTasks.Count == 1);

            viewModel.IncludeClosedLocalTasks = true;
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.LocalTasks.Count == 1);
            viewModel.SelectedLocalTask = Assert.Single(viewModel.LocalTasks);

            await viewModel.SetSelectedLocalTaskStatusCommand.ExecuteAsync(LocalTaskStatus.Completed);
            Assert.Equal(LocalTaskStatus.Completed, Assert.Single(viewModel.LocalTasks).Status);
            await viewModel.SetSelectedLocalTaskStatusCommand.ExecuteAsync(LocalTaskStatus.Open);
            Assert.Equal(LocalTaskStatus.Open, Assert.Single(viewModel.LocalTasks).Status);
            Assert.Equal(2, Volatile.Read(ref statusCalls));

            // A -> B -> A route transition during TrySetStatusIfCurrentAsync await refuses stale post-mutation projection.
            statusGateStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            statusGateRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var statusTask = viewModel.SetSelectedLocalTaskStatusCommand.ExecuteAsync(LocalTaskStatus.Completed);
            await statusGateStarted.Task;

            viewModel.OpenMailWorkspaceCommand.Execute(null);
            viewModel.OpenTasksCompanionCommand.Execute(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);

            statusGateRelease.TrySetResult(true);
            await statusTask;
            Assert.Equal(LocalTaskStatus.Open, Assert.Single(viewModel.LocalTasks).Status);
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-14:
    // Supersession, cancellation, and faults during read/page/publication leave held/incomplete
    // status and bounded active producers (<= 2) with no Ready claim or discarded ownership.
    [Fact]
    public async Task End14_Supersession_cancellation_and_faults_during_read_leave_held_status_and_bounded_producers()
    {
        var faultSearch = false;
        var gates = new Queue<(TaskCompletionSource<bool> Started, TaskCompletionSource<bool> Release)>();
        var inFlight = 0;
        var maxInFlight = 0;

        await using var fixture = await TodoFixture.CreateAsync(
            onSearchTaskLists: async (inner, query, page, ct) =>
            {
                var now = Interlocked.Increment(ref inFlight);
                maxInFlight = Math.Max(maxInFlight, now);
                try
                {
                    if (faultSearch)
                    {
                        throw new IOException("Simulated task store failure");
                    }

                    if (gates.Count > 0)
                    {
                        var (started, release) = gates.Dequeue();
                        started.TrySetResult(true);
                        await release.Task;
                    }

                    return await ((ILocalTaskListStore)inner).SearchTaskListsAsync(query, page, ct);
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            });

        var viewModel = fixture.ViewModel;

        await fixture.OnActorAsync(async () =>
        {
            // 1. Read fault leaves Error state (no Ready claim, no empty claim).
            faultSearch = true;
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => viewModel.IsTasksErrorState);
            Assert.True(viewModel.TasksLoading.IsError);
            Assert.False(viewModel.HasVisibleLocalTasks);
            Assert.False(viewModel.IsLocalTasksEmptyState);
            faultSearch = false;

            // 2. Bounded active producers: holding 2 concurrent reads rejects a 3rd un-bounded read until drained.
            var g1Start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var g1Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var g2Start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var g2Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gates.Enqueue((g1Start, g1Release));
            gates.Enqueue((g2Start, g2Release));

            var search1 = viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            await g1Start.Task;

            viewModel.LocalTaskSearchText = "q2";
            var search2 = viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            await g2Start.Task;

            // 3rd search while 2 reads await must hold cleanly and never push inFlight > 2.
            viewModel.LocalTaskSearchText = "q3";
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            Assert.Equal(2, maxInFlight);
            Assert.True(viewModel.IsTasksErrorState);

            g1Release.TrySetResult(true);
            g2Release.TrySetResult(true);
            await search1;
            await search2;
            Assert.Equal(0, Volatile.Read(ref inFlight));

            // Next search completes normally after producers drain.
            viewModel.LocalTaskSearchText = string.Empty;
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            Assert.False(viewModel.IsTasksErrorState);
            Assert.Equal(0, Volatile.Read(ref inFlight));
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-15:
    // Shutdown (DisposeAsync), profile closure, and detached/disposed headless actor changes join
    // active producers and refuse creating new Task producers after retirement.
    [Fact]
    public async Task End15_Shutdown_profile_closure_and_detached_actor_join_close_and_refuse_new_producers()
    {
        var saveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var postCloseStoreCalls = 0;
        var closeJoined = false;

        await using (var fixture = await TodoFixture.CreateAsync(
            onSaveTaskWithLists: async (inner, expected, draft, ct) =>
            {
                saveStarted.TrySetResult(true);
                await saveRelease.Task.WaitAsync(ct);
                return await ((ILocalTaskListStore)inner).SaveTaskWithListsAsync(expected, draft, ct);
            },
            onTaskMethodCalled: _ =>
            {
                if (closeJoined)
                {
                    Interlocked.Increment(ref postCloseStoreCalls);
                }
            }))
        {
            var viewModel = fixture.ViewModel;
            await fixture.OnActorAsync(async () =>
            {
                viewModel.OpenTasksCompanionCommand.Execute(null);
                await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);

                viewModel.NewLocalTaskCommand.Execute(null);
                viewModel.LocalTaskTitle = "Save awaiting during DisposeAsync";
                var saveTask = viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
                await saveStarted.Task;

                var disposeTask = viewModel.DisposeAsync().AsTask();
                Assert.False(disposeTask.IsCompleted);
                saveRelease.TrySetResult(true);
                await saveTask;
                await disposeTask;
                closeJoined = true;

                Assert.False(viewModel.CanOpenTasksWorkspace);
                Assert.False(viewModel.OpenTasksCompanionCommand.CanExecute(null));
                Assert.False(viewModel.CanSaveLocalTask);
                await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
                await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
                Assert.Equal(0, Volatile.Read(ref postCloseStoreCalls));
            });
        }

        // Headless StatusPresentationHeadlessActor retirement refuses post-close Task producers.
        var root = Path.Combine(Path.GetTempPath(), $"tapal-todo-headless-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var host = new StatusPresentationHeadlessActor();
            await using var services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                headlessPresentationActor: host.Binding,
                mcpPresentationHost: host);
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
            var vm = await OnHeadlessActorAsync(host, () => services.GetRequiredService<MainWindowViewModel>());
            await (await OnHeadlessActorAsync(host, vm.InitializeAsync));
            if (await OnHeadlessActorAsync(host, () => vm.IsFirstRunOnboardingActive))
            {
                await (await OnHeadlessActorAsync(host, () => vm.SkipOnboardingCommand.ExecuteAsync(null)));
            }

            var openedBeforeClose = await OnHeadlessActorAsync(host, () =>
            {
                Assert.True(vm.CanOpenTasksWorkspace);
                vm.OpenTasksCompanionCommand.Execute(null);
                return vm.IsTasksWorkspaceVisible;
            });
            Assert.True(openedBeforeClose);

            await (await OnHeadlessActorAsync(host, () => vm.DisposeAsync().AsTask()));
            Assert.Equal(StatusActorAdmission.Closed, host.TrySubmitNormal(() => { }).Admission);
            await host.CloseAdmission();
            Assert.False(vm.CanOpenTasksWorkspace);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-17:
    // Locale refresh projects To-do title & Back labels, preserves LanguageNotificationDebt and
    // metadata version, and does not claim complete non-English translations.
    [Fact]
    public async Task End17_Locale_refresh_projects_todo_titles_preserves_language_debt_and_version_without_fabricated_translations()
    {
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            await TodoFixture.RunAsync(async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OnActorAsync(async () =>
                {
                    CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

                    viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                    Assert.True(viewModel.ShellLocalization.UsesEnglish);
                    Assert.Equal("To-do", viewModel.ShellLocalization["tasks.workspace.title"].Text);
                    Assert.Equal("Back to Mail", viewModel.ShellLocalization["tasks.workspace.back"].Text);
                    var version = viewModel.ShellLocalization.Composition.GetOriginal(TapalLocalizationResources.ApplicationNamespaceId).Metadata.ReferenceRevision;
                    Assert.False(string.IsNullOrWhiteSpace(version));

                    // System locale under fr-FR retains honest original strings without fabricating translations.
                    viewModel.UseSystemInterfaceLanguageCommand.Execute(null);
                    Assert.True(viewModel.ShellLocalization.UsesSystem);
                    Assert.Equal("To-do", viewModel.ShellLocalization["tasks.workspace.title"].Text);
                    Assert.Equal("Back to Mail", viewModel.ShellLocalization["tasks.workspace.back"].Text);
                    Assert.Equal(version, viewModel.ShellLocalization.Composition.GetOriginal(TapalLocalizationResources.ApplicationNamespaceId).Metadata.ReferenceRevision);
                    Assert.Contains(viewModel.LocalTaskViewNavigation, item => item.Id == "inbox" && item.Label == "Inbox");

                    // Failing PropertyChanged subscriber on ShellLocalization records LanguageNotificationDebt and holds language switch until replayed via Theme.
                    var faultTriggered = false;
                    PropertyChangedEventHandler faultHandler = (_, args) =>
                    {
                        if (args.PropertyName == nameof(MainWindowViewModel.ShellLocalization))
                        {
                            faultTriggered = true;
                            throw new InvalidOperationException("Simulated UI binding observer fault on language refresh.");
                        }
                    };
                    viewModel.PropertyChanged += faultHandler;
                    try
                    {
                        viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                        Assert.True(faultTriggered);
                        Assert.False(viewModel.CanChangeInterfaceLanguage);
                    }
                    finally
                    {
                        viewModel.PropertyChanged -= faultHandler;
                    }

                    // Replaying via Theme clears preserved appearance notification debt cleanly.
                    viewModel.SelectedThemeMode = ThemeMode.Dark;
                    await WaitUntilAsync(() => viewModel.CanChangeInterfaceLanguage);
                    Assert.True(viewModel.CanChangeInterfaceLanguage);
                });
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-18:
    // Startup/onboarding eligibility, attached host command-generation guards, and headless actor
    // binding invariants refuse premature, stale, or mismatched Task entry.
    [Fact]
    public async Task End18_Startup_onboarding_command_generation_guards_and_headless_binding_refuse_premature_or_stale_entry()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-todo-end18-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            TestLiveUiDispatcher.EnsureInitialized();
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                var platform = new LocalDevelopmentPlatformServices(root, false, false);
                await using var services = AppCompositionRoot.Build(
                    root,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: true);

                var vm = services.GetRequiredService<MainWindowViewModel>();

                // Pre-InitializeAsync: startup incomplete -> CanOpenTasksWorkspace refused.
                Assert.False(vm.IsStartupComplete);
                Assert.False(vm.CanOpenTasksWorkspace);
                Assert.False(vm.OpenTasksCompanionCommand.CanExecute(null));
                Assert.False(vm.TryRunNativeAccessibilityAction("rail-open-tasks"));
                Assert.False(vm.IsTasksWorkspaceVisible);

                await vm.InitializeAsync();

                // Active onboarding after InitializeAsync still refuses Tasks entry until onboarding settles.
                if (vm.IsFirstRunOnboardingActive)
                {
                    Assert.False(vm.CanOpenTasksWorkspace);
                    Assert.False(vm.TryRunNativeAccessibilityAction("rail-open-tasks"));
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                }

                Assert.True(vm.IsStartupComplete);
                Assert.False(vm.IsFirstRunOnboardingActive);
                Assert.True(vm.CanOpenTasksWorkspace);
                await vm.DisposeAsync();
            });

            // Headless host ownership mismatch throws ArgumentException; off-thread actor throws StatusPresentationAffinityException.
            var hostA = new StatusPresentationHeadlessActor();
            var hostB = new StatusPresentationHeadlessActor();
            await using var baseServices = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                headlessPresentationActor: hostA.Binding,
                mcpPresentationHost: hostA);

            Assert.Throws<StatusPresentationAffinityException>(() =>
                CreateWithHost(baseServices, hostA.Binding, hostA));

            await Assert.ThrowsAsync<ArgumentException>(() =>
                OnHeadlessActorAsync(hostA, () =>
                {
                    _ = CreateWithHost(baseServices, hostA.Binding, hostB);
                }));
            await hostA.CloseAdmission();
            await hostB.CloseAdmission();
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }

        // Verify NavigationBar command-generation & host-eligibility guards in MainWindow.axaml.cs.
        var codeBehind = File.ReadAllText(Path.Combine(FindAppRepositoryRoot(), "src", "Tapal.UI", "Views", "MainWindow.axaml.cs"));
        Assert.Contains("ShellSection.Tasks when owner.CanOpenTasksWorkspace => owner.OpenTasksCompanionCommand", codeBehind, StringComparison.Ordinal);
        Assert.Contains("bool SameAvailability() =>", codeBehind, StringComparison.Ordinal);
        Assert.Contains("tasksEligible == owner.CanOpenTasksWorkspace", codeBehind, StringComparison.Ordinal);
        Assert.Contains("var command = new CommunicationModeNavigationCommand(this, owner, attachment, presentation, shell, navigation);", codeBehind, StringComparison.Ordinal);
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-19:
    // Primary To-do navigation alone performs no reminder reconciliation, provider writeback, network
    // call, or native reminder mutation.
    [Fact]
    public async Task End19_Primary_todo_navigation_performs_no_reminder_reconciliation_provider_writeback_or_native_mutation()
    {
        var forbiddenTaskMethods = new List<string>();
        var forbiddenMailMethods = new List<string>();
        var seeding = true;

        await using var fixture = await TodoFixture.CreateAsync(
            beforeInitialize: async services =>
            {
                var (_, msgOne, _) = await SeedProvisionedMailboxAsync(services);
                var taskStore = services.GetRequiredService<ILocalTaskStore>();
                var dueSoon = DateTimeOffset.UtcNow.AddDays(2);
                var reminderSoon = dueSoon.AddHours(-2);
                await taskStore.SaveAsync(
                    new LocalTaskDraft(
                        null,
                        "Pending reminder linked task",
                        "Privacy & no-mutation check",
                        LocalTaskStatus.Open,
                        DueAtUtc: dueSoon,
                        ReminderAtUtc: reminderSoon,
                        SourceMessageId: msgOne.Summary.Id,
                        SourceAccountId: msgOne.Summary.AccountId,
                        SourceMessageSubject: msgOne.Summary.Subject,
                        SourceSender: msgOne.Summary.From,
                        CreationOperationId: Guid.NewGuid().ToString("N")),
                    CancellationToken.None);
            },
            onTaskMethodCalled: name =>
            {
                if (!seeding && name is nameof(ILocalTaskStore.MarkReminderSnapshotsNotifiedAsync)
                    or nameof(ILocalTaskReminderNotificationCommitStore.MarkReminderSnapshotsNotifiedWithReceiptAsync)
                    or nameof(ILocalTaskStore.ReplaceNativeReminderSnapshotScheduleStateAsync)
                    or nameof(ILocalTaskStore.RequestWritebackReviewAsync)
                    or nameof(ILocalTaskConditionalMutationStore.TryRequestWritebackReviewIfCurrentAsync)
                    or nameof(ILocalTaskStore.SaveAsync)
                    or nameof(ILocalTaskListStore.SaveTaskWithListsAsync))
                {
                    forbiddenTaskMethods.Add(name);
                }
            },
            onMailMethodCalled: name =>
            {
                if (!seeding && (name.Contains("Upsert", StringComparison.Ordinal) ||
                    name.Contains("Delete", StringComparison.Ordinal) ||
                    name.Contains("Provider", StringComparison.Ordinal)))
                {
                    forbiddenMailMethods.Add(name);
                }
            });

        var viewModel = fixture.ViewModel;
        var platform = Assert.IsType<LocalDevelopmentPlatformServices>(fixture.Services.GetRequiredService<IPlatformServices>());
        var scheduledBefore = platform.ScheduledNotifications.Count;
        var notificationsBefore = platform.Notifications.Count;
        seeding = false;
        forbiddenTaskMethods.Clear();
        forbiddenMailMethods.Clear();

        await fixture.OnActorAsync(async () =>
        {
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.LocalTasks.Count == 1);

            viewModel.SelectedLocalTask = Assert.Single(viewModel.LocalTasks);
            Assert.Equal(TaskWritebackReviewState.LocalOnly, viewModel.SelectedLocalTask.Item.WritebackReviewState);

            viewModel.SelectLocalTaskViewCommand.Execute("upcoming");
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);
            viewModel.SelectLocalTaskViewCommand.Execute("today");
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);
            viewModel.SelectLocalTaskViewCommand.Execute("completed");
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);
            viewModel.SelectLocalTaskViewCommand.Execute("inbox");
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);

            viewModel.LocalTaskPriorityFilter = LocalTaskPriority.None;
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);
            viewModel.LocalTaskPriorityFilter = null;
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);

            Assert.Empty(forbiddenTaskMethods);
            Assert.Empty(forbiddenMailMethods);
            Assert.Equal(scheduledBefore, platform.ScheduledNotifications.Count);
            Assert.Equal(notificationsBefore, platform.Notifications.Count);
        });
    }

    // TAPAL-APP-RAIL-GLOBAL-TODO-END-20:
    // Switching from primary To-do to Mail, Calendar, Journal, Chat, or non-Tasks companion retains
    // feature route/load behavior and local draft state across switches and clean settlement.
    [Fact]
    public async Task End20_Switching_from_primary_todo_to_other_workspaces_or_companions_retains_routes_loads_and_local_drafts()
    {
        await using var fixture = await TodoFixture.CreateAsync(
            beforeInitialize: async services => _ = await SeedProvisionedMailboxAsync(services));

        var viewModel = fixture.ViewModel;

        await fixture.OnActorAsync(async () =>
        {
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && !viewModel.IsTasksLoadingState);

            viewModel.NewLocalTaskCommand.Execute(null);
            viewModel.LocalTaskTitle = "Local task draft kept across feature switches";
            viewModel.LocalTaskNotes = "Draft notes retained";
            viewModel.LocalTaskDueAt = "2026-12-28 10:00";

            // 1. Primary To-do -> Mail
            viewModel.OpenMailWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.SelectedMessage is not null);

            // 2. Primary To-do -> Calendar
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await fixture.OpenCalendarDayReadyAsync();
            Assert.True(viewModel.IsCalendarWorkspaceVisible);
            viewModel.NewCalendarWorkspaceEventCommand.Execute(viewModel.CalendarWorkspaceSnapshot);
            viewModel.CalendarEditor.Summary = "Calendar draft retained";

            // 3. Primary To-do -> Journal
            viewModel.OpenTasksCompanionCommand.Execute(null);
            viewModel.OpenJournalWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => viewModel.IsJournalWorkspaceVisible && !viewModel.Journal.IsBusy && viewModel.NewJournalCommand.CanExecute(null));
            viewModel.NewJournalCommand.Execute(null);
            viewModel.JournalDraftTitle = "Journal draft retained";

            // 4. Primary To-do -> Peer Chat
            viewModel.OpenTasksCompanionCommand.Execute(null);
            viewModel.OpenPeerChatWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => viewModel.IsPeerChatWorkspaceVisible && viewModel.CanUsePeerChatAccountForm);
            viewModel.PeerChatEndpoint = "https://matrix.example.org";

            // 5. Primary To-do -> Files companion (returns cleanly to Mail + Files inspector)
            viewModel.OpenTasksCompanionCommand.Execute(null);
            viewModel.OpenFilesCompanionCommand.Execute(null);
            Assert.True(viewModel.IsInboxMailLayoutVisible);
            Assert.True(viewModel.IsFilesInspector);

            // Verify local To-do draft & other feature drafts remained completely intact.
            viewModel.OpenTasksCompanionCommand.Execute(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.True(viewModel.IsLocalTaskEditorOpen);
            Assert.Equal("Local task draft kept across feature switches", viewModel.LocalTaskTitle);
            Assert.Equal("Draft notes retained", viewModel.LocalTaskNotes);
            Assert.Equal("2026-12-28 10:00", viewModel.LocalTaskDueAt);
            Assert.Equal("Calendar draft retained", viewModel.CalendarEditor.Summary);
            Assert.Equal("Journal draft retained", viewModel.JournalDraftTitle);
            Assert.Equal("https://matrix.example.org", viewModel.PeerChatEndpoint);
        });
    }

    private static async Task<(MailAccount Account, MailMessage First, MailMessage Second)> SeedProvisionedMailboxAsync(ServiceProvider services)
    {
        const string accountId = "todo-end-work";
        const string inboxId = "todo-end-inbox";
        var config = services.GetRequiredService<AccountConfigurationStore>();
        var store = services.GetRequiredService<ILocalMailStore>();
        var configured = new StoredImapSmtpAccount(
            accountId, "Work", "work@example.com", "custom-imap-smtp",
            "imap.example.com", 993, MailTransportSecurity.SslTls,
            "smtp.example.com", 465, MailTransportSecurity.SslTls,
            MailAuthenticationKind.AppPassword, "work@example.com",
            $"mail.account.{accountId}.credential", 100, true,
            ProductionDefaults.DefaultSyncPolicy,
            new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
        {
            SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
        };
        await using var lease = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
        using var provisioning = await config.BeginImapProvisioningAsync(configured, lease, CancellationToken.None);
        var issued = provisioning.Account;
        await config.SaveAsync(issued, CancellationToken.None, lease);
        var account = new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
        {
            AccountIncarnationId = issued.AccountIncarnationId
        };
        await store.UpsertAccountAsync(account, CancellationToken.None);
        await store.UpsertFoldersAsync([new MailFolder(inboxId, accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 1)], CancellationToken.None);

        var msgOne = CreateMessage("todo-msg-1", accountId, inboxId, "First work message", "alice@example.com", "Body one");
        var msgTwo = CreateMessage("todo-msg-2", accountId, inboxId, "Second work message", "bob@example.com", "Body two");
        foreach (var msg in new[] { msgOne, msgTwo })
        {
            await store.UpsertMessageAsync(msg, $"raw/{msg.Summary.Id}.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                msg.Summary.Id,
                new MemoryStream(Encoding.UTF8.GetBytes($"From: {msg.Summary.From}\r\nSubject: {msg.Summary.Subject}\r\n\r\n{msg.PlainTextBody}")),
                CancellationToken.None);
        }

        return (account, msgOne, msgTwo);
    }

    private static MailMessage CreateMessage(string id, string accountId, string folderId, string subject, string from, string body) =>
        new(
            Summary: new MailMessageSummary(
                Id: id,
                AccountId: accountId,
                FolderId: folderId,
                From: from,
                To: ["work@example.com"],
                Cc: [],
                Subject: subject,
                BodyPreview: body,
                Date: new DateTimeOffset(DateTime.Today.AddHours(10)),
                IsRead: false,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: $"thread-{id}",
                ProviderMessageId: $"provider-{id}"),
            PlainTextBody: body,
            HtmlBody: $"<p>{body}</p>",
            Parts: [new MimePart("text/plain", null, body.Length, $"parts/{id}.txt")],
            Attachments: [],
            IsBodyTruncated: false);

    private static async Task OnHeadlessActorAsync(StatusPresentationHeadlessActor host, Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = host.TrySubmitNormal(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        Assert.Equal(StatusActorAdmission.Accepted, submission.Admission);
        Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt!.Settlement);
        await tcs.Task;
    }

    private static async Task<T> OnHeadlessActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = host.TrySubmitNormal(() =>
        {
            try
            {
                tcs.SetResult(action());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        Assert.Equal(StatusActorAdmission.Accepted, submission.Admission);
        Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt!.Settlement);
        return await tcs.Task;
    }

    private static async Task OnHeadlessActorTeardownAsync(StatusPresentationHeadlessActor host, Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = host.TrySubmitTeardown(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        Assert.Equal(StatusActorAdmission.Accepted, submission.Admission);
        Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt!.Settlement);
        await tcs.Task;
    }

    private static MainWindowViewModel CreateWithHost(
        ServiceProvider services,
        StatusPresentationActorBinding binding,
        StatusPresentationHeadlessActor host) =>
        new(
            services.GetRequiredService<IShellNavigationService>(),
            services.GetRequiredService<IPlatformServices>(),
            services.GetRequiredService<ILocalMailStore>(),
            services.GetRequiredService<LocalStoreRecoveryService>(),
            services.GetRequiredService<IMailQueryService>(),
            services.GetRequiredService<IMailCommandService>(),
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
            services.GetRequiredService<IBackgroundSyncCoordinator>(),
            services.GetRequiredService<StartupDataCleaner>(),
            services.GetRequiredService<OnboardingStateStore>(),
            services.GetRequiredService<IAgentAuditStore>(),
            services.GetRequiredService<LocalModelRuntimeService>(),
            statusPresentationActor: binding,
            mcpPresentationHost: host);

    private static string FindAppRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Tapal.UI", "Views", "MainWindow.axaml")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal App repository root.");
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutSeconds = 5)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(condition(), "Timed out waiting for expected Tasks workspace condition.");
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }

    private sealed class TodoFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;

        private TodoFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public async Task OpenCalendarDayReadyAsync()
        {
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await ViewModel.UseCalendarDayCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
        }

        public static async Task RunAsync(Func<TodoFixture, Task> body)
        {
            await using var fixture = await CreateAsync();
            await body(fixture);
        }

        public static async Task<TodoFixture> CreateAsync(
            Func<ServiceProvider, Task>? beforeInitialize = null,
            Func<ILocalTaskStore, LocalTaskQuery, PageRequest, CancellationToken, Task<LocalTaskWorkspacePage>>? onSearchTaskLists = null,
            Func<ILocalTaskStore, LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveReference = null,
            Func<ILocalTaskStore, LocalTaskItem?, LocalTaskDraft, CancellationToken, Task<LocalTaskWorkspaceSave>>? onSaveTaskWithLists = null,
            Func<ILocalTaskStore, LocalTaskItem, LocalTaskStatus, CancellationToken, Task<LocalTaskItem?>>? onTrySetStatusIfCurrent = null,
            Func<IMailSourceLifetimeVerificationService, MailSourceLifetimeClaim, CancellationToken, Task<MailSourceLifetimeVerificationReceipt>>? onVerifyMailSourceLifetime = null,
            Action<string>? onTaskMethodCalled = null,
            Action<string>? onMailMethodCalled = null)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-global-todo-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            ServiceProvider services = null!;
            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                services = AppCompositionRoot.Build(
                    rootDirectory,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: true);

                if (beforeInitialize is not null)
                {
                    await beforeInitialize(services);
                }

                if (onSearchTaskLists is not null || onObserveReference is not null ||
                    onSaveTaskWithLists is not null || onTrySetStatusIfCurrent is not null ||
                    onVerifyMailSourceLifetime is not null ||
                    onTaskMethodCalled is not null || onMailMethodCalled is not null)
                {
                    var realTaskStore = services.GetRequiredService<ILocalTaskStore>();
                    var realMailStore = services.GetRequiredService<ILocalMailStore>();
                    var wrappedTaskStore = GlobalTodoTaskStoreProxy.Wrap(
                        realTaskStore,
                        onSearchTaskLists: onSearchTaskLists is null ? null : (q, p, ct) => onSearchTaskLists(realTaskStore, q, p, ct),
                        onObserveReference: onObserveReference is null ? null : (r, ct) => onObserveReference(realTaskStore, r, ct),
                        onSaveTaskWithLists: onSaveTaskWithLists is null ? null : (e, d, ct) => onSaveTaskWithLists(realTaskStore, e, d, ct),
                        onTrySetStatusIfCurrent: onTrySetStatusIfCurrent is null ? null : (e, s, ct) => onTrySetStatusIfCurrent(realTaskStore, e, s, ct),
                        onMethodCalled: onTaskMethodCalled);
                    var wrappedMailStore = GlobalTodoMailStoreProxy.Wrap(
                        realMailStore,
                        onVerifyMailSourceLifetime: onVerifyMailSourceLifetime,
                        onMethodCalled: onMailMethodCalled);
                    viewModel = CreateWrappedViewModel(services, wrappedMailStore, wrappedTaskStore);
                }
                else
                {
                    viewModel = services.GetRequiredService<MainWindowViewModel>();
                }

                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            return new TodoFixture(rootDirectory, services, viewModel);
        }

        private static MainWindowViewModel CreateWrappedViewModel(
            ServiceProvider services,
            IGlobalTodoMailCompositeStore mailStore,
            IGlobalTodoTaskCompositeStore taskStore) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                mailStore,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                mailStore,
                mailStore,
                mailStore,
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
                notificationBadgeService: services.GetRequiredService<NotificationBadgeService>(),
                notificationReceiptStore: services.GetRequiredService<NotificationReceiptStore>(),
                accountHealthNotificationStateStore: services.GetRequiredService<AccountHealthNotificationStateStore>(),
                sendDraftAttentionNotificationStateStore: services.GetRequiredService<SendDraftAttentionNotificationStateStore>(),
                priorityPersonNotificationStateStore: services.GetRequiredService<PriorityPersonNotificationStateStore>(),
                cleanupOutcomeNotificationStateStore: services.GetRequiredService<CleanupOutcomeNotificationStateStore>(),
                importRunOutcomeStore: services.GetRequiredService<ImportRunOutcomeStore>(),
                localImportRollbackService: services.GetRequiredService<LocalImportRollbackService>(),
                securityAttentionNotificationStateStore: services.GetRequiredService<SecurityAttentionNotificationStateStore>(),
                dailyBriefNotificationStateStore: services.GetRequiredService<DailyBriefNotificationStateStore>(),
                dailyBriefPreferenceService: services.GetRequiredService<DailyBriefPreferenceService>(),
                mailReminderNotificationScheduler: services.GetRequiredService<MailReminderNotificationScheduler>(),
                localTaskStore: taskStore,
                attachmentMemoryService: mailStore,
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: services.GetService<StatusPresentationActorBinding>(),
                mcpPresentationHost: services.GetService<StatusPresentationHeadlessActor>(),
                peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
                journalUnfinishedWorkService: services.GetRequiredService<JournalUnfinishedWorkService>(),
                taskUnfinishedWorkService: services.GetRequiredService<TaskUnfinishedWorkService>(),
                calendarUnfinishedWorkService: services.GetRequiredService<CalendarUnfinishedWorkService>(),
                applicationExtent: services.GetRequiredService<TapalApplicationExtent>(),
                settingsIdentityUnfinishedWorkService: services.GetRequiredService<SettingsIdentityUnfinishedWorkService>(),
                settingsSenderUnfinishedWorkService: services.GetRequiredService<SettingsSenderUnfinishedWorkService>(),
                undoSendWindowUnfinishedWorkService: services.GetRequiredService<UndoSendWindowUnfinishedWorkService>(),
                settingsNotificationUnfinishedWorkService: services.GetRequiredService<SettingsNotificationUnfinishedWorkService>(),
                mailReminderDefaultsUnfinishedWorkService: services.GetRequiredService<MailReminderDefaultsUnfinishedWorkService>(),
                mailRulesEditorUnfinishedWorkService: services.GetRequiredService<MailRulesEditorUnfinishedWorkService>(),
                composerTemplateMetadataUnfinishedWorkService: services.GetRequiredService<ComposerTemplateMetadataUnfinishedWorkService>(),
                accountSetupUnfinishedWorkService: services.GetRequiredService<AccountSetupUnfinishedWorkService>(),
                replyDeadlineUnfinishedWorkService: services.GetRequiredService<ReplyDeadlineUnfinishedWorkService>());

        public async ValueTask DisposeAsync()
        {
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
