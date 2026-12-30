using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int CalendarMutationMaximumFamilyRows = LocalCalendarMutationCapture.MaximumFamilyRows;
    private static readonly CalendarOccurrenceSourceScope CalendarFamilyHydrationScope =
        new(CalendarOccurrenceAccountScope.AllAccounts, Array.Empty<string>(), IncludeLocal: true);

    public Task<CalendarMutationContextResult> ReadLocalCalendarMutationContextAsync(
        string selectedEventId, CalendarSourceReadLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCalendarFamilyIdentity(selectedEventId, cancellationToken))
            throw new ArgumentException("Select an exact valid calendar event identity.", nameof(selectedEventId));
        var capturedLimits = limits with { };
        capturedLimits.Validate();
        capturedLimits = capturedLimits with { MaximumRows = Math.Min(capturedLimits.MaximumRows, CalendarMutationMaximumFamilyRows) };
        return Task.Run(() => ReadLocalCalendarMutationContextCoreAsync(selectedEventId, capturedLimits,
            cancellationToken), cancellationToken);
    }

    private async Task<CalendarMutationContextResult> ReadLocalCalendarMutationContextCoreAsync(
        string selectedEventId, CalendarSourceReadLimits limits, CancellationToken cancellationToken)
    {
        CalendarMutationContextResult result;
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
                        result = await ReadLocalCalendarMutationContextInTransactionAsync(connection, transaction,
                            selectedEventId, new CalendarSourceReadBudget(limits), cancellationToken);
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
        // A staged context is not published until every owned resource closes.
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    // Borrows connection/transaction/budget. Future conditional writers can use
    // their own immediate transaction without recursive public-store acquisition.
    // Repeated reads in one operation must reuse the cumulative budget.
    private static async Task<CalendarMutationContextResult> ReadLocalCalendarMutationContextInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string selectedEventId,
        CalendarSourceReadBudget budget, CancellationToken cancellationToken)
    {
        try
        {
            var encoding = await ReadCalendarSourceEncodingAsync(connection, transaction, cancellationToken);
            var originalIdentity = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken);
            if (originalIdentity is { } observedIdentity)
            {
                budget.Encoded(encoding.GetByteCount(observedIdentity.Epoch));
                budget.Characters(observedIdentity.Epoch.Length);
            }
            var selected = await ReadCalendarFamilyLocatorAsync(connection, transaction, selectedEventId,
                budget, encoding, cancellationToken);
            if (selected is null) return Result(CalendarMutationContextStatus.Missing, CalendarMutationContextFailure.SelectedMissing);
            if (selected.AccountId is not null) return Result(CalendarMutationContextStatus.NotLocal, CalendarMutationContextFailure.ProviderOwned);
            var rootId = selected.ParentId ?? selected.Id;
            if (selected.ParentId is not null)
            {
                if (rootId == selected.Id) return Result(CalendarMutationContextStatus.InvalidSource, CalendarMutationContextFailure.NestedParent);
                var parent = await ReadCalendarFamilyLocatorAsync(connection, transaction, rootId, budget, encoding, cancellationToken);
                if (parent is null) return Result(CalendarMutationContextStatus.InvalidSource, CalendarMutationContextFailure.MissingParent);
                if (parent.ParentId is not null) return Result(CalendarMutationContextStatus.InvalidSource, CalendarMutationContextFailure.NestedParent);
                if (parent.AccountId is not null) return Result(CalendarMutationContextStatus.NotLocal, CalendarMutationContextFailure.ProviderOwned);
            }

            CalendarFamilyVersionedRow? root = null;
            var children = new List<CalendarFamilyVersionedRow>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            {
                var command = CreateCommand(connection, $"""
                SELECT {BuildCalendarSourceProjection()}
                FROM calendar_events AS e
                LEFT JOIN calendar_event_versions AS v ON v.event_id = e.id
                WHERE e.id IS $root OR e.recurrence_parent_id IS $root
                LIMIT $rowCap;
                """, transaction);
                await using var profilePhysical4 = RetainProfileSqlResource(command);
                try
                {
                    AddCalendarSourceReadParameters(command, budget.Limits, encoding);
                    AddParameter(command, "$root", rootId);
                    AddParameter(command, "$rowCap", Math.Min(budget.Limits.MaximumRows, CalendarMutationMaximumFamilyRows) + 1);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical5 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            budget.ExamineRow();
                            if (ids.Count >= CalendarMutationMaximumFamilyRows)
                                throw LimitSource(CalendarSourceReadFailureReason.RowLimit);
                            for (var index = 0; index < CalendarSourceColumns.Length; index++)
                                budget.Encoded(reader.GetInt64(index * 3 + 2));
                            var row = ReadCalendarOccurrenceSource(reader, CalendarFamilyHydrationScope, budget, encoding, cancellationToken);
                            if (row.Id.Length > 65536) throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
                            CalendarRowVersion version;
                            try { version = ReadCalendarSourceRowVersion(reader, row.Id, budget, encoding, cancellationToken); }
                            catch (CalendarSourceAdmissionFailure failure) when (failure.Status == CalendarSourceReadStatus.InvalidSource)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                return Result(CalendarMutationContextStatus.InvalidSource, CalendarMutationContextFailure.InvalidRowVersion);
                            }
                            if (!ids.Add(row.Id)) throw InvalidSource();
                            if (row.SourceAccountId is not null)
                                return Result(CalendarMutationContextStatus.NotLocal, CalendarMutationContextFailure.ProviderOwned);
                            if (row.Id == rootId)
                            {
                                if (root is not null || row.RecurrenceParentId is not null || row.RecurrenceOriginalStartsAt is not null ||
                                    row.RecurrenceExceptionKind is not null || row.Temporal?.RecurrenceId is not null)
                                    throw InvalidSource();
                                root = new(row, version);
                            }
                            else
                            {
                                if (row.RecurrenceParentId != rootId) throw InvalidSource();
                                children.Add(new(row, version));
                            }
                        }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                catch (Exception profileBodyFailure)
                {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            if (root is null || !ids.Contains(selectedEventId)) throw InvalidSource();
            {
                var nested = CreateCommand(connection, """
                SELECT EXISTS(
                    SELECT 1 FROM calendar_events AS child
                    JOIN calendar_events AS descendant ON descendant.recurrence_parent_id = child.id
                    WHERE child.recurrence_parent_id IS $root);
                """, transaction);
                await using var profilePhysical6 = RetainProfileSqlResource(nested);
                try
                {
                    AddParameter(nested, "$root", rootId);
                    if (await nested.ExecuteScalarAsync(cancellationToken) is not long nestedCount || nestedCount is not (0 or 1))
                        throw InvalidSource();
                    if (nestedCount != 0) return Result(CalendarMutationContextStatus.InvalidSource, CalendarMutationContextFailure.NestedParent);
                }
                catch (Exception profileBodyFailure)
                {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Only admitted bounded identities are sorted. Row/version pairs never
            // separate during ordering; no unbounded pre-admission SQL sort occurs.
            children.Sort((left, right) => string.CompareOrdinal(left.Event.Id, right.Event.Id));
            var events = new CalendarEvent[children.Count];
            var versions = new CalendarRowVersion[children.Count];
            for (var index = 0; index < children.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                events[index] = children[index].Event;
                versions[index] = children[index].Version;
            }
            var context = new CalendarMutationContext(selectedEventId, root.Event, Array.AsReadOnly(events),
                new CalendarMutationGuard(root.Version, Array.AsReadOnly(versions)))
            {
                DatabaseEpoch = originalIdentity?.Epoch
            };
            return new(CalendarMutationContextStatus.Complete, context, budget.RowsExamined, null);
        }
        catch (CalendarSourceAdmissionFailure failure)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reason = failure.Reason switch
            {
                CalendarSourceReadFailureReason.RowLimit => CalendarMutationContextFailure.RowLimit,
                CalendarSourceReadFailureReason.EncodedByteLimit => CalendarMutationContextFailure.EncodedByteLimit,
                CalendarSourceReadFailureReason.RetainedCharacterLimit => CalendarMutationContextFailure.RetainedCharacterLimit,
                CalendarSourceReadFailureReason.FieldLimit => CalendarMutationContextFailure.FieldLimit,
                CalendarSourceReadFailureReason.CollectionLimit => CalendarMutationContextFailure.CollectionLimit,
                CalendarSourceReadFailureReason.InvalidTemporalMetadata => CalendarMutationContextFailure.InvalidTemporalMetadata,
                _ => CalendarMutationContextFailure.InvalidStoredValue
            };
            return Result(failure.Status == CalendarSourceReadStatus.LimitExceeded
                ? CalendarMutationContextStatus.LimitExceeded : CalendarMutationContextStatus.InvalidSource, reason);
        }

        CalendarMutationContextResult Result(CalendarMutationContextStatus status, CalendarMutationContextFailure reason) =>
            new(status, null, budget.RowsExamined, reason);
    }

    private static async Task<CalendarFamilyLocator?> ReadCalendarFamilyLocatorAsync(SqliteConnection connection,
        SqliteTransaction transaction, string eventId, CalendarSourceReadBudget budget, Encoding encoding,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(id) = 'text' AND length(CAST(id AS BLOB)) <= $cap THEN CAST(id AS BLOB) ELSE NULL END,
                typeof(id), COALESCE(length(CAST(id AS BLOB)), 0),
                CASE WHEN typeof(recurrence_parent_id) = 'text' AND length(CAST(recurrence_parent_id AS BLOB)) <= $cap THEN CAST(recurrence_parent_id AS BLOB) ELSE NULL END,
                typeof(recurrence_parent_id), COALESCE(length(CAST(recurrence_parent_id AS BLOB)), 0),
                CASE WHEN typeof(source_account_id) = 'text' AND length(CAST(source_account_id AS BLOB)) <= $cap THEN CAST(source_account_id AS BLOB) ELSE NULL END,
                typeof(source_account_id), COALESCE(length(CAST(source_account_id AS BLOB)), 0)
            FROM calendar_events WHERE id IS $id;
            """, transaction);
        await using var profilePhysical7 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$cap", 4L * Math.Min(65536, budget.Limits.MaximumFieldCharacters));
            AddParameter(command, "$id", eventId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical8 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                for (var index = 0; index < 3; index++) budget.Encoded(reader.GetInt64(index * 3 + 2));
                var id = Text(0, required: true)!;
                var parentId = Text(1, required: false);
                var accountId = Text(2, required: false);
                if (id != eventId || await reader.ReadAsync(cancellationToken)) throw InvalidSource();
                return new(id, parentId, accountId);

                string? Text(int column, bool required)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var offset = column * 3;
                    var type = reader.GetString(offset + 1);
                    if (type == "null")
                    {
                        if (required) throw InvalidSource();
                        return null;
                    }
                    if (type != "text") throw InvalidSource();
                    if (reader.IsDBNull(offset)) throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
                    var bytes = reader.GetFieldValue<byte[]>(offset);
                    string value;
                    try
                    {
                        if (bytes.LongLength != reader.GetInt64(offset + 2)) throw InvalidSource();
                        value = encoding.GetString(bytes);
                    }
                    catch (DecoderFallbackException) { cancellationToken.ThrowIfCancellationRequested(); throw InvalidSource(); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                    if (value.Length > budget.Limits.MaximumFieldCharacters || value.Length > 65536)
                        throw LimitSource(CalendarSourceReadFailureReason.FieldLimit);
                    budget.Characters(value.Length);
                    if (!IsCalendarFamilyIdentity(value, cancellationToken)) throw InvalidSource();
                    return value;
                }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static bool IsCalendarFamilyIdentity(string? value, CancellationToken cancellationToken) =>
        LocalCalendarMutationCapture.IsValidIdentity(value, cancellationToken);

    private sealed record CalendarFamilyLocator(string Id, string? ParentId, string? AccountId);
    private sealed record CalendarFamilyVersionedRow(CalendarEvent Event, CalendarRowVersion Version);
}
