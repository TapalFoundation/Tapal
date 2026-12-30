// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.App.ViewModels;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// Declared product history only. The actual configured supplier must own the
// profile, checkpoint identity/revision and conditional receiver. No actor,
// SessionId, Task, Exception or live edit permission is part of this wire.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedWorkPayload(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] CalendarUnfinishedEditor Editor,
    [property: JsonRequired] CalendarUnfinishedSession? Session,
    [property: JsonRequired] CalendarUnfinishedSession? SeriesDeleteReview,
    [property: JsonRequired] CalendarUnfinishedMutationAttempt? PriorMutation);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedEditor(
    [property: JsonRequired] CalendarEditorFields RawFields,
    [property: JsonRequired] string RawEventId,
    [property: JsonRequired] string RawUid,
    [property: JsonRequired] string RawRecurrenceParentId,
    [property: JsonRequired] string RawRecurrenceOriginalStartsAt,
    [property: JsonRequired] CalendarUnfinishedTemporalBaseline TemporalBaseline,
    [property: JsonRequired] CalendarUnfinishedSelection Selection,
    [property: JsonRequired] bool WasLoading,
    [property: JsonRequired] bool WasBusy,
    [property: JsonRequired] bool WasHeld,
    [property: JsonRequired] string StatusText);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedTemporalBaseline(
    [property: JsonRequired] CalendarEvent? LoadedSourceEvent,
    [property: JsonRequired] string LoadedStartText,
    [property: JsonRequired] string LoadedEndText,
    [property: JsonRequired] string LoadedZoneText,
    [property: JsonRequired] bool LoadedAllDay,
    [property: JsonRequired] bool LoadedFloating,
    [property: JsonRequired] string TemporalLoadError);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedSelectedItem(
    [property: JsonRequired] string EventId,
    [property: JsonRequired] string OccurrenceKey,
    [property: JsonRequired] string? SourceAccountId,
    [property: JsonRequired] CalendarRowObservation? OriginalRow,
    [property: JsonRequired] string DisplayContextTimeZoneId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedSelection(
    [property: JsonRequired] CalendarOccurrenceSourceScope? ObservedScope,
    [property: JsonRequired] string? ObservedDatabaseEpoch,
    [property: JsonRequired] CalendarUnfinishedSelectedItem? Event,
    [property: JsonRequired] CalendarUnfinishedSelectedItem? Cancellation);

// New already owns a proposed ID/UID before explicit Save; capture never makes
// another. Source/family/slot are detached historical data, not restored guards.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedSession(
    [property: JsonRequired] CalendarEditIntent Intent,
    [property: JsonRequired] string ProposedId,
    [property: JsonRequired] CalendarEvent? Source,
    [property: JsonRequired] CalendarMutationContext? Family,
    [property: JsonRequired] CalendarSlotProbe? OriginalSlot,
    [property: JsonRequired] string? ExpectedExistingChildId,
    [property: JsonRequired] CalendarEditorFields BaselineFields);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedRequest(
    [property: JsonRequired] CreateLocalCalendarRoot? CreateRoot,
    [property: JsonRequired] ReplaceLocalCalendarEvent? Replace,
    [property: JsonRequired] WriteLocalCalendarOccurrence? WriteOccurrence,
    [property: JsonRequired] RestoreLocalCalendarOccurrence? RestoreOccurrence,
    [property: JsonRequired] DeleteLocalCalendarLeaf? DeleteLeaf,
    [property: JsonRequired] DeleteLocalCalendarSeries? DeleteSeries)
{
    internal static CalendarUnfinishedRequest FromOriginal(LocalCalendarMutationRequest request) => request switch
    {
        CreateLocalCalendarRoot value => new(value, null, null, null, null, null),
        ReplaceLocalCalendarEvent value => new(null, value, null, null, null, null),
        WriteLocalCalendarOccurrence value => new(null, null, value, null, null, null),
        RestoreLocalCalendarOccurrence value => new(null, null, null, value, null, null),
        DeleteLocalCalendarLeaf value => new(null, null, null, null, value, null),
        DeleteLocalCalendarSeries value => new(null, null, null, null, null, value),
        _ => throw new InvalidDataException("The unfinished Calendar request is unsupported.")
    };

    internal LocalCalendarMutationRequest ToOriginalData()
    {
        if ((CreateRoot is null ? 0 : 1) + (Replace is null ? 0 : 1) +
            (WriteOccurrence is null ? 0 : 1) + (RestoreOccurrence is null ? 0 : 1) +
            (DeleteLeaf is null ? 0 : 1) + (DeleteSeries is null ? 0 : 1) != 1)
            throw new InvalidDataException("Retain exactly one original Calendar request.");
        return (LocalCalendarMutationRequest?)CreateRoot ?? Replace ?? WriteOccurrence ??
            RestoreOccurrence ?? DeleteLeaf ?? (LocalCalendarMutationRequest)DeleteSeries!;
    }
}

