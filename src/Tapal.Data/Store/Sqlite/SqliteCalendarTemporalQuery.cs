using System.Globalization;
using Microsoft.Data.Sqlite;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int CalendarQueryMaximumRows = 100_000;
    private const int CalendarQueryMaximumWindow = 10_000;
    private const long CalendarQueryMaximumMetadataBytes = 128L * 1024 * 1024;
    private const long CalendarQueryMaximumKeyCharacters = 8L * 1024 * 1024;
    private const long CalendarQueryMaximumReturnedBytes = 128L * 1024 * 1024;
    private sealed record CalendarPageKey(DateTimeOffset StartsAt, string Id);
    private static readonly IComparer<CalendarPageKey> CalendarKeyComparer = Comparer<CalendarPageKey>.Create((left, right) =>
    {
        var order = left.StartsAt.CompareTo(right.StartsAt);
        return order == 0 ? StringComparer.Ordinal.Compare(left.Id, right.Id) : order;
    });

    public Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(CalendarEventQuery query, PageRequest page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        if (page.Offset < 0 || page.Limit is <= 0 or > 4096 || (long)page.Offset + page.Limit > CalendarQueryMaximumWindow)
            throw new ArgumentOutOfRangeException(nameof(page), "Calendar query page exceeds its bounded chronological window.");
        if (query.Query?.Length > 65536 || query.ContextTimeZoneId?.Length > CalendarTemporalLimits.MaximumTimeZoneIdCharacters)
            throw new ArgumentException("Calendar query text exceeds its field limit.", nameof(query));
        if (query.StartsAfter is { } after && query.EndsBefore is { } before && after >= before)
            throw new ArgumentException("Calendar query range must have a positive duration.", nameof(query));
        cancellationToken.ThrowIfCancellationRequested();
        var captured = query with { };
        var capturedPage = page with { };
        // Streaming decode/resolution and native SQLite work cannot monopolize a
        // caller UI synchronization context while scanning a bounded calendar.
        return Task.Run(() => ListCalendarEventsCoreAsync(captured, capturedPage, cancellationToken), cancellationToken);
    }

    private async Task<PageResult<CalendarEvent>> ListCalendarEventsCoreAsync(CalendarEventQuery query, PageRequest page,
        CancellationToken cancellationToken)
    {
        var context = query.ContextTimeZoneId is null ? null : TimeZoneInfo.FindSystemTimeZoneById(query.ContextTimeZoneId);
        var sourceZoneSession = new CalendarSourceZoneSession();
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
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
                    var (whereClause, parameters) = BuildCalendarWhere(query);
                    var keys = new SortedSet<CalendarPageKey>(CalendarKeyComparer);
                    long retainedKeyCharacters = 0;
                    long metadataBytes = 0;
                    long total = 0;
                    var examined = 0;
                    var window = page.Offset + page.Limit;
                    {
            var command = CreateCommand(connection, $"""
            SELECT
                CASE WHEN typeof(id) = 'text' AND length(CAST(id AS BLOB)) <= 262144 THEN id ELSE NULL END,
                CASE WHEN typeof(starts_at_utc) = 'text' AND length(CAST(starts_at_utc AS BLOB)) <= 128 THEN starts_at_utc ELSE NULL END,
                CASE WHEN typeof(ends_at_utc) = 'text' AND length(CAST(ends_at_utc AS BLOB)) <= 128 THEN ends_at_utc ELSE NULL END,
                temporal_json IS NOT NULL,
                CASE WHEN typeof(temporal_json) = 'text' AND length(CAST(temporal_json AS BLOB)) <= {CalendarTemporalJsonCodec.MaximumBytes}
                    THEN temporal_json ELSE NULL END,
                COALESCE(length(CAST(temporal_json AS BLOB)), 0),
                CASE WHEN typeof(recurrence_original_starts_at_utc) = 'text'
                    AND length(CAST(recurrence_original_starts_at_utc AS BLOB)) <= 128
                    THEN recurrence_original_starts_at_utc ELSE NULL END,
                recurrence_original_starts_at_utc IS NOT NULL,
                CASE WHEN typeof(recurrence_rule) = 'text' AND length(CAST(recurrence_rule AS BLOB)) <= 262144
                    THEN recurrence_rule ELSE NULL END,
                recurrence_rule IS NOT NULL,
                recurrence_parent_id IS NULL,
                CASE WHEN typeof(time_zone_id) = 'text' AND length(CAST(time_zone_id AS BLOB)) <= 4096
                    THEN time_zone_id ELSE NULL END,
                time_zone_id IS NOT NULL
            FROM calendar_events {whereClause};
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(command);
                        try
                        {
                            foreach (var parameter in parameters) AddParameter(command, parameter.Name, parameter.Value);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                while (await reader.ReadAsync(cancellationToken))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    if (++examined > CalendarQueryMaximumRows) throw CalendarQueryLimit("candidate row");
                                    if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2))
                                        throw new InvalidDataException("A stored calendar identity or compatibility instant is invalid or oversized.");
                                    var id = reader.GetString(0);
                                    if (string.IsNullOrWhiteSpace(id) || id.Length > 65536) throw new InvalidDataException("A stored calendar identity exceeds its limit.");
                                    var startsAt = ParseCalendarQueryInstant(reader.GetString(1));
                                    var endsAt = ParseCalendarQueryInstant(reader.GetString(2));
                                    DateTimeOffset? original = null;
                                    if (reader.GetInt64(7) != 0)
                                    {
                                        if (reader.IsDBNull(6)) throw new InvalidDataException("A stored calendar recurrence instant is invalid or oversized.");
                                        original = ParseCalendarQueryInstant(reader.GetString(6));
                                    }
                                    if (reader.GetInt64(9) != 0 && reader.IsDBNull(8))
                                        throw new InvalidDataException("A stored calendar recurrence rule is invalid or oversized.");
                                    var recurrenceRule = reader.IsDBNull(8) ? null : reader.GetString(8);
                                    if (reader.GetInt64(12) != 0 && reader.IsDBNull(11))
                                        throw new InvalidDataException("A stored calendar time zone is invalid or oversized.");
                                    var timeZoneId = reader.IsDBNull(11) ? null : reader.GetString(11);
                                    var hasRecurrenceSet = false;
                                    if (reader.GetInt64(3) != 0)
                                    {
                                        if (reader.IsDBNull(4)) throw new InvalidDataException("Stored calendar temporal metadata is invalid or oversized.");
                                        var size = reader.GetInt64(5);
                                        if (size < 0 || size > CalendarQueryMaximumMetadataBytes - metadataBytes) throw CalendarQueryLimit("temporal byte");
                                        metadataBytes += size;
                                        var metadata = CalendarTemporalJsonCodec.Deserialize(reader.GetString(4), cancellationToken);
                                        hasRecurrenceSet = metadata.RecurrenceDates.Count != 0 || metadata.ExclusionDates.Count != 0;
                                        var projection = new CalendarEvent(id, null, string.Empty, startsAt, endsAt, null, null, [],
                                            TimeZoneId: timeZoneId, RecurrenceOriginalStartsAt: original) { Temporal = metadata };
                                        CalendarTemporalResolver.ValidateCompatibilityProjection(projection, sourceZoneSession, cancellationToken);
                                        if (context is null && (metadata.Start.Kind is CalendarTemporalKind.Date or CalendarTemporalKind.Floating ||
                                            metadata.End?.Kind is CalendarTemporalKind.Date or CalendarTemporalKind.Floating ||
                                            metadata.RecurrenceId?.Kind is CalendarTemporalKind.Date or CalendarTemporalKind.Floating))
                                            throw new InvalidOperationException("Calendar date-only or floating values require an explicit query context time zone.");
                                        var resolved = CalendarTemporalResolver.Resolve(metadata, context ?? TimeZoneInfo.Utc, sourceZoneSession, cancellationToken);
                                        if (!resolved.IsResolved) throw new InvalidDataException("Calendar temporal metadata cannot be resolved in the query context.");
                                        startsAt = resolved.StartsAt;
                                        endsAt = resolved.EndsAt;
                                        original = resolved.RecurrenceOriginalStartsAt;
                                    }
                                    var isSeriesMaster = original is null && reader.GetInt64(10) != 0 &&
                                        (!string.IsNullOrWhiteSpace(recurrenceRule) || hasRecurrenceSet);
                                    var includeContext = query.IncludeRecurrenceContext && (isSeriesMaster ||
                                        (original is { } occurrence && CalendarInstantInRange(occurrence, query)));
                                    var overlaps = endsAt == startsAt ? CalendarInstantInRange(startsAt, query)
                                        : (query.StartsAfter is null || endsAt > query.StartsAfter.Value) &&
                                          (query.EndsBefore is null || startsAt < query.EndsBefore.Value);
                                    if (!includeContext && !overlaps) continue;
                                    total++;
                                    var key = new CalendarPageKey(startsAt, id);
                                    if (keys.Count == window && CalendarKeyComparer.Compare(key, keys.Max!) >= 0) continue;
                                    if (!keys.Add(key)) throw new InvalidDataException("Calendar query encountered a duplicate row identity.");
                                    retainedKeyCharacters += id.Length;
                                    if (keys.Count > window)
                                    {
                                        var last = keys.Max!;
                                        keys.Remove(last);
                                        retainedKeyCharacters -= last.Id.Length;
                                    }
                                    if (retainedKeyCharacters > CalendarQueryMaximumKeyCharacters) throw CalendarQueryLimit("retained key");
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    var result = new List<CalendarEvent>(page.Limit);
                    long returnedBytes = 0;
                    foreach (var key in keys.Skip(page.Offset))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var command = CreateCommand(connection, CalendarTemporalReadSql, transaction);
                        await using var profilePhysical6 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$id", key.Id);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical7 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken)) throw new InvalidDataException("A calendar row disappeared from its read snapshot.");
                                var size = reader.GetInt64(19);
                                if (size < 0 || size > CalendarQueryMaximumReturnedBytes - returnedBytes) throw CalendarQueryLimit("returned byte");
                                returnedBytes += size;
                                result.Add(ReadCalendarEvent(reader, sourceZoneSession, cancellationToken));

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    await transaction.CommitAsync(cancellationToken);
                    // Return persisted canonical compatibility fields, not contextual cache
                    // mutations; consumers resolve Temporal for their own display context.
                    return new(Array.AsReadOnly(result.ToArray()), page.Offset, page.Limit, total, (long)page.Offset + result.Count < total);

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

    private static bool CalendarInstantInRange(DateTimeOffset value, CalendarEventQuery query) =>
        (query.StartsAfter is null || value >= query.StartsAfter.Value) &&
        (query.EndsBefore is null || value < query.EndsBefore.Value);

    private static DateTimeOffset ParseCalendarQueryInstant(string value) =>
        DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant)
            ? instant : throw new InvalidDataException("A stored calendar compatibility instant is malformed.");

    private static InvalidDataException CalendarQueryLimit(string dimension) =>
        new($"Calendar query {dimension} limit exceeded; no partial page is returned. Narrow the query.");

    private static readonly string CalendarTemporalReadSql = $"""
        SELECT id, external_uid, summary, starts_at_utc, ends_at_utc,
            location, organizer_email, attendee_json, recurrence_rule,
            reminder_minutes_before, time_zone_id, availability_status,
            recurrence_parent_id, recurrence_original_starts_at_utc,
            recurrence_exception_kind, reminder_offsets_json, source_account_id,
            CASE WHEN typeof(temporal_json) = 'text' AND length(CAST(temporal_json AS BLOB)) <= {CalendarTemporalJsonCodec.MaximumBytes}
                THEN temporal_json ELSE NULL END,
            temporal_json IS NOT NULL,
            COALESCE(length(CAST(id AS BLOB)), 0) + COALESCE(length(CAST(external_uid AS BLOB)), 0) +
            COALESCE(length(CAST(summary AS BLOB)), 0) + COALESCE(length(CAST(starts_at_utc AS BLOB)), 0) +
            COALESCE(length(CAST(ends_at_utc AS BLOB)), 0) + COALESCE(length(CAST(location AS BLOB)), 0) +
            COALESCE(length(CAST(organizer_email AS BLOB)), 0) + COALESCE(length(CAST(attendee_json AS BLOB)), 0) +
            COALESCE(length(CAST(recurrence_rule AS BLOB)), 0) + COALESCE(length(CAST(time_zone_id AS BLOB)), 0) +
            COALESCE(length(CAST(availability_status AS BLOB)), 0) + COALESCE(length(CAST(recurrence_parent_id AS BLOB)), 0) +
            COALESCE(length(CAST(recurrence_original_starts_at_utc AS BLOB)), 0) + COALESCE(length(CAST(recurrence_exception_kind AS BLOB)), 0) +
            COALESCE(length(CAST(reminder_offsets_json AS BLOB)), 0) + COALESCE(length(CAST(source_account_id AS BLOB)), 0) +
            COALESCE(length(CAST(temporal_json AS BLOB)), 0)
        FROM calendar_events WHERE id = $id AND {VisibleLegacySampleCalendarPredicateSql("calendar_events")};
        """;
}
