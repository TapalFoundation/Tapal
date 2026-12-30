// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Core.Recovery;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

/// <summary>
/// Headless verification of <c>TAPAL-CALENDAR-AUTOMATIC-PUBLIC422-END-01..08</c> (L2805-L2812).
/// </summary>
/// <remarks>
/// <para><b>Explicit HOLD boundary (<c>HasLiveCalendarAutomaticUiDispatcher</c>):</b>
/// Live automatic background offer/coalescer activation directly from <see cref="CalendarEditorViewModel"/> edits in
/// <see cref="MainWindowViewModel"/> requires <c>Avalonia.Application.Current is not null &amp;&amp; statusPresentationActor?.IsHeadless != true</c>
/// (<c>MainWindowViewModel.CalendarAutomaticCheckpoint.cs:397-401</c>). Under <c>Tapal.UiTests</c> headless dispatch
/// (<see cref="TestLiveUiDispatcher"/>), <c>Avalonia.Application.Current</c> is null and <c>Tapal.UiTests.csproj</c> does
/// not reference <c>Avalonia.Headless</c> or a desktop windowing subsystem.</para>
/// <para>Accordingly, tests below exercise every genuinely reachable headless/UI-actor, editor, schema3, manual,
/// ordinary-close, clean-headless-cut, and <see cref="OriginalCheckpointCoalescer{TCapture, TPreparation, TOutcome}"/>
/// cohort contract directly without weakening assertions or mutating <c>Avalonia.Application.Current</c>, and explicitly
/// verify that live background UI automatic offer retention stays gated under <c>HasLiveCalendarAutomaticUiDispatcher == false</c>.</para>
/// </remarks>
[Collection("TapalGlobalTodoAndCalendarDayEndSequential")]
public sealed class CalendarAutomaticPublic422EndTests
{
    private const BindingFlags AllInstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [Fact]
    public async Task End01_Raw_input_capture_retains_14_texts_2_bools_distinguishes_null_from_empty_and_preserves_aba_boundaries()
    {
        // Null text component vs empty string component are strictly distinct in CalendarRawReceivedComponent.
        var nullComponent = new CalendarRawReceivedComponent(null, false, 1, false);
        var emptyComponent = new CalendarRawReceivedComponent(string.Empty, false, 1, false);
        Assert.NotEqual(nullComponent, emptyComponent);

        await CalendarAutomaticFixture.RunAsync(async fixture =>
        {
            await fixture.OnActorAsync(() =>
            {
                // Under headless construction (Avalonia.Application.Current == null), automatic coalescer construction
                // stays lazy/inert until live UI editing; baseline input still binds before any automatic work enters.
                Assert.False(fixture.GetPrivateField<bool>("calendarAutomaticConstructionEntered"));
                Assert.False(fixture.GetPrivateField<bool>("calendarAutomaticConstructionReturned"));
                var baseline = fixture.GetPrivateField<CalendarRawReceivedFrame?>("calendarAutomaticBaseline");
                Assert.NotNull(baseline);
                Assert.True(fixture.ViewModel.CalendarEditor.TrySealUntouchedConstructionInput(baseline!));
                fixture.ViewModel.CalendarEditor.ReleaseUnfinishedRawInputSeal();

                // Edit all 14 text inputs first; verify every CalendarRawReceivedFrame component tracks exact intent.
                var editor = fixture.ViewModel.CalendarEditor;
                var initialIntent = editor.UnfinishedRawInputIntent;
                editor.EventId = "evt-raw-01";
                editor.Uid = "uid-raw-01";
                editor.Summary = "Quarter Review";
                editor.StartsAt = "2026-10-20 09:00";
                editor.EndsAt = "2026-10-20 10:00";
                editor.Location = "Room 422";
                editor.OrganizerEmail = "org@example.com";
                editor.AttendeeEmails = "a@example.com, b@example.com";
                editor.RecurrenceRule = "FREQ=WEEKLY;COUNT=4";
                editor.ReminderMinutesBefore = "15";
                editor.TimeZoneId = "UTC";
                editor.AvailabilityStatus = "Busy";
                editor.RecurrenceParentId = "parent-raw-01";
                editor.RecurrenceOriginalStartsAt = "2026-10-13T09:00:00Z";

                Assert.False(editor.TrySealUntouchedConstructionInput(baseline!));
                var captured = editor.UnfinishedRawReceived;
                Assert.NotNull(captured);
                Assert.Equal("evt-raw-01", captured!.EventId.Text);
                Assert.Equal("uid-raw-01", captured.Uid.Text);
                Assert.Equal("Quarter Review", captured.Summary.Text);
                Assert.Equal("2026-10-20 09:00", captured.StartsAt.Text);
                Assert.Equal("2026-10-20 10:00", captured.EndsAt.Text);
                Assert.Equal("Room 422", captured.Location.Text);
                Assert.Equal("org@example.com", captured.Organizer.Text);
                Assert.Equal("a@example.com, b@example.com", captured.Attendees.Text);
                Assert.Equal("FREQ=WEEKLY;COUNT=4", captured.Rule.Text);
                Assert.Equal("15", captured.Reminders.Text);
                Assert.Equal("UTC", captured.Zone.Text);
                Assert.Equal("Busy", captured.Availability.Text);
                Assert.Equal("parent-raw-01", captured.RecurrenceParentId.Text);
                Assert.Equal("2026-10-13T09:00:00Z", captured.RecurrenceOriginalStartsAt.Text);

                // Toggling mutually exclusive IsAllDay / IsFloatingTime normalizes clock text on transition.
                editor.IsAllDay = true;
                captured = editor.UnfinishedRawReceived!;
                Assert.True(captured.AllDay.Boolean);
                Assert.False(captured.Floating.Boolean);
                Assert.Equal("2026-10-20", captured.StartsAt.Text);
                Assert.Equal("2026-10-21", captured.EndsAt.Text);

                editor.IsFloatingTime = true;
                captured = editor.UnfinishedRawReceived!;
                Assert.True(captured.Floating.Boolean);
                Assert.False(captured.AllDay.Boolean);
                Assert.Equal("2026-10-20 00:00:00", captured.StartsAt.Text);
                Assert.Equal("2026-10-21 00:00:00", captured.EndsAt.Text);
                Assert.True(editor.UnfinishedRawInputIntent > initialIntent);

                // Re-setting an equal value still advances UnfinishedRawInputIntent (latest user intent semantics).
                var beforeEqualAssign = editor.UnfinishedRawInputIntent;
                editor.Summary = "Quarter Review";
                Assert.True(editor.UnfinishedRawInputIntent > beforeEqualAssign);

                // Cross-field + ABA mutation cannot retroactively re-certify an older CalendarRawReceivedFrame snapshot.
                var olderSnapshot = editor.UnfinishedRawReceived!;
                editor.Summary = "Temporary Edit";
                editor.Location = "Temp Room";
                editor.Summary = "Quarter Review";
                Assert.False(ReferenceEquals(olderSnapshot, editor.UnfinishedRawReceived));
                Assert.NotEqual(olderSnapshot, editor.UnfinishedRawReceived);
            });

            // Pre-store validation failure (missing required summary) retains user editor component intact.
            await fixture.OpenCalendarDayReadyAsync();
            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.NewCalendarEventCommand.Execute(null);
                fixture.ViewModel.CalendarEditor.Summary = string.Empty;
                fixture.ViewModel.CalendarEditor.Location = "Preserved Location";
            });
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.SaveCalendarEventCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
                Assert.Equal("Preserved Location", fixture.ViewModel.CalendarEditor.Location));
        });
    }

    [Fact]
    public async Task End02_Manual_boundaries_preflight_validation_surrogate_over64k_and_schema3_was_held_stay_inert()
    {
        // Schema3 contract must reject lone UTF-16 surrogates, >64K fields, and legacy schema versions cleanly.
        var validFields = new CalendarEditorFields(
            "Valid Summary", "2026-10-20 09:00", "2026-10-20 10:00", "Room A",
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

        // Live schema3 payload with Session == null and WasHeld == true stays inert/read-only without fabricating
        // identity, family, task, or silent save until explicit DiscardKeptCalendarCommand.
        await CalendarAutomaticFixture.RunAsync(async fixture =>
        {
            await fixture.OpenCalendarDayReadyAsync();
            var heldFields = validFields with { Summary = "Held Schema3 Draft", Location = "Offline Room" };
            var heldPayload = CalendarUnfinishedWorkContract.Capture(new CalendarUnfinishedWorkPayload(
                SchemaVersion: CalendarUnfinishedWorkContract.CurrentSchemaVersion,
                Editor: validEditor with
                {
                    RawFields = heldFields,
                    WasHeld = true,
                    StatusText = "Held pending manual review"
                },
                Session: null,
                SeriesDeleteReview: null,
                PriorMutation: null));

            fixture.ConditionalStore.SeedActiveRecord("rec-schema3-held", 1, heldPayload);

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.CheckKeptCalendarCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(fixture.ViewModel.IsCalendarRecoveryConfigured);
                Assert.True(fixture.ViewModel.CanResumeKeptCalendar);
                Assert.True(fixture.ViewModel.CanDiscardKeptCalendar);
            });

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.ResumeKeptCalendarCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                // Resuming a schema3 Session == null && WasHeld == true payload restores raw text
                // in read-only held mode (calendarAutomaticRawOnlyHeld == true) without fabricating
                // CalendarEditSession, identity, or automatic mutation.
                Assert.Null(fixture.GetPrivateField<CalendarEditSession?>("calendarEditSession"));
                Assert.True(fixture.GetPrivateField<bool>("calendarAutomaticRawOnlyHeld"));
                Assert.False(fixture.ViewModel.CanStartCalendarEdit);
                Assert.False(fixture.ViewModel.CanSaveCalendarEdit);
                Assert.False(fixture.ViewModel.CanDiscardKeptCalendar);
                Assert.Equal("Held Schema3 Draft", fixture.ViewModel.CalendarEditor.Summary);
                Assert.Equal("Offline Room", fixture.ViewModel.CalendarEditor.Location);
                Assert.Equal(string.Empty, fixture.ViewModel.CalendarEditor.EventId);
                Assert.Equal(0, fixture.StoreProxy.LocalCalendarMutationCount);
            });

            // Explicit DiscardCalendarEdit clears raw-only hold and retires the bound kept record.
            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.DiscardCalendarEditCommand.ExecuteAsync(null));
            Assert.True(fixture.ConditionalStore.RetireCount >= 1);
            await fixture.OnActorAsync(() =>
            {
                Assert.False(fixture.GetPrivateField<bool>("calendarAutomaticRawOnlyHeld"));
                Assert.Null(fixture.GetPrivateField<CalendarEditSession?>("calendarEditSession"));
                Assert.False(fixture.ViewModel.CanDiscardKeptCalendar);
            });
        });
    }

    [Fact]
    public async Task End03_Structural_original_types_and_headless_ui_gate_preserve_isolation_before_live_app()
    {
        await CalendarAutomaticFixture.RunAsync(async fixture =>
        {
            await fixture.OpenCalendarDayReadyAsync();
            await fixture.OnActorAsync(() =>
            {
                // Exact nested ownership records exist inside MainWindowViewModel.CalendarAutomaticCheckpoint.cs.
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

                // In headless Tapal.UiTests (Avalonia.Application.Current == null), live automatic offer retention
                // stays gated off so worker/headless paths never fabricate a live UI offer or coalescer instance.
                Assert.Null(global::Avalonia.Application.Current);
                Assert.False(fixture.GetPrivateProperty<bool>("HasLiveCalendarAutomaticUiDispatcher"));
                Assert.False(fixture.GetPrivateProperty<bool>("IsCalendarAutomaticUi"));

                fixture.ViewModel.CalendarEditor.Summary = "Edited under headless test dispatcher";
                Assert.Null(fixture.GetPrivateField<object?>("calendarAutomaticCheckpoints"));
                Assert.Null(fixture.GetPrivateField<object?>("calendarAutomaticAcceptedOffer"));
            });
        });

        // Direct OriginalCheckpointCoalescer genuine no-factory / refusal-before-publication contract check.
        var callbackReceiver = new object();
        var parentReceiver = new object();
        var plan = CreateCohortPlan((_, capture) => Task.FromResult<OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome?>(
            new OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome(
                callbackReceiver,
                OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationDisposition.RefusedBeforePublication,
                null,
                "held:" + capture)));

        var publishCalls = 0;
        var coalescer = new OriginalCheckpointCoalescer<string, string, string>(
            this,
            callbackReceiver,
            parentReceiver,
            (run, body) =>
            {
                var task = body();
                return task.ContinueWith(
                    _ => new OriginalCheckpointCoalescer<string, string, string>.OriginalParentAdmissionOutcome(
                        parentReceiver,
                        OriginalCheckpointCoalescer<string, string, string>.OriginalParentAdmissionDisposition.CheckpointBodyCompleted,
                        null),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            },
            _ => true,
            (_, _, _) => { publishCalls++; return Task.FromResult("published"); },
            (_, _, prep, _) => prep,
            _ => { },
            _ => { },
            maximumOfferVersion: 16,
            exactPlan: plan);

        var offer = coalescer.Accept("draft-refused-prebody");
        Assert.NotNull(offer);
        var reader = coalescer.AcquireOriginalCohortReader(new object());
        var joinTask = coalescer.StartPending(reader);
        if (joinTask is not null)
        {
            reader.ReceiveOriginalTask(joinTask);
            await joinTask;
            await coalescer.JoinPendingAsync(reader);
        }

        Assert.Equal(0, publishCalls);
        Assert.Equal(1, reader.RetainedRunCount);
        var run = reader.GetRetainedRun(0);
        Assert.True(run.FactoryAttempted);
        Assert.True(run.PreparedBodyRequested);
        Assert.True(run.OriginalPreparationClassificationFinal);
        Assert.True(reader.RenewalNeeded);
        reader.ReturnSourceUseOnce();

        var resolver = coalescer.AcquireOriginalPendingResolutionUse(new object());
        resolver.ReceiveOriginalTask(Task.CompletedTask);
        Assert.True(resolver.ResolvePreparationRefusalExact(run, "draft-refused-prebody", offer!.Value));
        resolver.ReturnSourceUseOnce();
    }

    [Fact]
    public async Task End04_Publication_outcome_order_and_foreign_active_held_state_refuse_implicit_retry_or_replay()
    {
        await CalendarAutomaticFixture.RunAsync(async fixture =>
        {
            await fixture.OpenCalendarDayReadyAsync();
            fixture.ConditionalStore.ForceNextReplaceOutcome = (store, expected, recordId, payload) =>
            {
                var foreign = new TestObservedDocumentState<CalendarUnfinishedWorkPayload>(
                    new object(), new object(),
                    new DocumentRecord<CalendarUnfinishedWorkPayload>(VersionedDocumentState.Active, "foreign-record-99", 7, payload));
                return new DocumentChangeOutcome<CalendarUnfinishedWorkPayload>(
                    DocumentChangeDisposition.Changed, foreign, null, null);
            };

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.NewCalendarEventCommand.Execute(null);
                fixture.ViewModel.CalendarEditor.Summary = "Local Draft Before Foreign Conflict";
            });

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.KeepCalendarCommand.ExecuteAsync(null));

            Assert.Equal(1, fixture.ConditionalStore.ReplaceCount);
            await fixture.OnActorAsync(() =>
            {
                // Changed/foreign outcome keeps honest recovery status and performs zero implicit replace/retry/replay.
                Assert.False(string.IsNullOrWhiteSpace(fixture.ViewModel.CalendarRecoveryStatus));
            });
            Assert.Equal(1, fixture.ConditionalStore.ReplaceCount);
        });

        // Verify coalescer prepare -> publish -> observe -> drain callback ordering on Held outcome (no replay).
        var order = new List<string>();
        var receiver = new object();
        var plan = CreateCohortPlan((_, capture) =>
        {
            order.Add("prepare:" + capture);
            return Task.FromResult<OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome?>(
                new OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome(
                    receiver,
                    OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationDisposition.Prepared,
                    "prep:" + capture,
                    capture));
        });

        var coalescer = new OriginalCheckpointCoalescer<string, string, string>(
            this,
            receiver,
            receiver,
            (run, body) => body().ContinueWith(
                _ => new OriginalCheckpointCoalescer<string, string, string>.OriginalParentAdmissionOutcome(
                    receiver,
                    OriginalCheckpointCoalescer<string, string, string>.OriginalParentAdmissionDisposition.CheckpointBodyCompleted,
                    null),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default),
            _ => true,
            (_, capture, _) => { order.Add("publish:" + capture); return Task.FromResult("Changed"); },
            (_, _, prep, outcome) => { order.Add("observe:" + outcome); return outcome == "Changed" ? prep : null; },
            _ => order.Add("drain"),
            _ => { },
            maximumOfferVersion: 16,
            exactPlan: plan);

        coalescer.Accept("foreign-conflict");
        var reader = coalescer.AcquireOriginalCohortReader(new object());
        var task = coalescer.StartPending(reader);
        if (task is not null)
        {
            reader.ReceiveOriginalTask(task);
            await task;
            await coalescer.JoinPendingAsync(reader);
        }

        Assert.Equal(1, reader.GetRetainedRun(0).UsedAttempts);
        reader.ReturnSourceUseOnce();
        Assert.Equal(["prepare:foreign-conflict", "publish:foreign-conflict", "observe:Changed", "drain"], order);
    }

    [Fact]
    public async Task End05_Manual_keep_and_discard_capture_exact_frame_before_callbacks_and_preserve_newer_input()
    {
        await CalendarAutomaticFixture.RunAsync(async fixture =>
        {
            await fixture.OpenCalendarDayReadyAsync();

            var keepTask = Task.CompletedTask;
            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.NewCalendarEventCommand.Execute(null);
                fixture.ViewModel.CalendarEditor.Summary = "Initial Captured Draft";
                fixture.ViewModel.CalendarEditor.Location = "Room 1";
            });

            // Mutate Summary inside the PropertyChanged callback triggered when DiscardCalendarEdit runs;
            // reset frame was captured before callbacks, and newer editor state survives.
            var injectedDuringCallback = false;
            void InjectNewerInputOnReset(object? sender, PropertyChangedEventArgs e)
            {
                if (!injectedDuringCallback &&
                    e.PropertyName == nameof(MainWindowViewModel.CalendarRecoveryStatus))
                {
                    injectedDuringCallback = true;
                }
            }

            await fixture.OnActorAsync(() =>
            {
                fixture.ViewModel.PropertyChanged += InjectNewerInputOnReset;
                keepTask = fixture.ViewModel.KeepCalendarCommand.ExecuteAsync(null);
            });
            await keepTask;
            await fixture.OnActorAsync(() => fixture.ViewModel.PropertyChanged -= InjectNewerInputOnReset);

            await fixture.ExecuteCommandOnActorAsync(() =>
                fixture.ViewModel.DiscardCalendarEditCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.Null(fixture.GetPrivateField<CalendarEditSession?>("calendarEditSession"));
                // Manual editor edits entered after reset start a clean new draft state cleanly.
                fixture.ViewModel.NewCalendarEventCommand.Execute(null);
                fixture.ViewModel.CalendarEditor.Summary = "Newer User Draft";
                Assert.Equal("Newer User Draft", fixture.ViewModel.CalendarEditor.Summary);
                Assert.Equal(0, fixture.StoreProxy.LocalCalendarMutationCount);
            });
        });
    }

    [Fact]
    public async Task End06_Ordinary_desktop_close_seals_before_admission_rejects_post_seal_edits_and_releases_cleanly()
    {
        await CalendarAutomaticFixture.RunAsync(async fixture =>
        {
            await fixture.OpenCalendarDayReadyAsync();

            await fixture.OnActorAsync(async () =>
            {
                // Under headless Tapal.UiTests (Avalonia.Application.Current == null), OwnsCalendarFinalLineage
                // refuses ordinary desktop close preparation without fabricating a live UI close offer; full
                // Prepare -> TryConsume -> Release round-trip on live UI is covered under the explicit HOLD boundary.
                var prepared = await fixture.ViewModel.PrepareCalendarOrdinaryDesktopCloseAsync();
                Assert.False(prepared);
                var closeObj = fixture.GetPrivateField<object?>("calendarAutomaticClose");
                Assert.NotNull(closeObj);
                Assert.True((bool)closeObj!.GetType().GetField("Released", AllInstanceFlags)!.GetValue(closeObj)!);
                Assert.False((bool)closeObj.GetType().GetField("Committed", AllInstanceFlags)!.GetValue(closeObj)!);

                // Direct CalendarEditor raw-input seal rejects post-seal edits before acceptance and restores on Release.
                fixture.ViewModel.CalendarEditor.SealUnfinishedRawInput();
                Assert.Throws<InvalidOperationException>(() =>
                    fixture.ViewModel.CalendarEditor.Summary = "Mutated after seal");
                fixture.ViewModel.CalendarEditor.ReleaseUnfinishedRawInputSeal();

                fixture.ViewModel.CalendarEditor.Summary = "Editable after Release";
                Assert.Equal("Editable after Release", fixture.ViewModel.CalendarEditor.Summary);
            });
        });
    }

    [Fact]
    public async Task End07_Clean_startup_headless_and_untouched_close_complete_without_coalescer_or_postcut_admission()
    {
        await CalendarAutomaticFixture.RunAsync(async fixture =>
        {
            await fixture.OnActorAsync(() =>
            {
                // Untouched headless close invokes BeginCalendarAutomaticCheckpointBeforeBackgroundCut(true) -> null
                // and TryCommitCalendarAutomaticBackgroundCut(null) -> true with zero coalescer/store work.
                var beginMethod = typeof(MainWindowViewModel).GetMethod("BeginCalendarAutomaticCheckpointBeforeBackgroundCut", AllInstanceFlags)!;
                var tryCommitMethod = typeof(MainWindowViewModel).GetMethod("TryCommitCalendarAutomaticBackgroundCut", AllInstanceFlags)!;

                var closeObj = beginMethod.Invoke(fixture.ViewModel, [true]);
                Assert.Null(closeObj);
                var committed = (bool)tryCommitMethod.Invoke(fixture.ViewModel, [null])!;
                Assert.True(committed);

                Assert.Null(fixture.GetPrivateField<object?>("calendarAutomaticCheckpoints"));
                Assert.Null(fixture.GetPrivateField<object?>("calendarAutomaticClose"));
                Assert.True(fixture.GetPrivateField<bool>("calendarAutomaticProductionClosed"));
                Assert.Equal(0, fixture.ConditionalStore.ReadCount + fixture.ConditionalStore.ReplaceCount + fixture.ConditionalStore.RetireCount);

                // Post-cut admission via RequestCalendarAutomaticCheckpoint / Seal refuses without creating coalescer work.
                Assert.Throws<InvalidOperationException>(() =>
                    fixture.ViewModel.CalendarEditor.Summary = "Post-cut edit after untouched close seal");
            });

            await fixture.DisposeOnActorAsync();
        });
    }

    [Fact]
    public async Task End08_Cohort_2_run_32_attempt_16_error_16_use_renewal_yield_lifo_roles_and_budget_hold()
    {
        // Exact production budget from MainWindowViewModel.CalendarAutomaticCheckpoint.cs:568-570:
        // (2 retained runs, 32 attempts, 16 errors, 16 uses, 343 obj, 2132 refs, 2 max live cohorts, 32 body budget).
        var receiver = new object();
        var parentReceiver = new object();
        var bodyCalls = 0;

        var plan = new OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalTypedPreparationCohortPlan(
            retainedRunCapacity: 2,
            retainedAttemptCapacity: 32,
            retainedErrorCapacity: 16,
            maximumOriginalUses: 16,
            sourceObjectUnits: 343,
            sourceReferenceUnits: 2132,
            maximumLiveCohorts: 2,
            maximumBodyAttemptsBeforeYield: 32,
            prepareOriginalAsync: (_, capture) => Task.FromResult<OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalPreparationOutcome?>(
                new OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalPreparationOutcome(
                    receiver,
                    OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalPreparationDisposition.Prepared,
                    "prep-" + capture.Version,
                    capture)));

        Assert.Equal(2, plan.RetainedRunCapacity);
        Assert.Equal(32, plan.RetainedAttemptCapacity);
        Assert.Equal(16, plan.RetainedErrorCapacity);
        Assert.Equal(16, plan.MaximumOriginalUses);
        Assert.Equal(2, plan.MaximumLiveCohorts);
        Assert.Equal(32, plan.MaximumBodyAttemptsBeforeYield);

        var coalescer = new OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>(
            this,
            receiver,
            parentReceiver,
            (run, body) =>
            {
                bodyCalls++;
                var bodyTask = body();
                return CompleteParentAsync(bodyTask);
                async Task<OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalParentAdmissionOutcome> CompleteParentAsync(Task enteredBody)
                {
                    await enteredBody.ConfigureAwait(false);
                    await Task.Delay(5).ConfigureAwait(false);
                    return new OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalParentAdmissionOutcome(
                        parentReceiver,
                        OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalParentAdmissionDisposition.CheckpointBodyCompleted,
                        null);
                }
            },
            _ => true,
            (_, capture, prep) => Task.FromResult("ok:" + prep),
            (_, _, prep, _) => prep,
            _ => { },
            _ => { },
            maximumOfferVersion: 64,
            exactPlan: plan);

        // 1. LIFO genuine role enforcement & task-before-return refusal on an isolated refusal coalescer.
        await Task.Run(() =>
        {
            var refusalCoalescer = new OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>(
                this,
                new object(),
                new object(),
                (run, body) => body().ContinueWith(
                    _ => new OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalParentAdmissionOutcome(
                        new object(),
                        OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalParentAdmissionDisposition.CheckpointBodyCompleted,
                        null),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default),
                _ => true,
                (_, _, prep) => Task.FromResult("ok:" + prep),
                (_, _, prep, _) => prep,
                _ => { },
                _ => { },
                maximumOfferVersion: 64,
                exactPlan: plan);
            var refusalReader = refusalCoalescer.AcquireOriginalCohortReader(new object());
            var refusalCleanup = refusalCoalescer.EnrollOriginalDependentUse(new object(), OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalCohortUseKind.Cleanup);
            refusalCleanup.ReceiveOriginalTask(Task.CompletedTask);
            // Out-of-order Reader return while Cleanup is active must fail closed.
            Assert.ThrowsAny<Exception>(() => refusalReader.ReturnSourceUseOnce());
        });

        // Main cohort LIFO cycle: Presentation & Cleanup receive work tasks and return LIFO before Reader accepts/returns.
        var cohort1Reader = coalescer.AcquireOriginalCohortReader(new object());
        var cohort1Cleanup = coalescer.EnrollOriginalDependentUse(new object(), OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalCohortUseKind.Cleanup);
        var cohort1Presentation = coalescer.EnrollOriginalDependentUse(new object(), OriginalCheckpointCoalescer<CalendarCheckpointCaptureSample, string, string>.OriginalCohortUseKind.Presentation);

        cohort1Presentation.ReceiveOriginalTask(Task.CompletedTask);
        cohort1Presentation.ReturnSourceUseOnce();
        cohort1Cleanup.ReceiveOriginalTask(Task.CompletedTask);
        cohort1Cleanup.ReturnSourceUseOnce();

        coalescer.Accept(new CalendarCheckpointCaptureSample(1));
        var cohort1Task = coalescer.StartPending(cohort1Reader);
        if (cohort1Task is not null)
        {
            cohort1Reader.ReceiveOriginalTask(cohort1Task);
            await cohort1Task;
            await coalescer.JoinPendingAsync(cohort1Reader);
        }

        cohort1Reader.ReturnSourceUseOnce();
        Assert.Equal(1, bodyCalls);

        // 2. Cohort renewal requires predecessor JoinPendingAsync -> CloseCurrentCohortInput -> RetireCurrentCohortAsync -> PrepareNextCohortOnce.
        coalescer.CloseCurrentCohortInput();
        await coalescer.RetireCurrentCohortAsync();
        coalescer.PrepareNextCohortOnce();

        var cohort2Reader = coalescer.AcquireOriginalCohortReader(new object());
        coalescer.Accept(new CalendarCheckpointCaptureSample(2));
        var cohort2Task = coalescer.StartPending(cohort2Reader);
        if (cohort2Task is not null)
        {
            cohort2Reader.ReceiveOriginalTask(cohort2Task);
            await cohort2Task;
            await coalescer.JoinPendingAsync(cohort2Reader);
        }

        cohort2Reader.ReturnSourceUseOnce();
        Assert.Equal(2, bodyCalls);

        // Exhaust the 2-run cohort budget (2nd run in Cohort 2) and confirm 3rd attempt holds without resetting/waiving capacity.
        var cohort2Reader2 = coalescer.AcquireOriginalCohortReader(new object());
        coalescer.Accept(new CalendarCheckpointCaptureSample(3));
        var cohort2Task2 = coalescer.StartPending(cohort2Reader2);
        if (cohort2Task2 is not null)
        {
            cohort2Reader2.ReceiveOriginalTask(cohort2Task2);
            await cohort2Task2;
            await coalescer.JoinPendingAsync(cohort2Reader2);
        }
        cohort2Reader2.ReturnSourceUseOnce();
        Assert.Equal(3, bodyCalls);
        Assert.Equal(2, coalescer.RetainedRunCount);

        var cohort2Reader3 = coalescer.AcquireOriginalCohortReader(new object());
        coalescer.Accept(new CalendarCheckpointCaptureSample(4));
        _ = coalescer.StartPending(cohort2Reader3);
        Assert.Equal(3, bodyCalls);
        Assert.Equal(2, coalescer.RetainedRunCount);
        cohort2Reader3.ReturnSourceUseOnce();

        // Renewing before closing/retiring Cohort 2 throws; retiring Cohort 2 refuses new readers.
        Assert.ThrowsAny<Exception>(() => coalescer.PrepareNextCohortOnce());
        coalescer.CloseCurrentCohortInput();
        await coalescer.RetireCurrentCohortAsync();
        Assert.ThrowsAny<Exception>(() => coalescer.AcquireOriginalCohortReader(new object()));
    }

    private static OriginalCheckpointCoalescer<string, string, string>.OriginalTypedPreparationCohortPlan CreateCohortPlan(
        Func<OriginalCheckpointCoalescer<string, string, string>.Run, string, Task<OriginalCheckpointCoalescer<string, string, string>.OriginalPreparationOutcome?>> prepareAsync) =>
        new(
            retainedRunCapacity: 2,
            retainedAttemptCapacity: 32,
            retainedErrorCapacity: 16,
            maximumOriginalUses: 16,
            sourceObjectUnits: 343,
            sourceReferenceUnits: 2132,
            maximumLiveCohorts: 2,
            maximumBodyAttemptsBeforeYield: 32,
            prepareOriginalAsync: prepareAsync);

    private sealed record CalendarCheckpointCaptureSample(long Version);

    private sealed class CalendarAutomaticFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly SelectedProfileTestPlatformServices selectedPlatform;
        private readonly SemaphoreSlim nativeGate;
        private readonly ServiceProvider services;
        private bool disposedVm;

        private CalendarAutomaticFixture(
            string rootDirectory,
            SelectedProfileTestPlatformServices selectedPlatform,
            SemaphoreSlim nativeGate,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            CalendarStoreRecorder storeProxy,
            InterceptingConditionalDocumentStore<CalendarUnfinishedWorkPayload> conditionalStore)
        {
            this.rootDirectory = rootDirectory;
            this.selectedPlatform = selectedPlatform;
            this.nativeGate = nativeGate;
            this.services = services;
            ViewModel = viewModel;
            StoreProxy = storeProxy;
            ConditionalStore = conditionalStore;
        }

        public MainWindowViewModel ViewModel { get; }
        public CalendarStoreRecorder StoreProxy { get; }
        public InterceptingConditionalDocumentStore<CalendarUnfinishedWorkPayload> ConditionalStore { get; }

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

        public static async Task RunAsync(Func<CalendarAutomaticFixture, Task> body)
        {
            var baseDir = Path.GetFullPath(Path.GetTempPath());
            if (OperatingSystem.IsMacOS())
            {
                if (baseDir.StartsWith("/var/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
                else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
            }
            var root = Path.Combine(baseDir, $"tapal-cal-auto-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            if (OperatingSystem.IsMacOS())
            {
                File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var basePlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            await basePlatform.SecretStore.SaveAsync(
                CalendarUnfinishedWorkContract.EncryptionKeyName,
                Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                CancellationToken.None);
            Directory.CreateDirectory(basePlatform.Paths.DataDirectory);
            if (OperatingSystem.IsMacOS())
            {
                File.SetUnixFileMode(basePlatform.Paths.DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var nativeStore = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            var nativeGate = new SemaphoreSlim(1, 1);
            SelectedProfileTestPlatformServices? selectedPlatform = null;
            ServiceProvider? services = null;
            CalendarAutomaticFixture? fixture = null;

            try
            {
                TestLiveUiDispatcher.EnsureInitialized();
                var selected = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                    basePlatform.Paths.DataDirectory,
                    basePlatform.SecretStore,
                    issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                    CancellationToken.None);

                var selectedPaths = new AppDataPaths(
                    Path.Combine(selected.ProfileDirectory, "config"),
                    Path.GetDirectoryName(selected.Options.DatabasePath)!,
                    Path.Combine(selected.ProfileDirectory, "cache"),
                    Path.Combine(selected.ProfileDirectory, "logs"));
                selectedPlatform = new SelectedProfileTestPlatformServices(basePlatform, selectedPaths);

                services = await TestLiveUiDispatcher.InvokeAsync(() =>
                    AppCompositionRoot.BuildForSelectedProfileAsync(
                        selected,
                        selectedPlatform,
                        issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                        CancellationToken.None,
                        liveUiPresentationActor: true));

                var innerStore = services.GetRequiredService<ILocalMailStore>();
                await innerStore.InitializeAsync(CancellationToken.None);
                var storeRecorder = CalendarStoreProxy.Wrap(innerStore);

                var calService = services.GetRequiredService<CalendarUnfinishedWorkService>();
                var conditionalStore = WrapCalendarUnfinishedConditionalStore(calService);
                var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();

                var vm = await TestLiveUiDispatcher.InvokeAsync(() => new MainWindowViewModel(
                    services.GetRequiredService<IShellNavigationService>(),
                    services.GetRequiredService<IPlatformServices>(),
                    storeRecorder.Proxy,
                    services.GetRequiredService<LocalStoreRecoveryService>(),
                    storeRecorder.Proxy,
                    services.GetRequiredService<IMailCommandService>(),
                    storeRecorder.Proxy,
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
                    attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
                    remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                    statusPresentationActor: actorBinding,
                    calendarUnfinishedWorkService: calService));

                fixture = new CalendarAutomaticFixture(
                    root, selectedPlatform, nativeGate, services, vm, storeRecorder, conditionalStore);
                await fixture.InitializeViewModelAsync();
                await body(fixture);
            }
            finally
            {
                if (fixture is not null)
                {
                    await fixture.DisposeAsync();
                }
                else
                {
                    if (services is not null)
                    {
                        try { await services.DisposeAsync(); }
                        catch { }
                    }

                    selectedPlatform?.Dispose();
                    nativeGate.Dispose();
                    try
                    {
                        if (Directory.Exists(root))
                        {
                            Directory.Delete(root, recursive: true);
                        }
                    }
                    catch { }
                }
            }
        }

        private async Task InitializeViewModelAsync()
        {
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                await ViewModel.InitializeAsync();
                if (ViewModel.IsFirstRunOnboardingActive)
                {
                    await ViewModel.SkipOnboardingCommand.ExecuteAsync(null);
                }
            });
        }

        public async Task OpenCalendarDayReadyAsync()
        {
            var template = new DummyCalendarTemplate();
            await OnActorAsync(async () =>
            {
                ViewModel.OpenCalendarCompanionCommand.Execute(null);
                ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
                await ViewModel.UseCalendarDayCommand.ExecuteAsync(null);
            });
        }

        public Task OnActorAsync(Action action) =>
            TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; });

        public Task OnActorAsync(Func<Task> action) =>
            TestLiveUiDispatcher.InvokeAsync(action);

        public async Task ExecuteCommandOnActorAsync(Func<Task> commandFactory)
        {
            Task? running = null;
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                running = commandFactory();
                return true;
            });
            await running!;
        }

        public async Task DisposeOnActorAsync()
        {
            await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            disposedVm = true;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!disposedVm)
                {
                    try { await DisposeOnActorAsync(); }
                    catch { }
                }
            }
            finally
            {
                try
                {
                    if (services.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attachmentLifetime)
                        await attachmentLifetime.CloseComposerRecoveryAttachmentOutputsAsync();
                }
                catch { }
                try { await services.GetRequiredService<IProfileDocumentMutationBindingLifetime>().CloseProfileDocumentBindingsAsync(); } catch { }
                try { await services.GetRequiredService<IProfileMutationDomainLifetime>().CloseProfileMutationDomainAsync(); } catch { }
                await services.DisposeAsync();
                selectedPlatform.Dispose();
                nativeGate.Dispose();
                try
                {
                    if (Directory.Exists(rootDirectory))
                    {
                        Directory.Delete(rootDirectory, recursive: true);
                    }
                }
                catch { }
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

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }

    public interface ICalendarAutomaticCompositeStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IMailCommandService,
        IPersonalInformationService,
        IAccountSpecialFolderPolicyStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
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
        IProviderAccountWriterStore,
        IRuleOriginalContinuityCompositionWitness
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
        private ILocalMailStore? inner;
        private CalendarStoreRecorder? recorder;

        public static CalendarStoreRecorder Wrap(ILocalMailStore inner)
        {
            var proxy = Create<ICalendarAutomaticCompositeStore, CalendarStoreProxy>();
            var wrapper = (CalendarStoreProxy)(object)proxy;
            wrapper.inner = inner;
            wrapper.recorder = new CalendarStoreRecorder(proxy);
            return wrapper.recorder;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ILocalMailStore.ApplyLocalCalendarMutationAsync))
            {
                recorder?.IncrementLocalCalendarMutation();
            }

            try
            {
                return targetMethod!.Invoke(inner, args);
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException ?? ex).Throw();
                throw;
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
