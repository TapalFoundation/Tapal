using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task<bool> HasOriginalPreviewCaptureTableAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        SqliteCommand? command = null; bool exists = false; Exception? first = null;
        try
        {
            command = CreateCommand(connection, """
                SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table'
                    AND name = 'rule_original_preview_captures');
                """, transaction);
            exists = await command.ExecuteScalarAsync(cancellationToken) is long value && value == 1;
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally { if (command is not null) try { await RetireProfileSqlResourceAsync(command); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return exists;
    }

    private static async Task<RuleOriginalExecutionObservation> ReadExactOriginalPreviewCaptureAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        RuleOriginalExecutionObservationRequest expected, string epoch, long head,
        CancellationToken cancellationToken)
    {
        SqliteCommand? command = null; SqliteDataReader? reader = null;
        RuleOriginalExecutionObservation? result = null; Exception? first = null;
        try
        {
            command = CreateCommand(connection, """
                SELECT CASE WHEN typeof(database_epoch) = 'text' AND length(CAST(database_epoch AS BLOB)) = 32
                        AND instr(database_epoch, char(0)) = 0 THEN database_epoch ELSE NULL END,
                    CASE WHEN typeof(profile_fingerprint) = 'text' AND length(CAST(profile_fingerprint AS BLOB)) = 64
                        AND instr(profile_fingerprint, char(0)) = 0 THEN profile_fingerprint ELSE NULL END,
                    CASE WHEN typeof(request_fingerprint) = 'text' AND length(CAST(request_fingerprint AS BLOB)) = 64
                        AND instr(request_fingerprint, char(0)) = 0 THEN request_fingerprint ELSE NULL END,
                    CASE WHEN typeof(format_version) = 'integer' AND format_version IN (2,5) THEN format_version ELSE NULL END,
                    CASE WHEN typeof(capture_sha256) = 'text' AND length(CAST(capture_sha256 AS BLOB)) = 64
                        AND instr(capture_sha256, char(0)) = 0 THEN capture_sha256 ELSE NULL END,
                    CASE WHEN typeof(capture_bytes) = 'blob' AND length(capture_bytes) BETWEEN 1 AND 1048576
                        THEN capture_bytes ELSE NULL END,
                    CASE WHEN typeof(group_count) = 'integer' AND group_count BETWEEN 0 AND 256 THEN group_count ELSE NULL END,
                    CASE WHEN typeof(action_count) = 'integer' AND action_count BETWEEN 0 AND 4096 THEN action_count ELSE NULL END,
                    CASE WHEN typeof(disposition) = 'integer' AND disposition IN (0, 1) THEN disposition ELSE NULL END,
                    CASE WHEN typeof(state) = 'text' AND instr(state, char(0)) = 0 AND state IN ('pending', 'held')
                        THEN state ELSE NULL END,
                    CASE WHEN typeof(created_at_utc) = 'text' AND length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64
                        AND instr(created_at_utc, char(0)) = 0 THEN 1 ELSE 0 END,
                    CASE WHEN terminal_at_utc IS NULL THEN 1 WHEN typeof(terminal_at_utc) = 'text' AND
                        length(CAST(terminal_at_utc AS BLOB)) BETWEEN 1 AND 64 AND instr(terminal_at_utc, char(0)) = 0 THEN 1 ELSE 0 END,
                    CASE WHEN terminal_at_utc IS NULL THEN 0 ELSE 1 END
                FROM rule_original_preview_captures
                WHERE execution_id = $id COLLATE BINARY LIMIT 2;
                """, transaction);
            AddParameter(command, "$id", expected.ExecutionId);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            if (!await reader.ReadAsync(cancellationToken))
                result = Held(RuleOriginalExecutionObservationDisposition.OriginalMissingHeld, epoch, head);
            else
            {
                result = ReadOriginalPreviewCaptureRow(reader, expected, epoch, head);
                if (await reader.ReadAsync(cancellationToken))
                    result = Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal, epoch, head);
            }
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }

    private static RuleOriginalExecutionObservation ReadOriginalPreviewCaptureRow(
        SqliteDataReader reader, RuleOriginalExecutionObservationRequest expected, string epoch, long head)
    {
        for (var index = 0; index <= 9; index++)
            if (reader.IsDBNull(index)) return Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal, epoch, head);
        if (reader.GetInt64(10) != 1 || reader.GetInt64(11) != 1)
            return Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal, epoch, head);
        if (reader.GetString(0) != epoch || reader.GetString(1) != expected.ProfileFingerprint ||
            reader.GetString(2) != expected.RequestFingerprint || reader.GetString(4) != expected.ExpectedRosterSha256)
            return Held(RuleOriginalExecutionObservationDisposition.ForeignOriginal, epoch, head);
        var hash = reader.GetString(4); var bytes = reader.GetFieldValue<byte[]>(5);
        var groups = reader.GetInt32(6); var actions = reader.GetInt32(7);
        var disposition = (RuleOriginalPreviewCaptureDisposition)reader.GetInt32(8);
        if (!IsLowerHex(hash, 64) || !HashMatches(bytes, hash) ||
            !RuleOriginalExecutionCodec.TryDecodePreviewCapture(Array.AsReadOnly(bytes), hash, out var captured) ||
            captured!.ActualFormatVersion != reader.GetInt32(3) || captured.GroupCount != groups || captured.ActionCount != actions || captured.Disposition != disposition)
            return Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal, epoch, head);
        var terminal = reader.GetInt64(12) == 1;
        var state = reader.GetString(9);
        var observed = state switch
        {
            "pending" when !terminal => RuleOriginalExecutionObservationDisposition.OriginalPending,
            "held" when terminal => RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect,
            _ => RuleOriginalExecutionObservationDisposition.CorruptOriginal
        };
        if (observed == RuleOriginalExecutionObservationDisposition.CorruptOriginal) return Held(observed, epoch, head);
        return new(observed, epoch, head, hash, null, groups, actions, Array.AsReadOnly(bytes), null)
        { RosterFormatVersion = captured.ActualFormatVersion, CapturedDisposition = disposition };
    }
}
