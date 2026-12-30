using System.Globalization;
using Tapal.Core.Domain;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int CalendarImportCandidateLimit = 256;
    private const int CalendarImportFieldLimit = 65536;

    public Task<LocalCalendarImportResult> ImportOriginalSelectedCalendarEventAsync(
        LocalCalendarImportRequest request, SelectedOriginalMessageSource source,
        IReadOnlyList<AttachmentMetadata> attachments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(attachments);
        if (!IsValidSelectedOriginalMessageSource(source) || attachments.Count is < 1 or > 256)
            return Task.FromResult(new LocalCalendarImportResult(LocalCalendarImportDisposition.SourceHeld, null));
        var captured = attachments.ToArray();
        if (captured.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != captured.Length ||
            captured.Any(item => !IsValidMessageIncarnation(item.AttachmentRowIncarnationToken) ||
                !IsProviderFetchIdentity(item.Id) || !IsAttachmentSourceHash(item.ContentHash) ||
                item.StorageKey is not { Length: > 0 and <= 16384 } ||
                string.IsNullOrWhiteSpace(item.StorageKey) || item.SizeBytes is < 0 or > 16 * 1024 * 1024))
            return Task.FromResult(new LocalCalendarImportResult(LocalCalendarImportDisposition.SourceHeld, null));
        return CaptureLocalCalendarImportAsync(request, cancellationToken, source, captured);
    }

    public Task<LocalCalendarImportResult> ImportLocalCalendarEventAsync(
        LocalCalendarImportRequest request, CancellationToken cancellationToken) =>
        CaptureLocalCalendarImportAsync(request, cancellationToken);

    private Task<LocalCalendarImportResult> CaptureLocalCalendarImportAsync(
        LocalCalendarImportRequest request, CancellationToken cancellationToken,
        SelectedOriginalMessageSource? originalSource = null, AttachmentMetadata[]? originalAttachments = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Event);
        cancellationToken.ThrowIfCancellationRequested();
        var sourceZoneSession = new CalendarSourceZoneSession();
        var incoming = request.Event;
        if (incoming.SourceAccountId is not null)
            throw new ArgumentException("Direct calendar imports must be local, without a provider account.", nameof(request));
        var temporal = incoming.Temporal is null ? null
            : CalendarTemporalResolver.ValidateCompatibilityProjection(incoming, sourceZoneSession, cancellationToken);
        var canonicalId = temporal is null
            ? LocalCalendarImportIdentity.CreateId(incoming.ExternalUid!, incoming.RecurrenceOriginalStartsAt)
            : LocalCalendarImportIdentity.CreateId(incoming.ExternalUid!, temporal, cancellationToken);
        if (!string.Equals(incoming.Id, canonicalId, StringComparison.Ordinal))
            throw new ArgumentException("The calendar event does not have its canonical import identity.", nameof(request));
        var expectedParent = incoming.RecurrenceOriginalStartsAt is null ? null
            : temporal is null ? LocalCalendarImportIdentity.CreateId(incoming.ExternalUid!, null)
            : LocalCalendarImportIdentity.CreateId(incoming.ExternalUid!, temporal with { RecurrenceId = null }, cancellationToken);
        if (!string.Equals(incoming.RecurrenceParentId, expectedParent, StringComparison.Ordinal) ||
            (incoming.RecurrenceOriginalStartsAt is null && incoming.RecurrenceExceptionKind is not null))
            throw new ArgumentException("The calendar recurrence identity is inconsistent.", nameof(request));
        if (incoming.EndsAt < incoming.StartsAt)
            throw new ArgumentException("The calendar event ends before it starts.", nameof(request));

        ValidateCalendarImportText(incoming.Summary, allowNull: false);
        ValidateCalendarImportText(incoming.Location);
        ValidateCalendarImportText(incoming.OrganizerEmail);
        ValidateCalendarImportText(incoming.RecurrenceRule);
        ValidateCalendarImportText(incoming.TimeZoneId);
        ValidateCalendarImportText(incoming.AvailabilityStatus);
        ValidateCalendarImportText(incoming.RecurrenceExceptionKind);
        ArgumentNullException.ThrowIfNull(incoming.AttendeeEmails);
        var attendeeCount = incoming.AttendeeEmails.Count;
        if (attendeeCount is < 0 or > 256)
            throw new ArgumentException("The calendar import attendee limit was exceeded.", nameof(request));
        var attendees = new string[attendeeCount];
        for (var index = 0; index < attendees.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attendee = incoming.AttendeeEmails[index];
            ValidateCalendarImportText(attendee, allowNull: false);
            attendees[index] = attendee;
        }
        var borrowedOffsets = incoming.ReminderOffsetsMinutesBefore;
        var offsetCount = borrowedOffsets?.Count ?? 0;
        if (offsetCount is < 0 or > 64)
            throw new ArgumentException("The calendar import reminder limit was exceeded.", nameof(request));
        int[]? offsets = borrowedOffsets is null ? null : new int[offsetCount];
        for (var index = 0; index < offsetCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            offsets![index] = borrowedOffsets![index];
        }
        if (incoming.ReminderMinutesBefore is < 0 or > 10080 ||
            offsets?.Any(value => value is < 0 or > 10080) == true ||
            (offsets is not null && offsets.Distinct().Count() != offsets.Length))
            throw new ArgumentException("The calendar import contains unsupported or repeated reminder offsets.", nameof(request));
        if (offsets is not null && incoming.ReminderMinutesBefore is { } primary && !offsets.Contains(primary))
            throw new ArgumentException("The calendar primary reminder is absent from its explicit reminder list.", nameof(request));
        // Capture borrowed collections before the first await. The existing reader
        // projects an absent list from the primary reminder; serialize that same
        // effective projection without silently dropping or reordering input.
        offsets ??= incoming.ReminderMinutesBefore is { } fallback ? [fallback] : [];
        var snapshot = incoming with
        {
            AttendeeEmails = Array.AsReadOnly(attendees),
            ReminderOffsetsMinutesBefore = Array.AsReadOnly(offsets),
            Temporal = temporal
        };
        cancellationToken.ThrowIfCancellationRequested();
        return ImportLocalCalendarEventCoreAsync(snapshot, sourceZoneSession, cancellationToken, originalSource, originalAttachments);
    }

    private async Task<LocalCalendarImportResult> ImportLocalCalendarEventCoreAsync(
        CalendarEvent incoming, CalendarSourceZoneSession sourceZoneSession, CancellationToken cancellationToken,
        SelectedOriginalMessageSource? originalSource, AttachmentMetadata[]? originalAttachments)
    {
        var attendeesJson = DataJsonSerializer.SerializeStrings(incoming.AttendeeEmails);
        var offsetsJson = SerializeReminderOffsets(incoming);
        var temporalJson = incoming.Temporal is null ? null : CalendarTemporalJsonCodec.Serialize(incoming.Temporal, cancellationToken);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            if (originalSource is null) await InitializeCoreAsync(cancellationToken);
            else if (!initialized) return new(LocalCalendarImportDisposition.SourceHeld, null);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    if (originalSource is not null)
                    {
                        // The immediate write snapshot admits every original physical
                        // attachment, account and message before the first calendar effect.
                        if (originalAttachments is null ||
                            !await MatchesSelectedOriginalMessageSourceAsync(connection, transaction,
                                originalSource, cancellationToken))
                            return new(LocalCalendarImportDisposition.SourceHeld, null);
                        foreach (var attachment in originalAttachments)
                        {
                            var admitted = await ReadAdmittedAttachmentMetadataAsync(connection, transaction,
                                attachment.Id, cancellationToken, originalSource.MessageId,
                                originalSource.AccountId, new OriginalAttachmentReadClaim(attachment,
                                    originalSource.AccountIncarnationId, originalSource.MessageLocalIncarnationToken));
                            if (admitted is null) return new(LocalCalendarImportDisposition.SourceHeld, null);
                        }
                    }
                    var parameters = new (string Name, object? Value)[]
                    {
                        ("$id", incoming.Id), ("$externalUid", incoming.ExternalUid), ("$summary", incoming.Summary),
                        ("$startsAt", FormatInstant(incoming.StartsAt)), ("$endsAt", FormatInstant(incoming.EndsAt)),
                        ("$location", incoming.Location), ("$organizerEmail", incoming.OrganizerEmail),
                        ("$attendeeJson", attendeesJson), ("$recurrenceRule", incoming.RecurrenceRule),
                        ("$reminderMinutesBefore", incoming.ReminderMinutesBefore), ("$timeZoneId", incoming.TimeZoneId),
                        ("$availabilityStatus", incoming.AvailabilityStatus), ("$recurrenceParentId", incoming.RecurrenceParentId),
                        ("$recurrenceOriginalStartsAt", incoming.RecurrenceOriginalStartsAt is { } original ? FormatInstant(original) : null),
                        ("$recurrenceExceptionKind", incoming.RecurrenceExceptionKind), ("$reminderOffsetsJson", offsetsJson),
                        ("$sourceAccountId", incoming.SourceAccountId), ("$temporalJson", temporalJson)
                    };

                    string? duplicateId = null;
                    {
            var command = CreateCommand(connection, $"""
            SELECT CASE WHEN typeof(id) = 'text' AND length(CAST(id AS BLOB)) <= 262144 THEN id ELSE NULL END,
                external_uid IS $externalUid,
                recurrence_original_starts_at_utc IS NULL,
                CASE WHEN typeof(recurrence_original_starts_at_utc) = 'text'
                     AND length(CAST(recurrence_original_starts_at_utc AS BLOB)) <= 128
                     THEN recurrence_original_starts_at_utc ELSE NULL END,
                source_account_id IS NOT NULL,
                external_uid IS $externalUid AND summary IS $summary
                    AND starts_at_utc IS $startsAt AND ends_at_utc IS $endsAt
                    AND location IS $location AND organizer_email IS $organizerEmail
                    AND attendee_json IS $attendeeJson AND recurrence_rule IS $recurrenceRule
                    AND reminder_minutes_before IS $reminderMinutesBefore AND time_zone_id IS $timeZoneId
                    AND availability_status IS $availabilityStatus AND recurrence_parent_id IS $recurrenceParentId
                    AND recurrence_original_starts_at_utc IS $recurrenceOriginalStartsAt
                    AND recurrence_exception_kind IS $recurrenceExceptionKind AND reminder_offsets_json IS $reminderOffsetsJson
                    AND source_account_id IS $sourceAccountId,
                temporal_json IS NOT NULL,
                CASE WHEN typeof(temporal_json) = 'text' AND length(CAST(temporal_json AS BLOB)) <= {CalendarTemporalJsonCodec.MaximumBytes}
                    THEN temporal_json ELSE NULL END,
                COALESCE(length(CAST(temporal_json AS BLOB)), 0)
            FROM calendar_events
            WHERE id = $id OR id = $externalUid OR external_uid = $externalUid
            LIMIT 257;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(command);
                        try
                        {
                            foreach (var parameter in parameters) AddParameter(command, parameter.Name, parameter.Value);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                var examined = 0;
                                long temporalBytes = 0;
                                while (await reader.ReadAsync(cancellationToken))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    if (++examined > CalendarImportCandidateLimit)
                                        return CalendarImportConflict(LocalCalendarImportConflictReason.CandidateLimit);
                                    if (reader.IsDBNull(0) || reader.GetInt64(1) != 1)
                                        return CalendarImportConflict(LocalCalendarImportConflictReason.UnverifiableIdentity);
                                    var candidateId = reader.GetString(0);
                                    if (string.IsNullOrWhiteSpace(candidateId) || candidateId.Length > CalendarImportFieldLimit ||
                                        candidateId.Any(char.IsControl))
                                        return CalendarImportConflict(LocalCalendarImportConflictReason.UnverifiableIdentity);
                                    DateTimeOffset? candidateOriginalStartsAt = null;
                                    if (reader.GetInt64(2) != 1)
                                    {
                                        if (reader.IsDBNull(3) || !DateTimeOffset.TryParseExact(reader.GetString(3), "O",
                                                CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                                            return CalendarImportConflict(LocalCalendarImportConflictReason.UnverifiableIdentity);
                                        candidateOriginalStartsAt = parsed;
                                    }
                                    CalendarTemporalMetadata? existingTemporal = null;
                                    if (reader.GetInt64(6) != 0)
                                    {
                                        if (reader.IsDBNull(7)) throw new InvalidDataException("Stored calendar temporal metadata is invalid or oversized.");
                                        var size = reader.GetInt64(8);
                                        if (size < 0 || size > CalendarQueryMaximumMetadataBytes - temporalBytes)
                                            return CalendarImportConflict(LocalCalendarImportConflictReason.CandidateLimit);
                                        temporalBytes += size;
                                        existingTemporal = CalendarTemporalJsonCodec.Deserialize(reader.GetString(7), cancellationToken);
                                    }
                                    bool sameIdentity;
                                    if (existingTemporal is not null && incoming.Temporal is not null)
                                        sameIdentity = string.Equals(LocalCalendarImportIdentity.CreateId(incoming.ExternalUid!, existingTemporal, cancellationToken),
                                            incoming.Id, StringComparison.Ordinal);
                                    else if (existingTemporal is null && incoming.Temporal is null)
                                        sameIdentity = candidateOriginalStartsAt == incoming.RecurrenceOriginalStartsAt;
                                    else
                                    {
                                        // Cached instants cannot establish equality across known and
                                        // unknown civil semantics. Only master versus exception is
                                        // enough evidence to distinguish this mixed-knowledge pair.
                                        var candidateInstance = existingTemporal is null ? candidateOriginalStartsAt is not null : existingTemporal.RecurrenceId is not null;
                                        var incomingInstance = incoming.Temporal is null ? incoming.RecurrenceOriginalStartsAt is not null : incoming.Temporal.RecurrenceId is not null;
                                        if (candidateInstance == incomingInstance)
                                            return CalendarImportConflict(LocalCalendarImportConflictReason.UnverifiableIdentity);
                                        sameIdentity = false;
                                    }
                                    if (!sameIdentity)
                                    {
                                        if (string.Equals(candidateId, incoming.Id, StringComparison.Ordinal))
                                            return CalendarImportConflict(LocalCalendarImportConflictReason.UnverifiableIdentity);
                                        continue;
                                    }
                                    if (existingTemporal is not null && !string.Equals(
                                            CalendarTemporalJsonCodec.Serialize(existingTemporal, cancellationToken), temporalJson, StringComparison.Ordinal))
                                        return CalendarImportConflict(LocalCalendarImportConflictReason.ChangedContent);
                                    if (reader.GetInt64(4) == 1)
                                        return CalendarImportConflict(LocalCalendarImportConflictReason.ProviderOwnedIdentity);
                                    if (duplicateId is not null)
                                        return CalendarImportConflict(LocalCalendarImportConflictReason.AmbiguousIdentity);
                                    if (reader.GetInt64(5) != 1)
                                        return CalendarImportConflict(LocalCalendarImportConflictReason.ChangedContent);
                                    duplicateId = candidateId;
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    // A legacy master can be an exact duplicate under its old ID. Do not
                    // invent a canonical parent row or create an exception that the current
                    // local recurrence model cannot attach to that legacy master.
                    if (incoming.RecurrenceParentId is not null && !await HasCalendarImportMasterAsync(
                            connection, transaction, incoming, sourceZoneSession, cancellationToken))
                        return CalendarImportConflict(LocalCalendarImportConflictReason.MissingCanonicalMaster);

                    if (duplicateId is not null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                        return new(LocalCalendarImportDisposition.Duplicate, duplicateId);
                    }

                    // The immediate transaction holds the compare/insert lock; no prior
                    // read plus unconditional upsert race and no update branch are present.
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO calendar_events (
                id, external_uid, summary, starts_at_utc, ends_at_utc, location, organizer_email,
                attendee_json, recurrence_rule, reminder_minutes_before, time_zone_id, availability_status,
                recurrence_parent_id, recurrence_original_starts_at_utc, recurrence_exception_kind,
                reminder_offsets_json, source_account_id, temporal_json)
            VALUES ($id, $externalUid, $summary, $startsAt, $endsAt, $location, $organizerEmail,
                $attendeeJson, $recurrenceRule, $reminderMinutesBefore, $timeZoneId, $availabilityStatus,
                $recurrenceParentId, $recurrenceOriginalStartsAt, $recurrenceExceptionKind,
                $reminderOffsetsJson, $sourceAccountId, $temporalJson);
            """, cancellationToken, transaction, parameters);
                    await transaction.CommitAsync(cancellationToken);
                    // A commit exception is propagated; it never becomes Created, a skip,
                    // or permission to undo a possibly committed event.
                    return new(LocalCalendarImportDisposition.Created, incoming.Id);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> HasCalendarImportMasterAsync(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, CalendarEvent incoming,
        CalendarSourceZoneSession sourceZoneSession, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, CalendarTemporalReadSql, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", incoming.RecurrenceParentId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical7 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return false;
                var size = reader.GetInt64(19);
                if (size < 0 || size > CalendarQueryMaximumReturnedBytes)
                    throw new InvalidDataException("Calendar recurrence master exceeds its read limit.");
                var master = ReadCalendarEvent(reader, sourceZoneSession, cancellationToken);
                if (master.SourceAccountId is not null || master.RecurrenceParentId is not null ||
                    master.RecurrenceOriginalStartsAt is not null || master.RecurrenceExceptionKind is not null ||
                    !string.Equals(master.ExternalUid, incoming.ExternalUid, StringComparison.Ordinal)) return false;
                if (incoming.Temporal is null) return master.Temporal is null;
                return master.Temporal is not null && master.Temporal.RecurrenceId is null &&
                    incoming.Temporal.RecurrenceId is { } recurrenceId &&
                    (master.Temporal.Start.Kind == CalendarTemporalKind.Date) == (recurrenceId.Kind == CalendarTemporalKind.Date) &&
                    string.Equals(LocalCalendarImportIdentity.CreateId(master.ExternalUid!, master.Temporal, cancellationToken),
                        incoming.RecurrenceParentId, StringComparison.Ordinal);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static LocalCalendarImportResult CalendarImportConflict(LocalCalendarImportConflictReason reason) =>
        new(LocalCalendarImportDisposition.Conflict, null) { ConflictReason = reason };

    private static void ValidateCalendarImportText(string? value, bool allowNull = true)
    {
        if (value is null)
        {
            if (!allowNull) throw new ArgumentException("A required calendar import field is missing.");
            return;
        }
        if (value.Length > CalendarImportFieldLimit)
            throw new ArgumentException("A calendar import field exceeds its character limit.");
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '\0' || char.IsLowSurrogate(value[index]) ||
                (char.IsHighSurrogate(value[index]) && (++index == value.Length || !char.IsLowSurrogate(value[index]))))
                throw new ArgumentException("A calendar import field contains unsupported characters.");
        }
    }
}
