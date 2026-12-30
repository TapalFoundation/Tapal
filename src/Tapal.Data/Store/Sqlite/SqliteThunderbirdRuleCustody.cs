using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task RecordThunderbirdRuleOwnershipAsync(
        string runFingerprint, string ruleId, string accountId, string creationToken,
        string contentFingerprint, LocalImportOwnedItemState state, DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            ValidateSourceRunFingerprint(runFingerprint);
            ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
            if (!ruleId.StartsWith("thunderbird-rule-", StringComparison.Ordinal))
                throw new ArgumentException("Invalid Thunderbird rule identifier.", nameof(ruleId));
            ValidateSourceIdentifier(accountId, nameof(accountId));
            if (!Guid.TryParseExact(creationToken, "N", out var parsed) || parsed == Guid.Empty ||
                !string.Equals(creationToken, parsed.ToString("N"), StringComparison.Ordinal))
                throw new ArgumentException("Invalid Thunderbird rule creation token.", nameof(creationToken));
            if (contentFingerprint.Length != 64 ||
                contentFingerprint.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new ArgumentException("Invalid Thunderbird rule fingerprint.", nameof(contentFingerprint));
            if (state is not (LocalImportOwnedItemState.Planned or LocalImportOwnedItemState.Committed))
                throw new ArgumentOutOfRangeException(nameof(state));

            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var timestamp = FormatInstant(recordedAtUtc);
                if (state == LocalImportOwnedItemState.Planned)
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        if (await IsExactThunderbirdRuleReceiptAsync(connection, runFingerprint, ruleId,
                                accountId, creationToken, contentFingerprint, "Planned", cancellationToken, transaction))
                        {
                            transaction.Commit();
                            return;
                        }
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO local_import_owned_items (
                    run_fingerprint, item_kind, local_id, content_fingerprint,
                    state, recorded_at_utc, updated_at_utc, rule_creation_token, rule_account_id)
                VALUES ($run, 'Rule', $rule, $fingerprint, 'Planned', $at, $at, $token, $account);
                """, cancellationToken, transaction, parameters:
                            [
                                ("$run", runFingerprint), ("$rule", ruleId), ("$fingerprint", contentFingerprint),
                                ("$at", timestamp), ("$token", creationToken), ("$account", accountId)
                            ]);
                        if (!await IsExactThunderbirdRuleReceiptAsync(connection, runFingerprint, ruleId,
                                accountId, creationToken, contentFingerprint, "Planned", cancellationToken, transaction))
                            throw new InvalidOperationException("A Thunderbird rule receipt already has different creation evidence.");
                        transaction.Commit();
                        return;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }

        await ExecuteNonQueryAsync(connection, """
            UPDATE local_import_owned_items
            SET state = 'Committed', updated_at_utc = $at
            WHERE run_fingerprint = $run AND item_kind = 'Rule' AND local_id = $rule
              AND rule_account_id = $account AND rule_creation_token = $token
              AND content_fingerprint = $fingerprint AND state = 'Planned';
            """, cancellationToken, parameters:
                    [
                        ("$run", runFingerprint), ("$rule", ruleId), ("$account", accountId),
                        ("$token", creationToken), ("$fingerprint", contentFingerprint), ("$at", timestamp)
                    ]);
                if (!await IsExactThunderbirdRuleReceiptAsync(connection, runFingerprint, ruleId,
                        accountId, creationToken, contentFingerprint, "Committed", cancellationToken))
                    throw new InvalidOperationException("The Thunderbird rule creation receipt could not be committed exactly.");

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<bool> IsExactThunderbirdRuleReceiptAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection, string run, string rule, string account,
        string token, string fingerprint, string state, CancellationToken ct,
        Microsoft.Data.Sqlite.SqliteTransaction? transaction = null) =>
        await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM local_import_owned_items
            WHERE run_fingerprint = $run AND item_kind = 'Rule' AND local_id = $rule
              AND rule_account_id = $account AND rule_creation_token = $token
              AND content_fingerprint = $fingerprint AND state = $state;
            """, ct, transaction, parameters:
            [
                ("$run", run), ("$rule", rule), ("$account", account),
                ("$token", token), ("$fingerprint", fingerprint), ("$state", state)
            ]) == 1;
}
