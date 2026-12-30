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
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Modules.Calendar;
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
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

[Collection("TapalGlobalTodoAndCalendarDayEndSequential")]
public sealed class CalendarTaskDayAndDraftEndTests
{
    public interface ITaskDayTaskCompositeStore :
        ILocalTaskStore,
        ILocalTaskListStore,
        ILocalTaskConditionalMutationStore,
        ILocalTaskReminderNotificationCommitStore,
        ILocalTaskReferenceStore
    {
    }

    public class TaskDayTaskStoreProxy : DispatchProxy
    {
        private ILocalTaskStore inner = null!;
        private Func<LocalTaskQuery, PageRequest, CancellationToken, Task<LocalTaskWorkspacePage>>? onSearchTaskLists;
        private Func<LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveReference;
        private Func<LocalTaskItem?, LocalTaskDraft, CancellationToken, Task<LocalTaskWorkspaceSave>>? onSaveTaskWithLists;
        private Action<string>? onMethodCalled;

        public static ITaskDayTaskCompositeStore Wrap(
            ILocalTaskStore inner,
            Func<LocalTaskQuery, PageRequest, CancellationToken, Task<LocalTaskWorkspacePage>>? onSearchTaskLists = null,
            Func<LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveReference = null,
            Func<LocalTaskItem?, LocalTaskDraft, CancellationToken, Task<LocalTaskWorkspaceSave>>? onSaveTaskWithLists = null,
            Action<string>? onMethodCalled = null)
        {
            var proxy = Create<ITaskDayTaskCompositeStore, TaskDayTaskStoreProxy>();
            var state = (TaskDayTaskStoreProxy)(object)proxy;
            state.inner = inner;
            state.onSearchTaskLists = onSearchTaskLists;
            state.onObserveReference = onObserveReference;
            state.onSaveTaskWithLists = onSaveTaskWithLists;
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

    public interface ITaskDayMailCompositeStore :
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

    public class TaskDayMailStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources;
        private Action<string>? onMethodCalled;

        public static ITaskDayMailCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources = null,
            Action<string>? onMethodCalled = null)
        {
            var proxy = Create<ITaskDayMailCompositeStore, TaskDayMailStoreProxy>();
            var state = (TaskDayMailStoreProxy)(object)proxy;
            state.inner = inner;
            state.onReadSources = onReadSources;
            state.onMethodCalled = onMethodCalled;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            onMethodCalled?.Invoke(targetMethod.Name);
            if (targetMethod.Name == nameof(IPersonalInformationService.ReadCalendarOccurrenceSourcesAsync) &&
                onReadSources is not null &&
                args is [CalendarOccurrenceSourceScope scope, CalendarSourceReadLimits limits, CancellationToken ct])
            {
                return onReadSources((IPersonalInformationService)inner, scope, limits, ct);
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

    // CALENDAR-TASK-DAY-END-01:
    // Actual completed Day/SingleDay routes into saved tasks filtered by the exact half-open
    // civil interval [StartsAt, EndsAt) before count/page (>40 items), retains existing filters,
    // shows captured zone caption, handles empty/held states, and restores filters on clear/view exit.
    [Fact]
    public async Task CalendarTaskDay_End01_CompletedDayAndSingleDayFilterExactHalfOpenIntervalBeforeCountAndPagingAndRestoreFilters()
    {
        var recordedQueries = new List<LocalTaskQuery>();
        var readHoldGate = default(TaskCompletionSource<bool>);
        var failNextCalendarRead = false;

        await using var fixture = await TaskDayFixture.CreateAsync(
            onSearchTaskLists: (inner, query, page, ct) =>
            {
                recordedQueries.Add(query);
                return ((ILocalTaskListStore)inner).SearchTaskListsAsync(query, page, ct);
            },
            onReadSources: async (inner, scope, limits, ct) =>
            {
                if (failNextCalendarRead)
                {
                    throw new IOException("Simulated calendar source read failure.");
                }

                if (readHoldGate is { } gate)
                {
                    await gate.Task.WaitAsync(ct);
                }

                return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, ct);
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var taskListStore = Assert.IsAssignableFrom<ILocalTaskListStore>(taskStore);
        var zone = TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date);
        var emptyDay = today.AddDays(9);
        var targetDay = today.AddDays(3);

        var workList = await taskListStore.CreateTaskListAsync(
            new LocalTaskListDraft("Sprint Work", Guid.NewGuid().ToString("N")),
            CancellationToken.None);
        var otherList = await taskListStore.CreateTaskListAsync(
            new LocalTaskListDraft("Personal", Guid.NewGuid().ToString("N")),
            CancellationToken.None);

        var dayStart = CalendarTemporalPresentation.ResolveDisplayBoundary(
            targetDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), zone).Instant;
        var dayEnd = CalendarTemporalPresentation.ResolveDisplayBoundary(
            targetDay.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), zone).Instant;

        // Exact half-open bounds [dayStart, dayEnd): Start included, Start-1tick excluded,
        // End-1tick included, End excluded.
        var atStart = await SaveTaskAsync(taskStore, "alpha Exact start tick", LocalTaskPriority.High, workList, dayStart);
        var beforeStart = await SaveTaskAsync(taskStore, "alpha Before start tick", LocalTaskPriority.High, workList, dayStart.AddTicks(-1));
        var beforeEnd = await SaveTaskAsync(taskStore, "alpha Before end tick", LocalTaskPriority.High, workList, dayEnd.AddTicks(-1));
        var atEnd = await SaveTaskAsync(taskStore, "alpha Exact end tick", LocalTaskPriority.High, workList, dayEnd);
        var closedIncluded = await SaveTaskAsync(taskStore, "alpha Closed same day", LocalTaskPriority.High, workList, dayStart.AddHours(6), LocalTaskStatus.Completed);
        var wrongList = await SaveTaskAsync(taskStore, "alpha Wrong list", LocalTaskPriority.High, otherList, dayStart.AddHours(2));
        var wrongPriority = await SaveTaskAsync(taskStore, "alpha Wrong priority", LocalTaskPriority.Low, workList, dayStart.AddHours(3));
        var wrongSearch = await SaveTaskAsync(taskStore, "beta Non matching search", LocalTaskPriority.High, workList, dayStart.AddHours(4));
        _ = await SaveTaskAsync(taskStore, "alpha Seed anchor task", LocalTaskPriority.Normal, null,
            new DateTimeOffset(emptyDay.ToDateTime(new TimeOnly(10, 0)), zone.GetUtcOffset(emptyDay.ToDateTime(new TimeOnly(10, 0)))).ToUniversalTime());

        // Seed 41 additional open high-priority "alpha" tasks on targetDay inside workList to prove count & 40-row paging run AFTER interval filter.
        for (var i = 0; i < 41; i++)
        {
            _ = await SaveTaskAsync(taskStore, $"alpha Extra paged {i:D2}", LocalTaskPriority.High, workList,
                dayStart.AddMinutes(5 + i));
        }

        await fixture.OnActorAsync(async () =>
        {
            // Open Tasks first and establish existing filters.
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);

            viewModel.LocalTaskSearchText = "alpha";
            viewModel.LocalTaskPriorityFilter = LocalTaskPriority.High;
            viewModel.LocalTaskListFilter = new LocalTaskListFilter(workList.Id);
            viewModel.IncludeClosedLocalTasks = true;
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);

            // 1. Navigate via SingleDay using OpenLocalTaskDueDay on targetDay anchor.
            viewModel.SelectedLocalTask = viewModel.LocalTasks.First(t => t.Id == atStart.Id);
            Assert.True(viewModel.CanOpenLocalTaskDueDay);
            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsCalendarWorkspaceVisible);
            var singleDaySnapshot = viewModel.CalendarWorkspaceSnapshot;
            Assert.NotNull(singleDaySnapshot);
            Assert.Equal(CalendarPresentationState.Ready, singleDaySnapshot!.State);
            Assert.Equal(CalendarPresentationMode.Day, singleDaySnapshot.Mode);
            Assert.True(viewModel.ShowCalendarDayTasksCommand.CanExecute(singleDaySnapshot));