// Declared returned facts, not an archive of the resulting stored events. The
// full original result remains live for original verification/presentation.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedReturnedFacts(
    [property: JsonRequired] LocalCalendarMutationStatus Status,
    [property: JsonRequired] LocalCalendarMutationReason? Reason,
    [property: JsonRequired] IReadOnlyList<string> AffectedEventIds,
    [property: JsonRequired] bool ContextWasPresent,
    [property: JsonRequired] string? ContextSelectedEventId,
    [property: JsonRequired] string? ContextDatabaseEpoch,
    [property: JsonRequired] CalendarMutationGuard? ContextGuard);

// Each boolean is a real original phase fact. LocalApplyFinallyReached is not
// whole Task completion, returned close, a clean settlement or durability.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CalendarUnfinishedMutationAttempt(
    [property: JsonRequired] CalendarUnfinishedEditor EditorAtSubmission,
    [property: JsonRequired] CalendarUnfinishedSession SessionAtSubmission,
    [property: JsonRequired] CalendarUnfinishedRequest Request,
    [property: JsonRequired] bool InvocationAttempted,
    [property: JsonRequired] bool StoreCallReturnedNormally,
    [property: JsonRequired] bool AcknowledgedCleanupExceptionObserved,
    [property: JsonRequired] bool ReturnedResultWasPresent,
    [property: JsonRequired] CalendarUnfinishedReturnedFacts? ReturnedFacts,
    [property: JsonRequired] bool AcknowledgementVerified,
    [property: JsonRequired] bool RefusalVerified,
    [property: JsonRequired] bool LocalApplyFinallyReached,
    [property: JsonRequired] bool CleanupAuditOrRefreshAttention,
    [property: JsonRequired] bool OriginalEffectFailureObserved,
    [property: JsonRequired] bool BoundaryOrPresentationFailureObserved,
    [property: JsonRequired] bool AuditFailureObserved,
    [property: JsonRequired] bool RefreshFailureObserved,
    [property: JsonRequired] bool StatusNotificationFailureObserved,
    [property: JsonRequired] bool FinalNotificationFailureObserved);

