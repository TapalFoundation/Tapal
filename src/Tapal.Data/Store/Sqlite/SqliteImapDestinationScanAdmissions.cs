using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<ImapDestinationScanStartResult> BeginUnselectedImapDestinationScanAsync(
        ProviderAccountWriterLease owner, ImapDestinationScanStartRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ValidateImapDestinationScanStartRequest(request);
        // The encrypted current configuration is outside this store. The
        // caller must first admit its exact generation under this same owner.
        using var operation = owner.RetainOperation(AccountWriter, request.AccountId);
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

                    {
            var eligible = CreateCommand(connection, """
            SELECT COUNT(*) FROM imap_destination_scan_intents intent
            JOIN accounts account ON account.id=intent.account_id
            JOIN messages message ON message.account_id=intent.account_id
                AND message.id=intent.message_id
            JOIN folders folder ON folder.account_id=intent.account_id
                AND folder.provider_path=intent.destination_folder_path
            WHERE intent.account_id IS $account AND intent.message_id IS $message
                AND intent.scan_token IS $intentToken
                AND intent.writer_generation IS $generation
                AND account.provider_kind='ImapSmtp'
                AND intent.account_incarnation_id IS NOT NULL
                AND account.account_incarnation_id IS intent.account_incarnation_id
                AND typeof(account.is_enabled)='integer' AND account.is_enabled=1;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(eligible);
                        try
                        {
                            AddParameter(eligible, "$account", request.AccountId);
                            AddParameter(eligible, "$message", request.MessageId);
                            AddParameter(eligible, "$intentToken", request.IntentScanToken);
                            AddParameter(eligible, "$generation", request.AdmittedWriterGeneration);
                            if (Convert.ToInt64(await eligible.ExecuteScalarAsync(cancellationToken),
                                    CultureInfo.InvariantCulture) != 1)
                                return new(ImapDestinationScanStartOutcome.NotEligible);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    var prior = await ReadImapDestinationScanStartAsync(connection, transaction,
                        request.AccountId, request.MessageId, cancellationToken);
                    if (prior is not null)
                        return prior.Request == request
                            ? new(ImapDestinationScanStartOutcome.Existing, prior)
                            : new(ImapDestinationScanStartOutcome.Conflict);

                    var started = new ImapDestinationScanStart(request, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
                    {
            var insert = CreateCommand(connection, """
            INSERT INTO imap_destination_scan_admissions(account_id,message_id,intent_scan_token,
                admitted_writer_generation,scan_generation,uid_validity,high_water_exclusive,
                scanned_through_uid,started_at_utc)
            VALUES($account,$message,$intentToken,$generation,$scanGeneration,$epoch,$highWater,0,$started);
            """, transaction);
                        await using var profilePhysical5 = RetainProfileSqlResource(insert);
                        try
                        {
                            AddParameter(insert, "$account", request.AccountId);
                            AddParameter(insert, "$message", request.MessageId);
                            AddParameter(insert, "$intentToken", request.IntentScanToken);
                            AddParameter(insert, "$generation", request.AdmittedWriterGeneration);
                            AddParameter(insert, "$scanGeneration", started.ScanGeneration);
                            AddParameter(insert, "$epoch", request.UidValidity);
                            AddParameter(insert, "$highWater", request.HighWaterExclusive);
                            AddParameter(insert, "$started", FormatInstant(started.StartedAtUtc));
                            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                                throw new InvalidDataException("The IMAP destination scan start was not issued exactly once.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    var observed = await ReadImapDestinationScanStartAsync(connection, transaction,
                        request.AccountId, request.MessageId, cancellationToken);
                    if (observed != started)
                        throw new InvalidDataException("The retained IMAP destination scan start differs from the issued case.");
                    await transaction.CommitAsync(cancellationToken);
                    return new(ImapDestinationScanStartOutcome.Issued, observed);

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

    private static async Task<ImapDestinationScanStart?> ReadImapDestinationScanStartAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, string messageId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT account_id,message_id,intent_scan_token,admitted_writer_generation,
                scan_generation,uid_validity,high_water_exclusive,scanned_through_uid,started_at_utc
            FROM imap_destination_scan_admissions WHERE account_id IS $account AND message_id IS $message;
            """, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$message", messageId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical7 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                if (reader.GetInt64(7) != 0)
                    throw new InvalidDataException("An unselected IMAP destination scan cannot have an acknowledged UID cursor.");
                var request = new ImapDestinationScanStartRequest(reader.GetString(0), reader.GetString(1),
                    reader.GetString(2), reader.GetString(3), checked((uint)reader.GetInt64(5)),
                    checked((uint)reader.GetInt64(6)));
                ValidateImapDestinationScanStartRequest(request);
                var scanGeneration = reader.GetString(4);
                RequireImapSeparationGeneration(scanGeneration);
                var timeText = reader.GetString(8);
                if (!DateTimeOffset.TryParseExact(timeText, "O", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var startedAt) || FormatInstant(startedAt) != timeText)
                    throw new InvalidDataException("The retained IMAP destination scan start has an invalid issue time.");
                return new ImapDestinationScanStart(request, scanGeneration, startedAt);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void ValidateImapDestinationScanStartRequest(ImapDestinationScanStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireImapSeparationText(request.AccountId);
        RequireImapSeparationText(request.MessageId);
        RequireImapSeparationGeneration(request.IntentScanToken);
        RequireImapSeparationGeneration(request.AdmittedWriterGeneration);
        if (request.UidValidity == 0 || request.HighWaterExclusive == 0)
            throw new ArgumentException("A positive IMAP mailbox epoch and exclusive high-water are required.", nameof(request));
    }
}
