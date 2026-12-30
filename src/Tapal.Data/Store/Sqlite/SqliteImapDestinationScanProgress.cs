namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<ImapDestinationScanProgressResult> ReadRetainedImapDestinationScanProgressAsync(
        ProviderAccountWriterLease owner, ImapDestinationScanIntent intent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(intent);
        ValidateImapSeparationRequest(intent.Request);
        RequireImapSeparationGeneration(intent.ScanToken);
        using var operation = owner.RetainOperation(AccountWriter, intent.Request.AccountId);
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
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    var retained = await ReadImapSeparationIntentAsync(connection, transaction,
                        intent.Request.AccountId, intent.Request.MessageId,
                        intent.Request.PendingOperationId, cancellationToken);
                    if (retained != intent)
                        return new(ImapDestinationScanProgressOutcome.NotEligible);

        var eligible = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM imap_destination_scan_intents intent
            JOIN accounts account ON account.id=intent.account_id
            JOIN messages message ON message.account_id=intent.account_id
                AND message.id=intent.message_id
            JOIN folders folder ON folder.account_id=intent.account_id
                AND folder.provider_path=intent.destination_folder_path
            WHERE intent.account_id IS $account AND intent.message_id IS $message
                AND intent.scan_token IS $token
                AND intent.writer_generation IS $generation
                AND intent.destination_folder_path IS $path
                AND account.provider_kind='ImapSmtp'
                AND intent.account_incarnation_id IS NOT NULL
                AND account.account_incarnation_id IS intent.account_incarnation_id
                AND typeof(account.is_enabled)='integer' AND account.is_enabled=1;
            """, cancellationToken, transaction,
                        ("$account", intent.Request.AccountId), ("$message", intent.Request.MessageId),
                        ("$token", intent.ScanToken), ("$generation", intent.Request.WriterGeneration),
                        ("$path", intent.Request.DestinationFolderProviderPath));
                    if (eligible != 1)
                        return new(ImapDestinationScanProgressOutcome.NotEligible);

                    var start = await ReadImapDestinationScanStartAsync(connection, transaction,
                        intent.Request.AccountId, intent.Request.MessageId, cancellationToken);
                    if (start is null)
                        return new(ImapDestinationScanProgressOutcome.Unstarted);
                    if (start.Request.IntentScanToken != intent.ScanToken ||
                        start.Request.AdmittedWriterGeneration != intent.Request.WriterGeneration)
                        return new(ImapDestinationScanProgressOutcome.NotEligible);

        var cursor = await ScalarAsync<long>(connection, """
            SELECT COALESCE(MAX(through_uid),0) FROM imap_destination_scan_pages
            WHERE scan_generation IS $scan;
            """, cancellationToken, transaction, ("$scan", start.ScanGeneration));
                    if (cursor < 0 || cursor >= start.Request.HighWaterExclusive)
                        throw new InvalidDataException("The retained IMAP destination scan cursor exceeds its immutable high-water.");
                    return new(ImapDestinationScanProgressOutcome.Started, start,
                        checked((uint)cursor));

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
