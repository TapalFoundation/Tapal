// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave40CalendarMonthAdoptionTests
{
    [Fact]
    public async Task Month_view_adopts_CalendarMonthPresencePresentation_with_full_selected_day_group_and_empty_day()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(AppContext.BaseDirectory, ".w40-scratch", $"tapal-w40-cal-month-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var platform = new LocalDevelopmentPlatformServices(root, false, false);
        ServiceProvider services = null!;
        MainWindowViewModel vm = null!;
        try
        {
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                services = AppCompositionRoot.Build(
                    root,
                    prefersReducedMotion: false,
                    prefersDarkTheme: false,
                    platformServices: platform,
                    liveUiPresentationActor: true);
                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
                if (vm.IsFirstRunOnboardingActive)
                {
                    await vm.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });

            var today = DateOnly.FromDateTime(DateTime.Now);
            var targetDay = new DateOnly(today.Year, today.Month, 10);
            var emptyDay = new DateOnly(today.Year, today.Month, 12);
            var store = services.GetRequiredService<ILocalMailStore>();
            var events = Enumerable.Range(1, 3).Select(i =>
            {
                var localStart = targetDay.ToDateTime(new TimeOnly(8 + i, 0));
                var startOffset = new DateTimeOffset(localStart, TimeZoneInfo.Local.GetUtcOffset(localStart));
                return new CalendarEvent(
                    $"evt-w40-m-{i}",
                    $"uid-w40-m-{i}",
                    $"Month Sync {i}",
                    startOffset,
                    startOffset.AddMinutes(45),
                    "Room A",
                    "host@example.com",
                    ["team@example.com"]);
            }).ToArray();
            await store.UpsertCalendarEventsAsync(events, CancellationToken.None);

            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                var template = new DummyCalendarTemplate();
                vm.OpenCalendarCompanionCommand.Execute(null);
                vm.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
                await vm.UseCalendarMonthCommand.ExecuteAsync(null);

                var snapshot = vm.CalendarWorkspaceSnapshot;
                Assert.NotNull(snapshot);
                Assert.Equal(CalendarPresentationState.Ready, snapshot!.State);
                Assert.Equal(CalendarPresentationMode.Month, snapshot.Mode);
                Assert.NotNull(snapshot.MonthPresence);

                var targetMonthDay = snapshot.MonthDays.Single(d => !d.IsBoundaryBlank && d.Date == targetDay);
                Assert.Equal(2, targetMonthDay.PreviewEntries.Count);
                Assert.Equal(1, targetMonthDay.AdditionalEntryCount);

                Assert.NotNull(snapshot.MonthPresence!.SelectMonthDayCommand);
                Assert.True(snapshot.MonthPresence.SelectMonthDayCommand!.CanExecute(targetMonthDay.NavigationIntent));
                snapshot.MonthPresence.SelectMonthDayCommand.Execute(targetMonthDay.NavigationIntent);

                var updated = vm.CalendarWorkspaceSnapshot!;
                Assert.NotNull(updated.MonthPresence?.SelectedDay);
                Assert.Equal(targetDay, updated.MonthPresence!.SelectedDay!.Date);
                Assert.Equal(3, updated.MonthPresence.SelectedDayEntries.Count);
                Assert.Same(updated.MonthPresence.SelectedDay.PreviewEntries[0], updated.MonthPresence.SelectedDayEntries[0]);
                Assert.Same(updated.MonthPresence.SelectedDay.PreviewEntries[1], updated.MonthPresence.SelectedDayEntries[1]);

                var emptyMonthDay = updated.MonthDays.Single(d => !d.IsBoundaryBlank && d.Date == emptyDay);
                updated.MonthPresence.SelectMonthDayCommand!.Execute(emptyMonthDay.NavigationIntent);

                var afterEmpty = vm.CalendarWorkspaceSnapshot!;
                Assert.Equal(emptyDay, afterEmpty.MonthPresence!.SelectedDay!.Date);
                Assert.Empty(afterEmpty.MonthPresence.SelectedDayEntries);
                Assert.False(string.IsNullOrWhiteSpace(afterEmpty.MonthPresence.CompleteEmptyDayLabel));
            });
        }
        finally
        {
            if (vm is not null)
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            }
            if (services is not null)
            {
                await services.DisposeAsync();
            }
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }
}
