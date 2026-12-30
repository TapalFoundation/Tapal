using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using CapturedCalendarMutation = Tapal.Core.Calendar.CapturedLocalCalendarMutation;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int CalendarMutationFieldLimit = LocalCalendarMutationCapture.MaximumFieldCharacters;
    private static readonly CalendarSourceReadLimits CalendarMutationReadLimits =
        CalendarSourceReadLimits.Default with { MaximumRows = CalendarMutationMaximumFamilyRows };
    private static CalendarOccurrenceLimits CalendarMutationSemanticLimits => LocalCalendarMutationCapture.SemanticLimits;

    private sealed record CalendarMutationWriteProjection(CalendarEvent Event, string AttendeesJson,
        string? RemindersJson, string? TemporalJson, bool KeepStart, bool KeepEnd,
        bool KeepAttendees, bool KeepReminders, bool KeepTemporal, bool RewriteOriginal);
    private sealed class CalendarMutationRefusal(LocalCalendarMutationStatus status, LocalCalendarMutationReason reason) : Exception
    {
        internal LocalCalendarMutationStatus Status { get; } = status;
        internal LocalCalendarMutationReason Reason { get; } = reason;
    }
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void RefuseCalendarMutation(LocalCalendarMutationStatus status, LocalCalendarMutationReason reason) =>
        throw new CalendarMutationRefusal(status, reason);
    private static LocalCalendarMutationResult CalendarMutationRefused(LocalCalendarMutationStatus status, LocalCalendarMutationReason reason) =>
        new(status, reason, Array.Empty<string>());

    private static CapturedCalendarMutation CaptureCalendarMutation(LocalCalendarMutationRequest request, CancellationToken token)
    {
        try { return LocalCalendarMutationCapture.Capture(request, token); }
        catch (LocalCalendarInputException refusal)
        { throw new CalendarMutationRefusal(refusal.Status, refusal.Reason); }
    }

    private static bool CalendarMutationSameInstant(DateTimeOffset? left, DateTimeOffset? right) =>
        left is null ? right is null : right is { } value && left.Value.EqualsExact(value);
    private static bool CalendarMutationSameTypedOriginal(CalendarTemporalMetadata left, CalendarTemporalMetadata right)
    {
        var first = left.RecurrenceId; var second = right.RecurrenceId;
        if (first is null || second is null) return first is null && second is null;
        if (first.Kind != second.Kind || first.Value.Ticks != second.Value.Ticks || first.Value.Kind != second.Value.Kind || first.TimeZoneId != second.TimeZoneId) return false;
        var leftZone = left.TimeZones.SingleOrDefault(zone => zone.TimeZoneId == first.TimeZoneId);
        var rightZone = right.TimeZones.SingleOrDefault(zone => zone.TimeZoneId == second.TimeZoneId);
        return leftZone == rightZone;
    }

    private static CalendarMutationWriteProjection BuildCalendarMutationProjection(CalendarEvent proposed,
        CalendarEvent? existing, bool allowPromotion, CancellationToken token)
    {
        var temporal = proposed.Temporal;
        var keepTemporal = false;
        if (existing?.Temporal is { } known && temporal is null)
        {
            if (!existing.StartsAt.EqualsExact(proposed.StartsAt) || !existing.EndsAt.EqualsExact(proposed.EndsAt) ||
                existing.TimeZoneId != proposed.TimeZoneId || existing.RecurrenceRule != proposed.RecurrenceRule ||
                existing.RecurrenceParentId != proposed.RecurrenceParentId || !CalendarMutationSameInstant(existing.RecurrenceOriginalStartsAt, proposed.RecurrenceOriginalStartsAt) ||
                existing.RecurrenceExceptionKind != proposed.RecurrenceExceptionKind || existing.ExternalUid != proposed.ExternalUid || existing.SourceAccountId != proposed.SourceAccountId)
                RefuseCalendarMutation(LocalCalendarMutationStatus.Unsupported, LocalCalendarMutationReason.UnsupportedTemporalChange);
            temporal = known; keepTemporal = true;
        }
        if (existing?.RecurrenceParentId is not null)
        {
            if (existing.Temporal is { } original && temporal is { } replacement && !CalendarMutationSameTypedOriginal(original, replacement))
                RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.IdentityChange);
            if (existing.Temporal is null && temporal is not null)
            {
                if (!allowPromotion || temporal.RecurrenceId?.Kind is not (CalendarTemporalKind.Utc or CalendarTemporalKind.Zoned) ||
                    existing.RecurrenceOriginalStartsAt != proposed.RecurrenceOriginalStartsAt)
                    RefuseCalendarMutation(LocalCalendarMutationStatus.Unsupported, LocalCalendarMutationReason.UnsupportedTemporalChange);
            }
            else if (!CalendarMutationSameInstant(existing.RecurrenceOriginalStartsAt, proposed.RecurrenceOriginalStartsAt))
                RefuseCalendarMutation(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.IdentityChange);
        }
        var keepStart = existing is not null && existing.StartsAt.EqualsExact(proposed.StartsAt);
        var keepEnd = existing is not null && existing.EndsAt.EqualsExact(proposed.EndsAt);
        var keepAttendees = existing is not null && existing.AttendeeEmails.SequenceEqual(proposed.AttendeeEmails, StringComparer.Ordinal);
        var keepReminders = existing is not null && existing.ReminderMinutesBefore == proposed.ReminderMinutesBefore &&
            existing.ReminderOffsetsMinutesBefore!.SequenceEqual(proposed.ReminderOffsetsMinutesBefore!);
        var rewriteOriginal = existing is null || existing.Temporal is null && temporal is not null && allowPromotion;
        var effective = proposed with
        {
            StartsAt = keepStart ? existing!.StartsAt : proposed.StartsAt.ToUniversalTime(),
            EndsAt = keepEnd ? existing!.EndsAt : proposed.EndsAt.ToUniversalTime(),
            RecurrenceOriginalStartsAt = rewriteOriginal ? proposed.RecurrenceOriginalStartsAt?.ToUniversalTime() : existing!.RecurrenceOriginalStartsAt,
            Temporal = temporal
        };
        var attendeeJson = DataJsonSerializer.SerializeStrings(effective.AttendeeEmails);
        var reminderJson = effective.ReminderOffsetsMinutesBefore!.Count == 0 ? null : DataJsonSerializer.SerializeIntegers(effective.ReminderOffsetsMinutesBefore);
        var temporalJson = keepTemporal || temporal is null ? null : CalendarTemporalJsonCodec.Serialize(temporal, token);
        return new(effective, attendeeJson, reminderJson, temporalJson, keepStart, keepEnd, keepAttendees, keepReminders, keepTemporal, rewriteOriginal);
    }

    private static string CalendarMutationTimestamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);
    private static void BindCalendarMutationWrite(SqliteCommand command, CalendarMutationWriteProjection projection)
    {
        var item = projection.Event;
        foreach (var parameter in new (string Name, object? Value)[]
        {
            ("$id", item.Id), ("$uid", item.ExternalUid), ("$summary", item.Summary),
            ("$start", CalendarMutationTimestamp(item.StartsAt)), ("$end", CalendarMutationTimestamp(item.EndsAt)),
            ("$location", item.Location), ("$organizer", item.OrganizerEmail), ("$attendees", projection.AttendeesJson),
            ("$rule", item.RecurrenceRule), ("$reminder", item.ReminderMinutesBefore), ("$zone", item.TimeZoneId),
            ("$availability", item.AvailabilityStatus), ("$parent", item.RecurrenceParentId),
            ("$original", item.RecurrenceOriginalStartsAt is { } original ? CalendarMutationTimestamp(original) : null),
            ("$kind", item.RecurrenceExceptionKind), ("$reminders", projection.RemindersJson), ("$temporal", projection.TemporalJson),
            ("$keepStart", projection.KeepStart), ("$keepEnd", projection.KeepEnd), ("$keepAttendees", projection.KeepAttendees),
            ("$keepReminders", projection.KeepReminders), ("$keepTemporal", projection.KeepTemporal), ("$rewriteOriginal", projection.RewriteOriginal)
        }) AddParameter(command, parameter.Name, parameter.Value);
    }

    private const string CalendarMutationWriteEquality = """
        summary IS $summary AND starts_at_utc IS CASE WHEN $keepStart THEN starts_at_utc ELSE $start END
        AND ends_at_utc IS CASE WHEN $keepEnd THEN ends_at_utc ELSE $end END
        AND location IS $location AND organizer_email IS $organizer
        AND attendee_json IS CASE WHEN $keepAttendees THEN attendee_json ELSE $attendees END
        AND recurrence_rule IS $rule AND reminder_minutes_before IS $reminder AND time_zone_id IS $zone
        AND availability_status IS $availability AND recurrence_exception_kind IS $kind
        AND recurrence_original_starts_at_utc IS CASE WHEN $rewriteOriginal THEN $original ELSE recurrence_original_starts_at_utc END
        AND reminder_offsets_json IS CASE WHEN $keepReminders THEN reminder_offsets_json ELSE $reminders END
        AND temporal_json IS CASE WHEN $keepTemporal THEN temporal_json ELSE $temporal END
        """;
    private const string CalendarMutationExactVersion = """
        id IS $id AND source_account_id IS NULL AND EXISTS(
            SELECT 1 FROM calendar_event_versions AS v WHERE v.event_id IS calendar_events.id
                AND v.incarnation IS $incarnation AND v.revision IS $revision)
        """;

    private static async Task RequireCalendarMutationProjectionBudgetAsync(SqliteConnection connection,
        SqliteTransaction transaction, CalendarMutationWriteProjection projection, CalendarRowVersion? expected,
        CalendarSourceReadBudget budget, Encoding encoding, CancellationToken token)
    {
        // Charge newly retained serialized strings as well as the observed source.
        // Preserved SQL JSON is already charged by the strict current-family read.
        foreach (var value in new[] { projection.AttendeesJson, projection.RemindersJson, projection.TemporalJson })
        {
            token.ThrowIfCancellationRequested();
            if (value is not null) budget.Characters(value.Length);
        }
        var fields = new[] { "$id", "$uid", "$summary", "$start", "$end", "$location", "$organizer", "$attendees",
            "$rule", "$reminder", "$zone", "$availability", "$parent", "$original", "$kind", "$reminders", "NULL", "$temporal" };
        if (expected is not null)
        {
            fields[3] = "CASE WHEN $keepStart THEN starts_at_utc ELSE $start END";
            fields[4] = "CASE WHEN $keepEnd THEN ends_at_utc ELSE $end END";
            fields[7] = "CASE WHEN $keepAttendees THEN attendee_json ELSE $attendees END";
            fields[13] = "CASE WHEN $rewriteOriginal THEN $original ELSE recurrence_original_starts_at_utc END";
            fields[15] = "CASE WHEN $keepReminders THEN reminder_offsets_json ELSE $reminders END";
            fields[17] = "CASE WHEN $keepTemporal THEN temporal_json ELSE $temporal END";
        }
        var lengths = string.Join(",", fields.Select(field => $"COALESCE(length(CAST(({field}) AS BLOB)),0)"));
        var command = CreateCommand(connection, $"SELECT {lengths}" +
            (expected is null ? ";" : $" FROM calendar_events WHERE {CalendarMutationExactVersion};"), transaction);
        await using var profilePhysical1 = RetainProfileSqlResource(command);
        try
        {
            BindCalendarMutationWrite(command, projection);
            if (expected is not null)
            {
                AddParameter(command, "$incarnation", expected.Incarnation); AddParameter(command, "$revision", expected.Revision);
            }
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            await using var profilePhysical2 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(token)) throw new InvalidDataException("Calendar prospective row is unavailable.");
                for (var index = 0; index < fields.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var length = reader.GetInt64(index);
                    var cap = index == 17 ? (encoding is UnicodeEncoding ? 2L : 1L) * CalendarTemporalJsonCodec.MaximumBytes
                        : index is 7 or 15 ? budget.Limits.MaximumEncodedBytes : 4L * CalendarMutationFieldLimit;
                    if (length > cap) RefuseCalendarMutation(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit);
                    budget.Encoded(length);
                }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RequireCalendarMutationProjectionReadbackAsync(SqliteConnection connection,
        SqliteTransaction transaction, CalendarMutationWriteProjection projection, CalendarRowVersion actualVersion, CancellationToken token)
    {
        // Original parameter projection is also the exact persisted content
        // readback. The current trigger-minted version is observed separately.
        var command = CreateCommand(connection, $"SELECT {CalendarMutationWriteEquality} AND external_uid IS $uid " +
            $"AND recurrence_parent_id IS $parent FROM calendar_events WHERE {CalendarMutationExactVersion};", transaction);
        await using var physical = RetainProfileSqlResource(command);
        try
        {
            BindCalendarMutationWrite(command, projection);
            AddParameter(command, "$incarnation", actualVersion.Incarnation); AddParameter(command, "$revision", actualVersion.Revision);
            if (await command.ExecuteScalarAsync(token) is not long flag || flag != 1)
                throw new InvalidDataException("Calendar successor content did not match its one exact write.");
        }
        catch (Exception failure)
        { physical.RecordBodyFailure(failure); ProfileMutationDomain.RecordCurrentBodyFailure(failure); throw; }
    }

    private static void ReserveCalendarMutationSuccessorBudget(CalendarMutationFamilyValues family,
        CalendarSourceReadBudget budget, Encoding encoding, CancellationToken token)
    {
        // Reserve the exact ID and conservative token/revision wire maximum
        // before the first write. Successor hydration cannot reset this budget.
        foreach (var item in family.Children.Prepend(family.Root))
        {
            token.ThrowIfCancellationRequested();
            budget.Encoded(encoding.GetByteCount(item.Id) + 128L + 76L);
            budget.Characters(item.Id.Length + 32L);
        }
    }

    private static async Task<CalendarMutationContext> ReadCalendarMutationSuccessorAsync(SqliteConnection connection,
        SqliteTransaction transaction, CalendarMutationPlan plan, Encoding encoding, CancellationToken token)
    {
        var family = plan.ResultFamily!;
        var expectedRows = family.Children.Prepend(family.Root).ToDictionary(item => item.Id, StringComparer.Ordinal);
        var originalVersions = plan.Current is null ? new Dictionary<string, CalendarRowVersion>(StringComparer.Ordinal)
            : plan.Current.Guard.DirectChildren.Prepend(plan.Current.Guard.Root).ToDictionary(item => item.EventId, StringComparer.Ordinal);
        var versions = new Dictionary<string, CalendarRowVersion>(StringComparer.Ordinal);
        {
            var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(e.id)='text' AND length(CAST(e.id AS BLOB)) <= 262144 THEN CAST(e.id AS BLOB) END,
                typeof(e.id), COALESCE(length(CAST(e.id AS BLOB)),0),
                CASE WHEN typeof(v.incarnation)='text' AND length(CAST(v.incarnation AS BLOB)) <= 128 THEN CAST(v.incarnation AS BLOB) END,
                typeof(v.incarnation), COALESCE(length(CAST(v.incarnation AS BLOB)),0),
                CASE WHEN typeof(v.revision)='integer' THEN v.revision END, typeof(v.revision),
                e.source_account_id IS NULL,
                CASE WHEN e.id IS $root THEN e.recurrence_parent_id IS NULL ELSE e.recurrence_parent_id IS $root END
            FROM calendar_events AS e LEFT JOIN calendar_event_versions AS v ON v.event_id=e.id
            WHERE e.id IS $root OR e.recurrence_parent_id IS $root LIMIT 4097;
            """, transaction);
            await using var profilePhysical3 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$root", family.Root.Id);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                await using var profilePhysical4 = RetainProfileSqlResource(reader);
                try
                {
                    while (await reader.ReadAsync(token))
                    {
                        token.ThrowIfCancellationRequested();
                        if (versions.Count >= expectedRows.Count || reader.GetInt64(8) != 1 || reader.GetInt64(9) != 1 ||
                            reader.GetString(7) != "integer" || reader.IsDBNull(6))
                            throw new InvalidDataException("Calendar successor family is inconsistent.");
                        var id = Text(0, 65536);
                        var incarnation = Text(3, 32);
                        var revision = reader.GetInt64(6);
                        if (!expectedRows.ContainsKey(id) || incarnation.Length != 32 ||
                            incarnation.Any(c => c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) || revision < 0)
                            throw new InvalidDataException("Calendar successor version is invalid.");
                        var version = new CalendarRowVersion(id, incarnation, revision);
                        if (!versions.TryAdd(id, version)) throw new InvalidDataException("Calendar successor identity is duplicated.");
                        if (originalVersions.TryGetValue(id, out var original))
                        {
                            var changed = plan.Write?.Event.Id == id;
                            if (incarnation != original.Incarnation || revision != original.Revision + (changed ? 1 : 0))
                                throw new InvalidDataException("Calendar successor revision did not match its exact write.");
                        }
                        else if (plan.Write?.Event.Id != id || revision != 0)
                            throw new InvalidDataException("Calendar successor creation version is invalid.");

                        string Text(int offset, int maximum)
                        {
                            if (reader.GetString(offset + 1) != "text" || reader.IsDBNull(offset))
                                throw new InvalidDataException("Calendar successor text is invalid.");
                            var bytes = reader.GetFieldValue<byte[]>(offset);
                            try
                            {
                                if (bytes.LongLength != reader.GetInt64(offset + 2)) throw new InvalidDataException("Calendar successor text changed.");
                                var value = encoding.GetString(bytes);
                                if (value.Length > maximum) throw new InvalidDataException("Calendar successor text exceeds its admitted bound.");
                                return value;
                            }
                            catch (DecoderFallbackException error) { throw new InvalidDataException("Calendar successor text is malformed.", error); }
                            finally { CryptographicOperations.ZeroMemory(bytes); }
                        }
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (versions.Count != expectedRows.Count) throw new InvalidDataException("Calendar successor family is incomplete.");
        if (plan.Write is { } written)
            await RequireCalendarMutationProjectionReadbackAsync(connection, transaction, written, versions[written.Event.Id], token);
        var guard = new CalendarMutationGuard(versions[family.Root.Id],
            Array.AsReadOnly(family.Children.Select(row => versions[row.Id]).ToArray()));
        token.ThrowIfCancellationRequested();
        return new(family.SelectedId, family.Root, family.Children, guard);
    }

}
