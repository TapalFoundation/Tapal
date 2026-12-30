using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<DraftPublicationAbandonmentResult> AbandonDraftPublicationAsync(
        QueuedMailOperation original, string draftFolderId, CancellationToken cancellationToken)
    {
        // Capture before the first await, exactly as publication does. Caller
        // buffers cannot alter the request whose retained history is cancelled.
        var captured = CaptureDraftPayload(original, draftFolderId, cancellationToken);
        try { return AbandonCapturedDraftPublicationAsync(captured, null, cancellationToken); }
        catch { captured.Dispose(); throw; }
    }

    public Task<DraftPublicationAbandonmentResult> AbandonDraftPublicationAsync(
        QueuedMailOperation original, string draftFolderId,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationAbandonmentResult>(new InvalidOperationException(
            "A general selected-account admission cannot mint an original draft fence."));

    public Task<DraftPublicationAbandonmentResult> AbandonDraftPublicationAsync(
        QueuedMailOperation original, string draftFolderId,
        IDraftPublicationCreationAdmission admission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        var captured = CaptureDraftPayload(original, draftFolderId, cancellationToken);
        try { return AbandonCapturedDraftPublicationAsync(captured, admission, cancellationToken); }
        catch { captured.Dispose(); throw; }
    }

    private async Task<DraftPublicationAbandonmentResult> AbandonCapturedDraftPublicationAsync(
        OwnedDraftPayload captured, IDraftPublicationCreationAdmission? admission, CancellationToken ct)
    {
        IDisposable? retainedWriter = null;
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primaryFailure = null;
        DraftPublicationAbandonmentResult? acknowledged = null;
        try
        {
            var operation = captured.Operation;
            if (admission is not null)
            {
                var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
                    throw new InvalidOperationException("This mail store has no bound queue identity issuer.");
                retainedWriter = issuer.RetainDraftOperation(admission, operation.AccountId,
                    operation.Id, operation.MessageId!);
                if (admission.Identity != operation.CreationIdentity ||
                    admission.OperationId != operation.Id || admission.MessageId != operation.MessageId)
                    throw new InvalidOperationException("The live draft cancellation admission differs from the original operation.");
            }
            var fingerprint = ComputeDraftPublicationFingerprint(captured, ct);
            var identity = new DraftPublicationIdentity(operation.AccountId, operation.Id,
                operation.MessageId!, captured.FolderId, fingerprint.Version, fingerprint.Sha256);
            lease = await AcquireOperationLeaseAsync(ct);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(ct);
            connection = await OpenConnectionAsync(ct);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));

            var prior = await ReadDraftPublicationInTransactionAsync(connection, transaction,
                operation.AccountId, operation.Id, ct);
            if (prior is null)
            {
                var fence = await ReadDraftPreparationCancellationAsync(connection, transaction,
                    operation.AccountId, operation.Id, ct);
                if (fence is not null)
                {
                    await RequireExclusiveDraftCancellationHistoryAsync(connection, transaction, fence.Identity,
                        journalObserved: false, ct);
                    acknowledged = ExactDraftPreparationCancellation(fence, identity, captured, fingerprint)
                        ? new(DraftPublicationAbandonmentKind.Prevented, identity, DraftPublicationReason.Cancelled)
                        : new(DraftPublicationAbandonmentKind.Conflict, identity, DraftPublicationReason.PlanMismatch);
                    return acknowledged;
                }
                // The account-scoped readers never disclose another account's
                // retained record. An identity collision is still a refusal.
                var collision = await ScalarAsync<long>(connection,
                    """
                    SELECT EXISTS(SELECT 1 FROM draft_publications
                        WHERE operation_id = $id OR message_id = $message)
                        OR EXISTS(SELECT 1 FROM draft_preparation_cancellations
                        WHERE operation_id = $id OR message_id = $message);
                    """, ct, transaction, ("$id", operation.Id), ("$message", operation.MessageId)) != 0;
                if (collision)
                {
                    acknowledged = new(DraftPublicationAbandonmentKind.Conflict, identity, DraftPublicationReason.PlanMismatch);
                    return acknowledged;
                }

                // A legacy/unjournaled association can still represent real
                // work. No pre-preparation fence is minted over such evidence.
                var occupied = await InspectDraftPublicationFreshnessAsync(connection, transaction,
                    captured, [], null, ct, identityOnly: true);
                if (occupied is not null)
                {
                    acknowledged = new(DraftPublicationAbandonmentKind.NotObserved, identity);
                    return acknowledged;
                }
                // A fresh cancellation fence is also retained identity evidence.
                // A recovered typed claim cannot recreate its original private selector.
                if (retainedWriter is null)
                {
                    acknowledged = new(DraftPublicationAbandonmentKind.NotObserved, identity);
                    return acknowledged;
                }
                await RequireQueueCreationIdentityForInsertAsync(connection, transaction, operation, ct);
                var cancelledAt = DateTimeOffset.UtcNow;
                await InsertDraftPreparationCancellationAsync(connection, transaction,
                    captured, fingerprint, cancelledAt, ct);
                var terminalFence = await ReadDraftPreparationCancellationAsync(connection, transaction,
                    operation.AccountId, operation.Id, ct);
                if (terminalFence is null || !terminalFence.CancelledAt.EqualsExact(cancelledAt) ||
                    !ExactDraftPreparationCancellation(terminalFence, identity, captured, fingerprint))
                    throw InvalidDraftPublicationCommand();
                var prevented = new DraftPublicationAbandonmentResult(DraftPublicationAbandonmentKind.Prevented,
                    identity, DraftPublicationReason.Cancelled);
                await transaction.CommitAsync(ct);
                acknowledged = prevented;
                return prevented;
            }

            // Shared publication validation checks the complete exact request,
            // redundant header fields and every retained-token attachment plan.
            // Corrupt or unsupported evidence throws; it is never absence.
            await RequireExclusiveDraftCancellationHistoryAsync(connection, transaction, prior.Identity,
                journalObserved: true, ct);
            var observed = ExistingDraftPublicationResult(prior, identity, captured, fingerprint, ct);
            if (observed.Kind != DraftPublicationWriteKind.Pending)
            {
                acknowledged = observed.Kind switch
                {
                    DraftPublicationWriteKind.AlreadyCommitted => new(DraftPublicationAbandonmentKind.AlreadyCommitted, identity),
                    DraftPublicationWriteKind.Held => new(DraftPublicationAbandonmentKind.Held, identity, observed.Reason),
                    DraftPublicationWriteKind.Conflict => new(DraftPublicationAbandonmentKind.Conflict, identity, observed.Reason),
                    _ => throw InvalidDraftPublicationCommand()
                };
                return acknowledged;
            }

            // Retained history is sufficient for abandonment even if its scope
            // witness is stale or its live account/folder/message is gone. This
            // does not infer that another worker has stopped, or delete files.
            await FinishDraftPublicationAsync(connection, transaction, identity, DraftPublicationReason.Cancelled, ct);
            var terminal = await ReadDraftPublicationInTransactionAsync(connection, transaction,
                operation.AccountId, operation.Id, ct);
            if (terminal is null || terminal.Kind != DraftPublicationObservationKind.Held || terminal.IsCurrent ||
                terminal.HoldReason != DraftPublicationReason.Cancelled ||
                terminal.PublicationToken != prior.PublicationToken || terminal.Scope != prior.Scope ||
                !terminal.PreparedAt.EqualsExact(prior.PreparedAt))
                throw InvalidDraftPublicationCommand();
            var verified = ExistingDraftPublicationResult(terminal, identity, captured, fingerprint, ct);
            if (verified.Kind != DraftPublicationWriteKind.Held || verified.Reason != DraftPublicationReason.Cancelled)
                throw InvalidDraftPublicationCommand();

            var staged = new DraftPublicationAbandonmentResult(DraftPublicationAbandonmentKind.Cancelled,
                identity, DraftPublicationReason.Cancelled);
            await transaction.CommitAsync(ct);
            // A commit exception remains uncertain. Acknowledgement precedes
            // cleanup only after CommitAsync has successfully returned.
            acknowledged = staged;
            return staged;
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); primaryFailure = error; throw; }
        finally
        {
            Exception? cleanupFailure = null;
            if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction); } catch (Exception error) { cleanupFailure ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { cleanupFailure ??= error; }
            if (lease is not null) try { leaseExecution?.Dispose(); leaseExecution = null; await lease.DisposeAsync(); } catch (Exception error) { cleanupFailure ??= error; }
            try { captured.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
            if (retainedWriter is not null) try { retainedWriter.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
            if (primaryFailure is null && cleanupFailure is not null)
            {
                if (acknowledged is not null)
                    throw new DraftPublicationAbandonmentAcknowledgedException(acknowledged, cleanupFailure);
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }
}