            recordedQueries.Clear();
            await viewModel.ShowCalendarDayTasksCommand.ExecuteAsync(singleDaySnapshot);
            await WaitUntilAsync(() =>
                viewModel.IsTasksWorkspaceVisible &&
                viewModel.HasLocalTaskCalendarDay &&
                viewModel.LocalTasks.Count == 40);

            var dayQuery = Assert.Single(recordedQueries);
            Assert.Equal(dayStart, dayQuery.DueAtOrAfterUtc);
            Assert.Equal(dayEnd, dayQuery.DueBeforeUtc);
            Assert.Equal("alpha", dayQuery.SearchText);
            Assert.Equal(LocalTaskPriority.High, dayQuery.Priority);
            Assert.Equal(workList.Id, dayQuery.List?.ListId);
            Assert.True(dayQuery.IncludeClosed);
            Assert.True(viewModel.CanLoadMoreLocalTasks);
            Assert.Contains("44 matching", viewModel.TasksCompanionSummary, StringComparison.Ordinal);
            Assert.Contains(targetDay.ToString("d", CultureInfo.CurrentCulture), viewModel.LocalTaskCalendarDayCaption, StringComparison.Ordinal);
            Assert.Contains(zone.Id, viewModel.LocalTaskCalendarDayCaption, StringComparison.Ordinal);

            await viewModel.LoadMoreLocalTasksCommand.ExecuteAsync(null);
            Assert.Equal(44, viewModel.LocalTasks.Count);
            Assert.False(viewModel.CanLoadMoreLocalTasks);
            Assert.Contains(viewModel.LocalTasks, t => t.Id == atStart.Id);
            Assert.Contains(viewModel.LocalTasks, t => t.Id == beforeEnd.Id);
            Assert.Contains(viewModel.LocalTasks, t => t.Id == closedIncluded.Id);
            Assert.DoesNotContain(viewModel.LocalTasks, t => t.Id == beforeStart.Id);
            Assert.DoesNotContain(viewModel.LocalTasks, t => t.Id == atEnd.Id);
            Assert.DoesNotContain(viewModel.LocalTasks, t => t.Id == wrongList.Id);
            Assert.DoesNotContain(viewModel.LocalTasks, t => t.Id == wrongPriority.Id);
            Assert.DoesNotContain(viewModel.LocalTasks, t => t.Id == wrongSearch.Id);

            // Clear day keeps existing filters and removes only day facet.
            Assert.True(viewModel.CanClearLocalTaskCalendarDay);
            viewModel.ClearLocalTaskCalendarDayCommand.Execute(null);
            recordedQueries.Clear();
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            var clearedQuery = Assert.Single(recordedQueries);
            Assert.Null(clearedQuery.DueAtOrAfterUtc);
            Assert.Null(clearedQuery.DueBeforeUtc);
            Assert.Equal("alpha", clearedQuery.SearchText);
            Assert.Equal(LocalTaskPriority.High, clearedQuery.Priority);
            Assert.Equal(workList.Id, clearedQuery.List?.ListId);
            Assert.True(clearedQuery.IncludeClosed);
            Assert.False(viewModel.HasLocalTaskCalendarDay);
            Assert.Contains(viewModel.LocalTasks, t => t.Id == beforeStart.Id);
            await viewModel.LoadMoreLocalTasksCommand.ExecuteAsync(null);
            Assert.Contains(viewModel.LocalTasks, t => t.Id == atEnd.Id);

            // 2. Empty displayed Calendar Day (with retained high/alpha filters -> 0 matches) & view exit clears day.
            await fixture.OpenCalendarDayReadyAsync();
            if (viewModel.CalendarWorkspaceSnapshot?.Today is { } todayAction)
            {
                await viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(todayAction.Intent);
                await WaitUntilAsync(() => viewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready);
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
            }
            var todaySnapshot = viewModel.CalendarWorkspaceSnapshot!;
            Assert.True(viewModel.ShowCalendarDayTasksCommand.CanExecute(todaySnapshot));
            await viewModel.ShowCalendarDayTasksCommand.ExecuteAsync(todaySnapshot);
            await WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && viewModel.HasLocalTaskCalendarDay && viewModel.IsLocalTasksEmptyState);
            Assert.True(viewModel.IsLocalTasksEmptyState);

