// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Calendar.Core;
using Innvt.Framework.Core.Layout;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Design;
using Innvt.Framework.Modules.Calendar;
using Tapal.App.Services;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private CalendarWorkspaceScope? calendarWorkspaceScope;
    private CalendarWorkspaceData? calendarWorkspaceData;
    private CalendarPresentationSnapshot? calendarWorkspaceSnapshot;
    private CalendarPresentationTemplates? calendarWorkspaceTemplates;
    private CalendarDateJumpProposal? calendarWorkspaceDateJump;
    private DateOnly? calendarWorkspaceAnchor;
    private bool calendarWorkspaceSingleDay;
    private long calendarWorkspaceRouteRevision;

    public bool IsCalendarSection => SelectedNavigationItem.Section == ShellSection.Calendar;
    public bool IsCalendarWorkspaceVisible => IsCalendarSection && IsStartupComplete && IsMailWorkspaceVisible;
    public bool CanOpenCalendarWorkspace => AllowsAppEffect(TapalAppEffect.PersonalInformation) && !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && IsStartupComplete && !IsFirstRunOnboardingActive &&
        statusPresentationActor is not { IsCurrentActor: false };
    public string CalendarWorkspaceToolsLabel => ShellLocalization["calendar.workspace.tools"].Text;
    public double CalendarWorkspaceToolsHeight => AdaptiveLayoutBreakpoints.Default.BaseScrollableContentHeight;
    public Thickness CalendarWorkspaceMargin => new(DesignMetrics.GapMedium);
    public bool IsCalendarWorkspaceEmpty => calendarWorkspaceScope is { Mode: CalendarViewMode.Agenda } scope &&
        IsCurrentCalendarWorkspaceScope(scope) && calendarWorkspaceData is { Rows.Count: 0 } data &&
        ReferenceEquals(data.Scope, scope) && calendarWorkspaceSnapshot is { State: CalendarPresentationState.Ready } snapshot &&
        ReferenceEquals(snapshot.Scope, scope);
    public CalendarPresentationSnapshot? CalendarWorkspaceSnapshot =>
        calendarWorkspaceScope is { } scope && IsCurrentCalendarWorkspaceScope(scope) &&
            ReferenceEquals(calendarWorkspaceSnapshot?.Scope, scope)
            ? calendarWorkspaceSnapshot : null;

    public CalendarDateJumpProposal? CalendarWorkspaceDateJump =>
        calendarWorkspaceDateJump is { HasCurrentSource: true } input ? input : null;
    public bool HasCalendarWorkspaceDateJump => CalendarWorkspaceDateJump is not null;

    public CalendarNavigationIntent? CalendarWorkspaceRefreshIntent =>
        CalendarWorkspaceSnapshot is { Scope: CalendarWorkspaceScope scope }
            ? new(scope, scope.Refresh) : null;
    public CalendarBrowseProjectionSummary<CalendarCivilRequest, CalendarEventViewModel>? CalendarWorkspaceBrowseProjection
    {
        get
        {
            if (GetCurrentCalendarWorkspaceOccurrenceData() is not { } data) return null;
            var state = new CalendarBrowseState<CalendarCivilRequest, CalendarEventViewModel>();
            var attempt = state.Begin(data.Scope.CivilRequest, data.Scope.CivilRequest);
            var rows = data.Rows is CalendarEventViewModel[] arr ? arr : data.Rows.ToArray();
            var coverage = rows.Length >= data.Scope.CivilRequest.Configuration.MaximumRows
                ? CalendarReadCoverage.Truncated
                : CalendarReadCoverage.Complete;
            var result = new CalendarReadResult<CalendarEventViewModel>(
                rows,
                coverage,
                data.Scope.CivilRequest.Configuration.MaximumRows);
            state.TryApply(attempt, result);
            return CalendarBrowseProjectionHelper.BuildSummary(
                state,
                row => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.OccurrenceStartsAt, data.Scope.Context).DateTime));
        }
    }
    public bool HasCalendarWorkspaceOccurrenceObservation => GetCurrentCalendarWorkspaceOccurrenceData() is not null;
    public CalendarWorkspaceOccurrencePresentation? CalendarWorkspaceOccurrenceObservation
    {
        get
        {
            var data = GetCurrentCalendarWorkspaceOccurrenceData();
            if (data is null) return null;
            var text = ShellLocalization;
            var observed = TimeZoneInfo.ConvertTime(data.ObservedAt, data.Scope.Context);
            var observation = data.OccurrenceObservation;
            string EventText(CalendarEventViewModel row) => LanguageTags.IsolateDisplaySegment(row.Summary);
            string CountText(string key, int count) => count > 1
                ? text.Format(key, [SafeTextFormatter.Value(count, data.Scope.Culture)]).Text : "";
            var ongoing = observation.Ongoing is { } active
                ? text["calendar.workspace.observation-ongoing"].Text + ": " + EventText(active)
                : text["calendar.workspace.observation-no-ongoing"].Text;
            var upcoming = observation.Upcoming is { } next
                ? text["calendar.workspace.observation-next"].Text + ": " + EventText(next) +
                    " · " + LanguageTags.IsolateDisplaySegment(SafeTextFormatter.Value(
                        TimeZoneInfo.ConvertTime(next.OccurrenceStartsAt, data.Scope.Context), data.Scope.Culture, "g"))
                : text["calendar.workspace.observation-no-next"].Text;
            var starting = observation.Starting is { } point
                ? text["calendar.workspace.observation-starting"].Text + ": " + EventText(point) : "";
            return new(text["calendar.workspace.observation-scope"].Text + " · " + LanguageTags.IsolateDisplaySegment(data.RangeLabel),
                text.Format("calendar.workspace.observation-updated", [
                    LanguageTags.IsolateDisplaySegment(SafeTextFormatter.Value(observed, data.Scope.Culture, "g") + " " +
                        SafeTextFormatter.Value(observed, data.Scope.Culture, "zzz")),
                    LanguageTags.IsolateDisplaySegment(data.Scope.Context.Id)]).Text,
                ongoing, CountText("calendar.workspace.observation-ongoing-count", observation.OngoingCount),
                upcoming, CountText("calendar.workspace.observation-same-start-count", observation.UpcomingStartCount),
                starting, CountText("calendar.workspace.observation-same-start-count", observation.StartingCount), observation.Starting is not null,
                text["calendar.workspace.observation-help"].Text);
        }
    }

    private enum CalendarWorkspaceNavigationKind { Previous, Next, Today, Agenda, Month, Day, Week, Date, Refresh }
    private sealed record CalendarWorkspaceNavigationTarget(CalendarWorkspaceNavigationKind Kind,
        DateOnly? Anchor, CalendarViewMode Mode, bool SingleDay);
    private sealed record CalendarWorkspaceDay(DateOnly Date);

    // This identity and every borrowed command payload are immutable. Data settlement
    // is a separate record; a complete receipt alone never grants presentation rights.
    private sealed class CalendarWorkspaceScope
    {
        public CalendarWorkspaceScope(DateOnly anchor, TimeZoneInfo context,
            CalendarViewMode mode, bool singleDay, ShellNavigationItem route,
            long routeRevision, StatusPresentationActorBinding? actor, CultureInfo culture)
        {
            Anchor = anchor;
            Context = context;
            Mode = mode;
            SingleDay = singleDay;
            Route = route;
            RouteRevision = routeRevision;
            Actor = actor;
            Culture = culture;
            // One captured pure policy supplies this scope's dates and cursors.
            // The original unknown-mode fallback remains Agenda-shaped only.
            var civil = new CalendarCivilRequest(anchor, mode switch
            {
                CalendarViewMode.Month => CalendarCivilMode.Month,
                CalendarViewMode.Day => CalendarCivilMode.Day,
                CalendarViewMode.Week => CalendarCivilMode.Week,
                _ => CalendarCivilMode.Agenda
            }, singleDay, new CalendarCivilConfiguration(
                culture.DateTimeFormat.FirstDayOfWeek,
                CalendarMonthCursorPolicy.FirstOfMonth, CalendarBoundaryPolicy.Unavailable,
                monthGrid: true, agendaNavigationDays: 45, agendaLookBehindDays: 7,
                agendaForwardExclusiveDays: 45, maximumRows: CalendarTimelineLimits.MaximumEntries,
                selectableTruncated: false));
            CivilRequest = civil;
            Days = CaptureDisplayDays(civil);
            Previous = Move(civil, mode, -1);
            Next = Move(civil, mode, 1);
            Today = new(CalendarWorkspaceNavigationKind.Today, null, mode, singleDay);
            Agenda = new(CalendarWorkspaceNavigationKind.Agenda, anchor, CalendarViewMode.Agenda, false);
            Month = new(CalendarWorkspaceNavigationKind.Month, anchor, CalendarViewMode.Month, false);
            Day = new(CalendarWorkspaceNavigationKind.Day, anchor, CalendarViewMode.Day, false);
            Week = new(CalendarWorkspaceNavigationKind.Week, anchor, CalendarViewMode.Week, false);
            Refresh = new(CalendarWorkspaceNavigationKind.Refresh, anchor, mode, singleDay);
        }

        public DateOnly Anchor { get; }
        public TimeZoneInfo Context { get; }
        public CalendarViewMode Mode { get; }
        public bool SingleDay { get; }
        public CalendarCivilRequest CivilRequest { get; }
        public ShellNavigationItem Route { get; }
        public long RouteRevision { get; }
        public StatusPresentationActorBinding? Actor { get; }
        public CultureInfo Culture { get; }
        public IReadOnlyList<CalendarWorkspaceDay?> Days { get; }
        public CalendarWorkspaceNavigationTarget? Previous { get; }
        public CalendarWorkspaceNavigationTarget? Next { get; }
        public CalendarWorkspaceNavigationTarget Today { get; }
        public CalendarWorkspaceNavigationTarget Agenda { get; }
        public CalendarWorkspaceNavigationTarget Month { get; }
        public CalendarWorkspaceNavigationTarget Day { get; }
        public CalendarWorkspaceNavigationTarget Week { get; }
        public CalendarWorkspaceNavigationTarget Refresh { get; }

        private static CalendarWorkspaceNavigationTarget? Move(
            CalendarCivilRequest civil, CalendarViewMode mode, int direction)
        {
            var date = CalendarCivilPlanner.Move(civil, direction);
            return date is { } available
                ? new(direction < 0 ? CalendarWorkspaceNavigationKind.Previous : CalendarWorkspaceNavigationKind.Next,
                    available, mode, civil.SingleDay)
                : null;
        }

        private static IReadOnlyList<CalendarWorkspaceDay?> CaptureDisplayDays(CalendarCivilRequest civil)
        {
            var dates = CalendarCivilPlanner.CaptureDisplayDays(civil);
            if (dates.Count == 0) return Array.Empty<CalendarWorkspaceDay?>();
            // App command payloads keep their original day-wrapper identity.
            var slots = new CalendarWorkspaceDay?[dates.Count];
            for (var index = 0; index < slots.Length; index++)
                if (dates[index] is { } date) slots[index] = new(date);
            return Array.AsReadOnly(slots);
        }
    }

    private sealed record CalendarWorkspaceData(CalendarWorkspaceScope Scope,
        IReadOnlyList<CalendarEventViewModel> Rows, IReadOnlyList<CalendarMonthDay> MonthDays,
        IReadOnlyList<IReadOnlyList<CalendarPresentationEntry>> DayEntryGroups,
        IReadOnlyList<CalendarPresentationEntry> AgendaEntries, string RangeLabel, CalendarTimelinePresentation? Timeline,
        CalendarRangeRequest Request, CalendarOccurrenceSourceSnapshot SourceSnapshot,
        long NavigationIntent, long CompanionIntent, DateTimeOffset ObservedAt,
        CalendarWorkspaceOccurrenceProjection OccurrenceObservation);

    private DateOnly? calendarSelectedMonthDate;

    private sealed record CalendarWorkspaceOccurrenceProjection(CalendarEventViewModel? Ongoing, int OngoingCount,
        CalendarEventViewModel? Upcoming, int UpcomingStartCount, CalendarEventViewModel? Starting, int StartingCount);

    private CalendarWorkspaceData? GetCurrentCalendarWorkspaceOccurrenceData()
    {
        if (calendarWorkspaceData is not { } data) return null;
        bool Current() => Dispatcher.UIThread.CheckAccess() && ReferenceEquals(calendarWorkspaceData, data) &&
            !IsCalendarLoadingState && !IsCalendarErrorState &&
            data.Request.Failure is null && data.Request.CancellationFailure is null &&
            data.Request.DisposalFailure is null && data.Request.PresentationFailure is null &&
            !Volatile.Read(ref data.Request.CancellationRequested) && !data.Request.CallerToken.IsCancellationRequested &&
            IsCurrentCalendarWorkspaceScope(data.Scope) && IsLatestCalendarRange(data.Request) &&
            calendarWorkspaceSnapshot is { State: CalendarPresentationState.Ready } snapshot &&
            ReferenceEquals(snapshot.Scope, data.Scope) && ReferenceEquals(calendarRangeCurrent, data.Request) &&
            ReferenceEquals(data.Request.SourceSnapshot, data.SourceSnapshot) &&
            ReferenceEquals(data.Request.Context, data.Scope.Context) && ReferenceEquals(data.Scope.Context, TimeZoneInfo.Local) &&
            data.NavigationIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]) &&
            data.CompanionIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        // A preview choice is not source replacement. Do not borrow the old query's
        // selected-row/edit witness or the independent reminder window as authority.
        return Current() && (data.Request.ImportAuthority?.Invoke() ?? true) && Current() ? data : null;
    }

    private static CalendarWorkspaceOccurrenceProjection ObserveCalendarWorkspaceOccurrences(
        IReadOnlyList<CalendarEventViewModel> rows, DateTimeOffset observedAt)
    {
        CalendarEventViewModel? ongoing = null, upcoming = null, starting = null;
        var ongoingCount = 0; var upcomingCount = 0; var startingCount = 0;
        foreach (var row in rows)
        {
            if (row.IsRecurrenceCancellation) continue;
            if (row.OccurrenceEndsAt < row.OccurrenceStartsAt)
                throw new InvalidOperationException("The completed Calendar source contains an invalid interval.");
            if (row.OccurrenceStartsAt == observedAt && row.OccurrenceEndsAt == observedAt)
            {
                startingCount = checked(startingCount + 1);
                if (starting is null || Compare(row, starting) < 0) starting = row;
            }
            else if (row.OccurrenceStartsAt <= observedAt && observedAt < row.OccurrenceEndsAt)
            {
                ongoingCount = checked(ongoingCount + 1);
                if (ongoing is null || Compare(row, ongoing) < 0) ongoing = row;
            }
            else if (row.OccurrenceStartsAt > observedAt)
            {
                if (upcoming is null || row.OccurrenceStartsAt < upcoming.OccurrenceStartsAt)
                {
                    upcoming = row; upcomingCount = 1;
                }
                else if (row.OccurrenceStartsAt == upcoming.OccurrenceStartsAt)
                {
                    upcomingCount = checked(upcomingCount + 1);
                    if (Compare(row, upcoming) < 0) upcoming = row;
                }
            }
        }
        return new(ongoing, ongoingCount, upcoming, upcomingCount, starting, startingCount);

        static int Compare(CalendarEventViewModel first, CalendarEventViewModel second)
        {
            var order = first.OccurrenceStartsAt.CompareTo(second.OccurrenceStartsAt);
            if (order == 0) order = first.OccurrenceEndsAt.CompareTo(second.OccurrenceEndsAt);
            return order == 0 ? StringComparer.Ordinal.Compare(first.OccurrenceKey, second.OccurrenceKey) : order;
        }
    }

    private void NotifyCalendarWorkspaceOccurrencePresentation(Func<bool> current)
    {
        foreach (var name in new[] { nameof(CalendarWorkspaceOccurrenceObservation),
                     nameof(HasCalendarWorkspaceOccurrenceObservation), nameof(CalendarWorkspaceRefreshIntent),
                     nameof(CalendarWorkspaceBrowseProjection) })
        {
            if (!current()) return;
            OnPropertyChanged(name);
            if (!current()) return;
        }
    }

    private CalendarWorkspaceScope? CaptureCalendarWorkspaceRequest(CalendarViewMode mode, TimeZoneInfo context,
        CalendarWorkspaceNavigationTarget? target)
    {
        if (!IsCalendarWorkspaceVisible || statusPresentationActor?.IsHeadless == true || !Dispatcher.UIThread.CheckAccess()) return null;
        // Today is observed once in the same captured context as the real query.
        var anchor = target?.Kind == CalendarWorkspaceNavigationKind.Today
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, context).DateTime)
            : target?.Anchor ?? calendarWorkspaceAnchor ??
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, context).DateTime);
        var singleDay = target?.SingleDay ?? (mode == SelectedCalendarViewMode && calendarWorkspaceSingleDay);
        return new(anchor, context, mode, singleDay, selectedNavigationItem,
            calendarWorkspaceRouteRevision, statusPresentationActor,
            CultureInfo.ReadOnly((CultureInfo)CultureInfo.CurrentCulture.Clone()));
    }

    private bool IsCurrentCalendarWorkspaceScope(object candidate) => candidate is CalendarWorkspaceScope scope &&
        ReferenceEquals(scope, calendarWorkspaceScope) && !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && !calendarRangeOwnershipClosed &&
        ReferenceEquals(scope.Actor, statusPresentationActor) && statusPresentationActor is not { IsCurrentActor: false } &&
        calendarRangeCurrent is { } currentRequest && ReferenceEquals(currentRequest.Workspace, scope) &&
        ReferenceEquals(scope.Context, currentRequest.Context) &&
        ReferenceEquals(scope.Route, selectedNavigationItem) && IsCalendarWorkspaceVisible &&
        scope.RouteRevision == calendarWorkspaceRouteRevision;

    private void CloseCalendarWorkspacePresentation()
    {
        var navigationIntent = Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]);
        var companionIntent = Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        calendarWorkspaceScope = null;
        calendarWorkspaceData = null;
        calendarWorkspaceSnapshot = null;
        calendarWorkspaceDateJump = null;
        calendarSelectedMonthDate = null;
        OnPropertyChanged(nameof(CalendarWorkspaceSnapshot));
        OnPropertyChanged(nameof(IsCalendarWorkspaceEmpty));
        OnPropertyChanged(nameof(CalendarWorkspaceDateJump));
        OnPropertyChanged(nameof(HasCalendarWorkspaceDateJump));
        NotifyCalendarWorkspaceOccurrencePresentation(() => calendarWorkspaceScope is null &&
            calendarWorkspaceSnapshot is null && calendarWorkspaceData is null &&
            navigationIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]) &&
            companionIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]));
    }

    private void AdvanceCalendarWorkspaceRoute()
    {
        checked { calendarWorkspaceRouteRevision++; }
        CloseCalendarWorkspacePresentation();
        OnPropertyChanged(nameof(IsCalendarSection));
        OnPropertyChanged(nameof(IsCalendarWorkspaceVisible));
        OnPropertyChanged(nameof(CanOpenCalendarWorkspace));
    }

    private void LoadCurrentCalendarWorkspaceRoute(ShellNavigationItem route)
    {
        if (!ReferenceEquals(route, selectedNavigationItem) || !IsCalendarWorkspaceVisible || !initialized) return;
        // The existing once-bound selector owns the actual query/publication/finally.
        // This is its pure caller receipt, not another owner or a queued workflow.
        _ = LoadCalendarAsync(CancellationToken.None);
    }

    private void OpenCalendarWorkspace(Func<bool>? current = null, Action? beforeNavigation = null,
        Action? beforeCompanion = null, bool loadCalendarRoute = true)
    {
        bool MayOpen() => CanOpenCalendarWorkspace && (current?.Invoke() ?? true) && CanOpenCalendarWorkspace;
        if (!MayOpen()) return;
        EnsureContentWorkspaceVisible();
        if (!MayOpen()) return;
        if (beforeCompanion is null) SelectedCompanionItem = null;
        else
        {
            beforeCompanion();
            if (!MayOpen() || !SetFilesSurfaceProperty(ref selectedCompanionItem, null,
                    FilesSurfaceProperty.SelectedCompanionItem, nameof(SelectedCompanionItem),
                    OnSelectedCompanionItemChanged, MayOpen,
                    (value, owns) => OnSelectedCompanionItemChanged(value, owns))) return;
        }
        if (!MayOpen() || SelectedCompanionItem is not null) return;
        var route = NavigationItems.First(item => item.Section == ShellSection.Calendar);
        if (ReferenceEquals(selectedNavigationItem, route))
        {
            if (loadCalendarRoute) LoadCurrentCalendarWorkspaceRoute(route);
        }
        else
        {
            // An optional original caller marks this deliberate handoff only.
            // Reentrant navigation before the marker cannot inherit that mark.
            beforeNavigation?.Invoke();
            if (!MayOpen() || SelectedCompanionItem is not null) return;
            if (beforeCompanion is null) SelectedNavigationItem = route;
            else
                SetFilesSurfaceProperty(ref selectedNavigationItem, route,
                    FilesSurfaceProperty.SelectedNavigationItem, nameof(SelectedNavigationItem),
                    OnSelectedNavigationItemChanged, MayOpen,
                    (value, owns) => OnSelectedNavigationItemChanged(value, owns, loadCalendarRoute: loadCalendarRoute));
        }
    }

    internal void SetCalendarWorkspaceTemplates(CalendarPresentationTemplates templates)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed || statusPresentationActor is { IsCurrentActor: false }) return;
        // Typed resources are immutable, profile-VM-lived template references.
        // They own no renderer or subscription; CalendarView owns those lifetimes.
        calendarWorkspaceTemplates = templates;
        if (calendarWorkspaceScope is not { } scope || !IsCurrentCalendarWorkspaceScope(scope)) return;
        PublishCalendarWorkspaceSnapshot(scope,
            calendarWorkspaceData?.Scope == scope ? CalendarPresentationState.Ready :
            calendarRangeLoading ? CalendarPresentationState.Loading : CalendarPresentationState.Error,
            calendarWorkspaceData?.RangeLabel ?? CalendarRangeLabel);
    }

    private bool PublishCalendarWorkspaceState(CalendarRangeRequest request, CalendarPresentationState state, string label)
    {
        if (request.Workspace is not { } scope) return true;
        if (!IsCurrentCalendarRange(request) || !IsCurrentCalendarWorkspaceScope(scope)) return false;
        if (state != CalendarPresentationState.Ready) calendarWorkspaceData = null;
        PublishCalendarWorkspaceSnapshot(scope, state, label);
        return IsCurrentCalendarRange(request) && IsCurrentCalendarWorkspaceScope(scope);
    }

    private bool PublishCompleteCalendarWorkspace(CalendarRangeRequest request,
        IReadOnlyList<CalendarEventViewModel> rows)
    {
        if (request.Workspace is not { } scope) return true;
        Dispatcher.UIThread.VerifyAccess();
        if (!IsCurrentCalendarRange(request) || !IsCurrentCalendarWorkspaceScope(scope) ||
            request.SourceSnapshot is not { } source) return false;
        var observedAt = DateTimeOffset.UtcNow;
        var navigationIntent = Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]);
        var companionIntent = Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        var completeRows = Array.AsReadOnly(rows.ToArray());
        var observation = ObserveCalendarWorkspaceOccurrences(completeRows, observedAt);
        var entries = completeRows.Select(row => new CalendarPresentationEntry(row,
            new CalendarEntrySelectionIntent(scope, row), LanguageTags.IsolateDisplaySegment(row.AccessibilityLabel))).ToArray();
        var (days, dayEntryGroups) = BuildCalendarWorkspaceMonth(scope, entries, complete: true);
        var timeline = BuildCalendarWorkspaceTimeline(request, entries);
        if (scope.Mode != CalendarViewMode.Month)
        {
            calendarSelectedMonthDate = null;
        }
        if (!IsCurrentCalendarRange(request) || !IsCurrentCalendarWorkspaceScope(scope) ||
            !ReferenceEquals(request.SourceSnapshot, source) ||
            navigationIntent != Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]) ||
            companionIntent != Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem])) return false;
        var data = new CalendarWorkspaceData(scope, completeRows, days, dayEntryGroups,
            scope.Mode == CalendarViewMode.Month ? Array.Empty<CalendarPresentationEntry>() : Array.AsReadOnly(entries), request.Range.Label,
            timeline, request, source, navigationIntent, companionIntent, observedAt, observation);
        calendarWorkspaceData = data;
        var publication = PublishCalendarWorkspaceSnapshot(scope, CalendarPresentationState.Ready, request.Range.Label);
        if (IsCurrentCalendarRange(request) && IsCurrentCalendarWorkspaceScope(scope) &&
            ReferenceEquals(calendarWorkspaceData, data) && ReferenceEquals(request.SourceSnapshot, source)) return true;
        // An initial range still has no completed original receipt: retain its
        // original provisional-refusal cleanup. A later settled-source successor
        // is not owned by this older candidate merely because its scope matches.
        if (ReferenceEquals(calendarWorkspaceScope, scope) && ReferenceEquals(calendarWorkspaceData, data) &&
            ReferenceEquals(calendarRangeCurrent, request) && ReferenceEquals(request.SourceSnapshot, source) &&
            (ReferenceEquals(calendarWorkspaceSnapshot, publication) ||
             !HasCompletedCalendarWorkspaceSource(data, request, source)))
            CloseCalendarWorkspacePresentation();
        return false;
    }

    private CalendarTimelinePresentation? BuildCalendarWorkspaceTimeline(CalendarRangeRequest request,
        IReadOnlyList<CalendarPresentationEntry> entries)
    {
        if (request.Workspace is not { Mode: CalendarViewMode.Day or CalendarViewMode.Week } scope) return null;
        if (!IsCurrentCalendarRange(request) || !IsCurrentCalendarWorkspaceScope(scope))
            throw new InvalidOperationException("The original timeline range is no longer current.");
        var count = scope.Days.Count;
        if (count < 1 || count > CalendarTimelineLimits.MaximumDays || scope.Days.Any(day => day is null) ||
            entries.Count > CalendarTimelineLimits.MaximumEntries)
            throw new InvalidOperationException("The complete timeline exceeds its original display shape.");
        var capacity = checked(entries.Count * count);
        if (capacity > CalendarTimelineLimits.MaximumSegments) throw new InvalidOperationException("Timeline placement capacity is unavailable.");
        var boundaries = new DateTimeOffset[count + 1];
        boundaries[0] = request.Range.StartsAt; boundaries[^1] = request.Range.EndsAt;
        for (var index = 1; index < count; index++)
        {
            var resolved = CalendarTemporalPresentation.ResolveDisplayBoundary(
                scope.Days[index]!.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), scope.Context);
            if (!resolved.IsResolved) throw new InvalidOperationException("The complete timeline day boundary could not be resolved.");
            boundaries[index] = resolved.Instant;
        }
        var days = new CalendarTimelineDay[count];
        var segments = new List<CalendarTimedSegment>(capacity);
        var spans = new List<CalendarAllDaySpan>(entries.Count);
        for (var index = 0; index < count; index++)
        {
            var day = scope.Days[index]!;
            var duration = boundaries[index + 1].UtcTicks - boundaries[index].UtcTicks;
            var clockStops = CalendarTemporalPresentation.TimelineClockStops(boundaries[index], boundaries[index + 1], scope.Context, scope.Culture);
            days[index] = new(day.Date, duration, SafeTextFormatter.Value(day.Date, scope.Culture, "ddd d"),
                SafeTextFormatter.Value(day.Date, scope.Culture, "D"),
                duration == 0 ? ShellLocalization["calendar.workspace.skipped-clock"].Text : "",
                clockStops, duration > 0 ? new CalendarDayNavigationIntent(scope, day) : null);
        }
        foreach (var entry in entries)
        {
            var row = (CalendarEventViewModel)entry.Payload;
            if (row.EffectiveTiming is { Start.Kind: CalendarTemporalKind.Date } timing)
            {
                var first = DateOnly.FromDateTime(timing.Start.Value);
                var after = DateOnly.FromDateTime(timing.End.Value);
                var included = Enumerable.Range(0, count).Where(index => days[index].Date >= first && days[index].Date < after).ToArray();
                if (included.Length != 0) spans.Add(new(entry, included[0], included[^1] + 1,
                    LanguageTags.IsolateDisplaySegment(row.TimeLabel), entry.AccessibleLabel));
                continue;
            }
            for (var index = 0; index < count; index++)
            {
                var start = boundaries[index]; var end = boundaries[index + 1];
                if (end <= start) continue;
                var point = row.OccurrenceStartsAt == row.OccurrenceEndsAt;
                if (point ? row.OccurrenceStartsAt < start || row.OccurrenceStartsAt >= end :
                    row.OccurrenceEndsAt <= start || row.OccurrenceStartsAt >= end) continue;
                var clippedStart = row.OccurrenceStartsAt > start ? row.OccurrenceStartsAt : start;
                var clippedEnd = row.OccurrenceEndsAt < end ? row.OccurrenceEndsAt : end;
                segments.Add(new(entry, index, clippedStart.UtcTicks - start.UtcTicks, clippedEnd.UtcTicks - start.UtcTicks, entry.AccessibleLabel));
            }
        }
        if (!IsCurrentCalendarRange(request) || !IsCurrentCalendarWorkspaceScope(scope))
            throw new InvalidOperationException("The original timeline changed during projection.");
        return new(scope, days, segments, spans, new CalendarTimelineLabels(
            ShellLocalization["calendar.workspace.all-day"].Text, ShellLocalization["calendar.workspace.back-grid"].Text,
            total => ShellLocalization.Format("calendar.workspace.complete-group", [SafeTextFormatter.Value(total, scope.Culture)]).Text));
    }

    private (IReadOnlyList<CalendarMonthDay> Days, IReadOnlyList<IReadOnlyList<CalendarPresentationEntry>> Groups)
        BuildCalendarWorkspaceMonth(CalendarWorkspaceScope scope,
            IReadOnlyList<CalendarPresentationEntry> entries, bool complete)
    {
        if (scope.Mode != CalendarViewMode.Month)
            return (Array.Empty<CalendarMonthDay>(), Array.Empty<IReadOnlyList<CalendarPresentationEntry>>());
        var groups = Enumerable.Range(0, scope.Days.Count).Select(_ => new List<CalendarPresentationEntry>()).ToArray();
        if (complete)
        {
            // The occurrence engine already resolved timing. Date events retain
            // their original exclusive civil end; clocks never redefine RID.
            foreach (var entry in entries)
            {
                var row = (CalendarEventViewModel)entry.Payload;
                int first, after;
                if (row.EffectiveTiming is { Start.Kind: CalendarTemporalKind.Date } timing)
                {
                    first = DateOnly.FromDateTime(timing.Start.Value).DayNumber;
                    after = DateOnly.FromDateTime(timing.End.Value).DayNumber;
                }
                else
                {
                    var start = TimeZoneInfo.ConvertTime(row.OccurrenceStartsAt, scope.Context);
                    var end = TimeZoneInfo.ConvertTime(row.OccurrenceEndsAt, scope.Context);
                    first = DateOnly.FromDateTime(start.DateTime).DayNumber;
                    after = DateOnly.FromDateTime(end.DateTime).DayNumber + (end.TimeOfDay == TimeSpan.Zero ? 0 : 1);
                    if (row.OccurrenceEndsAt == row.OccurrenceStartsAt) after = first + 1;
                }
                for (var index = 0; index < scope.Days.Count; index++)
                    if (scope.Days[index] is { } day && day.Date.DayNumber >= first && day.Date.DayNumber < after &&
                        groups[index].Count < CalendarTimelineLimits.MaximumEntries)
                        groups[index].Add(entry);
            }
        }
        var projected = new CalendarMonthDay[scope.Days.Count];
        var projectedGroups = new IReadOnlyList<CalendarPresentationEntry>[scope.Days.Count];
        for (var index = 0; index < projected.Length; index++)
        {
            if (scope.Days[index] is not { } day)
            {
                projected[index] = new(null, true, false, false, "", "", "", Array.Empty<CalendarPresentationEntry>(), null, null);
                projectedGroups[index] = Array.Empty<CalendarPresentationEntry>();
                continue;
            }
            IReadOnlyList<CalendarPresentationEntry> fullGroup = complete
                ? Array.AsReadOnly(groups[index].ToArray())
                : Array.Empty<CalendarPresentationEntry>();
            projectedGroups[index] = fullGroup;
            var previews = complete ? fullGroup.Take(2).ToArray() : Array.Empty<CalendarPresentationEntry>();
            var additional = complete ? Math.Max(0, fullGroup.Count - previews.Length) : (int?)null;
            projected[index] = new(day.Date, false, day.Date.Year == scope.Anchor.Year && day.Date.Month == scope.Anchor.Month,
                complete, SafeTextFormatter.Value(day.Date.Day, scope.Culture),
                complete ? ShellLocalization.Format("calendar.workspace.day-complete", [
                    SafeTextFormatter.Value(day.Date, scope.Culture, "D"),
                    SafeTextFormatter.Value(fullGroup.Count, scope.Culture)]).Text :
                    ShellLocalization.Format("calendar.workspace.day-held", [SafeTextFormatter.Value(day.Date, scope.Culture, "D")]).Text,
                additional > 0 ? ShellLocalization.Format("calendar.workspace.more", [SafeTextFormatter.Value(additional, scope.Culture)]).Text : "",
                previews, additional, complete ? new CalendarDayNavigationIntent(scope, day) : null);
        }
        return (Array.AsReadOnly(projected), Array.AsReadOnly(projectedGroups));
    }

    // This observes only the original range's completed caller receipt. It is
    // not a native/physical retirement receipt or a new permission to act.
    private static bool HasCompletedCalendarWorkspaceSource(CalendarWorkspaceData? data,
        CalendarRangeRequest? request, CalendarOccurrenceSourceSnapshot? source)
    {
        if (data is null || request is null || source is null ||
            !ReferenceEquals(data.Request, request) || !ReferenceEquals(data.SourceSnapshot, source) ||
            request.Failure is not null || request.CancellationFailure is not null ||
            request.DisposalFailure is not null || request.PresentationFailure is not null ||
            Volatile.Read(ref request.CancellationRequested) || request.CallerToken.IsCancellationRequested)
            return false;
        var completion = request.Completion.Task;
        return completion.IsCompletedSuccessfully && completion.Result.IsComplete &&
            ReferenceEquals(completion.Result.Request, request);
    }

    private CalendarPresentationSnapshot? PublishCalendarWorkspaceSnapshot(CalendarWorkspaceScope scope,
        CalendarPresentationState state, string label)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!IsCurrentCalendarWorkspaceScope(scope)) return null;
        var navigationIntent = Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]);
        var companionIntent = Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        var originalData = calendarWorkspaceData;
        var request = calendarRangeCurrent;
        var source = request?.SourceSnapshot;
        var selection = CaptureCalendarRangeSelection();
        var templates = calendarWorkspaceTemplates;
        var localization = ShellLocalization;
        var priorSnapshot = calendarWorkspaceSnapshot;
        var priorDateJump = calendarWorkspaceDateJump;
        var completedSourceAtEntry = HasCompletedCalendarWorkspaceSource(originalData, request, source);
        bool OwnsInputs() => IsCurrentCalendarWorkspaceScope(scope) &&
            ReferenceEquals(calendarWorkspaceData, originalData) && ReferenceEquals(calendarRangeCurrent, request) &&
            ReferenceEquals(request?.SourceSnapshot, source) && ReferenceEquals(calendarWorkspaceTemplates, templates) &&
            ReferenceEquals(ShellLocalization, localization) && OwnsCalendarRangeSelection(selection) &&
            navigationIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]) &&
            companionIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        bool OwnsPriorStorage() => OwnsInputs() && ReferenceEquals(calendarWorkspaceSnapshot, priorSnapshot) &&
            ReferenceEquals(calendarWorkspaceDateJump, priorDateJump);
        if (!OwnsPriorStorage()) return null;
        if (templates is null)
        {
            calendarWorkspaceSnapshot = null;
            // Null is not a unique publication token. This unavailable branch
            // relies on the actual source/input/template/locale and prior jump
            // witnesses; repeated unchanged read-only invalidations remain valid.
            bool OwnsUnavailable() => OwnsInputs() && calendarWorkspaceSnapshot is null &&
                ReferenceEquals(calendarWorkspaceDateJump, priorDateJump);
            OnPropertyChanged(nameof(CalendarWorkspaceSnapshot));
            if (!OwnsUnavailable()) return null;
            NotifyCalendarWorkspaceOccurrencePresentation(OwnsUnavailable);
            return null;
        }
        var data = state == CalendarPresentationState.Ready && originalData?.Scope == scope ? originalData : null;
        if (state == CalendarPresentationState.Ready && data is null) state = CalendarPresentationState.Error;
        var month = scope.Mode == CalendarViewMode.Month;
        var headers = month ? Enumerable.Range(0, 7)
            .Select(index => scope.Culture.DateTimeFormat.GetAbbreviatedDayName(
                (DayOfWeek)(((int)scope.Culture.DateTimeFormat.FirstDayOfWeek + index) % 7))).ToArray() : Array.Empty<string>();
        CalendarPresentationAction? Action(CalendarWorkspaceNavigationTarget? target, string key) => target is null ? null :
            new(NavigateCalendarWorkspaceCommand, new CalendarNavigationIntent(scope, target), localization[key].Text);
        var presentationMode = scope.Mode switch
        {
            CalendarViewMode.Month => CalendarPresentationMode.Month,
            CalendarViewMode.Day => CalendarPresentationMode.Day,
            CalendarViewMode.Week => CalendarPresentationMode.Week,
            _ => CalendarPresentationMode.Agenda
        };
        var rangeLabel = state == CalendarPresentationState.Loading
            ? localization.Format("calendar.workspace.loading", [label]).Text
            : label;
        var selectedPayload = data is not null && data.Rows.Any(row => ReferenceEquals(row, SelectedCalendarEvent))
            ? SelectedCalendarEvent
            : null;
        var monthDays = month
            ? data?.MonthDays ?? BuildCalendarWorkspaceMonth(scope, Array.Empty<CalendarPresentationEntry>(), complete: false).Days
            : BuildCalendarWorkspaceMonth(scope, Array.Empty<CalendarPresentationEntry>(), complete: false).Days;
        var canUseMonthPresence = month && monthDays.Count == CalendarTimelineLimits.MaximumDays * 6 &&
                                  monthDays.Any(day => !day.IsBoundaryBlank);
        CalendarPresentationSnapshot snapshot;
        if (canUseMonthPresence)
        {
            var selectedDayIndex = -1;
            if (state == CalendarPresentationState.Ready && data is not null)
            {
                if (calendarSelectedMonthDate is { } chosenDate)
                {
                    selectedDayIndex = FindCompleteMonthDayIndex(monthDays, chosenDate);
                }
                if (selectedDayIndex < 0 && selectedPayload is not null)
                {
                    for (var i = 0; i < monthDays.Count && i < data.DayEntryGroups.Count; i++)
                    {
                        if (!monthDays[i].IsBoundaryBlank && monthDays[i].IsComplete &&
                            data.DayEntryGroups[i].Any(e => ReferenceEquals(e.Payload, selectedPayload)))
                        {
                            selectedDayIndex = i;
                            break;
                        }
                    }
                }
                if (selectedDayIndex < 0)
                {
                    selectedDayIndex = FindCompleteMonthDayIndex(monthDays, scope.Anchor);
                }
            }
            var selectedDay = selectedDayIndex >= 0 ? monthDays[selectedDayIndex] : null;
            var selectedDayEntries = selectedDayIndex >= 0 && data is not null && selectedDayIndex < data.DayEntryGroups.Count
                ? data.DayEntryGroups[selectedDayIndex]
                : Array.Empty<CalendarPresentationEntry>();
            var monthSelectedPayload = selectedDay is not null && selectedPayload is not null &&
                                       selectedDayEntries.Any(e => ReferenceEquals(e.Payload, selectedPayload))
                ? selectedPayload
                : null;
            var selectDayPrompt = $"{localization["calendar.workspace.selected-label"].Text}: {localization["calendar.workspace.jump-date"].Text}";
            var completeEmptyDayLabel = localization["calendar.workspace.empty"].Text;
            var openDayLabel = $"{localization["calendar.workspace.day"].Text} — {localization["calendar.workspace.details-action"].Text}";
            var presence = new CalendarMonthPresencePresentation(
                scope,
                state == CalendarPresentationState.Ready ? SelectCalendarMonthDayCommand : null,
                selectedDay,
                selectedDayEntries,
                selectDayPrompt,
                completeEmptyDayLabel,
                openDayLabel);
            snapshot = CalendarPresentationSnapshot.CreateMonthPresence(
                presence,
                scope,
                IsCurrentCalendarWorkspaceScope,
                state,
                localization["calendar.workspace.title"].Text,
                rangeLabel,
                headers,
                monthDays,
                monthSelectedPayload,
                templates,
                SelectCalendarWorkspaceEntryCommand,
                OpenCalendarWorkspaceDayCommand,
                Action(scope.Previous, "calendar.workspace.previous"),
                Action(scope.Next, "calendar.workspace.next"),
                Action(scope.Today, "calendar.workspace.today"),
                Action(scope.Agenda, "calendar.workspace.agenda"),
                Action(scope.Month, "calendar.workspace.month"),
                Action(scope.Day, "calendar.workspace.day"),
                Action(scope.Week, "calendar.workspace.week"));
        }
        else
        {
            snapshot = new CalendarPresentationSnapshot(data?.Timeline, scope, IsCurrentCalendarWorkspaceScope,
                state, presentationMode,
                localization["calendar.workspace.title"].Text,
                rangeLabel, headers,
                data?.AgendaEntries ?? Array.Empty<CalendarPresentationEntry>(),
                monthDays,
                selectedPayload,
                templates, SelectCalendarWorkspaceEntryCommand, OpenCalendarWorkspaceDayCommand,
                Action(scope.Previous, "calendar.workspace.previous"), Action(scope.Next, "calendar.workspace.next"),
                Action(scope.Today, "calendar.workspace.today"), Action(scope.Agenda, "calendar.workspace.agenda"), Action(scope.Month, "calendar.workspace.month"),
                Action(scope.Day, "calendar.workspace.day"), Action(scope.Week, "calendar.workspace.week"));
        }
        // Prepare the exact jump object before the first publication store. Its
        // constructor only captures fields; current eligibility begins at store.
        var dateJump = state == CalendarPresentationState.Ready && data is not null
            ? CreateCalendarDateJumpProposal(scope, snapshot, data) : null;
        if (!OwnsPriorStorage()) return null;
        calendarWorkspaceSnapshot = snapshot;
        calendarWorkspaceDateJump = dateJump;
        bool OwnsPublication() => OwnsInputs() && ReferenceEquals(calendarWorkspaceSnapshot, snapshot) &&
            ReferenceEquals(calendarWorkspaceDateJump, dateJump);
        try
        {
            OnPropertyChanged(nameof(CalendarWorkspaceSnapshot));
            if (!OwnsPublication()) return snapshot;
            OnPropertyChanged(nameof(IsCalendarWorkspaceEmpty));
            if (!OwnsPublication()) return snapshot;
            OnPropertyChanged(nameof(CalendarWorkspaceDateJump));
            if (!OwnsPublication()) return snapshot;
            OnPropertyChanged(nameof(HasCalendarWorkspaceDateJump));
            if (!OwnsPublication()) return snapshot;
            NotifyCalendarWorkspaceOccurrencePresentation(OwnsPublication);
        }
        catch
        {
            // Preserve the original throw. Only this candidate may revoke a
            // settled source's presentation; a newer B can share the same scope.
            // Initial provisional publication retains its original whole-source
            // refusal until the actual range caller receipt has completed.
            if (ReferenceEquals(calendarWorkspaceScope, scope) && ReferenceEquals(calendarWorkspaceData, originalData) &&
                ReferenceEquals(calendarRangeCurrent, request) && ReferenceEquals(request?.SourceSnapshot, source) &&
                ((ReferenceEquals(calendarWorkspaceSnapshot, snapshot) &&
                  ReferenceEquals(calendarWorkspaceDateJump, dateJump)) || !completedSourceAtEntry))
            {
                calendarWorkspaceScope = null;
                calendarWorkspaceData = null;
                calendarWorkspaceSnapshot = null;
                calendarWorkspaceDateJump = null;
            }
            throw;
        }
        return snapshot;
    }

    private void RefreshCalendarWorkspaceSelection()
    {
        if (calendarWorkspaceData is { } data && IsCurrentCalendarWorkspaceScope(data.Scope))
            PublishCalendarWorkspaceSnapshot(data.Scope, CalendarPresentationState.Ready, data.RangeLabel);
    }

    private bool CanNavigateCalendarWorkspace(CalendarNavigationIntent? intent) =>
        intent is { Scope: CalendarWorkspaceScope scope, Payload: CalendarWorkspaceNavigationTarget target } &&
        IsCurrentCalendarWorkspaceScope(scope) && Dispatcher.UIThread.CheckAccess() &&
        (ReferenceEquals(target, scope.Previous) || ReferenceEquals(target, scope.Next) ||
            ReferenceEquals(target, scope.Today) || ReferenceEquals(target, scope.Agenda) || ReferenceEquals(target, scope.Month) ||
            ReferenceEquals(target, scope.Day) || ReferenceEquals(target, scope.Week) || ReferenceEquals(target, scope.Refresh));

    [RelayCommand(CanExecute = nameof(CanNavigateCalendarWorkspace), AllowConcurrentExecutions = true)]
    private async Task NavigateCalendarWorkspaceAsync(CalendarNavigationIntent? intent)
    {
        if (!CanNavigateCalendarWorkspace(intent)) return;
        var target = (CalendarWorkspaceNavigationTarget)intent!.Payload;
        await LoadCalendarAsync(CancellationToken.None, target.Mode, auditMode: true, workspaceTarget: target);
    }

    private CalendarDateJumpProposal? CreateCalendarDateJumpProposal(CalendarWorkspaceScope scope,
        CalendarPresentationSnapshot snapshot, CalendarWorkspaceData data)
    {
        if (!IsCurrentCalendarWorkspaceScope(scope) || !ReferenceEquals(data.Scope, scope) ||
            calendarRangeCurrent is not { SourceSnapshot: { } source } request ||
            statusPresentationActor is not { IsHeadless: false } actor || !Dispatcher.UIThread.CheckAccess()) return null;
        var navigation = selectedNavigationItem;
        var companion = selectedCompanionItem;
        var navigationIntent = Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]);
        var companionIntent = Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        var culture = CultureInfo.CurrentCulture;
        CalendarDateJumpProposal? input = null;
        bool Current() => ReferenceEquals(input, calendarWorkspaceDateJump) &&
            !disposed && !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            ReferenceEquals(statusPresentationActor, actor) && actor.IsCurrentActor && Dispatcher.UIThread.CheckAccess() &&
            IsCurrentCalendarWorkspaceScope(scope) && IsLatestCalendarRange(request) &&
            (request.ImportAuthority?.Invoke() ?? true) &&
            ReferenceEquals(calendarWorkspaceSnapshot, snapshot) && snapshot.State == CalendarPresentationState.Ready &&
            ReferenceEquals(calendarWorkspaceData, data) && ReferenceEquals(request.SourceSnapshot, source) &&
            ReferenceEquals(request.Context, scope.Context) && ReferenceEquals(scope.Context, TimeZoneInfo.Local) &&
            ReferenceEquals(CultureInfo.CurrentCulture, culture) &&
            ReferenceEquals(selectedNavigationItem, navigation) && ReferenceEquals(selectedCompanionItem, companion) &&
            navigationIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem]) &&
            companionIntent == Volatile.Read(ref filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        input = new(this, scope.Anchor, Current);
        return input;
    }

    private bool CanJumpCalendarWorkspaceDate(CalendarDateJumpProposal? input) =>
        input is { CanGo: true } && ReferenceEquals(input, calendarWorkspaceDateJump);

    [RelayCommand(CanExecute = nameof(CanJumpCalendarWorkspaceDate), AllowConcurrentExecutions = true)]
    private async Task JumpCalendarWorkspaceDateAsync(CalendarDateJumpProposal? input)
    {
        if (!CanJumpCalendarWorkspaceDate(input) || calendarWorkspaceScope is not { } scope ||
            calendarRangeCurrent is not { } request || input!.Date is not { } date) return;
        var revision = input.Revision;
        var selection = CaptureCalendarRangeSelection();
        bool Current() => CanJumpCalendarWorkspaceDate(input) && input.Revision == revision &&
            ReferenceEquals(calendarWorkspaceScope, scope) && ReferenceEquals(calendarRangeCurrent, request) &&
            OwnsCalendarRangeSelection(selection);
        // Ready data does not certify physical producer retirement. Join its exact
        // original receipt before admitting the next request through that same owner.
        var receipt = await request.Completion.Task;
        if (!receipt.IsComplete || !ReferenceEquals(receipt.Request, request) || !Current()) return;
        var selected = DateOnly.FromDateTime(date);
        if (selected == scope.Anchor) return; // Explicit same-date Go leaves selection and draft intact.
        var target = new CalendarWorkspaceNavigationTarget(CalendarWorkspaceNavigationKind.Date,
            selected, scope.Mode, scope.SingleDay);
        if (!Current()) return;
        await LoadCalendarAsync(CancellationToken.None, scope.Mode, auditMode: true, workspaceTarget: target);
    }

    private bool CanClearCalendarWorkspaceDate(CalendarDateJumpProposal? input) =>
        input is { CanClear: true } && ReferenceEquals(input, calendarWorkspaceDateJump);

    [RelayCommand(CanExecute = nameof(CanClearCalendarWorkspaceDate))]
    private void ClearCalendarWorkspaceDate(CalendarDateJumpProposal? input)
    {
        if (CanClearCalendarWorkspaceDate(input)) input!.Clear();
    }

    private bool CanNewCalendarWorkspaceEvent(CalendarPresentationSnapshot? snapshot) =>
        CanStartCalendarEdit && (snapshot is null ? CalendarWorkspaceSnapshot is null :
            ReferenceEquals(snapshot, calendarWorkspaceSnapshot) && snapshot.Scope is CalendarWorkspaceScope scope &&
            IsCurrentCalendarWorkspaceScope(scope));

    [RelayCommand(CanExecute = nameof(CanNewCalendarWorkspaceEvent))]
    private Task NewCalendarWorkspaceEventAsync(CalendarPresentationSnapshot? snapshot) => StartCalendarEditMutationOwned(async () =>
    {
        if (!CanNewCalendarWorkspaceEvent(snapshot)) return;
        if (snapshot is not { State: CalendarPresentationState.Ready, Scope: CalendarWorkspaceScope scope } ||
            !(scope.Mode == CalendarViewMode.Day || scope.SingleDay))
        {
            // Multi-day headers and an unavailable day do not establish a selected civil date.
            NewCalendarEvent();
            return;
        }
        if (!Dispatcher.UIThread.CheckAccess() || statusPresentationActor is not { IsHeadless: false } actor ||
            calendarWorkspaceData is not { } data || !ReferenceEquals(data.Scope, scope) ||
            calendarRangeCurrent is not { SourceSnapshot: { } source } request ||
            !ReferenceEquals(request.Workspace, scope) || !IsLatestCalendarRange(request)) return;
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var generation = Interlocked.Read(ref calendarEditLoadGeneration);
        CalendarEditSession? prepared = null;
        var presented = false; var holdsLoading = false;
        bool OwnsEditor() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) && !calendarEditMutationOwnershipClosed &&
            generation == Interlocked.Read(ref calendarEditLoadGeneration) &&
            ReferenceEquals(statusPresentationActor, actor) && actor.IsCurrentActor && Dispatcher.UIThread.CheckAccess();
        bool Current(CalendarEditSession? session) => OwnsEditor() && !calendarMutationBusy &&
            ReferenceEquals(calendarEditSession, session) && ReferenceEquals(calendarWorkspaceSnapshot, snapshot) &&
            ReferenceEquals(calendarWorkspaceData, data) && IsCurrentCalendarWorkspaceScope(scope) &&
            IsLatestCalendarRange(request) && ReferenceEquals(request.SourceSnapshot, source) &&
            ReferenceEquals(request.Context, scope.Context) && ReferenceEquals(scope.Context, TimeZoneInfo.Local) &&
            ReferenceEquals(selectedNavigationItem, navigation) && ReferenceEquals(selectedCompanionItem, companion) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        // Hold the editor before notification. Advancing its generation here would supersede
        // the original range's selection witness before that producer physically retires.
        if (!Current(null)) return;
        calendarEditLoading = holdsLoading = true;
        try
        {
            NotifyCalendarMutationChanged(() => Current(null));
            if (!Current(null)) return;
            var receipt = await request.Completion.Task;
            if (!receipt.IsComplete || !ReferenceEquals(receipt.Request, request) || !Current(null)) return;
            generation = ++calendarEditLoadGeneration;
            var now = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, scope.Context).DateTime);
            var date = scope.Anchor == today ? (DateOnly?)null : scope.Anchor;
            prepared = PrepareNewCalendarEvent(now.AddHours(1), date, scope.Context, Current);
            if (prepared is null || !Current(prepared)) return;
            holdsLoading = false;
            calendarEditLoading = false;
            calendarMutationHeld = false;
            NotifyCalendarMutationChanged(() => Current(prepared));
            presented = Current(prepared);
        }
        finally
        {
            var cleanupChanged = holdsLoading;
            if (!presented && prepared is not null && ReferenceEquals(calendarEditSession, prepared) && !calendarMutationBusy)
            {
                calendarMutationHeld = true;
                cleanupChanged = true;
            }
            // Selection can advance the edit generation without replacing this loading
            // owner. No edit command can acquire it until this actual attempt releases it.
            if (holdsLoading) calendarEditLoading = false;
            if (cleanupChanged)
            {
                bool CanProjectCleanup() => !disposed && ReferenceEquals(statusPresentationActor, actor) &&
                    actor.IsCurrentActor && Dispatcher.UIThread.CheckAccess() &&
                    !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed);
                TryNotifyCalendarMutationChanged(CanProjectCleanup);
            }
        }
    });

    private bool CanSelectCalendarWorkspaceEntry(CalendarEntrySelectionIntent? intent) =>
        intent is { Scope: CalendarWorkspaceScope scope, Payload: CalendarEventViewModel row } &&
        IsCurrentCalendarWorkspaceScope(scope) && Dispatcher.UIThread.CheckAccess() &&
        calendarWorkspaceSnapshot is { State: CalendarPresentationState.Ready } snapshot && ReferenceEquals(snapshot.Scope, scope) &&
        calendarWorkspaceData is { } data && ReferenceEquals(data.Scope, scope) &&
        data.Rows.Any(item => ReferenceEquals(item, row));

    [RelayCommand(CanExecute = nameof(CanSelectCalendarWorkspaceEntry))]
    private void SelectCalendarWorkspaceEntry(CalendarEntrySelectionIntent? intent)
    {
        if (CanSelectCalendarWorkspaceEntry(intent)) SelectedCalendarEvent = (CalendarEventViewModel)intent!.Payload;
    }

    private static int FindCompleteMonthDayIndex(IReadOnlyList<CalendarMonthDay> monthDays, DateOnly targetDate)
    {
        for (var i = 0; i < monthDays.Count; i++)
        {
            var day = monthDays[i];
            if (!day.IsBoundaryBlank && day.IsComplete && day.Date == targetDate)
            {
                return i;
            }
        }
        return -1;
    }

    private bool CanSelectCalendarMonthDay(CalendarDayNavigationIntent? intent) =>
        intent is { Scope: CalendarWorkspaceScope scope, Payload: CalendarWorkspaceDay day } &&
        scope.Mode == CalendarViewMode.Month &&
        IsCurrentCalendarWorkspaceScope(scope) && Dispatcher.UIThread.CheckAccess() &&
        calendarWorkspaceSnapshot is { State: CalendarPresentationState.Ready } snapshot && ReferenceEquals(snapshot.Scope, scope) &&
        calendarWorkspaceData is { } data && ReferenceEquals(data.Scope, scope) &&
        scope.Days.Any(item => ReferenceEquals(item, day));

    [RelayCommand(CanExecute = nameof(CanSelectCalendarMonthDay))]
    private void SelectCalendarMonthDay(CalendarDayNavigationIntent? intent)
    {
        if (!CanSelectCalendarMonthDay(intent)) return;
        var scope = (CalendarWorkspaceScope)intent!.Scope;
        var day = (CalendarWorkspaceDay)intent.Payload;
        calendarSelectedMonthDate = day.Date;
        if (calendarWorkspaceData is { } data && ReferenceEquals(data.Scope, scope))
        {
            PublishCalendarWorkspaceSnapshot(scope, CalendarPresentationState.Ready, data.RangeLabel);
        }
    }

    private bool CanOpenCalendarWorkspaceDay(CalendarDayNavigationIntent? intent) =>
        intent is { Scope: CalendarWorkspaceScope scope, Payload: CalendarWorkspaceDay day } &&
        IsCurrentCalendarWorkspaceScope(scope) && Dispatcher.UIThread.CheckAccess() &&
        calendarWorkspaceSnapshot is { State: CalendarPresentationState.Ready } snapshot && ReferenceEquals(snapshot.Scope, scope) &&
        calendarWorkspaceData is { } data && ReferenceEquals(data.Scope, scope) &&
        scope.Days.Any(item => ReferenceEquals(item, day));

    [RelayCommand(CanExecute = nameof(CanOpenCalendarWorkspaceDay), AllowConcurrentExecutions = true)]
    private async Task OpenCalendarWorkspaceDayAsync(CalendarDayNavigationIntent? intent)
    {
        if (!CanOpenCalendarWorkspaceDay(intent)) return;
        var day = (CalendarWorkspaceDay)intent!.Payload;
        var target = new CalendarWorkspaceNavigationTarget(CalendarWorkspaceNavigationKind.Day, day.Date, CalendarViewMode.Day, false);
        await LoadCalendarAsync(CancellationToken.None, CalendarViewMode.Day, workspaceTarget: target);
    }
}

