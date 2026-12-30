using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IImapMoveSeparationStore
{
    public async Task<IReadOnlyList<ImapDestinationScanIntent>> ListRetainedImapDestinationScanIntentsAsync(
        ProviderAccountWriterLease owner, string accountId, string? afterMessageId, int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        RequireImapSeparationText(accountId);
        if (afterMessageId is not null) RequireImapSeparationText(afterMessageId);
        if (limit is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(limit), "Read at most 128 retained IMAP scan cases at once.");
        using var operation = owner.RetainOperation(AccountWriter, accountId);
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
            SELECT account_id,message_id,pending_operation_id,source_folder_path,source_uid,source_uid_validity,
                destination_folder_path,writer_generation,scan_token,issued_at_utc,account_incarnation_id
            FROM imap_destination_scan_intents
            WHERE account_id IS $account AND ($after IS NULL OR message_id > $after COLLATE BINARY)
            ORDER BY message_id COLLATE BINARY LIMIT $limit;
            """);
                await using var profilePhysical3 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$account", accountId);
                    AddParameter(command, "$after", afterMessageId);
                    AddParameter(command, "$limit", limit);
                    var cases = new List<ImapDestinationScanIntent>(limit);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical4 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            var intent = ReadImapSeparationIntentRow(reader);
                            if (intent.Request.AccountId != accountId)
                                throw new InvalidDataException("A retained IMAP destination intent belongs to another account.");
                            cases.Add(intent);
                        }
                        return Array.AsReadOnly(cases.ToArray());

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

    public async Task<bool> HasRetainedImapDestinationScanIntentAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ValidateDeletionIdentity(accountId, nameof(accountId));
        cancellationToken.ThrowIfCancellationRequested();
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
        return await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM imap_destination_scan_intents
                WHERE account_id IS $account);
            """, cancellationToken, null, ("$account", accountId)) != 0;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<ImapMoveSeparationResult> SeparatePendingImapMoveAsync(
        ProviderAccountWriterLease owner, ImapMoveSeparationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ValidateImapSeparationRequest(request);
        // Historical/backup-restored accounts do not have a paired lifetime
        // identity. They remain held rather than issuing new scan authority
        // from an account ID and rotating writer generation alone.
        if (request.AccountIncarnationId is null)
            return new(ImapMoveSeparationOutcome.NotEligible);
        // This excludes cooperating Sync/Search/Replay for the account through
        // commit settlement. The caller must separately check its held/current
        // configuration generation while holding the same owner.
        using var operation = owner.RetainOperation(AccountWriter, request.AccountId);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical7 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical7.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical8 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical9 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    // A retained queue row and exactly one actual message owner must agree
                    // before an existing intent can be reused or any provider route changes.
        if (await ImapSeparationScalarAsync(connection, transaction, """
                SELECT COUNT(*) FROM operation_queue AS pending
                JOIN messages AS actual ON actual.id COLLATE BINARY = pending.message_id
                    AND actual.account_id COLLATE BINARY = pending.account_id
                WHERE pending.id COLLATE BINARY = $pending
                    AND pending.account_id COLLATE BINARY = $account
                    AND pending.message_id COLLATE BINARY = $message
                    AND pending.account_id COLLATE BINARY <> $reservedAccount;
                """, request, cancellationToken) != 1)
                        return new(ImapMoveSeparationOutcome.NotEligible);

                    var prior = await ReadImapSeparationIntentAsync(connection, transaction, request.AccountId,
                        request.MessageId, request.PendingOperationId, cancellationToken);
                    if (prior is not null)
                        return prior.Request == request
                            ? new(ImapMoveSeparationOutcome.Existing, prior)
                            : new(ImapMoveSeparationOutcome.Conflict);

                    // Exact live case, stopped original action, one destination folder and
                    // source alias are all required. A queue lease or processing row cannot
                    // be retired merely because its clock expired.
        if (await ImapSeparationScalarAsync(connection, transaction, $"""
                SELECT COUNT(*) FROM provider_message_locations location
                JOIN messages message ON message.id=location.message_id AND message.account_id=location.account_id
                JOIN accounts account ON account.id=location.account_id
                JOIN operation_queue claim ON claim.id=location.pending_operation_id
                    AND claim.account_id=location.account_id AND claim.message_id=location.message_id
                WHERE location.account_id IS $account AND location.message_id IS $message
                    AND location.folder_provider_path IS $sourceFolder
                    AND location.provider_message_id IS $sourceUid AND location.uid_validity IS $epoch
                    AND location.pending_operation_id IS $pending AND location.pending_destination_path IS $destination
                    AND account.provider_kind='ImapSmtp' AND typeof(account.is_enabled)='integer' AND account.is_enabled=1
                    AND account.account_incarnation_id IS $incarnation
                    AND claim.creation_incarnation_id IS $incarnation
                    AND claim.creation_imap_writer_generation IS $generation
                    AND ({ClaimedQueueCreationWitnessSql})
                    AND claim.status IN ('review_required','conflict','cancelled')
                    AND claim.lease_owner IS NULL AND claim.lease_expires_at_utc IS NULL
                    AND (claim.kind IN ('Move','Restore','Archive') OR (claim.kind='Delete'
                        AND CASE WHEN json_valid(claim.payload) THEN COALESCE(json_extract(claim.payload,'$.Permanent'),1)=0 ELSE 0 END));
                """, request, cancellationToken) != 1 ||
            await ImapSeparationScalarAsync(connection, transaction, """
                SELECT COUNT(*) FROM folders WHERE account_id IS $account AND provider_path IS $destination;
                """, request, cancellationToken) != 1 ||
            await ImapSeparationScalarAsync(connection, transaction, """
                SELECT COUNT(*) FROM provider_message_aliases WHERE account_id IS $account AND message_id IS $message
                    AND folder_provider_path IS $sourceFolder AND provider_message_id IS $sourceUid
                    AND uid_validity IS COALESCE($epoch,0);
                """, request, cancellationToken) != 1 ||
            await ImapSeparationScalarAsync(connection, transaction, """
                SELECT COUNT(*) FROM provider_message_aliases WHERE account_id IS $account AND message_id IS $message
                    AND folder_provider_path IS $destination;
                """, request, cancellationToken) != 0 ||
            await ImapSeparationScalarAsync(connection, transaction, """
                SELECT COUNT(*) FROM provider_message_locations
                WHERE pending_operation_id IS $pending;
                """, request, cancellationToken) != 1 ||
            await ImapSeparationScalarAsync(connection, transaction, """
                SELECT COUNT(*) FROM operation_queue WHERE message_id IS $message
                    AND (account_id IS NOT $account OR status IN ('processing','send_undo_hold')
                        OR lease_owner IS NOT NULL OR lease_expires_at_utc IS NOT NULL
                        OR status NOT IN ('pending','paused','review_required','conflict','cancelled','completed'));
                """, request, cancellationToken) != 0)
                        return new(ImapMoveSeparationOutcome.NotEligible);

                    // Keep the exact source alias and pending operation ID as a sticky
                    // anti-rebind witness: ResolveProviderSnapshotAsync declines that old
                    // source, while NULL destination removes only the destination-wide hold.
        if (await ImapSeparationExecuteAsync(connection, transaction, """
                UPDATE provider_message_locations SET pending_destination_path=NULL
                WHERE account_id IS $account AND message_id IS $message
                    AND folder_provider_path IS $sourceFolder AND provider_message_id IS $sourceUid
                    AND uid_validity IS $epoch AND pending_operation_id IS $pending
                    AND pending_destination_path IS $destination;
                """, request, cancellationToken) != 1)
                        throw new InvalidDataException("The exact pending IMAP identity changed before separation.");

        await ImapSeparationExecuteAsync(connection, transaction, """
            UPDATE operation_queue SET status='conflict',
                last_error='The uncertain IMAP move was separated locally; the server outcome is not known.',
                available_at_utc=NULL, lease_owner=NULL, lease_expires_at_utc=NULL
            WHERE account_id IS $account AND message_id IS $message
                AND status IN ('pending','paused','review_required','conflict');
            """, request, cancellationToken);

                    var intent = new ImapDestinationScanIntent(request, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
                    {
            var insert = CreateCommand(connection, """
            INSERT INTO imap_destination_scan_intents(account_id,message_id,pending_operation_id,
                source_folder_path,source_uid,source_uid_validity,destination_folder_path,
                writer_generation,scan_token,issued_at_utc,account_incarnation_id)
            VALUES($account,$message,$pending,$sourceFolder,$sourceUid,$epoch,$destination,
                $generation,$token,$issued,$incarnation);
            """, transaction);
                        await using var profilePhysical10 = RetainProfileSqlResource(insert);
                        try
                        {
                            AddImapSeparationParameters(insert, request);
                            AddParameter(insert, "$token", intent.ScanToken);
                            AddParameter(insert, "$issued", FormatInstant(intent.IssuedAtUtc));
                            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                                throw new InvalidDataException("The IMAP destination intent was not issued exactly once.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    var observed = await ReadImapSeparationIntentAsync(connection, transaction, request.AccountId,
                        request.MessageId, request.PendingOperationId, cancellationToken);
                    if (observed != intent)
                        throw new InvalidDataException("The retained IMAP destination intent differs from the issued case.");

                    await transaction.CommitAsync(cancellationToken);
                    return new(ImapMoveSeparationOutcome.Issued, observed);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<ImapDestinationScanIntent?> ReadImapSeparationIntentAsync(SqliteConnection connection,
        SqliteTransaction transaction, string accountId, string messageId, string pendingOperationId, CancellationToken ct)
    {
        var command = CreateCommand(connection, """
            SELECT account_id,message_id,pending_operation_id,source_folder_path,source_uid,source_uid_validity,
                destination_folder_path,writer_generation,scan_token,issued_at_utc,account_incarnation_id
            FROM imap_destination_scan_intents
            WHERE (account_id IS $account AND message_id IS $message) OR pending_operation_id IS $pending
            LIMIT 2;
            """, transaction);
        await using var profilePhysical11 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$message", messageId);
            AddParameter(command, "$pending", pendingOperationId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical12 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(ct)) return null;
                var intent = ReadImapSeparationIntentRow(reader);
                if (await reader.ReadAsync(ct))
                    throw new InvalidDataException("The IMAP destination intent identity is ambiguous.");
                return intent;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static ImapDestinationScanIntent ReadImapSeparationIntentRow(SqliteDataReader reader)
    {
        var request = new ImapMoveSeparationRequest(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            new RemoteMessageLocation(reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : checked((uint)reader.GetInt64(5))),
            reader.GetString(6), reader.GetString(7), reader.IsDBNull(10) ? null : reader.GetString(10));
        ValidateImapSeparationRequest(request);
        var scanToken = reader.GetString(8);
        RequireImapSeparationGeneration(scanToken);
        var issuedText = reader.GetString(9);
        if (!DateTimeOffset.TryParseExact(issuedText, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var issuedAt) || FormatInstant(issuedAt) != issuedText)
            throw new InvalidDataException("The retained IMAP destination intent has an invalid issue time.");
        return new ImapDestinationScanIntent(request, scanToken, issuedAt);
    }

    private static async Task<long> ImapSeparationScalarAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, ImapMoveSeparationRequest request, CancellationToken ct)
    {
        var command = CreateCommand(connection, sql, transaction);
        await using var profilePhysical13 = RetainProfileSqlResource(command);
        try
        {
            AddImapSeparationParameters(command, request);
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<int> ImapSeparationExecuteAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, ImapMoveSeparationRequest request, CancellationToken ct)
    {
        var command = CreateCommand(connection, sql, transaction);
        await using var profilePhysical14 = RetainProfileSqlResource(command);
        try
        {
            AddImapSeparationParameters(command, request);
            return await command.ExecuteNonQueryAsync(ct);

        }
        catch (Exception profileBodyFailure)
        {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void AddImapSeparationParameters(SqliteCommand command, ImapMoveSeparationRequest request)
    {
        var sql = command.CommandText;
        if (sql.Contains("$account", StringComparison.Ordinal)) AddParameter(command, "$account", request.AccountId);
        if (sql.Contains("$message", StringComparison.Ordinal)) AddParameter(command, "$message", request.MessageId);
        if (sql.Contains("$pending", StringComparison.Ordinal)) AddParameter(command, "$pending", request.PendingOperationId);
        if (sql.Contains("$sourceFolder", StringComparison.Ordinal)) AddParameter(command, "$sourceFolder", request.Source.FolderProviderPath);
        if (sql.Contains("$sourceUid", StringComparison.Ordinal)) AddParameter(command, "$sourceUid", request.Source.ProviderMessageId);
        if (sql.Contains("$epoch", StringComparison.Ordinal)) AddParameter(command, "$epoch", request.Source.UidValidity);
        if (sql.Contains("$destination", StringComparison.Ordinal)) AddParameter(command, "$destination", request.DestinationFolderProviderPath);
        if (sql.Contains("$generation", StringComparison.Ordinal)) AddParameter(command, "$generation", request.WriterGeneration);
        if (sql.Contains("$incarnation", StringComparison.Ordinal)) AddParameter(command, "$incarnation", request.AccountIncarnationId);
        if (sql.Contains("$reservedAccount", StringComparison.Ordinal))
            AddLegacySampleQueueTransitionParameter(command);
    }

    private static void ValidateImapSeparationRequest(ImapMoveSeparationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);
        RequireImapSeparationText(request.AccountId);
        RequireImapSeparationText(request.MessageId);
        RequireImapSeparationText(request.PendingOperationId);
        RequireImapSeparationText(request.Source.FolderProviderPath);
        RequireImapSeparationText(request.Source.ProviderMessageId);
        RequireImapSeparationText(request.DestinationFolderProviderPath);
        RequireImapSeparationGeneration(request.WriterGeneration);
        if (request.AccountIncarnationId is not null)
            RequireImapSeparationGeneration(request.AccountIncarnationId);
        if (request.Source.FolderProviderPath == request.DestinationFolderProviderPath)
            throw new ArgumentException("An uncertain IMAP MOVE needs a distinct exact destination.", nameof(request));
    }

    private static void RequireImapSeparationText(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Contains('\0') ||
            new UTF8Encoding(false, true).GetByteCount(value) > 16384)
            throw new ArgumentException("A bounded exact IMAP separation value is required.");
    }

    private static void RequireImapSeparationGeneration(string value)
    {
        if (!Guid.TryParseExact(value, "N", out var token) || token == Guid.Empty || token.ToString("N") != value)
            throw new ArgumentException("A nonzero canonical IMAP separation generation is required.");
    }
}
