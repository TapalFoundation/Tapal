using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task RecordAccountRemovalPhotoPointerPreimageAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        AccountRemovalSqlIntent intent, long contactCount,
        CancellationToken cancellationToken)
    {
        // Keep the original SQL text, including empty or non-canonical URI
        // spellings, so later recovery can review it. This is evidence only:
        // no cache path is admitted and no photo bytes may be deleted here.
        var pointerCount = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM contacts
            WHERE source_account_id IS $account AND photo_uri IS NOT NULL;
            """, cancellationToken, transaction, ("$account", intent.AccountId));
        var pointerBytes = await ScalarAsync<long>(connection, """
            SELECT COALESCE(SUM(length(CAST(photo_uri AS BLOB))),0) FROM contacts
            WHERE source_account_id IS $account AND photo_uri IS NOT NULL;
            """, cancellationToken, transaction, ("$account", intent.AccountId));
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO account_removal_photo_pointer_preimages(
                account_id,operation_id,local_generation,mode,account_incarnation_id,
                contact_count,pointer_count,pointer_bytes,recorded_at_utc)
            SELECT a.id,$operation,$generation,$mode,a.account_incarnation_id,
                $contacts,$pointers,$pointerBytes,$recordedAt
            FROM accounts a WHERE a.id IS $account;
            """, cancellationToken, transaction,
            ("$account", intent.AccountId), ("$operation", intent.OperationId.ToString("N")),
            ("$generation", intent.LocalGeneration), ("$mode", intent.Mode.ToString()),
            ("$contacts", contactCount), ("$pointers", pointerCount),
            ("$pointerBytes", pointerBytes),
            ("$recordedAt", FormatInstant(DateTimeOffset.UtcNow)));
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO account_removal_photo_pointer_entries(account_id,contact_id,raw_photo_uri)
            SELECT $account,id,photo_uri FROM contacts
            WHERE source_account_id IS $account AND photo_uri IS NOT NULL;
            """, cancellationToken, transaction, ("$account", intent.AccountId));
        var recorded = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM account_removal_photo_pointer_preimages p
                WHERE p.account_id IS $account AND p.operation_id IS $operation
                  AND p.local_generation IS $generation AND p.mode IS $mode
                  AND p.contact_count IS $contacts AND p.pointer_count IS $pointers
                  AND p.pointer_bytes IS $pointerBytes
                  AND p.pointer_count IS (SELECT COUNT(*)
                      FROM account_removal_photo_pointer_entries e
                      WHERE e.account_id IS p.account_id)
                  AND p.pointer_bytes IS (SELECT COALESCE(SUM(length(CAST(e.raw_photo_uri AS BLOB))),0)
                      FROM account_removal_photo_pointer_entries e
                      WHERE e.account_id IS p.account_id));
            """, cancellationToken, transaction,
            ("$account", intent.AccountId), ("$operation", intent.OperationId.ToString("N")),
            ("$generation", intent.LocalGeneration), ("$mode", intent.Mode.ToString()),
            ("$contacts", contactCount), ("$pointers", pointerCount),
            ("$pointerBytes", pointerBytes));
        if (recorded != 1)
            throw new InvalidOperationException(
                "The account-removal photo pointer preimage was not retained with its source rows.");
    }

    private static async Task RequireAccountRemovalPhotoPointerPreimageAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        AccountRemovalSqlIntent intent, CancellationToken cancellationToken)
    {
        var receipt = intent.PersonalInformationReceipt
            ?? throw new InvalidOperationException("The account's personal-information receipt is missing.");
        var retained = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM account_removal_photo_pointer_preimages p
                JOIN account_removal_intents i ON i.account_id IS p.account_id
                JOIN account_removal_pop_preimages pop ON pop.account_id IS p.account_id
                WHERE p.account_id IS $account AND p.operation_id IS $operation
                  AND p.local_generation IS $generation AND p.mode IS $mode
                  AND i.operation_id IS p.operation_id
                  AND i.local_generation IS p.local_generation AND i.mode IS p.mode
                  AND pop.operation_id IS p.operation_id
                  AND pop.local_generation IS p.local_generation AND pop.mode IS p.mode
                  AND pop.account_incarnation_id IS p.account_incarnation_id
                  AND p.contact_count IS $contacts
                  AND p.contact_count IS i.deleted_contact_count
                  AND p.pointer_count IS (SELECT COUNT(*)
                      FROM account_removal_photo_pointer_entries e
                      WHERE e.account_id IS p.account_id)
                  AND p.pointer_bytes IS (SELECT COALESCE(SUM(length(CAST(e.raw_photo_uri AS BLOB))),0)
                      FROM account_removal_photo_pointer_entries e
                      WHERE e.account_id IS p.account_id)
                  AND NOT EXISTS(SELECT 1 FROM account_removal_photo_pointer_entries e
                      WHERE e.account_id IS p.account_id
                        AND (typeof(e.raw_photo_uri)<>'text'
                          OR length(CAST(e.raw_photo_uri AS BLOB))>4096
                          OR instr(e.raw_photo_uri,char(0))<>0)));
            """, cancellationToken, transaction,
            ("$account", intent.AccountId), ("$operation", intent.OperationId.ToString("N")),
            ("$generation", intent.LocalGeneration), ("$mode", intent.Mode.ToString()),
            ("$contacts", receipt.DeletedContactCount));
        if (retained != 1)
            throw new InvalidOperationException(
                "The exact account-removal photo pointer preimage is missing or incomplete; recovery review is required.");
    }
}