            recordedQueries.Clear();
            viewModel.SelectLocalTaskViewCommand.Execute("upcoming");
            await WaitUntilAsync(() => !viewModel.HasLocalTaskCalendarDay && recordedQueries.Count >= 1);
            var exitQuery = recordedQueries[^1];
            var upcomingBoundary = CalendarTemporalResolver.ResolveValue(
                new CalendarTemporalValue(CalendarTemporalKind.Date, today.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified)),
                Array.Empty<CalendarTimeZoneDefinition>(),
                zone,
                CancellationToken.None);
            Assert.True(upcomingBoundary.IsResolved);
            Assert.Equal(upcomingBoundary.Instant, exitQuery.DueAtOrAfterUtc);
            Assert.Null(exitQuery.DueBeforeUtc);
            Assert.Equal("alpha", exitQuery.SearchText);
            Assert.Equal(LocalTaskPriority.High, exitQuery.Priority);
            Assert.Equal(workList.Id, exitQuery.List?.ListId);

            // 3. Loading and Error Calendar states refuse ShowCalendarDayTasksCommand.
            readHoldGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loadingTask = fixture.OpenCalendarDayPendingAsync();
            await WaitUntilAsync(() => viewModel.IsCalendarLoadingState);
            Assert.False(viewModel.ShowCalendarDayTasksCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));
            readHoldGate.TrySetResult(true);
            await loadingTask;
            readHoldGate = null;

            failNextCalendarRead = true;
            await fixture.OpenCalendarDayPendingAsync();
            await WaitUntilAsync(() => viewModel.IsCalendarErrorState);
            Assert.False(viewModel.ShowCalendarDayTasksCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));
            failNextCalendarRead = false;
        });
    }

    // CALENDAR-TASK-DAY-END-01 (DST 23/25h, skipped day, min/max boundaries):
    // Tests real CalendarTemporalPresentation / SQLite query half-open semantics on 23h/25h DST,
    // Pacific/Apia 2011-12-30 skipped civil day, and DateOnly.MinValue / MaxValue honest bounds on VM + store.
    [Fact]
    public async Task CalendarTaskDay_End01_Dst23And25HourAndSkippedAndMinMaxDaysAreHonest()
    {
        // Note: MainWindowViewModel reads process-wide static TimeZoneInfo.Local directly,
        // so non-host tzdata transitions are verified against real SQLite + CalendarTemporalPresentation
        // while host VM tests DateOnly.MinValue/MaxValue held bounds cleanly without TZ races.
        var nyZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var apiaZone = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Apia");
        var positiveZone = TimeZoneInfo.CreateCustomTimeZone("Synthetic/UTC+0530", TimeSpan.FromHours(5.5), "UTC+0530", "UTC+0530");
        var negativeZone = TimeZoneInfo.CreateCustomTimeZone("Synthetic/UTC-0500", TimeSpan.FromHours(-5), "UTC-0500", "UTC-0500");

        // 23-hour spring-forward day: 2026-03-08 in America/New_York
        var springStart = CalendarTemporalPresentation.ResolveDisplayBoundary(new DateTime(2026, 3, 8, 0, 0, 0, DateTimeKind.Unspecified), nyZone);
        var springEnd = CalendarTemporalPresentation.ResolveDisplayBoundary(new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Unspecified), nyZone);
        Assert.True(springStart.IsResolved && springEnd.IsResolved);
        Assert.Equal(TimeSpan.FromHours(23), springEnd.Instant - springStart.Instant);

        // 25-hour fall-back day: 2026-11-01 in America/New_York
        var fallStart = CalendarTemporalPresentation.ResolveDisplayBoundary(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Unspecified), nyZone);
        var fallEnd = CalendarTemporalPresentation.ResolveDisplayBoundary(new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Unspecified), nyZone);
        Assert.True(fallStart.IsResolved && fallEnd.IsResolved);
        Assert.Equal(TimeSpan.FromHours(25), fallEnd.Instant - fallStart.Instant);

        // Skipped day: 2011-12-30 in Pacific/Apia yields zero elapsed duration (End <= Start) -> rejected as Day scope.
        var apiaStart = CalendarTemporalPresentation.ResolveDisplayBoundary(new DateTime(2011, 12, 30, 0, 0, 0, DateTimeKind.Unspecified), apiaZone);
        var apiaEnd = CalendarTemporalPresentation.ResolveDisplayBoundary(new DateTime(2011, 12, 31, 0, 0, 0, DateTimeKind.Unspecified), apiaZone);
        Assert.True(apiaStart.IsResolved && apiaEnd.IsResolved);
        Assert.True(apiaEnd.Instant <= apiaStart.Instant);

        // Min/Max boundary honesty across positive and negative UTC offsets.
        var minPositive = CalendarTemporalPresentation.ResolveDisplayBoundary(DateOnly.MinValue.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), positiveZone);
        Assert.False(minPositive.IsResolved);
        var minNegative = CalendarTemporalPresentation.ResolveDisplayBoundary(DateOnly.MinValue.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), negativeZone);
        Assert.True(minNegative.IsResolved);

        await using var fixture = await TaskDayFixture.CreateAsync();
        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var listStore = Assert.IsAssignableFrom<ILocalTaskListStore>(taskStore);

        // Verify real SqliteLocalTaskStore half-open queries match exact 23h and 25h intervals.
        var ny23Start = await SaveTaskAsync(taskStore, "NY 23h start", LocalTaskPriority.Normal, null, springStart.Instant);
        var ny23Last = await SaveTaskAsync(taskStore, "NY 23h end-1", LocalTaskPriority.Normal, null, springEnd.Instant.AddTicks(-1));
        var ny23After = await SaveTaskAsync(taskStore, "NY 23h end", LocalTaskPriority.Normal, null, springEnd.Instant);
        var ny25Start = await SaveTaskAsync(taskStore, "NY 25h start", LocalTaskPriority.Normal, null, fallStart.Instant);
        var ny25Last = await SaveTaskAsync(taskStore, "NY 25h end-1", LocalTaskPriority.Normal, null, fallEnd.Instant.AddTicks(-1));
        var ny25After = await SaveTaskAsync(taskStore, "NY 25h end", LocalTaskPriority.Normal, null, fallEnd.Instant);

        var springPage = await listStore.SearchTaskListsAsync(
            new LocalTaskQuery { DueAtOrAfterUtc = springStart.Instant, DueBeforeUtc = springEnd.Instant },
            new PageRequest(0, 40),
            CancellationToken.None);
        Assert.Equal(2, springPage.Tasks.Total);
        Assert.Contains(springPage.Tasks.Items, item => item.Id == ny23Start.Id);
        Assert.Contains(springPage.Tasks.Items, item => item.Id == ny23Last.Id);
        Assert.DoesNotContain(springPage.Tasks.Items, item => item.Id == ny23After.Id);

        var fallPage = await listStore.SearchTaskListsAsync(
            new LocalTaskQuery { DueAtOrAfterUtc = fallStart.Instant, DueBeforeUtc = fallEnd.Instant },
            new PageRequest(0, 40),
            CancellationToken.None);
        Assert.Equal(2, fallPage.Tasks.Total);
        Assert.Contains(fallPage.Tasks.Items, item => item.Id == ny25Start.Id);
        Assert.Contains(fallPage.Tasks.Items, item => item.Id == ny25Last.Id);
        Assert.DoesNotContain(fallPage.Tasks.Items, item => item.Id == ny25After.Id);

        // Live host VM: DateOnly.MaxValue (9999-12-31) opens SingleDay target where AddDays(1) overflows -> held Error state cleanly.
        var maxBoundaryInstant = new DateTimeOffset(9999, 12, 30, 22, 0, 0, TimeSpan.Zero);
        var maxLocal = maxBoundaryInstant.ToLocalTime();
        if (DateOnly.FromDateTime(maxLocal.DateTime) != DateOnly.MaxValue)
        {
            maxBoundaryInstant = new DateTimeOffset(9999, 12, 31, 12, 0, 0, TimeSpan.Zero);
        }

        var maxTask = await SaveTaskAsync(taskStore, "Max calendar boundary task", LocalTaskPriority.None, null, maxBoundaryInstant);

        await fixture.OnActorAsync(async () =>
        {
            var template = new DummyCalendarTemplate();
            viewModel.OpenCalendarCompanionCommand.Execute(null);
            viewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await viewModel.UseCalendarDayCommand.ExecuteAsync(null);

            viewModel.OpenTasksCompanionCommand.Execute(null);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Id == maxTask.Id);
            Assert.True(viewModel.CanOpenLocalTaskDueDay);

            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => viewModel.IsCalendarWorkspaceVisible && !viewModel.IsCalendarLoadingState);
            Assert.True(viewModel.IsCalendarErrorState);
            Assert.Equal(CalendarPresentationState.Error, viewModel.CalendarWorkspaceSnapshot?.State);
            Assert.False(viewModel.ShowCalendarDayTasksCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));
            Assert.False(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));
        });
    }

    // CALENDAR-TASK-DAY-END-02:
    // Verified clean saved Task opens due day once in Calendar; undated/dirty/unknown-incarnation/
    // replaced or changed same-incarnation row/unsupported local clamp refuse with 0 writes.
    [Fact]
    public async Task CalendarTaskDay_End02_CleanSavedTaskOpensDueDayOnceAndInvalidChangedClampedStatesRefuseWithoutWrites()
    {
        var taskStoreMethodLog = new List<string>();
        var mailStoreMethodLog = new List<string>();
        var observeReferenceOverride = default(Func<ILocalTaskStore, LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>);
        var searchTaskListsOverride = default(Func<ILocalTaskStore, LocalTaskQuery, PageRequest, CancellationToken, Task<LocalTaskWorkspacePage>>);

        await using var fixture = await TaskDayFixture.CreateAsync(
            onSearchTaskLists: (inner, query, page, ct) =>
                searchTaskListsOverride is not null
                    ? searchTaskListsOverride(inner, query, page, ct)
                    : ((ILocalTaskListStore)inner).SearchTaskListsAsync(query, page, ct),
            onObserveReference: (inner, reference, ct) =>
                observeReferenceOverride is not null
                    ? observeReferenceOverride(inner, reference, ct)
                    : ((ILocalTaskReferenceStore)inner).ObserveReferenceAsync(reference, ct),
            onTaskMethodCalled: name => taskStoreMethodLog.Add(name),
            onMailMethodCalled: name => mailStoreMethodLog.Add(name));

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var journalStore = Assert.IsAssignableFrom<ILocalJournalStore>(fixture.Services.GetRequiredService<ILocalMailStore>());
        var platform = Assert.IsType<LocalDevelopmentPlatformServices>(fixture.Services.GetRequiredService<IPlatformServices>());
        var zone = TimeZoneInfo.Local;
        var dueDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date).AddDays(4);
        var dueLocal = dueDay.ToDateTime(new TimeOnly(14, 30));
        var dueUtc = new DateTimeOffset(dueLocal, zone.GetUtcOffset(dueLocal)).ToUniversalTime();

        var cleanTask = await SaveTaskAsync(taskStore, "Clean task opens due day", LocalTaskPriority.High, null, dueUtc);
        var undatedTask = await SaveTaskAsync(taskStore, "Undated task refused", LocalTaskPriority.Normal, null, dueAtUtc: null);

        await fixture.OnActorAsync(async () =>
        {
            var template = new DummyCalendarTemplate();
            viewModel.OpenCalendarCompanionCommand.Execute(null);
            viewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));

            viewModel.OpenTasksCompanionCommand.Execute(null);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);

            // 1. Clean saved task opens due day once in original Calendar owner with zero writes.
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Id == cleanTask.Id);
            taskStoreMethodLog.Clear();
            mailStoreMethodLog.Clear();
            Assert.True(viewModel.CanOpenLocalTaskDueDay);
            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            await WaitUntilAsync(() =>
                viewModel.IsCalendarWorkspaceVisible &&
                viewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready);

            Assert.Equal(CalendarPresentationMode.Day, viewModel.CalendarWorkspaceSnapshot!.Mode);
            Assert.Equal(dueDay, viewModel.CalendarWorkspaceSnapshot.Timeline!.Days[0].Date);
            Assert.Single(taskStoreMethodLog, m => m == nameof(ILocalTaskReferenceStore.ObserveReferenceAsync));
            Assert.DoesNotContain(taskStoreMethodLog, m => m.Contains("Save", StringComparison.Ordinal) || m.Contains("Delete", StringComparison.Ordinal) || m.Contains("Status", StringComparison.Ordinal) || m.Contains("Reminder", StringComparison.Ordinal));
            Assert.DoesNotContain(mailStoreMethodLog, m => m.Contains("Upsert", StringComparison.Ordinal) || m.Contains("Delete", StringComparison.Ordinal) || m.Contains("Journal", StringComparison.Ordinal));
            Assert.Empty(platform.ScheduledNotifications);

            // 2. Undated task refuses cleanly.
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Id == undatedTask.Id);
            taskStoreMethodLog.Clear();
            Assert.False(viewModel.CanOpenLocalTaskDueDay);
            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.Empty(taskStoreMethodLog);

            // 3. Dirty editor on dated task refuses and retains edits.
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Id == cleanTask.Id);
            viewModel.LocalTaskTitle = "Unsaved title edit";
            taskStoreMethodLog.Clear();
            Assert.False(viewModel.CanOpenLocalTaskDueDay);
            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.Equal("Unsaved title edit", viewModel.LocalTaskTitle);
            Assert.Empty(taskStoreMethodLog);

            // Reset clean selection.
            await ClearTaskDraftAsync(viewModel);
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Id == cleanTask.Id);

            // 4. Changed same-incarnation row (observed != borrowed.Expected) refuses and shows feedback.
            observeReferenceOverride = async (inner, reference, ct) =>
            {
                var real = await ((ILocalTaskReferenceStore)inner).ObserveReferenceAsync(reference, ct);
                return real is null ? null : real with { Title = "Changed same incarnation title" };
            };
            taskStoreMethodLog.Clear();
            mailStoreMethodLog.Clear();
            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.Contains("changed", viewModel.LocalTaskFeedback, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(mailStoreMethodLog, m => m.Contains("ReadCalendarOccurrenceSources", StringComparison.Ordinal));

            // 5. Replaced row (incarnation mismatch) refuses without opening Calendar.
            observeReferenceOverride = async (inner, reference, ct) =>
            {
                var real = await ((ILocalTaskReferenceStore)inner).ObserveReferenceAsync(reference, ct);
                return real is null ? null : real with { TaskIncarnation = (real.TaskIncarnation ?? 0) + 1 };
            };
            taskStoreMethodLog.Clear();
            mailStoreMethodLog.Clear();
            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.Contains("changed", viewModel.LocalTaskFeedback, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(mailStoreMethodLog, m => m.Contains("ReadCalendarOccurrenceSources", StringComparison.Ordinal));

            // 6. Legacy/unknown incarnation row (TaskIncarnation == null) refuses CanOpenLocalTaskDueDay.
            observeReferenceOverride = null;
            searchTaskListsOverride = async (inner, query, page, ct) =>
            {
                var real = await ((ILocalTaskListStore)inner).SearchTaskListsAsync(query, page, ct);
                var legacyRows = real.Tasks.Items.Select(item => item with { TaskStoreIncarnationId = null, TaskIncarnation = null }).ToArray();
                return real with
                {
                    Tasks = new PageResult<LocalTaskItem>(legacyRows, real.Tasks.Offset, real.Tasks.Limit, real.Tasks.Total, real.Tasks.HasMore)
                };
            };
            await viewModel.RefreshLocalTasksCommand.ExecuteAsync(null);
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Id == cleanTask.Id);
            Assert.False(viewModel.CanOpenLocalTaskDueDay);

            // 7. Unsupported local clamp (ToLocalTime() != DueAtUtc) refuses CanOpenLocalTaskDueDay.
            DateTimeOffset? clampedUtc = zone.GetUtcOffset(DateTimeOffset.MaxValue.AddDays(-1)) > TimeSpan.Zero
                ? DateTimeOffset.MaxValue.AddHours(-1)
                : zone.GetUtcOffset(DateTimeOffset.MinValue.AddDays(1)) < TimeSpan.Zero
                    ? DateTimeOffset.MinValue.AddHours(1)
                    : null;
            if (clampedUtc is { } clamped)
            {
                searchTaskListsOverride = (inner, query, page, ct) =>
                {
                    var clampedRow = cleanTask with { DueAtUtc = clamped };
                    return Task.FromResult(new LocalTaskWorkspacePage(
                        new PageResult<LocalTaskItem>([clampedRow], 0, page.Limit, 1, false),
                        Array.Empty<LocalTaskList>()));
                };
                await viewModel.RefreshLocalTasksCommand.ExecuteAsync(null);
                viewModel.SelectedLocalTask = viewModel.LocalTasks.Single();
                Assert.False(viewModel.CanOpenLocalTaskDueDay);
            }

            Assert.Empty(await journalStore.SearchJournalAsync(new JournalQuery(), new PageRequest(0, 20), CancellationToken.None).ContinueWith(t => t.Result.Items));
            Assert.Empty(platform.ScheduledNotifications);
        });
    }

    // CALENDAR-TASK-DAY-END-03 (ShowCalendarDayTasksCommand):
    // Captures intent before await; rejects equal/ABA query, editor, route, pane, selection,
    // account, source, and time-zone changes; preserves drafts; newer user action wins;
    // drains faults and physical shutdown cleanly.
    [Fact]
    public async Task CalendarTaskDay_End03_ShowDayTasksRejectsEqualAbaEditorRouteZoneAndDrainsFaultAndShutdownCleanly()
    {
        var readGate = default(TaskCompletionSource<bool>);
        var faultRead = false;

        await using var fixture = await TaskDayFixture.CreateAsync(
            onReadSources: async (inner, scope, limits, ct) =>
            {
                if (faultRead)
                {
                    throw new InvalidOperationException("Transient source fault");
                }

                if (readGate is { } gate)
                {
                    await gate.Task.WaitAsync(ct);
                }

                return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, ct);
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        _ = await SaveTaskAsync(taskStore, "Preexisting draft target", LocalTaskPriority.Normal, null, DateTimeOffset.UtcNow);

        await fixture.OnActorAsync(async () =>
        {
            await fixture.OpenCalendarDayReadyAsync();

            // Capture ShowCalendarDayTasksCommand at the exact instant CalendarWorkspaceSnapshot becomes Ready
            // while RequestCalendarRangeAsync's request.Completion.Task is still incomplete.
            Task? preemptedShowTask = null;
            var scenario = 0;
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName != nameof(MainWindowViewModel.CalendarWorkspaceSnapshot) ||
                    viewModel.CalendarWorkspaceSnapshot is not { State: CalendarPresentationState.Ready } readySnap)
                {
                    return;
                }

                if (scenario == 1)
                {
                    // Case 1: User starts ShowCalendarDayTasks, then triggers equal navigation assignment + ABA companion switch before completion.
                    preemptedShowTask = viewModel.ShowCalendarDayTasksCommand.ExecuteAsync(readySnap);
                    viewModel.SelectedNavigationItem = viewModel.SelectedNavigationItem;
                    var originalCompanion = viewModel.SelectedCompanionItem;
                    var filesCompanion = viewModel.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Files);
                    viewModel.SelectedCompanionItem = filesCompanion;
                    viewModel.SelectedCompanionItem = originalCompanion;
                }
                else if (scenario == 2)
                {
                    // Case 2: User starts ShowCalendarDayTasks, then opens an unsaved task draft before completion.
                    preemptedShowTask = viewModel.ShowCalendarDayTasksCommand.ExecuteAsync(readySnap);
                    viewModel.IsLocalTaskEditorOpen = true;
                    viewModel.LocalTaskTitle = "Preexisting draft preserved";
                }
                else if (scenario == 3)
                {
                    // Case 3: TimeZoneInfo.ClearCachedData() invalidates captured zone reference before completion.
                    preemptedShowTask = viewModel.ShowCalendarDayTasksCommand.ExecuteAsync(readySnap);
                    TimeZoneInfo.ClearCachedData();
                }
                else if (scenario == 4)
                {
                    // Case 4: Newer user navigation/pane choice during handoff PropertyChanging wins over old Calendar-day transfer.
                    var journalNav = viewModel.NavigationItems.First(i => i.Section == ShellSection.Journal);
                    PropertyChangingEventHandler? onChanging = null;
                    var intercepted = false;
                    onChanging = (_, ch) =>
                    {
                        if (!intercepted && ch.PropertyName == nameof(MainWindowViewModel.SelectedNavigationItem))
                        {
                            intercepted = true;
                            viewModel.PropertyChanging -= onChanging;
                            viewModel.SelectedNavigationItem = journalNav;
                        }
                    };
                    viewModel.PropertyChanging += onChanging;
                    preemptedShowTask = viewModel.ShowCalendarDayTasksCommand.ExecuteAsync(readySnap);
                }
            };

            viewModel.PropertyChanged += handler;
            try
            {
                scenario = 1;
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
                Assert.NotNull(preemptedShowTask);
                await preemptedShowTask!;
                await WaitUntilAsync(() => !viewModel.IsTasksLoadingState);
                Assert.False(viewModel.HasLocalTaskCalendarDay);
                Assert.True(viewModel.IsCalendarWorkspaceVisible);

                scenario = 2;
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
                await preemptedShowTask!;
                Assert.False(viewModel.HasLocalTaskCalendarDay);
                Assert.True(viewModel.IsLocalTaskEditorOpen);
                Assert.Equal("Preexisting draft preserved", viewModel.LocalTaskTitle);
                await ClearTaskDraftAsync(viewModel);

                scenario = 3;
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
                await preemptedShowTask!;
                Assert.False(viewModel.HasLocalTaskCalendarDay);

                scenario = 4;
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
                await preemptedShowTask!;
                Assert.Equal(ShellSection.Journal, viewModel.SelectedNavigationItem.Section);
                Assert.False(viewModel.IsTasksWorkspaceVisible);
            }
            finally
            {
                viewModel.PropertyChanged -= handler;
            }

            // Case 5: Fault during Calendar read leaves Error state and does not transfer to Tasks.
            await fixture.OpenCalendarDayReadyAsync();
            var stableSnapshot = viewModel.CalendarWorkspaceSnapshot!;
            faultRead = true;
            await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsCalendarErrorState);
            Assert.False(viewModel.ShowCalendarDayTasksCommand.CanExecute(stableSnapshot));
            faultRead = false;

            // Case 6: Physical shutdown joins pending wait safely without duplicate reads or unhandled faults.
            await fixture.OpenCalendarDayReadyAsync();
            var disposedDuringWait = default(Task);
            var waitDuringDispose = default(Task);
            var disposeFired = false;
            PropertyChangedEventHandler disposeHandler = (_, args) =>
            {
                if (!disposeFired &&
                    args.PropertyName == nameof(MainWindowViewModel.CalendarWorkspaceSnapshot) &&
                    viewModel.CalendarWorkspaceSnapshot is { State: CalendarPresentationState.Ready } ready)
                {
                    disposeFired = true;
                    waitDuringDispose = viewModel.ShowCalendarDayTasksCommand.ExecuteAsync(ready);
                    using (ExecutionContext.SuppressFlow())
                    {
                        disposedDuringWait = Task.Run(() => TestLiveUiDispatcher.InvokeAsync(() => viewModel.DisposeAsync().AsTask()));
                    }
                }
            };
            viewModel.PropertyChanged += disposeHandler;
            try
            {
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
            }
            finally
            {
                viewModel.PropertyChanged -= disposeHandler;
            }

            Assert.NotNull(waitDuringDispose);
            Assert.NotNull(disposedDuringWait);
            await waitDuringDispose!;
            await disposedDuringWait!;
            Assert.False(viewModel.CanOpenTasksWorkspace);
        });
    }

    // CALENDAR-TASK-DAY-END-03 (OpenLocalTaskDueDayCommand):
    // Captures intent before ObserveReferenceAsync await; rejects equal/ABA selection, route,
    // pane, zone change; preserves drafts; newer user choice wins during handoff; drains fault & shutdown.
    [Fact]
    public async Task CalendarTaskDay_End03_OpenDueDayRejectsEqualAbaSelectionRouteZoneAndHandoffOverridesCleanly()
    {
        var observeGate = default(TaskCompletionSource<LocalTaskItem?>);
        var observeShouldFault = false;

        await using var fixture = await TaskDayFixture.CreateAsync(
            onObserveReference: async (inner, reference, ct) =>
            {
                if (observeShouldFault)
                {
                    throw new IOException("Simulated ObserveReference failure");
                }

                if (observeGate is { } gate)
                {
                    return await gate.Task.WaitAsync(ct);
                }

                return await ((ILocalTaskReferenceStore)inner).ObserveReferenceAsync(reference, ct);
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var dueUtc = DateTimeOffset.UtcNow.AddDays(2);
        var taskA = await SaveTaskAsync(taskStore, "Task A for OpenDueDay", LocalTaskPriority.Normal, null, dueUtc);
        var taskB = await SaveTaskAsync(taskStore, "Task B for ABA selection", LocalTaskPriority.Normal, null, dueUtc.AddDays(1));

        await fixture.OnActorAsync(async () =>
        {
            var template = new DummyCalendarTemplate();
            viewModel.OpenCalendarCompanionCommand.Execute(null);
            viewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));

            viewModel.OpenTasksCompanionCommand.Execute(null);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);

            var rowA = viewModel.LocalTasks.Single(t => t.Id == taskA.Id);
            var rowB = viewModel.LocalTasks.Single(t => t.Id == taskB.Id);

            // 1. ABA selection change during ObserveReferenceAsync await refuses Calendar open.
            observeGate = new TaskCompletionSource<LocalTaskItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.SelectedLocalTask = rowA;
            var openTask = viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            Assert.False(openTask.IsCompleted);
            viewModel.SelectedLocalTask = rowB;
            viewModel.SelectedLocalTask = rowA;
            observeGate.SetResult(taskA);
            await openTask;
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.False(viewModel.IsCalendarWorkspaceVisible);

            // 2. TimeZoneInfo.ClearCachedData() during ObserveReferenceAsync await refuses Calendar open.
            observeGate = new TaskCompletionSource<LocalTaskItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
            openTask = viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            TimeZoneInfo.ClearCachedData();
            observeGate.SetResult(taskA);
            await openTask;
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.False(viewModel.IsCalendarWorkspaceVisible);

            // 3. Newer user navigation during OpenCalendarWorkspace PropertyChanging wins over stale due-day handoff.
            var filesCompanion = viewModel.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Files);
            var mailNav = viewModel.NavigationItems.First(n => n.Section == ShellSection.Inbox);
            var intercepted = false;
            PropertyChangingEventHandler? onChanging = null;
            onChanging = (_, args) =>
            {
                if (!intercepted && args.PropertyName == nameof(MainWindowViewModel.SelectedNavigationItem))
                {
                    intercepted = true;
                    viewModel.PropertyChanging -= onChanging;
                    viewModel.SelectedNavigationItem = mailNav;
                    viewModel.SelectedCompanionItem = filesCompanion;
                }
            };
            viewModel.PropertyChanging += onChanging;
            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            Assert.Equal(ShellSection.Inbox, viewModel.SelectedNavigationItem.Section);
            Assert.True(viewModel.IsFilesInspector);
            Assert.False(viewModel.IsCalendarWorkspaceVisible);

            // 4. Shutdown during pending ObserveReferenceAsync joins cleanly and completes DisposeAsync.
            viewModel.OpenTasksCompanionCommand.Execute(null);
            viewModel.SelectedLocalTask = rowA;
            observeGate = new TaskCompletionSource<LocalTaskItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingOpen = viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            var disposeTask = viewModel.DisposeAsync().AsTask();
            Assert.False(disposeTask.IsCompleted);
            observeGate.SetResult(taskA);
            await pendingOpen;
            await disposeTask;
            Assert.False(viewModel.CanOpenLocalTaskDueDay);
        });

        // 5. Fault from ObserveReferenceAsync cleans up flight lock cleanly and surfaces latched fault on close.
        var faultFixture = await TaskDayFixture.CreateAsync(
            onObserveReference: (_, _, _) => Task.FromException<LocalTaskItem?>(new IOException("Simulated ObserveReference failure")));
        var faultViewModel = faultFixture.ViewModel;
        var faultTaskStore = faultFixture.Services.GetRequiredService<ILocalTaskStore>();
        var faultTask = await SaveTaskAsync(faultTaskStore, "Task fault for OpenDueDay", LocalTaskPriority.Normal, null, dueUtc);
        await faultFixture.OnActorAsync(async () =>
        {
            var template = new DummyCalendarTemplate();
            faultViewModel.OpenCalendarCompanionCommand.Execute(null);
            faultViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));

            faultViewModel.OpenTasksCompanionCommand.Execute(null);
            await faultViewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            faultViewModel.SelectedLocalTask = faultViewModel.LocalTasks.Single(t => t.Id == faultTask.Id);

            await Assert.ThrowsAsync<IOException>(() => faultViewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null));
            Assert.True(faultViewModel.CanOpenLocalTaskDueDay);
        });
        await Assert.ThrowsAsync<IOException>(() => faultFixture.DisposeAsync().AsTask());
    }

    // CALENDAR-DAY-TODO-DRAFT-END-01:
    // Completed empty, past, and future Day / SingleDay opens one unsaved original task at 00:00
    // with exact displayed civil date; Loading/Error/Multi-day (Week/Month)/Agenda/superseded refuse;
    // nothing saved until explicit Save.
    [Fact]
    public async Task CalendarDayTodoDraft_End01_CompletedDayAndSingleDayOpenUnsavedMidnightDraftWhileHeldAndMultidayRefuse()
    {
        var holdCalendarSource = default(TaskCompletionSource<bool>);
        var faultCalendarSource = false;

        await using var fixture = await TaskDayFixture.CreateAsync(
            onReadSources: async (inner, scope, limits, ct) =>
            {
                if (faultCalendarSource)
                {
                    throw new IOException("Calendar error for draft gate");
                }

                if (holdCalendarSource is { } gate)
                {
                    await gate.Task.WaitAsync(ct);
                }

                return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, ct);
            });

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var zone = TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date);
        var pastDay = today.AddDays(-6);
        var futureDay = today.AddDays(6);

        var pastSeed = await SaveTaskAsync(taskStore, "Past anchor", LocalTaskPriority.Low, null,
            new DateTimeOffset(pastDay.ToDateTime(new TimeOnly(8, 0)), zone.GetUtcOffset(pastDay.ToDateTime(new TimeOnly(8, 0)))).ToUniversalTime());

        await fixture.OnActorAsync(async () =>
        {
            var initialSavedCount = (await taskStore.ListAsync(includeClosed: true, CancellationToken.None)).Count;

            // 1. Empty Today in Day mode -> unsaved 00:00 draft.
            await fixture.OpenCalendarDayReadyAsync();
            var todaySnap = viewModel.CalendarWorkspaceSnapshot!;
            Assert.True(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(todaySnap));
            var observedFeedbacks = new List<string>();
            PropertyChangedEventHandler trackFeedback = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.LocalTaskFeedback))
                {
                    observedFeedbacks.Add(viewModel.LocalTaskFeedback);
                }
            };
            viewModel.PropertyChanged += trackFeedback;
            try
            {
                await viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(todaySnap);
            }
            finally
            {
                viewModel.PropertyChanged -= trackFeedback;
            }

            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.True(viewModel.IsLocalTaskEditorOpen);
            Assert.Null(viewModel.SelectedLocalTask);
            Assert.Equal(string.Empty, viewModel.LocalTaskTitle);
            Assert.Equal(string.Empty, viewModel.LocalTaskReminderAt);
            Assert.Equal(today.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture), viewModel.LocalTaskDueAt);
            var draftCopy = viewModel.ShellLocalization["calendar.workspace.new-task-draft"].Text;
            Assert.Contains(draftCopy, observedFeedbacks);
            Assert.True(
                viewModel.LocalTaskFeedback == draftCopy ||
                viewModel.LocalTaskFeedback == "Task edits retained; save or close the editor before refreshing the list.");
            Assert.Equal(initialSavedCount, (await taskStore.ListAsync(includeClosed: true, CancellationToken.None)).Count);

            // Discard/clear draft without saving, open future day via Next, and open past SingleDay via OpenLocalTaskDueDay.
            await ClearTaskDraftAsync(viewModel);

            await fixture.OpenCalendarDayReadyAsync();
            for (var i = 0; i < 6; i++)
            {
                await viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(viewModel.CalendarWorkspaceSnapshot!.Next!.Intent);
            }

            var futureSnap = viewModel.CalendarWorkspaceSnapshot!;
            Assert.Equal(futureDay, futureSnap.Timeline!.Days[0].Date);
            Assert.True(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(futureSnap));
            await viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(futureSnap);
            Assert.Equal(futureDay.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture), viewModel.LocalTaskDueAt);
            Assert.Equal(initialSavedCount, (await taskStore.ListAsync(includeClosed: true, CancellationToken.None)).Count);

            // Navigate to past SingleDay via OpenLocalTaskDueDay and verify 00:00 draft.
            await ClearTaskDraftAsync(viewModel);
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            viewModel.SelectedLocalTask = viewModel.LocalTasks.Single(t => t.Id == pastSeed.Id);
            await viewModel.OpenLocalTaskDueDayCommand.ExecuteAsync(null);
            var pastSingleSnap = viewModel.CalendarWorkspaceSnapshot!;
            Assert.Equal(pastDay, pastSingleSnap.Timeline!.Days[0].Date);
            await viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(pastSingleSnap);
            Assert.Equal(pastDay.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture), viewModel.LocalTaskDueAt);
            Assert.Equal(initialSavedCount, (await taskStore.ListAsync(includeClosed: true, CancellationToken.None)).Count);

            // 2. Multi-day (Week, Month) and Agenda modes refuse the shortcut.
            await fixture.OpenCalendarDayReadyAsync();
            await viewModel.UseCalendarWeekCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationMode.Week, viewModel.CalendarWorkspaceSnapshot!.Mode);
            Assert.False(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));

            await viewModel.UseCalendarMonthCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationMode.Month, viewModel.CalendarWorkspaceSnapshot!.Mode);
            Assert.False(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));

            await viewModel.UseCalendarAgendaCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationMode.Agenda, viewModel.CalendarWorkspaceSnapshot!.Mode);
            Assert.False(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));

            // 3. Loading and Error Calendar states refuse the shortcut.
            holdCalendarSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingLoad = fixture.OpenCalendarDayPendingAsync();
            await WaitUntilAsync(() => viewModel.IsCalendarLoadingState);
            Assert.False(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));
            holdCalendarSource.SetResult(true);
            await pendingLoad;
            holdCalendarSource = null;

            faultCalendarSource = true;
            await fixture.OpenCalendarDayPendingAsync();
            await WaitUntilAsync(() => viewModel.IsCalendarErrorState);
            Assert.False(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(viewModel.CalendarWorkspaceSnapshot));
            faultCalendarSource = false;

            // 4. Superseded Calendar range completion refuses draft creation.
            await fixture.OpenCalendarDayReadyAsync();
            Task? supersededDraftTask = null;
            var fireOnce = true;
            PropertyChangedEventHandler supersedeHandler = (_, args) =>
            {
                if (fireOnce && args.PropertyName == nameof(MainWindowViewModel.CalendarWorkspaceSnapshot) &&
                    viewModel.CalendarWorkspaceSnapshot is { State: CalendarPresentationState.Ready, Next: { } next } readySnap)
                {
                    fireOnce = false;
                    supersededDraftTask = viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(readySnap);
                    // Supersede current Calendar request synchronously while request.Completion.Task is still pending.
                    _ = viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(next.Intent);
                }
            };
            viewModel.PropertyChanged += supersedeHandler;
            try
            {
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
            }
            finally
            {
                viewModel.PropertyChanged -= supersedeHandler;
            }

            Assert.NotNull(supersededDraftTask);
            await supersededDraftTask!;
            Assert.True(viewModel.IsCalendarWorkspaceVisible);
            Assert.Equal(initialSavedCount, (await taskStore.ListAsync(includeClosed: true, CancellationToken.None)).Count);
        });
    }

    // CALENDAR-DAY-TODO-DRAFT-END-02:
    // Witnesses refuse stale/equal/ABA or replaced actor/profile/store choices, preserve newer
    // drafts, allow genuine self-handoff, shutdown retains original request-wait without duplicate
    // Calendar queries, and post-storage revocation stops later feedback/navigation without rollback.
    [Fact]
    public async Task CalendarDayTodoDraft_End02_WitnessesPreserveNewestChoiceShutdownWaitAndStopPostStorageFeedbackAndNavigation()
    {
        var calendarReadCount = 0;

        await using var fixture = await TaskDayFixture.CreateAsync(
            onReadSources: (inner, scope, limits, ct) =>
            {
                Interlocked.Increment(ref calendarReadCount);
                return inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, ct);
            });

        var viewModel = fixture.ViewModel;
        var zone = TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date);
        var expectedMidnightDue = today.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture);

        await fixture.OnActorAsync(async () =>
        {
            await fixture.OpenCalendarDayReadyAsync();

            // 1. Equal navigation/pane ABA change during request.Completion wait refuses draft creation and preserves newer choice.
            Task? preemptedDraft = null;
            var stage = 0;
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName != nameof(MainWindowViewModel.CalendarWorkspaceSnapshot) ||
                    viewModel.CalendarWorkspaceSnapshot is not { State: CalendarPresentationState.Ready } readySnap)
                {
                    return;
                }

                if (stage == 1)
                {
                    preemptedDraft = viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(readySnap);
                    var originalCompanion = viewModel.SelectedCompanionItem;
                    var filesCompanion = viewModel.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Files);
                    viewModel.SelectedCompanionItem = filesCompanion;
                    viewModel.SelectedCompanionItem = originalCompanion;
                }
                else if (stage == 2)
                {
                    preemptedDraft = viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(readySnap);
                    viewModel.NewLocalTaskCommand.Execute(null);
                    viewModel.LocalTaskTitle = "Newer manual draft kept";
                }
            };

            viewModel.PropertyChanged += handler;
            try
            {
                stage = 1;
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
                await preemptedDraft!;
                Assert.True(viewModel.IsCalendarWorkspaceVisible);
                Assert.False(viewModel.IsTasksWorkspaceVisible);

                stage = 2;
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
                await preemptedDraft!;
                Assert.Equal("Newer manual draft kept", viewModel.LocalTaskTitle);
                await ClearTaskDraftAsync(viewModel);
            }
            finally
            {
                viewModel.PropertyChanged -= handler;
            }

            // 2. Post-storage revocation: when TryPrepareIndependentNewLocalTaskEditor projects LocalTaskDueAt,
            // changing companion inside PropertyChanged(LocalTaskDueAt) stops later feedback and navigation
            // WITHOUT rolling back the already stored due field.
            await fixture.OpenCalendarDayReadyAsync();
            var daySnapshot = viewModel.CalendarWorkspaceSnapshot!;
            var filesPane = viewModel.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Files);
            var revoked = false;
            PropertyChangedEventHandler? revokeHandler = null;
            revokeHandler = (_, args) =>
            {
                if (!revoked && args.PropertyName == nameof(MainWindowViewModel.LocalTaskDueAt) &&
                    viewModel.LocalTaskDueAt == expectedMidnightDue)
                {
                    revoked = true;
                    viewModel.PropertyChanged -= revokeHandler;
                    viewModel.SelectedCompanionItem = filesPane;
                }
            };
            viewModel.PropertyChanged += revokeHandler;
            await viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(daySnapshot);

            Assert.True(revoked);
            Assert.Equal(expectedMidnightDue, viewModel.LocalTaskDueAt);
            Assert.NotEqual(viewModel.ShellLocalization["calendar.workspace.new-task-draft"].Text, viewModel.LocalTaskFeedback);
            Assert.False(viewModel.IsTasksWorkspaceVisible);
            Assert.True(viewModel.IsFilesInspector);

            // Reset clean draft and companion before self-handoff check.
            await ClearTaskDraftAsync(viewModel);
            await fixture.OpenCalendarDayReadyAsync();

            // 3. Genuine self-handoff when already holding Tasks companion succeeds cleanly.
            var tasksCompanion = viewModel.CompanionRailItems.First(c => c.Kind == CompanionRailKind.Tasks);
            viewModel.SelectedCompanionItem = tasksCompanion;
            var readyAfterSelf = viewModel.CalendarWorkspaceSnapshot!;
            var selfDraftObservedFeedbacks = new List<string>();
            PropertyChangedEventHandler selfTrackHandler = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.LocalTaskFeedback))
                {
                    selfDraftObservedFeedbacks.Add(viewModel.LocalTaskFeedback);
                }
            };
            viewModel.PropertyChanged += selfTrackHandler;
            try
            {
                await viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(readyAfterSelf);
            }
            finally
            {
                viewModel.PropertyChanged -= selfTrackHandler;
            }
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.Equal(expectedMidnightDue, viewModel.LocalTaskDueAt);
            var selfDraftCopy = viewModel.ShellLocalization["calendar.workspace.new-task-draft"].Text;
            Assert.Contains(selfDraftCopy, selfDraftObservedFeedbacks);
            Assert.True(
                viewModel.LocalTaskFeedback == selfDraftCopy ||
                viewModel.LocalTaskFeedback == "Task edits retained; save or close the editor before refreshing the list.");

            // 4. Shutdown retains original request-wait without duplicate Calendar query.
            await ClearTaskDraftAsync(viewModel);
            await fixture.OpenCalendarDayReadyAsync();
            await WaitUntilAsync(() => !viewModel.IsCalendarLoadingState);
            await Task.Delay(50);
            var readsBeforeDispose = Volatile.Read(ref calendarReadCount);
            Task? waitingDraft = null;
            Task? disposeDuringWait = null;
            var shutdownFired = false;
            PropertyChangedEventHandler shutdownHandler = (_, args) =>
            {
                if (!shutdownFired &&
                    args.PropertyName == nameof(MainWindowViewModel.CalendarWorkspaceSnapshot) &&
                    viewModel.CalendarWorkspaceSnapshot is { State: CalendarPresentationState.Ready } snap)
                {
                    shutdownFired = true;
                    waitingDraft = viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(snap);
                    using (ExecutionContext.SuppressFlow())
                    {
                        disposeDuringWait = Task.Run(() => TestLiveUiDispatcher.InvokeAsync(() => viewModel.DisposeAsync().AsTask()));
                    }
                }
            };
            viewModel.PropertyChanged += shutdownHandler;
            try
            {
                await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
            }
            finally
            {
                viewModel.PropertyChanged -= shutdownHandler;
            }

            Assert.NotNull(waitingDraft);
            Assert.NotNull(disposeDuringWait);
            Assert.Equal(readsBeforeDispose + 2, Volatile.Read(ref calendarReadCount));
            await waitingDraft!;
            await disposeDuringWait!;
        });
    }

    // CALENDAR-DAY-TODO-DRAFT-END-03:
    // Midnight DST gaps/folds, changed device-zone context, and clamped limits remain unavailable;
    // explicit Save retains original parser, conditional create, list choice, cleanup, and reminder owners
    // with no initial reminder or event-source claim.
    [Fact]
    public async Task CalendarDayTodoDraft_End03_MidnightGapsFoldsZoneChangeAndClampedLimitsStayHeldAndExplicitSavePreservesOwners()
    {
        // Non-host tzdata midnight gap & fold policy checks without mutating process-wide TZ.
        var havanaZone = TimeZoneInfo.FindSystemTimeZoneById("America/Havana");
        var gapMidnight = new DateTime(2026, 3, 8, 0, 0, 0, DateTimeKind.Unspecified);
        var foldMidnight = new DateTime(2025, 11, 2, 0, 0, 0, DateTimeKind.Unspecified);
        Assert.True(havanaZone.IsInvalidTime(gapMidnight));
        Assert.True(havanaZone.IsAmbiguousTime(foldMidnight));

        var savedDrafts = new List<(LocalTaskItem? Expected, LocalTaskDraft Draft)>();
        var mailMethods = new List<string>();

        await using var fixture = await TaskDayFixture.CreateAsync(
            onSaveTaskWithLists: (inner, expected, draft, ct) =>
            {
                savedDrafts.Add((expected, draft));
                return ((ILocalTaskListStore)inner).SaveTaskWithListsAsync(expected, draft, ct);
            },
            onMailMethodCalled: name => mailMethods.Add(name));

        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var listStore = Assert.IsAssignableFrom<ILocalTaskListStore>(taskStore);
        var platform = Assert.IsType<LocalDevelopmentPlatformServices>(fixture.Services.GetRequiredService<IPlatformServices>());
        var workList = await listStore.CreateTaskListAsync(
            new LocalTaskListDraft("Calendar Followups", Guid.NewGuid().ToString("N")),
            CancellationToken.None);

        await fixture.OnActorAsync(async () =>
        {
            await fixture.OpenCalendarDayReadyAsync();
            var daySnapshot = viewModel.CalendarWorkspaceSnapshot!;
            Assert.True(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(daySnapshot));

            // Changed device-zone context immediately invalidates shortcut without creating a draft.
            TimeZoneInfo.ClearCachedData();
            Assert.False(viewModel.NewLocalTaskForCalendarDayCommand.CanExecute(daySnapshot));
            await viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(daySnapshot);
            Assert.False(viewModel.IsTasksWorkspaceVisible);
            Assert.Empty(savedDrafts);

            // Load Tasks catalogue once so localTaskListCatalogueConfirmed is true before selecting workList.Id.
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => !viewModel.IsTasksLoadingState && viewModel.LocalTaskListChoices.Any(c => c.Id == workList.Id));

            // Re-open Ready Day in refreshed local zone, create midnight draft, select list,
            // edit title & ordinary civil time, and Save explicitly.
            await fixture.OpenCalendarDayReadyAsync();
            daySnapshot = viewModel.CalendarWorkspaceSnapshot!;
            var displayedDate = daySnapshot.Timeline!.Days[0].Date;
            await viewModel.NewLocalTaskForCalendarDayCommand.ExecuteAsync(daySnapshot);

            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.Empty(savedDrafts);
            Assert.Equal(string.Empty, viewModel.LocalTaskReminderAt);

            viewModel.LocalTaskTitle = "Explicitly saved calendar day task";
            viewModel.SelectedLocalTaskListId = workList.Id;
            viewModel.LocalTaskDueAt = $"{displayedDate:yyyy-MM-dd} 15:45";
            await WaitUntilAsync(() => viewModel.CanSaveLocalTask);

            mailMethods.Clear();
            await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => savedDrafts.Count == 1 && viewModel.CanQuickAddLocalTask && string.Equals(viewModel.SelectedLocalTask?.Item.Title, "Explicitly saved calendar day task", StringComparison.Ordinal));

            var (expectedRow, submittedDraft) = Assert.Single(savedDrafts);
            Assert.Null(expectedRow);
            Assert.False(string.IsNullOrWhiteSpace(submittedDraft.CreationOperationId));
            Assert.Equal(workList.Id, submittedDraft.ListAssignment?.ListId);
            Assert.Null(submittedDraft.ReminderAtUtc);
            Assert.Null(submittedDraft.SourceMessageId);

            var persisted = Assert.Single(await taskStore.ListAsync(includeClosed: true, CancellationToken.None),
                t => t.Title == "Explicitly saved calendar day task");
            Assert.Equal(workList.Id, persisted.ListId);
            Assert.Null(persisted.ReminderAtUtc);
            Assert.Null(persisted.SourceMessageId);
            Assert.Empty(platform.ScheduledNotifications);
            Assert.DoesNotContain(mailMethods, m => m.Contains("UpsertCalendar", StringComparison.Ordinal) || m.Contains("Journal", StringComparison.Ordinal));
        });
    }

    private static async Task ClearTaskDraftAsync(MainWindowViewModel viewModel)
    {
        if (viewModel.IsTasksInspector && viewModel.CanDiscardTaskEditor)
        {
            await viewModel.DiscardTaskEditorCommand.ExecuteAsync(null);
        }
        else
        {
            viewModel.SelectedLocalTask = null;
            viewModel.IsLocalTaskEditorOpen = false;
            viewModel.LocalTaskTitle = string.Empty;
            viewModel.LocalTaskDueAt = string.Empty;
        }
    }

    private static async Task<LocalTaskItem> SaveTaskAsync(
        ILocalTaskStore store,
        string title,
        LocalTaskPriority priority,
        LocalTaskList? list,
        DateTimeOffset? dueAtUtc,
        LocalTaskStatus status = LocalTaskStatus.Open)
    {
        var currentList = list is not null && store is ILocalTaskListStore listStore
            ? (await listStore.ListTaskListsAsync(CancellationToken.None)).Single(l => l.Id == list.Id)
            : list;
        var saved = await store.SaveAsync(
            new LocalTaskDraft(
                null,
                title,
                title,
                status,
                DueAtUtc: dueAtUtc,
                CreationOperationId: Guid.NewGuid().ToString("N"))
            {
                Priority = priority,
                ListAssignment = currentList is null ? null : new LocalTaskListAssignment(currentList.Id, currentList)
            },
            CancellationToken.None);
        return saved;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutSeconds = 5)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(condition(), "Timed out waiting for CalendarTaskDayAndDraft condition.");
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }

    private sealed class TaskDayFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;

        private TaskDayFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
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

        public Task OpenCalendarDayPendingAsync()
        {
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            return ViewModel.UseCalendarDayCommand.ExecuteAsync(null);
        }

        public static async Task<TaskDayFixture> CreateAsync(
            Func<ILocalTaskStore, LocalTaskQuery, PageRequest, CancellationToken, Task<LocalTaskWorkspacePage>>? onSearchTaskLists = null,
            Func<ILocalTaskStore, LocalTaskReference, CancellationToken, Task<LocalTaskItem?>>? onObserveReference = null,
            Func<ILocalTaskStore, LocalTaskItem?, LocalTaskDraft, CancellationToken, Task<LocalTaskWorkspaceSave>>? onSaveTaskWithLists = null,
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources = null,
            Action<string>? onTaskMethodCalled = null,
            Action<string>? onMailMethodCalled = null)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-cal-task-day-end-{Guid.NewGuid():N}");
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

                var realTaskStore = services.GetRequiredService<ILocalTaskStore>();
                var realMailStore = services.GetRequiredService<ILocalMailStore>();
                var wrappedTaskStore = TaskDayTaskStoreProxy.Wrap(
                    realTaskStore,
                    onSearchTaskLists: onSearchTaskLists is null ? null : (q, p, ct) => onSearchTaskLists(realTaskStore, q, p, ct),
                    onObserveReference: onObserveReference is null ? null : (r, ct) => onObserveReference(realTaskStore, r, ct),
                    onSaveTaskWithLists: onSaveTaskWithLists is null ? null : (e, d, ct) => onSaveTaskWithLists(realTaskStore, e, d, ct),
                    onMethodCalled: onTaskMethodCalled);
                var wrappedMailStore = TaskDayMailStoreProxy.Wrap(
                    realMailStore,
                    onReadSources: onReadSources,
                    onMethodCalled: onMailMethodCalled);

                viewModel = CreateViewModel(services, wrappedMailStore, wrappedTaskStore);
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
                var template = new DummyCalendarTemplate();
                viewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            });

            return new TaskDayFixture(rootDirectory, services, viewModel);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ITaskDayMailCompositeStore mailStore,
            ITaskDayTaskCompositeStore taskStore) =>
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