internal static class CalendarUnfinishedWorkContract
{
    internal const int CurrentSchemaVersion = 3;
    internal const string FileName = "calendar-unfinished-work.json";
    internal const string EncryptionKeyName = "tapal.calendar-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.CalendarUnfinishedWork.v1";
    internal const int MaximumRawFieldCharacters = 65_536;
    internal const int MaximumRawTextUtf8Bytes = 4 * 1024 * 1024;
    internal const int MaximumPayloadUtf8Bytes = 64 * 1024 * 1024;
    internal const int MaximumEncryptedFileBytes = 2 * MaximumPayloadUtf8Bytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Reuse the sole original bounded Calendar input/family capture, rather than
    // maintaining another event/temporal/family validator or query engine.
    internal static CalendarUnfinishedWorkPayload Capture(CalendarUnfinishedWorkPayload source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SchemaVersion != CurrentSchemaVersion) throw Invalid("The Calendar recovery schema is unsupported. Preserve it unchanged.");
        var budget = new RawBudget();
        var editor = CaptureEditor(source.Editor, budget);
        var session = source.Session is { } current ? CaptureSession(current, budget) : null;
        var review = source.SeriesDeleteReview is { } series ? CaptureSession(series, budget) : null;
        if (review is { Intent: not CalendarEditIntent.Series }) throw Invalid("The series-delete observation is invalid.");
        return source with { Editor = editor, Session = session, SeriesDeleteReview = review,
            PriorMutation = source.PriorMutation is { } prior ? CaptureAttempt(prior, budget) : null };
    }

    internal static CalendarEvent? CaptureEvent(CalendarEvent? source)
    {
        if (source is null) return null;
        var result = LocalCalendarMutationCapture.Capture(new CreateLocalCalendarRoot(source), CancellationToken.None).Proposed!;
        // Original mutation capture derives absent reminder offsets for effect
        // semantics. Recovery preserves the actual source's null representation.
        return result with { ReminderOffsetsMinutesBefore = source.ReminderOffsetsMinutesBefore is null ? null : result.ReminderOffsetsMinutesBefore };
    }

    internal static CalendarUnfinishedReturnedFacts? CaptureReturned(LocalCalendarMutationResult? source)
    {
        if (source is null) return null;
        var context = source.Context is { } family ? MainWindowViewModel.CaptureCalendarEditContext(family, family.SelectedEventId) : null;
        return CaptureReturnedFacts(new(source.Status, source.Reason, source.AffectedEventIds, context is not null,
            context?.SelectedEventId, context?.DatabaseEpoch, context?.Guard));
    }

    private static CalendarUnfinishedMutationAttempt CaptureAttempt(CalendarUnfinishedMutationAttempt source, RawBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        var editor = CaptureEditor(source.EditorAtSubmission, budget);
        var session = CaptureSession(source.SessionAtSubmission, budget);
        ArgumentNullException.ThrowIfNull(source.Request);
        var request = CalendarUnfinishedRequest.FromOriginal(LocalCalendarMutationCapture.Capture(source.Request.ToOriginalData(), CancellationToken.None).Request);
        if (source.StoreCallReturnedNormally && source.AcknowledgedCleanupExceptionObserved ||
            !source.InvocationAttempted && (source.StoreCallReturnedNormally || source.AcknowledgedCleanupExceptionObserved || source.OriginalEffectFailureObserved) ||
            source.StoreCallReturnedNormally && source.OriginalEffectFailureObserved ||
            source.AcknowledgedCleanupExceptionObserved && source.OriginalEffectFailureObserved ||
            source.ReturnedResultWasPresent != (source.ReturnedFacts is not null) ||
            source.ReturnedResultWasPresent && !source.StoreCallReturnedNormally && !source.AcknowledgedCleanupExceptionObserved ||
            source.AcknowledgementVerified && source.RefusalVerified)
            throw Invalid("The original Calendar return and phase facts disagree. Retain the live input.");
        var facts = source.ReturnedFacts is { } result ? CaptureReturnedFacts(result) : null;
        if (source.AcknowledgedCleanupExceptionObserved && facts?.Status is not (LocalCalendarMutationStatus.Applied or LocalCalendarMutationStatus.NoChange))
            throw Invalid("The acknowledged cleanup path has no supported actual result.");
        if (source.AcknowledgementVerified && (facts is null || facts.Status is not (LocalCalendarMutationStatus.Applied or LocalCalendarMutationStatus.NoChange) || facts.Reason is not null) ||
            source.RefusalVerified && (facts is null || facts.Status is LocalCalendarMutationStatus.Applied or LocalCalendarMutationStatus.NoChange ||
                facts.Reason is null || facts.ContextWasPresent || facts.AffectedEventIds.Count != 0))
            throw Invalid("The historical original verification flags have an invalid result shape.");
        return source with { EditorAtSubmission = editor, SessionAtSubmission = session, Request = request, ReturnedFacts = facts };
    }

    private static CalendarUnfinishedReturnedFacts CaptureReturnedFacts(CalendarUnfinishedReturnedFacts source)
    {
        if (!Enum.IsDefined(source.Status) || source.Reason is { } reason && !Enum.IsDefined(reason)) throw Invalid("The Calendar return is unsupported.");
        if (source.ContextWasPresent != (source.ContextGuard is not null) ||
            !source.ContextWasPresent && (source.ContextDatabaseEpoch is not null || source.ContextSelectedEventId is not null))
            throw Invalid("The declared Calendar context facts disagree.");
        if (source.ContextWasPresent && (!LocalCalendarMutationCapture.IsValidIdentity(source.ContextSelectedEventId, CancellationToken.None) ||
            source.ContextDatabaseEpoch is { } epoch && !CalendarRowObservation.IsValidDatabaseEpoch(epoch)))
            throw Invalid("The returned Calendar context identity is invalid.");
        var guard = source.ContextGuard is { } value
            ? LocalCalendarMutationCapture.Capture(new DeleteLocalCalendarSeries(value), CancellationToken.None).Expected : null;
        ArgumentNullException.ThrowIfNull(source.AffectedEventIds);
        if (source.AffectedEventIds.Count > LocalCalendarMutationCapture.MaximumFamilyRows) throw Invalid("The Calendar return exceeds recovery limits.");
        var count = source.AffectedEventIds.Count;
        if (count < 0) throw Invalid("The Calendar return count is invalid.");
        var ids = new string[count];
        for (var index = 0; index < count; index++)
        {
            ids[index] = source.AffectedEventIds[index];
            if (!LocalCalendarMutationCapture.IsValidIdentity(ids[index], CancellationToken.None)) throw Invalid("The Calendar return identity is invalid.");
        }
        if (source.AffectedEventIds.Count != count) throw Invalid("The Calendar return changed during capture.");
        return source with { ContextGuard = guard, AffectedEventIds = Array.AsReadOnly(ids) };
    }

    private static CalendarUnfinishedSession CaptureSession(CalendarUnfinishedSession source, RawBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(source.Intent) || !LocalCalendarMutationCapture.IsValidIdentity(source.ProposedId, CancellationToken.None))
            throw Invalid("The Calendar session has no supported original proposed identity.");
        budget.Text(source.ProposedId); budget.Optional(source.ExpectedExistingChildId); Fields(source.BaselineFields, budget);
        var family = source.Family is { } context ? MainWindowViewModel.CaptureCalendarEditContext(context, context.SelectedEventId) : null;
        var value = CaptureEvent(source.Source);
        CalendarSlotProbe? original = null;
        if (source.OriginalSlot is { } slot)
        {
            if (family is null) throw Invalid("The original Calendar slot has no captured family.");
            original = LocalCalendarMutationCapture.Capture(new RestoreLocalCalendarOccurrence(value?.Id ?? source.ProposedId, family.Guard, slot), CancellationToken.None).Probe;
        }
        return source with { Source = value, Family = family, OriginalSlot = original };
    }

    private static CalendarUnfinishedEditor CaptureEditor(CalendarUnfinishedEditor source, RawBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source); Fields(source.RawFields, budget);
        budget.Text(source.RawEventId); budget.Text(source.RawUid); budget.Text(source.RawRecurrenceParentId);
        budget.Text(source.RawRecurrenceOriginalStartsAt); budget.Text(source.StatusText);
        ArgumentNullException.ThrowIfNull(source.TemporalBaseline);
        var baseline = source.TemporalBaseline;
        budget.Text(baseline.LoadedStartText); budget.Text(baseline.LoadedEndText); budget.Text(baseline.LoadedZoneText); budget.Text(baseline.TemporalLoadError);
        ArgumentNullException.ThrowIfNull(source.Selection);
        if (source.Selection.ObservedDatabaseEpoch is { } epoch && !CalendarRowObservation.IsValidDatabaseEpoch(epoch))
            throw Invalid("The Calendar source epoch is invalid. Preserve the original input.");
        return source with { TemporalBaseline = baseline with { LoadedSourceEvent = CaptureEvent(baseline.LoadedSourceEvent) },
            Selection = source.Selection with { ObservedScope = source.Selection.ObservedScope?.ValidateAndSnapshot(),
                Event = Selected(source.Selection.Event, budget), Cancellation = Selected(source.Selection.Cancellation, budget) } };
    }

    private static CalendarUnfinishedSelectedItem? Selected(CalendarUnfinishedSelectedItem? source, RawBudget budget)
    {
        if (source is null) return null;
        budget.Text(source.EventId); budget.Text(source.OccurrenceKey); budget.Optional(source.SourceAccountId); budget.Text(source.DisplayContextTimeZoneId);
        var row = source.OriginalRow;
        if (row is not null)
        {
            if (!CalendarRowObservation.IsValidDatabaseEpoch(row.DatabaseEpoch) || row.Version?.EventId != source.EventId) throw Invalid("The original Calendar row identity is invalid.");
            var captured = LocalCalendarMutationCapture.Capture(new DeleteLocalCalendarSeries(new(row.Version, Array.Empty<CalendarRowVersion>())), CancellationToken.None).Expected!;
            row = new(row.DatabaseEpoch, captured.Root);
        }
        return source with { OriginalRow = row };
    }

    private static void Fields(CalendarEditorFields source, RawBudget budget)
    {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var value in new[] { source.Summary, source.StartsAt, source.EndsAt, source.Location, source.Organizer,
                     source.Attendees, source.Rule, source.Reminders, source.Zone, source.Availability }) budget.Text(value);
    }
    private sealed class RawBudget
    {
        private int remaining = MaximumRawTextUtf8Bytes;
        internal void Optional(string? value) { if (value is not null) Text(value); }
        internal void Text(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Length > MaximumRawFieldCharacters) throw Invalid("Calendar text exceeds recovery capacity. Keep the original input.");
            int bytes;
            try { bytes = StrictUtf8.GetByteCount(value); }
            catch (EncoderFallbackException error) { throw new InvalidDataException("Calendar text contains malformed Unicode. Keep it unchanged.", error); }
            if (bytes > remaining) throw Invalid("Calendar text exceeds recovery capacity. Postpone update.");
            remaining -= bytes;
        }
    }
    private static InvalidDataException Invalid(string message) => new(message);
}

// Product plaintext only; no file, secret, admission, scheduler or replay. The
// actual supplier must authenticate before Decode and own/clear returned bytes.
internal static class CalendarUnfinishedWorkCodec
{
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.General)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 32 };
    internal static CalendarUnfinishedWorkPayload CaptureImmutablePayload(CalendarUnfinishedWorkPayload source) => CalendarUnfinishedWorkContract.Capture(source);
    internal static byte[] Encode(CalendarUnfinishedWorkPayload source) =>
        AppJsonSerializer.EncodeCapturedDocument(source, CaptureImmutablePayload, WireOptions,
            CalendarUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
    internal static CalendarUnfinishedWorkPayload Decode(ReadOnlySpan<byte> authenticatedPlaintext) =>
        AppJsonSerializer.DecodeCapturedDocument<CalendarUnfinishedWorkPayload>(authenticatedPlaintext, CaptureImmutablePayload, WireOptions,
            CalendarUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
}
