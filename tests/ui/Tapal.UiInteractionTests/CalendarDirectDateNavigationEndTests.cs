// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiInteractionTests;

public sealed class CalendarDirectDateNavigationEndTests
{
    [AvaloniaFact]
    public async Task Direct_date_navigation_jumps_to_distant_date_and_same_date_go_preserves_draft_and_selection()
    {
        await using var fixture = await CalendarNavFixture.CreateAsync();
        var distantDate = DateOnly.FromDateTime(DateTime.Now).AddDays(120);
        var distantStart = new DateTimeOffset(
            distantDate.ToDateTime(new TimeOnly(10, 0)),
            TimeZoneInfo.Local.GetUtcOffset(distantDate.ToDateTime(new TimeOnly(10, 0)))).ToUniversalTime();

        await fixture.Store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent(
                    "evt-nav-today",
                    null,
                    "Today standup",
                    DateTimeOffset.UtcNow.AddHours(1),
                    DateTimeOffset.UtcNow.AddHours(2),
                    null,
                    null,
                    []),
                new CalendarEvent(
                    "evt-nav-distant",
                    null,
                    "Distant milestone event",
                    distantStart,
                    distantStart.AddHours(1),
                    null,
                    null,
                    [])
            ],
            CancellationToken.None);

        await fixture.OpenCalendarDayAsync();

        var picker = fixture.FindJumpDatePicker();
        var goButton = fixture.FindJumpGoButton();
        var clearButton = fixture.FindJumpClearButton();
        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(picker)));
        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(goButton)));

        var originalDraftText = "Keep draft across same-date Go";
        fixture.ViewModel.NewCalendarEventCommand.Execute(null);
        fixture.ViewModel.CalendarEditor.Summary = originalDraftText;
        fixture.Layout();

        // Explicit same-date Go preserves selection, range, and unsaved draft.
        var initialAnchor = DateOnly.FromDateTime(DateTime.Now);
        var initialRange = fixture.ViewModel.CalendarRangeLabel;
        picker.SelectedDate = initialAnchor.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        Assert.True(goButton.IsEffectivelyEnabled);
        fixture.Click(goButton);
        fixture.Layout();
        Assert.Equal(initialRange, fixture.ViewModel.CalendarRangeLabel);
        Assert.Equal(originalDraftText, fixture.ViewModel.CalendarEditor.Summary);

        // Navigate to distant target date (+120 days) preserving mode and draft.
        picker.SelectedDate = distantDate.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        Assert.True(goButton.IsEffectivelyEnabled);
        fixture.Click(goButton);

        await WaitUntilAsync(() =>
            fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
            fixture.ViewModel.CalendarEvents.Any(e => e.Id == "evt-nav-distant"));
        fixture.Layout();

        Assert.Equal("Distant milestone event", Assert.Single(fixture.ViewModel.CalendarEvents).Summary);
        Assert.Equal(originalDraftText, fixture.ViewModel.CalendarEditor.Summary);

        // Clear resets jump input cleanly without triggering unwanted navigation.
        picker.SelectedDate = distantDate.AddDays(5).ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        clearButton = fixture.FindJumpClearButton();
        Assert.True(clearButton.IsEffectivelyEnabled);
        fixture.Click(clearButton);
        fixture.Layout();
        Assert.Null(picker.SelectedDate);
        Assert.False(fixture.ViewModel.CalendarWorkspaceDateJump!.HasRefusedInput);
        Assert.Equal("Distant milestone event", Assert.Single(fixture.ViewModel.CalendarEvents).Summary);
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_refuses_malformed_native_text_and_respects_dateonly_bounds()
    {
        await using var fixture = await CalendarNavFixture.CreateAsync();
        await fixture.OpenCalendarDayAsync();

        var picker = fixture.FindJumpDatePicker();
        var goButton = fixture.FindJumpGoButton();
        var clearButton = fixture.FindJumpClearButton();
        var initialRange = fixture.ViewModel.CalendarRangeLabel;

        fixture.ViewModel.NewCalendarEventCommand.Execute(null);
        fixture.ViewModel.CalendarEditor.Summary = "Draft survives invalid text";
        fixture.Layout();

        var textBox = Assert.Single(picker.GetVisualDescendants().OfType<TextBox>());
        Assert.True(textBox.Focus());
        textBox.Text = "not-a-valid-calendar-date";
        fixture.Layout();

        fixture.Click(goButton);
        fixture.Layout();

        var proposal = fixture.ViewModel.CalendarWorkspaceDateJump;
        Assert.NotNull(proposal);
        Assert.True(proposal!.HasRefusedInput);
        Assert.False(goButton.IsEffectivelyEnabled);
        Assert.Equal(initialRange, fixture.ViewModel.CalendarRangeLabel);
        Assert.Equal("Draft survives invalid text", fixture.ViewModel.CalendarEditor.Summary);

        fixture.Click(clearButton);
        fixture.Layout();
        Assert.False(proposal.HasRefusedInput);
        Assert.Equal(string.Empty, picker.Text ?? string.Empty);

        // DateOnly lower/upper bounds reject out-of-range DateTime / reset cleanly via Clear.
        Assert.True(textBox.Focus());
        textBox.Text = "0000-01-01";
        fixture.Layout();
        fixture.Click(goButton);
        fixture.Layout();
        Assert.True(proposal.HasRefusedInput);
        Assert.Equal(initialRange, fixture.ViewModel.CalendarRangeLabel);

        fixture.Click(clearButton);
        fixture.Layout();
        Assert.False(proposal.HasRefusedInput);
        Assert.Equal(string.Empty, picker.Text ?? string.Empty);

        // Valid DateOnly.MaxValue boundary parses cleanly when selected in CalendarDatePicker.
        picker.SelectedDate = DateOnly.MaxValue.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        Assert.False(proposal.HasRefusedInput);
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_distant_past_and_future_jump_once_without_paging_or_event_creation()
    {
        var sourceReadCount = 0;
        await using var fixture = await CalendarNavFixture.CreateWithProxyAsync(
            onReadSources: (inner, scope, limits, token) =>
            {
                Interlocked.Increment(ref sourceReadCount);
                return inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, token);
            });

        var pastDate = DateOnly.FromDateTime(DateTime.Now).AddDays(-400);
        var futureDate = DateOnly.FromDateTime(DateTime.Now).AddDays(400);
        var pastStart = LocalCivilNoonUtc(pastDate);
        var futureStart = LocalCivilNoonUtc(futureDate);

        await fixture.Store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent("evt-distant-past", null, "Distant past audit", pastStart, pastStart.AddHours(1), null, null, []),
                new CalendarEvent("evt-distant-future", null, "Distant future review", futureStart, futureStart.AddHours(1), null, null, [])
            ],
            CancellationToken.None);

        await fixture.OpenCalendarDayAsync();
        var initialStoredCount = (await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, null),
            new PageRequest(0, 100),
            CancellationToken.None)).Total;

        var readsBeforePastJump = Volatile.Read(ref sourceReadCount);
        var picker = fixture.FindJumpDatePicker();
        var goButton = fixture.FindJumpGoButton();

        picker.SelectedDate = pastDate.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        fixture.Click(goButton);

        await WaitUntilAsync(() =>
            fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
            fixture.ViewModel.CalendarEvents.Any(e => e.Id == "evt-distant-past"));
        fixture.Layout();

        // ReloadCalendarReminderAlertsAsync also performs one reminder source read inside LoadCalendarRangeCoreAsync,
        // so one Go operation runs exactly 1 range query + 1 reminder alert query (never multi-step paging).
        var readsAfterPastJump = Volatile.Read(ref sourceReadCount);
        Assert.Equal(2, readsAfterPastJump - readsBeforePastJump);
        Assert.Equal("Distant past audit", Assert.Single(fixture.ViewModel.CalendarEvents).Summary);

        picker = fixture.FindJumpDatePicker();
        goButton = fixture.FindJumpGoButton();
        picker.SelectedDate = futureDate.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        fixture.Click(goButton);

        await WaitUntilAsync(() =>
            fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
            fixture.ViewModel.CalendarEvents.Any(e => e.Id == "evt-distant-future"));
        fixture.Layout();

        var readsAfterFutureJump = Volatile.Read(ref sourceReadCount);
        Assert.Equal(2, readsAfterFutureJump - readsAfterPastJump);
        Assert.Equal("Distant future review", Assert.Single(fixture.ViewModel.CalendarEvents).Summary);

        var finalStoredCount = (await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, null),
            new PageRequest(0, 100),
            CancellationToken.None)).Total;
        Assert.Equal(initialStoredCount, finalStoredCount);
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_dateonly_min_max_month_week_agenda_retain_boundary_refusal()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = englishUs;
            CultureInfo.DefaultThreadCurrentUICulture = englishUs;
            CultureInfo.CurrentCulture = englishUs;
            CultureInfo.CurrentUICulture = englishUs;

            await using var fixture = await CalendarNavFixture.CreateAsync();

            // DateOnly.MaxValue refuses cleanly in Agenda, Month, Week, and Day without clamping or overflow.
            foreach (var mode in new[] { CalendarViewMode.Agenda, CalendarViewMode.Month, CalendarViewMode.Week, CalendarViewMode.Day })
            {
                await fixture.RecoverToTodayAsync(mode);
                var picker = fixture.FindJumpDatePicker();
                var goButton = fixture.FindJumpGoButton();
                picker.SelectedDate = DateOnly.MaxValue.ToDateTime(TimeOnly.MinValue);
                fixture.Layout();
                Assert.True(fixture.ViewModel.CalendarWorkspaceDateJump!.CanGo);
                fixture.Click(goButton);

                await WaitUntilAsync(() =>
                    fixture.ViewModel.IsCalendarErrorState &&
                    fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Error);
                fixture.Layout();

                Assert.True(fixture.ViewModel.CalendarLoading.IsError);
                Assert.False(fixture.ViewModel.HasCalendarWorkspaceDateJump);
                Assert.False(fixture.ViewModel.HasCalendarWorkspaceOccurrenceObservation);
                Assert.Null(fixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
                Assert.Empty(fixture.ViewModel.CalendarWorkspaceSnapshot!.AgendaEntries);
                Assert.Null(fixture.ViewModel.CalendarWorkspaceSnapshot.Timeline);
                Assert.All(fixture.ViewModel.CalendarWorkspaceSnapshot.MonthDays, day => Assert.False(day.IsComplete));
            }

            // DateOnly.MinValue refuses cleanly in Agenda (-7 days) and Sunday-start Week (leading null slot).
            foreach (var mode in new[] { CalendarViewMode.Agenda, CalendarViewMode.Week })
            {
                await fixture.RecoverToTodayAsync(mode);
                var picker = fixture.FindJumpDatePicker();
                var goButton = fixture.FindJumpGoButton();
                picker.SelectedDate = DateOnly.MinValue.ToDateTime(TimeOnly.MinValue);
                fixture.Layout();
                fixture.Click(goButton);

                await WaitUntilAsync(() =>
                    fixture.ViewModel.IsCalendarErrorState &&
                    fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Error);
                fixture.Layout();

                Assert.False(fixture.ViewModel.HasCalendarWorkspaceDateJump);
                Assert.False(fixture.ViewModel.HasCalendarWorkspaceOccurrenceObservation);
            }

            // DateOnly.MinValue in Month: positive UTC offset refuses unresolved boundary; <= 0 offset pads leading blank without underflow.
            await fixture.RecoverToTodayAsync(CalendarViewMode.Month);
            var monthPicker = fixture.FindJumpDatePicker();
            var monthGo = fixture.FindJumpGoButton();
            monthPicker.SelectedDate = DateOnly.MinValue.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            fixture.Click(monthGo);

            await WaitUntilAsync(() =>
                fixture.ViewModel.CalendarWorkspaceSnapshot?.State is CalendarPresentationState.Error or CalendarPresentationState.Ready);
            fixture.Layout();

            if (TimeZoneInfo.Local.GetUtcOffset(DateTime.MinValue) > TimeSpan.Zero)
            {
                Assert.Equal(CalendarPresentationState.Error, fixture.ViewModel.CalendarWorkspaceSnapshot!.State);
                Assert.True(fixture.ViewModel.IsCalendarErrorState);
                Assert.False(fixture.ViewModel.HasCalendarWorkspaceDateJump);
            }
            else
            {
                var snapshot = fixture.ViewModel.CalendarWorkspaceSnapshot!;
                Assert.Equal(CalendarPresentationState.Ready, snapshot.State);
                Assert.True(snapshot.MonthDays[0].IsBoundaryBlank);
                Assert.Equal(DateOnly.MinValue, snapshot.MonthDays[1].Date);
                Assert.Null(snapshot.Previous);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_same_date_go_preserves_dirty_edit_selection_and_request_ownership()
    {
        var sourceReadCount = 0;
        await using var fixture = await CalendarNavFixture.CreateWithProxyAsync(
            onReadSources: (inner, scope, limits, token) =>
            {
                Interlocked.Increment(ref sourceReadCount);
                return inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, token);
            });

        var today = DateOnly.FromDateTime(DateTime.Now);
        var start = LocalCivilNoonUtc(today);
        await fixture.Store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent("evt-same-date", null, "Original standup", start, start.AddHours(1), null, null, [])
            ],
            CancellationToken.None);

        await fixture.OpenCalendarDayAsync();
        var row = Assert.Single(fixture.ViewModel.CalendarEvents);
        fixture.ViewModel.SelectedCalendarEvent = row;
        await fixture.ViewModel.EditSelectedCalendarEventCommand.ExecuteAsync(null);
        Assert.True(fixture.ViewModel.CanEditCalendarFields);
        fixture.ViewModel.CalendarEditor.Summary = "Dirty edited title across same-date Go";

        var snapshotBefore = fixture.ViewModel.CalendarWorkspaceSnapshot;
        var rangeBefore = fixture.ViewModel.CalendarRangeLabel;
        var observedBefore = GetCalendarWorkspaceObservedAt(fixture.ViewModel);
        var readsBefore = Volatile.Read(ref sourceReadCount);

        var picker = fixture.FindJumpDatePicker();
        var goButton = fixture.FindJumpGoButton();
        picker.SelectedDate = today.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();

        fixture.Click(goButton);
        fixture.Layout();
        await Task.Delay(30);
        fixture.Layout();

        Assert.Equal(readsBefore, Volatile.Read(ref sourceReadCount));
        Assert.Same(snapshotBefore, fixture.ViewModel.CalendarWorkspaceSnapshot);
        Assert.Equal(rangeBefore, fixture.ViewModel.CalendarRangeLabel);
        Assert.Same(row, fixture.ViewModel.SelectedCalendarEvent);
        Assert.Equal("Dirty edited title across same-date Go", fixture.ViewModel.CalendarEditor.Summary);
        Assert.Equal(observedBefore, GetCalendarWorkspaceObservedAt(fixture.ViewModel));
        Assert.True(fixture.ViewModel.CanSaveCalendarEdit);
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_refusal_rollback_same_date_reselection_clear_uncommitted_and_focus_revision_guards()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = englishUs;
            CultureInfo.DefaultThreadCurrentUICulture = englishUs;
            CultureInfo.CurrentCulture = englishUs;
            CultureInfo.CurrentUICulture = englishUs;

            await using var fixture = await CalendarNavFixture.CreateAsync();
            var today = DateOnly.FromDateTime(DateTime.Now);
            var target1 = today.AddDays(10);
            var target2 = today.AddDays(20);
            var target3 = today.AddDays(30);

            await fixture.Store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent("evt-t1", null, "Target one event", LocalCivilNoonUtc(target1), LocalCivilNoonUtc(target1).AddHours(1), null, null, []),
                    new CalendarEvent("evt-t3", null, "Target three event", LocalCivilNoonUtc(target3), LocalCivilNoonUtc(target3).AddHours(1), null, null, [])
                ],
                CancellationToken.None);

            await fixture.OpenCalendarDayAsync();
            var picker = fixture.FindJumpDatePicker();
            var goButton = fixture.FindJumpGoButton();
            var clearButton = fixture.FindJumpClearButton();
            var textBox = Assert.Single(picker.GetVisualDescendants().OfType<TextBox>());
            var proposal = fixture.ViewModel.CalendarWorkspaceDateJump!;
            var initialRange = fixture.ViewModel.CalendarRangeLabel;

            // 1. Accept target1, then submit malformed text -> refusal holds across native rollback & same-date reselection.
            picker.SelectedDate = target1.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            Assert.True(proposal.CanGo);

            Assert.True(textBox.Focus());
            textBox.Text = "not-a-valid-date";
            fixture.Layout();
            fixture.Click(goButton);
            fixture.Layout();

            Assert.True(proposal.HasRefusedInput);
            Assert.False(proposal.CanGo);
            Assert.False(goButton.IsEffectivelyEnabled);
            Assert.Equal(initialRange, fixture.ViewModel.CalendarRangeLabel);

            // Simulate native rollback / reselection of SAME prior date target1: refusal must persist.
            picker.SelectedDate = target1.ToDateTime(TimeOnly.MinValue);
            proposal.Date = target1.ToDateTime(TimeOnly.MinValue);
            textBox.Text = target1.ToString("d", CultureInfo.CurrentCulture);
            fixture.Layout();
            Assert.True(proposal.HasRefusedInput);
            Assert.False(proposal.CanGo);

            // 2. Selecting a genuinely DIFFERENT accepted date clears refusal; moving focus out of the picker restores CanGo.
            picker.SelectedDate = target2.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            Assert.False(proposal.HasRefusedInput);
            Assert.True(proposal.CanRequestGo);
            Assert.True(goButton.Focus());
            fixture.Layout();
            Assert.True(proposal.CanGo);

            // 3. Force refusal again, explicitly Clear, then re-choose target1 -> accepted & navigates cleanly.
            Assert.True(textBox.Focus());
            textBox.Text = "bad-again";
            fixture.Layout();
            fixture.Click(goButton);
            fixture.Layout();
            Assert.True(proposal.HasRefusedInput);

            fixture.Click(clearButton);
            fixture.Layout();
            Assert.False(proposal.HasRefusedInput);
            Assert.Null(picker.SelectedDate);

            // CalendarClosed without selection and incomplete raw Text alone while SelectedDate is null do not accept.
            picker.IsDropDownOpen = true;
            fixture.Layout();
            picker.IsDropDownOpen = false;
            fixture.Layout();
            Assert.Null(picker.SelectedDate);
            Assert.False(proposal.CanGo);
            picker.SetCurrentValue(CalendarDatePicker.TextProperty, "2027-01-");
            fixture.Layout();
            Assert.Null(picker.SelectedDate);
            Assert.False(proposal.CanGo);

            fixture.Click(clearButton);
            fixture.Layout();

            // 4. Uncommitted raw valid text while SelectedDate is null:
            //    First Go click transfers focus so native parser commits SelectedDate, advancing Revision;
            //    OnCalendarJumpGoClicked refuses that click without retry! Second Go executes.
            Assert.True(textBox.Focus());
            textBox.Text = target3.ToString("d", CultureInfo.CurrentCulture);
            fixture.Layout();
            Assert.Null(picker.SelectedDate);
            Assert.False(proposal.CanGo);

            goButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            fixture.Layout();
            Assert.Equal(initialRange, fixture.ViewModel.CalendarRangeLabel);
            Assert.Equal(target3.ToDateTime(TimeOnly.MinValue), proposal.Date);
            Assert.True(proposal.CanGo);

            // 5. Deferred native Text mismatch revokes CanGo without navigating.
            picker.SetCurrentValue(CalendarDatePicker.TextProperty, "deferred-format-override");
            fixture.Layout();
            Assert.False(proposal.CanGo);

            // 6. Failed Go Focus (Focusable=false) refuses click without navigating.
            fixture.Click(clearButton);
            fixture.Layout();
            picker.SelectedDate = target3.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            Assert.True(proposal.CanGo);

            goButton.Focusable = false;
            fixture.Click(goButton);
            fixture.Layout();
            Assert.Equal(initialRange, fixture.ViewModel.CalendarRangeLabel);
            goButton.Focusable = true;

            // 7. Input-revision change during Go Focus refuses that click without retry.
            EventHandler<FocusChangedEventArgs>? mutateDuringFocus = null;
            mutateDuringFocus = (_, _) =>
            {
                goButton.GotFocus -= mutateDuringFocus;
                picker.SetCurrentValue(CalendarDatePicker.TextProperty, "focus-revision-race");
            };
            goButton.GotFocus += mutateDuringFocus;
            fixture.Click(goButton);
            fixture.Layout();
            Assert.Equal(initialRange, fixture.ViewModel.CalendarRangeLabel);
            Assert.False(proposal.CanGo);

            // 8. Refusal notification fault keeps HasRefusedInput=true, CanGo=false, and active range intact.
            fixture.Click(clearButton);
            fixture.Layout();
            Assert.False(proposal.HasRefusedInput);
            var faultObserved = false;
            PropertyChangedEventHandler faultHandler = (_, args) =>
            {
                if (args.PropertyName == nameof(CalendarDateJumpProposal.HasRefusedInput) && proposal.HasRefusedInput && !faultObserved)
                {
                    faultObserved = true;
                    throw new InvalidOperationException("Simulated refusal notification fault.");
                }
            };
            proposal.PropertyChanged += faultHandler;
            try
            {
                Assert.True(textBox.Focus());
                textBox.Text = "faulting-bad-date";
                fixture.Layout();
                try { fixture.Click(goButton); }
                catch (InvalidOperationException) { }
                fixture.Layout();
            }
            finally
            {
                proposal.PropertyChanged -= faultHandler;
            }
            Assert.True(faultObserved);
            Assert.True(proposal.HasRefusedInput);
            Assert.False(proposal.CanGo);
            Assert.Equal(initialRange, fixture.ViewModel.CalendarRangeLabel);

            // 9. Explicit Clear -> choose target1 -> explicit Go succeeds cleanly.
            fixture.Click(clearButton);
            fixture.Layout();
            picker.SelectedDate = target1.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            Assert.True(proposal.CanGo);
            fixture.Click(goButton);

            await WaitUntilAsync(() =>
                fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                fixture.ViewModel.CalendarEvents.Any(e => e.Id == "evt-t1"));
            fixture.Layout();
            Assert.Equal("Target one event", Assert.Single(fixture.ViewModel.CalendarEvents).Summary);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_retains_mode_zone_culture_and_invalidates_on_context_or_culture_change()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            var french = CultureInfo.GetCultureInfo("fr-FR");
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = french;
            CultureInfo.DefaultThreadCurrentUICulture = french;
            CultureInfo.CurrentCulture = french;
            CultureInfo.CurrentUICulture = french;

            await using (var fixture = await CalendarNavFixture.CreateAsync())
            {
                var targetDate = new DateOnly(2027, 3, 15); // Monday

                foreach (var (mode, expectedPresentationMode) in new[]
                {
                    (CalendarViewMode.Agenda, CalendarPresentationMode.Agenda),
                    (CalendarViewMode.Day, CalendarPresentationMode.Day),
                    (CalendarViewMode.Week, CalendarPresentationMode.Week),
                    (CalendarViewMode.Month, CalendarPresentationMode.Month)
                })
                {
                    await fixture.OpenCalendarModeAsync(mode);
                    var picker = fixture.FindJumpDatePicker();
                    var goButton = fixture.FindJumpGoButton();

                    picker.SelectedDate = targetDate.ToDateTime(TimeOnly.MinValue);
                    fixture.Layout();
                    fixture.Click(goButton);

                    await WaitUntilAsync(() =>
                        fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                        fixture.ViewModel.CalendarWorkspaceSnapshot.Mode == expectedPresentationMode &&
                        fixture.ViewModel.CalendarWorkspaceDateJump?.DisplayDate == targetDate.ToDateTime(TimeOnly.MinValue));
                    fixture.Layout();

                    var snapshot = fixture.ViewModel.CalendarWorkspaceSnapshot!;
                    Assert.Equal(expectedPresentationMode, snapshot.Mode);
                    if (expectedPresentationMode == CalendarPresentationMode.Week)
                    {
                        Assert.NotNull(snapshot.Timeline);
                        Assert.Equal(DayOfWeek.Monday, snapshot.Timeline!.Days[0].Date.DayOfWeek);
                    }
                    else if (expectedPresentationMode == CalendarPresentationMode.Month)
                    {
                        var expectedFrenchMonday = french.DateTimeFormat.GetAbbreviatedDayName(DayOfWeek.Monday);
                        Assert.Equal(expectedFrenchMonday, snapshot.WeekdayHeaders[0]);
                        Assert.Equal(DayOfWeek.Monday, snapshot.MonthDays[0].Date!.Value.DayOfWeek);
                    }
                }

                // Changing CultureInfo.CurrentCulture invalidates the existing proposal immediately.
                var proposalBeforeCultureChange = fixture.ViewModel.CalendarWorkspaceDateJump;
                Assert.NotNull(proposalBeforeCultureChange);
                Assert.True(proposalBeforeCultureChange!.IsCurrent);

                CultureInfo.DefaultThreadCurrentCulture = englishUs;
                CultureInfo.DefaultThreadCurrentUICulture = englishUs;
                CultureInfo.CurrentCulture = englishUs;
                CultureInfo.CurrentUICulture = englishUs;

                Assert.False(proposalBeforeCultureChange.IsCurrent);
                Assert.False(proposalBeforeCultureChange.CanGo);
                Assert.False(fixture.ViewModel.JumpCalendarWorkspaceDateCommand.CanExecute(proposalBeforeCultureChange));
                Assert.Null(fixture.ViewModel.CalendarWorkspaceDateJump);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_us_sunday_start_and_timezone_clear_invalidates_proposal()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = englishUs;
            CultureInfo.DefaultThreadCurrentUICulture = englishUs;
            CultureInfo.CurrentCulture = englishUs;
            CultureInfo.CurrentUICulture = englishUs;

            await using var usFixture = await CalendarNavFixture.CreateAsync();
            await usFixture.OpenCalendarModeAsync(CalendarViewMode.Month);
            var usSnapshot = usFixture.ViewModel.CalendarWorkspaceSnapshot!;
            Assert.Equal(englishUs.DateTimeFormat.GetAbbreviatedDayName(DayOfWeek.Sunday), usSnapshot.WeekdayHeaders[0]);

            var localBeforeClear = TimeZoneInfo.Local;
            var proposalBeforeZoneClear = usFixture.ViewModel.CalendarWorkspaceDateJump!;
            TimeZoneInfo.ClearCachedData();
            if (!ReferenceEquals(localBeforeClear, TimeZoneInfo.Local))
            {
                Assert.False(proposalBeforeZoneClear.IsCurrent);
                Assert.False(proposalBeforeZoneClear.CanGo);
                Assert.Null(usFixture.ViewModel.CalendarWorkspaceDateJump);
                Assert.Null(usFixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_preserves_dirty_held_uncertain_drafts_and_source_links()
    {
        var throwUncertainMutation = false;
        var fixture = await CalendarNavFixture.CreateWithProxyAsync(
            onApplyMutation: (inner, request, token) =>
            {
                if (throwUncertainMutation)
                {
                    throwUncertainMutation = false;
                    throw new IOException("Simulated calendar commit uncertainty.");
                }
                return inner.ApplyLocalCalendarMutationAsync(request, token);
            });
        try
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var targetDate = today.AddDays(30);
            var todayStart = LocalCivilNoonUtc(today);

            await fixture.Store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent("evt-local-edit", null, "Original local event", todayStart, todayStart.AddHours(1), null, null, []),
                    new CalendarEvent("evt-provider-ro", "uid-provider-ro", "Synced provider meeting", todayStart.AddHours(2), todayStart.AddHours(3), null, "org@example.com", ["me@example.com"], SourceAccountId: "provider-acct-1")
                ],
                CancellationToken.None);

            var calRead = await fixture.Store.ReadCalendarOccurrenceSourcesAsync(
                new CalendarOccurrenceSourceScope(CalendarOccurrenceAccountScope.AllAccounts, [], true),
                CalendarSourceReadLimits.Default,
                CancellationToken.None);
            var localVersion = calRead.Snapshot!.RowVersions!.Single(v => v.EventId == "evt-local-edit");
            var journalStore = (ILocalJournalStore)fixture.Store;
            var note = (await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(today, "Linked event note", "Preserve source link across Go"),
                CancellationToken.None)).Entry!;
            var linkResult = await journalStore.LinkJournalSourceAsync(
                note.Version,
                new JournalCalendarReference(calRead.Snapshot.DatabaseEpoch!, localVersion.EventId, localVersion.Incarnation),
                CancellationToken.None);
            Assert.Equal(JournalMutationDisposition.Acknowledged, linkResult.Disposition);

            await fixture.OpenCalendarDayAsync();
            var providerRow = fixture.ViewModel.CalendarEvents.Single(e => e.Id == "evt-provider-ro");
            fixture.ViewModel.SelectedCalendarEvent = providerRow;
            Assert.False(fixture.ViewModel.CanEditSelectedCalendarEvent);

            var localRow = fixture.ViewModel.CalendarEvents.Single(e => e.Id == "evt-local-edit");
            fixture.ViewModel.SelectedCalendarEvent = localRow;
            await fixture.ViewModel.EditSelectedCalendarEventCommand.ExecuteAsync(null);
            Assert.True(fixture.ViewModel.CanSaveCalendarEdit);
            fixture.ViewModel.CalendarEditor.Summary = "Unsaved dirty local edit";

            // 1. Dirty draft survives Go without saving or mutating store/provider rows.
            var picker = fixture.FindJumpDatePicker();
            var goButton = fixture.FindJumpGoButton();
            picker.SelectedDate = targetDate.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            fixture.Click(goButton);
            await WaitUntilAsync(() =>
                fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                fixture.ViewModel.CalendarWorkspaceDateJump?.DisplayDate == targetDate.ToDateTime(TimeOnly.MinValue));
            fixture.Layout();

            Assert.Equal("Unsaved dirty local edit", fixture.ViewModel.CalendarEditor.Summary);
            Assert.True(fixture.ViewModel.CanSaveCalendarEdit);
            var storedAfterDirtyGo = (await fixture.Store.ListCalendarEventsAsync(
                new CalendarEventQuery(null, null, null),
                new PageRequest(0, 20),
                CancellationToken.None)).Items;
            Assert.Equal("Original local event", storedAfterDirtyGo.Single(e => e.Id == "evt-local-edit").Summary);
            Assert.Equal("Synced provider meeting", storedAfterDirtyGo.Single(e => e.Id == "evt-provider-ro").Summary);

            // 2. Held draft (conflict on Save) survives Go intact.
            await fixture.Store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent("evt-local-edit", null, "Background changed title", todayStart, todayStart.AddHours(1), null, null, [])
                ],
                CancellationToken.None);
            await fixture.ViewModel.SaveCalendarEventCommand.ExecuteAsync(null);
            fixture.Layout();
            Assert.False(fixture.ViewModel.CanEditCalendarFields);
            Assert.True(fixture.ViewModel.CanDiscardCalendarEdit);
            Assert.Contains("held", fixture.ViewModel.CalendarMutationStatus, StringComparison.OrdinalIgnoreCase);

            picker = fixture.FindJumpDatePicker();
            goButton = fixture.FindJumpGoButton();
            picker.SelectedDate = today.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            fixture.Click(goButton);
            await WaitUntilAsync(() =>
                fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                fixture.ViewModel.CalendarWorkspaceDateJump?.DisplayDate == today.ToDateTime(TimeOnly.MinValue));
            fixture.Layout();

            Assert.Equal("Unsaved dirty local edit", fixture.ViewModel.CalendarEditor.Summary);
            Assert.False(fixture.ViewModel.CanEditCalendarFields);
            Assert.True(fixture.ViewModel.CanDiscardCalendarEdit);
            Assert.Contains("held", fixture.ViewModel.CalendarMutationStatus, StringComparison.OrdinalIgnoreCase);

            // 3. Uncertain draft (mutation throws IOException) survives Go intact, along with saved Journal link.
            await fixture.ViewModel.DiscardCalendarEditCommand.ExecuteAsync(null);
            await WaitUntilAsync(() =>
                fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                fixture.ViewModel.CalendarEvents.Any(e => e.Id == "evt-local-edit"));
            fixture.ViewModel.SelectedCalendarEvent = fixture.ViewModel.CalendarEvents.Single(e => e.Id == "evt-local-edit");
            await fixture.ViewModel.EditSelectedCalendarEventCommand.ExecuteAsync(null);
            fixture.ViewModel.CalendarEditor.Summary = "Uncertain mutation draft";
            throwUncertainMutation = true;
            await fixture.ViewModel.SaveCalendarEventCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready);
            fixture.Layout();
            Assert.Contains("unknown", fixture.ViewModel.CalendarMutationStatus, StringComparison.OrdinalIgnoreCase);

            picker = fixture.FindJumpDatePicker();
            goButton = fixture.FindJumpGoButton();
            picker.SelectedDate = targetDate.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            fixture.Click(goButton);
            await WaitUntilAsync(() =>
                fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                fixture.ViewModel.CalendarWorkspaceDateJump?.DisplayDate == targetDate.ToDateTime(TimeOnly.MinValue));
            fixture.Layout();

            Assert.Equal("Uncertain mutation draft", fixture.ViewModel.CalendarEditor.Summary);
            Assert.Contains("unknown", fixture.ViewModel.CalendarMutationStatus, StringComparison.OrdinalIgnoreCase);
            var preservedNote = await journalStore.GetJournalEntryAsync(note.Entry.Id, CancellationToken.None);
            Assert.NotNull(preservedNote);
            Assert.Single(preservedNote!.Links, link => link.Source is JournalCalendarReference);

            var closeFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DisposeAsync().AsTask());
            Assert.Contains("Calendar draft recovery is unavailable", closeFailure.Message, StringComparison.Ordinal);
        }
        finally
        {
            await fixture.CleanupFilesOnlyAsync();
        }
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_equal_aba_reentrant_revocation_and_preview_template_observation_stability()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        TaskCompletionSource<bool>? slowGoEntered = null;
        TaskCompletionSource<bool>? releaseSlowGo = null;
        var blockNextRead = false;
        var readCount = 0;

        try
        {
            var englishUs = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentCulture = englishUs;
            CultureInfo.DefaultThreadCurrentUICulture = englishUs;
            CultureInfo.CurrentCulture = englishUs;
            CultureInfo.CurrentUICulture = englishUs;

            await using var fixture = await CalendarNavFixture.CreateWithProxyAsync(
                onReadSources: async (inner, scope, limits, token) =>
                {
                    Interlocked.Increment(ref readCount);
                    if (blockNextRead)
                    {
                        blockNextRead = false;
                        slowGoEntered?.TrySetResult(true);
                        await releaseSlowGo!.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                        return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, CancellationToken.None);
                    }
                    return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, token);
                });

            var today = DateOnly.FromDateTime(DateTime.Now);
            var targetA = today.AddDays(40);
            var targetB = targetA.AddDays(1);
            var todayStart = LocalCivilNoonUtc(today);
            var targetAStart = LocalCivilNoonUtc(targetA);
            var targetBStart = LocalCivilNoonUtc(targetB);

            await fixture.Store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent("evt-g4-a", null, "Today item A", todayStart, todayStart.AddHours(1), null, null, []),
                    new CalendarEvent("evt-g4-b", null, "Today item B", todayStart.AddHours(2), todayStart.AddHours(3), null, null, []),
                    new CalendarEvent("evt-target-a", null, "Target A slow event", targetAStart, targetAStart.AddHours(1), null, null, []),
                    new CalendarEvent("evt-target-b", null, "Target B winner event", targetBStart, targetBStart.AddHours(1), null, null, [])
                ],
                CancellationToken.None);

            await fixture.OpenCalendarDayAsync();
            var vm = fixture.ViewModel;

            // Group04: Preview selection, template republish, and localization republish retain identical rows and ObservedAt.
            var initialRows = vm.CalendarEvents.ToArray();
            var initialObservedAt = GetCalendarWorkspaceObservedAt(vm);
            var readsBeforePreview = Volatile.Read(ref readCount);

            vm.SelectedCalendarEvent = initialRows[0];
            vm.SelectedCalendarEvent = initialRows[1];
            Assert.Equal(2, vm.CalendarEvents.Count);
            Assert.Same(initialRows[0], vm.CalendarEvents[0]);
            Assert.Same(initialRows[1], vm.CalendarEvents[1]);
            Assert.Equal(initialObservedAt, GetCalendarWorkspaceObservedAt(vm));
            Assert.Equal(readsBeforePreview, Volatile.Read(ref readCount));

            fixture.FindCalendarWorkspaceView().RefreshCalendarWorkspacePresentation();
            fixture.Layout();
            Assert.Same(initialRows[0], vm.CalendarEvents[0]);
            Assert.Equal(initialObservedAt, GetCalendarWorkspaceObservedAt(vm));
            Assert.Equal(readsBeforePreview, Volatile.Read(ref readCount));

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            vm.UseSystemInterfaceLanguageCommand.Execute(null);
            Assert.Same(initialRows[0], vm.CalendarEvents[0]);
            Assert.Equal(initialObservedAt, GetCalendarWorkspaceObservedAt(vm));
            Assert.Equal(readsBeforePreview, Volatile.Read(ref readCount));

            vm.UseEnglishInterfaceLanguageCommand.Execute(null);
            Assert.Equal(initialObservedAt, GetCalendarWorkspaceObservedAt(vm));

            // Equal companion/navigation setter intents invalidate proposal and observation cleanly.
            var proposalAfterPane = vm.CalendarWorkspaceDateJump!;
            Assert.True(proposalAfterPane.IsCurrent);
            vm.SelectedCompanionItem = vm.SelectedCompanionItem; // Equal null setter!
            Assert.False(proposalAfterPane.IsCurrent);
            Assert.False(proposalAfterPane.CanGo);
            Assert.Null(vm.CalendarWorkspaceDateJump);
            Assert.Null(vm.CalendarWorkspaceOccurrenceObservation);

            await fixture.OpenCalendarDayAsync();
            var proposalAfterNav = vm.CalendarWorkspaceDateJump!;
            vm.SelectedNavigationItem = vm.SelectedNavigationItem; // Equal nav setter!
            Assert.False(proposalAfterNav.IsCurrent);
            Assert.False(vm.JumpCalendarWorkspaceDateCommand.CanExecute(proposalAfterNav));
            Assert.Null(vm.CalendarWorkspaceDateJump);

            // A -> B -> A navigation revokes old proposal.
            await fixture.OpenCalendarDayAsync();
            var proposalBeforeAba = vm.CalendarWorkspaceDateJump!;
            vm.OpenMailWorkspaceCommand.Execute(null);
            fixture.Layout();
            await fixture.OpenCalendarDayAsync();
            Assert.False(proposalBeforeAba.IsCurrent);
            Assert.False(vm.JumpCalendarWorkspaceDateCommand.CanExecute(proposalBeforeAba));

            // Reentrant alias notification stops remaining observation property notifications on equal setter.
            var aliasReentered = false;
            var aliasNotifiedRefreshIntent = false;
            PropertyChangedEventHandler aliasStopper = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.CalendarWorkspaceOccurrenceObservation) && !aliasReentered)
                {
                    aliasReentered = true;
                    vm.SelectedCompanionItem = vm.SelectedCompanionItem;
                }
                else if (aliasReentered && args.PropertyName == nameof(MainWindowViewModel.CalendarWorkspaceRefreshIntent))
                {
                    aliasNotifiedRefreshIntent = true;
                }
            };
            vm.PropertyChanged += aliasStopper;
            try
            {
                fixture.FindCalendarWorkspaceView().RefreshCalendarWorkspacePresentation();
                fixture.Layout();
            }
            finally
            {
                vm.PropertyChanged -= aliasStopper;
            }
            Assert.True(aliasReentered);
            Assert.False(aliasNotifiedRefreshIntent);

            // Reentrant Date PropertyChanged stops outer ChangeDate without overwriting newer text.
            await fixture.OpenCalendarDayAsync();
            var picker = fixture.FindJumpDatePicker();
            var goButton = fixture.FindJumpGoButton();
            var currentProposal = vm.CalendarWorkspaceDateJump!;
            var reentrantFired = false;
            PropertyChangedEventHandler reentrantDateHandler = (_, args) =>
            {
                if (args.PropertyName == nameof(CalendarDateJumpProposal.Date) && !reentrantFired)
                {
                    reentrantFired = true;
                    picker.SetCurrentValue(CalendarDatePicker.TextProperty, "reentrant-override");
                }
            };
            currentProposal.PropertyChanged += reentrantDateHandler;
            try
            {
                picker.SelectedDate = targetA.ToDateTime(TimeOnly.MinValue);
                fixture.Layout();
            }
            finally
            {
                currentProposal.PropertyChanged -= reentrantDateHandler;
            }
            Assert.True(reentrantFired);
            Assert.False(currentProposal.CanGo);

            // Slow Go A superseded by B retains B even after slow A unblocks.
            var clearBtn = fixture.FindJumpClearButton();
            fixture.Click(clearBtn);
            fixture.Layout();
            picker.SelectedDate = targetA.ToDateTime(TimeOnly.MinValue);
            fixture.Layout();

            slowGoEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseSlowGo = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            blockNextRead = true;

            fixture.Click(goButton);
            await slowGoEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // While slow Go A is in-flight, supersede via Next-day workspace navigation to targetB.
            var nextAction = vm.CalendarWorkspaceSnapshot?.Next;
            Assert.NotNull(nextAction);
            var targetBTask = vm.NavigateCalendarWorkspaceCommand.ExecuteAsync(nextAction!.Intent);
            releaseSlowGo.TrySetResult(true);
            await targetBTask.WaitAsync(TimeSpan.FromSeconds(10));

            await WaitUntilAsync(() =>
                vm.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                vm.CalendarEvents.Any(e => e.Id == "evt-target-b"));
            fixture.Layout();
            Assert.Equal("Target B winner event", Assert.Single(vm.CalendarEvents).Summary);

            // NewCalendarWorkspaceEventCommand selection revocation stays distinct from preview preservation:
            // during Ready callback before Completion settles, changing SelectedCalendarEvent revokes NewCalendarWorkspaceEvent.
            Task? newEvtTask = null;
            var newAttempted = false;
            PropertyChangedEventHandler readyNewHandler = (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.CalendarWorkspaceSnapshot) &&
                    vm.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                    !newAttempted)
                {
                    newAttempted = true;
                    newEvtTask = vm.NewCalendarWorkspaceEventCommand.ExecuteAsync(vm.CalendarWorkspaceSnapshot);
                    // Mutate selection immediately while NewCalendarWorkspaceEventAsync awaits Completion.Task.
                    vm.SelectedCalendarEvent = vm.CalendarEvents.FirstOrDefault();
                }
            };
            vm.PropertyChanged += readyNewHandler;
            try
            {
                await vm.UseCalendarDayCommand.ExecuteAsync(null);
            }
            finally
            {
                vm.PropertyChanged -= readyNewHandler;
            }
            Assert.True(newAttempted);
            Assert.NotNull(newEvtTask);
            await newEvtTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.CanEditCalendarFields);
            Assert.False(vm.CanSaveCalendarEdit);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentCulture = originalDefaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_cancel_fault_disposal_shutdown_and_ready_before_retirement_debts()
    {
        // Subcase 1: Preview reentry followed by held/faulted reload hides observation and holds error state.
        {
            var returnCorruptedOnNext = false;
            var blockNext = false;
            TaskCompletionSource<bool>? entered = null;
            TaskCompletionSource<bool>? release = null;

            await using var fixture = await CalendarNavFixture.CreateWithProxyAsync(
                onReadSources: async (inner, scope, limits, token) =>
                {
                    if (blockNext)
                    {
                        blockNext = false;
                        entered?.TrySetResult(true);
                        await release!.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    }
                    if (returnCorruptedOnNext)
                    {
                        returnCorruptedOnNext = false;
                        return new CalendarSourceReadResult(
                            CalendarSourceReadStatus.InvalidSource,
                            null,
                            1,
                            CalendarSourceReadFailureReason.InvalidStoredValue);
                    }
                    return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, token);
                });

            var today = DateOnly.FromDateTime(DateTime.Now);
            var start = LocalCivilNoonUtc(today);
            await fixture.Store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent("evt-g6-1", null, "Group06 preview item", start, start.AddHours(1), null, null, [])
                ],
                CancellationToken.None);

            await fixture.OpenCalendarDayAsync();
            var obsContainer = fixture.FindObservationContainer();
            Assert.True(obsContainer.IsEffectivelyVisible);

            // Preview reentry before triggering held reload.
            fixture.ViewModel.SelectedCalendarEvent = Assert.Single(fixture.ViewModel.CalendarEvents);

            entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            blockNext = true;
            returnCorruptedOnNext = true;

            var picker = fixture.FindJumpDatePicker();
            var goButton = fixture.FindJumpGoButton();
            picker.SelectedDate = today.AddDays(5).ToDateTime(TimeOnly.MinValue);
            fixture.Layout();
            fixture.Click(goButton);

            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Layout();
            Assert.True(fixture.ViewModel.IsCalendarLoadingState);
            Assert.Null(fixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
            Assert.False(obsContainer.IsEffectivelyVisible);

            release.TrySetResult(true);
            await WaitUntilAsync(() =>
                fixture.ViewModel.IsCalendarErrorState &&
                fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Error);
            fixture.Layout();

            Assert.True(fixture.ViewModel.CalendarLoading.IsError);
            Assert.Null(fixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
            Assert.False(fixture.ViewModel.HasCalendarWorkspaceOccurrenceObservation);
            Assert.False(obsContainer.IsEffectivelyVisible);
        }

        // Subcase 2: Ready presentation callback fault retains first failure across presentation AND close debt,
        // and blocks any new producer / Ready presentation.
        {
            var fixture = await CalendarNavFixture.CreateWithProxyAsync();
            try
            {
                var faultedOnce = false;
                PropertyChangedEventHandler readyFaultHandler = (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.CalendarWorkspaceOccurrenceObservation) &&
                        fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                        !faultedOnce)
                    {
                        faultedOnce = true;
                        throw new ApplicationException("Simulated Ready presentation fault.");
                    }
                };
                fixture.ViewModel.PropertyChanged += readyFaultHandler;
                try
                {
                    fixture.ViewModel.OpenCalendarCompanionCommand.Execute(null);
                    fixture.Layout();
                    await Assert.ThrowsAsync<ApplicationException>(() =>
                        fixture.ViewModel.UseCalendarDayCommand.ExecuteAsync(null));
                }
                finally
                {
                    fixture.ViewModel.PropertyChanged -= readyFaultHandler;
                }

                Assert.True(faultedOnce);
                Assert.True(fixture.ViewModel.IsCalendarErrorState);
                Assert.Null(fixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
                Assert.False(fixture.ViewModel.HasCalendarWorkspaceDateJump);

                // Subsequent request cannot grant a new producer after retained ownership fault.
                await Assert.ThrowsAsync<ApplicationException>(() =>
                    fixture.ViewModel.UseCalendarAgendaCommand.ExecuteAsync(null));

                // Disposal joins and retains the exact first failure.
                await Assert.ThrowsAsync<ApplicationException>(() => fixture.DisposeAsync().AsTask());
            }
            finally
            {
                await fixture.CleanupFilesOnlyAsync();
            }
        }

        // Subcase 3: Unretired physical query blocks close quiescence until settled, and cancellation + shutdown
        // retain exact close debts without granting a new producer.
        {
            var queryStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseQuery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tokenCanceled = false;
            var interceptNext = false;

            await using var fixture = await CalendarNavFixture.CreateWithProxyAsync(
                onReadSources: async (inner, scope, limits, token) =>
                {
                    if (interceptNext)
                    {
                        interceptNext = false;
                        using var reg = token.Register(() => tokenCanceled = true);
                        queryStarted.TrySetResult(true);
                        await releaseQuery.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                        token.ThrowIfCancellationRequested();
                    }
                    return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, token);
                });

            await fixture.OpenCalendarDayAsync();
            var picker = fixture.FindJumpDatePicker();
            var goButton = fixture.FindJumpGoButton();
            picker.SelectedDate = DateOnly.FromDateTime(DateTime.Now).AddDays(12).ToDateTime(TimeOnly.MinValue);
            fixture.Layout();

            interceptNext = true;
            fixture.Click(goButton);
            await queryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Start shutdown / disposal while the store read has not yet exited: close must remain pending until retirement.
            fixture.ViewModel.PreventStartupWorkRestart();
            Assert.False(fixture.ViewModel.CanOpenCalendarWorkspace);
            Assert.False(fixture.ViewModel.HasCalendarWorkspaceDateJump);
            var disposeTask = fixture.ViewModel.DisposeAsync().AsTask();
            await Task.Delay(40);
            Assert.True(tokenCanceled);
            Assert.False(disposeTask.IsCompleted);

            // Releasing the physical query lets cached close complete cleanly.
            releaseQuery.TrySetResult(true);
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));

            // Cached disposal remains settled on second call.
            await fixture.ViewModel.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task Direct_date_navigation_loading_held_no_template_partial_closed_and_bounded_range_observation()
    {
        // 1. No-template state (View not attached): Snapshot, DateJump, and Observation remain null.
        await using (var noTemplateFixture = await CalendarNavFixture.CreateUnattachedAsync())
        {
            noTemplateFixture.ViewModel.OpenCalendarCompanionCommand.Execute(null);
            await noTemplateFixture.ViewModel.UseCalendarDayCommand.ExecuteAsync(null);
            Assert.Null(noTemplateFixture.ViewModel.CalendarWorkspaceSnapshot);
            Assert.Null(noTemplateFixture.ViewModel.CalendarWorkspaceDateJump);
            Assert.Null(noTemplateFixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
            Assert.False(noTemplateFixture.ViewModel.HasCalendarWorkspaceDateJump);
        }

        // 2. Loading, partial/held, closed/unloaded, mutable CalendarEvents, independent reminders, and bounded future range.
        var blockNextRead = false;
        var returnInvalidPartial = false;
        TaskCompletionSource<bool>? slowEntered = null;
        TaskCompletionSource<bool>? releaseSlow = null;

        await using var fixture = await CalendarNavFixture.CreateWithProxyAsync(
            onReadSources: async (inner, scope, limits, token) =>
            {
                if (blockNextRead)
                {
                    blockNextRead = false;
                    slowEntered?.TrySetResult(true);
                    await releaseSlow!.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
                if (returnInvalidPartial)
                {
                    returnInvalidPartial = false;
                    return new CalendarSourceReadResult(
                        CalendarSourceReadStatus.LimitExceeded,
                        null,
                        5,
                        CalendarSourceReadFailureReason.RowLimit);
                }
                return await inner.ReadCalendarOccurrenceSourcesAsync(scope, limits, token);
            });

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var emptyFutureDay = today.AddDays(30);
        var distantFutureDay = today.AddDays(100);
        var distantPastDay = today.AddDays(-100);

        await fixture.Store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent("evt-g3-reminder", null, "Near reminder event", now.AddDays(3), now.AddDays(3).AddHours(1), null, null, [], ReminderMinutesBefore: 15),
                new CalendarEvent("evt-g3-past", null, "Past bounded event", LocalCivilNoonUtc(distantPastDay), LocalCivilNoonUtc(distantPastDay).AddHours(1), null, null, []),
                new CalendarEvent("evt-g3-future", null, "Distant future target event", LocalCivilNoonUtc(distantFutureDay), LocalCivilNoonUtc(distantFutureDay).AddHours(1), null, null, [])
            ],
            CancellationToken.None);

        await fixture.OpenCalendarDayAsync();
        var obsContainer = fixture.FindObservationContainer();
        var staleProposal = fixture.ViewModel.CalendarWorkspaceDateJump!;
        var staleRefreshIntent = fixture.ViewModel.CalendarWorkspaceRefreshIntent!;

        // Go to emptyFutureDay (+30d): near reminder exists in CalendarReminderAlerts, distant event exists at +100d,
        // yet Day +30 observation reports NO matching event in this view.
        var picker = fixture.FindJumpDatePicker();
        var goButton = fixture.FindJumpGoButton();
        picker.SelectedDate = emptyFutureDay.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        fixture.Click(goButton);

        await WaitUntilAsync(() =>
            fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
            fixture.ViewModel.CalendarWorkspaceDateJump?.DisplayDate == emptyFutureDay.ToDateTime(TimeOnly.MinValue));
        fixture.Layout();

        Assert.NotEmpty(fixture.ViewModel.CalendarReminderAlerts);
        var emptyObs = fixture.ViewModel.CalendarWorkspaceOccurrenceObservation!;
        Assert.NotNull(emptyObs);
        Assert.DoesNotContain("Near reminder event", emptyObs.UpcomingText, StringComparison.Ordinal);
        Assert.DoesNotContain("Distant future target event", emptyObs.UpcomingText, StringComparison.Ordinal);
        Assert.Contains(fixture.ViewModel.ShellLocalization["calendar.workspace.observation-no-next"].Text, emptyObs.UpcomingText, StringComparison.Ordinal);

        // Mutating public CalendarEvents directly does NOT alter immutable Ready observation rows.
        fixture.ViewModel.CalendarEvents.Add(new CalendarEventViewModel(
            new CalendarEvent("evt-mutated", null, "Injected mutable event", now.AddDays(30), now.AddDays(30).AddHours(1), null, null, []),
            now.AddDays(30),
            now.AddDays(30).AddHours(1)));
        var obsAfterPublicMutation = fixture.ViewModel.CalendarWorkspaceOccurrenceObservation!;
        Assert.DoesNotContain("Injected mutable event", obsAfterPublicMutation.UpcomingText, StringComparison.Ordinal);
        Assert.Equal(emptyObs.UpcomingText, obsAfterPublicMutation.UpcomingText);

        // Loading + LimitExceeded partial failure hides observation and invalidates stale proposal/intent.
        slowEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseSlow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        blockNextRead = true;
        returnInvalidPartial = true;

        picker = fixture.FindJumpDatePicker();
        goButton = fixture.FindJumpGoButton();
        picker.SelectedDate = distantFutureDay.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        fixture.Click(goButton);

        await slowEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Layout();
        Assert.Equal(CalendarPresentationState.Loading, fixture.ViewModel.CalendarWorkspaceSnapshot?.State);
        Assert.Null(fixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
        Assert.False(obsContainer.IsEffectivelyVisible);
        Assert.False(staleProposal.IsCurrent);
        Assert.False(fixture.ViewModel.JumpCalendarWorkspaceDateCommand.CanExecute(staleProposal));

        releaseSlow.TrySetResult(true);
        await WaitUntilAsync(() =>
            fixture.ViewModel.IsCalendarErrorState &&
            fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Error);
        fixture.Layout();
        Assert.Null(fixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
        Assert.False(obsContainer.IsEffectivelyVisible);
        Assert.False(fixture.ViewModel.NavigateCalendarWorkspaceCommand.CanExecute(staleRefreshIntent));

        // Recover Ready and jump to distantFutureDay (+100d): observation now reveals distant event.
        await fixture.OpenCalendarDayAsync();
        picker = fixture.FindJumpDatePicker();
        goButton = fixture.FindJumpGoButton();
        picker.SelectedDate = distantFutureDay.ToDateTime(TimeOnly.MinValue);
        fixture.Layout();
        fixture.Click(goButton);

        await WaitUntilAsync(() =>
            fixture.ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
            fixture.ViewModel.CalendarEvents.Any(e => e.Id == "evt-g3-future"));
        fixture.Layout();
        Assert.Contains("Distant future target event", fixture.ViewModel.CalendarEvents.Single().Summary, StringComparison.Ordinal);

        // Navigating away from Calendar clears observation, snapshot, and jump proposal cleanly.
        var activeProposal = fixture.ViewModel.CalendarWorkspaceDateJump!;
        var activeRefresh = fixture.ViewModel.CalendarWorkspaceRefreshIntent!;
        fixture.ViewModel.OpenMailWorkspaceCommand.Execute(null);
        fixture.Layout();
        Assert.False(fixture.ViewModel.IsCalendarWorkspaceVisible);
        Assert.Null(fixture.ViewModel.CalendarWorkspaceSnapshot);
        Assert.Null(fixture.ViewModel.CalendarWorkspaceOccurrenceObservation);
        Assert.Null(fixture.ViewModel.CalendarWorkspaceDateJump);
        Assert.False(activeProposal.IsCurrent);
        Assert.False(fixture.ViewModel.JumpCalendarWorkspaceDateCommand.CanExecute(activeProposal));
        Assert.False(fixture.ViewModel.NavigateCalendarWorkspaceCommand.CanExecute(activeRefresh));
    }

    private static DateTimeOffset LocalCivilNoonUtc(DateOnly date)
    {
        var clock = date.ToDateTime(new TimeOnly(12, 0));
        return new DateTimeOffset(clock, TimeZoneInfo.Local.GetUtcOffset(clock)).ToUniversalTime();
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

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? detail = null)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.True(condition(), detail is null
            ? "The expected Calendar navigation state did not settle within ten seconds."
            : "The expected Calendar navigation state did not settle within ten seconds: " + detail());
        Dispatcher.UIThread.RunJobs();
    }

    public interface ICalendarNavCompositeStore :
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

    public class CalendarNavStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources;
        private Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, Task<LocalCalendarMutationResult>>? onApplyMutation;

        public static ICalendarNavCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources,
            Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, Task<LocalCalendarMutationResult>>? onApplyMutation)
        {
            var wrapped = Create<ICalendarNavCompositeStore, CalendarNavStoreProxy>();
            var proxy = (CalendarNavStoreProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.onReadSources = onReadSources;
            proxy.onApplyMutation = onApplyMutation;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IPersonalInformationService.ReadCalendarOccurrenceSourcesAsync) &&
                onReadSources is not null &&
                args is [CalendarOccurrenceSourceScope scope, CalendarSourceReadLimits limits, CancellationToken readToken])
            {
                return onReadSources(inner, scope, limits, readToken);
            }

            if (targetMethod.Name == nameof(IPersonalInformationService.ApplyLocalCalendarMutationAsync) &&
                onApplyMutation is not null &&
                args is [LocalCalendarMutationRequest request, CancellationToken mutationToken])
            {
                return onApplyMutation(inner, request, mutationToken);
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

    private sealed class CalendarNavFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        private int disposed;
        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public MainWindow? View { get; }
        public Window? Window { get; }

        private CalendarNavFixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel vm,
            ILocalMailStore store,
            bool attachWindow)
        {
            this.root = root;
            this.services = services;
            ViewModel = vm;
            Store = store;
            if (attachWindow)
            {
                View = new MainWindow { DataContext = vm };
                Window = new Window { Width = 1440, Height = 900, Content = View };
                Window.Show();
                Layout();
            }
        }

        public static Task<CalendarNavFixture> CreateAsync() =>
            CreateCoreAsync(attachWindow: true, onReadSources: null, onApplyMutation: null, useProxy: false);

        public static Task<CalendarNavFixture> CreateUnattachedAsync() =>
            CreateCoreAsync(attachWindow: false, onReadSources: null, onApplyMutation: null, useProxy: false);

        public static Task<CalendarNavFixture> CreateWithProxyAsync(
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources = null,
            Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, Task<LocalCalendarMutationResult>>? onApplyMutation = null) =>
            CreateCoreAsync(attachWindow: true, onReadSources: onReadSources, onApplyMutation: onApplyMutation, useProxy: true);

        private static async Task<CalendarNavFixture> CreateCoreAsync(
            bool attachWindow,
            Func<IPersonalInformationService, CalendarOccurrenceSourceScope, CalendarSourceReadLimits, CancellationToken, Task<CalendarSourceReadResult>>? onReadSources,
            Func<IPersonalInformationService, LocalCalendarMutationRequest, CancellationToken, Task<LocalCalendarMutationResult>>? onApplyMutation,
            bool useProxy)
        {
            var root = Directory.CreateTempSubdirectory("tapal-cal-nav-interaction-").FullName;
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await innerStore.InitializeAsync(CancellationToken.None);

            MainWindowViewModel vm;
            if (useProxy)
            {
                var wrapped = CalendarNavStoreProxy.Wrap(innerStore, onReadSources, onApplyMutation);
                var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
                vm = CreateViewModel(services, wrapped, actorBinding);
            }
            else
            {
                vm = services.GetRequiredService<MainWindowViewModel>();
            }

            await vm.InitializeAsync();
            if (vm.IsFirstRunOnboardingActive)
            {
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            }
            var fixture = new CalendarNavFixture(root, services, vm, innerStore, attachWindow);
            await Task.Yield();
            fixture.Layout();
            return fixture;
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ICalendarNavCompositeStore store,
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
                localTaskStore: services.GetRequiredService<ILocalTaskStore>(),
                attachmentMemoryService: store,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actorBinding);

        public Task OpenCalendarDayAsync() => OpenCalendarModeAsync(CalendarViewMode.Day);

        public async Task RecoverToTodayAsync(CalendarViewMode mode)
        {
            if (ViewModel.CalendarWorkspaceSnapshot?.Today is { } todayAction)
            {
                await ViewModel.NavigateCalendarWorkspaceCommand.ExecuteAsync(todayAction.Intent);
                await WaitUntilAsync(() => ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready);
            }

            await OpenCalendarModeAsync(mode);
        }

        public async Task OpenCalendarModeAsync(CalendarViewMode mode)
        {
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            Layout();
            var command = mode switch
            {
                CalendarViewMode.Agenda => ViewModel.UseCalendarAgendaCommand,
                CalendarViewMode.Day => ViewModel.UseCalendarDayCommand,
                CalendarViewMode.Week => ViewModel.UseCalendarWeekCommand,
                CalendarViewMode.Month => ViewModel.UseCalendarMonthCommand,
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
            await command.ExecuteAsync(null);
            await WaitUntilAsync(() =>
                ViewModel.IsCalendarWorkspaceVisible &&
                ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                ViewModel.HasCalendarWorkspaceDateJump,
                () => $"Vis={ViewModel.IsCalendarWorkspaceVisible}, State={ViewModel.CalendarWorkspaceSnapshot?.State}, HasJump={ViewModel.HasCalendarWorkspaceDateJump}, Err={ViewModel.IsCalendarErrorState}, Loading={ViewModel.IsCalendarLoadingState}, CurrentCulture={CultureInfo.CurrentCulture.Name}, DefaultThreadCulture={CultureInfo.DefaultThreadCurrentCulture?.Name}");
            Layout();
        }

        public CalendarWorkspaceView FindCalendarWorkspaceView() =>
            Assert.Single(
                View!.GetVisualDescendants().OfType<CalendarWorkspaceView>(),
                view => view.IsEffectivelyVisible);

        public CalendarDatePicker FindJumpDatePicker() =>
            Assert.Single(
                View!.GetVisualDescendants().OfType<CalendarDatePicker>(),
                picker => picker.Name == "CalendarJumpDatePicker" && picker.IsEffectivelyVisible);

        public Button FindJumpGoButton() =>
            Assert.Single(
                View!.GetVisualDescendants().OfType<Button>(),
                button => button.Name == "CalendarJumpGoButton" && button.IsEffectivelyVisible);

        public Button FindJumpClearButton() =>
            Assert.Single(
                View!.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.DataContext, ViewModel.CalendarWorkspaceDateJump) &&
                          button.Name != "CalendarJumpGoButton" &&
                          Equals(button.Content, ViewModel.CalendarWorkspaceDateJump?.ClearLabel) &&
                          button.IsEffectivelyVisible);

        public Border FindObservationContainer()
        {
            var panel = Assert.Single(
                View!.GetVisualDescendants().OfType<StackPanel>(),
                candidate => candidate.DataContext is CalendarWorkspaceOccurrencePresentation && candidate.IsEffectivelyVisible);
            return Assert.IsType<Border>(panel.Parent);
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window?.UpdateLayout();
        }

        public void Click(Control control)
        {
            Layout();
            Assert.NotNull(Window);
            var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window!);
            Assert.NotNull(center);
            Window!.MouseDown(center.Value, MouseButton.Left);
            Window.MouseUp(center.Value, MouseButton.Left);
            Layout();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (ViewModel.DiscardCalendarEditCommand.CanExecute(null))
                {
                    await ViewModel.DiscardCalendarEditCommand.ExecuteAsync(null);
                }

                Window?.Close();
                await ViewModel.DisposeAsync();
            }
            finally
            {
                await services.DisposeAsync();
                try { Directory.Delete(root, true); }
                catch (IOException) { }
            }
        }

        public async Task CleanupFilesOnlyAsync()
        {
            Window?.Close();
            await services.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }
}
