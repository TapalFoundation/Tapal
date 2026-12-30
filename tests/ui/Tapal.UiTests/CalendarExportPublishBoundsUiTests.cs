// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.UiTests;

/// <summary>
/// UI/ViewModel consumer tests for bounded public calendar export via MainWindowViewModel.CaptureCalendarSaveDocumentAsync (L1909).
/// </summary>
public sealed class CalendarExportPublishBoundsUiTests
{
    [Fact]
    public async Task CaptureCalendarSaveDocumentAsync_enforces_publish_attendee_and_reminder_bounds_with_path_free_status()
    {
        var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-cal-export-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDirectory);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            services = AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform);

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            if (vm.IsFirstRunOnboardingActive)
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.OpenCalendarCompanionCommand.Execute(null);

            var overAttendees = Enumerable.Range(0, IcsCalendarService.MaximumPublishAttendees + 1)
                .Select(i => $"attendee{i}@example.com")
                .ToArray();
            var start = new DateTimeOffset(2026, 10, 21, 9, 0, 0, TimeSpan.Zero);
            var end = start.AddHours(1);

            vm.SelectedCalendarEvent = new CalendarEventViewModel(
                new CalendarEvent(
                    Id: "evt-export-bound-1",
                    ExternalUid: "uid-export-bound-1",
                    Summary: "Launch Review 🚀",
                    StartsAt: start,
                    EndsAt: end,
                    Location: "Room B",
                    OrganizerEmail: "org@example.com",
                    AttendeeEmails: overAttendees,
                    ReminderMinutesBefore: 15,
                    TimeZoneId: "UTC",
                    AvailabilityStatus: "Busy",
                    SourceAccountId: "acct-1"),
                start,
                end);

            var rejectedDoc = await vm.CaptureCalendarSaveDocumentAsync(
                CalendarExportDocumentKind.Publish,
                CalendarInviteResponse.Accept,
                CancellationToken.None);
            Assert.Null(rejectedDoc);
            Assert.Contains("limits", vm.CalendarSaveStatus, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(rootDirectory, vm.CalendarSaveStatus, StringComparison.Ordinal);

            // Within bounds: captures valid complete ICS copy and reports Saved outcome cleanly.
            vm.SelectedCalendarEvent = new CalendarEventViewModel(
                new CalendarEvent(
                    Id: "evt-export-bound-2",
                    ExternalUid: "uid-export-bound-2",
                    Summary: "Launch Review 🚀",
                    StartsAt: start,
                    EndsAt: end,
                    Location: "Room B",
                    OrganizerEmail: "org@example.com",
                    AttendeeEmails: ["valid@example.com"],
                    ReminderMinutesBefore: 15,
                    TimeZoneId: "America/New_York",
                    AvailabilityStatus: "Busy",
                    SourceAccountId: "acct-1"),
                start,
                end);

            using var validDoc = await vm.CaptureCalendarSaveDocumentAsync(
                CalendarExportDocumentKind.Publish,
                CalendarInviteResponse.Accept,
                CancellationToken.None);
            Assert.NotNull(validDoc);
            Assert.EndsWith(".ics", validDoc!.SuggestedFileName, StringComparison.OrdinalIgnoreCase);
            vm.ReportCalendarSaveResult(CalendarSaveOutcome.Saved, validDoc.SourceOperationId);
            Assert.Contains("No invitation or reply was sent", vm.CalendarSaveStatus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (vm is not null)
                await vm.DisposeAsync();
            if (services is not null)
                await services.DisposeAsync();
            try
            {
                if (Directory.Exists(rootDirectory))
                    Directory.Delete(rootDirectory, recursive: true);
            }
            catch
            {
            }
        }
    }
}
