using Tapal.App.Services;
using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Domain;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long calendarLoadGeneration;
    private bool calendarRangeLoading;
    private const string CalendarReminderUncertainReceiptNotice =
        "Calendar notifications are held because a previous delivery receipt could not be saved. Review delivery history before retrying.";
    private bool calendarReminderReceiptUncertain;
    private string? calendarRangeHoldReason;
    private int calendarConflictTotal;
    private IReadOnlyDictionary<string, int> calendarConflictCounts = new Dictionary<string, int>();
    private int calendarReminderTotal;
    private int calendarReminderDueTotal;
    private int calendarReminderHeldTotal;
    private string? calendarReminderHoldReason;
    private long calendarReminderLoadGeneration;
    private sealed record CalendarReminderAlertSnapshot(
        IReadOnlyList<CalendarReminderAlertViewModel> Alerts,
        int UncertainClaims);

    public string CalendarCrossAccountFreeBusySummary
    {
        get
        {
            if (calendarRangeLoading || calendarRangeHoldReason is not null)
            {
                return calendarRangeHoldReason ?? "Calendar availability is refreshing.";
            }

            try
            {
                var (startsAt, endsAt, _) = calendarRangeCurrent is { Range: var currentRange }
                    ? currentRange
                    : CurrentCalendarRange();
                if (endsAt <= startsAt)
                {
                    return "Calendar availability range is unavailable.";
                }

                var entries = CalendarEvents.Select(item => (
                    item.Event,
                    !string.IsNullOrWhiteSpace(item.Event.SourceAccountId)
                        ? item.Event.SourceAccountId!
                        : "local",
                    item.IsRecurrenceCancellation));
                return CalendarFreeBusyAggregator.Aggregate(entries, startsAt, endsAt).Headline;
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message;
            }
        }
    }

    private static bool TryCreateCalendarExportSource(CalendarEventViewModel item,
        out CalendarEvent source, out string error)
    {
        if (item.OccurrenceProjection?.IsSeriesMember == true)
            return CalendarEditorViewModel.TryCreateOccurrenceEditSource(item, out source, out error);
        source = item.Event;
        error = string.Empty;
        return true;
    }

    private Task<CalendarOccurrenceQueryResult> QueryCalendarOccurrencesAsync(DateTimeOffset start,
        DateTimeOffset end, TimeZoneInfo context, CancellationToken cancellationToken) =>
        CalendarOccurrenceQueryService.QueryAsync(personalInformationService,
            new(CalendarOccurrenceAccountScope.AllAccounts, [], IncludeLocal: true),
            new(start, end, context), CalendarSourceReadLimits.Default,
            CalendarOccurrenceLimits.Default, cancellationToken);

    private static CalendarOccurrenceResult RequireCompleteCalendarOccurrences(CalendarOccurrenceQueryResult result)
    {
        if (result.IsComplete) return result.Expansion!;
        var reason = result.SourceStatus != CalendarSourceReadStatus.Complete
            ? result.SourceStatus == CalendarSourceReadStatus.LimitExceeded
                ? "The calendar source set exceeds the current read limits."
                : "Some stored calendar data needs review."
            : result.Expansion?.Status switch
            {
                CalendarOccurrenceStatus.Unsupported => "A calendar rule or time zone is not supported for this range.",
                CalendarOccurrenceStatus.Conflict => "Calendar recurrence identities or exceptions conflict.",
                CalendarOccurrenceStatus.ResourceLimit => "The calendar occurrence calculation exceeds the current limits.",
                _ => "Some calendar dates or recurrence data could not be interpreted."
            };
        throw new InvalidOperationException(reason + " Calendar results are held until this is resolved.");
    }

    private Task<CalendarRangeReceipt> LoadCalendarAsync(CancellationToken cancellationToken,
        CalendarViewMode? mode = null, bool companion = false, bool auditMode = false,
        CalendarWorkspaceNavigationTarget? workspaceTarget = null) =>
        RequestCalendarRangeAsync(cancellationToken, mode, companion, auditMode, workspaceTarget: workspaceTarget);

    private async Task<bool> LoadCalendarRangeCoreAsync(CalendarRangeRequest request,
        CancellationToken cancellationToken)
    {
        bool Owns() => IsCurrentCalendarRange(request);
        var selection = request.Selection;
        bool OwnsSelection() => Owns() && OwnsCalendarRangeSelection(selection);
        bool Step(Action action, Func<bool>? current = null)
        {
            var owns = current ?? OwnsSelection;
            if (!owns()) return false;
            action();
            return owns();
        }
        var selectedKey = selection.EventKey;
        var selectedCancellationKey = selection.CancellationKey;
        void CaptureStoredSelection() => request.CurrentSelection = selection = CaptureCalendarRangeSelection();
        var complete = false;
        try
        {
            if (!OwnsSelection()) return false;
            if (!PublishCalendarWorkspaceState(request, Innvt.Framework.Modules.Calendar.CalendarPresentationState.Loading, request.Range.Label)) return false;
            if (request.RangeFailure is { } planningFailure) throw planningFailure;
            // The callback-free hold was installed at intake, before publishing
            // a new mode or range label over the previously rendered rows.
            if (!Step(() => SelectedCalendarViewMode = request.Mode) ||
                !Step(() => CalendarRangeLabel = request.Range.Label) ||
                !Step(() => CalendarLoading.SetLoading("Loading agenda...")) ||
                !Step(() => NotifyCalendarCompanionChanged(OwnsSelection))) return false;
            var queried = await QueryCalendarOccurrencesAsync(
                request.Range.StartsAt, request.Range.EndsAt, request.Context, cancellationToken);
            var result = RequireCompleteCalendarOccurrences(queried);
            var items = result.Occurrences.Select(item => new CalendarEventViewModel(item, request.Context,
                queried.OriginalRows.GetValueOrDefault(item.SourceEventId))).ToArray();
            var conflicts = await Task.Run(() => BuildCalendarConflicts(items, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!OwnsSelection()) return false;
            if (!MutateMailRefreshCollection(CalendarEvents, CalendarEvents.Clear, OwnsSelection) ||
                !MutateMailRefreshCollection(CalendarConflicts, CalendarConflicts.Clear, OwnsSelection) ||
                !MutateMailRefreshCollection(CalendarCancelledOccurrences, CalendarCancelledOccurrences.Clear, OwnsSelection)) return false;
            foreach (var item in items)
                if (!MutateMailRefreshCollection(CalendarEvents, () => CalendarEvents.Add(item), OwnsSelection)) return false;
            foreach (var conflict in conflicts.Items)
                if (!MutateMailRefreshCollection(CalendarConflicts, () => CalendarConflicts.Add(conflict), OwnsSelection)) return false;
            foreach (var item in result.Cancellations)
                if (!MutateMailRefreshCollection(CalendarCancelledOccurrences,
                        () => CalendarCancelledOccurrences.Add(new CalendarEventViewModel(item, request.Context,
                            queried.OriginalRows.GetValueOrDefault(item.SourceEventId))), OwnsSelection)) return false;
            if (!TrySetOriginalImportCalendarSelectionOwned(
                    CalendarEvents.FirstOrDefault(item => item.OccurrenceKey == selectedKey),
                    OwnsSelection, CaptureStoredSelection)) return false;
            if (!TrySetOriginalImportCalendarCancellationOwned(
                    CalendarCancelledOccurrences.FirstOrDefault(item => item.OccurrenceKey == selectedCancellationKey) ??
                    CalendarCancelledOccurrences.FirstOrDefault(), OwnsSelection, CaptureStoredSelection)) return false;
            calendarConflictTotal = conflicts.Total;
            calendarConflictCounts = conflicts.Counts;
            await ReloadCalendarReminderAlertsAsync(cancellationToken, OwnsSelection);
            cancellationToken.ThrowIfCancellationRequested();
            if (!OwnsSelection()) return false;
            // Ready and audit callbacks cannot authorize a complete projection
            // until this captured selection's rows and reminder child have settled.
            if (request.AuditMode && !Step(() => AddAudit("User", "Calendar view changed", request.Mode.ToString()), OwnsSelection)) return false;
            if (!Step(() => CalendarLoading.SetReady($"{CalendarEvents.Count} event(s)"), OwnsSelection)) return false;
            if (!OwnsSelection()) return false;
            calendarRangeLoading = false;
            calendarRangeHoldReason = null;
            if (!Step(() => NotifyCalendarCompanionChanged(OwnsSelection), OwnsSelection)) return false;
            if (request.Companion) companionLoadedAtUtc[CompanionRailKind.Calendar] = DateTimeOffset.UtcNow;
            if (!OwnsSelection()) return false;
            request.SourceSnapshot = queried.SourceSnapshot;
            complete = OwnsSelection() && PublishCompleteCalendarWorkspace(request, items);
            return complete;
        }
        catch (OperationCanceledException)
        {
            if (OwnsSelection())
            {
                calendarRangeHoldReason = "Calendar loading was cancelled; availability is unavailable.";
                NotifyCalendarCompanionChanged(OwnsSelection);
            }
            throw;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception) || exception is NotSupportedException or System.Data.Common.DbException)
        {
            if (!OwnsSelection()) return false;
            calendarRangeHoldReason = exception is InvalidOperationException
                ? exception.Message : "Calendar data could not be read completely. Availability is unavailable.";
            if (!Step(() => CalendarRangeLabel = request.Range.Label + " · Calendar unavailable") ||
                !Step(() => StatusText = calendarRangeHoldReason) ||
                !Step(() => CalendarLoading.SetError(calendarRangeHoldReason))) return false;
            NotifyCalendarCompanionChanged(OwnsSelection);
            if (OwnsSelection()) await ReloadCalendarReminderAlertsAsync(cancellationToken, OwnsSelection);
            return false;
        }
        finally
        {
            if (!complete && request.Generation == Interlocked.Read(ref calendarLoadGeneration))
            {
                calendarRangeLoading = false;
                calendarRangeHoldReason ??= "Calendar display refresh was interrupted; reload before using availability.";
            }
        }
    }

    private sealed record CalendarConflictSnapshot(IReadOnlyList<CalendarConflictViewModel> Items,
        int Total, IReadOnlyDictionary<string, int> Counts);

    private static CalendarConflictSnapshot BuildCalendarConflicts(IEnumerable<CalendarEventViewModel> events,
        CancellationToken cancellationToken)
    {
        var occupied = events.Where(IsCalendarEventBusyForConflicts)
            .Where(item => item.OccurrenceEndsAt > item.OccurrenceStartsAt)
            .OrderBy(item => item.OccurrenceStartsAt).ToArray();
        var starts = occupied.Select(item => item.OccurrenceStartsAt.UtcTicks).ToArray();
        var ends = occupied.Select(item => item.OccurrenceEndsAt.UtcTicks).Order().ToArray();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var pairEnds = 0;
        foreach (var item in occupied)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Boundary(starts, item.OccurrenceEndsAt.UtcTicks, inclusive: false) -
                Boundary(ends, item.OccurrenceStartsAt.UtcTicks, inclusive: true) - 1;
            counts.Add(item.OccurrenceKey, count);
            pairEnds = checked(pairEnds + count);
        }
        // Count every overlap, but retain only the presentation sample. The
        // per-occurrence counts do not depend on whether its pair is in that sample.
        var sample = new List<CalendarConflictViewModel>();
        for (var i = 0; i < occupied.Length && sample.Count < CalendarConflictLimit; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = occupied[i];
            for (var j = i + 1; j < occupied.Length && sample.Count < CalendarConflictLimit; j++)
            {
                var second = occupied[j];
                if (second.OccurrenceStartsAt >= first.OccurrenceEndsAt) break;
                sample.Add(new(first, second, second.OccurrenceStartsAt,
                    first.OccurrenceEndsAt < second.OccurrenceEndsAt ? first.OccurrenceEndsAt : second.OccurrenceEndsAt));
            }
        }
        return new(sample, pairEnds / 2, counts);

        static int Boundary(long[] values, long value, bool inclusive)
        {
            var low = 0;
            var high = values.Length;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (values[middle] < value || (inclusive && values[middle] == value)) low = middle + 1;
                else high = middle;
            }
            return low;
        }
    }

    private static bool IsCalendarEventBusyForConflicts(CalendarEventViewModel calendarEvent) =>
        !calendarEvent.IsRecurrenceCancellation &&
        NormalizeCalendarAvailabilityStatus(calendarEvent.Event.AvailabilityStatus) is not "Free";

    private async Task ReloadCalendarReminderAlertsAsync(CancellationToken cancellationToken,
        Func<bool>? current = null)
    {
        if (current is not null && !current()) return;
        var generation = Interlocked.Increment(ref calendarReminderLoadGeneration);
        bool Owns() => generation == Interlocked.Read(ref calendarReminderLoadGeneration) &&
            (current?.Invoke() ?? true);
        if (calendarReminderReceiptUncertain)
        {
            calendarReminderHoldReason ??= CalendarReminderUncertainReceiptNotice;
            CalendarReminderNotificationStatus = calendarReminderHoldReason;
            NotifyCalendarCompanionChanged(Owns);
            return;
        }
        calendarReminderHoldReason = "Calendar reminders are being calculated.";
        calendarReminderTotal = calendarReminderDueTotal = calendarReminderHeldTotal = 0;
        CalendarReminderAlerts.Clear();
        if (!Owns()) return;
        NotifyCalendarCompanionChanged(Owns);
        if (!Owns()) return;
        try
        {
            var snapshot = await LoadCalendarReminderAlertsAsync(cancellationToken);
            var alerts = snapshot.Alerts;
            if (!Owns()) return;
            calendarReminderTotal = alerts.Count;
            calendarReminderDueTotal = alerts.Count(alert => alert.CanNotify);
            calendarReminderHeldTotal = alerts.Count(alert => alert.IsLegacyHistoryAmbiguous) +
                snapshot.UncertainClaims;
            foreach (var alert in alerts.Take(CalendarReminderAlertLimit))
            {
                if (!Owns()) return;
                CalendarReminderAlerts.Add(alert);
                if (!Owns()) return;
            }
            CalendarReminderNotificationStatus = calendarReminderHeldTotal > 0
                ? $"{calendarReminderHeldTotal} reminder(s) held because earlier notification history or an uncertain delivery needs review."
                : calendarReminderDueTotal > 0
                    ? $"{calendarReminderDueTotal} calendar reminder(s) due for local notification."
                    : "No calendar reminders are due for local notification.";
            if (!Owns()) return;
            calendarReminderHoldReason = null;
        }
        catch (OperationCanceledException)
        {
            if (Owns())
                calendarReminderHoldReason = "Reminder loading was cancelled; due status is unavailable.";
            throw;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception) || exception is NotSupportedException or System.Data.Common.DbException)
        {
            if (!Owns()) return;
            calendarReminderHoldReason = "Calendar reminders are held until complete calendar data and secure delivery history are available.";
            CalendarReminderNotificationStatus = calendarReminderHoldReason;
            if (Owns()) AddAudit("TAPAL", "Calendar reminders held", exception.GetType().Name);
        }
        finally
        {
            if (Owns()) NotifyCalendarCompanionChanged(Owns);
        }
    }

    private async Task<CalendarReminderAlertSnapshot> LoadCalendarReminderAlertsAsync(
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var context = TimeZoneInfo.Local;
        // Preview alarms through seven days, with leads up to seven days.
        // Complete overlap expansion also retains arbitrarily long ongoing events.
        var result = RequireCompleteCalendarOccurrences(
            await QueryCalendarOccurrencesAsync(now.AddDays(-1).AddTicks(-1), now.AddDays(14).AddTicks(1), context, cancellationToken));
        var history = await calendarReminderNotificationService.LoadHistoryAsync(cancellationToken);
        var alerts = await Task.Run(() => BuildCalendarReminderAlerts(result.Occurrences, context, history, now,
            cancellationToken), cancellationToken);
        return new(alerts, history.UncertainKeys.Count);
    }

    private static IReadOnlyList<CalendarReminderAlertViewModel> BuildCalendarReminderAlerts(
        IReadOnlyList<CalendarOccurrence> occurrences, TimeZoneInfo context,
        CalendarReminderDeliveryHistory history, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var horizon = now.AddDays(7);
        var oldestEnd = now.AddDays(-1);
        var alerts = new List<CalendarReminderAlertViewModel>();
        foreach (var occurrence in occurrences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (occurrence.Timing.EndsAt < oldestEnd) continue;
            var item = new CalendarEventViewModel(occurrence, context);
            foreach (var minutes in item.ReminderOffsets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (occurrence.Timing.StartsAt.UtcTicks < minutes * TimeSpan.TicksPerMinute)
                    throw new InvalidOperationException("A calendar alarm lies outside the supported clock range. Notifications are held.");
                CalendarReminderIdentity identity;
                try { identity = CalendarReminderIdentity.Create(occurrence, minutes); }
                catch (ArgumentOutOfRangeException)
                { throw new InvalidOperationException("A calendar alarm cannot be represented in the current date context. Notifications are held."); }
                if (identity.ReminderAtUtc > horizon) continue;
                if (alerts.Count >= 10_000)
                    throw new InvalidOperationException("The complete reminder set exceeds the current limits. Notifications are held.");
                var state = history.GetState(identity);
                alerts.Add(new(identity, item, minutes, identity.ReminderAtUtc, now,
                    state == CalendarReminderDeliveryState.Delivered,
                    state == CalendarReminderDeliveryState.LegacyAmbiguous,
                    state == CalendarReminderDeliveryState.DeliveryUncertain));
            }
        }
        return alerts.OrderByDescending(alert => alert.CanNotify)
            .ThenBy(alert => alert.IsDelivered).ThenBy(alert => alert.ReminderAtUtc)
            .ThenBy(alert => alert.Key, StringComparer.Ordinal).ToArray();
    }
}
