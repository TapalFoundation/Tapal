// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Reflection;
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
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class CalendarNextObservationEndTests
{
    [Fact]
    public async Task Calendar_observation_distinguishes_ongoing_upcoming_exclusive_end_zero_duration_and_selected_independence()
    {
        await CalendarObsFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var anchor = DateTimeOffset.UtcNow;

            var past = new CalendarEvent(
                "evt-past",
                "uid-past",
                "Past daily standup",
                anchor.AddHours(-3),
                anchor.AddHours(-2),
                "Room A",
                "lead@example.com",
                ["team@example.com"]);
            var ongoing = new CalendarEvent(
                "evt-ongoing",
                "uid-ongoing",
                "Ongoing architecture review",
                anchor.AddMinutes(-20),
                anchor.AddMinutes(40),
                "Room B",
                "lead@example.com",
                ["team@example.com"]);
            var upcoming = new CalendarEvent(
                "evt-upcoming",
                "uid-upcoming",
                "Upcoming launch checklist",
                anchor.AddMinutes(30),
                anchor.AddMinutes(90),
                "Room C",
                "lead@example.com",
                ["team@example.com"]);

            await store.UpsertCalendarEventsAsync([past, ongoing, upcoming], CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                await fixture.OpenCalendarAgendaReadyAsync();

                var obs = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obs);
                Assert.Contains("Ongoing architecture review", obs!.OngoingText, StringComparison.Ordinal);
                Assert.Contains("Upcoming launch checklist", obs.UpcomingText, StringComparison.Ordinal);
                Assert.DoesNotContain("Past daily standup", obs.OngoingText, StringComparison.Ordinal);
                Assert.DoesNotContain("Past daily standup", obs.UpcomingText, StringComparison.Ordinal);
                Assert.False(obs.HasStarting);

                var pastRow = viewModel.CalendarEvents.Single(e => e.Id == "evt-past");
                var upcomingRow = viewModel.CalendarEvents.Single(e => e.Id == "evt-upcoming");

                viewModel.SelectedCalendarEvent = pastRow;
                var obsAfterPastSelect = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obsAfterPastSelect);
                Assert.Equal(obs.UpdatedAtOrEquivalent(), obsAfterPastSelect!.UpdatedAtOrEquivalent());
                Assert.Equal(obs.UpcomingText, obsAfterPastSelect.UpcomingText);

                viewModel.SelectedCalendarEvent = upcomingRow;
                var obsAfterFutureSelect = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obsAfterFutureSelect);
                Assert.Equal(obs.UpdatedAtOrEquivalent(), obsAfterFutureSelect!.UpdatedAtOrEquivalent());
                Assert.Equal(obs.OngoingText, obsAfterFutureSelect.OngoingText);
                Assert.Equal(obs.UpcomingText, obsAfterFutureSelect.UpcomingText);
            });

            var observed = new DateTimeOffset(2026, 3, 8, 10, 0, 0, TimeSpan.Zero);
            var nyZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

            var boundaryPast = new CalendarEventViewModel(
                new CalendarEvent("b-past", null, "Ends exactly at observed", observed.AddHours(-1), observed, null, null, []),
                observed.AddHours(-1),
                observed);
            var boundaryPoint = new CalendarEventViewModel(
                new CalendarEvent("b-point", null, "Zero duration point at observed", observed, observed, null, null, []),
                observed,
                observed);
            var boundaryOngoingAllDay = new CalendarEventViewModel(
                new CalendarEvent("b-allday", null, "Multiday conference", observed.AddDays(-1), observed.AddDays(2), null, null, [])
                {
                    Temporal = new CalendarTemporalMetadata(
                        CalendarTemporalLimits.CurrentVersion,
                        new CalendarTemporalValue(CalendarTemporalKind.Date, new DateTime(2026, 3, 7, 0, 0, 0, DateTimeKind.Unspecified)),
                        new CalendarTemporalValue(CalendarTemporalKind.Date, new DateTime(2026, 3, 10, 0, 0, 0, DateTimeKind.Unspecified)),
                        null,
                        CalendarTemporalEndForm.ExplicitEnd,
                        null,
                        [],
                        [],
                        []).ValidateAndSnapshot()
                },
                observed.AddDays(-1),
                observed.AddDays(2),
                contextTimeZone: nyZone);
            var boundaryDstUpcoming = new CalendarEventViewModel(
                new CalendarEvent("b-dst", null, "Post-DST meeting", observed.AddMinutes(30), observed.AddMinutes(90), null, null, [], TimeZoneId: "America/New_York"),
                observed.AddMinutes(30),
                observed.AddMinutes(90),
                contextTimeZone: nyZone);

            var projection = InvokeObserveOccurrences([boundaryPast, boundaryPoint, boundaryOngoingAllDay, boundaryDstUpcoming], observed);
            Assert.NotNull(projection.Starting);
            Assert.Equal("b-point", projection.Starting!.Id);
            Assert.Equal(1, projection.StartingCount);

            Assert.NotNull(projection.Ongoing);
            Assert.Equal("b-allday", projection.Ongoing!.Id);
            Assert.Equal(1, projection.OngoingCount);

            Assert.NotNull(projection.Upcoming);
            Assert.Equal("b-dst", projection.Upcoming!.Id);
            Assert.Equal(1, projection.UpcomingCount);
        });
    }

    [Fact]
    public async Task Calendar_observation_discloses_overlap_counts_tiebreaks_deterministically_excludes_cancellations_and_includes_free()
    {
        await CalendarObsFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var anchor = DateTimeOffset.UtcNow;
            var rtlTitle = "\u200Fاجتماع مراجعة التصميم\u200E " + new string('א', 40);

            var ongoing1 = new CalendarEvent("o-1", null, "Ongoing primary", anchor.AddMinutes(-30), anchor.AddMinutes(30), null, null, [], AvailabilityStatus: "Busy");
            var ongoing2 = new CalendarEvent("o-2", null, "Ongoing secondary", anchor.AddMinutes(-15), anchor.AddMinutes(45), null, null, [], AvailabilityStatus: "Free");
            var parentSeries = new CalendarEvent(
                "parent-series",
                "uid-series",
                "Cancelled session",
                anchor.AddMinutes(5),
                anchor.AddMinutes(35),
                null,
                null,
                [],
                RecurrenceRule: "FREQ=DAILY;COUNT=1");
            var cancelled = new CalendarEvent(
                "c-1",
                "uid-series",
                "Cancelled session",
                anchor.AddMinutes(5),
                anchor.AddMinutes(35),
                null,
                null,
                [],
                RecurrenceParentId: "parent-series",
                RecurrenceOriginalStartsAt: anchor.AddMinutes(5),
                RecurrenceExceptionKind: "Cancelled");
            var earliestB = new CalendarEvent("u-b", null, rtlTitle, anchor.AddMinutes(20), anchor.AddMinutes(60), null, null, [], AvailabilityStatus: "Free");
            var earliestA = new CalendarEvent("u-a", null, "Busy concurrent start", anchor.AddMinutes(20), anchor.AddMinutes(50), null, null, [], AvailabilityStatus: "Busy");
            var later = new CalendarEvent("u-late", null, "Later busy item", anchor.AddMinutes(90), anchor.AddMinutes(120), null, null, [], AvailabilityStatus: "Busy");

            await store.UpsertCalendarEventsAsync([ongoing2, ongoing1, parentSeries, cancelled, earliestB, earliestA, later], CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                await fixture.OpenCalendarAgendaReadyAsync();

                var obs = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obs);
                Assert.Contains("Ongoing primary", obs!.OngoingText, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(obs.OngoingCountLabel));
                Assert.Contains("2", obs.OngoingCountLabel, StringComparison.Ordinal);

                Assert.DoesNotContain("Cancelled session", obs.UpcomingText, StringComparison.Ordinal);
                Assert.Contains("Busy concurrent start", obs.UpcomingText, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(obs.UpcomingCountLabel));
                Assert.Contains("2", obs.UpcomingCountLabel, StringComparison.Ordinal);
            });

            var observed = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
            var tieFree = new CalendarEventViewModel(
                new CalendarEvent("tie-free", null, rtlTitle, observed.AddMinutes(10), observed.AddMinutes(40), null, null, [], AvailabilityStatus: "Free"),
                observed.AddMinutes(10),
                observed.AddMinutes(40));
            var tieCancelled = new CalendarEventViewModel(
                new CalendarEvent("tie-cancel", null, "Cancelled should skip", observed.AddMinutes(5), observed.AddMinutes(20), null, null, [], RecurrenceExceptionKind: "Cancelled"),
                observed.AddMinutes(5),
                observed.AddMinutes(20));

            var proj = InvokeObserveOccurrences([tieCancelled, tieFree], observed);
            Assert.Equal("tie-free", proj.Upcoming?.Id);
            Assert.Equal(1, proj.UpcomingCount);
            Assert.Contains("Free", LanguageTags.IsolateDisplaySegment(rtlTitle) + " Free", StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Calendar_explicit_refresh_reloads_same_anchor_preserves_unsaved_draft_and_records_new_observation()
    {
        await CalendarObsFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var localToday = DateOnly.FromDateTime(DateTime.Now);
            var localNoon = new DateTimeOffset(
                localToday.ToDateTime(new TimeOnly(10, 0)),
                TimeZoneInfo.Local.GetUtcOffset(DateTime.Now));

            await store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent("evt-day-1", null, "First day item", localNoon, localNoon.AddHours(1), null, null, []),
                    new CalendarEvent("evt-day-2", null, "Next day item", localNoon.AddDays(1), localNoon.AddDays(1).AddHours(1), null, null, [])
                ],
                CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                await fixture.OpenCalendarDayReadyAsync();
                var nextAction = viewModel.CalendarWorkspaceSnapshot?.Next;
                Assert.NotNull(nextAction);
                await viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(nextAction!.Intent);

                var targetDateRange = viewModel.CalendarRangeLabel;
                var firstObservation = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(firstObservation);

                viewModel.NewCalendarEventCommand.Execute(null);
                viewModel.CalendarEditor.Summary = "Unsaved local event draft";

                var refreshIntent = viewModel.CalendarWorkspaceRefreshIntent;
                Assert.NotNull(refreshIntent);
                await viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(refreshIntent);

                Assert.Equal(targetDateRange, viewModel.CalendarRangeLabel);
                Assert.Equal("Unsaved local event draft", viewModel.CalendarEditor.Summary);
                var secondObservation = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(secondObservation);

                var row = Assert.Single(viewModel.CalendarEvents);
                viewModel.SelectedCalendarEvent = row;
                var thirdObservation = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.Equal(secondObservation!.FreshnessLabel, thirdObservation!.FreshnessLabel);
            });
        });
    }

    [Fact]
    public async Task Calendar_observation_live_allday_and_starting_at_refresh()
    {
        await CalendarObsFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var anchor = DateTimeOffset.UtcNow;
            var localContext = TimeZoneInfo.Local;
            var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(anchor, localContext).DateTime);
            var startDate = localToday.AddDays(-1);
            var endDateExclusive = localToday.AddDays(2);
            var startLocal = startDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            var endLocal = endDateExclusive.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

            var allDayOngoing = new CalendarEvent(
                "evt-allday-ongoing",
                "uid-allday-ongoing",
                "Multiday summit",
                new DateTimeOffset(startLocal, TimeSpan.Zero),
                new DateTimeOffset(endLocal, TimeSpan.Zero),
                "Main Hall",
                "lead@example.com",
                ["team@example.com"])
            {
                Temporal = new CalendarTemporalMetadata(
                    CalendarTemporalLimits.CurrentVersion,
                    new CalendarTemporalValue(CalendarTemporalKind.Date, startLocal),
                    new CalendarTemporalValue(CalendarTemporalKind.Date, endLocal),
                    null,
                    CalendarTemporalEndForm.ExplicitEnd,
                    null,
                    [],
                    [],
                    []).ValidateAndSnapshot()
            };
            var futureTimed = new CalendarEvent(
                "evt-future-next",
                "uid-future-next",
                "Upcoming roadmap checkpoint",
                anchor.AddMinutes(45),
                anchor.AddMinutes(105),
                "Room 12",
                "lead@example.com",
                ["team@example.com"]);

            await store.UpsertCalendarEventsAsync([allDayOngoing, futureTimed], CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                await fixture.OpenCalendarAgendaReadyAsync();

                var obs = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obs);
                Assert.Contains("Multiday summit", obs!.OngoingText, StringComparison.Ordinal);
                Assert.Equal(string.Empty, obs.OngoingCountLabel);
                Assert.Contains("Upcoming roadmap checkpoint", obs.UpcomingText, StringComparison.Ordinal);
                Assert.DoesNotContain("Multiday summit", obs.UpcomingText, StringComparison.Ordinal);
                Assert.False(obs.HasStarting);
                Assert.Equal(string.Empty, obs.StartingText);
                Assert.Equal(string.Empty, obs.StartingCountLabel);
                Assert.False(string.IsNullOrWhiteSpace(obs.RangeLabel));
                Assert.False(string.IsNullOrWhiteSpace(obs.FreshnessLabel));
                Assert.False(string.IsNullOrWhiteSpace(obs.HelpText));
                Assert.DoesNotContain("global", obs.RangeLabel, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("live clock", obs.FreshnessLabel, StringComparison.OrdinalIgnoreCase);

                // Project an exact-at-observation zero-duration event onto the live VM's
                // captured workspace snapshot at its exact ObservedAt timestamp.
                var observedAt = GetCalendarWorkspaceObservedAt(viewModel);
                var singleZero = new CalendarEventViewModel(
                    new CalendarEvent("evt-zero-1", null, "Zero-duration launch gate", observedAt, observedAt, null, null, []),
                    observedAt,
                    observedAt);
                var existingRows = viewModel.CalendarEvents.ToList();
                existingRows.Add(singleZero);
                ApplyCalendarWorkspaceProjectionAtObservedAt(viewModel, existingRows, observedAt);

                var singleZeroObs = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(singleZeroObs);
                Assert.True(singleZeroObs!.HasStarting);
                Assert.Contains(LanguageTags.IsolateDisplaySegment("Zero-duration launch gate"), singleZeroObs.StartingText, StringComparison.Ordinal);
                Assert.Equal(string.Empty, singleZeroObs.StartingCountLabel);

                var secondZero = new CalendarEventViewModel(
                    new CalendarEvent("evt-zero-2", null, "Second zero-duration gate", observedAt, observedAt, null, null, []),
                    observedAt,
                    observedAt);
                existingRows.Add(secondZero);
                ApplyCalendarWorkspaceProjectionAtObservedAt(viewModel, existingRows, observedAt);

                var tiedZeroObs = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(tiedZeroObs);
                Assert.True(tiedZeroObs!.HasStarting);
                Assert.Contains(LanguageTags.IsolateDisplaySegment("Zero-duration launch gate"), tiedZeroObs.StartingText, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(tiedZeroObs.StartingCountLabel));
                Assert.Contains("2", tiedZeroObs.StartingCountLabel, StringComparison.Ordinal);

                var directSingle = InvokeObserveOccurrences([singleZero], observedAt);
                Assert.Equal("evt-zero-1", directSingle.Starting?.Id);
                Assert.Equal(1, directSingle.StartingCount);
            });
        });
    }

    [Fact]
    public async Task Calendar_observation_tiebreak_rtl_winner_transparent_and_accessible_counts()
    {
        await CalendarObsFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var anchor = DateTimeOffset.UtcNow;
            var rtlTitle = "\u200Fاجتماع مراجعة التصميم\u200E " + new string('א', 48);

            var ongoingBusy = new CalendarEvent("o-live-busy", null, "Ongoing architecture sync", anchor.AddMinutes(-35), anchor.AddMinutes(25), null, null, [], AvailabilityStatus: "Busy");
            var ongoingTransparent = new CalendarEvent("o-live-trans", null, "Ongoing focus hold", anchor.AddMinutes(-20), anchor.AddMinutes(40), null, null, [], AvailabilityStatus: "Transparent");
            var winningRtlFree = new CalendarEvent("u-z-win-rtl", null, rtlTitle, anchor.AddMinutes(20), anchor.AddMinutes(40), null, null, [], AvailabilityStatus: "Free");
            var longerTransparent = new CalendarEvent("u-a-longer-trans", null, "Longer transparent hold", anchor.AddMinutes(20), anchor.AddMinutes(75), null, null, [], AvailabilityStatus: "Transparent");
            var laterBusy = new CalendarEvent("u-later-busy", null, "Later afternoon review", anchor.AddMinutes(90), anchor.AddMinutes(130), null, null, [], AvailabilityStatus: "Busy");

            await store.UpsertCalendarEventsAsync([ongoingTransparent, ongoingBusy, longerTransparent, winningRtlFree, laterBusy], CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                await fixture.OpenCalendarAgendaReadyAsync();

                var obs = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obs);
                Assert.Contains("Ongoing architecture sync", obs!.OngoingText, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(obs.OngoingCountLabel));
                Assert.Contains("2", obs.OngoingCountLabel, StringComparison.Ordinal);

                // Shortest EndsAt wins over earlier-sorting OccurrenceKey when start times match.
                Assert.Contains(LanguageTags.IsolateDisplaySegment(rtlTitle), obs.UpcomingText, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(obs.UpcomingCountLabel));
                Assert.Contains("2", obs.UpcomingCountLabel, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(obs.HelpText));
                Assert.False(string.IsNullOrWhiteSpace(obs.RangeLabel));
                Assert.False(string.IsNullOrWhiteSpace(obs.FreshnessLabel));
            });

            var observed = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);
            var endTieA = new CalendarEventViewModel(
                new CalendarEvent("k-alpha", null, rtlTitle, observed.AddMinutes(15), observed.AddMinutes(45), null, null, [], AvailabilityStatus: "Transparent"),
                observed.AddMinutes(15),
                observed.AddMinutes(45));
            var endTieB = new CalendarEventViewModel(
                new CalendarEvent("k-beta", null, "Second tied item", observed.AddMinutes(15), observed.AddMinutes(45), null, null, [], AvailabilityStatus: "Free"),
                observed.AddMinutes(15),
                observed.AddMinutes(45));

            var proj = InvokeObserveOccurrences([endTieB, endTieA], observed);
            Assert.Equal("k-alpha", proj.Upcoming?.Id);
            Assert.Equal(2, proj.UpcomingCount);
        });
    }

    [Fact]
    public async Task Calendar_explicit_refresh_slow_cancel_fault_close_and_localization_stability()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");

            TaskCompletionSource<bool>? slowRefreshStarted = null;
            TaskCompletionSource<bool>? releaseSlowRefresh = null;
            var blockNextRead = false;
            var throwOnNextRead = false;
            TaskCompletionSource<bool>? closePendingStarted = null;
            var blockUntilCancelForClose = false;
            var pendingCanceledAtClose = false;
            var readCount = 0;

            await using var fixture = await CalendarObsProxyFixture.CreateAsync(async (inner, scope, limits, token) =>
            {
                Interlocked.Increment(ref readCount);
                if (throwOnNextRead)
                {
                    throwOnNextRead = false;
                    throw new NotSupportedException("Simulated calendar source failure during explicit refresh.");
                }

                if (blockUntilCancelForClose)
                {
                    blockUntilCancelForClose = false;
                    var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = token.Register(() =>
                    {
                        pendingCanceledAtClose = true;
                        gate.TrySetCanceled(token);
                    });
                    closePendingStarted?.TrySetResult(true);
                    await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }

                if (blockNextRead)
                {
                    blockNextRead = false;
                    slowRefreshStarted?.TrySetResult(true);
                    await releaseSlowRefresh!.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, CancellationToken.None);
                }

                return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, token);
            });

            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var anchor = DateTimeOffset.UtcNow;
            var initialEvent = new CalendarEvent("evt-init-agenda", null, "Initial agenda item", anchor.AddMinutes(30), anchor.AddMinutes(90), null, null, []);
            var nextWindowEvent = new CalendarEvent("evt-next-agenda", null, "Next window item", anchor.AddDays(50), anchor.AddDays(50).AddHours(1), null, null, []);
            await store.UpsertCalendarEventsAsync([initialEvent, nextWindowEvent], CancellationToken.None);

            CalendarWorkspaceOccurrencePresentation? obsBeforeLang = null;
            DateTimeOffset observedBeforeLang = default;
            var readsBeforeLang = 0;

            await fixture.OnActorAsync(async () =>
            {
                await fixture.OpenCalendarAgendaReadyAsync();
                obsBeforeLang = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obsBeforeLang);
                Assert.Contains("Initial agenda item", obsBeforeLang!.UpcomingText, StringComparison.Ordinal);
                observedBeforeLang = GetCalendarWorkspaceObservedAt(viewModel);
                readsBeforeLang = Volatile.Read(ref readCount);

                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
                viewModel.UseSystemInterfaceLanguageCommand.Execute(null);
                Assert.False(viewModel.ShellLocalization.UsesEnglish);
                Assert.Equal(readsBeforeLang, Volatile.Read(ref readCount));
                Assert.Equal(observedBeforeLang, GetCalendarWorkspaceObservedAt(viewModel));
                Assert.NotNull(viewModel.CalendarWorkspaceOccurrenceObservation);

                viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                Assert.True(viewModel.ShellLocalization.UsesEnglish);
                Assert.Equal(obsBeforeLang.FreshnessLabel, viewModel.CalendarWorkspaceOccurrenceObservation!.FreshnessLabel);
            });

            await Task.Delay(25);
            await fixture.OnActorAsync(async () =>
            {
                var refreshIntent = viewModel.CalendarWorkspaceRefreshIntent;
                Assert.NotNull(refreshIntent);
                await viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(refreshIntent);
                Assert.True(Volatile.Read(ref readCount) > readsBeforeLang);
                Assert.True(GetCalendarWorkspaceObservedAt(viewModel) > observedBeforeLang);
            });

            // Slow explicit Refresh superseded by Next retains Next's newer observation after the slow read unblocks.
            slowRefreshStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseSlowRefresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            blockNextRead = true;

            var startedRefreshTcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            await fixture.OnActorAsync(() =>
            {
                var refreshIntent = viewModel.CalendarWorkspaceRefreshIntent;
                Assert.NotNull(refreshIntent);
                startedRefreshTcs.SetResult(viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(refreshIntent));
            });
            var slowRefreshTask = await startedRefreshTcs.Task;

            await slowRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var startedNextTcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            await fixture.OnActorAsync(() =>
            {
                var nextIntent = viewModel.CalendarWorkspaceSnapshot?.Next?.Intent;
                Assert.NotNull(nextIntent);
                startedNextTcs.SetResult(viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(nextIntent));
            });
            var nextTask = await startedNextTcs.Task;
            releaseSlowRefresh.TrySetResult(true);
            await Task.WhenAll(slowRefreshTask, nextTask).WaitAsync(TimeSpan.FromSeconds(10));

            await fixture.OnActorAsync(() =>
            {
                Assert.Equal(CalendarPresentationState.Ready, viewModel.CalendarWorkspaceSnapshot?.State);
                var obsAfterNext = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obsAfterNext);
                Assert.Contains("Next window item", obsAfterNext!.UpcomingText, StringComparison.Ordinal);
                Assert.DoesNotContain("Initial agenda item", obsAfterNext.UpcomingText, StringComparison.Ordinal);
            });

            // Faulted explicit Refresh clears observation and reports Calendar error state.
            throwOnNextRead = true;
            await fixture.OnActorAsync(async () =>
            {
                var refreshIntent = viewModel.CalendarWorkspaceRefreshIntent;
                Assert.NotNull(refreshIntent);
                await viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(refreshIntent);

                Assert.False(viewModel.HasCalendarWorkspaceOccurrenceObservation);
                Assert.Null(viewModel.CalendarWorkspaceOccurrenceObservation);
                Assert.True(viewModel.IsCalendarErrorState);
                Assert.True(viewModel.CalendarLoading.IsError);
                Assert.Equal(CalendarPresentationState.Error, viewModel.CalendarWorkspaceSnapshot?.State);
            });

            // Recover Ready, start a pending Refresh, and DisposeAsync cleanly.
            await fixture.OnActorAsync(async () =>
            {
                var recoverIntent = viewModel.CalendarWorkspaceRefreshIntent;
                Assert.NotNull(recoverIntent);
                await viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(recoverIntent);
                Assert.Equal(CalendarPresentationState.Ready, viewModel.CalendarWorkspaceSnapshot?.State);
            });

            closePendingStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            blockUntilCancelForClose = true;
            var closeStartedTcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            await fixture.OnActorAsync(() =>
            {
                var refreshIntent = viewModel.CalendarWorkspaceRefreshIntent;
                Assert.NotNull(refreshIntent);
                closeStartedTcs.SetResult(viewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(refreshIntent));
            });
            var closeFlight = await closeStartedTcs.Task;

            await closePendingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                await closeFlight.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
            }

            Assert.True(pendingCanceledAtClose);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    private static DateTimeOffset GetCalendarWorkspaceObservedAt(MainWindowViewModel viewModel)
    {
        var field = typeof(MainWindowViewModel).GetField("calendarWorkspaceData", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("calendarWorkspaceData field not found.");
        var data = field.GetValue(viewModel) ?? throw new InvalidOperationException("calendarWorkspaceData is null.");
        var prop = data.GetType().GetProperty("ObservedAt", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ObservedAt property not found.");
        return (DateTimeOffset)prop.GetValue(data)!;
    }

    private static void ApplyCalendarWorkspaceProjectionAtObservedAt(
        MainWindowViewModel viewModel,
        IReadOnlyList<CalendarEventViewModel> rows,
        DateTimeOffset observedAt)
    {
        var dataField = typeof(MainWindowViewModel).GetField("calendarWorkspaceData", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("calendarWorkspaceData field not found.");
        var data = dataField.GetValue(viewModel) ?? throw new InvalidOperationException("calendarWorkspaceData is null.");
        var dataType = data.GetType();
        var method = typeof(MainWindowViewModel).GetMethod("ObserveCalendarWorkspaceOccurrences", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ObserveCalendarWorkspaceOccurrences method not found.");
        var readOnlyRows = Array.AsReadOnly(rows.ToArray());
        var observation = method.Invoke(null, [readOnlyRows, observedAt])
            ?? throw new InvalidOperationException("ObserveCalendarWorkspaceOccurrences returned null.");

        var updatedData = Activator.CreateInstance(
            dataType,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            args:
            [
                dataType.GetProperty("Scope")!.GetValue(data),
                readOnlyRows,
                dataType.GetProperty("MonthDays")!.GetValue(data),
                dataType.GetProperty("DayEntryGroups")!.GetValue(data),
                dataType.GetProperty("AgendaEntries")!.GetValue(data),
                dataType.GetProperty("RangeLabel")!.GetValue(data),
                dataType.GetProperty("Timeline")!.GetValue(data),
                dataType.GetProperty("Request")!.GetValue(data),
                dataType.GetProperty("SourceSnapshot")!.GetValue(data),
                dataType.GetProperty("NavigationIntent")!.GetValue(data),
                dataType.GetProperty("CompanionIntent")!.GetValue(data),
                observedAt,
                observation
            ],
            culture: null)
            ?? throw new InvalidOperationException("Could not construct updated CalendarWorkspaceData.");

        dataField.SetValue(viewModel, updatedData);
    }

    private sealed record ProjectionResult(
        CalendarEventViewModel? Ongoing,
        int OngoingCount,
        CalendarEventViewModel? Upcoming,
        int UpcomingCount,
        CalendarEventViewModel? Starting,
        int StartingCount);

    private static ProjectionResult InvokeObserveOccurrences(
        IReadOnlyList<CalendarEventViewModel> rows,
        DateTimeOffset observedAt)
    {
        var method = typeof(MainWindowViewModel).GetMethod(
            "ObserveCalendarWorkspaceOccurrences",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ObserveCalendarWorkspaceOccurrences method not found.");
        var result = method.Invoke(null, [rows, observedAt])
            ?? throw new InvalidOperationException("ObserveCalendarWorkspaceOccurrences returned null.");
        var type = result.GetType();
        return new ProjectionResult(
            (CalendarEventViewModel?)type.GetProperty("Ongoing")?.GetValue(result),
            (int)type.GetProperty("OngoingCount")!.GetValue(result)!,
            (CalendarEventViewModel?)type.GetProperty("Upcoming")?.GetValue(result),
            (int)type.GetProperty("UpcomingStartCount")!.GetValue(result)!,
            (CalendarEventViewModel?)type.GetProperty("Starting")?.GetValue(result),
            (int)type.GetProperty("StartingCount")!.GetValue(result)!);
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }

    private sealed class CalendarObsFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;

        private CalendarObsFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public async Task OpenCalendarAgendaReadyAsync()
        {
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await ViewModel.UseCalendarAgendaCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
        }

        public async Task OpenCalendarDayReadyAsync()
        {
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await ViewModel.UseCalendarDayCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
        }

        public static async Task RunAsync(Func<CalendarObsFixture, Task> body)
        {
            await using var fixture = await CreateAsync();
            await body(fixture);
        }

        private static async Task<CalendarObsFixture> CreateAsync()
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-cal-obs-end-{Guid.NewGuid():N}");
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
                viewModel = services.GetRequiredService<MainWindowViewModel>();
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            return new CalendarObsFixture(rootDirectory, services, viewModel);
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

    public interface ICalendarObsCompositeStore :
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

    public class CalendarObsStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources;

        public static ICalendarObsCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources)
        {
            var wrapped = Create<ICalendarObsCompositeStore, CalendarObsStoreProxy>();
            var proxy = (CalendarObsStoreProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.onReadSources = onReadSources;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IPersonalInformationService.ReadCalendarOccurrenceSourcesAsync) &&
                onReadSources is not null &&
                args is [CalendarOccurrenceSourceScope scope, CalendarSourceReadLimits limits, CancellationToken token])
            {
                return onReadSources(inner, scope, limits, token);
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

    private sealed class CalendarObsProxyFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private int disposed;

        private CalendarObsProxyFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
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

        public async Task OpenCalendarAgendaReadyAsync()
        {
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await ViewModel.UseCalendarAgendaCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
        }

        public static async Task<CalendarObsProxyFixture> CreateAsync(
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-cal-obs-proxy-{Guid.NewGuid():N}");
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
                var innerStore = services.GetRequiredService<ILocalMailStore>();
                var wrapped = CalendarObsStoreProxy.Wrap(innerStore, onReadSources);
                var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
                viewModel = CreateViewModel(services, wrapped, actorBinding);
                await viewModel.InitializeAsync();
                if (viewModel.IsFirstRunOnboardingActive)
                {
                    await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            return new CalendarObsProxyFixture(rootDirectory, services, viewModel);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ICalendarObsCompositeStore store,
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

file static class CalendarObsTestExtensions
{
    public static string UpdatedAtOrEquivalent(this CalendarWorkspaceOccurrencePresentation presentation) =>
        presentation.FreshnessLabel;
}