// Pure App wording derived from one complete original displayed-range observation.
// This record grants no row selection, source mutation, timer or provider authority.
public sealed record CalendarWorkspaceOccurrencePresentation(string RangeLabel, string FreshnessLabel,
    string OngoingText, string OngoingCountLabel, string UpcomingText, string UpcomingCountLabel,
    string StartingText, string StartingCountLabel, bool HasStarting, string HelpText);

// This App input retains only a proposed civil date and its captured Calendar
// presentation witness. Native parsing remains in the original CalendarDatePicker.
public sealed class CalendarDateJumpProposal : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private readonly MainWindowViewModel owner;
    private readonly Func<bool> current;
    private CalendarDatePicker? nativePicker;
    private Func<bool>? nativeCurrent;
    private DateTime? date;
    private DateTime? acceptedDate;
    private string? acceptedText;
    private bool refused;
    private long revision;

    internal CalendarDateJumpProposal(MainWindowViewModel owner, DateOnly anchor, Func<bool> current)
    {
        this.owner = owner;
        this.current = current;
        DisplayDate = anchor.ToDateTime(TimeOnly.MinValue);
    }

    public DateTime DisplayDate { get; }
    internal bool HasCurrentSource => current();
    public bool IsCurrent => HasCurrentSource && nativePicker is not null && nativeCurrent?.Invoke() == true;
    public bool CanRequestGo => IsCurrent && !refused && !nativePicker!.IsDropDownOpen;
    public bool CanGo => CanRequestGo && !nativePicker!.IsKeyboardFocusWithin && date is not null &&
        nativePicker.SelectedDate?.Date == date && acceptedDate == date && nativePicker.Text == acceptedText;
    public bool CanClear => IsCurrent;
    public bool HasRefusedInput => refused;
    internal long Revision => revision;
    public string DateLabel => owner.ShellLocalization["calendar.workspace.jump-date"].Text;
    public string HelpText => owner.ShellLocalization["calendar.workspace.jump-help"].Text;
    public string RefusalText => owner.ShellLocalization["calendar.workspace.jump-refused"].Text;
    public string GoLabel => owner.ShellLocalization["calendar.workspace.jump-go"].Text;
    public string ClearLabel => owner.ShellLocalization["calendar.workspace.jump-clear"].Text;
    public System.Windows.Input.ICommand ClearCommand => owner.ClearCalendarWorkspaceDateCommand;
    public DateTime? Date
    {
        get => date;
        set { ChangeDate(value, explicitClear: false); }
    }

    private long? ChangeDate(DateTime? value, bool explicitClear)
    {
        value = value?.Date;
        if (!IsCurrent || (!explicitClear && nativePicker!.SelectedDate?.Date != value)) return null;
        var expected = checked(++revision); // Equal edits still revoke an older Go continuation.
        if (!explicitClear && date == value) return null; // Native rollback/equal selection cannot clear refusal.
        refused = true; // Invalidate admission before the first observable callback.
        acceptedDate = null;
        acceptedText = null;
        try
        {
            OnPropertyChanging(nameof(Date));
            if (!Owns(expected)) return null;
            date = value;
            refused = false;
            OnPropertyChanged(nameof(Date));
            NotifyAvailability(expected);
            return Owns(expected) ? expected : null;
        }
        catch { refused = true; throw; }
    }

    internal void Clear()
    {
        if (ChangeDate(null, explicitClear: true) is not { } expected || !Owns(expected)) return;
        try
        {
            // SelectedDate may already be null while the native text box holds
            // uncommitted input. Clear that actual native text without parsing it here.
            nativePicker!.SetCurrentValue(CalendarDatePicker.TextProperty, string.Empty);
            foreach (var textBox in nativePicker.GetVisualDescendants().OfType<TextBox>())
            {
                textBox.SetCurrentValue(TextBox.TextProperty, string.Empty);
            }
            NotifyAvailability(expected);
        }
        catch { refused = true; throw; }
    }

    internal void BindNativePicker(CalendarDatePicker picker, Func<bool> ownsPicker)
    {
        if (!HasCurrentSource || !ownsPicker()) return;
        if (nativePicker is not null && !ReferenceEquals(nativePicker, picker) && IsCurrent) return;
        nativePicker = picker;
        nativeCurrent = ownsPicker;
        var expected = checked(++revision);
        try
        {
            OnPropertyChanged(nameof(IsCurrent));
            NotifyAvailability(expected);
        }
        catch { refused = true; throw; }
    }

    internal void ObserveNativeText(CalendarDatePicker picker)
    {
        if (!IsCurrent || !ReferenceEquals(nativePicker, picker)) return;
        var expected = checked(++revision); // Text edits and queued formatting revoke an older Go.
        NotifyAvailability(expected); // Text alone never establishes accepted selection.
    }

    internal void AcceptNativeSelection(CalendarDatePicker picker, DateTime selected)
    {
        if (!IsCurrent || refused || !ReferenceEquals(nativePicker, picker) || date != selected.Date ||
            picker.SelectedDate?.Date != selected.Date) return;
        var expected = checked(++revision);
        acceptedDate = selected.Date;
        acceptedText = picker.Text; // Original selected-date event, not an App parse/format inference.
        NotifyAvailability(expected);
    }

    internal void RefuseNativeInput(CalendarDatePicker picker, string rejectedText)
    {
        if (!IsCurrent || !ReferenceEquals(nativePicker, picker) ||
            string.IsNullOrEmpty(rejectedText) ||
            (!string.IsNullOrEmpty(picker.Text) && picker.Text != rejectedText)) return;
        var expected = checked(++revision);
        refused = true; // Keep this refusal even when native parsing restores its old value.
        acceptedDate = null;
        acceptedText = null;
        NotifyAvailability(expected);
    }

    private bool Owns(long expected) => IsCurrent && expected == revision;

    private void NotifyAvailability(long expected)
    {
        if (!Owns(expected)) return;
        OnPropertyChanged(nameof(HasRefusedInput));
        if (!Owns(expected)) return;
        OnPropertyChanged(nameof(CanGo));
        if (!Owns(expected)) return;
        OnPropertyChanged(nameof(CanRequestGo));
        if (!Owns(expected)) return;
        OnPropertyChanged(nameof(CanClear));
        if (!Owns(expected)) return;
        owner.JumpCalendarWorkspaceDateCommand.NotifyCanExecuteChanged();
        if (!Owns(expected)) return;
        owner.ClearCalendarWorkspaceDateCommand.NotifyCanExecuteChanged();
    }
}
