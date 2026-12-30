using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    /// <summary>
    /// Separate capture-only producer. It contains no mail/group/queue/Undo
    /// invocation, cannot enter MayStart, and never accepts a replayed Apply.
    /// The supplied execution ID is retained even when a commit is uncertain.
    /// </summary>
    public async Task<RuleOriginalPreviewCaptureResult> RecordOriginalMailRulePreviewCaptureAsync(
        IRetainedMailRuleDocumentAdmission admission, string executionId,
        RuleOriginalEncodedPreviewCapture capture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission); ArgumentNullException.ThrowIfNull(capture);
        if (!IsLowerHex(executionId, 32) || !RuleOriginalExecutionCodec.TryDecodePreviewCapture(
                capture.Bytes, capture.Sha256, out var frozenCapture))
            throw new ArgumentException("The complete original capture is invalid; preserve its identity.");
        var actualIssuer = Volatile.Read(ref boundRuleOriginalContinuityIssuer) as
            IRuleOriginalPreviewCaptureContinuityIssuer ??
            throw new InvalidOperationException("Capture-only original continuity is not configured.");
        IRetainedMailRuleDocumentOperation? document = null;
        Tapal.Core.Contracts.IProfileMutationExecution? lifecycleExecution = null; ProfileOwnedDatabaseLease? lifecycle = null; SqliteConnection? connection = null;
        RetainedRuleOriginalContinuityJournalReader? journalReader = null;
        RuleOriginalContinuityStoreLease? continuity = null;
        RuleOriginalPreviewCaptureResult? known = null; Exception? firstFailure = null;
        byte[]? bytes = null;
        try
        {
            // No account credential/writer is simulated for this no-effect
            // branch. Fixed order remains document, Data lifecycle, native/file.
            document = RetainRuleDocumentOperation(admission);
            if (document.Generation != frozenCapture!.DocumentGeneration ||
                document.Fingerprint != frozenCapture.DocumentFingerprint ||
                !ExactOriginalPreviewDocument(document.Rules, frozenCapture.SavedRules))
                throw new InvalidOperationException("The complete original document changed before capture.");
            lifecycle = await AcquireOperationLeaseAsync(cancellationToken);
            lifecycleExecution = lifecycle.EnterExecution();
            await initializationGate.WaitAsync(cancellationToken);
            try { if (!initialized) throw new InvalidOperationException("Original capture needs an established database."); }
            finally { initializationGate.Release(); }
            connection = await OpenExistingRuleJournalWriteConnectionAsync(cancellationToken);
            if (!await MigrationAppliedAsync(connection, SqliteSchema.RuleOriginalPreviewCaptureMigrationId, cancellationToken))
                throw new InvalidOperationException("The established journal has no version-2 capture support.");
            var observed = await ReadOriginalPreviewCaptureIdentityAsync(connection, cancellationToken);
            var epoch = observed.Epoch; var observedHead = observed.Head;
            if (actualIssuer.Binding.DatabaseEpoch != epoch)
                throw new InvalidOperationException("Original capture profile continuity needs review.");
            var fingerprint = FingerprintOriginalPreviewCapture(executionId, actualIssuer.Binding,
                observedHead, frozenCapture);
            var request = new RuleOriginalPreviewCaptureRequest(executionId,
                actualIssuer.Binding.ProfileFingerprint, fingerprint, epoch, observedHead, frozenCapture);
            journalReader = new(connection);
            var context = new RuleOriginalPreviewCaptureStoreContext(request, observedHead, journalReader);
            continuity = await actualIssuer.AcquireCapturedPreviewAsync(context, cancellationToken);
            if (continuity is null || !ReferenceEquals(continuity.Issuer, actualIssuer) ||
                !ReferenceEquals(continuity.CaptureContext, context) || !actualIssuer.OwnsLease(continuity))
                throw new InvalidOperationException("Original capture continuity admission is held.");
            long sequence = -1;
            var prepared = await continuity.PrepareAsync(cancellationToken);
            RequireOriginalPreviewCaptureCheckpoint(actualIssuer, continuity, context, prepared,
                RuleContinuityAnchorStage.Prepared, observedHead, ref sequence);
            bytes = frozenCapture.CopyBytes(); long reservedHead = -1;
            await WriteOriginalPreviewCaptureStageAsync(connection, journalReader, request, bytes,
                observedHead, terminal: false, (head, _) => reservedHead = head, cancellationToken);
            var reservedCheckpoint = await continuity.ConfirmReservationAsync(reservedHead, cancellationToken);
            RequireOriginalPreviewCaptureCheckpoint(actualIssuer, continuity, context, reservedCheckpoint,
                RuleContinuityAnchorStage.Reserved, reservedHead, ref sequence);
            // This producer has no MayStart/effect lane. The second transaction
            // only closes this same immutable history row as known no-effect.
            await WriteOriginalPreviewCaptureStageAsync(connection, journalReader, request, bytes,
                reservedHead, terminal: true, (_, result) => known = result, cancellationToken);
            var actualKnown = known ?? throw new InvalidDataException("The original no-effect result is unconfirmed.");
            var knownCheckpoint = await continuity.RecordCapturedPreviewOutcomeAsync(actualKnown, cancellationToken);
            RequireOriginalPreviewCaptureCheckpoint(actualIssuer, continuity, context, knownCheckpoint,
                RuleContinuityAnchorStage.LocalOutcomeKnown, actualKnown.JournalHeadRevision, ref sequence);
            var terminalCheckpoint = await continuity.PublishTerminalOutcomeAsync(knownCheckpoint, cancellationToken);
            RequireOriginalPreviewCaptureCheckpoint(actualIssuer, continuity, context, terminalCheckpoint,
                RuleContinuityAnchorStage.TerminalPublication, actualKnown.JournalHeadRevision, ref sequence);
            return actualKnown;
        }
        catch (Exception error)
        { ProfileMutationDomain.RecordCurrentBodyFailure(error);
            firstFailure = journalReader?.FirstFailure ?? error;
            if (known is not null) throw new RuleOriginalPreviewCaptureKnownException(known, firstFailure);
            ExceptionDispatchInfo.Capture(firstFailure).Throw(); throw;
        }
        finally
        {
            journalReader?.CloseAdmission(); Exception? cleanupFailure = journalReader?.FirstFailure;
            if (journalReader is not null) try { await journalReader.DisposeAsync(); } catch (Exception error) { cleanupFailure ??= error; }
            if (continuity is not null) try { await continuity.DisposeAsync(); } catch (Exception error) { cleanupFailure ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { cleanupFailure ??= error; }
            if (lifecycle is not null) try { lifecycleExecution?.Dispose(); lifecycleExecution = null; await lifecycle.DisposeAsync(); } catch (Exception error) { cleanupFailure ??= error; }
            if (document is not null) try { document.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            if (firstFailure is null && cleanupFailure is not null)
            {
                if (known is not null) throw new RuleOriginalPreviewCaptureKnownException(known, cleanupFailure);
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private static bool ExactOriginalPreviewDocument(IReadOnlyList<AdmittedMailRule> actual,
        IReadOnlyList<RuleOriginalPreviewDocumentRule> captured)
    {
        if (actual.Count != captured.Count) return false;
        for (var index = 0; index < actual.Count; index++)
        {
            var rule = actual[index]; var candidate = captured[index];
            if (candidate.Id != rule.Id || candidate.Name != rule.Name || candidate.Order != rule.Order ||
                candidate.IsEnabled != rule.IsEnabled || candidate.MatchField != (int)rule.MatchField ||
                candidate.FutureListRoutingScope != rule.FutureListRoutingScope ||
                candidate.Pattern != rule.Pattern || candidate.ActionKind != (int)rule.ActionKind ||
                candidate.TargetId != rule.TargetId || candidate.TargetName != rule.TargetName ||
                candidate.TargetProviderPath != rule.TargetProviderPath || candidate.TargetAccountId != rule.TargetAccountId ||
                candidate.StopProcessing != rule.StopProcessing || candidate.MatchAccountId != rule.MatchAccountId ||
                candidate.ThunderbirdImportRunFingerprint != rule.ThunderbirdImportRunFingerprint ||
                candidate.ThunderbirdImportCreationToken != rule.ThunderbirdImportCreationToken ||
                candidate.ThunderbirdImportCustody != rule.ThunderbirdImportCustody ||
                (candidate.MatchFolderIds is null) != (rule.MatchFolderIds is null) ||
                candidate.MatchFolderIds is not null && !candidate.MatchFolderIds.SequenceEqual(rule.MatchFolderIds!, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    private static async Task<(string Epoch, long Head)> ReadOriginalPreviewCaptureIdentityAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        SqliteTransaction? transaction = null; (string Epoch, long Head)? identity = null; Exception? first = null;
        try
        {
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            identity = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken);
            if (identity is null) throw new InvalidDataException("The established original journal identity is unavailable.");
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally { if (transaction is not null) try { RetireProfileSqlResourceSynchronously(transaction); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return identity!.Value;
    }

    private static async Task WriteOriginalPreviewCaptureStageAsync(
        SqliteConnection connection, RetainedRuleOriginalContinuityJournalReader reader,
        RuleOriginalPreviewCaptureRequest request, byte[] bytes, long expectedHead, bool terminal,
        Action<long, RuleOriginalPreviewCaptureResult?> retainActualKnown,
        CancellationToken cancellationToken)
    {
        // The only two private callbacks above are preallocated scalar/reference
        // assignments. No UI/provider/native callback runs after SQL Commit here.
        ArgumentNullException.ThrowIfNull(retainActualKnown);
        IDisposable? phase = null; SqliteTransaction? transaction = null; SqliteCommand? command = null;
        Exception? first = null;
        try
        {
            phase = await reader.EnterWriterPhaseAsync(cancellationToken);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken);
            if (identity is null || identity.Value.Epoch != request.ExpectedDatabaseEpoch || identity.Value.Head != expectedHead)
                throw new InvalidOperationException("The original capture journal changed before its stage.");
            command = CreateCommand(connection, terminal ? """
                UPDATE rule_original_preview_captures SET state = 'held', terminal_at_utc = $time
                WHERE execution_id = $id COLLATE BINARY AND database_epoch = $epoch COLLATE BINARY
                  AND profile_fingerprint = $profile COLLATE BINARY AND request_fingerprint = $request COLLATE BINARY
                  AND format_version = $format AND capture_sha256 = $hash COLLATE BINARY AND capture_bytes = $bytes
                  AND state = 'pending';
                """ : """
                INSERT INTO rule_original_preview_captures (
                    execution_id, database_epoch, profile_fingerprint, request_fingerprint,
                    format_version, capture_sha256, capture_bytes, group_count, action_count, disposition, state, created_at_utc)
                VALUES ($id, $epoch, $profile, $request, $format, $hash, $bytes, $groups, $actions, $disposition, 'pending', $time);
                """, transaction);
            AddParameter(command, "$id", request.ExecutionId); AddParameter(command, "$epoch", request.ExpectedDatabaseEpoch);
            AddParameter(command, "$profile", request.ProfileFingerprint); AddParameter(command, "$request", request.RequestFingerprint);
            AddParameter(command, "$format", request.Capture.ActualFormatVersion);
            AddParameter(command, "$hash", request.Capture.Sha256); AddParameter(command, "$bytes", bytes);
            AddParameter(command, "$time", DateTimeOffset.UtcNow.ToString("O"));
            if (!terminal)
            {
                AddParameter(command, "$groups", request.Capture.GroupCount); AddParameter(command, "$actions", request.Capture.ActionCount);
                AddParameter(command, "$disposition", (int)request.Capture.Disposition);
            }
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidDataException("The complete original capture stage was not written.");
            var retiringCommand = command; command = null; await RetireProfileSqlResourceAsync(retiringCommand);
            var updated = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken);
            if (updated is null || updated.Value.Epoch != request.ExpectedDatabaseEpoch || updated.Value.Head <= expectedHead)
                throw new InvalidDataException("The original capture stage has no exact advanced head.");
            var candidate = terminal ? new RuleOriginalPreviewCaptureResult(request.ExecutionId,
                request.ExpectedDatabaseEpoch, updated.Value.Head, request.RequestFingerprint,
                request.Capture.Sha256, request.Capture.Disposition, request.Capture) : null;
            await transaction.CommitAsync(cancellationToken);
            retainActualKnown(updated.Value.Head, candidate); // First operation after known commit.
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); first = reader.FirstFailure ?? error; }
        finally
        {
            if (command is not null)
            { var retiring = command; command = null; try { await RetireProfileSqlResourceAsync(retiring); } catch (Exception error) { first ??= error; } }
            if (transaction is not null)
            { var retiring = transaction; transaction = null; try { RetireProfileSqlResourceSynchronously(retiring); } catch (Exception error) { first ??= error; } }
            if (phase is not null)
            { var retiring = phase; phase = null; try { retiring.Dispose(); } catch (Exception error) { first ??= error; } }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static string FingerprintOriginalPreviewCapture(string executionId,
        RuleContinuityProfileBinding binding, long head, RuleOriginalEncodedPreviewCapture capture)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", capture.ActualFormatVersion == 2 ? "tapal-original-preview-capture-v2" : "tapal-original-preview-capture-v5", executionId,
            binding.InstallationId, binding.ProfileFingerprint, binding.DatabaseEpoch,
            head.ToString(CultureInfo.InvariantCulture), capture.DocumentGeneration,
            capture.DocumentFingerprint, capture.Sha256));
        try { return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void RequireOriginalPreviewCaptureCheckpoint(
        IRuleOriginalPreviewCaptureContinuityIssuer issuer, RuleOriginalContinuityStoreLease lease,
        RuleOriginalPreviewCaptureStoreContext context, RuleOriginalContinuityStoreCheckpoint checkpoint,
        RuleContinuityAnchorStage stage, long actualHead, ref long previousSequence)
    {
        ArgumentNullException.ThrowIfNull(checkpoint); var request = context.Request;
        var anchor = checkpoint.Native.Anchor.Data; var original = anchor.Original;
        if (!ReferenceEquals(lease.Issuer, issuer) || !ReferenceEquals(lease.CaptureContext, context) ||
            !issuer.OwnsLease(lease) || !lease.OwnsCheckpoint(checkpoint) ||
            checkpoint.Native.Kind != RuleContinuityNativeAcknowledgementKind.PublishedAndReadBack ||
            anchor.Stage != stage || anchor.PublicationPending || anchor.Binding != issuer.Binding ||
            anchor.Binding.ProfileFingerprint != request.ProfileFingerprint || anchor.Binding.DatabaseEpoch != request.ExpectedDatabaseEpoch ||
            anchor.JournalHeadFloor != actualHead || anchor.Sequence <= previousSequence ||
            original is null || original.ExecutionId != request.ExecutionId || original.RequestSha256 != request.RequestFingerprint ||
            original.RosterSha256 != request.Capture.Sha256 || checkpoint.Marker.Binding != anchor.Binding ||
            checkpoint.Marker.WholeMarkerSha256 != anchor.WholeMarkerSha256 ||
            checkpoint.Marker.MarkerKeyBindingSha256 != anchor.MarkerKeyBindingSha256)
            throw new InvalidOperationException("The exact capture-only original checkpoint is held.");
        previousSequence = anchor.Sequence;
    }
}
