// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Xunit;

namespace Tapal.UiTests;

public sealed class CalendarSelectedSummaryEndTests
{
    [Fact]
    public async Task Calendar_selected_summary_labels_past_and_future_selection_without_claiming_next()
    {
        await SelectedSummaryFixture.RunAsync(async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            var now = DateTimeOffset.UtcNow;

            var pastEvent = new CalendarEvent(
                "evt-sel-past",
                "uid-sel-past",
                "Past finance retro",
                now.AddHours(-4),
                now.AddHours(-3),
                "Room 1",
                "host@example.com",
                ["team@example.com"]);
            var futureEvent = new CalendarEvent(
                "evt-sel-future",
                "uid-sel-future",
                "Future launch readiness",
                now.AddHours(3),
                now.AddHours(4),
                "Room 2",
                "host@example.com",
                ["team@example.com"]);

            await store.UpsertCalendarEventsAsync([pastEvent, futureEvent], CancellationToken.None);

            await fixture.OnActorAsync(async () =>
            {
                await fixture.OpenCalendarAgendaReadyAsync();

                Assert.Equal(2, viewModel.CalendarEvents.Count);
                var rangeBefore = viewModel.CalendarRangeLabel;
                var obsBefore = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.NotNull(obsBefore);

                viewModel.NewCalendarEventCommand.Execute(null);
                viewModel.CalendarEditor.Summary = "Unsaved calendar draft summary";

                var pastRow = viewModel.CalendarEvents.Single(item => item.Id == "evt-sel-past");
                var futureRow = viewModel.CalendarEvents.Single(item => item.Id == "evt-sel-future");

                viewModel.SelectedCalendarEvent = pastRow;
                Assert.Contains("Selected: ", viewModel.CalendarCompanionSummary, StringComparison.Ordinal);
                Assert.Contains("Past finance retro", viewModel.CalendarCompanionSummary, StringComparison.Ordinal);
                Assert.DoesNotContain("Next:", viewModel.CalendarCompanionSummary, StringComparison.Ordinal);
                Assert.Contains("Future launch readiness", viewModel.CalendarWorkspaceOccurrenceObservation!.UpcomingText, StringComparison.Ordinal);

                viewModel.SelectedCalendarEvent = futureRow;
                Assert.Contains("Selected: ", viewModel.CalendarCompanionSummary, StringComparison.Ordinal);
                Assert.Contains("Future launch readiness", viewModel.CalendarCompanionSummary, StringComparison.Ordinal);
                Assert.DoesNotContain("Next:", viewModel.CalendarCompanionSummary, StringComparison.Ordinal);

                Assert.Equal(rangeBefore, viewModel.CalendarRangeLabel);
                Assert.Equal(2, viewModel.CalendarEvents.Count);
                Assert.Equal("Unsaved calendar draft summary", viewModel.CalendarEditor.Summary);
                Assert.Equal(obsBefore!.UpcomingText, viewModel.CalendarWorkspaceOccurrenceObservation!.UpcomingText);
            });
        });
    }

    [Fact]
    public async Task Calendar_selected_summary_and_observation_refresh_on_language_change_isolation_and_debt_replay()
    {
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            await SelectedSummaryFixture.RunAsync(async fixture =>
            {
                var viewModel = fixture.ViewModel;
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                var now = DateTimeOffset.UtcNow;
                var rtlTitle = "\u200Fتقرير المراجعة العام\u200E " + new string('ש', 80);

                await store.UpsertCalendarEventsAsync(
                    [
                        new CalendarEvent(
                            "evt-rtl-future",
                            "uid-rtl-future",
                            rtlTitle,
                            now.AddHours(2),
                            now.AddHours(3),
                            null,
                            null,
                            [])
                    ],
                    CancellationToken.None);

                await fixture.OnActorAsync(async () =>
                {
                    await fixture.OpenCalendarAgendaReadyAsync();

                    var rtlRow = Assert.Single(viewModel.CalendarEvents);
                    viewModel.SelectedCalendarEvent = rtlRow;

                    var isolated = LanguageTags.IsolateDisplaySegment(rtlTitle);
                    Assert.Contains(isolated, viewModel.CalendarCompanionSummary, StringComparison.Ordinal);
                    Assert.Contains(isolated, viewModel.CalendarWorkspaceOccurrenceObservation!.UpcomingText, StringComparison.Ordinal);

                    var changedProps = new List<string>();
                    PropertyChangedEventHandler recorder = (_, args) =>
                    {
                        if (args.PropertyName is not null)
                        {
                            changedProps.Add(args.PropertyName);
                        }
                    };
                    viewModel.PropertyChanged += recorder;
                    try
                    {
                        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
                        Assert.True(viewModel.UseSystemInterfaceLanguageCommand.CanExecute(null));
                        viewModel.UseSystemInterfaceLanguageCommand.Execute(null);

                        Assert.True(viewModel.ShellLocalization.UsesSystem);
                        Assert.Contains(nameof(viewModel.CalendarCompanionSummary), changedProps);
                        Assert.Contains(nameof(viewModel.CalendarWorkspaceOccurrenceObservation), changedProps);

                        changedProps.Clear();
                        viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                        Assert.True(viewModel.ShellLocalization.UsesEnglish);
                        Assert.Contains(nameof(viewModel.CalendarCompanionSummary), changedProps);
                        Assert.Contains(nameof(viewModel.CalendarWorkspaceOccurrenceObservation), changedProps);
                    }
                    finally
                    {
                        viewModel.PropertyChanged -= recorder;
                    }

                    // Reentrant ABA language switch: outer "fr-FR" loop must stop once inner "en" runs.
                    var observedLocalesAtObsChange = new List<bool>();
                    var reentered = false;
                    PropertyChangedEventHandler reentrantHandler = (_, args) =>
                    {
                        if (args.PropertyName == nameof(viewModel.CalendarCompanionSummary) && !reentered)
                        {
                            reentered = true;
                            viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                        }
                        else if (args.PropertyName == nameof(viewModel.CalendarWorkspaceOccurrenceObservation))
                        {
                            observedLocalesAtObsChange.Add(viewModel.ShellLocalization.UsesEnglish);
                        }
                    };
                    viewModel.PropertyChanged += reentrantHandler;
                    try
                    {
                        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
                        viewModel.UseSystemInterfaceLanguageCommand.Execute(null);
                    }
                    finally
                    {
                        viewModel.PropertyChanged -= reentrantHandler;
                    }

                    Assert.True(reentered);
                    Assert.True(viewModel.ShellLocalization.UsesEnglish);
                    Assert.All(observedLocalesAtObsChange, usesEnglish => Assert.True(usesEnglish));

                    // Fault during localization alias notification retains language debt and replays safely on next appearance save.
                    var faultedOnce = false;
                    PropertyChangedEventHandler faultyHandler = (_, args) =>
                    {
                        if (args.PropertyName == nameof(viewModel.CalendarCompanionSummary) && !faultedOnce)
                        {
                            faultedOnce = true;
                            throw new InvalidOperationException("Simulated alias notification fault.");
                        }
                    };
                    viewModel.PropertyChanged += faultyHandler;
                    try
                    {
                        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
                        viewModel.UseSystemInterfaceLanguageCommand.Execute(null);
                    }
                    finally
                    {
                        viewModel.PropertyChanged -= faultyHandler;
                    }

                    Assert.True(faultedOnce);
                    Assert.False(viewModel.CanChangeInterfaceLanguage);

                    var replayedSummary = false;
                    var replayedObservation = false;
                    PropertyChangedEventHandler replayObserver = (_, args) =>
                    {
                        if (args.PropertyName == nameof(viewModel.CalendarCompanionSummary)) replayedSummary = true;
                        if (args.PropertyName == nameof(viewModel.CalendarWorkspaceOccurrenceObservation)) replayedObservation = true;
                    };
                    viewModel.PropertyChanged += replayObserver;
                    try
                    {
                        viewModel.SelectedThemeMode = ThemeMode.Dark;
                    }
                    finally
                    {
                        // Leave subscribed until debt replay settles.
                    }

                    var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                    while (!viewModel.CanChangeInterfaceLanguage && DateTimeOffset.UtcNow < deadline)
                    {
                        await Task.Delay(25);
                    }
                    viewModel.PropertyChanged -= replayObserver;

                    Assert.True(viewModel.CanChangeInterfaceLanguage);
                    Assert.True(replayedSummary);
                    Assert.True(replayedObservation);
                });
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task Calendar_language_equal_reentry_observation_fault_debt_and_indexed_formatter_isolation()
    {
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            await SelectedSummaryFixture.RunAsync(async fixture =>
            {
                var viewModel = fixture.ViewModel;
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                var now = DateTimeOffset.UtcNow;
                var indexedRtlTitle = "\u200F{0} تقرير {1} المراجعة\u200E " + new string('ש', 40);

                await store.UpsertCalendarEventsAsync(
                    [
                        new CalendarEvent(
                            "evt-indexed-rtl",
                            "uid-indexed-rtl",
                            indexedRtlTitle,
                            now.AddHours(2),
                            now.AddHours(3),
                            null,
                            null,
                            [])
                    ],
                    CancellationToken.None);

                await fixture.OnActorAsync(async () =>
                {
                    await fixture.OpenCalendarAgendaReadyAsync();

                    var row = Assert.Single(viewModel.CalendarEvents);
                    viewModel.SelectedCalendarEvent = row;

                    var isolated = LanguageTags.IsolateDisplaySegment(indexedRtlTitle);
                    Assert.Contains(isolated, viewModel.CalendarCompanionSummary, StringComparison.Ordinal);
                    Assert.Contains(isolated, viewModel.CalendarWorkspaceOccurrenceObservation!.UpcomingText, StringComparison.Ordinal);

                    // Switch explicitly to English first.
                    viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                    Assert.True(viewModel.ShellLocalization.UsesEnglish);

                    // Equal-language reentry inside PropertyChanging stops outer stale callbacks cleanly.
                    var changingReentered = false;
                    var observationCountAfterChanging = 0;
                    PropertyChangingEventHandler changingReentry = (_, args) =>
                    {
                        if (args.PropertyName == nameof(viewModel.ShellLocalization) && !changingReentered)
                        {
                            changingReentered = true;
                            viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                        }
                    };
                    PropertyChangedEventHandler changingObserver = (_, args) =>
                    {
                        if (args.PropertyName == nameof(viewModel.CalendarWorkspaceOccurrenceObservation))
                        {
                            observationCountAfterChanging++;
                            Assert.True(viewModel.ShellLocalization.UsesEnglish);
                        }
                    };
                    viewModel.PropertyChanging += changingReentry;
                    viewModel.PropertyChanged += changingObserver;
                    try
                    {
                        viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                    }
                    finally
                    {
                        viewModel.PropertyChanging -= changingReentry;
                        viewModel.PropertyChanged -= changingObserver;
                    }

                    Assert.True(changingReentered);
                    Assert.True(viewModel.ShellLocalization.UsesEnglish);
                    Assert.Equal(1, observationCountAfterChanging);

                    // Equal-language reentry inside PropertyChanged stops outer stale alias callbacks cleanly.
                    var changedReentered = false;
                    var observationCountAfterChanged = 0;
                    PropertyChangedEventHandler changedReentry = (_, args) =>
                    {
                        if (args.PropertyName == nameof(viewModel.CalendarCompanionSummary) && !changedReentered)
                        {
                            changedReentered = true;
                            viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                        }
                        else if (args.PropertyName == nameof(viewModel.CalendarWorkspaceOccurrenceObservation))
                        {
                            observationCountAfterChanged++;
                            Assert.True(viewModel.ShellLocalization.UsesEnglish);
                        }
                    };
                    viewModel.PropertyChanged += changedReentry;
                    try
                    {
                        viewModel.UseEnglishInterfaceLanguageCommand.Execute(null);
                    }
                    finally
                    {
                        viewModel.PropertyChanged -= changedReentry;
                    }

                    Assert.True(changedReentered);
                    Assert.True(viewModel.ShellLocalization.UsesEnglish);
                    Assert.Equal(1, observationCountAfterChanged);

                    // Throwing directly when CalendarWorkspaceOccurrenceObservation notifies retains language debt
                    // and replays both CalendarCompanionSummary and CalendarWorkspaceOccurrenceObservation on Theme save.
                    var faultedOnce = false;
                    PropertyChangedEventHandler observationFaultHandler = (_, args) =>
                    {
                        if (args.PropertyName == nameof(viewModel.CalendarWorkspaceOccurrenceObservation) && !faultedOnce)
                        {
                            faultedOnce = true;
                            throw new InvalidOperationException("Simulated CalendarWorkspaceOccurrenceObservation notification fault.");
                        }
                    };
                    viewModel.PropertyChanged += observationFaultHandler;
                    try
                    {
                        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
                        viewModel.UseSystemInterfaceLanguageCommand.Execute(null);
                    }
                    finally
                    {
                        viewModel.PropertyChanged -= observationFaultHandler;
                    }

                    Assert.True(faultedOnce);
                    Assert.False(viewModel.CanChangeInterfaceLanguage);

                    var replayedSummary = false;
                    var replayedObservation = false;
                    PropertyChangedEventHandler replayObserver = (_, args) =>
                    {
                        if (args.PropertyName == nameof(viewModel.CalendarCompanionSummary))
                        {
                            replayedSummary = true;
                        }
                        if (args.PropertyName == nameof(viewModel.CalendarWorkspaceOccurrenceObservation))
                        {
                            replayedObservation = true;
                        }
                    };
                    viewModel.PropertyChanged += replayObserver;
                    try
                    {
                        viewModel.SelectedThemeMode = ThemeMode.Dark;
                    }
                    finally
                    {
                        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                        while (!viewModel.CanChangeInterfaceLanguage && DateTimeOffset.UtcNow < deadline)
                        {
                            await Task.Delay(25);
                        }
                        viewModel.PropertyChanged -= replayObserver;
                    }

                    Assert.True(viewModel.CanChangeInterfaceLanguage);
                    Assert.True(replayedSummary);
                    Assert.True(replayedObservation);
                    Assert.Contains(isolated, viewModel.CalendarCompanionSummary, StringComparison.Ordinal);
                    Assert.Contains(isolated, viewModel.CalendarWorkspaceOccurrenceObservation!.UpcomingText, StringComparison.Ordinal);
                });
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }

    private sealed class SelectedSummaryFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;

        private SelectedSummaryFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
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

        public static async Task RunAsync(Func<SelectedSummaryFixture, Task> body)
        {
            await using var fixture = await CreateAsync();
            await body(fixture);
        }

        private static async Task<SelectedSummaryFixture> CreateAsync()
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-cal-sel-end-{Guid.NewGuid():N}");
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

            return new SelectedSummaryFixture(rootDirectory, services, viewModel);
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
}
