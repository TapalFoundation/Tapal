// SPDX-License-Identifier: Apache-2.0
using Avalonia.Threading;
using Innvt.Framework.Core.Lifetime;
using Tapal.Platform;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly object calendarRangeOwnershipGate = new();
    private readonly OperationAdmission calendarRangeAdmission = new(1);
    private readonly OperationAdmission calendarNotificationAdmission = new(1);
    private CalendarRangeSelectorFlight? calendarRangeSelector;
    private TaskCompletionSource calendarRangeWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CalendarRangeRequest? calendarRangePending;
    private CalendarRangeRequest? calendarRangeRunning;
    private CalendarRangeRequest? calendarRangeCurrent;
    private bool calendarRangeOwnershipClosed;
    private Exception? calendarRangeOwnershipFailure;
    private Task? calendarRangeOwnershipClose;
    private CalendarNotificationFlight? calendarNotificationFlight;
    private readonly Exception?[] calendarRangeCloseFailures = new Exception?[8];

    private sealed class CalendarRangeSelectorFlight(OperationAdmission.Reservation reservation)
    {
        public OperationAdmission.Reservation Reservation { get; } = reservation;
        public TaskCompletionSource Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // This denotes only the original synchronous Bind attempt returning;
        // it never denotes producer or Core-observer terminal settlement.
        public TaskCompletionSource BindingFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Actual;
        public Exception? SetupFailure;
        public Exception? RetryFailure;
    }

    private enum CalendarRangeOutcome { Complete, Held, Superseded, Refused, Closed }

    private sealed record CalendarRangeReceipt(CalendarRangeRequest? Request, CalendarRangeOutcome Outcome)
    {
        public bool IsComplete => Outcome == CalendarRangeOutcome.Complete;
    }

    private sealed record CalendarRangeSelectionWitness(
        CalendarEventViewModel? Event, CalendarEventViewModel? Cancellation,
        string? EventKey, string? CancellationKey,
        long SelectionGeneration, long EditGeneration, long AttendeeGeneration);

    private CalendarRangeSelectionWitness CaptureCalendarRangeSelection() => new(
        SelectedCalendarEvent, SelectedCalendarCancelledOccurrence,
        SelectedCalendarEvent?.OccurrenceKey, SelectedCalendarCancelledOccurrence?.OccurrenceKey,
        Interlocked.Read(ref calendarEventSelectionGeneration),
        Interlocked.Read(ref calendarEditLoadGeneration), Interlocked.Read(ref calendarRsvpAttendeeGeneration));

    private bool OwnsCalendarRangeSelection(CalendarRangeSelectionWitness selection) =>
        ReferenceEquals(SelectedCalendarEvent, selection.Event) &&
        ReferenceEquals(SelectedCalendarCancelledOccurrence, selection.Cancellation) &&
        selection.SelectionGeneration == Interlocked.Read(ref calendarEventSelectionGeneration) &&
        selection.EditGeneration == Interlocked.Read(ref calendarEditLoadGeneration) &&
        selection.AttendeeGeneration == Interlocked.Read(ref calendarRsvpAttendeeGeneration);

    // A pending request is only captured data and a caller receipt. Resource
    // acquisition, registration and cleanup begin when the selector activates it.
    private sealed class CalendarRangeRequest(CalendarViewMode mode, TimeZoneInfo context,
        (DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Label) range,
        CancellationToken callerToken, bool companion, bool auditMode,
        CompanionRailItemViewModel? pane, long paneIntent, StatusPresentationActorBinding? actor,
        CalendarRangeSelectionWitness selection,
        Func<CalendarRangeRequest, CancellationToken, Task<bool>>? importProducer,
        Func<bool>? importAuthority, CalendarWorkspaceScope? workspace, Exception? rangeFailure)
    {
        public CalendarWorkspaceScope? Workspace { get; } = workspace;
        public Exception? RangeFailure { get; } = rangeFailure;
        public CalendarOccurrenceSourceSnapshot? SourceSnapshot { get; set; }
        public CalendarViewMode Mode { get; } = mode;
        public TimeZoneInfo Context { get; } = context;
        public (DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Label) Range { get; } = range;
        public CancellationToken CallerToken { get; } = callerToken;
        public bool Companion { get; } = companion;
        public bool AuditMode { get; } = auditMode;
        public CompanionRailItemViewModel? Pane { get; } = pane;
        public long PaneIntent { get; } = paneIntent;
        public StatusPresentationActorBinding? Actor { get; } = actor;
        public CalendarRangeSelectionWitness Selection { get; } = selection;
        public CalendarRangeSelectionWitness CurrentSelection { get; set; } = selection;
        public Func<CalendarRangeRequest, CancellationToken, Task<bool>>? ImportProducer { get; } = importProducer;
        public Func<bool>? ImportAuthority { get; } = importAuthority;
        public TaskCompletionSource<CalendarRangeReceipt> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Generation;
        public readonly object CancellationGate = new();
        public CancellationTokenSource? Cancellation;
        public Task? CancellationTask;
        public bool CancellationRequested;
        public bool Retiring;
        public bool CallerCancellationObserved;
        public Exception? Failure;
        public Exception? CancellationFailure;
        public Exception? DisposalFailure;
        public Exception? PresentationFailure;
    }

    private sealed class CalendarNotificationAttempt(string key, string attemptId)
    {
        public string Key { get; } = key;
        public string AttemptId { get; } = attemptId;
        public NotificationDeliveryResult? Delivery;
        public bool OutcomeCommitted;
    }

    private sealed class CalendarNotificationFlight(bool userInitiated, CancellationToken token, OperationAdmission.Reservation reservation)
    {
        public bool UserInitiated { get; } = userInitiated;
        public CancellationToken Token { get; } = token;
        public OperationAdmission.Reservation Reservation { get; } = reservation;
        public TaskCompletionSource Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BindingFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Actual;
        public Exception? SetupFailure;
        public Exception? RetryFailure;
        public bool ClosedBeforeStart;
        public List<CalendarNotificationAttempt> Attempts { get; } = [];
        public int ReceiptFailures;
        public Exception? Failure;
    }

    private Task<CalendarRangeReceipt> RequestCalendarRangeAsync(CancellationToken cancellationToken,
        CalendarViewMode? requestedMode = null, bool companion = false, bool auditMode = false,
        Func<CalendarRangeRequest, CancellationToken, Task<bool>>? importProducer = null,
        Func<bool>? importAuthority = null, CalendarWorkspaceNavigationTarget? workspaceTarget = null)
    {
        // These are immutable range values and borrowed references only. No
        // callback-bearing publication or query begins before the bound selector.
        if (disposed || !initialized)
            return Task.FromResult(new CalendarRangeReceipt(null, CalendarRangeOutcome.Closed));
        var context = TimeZoneInfo.Local;
        CalendarRangeRequest request;
        CalendarRangeSelectorFlight? created = null;
        CalendarRangeRequest? superseded;
        CalendarRangeRequest? running;
        TaskCompletionSource wake;
        lock (calendarRangeOwnershipGate)
        {
            if (disposed || !initialized || Volatile.Read(ref backgroundOwnedWorkClosed) || calendarRangeOwnershipClosed)
                return Task.FromResult(new CalendarRangeReceipt(null, CalendarRangeOutcome.Closed));
            if (calendarRangeOwnershipFailure is { } failure)
                return Task.FromException<CalendarRangeReceipt>(failure);
            // A refresh follows the latest already-selected intent, including a
            // pending mode choice that has not yet published its header.
            var mode = requestedMode ?? (calendarRangeCurrent is { } intent && !intent.Completion.Task.IsCompleted
                ? intent.Mode : SelectedCalendarViewMode);
            var workspace = CaptureCalendarWorkspaceRequest(mode, context, workspaceTarget);
            (DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Label) range;
            Exception? rangeFailure = null;
            try { range = CurrentCalendarRange(context, mode, workspace); }
            catch (Exception error) when (workspace is not null && error is ArgumentOutOfRangeException or InvalidOperationException)
            {
                // Invalid civil coverage is pure captured debt. The retained selector
                // publishes the hold before querying; no clamped or fabricated range.
                rangeFailure = new InvalidOperationException("The calendar view date boundaries could not be resolved completely.", error);
                range = (default, default, ShellLocalization["calendar.workspace.boundary-held"].Text);
            }
            request = new(mode, context, range, cancellationToken, companion, auditMode,
                selectedCompanionItem,
                Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]),
                statusPresentationActor, CaptureCalendarRangeSelection(), importProducer, importAuthority, workspace, rangeFailure);
            if (calendarRangeSelector is null)
            {
                if (!calendarRangeAdmission.TryReserve(out var reservation))
                    return Task.FromResult(new CalendarRangeReceipt(null, CalendarRangeOutcome.Refused));
                created = new(reservation);
                created.Actual = RunCalendarRangeSelectorAsync(created.Start.Task);
                calendarRangeSelector = created;
            }
            request.Generation = Interlocked.Increment(ref calendarLoadGeneration);
            if (workspace is not null)
            {
                calendarWorkspaceAnchor = workspace.Anchor;
                calendarWorkspaceSingleDay = workspace.SingleDay;
                calendarWorkspaceScope = workspace;
                calendarWorkspaceData = null;
                calendarWorkspaceSnapshot = null;
            }
            superseded = calendarRangePending;
            running = calendarRangeRunning;
            calendarRangePending = calendarRangeCurrent = request;
            // Callback-free invalidation precedes every later mode/header callback.
            calendarRangeLoading = true;
            calendarRangeHoldReason = "Calendar availability is being calculated.";
            wake = calendarRangeWake;
        }
        if (created is not null)
        {
            try { created.Reservation.Bind(created.Actual!); }
            catch (Exception error)
            {
                // Retain the original Task, reservation, start and setup error.
                // Only closed, quiescent same-task observer retry can settle it.
                created.SetupFailure = error;
                RetainCalendarOwnershipFailure(error);
                return request.Completion.Task;
            }
            finally { created.BindingFinished.TrySetResult(); }
            created.Start.TrySetResult();
        }
        // Publish current navigation synchronously on the original UI actor even
        // while this pure latest request waits for the active child to settle.
        // Bind already succeeded; no query/write or second workflow is started.
        if (request.Workspace is { } workspaceScope && Dispatcher.UIThread.CheckAccess())
        {
            try
            {
                if (IsCurrentCalendarRange(request))
                    PublishCalendarWorkspaceState(request, Innvt.Framework.Modules.Calendar.CalendarPresentationState.Loading, request.Range.Label);
            }
            catch (Exception error)
            {
                request.PresentationFailure ??= error;
                request.Failure ??= error;
                if (ReferenceEquals(calendarWorkspaceScope, workspaceScope))
                {
                    calendarWorkspaceScope = null;
                    calendarWorkspaceData = null;
                    calendarWorkspaceSnapshot = null;
                }
                RetainCalendarOwnershipFailure(error);
                // Completion belongs to the original selector terminal seam;
                // never certify caller settlement before its actor/finally ends.
                // Continue every original supersession/cancel/wake attempt. The
                // selector and original completion remain retained for close.
            }
        }
        if (superseded is not null) CompleteCalendarRangeRequest(superseded, CalendarRangeOutcome.Superseded, neverStarted: true);
        if (running is not null)
        {
            try { RequestCalendarRangeCancellation(running); }
            catch (Exception error)
            {
                lock (running.CancellationGate) running.CancellationFailure ??= error;
            }
        }
        wake.TrySetResult();
        return request.Completion.Task;
    }

    private bool IsLatestCalendarRange(CalendarRangeRequest request)
    {
        lock (calendarRangeOwnershipGate)
            return !calendarRangeOwnershipClosed && ReferenceEquals(calendarRangeCurrent, request) &&
                request.Generation == Interlocked.Read(ref calendarLoadGeneration);
    }

    private bool IsCurrentCalendarRange(CalendarRangeRequest request) =>
        IsLatestCalendarRange(request) && ReferenceEquals(statusPresentationActor, request.Actor) &&
        (request.Workspace is null || IsCurrentCalendarWorkspaceScope(request.Workspace)) &&
        ReferenceEquals(selectedCompanionItem, request.Pane) &&
        request.PaneIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]) &&
        (request.ImportAuthority?.Invoke() ?? true) && OwnsCalendarRangeSelection(request.CurrentSelection);

    private static void CompleteCalendarRangeRequest(CalendarRangeRequest request,
        CalendarRangeOutcome outcome, bool neverStarted = false)
    {
        // Original caller cancellation remains a canceled caller Task. Internal
        // selector supersession/close cancellation has a distinct typed outcome.
        if (request.CallerCancellationObserved || (neverStarted && request.CallerToken.IsCancellationRequested))
            request.Completion.TrySetCanceled(request.CallerToken);
        else request.Completion.TrySetResult(new(request, outcome));
    }

    private async Task RunCalendarRangeSelectorAsync(Task start)
    {
        await start.ConfigureAwait(false);
        try
        {
            while (true)
            {
                CalendarRangeRequest? request;
                Task wake;
                lock (calendarRangeOwnershipGate)
                {
                    request = calendarRangePending;
                    calendarRangePending = null;
                    if (request is not null) calendarRangeRunning = request;
                    else if (calendarRangeOwnershipClosed) return;
                    wake = calendarRangeWake.Task;
                    if (request is not null)
                        calendarRangeWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                if (request is null) { await wake.ConfigureAwait(false); continue; }
                CalendarRangeOutcome outcome = CalendarRangeOutcome.Held;
                try
                {
                    await InvokeBackgroundOwnedUiTaskAsync(async () =>
                    {
                        CancellationTokenSource? source = null;
                        Exception? first = null;
                        try
                        {
                            if (request.PresentationFailure is { } publicationFailure)
                            {
                                first = publicationFailure;
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
                            }
                            source = CancellationTokenSource.CreateLinkedTokenSource(request.CallerToken);
                            bool cancel;
                            lock (request.CancellationGate)
                            {
                                request.Cancellation = source;
                                cancel = request.CancellationRequested;
                            }
                            if (cancel) RequestCalendarRangeCancellation(request);
                            source.Token.ThrowIfCancellationRequested();
                            var applied = request.ImportProducer is { } imported
                                ? await imported(request, source.Token)
                                : await LoadCalendarRangeCoreAsync(request, source.Token);
                            outcome = IsCurrentCalendarRange(request)
                                ? applied ? CalendarRangeOutcome.Complete : CalendarRangeOutcome.Held
                                : CalendarRangeOutcome.Superseded;
                        }
                        catch (OperationCanceledException cancellation) when (source?.IsCancellationRequested == true)
                        {
                            request.Failure = cancellation;
                            request.CallerCancellationObserved = request.CallerToken.IsCancellationRequested;
                            outcome = IsCurrentCalendarRange(request)
                                ? CalendarRangeOutcome.Held : CalendarRangeOutcome.Superseded;
                        }
                        catch (Exception error) when (request.ImportProducer is not null &&
                            (IsPrivateDocumentFailure(error) || error is NotSupportedException or System.Data.Common.DbException))
                        {
                            // A saved import keeps its original acknowledgment;
                            // expected incomplete display data is a held receipt.
                            request.Failure = error;
                            outcome = IsCurrentCalendarRange(request)
                                ? CalendarRangeOutcome.Held : CalendarRangeOutcome.Superseded;
                            if (IsCurrentCalendarRange(request))
                                calendarRangeHoldReason = error is InvalidOperationException
                                    ? error.Message : "Calendar data could not be read completely. Availability is unavailable.";
                        }
                        catch (Exception error) { request.Failure = first = error; }
                        finally
                        {
                            Task? cancellation;
                            lock (request.CancellationGate)
                            {
                                request.Retiring = true;
                                cancellation = request.CancellationTask;
                            }
                            try { if (cancellation is not null) await cancellation; }
                            catch (Exception error) { request.CancellationFailure ??= error; first ??= request.Failure ?? error; }
                            try { source?.Dispose(); }
                            catch (Exception error) { request.DisposalFailure ??= error; first ??= request.Failure ?? error; }
                            lock (request.CancellationGate)
                            {
                                request.Cancellation = null;
                                if (request.CancellationFailure is { } cancellationError)
                                    first ??= request.Failure ?? cancellationError;
                                if (request.DisposalFailure is { } disposalError)
                                    first ??= request.Failure ?? disposalError;
                            }
                            // A terminal Held/faulted request must not leave the
                            // loading presenter claiming a producer is still running.
                            // Observer/reporting failure cannot replace original A.
                            try
                            {
                                if (outcome == CalendarRangeOutcome.Complete && !IsCurrentCalendarRange(request))
                                    outcome = CalendarRangeOutcome.Superseded;
                                if (IsLatestCalendarRange(request) && (outcome != CalendarRangeOutcome.Complete || first is not null))
                                {
                                    calendarRangeLoading = false;
                                    calendarRangeHoldReason ??= "Calendar display refresh was interrupted; reload before using availability.";
                                    CalendarLoading.SetError(calendarRangeHoldReason);
                                    if (IsCurrentCalendarRange(request))
                                        PublishCalendarWorkspaceState(request, Innvt.Framework.Modules.Calendar.CalendarPresentationState.Error, calendarRangeHoldReason);
                                    if (IsLatestCalendarRange(request))
                                        NotifyCalendarCompanionChanged(() => IsLatestCalendarRange(request));
                                }
                            }
                            catch (Exception error) { request.PresentationFailure ??= error; first ??= request.Failure ?? error; }
                            // A reentrant publication callback may have recorded
                            // its failure after this owned delegate first entered.
                            // Settle it only after all original cleanup attempts.
                            first ??= request.PresentationFailure;
                            if (first is not null)
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                        }
                    }).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    RetainCalendarOwnershipFailure(error);
                    if (error is OperationCanceledException && request.CallerCancellationObserved)
                        request.Completion.TrySetCanceled(request.CallerToken);
                    else request.Completion.TrySetException(error);
                    _ = request.Completion.Task.Exception;
                    throw;
                }
                finally
                {
                    lock (calendarRangeOwnershipGate)
                    {
                        if (ReferenceEquals(calendarRangeRunning, request)) calendarRangeRunning = null;
                        if (calendarRangeOwnershipClosed) outcome = CalendarRangeOutcome.Closed;
                        else if (!ReferenceEquals(calendarRangeCurrent, request) ||
                            request.Generation != Interlocked.Read(ref calendarLoadGeneration))
                            outcome = CalendarRangeOutcome.Superseded;
                    }
                }
                CompleteCalendarRangeRequest(request, outcome);
            }
        }
        catch (Exception error)
        {
            RetainCalendarOwnershipFailure(error);
            CalendarRangeRequest? pending;
            lock (calendarRangeOwnershipGate)
            { pending = calendarRangePending; calendarRangePending = null; }
            if (pending is not null)
            {
                if (pending.CallerToken.IsCancellationRequested)
                    CompleteCalendarRangeRequest(pending, CalendarRangeOutcome.Held, neverStarted: true);
                else pending.Completion.TrySetException(error);
                _ = pending.Completion.Task.Exception;
            }
            throw;
        }
    }

    private void RequestCalendarRangeCancellation(CalendarRangeRequest request)
    {
        TaskCompletionSource? start = null;
        lock (request.CancellationGate)
        {
            if (request.Retiring) return;
            request.CancellationRequested = true;
            if (request.Cancellation is { } source && request.CancellationTask is null)
            {
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                request.CancellationTask = CancelCalendarRangeRequestAsync(start.Task, source);
            }
        }
        start?.TrySetResult();
    }

    private async Task CancelCalendarRangeRequestAsync(Task start, CancellationTokenSource source)
    {
        await start.ConfigureAwait(false);
        // Reuse the exact live async handoff/marker owner. Its returned Task
        // includes cancellation callbacks; uncertain dispatch remains held.
        await InvokeBackgroundOwnedUiTaskAsync(() => source.CancelAsync()).ConfigureAwait(false);
    }

    private void RetainCalendarOwnershipFailure(Exception error)
    {
        lock (calendarRangeOwnershipGate) calendarRangeOwnershipFailure ??= error;
        lock (backgroundOwnedWorkGate) backgroundOwnedWorkFailure ??= error;
    }

    private Task AdmitCalendarNotificationAsync(bool userInitiated, CancellationToken cancellationToken)
    {
        OperationAdmission.Reservation reservation;
        CalendarNotificationFlight flight;
        lock (calendarRangeOwnershipGate)
        {
            if (disposed || !initialized || Volatile.Read(ref backgroundOwnedWorkClosed) || calendarRangeOwnershipClosed)
                return Task.CompletedTask;
            if (calendarRangeOwnershipFailure is { } failure) return Task.FromException(failure);
            if (calendarNotificationFlight is { Actual: { } existing } retained &&
                (!existing.IsCompleted || retained.Failure is not null || calendarReminderReceiptUncertain)) return existing;
            if (!calendarNotificationAdmission.TryReserve(out reservation!))
                return Task.FromException(new InvalidOperationException("Calendar notification admission is still busy; this request was not evaluated."));
            flight = new(userInitiated, cancellationToken, reservation);
            calendarNotificationFlight = flight;
            flight.Actual = RunCalendarNotificationAsync(flight.Start.Task, flight);
        }
        try { flight.Reservation.Bind(flight.Actual!); }
        catch (Exception error)
        {
            flight.SetupFailure = flight.Failure = error;
            RetainCalendarOwnershipFailure(error);
            return flight.Actual!;
        }
        finally { flight.BindingFinished.TrySetResult(); }
        flight.Start.TrySetResult();
        return flight.Actual!;
    }

    private async Task RunCalendarNotificationAsync(Task start, CalendarNotificationFlight flight)
    {
        await start.ConfigureAwait(false);
        try
        {
            lock (calendarRangeOwnershipGate) flight.ClosedBeforeStart = calendarRangeOwnershipClosed;
            if (flight.ClosedBeforeStart)
            {
                // A close-time recovered observer may release the original start
                // only as no-work closure. It never admits a native replay.
                if (flight.SetupFailure is { } setup)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(setup).Throw();
                return;
            }
            await InvokeBackgroundOwnedUiTaskAsync(() => DispatchDueCalendarReminderNotificationsCoreAsync(flight))
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            flight.Failure ??= error;
            RetainCalendarOwnershipFailure(error);
            throw;
        }
    }

    private Task CloseCalendarRangeOwnershipAsync()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        TaskCompletionSource? start = null;
        CalendarRangeRequest? pending;
        CalendarRangeRequest? running;
        TaskCompletionSource wake;
        Task actual;
        lock (calendarRangeOwnershipGate)
        {
            calendarRangeOwnershipClosed = true;
            calendarRangeCurrent = null;
            calendarRangeLoading = false;
            calendarRangeHoldReason ??= "Calendar is closing; availability is unavailable.";
            pending = calendarRangePending;
            calendarRangePending = null;
            running = calendarRangeRunning;
            wake = calendarRangeWake;
            if (calendarRangeOwnershipClose is null)
            {
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                calendarRangeOwnershipClose = RunCalendarRangeCloseAsync(start.Task);
            }
            actual = calendarRangeOwnershipClose;
        }
        if (pending is not null) CompleteCalendarRangeRequest(pending, CalendarRangeOutcome.Closed, neverStarted: true);
        if (running is not null)
        {
            try { RequestCalendarRangeCancellation(running); }
            catch (Exception error)
            {
                lock (running.CancellationGate) running.CancellationFailure ??= error;
            }
        }
        // Cancellation setup cannot strand the already-retained close start.
        wake.TrySetResult();
        start?.TrySetResult();
        return actual;
    }

    private bool IsCalendarRangeOwnershipQuiescent()
    {
        Task? selector;
        Task? notification;
        Task? close;
        lock (calendarRangeOwnershipGate)
        {
            if (!calendarRangeOwnershipClosed) return false;
            selector = calendarRangeSelector?.Actual;
            notification = calendarNotificationFlight?.Actual;
            close = calendarRangeOwnershipClose;
        }
        // An envelope setup fault is not evidence that its original producers or
        // delayed Core observers settled. Physical retirement needs all of them.
        return close?.IsCompleted == true && (selector is null || selector.IsCompleted) &&
            (notification is null || notification.IsCompleted) &&
            calendarRangeAdmission.CloseAdmission().IsCompleted &&
            calendarNotificationAdmission.CloseAdmission().IsCompleted;
    }

    private async Task RetryCalendarRangeObserverAtCloseAsync(CalendarRangeSelectorFlight flight)
    {
        await flight.BindingFinished.Task.ConfigureAwait(false);
        if (flight.SetupFailure is null) return;
        lock (calendarRangeOwnershipGate)
            if (!calendarRangeOwnershipClosed) throw new InvalidOperationException("Calendar retry requires permanently closed intake.");
        try { flight.Reservation.Bind(flight.Actual!); }
        catch (Exception error) { flight.RetryFailure = error; throw; }
        // The pending pure descriptor was removed by close before this signal.
        // The exact selector exits through its closed/no-work branch.
        flight.Start.TrySetResult();
    }

    private async Task RetryCalendarNotificationObserverAtCloseAsync(CalendarNotificationFlight flight)
    {
        await flight.BindingFinished.Task.ConfigureAwait(false);
        if (flight.SetupFailure is null) return;
        lock (calendarRangeOwnershipGate)
            if (!calendarRangeOwnershipClosed) throw new InvalidOperationException("Calendar retry requires permanently closed intake.");
        try { flight.Reservation.Bind(flight.Actual!); }
        catch (Exception error) { flight.RetryFailure = error; throw; }
        // RunCalendarNotificationAsync checks permanent closure before its
        // original dispatcher/native producer can be invoked.
        flight.Start.TrySetResult();
    }

    private async Task RunCalendarRangeCloseAsync(Task start)
    {
        await start.ConfigureAwait(false);
        CalendarRangeSelectorFlight? selector;
        CalendarNotificationFlight? notification;
        lock (calendarRangeOwnershipGate)
        { selector = calendarRangeSelector; notification = calendarNotificationFlight; }
        Exception? first;
        lock (calendarRangeOwnershipGate) first = calendarRangeOwnershipFailure;
        void Remember(int index, Exception error)
        {
            lock (calendarRangeOwnershipGate)
            {
                first ??= error;
                calendarRangeCloseFailures[index] = error;
            }
        }
        async Task Join(Task? task, int index)
        {
            if (task is null) return;
            try { await task.ConfigureAwait(false); }
            catch (Exception error) { Remember(index, error); }
        }
        Task? rangeDrain = null;
        Task? notificationDrain = null;
        try { rangeDrain = calendarRangeAdmission.CloseAdmission(); }
        catch (Exception error) { Remember(0, error); }
        try { notificationDrain = calendarNotificationAdmission.CloseAdmission(); }
        catch (Exception error) { Remember(1, error); }
        // Both retry children and all actual producer/drain joins start before
        // the aggregate await. One unknown flight cannot skip another owner.
        var rangeRetry = selector is null ? Task.CompletedTask : RetryCalendarRangeObserverAtCloseAsync(selector);
        var notificationRetry = notification is null ? Task.CompletedTask : RetryCalendarNotificationObserverAtCloseAsync(notification);
        await Task.WhenAll(Join(rangeRetry, 2), Join(notificationRetry, 3),
            Join(selector?.Actual, 4), Join(notification?.Actual, 5),
            Join(rangeDrain, 6), Join(notificationDrain, 7)).ConfigureAwait(false);
        lock (calendarRangeOwnershipGate) first = calendarRangeOwnershipFailure ?? first;
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}
