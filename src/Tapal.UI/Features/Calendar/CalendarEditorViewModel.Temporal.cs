using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class CalendarEditorViewModel
{
    private bool isAllDay;
    public bool IsAllDay
    { get => isAllDay; set => SetUnfinishedRawField(ref isAllDay, value, nameof(IsAllDay), OnIsAllDayChanged); }
    private bool isFloatingTime;
    public bool IsFloatingTime
    { get => isFloatingTime; set => SetUnfinishedRawField(ref isFloatingTime, value, nameof(IsFloatingTime), OnIsFloatingTimeChanged); }
    private CalendarEvent? loadedTemporalEvent;
    private string loadedStartText = "", loadedEndText = "", loadedZoneText = "";
    private bool loadedAllDay, loadedFloating;

    public string TemporalLoadError { get; private set; } = "";
    private void SetTemporalLoadError(string error)
    {
        TemporalLoadError = error;
        OnPropertyChanged(nameof(TemporalLoadError));
    }
    private void BlockTemporalLoad(string error)
    {
        Reset(DateTimeOffset.UtcNow);
        SetTemporalLoadError(error);
    }

    public bool CanEditTimeZone => !IsAllDay && !IsFloatingTime;
    internal CalendarEvent? LoadedSourceEvent => loadedTemporalEvent;

    // Callback-free read of the ORIGINAL scalar editor and its private loaded
    // baseline. Reset/Load or picker conversions must not reconstruct this:
    // invalid raw text and unchanged imported spelling remain separate facts.
    internal CalendarEditorRawObservation CaptureUnfinishedRawEditor() => new(
        CalendarEditorFields.Capture(this), EventId, Uid, RecurrenceParentId,
        RecurrenceOriginalStartsAt, loadedTemporalEvent, loadedStartText,
        loadedEndText, loadedZoneText, loadedAllDay, loadedFloating, TemporalLoadError);
    private int unfinishedEditorPreparationDepth;
    private bool unfinishedEditorPreparationReentered;
    private bool unfinishedEditorPreparationCoherent = true;
    internal bool IsUnfinishedRawCaptureCoherent => unfinishedEditorPreparationDepth == 0 && unfinishedEditorPreparationCoherent;
    internal bool IsUnfinishedRawPreparationInProgress => unfinishedEditorPreparationDepth != 0;
    private void RunUnfinishedEditorPreparation(Action actualPreparation)
    {
        RequireUnfinishedRawInputAdmission();
        if (unfinishedEditorPreparationDepth++ == 0)
        { unfinishedEditorPreparationCoherent = false; unfinishedEditorPreparationReentered = false; }
        else unfinishedEditorPreparationReentered = true;
        var completed = false; Exception? first = null;
        try { actualPreparation(); completed = true; }
        catch (Exception failure) { first = failure; RememberUnfinishedRawFailure(failure); }
        finally
        {
            if (--unfinishedEditorPreparationDepth == 0)
            {
                unfinishedEditorPreparationCoherent = completed && !unfinishedEditorPreparationReentered;
                try { FinishUnfinishedRawPreparation(); }
                catch (Exception failure) { first ??= failure; }
            }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    // The authenticated product copy is already bounded. Publish the original
    // backing fields as one callback-free domain step; invalid text is neither
    // parsed nor repaired. This creates no event, reminder or stored permission.
    internal long RestoreUnfinishedRawEditor(Tapal.App.Services.CalendarUnfinishedEditor source)
    {
        RequireUnfinishedRawInputAdmission();
        // The SAME authenticated detached source is retained before its original
        // checked intent/backing stores; failed frame capture cannot lose it.
        BeginUnfinishedBulkReceive(source);
        var restoredIntent = checked(++unfinishedRawInputIntent);
        if (pendingUnfinishedBulk is not null) pendingUnfinishedBulkIntent = restoredIntent;
        var fields = source.RawFields;
        eventId = source.RawEventId; uid = source.RawUid;
        summary = fields.Summary; startsAt = fields.StartsAt; endsAt = fields.EndsAt;
        location = fields.Location; organizerEmail = fields.Organizer; attendeeEmails = fields.Attendees;
        recurrenceRule = fields.Rule; reminderMinutesBefore = fields.Reminders;
        timeZoneId = fields.Zone; availabilityStatus = fields.Availability;
        isAllDay = fields.AllDay; isFloatingTime = fields.Floating;
        recurrenceParentId = source.RawRecurrenceParentId;
        recurrenceOriginalStartsAt = source.RawRecurrenceOriginalStartsAt;
        var baseline = source.TemporalBaseline;
        loadedTemporalEvent = baseline.LoadedSourceEvent;
        loadedStartText = baseline.LoadedStartText; loadedEndText = baseline.LoadedEndText;
        loadedZoneText = baseline.LoadedZoneText; loadedAllDay = baseline.LoadedAllDay;
        loadedFloating = baseline.LoadedFloating; TemporalLoadError = baseline.TemporalLoadError;
        timeZoneSuggestions = null;
        unfinishedEditorPreparationCoherent = true;
        unfinishedEditorPreparationReentered = false;
        if (unfinishedRawPublished is not null)
        {
            pendingUnfinishedBulkTranslated = true;
            MaterializePendingUnfinishedRaw();
        }
        return restoredIntent;
    }

    internal void NotifyUnfinishedRawEditorRestored(Func<bool> ownsPublishedInput)
    {
        foreach (var name in new[] { nameof(EventId), nameof(Uid), nameof(Summary), nameof(StartsAt), nameof(EndsAt),
            nameof(Location), nameof(OrganizerEmail), nameof(AttendeeEmails), nameof(RecurrenceRule),
            nameof(ReminderMinutesBefore), nameof(TimeZoneId), nameof(AvailabilityStatus), nameof(IsAllDay),
            nameof(IsFloatingTime), nameof(RecurrenceParentId), nameof(RecurrenceOriginalStartsAt),
            nameof(TemporalLoadError), nameof(TimeZoneSuggestions), nameof(TimeZoneSelection),
            nameof(StartDate), nameof(EndDate), nameof(StartTime), nameof(EndTime), nameof(CanEditTimeZone),
            nameof(TimeEntryHelp), nameof(IsEditingRecurrenceException), nameof(HasAdditionalRecurrenceDates),
            nameof(CanChooseRepeatPreset), nameof(RepeatPresetIndex), nameof(ReminderPresetIndex),
            nameof(HasCustomReminders), nameof(AvailabilityPresetIndex), nameof(HasCustomAvailability) })
        {
            if (!ownsPublishedInput()) return;
            OnPropertyChanged(name);
            if (!ownsPublishedInput()) return;
        }
    }

    internal bool HasKnownTemporalSource => loadedTemporalEvent?.Temporal is not null;
    internal string? SourceAccountId => loadedTemporalEvent?.SourceAccountId;
    public string TimeEntryHelp => IsAllDay
        ? "Enter dates as yyyy-MM-dd. The end date is the day after the last included day."
        : IsFloatingTime
            ? "Enter yyyy-MM-dd HH:mm. These clock times follow your current time zone."
            : "Enter yyyy-MM-dd HH:mm, optionally including seconds. Times use the selected zone, or your current zone when blank.";

    // Picker values are civil projections of the original text, never a second temporal source.
    private static readonly string[] DateEntryFormats = ["yyyy-MM-dd"];
    private static readonly string[] ClockEntryFormats =
    [
        "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"
    ];

    private bool TryReadEditorClock(string? text, out DateTime value) => DateTime.TryParseExact(
        text?.Trim(), IsAllDay ? DateEntryFormats : ClockEntryFormats,
        CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    private DateTime? ReadEditorClock(bool end) =>
        TryReadEditorClock(end ? EndsAt : StartsAt, out var value) ? value : null;

    public DateTime? StartDate
    {
        get => ReadEditorClock(false)?.Date;
        set => ChangeEditorDate(false, value);
    }

    public DateTime? EndDate
    {
        get
        {
            if (ReadEditorClock(true) is not { } end) return null;
            // All-day storage ends exclusively; people choose the last included day.
            if (!IsAllDay) return end.Date;
            return end.Date > DateTime.MinValue.Date ? end.Date.AddDays(-1) : null;
        }
        set => ChangeEditorDate(true, value);
    }

    public TimeSpan? StartTime
    {
        get => ReadEditorTime(false);
        set => ChangeEditorTime(false, value);
    }

    public TimeSpan? EndTime
    {
        get => ReadEditorTime(true);
        set => ChangeEditorTime(true, value);
    }

    private TimeSpan? ReadEditorTime(bool end) => !IsAllDay && ReadEditorClock(end) is { } value
        ? TimeSpan.FromTicks(value.TimeOfDay.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond) : null;

    private void ChangeEditorDate(bool end, DateTime? value)
    {
        RequireUnfinishedRawInputAdmission();
        if (value is not { } selected || ReadEditorClock(end) is not { } original)
        { NotifyPickerFieldsChanged(end); return; }
        var date = selected.Date;
        if (end && IsAllDay)
        {
            if (date == DateTime.MaxValue.Date) { NotifyPickerFieldsChanged(true); return; }
            date = date.AddDays(1);
        }
        if (date == original.Date) return; // Preserve exact loaded spelling and precision on binding echoes.
        WriteEditorClock(end, date.AddTicks(original.TimeOfDay.Ticks));
    }

    private void ChangeEditorTime(bool end, TimeSpan? value)
    {
        RequireUnfinishedRawInputAdmission();
        if (IsAllDay || value is not { } selected || selected.Ticks < 0 || selected >= TimeSpan.FromDays(1) ||
            selected.Ticks % TimeSpan.TicksPerSecond != 0 || ReadEditorClock(end) is not { } original)
        { NotifyPickerFieldsChanged(end); return; }
        if (selected == ReadEditorTime(end)) return;
        // The spinner edits whole seconds; imported fractional seconds remain exact.
        WriteEditorClock(end, original.Date.AddTicks(selected.Ticks + original.TimeOfDay.Ticks % TimeSpan.TicksPerSecond));
    }

    private void WriteEditorClock(bool end, DateTime value)
    {
        var text = IsAllDay ? value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : ClockText(value);
        if (end) EndsAt = text; else StartsAt = text;
    }

    public string? TimeZoneSelection
    {
        get => TimeZoneId;
        set { RequireUnfinishedRawInputAdmission(); if (value is not null) TimeZoneId = value; }
    }

    // Lazy presentation hints only: no hidden-module OS enumeration and no second zone-validation registry.
    private readonly Lazy<IReadOnlyList<string>> systemTimeZoneSuggestions = new(CaptureSystemTimeZoneSuggestions);
    private IReadOnlyList<string>? timeZoneSuggestions;

    private static IReadOnlyList<string> CaptureSystemTimeZoneSuggestions()
    {
        try
        {
            return Array.AsReadOnly(TimeZoneInfo.GetSystemTimeZones().Take(4096)
                .Select(zone => CalendarTimeZoneIds.Normalize(
                    TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var ianaId) ? ianaId : zone.Id)).ToArray());
        }
        catch (System.Security.SecurityException)
        { return Array.Empty<string>(); }
    }

    public IReadOnlyList<string> TimeZoneSuggestions
    {
        get
        {
            if (timeZoneSuggestions is not null) return timeZoneSuggestions;
            var sourceIds = loadedTemporalEvent?.Temporal?.TimeZones.Select(zone => zone.TimeZoneId) ?? [];
            return timeZoneSuggestions = Array.AsReadOnly(systemTimeZoneSuggestions.Value.Concat(sourceIds).Prepend("UTC")
                .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray());
        }
    }

    private void NotifyTimeZoneSuggestionsChanged()
    {
        timeZoneSuggestions = null;
        OnPropertyChanged(nameof(TimeZoneSuggestions));
    }

    private void OnStartsAtChanged(string value) => NotifyPickerFieldsChanged(false);
    private void OnEndsAtChanged(string value) => NotifyPickerFieldsChanged(true);
    private void OnTimeZoneIdChanged(string value) => OnPropertyChanged(nameof(TimeZoneSelection));

    private void NotifyPickerFieldsChanged(bool end)
    {
        OnPropertyChanged(end ? nameof(EndDate) : nameof(StartDate));
        OnPropertyChanged(end ? nameof(EndTime) : nameof(StartTime));
    }

    private static string ClockText(DateTime value) => value.ToString(
        value.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.fffffff",
        CultureInfo.InvariantCulture);

    private void ResetTemporalEditing(DateTimeOffset now)
    {
        loadedTemporalEvent = null;
        SetTemporalLoadError(string.Empty);
        IsAllDay = false;
        IsFloatingTime = false;
        StartsAt = ClockText(now.LocalDateTime);
        EndsAt = ClockText(now.AddHours(1).LocalDateTime);
        NotifyTimeZoneSuggestionsChanged();
    }

    private void LoadTemporalEditing(CalendarEvent item, DateTimeOffset startsAt, DateTimeOffset endsAt, TimeZoneInfo? contextTimeZone = null)
    {
        var context = contextTimeZone ?? TimeZoneInfo.Local;
        var temporal = item.Temporal;
        IsAllDay = temporal?.Start.Kind == CalendarTemporalKind.Date;
        IsFloatingTime = temporal?.Start.Kind == CalendarTemporalKind.Floating;
        TimeZoneId = temporal?.Start.Kind switch
        {
            CalendarTemporalKind.Utc => "UTC",
            CalendarTemporalKind.Zoned => temporal.Start.TimeZoneId!,
            CalendarTemporalKind.Date or CalendarTemporalKind.Floating => "",
            _ => item.TimeZoneId ?? ""
        };
        var editorZone = context;
        if (CanEditTimeZone && !string.IsNullOrWhiteSpace(TimeZoneId) &&
            CalendarTimeZoneIds.TryFind(TimeZoneId, out var declaredZone)) editorZone = declaredZone;
        if (temporal is not null)
        {
            var sourceZoneSession = new CalendarSourceZoneSession();
            var resolved = CalendarTemporalResolver.Resolve(temporal, context, sourceZoneSession, CancellationToken.None);
            if (!resolved.IsResolved)
                throw new InvalidOperationException("The event's time zone cannot currently be resolved for editing.");
            DateTime endClock;
            if (temporal.End is { } explicitEnd && explicitEnd.Kind == temporal.Start.Kind &&
                explicitEnd.TimeZoneId == temporal.Start.TimeZoneId) endClock = explicitEnd.Value;
            else if (temporal.EndForm == CalendarTemporalEndForm.DerivedDefault) endClock = temporal.Start.Value;
            else
            {
                var convertedEnd = CalendarTemporalResolver.ResolveCivilTime(temporal.Start, temporal.TimeZones,
                    resolved.EndsAt, context, sourceZoneSession, CancellationToken.None);
                if (!convertedEnd.IsResolved)
                    throw new InvalidOperationException("The event's end time cannot currently be represented in its source time zone.");
                endClock = convertedEnd.LocalTime;
            }
            StartsAt = IsAllDay ? temporal.Start.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : ClockText(temporal.Start.Value);
            EndsAt = IsAllDay
                ? CalendarTemporalPresentation.ExclusiveDateEnd(temporal).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : ClockText(endClock);
        }
        else
        {
            // A declared event zone must also govern editor clock fields. Using
            // the device clock here and that declared zone on save shifts events.
            StartsAt = ClockText(TimeZoneInfo.ConvertTime(startsAt, editorZone).DateTime);
            EndsAt = ClockText(TimeZoneInfo.ConvertTime(endsAt, editorZone).DateTime);
        }
        loadedTemporalEvent = item.Temporal is null ? item with { StartsAt = startsAt, EndsAt = endsAt } : item;
        loadedStartText = StartsAt; loadedEndText = EndsAt; loadedZoneText = TimeZoneId;
        loadedAllDay = IsAllDay; loadedFloating = IsFloatingTime;
        NotifyTimeZoneSuggestionsChanged();
    }

    /// <summary>Creates an editable exception source without replacing the persisted master caches.</summary>
    internal static bool TryCreateOccurrenceEditSource(CalendarEventViewModel item,
        out CalendarEvent draft, out string error, string? proposedId = null)
    {
        draft = default!; error = string.Empty;
        if (item.OccurrenceProjection is not { IsSeriesMember: true } occurrence)
        { error = "Select a validated series occurrence before creating an exception."; return false; }
        // Existing exception identity is retained verbatim; normalized view slots are not replacement RID authority.
        if (occurrence.IsOverride)
        {
            draft = occurrence.SourceEvent;
            return true;
        }
        try
        {
            var timing = occurrence.Timing;
            var definitions = new List<CalendarTimeZoneDefinition>();
            foreach (var definition in timing.TimeZones.Concat(occurrence.OriginalTimeZones))
            {
                var existing = definitions.FirstOrDefault(x => string.Equals(x.TimeZoneId, definition.TimeZoneId, StringComparison.Ordinal));
                if (existing is not null)
                {
                    if (!string.Equals(existing.ComponentText, definition.ComponentText, StringComparison.Ordinal))
                    { error = "The occurrence and original slot use conflicting source time-zone definitions. This edit needs review."; return false; }
                    continue;
                }
                if (definitions.Count >= CalendarTemporalLimits.MaximumTimeZones)
                { error = "This occurrence needs too many source time-zone definitions to edit safely."; return false; }
                definitions.Add(definition);
            }
            var source = occurrence.SourceEvent;
            var old = source.Temporal;
            var form = CalendarTemporalEndForm.ExplicitEnd;
            CalendarTemporalDuration? duration = null;
            if (timing.DurationKind == CalendarOccurrenceDurationKind.Nominal)
            {
                form = CalendarTemporalEndForm.ExplicitDuration;
                duration = timing.NominalDuration ?? throw new InvalidOperationException("Nominal duration is missing.");
            }
            else if (timing.DurationKind == CalendarOccurrenceDurationKind.CivilDateSpan &&
                     old?.EndForm is CalendarTemporalEndForm.ExplicitDuration or CalendarTemporalEndForm.DerivedDefault)
            { form = old.EndForm; duration = old.Duration; }
            else if (timing.DurationKind == CalendarOccurrenceDurationKind.Zero)
            {
                form = old?.EndForm == CalendarTemporalEndForm.ExplicitDuration
                    ? CalendarTemporalEndForm.ExplicitDuration : CalendarTemporalEndForm.DerivedDefault;
                duration = form == CalendarTemporalEndForm.ExplicitDuration ? old!.Duration : null;
            }
            var temporal = new CalendarTemporalMetadata(1, timing.Start,
                form == CalendarTemporalEndForm.ExplicitEnd ? timing.End : null,
                occurrence.OriginalStart, form, duration, Array.AsReadOnly(definitions.ToArray()),
                Array.Empty<CalendarTemporalValue>(), Array.Empty<CalendarTemporalValue>()).ValidateAndSnapshot();
            var session = new CalendarSourceZoneSession();
            var viewed = CalendarTemporalResolver.Resolve(temporal, item.DisplayTimeZone, session, CancellationToken.None);
            if (!viewed.IsResolved || viewed.StartsAt != timing.StartsAt || viewed.EndsAt != timing.EndsAt)
            {
                error = "This occurrence's exact time cannot be preserved in an editable source form. Its end time or time zone needs review.";
                return false;
            }
            var canonical = CalendarTemporalResolver.Resolve(temporal, TimeZoneInfo.Utc, session, CancellationToken.None);
            if (!canonical.IsResolved || canonical.RecurrenceOriginalStartsAt is null)
            { error = "The original occurrence time cannot currently be resolved for saving."; return false; }
            var zone = temporal.Start.Kind switch
            {
                CalendarTemporalKind.Zoned => temporal.Start.TimeZoneId,
                CalendarTemporalKind.Utc => "UTC",
                _ => null
            };
            draft = source with
            {
                Id = proposedId ?? $"event-{Guid.NewGuid():N}",
                StartsAt = canonical.StartsAt, EndsAt = canonical.EndsAt, TimeZoneId = zone,
                RecurrenceRule = null, RecurrenceParentId = occurrence.MasterEventId,
                RecurrenceOriginalStartsAt = canonical.RecurrenceOriginalStartsAt,
                RecurrenceExceptionKind = "Edited", SourceAccountId = occurrence.SourceAccountId,
                Temporal = temporal
            };
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            error = "This occurrence's original identity, duration or time zone cannot be preserved for editing.";
            return false;
        }
    }

    internal bool TryReadTemporalValues(out CalendarTemporalMetadata? temporal,
        out DateTimeOffset startsAt, out DateTimeOffset endsAt, out string? timeZoneId, out string error)
    {
        temporal = null; startsAt = default; endsAt = default; timeZoneId = null; error = "";
        if (!string.IsNullOrEmpty(TemporalLoadError)) { error = TemporalLoadError; return false; }
        if (loadedTemporalEvent is { } original && StartsAt == loadedStartText && EndsAt == loadedEndText &&
            TimeZoneId == loadedZoneText && IsAllDay == loadedAllDay && IsFloatingTime == loadedFloating)
        {
            temporal = original.Temporal;
            // Known values use their stable UTC compatibility projection; the
            // editor may have loaded context-resolved occurrence timestamps.
            if (temporal is not null)
            {
                var resolved = CalendarTemporalResolver.Resolve(temporal, TimeZoneInfo.Utc, CancellationToken.None);
                if (!resolved.IsResolved) { error = "The event's time zone cannot currently be resolved."; return false; }
                startsAt = resolved.StartsAt; endsAt = resolved.EndsAt;
            }
            else { startsAt = original.StartsAt; endsAt = original.EndsAt; }
            timeZoneId = original.TimeZoneId;
            return true;
        }
        if (!TryReadEditorClock(StartsAt, out var start) || !TryReadEditorClock(EndsAt, out var end))
        { error = IsAllDay ? "Enter start and exclusive end dates as yyyy-MM-dd." : "Enter start and end as yyyy-MM-dd HH:mm, optionally with seconds."; return false; }
        start = DateTime.SpecifyKind(start, DateTimeKind.Unspecified);
        end = DateTime.SpecifyKind(end, DateTimeKind.Unspecified);
        var kind = IsAllDay ? CalendarTemporalKind.Date : IsFloatingTime ? CalendarTemporalKind.Floating : CalendarTemporalKind.Zoned;
        if (kind == CalendarTemporalKind.Zoned)
        {
            if (TimeZoneId.Length > CalendarTemporalLimits.MaximumTimeZoneIdCharacters)
            { error = "The time-zone identifier is too long."; return false; }
            var requestedZone = string.IsNullOrWhiteSpace(TimeZoneId) ? TimeZoneInfo.Local.Id : TimeZoneId.Trim();
            var retainedZone = loadedTemporalEvent?.Temporal?.TimeZones.FirstOrDefault(zone =>
                string.Equals(zone.TimeZoneId, requestedZone, StringComparison.Ordinal));
            if (retainedZone is not null)
            {
                // Retained source definitions take precedence even when their
                // identifier happens to name a host zone such as UTC.
                timeZoneId = retainedZone.TimeZoneId;
            }
            else
            {
                if (requestedZone.IndexOfAny([';', ':', '\r', '\n']) >= 0 ||
                    !CalendarTimeZoneIds.TryFind(requestedZone, out _, out var normalized))
                { error = "Choose a valid time zone, such as Asia/Kolkata or America/New_York."; return false; }
                timeZoneId = normalized;
                if (normalized == "UTC")
                {
                    kind = CalendarTemporalKind.Utc;
                    start = DateTime.SpecifyKind(start, DateTimeKind.Utc);
                    end = DateTime.SpecifyKind(end, DateTimeKind.Utc);
                }
            }
        }
        try
        {
            var old = loadedTemporalEvent?.Temporal;
            var retainIndependentEnd = old?.EndForm == CalendarTemporalEndForm.ExplicitEnd &&
                EndsAt == loadedEndText && TimeZoneId == loadedZoneText && IsAllDay == loadedAllDay && IsFloatingTime == loadedFloating;
            temporal = new CalendarTemporalMetadata(1,
                new CalendarTemporalValue(kind, start, kind == CalendarTemporalKind.Zoned ? timeZoneId : null),
                retainIndependentEnd ? old!.End : new CalendarTemporalValue(kind, end, kind == CalendarTemporalKind.Zoned ? timeZoneId : null),
                old?.RecurrenceId, CalendarTemporalEndForm.ExplicitEnd, null,
                old?.TimeZones ?? [], old?.RecurrenceDates ?? [], old?.ExclusionDates ?? []).ValidateAndSnapshot();
            var sourceZoneSession = new CalendarSourceZoneSession();
            var resolved = CalendarTemporalResolver.Resolve(temporal, TimeZoneInfo.Utc, sourceZoneSession, CancellationToken.None);
            if (!resolved.IsResolved) { error = "The selected event time cannot currently be resolved."; return false; }
            if (old is not null && EndsAt == loadedEndText && TimeZoneId == loadedZoneText &&
                IsAllDay == loadedAllDay && IsFloatingTime == loadedFloating)
            {
                // A displayed duration end may be the second occurrence of a
                // repeated clock time. Do not reinterpret its unchanged text as
                // the first occurrence when another field was edited.
                var originalInterval = CalendarTemporalResolver.Resolve(old, TimeZoneInfo.Utc, sourceZoneSession, CancellationToken.None);
                if (!originalInterval.IsResolved || originalInterval.EndsAt != resolved.EndsAt)
                {
                    error = "This edit would change the unchanged end time's meaning. Set an explicit end time or time zone before saving.";
                    return false;
                }
            }
            startsAt = resolved.StartsAt; endsAt = resolved.EndsAt;
            return true;
        }
        catch (ArgumentException)
        { error = "The event dates, duration or recurrence time are inconsistent. The end must follow the start."; return false; }
    }

    private void OnIsAllDayChanged(bool value)
    {
        if (value) IsFloatingTime = false;
        if (DateTime.TryParse(StartsAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) &&
            DateTime.TryParse(EndsAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
        {
            if (value)
            {
                StartsAt = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                EndsAt = (end.Date > start.Date ? end.Date : start.Date == DateTime.MaxValue.Date ? start.Date : start.Date.AddDays(1))
                    .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            else { StartsAt = ClockText(start); EndsAt = ClockText(end); }
        }
        NotifyTemporalEntryChanged();
    }
    private void OnIsFloatingTimeChanged(bool value)
    {
        if (value) IsAllDay = false;
        NotifyTemporalEntryChanged();
    }
    private void NotifyTemporalEntryChanged()
    {
        OnPropertyChanged(nameof(CanEditTimeZone));
        OnPropertyChanged(nameof(TimeEntryHelp));
        NotifyPickerFieldsChanged(false);
        NotifyPickerFieldsChanged(true);
    }
}
