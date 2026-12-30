using Microsoft.Data.Sqlite;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IThunderbirdRuleRetentionEvidenceReader
{
    public async Task<ThunderbirdRuleRetentionEvidenceBatch> ObserveThunderbirdRuleRetentionEvidenceAsync(
        string accountId, string runFingerprint, IReadOnlyList<string> ruleIds,
        CancellationToken cancellationToken)
    {
        ValidateSourceIdentifier(accountId, nameof(accountId));
        ValidateSourceRunFingerprint(runFingerprint);
        ArgumentNullException.ThrowIfNull(ruleIds);
        if (ruleIds.Count > 128)
            throw new ArgumentOutOfRangeException(nameof(ruleIds), "Observe at most 128 rule receipts at once.");
        var ids = ruleIds.ToArray();
        if (ids.Any(id => id is null || string.IsNullOrWhiteSpace(id) || id.Length > 512 ||
                id.Any(char.IsControl)) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ArgumentException("Rule identities must be bounded and unique.", nameof(ruleIds));

        // A preview cannot be the call that performs SQLite startup recovery or
        // a schema migration. The app must have initialized its store first.
        if (!initialized)
            throw new InvalidOperationException("Initialize the local store before reading rule-retention evidence.");
        if (!File.Exists(options.DatabasePath))
            throw new InvalidOperationException("The existing local database is unavailable for retention preview.");
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            if (!initialized)
                throw new InvalidOperationException("The local store is not initialized for rule-retention evidence.");
            var connection = await OpenRetentionPreviewConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

        var sourceMatches = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM local_import_source_runs AS source
            JOIN accounts AS account ON account.id = source.target_account_id
            WHERE source.run_fingerprint IS $run AND source.kind = 2
              AND source.target_account_id IS $account
              AND account.provider_kind = 'ThunderbirdImport';
            """, cancellationToken, transaction,
                        ("$run", runFingerprint), ("$account", accountId)) == 1;

        var pointerValue = await ScalarAsync<long>(connection, """
            SELECT COALESCE((SELECT CASE
                WHEN run_fingerprint IS $run AND is_active = 1 THEN 1
                WHEN run_fingerprint IS $run AND is_active = 0 THEN 2
                WHEN run_fingerprint IS $run AND is_active = 2 THEN 3
                WHEN is_active = 1 THEN 4 ELSE 5 END
                FROM local_import_active_thunderbird_runs WHERE account_id IS $account), 0);
            """, cancellationToken, transaction,
                        ("$run", runFingerprint), ("$account", accountId));
                    if (pointerValue is < 0 or > 5)
                        throw new InvalidDataException("The Thunderbird source pointer is malformed.");

                    var receipts = new List<ThunderbirdRuleRetentionReceiptObservation>(ids.Length);
                    foreach (var id in ids)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
            var command = CreateCommand(connection, """
                SELECT
                    CASE WHEN typeof(state)='text' AND length(CAST(state AS BLOB))<=32
                        THEN state ELSE NULL END,
                    CASE WHEN typeof(content_fingerprint)='text'
                              AND length(CAST(content_fingerprint AS BLOB))<=64
                        THEN content_fingerprint ELSE NULL END,
                    CASE WHEN rule_creation_token IS NULL OR
                              (typeof(rule_creation_token)='text'
                               AND length(CAST(rule_creation_token AS BLOB))<=32)
                        THEN rule_creation_token ELSE NULL END,
                    CASE WHEN rule_account_id IS NULL OR
                              (typeof(rule_account_id)='text'
                               AND length(CAST(rule_account_id AS BLOB))<=512)
                        THEN rule_account_id ELSE NULL END,
                    CASE WHEN typeof(state)!='text' OR length(CAST(state AS BLOB))>32
                        OR typeof(content_fingerprint)!='text'
                        OR length(CAST(content_fingerprint AS BLOB))>64
                        OR (rule_creation_token IS NOT NULL AND
                            (typeof(rule_creation_token)!='text'
                             OR length(CAST(rule_creation_token AS BLOB))>32))
                        OR (rule_account_id IS NOT NULL AND
                            (typeof(rule_account_id)!='text'
                             OR length(CAST(rule_account_id AS BLOB))>512))
                        THEN 1 ELSE 0 END
                FROM local_import_owned_items
                WHERE run_fingerprint IS $run AND item_kind='Rule' AND local_id IS $rule;
                """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$run", runFingerprint);
                            AddParameter(command, "$rule", id);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken))
                                {
                                    receipts.Add(new(id, false, null, null, null, null, false));
                                    continue;
                                }
                                receipts.Add(new(id, true,
                                    reader.IsDBNull(0) ? null : reader.GetString(0),
                                    reader.IsDBNull(1) ? null : reader.GetString(1),
                                    reader.IsDBNull(2) ? null : reader.GetString(2),
                                    reader.IsDBNull(3) ? null : reader.GetString(3),
                                    reader.GetInt64(4) != 0));

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    await transaction.CommitAsync(cancellationToken);
                    return new(sourceMatches, (ThunderbirdRulePointerObservation)pointerValue,
                        Array.AsReadOnly(receipts.ToArray()));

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

    private async Task<SqliteConnection> OpenRetentionPreviewConnectionAsync(CancellationToken cancellationToken,
        LocalArchiveReadOwner? boundedAdmission = null)
    {
        // A genuine private owner supplies credit and physical custody before
        // runtime, provider or SQL factories. The default preview is unchanged.
        if (boundedAdmission is not null)
        {
            boundedAdmission.RequireCurrent(this);
            return await boundedAdmission.OpenPreviewConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        SqliteRuntime.Initialize();
        if (!File.Exists(options.DatabasePath))
            throw new InvalidOperationException("The existing local database is unavailable for retention preview.");

        SqliteConnection? connection = null;
        try
        {
            string? encryptionKey = null;
            if (options.EncryptAtRest)
            {
                if (secretStore is null)
                    throw new InvalidOperationException("Encrypted retention preview requires an ISecretStore.");
                // Never call ReadEncryptionKeyAsync here: it can create a new
                // mailbox key when the database/key observation is missing.
                encryptionKey = await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken);
                if (string.IsNullOrWhiteSpace(encryptionKey))
                    throw new InvalidOperationException("The existing mailbox key is unavailable for retention preview.");
            }

            connection = AcquireProfileSqlPhysicalResource(() => new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = options.DatabasePath,
                Pooling = false,
                Mode = SqliteOpenMode.ReadOnly
                }.ToString()));
            await connection.OpenAsync(cancellationToken);

            if (options.EncryptAtRest)
            {
                if (!await derivedKeyCache.TryKeyExistingAsync(connection, options.DatabasePath,
                        encryptionKey!, cancellationToken))
                {
                    await ExecuteNonQueryAsync(connection,
                        $"PRAGMA key = '{EscapePragmaString(encryptionKey!)}';",
                        cancellationToken);
                }
                await VerifyEncryptionAvailableAsync(connection, cancellationToken);
            }

            // Both the connection mode and SQLite's connection-local query guard
            // forbid content writes, including from future preview extensions.
            await ExecuteNonQueryAsync(connection, "PRAGMA query_only = ON;", cancellationToken);
            return connection;
        }
        catch (Exception exception)
        { ProfileMutationDomain.RecordCurrentBodyFailure(exception);
            derivedKeyCache.Clear();
            if (connection is not null) await RetireProfileSqlResourceAsync(connection);
            if (LocalStoreFailures.TryTranslate(exception, out var translated))
                throw translated;
            throw;
        }
    }
}
