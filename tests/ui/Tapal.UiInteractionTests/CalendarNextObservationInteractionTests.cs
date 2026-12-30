// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Xunit;

namespace Tapal.UiInteractionTests;

public sealed class CalendarNextObservationInteractionTests
{
    [AvaloniaFact]
    public async Task CalendarWorkspaceView_exposes_accessible_observation_and_rtl_count_labels()
    {
        await using var fixture = await CalendarObsViewFixture.CreateAsync();
        var anchor = DateTimeOffset.UtcNow;
        var rtlTitle = "\u200Fاجتماع مراجعة التصميم\u200E " + new string('א', 80);

        await fixture.Store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent(
                    "obs-ongoing-1",
                    null,
                    "Ongoing primary review",
                    anchor.AddMinutes(-30),
                    anchor.AddMinutes(30),
                    null,
                    null,
                    [],
                    AvailabilityStatus: "Busy"),
                new CalendarEvent(
                    "obs-ongoing-2",
                    null,
                    "Ongoing secondary sync",
                    anchor.AddMinutes(-20),
                    anchor.AddMinutes(40),
                    null,
                    null,
                    [],
                    AvailabilityStatus: "Transparent"),
                new CalendarEvent(
                    "obs-upcoming-winner",
                    null,
                    rtlTitle,
                    anchor.AddMinutes(45),
                    anchor.AddMinutes(75),
                    null,
                    null,
                    [],
                    AvailabilityStatus: "Transparent"),
                new CalendarEvent(
                    "obs-upcoming-tie",
                    null,
                    "Concurrent upcoming design check",
                    anchor.AddMinutes(45),
                    anchor.AddMinutes(90),
                    null,
                    null,
                    [],
                    AvailabilityStatus: "Busy")
            ],
            CancellationToken.None);

        await fixture.OpenCalendarAgendaReadyAsync();

        var obs = fixture.ViewModel.CalendarWorkspaceOccurrenceObservation;
        Assert.NotNull(obs);

        var container = Assert.Single(
            fixture.View.GetVisualDescendants().OfType<StackPanel>(),
            panel => panel.DataContext is CalendarWorkspaceOccurrencePresentation && panel.IsEffectivelyVisible);
        var helpText = AutomationProperties.GetHelpText(container);
        Assert.False(string.IsNullOrWhiteSpace(helpText));
        Assert.Equal(obs!.HelpText, helpText);

        var grid = Assert.Single(container.GetVisualDescendants().OfType<Grid>());
        var cells = grid.GetVisualDescendants().OfType<TextBlock>().ToArray();

        var ongoingTextBlock = Assert.Single(
            cells,
            tb => Grid.GetRow(tb) == 0 && Grid.GetColumn(tb) == 0);
        Assert.Equal(obs.OngoingText, ongoingTextBlock.Text);
        Assert.Equal(TextTrimming.CharacterEllipsis, ongoingTextBlock.TextTrimming);
        var ongoingName = AutomationProperties.GetName(ongoingTextBlock);
        Assert.False(string.IsNullOrWhiteSpace(ongoingName));
        Assert.Equal(obs.OngoingText, ongoingName);

        var ongoingCountBlock = Assert.Single(
            cells,
            tb => Grid.GetRow(tb) == 0 && Grid.GetColumn(tb) == 1);
        Assert.Equal(obs.OngoingCountLabel, ongoingCountBlock.Text);
        Assert.False(string.IsNullOrWhiteSpace(ongoingCountBlock.Text));
        Assert.Contains("2", ongoingCountBlock.Text, StringComparison.Ordinal);

        var upcomingTextBlock = Assert.Single(
            cells,
            tb => Grid.GetRow(tb) == 1 && Grid.GetColumn(tb) == 0);
        Assert.Equal(obs.UpcomingText, upcomingTextBlock.Text);
        Assert.Equal(TextTrimming.CharacterEllipsis, upcomingTextBlock.TextTrimming);
        var upcomingName = AutomationProperties.GetName(upcomingTextBlock);
        Assert.False(string.IsNullOrWhiteSpace(upcomingName));
        Assert.Equal(obs.UpcomingText, upcomingName);
        Assert.Contains(LanguageTags.IsolateDisplaySegment(rtlTitle), upcomingTextBlock.Text, StringComparison.Ordinal);

        var upcomingCountBlock = Assert.Single(
            cells,
            tb => Grid.GetRow(tb) == 1 && Grid.GetColumn(tb) == 1);
        Assert.Equal(obs.UpcomingCountLabel, upcomingCountBlock.Text);
        Assert.False(string.IsNullOrWhiteSpace(upcomingCountBlock.Text));
        Assert.Contains("2", upcomingCountBlock.Text, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.True(condition(), "The expected Calendar observation view did not settle within ten seconds.");
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class CalendarObsViewFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;

        private CalendarObsViewFixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            ILocalMailStore store)
        {
            this.root = root;
            this.services = services;
            ViewModel = viewModel;
            Store = store;
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            View = new CalendarWorkspaceView { DataContext = ViewModel };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Layout();
        }

        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public CalendarWorkspaceView View { get; }
        public Window Window { get; }

        public static async Task<CalendarObsViewFixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-cal-obs-interaction-").FullName;
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            if (vm.IsFirstRunOnboardingActive)
            {
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            }

            var fixture = new CalendarObsViewFixture(root, services, vm, store);
            await Task.Yield();
            fixture.Layout();
            return fixture;
        }

        public async Task OpenCalendarAgendaReadyAsync()
        {
            View.RefreshCalendarWorkspacePresentation();
            await ViewModel.UseCalendarAgendaCommand.ExecuteAsync(null);
            await WaitUntilAsync(() =>
                ViewModel.IsCalendarWorkspaceVisible &&
                ViewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready &&
                ViewModel.HasCalendarWorkspaceOccurrenceObservation &&
                ViewModel.CalendarWorkspaceOccurrenceObservation is not null);
            Layout();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public async ValueTask DisposeAsync()
        {
            if (ViewModel.DiscardCalendarEditCommand.CanExecute(null))
            {
                await ViewModel.DiscardCalendarEditCommand.ExecuteAsync(null);
            }

            Window.Close();
            await ViewModel.DisposeAsync();
            await services.DisposeAsync();
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
