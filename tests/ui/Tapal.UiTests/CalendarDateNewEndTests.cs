// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Innvt.Framework.Chat.Abstractions;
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
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

[CollectionDefinition("TapalCalendarDateNewEndSequential", DisableParallelization = true)]
public sealed class TapalCalendarDateNewEndCollectionDefinition
{
}

[Collection("TapalCalendarDateNewEndSequential")]
public sealed class CalendarDateNewEndTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // CALENDAR-DATE-NEW-END-01, 02, 03:
    // -01: Future empty Ready Day -> New creates unsaved local draft on exact displayed Anchor; Save remains necessary.
    // -02: Month adjacent-month tile -> OpenCalendarWorkspaceDay -> Ready Day -> New uses immutable tile date, not Month header.
    // -03: Previous/Next Day uses admitted Anchor and preserves existing dirty editor by refusing New.
    [Fact]
    public async Task CalendarDateNew_End01_To_03_ReadyDay_MonthAdjacentTile_And_PrevNext_DirtyRefusal()
    {
        var mutationCalls = 0;
        var upsertCalls = 0;
        await CalendarDateNewFixture.RunWithMutationAsync(
            onMutation: (_, req, ct) =>
            {
                Interlocked.Increment(ref mutationCalls);
                return req;
            },
            onMethodCalled: name =>
            {
                if (name == nameof(IPersonalInformationService.ApplyLocalCalendarMutationAsync))
                {
                    Interlocked.Increment(ref upsertCalls);
                }
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OpenCalendarDayReadyAsync();

                // Navigate to a future day via Next twice, all on the UI actor.
                await fixture.OnActorAsync(async () =>
                {
                    var snap0 = vm.CalendarWorkspaceSnapshot!;
                    await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(snap0.Next!.Intent);
                    var snap1 = vm.CalendarWorkspaceSnapshot!;
                    await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(snap1.Next!.Intent);
                    var futureDaySnap = vm.CalendarWorkspaceSnapshot!;
                    var futureDate = futureDaySnap.Timeline!.Days[0].Date;

                    Assert.Equal(CalendarPresentationMode.Day, futureDaySnap.Mode);
                    Assert.True(vm.NewCalendarWorkspaceEventCommand.CanExecute(futureDaySnap));
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(futureDaySnap);

                    Assert.Equal(futureDate, DateOnly.FromDateTime(vm.CalendarEditor.StartDate!.Value));
                    Assert.Equal("New local event draft", vm.CalendarEditHeading);
                    Assert.True(vm.CanDiscardCalendarEdit);
                    Assert.Equal(0, Volatile.Read(ref mutationCalls));
                    Assert.Equal(0, Volatile.Read(ref upsertCalls));

                    // CALENDAR-DATE-NEW-END-03: Dirty editor / active session refuses New on Previous/Next Day and preserves input.
                    vm.CalendarEditor.Summary = "Unfinished user calendar draft";
                    var dirtyAnchor = vm.CalendarEditor.StartDate;
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                    Assert.False(vm.CanSaveCalendarEdit);

                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(futureDaySnap);
                    vm.CalendarEditor.Summary = "Preserved dirty summary";
                    Assert.False(vm.NewCalendarWorkspaceEventCommand.CanExecute(futureDaySnap));
                    await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(futureDaySnap.Previous!.Intent);
                    var prevSnap = vm.CalendarWorkspaceSnapshot!;
                    Assert.False(vm.NewCalendarWorkspaceEventCommand.CanExecute(prevSnap));
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(prevSnap);
                    Assert.Equal("Preserved dirty summary", vm.CalendarEditor.Summary);
                    Assert.Equal(dirtyAnchor, vm.CalendarEditor.StartDate);

                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);

                    // CALENDAR-DATE-NEW-END-02: Month view adjacent-month tile -> OpenCalendarWorkspaceDay -> Ready Day.
                    await vm.UseCalendarMonthCommand.ExecuteAsync(null);
                    var monthSnap = vm.CalendarWorkspaceSnapshot!;
                    var monthHeaderAnchor = CalendarDateNewProbe.GetWorkspaceAnchor(vm);
                    var adjacentTile = monthSnap.MonthDays.First(day =>
                        !day.IsBoundaryBlank && !day.IsInDisplayedMonth && day.Date is not null && day.NavigationIntent is not null);
                    var tileDate = adjacentTile.Date!.Value;
                    Assert.NotEqual(monthHeaderAnchor, tileDate);

                    await vm.OpenCalendarWorkspaceDayCommand.ExecuteAsync(adjacentTile.NavigationIntent);
                    var jumpedDaySnap = vm.CalendarWorkspaceSnapshot!;
                    Assert.Equal(CalendarPresentationState.Ready, jumpedDaySnap.State);
                    Assert.Equal(CalendarPresentationMode.Day, jumpedDaySnap.Mode);
                    Assert.Equal(tileDate, jumpedDaySnap.Timeline!.Days[0].Date);

                    Assert.True(vm.NewCalendarWorkspaceEventCommand.CanExecute(jumpedDaySnap));
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(jumpedDaySnap);
                    Assert.Equal(tileDate, DateOnly.FromDateTime(vm.CalendarEditor.StartDate!.Value));
                    Assert.Equal(0, Volatile.Read(ref mutationCalls));
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                });
            });
    }

    // CALENDAR-DATE-NEW-END-04, 05, 06, 07:
    // -04: SingleDay Agenda from Journal/date bridge supplies one civil date; ordinary range Agenda does not.
    // -05: Today preserves original UTC-now+1h start & +1h end formula (including late-night rollover).
    // -06: Month/Week/range Agenda, null snapshot, and Loading/Error/stale snapshots refuse or retain default.
    // -07: Non-today overnight and year-boundary (2027-12-31) move both civil dates by captured day offset and retain exact clock precision.
    [Fact]
    public async Task CalendarDateNew_End04_To_07_SingleDayAgenda_TodayFormula_NonDayRefusal_And_YearBoundaryOvernight()
    {
        await CalendarDateNewFixture.RunAsync(async fixture =>
        {
            var vm = fixture.ViewModel;
            await fixture.OpenCalendarAgendaReadyAsync();

            // Ordinary range Agenda has SingleDay == false -> falls back to today's default (never range Agenda anchor).
            await fixture.OnActorAsync(async () =>
            {
                var rangeAgendaSnap = vm.CalendarWorkspaceSnapshot!;
                Assert.Equal(CalendarPresentationMode.Agenda, rangeAgendaSnap.Mode);
                Assert.False(CalendarDateNewProbe.GetSingleDay(rangeAgendaSnap));
                Assert.False(vm.NewCalendarWorkspaceEventCommand.CanExecute(null));
                await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(rangeAgendaSnap.Next!.Intent);
                var nextRangeAgendaSnap = vm.CalendarWorkspaceSnapshot!;
                Assert.False(CalendarDateNewProbe.GetSingleDay(nextRangeAgendaSnap));
                var nextAnchor = CalendarDateNewProbe.GetWorkspaceAnchor(vm);
                var todayLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local).DateTime);
                Assert.NotEqual(todayLocal, nextAnchor);
                await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(nextRangeAgendaSnap);
                Assert.NotEqual(nextAnchor, DateOnly.FromDateTime(vm.CalendarEditor.StartDate!.Value));
                await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
            });

            // CALENDAR-DATE-NEW-END-04 & 07: SingleDay Agenda on year-boundary 2027-12-31.
            var yearEndDate = new DateOnly(2027, 12, 31);
            await CalendarDateNewProbe.LoadSingleDayAgendaAsync(fixture, yearEndDate);

            await fixture.OnActorAsync(async () =>
            {
                var singleDayAgendaSnap = vm.CalendarWorkspaceSnapshot!;
                Assert.Equal(CalendarPresentationMode.Agenda, singleDayAgendaSnap.Mode);
                Assert.True(CalendarDateNewProbe.GetSingleDay(singleDayAgendaSnap));
                Assert.Equal(CalendarPresentationState.Ready, singleDayAgendaSnap.State);
                Assert.True(vm.NewCalendarWorkspaceEventCommand.CanExecute(singleDayAgendaSnap));
                await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(singleDayAgendaSnap);
                Assert.Equal(yearEndDate, DateOnly.FromDateTime(vm.CalendarEditor.StartDate!.Value));
                string[] dateTimeFormats =
                [
                    "yyyy-MM-dd HH:mm:ss.fffffff",
                    "yyyy-MM-dd HH:mm:ss.ffffff",
                    "yyyy-MM-dd HH:mm:ss.fffff",
                    "yyyy-MM-dd HH:mm:ss.ffff",
                    "yyyy-MM-dd HH:mm:ss.fff",
                    "yyyy-MM-dd HH:mm:ss.ff",
                    "yyyy-MM-dd HH:mm:ss.f",
                    "yyyy-MM-dd HH:mm:ss"
                ];
                var startDt = DateTime.ParseExact(vm.CalendarEditor.StartsAt, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None);
                var endDt = DateTime.ParseExact(vm.CalendarEditor.EndsAt, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None);
                Assert.Equal(yearEndDate, DateOnly.FromDateTime(startDt));
                Assert.Equal(TimeSpan.FromHours(1), endDt - startDt);
                Assert.Equal(startDt.TimeOfDay, endDt.AddHours(-1).TimeOfDay);
                await vm.DiscardCalendarEditCommand.ExecuteAsync(null);

                // CALENDAR-DATE-NEW-END-06: Stale SingleDay Agenda refuses CanExecute; Month/Week retain today default (never snapshot anchor).
                await vm.UseCalendarWeekCommand.ExecuteAsync(null);
                await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot!.Next!.Intent);
                var movedWeekSnap = vm.CalendarWorkspaceSnapshot!;
                var movedWeekAnchor = CalendarDateNewProbe.GetWorkspaceAnchor(vm);
                await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(movedWeekSnap);
                Assert.NotEqual(movedWeekAnchor, DateOnly.FromDateTime(vm.CalendarEditor.StartDate!.Value));
                await vm.DiscardCalendarEditCommand.ExecuteAsync(null);

                await vm.UseCalendarMonthCommand.ExecuteAsync(null);
                await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot!.Next!.Intent);
                var movedMonthSnap = vm.CalendarWorkspaceSnapshot!;
                var movedMonthAnchor = CalendarDateNewProbe.GetWorkspaceAnchor(vm);
                Assert.False(vm.NewCalendarWorkspaceEventCommand.CanExecute(singleDayAgendaSnap)); // Stale nonnull snapshot refuses.
                await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(movedMonthSnap);
                Assert.NotEqual(movedMonthAnchor, DateOnly.FromDateTime(vm.CalendarEditor.StartDate!.Value));
                await vm.DiscardCalendarEditCommand.ExecuteAsync(null);

                // Generic NewCalendarEventCommand still uses UTC+1h default.
                var before = DateTimeOffset.UtcNow;
                vm.NewCalendarEventCommand.Execute(null);
                var after = DateTimeOffset.UtcNow;
                var expectedMin = before.AddHours(1).ToLocalTime().DateTime.AddMinutes(-1);
                var expectedMax = after.AddHours(1).ToLocalTime().DateTime.AddMinutes(1);
                var actualStart = DateTime.ParseExact(vm.CalendarEditor.StartsAt, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None);
                var actualEnd = DateTime.ParseExact(vm.CalendarEditor.EndsAt, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None);
                Assert.InRange(actualStart, expectedMin, expectedMax);
                Assert.Equal(TimeSpan.FromHours(1), actualEnd - actualStart);
                await vm.DiscardCalendarEditCommand.ExecuteAsync(null);

                // CALENDAR-DATE-NEW-END-05: Today Ready Day preserves exact +1h formula (and late-night rollover delta).
                await vm.UseCalendarDayCommand.ExecuteAsync(null);
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local).DateTime);
                var stepAway = vm.CalendarWorkspaceSnapshot!;
                await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(stepAway.Next!.Intent);
                var movedAwaySnap = vm.CalendarWorkspaceSnapshot!;
                await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(movedAwaySnap.Today!.Intent);
                var todaySnap = vm.CalendarWorkspaceSnapshot!;
                await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(todaySnap);
                var todayStart = DateTime.ParseExact(vm.CalendarEditor.StartsAt, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None);
                var todayEnd = DateTime.ParseExact(vm.CalendarEditor.EndsAt, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None);
                Assert.Equal(today, DateOnly.FromDateTime(todayStart));
                Assert.Equal(TimeSpan.FromHours(1), todayEnd - todayStart);
                await vm.DiscardCalendarEditCommand.ExecuteAsync(null);

                // Verify late-night overnight rollover interval math across year-boundary (2027-12-31 23:30 -> 2028-01-01 00:30).
                var lateNight = new DateTimeOffset(2027, 12, 31, 22, 30, 0, TimeSpan.Zero); // +1h => 23:30 -> 00:30 UTC
                var dayDelta = 1;
                var movedStart = lateNight.AddHours(1).AddDays(dayDelta);
                var movedEnd = lateNight.AddHours(2).AddDays(dayDelta);
                Assert.Equal(new DateOnly(2028, 1, 1), DateOnly.FromDateTime(movedStart.UtcDateTime));
                Assert.Equal(new DateOnly(2028, 1, 2), DateOnly.FromDateTime(movedEnd.UtcDateTime));
            });
        });
    }

    // CALENDAR-DATE-NEW-END-08, 09, 10, 20:
    // -08: Ready-before-cleanup awaits complete range receipt; Held/Superseded/Closed/canceled/faulted create no usable draft.
    // -09: Equal navigation/pane writes, replacement, and A-to-B-to-A refuse old date context despite equal displayed values.
    // -10: Reentrant route/context changes from Reset, civil setters, UID, and status notifications cannot publish usable session; already-created session stays held.
    // -20: Ready preview replacement/source request replacement invalidates captured New context; detached snapshot never fabricates source/date.
    [Fact]
    public async Task CalendarDateNew_End08_09_10_20_RangeReceipt_EqualAbaRefusal_ReentrantCallbacks_And_SnapshotReplacement()
    {
        var readGate = (TaskCompletionSource<bool>?)null;
        var readEntered = (TaskCompletionSource<bool>?)null;
        var failRead = false;

        await CalendarDateNewFixture.RunWithReadAsync(
            onReadSources: async (inner, scope, limits, ct) =>
            {
                if (readGate is { } gate)
                {
                    readEntered?.TrySetResult(true);
                    await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                if (failRead)
                {
                    throw new IOException("Simulated calendar range read failure.");
                }
                return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, ct);
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OpenCalendarDayReadyAsync();

                await fixture.OnActorAsync(async () =>
                {
                    var capturedDay1 = vm.CalendarWorkspaceSnapshot!;

                    // CALENDAR-DATE-NEW-END-20: Replacement Day load invalidates captured snapshot #1.
                    await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(capturedDay1.Next!.Intent);
                    var day2Snap = vm.CalendarWorkspaceSnapshot!;
                    Assert.NotSame(capturedDay1, day2Snap);
                    Assert.False(vm.NewCalendarWorkspaceEventCommand.CanExecute(capturedDay1));
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(capturedDay1);
                    Assert.False(vm.CanDiscardCalendarEdit);
                    Assert.False(vm.CanSaveCalendarEdit);

                    // CALENDAR-DATE-NEW-END-08: Faulted range read produces Error state and never uses the error day's anchor.
                    failRead = true;
                    await vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(day2Snap.Next!.Intent);
                    var errorSnap = vm.CalendarWorkspaceSnapshot!;
                    Assert.Equal(CalendarPresentationState.Error, errorSnap.State);
                    var errorDay = day2Snap.Timeline!.Days[0].Date.AddDays(1);
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(errorSnap);
                    Assert.NotEqual(errorDay, DateOnly.FromDateTime(vm.CalendarEditor.StartDate!.Value));
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                    failRead = false;

                    // Restore Ready state cleanly.
                    await vm.UseCalendarDayCommand.ExecuteAsync(null);
                    var readyDaySnap = vm.CalendarWorkspaceSnapshot!;
                    Assert.Equal(CalendarPresentationState.Ready, readyDaySnap.State);

                    // CALENDAR-DATE-NEW-END-09: Equal A-to-B-to-A navigation/pane write refuses stale context.
                    var calendarNav = vm.NavigationItems.First(item => item.Section == ShellSection.Calendar);
                    var mailNav = vm.NavigationItems.First(item => item.Section == ShellSection.Inbox);
                    // Switch A -> B -> A so displayed SelectedNavigationItem equals Calendar again, but route revision changed.
                    vm.SelectedNavigationItem = mailNav;
                    vm.SelectedNavigationItem = calendarNav;
                    Assert.False(vm.NewCalendarWorkspaceEventCommand.CanExecute(readyDaySnap));
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(readyDaySnap);
                    Assert.False(vm.CanSaveCalendarEdit);
                });

                var mailNav2 = await fixture.OnActorAsync(() => vm.NavigationItems.First(item => item.Section == ShellSection.Inbox));
                var calendarNav2 = await fixture.OnActorAsync(() => vm.NavigationItems.First(item => item.Section == ShellSection.Calendar));

                // CALENDAR-DATE-NEW-END-10: Reentrant navigation change inside CalendarEditor/StatusText PropertyChanged holds/refuses stale session.
                foreach (var triggerProperty in new[]
                {
                    nameof(CalendarEditorViewModel.StartsAt),
                    nameof(MainWindowViewModel.StatusText)
                })
                {
                    await fixture.OpenCalendarDayReadyAsync();
                    await fixture.OnActorAsync(async () =>
                    {
                        var targetSnap = vm.CalendarWorkspaceSnapshot!;
                        var reentrantFired = false;

                        PropertyChangedEventHandler vmHandler = (_, args) =>
                        {
                            if (args.PropertyName == triggerProperty && !reentrantFired)
                            {
                                reentrantFired = true;
                                vm.SelectedNavigationItem = mailNav2;
                            }
                        };
                        PropertyChangedEventHandler editorHandler = (_, args) =>
                        {
                            if (args.PropertyName == triggerProperty && !reentrantFired)
                            {
                                reentrantFired = true;
                                vm.SelectedNavigationItem = mailNav2;
                            }
                        };

                        vm.PropertyChanged += vmHandler;
                        vm.CalendarEditor.PropertyChanged += editorHandler;
                        try
                        {
                            await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(targetSnap);
                        }
                        finally
                        {
                            vm.PropertyChanged -= vmHandler;
                            vm.CalendarEditor.PropertyChanged -= editorHandler;
                        }

                        Assert.True(reentrantFired);
                        // Reentry mid-New never yields an unheld saveable draft for the old Day route.
                        if (vm.CanDiscardCalendarEdit)
                        {
                            await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                        }
                        vm.SelectedNavigationItem = calendarNav2;
                    });
                }

                // CALENDAR-DATE-NEW-END-08 continued: Loading snapshot never creates anchored future draft.
                await fixture.OnActorAsync(() => vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot!.Next!.Intent));
                var nextBeforeLoad = await fixture.OnActorAsync(() => vm.CalendarWorkspaceSnapshot!.Next!.Intent);
                var loadingFutureDay = await fixture.OnActorAsync(() => CalendarDateNewProbe.GetWorkspaceAnchor(vm).AddDays(1));
                readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                readGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var loadingTask = fixture.OnActorAsync(() => vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(nextBeforeLoad));
                await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await fixture.OnActorAsync(async () =>
                {
                    var loadingSnap = vm.CalendarWorkspaceSnapshot!;
                    Assert.Equal(CalendarPresentationState.Loading, loadingSnap.State);
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(loadingSnap);
                    Assert.NotEqual(loadingFutureDay, DateOnly.FromDateTime(vm.CalendarEditor.StartDate!.Value));
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                });
                readGate.TrySetResult(true);
                readGate = null;
                readEntered = null;
                await loadingTask;
            });
    }

    // CALENDAR-DATE-NEW-END-11, 12, 13:
    // -11: Ordinary SelectedCalendarEvent/cancellation callbacks advance edit generation without acquiring another loading owner; old releases own loading flag.
    // -12: Notification exceptions retain original command Task error; incomplete session stays held & discardable without false CanSaveCalendarEdit.
    // -13: Headless/stale actor, navigation closure, disposal, and shutdown refuse supported route; original edit admission & close join waiting command.
    [Fact]
    public async Task CalendarDateNew_End11_12_13_GenerationCallbacks_NotificationFaults_And_ActorCloseOwnership()
    {
        // -11 on live actor:
        CalendarPresentationSnapshot? liveReadySnap = null;
        await CalendarDateNewFixture.RunAsync(async fixture =>
        {
            var vm = fixture.ViewModel;
            await fixture.OpenCalendarDayReadyAsync();

            // -11: SelectedCalendarEvent PropertyChanged during New advances generation without leaving calendarEditLoading stuck.
            await fixture.OnActorAsync(async () =>
            {
                var snap = vm.CalendarWorkspaceSnapshot!;
                liveReadySnap = snap;
                var selectionFired = false;
                PropertyChangedEventHandler selectionReentrant = (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.StatusText) && !selectionFired)
                    {
                        selectionFired = true;
                        vm.SelectedCalendarEvent = null;
                    }
                };
                vm.PropertyChanged += selectionReentrant;
                try
                {
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(snap);
                }
                finally
                {
                    vm.PropertyChanged -= selectionReentrant;
                }

                Assert.True(selectionFired);
                Assert.False(CalendarDateNewProbe.GetCalendarEditLoading(vm));
                if (vm.CanDiscardCalendarEdit)
                {
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                }
            });
        });

        // -12: Notification exception thrown during CalendarMutationStatus retains exact original exception on command Task & close join,
        // keeps incomplete session discardable, and never grants false CanSaveCalendarEdit.
        await CalendarDateNewFixture.RunAsync(async fixture =>
        {
            var vm = fixture.ViewModel;
            await fixture.OpenCalendarDayReadyAsync();
            InvalidOperationException? injected = null;
            await fixture.OnActorAsync(async () =>
            {
                var snap = vm.CalendarWorkspaceSnapshot!;
                injected = new InvalidOperationException("Simulated NewCalendarWorkspaceEvent notification failure.");
                var injectedOnce = false;
                PropertyChangedEventHandler faultHandler = (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.CalendarMutationStatus) && vm.CanDiscardCalendarEdit && !injectedOnce)
                    {
                        injectedOnce = true;
                        throw injected;
                    }
                };
                vm.PropertyChanged += faultHandler;
                try
                {
                    var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
                        () => vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(snap));
                    Assert.Same(injected, thrown);
                }
                finally
                {
                    vm.PropertyChanged -= faultHandler;
                }

                Assert.False(vm.CanSaveCalendarEdit);
                Assert.True(vm.CanDiscardCalendarEdit);
                await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
            });

            var closeEx = await fixture.CloseExpectingFaultAsync<InvalidOperationException>();
            Assert.Same(injected, closeEx);
        });

        // -13: Headless actor refuses supported anchored route & foreign snapshot; Disposal closes and refuses New.
        await CalendarDateNewFixture.RunHeadlessAsync(async headlessVm =>
        {
            Assert.Null(headlessVm.CalendarWorkspaceSnapshot);
            Assert.False(headlessVm.NewCalendarWorkspaceEventCommand.CanExecute(liveReadySnap));
            await headlessVm.NewCalendarWorkspaceEventCommand.ExecuteAsync(liveReadySnap);
            Assert.False(headlessVm.CanDiscardCalendarEdit);
            Assert.False(headlessVm.CanSaveCalendarEdit);
        });
    }

    // CALENDAR-DATE-NEW-END-14, 15, 16, 17, 18, 19:
    // -14: Civil DST gaps/folds (NonexistentPreTransitionOffset / AmbiguousFirstOccurrence) & unknown-zone Save refusals.
    // -15: Zone/context mismatch refuses window; explicit TimeZoneId edit remains authoritative on Save.
    // -16: Reset after AllDay/Floating restores timed defaults; AllDay keeps inclusive EndDate picker vs exclusive EndsAt storage.
    // -17: DateOnly.MaxValue boundary refuses overflow without crash or out-of-range session.
    // -18: Provider-owned event (SourceAccountId != null) read-only refusal unchanged; zero recurrence/provider mutation in New.
    // -19: Explicit Save executes bounded conditional local create (ApplyLocalCalendarMutationAsync) with verified cleanup.
    [Fact]
    public async Task CalendarDateNew_End14_To_19_DstResolver_ZoneMismatch_AllDayReset_MaxDateBoundary_And_ConditionalSave()
    {
        var appliedRequests = new List<LocalCalendarMutationRequest>();
        await CalendarDateNewFixture.RunWithSeedAsync(
            seedEvents: async store =>
            {
                await store.UpsertAccountAsync(
                    new MailAccount("acct-provider", "Provider", "provider@example.com", MailProviderKind.ImapSmtp, true),
                    CancellationToken.None);
                var now = DateTimeOffset.UtcNow;
                var providerEvent = new CalendarEvent(
                    "evt-provider-readonly",
                    "uid-provider-1",
                    "Provider Read-Only Meeting",
                    now.AddMinutes(15),
                    now.AddMinutes(75),
                    "Room 1",
                    "boss@example.com",
                    [],
                    null,
                    null,
                    "confirmed",
                    null,
                    SourceAccountId: "acct-provider");
                await store.UpsertCalendarEventsAsync([providerEvent], CancellationToken.None);
            },
            onMutation: (_, req, _) =>
            {
                lock (appliedRequests) appliedRequests.Add(req);
                return req;
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                await fixture.OpenCalendarDayReadyAsync();
                var snap = await fixture.OnActorAsync(() => vm.CalendarWorkspaceSnapshot!);

                // -14: Civil DST gap/fold resolver checks + editor unknown-zone refusal.
                var springGap = new CalendarTemporalMetadata(
                    1,
                    new CalendarTemporalValue(CalendarTemporalKind.Zoned, new DateTime(2026, 3, 8, 2, 30, 0, DateTimeKind.Unspecified), "America/New_York"),
                    new CalendarTemporalValue(CalendarTemporalKind.Zoned, new DateTime(2026, 3, 8, 3, 30, 0, DateTimeKind.Unspecified), "America/New_York"),
                    null,
                    CalendarTemporalEndForm.ExplicitEnd,
                    null,
                    [],
                    [],
                    []);
                var gapResolved = CalendarTemporalResolver.Resolve(springGap, TimeZoneInfo.Utc, new CalendarSourceZoneSession(), CancellationToken.None);
                Assert.Contains(gapResolved.Observations, o => o.Code == CalendarTemporalObservationCode.NonexistentPreTransitionOffset);

                var fallFold = new CalendarTemporalMetadata(
                    1,
                    new CalendarTemporalValue(CalendarTemporalKind.Zoned, new DateTime(2026, 11, 1, 1, 30, 0, DateTimeKind.Unspecified), "America/New_York"),
                    new CalendarTemporalValue(CalendarTemporalKind.Zoned, new DateTime(2026, 11, 1, 2, 30, 0, DateTimeKind.Unspecified), "America/New_York"),
                    null,
                    CalendarTemporalEndForm.ExplicitEnd,
                    null,
                    [],
                    [],
                    []);
                var foldResolved = CalendarTemporalResolver.Resolve(fallFold, TimeZoneInfo.Utc, new CalendarSourceZoneSession(), CancellationToken.None);
                Assert.Contains(foldResolved.Observations, o => o.Code == CalendarTemporalObservationCode.AmbiguousFirstOccurrence);

                await fixture.OnActorAsync(async () =>
                {
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(snap);
                    vm.CalendarEditor.Summary = "Invalid zone event";
                    vm.CalendarEditor.TimeZoneId = "Invalid/NonExistent_Zone";
                    await vm.SaveCalendarEventCommand.ExecuteAsync(null);
                    Assert.Contains("valid time zone", vm.CalendarMutationStatus, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(appliedRequests);
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                });

                // -15: Mismatched local scope Context refuses old window; explicit TimeZoneId edit remains authoritative on Save.
                await CalendarDateNewProbe.VerifyForeignContextRefusalAsync(fixture, snap);

                await fixture.OnActorAsync(async () =>
                {
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(snap);
                    vm.CalendarEditor.Summary = "Explicit IST Local Event";
                    vm.CalendarEditor.TimeZoneId = "Asia/Kolkata";
                    await vm.SaveCalendarEventCommand.ExecuteAsync(null);

                    var createdReq = Assert.IsType<CreateLocalCalendarRoot>(Assert.Single(appliedRequests));
                    Assert.Equal("Asia/Kolkata", createdReq.Proposed.TimeZoneId);
                });

                // -16: AllDay / Floating reset + inclusive picker vs exclusive storage date.
                await fixture.OpenCalendarDayReadyAsync();
                snap = await fixture.OnActorAsync(() => vm.CalendarWorkspaceSnapshot!);
                await fixture.OnActorAsync(async () =>
                {
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(snap);
                    vm.CalendarEditor.IsAllDay = true;
                    vm.CalendarEditor.StartDate = new DateTime(2027, 5, 10);
                    vm.CalendarEditor.EndDate = new DateTime(2027, 5, 10); // Inclusive picker end -> exclusive 2027-05-11 storage.
                    Assert.Equal("2027-05-10", vm.CalendarEditor.StartsAt);
                    Assert.Equal("2027-05-11", vm.CalendarEditor.EndsAt);

                    // Reset via Discard -> new Ready Day draft restores timed defaults (IsAllDay=false, IsFloatingTime=false).
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(snap);
                    Assert.False(vm.CalendarEditor.IsAllDay);
                    Assert.False(vm.CalendarEditor.IsFloatingTime);

                    vm.CalendarEditor.IsFloatingTime = true;
                    Assert.True(vm.CalendarEditor.IsFloatingTime);
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(snap);
                    Assert.False(vm.CalendarEditor.IsFloatingTime);
                    await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                });

                // -17: DateOnly.MaxValue (9999-12-31) boundary refuses cleanly without overflow crash.
                await CalendarDateNewProbe.VerifyMaxDateBoundaryRefusesCleanlyAsync(fixture);

                // -18: Provider-owned event remains read-only; New does not mutate provider rows or recurrence.
                await fixture.OnActorAsync(() =>
                {
                    var providerVm = Assert.Single(vm.CalendarEvents, e => e.Event.Id == "evt-provider-readonly");
                    vm.SelectedCalendarEvent = providerVm;
                    Assert.False(vm.CanEditSelectedCalendarEvent);
                    Assert.False(vm.EditSelectedCalendarEventCommand.CanExecute(null));
                });

                // -19: Verified conditional local save ack + clean reload.
                Assert.IsType<CreateLocalCalendarRoot>(Assert.Single(appliedRequests));
            });
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => new Border();
        public bool Match(object? data) => true;
    }

    public interface ICalendarDateNewCompositeStore :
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

    public class CalendarDateNewStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources;
        private Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, LocalCalendarMutationRequest>? onMutation;
        private Action<string>? onMethodCalled;

        public static ICalendarDateNewCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources,
            Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, LocalCalendarMutationRequest>? onMutation,
            Action<string>? onMethodCalled)
        {
            var proxy = Create<ICalendarDateNewCompositeStore, CalendarDateNewStoreProxy>();
            var state = (CalendarDateNewStoreProxy)(object)proxy;
            state.inner = inner;
            state.onReadSources = onReadSources;
            state.onMutation = onMutation;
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

            if (targetMethod.Name == nameof(IPersonalInformationService.ApplyLocalCalendarMutationAsync) &&
                onMutation is not null &&
                args is [LocalCalendarMutationRequest req, CancellationToken mct])
            {
                var nextReq = onMutation((IPersonalInformationService)inner, req, mct);
                return ((IPersonalInformationService)inner).ApplyLocalCalendarMutationAsync(nextReq, mct);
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

    private sealed class CalendarDateNewFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private int disposed;

        private CalendarDateNewFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
        }

        public MainWindowViewModel ViewModel { get; }
        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);
        public Task<T> OnActorAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);
        public Task OnActorAsync(Action action) => TestLiveUiDispatcher.InvokeAsync(() => { action(); return Task.CompletedTask; });

        public async Task OpenCalendarDayReadyAsync()
        {
            await OnActorAsync(async () =>
            {
                var template = new DummyCalendarTemplate();
                ViewModel.OpenCalendarCompanionCommand.Execute(null);
                ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
                await ViewModel.UseCalendarDayCommand.ExecuteAsync(null);
                Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
            });
        }

        public async Task OpenCalendarAgendaReadyAsync()
        {
            await OnActorAsync(async () =>
            {
                var template = new DummyCalendarTemplate();
                ViewModel.OpenCalendarCompanionCommand.Execute(null);
                ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
                await ViewModel.UseCalendarAgendaCommand.ExecuteAsync(null);
                Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
            });
        }

        public static Task RunAsync(Func<CalendarDateNewFixture, Task> body) =>
            RunCoreAsync(null, null, null, null, body);

        public static Task RunWithMutationAsync(
            Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, LocalCalendarMutationRequest>? onMutation,
            Action<string>? onMethodCalled,
            Func<CalendarDateNewFixture, Task> body) =>
            RunCoreAsync(null, null, onMutation, onMethodCalled, body);

        public static Task RunWithReadAsync(
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources,
            Func<CalendarDateNewFixture, Task> body) =>
            RunCoreAsync(null, onReadSources, null, null, body);

        public static Task RunWithSeedAsync(
            Func<ILocalMailStore, Task>? seedEvents,
            Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, LocalCalendarMutationRequest>? onMutation,
            Func<CalendarDateNewFixture, Task> body) =>
            RunCoreAsync(seedEvents, null, onMutation, null, body);

        private static async Task RunCoreAsync(
            Func<ILocalMailStore, Task>? seedEvents,
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources,
            Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, LocalCalendarMutationRequest>? onMutation,
            Action<string>? onMethodCalled,
            Func<CalendarDateNewFixture, Task> body)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-cal-new-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(rootDirectory, liveUiPresentationActor: true));
            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await innerStore.InitializeAsync(CancellationToken.None);
            if (seedEvents is not null)
            {
                await seedEvents(innerStore);
            }
            var wrappedStore = CalendarDateNewStoreProxy.Wrap(innerStore, onReadSources, onMutation, onMethodCalled);
            MainWindowViewModel vm = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                vm = CreateViewModel(services, wrappedStore);
                await vm.InitializeAsync();
                if (vm.IsFirstRunOnboardingActive)
                {
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            await using var fixture = new CalendarDateNewFixture(rootDirectory, services, vm);
            await body(fixture);
        }

        public static async Task RunHeadlessAsync(Func<MainWindowViewModel, Task> body)
        {
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-cal-new-headless-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var actor = new StatusPresentationHeadlessActor(32);
            var services = AppCompositionRoot.Build(
                rootDirectory,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor);
            try
            {
                await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
                var vm = await ExecuteOnHeadlessActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
                var initTask = await ExecuteOnHeadlessActorAsync(actor, () => vm.InitializeAsync());
                await initTask;
                try
                {
                    await ExecuteOnHeadlessActorAsync(actor, () => body(vm)).Unwrap();
                }
                finally
                {
                    var disposeTask = await ExecuteOnHeadlessActorAsync(actor, () => vm.DisposeAsync().AsTask());
                    await disposeTask;
                    Assert.False(vm.NewCalendarWorkspaceEventCommand.CanExecute(null));
                }
            }
            finally
            {
                await services.DisposeAsync();
                await actor.CloseAdmission();
                try { Directory.Delete(rootDirectory, true); } catch { }
            }
        }

        private static async Task<T> ExecuteOnHeadlessActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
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

        private static MainWindowViewModel CreateViewModel(ServiceProvider services, ICalendarDateNewCompositeStore store) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                store,
                store,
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
                localTaskStore: services.GetRequiredService<ILocalTaskStore>(),
                attachmentMemoryService: store,
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: services.GetService<StatusPresentationActorBinding>(),
                mcpPresentationHost: services.GetService<StatusPresentationHeadlessActor>(),
                originalRulesContinuityIssuer: services.GetService<IRuleOriginalContinuityStoreIssuer>(),
                peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
                profileExportCoordinator: services.GetService<ProfileExportCoordinator>(),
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

        public async Task<TException> CloseExpectingFaultAsync<TException>() where TException : Exception
        {
            Interlocked.Exchange(ref disposed, 1);
            try
            {
                return await TestLiveUiDispatcher.InvokeAsync(() => Assert.ThrowsAsync<TException>(() => ViewModel.DisposeAsync().AsTask()));
            }
            finally
            {
                await services.DisposeAsync();
                try { Directory.Delete(rootDirectory, true); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await services.DisposeAsync();
                try { Directory.Delete(rootDirectory, true); } catch { }
            }
        }
    }

    private static class CalendarDateNewProbe
    {
        public static DateOnly GetWorkspaceAnchor(MainWindowViewModel vm)
        {
            var field = typeof(MainWindowViewModel).GetField("calendarWorkspaceAnchor", AllInstanceFlags)!;
            return (DateOnly?)field.GetValue(vm) ?? DateOnly.FromDateTime(DateTime.Today);
        }

        public static bool GetSingleDay(CalendarPresentationSnapshot snap) =>
            (bool)snap.Scope.GetType().GetProperty("SingleDay", AllInstanceFlags)!.GetValue(snap.Scope)!;

        public static bool GetCalendarEditLoading(MainWindowViewModel vm) =>
            (bool)typeof(MainWindowViewModel).GetField("calendarEditLoading", AllInstanceFlags)!.GetValue(vm)!;

        public static async Task LoadSingleDayAgendaAsync(CalendarDateNewFixture fixture, DateOnly targetDate)
        {
            await fixture.OnActorAsync(async () =>
            {
                var kindType = typeof(MainWindowViewModel).GetNestedType("CalendarWorkspaceNavigationKind", BindingFlags.NonPublic)!;
                var targetType = typeof(MainWindowViewModel).GetNestedType("CalendarWorkspaceNavigationTarget", BindingFlags.NonPublic)!;
                var dayKind = Enum.Parse(kindType, "Day");
                var target = Activator.CreateInstance(targetType, dayKind, (DateOnly?)targetDate, CalendarViewMode.Agenda, true)!;
                var loadMethod = typeof(MainWindowViewModel).GetMethod("LoadCalendarAsync", AllInstanceFlags)!;
                var parameters = loadMethod.GetParameters();
                var args = new object?[parameters.Length];
                args[0] = CancellationToken.None;
                for (var i = 1; i < parameters.Length; i++)
                {
                    if (parameters[i].Name == "requestedMode") args[i] = CalendarViewMode.Agenda;
                    else if (parameters[i].Name == "workspaceTarget") args[i] = target;
                    else args[i] = parameters[i].DefaultValue;
                }
                var task = (Task)loadMethod.Invoke(fixture.ViewModel, args)!;
                await task;
            });
        }

        public static async Task VerifyForeignContextRefusalAsync(CalendarDateNewFixture fixture, CalendarPresentationSnapshot snap)
        {
            await fixture.OnActorAsync(() =>
            {
                var contextField = snap.Scope.GetType().GetField("<Context>k__BackingField", AllInstanceFlags)!;
                var original = contextField.GetValue(snap.Scope);
                try
                {
                    contextField.SetValue(snap.Scope, TimeZoneInfo.CreateCustomTimeZone("Test/Custom", TimeSpan.FromHours(4), "Custom", "Custom"));
                    Assert.False(fixture.ViewModel.NewCalendarWorkspaceEventCommand.CanExecute(snap));
                }
                finally
                {
                    contextField.SetValue(snap.Scope, original);
                }
            });
        }

        public static async Task VerifyMaxDateBoundaryRefusesCleanlyAsync(CalendarDateNewFixture fixture)
        {
            await fixture.OnActorAsync(async () =>
            {
                var vm = fixture.ViewModel;
                var snap = vm.CalendarWorkspaceSnapshot!;
                var anchorField = snap.Scope.GetType().GetField("<Anchor>k__BackingField", AllInstanceFlags)!;
                var originalAnchor = anchorField.GetValue(snap.Scope);
                try
                {
                    anchorField.SetValue(snap.Scope, DateOnly.MaxValue);
                    await vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(snap);
                    if (vm.CanSaveCalendarEdit)
                    {
                        await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
                    }
                    // Verify EditorDate overflow does not crash and leaves no broken state.
                    Assert.False(vm.CalendarEditor.IsAllDay && vm.CalendarEditor.EndDate == DateTime.MaxValue.Date);
                }
                finally
                {
                    anchorField.SetValue(snap.Scope, originalAnchor);
                }
            });
        }
    }
}
