using CommunityToolkit.Mvvm.ComponentModel;
using System.Globalization;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class CalendarEditorViewModel : ViewModelBase
{
    private long unfinishedRawInputIntent;
    internal long UnfinishedRawInputIntent => unfinishedRawInputIntent;

    // The public invocation can be entered after the original owner seals input.
    // Refusal is explicit and precedes acceptance, intent, normalization and events.
    private readonly object unfinishedRawAdmissionGate = new();
    private bool unfinishedRawInputAdmissionClosed, unfinishedRawInputReceived;
    private Action? unfinishedRawPublished;
    private Action<CalendarRawReceivedFrame?>? unfinishedRawSettled;
    private CalendarRawReceivedFrame? unfinishedRawReceived;
    private CalendarRawReceive pendingUnfinishedRaw;
    private Tapal.App.Services.CalendarUnfinishedEditor? pendingUnfinishedBulk;
    private long? pendingUnfinishedBulkIntent;
    private bool pendingUnfinishedBulkTranslated;
    private Exception? unfinishedRawFirstFailure, unfinishedRawCaptureFailure;
    private int unfinishedRawReceiveDepth, unfinishedRawPublicationDepth;
    private bool unfinishedRawPublicationDebt;

    private struct CalendarRawReceive
    {
        internal bool Present, Boolean;
        internal string? Property, Text;
        internal long? Intent;
    }

    internal CalendarRawReceivedFrame? UnfinishedRawReceived => unfinishedRawReceived;
    internal bool HasUnreceivedUnfinishedRaw => pendingUnfinishedRaw.Present || pendingUnfinishedBulk is not null;
    internal bool HasUnfinishedRawCaptureDebt => HasUnreceivedUnfinishedRaw || unfinishedRawCaptureFailure is not null;
    internal bool IsUnfinishedRawPublicationInProgress => unfinishedRawReceiveDepth != 0 || unfinishedRawPublicationDepth != 0;
    internal bool HasUnfinishedRawPublicationDebt => unfinishedRawPublicationDebt;
    internal Exception? UnfinishedRawFirstFailure => unfinishedRawFirstFailure;

    private void RequireUnfinishedRawInputAdmission()
    {
        lock (unfinishedRawAdmissionGate)
            if (unfinishedRawInputAdmissionClosed)
                throw new InvalidOperationException("Calendar input admission is closed. The offered value was not accepted or saved.");
    }

    internal CalendarRawReceivedFrame BindUnfinishedRawInput(Action actualPublished,
        Action<CalendarRawReceivedFrame?> actualSettled)
    {
        ArgumentNullException.ThrowIfNull(actualPublished);
        ArgumentNullException.ThrowIfNull(actualSettled);
        if (unfinishedRawPublished is not null) throw new InvalidOperationException("Calendar input already has its original receiver.");
        var original = CalendarRawReceivedFrame.FromOriginal(CaptureUnfinishedRawEditor(), unfinishedRawInputIntent);
        unfinishedRawReceived = original;
        unfinishedRawPublished = actualPublished;
        unfinishedRawSettled = actualSettled;
        return original;
    }

    internal void UnbindUnfinishedRawInput(Action originalPublished,
        Action<CalendarRawReceivedFrame?> originalSettled)
    {
        if (!ReferenceEquals(unfinishedRawPublished, originalPublished) ||
            !ReferenceEquals(unfinishedRawSettled, originalSettled)) return;
        unfinishedRawPublished = null; unfinishedRawSettled = null;
    }
    internal void SealUnfinishedRawInput()
    { lock (unfinishedRawAdmissionGate) unfinishedRawInputAdmissionClosed = true; }
    internal void ReleaseUnfinishedRawInputSeal()
    { lock (unfinishedRawAdmissionGate) unfinishedRawInputAdmissionClosed = false; }
    internal bool TrySealUntouchedConstructionInput(CalendarRawReceivedFrame exactOriginalBaseline)
    {
        // The same monitor protects actual acceptance and this one narrow
        // startup/headless no-work cut. No callback/allocation is performed.
        lock (unfinishedRawAdmissionGate)
        {
            if (unfinishedRawInputReceived || !ReferenceEquals(unfinishedRawReceived, exactOriginalBaseline) ||
                pendingUnfinishedRaw.Present || pendingUnfinishedBulk is not null ||
                unfinishedRawCaptureFailure is not null || unfinishedRawPublicationDebt ||
                unfinishedRawReceiveDepth != 0 || unfinishedRawPublicationDepth != 0) return false;
            unfinishedRawInputAdmissionClosed = true;
            return true;
        }
    }

    private void RememberUnfinishedRawFailure(Exception failure)
    {
        unfinishedRawFirstFailure ??= failure;
    }

    private void MaterializePendingUnfinishedRaw()
    {
        try
        {
            if (pendingUnfinishedBulk is not null)
            {
                var source = pendingUnfinishedBulk;
                var baseline = source.TemporalBaseline;
                var actualReceived = new CalendarEditorRawObservation(source.RawFields, source.RawEventId, source.RawUid,
                    source.RawRecurrenceParentId, source.RawRecurrenceOriginalStartsAt, baseline.LoadedSourceEvent,
                    baseline.LoadedStartText, baseline.LoadedEndText, baseline.LoadedZoneText, baseline.LoadedAllDay,
                    baseline.LoadedFloating, baseline.TemporalLoadError);
                unfinishedRawReceived = CalendarRawReceivedFrame.FromOriginal(actualReceived,
                    pendingUnfinishedBulkIntent, pendingUnfinishedBulkTranslated);
                pendingUnfinishedBulk = null; pendingUnfinishedBulkIntent = null; pendingUnfinishedBulkTranslated = false;
            }
            if (pendingUnfinishedRaw.Present)
            {
                var current = unfinishedRawReceived ?? throw new InvalidOperationException("The original Calendar raw baseline is unavailable.");
                var property = pendingUnfinishedRaw.Property ?? throw new InvalidOperationException("The Calendar received property was not retained.");
                var component = new CalendarRawReceivedComponent(pendingUnfinishedRaw.Text,
                    pendingUnfinishedRaw.Boolean, pendingUnfinishedRaw.Intent, false);
                // Original offered text is already rooted in the fixed pending
                // operand before this immutable frame allocation can fail.
                unfinishedRawReceived = current.WithComponent(property, component);
                pendingUnfinishedRaw = default;
            }
            unfinishedRawCaptureFailure = null;
        }
        catch (Exception failure)
        {
            unfinishedRawCaptureFailure ??= failure;
            RememberUnfinishedRawFailure(failure);
            throw;
        }
    }

    private void BeginUnfinishedRawReceive(string property, string? text, bool boolean)
    {
        lock (unfinishedRawAdmissionGate)
        {
            // Recheck at the actual acceptance boundary, so a worker close
            // cannot seal between the public entry check and receipt storage.
            RequireUnfinishedRawInputAdmission();
            if (unfinishedRawPublished is null) return;
            MaterializePendingUnfinishedRaw();
            pendingUnfinishedRaw.Property = property;
            pendingUnfinishedRaw.Text = text;
            pendingUnfinishedRaw.Boolean = boolean;
            pendingUnfinishedRaw.Intent = null;
            unfinishedRawInputReceived = true;
            pendingUnfinishedRaw.Present = true; // Before checked intent/capture/callback.
        }
    }

    private void BeginUnfinishedBulkReceive(Tapal.App.Services.CalendarUnfinishedEditor source)
    {
        lock (unfinishedRawAdmissionGate)
        {
            RequireUnfinishedRawInputAdmission();
            if (unfinishedRawPublished is null) return;
            MaterializePendingUnfinishedRaw();
            pendingUnfinishedBulk = source;
            pendingUnfinishedBulkIntent = null; pendingUnfinishedBulkTranslated = false;
            unfinishedRawInputReceived = true;
        }
    }

    private void SetUnfinishedRawField(ref string field, string value, string property, Action<string>? changed = null)
    {
        RequireUnfinishedRawInputAdmission();
        BeginUnfinishedRawReceive(property, value, false);
        SetUnfinishedRawFieldCore(ref field, value, property, changed);
    }
    private void SetUnfinishedRawField(ref bool field, bool value, string property, Action<bool>? changed = null)
    {
        RequireUnfinishedRawInputAdmission();
        BeginUnfinishedRawReceive(property, null, value);
        SetUnfinishedRawFieldCore(ref field, value, property, changed);
    }

    private void SetUnfinishedRawFieldCore<T>(ref T field, T value, string property, Action<T>? changed)
    {
        Exception? first = null;
        long? actualIntent = null;
        var translated = false;
        unfinishedRawReceiveDepth++;
        try
        {
            var intent = checked(++unfinishedRawInputIntent);
            actualIntent = intent;
            if (pendingUnfinishedRaw.Present) pendingUnfinishedRaw.Intent = intent;
            if (unfinishedRawPublished is not null) MaterializePendingUnfinishedRaw();
            if (EqualityComparer<T>.Default.Equals(field, value)) translated = true;
            else
            {
                OnPropertyChanging(property);
                if (intent == unfinishedRawInputIntent)
                {
                    field = value;
                    changed?.Invoke(value); // Original hook order, after original storage.
                    if (EqualityComparer<T>.Default.Equals(field, value))
                    {
                        OnPropertyChanged(property);
                        translated = true;
                    }
                }
            }
        }
        catch (Exception failure) { RememberUnfinishedRawFailure(failure); first = failure; }
        finally
        {
            if (unfinishedRawPublished is not null && actualIntent is { } intent &&
                unfinishedRawReceived is { } current)
                try
                {
                    // Per-component ORIGINAL intent prevents an outer X tail
                    // from certifying newer equal/ABA X after cross-field reentry.
                    var component = current.Component(property);
                    if (translated && component.Intent == intent && EqualityComparer<T>.Default.Equals(field, value))
                        current = current.WithComponent(property, component with { TranslationReturned = true });
                    unfinishedRawReceived = current with { OriginalMetadata = CaptureUnfinishedRawEditor() };
                }
                catch (Exception failure)
                { unfinishedRawCaptureFailure ??= failure; RememberUnfinishedRawFailure(failure); first ??= failure; }
            unfinishedRawReceiveDepth--;
            try { NotifyUnfinishedRawPublished(); }
            catch (Exception failure) { first ??= failure; }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void NotifyUnfinishedRawPublished()
    {
        var callback = unfinishedRawPublished;
        if (callback is null) return;
        var original = unfinishedRawReceived;
        var returned = false; Exception? first = null;
        unfinishedRawPublicationDepth++;
        try { callback(); returned = true; }
        catch (Exception failure) { RememberUnfinishedRawFailure(failure); first = failure; }
        finally
        {
            unfinishedRawPublicationDepth--;
            if (ReferenceEquals(original, unfinishedRawReceived)) unfinishedRawPublicationDebt = !returned;
        }
        // Only the actual outermost receive/preparation/publication return may
        // announce ready availability. The receiver checks this exact latest
        // frame before EACH notification; newer reentry keeps its own frame.
        if (unfinishedRawReceiveDepth == 0 && unfinishedRawPublicationDepth == 0 &&
            !IsUnfinishedRawPreparationInProgress && unfinishedRawSettled is { } settled)
        {
            var current = unfinishedRawReceived;
            try { settled(current); }
            catch (Exception failure)
            {
                RememberUnfinishedRawFailure(failure); first ??= failure;
                if (ReferenceEquals(current, unfinishedRawReceived)) unfinishedRawPublicationDebt = true;
            }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void FinishUnfinishedRawPreparation()
    {
        if (unfinishedRawPublished is null) return;
        try
        {
            MaterializePendingUnfinishedRaw();
            if (unfinishedRawReceived is { } current)
                unfinishedRawReceived = current with { OriginalMetadata = CaptureUnfinishedRawEditor() };
        }
        catch (Exception failure) { RememberUnfinishedRawFailure(failure); throw; }
        NotifyUnfinishedRawPublished();
    }

    private string eventId = string.Empty;
    public string EventId
    { get => eventId; set => SetUnfinishedRawField(ref eventId, value, nameof(EventId), OnEventIdChanged); }

    private string uid = string.Empty;
    public string Uid
    { get => uid; set => SetUnfinishedRawField(ref uid, value, nameof(Uid)); }

    private string summary = string.Empty;
    public string Summary
    { get => summary; set => SetUnfinishedRawField(ref summary, value, nameof(Summary), OnSummaryChanged); }

    private string startsAt = string.Empty;
    public string StartsAt
    { get => startsAt; set => SetUnfinishedRawField(ref startsAt, value, nameof(StartsAt), OnStartsAtChanged); }

    private string endsAt = string.Empty;
    public string EndsAt
    { get => endsAt; set => SetUnfinishedRawField(ref endsAt, value, nameof(EndsAt), OnEndsAtChanged); }

    private string location = string.Empty;
    public string Location
    { get => location; set => SetUnfinishedRawField(ref location, value, nameof(Location)); }

    private string organizerEmail = string.Empty;
    public string OrganizerEmail
    { get => organizerEmail; set => SetUnfinishedRawField(ref organizerEmail, value, nameof(OrganizerEmail)); }

    private string attendeeEmails = string.Empty;
    public string AttendeeEmails
    { get => attendeeEmails; set => SetUnfinishedRawField(ref attendeeEmails, value, nameof(AttendeeEmails)); }

    private string recurrenceRule = string.Empty;
    public string RecurrenceRule
    { get => recurrenceRule; set => SetUnfinishedRawField(ref recurrenceRule, value, nameof(RecurrenceRule), OnRecurrenceRuleChanged); }

    private string reminderMinutesBefore = string.Empty;
    public string ReminderMinutesBefore
    { get => reminderMinutesBefore; set => SetUnfinishedRawField(ref reminderMinutesBefore, value, nameof(ReminderMinutesBefore), OnReminderMinutesBeforeChanged); }

    private string timeZoneId = string.Empty;
    public string TimeZoneId
    { get => timeZoneId; set => SetUnfinishedRawField(ref timeZoneId, value, nameof(TimeZoneId), OnTimeZoneIdChanged); }

    private string availabilityStatus = string.Empty;
    public string AvailabilityStatus
    { get => availabilityStatus; set => SetUnfinishedRawField(ref availabilityStatus, value, nameof(AvailabilityStatus), OnAvailabilityStatusChanged); }

    private string recurrenceParentId = string.Empty;
    public string RecurrenceParentId
    { get => recurrenceParentId; set => SetUnfinishedRawField(ref recurrenceParentId, value, nameof(RecurrenceParentId), OnRecurrenceParentIdChanged); }

    private string recurrenceOriginalStartsAt = string.Empty;
    public string RecurrenceOriginalStartsAt
    { get => recurrenceOriginalStartsAt; set => SetUnfinishedRawField(ref recurrenceOriginalStartsAt, value, nameof(RecurrenceOriginalStartsAt), OnRecurrenceOriginalStartsAtChanged); }

    // Presentation choices only; the original RRULE and temporal source remain the save authority.
    private static readonly string[] RepeatPresetRules =
        [string.Empty, "FREQ=DAILY", "FREQ=WEEKLY", "FREQ=MONTHLY", "FREQ=YEARLY"];

    // Presentation aliases only. Custom text and the original save parser remain authoritative.
    private static readonly string[] ReminderPresetMinutes = [string.Empty, "0", "5", "15", "30", "60", "1440"];

    public int ReminderPresetIndex
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ReminderMinutesBefore)) return 0;
            for (var index = 1; index < ReminderPresetMinutes.Length; index++)
                if (ReminderMinutesBefore == ReminderPresetMinutes[index]) return index;
            return -1;
        }
        set
        {
            RequireUnfinishedRawInputAdmission();
            // Initial/unselected bindings and an equal choice preserve the exact original text.
            if (value < 0 || value >= ReminderPresetMinutes.Length || value == ReminderPresetIndex) return;
            ReminderMinutesBefore = ReminderPresetMinutes[value];
        }
    }

    public bool HasCustomReminders => ReminderPresetIndex < 0;

    // These are the original save normalizer's canonical values, not another availability policy.
    private static readonly string[] AvailabilityPresetValues = ["Busy", "Free", "Tentative", "OutOfOffice"];

    public int AvailabilityPresetIndex
    {
        get => string.IsNullOrWhiteSpace(AvailabilityStatus) ? 0 : Array.IndexOf(AvailabilityPresetValues, AvailabilityStatus);
        set
        {
            RequireUnfinishedRawInputAdmission();
            // Blank/default Busy, equal canonical choices and unselected bindings keep original source text.
            if (value < 0 || value >= AvailabilityPresetValues.Length || value == AvailabilityPresetIndex) return;
            AvailabilityStatus = AvailabilityPresetValues[value];
        }
    }

    public bool HasCustomAvailability => AvailabilityPresetIndex < 0;

    public bool HasAdditionalRecurrenceDates => LoadedSourceEvent?.Temporal is { } temporal &&
        (temporal.RecurrenceDates.Count != 0 || temporal.ExclusionDates.Count != 0);

    public bool CanChooseRepeatPreset => !IsEditingRecurrenceException && !HasAdditionalRecurrenceDates;

    public int RepeatPresetIndex
    {
        get
        {
            if (HasAdditionalRecurrenceDates) return -1;
            var rule = RecurrenceRule.AsSpan().Trim();
            for (var index = 0; index < RepeatPresetRules.Length; index++)
                if (rule.Equals(RepeatPresetRules[index].AsSpan(), StringComparison.OrdinalIgnoreCase)) return index;
            return -1;
        }
        set
        {
            RequireUnfinishedRawInputAdmission();
            // Unselected/transient binding values never clear a custom rule; an equal choice preserves source spelling.
            if (!CanChooseRepeatPreset || value < 0 || value >= RepeatPresetRules.Length || value == RepeatPresetIndex) return;
            RecurrenceRule = RepeatPresetRules[value];
        }
    }

    public bool IsEditingExisting => !string.IsNullOrWhiteSpace(EventId);

    public bool IsEditingRecurrenceException =>
        !string.IsNullOrWhiteSpace(RecurrenceParentId) &&
        !string.IsNullOrWhiteSpace(RecurrenceOriginalStartsAt);

    public string AccessibilityLabel => IsEditingExisting
        ? $"Edit calendar event {SummaryOrUntitled}"
        : IsEditingRecurrenceException
            ? $"Edit occurrence exception {SummaryOrUntitled}"
            : "New calendar event editor";

    public string HelpText => IsEditingExisting
        ? "Review the loaded local event. Changes use its originally observed family; newer changes require another review."
        : IsEditingRecurrenceException
            ? "Save this occurrence as a local exception. The rest of the recurring series stays unchanged."
        : "Choose New or explicitly edit a selected local event. Selection and background refresh never replace an active draft.";

    public string SaveActionAccessibilityLabel => IsEditingExisting
        ? "Save calendar event changes"
        : IsEditingRecurrenceException
            ? "Save occurrence exception"
        : "Create calendar event";

    public string SaveActionHelpText => IsEditingExisting
        ? "Saves edits to the selected local calendar event."
        : IsEditingRecurrenceException
            ? "Creates a local one-off exception for this occurrence without changing provider calendars."
        : "Creates a local calendar event draft in Tapal's calendar store.";

    public string DeleteActionAccessibilityLabel => IsEditingExisting
        ? $"Delete calendar event {SummaryOrUntitled}"
        : "Delete selected calendar event";

    public string DeleteActionHelpText => IsEditingExisting
        ? "Deletes the selected local calendar event from Tapal's local calendar store."
        : "Select an event from the event list before deleting.";

    private string SummaryOrUntitled => string.IsNullOrWhiteSpace(Summary)
        ? "Untitled event"
        : Summary;

    public void Reset(DateTimeOffset now) => RunUnfinishedEditorPreparation(() => ResetCore(now));

    private void ResetCore(DateTimeOffset now)
    {
        EventId = string.Empty;
        Uid = string.Empty;
        Summary = string.Empty;
        StartsAt = now.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        EndsAt = now.AddHours(1).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        Location = string.Empty;
        OrganizerEmail = string.Empty;
        AttendeeEmails = string.Empty;
        RecurrenceRule = string.Empty;
        ReminderMinutesBefore = string.Empty;
        TimeZoneId = string.Empty;
        AvailabilityStatus = string.Empty;
        RecurrenceParentId = string.Empty;
        RecurrenceOriginalStartsAt = string.Empty;
        ResetTemporalEditing(now);
        NotifyRepeatChoicesChanged();
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(IsEditingRecurrenceException));
    }

    public void Load(CalendarEvent calendarEvent) => LoadSeries(calendarEvent);

    /// <summary>Loads an explicit captured source for editing. Read-only selection does not call this method.</summary>
    public void LoadSeries(CalendarEvent calendarEvent, TimeZoneInfo? contextTimeZone = null) =>
        RunUnfinishedEditorPreparation(() => LoadSeriesCore(calendarEvent, contextTimeZone));

    private void LoadSeriesCore(CalendarEvent calendarEvent, TimeZoneInfo? contextTimeZone)
    {
        try
        {
            SetTemporalLoadError(string.Empty);
            Load(calendarEvent, calendarEvent.StartsAt, calendarEvent.EndsAt,
                calendarEvent.RecurrenceParentId, calendarEvent.RecurrenceOriginalStartsAt, contextTimeZone);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            BlockTemporalLoad("This event's times cannot currently be loaded for editing.");
        }
    }

    public void Load(CalendarEventViewModel occurrence) => TryLoad(occurrence, out _);

    public bool TryLoad(CalendarEventViewModel occurrence, out string error)
    {
        var originalError = string.Empty; var result = false;
        RunUnfinishedEditorPreparation(() => result = TryLoadCore(occurrence, out originalError));
        error = originalError; return result;
    }

    private bool TryLoadCore(CalendarEventViewModel occurrence, out string error)
    {
        error = string.Empty;
        if (occurrence.IsRecurrenceCancellation)
        {
            error = "Restore this cancelled occurrence before editing it.";
            BlockTemporalLoad(error); return false;
        }
        try
        {
            SetTemporalLoadError(string.Empty);
            if (occurrence.OccurrenceProjection is { IsSeriesMember: true })
            {
                if (!TryCreateOccurrenceEditSource(occurrence, out var draft, out error))
                { BlockTemporalLoad(error); return false; }
                Load(draft, draft.StartsAt, draft.EndsAt, draft.RecurrenceParentId, draft.RecurrenceOriginalStartsAt, occurrence.DisplayTimeZone);
                if (!occurrence.IsRecurrenceException) EventId = string.Empty;
                return true;
            }
            if (occurrence.OccurrenceProjection is not null)
            {
                Load(occurrence.Event, occurrence.OccurrenceStartsAt, occurrence.OccurrenceEndsAt,
                    occurrence.Event.RecurrenceParentId, occurrence.Event.RecurrenceOriginalStartsAt, occurrence.DisplayTimeZone);
                return true;
            }
            // Unselected compatibility constructor remains readable, but cannot
            // fabricate an exception identity from an index or moved timestamp.
            if (occurrence.IsRecurrenceOccurrence)
            {
                error = "Reload this series with the calendar occurrence view before editing one occurrence.";
                BlockTemporalLoad(error); return false;
            }
            Load(occurrence.Event, occurrence.OccurrenceStartsAt, occurrence.OccurrenceEndsAt,
                occurrence.Event.RecurrenceParentId, occurrence.Event.RecurrenceOriginalStartsAt, occurrence.DisplayTimeZone);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            error = "This occurrence's time or time zone cannot currently be loaded for editing.";
            BlockTemporalLoad(error); return false;
        }
    }

    private void Load(
        CalendarEvent calendarEvent,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        string? recurrenceParentId,
        DateTimeOffset? recurrenceOriginalStartsAt,
        TimeZoneInfo? contextTimeZone = null)
    {
        EventId = calendarEvent.Id;
        Uid = calendarEvent.ExternalUid ?? string.Empty;
        Summary = calendarEvent.Summary;
        StartsAt = startsAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        EndsAt = endsAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        Location = calendarEvent.Location ?? string.Empty;
        OrganizerEmail = calendarEvent.OrganizerEmail ?? string.Empty;
        AttendeeEmails = string.Join(", ", calendarEvent.AttendeeEmails);
        RecurrenceRule = calendarEvent.RecurrenceRule ?? string.Empty;
        var reminderOffsets = CalendarReminderPolicy.Normalize(calendarEvent.ReminderOffsetsMinutesBefore, calendarEvent.ReminderMinutesBefore);
        ReminderMinutesBefore = reminderOffsets.Count == 0
            ? string.Empty
            : string.Join(", ", reminderOffsets.Select(minutes => minutes.ToString(CultureInfo.InvariantCulture)));
        TimeZoneId = calendarEvent.TimeZoneId ?? string.Empty;
        AvailabilityStatus = calendarEvent.AvailabilityStatus ?? string.Empty;
        RecurrenceParentId = recurrenceParentId ?? string.Empty;
        RecurrenceOriginalStartsAt = recurrenceOriginalStartsAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
        LoadTemporalEditing(calendarEvent, startsAt, endsAt, contextTimeZone);
        NotifyRepeatChoicesChanged();
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(IsEditingRecurrenceException));
    }

    private void OnAvailabilityStatusChanged(string value)
    {
        OnPropertyChanged(nameof(AvailabilityPresetIndex));
        OnPropertyChanged(nameof(HasCustomAvailability));
    }

    private void OnReminderMinutesBeforeChanged(string value)
    {
        OnPropertyChanged(nameof(ReminderPresetIndex));
        OnPropertyChanged(nameof(HasCustomReminders));
    }

    private void OnRecurrenceRuleChanged(string value) => NotifyRepeatChoicesChanged();

    private void NotifyRepeatChoicesChanged()
    {
        OnPropertyChanged(nameof(RepeatPresetIndex));
        OnPropertyChanged(nameof(HasAdditionalRecurrenceDates));
        OnPropertyChanged(nameof(CanChooseRepeatPreset));
    }

    private void OnEventIdChanged(string value) => NotifyCalendarEditorStateChanged();

    private void OnSummaryChanged(string value) => NotifyCalendarEditorStateChanged();

    private void OnRecurrenceParentIdChanged(string value) => NotifyCalendarEditorStateChanged();

    private void OnRecurrenceOriginalStartsAtChanged(string value) => NotifyCalendarEditorStateChanged();

    private void NotifyCalendarEditorStateChanged()
    {
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(IsEditingRecurrenceException));
        OnPropertyChanged(nameof(AccessibilityLabel));
        OnPropertyChanged(nameof(HelpText));
        OnPropertyChanged(nameof(SaveActionAccessibilityLabel));
        OnPropertyChanged(nameof(SaveActionHelpText));
        OnPropertyChanged(nameof(DeleteActionAccessibilityLabel));
        OnPropertyChanged(nameof(DeleteActionHelpText));
        OnPropertyChanged(nameof(CanChooseRepeatPreset));
    }
}

