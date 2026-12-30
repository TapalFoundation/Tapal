using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<RuleOriginalHistoryListing> ReviewOriginalMailRuleHistoryAsync(
        RuleOriginalHistoryReviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsLowerHex(request.ExecutionId, 32) || !IsLowerHex(request.RequestFingerprint, 64) ||
            !IsLowerHex(request.RosterSha256, 64) || request.RosterFormatVersion is not (1 or 2 or 3 or 4 or 5) ||
            !IsLowerHex(request.ExpectedDatabaseEpoch, 32) || request.MinimumJournalHeadRevision < 0)
            throw new ArgumentException("The stable original identity is invalid.");
        var actual = await ListOriginalMailRuleHistoryAsync(cancellationToken);
        var match = actual.Originals.Where(row => row.ExecutionId == request.ExecutionId).Take(2).ToArray();
        if (match.Length != 1 || actual.DatabaseEpoch != request.ExpectedDatabaseEpoch ||
            actual.ObservedJournalHeadRevision < request.MinimumJournalHeadRevision ||
            match[0].RequestFingerprint != request.RequestFingerprint || match[0].RosterSha256 != request.RosterSha256 ||
            match[0].RosterFormatVersion != request.RosterFormatVersion)
            return actual with { ContinuityVerified = false,
                ContinuityHeldReason = "The retained original identity does not match the complete history readback." };
        return actual;
    }

    public async Task<RuleOriginalHistoryListing> ListOriginalMailRuleHistoryAsync(CancellationToken cancellationToken)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? lifecycleExecution = null; ProfileOwnedDatabaseLease? lifecycle = null; SqliteConnection? connection = null;
        RetainedRuleOriginalContinuityJournalReader? reader = null; RuleOriginalHistoryReviewLease? review = null;
        RuleOriginalHistoryListing? known = null; Exception? first = null;
        try
        {
            // No initializer/migration/profile creation, guessed execution ID,
            // document/account writer or effect method is called by discovery.
            lifecycle = await AcquireExistingOperationLeaseAsync(cancellationToken);
            lifecycleExecution = lifecycle.EnterExecution();
            await initializationGate.WaitAsync(cancellationToken);
            try
            {
                // Wait for an already running initializer, but never require or
                // start one for this new read-only discovery route. The actual
                // existing connection/schema/identity checks below establish
                // only local historical observations, including held startup.
            }
            finally { initializationGate.Release(); }
            connection = await OpenExistingRuleJournalReadConnectionAsync(cancellationToken);
            if (!await MigrationAppliedAsync(connection, SqliteSchema.RuleOriginalExecutionJournalMigrationId, cancellationToken))
                throw new InvalidOperationException("Original history is unavailable.");
            // Local actual SQL facts are retained before native/file read can
            // hold or retirement can fail. They are never marked verified here.
            await ReadLocalOriginalHistoryAsync(connection, value => known = value, cancellationToken);
            var localKnown = known ?? throw new InvalidDataException("The original history read returned without its known snapshot.");
            var issuer = Volatile.Read(ref boundRuleOriginalContinuityIssuer) as IRuleOriginalHistoryReviewIssuer;
            if (issuer is null || localKnown.DatabaseEpoch != issuer.Binding.DatabaseEpoch || !localKnown.CompleteLocalListing)
                known = localKnown with { ContinuityHeldReason = "Existing-profile continuity is unavailable; local original facts are unverified." };
            else
            {
            reader = new(connection);
            var context = new RuleOriginalHistoryReviewContext(localKnown.DatabaseEpoch, localKnown.ObservedJournalHeadRevision,
                localKnown.Originals.Count, reader);
            review = await issuer.AcquireHistoryReviewAsync(context, cancellationToken);
            if (review is null || !ReferenceEquals(review.Issuer, issuer) || !ReferenceEquals(review.Context, context) ||
                !issuer.OwnsReviewLease(review)) throw new InvalidOperationException("Original history continuity read is held.");
            var verified = await review.ReadKnownHistoryAsync(cancellationToken);
            if (!issuer.OwnsReviewLease(review) || !verified.ContinuityVerified || !verified.CompleteLocalListing ||
                verified.DatabaseEpoch != localKnown.DatabaseEpoch || verified.ObservedJournalHeadRevision != localKnown.ObservedJournalHeadRevision ||
                verified.Originals.Count != localKnown.Originals.Count) throw new InvalidDataException("Original history readback is inconsistent.");
            foreach (var local in localKnown.Originals)
            {
                var exact = verified.Originals.Where(row => row.ExecutionId == local.ExecutionId).Take(2).ToArray();
                if (exact.Length != 1 || exact[0].ProfileFingerprint != local.ProfileFingerprint ||
                    exact[0].RequestFingerprint != local.RequestFingerprint || exact[0].RosterSha256 != local.RosterSha256 ||
                    exact[0].RosterFormatVersion != local.RosterFormatVersion || exact[0].Disposition != local.Disposition)
                    throw new InvalidDataException("Original history readback is inconsistent.");
            }
            known = verified; // Only the exact owned full read establishes this observation.
            }
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); first = reader?.FirstFailure ?? error; }
        finally
        {
            reader?.CloseAdmission(); first ??= reader?.FirstFailure;
            if (reader is not null) try { await reader.DisposeAsync(); } catch (Exception error) { first ??= error; }
            if (review is not null) try { await review.DisposeAsync(); } catch (Exception error) { first ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { first ??= error; }
            if (lifecycle is not null) try { lifecycleExecution?.Dispose(); lifecycleExecution = null; await lifecycle.DisposeAsync(); } catch (Exception error) { first ??= error; }
        }
        if (first is not null)
        {
            if (known is not null) throw new RuleOriginalHistoryReadKnownException(known with
            {
                // A known local/verified read is preserved with its actual read
                // classification. Later failure is separate from those facts.
                Failure = first,
                ContinuityHeldReason = known.ContinuityVerified ? "The complete continuity read matched; later retirement needs review."
                    : "Native or file continuity read is held; retained local original facts are unverified."
            }, first);
            ExceptionDispatchInfo.Capture(first).Throw();
        }
        return known!;
    }

    private sealed record OriginalHistoryRowIdentity(string Id, string Epoch, string Profile,
        string RequestHash, string RosterHash, int Format);

    private static async Task ReadLocalOriginalHistoryAsync(SqliteConnection connection,
        Action<RuleOriginalHistoryListing> retainActual, CancellationToken cancellationToken)
    {
        SqliteTransaction? transaction = null;
        Exception? first = null;
        try
        {
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, cancellationToken) ??
                throw new InvalidDataException("Original journal identity is unavailable.");
            var hasCaptures = await HasOriginalPreviewCaptureTableAsync(connection, transaction, cancellationToken);
            var count = await ReadBoundedOriginalJournalRowCountAsync(connection, transaction, hasCaptures, cancellationToken);
            if (count is null) throw new InvalidDataException("Complete original history exceeds its finite count.");
            var hasUndos = await HasOriginalUndoTableAsync(connection, transaction, cancellationToken);
            if (hasUndos && !hasCaptures) throw new InvalidDataException("Complete Undo history requires the earlier capture format.");
            var identities = await ReadBoundedOriginalHistoryIdentitiesAsync(connection, transaction, count.Value,
                hasCaptures, hasUndos, cancellationToken);
            var entries = new List<RuleOriginalHistoryEntry>(count.Value);
            foreach (var row in identities)
            {
                var expected = new RuleOriginalExecutionObservationRequest(row.Id, row.Profile, row.RequestHash,
                    row.RosterHash, identity.Epoch, 0);
                var observed = row.Format is 1 or 4
                    ? await ReadExactOriginalObservationAsync(connection, transaction, expected, identity.Epoch, identity.Head, cancellationToken)
                    : RuleOriginalExecutionCodec.IsPreviewCaptureFormat(row.Format) ? await ReadExactOriginalPreviewCaptureAsync(connection, transaction, expected, identity.Epoch, identity.Head, cancellationToken)
                    : await ReadExactOriginalUndoUnifiedAsync(connection, transaction, expected, identity.Epoch, identity.Head, cancellationToken);
                RuleOriginalHistoricalFacts? facts = null; RuleOriginalEncodedPreviewCapture? capture = null;
                if (row.Epoch == identity.Epoch)
                {
                    if (row.Format is 1 or 4) _ = RuleOriginalExecutionCodec.TryDecodeHistorical(expected, observed, out facts);
                    else if (RuleOriginalExecutionCodec.IsPreviewCaptureFormat(row.Format) && observed.RosterBytes is not null)
                        _ = RuleOriginalExecutionCodec.TryDecodePreviewCapture(observed.RosterBytes, row.RosterHash, out capture);
                }
                var disposition = row.Epoch != identity.Epoch ? RuleOriginalExecutionObservationDisposition.ForeignOriginal : observed.Disposition;
                if (facts is null && capture is null && observed.OriginalUndo is null && disposition is RuleOriginalExecutionObservationDisposition.OriginalHeld or
                    RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal or RuleOriginalExecutionObservationDisposition.OriginalCapturedNoEffect or
                    RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld or RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal)
                    disposition = RuleOriginalExecutionObservationDisposition.CorruptOriginal;
                entries.Add(new(row.Id, row.Profile, row.RequestHash, row.RosterHash, row.Format, row.Epoch,
                    disposition, facts, capture, observed.OriginalUndoHeldReason)
                    { OriginalUndo = observed.OriginalUndo, OriginalUndoMoves = observed.OriginalUndoMoves });
            }
            var candidate = new RuleOriginalHistoryListing(identity.Epoch, identity.Head, Array.AsReadOnly(entries.ToArray()),
                true, false, null, null, "Local SQL original facts have not been independently verified against continuity history.");
            await transaction.CommitAsync(cancellationToken);
            retainActual(candidate); // First operation after actual snapshot commit, before retirement.
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (transaction is not null) try { RetireProfileSqlResourceSynchronously(transaction); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
