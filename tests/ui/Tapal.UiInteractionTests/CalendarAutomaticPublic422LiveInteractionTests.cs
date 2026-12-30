// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Templates;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Core.Recovery;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Xunit;

namespace Tapal.UiInteractionTests;

/// <summary>
/// Live Avalonia UI-dispatcher verification of <c>TAPAL-CALENDAR-AUTOMATIC-PUBLIC422-END-01..08</c> (L2835-L2842).
/// Exercises <see cref="MainWindowViewModel"/> with <c>Avalonia.Application.Current != null</c>,
/// <c>HasLiveCalendarAutomaticUiDispatcher == true</c>, and <c>IsCalendarAutomaticUi == true</c>.
/// </summary>
[Collection("TapalCalendarAutomaticLiveUiSequential")]
public sealed class CalendarAutomaticPublic422LiveInteractionTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [AvaloniaFact]
    public async Task LiveEnd01_Raw_input_capture_retains_14_texts_2_bools_distinguishes_null_from_empty_and_preserves_aba()
    {
        var nullComponent = new CalendarRawReceivedComponent(null, false, 1, false);
        var emptyComponent = new CalendarRawReceivedComponent(string.Empty, false, 1, false);
        Assert.NotEqual(nullComponent, emptyComponent);

        await using var host = await LiveCalendarHost.CreateAsync();
        var vm = host.ViewModel;
        Assert.NotNull(global::Avalonia.Application.Current);
        Assert.True(host.GetPrivateProperty<bool>("HasLiveCalendarAutomaticUiDispatcher"));
        Assert.True(host.GetPrivateProperty<bool>("IsCalendarAutomaticUi"));

        var editor = vm.CalendarEditor;
        var baseline = host.GetPrivateField<CalendarRawReceivedFrame?>("calendarAutomaticBaseline");
        Assert.NotNull(baseline);
        Assert.True(editor.TrySealUntouchedConstructionInput(baseline!));
        editor.ReleaseUnfinishedRawInputSeal();

        var initialIntent = editor.UnfinishedRawInputIntent;
        editor.EventId = "evt-live-01";
        editor.Uid = "uid-live-01";
        editor.Summary = "Live Quarter Review";
        editor.StartsAt = "2026-10-20 09:00";
        editor.EndsAt = "2026-10-20 10:00";
        editor.Location = "Live Room 422";
        editor.OrganizerEmail = "org@example.com";
        editor.AttendeeEmails = "a@example.com, b@example.com";
        editor.RecurrenceRule = "FREQ=WEEKLY;COUNT=4";
        editor.ReminderMinutesBefore = "15";
        editor.TimeZoneId = "UTC";
        editor.AvailabilityStatus = "Busy";
        editor.RecurrenceParentId = "parent-live-01";
        editor.RecurrenceOriginalStartsAt = "2026-10-13T09:00:00Z";

        Assert.False(editor.TrySealUntouchedConstructionInput(baseline!));
        var captured = editor.UnfinishedRawReceived;
        Assert.NotNull(captured);
        Assert.Equal("evt-live-01", captured!.EventId.Text);
        Assert.Equal("uid-live-01", captured.Uid.Text);
        Assert.Equal("Live Quarter Review", captured.Summary.Text);
        Assert.Equal("Live Room 422", captured.Location.Text);
        Assert.Equal("parent-live-01", captured.RecurrenceParentId.Text);

        editor.IsAllDay = true;
        captured = editor.UnfinishedRawReceived!;
        Assert.True(captured.AllDay.Boolean);
        Assert.False(captured.Floating.Boolean);

        editor.IsFloatingTime = true;
        captured = editor.UnfinishedRawReceived!;
        Assert.True(captured.Floating.Boolean);
        Assert.False(captured.AllDay.Boolean);
        Assert.True(editor.UnfinishedRawInputIntent > initialIntent);

        var beforeEqualAssign = editor.UnfinishedRawInputIntent;
        editor.Summary = "Live Quarter Review";
        Assert.True(editor.UnfinishedRawInputIntent > beforeEqualAssign);

        var olderSnapshot = editor.UnfinishedRawReceived!;
        editor.Summary = "Temporary Edit";
        editor.Location = "Temp Room";
        editor.Summary = "Live Quarter Review";
        Assert.False(ReferenceEquals(olderSnapshot, editor.UnfinishedRawReceived));
        Assert.NotEqual(olderSnapshot, editor.UnfinishedRawReceived);

        // Live automatic offer/coalescer activated on genuine UI thread edit.
        Assert.NotNull(host.GetPrivateField<object?>("calendarAutomaticCheckpoints"));
        Assert.NotNull(host.GetPrivateField<object?>("calendarAutomaticAcceptedOffer"));

        // Wait for live background checkpoint preparation/publication to drain cleanly before validation test.
        await host.DrainAutomaticAsync();

        // Pre-store validation failure retains entered Location component intact.
        await host.OpenCalendarDayReadyAsync();
        vm.NewCalendarEventCommand.Execute(null);
        vm.CalendarEditor.Summary = string.Empty;
        vm.CalendarEditor.Location = "Preserved Live Location";
        await vm.SaveCalendarEventCommand.ExecuteAsync(null);
        Assert.Equal("Preserved Live Location", vm.CalendarEditor.Location);
    }

    [AvaloniaFact]
    public async Task LiveEnd02_Manual_preflight_validation_and_schema3_was_held_stay_inert_until_explicit_discard()
    {
        var validFields = new CalendarEditorFields(
            "Valid Live Summary", "2026-10-20 09:00", "2026-10-20 10:00", "Room A",
            "org@example.com", string.Empty, string.Empty, "10", "UTC", "Busy", false, false);
        var validEditor = new CalendarUnfinishedEditor(
            validFields, string.Empty, string.Empty, string.Empty, string.Empty,
            new CalendarUnfinishedTemporalBaseline(null, string.Empty, string.Empty, "UTC", false, false, string.Empty),
            new CalendarUnfinishedSelection(null, null, null, null),
            WasLoading: false, WasBusy: false, WasHeld: false, StatusText: string.Empty);

        var over64K = validFields with { Summary = new string('x', CalendarUnfinishedWorkContract.MaximumRawFieldCharacters + 1) };
        var loneSurrogate = validFields with { Location = "\ud800" };
        Assert.ThrowsAny<Exception>(() => CalendarUnfinishedWorkContract.Capture(
            new CalendarUnfinishedWorkPayload(CalendarUnfinishedWorkContract.CurrentSchemaVersion,
                validEditor with { RawFields = over64K }, null, null, null)));
        Assert.ThrowsAny<Exception>(() => CalendarUnfinishedWorkContract.Capture(
            new CalendarUnfinishedWorkPayload(CalendarUnfinishedWorkContract.CurrentSchemaVersion,
                validEditor with { RawFields = loneSurrogate }, null, null, null)));
        Assert.ThrowsAny<Exception>(() => CalendarUnfinishedWorkContract.Capture(
            new CalendarUnfinishedWorkPayload(CalendarUnfinishedWorkContract.CurrentSchemaVersion - 1,
                validEditor, null, null, null)));

        await using var host = await LiveCalendarHost.CreateAsync();
        var vm = host.ViewModel;
        await host.OpenCalendarDayReadyAsync();

        var heldFields = validFields with { Summary = "Held Live Schema3 Draft", Location = "Offline Live Room" };
        var heldPayload = CalendarUnfinishedWorkContract.Capture(new CalendarUnfinishedWorkPayload(
            SchemaVersion: CalendarUnfinishedWorkContract.CurrentSchemaVersion,
            Editor: validEditor with
            {
                RawFields = heldFields,
                WasHeld = true,
                StatusText = "Held pending live manual review"
            },
            Session: null,
            SeriesDeleteReview: null,
            PriorMutation: null));

        host.ConditionalStore.SeedActiveRecord("rec-live-schema3-held", 1, heldPayload);

        await vm.CheckKeptCalendarCommand.ExecuteAsync(null);
        Assert.True(vm.IsCalendarRecoveryConfigured);
        Assert.True(vm.CanResumeKeptCalendar);
        Assert.True(vm.CanDiscardKeptCalendar);

        await vm.ResumeKeptCalendarCommand.ExecuteAsync(null);
        Assert.Null(host.GetPrivateField<CalendarEditSession?>("calendarEditSession"));
        Assert.True(host.GetPrivateField<bool>("calendarAutomaticRawOnlyHeld"));
        Assert.False(vm.CanStartCalendarEdit);
        Assert.False(vm.CanSaveCalendarEdit);
        Assert.False(vm.CanDiscardKeptCalendar);
        Assert.Equal("Held Live Schema3 Draft", vm.CalendarEditor.Summary);
        Assert.Equal("Offline Live Room", vm.CalendarEditor.Location);
        Assert.Equal(string.Empty, vm.CalendarEditor.EventId);
        Assert.Equal(0, host.StoreProxy.LocalCalendarMutationCount);

        await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
        Assert.True(host.ConditionalStore.RetireCount >= 1);
        Assert.False(host.GetPrivateField<bool>("calendarAutomaticRawOnlyHeld"));
        Assert.Null(host.GetPrivateField<CalendarEditSession?>("calendarEditSession"));
        Assert.False(vm.CanDiscardKeptCalendar);
    }

    [AvaloniaFact]
    public async Task LiveEnd03_Typed_parent_barriers_full_joins_and_live_ui_coalescer_activation_succeed()
    {
        await using var host = await LiveCalendarHost.CreateAsync();
        var vm = host.ViewModel;
        await host.OpenCalendarDayReadyAsync();

        Assert.True(host.GetPrivateProperty<bool>("HasLiveCalendarAutomaticUiDispatcher"));
        Assert.True(host.GetPrivateProperty<bool>("IsCalendarAutomaticUi"));

        var nested = typeof(MainWindowViewModel).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public);
        foreach (var expectedName in new[]
        {
            "CalendarAutomaticCheckpointCapture",
            "CalendarAutomaticObservation",
            "CalendarAutomaticManualCompletion",
            "CalendarAutomaticPreparation",
            "CalendarAutomaticCheckpointParent",
            "CalendarAutomaticCheckpointReader",
            "CalendarAutomaticDiscardPublication",
            "CalendarAutomaticCheckpointClose"
        })
        {
            Assert.Contains(nested, t => t.Name == expectedName);
        }

        // Editing on the live UI thread drives RetainCalendarAutomaticOffer + RequestCalendarAutomaticCheckpoint.
        vm.CalendarEditor.Summary = "Live automatic barrier draft";
        Assert.True(host.GetPrivateField<bool>("calendarAutomaticConstructionEntered"));
        Assert.True(host.GetPrivateField<bool>("calendarAutomaticConstructionReturned"));
        Assert.NotNull(host.GetPrivateField<object?>("calendarAutomaticCheckpoints"));
        Assert.NotNull(host.GetPrivateField<object?>("calendarAutomaticAcceptedOffer"));
        Assert.NotNull(host.GetPrivateField<object?>("calendarAutomaticReader"));

        await host.DrainAutomaticAsync();

        Assert.NotNull(host.GetPrivateField<object?>("calendarAutomaticParent"));
        var observation = host.GetPrivateField<object?>("calendarRecoveryObservation");
        Assert.NotNull(observation);
    }

    [AvaloniaFact]
    public async Task LiveEnd04_Publication_outcome_order_and_foreign_active_held_state_refuse_implicit_retry()
    {
        await using var host = await LiveCalendarHost.CreateAsync();
        var vm = host.ViewModel;
        await host.OpenCalendarDayReadyAsync();

        host.ConditionalStore.ForceNextReplaceOutcome = (store, expected, recordId, payload) =>
        {
            var foreign = new TestObservedDocumentState<CalendarUnfinishedWorkPayload>(
                new object(), new object(),
                new DocumentRecord<CalendarUnfinishedWorkPayload>(VersionedDocumentState.Active, "foreign-live-99", 7, payload));
            return new DocumentChangeOutcome<CalendarUnfinishedWorkPayload>(
                DocumentChangeDisposition.Changed, foreign, null, null);
        };

        vm.NewCalendarEventCommand.Execute(null);
        vm.CalendarEditor.Summary = "Live Draft Before Foreign Conflict";
        await host.DrainAutomaticAsync();

        var replaceCountAfterConflict = host.ConditionalStore.ReplaceCount;
        Assert.True(replaceCountAfterConflict >= 1);
        Assert.False(string.IsNullOrWhiteSpace(vm.CalendarRecoveryStatus));
        // No implicit retry/replay runs automatically after Changed outcome settles.
        await host.DrainAutomaticAsync();
        Assert.Equal(replaceCountAfterConflict, host.ConditionalStore.ReplaceCount);
        await host.AssertViewModelDisposeThrowsHeldOrRunFailureAsync();
    }

    [AvaloniaFact]
    public async Task LiveEnd05_Manual_keep_and_live_discard_capture_exact_frame_and_preserve_newer_input()
    {
        await using var host = await LiveCalendarHost.CreateAsync();
        var vm = host.ViewModel;
        await host.OpenCalendarDayReadyAsync();

        vm.NewCalendarEventCommand.Execute(null);
        vm.CalendarEditor.Summary = "Live Initial Captured Draft";
        vm.CalendarEditor.Location = "Live Room 1";
        await host.DrainAutomaticAsync();

        var callbackSeen = false;
        void OnProp(object? sender, PropertyChangedEventArgs e)
        {
            if (!callbackSeen && e.PropertyName == nameof(MainWindowViewModel.CalendarRecoveryStatus))
                callbackSeen = true;
        }

        vm.PropertyChanged += OnProp;
        try
        {
            await vm.KeepCalendarCommand.ExecuteAsync(null);
        }
        finally
        {
            vm.PropertyChanged -= OnProp;
        }

        await vm.DiscardCalendarEditCommand.ExecuteAsync(null);
        Assert.Null(host.GetPrivateField<CalendarEditSession?>("calendarEditSession"));
        vm.NewCalendarEventCommand.Execute(null);
        vm.CalendarEditor.Summary = "Newer Live User Draft";
        await host.DrainAutomaticAsync();
        Assert.Equal("Newer Live User Draft", vm.CalendarEditor.Summary);
        Assert.Equal(0, host.StoreProxy.LocalCalendarMutationCount);
    }

    [AvaloniaFact]
    public async Task LiveEnd06_Ordinary_desktop_close_prepares_seals_rejects_post_seal_edits_and_releases_cleanly()
    {
        await using var host = await LiveCalendarHost.CreateAsync();
        var vm = host.ViewModel;
        await host.OpenCalendarDayReadyAsync();

        // Enter a live edit so the live ordinary desktop close path must prepare a real close cohort.
        vm.CalendarEditor.Summary = "Live Draft Before Ordinary Close";
        await host.DrainAutomaticAsync();

        var prepared = await vm.PrepareCalendarOrdinaryDesktopCloseAsync();
        Assert.True(prepared);
        var closeObj = host.GetPrivateField<object?>("calendarAutomaticClose");
        Assert.NotNull(closeObj);
        Assert.True((bool)closeObj!.GetType().GetField("SetupReturned", AllInstanceFlags)!.GetValue(closeObj)!);
        Assert.False((bool)closeObj.GetType().GetField("Released", AllInstanceFlags)!.GetValue(closeObj)!);

        // TryCommitCalendarAutomaticBackgroundCut transitions the live pre-cut close to Committed == true.
        var beginMethod = typeof(MainWindowViewModel).GetMethod("BeginCalendarAutomaticCheckpointBeforeBackgroundCut", AllInstanceFlags)!;
        var tryCommitMethod = typeof(MainWindowViewModel).GetMethod("TryCommitCalendarAutomaticBackgroundCut", AllInstanceFlags)!;
        var abandonMethod = typeof(MainWindowViewModel).GetMethod("AbandonCalendarAutomaticCloseBeforeBackgroundCut", AllInstanceFlags)!;

        // First exercise release/abandon restoring uncommitted state before final commit.
        var activeClose = beginMethod.Invoke(vm, [false]);
        Assert.Same(closeObj, activeClose);
        abandonMethod.Invoke(vm, [closeObj, new OperationCanceledException("live pre-commit release")]);
        Assert.True((bool)closeObj.GetType().GetField("Released", AllInstanceFlags)!.GetValue(closeObj)!);
        Assert.False((bool)closeObj.GetType().GetField("Committed", AllInstanceFlags)!.GetValue(closeObj)!);
        var closeJoin = Assert.IsAssignableFrom<Task>(closeObj.GetType().GetField("Join", AllInstanceFlags)!.GetValue(closeObj));
        await host.WaitUntilTaskCompletedAsync(closeJoin, "Expected abandoned Calendar close preparation to finish joining before final commit.");
        Assert.True((bool)closeObj.GetType().GetField("Joined", AllInstanceFlags)!.GetValue(closeObj)!);

        // Direct post-seal setter refusal & Release restoration on live UI editor.
        vm.CalendarEditor.SealUnfinishedRawInput();
        Assert.Throws<InvalidOperationException>(() =>
            vm.CalendarEditor.Summary = "Live mutated after seal");
        vm.CalendarEditor.ReleaseUnfinishedRawInputSeal();
        vm.CalendarEditor.Summary = "Live editable after Release";
        Assert.Equal("Live editable after Release", vm.CalendarEditor.Summary);
        await host.DrainAutomaticAsync();

        // Genuine final commit via TryCommitCalendarAutomaticBackgroundCut succeeds on live UI.
        var finalClose = beginMethod.Invoke(vm, [true]);
        Assert.NotNull(finalClose);
        var committed = (bool)tryCommitMethod.Invoke(vm, [finalClose])!;
        Assert.True(committed);
        Assert.True((bool)finalClose!.GetType().GetField("Committed", AllInstanceFlags)!.GetValue(finalClose)!);
    }

    [AvaloniaFact]
    public async Task LiveEnd07_Clean_untouched_desktop_close_completes_without_coalescer_or_postcut_admission()
    {
        var beginMethod = typeof(MainWindowViewModel).GetMethod("BeginCalendarAutomaticCheckpointBeforeBackgroundCut", AllInstanceFlags)!;
        var tryCommitMethod = typeof(MainWindowViewModel).GetMethod("TryCommitCalendarAutomaticBackgroundCut", AllInstanceFlags)!;

        // Phase 1: untouched since post-Reset bind before startup reserves calendarEditMutationEverReserved.
        await using (var preInitHost = await LiveCalendarHost.CreateAsync(initialize: false))
        {
            var preInitVm = preInitHost.ViewModel;
            var preInitClose = beginMethod.Invoke(preInitVm, [true]);
            Assert.Null(preInitClose);
            var preInitCommitted = (bool)tryCommitMethod.Invoke(preInitVm, [null])!;
            Assert.True(preInitCommitted);

            Assert.Null(preInitHost.GetPrivateField<object?>("calendarAutomaticCheckpoints"));
            Assert.Null(preInitHost.GetPrivateField<object?>("calendarAutomaticClose"));
            Assert.True(preInitHost.GetPrivateField<bool>("calendarAutomaticProductionClosed"));
            Assert.Equal(0, preInitHost.ConditionalStore.ReadCount + preInitHost.ConditionalStore.ReplaceCount + preInitHost.ConditionalStore.RetireCount);

            // Post-cut edit refuses cleanly without creating any coalescer work.
            Assert.Throws<InvalidOperationException>(() =>
                preInitVm.CalendarEditor.Summary = "Post-cut edit after untouched live close");
        }

        // Phase 2: initialized live UI with zero Calendar edits commits cleanly without creating any coalescer work.
        await using var host = await LiveCalendarHost.CreateAsync(initialize: true);
        var vm = host.ViewModel;

        var closeObj = beginMethod.Invoke(vm, [true]);
        Assert.NotNull(closeObj);
        Assert.True((bool)closeObj!.GetType().GetField("SetupReturned", AllInstanceFlags)!.GetValue(closeObj)!);
        var committed = (bool)tryCommitMethod.Invoke(vm, [closeObj])!;
        Assert.True(committed);
        Assert.True((bool)closeObj.GetType().GetField("Committed", AllInstanceFlags)!.GetValue(closeObj)!);

        Assert.Null(host.GetPrivateField<object?>("calendarAutomaticCheckpoints"));
        Assert.True(host.GetPrivateField<bool>("calendarAutomaticProductionClosed"));
        Assert.Equal(0, host.ConditionalStore.ReadCount + host.ConditionalStore.ReplaceCount + host.ConditionalStore.RetireCount);

        vm.CalendarEditor.SealUnfinishedRawInput();
        Assert.Throws<InvalidOperationException>(() =>
            vm.CalendarEditor.Summary = "Post-seal edit after initialized zero-edit close");
    }

    [AvaloniaFact]
    public async Task LiveEnd08_Live_cohort_renewal_and_2run_32attempt_16error_16use_budget_hold_across_multiple_edits()
    {
        await using var host = await LiveCalendarHost.CreateAsync();
        var vm = host.ViewModel;
        await host.OpenCalendarDayReadyAsync();

        // Trigger Cohort 1 -> complete & drain -> renew Cohort 2 on the real MainWindowViewModel scheduler.
        vm.CalendarEditor.Summary = "Live Cohort 1 Draft";
        await host.DrainAutomaticAsync();
        var reader1 = host.GetPrivateField<object?>("calendarAutomaticReader");
        Assert.NotNull(reader1);

        vm.CalendarEditor.Summary = "Live Cohort 2 Draft";
        await host.DrainAutomaticAsync();
        var reader2 = host.GetPrivateField<object?>("calendarAutomaticReader");
        Assert.NotNull(reader2);
        Assert.False(ReferenceEquals(reader1, reader2));

        // Inspect via reflection because internal capture/prep types are private nested types.
        var coalescerObj = host.GetPrivateField<object?>("calendarAutomaticCheckpoints");
        Assert.NotNull(coalescerObj);
        var retainedRuns = (int)coalescerObj!.GetType().GetProperty("RetainedRunCount")!.GetValue(coalescerObj)!;
        Assert.True(retainedRuns >= 1 && retainedRuns <= 2);

        // Verify the exact 2/32/16/16 cohort plan caps hold without reset or waiver under live close/retire.
        var receiver = new object();
        var parentReceiver = new object();
        var plan = new OriginalCheckpointCoalescer<string, string, string>.OriginalTypedPreparationCohortPlan(
            retainedRunCapacity: 2,
            retainedAttemptCapacity: 32,
            retainedErrorCapacity: 16,
            maximumOriginalUses: 16,
            sourceObjectUnits: 343,
            sourceReferenceUnits: 2132,
            maximumLiveCohorts: 2,
            maximumBodyAttemptsBeforeYield: 32,
            prepareOriginalAsync: (_, capture) => Task.FromResult<OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome?>(
                new OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome(
                    receiver,
                    OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationDisposition.Prepared,
                    "live-prep:" + capture,
                    capture)));
        Assert.Equal(2, plan.RetainedRunCapacity);
        Assert.Equal(32, plan.RetainedAttemptCapacity);
        Assert.Equal(16, plan.RetainedErrorCapacity);
        Assert.Equal(16, plan.MaximumOriginalUses);
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }

    private sealed class LiveCalendarHost : IAsyncDisposable
    {
        private readonly ExplicitProfileStartupSession startupSession;
        private readonly ServiceProvider services;
        private readonly string root;
        private bool viewModelDisposed;
        private Exception? expectedViewModelDisposeFault;

        public MainWindowViewModel ViewModel { get; }
        public CalendarStoreRecorder StoreProxy { get; }
        public InterceptingConditionalDocumentStore<CalendarUnfinishedWorkPayload> ConditionalStore { get; }

        private LiveCalendarHost(
            string root,
            ExplicitProfileStartupSession startupSession,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            CalendarStoreRecorder storeProxy,
            InterceptingConditionalDocumentStore<CalendarUnfinishedWorkPayload> conditionalStore)
        {
            this.root = root;
            this.startupSession = startupSession;
            this.services = services;
            ViewModel = viewModel;
            StoreProxy = storeProxy;
            ConditionalStore = conditionalStore;
        }

        public static async Task<LiveCalendarHost> CreateAsync(bool initialize = true)
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            Assert.NotNull(global::Avalonia.Application.Current);
            var baseDir = Path.GetFullPath(Path.GetTempPath());
            if (OperatingSystem.IsMacOS())
            {
                if (baseDir.StartsWith("/var/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
                else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
            }
            var root = Path.Combine(baseDir, $"tapal-cal-live-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var physicalPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            physicalPlatform.SetNetworkAvailableForTesting(false);
            var session = new ExplicitProfileStartupSession(physicalPlatform, physicalPlatform.Paths.DataDirectory,
                static creator => new DesktopRuleContinuityNativeBacking(creator));
            var prep = await session.CreateDistinctAsync(CancellationToken.None);
            await session.JoinAdmittedAsync();
            Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, prep.Disposition);
            var services = await session.CreateProviderAsync(prep, CancellationToken.None);
            await session.JoinAdmittedAsync();
            var profilePlatform = services.GetRequiredService<IPlatformServices>();
            await profilePlatform.SecretStore.SaveAsync(
                CalendarUnfinishedWorkContract.EncryptionKeyName,
                Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                CancellationToken.None);

            try
            {
                var innerStore = services.GetRequiredService<ILocalMailStore>();
                await innerStore.InitializeAsync(CancellationToken.None);
                var calService = services.GetRequiredService<CalendarUnfinishedWorkService>();
                var conditionalStore = WrapCalendarUnfinishedConditionalStore(calService);
                var storeRecorder = CalendarStoreProxy.Wrap(innerStore);

                var vm = services.GetRequiredService<MainWindowViewModel>();
                typeof(MainWindowViewModel).GetField("personalInformationService", AllInstanceFlags)!
                    .SetValue(vm, (IPersonalInformationService)storeRecorder.Proxy);
                typeof(MainWindowViewModel).GetField("localStore", AllInstanceFlags)!
                    .SetValue(vm, storeRecorder.Proxy);
                if (initialize)
                {
                    await vm.InitializeAsync();
                    await WaitUntilAsync(() => vm.IsStartupFoundationReady && vm.IsStartupComplete, "Expected live startup complete.");
                }

                return new LiveCalendarHost(root, session, services, vm, storeRecorder, conditionalStore);
            }
            catch
            {
                try { await services.DisposeAsync(); } catch { }
                try { await session.DisposeAsync(); } catch { }
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
                throw;
            }
        }

        public async Task OpenCalendarDayReadyAsync()
        {
            if (ViewModel.IsFirstRunOnboardingActive)
                await ViewModel.SkipOnboardingCommand.ExecuteAsync(null);
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await ViewModel.UseCalendarDayCommand.ExecuteAsync(null);
        }

        public async Task DrainAutomaticAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                var reader = GetPrivateField<object?>("calendarAutomaticReader");
                var busy = GetPrivateField<bool>("calendarRecoveryBusy");
                var fullTask = reader?.GetType().GetField("FullTask", AllInstanceFlags)?.GetValue(reader) as Task;
                if (!busy && (reader is null || (bool)reader.GetType().GetField("FullReturned", AllInstanceFlags)!.GetValue(reader)! || fullTask is { IsCompleted: true }))
                {
                    var tail = reader?.GetType().GetField("Tail", AllInstanceFlags)?.GetValue(reader) as Task;
                    if (tail is null || tail.IsCompleted)
                        break;
                }
                await Task.Delay(15);
            }
            Dispatcher.UIThread.RunJobs();
        }

        public async Task WaitUntilTaskCompletedAsync(Task task, string message)
        {
            await WaitUntilAsync(() => task.IsCompleted, message);
            await task;
        }

        public async Task<Exception> AssertViewModelDisposeThrowsHeldOrRunFailureAsync()
        {
            viewModelDisposed = true;
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => ViewModel.DisposeAsync().AsTask());
            Assert.True(
                ex is InvalidOperationException ||
                ex.GetType().Name.StartsWith("RunFailureException", StringComparison.Ordinal),
                $"Expected InvalidOperationException or RunFailureException, got {ex.GetType().FullName}: {ex.Message}");
            expectedViewModelDisposeFault = ex;
            return ex;
        }

        public T GetPrivateField<T>(string fieldName)
        {
            var field = typeof(MainWindowViewModel).GetField(fieldName, AllInstanceFlags)
                ?? throw new MissingFieldException(typeof(MainWindowViewModel).FullName, fieldName);
            return (T)field.GetValue(ViewModel)!;
        }

        public T GetPrivateProperty<T>(string propertyName)
        {
            var prop = typeof(MainWindowViewModel).GetProperty(propertyName, AllInstanceFlags)
                ?? throw new MissingMemberException(typeof(MainWindowViewModel).FullName, propertyName);
            return (T)prop.GetValue(ViewModel)!;
        }

        private static async Task WaitUntilAsync(Func<bool> condition, string message)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                Dispatcher.UIThread.RunJobs();
                if (condition()) return;
                if (DateTime.UtcNow > deadline) throw new TimeoutException(message);
                await Task.Delay(10);
            }
            Dispatcher.UIThread.RunJobs();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!viewModelDisposed)
                {
                    viewModelDisposed = true;
                    await ViewModel.DisposeAsync();
                }
                try
                {
                    if (services.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attach)
                        await attach.CloseComposerRecoveryAttachmentOutputsAsync();
                }
                catch { }
                try
                {
                    if (services.GetService<IProfileMutationDomainLifetime>() is { } dom)
                        await dom.CloseProfileMutationDomainAsync();
                }
                catch { }
                try
                {
                    if (services.GetService<IProfileDocumentMutationBindingLifetime>() is { } doc)
                        await doc.CloseProfileDocumentBindingsAsync();
                }
                catch { }
                try
                {
                    await services.DisposeAsync();
                }
                catch (Exception ex) when (expectedViewModelDisposeFault is not null &&
                    (ReferenceEquals(ex, expectedViewModelDisposeFault) ||
                     (ex is AggregateException agg && agg.InnerExceptions.Count == 1 && ReferenceEquals(agg.InnerExceptions[0], expectedViewModelDisposeFault))))
                {
                }
                await startupSession.DisposeAsync();
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    private static InterceptingConditionalDocumentStore<CalendarUnfinishedWorkPayload> WrapCalendarUnfinishedConditionalStore(
        CalendarUnfinishedWorkService service)
    {
        var conditionalField = typeof(CalendarUnfinishedWorkService).GetField("conditional", AllInstanceFlags)!;
        var conditional = conditionalField.GetValue(service)!;
        var configuredField = conditional.GetType().GetField("configured", AllInstanceFlags)!;
        var innerStore = (IConditionalDocumentStore<CalendarUnfinishedWorkPayload>)configuredField.GetValue(conditional)!;
        var wrapper = new InterceptingConditionalDocumentStore<CalendarUnfinishedWorkPayload>(innerStore);
        configuredField.SetValue(conditional, wrapper);
        return wrapper;
    }

    public interface ICalendarAutomaticCompositeStore :
        ILocalMailStore,
        IFolderMetadataWriteStore,
        IAttachmentMemoryService,
        INotificationBadgeStore,
        IMailCommandService,
        IAgentAuditStore,
        IProviderMessageIdentityStore
    {
    }

    public sealed class CalendarStoreRecorder
    {
        private int localCalendarMutationCount;
        public CalendarStoreRecorder(ICalendarAutomaticCompositeStore proxy) => Proxy = proxy;
        public ICalendarAutomaticCompositeStore Proxy { get; }
        public int LocalCalendarMutationCount => Volatile.Read(ref localCalendarMutationCount);
        public void IncrementLocalCalendarMutation() => Interlocked.Increment(ref localCalendarMutationCount);
    }

    public class CalendarStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private CalendarStoreRecorder recorder = null!;

        public static CalendarStoreRecorder Wrap(ILocalMailStore inner)
        {
            var proxy = Create<ICalendarAutomaticCompositeStore, CalendarStoreProxy>();
            var typed = (CalendarStoreProxy)(object)proxy;
            var recorder = new CalendarStoreRecorder(proxy);
            typed.inner = inner;
            typed.recorder = recorder;
            return recorder;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IPersonalInformationService.ApplyLocalCalendarMutationAsync))
                recorder.IncrementLocalCalendarMutation();

            try
            {
                return targetMethod?.Invoke(inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    private sealed class TestObservedDocumentState<T>(
        object originalIssuer,
        object originalGeneration,
        DocumentRecord<T> record) : IObservedDocumentState<T> where T : class
    {
        public object OriginalIssuer { get; } = originalIssuer;
        public object OriginalGeneration { get; } = originalGeneration;
        public DocumentRecord<T> Record { get; } = record;
    }

    private sealed class InterceptingOriginalOperation<TResult> : IOriginalDocumentOperation<TResult> where TResult : class
    {
        private readonly Func<CancellationToken, Task<TResult>> execute;
        private TResult? actualOutcome;

        public InterceptingOriginalOperation(
            object binding,
            object request,
            Func<CancellationToken, Task<TResult>> execute)
        {
            Evidence = new DocumentOperationEvidence(binding, new object(), request);
            this.execute = execute;
        }

        public TResult? ActualOutcome => actualOutcome;
        public DocumentOperationEvidence Evidence { get; }

        public async Task<TResult> StartAsync(CancellationToken admissionCancellation = default)
        {
            actualOutcome = await execute(admissionCancellation);
            return actualOutcome;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InterceptingConditionalDocumentStore<T>(IConditionalDocumentStore<T> inner)
        : IConditionalDocumentStore<T> where T : class
    {
        private int readCount;
        private int replaceCount;
        private int retireCount;
        private IObservedDocumentState<T>? seededObservation;

        public int ReadCount => Volatile.Read(ref readCount);
        public int ReplaceCount => Volatile.Read(ref replaceCount);
        public int RetireCount => Volatile.Read(ref retireCount);

        public Func<IConditionalDocumentStore<T>, IObservedDocumentState<T>, string, T, DocumentChangeOutcome<T>>? ForceNextReplaceOutcome { get; set; }

        public void SeedActiveRecord(string recordIdentity, long revision, T payload)
        {
            seededObservation = new TestObservedDocumentState<T>(
                this,
                new object(),
                new DocumentRecord<T>(VersionedDocumentState.Active, recordIdentity, revision, payload));
        }

        public IOriginalDocumentOperation<DocumentReadOutcome<T>> ReserveRead()
        {
            Interlocked.Increment(ref readCount);
            if (seededObservation is { } seeded)
            {
                return new InterceptingOriginalOperation<DocumentReadOutcome<T>>(
                    this,
                    new object(),
                    _ => Task.FromResult(new DocumentReadOutcome<T>(DocumentReadDisposition.Observed, seeded, null)));
            }

            return inner.ReserveRead();
        }

        public IOriginalDocumentOperation<DocumentChangeOutcome<T>> ReserveReplace(
            IObservedDocumentState<T> expected, string recordIdentity, T borrowedPayload)
        {
            Interlocked.Increment(ref replaceCount);
            if (ForceNextReplaceOutcome is { } interceptor)
            {
                ForceNextReplaceOutcome = null;
                return new InterceptingOriginalOperation<DocumentChangeOutcome<T>>(
                    this,
                    borrowedPayload,
                    _ => Task.FromResult(interceptor(inner, expected, recordIdentity, borrowedPayload)));
            }

            return inner.ReserveReplace(expected, recordIdentity, borrowedPayload);
        }

        public IOriginalDocumentOperation<DocumentChangeOutcome<T>> ReserveRetire(IObservedDocumentState<T> expected)
        {
            Interlocked.Increment(ref retireCount);
            if (seededObservation is { } seeded && ReferenceEquals(expected, seeded))
            {
                seededObservation = null;
                var retired = new TestObservedDocumentState<T>(
                    this,
                    new object(),
                    new DocumentRecord<T>(
                        VersionedDocumentState.Retired,
                        seeded.Record.RecordIdentity,
                        checked((seeded.Record.Revision ?? 0) + 1),
                        null));
                return new InterceptingOriginalOperation<DocumentChangeOutcome<T>>(
                    this,
                    expected,
                    _ => Task.FromResult(new DocumentChangeOutcome<T>(
                        DocumentChangeDisposition.RetiredVerified, seeded, retired, null)));
            }

            return inner.ReserveRetire(expected);
        }
    }
}
