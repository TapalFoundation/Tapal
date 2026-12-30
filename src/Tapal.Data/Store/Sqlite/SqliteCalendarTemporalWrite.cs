using Microsoft.Data.Sqlite;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static IReadOnlyList<T> SnapshotCalendarWriteList<T>(IReadOnlyList<T> values, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        var count = values.Count;
        if (count is < 0 or > 4096) throw new ArgumentException("Calendar write collection exceeds its item limit.");
        var snapshot = new T[count];
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            snapshot[index] = values[index];
        }
        return Array.AsReadOnly(snapshot);
    }

    private static async Task<string?> ResolveCalendarTemporalWriteAsync(SqliteConnection connection,
        SqliteTransaction transaction, CalendarEvent incoming, CalendarSourceZoneSession sourceZoneSession,
        CancellationToken cancellationToken)
    {
        var replacement = incoming.Temporal is null ? null : CalendarTemporalJsonCodec.Serialize(incoming.Temporal, cancellationToken);
        var command = CreateCommand(connection, $"""
            SELECT temporal_json IS NOT NULL,
                CASE WHEN typeof(temporal_json) = 'text'
                    AND length(CAST(temporal_json AS BLOB)) <= {CalendarTemporalJsonCodec.MaximumBytes}
                    THEN temporal_json ELSE NULL END,
                starts_at_utc IS $start AND ends_at_utc IS $end AND time_zone_id IS $zone
                    AND recurrence_rule IS $rule AND recurrence_parent_id IS $parent
                    AND recurrence_original_starts_at_utc IS $original AND recurrence_exception_kind IS $exception
                    AND external_uid IS $uid AND source_account_id IS $account
            FROM calendar_events WHERE id = $id;
            """, transaction);
        await using var profilePhysical1 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", incoming.Id);
            AddParameter(command, "$start", FormatInstant(incoming.StartsAt));
            AddParameter(command, "$end", FormatInstant(incoming.EndsAt));
            AddParameter(command, "$zone", incoming.TimeZoneId);
            AddParameter(command, "$rule", incoming.RecurrenceRule);
            AddParameter(command, "$parent", incoming.RecurrenceParentId);
            AddParameter(command, "$original", incoming.RecurrenceOriginalStartsAt is { } original ? FormatInstant(original) : null);
            AddParameter(command, "$exception", incoming.RecurrenceExceptionKind);
            AddParameter(command, "$uid", incoming.ExternalUid);
            AddParameter(command, "$account", incoming.SourceAccountId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical2 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken) || reader.GetInt64(0) == 0) return replacement;
                if (reader.IsDBNull(1)) throw new InvalidDataException("Stored calendar temporal metadata exceeds its limit or has an invalid type.");
                var existingJson = reader.GetString(1);
                var existing = CalendarTemporalJsonCodec.Deserialize(existingJson, cancellationToken);
                // Even a supplied replacement must not silently treat corrupt/future
                // stored metadata as unknown. A valid replacement changes the whole value.
                if (replacement is not null) return replacement;
                if (reader.GetInt64(2) != 1)
                    throw new InvalidOperationException("A calendar temporal edit requires explicit replacement metadata.");
                CalendarTemporalResolver.ValidateCompatibilityProjection(incoming with { Temporal = existing }, sourceZoneSession, cancellationToken);
                return existingJson;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
