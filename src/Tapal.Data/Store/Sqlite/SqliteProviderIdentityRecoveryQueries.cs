using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<IReadOnlyList<ProviderIdentityRecoveryCase>> ListProviderIdentityRecoveryCasesAsync(
        string? accountId, int limit, CancellationToken cancellationToken)
    {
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
                // Do not use queue-list helpers here: they can recover/quarantine expired leases.
                // A cancelled/missing queue row must not hide the durable pending identity.
        var command = CreateCommand(connection, """
            WITH cases AS (
                SELECT location.account_id, location.message_id, COALESCE(message.subject, '') AS subject,
                       location.folder_provider_path, location.provider_message_id, location.uid_validity,
                       location.pending_operation_id, location.pending_destination_path
                FROM provider_message_locations AS location
                JOIN accounts AS account ON account.id = location.account_id AND account.provider_kind = 'ImapSmtp'
                LEFT JOIN messages AS message ON message.id = location.message_id AND message.account_id = location.account_id
                WHERE ($accountId IS NULL OR location.account_id = $accountId)
                  AND (location.pending_operation_id IS NOT NULL OR
                       (message.id IS NOT NULL AND (location.uid_validity IS NULL OR location.uid_validity = 0)))
                UNION ALL
                SELECT message.account_id, message.id, message.subject,
                       folder.provider_path, message.provider_message_id, NULL, NULL, NULL
                FROM messages AS message
                JOIN accounts AS account ON account.id = message.account_id AND account.provider_kind = 'ImapSmtp'
                LEFT JOIN folders AS folder ON folder.id = message.folder_id AND folder.account_id = message.account_id
                WHERE ($accountId IS NULL OR message.account_id = $accountId)
                  AND NULLIF(TRIM(message.provider_message_id), '') IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM provider_message_locations AS location
                                  WHERE location.account_id = message.account_id AND location.message_id = message.id)
            )
            SELECT cases.account_id, account.display_name, cases.message_id, cases.subject,
                   cases.folder_provider_path, cases.provider_message_id, cases.uid_validity,
                   cases.pending_operation_id, cases.pending_destination_path, pending.status,
                   (SELECT COUNT(*) FROM operation_queue AS operation
                    WHERE operation.account_id = cases.account_id AND operation.message_id = cases.message_id
                      AND operation.status IN ('pending', 'paused', 'processing', 'review_required', 'conflict')),
                   EXISTS (SELECT 1 FROM operation_queue AS operation
                           WHERE operation.account_id = cases.account_id AND operation.message_id = cases.message_id
                             AND operation.status = 'processing')
            FROM cases
            JOIN accounts AS account ON account.id = cases.account_id
            LEFT JOIN operation_queue AS pending ON pending.id = cases.pending_operation_id
                AND pending.account_id = cases.account_id
                AND (pending.message_id = cases.message_id OR pending.message_id IS NULL)
            ORDER BY (cases.pending_operation_id IS NOT NULL) DESC, cases.account_id, cases.message_id
            LIMIT $limit;
            """);
                await using var profilePhysical3 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$accountId", accountId);
                    AddParameter(command, "$limit", Math.Clamp(limit, 1, 100));
                    var cases = new List<ProviderIdentityRecoveryCase>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical4 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            var folder = reader.IsDBNull(4) ? null : reader.GetString(4);
                            var uid = reader.IsDBNull(5) ? null : reader.GetString(5);
                            RemoteMessageLocation? source = string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(uid)
                                ? null
                                : new(folder, uid, reader.IsDBNull(6) ? null : checked((uint)reader.GetInt64(6)));
                            cases.Add(new ProviderIdentityRecoveryCase(
                                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), source,
                                reader.IsDBNull(7) ? null : reader.GetString(7),
                                reader.IsDBNull(8) ? null : reader.GetString(8),
                                reader.IsDBNull(9) ? null : reader.GetString(9),
                                reader.GetInt32(10), reader.GetBoolean(11)));
                        }
                        return cases;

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
}
