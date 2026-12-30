using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IGenericBlobPublicationPreparer
{
    public Task<GenericBlobPreparationResult> PrepareGenericBlobPublicationAsync(
        GenericBlobPublicationPreparation preparation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        // Validate and snapshot before any await. This placeholder is used only
        // for metadata admission; it is never persisted or returned as a witness.
        var captured = preparation with { };
        _ = GenericBlobPublicationCapture.Capture(GenericPreparationRequest(captured, new string('0', 64)), cancellationToken);
        return PrepareGenericBlobPublicationCoreAsync(captured, cancellationToken);
    }

    private async Task<GenericBlobPreparationResult> PrepareGenericBlobPublicationCoreAsync(
        GenericBlobPublicationPreparation input, CancellationToken ct)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primary = null;
        GenericBlobPreparationResult? acknowledged = null;
        try
        {
            lease = await AcquireOperationLeaseAsync(ct);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(ct);
            connection = await OpenConnectionAsync(ct);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            var prior = await ReadGenericBlobPublicationAsync(connection, transaction, input.AccountId, input.OperationId, ct);
            if (prior.Receipt is not null)
            {
                var original = prior.Details ?? throw InvalidGenericObservation();
                var same = GenericPreparationRequest(input, original.Request.TargetWitnessSha256);
                if (same != original.Request)
                    return new(GenericBlobPreparationKind.Conflict, Reason: GenericBlobPreparationReason.OperationConflict);
                var current = await ReadGenericTargetAdmissionAsync(connection, transaction, prior, ct);
                // No renewal or stream read, including stale and terminal history.
                return new(GenericBlobPreparationKind.Existing, prior, current,
                    current is null ? GenericBlobPreparationReason.AdmissionMissing : null);
            }
            if (await GenericObservationScalarAsync(connection, """
                    SELECT EXISTS(SELECT 1 FROM generic_blob_publications WHERE operation_id=$id)
                        OR EXISTS(SELECT 1 FROM operation_queue WHERE id=$id)
                        OR EXISTS(SELECT 1 FROM draft_publications WHERE operation_id=$id)
                        OR EXISTS(SELECT 1 FROM draft_preparation_cancellations WHERE operation_id=$id)
                        OR EXISTS(SELECT 1 FROM generic_blob_retirement_observations WHERE operation_id=$id)
                        OR EXISTS(SELECT 1 FROM deferred_blob_deletion_candidates WHERE operation_id=$id)
                        OR EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE token=$id)
                        OR EXISTS(SELECT 1 FROM provider_content_publications WHERE fetch_token=$id);
                    """, ct, transaction, ("$id", input.OperationId)) != 0)
                return new(GenericBlobPreparationKind.Conflict, Reason: GenericBlobPreparationReason.OperationConflict);
            if (await GenericObservationScalarAsync(connection,
                    "SELECT EXISTS(SELECT 1 FROM generic_blob_target_admissions WHERE operation_id=$id);",
                    ct, transaction, ("$id", input.OperationId)) != 0) throw InvalidGenericObservation();

            var folder = await ReadGenericPreparationFolderAsync(connection, transaction, input, ct);
            if (folder is null)
                return new(GenericBlobPreparationKind.NotAdmitted, Reason: GenericBlobPreparationReason.TargetUnavailable);
            if (await GenericObservationScalarAsync(connection, """
                    SELECT EXISTS(SELECT 1 FROM operation_queue
                        WHERE (message_id IS $message OR account_id IS $account)
                            AND (account_id IS NOT $account OR typeof(status) IS NOT 'text' OR status NOT IN ('completed','cancelled')))
                        OR EXISTS(SELECT 1 FROM provider_message_locations
                            WHERE (message_id IS $message OR account_id IS $account)
                                AND (account_id IS NOT $account OR pending_operation_id IS NOT NULL OR pending_destination_path IS NOT NULL))
                        OR EXISTS(SELECT 1 FROM provider_message_aliases WHERE message_id IS $message AND account_id IS NOT $account)
                        OR EXISTS(SELECT 1 FROM pop3_uidl_targets WHERE message_id IS $message AND account_id IS NOT $account)
                        OR EXISTS(SELECT 1 FROM generic_blob_publications WHERE message_id IS $message
                            AND (typeof(state) IS NOT 'text' OR state NOT IN ('Committed','Held')))
                        OR EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE message_id IS $message
                            AND (typeof(is_current) IS NOT 'integer' OR is_current IS NOT 0))
                        OR EXISTS(SELECT 1 FROM provider_content_publications WHERE message_id IS $message AND state IS NOT 'Committed')
                        OR EXISTS(SELECT 1 FROM draft_publications WHERE message_id IS $message AND state IS NOT 'Committed');
                    """, ct, transaction, ("$message", input.MessageId), ("$account", input.AccountId)) != 0)
                return new(GenericBlobPreparationKind.NotAdmitted, Reason: GenericBlobPreparationReason.TargetBusy);

            // The nonce establishes an original local admission, not an object or
            // a physical ownership proof. Its exact header binding is retained in
            // a monotonic table; no caller supplies or renews it.
            var nonce = RandomNumberGenerator.GetBytes(32);
            string witness;
            try { witness = Convert.ToHexStringLower(SHA256.HashData(nonce)); }
            finally { CryptographicOperations.ZeroMemory(nonce); }
            var captured = GenericBlobPublicationCapture.Capture(GenericPreparationRequest(input, witness), ct);
            var publicationToken = Guid.NewGuid().ToString("N");
            var spool = ".staging/generic-publication-" + publicationToken + ".capture";
            var final = input.Kind == GenericBlobPublicationKind.RawMime
                ? "raw/generic-publication-" + publicationToken + ".eml"
                : "attachments/generic-publication-" + publicationToken + "/content.blob";
            var preparedAt = DateTimeOffset.UtcNow;
            await GenericPreparationExecuteAsync(connection, transaction, """
                INSERT INTO generic_blob_publications(operation_id,account_id,message_id,kind,request_version,
                    request_sha256,target_witness_sha256,publication_token,spool_storage_key,final_storage_key,
                    maximum_plaintext_bytes,file_name,content_type,prepared_at_utc,state,terminal_at_utc,hold_reason,capture_policy_version)
                VALUES($operation,$account,$message,$kind,$version,$hash,$witness,$token,$spool,$final,
                    $maximum,$name,$type,$prepared,'Capturing',NULL,NULL,1);
                """, ct, ("$operation", input.OperationId), ("$account", input.AccountId), ("$message", input.MessageId),
                ("$kind", input.Kind.ToString()), ("$version", captured.Identity.RequestVersion), ("$hash", captured.Identity.RequestSha256),
                ("$witness", witness), ("$token", publicationToken), ("$spool", spool), ("$final", final),
                ("$maximum", input.MaximumPlaintextBytes), ("$name", input.FileName), ("$type", input.ContentType),
                ("$prepared", FormatInstant(preparedAt)));
            await GenericPreparationExecuteAsync(connection, transaction, """
                INSERT INTO generic_blob_target_admissions(operation_id,account_id,message_id,folder_id,
                    target_witness_sha256,admitted_at_utc,is_current)
                VALUES($operation,$account,$message,$folder,$witness,$prepared,1);
                """, ct, ("$operation", input.OperationId), ("$account", input.AccountId), ("$message", input.MessageId),
                ("$folder", folder), ("$witness", witness), ("$prepared", FormatInstant(preparedAt)));
            // Only this fresh insertion enrolls policy one. Existing and legacy
            // headers return above without any backfill or policy upgrade.
            var capture = await ReadGenericBlobCaptureAttemptAsync(connection, transaction, input.AccountId, input.OperationId, ct);
            var staged = capture.Publication;
            if (staged.Receipt is null || staged.Details is null || staged.Receipt.Identity != captured.Identity ||
                staged.Receipt.State != GenericBlobPublicationState.Capturing ||
                staged.Receipt.PreparedAt != preparedAt || staged.Details.Request != captured.Request ||
                staged.Details.PublicationToken != publicationToken || staged.Details.SpoolStorageKey != spool ||
                staged.Details.FinalStorageKey != final || staged.Details.Plan is not null || staged.Details.WitnessAssertion is not null ||
                capture.TargetIsCurrent != true || capture.CapturePolicyVersion != GenericCapturePolicyVersion || capture.Attempt is not null)
                throw InvalidGenericObservation();
            var result = new GenericBlobPreparationResult(GenericBlobPreparationKind.Prepared, staged, true);
            await transaction.CommitAsync(ct);
            acknowledged = result; // A later disposal failure must not erase this acknowledgement.
            return result;
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally
        {
            Exception? cleanup = null;
            if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction); } catch (Exception error) { cleanup ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { cleanup ??= error; }
            if (lease is not null) try { leaseExecution?.Dispose(); leaseExecution = null; await lease.DisposeAsync(); } catch (Exception error) { cleanup ??= error; }
            // Existing/Conflict/NotAdmitted did not acknowledge a new mutation;
            // uncertain commit throws and is recoverable only by the same ID.
            if (primary is null && acknowledged is null && cleanup is not null) ExceptionDispatchInfo.Capture(cleanup).Throw();
        }
    }

    private static GenericBlobPublicationRequest GenericPreparationRequest(GenericBlobPublicationPreparation input, string witness) =>
        new(input.OperationId, input.AccountId, input.MessageId, input.Kind, witness,
            input.MaximumPlaintextBytes, input.FileName, input.ContentType);

    private static async Task<bool?> ReadGenericTargetAdmissionAsync(SqliteConnection connection, SqliteTransaction transaction,
        GenericBlobPublicationObservation observed, CancellationToken ct)
    {
        var receipt = observed.Receipt ?? throw InvalidGenericObservation();
        var details = observed.Details ?? throw InvalidGenericObservation();
        var encoding = await GenericObservationEncodingAsync(connection, transaction, ct);
        var row = await GenericObservationRowAsync(connection, transaction, "generic_blob_target_admissions",
            ["operation_id", "account_id", "message_id", "folder_id", "target_witness_sha256", "admitted_at_utc"],
            ["is_current"], null, receipt.Identity.OperationId, encoding, ct);
        if (row is null) return null; // No synthetic adoption of an old schema46 header.
        var current = row.Number("is_current", 0, 1) == 1;
        if (row.Text("operation_id") != receipt.Identity.OperationId || row.Text("account_id") != receipt.Identity.AccountId ||
            row.Text("message_id") != receipt.Identity.MessageId || row.Text("target_witness_sha256") != details.Request.TargetWitnessSha256 ||
            !IsGenericObservationIdentity(row.Text("folder_id"), 4096) ||
            GenericObservationInstant(row.Text("admitted_at_utc")) != receipt.PreparedAt ||
            ((receipt.State is GenericBlobPublicationState.Committed or GenericBlobPublicationState.Held) && current))
            throw InvalidGenericObservation();
        return current;
    }

    private static async Task<string?> ReadGenericPreparationFolderAsync(SqliteConnection connection,
        SqliteTransaction transaction, GenericBlobPublicationPreparation input, CancellationToken ct)
    {
        var encoding = await GenericObservationEncodingAsync(connection, transaction, ct);
        SqliteCommand? command = null;
        SqliteDataReader? reader = null;
        Exception? primary = null;
        try
        {
            command = CreateCommand(connection, """
                SELECT CASE WHEN typeof(m.folder_id)='text' AND length(CAST(m.folder_id AS BLOB))<=16384
                    THEN CAST(m.folder_id AS BLOB) ELSE NULL END
                FROM messages m JOIN accounts a ON a.id=m.account_id
                    JOIN folders f ON f.id=m.folder_id AND f.account_id=a.id
                WHERE m.id IS $message AND m.account_id IS $account
                    AND typeof(a.is_enabled)='integer' AND a.is_enabled IN (0,1)
                    AND a.provider_kind IN ('ImapSmtp','Gmail','MicrosoftGraph','AppleMailImport','ThunderbirdImport','Maildir','Pop3')
                LIMIT 2;
                """, transaction);
            AddParameter(command, "$message", input.MessageId); AddParameter(command, "$account", input.AccountId);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            if (!await reader.ReadAsync(ct)) return null;
            if (reader.IsDBNull(0)) throw InvalidGenericObservation();
            var bytes = reader.GetFieldValue<byte[]>(0);
            string folder;
            try
            {
                if (bytes.Length > 16384) throw InvalidGenericObservation();
                try { folder = encoding.GetString(bytes); }
                catch (DecoderFallbackException) { throw InvalidGenericObservation(); }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            if (!IsGenericObservationIdentity(folder, 4096) || await reader.ReadAsync(ct)) throw InvalidGenericObservation();
            ct.ThrowIfCancellationRequested();
            return folder;
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally { await DisposeGenericObservationAsync(primary, reader, command); }
    }

    private static async Task GenericPreparationExecuteAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        SqliteCommand? command = null;
        Exception? primary = null;
        try
        {
            command = CreateCommand(connection, sql, transaction);
            foreach (var parameter in parameters) AddParameter(command, parameter.Name, parameter.Value);
            await command.ExecuteNonQueryAsync(ct);
            if (await GenericObservationScalarAsync(connection, "SELECT changes();", ct, transaction) != 1)
                throw InvalidGenericObservation();
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally { await DisposeGenericObservationAsync(primary, command); }
    }
}
