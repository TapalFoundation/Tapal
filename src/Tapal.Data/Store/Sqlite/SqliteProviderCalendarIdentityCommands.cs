using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<ProviderCalendarEventIdentity?> GetProviderCalendarEventIdentityAsync(
        string eventId, string accountId, CancellationToken cancellationToken)
    {
        ValidateProviderCalendarIdentityPart(eventId, cancellationToken);
        ValidateProviderCalendarIdentityPart(accountId, cancellationToken);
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
        var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(external_uid) = 'text'
                AND length(CAST(external_uid AS BLOB)) <= 262144 THEN external_uid ELSE NULL END
            FROM calendar_events WHERE id = $id COLLATE BINARY AND source_account_id = $account COLLATE BINARY;
            """);
                await using var profilePhysical3 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", eventId);
                    AddParameter(command, "$account", accountId);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical4 = RetainProfileSqlResource(reader);
                    try
                    {
                        if (!await reader.ReadAsync(cancellationToken)) return null;
                        if (reader.IsDBNull(0)) throw new InvalidDataException("The stored provider calendar identity is missing or oversized.");
                        var providerId = reader.GetString(0);
                        try { ValidateProviderCalendarIdentityPart(providerId, cancellationToken); }
                        catch (ArgumentException error) { throw new InvalidDataException("The stored provider calendar identity is invalid.", error); }
                        return new(eventId, accountId, providerId);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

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

    public async Task<bool> DeleteProviderCalendarEventIfMatchingAsync(
        ProviderCalendarEventIdentity expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ValidateProviderCalendarIdentityPart(expected.EventId, cancellationToken);
        ValidateProviderCalendarIdentityPart(expected.AccountId, cancellationToken);
        ValidateProviderCalendarIdentityPart(expected.ProviderEventId, cancellationToken);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical5 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical5.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical6 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical7 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    {
            var guard = CreateCommand(connection, """
            SELECT EXISTS(SELECT 1 FROM calendar_events
                WHERE id = $id COLLATE BINARY AND source_account_id = $account COLLATE BINARY
                    AND external_uid = $provider COLLATE BINARY)
                AND NOT EXISTS(SELECT 1 FROM calendar_events
                    WHERE recurrence_parent_id = $id COLLATE BINARY
                        AND source_account_id IS NOT $account COLLATE BINARY);
            """, transaction);
                        await using var profilePhysical8 = RetainProfileSqlResource(guard);
                        try
                        {
                            AddParameter(guard, "$id", expected.EventId);
                            AddParameter(guard, "$account", expected.AccountId);
                            AddParameter(guard, "$provider", expected.ProviderEventId);
                            var matches = await guard.ExecuteScalarAsync(cancellationToken);
                            if (matches is not long value || value != 1) return false;
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    // A same-account recurrence child can still carry a reserved legacy
                    // identity after the exact root mapping and foreign-child checks pass.
                    await RequireWritableLegacySampleCalendarFamilyAsync(
                        connection, transaction, expected.EventId, cancellationToken);
                    {
            var remove = CreateCommand(connection, """
            DELETE FROM calendar_events
            WHERE source_account_id = $account COLLATE BINARY
                AND (id = $id COLLATE BINARY OR recurrence_parent_id = $id COLLATE BINARY);
            """, transaction);
                        await using var profilePhysical9 = RetainProfileSqlResource(remove);
                        try
                        {
                            AddParameter(remove, "$id", expected.EventId);
                            AddParameter(remove, "$account", expected.AccountId);
                            await remove.ExecuteNonQueryAsync(cancellationToken);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    await transaction.CommitAsync(cancellationToken);
                    // A failed/uncertain commit propagates; it does not authorize another
                    // remote delete or removal of a subsequently rebound local identity.
                    return true;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void ValidateProviderCalendarIdentityPart(string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 65536) throw new ArgumentException("Provider calendar identity exceeds its field limit.", nameof(value));
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (char.IsControl(value[index]) || char.IsLowSurrogate(value[index]) ||
                (char.IsHighSurrogate(value[index]) && (++index == value.Length || !char.IsLowSurrogate(value[index]))))
                throw new ArgumentException("Provider calendar identity contains unsupported characters.", nameof(value));
        }
    }
}
