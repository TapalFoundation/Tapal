using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static readonly UTF8Encoding CalendarSourceStrictUtf8 = new(false, true);
    // Column order is private to this acquisition mapper. Every value has type
    // and encoded-length side columns; a gated NULL never becomes a source NULL.
    private static readonly string[] CalendarSourceColumns =
    [
        "id", "external_uid", "summary", "starts_at_utc", "ends_at_utc", "location",
        "organizer_email", "attendee_json", "recurrence_rule", "reminder_minutes_before",
        "time_zone_id", "availability_status", "recurrence_parent_id", "recurrence_original_starts_at_utc",
        "recurrence_exception_kind", "reminder_offsets_json", "source_account_id", "temporal_json"
    ];

    public Task<CalendarSourceReadResult> ReadCalendarOccurrenceSourcesAsync(CalendarOccurrenceSourceScope scope,
        CalendarSourceReadLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(limits);
        var capturedScope = scope.ValidateAndSnapshot(cancellationToken);
        var capturedLimits = limits with { };
        capturedLimits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => ReadCalendarOccurrenceSourcesCoreAsync(capturedScope, capturedLimits, cancellationToken), cancellationToken);
    }

    private async Task<CalendarSourceReadResult> ReadCalendarOccurrenceSourcesCoreAsync(CalendarOccurrenceSourceScope scope,
        CalendarSourceReadLimits limits, CancellationToken cancellationToken)
    {
        var budget = new CalendarSourceReadBudget(limits);
        CalendarSourceReadResult result;
        // Acquisition owns no temporal resolution session. The complete-source
        // recurrence operation validates compatibility and resolves once, later.
        {
            var lease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var profilePhysical1 = RetainProfileSqlResource(lease);
            using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
            try
            {
                await InitializeCoreAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var profilePhysical2 = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        var rows = new List<CalendarEvent>();
                        var versions = new List<CalendarRowVersion>();
                        try
                        {
                            var sourceEncoding = await ReadCalendarSourceEncodingAsync(connection, transaction, cancellationToken);
                            var originalIdentity = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken);
                            if (originalIdentity is { } observedIdentity)
                            {
                                budget.Encoded(sourceEncoding.GetByteCount(observedIdentity.Epoch));
                                budget.Characters(observedIdentity.Epoch.Length);
                            }
                            var selected = scope.AccountScope == CalendarOccurrenceAccountScope.AllAccounts
                                ? "source_account_id IS NOT NULL"
                                : scope.AccountIds.Count == 0 ? "0 = 1"
                                : $"source_account_id IN ({string.Join(", ", Enumerable.Range(0, scope.AccountIds.Count).Select(index => $"$account{index}"))})";
                            var predicate = scope.IncludeLocal ? $"({selected} OR source_account_id IS NULL)" : selected;
                            {
                                var command = CreateCommand(connection,
                                    $"SELECT {BuildCalendarSourceProjection()} FROM calendar_events AS e LEFT JOIN calendar_event_versions AS v ON v.event_id = e.id WHERE {predicate} AND {VisibleLegacySampleCalendarPredicateSql("e")};", transaction);
                                await using var profilePhysical4 = RetainProfileSqlResource(command);
                                try
                                {
                                    AddCalendarSourceReadParameters(command, limits, sourceEncoding);
                                    for (var index = 0; index < scope.AccountIds.Count; index++)
                                        AddParameter(command, $"$account{index}", scope.AccountIds[index]);
                                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                                    await using var profilePhysical5 = RetainProfileSqlResource(reader);
                                    try
                                    {
                                        while (await reader.ReadAsync(cancellationToken))
                                        {
                                            cancellationToken.ThrowIfCancellationRequested();
                                            budget.ExamineRow();
                                            for (var index = 0; index < CalendarSourceColumns.Length; index++)
                                                budget.Encoded(reader.GetInt64(index * 3 + 2));
                                            var row = ReadCalendarOccurrenceSource(reader, scope, budget, sourceEncoding, cancellationToken);
                                            var version = ReadCalendarSourceRowVersion(reader, row.Id, budget, sourceEncoding, cancellationToken);
                                            rows.Add(row);
                                            versions.Add(version);
                                        }

                                    }
                                    catch (Exception profileBodyFailure)
                                    {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            cancellationToken.ThrowIfCancellationRequested();
                            result = new(CalendarSourceReadStatus.Complete,
                                new(scope, Array.AsReadOnly(rows.ToArray()))
                                {
                                    RowVersions = Array.AsReadOnly(versions.ToArray()),
                                    DatabaseEpoch = originalIdentity?.Epoch
                                }, budget.RowsExamined, null);
                        }
                        catch (CalendarSourceAdmissionFailure failure)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            // The read-only transaction can finish, but the staged prefix
                            // is never exposed as a complete source snapshot.
                            result = new(failure.Status, null, budget.RowsExamined, failure.Reason);
                        }
                        await transaction.CommitAsync(cancellationToken);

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
        // Lease/connection/transaction cleanup must succeed before ownership is
        // transferred. Storage, cancellation and cleanup errors are not reclassified.
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static async Task<Encoding> ReadCalendarSourceEncodingAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        // CAST(TEXT AS BLOB) uses the database encoding; this does not change it.
        var command = CreateCommand(connection, "PRAGMA encoding;", transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            var encoding = await command.ExecuteScalarAsync(cancellationToken);
            return encoding switch
            {
                "UTF-8" => CalendarSourceStrictUtf8,
                "UTF-16le" => new UnicodeEncoding(false, false, true),
                "UTF-16be" => new UnicodeEncoding(true, false, true),
                _ => throw InvalidSource()
            };

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string BuildCalendarSourceProjection()
    {
        var columns = new List<string>(CalendarSourceColumns.Length * 3 + 6);
        for (var index = 0; index < CalendarSourceColumns.Length; index++)
        {
            var name = "e." + CalendarSourceColumns[index];
            var expected = index == 9 ? "integer" : "text";
            var cap = index == 9 ? "32" : index == 17 ? "$metadataCap" : index is 7 or 15 ? "$jsonCap" : "$scalarCap";
            var value = index == 9 ? name : $"CAST({name} AS BLOB)";
            columns.Add($"CASE WHEN typeof({name}) = '{expected}' AND length(CAST({name} AS BLOB)) <= {cap} THEN {value} ELSE NULL END");
            columns.Add($"typeof({name})");
            columns.Add($"COALESCE(length(CAST({name} AS BLOB)), 0)");
        }
        // Row and version are observed in this same statement/read transaction.
        // Missing or malformed versions invalidate the complete snapshot; a
        // later lookup must never attach a fresh version to stale source rows.
        columns.Add("CASE WHEN typeof(v.incarnation) = 'text' AND length(CAST(v.incarnation AS BLOB)) <= 128 THEN CAST(v.incarnation AS BLOB) ELSE NULL END");
        columns.Add("typeof(v.incarnation)");
        columns.Add("COALESCE(length(CAST(v.incarnation AS BLOB)), 0)");
        columns.Add("CASE WHEN typeof(v.revision) = 'integer' THEN v.revision ELSE NULL END");
        columns.Add("typeof(v.revision)");
        columns.Add("COALESCE(length(CAST(v.revision AS BLOB)), 0)");
        return string.Join(", ", columns);
    }

    private static void AddCalendarSourceReadParameters(SqliteCommand command,
        CalendarSourceReadLimits limits, Encoding sourceEncoding)
    {
        AddParameter(command, "$scalarCap", Math.Min(Array.MaxLength, 4L * limits.MaximumFieldCharacters));
        AddParameter(command, "$jsonCap", Math.Min(Array.MaxLength, limits.MaximumEncodedBytes));
        // UTF-16 can need twice the UTF-8 JSON bytes; the codec checks its own cap.
        AddParameter(command, "$metadataCap", sourceEncoding is UnicodeEncoding
            ? 2L * CalendarTemporalJsonCodec.MaximumBytes : CalendarTemporalJsonCodec.MaximumBytes);
    }

    private static CalendarRowVersion ReadCalendarSourceRowVersion(SqliteDataReader reader, string eventId,
        CalendarSourceReadBudget budget, Encoding sourceEncoding, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var offset = CalendarSourceColumns.Length * 3;
        if (reader.GetString(offset + 1) != "text" || reader.IsDBNull(offset) ||
            reader.GetString(offset + 4) != "integer" || reader.IsDBNull(offset + 3))
            throw InvalidSource();
        budget.Encoded(reader.GetInt64(offset + 2));
        budget.Encoded(reader.GetInt64(offset + 5));
        var bytes = reader.GetFieldValue<byte[]>(offset);
        string incarnation;
        try
        {
            if (bytes.LongLength != reader.GetInt64(offset + 2)) throw InvalidSource();
            incarnation = sourceEncoding.GetString(bytes);
        }
        catch (DecoderFallbackException) { token.ThrowIfCancellationRequested(); throw InvalidSource(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (incarnation.Length != 32 || incarnation.Any(character =>
            !(character is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw InvalidSource();
        if (incarnation.Length > budget.Limits.MaximumFieldCharacters)
            throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
        budget.Characters(incarnation.Length);
        var revision = reader.GetInt64(offset + 3);
        if (revision < 0) throw InvalidSource();
        token.ThrowIfCancellationRequested();
        return new CalendarRowVersion(eventId, incarnation, revision);
    }

    private static CalendarEvent ReadCalendarOccurrenceSource(SqliteDataReader reader,
        CalendarOccurrenceSourceScope scope, CalendarSourceReadBudget budget, Encoding sourceEncoding, CancellationToken token)
    {
        var id = Text(0, required: true)!;
        Identity(id);
        var uid = Text(1);
        var summary = Text(2, required: true)!;
        var starts = Instant(Text(3, required: true)!);
        var ends = Instant(Text(4, required: true)!);
        if (ends < starts) throw InvalidSource();
        var location = Text(5);
        var organizer = Text(6);
        var attendees = ReadCalendarSourceAttendees(Text(7, required: true, json: true)!, budget, token);
        var recurrence = Text(8);
        int? primaryReminder = null;
        var reminderType = reader.GetString(9 * 3 + 1);
        if (reminderType != "null")
        {
            if (reminderType != "integer" || reader.IsDBNull(9 * 3)) throw InvalidSource();
            var value = reader.GetInt64(9 * 3);
            if (value is < 0 or > 10080) throw InvalidSource();
            primaryReminder = (int)value;
        }
        var timeZone = Text(10);
        var availability = Text(11);
        var parent = Text(12);
        var originalText = Text(13);
        var original = originalText is null ? (DateTimeOffset?)null : Instant(originalText);
        var exceptionKind = Text(14);
        var reminderJson = Text(15, json: true);
        IReadOnlyList<int> reminders = reminderJson is null
            ? primaryReminder is { } one ? Array.AsReadOnly(new[] { one }) : Array.Empty<int>()
            : ReadCalendarSourceReminders(reminderJson, primaryReminder, budget, token);
        var accountId = Text(16);
        if (accountId is not null) Identity(accountId);
        if (accountId is null ? !scope.IncludeLocal : scope.AccountScope == CalendarOccurrenceAccountScope.SelectedAccounts &&
            !scope.AccountIds.Contains(accountId, StringComparer.Ordinal)) throw InvalidSource();
        var temporalJson = Text(17, json: true);
        CalendarTemporalMetadata? temporal = null;
        if (temporalJson is not null)
        {
            try { temporal = CalendarTemporalJsonCodec.Deserialize(temporalJson, token); }
            catch (InvalidDataException)
            {
                token.ThrowIfCancellationRequested();
                throw new CalendarSourceAdmissionFailure(CalendarSourceReadStatus.InvalidSource,
                    CalendarSourceReadFailureReason.InvalidTemporalMetadata);
            }
            // The source JSON materialization was already charged. Count the
            // retained decoded strings as well, so escaped values and snapshots
            // cannot hide additional retained text from the aggregate policy.
            TemporalText(temporal.Start); TemporalText(temporal.End); TemporalText(temporal.RecurrenceId);
            foreach (var value in temporal.RecurrenceDates) { token.ThrowIfCancellationRequested(); TemporalText(value); }
            foreach (var value in temporal.ExclusionDates) { token.ThrowIfCancellationRequested(); TemporalText(value); }
            foreach (var definition in temporal.TimeZones)
            {
                token.ThrowIfCancellationRequested();
                budget.Characters(definition.SourceScope.Length);
                budget.Characters(definition.TimeZoneId.Length);
                budget.Characters(definition.ComponentText.Length);
            }
        }
        return new(id, uid, summary, starts, ends, location, organizer, attendees, recurrence,
            primaryReminder, timeZone, availability, parent, original, exceptionKind, reminders, accountId) { Temporal = temporal };

        string? Text(int index, bool required = false, bool json = false)
        {
            token.ThrowIfCancellationRequested();
            var type = reader.GetString(index * 3 + 1);
            if (type == "null")
            {
                if (required) throw InvalidSource();
                return null;
            }
            if (type != "text") throw InvalidSource();
            if (reader.IsDBNull(index * 3)) throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
            var bytes = reader.GetFieldValue<byte[]>(index * 3);
            string text;
            try
            {
                if (bytes.LongLength != reader.GetInt64(index * 3 + 2)) throw InvalidSource();
                text = sourceEncoding.GetString(bytes);
            }
            catch (DecoderFallbackException) { token.ThrowIfCancellationRequested(); throw InvalidSource(); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            if (!json && text.Length > budget.Limits.MaximumFieldCharacters)
                throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
            budget.Characters(text.Length);
            return text;
        }
        void TemporalText(CalendarTemporalValue? value)
        { if (value?.TimeZoneId is { } identifier) budget.Characters(identifier.Length); }
        void Identity(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw InvalidSource();
            foreach (var character in value)
            {
                token.ThrowIfCancellationRequested();
                if (char.IsControl(character)) throw InvalidSource();
            }
        }
        static DateTimeOffset Instant(string text) => text.Length <= 128 &&
            DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
                ? value : throw InvalidSource();
    }

    private static IReadOnlyList<string> ReadCalendarSourceAttendees(string json,
        CalendarSourceReadBudget budget, CancellationToken token)
    {
        var bytes = CalendarSourceJsonBytes(json);
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 2 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw InvalidSource();
            var items = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                token.ThrowIfCancellationRequested();
                if (items.Count >= budget.Limits.MaximumAttendeesPerRow) throw LimitSource(CalendarSourceReadFailureReason.CollectionLimit);
                if (reader.TokenType != JsonTokenType.String) throw InvalidSource();
                if (reader.ValueSpan.Length > 6L * budget.Limits.MaximumFieldCharacters)
                    throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
                string value;
                try { value = reader.GetString()!; }
                catch (InvalidOperationException) { token.ThrowIfCancellationRequested(); throw InvalidSource(); }
                if (value.Length > budget.Limits.MaximumFieldCharacters) throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
                budget.Characters(value.Length);
                items.Add(value);
            }
            if (reader.TokenType != JsonTokenType.EndArray || reader.Read()) throw InvalidSource();
            token.ThrowIfCancellationRequested();
            return Array.AsReadOnly(items.ToArray());
        }
        catch (JsonException) { token.ThrowIfCancellationRequested(); throw InvalidSource(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static IReadOnlyList<int> ReadCalendarSourceReminders(string json, int? primary,
        CalendarSourceReadBudget budget, CancellationToken token)
    {
        var bytes = CalendarSourceJsonBytes(json);
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 2 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw InvalidSource();
            var values = new List<int>();
            var distinct = new HashSet<int>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                token.ThrowIfCancellationRequested();
                if (values.Count >= budget.Limits.MaximumReminderOffsetsPerRow) throw LimitSource(CalendarSourceReadFailureReason.CollectionLimit);
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var value) || value is < 0 or > 10080 || !distinct.Add(value))
                    throw InvalidSource();
                values.Add(value);
            }
            if (reader.TokenType != JsonTokenType.EndArray || reader.Read() || (primary is { } first && !distinct.Contains(first))) throw InvalidSource();
            token.ThrowIfCancellationRequested();
            return Array.AsReadOnly(values.ToArray());
        }
        catch (JsonException) { token.ThrowIfCancellationRequested(); throw InvalidSource(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed class CalendarSourceReadBudget(CalendarSourceReadLimits limits)
    {
        internal CalendarSourceReadLimits Limits { get; } = limits;
        internal long RowsExamined { get; private set; }
        private long encoded, characters;
        internal void ExamineRow()
        {
            RowsExamined++;
            if (RowsExamined > Limits.MaximumRows) throw LimitSource(CalendarSourceReadFailureReason.RowLimit);
        }
        internal void Encoded(long amount)
        {
            if (amount < 0) throw InvalidSource();
            if (amount > Limits.MaximumEncodedBytes - encoded) throw LimitSource(CalendarSourceReadFailureReason.EncodedByteLimit);
            encoded += amount;
        }
        internal void Characters(long amount)
        {
            if (amount < 0 || amount > Limits.MaximumRetainedCharacters - characters)
                throw LimitSource(CalendarSourceReadFailureReason.RetainedCharacterLimit);
            characters += amount;
        }
    }

    private static byte[] CalendarSourceJsonBytes(string json)
    {
        // The strict source decoder has established valid UTF-16. Its UTF-8
        // re-encoding needs at most three bytes per code unit, including JSON
        // originally stored in a UTF-16 database. Bound before allocation.
        if (json.Length > Array.MaxLength / 3) throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
        return CalendarSourceStrictUtf8.GetBytes(json);
    }

    private sealed class CalendarSourceAdmissionFailure(CalendarSourceReadStatus status,
        CalendarSourceReadFailureReason reason) : Exception
    {
        internal CalendarSourceReadStatus Status { get; } = status;
        internal CalendarSourceReadFailureReason Reason { get; } = reason;
    }
    private static CalendarSourceAdmissionFailure InvalidSource() =>
        new(CalendarSourceReadStatus.InvalidSource, CalendarSourceReadFailureReason.InvalidStoredValue);
    private static CalendarSourceAdmissionFailure LimitSource(CalendarSourceReadFailureReason reason) =>
        new(CalendarSourceReadStatus.LimitExceeded, reason);
}