// Nonserialized input correspondence only. Null text is retained exactly here;
// the unchanged schema3 translation still explicitly refuses it.
internal readonly record struct CalendarRawReceivedComponent(string? Text, bool Boolean,
    long? Intent, bool TranslationReturned);

internal sealed record CalendarRawReceivedFrame(
    CalendarRawReceivedComponent EventId,
    CalendarRawReceivedComponent Uid,
    CalendarRawReceivedComponent Summary,
    CalendarRawReceivedComponent StartsAt,
    CalendarRawReceivedComponent EndsAt,
    CalendarRawReceivedComponent Location,
    CalendarRawReceivedComponent Organizer,
    CalendarRawReceivedComponent Attendees,
    CalendarRawReceivedComponent Rule,
    CalendarRawReceivedComponent Reminders,
    CalendarRawReceivedComponent Zone,
    CalendarRawReceivedComponent Availability,
    CalendarRawReceivedComponent RecurrenceParentId,
    CalendarRawReceivedComponent RecurrenceOriginalStartsAt,
    CalendarRawReceivedComponent AllDay,
    CalendarRawReceivedComponent Floating,
    CalendarEditorRawObservation OriginalMetadata)
{
    internal bool TranslationReturned =>
        EventId.TranslationReturned &&
        Uid.TranslationReturned &&
        Summary.TranslationReturned &&
        StartsAt.TranslationReturned &&
        EndsAt.TranslationReturned &&
        Location.TranslationReturned &&
        Organizer.TranslationReturned &&
        Attendees.TranslationReturned &&
        Rule.TranslationReturned &&
        Reminders.TranslationReturned &&
        Zone.TranslationReturned &&
        Availability.TranslationReturned &&
        RecurrenceParentId.TranslationReturned &&
        RecurrenceOriginalStartsAt.TranslationReturned &&
        AllDay.TranslationReturned &&
        Floating.TranslationReturned;
    internal bool HasKnownIntents =>
        EventId.Intent is not null &&
        Uid.Intent is not null &&
        Summary.Intent is not null &&
        StartsAt.Intent is not null &&
        EndsAt.Intent is not null &&
        Location.Intent is not null &&
        Organizer.Intent is not null &&
        Attendees.Intent is not null &&
        Rule.Intent is not null &&
        Reminders.Intent is not null &&
        Zone.Intent is not null &&
        Availability.Intent is not null &&
        RecurrenceParentId.Intent is not null &&
        RecurrenceOriginalStartsAt.Intent is not null &&
        AllDay.Intent is not null &&
        Floating.Intent is not null;
    internal CalendarRawReceivedComponent Component(string property) => property switch
    {
        nameof(CalendarEditorViewModel.EventId) => EventId,
        nameof(CalendarEditorViewModel.Uid) => Uid,
        nameof(CalendarEditorViewModel.Summary) => Summary,
        nameof(CalendarEditorViewModel.StartsAt) => StartsAt,
        nameof(CalendarEditorViewModel.EndsAt) => EndsAt,
        nameof(CalendarEditorViewModel.Location) => Location,
        nameof(CalendarEditorViewModel.OrganizerEmail) => Organizer,
        nameof(CalendarEditorViewModel.AttendeeEmails) => Attendees,
        nameof(CalendarEditorViewModel.RecurrenceRule) => Rule,
        nameof(CalendarEditorViewModel.ReminderMinutesBefore) => Reminders,
        nameof(CalendarEditorViewModel.TimeZoneId) => Zone,
        nameof(CalendarEditorViewModel.AvailabilityStatus) => Availability,
        nameof(CalendarEditorViewModel.RecurrenceParentId) => RecurrenceParentId,
        nameof(CalendarEditorViewModel.RecurrenceOriginalStartsAt) => RecurrenceOriginalStartsAt,
        nameof(CalendarEditorViewModel.IsAllDay) => AllDay,
        nameof(CalendarEditorViewModel.IsFloatingTime) => Floating,
        _ => throw new InvalidOperationException("The original Calendar input property is unsupported.")
    };
    internal CalendarRawReceivedFrame WithComponent(string property, CalendarRawReceivedComponent actual) => property switch
    {
        nameof(CalendarEditorViewModel.EventId) => this with { EventId = actual },
        nameof(CalendarEditorViewModel.Uid) => this with { Uid = actual },
        nameof(CalendarEditorViewModel.Summary) => this with { Summary = actual },
        nameof(CalendarEditorViewModel.StartsAt) => this with { StartsAt = actual },
        nameof(CalendarEditorViewModel.EndsAt) => this with { EndsAt = actual },
        nameof(CalendarEditorViewModel.Location) => this with { Location = actual },
        nameof(CalendarEditorViewModel.OrganizerEmail) => this with { Organizer = actual },
        nameof(CalendarEditorViewModel.AttendeeEmails) => this with { Attendees = actual },
        nameof(CalendarEditorViewModel.RecurrenceRule) => this with { Rule = actual },
        nameof(CalendarEditorViewModel.ReminderMinutesBefore) => this with { Reminders = actual },
        nameof(CalendarEditorViewModel.TimeZoneId) => this with { Zone = actual },
        nameof(CalendarEditorViewModel.AvailabilityStatus) => this with { Availability = actual },
        nameof(CalendarEditorViewModel.RecurrenceParentId) => this with { RecurrenceParentId = actual },
        nameof(CalendarEditorViewModel.RecurrenceOriginalStartsAt) => this with { RecurrenceOriginalStartsAt = actual },
        nameof(CalendarEditorViewModel.IsAllDay) => this with { AllDay = actual },
        nameof(CalendarEditorViewModel.IsFloatingTime) => this with { Floating = actual },
        _ => throw new InvalidOperationException("The original Calendar input property is unsupported.")
    };
    internal static CalendarRawReceivedFrame FromOriginal(CalendarEditorRawObservation original, long? intent, bool translated = true) => new(
        new(original.EventId, false, intent, translated),
        new(original.Uid, false, intent, translated),
        new(original.Fields.Summary, false, intent, translated),
        new(original.Fields.StartsAt, false, intent, translated),
        new(original.Fields.EndsAt, false, intent, translated),
        new(original.Fields.Location, false, intent, translated),
        new(original.Fields.Organizer, false, intent, translated),
        new(original.Fields.Attendees, false, intent, translated),
        new(original.Fields.Rule, false, intent, translated),
        new(original.Fields.Reminders, false, intent, translated),
        new(original.Fields.Zone, false, intent, translated),
        new(original.Fields.Availability, false, intent, translated),
        new(original.RecurrenceParentId, false, intent, translated),
        new(original.RecurrenceOriginalStartsAt, false, intent, translated),
        new(null, original.Fields.AllDay, intent, translated),
        new(null, original.Fields.Floating, intent, translated),
        original);
    internal CalendarEditorRawObservation ToOriginalData()
    {
        if (!HasKnownIntents) throw new InvalidDataException("The actual received Calendar input intent is unknown. Its original value remains held.");
        static string Text(CalendarRawReceivedComponent value) => value.Text ??
            throw new InvalidDataException("Received Calendar null text cannot be encoded by schema3. Keep the original input.");
        return OriginalMetadata with
        {
            Fields = new(Text(Summary), Text(StartsAt), Text(EndsAt), Text(Location),
                Text(Organizer), Text(Attendees), Text(Rule), Text(Reminders), Text(Zone),
                Text(Availability), AllDay.Boolean, Floating.Boolean),
            EventId = Text(EventId), Uid = Text(Uid), RecurrenceParentId = Text(RecurrenceParentId),
            RecurrenceOriginalStartsAt = Text(RecurrenceOriginalStartsAt)
        };
    }
    internal bool SameRawAndBaseline(CalendarRawReceivedFrame other) =>
        EventId.Text == other.EventId.Text &&
        Uid.Text == other.Uid.Text &&
        Summary.Text == other.Summary.Text &&
        StartsAt.Text == other.StartsAt.Text &&
        EndsAt.Text == other.EndsAt.Text &&
        Location.Text == other.Location.Text &&
        Organizer.Text == other.Organizer.Text &&
        Attendees.Text == other.Attendees.Text &&
        Rule.Text == other.Rule.Text &&
        Reminders.Text == other.Reminders.Text &&
        Zone.Text == other.Zone.Text &&
        Availability.Text == other.Availability.Text &&
        RecurrenceParentId.Text == other.RecurrenceParentId.Text &&
        RecurrenceOriginalStartsAt.Text == other.RecurrenceOriginalStartsAt.Text &&
        AllDay.Boolean == other.AllDay.Boolean &&
        Floating.Boolean == other.Floating.Boolean &&
        ReferenceEquals(OriginalMetadata.LoadedTemporalSource, other.OriginalMetadata.LoadedTemporalSource) &&
        OriginalMetadata.LoadedStartText == other.OriginalMetadata.LoadedStartText &&
        OriginalMetadata.LoadedEndText == other.OriginalMetadata.LoadedEndText &&
        OriginalMetadata.LoadedZoneText == other.OriginalMetadata.LoadedZoneText &&
        OriginalMetadata.LoadedAllDay == other.OriginalMetadata.LoadedAllDay &&
        OriginalMetadata.LoadedFloating == other.OriginalMetadata.LoadedFloating &&
        OriginalMetadata.TemporalLoadError == other.OriginalMetadata.TemporalLoadError;
}
