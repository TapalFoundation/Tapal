using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // These rows are an operation-bound receipt for the account-disable trigger.
    // A historical intent without both rows cannot be reconstructed from the
    // current anchor: its earlier lifecycle transition is already unknowable.
    private static async Task RecordAccountRemovalPopPreimageAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string operationId, string generation, AccountRemovalSqlMode mode,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO account_removal_pop_preimages(
                account_id, operation_id, local_generation, mode, provider_kind,
                primary_address, account_incarnation_id, before_enabled,
                before_anchor_version, before_anchor_live, before_anchor_head, recorded_at_utc)
            SELECT a.id, i.operation_id, i.local_generation, i.mode, a.provider_kind,
                a.primary_address, a.account_incarnation_id, a.is_enabled,
                anchor.lifecycle_version, anchor.is_live, anchor.latest_scope_token, $now
            FROM account_removal_intents i
            JOIN accounts a ON a.id IS i.account_id
            JOIN account_removal_generations g ON g.account_id IS a.id
            JOIN pop3_account_scope_anchors anchor ON anchor.account_id IS a.id
            WHERE i.account_id IS $account AND i.operation_id IS $operation
                AND i.local_generation IS $generation AND g.generation IS $generation
                AND i.mode IS $mode AND i.stage='Begun' AND i.is_sealed=0;
            """, cancellationToken, transaction,
            ("$account", accountId), ("$operation", operationId),
            ("$generation", generation), ("$mode", mode.ToString()),
            ("$now", FormatInstant(DateTimeOffset.UtcNow)));
        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
            throw new InvalidOperationException("The account-removal POP lifecycle preimage could not be retained.");
    }

    private static async Task RecordAccountRemovalPopOutcomeAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string operationId, string generation, CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO account_removal_pop_outcomes(
                account_id, operation_id, local_generation, after_enabled,
                after_anchor_version, after_anchor_live, after_anchor_head, observed_at_utc)
            SELECT a.id, p.operation_id, p.local_generation, a.is_enabled,
                anchor.lifecycle_version, anchor.is_live, anchor.latest_scope_token, $now
            FROM account_removal_pop_preimages p
            JOIN accounts a ON a.id IS p.account_id
            JOIN pop3_account_scope_anchors anchor ON anchor.account_id IS a.id
            WHERE p.account_id IS $account AND p.operation_id IS $operation
                AND p.local_generation IS $generation;
            """, cancellationToken, transaction,
            ("$account", accountId), ("$operation", operationId),
            ("$generation", generation), ("$now", FormatInstant(DateTimeOffset.UtcNow)));
        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
            throw new InvalidOperationException("The account-removal POP lifecycle outcome could not be retained.");
    }

    private static async Task RequireAccountRemovalPopLifecycleOutcomeAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string operationId, string generation, AccountRemovalSqlMode mode,
        bool terminalDeleted, CancellationToken cancellationToken)
    {
        var matches = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM account_removal_intents i
                JOIN account_removal_pop_preimages p ON p.account_id IS i.account_id
                JOIN account_removal_pop_outcomes o ON o.account_id IS p.account_id
                JOIN pop3_account_scope_anchors anchor ON anchor.account_id IS i.account_id
                LEFT JOIN accounts a ON a.id IS i.account_id
                LEFT JOIN account_removal_generations g ON g.account_id IS i.account_id
                WHERE i.account_id IS $account AND i.operation_id IS $operation
                    AND i.local_generation IS $generation AND i.mode IS $mode
                    AND p.operation_id IS i.operation_id
                    AND p.local_generation IS i.local_generation AND p.mode IS i.mode
                    AND o.operation_id IS i.operation_id
                    AND o.local_generation IS i.local_generation
                    AND p.before_anchor_live=1 AND o.after_anchor_live=1
                    AND p.before_enabled IN (0,1) AND o.after_enabled=0
                    AND o.after_anchor_version = p.before_anchor_version + p.before_enabled
                    AND o.after_anchor_head IS p.before_anchor_head
                    AND NOT EXISTS(SELECT 1 FROM pop3_maildrop_scopes active
                        WHERE active.account_id IS i.account_id AND active.state='Active')
                    AND (($deleted=0 AND a.id IS NOT NULL AND g.generation IS $generation
                            AND anchor.is_live=1
                            AND anchor.lifecycle_version IS o.after_anchor_version
                            AND anchor.latest_scope_token IS o.after_anchor_head
                            AND a.is_enabled=0
                            AND a.provider_kind IS p.provider_kind
                            AND a.primary_address IS p.primary_address
                            AND a.account_incarnation_id IS p.account_incarnation_id)
                        OR ($deleted=1 AND i.mode='DeleteLocalData'
                            AND i.stage='LocalDeleted' AND a.id IS NULL
                            AND g.account_id IS NULL AND anchor.is_live=0
                            AND o.after_anchor_version < 9223372036854775807
                            AND anchor.lifecycle_version=o.after_anchor_version+1
                            AND anchor.latest_scope_token IS o.after_anchor_head)));
            """, cancellationToken, transaction,
            ("$account", accountId), ("$operation", operationId),
            ("$generation", generation), ("$mode", mode.ToString()),
            ("$deleted", terminalDeleted ? 1 : 0));
        if (matches != 1)
            throw new InvalidOperationException(
                "The account-removal POP lifecycle receipt is missing or no longer matches its operation and anchor.");
    }

    private static async Task RequireReviewedRemovalPreimageIdentityAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        AccountRemovalSqlIntentStart request, string operationId,
        CancellationToken cancellationToken)
    {
        var reviewed = request.ReviewedIdentity
            ?? throw new InvalidOperationException("The reviewed account identity is required.");
        var matches = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM account_removal_pop_preimages p
                WHERE p.account_id IS $account AND p.operation_id IS $operation
                    AND p.local_generation IS $generation AND p.mode IS $mode
                    AND p.primary_address = $address COLLATE NOCASE
                    AND p.account_incarnation_id IS $incarnation
                    AND p.provider_kind IS $provider);
            """, cancellationToken, transaction,
            ("$account", request.AccountId), ("$operation", operationId),
            ("$generation", request.ExpectedLocalGeneration), ("$mode", request.Mode.ToString()),
            ("$address", reviewed.PrimaryAddress),
            ("$incarnation", reviewed.AccountIncarnationId),
            ("$provider", reviewed.ProviderKind.ToString()));
        if (matches != 1)
            throw new InvalidOperationException("The reviewed account identity differs from its terminal POP preimage.");
    }
}
