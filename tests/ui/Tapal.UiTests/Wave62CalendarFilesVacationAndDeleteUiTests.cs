// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.UiTests;

[CollectionDefinition("TapalWave62Sequential", DisableParallelization = true)]
public sealed class TapalWave62CollectionDefinition;

[Collection("TapalWave62Sequential")]
public sealed class Wave62CalendarFilesVacationAndDeleteUiTests
{
    static Wave62CalendarFilesVacationAndDeleteUiTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task Calendar_selection_preview_preserves_unsaved_draft_and_companion_summary()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w62-cal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var now = DateTimeOffset.UtcNow;
            await store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent("w62-evt-1", "uid-w62-1", "Design Review", now.AddHours(1), now.AddHours(2), "Room A", "host@example.test", []),
                    new CalendarEvent("w62-evt-2", "uid-w62-2", "Release Sync", now.AddHours(3), now.AddHours(4), "Room B", "host@example.test", [])
                ],
                CancellationToken.None);

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], now, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));

            await TestLiveUiDispatcher.InvokeAsync(() => { vm.OpenCalendarCompanionCommand.Execute(null); return true; });
            await WaitUntilAsync(() => !vm.IsCalendarLoadingState && vm.CalendarEvents.Count >= 2);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.NewCalendarEventCommand.Execute(null);
                vm.CalendarEditor.Summary = "Unsaved W62 Draft";

                vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "w62-evt-1");
                Assert.Contains("Design Review", vm.CalendarCompanionSummary, StringComparison.Ordinal);

                vm.SelectedCalendarEvent = vm.CalendarEvents.Single(e => e.Id == "w62-evt-2");
                Assert.Contains("Release Sync", vm.CalendarCompanionSummary, StringComparison.Ordinal);
                Assert.Equal("Unsaved W62 Draft", vm.CalendarEditor.Summary);
                return true;
            });
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Files_attachment_memory_filters_manage_chips_and_clear_filters()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w62-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;

        try
        {
            services = await TestLiveUiDispatcher.InvokeAsync(() =>
                AppCompositionRoot.Build(root, liveUiPresentationActor: true));
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(OnboardingStateStore.CurrentSchemaVersion, "completed", [], [], DateTimeOffset.UtcNow, PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            await TestLiveUiDispatcher.InvokeAsync(() => vm.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => vm.IsFirstRunOnboardingActive))
                await TestLiveUiDispatcher.InvokeAsync(() => vm.SkipOnboardingCommand.ExecuteAsync(null));

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.OpenMailWorkspaceCommand.Execute(null);
                vm.OpenFilesCompanionCommand.Execute(null);
                return true;
            });
            await WaitUntilAsync(() => vm.IsFilesInspector);

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                vm.AttachmentMemorySearchText = "invoice";
                vm.AttachmentMemorySenderText = "billing@example.test";
                vm.AttachmentMemoryMinimumKiBText = "10";
                Assert.True(vm.ActiveAttachmentMemoryFilterChips.Count >= 2);
                Assert.Contains(vm.ActiveAttachmentMemoryFilterChips, c => c.Value == "billing@example.test");
                Assert.Contains(vm.ActiveAttachmentMemoryFilterChips, c => c.Value == "10");
                return true;
            });

            await TestLiveUiDispatcher.InvokeAsync(() => vm.ClearAttachmentMemorySearchCommand.ExecuteAsync(null));
            for (var step = 0; step < 10; step++)
            {
                var nextKey = await TestLiveUiDispatcher.InvokeAsync(() =>
                    vm.ActiveAttachmentMemoryFilterChips.FirstOrDefault()?.Key);
                if (nextKey is null)
                    break;
                await TestLiveUiDispatcher.InvokeAsync(() => vm.RemoveAttachmentMemoryFilterCommand.ExecuteAsync(nextKey));
            }

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.Empty(vm.AttachmentMemorySearchText);
                Assert.Empty(vm.AttachmentMemorySenderText);
                Assert.Empty(vm.AttachmentMemoryMinimumKiBText);
                Assert.Empty(vm.ActiveAttachmentMemoryFilterChips);
                return true;
            });
        }
        finally
        {
            if (vm is not null) await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            if (services is not null) await services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public void NativeVacationSettingsView_uses_PlaceholderText_zero_Watermark_and_binds_graph_vacation_controls()
    {
        var axamlPath = Path.Combine(RepositoryRoot(), "src", "Tapal.UI", "Features", "Mail", "Vacation", "NativeVacationSettingsView.axaml");
        var text = File.ReadAllText(axamlPath);
        Assert.DoesNotContain("Watermark=", text, StringComparison.Ordinal);
        Assert.Contains("PlaceholderText=", text, StringComparison.Ordinal);

        var doc = XDocument.Parse(text);
        var placeholderCount = doc.Descendants()
            .Count(el => el.Attribute("PlaceholderText") is not null);
        Assert.Equal(4, placeholderCount);
        Assert.Contains("ReviewNativeVacationCommand", text, StringComparison.Ordinal);
        Assert.Contains("ApplyNativeVacationCommand", text, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await TestLiveUiDispatcher.InvokeAsync(condition)) return;
            await Task.Delay(25);
        }

        Assert.True(await TestLiveUiDispatcher.InvokeAsync(condition), "Timed out waiting for Wave62 UI condition.");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Could not locate Tapal repository root.");
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
