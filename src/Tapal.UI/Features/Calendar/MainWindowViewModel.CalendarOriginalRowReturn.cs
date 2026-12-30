// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Avalonia.Threading;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // The caller's existing admitted Journal action retains this complete Task.
    // This introduces no new dispatcher, query, navigation or lifetime owner.
    private async Task<bool> ReturnToLinkedCalendarAsync(JournalCalendarReference borrowed, Func<bool> isCurrent, Action? beforeNavigation = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(isCurrent);
        var source = (JournalCalendarReference)LocalJournalInput.Capture(borrowed);
        var actor = statusPresentationActor;
        bool BaseCurrent() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) && !calendarRangeOwnershipClosed &&
            ReferenceEquals(actor, statusPresentationActor) && statusPresentationActor is not { IsCurrentActor: false };
        bool OwnsCaller() => BaseCurrent() && isCurrent() && BaseCurrent();
        if (!OwnsCaller() || !CanOpenCalendarWorkspace) return false;
        OpenCalendarWorkspace(OwnsCaller, beforeNavigation);
        if (!OwnsCaller() || !IsCalendarWorkspaceVisible) return false;
        var route = selectedNavigationItem;
        var routeRevision = calendarWorkspaceRouteRevision;
        bool OwnsRoute() => OwnsCaller() && ReferenceEquals(route, selectedNavigationItem) &&
            routeRevision == calendarWorkspaceRouteRevision && IsCalendarWorkspaceVisible;
        if (!OwnsRoute()) return false;
        var receipt = await LoadCalendarAsync(CancellationToken.None, CalendarViewMode.Agenda);
        if (!receipt.IsComplete || receipt.Request is not { } request || !OwnsRoute() || !IsCurrentCalendarRange(request)) return false;
        bool Owns() => OwnsRoute() && IsCurrentCalendarRange(request);
        CalendarEventViewModel? FindPublished() => CalendarEvents.Concat(CalendarCancelledOccurrences)
            .FirstOrDefault(row => Matches(row.OriginalRowObservation));
        bool Matches(CalendarRowObservation? observed) => observed is not null &&
            string.Equals(observed.DatabaseEpoch, source.DatabaseEpoch, StringComparison.Ordinal) &&
            string.Equals(observed.Version.EventId, source.EventId, StringComparison.Ordinal) &&
            string.Equals(observed.Version.Incarnation, source.Incarnation, StringComparison.Ordinal);
        var row = FindPublished();
        if (row is null)
        {
            if (!Owns() || request.SourceSnapshot is not { RowVersions: { } versions } snapshot ||
                !string.Equals(snapshot.DatabaseEpoch, source.DatabaseEpoch, StringComparison.Ordinal)) return false;
            CalendarEvent? original = null;
            for (var index = 0; index < snapshot.Events.Count; index++)
                if (string.Equals(versions[index].EventId, source.EventId, StringComparison.Ordinal) &&
                    string.Equals(versions[index].Incarnation, source.Incarnation, StringComparison.Ordinal))
                { original = snapshot.Events[index]; break; }
            if (original is null || !Owns()) return false;
            var context = request.Context;
            var interval = CalendarTemporalPresentation.Resolve(original, context);
            var anchor = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(interval.StartsAt, context).DateTime);
            var target = new CalendarWorkspaceNavigationTarget(CalendarWorkspaceNavigationKind.Day, anchor, CalendarViewMode.Agenda, false);
            if (!Owns()) return false;
            receipt = await LoadCalendarAsync(CancellationToken.None, CalendarViewMode.Agenda, workspaceTarget: target);
            if (!receipt.IsComplete || receipt.Request is not { } anchored || !ReferenceEquals(anchored.Context, context)) return false;
            request = anchored;
            if (!Owns()) return false;
            row = FindPublished();
        }
        if (row is null || !Owns() || request.Workspace is not { } scope ||
            calendarWorkspaceSnapshot is not { State: Innvt.Framework.Modules.Calendar.CalendarPresentationState.Ready } ready ||
            !ReferenceEquals(ready.Scope, scope) || !IsCurrentCalendarWorkspaceScope(scope)) return false;
        void CaptureOwnedSelection() => request.CurrentSelection = CaptureCalendarRangeSelection();
        if (row.IsRecurrenceCancellation)
        {
            if (!TrySetOriginalImportCalendarSelectionOwned(null, Owns, CaptureOwnedSelection) ||
                !TrySetOriginalImportCalendarCancellationOwned(row, Owns, CaptureOwnedSelection)) return false;
        }
        else if (!TrySetOriginalImportCalendarCancellationOwned(null, Owns, CaptureOwnedSelection) ||
                 !TrySetOriginalImportCalendarSelectionOwned(row, Owns, CaptureOwnedSelection)) return false;
        if (!Owns()) return false;
        RefreshCalendarWorkspaceSelection();
        return Owns() && Matches(row.OriginalRowObservation) &&
            ReferenceEquals(row.IsRecurrenceCancellation ? SelectedCalendarCancelledOccurrence : SelectedCalendarEvent, row);
    }
}
