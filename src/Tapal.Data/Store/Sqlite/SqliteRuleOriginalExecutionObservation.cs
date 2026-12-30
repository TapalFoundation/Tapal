using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Observation remains existing-only data, never Apply/replay admission.
    public async Task<RuleOriginalExecutionObservation> ObserveOriginalRuleExecutionAsync(
        RuleOriginalExecutionObservationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidOriginalJournalObservationRequest(request))
            return Held(RuleOriginalExecutionObservationDisposition.ContinuityHeld);

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            // A first-use initializer may migrate or repair the database. This
            // observation waits for one already in progress but never starts one.
            await initializationGate.WaitAsync(cancellationToken);
            try
            {
                if (!initialized)
                    return Held(RuleOriginalExecutionObservationDisposition.ContinuityHeld);
            }
            finally { initializationGate.Release(); }

            var connection = await OpenExistingRuleJournalReadConnectionAsync(
                cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                // One exact query core serves the public observer and retained producer.
                // The public API does not request the new complete-cohort count.
                return await ObserveOriginalRuleExecutionOnConnectionAsync(
                    connection, request, includeCompleteCount: false, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static bool ValidOriginalJournalObservationRequest(
        RuleOriginalExecutionObservationRequest request) => !(!IsLowerHex(request.ExecutionId, 32) ||
            !IsLowerHex(request.ProfileFingerprint, 64) ||
            !IsLowerHex(request.RequestFingerprint, 64) ||
            !IsLowerHex(request.ExpectedRosterSha256, 64) ||
            !IsLowerHex(request.ExpectedDatabaseEpoch, 32) ||
            request.MinimumJournalHeadRevision < 0);

    private static async Task<RuleOriginalExecutionObservation> ObserveOriginalRuleExecutionOnConnectionAsync(
        SqliteConnection connection, RuleOriginalExecutionObservationRequest request,
        bool includeCompleteCount, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidOriginalJournalObservationRequest(request))
            return Held(RuleOriginalExecutionObservationDisposition.ContinuityHeld);
        SqliteTransaction? transaction = null;
        RuleOriginalExecutionObservation? result = null;
        Exception? firstFailure = null; var completedExactSnapshot = false;
        try
        {
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken);
            if (identity is null || identity.Value.Epoch != request.ExpectedDatabaseEpoch ||
                identity.Value.Head < request.MinimumJournalHeadRevision)
                result = Held(RuleOriginalExecutionObservationDisposition.ContinuityHeld);
            else
            {
                var hasCaptures = await HasOriginalPreviewCaptureTableAsync(connection, transaction, cancellationToken);
                int? count = includeCompleteCount
                    ? await ReadBoundedOriginalJournalRowCountAsync(connection, transaction, hasCaptures, cancellationToken) : null;
                if (includeCompleteCount && count is null)
                    result = Held(RuleOriginalExecutionObservationDisposition.ContinuityHeld);
                else
                {
                    result = await ReadExactOriginalObservationAsync(connection, transaction, request,
                        identity.Value.Epoch, identity.Value.Head, cancellationToken);
                    if (hasCaptures)
                    {
                        var captured = await ReadExactOriginalPreviewCaptureAsync(connection, transaction, request,
                            identity.Value.Epoch, identity.Value.Head, cancellationToken);
                        if (result.Disposition == RuleOriginalExecutionObservationDisposition.OriginalMissingHeld)
                            result = captured;
                        else if (captured.Disposition != RuleOriginalExecutionObservationDisposition.OriginalMissingHeld)
                            result = Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal, identity.Value.Epoch, identity.Value.Head);
                    }
                    if (await HasOriginalUndoTableAsync(connection, transaction, cancellationToken))
                    {
                        var undone = await ReadExactOriginalUndoUnifiedAsync(connection, transaction, request,
                            identity.Value.Epoch, identity.Value.Head, cancellationToken);
                        if (result.Disposition == RuleOriginalExecutionObservationDisposition.OriginalMissingHeld) result = undone;
                        else if (undone.Disposition != RuleOriginalExecutionObservationDisposition.OriginalMissingHeld)
                            result = Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal, identity.Value.Epoch, identity.Value.Head);
                    }
                    completedExactSnapshot = true;
                    if (includeCompleteCount) result = result with { CompleteJournalRowCount = count };
                }
            }
            if (completedExactSnapshot) await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception error) { firstFailure = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (transaction is not null)
            try { RetireProfileSqlResourceSynchronously(transaction); } catch (Exception error) { firstFailure ??= error; }
        }
        if (firstFailure is not null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return result!;
    }

    private static async Task<(string Epoch, long Head)?> ReadOriginalObservationIdentityAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        SqliteCommand? command = null; SqliteDataReader? reader = null;
        (string Epoch, long Head)? result = null; Exception? firstFailure = null;
        try
        {
            command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(database_epoch) = 'text' AND
                    length(CAST(database_epoch AS BLOB)) = 32 AND
                    instr(database_epoch, char(0)) = 0
                    THEN database_epoch ELSE NULL END,
                   CASE WHEN typeof(head_revision) = 'integer' AND
                    head_revision >= 0 THEN head_revision ELSE NULL END
            FROM rule_original_journal_identity WHERE singleton = 1 LIMIT 2;
            """, transaction);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) && !reader.IsDBNull(1))
            {
                var epoch = reader.GetString(0); var head = reader.GetInt64(1);
                if (!await reader.ReadAsync(cancellationToken) && IsLowerHex(epoch, 32) && head >= 0)
                    result = (epoch, head);
            }
        }
        catch (Exception error) { firstFailure = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); RecordCompletionSqlBodyFailure(connection, error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader); } catch (Exception error) { firstFailure ??= error; RecordCompletionSqlRetirementFailure(connection, error); }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command); } catch (Exception error) { firstFailure ??= error; RecordCompletionSqlRetirementFailure(connection, error); }
        }
        if (firstFailure is not null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return result;
    }

    // Preserve the accepted retained-reader helper signature for coupled fresh
    // creation source. It still observes the actual combined same-tx history;
    // absence does not create a schema or turn observation into authority.
    private static async Task<int?> ReadBoundedOriginalJournalRowCountAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        await ReadBoundedOriginalJournalRowCountAsync(connection, transaction,
            await HasOriginalPreviewCaptureTableAsync(connection, transaction, cancellationToken), cancellationToken);

    private static async Task<int?> ReadBoundedOriginalJournalRowCountAsync(
        SqliteConnection connection, SqliteTransaction transaction, bool hasCaptures, CancellationToken cancellationToken)
    {
        SqliteCommand? command = null; int? result = null; Exception? firstFailure = null;
        try
        {
            // LIMIT bounds the scan. Only <=1024 is a complete supported count;
            // 1025 signals excess/unknown history and never a retained prefix.
            var hasUndos = await HasOriginalUndoTableAsync(connection, transaction, cancellationToken);
            if (hasUndos && !hasCaptures) throw new InvalidDataException("Original Undo history requires the complete earlier capture schema.");
            command = CreateCommand(connection, hasUndos ? """
                SELECT COUNT(*) FROM (
                    SELECT 1 FROM rule_original_executions
                    UNION ALL SELECT 1 FROM rule_original_preview_captures
                    UNION ALL SELECT 1 FROM rule_original_undos LIMIT 1025
                );
                """ : hasCaptures ? """
                SELECT COUNT(*) FROM (
                    SELECT 1 FROM rule_original_executions
                    UNION ALL SELECT 1 FROM rule_original_preview_captures LIMIT 1025
                );
                """ : """
                SELECT COUNT(*) FROM (
                    SELECT 1 FROM rule_original_executions LIMIT 1025
                );
                """, transaction);
            if (await command.ExecuteScalarAsync(cancellationToken) is long count && count is >= 0 and <= 1024)
                result = (int)count;
        }
        catch (Exception error) { firstFailure = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (command is not null) try { await RetireProfileSqlResourceAsync(command); } catch (Exception error) { firstFailure ??= error; }
        }
        if (firstFailure is not null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return result;
    }

    private static async Task<RuleOriginalExecutionObservation> ReadExactOriginalObservationAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        RuleOriginalExecutionObservationRequest request, string epoch, long head,
        CancellationToken cancellationToken)
    {
        SqliteCommand? command = null; SqliteDataReader? reader = null;
        RuleOriginalExecutionObservation? result = null; Exception? firstFailure = null;
        try
        {
            var futureShape=await ScalarAsync<long>(connection,
                "SELECT COUNT(*) FROM schema_migrations WHERE id=$id;",cancellationToken,transaction,
                [("$id",SqliteSchema.FutureRuleExecutionMigrationId)])==1;
            command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(database_epoch) = 'text' AND
                    length(CAST(database_epoch AS BLOB)) = 32 AND
                    instr(database_epoch, char(0)) = 0
                    THEN database_epoch ELSE NULL END,
                   CASE WHEN typeof(profile_fingerprint) = 'text' AND
                    length(CAST(profile_fingerprint AS BLOB)) = 64 AND
                    instr(profile_fingerprint, char(0)) = 0
                    THEN profile_fingerprint ELSE NULL END,
                   CASE WHEN typeof(request_fingerprint) = 'text' AND
                    length(CAST(request_fingerprint AS BLOB)) = 64 AND
                    instr(request_fingerprint, char(0)) = 0
                    THEN request_fingerprint ELSE NULL END,
                   CASE WHEN typeof(roster_sha256) = 'text' AND
                    length(CAST(roster_sha256 AS BLOB)) = 64 AND
                    instr(roster_sha256, char(0)) = 0
                    THEN roster_sha256 ELSE NULL END,
                   CASE WHEN typeof(roster_bytes) = 'blob' AND
                       length(roster_bytes) BETWEEN 1 AND 1048576
                       THEN roster_bytes ELSE NULL END,
                   CASE WHEN typeof(group_count) = 'integer' AND
                    group_count BETWEEN 1 AND 256 THEN group_count ELSE NULL END,
                   CASE WHEN typeof(action_count) = 'integer' AND
                    action_count BETWEEN 1 AND 4096 THEN action_count ELSE NULL END,
                   CASE WHEN typeof(state) = 'text' AND
                    length(CAST(state AS BLOB)) BETWEEN 4 AND 12 AND
                    instr(state, char(0)) = 0 AND
                    state IN ('pending', 'held', 'acknowledged')
                    THEN state ELSE NULL END,
                   CASE WHEN receipt_sha256 IS NULL THEN NULL
                    WHEN typeof(receipt_sha256) = 'text' AND
                    length(CAST(receipt_sha256 AS BLOB)) = 64 AND
                    instr(receipt_sha256, char(0)) = 0
                    THEN receipt_sha256 ELSE NULL END,
                   CASE WHEN typeof(receipt_bytes) = 'blob' AND
                       length(receipt_bytes) BETWEEN 1 AND 1048576
                       THEN receipt_bytes ELSE NULL END,
                   CASE WHEN typeof(created_at_utc) = 'text' AND
                    length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64 AND
                    instr(created_at_utc, char(0)) = 0 THEN 1 ELSE 0 END,
                   CASE WHEN terminal_at_utc IS NULL THEN 1
                    WHEN typeof(terminal_at_utc) = 'text' AND
                    length(CAST(terminal_at_utc AS BLOB)) BETWEEN 1 AND 64 AND
                    instr(terminal_at_utc, char(0)) = 0 THEN 1 ELSE 0 END,
                   CASE WHEN receipt_sha256 IS NULL THEN 1
                    WHEN typeof(receipt_sha256) = 'text' AND
                    length(CAST(receipt_sha256 AS BLOB)) = 64 AND
                    instr(receipt_sha256, char(0)) = 0 THEN 1 ELSE 0 END,
                   CASE WHEN receipt_bytes IS NULL THEN 1
                    WHEN typeof(receipt_bytes) = 'blob' AND
                    length(receipt_bytes) BETWEEN 1 AND 1048576 THEN 1 ELSE 0 END,
                   CASE WHEN terminal_at_utc IS NULL THEN NULL
                    WHEN typeof(terminal_at_utc) = 'text' AND
                    length(CAST(terminal_at_utc AS BLOB)) BETWEEN 1 AND 64 AND
                    instr(terminal_at_utc, char(0)) = 0
                    THEN terminal_at_utc ELSE NULL END,
            """+(futureShape ? "CASE WHEN typeof(roster_format)='integer' AND roster_format IN(1,4) THEN roster_format ELSE NULL END" : "1")+"\n"+"""
            FROM rule_original_executions
            WHERE execution_id = $executionId COLLATE BINARY LIMIT 2;
            """, transaction);
            AddParameter(command, "$executionId", request.ExecutionId);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            if (!await reader.ReadAsync(cancellationToken))
                result = Held(RuleOriginalExecutionObservationDisposition.OriginalMissingHeld, epoch, head);
            else
            {
                result = ReadOriginalExecutionRow(reader, request, epoch, head);
                if (await reader.ReadAsync(cancellationToken))
                    result = Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal, epoch, head);
            }
        }
        catch (Exception error) { firstFailure = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader); } catch (Exception error) { firstFailure ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command); } catch (Exception error) { firstFailure ??= error; }
        }
        if (firstFailure is not null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return result!;
    }

    private static RuleOriginalExecutionObservation ReadOriginalExecutionRow(
        SqliteDataReader reader,
        RuleOriginalExecutionObservationRequest request,
        string databaseEpoch,
        long headRevision)
    {
        if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) ||
            reader.IsDBNull(3) || reader.IsDBNull(4) || reader.IsDBNull(5) ||
            reader.IsDBNull(6) || reader.IsDBNull(7) ||
            reader.GetInt64(10) != 1 || reader.GetInt64(11) != 1 ||
            reader.GetInt64(12) != 1 || reader.GetInt64(13) != 1 || reader.IsDBNull(15) ||
            reader.GetFieldType(15)!=typeof(long) || reader.GetInt64(15) is not (1 or 4))
            return Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal,
                databaseEpoch, headRevision);
        var rowEpoch = reader.GetString(0);
        var profile = reader.GetString(1);
        var requestHash = reader.GetString(2);
        if (rowEpoch != databaseEpoch ||
            profile != request.ProfileFingerprint ||
            requestHash != request.RequestFingerprint ||
            reader.GetString(3) != request.ExpectedRosterSha256)
            return Held(RuleOriginalExecutionObservationDisposition.ForeignOriginal,
                databaseEpoch, headRevision);

        var rosterHash = reader.GetString(3);
        // The projection checked length in SQL before materialization. A
        // malformed row is held instead of allocating an unbounded blob.
        var roster = reader.GetFieldValue<byte[]>(4);
        var groups = reader.GetInt32(5);
        var actions = reader.GetInt32(6);
        var state = reader.GetString(7);
        var terminalPresent = !reader.IsDBNull(14);
        string? receiptHash = reader.IsDBNull(8) ? null : reader.GetString(8);
        byte[]? receipt = reader.IsDBNull(9) ? null : reader.GetFieldValue<byte[]>(9);
        if (!IsLowerHex(rosterHash, 64) || roster.Length is < 1 or > 1048576 ||
            !HashMatches(roster, rosterHash) || groups is < 1 or > 256 ||
            actions is < 1 or > 4096 ||
            receipt is { Length: < 1 or > 1048576 } ||
            (receipt is null) != (receiptHash is null) ||
            receiptHash is not null &&
                (!IsLowerHex(receiptHash, 64) || !HashMatches(receipt!, receiptHash)))
            return Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal,
                databaseEpoch, headRevision);

        var disposition = state switch
        {
            "pending" when receipt is null && !terminalPresent =>
                RuleOriginalExecutionObservationDisposition.OriginalPending,
            "held" when receipt is null && terminalPresent =>
                RuleOriginalExecutionObservationDisposition.OriginalHeld,
            "acknowledged" when receipt is not null && terminalPresent =>
                RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal,
            _ => RuleOriginalExecutionObservationDisposition.CorruptOriginal
        };
        if (disposition == RuleOriginalExecutionObservationDisposition.CorruptOriginal)
            return Held(disposition, databaseEpoch, headRevision);
        return new RuleOriginalExecutionObservation(
            disposition, databaseEpoch, headRevision, rosterHash, receiptHash,
            groups, actions, Array.AsReadOnly(roster),
            receipt is null ? null : Array.AsReadOnly(receipt)) { RosterFormatVersion = reader.GetInt32(15) };
    }

    private static RuleOriginalExecutionObservation Held(
        RuleOriginalExecutionObservationDisposition disposition,
        string? epoch = null, long? revision = null) =>
        new(disposition, epoch, revision, null, null, null, null, null, null);

    private static bool IsLowerHex(string? value, int length)
    {
        if (value is null || value.Length != length) return false;
        foreach (var character in value)
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        return true;
    }

    private static bool HashMatches(byte[] value, string expected) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(value)), expected,
            StringComparison.OrdinalIgnoreCase);
}
