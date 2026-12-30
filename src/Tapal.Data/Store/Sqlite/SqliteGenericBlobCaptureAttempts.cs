using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IGenericBlobCaptureAttemptStore
{
    private const int GenericCapturePolicyVersion = 1;

    public Task<GenericBlobCaptureClaimResult> ClaimGenericBlobCaptureAttemptAsync(
        GenericBlobPublicationIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!IsGenericObservationIdentity(identity.AccountId, 4096) ||
            !IsGenericObservationIdentity(identity.OperationId, 4096) ||
            !IsGenericObservationIdentity(identity.MessageId, 4096) || !Enum.IsDefined(identity.Kind) ||
            identity.RequestVersion != GenericBlobPublicationCapture.RequestVersion ||
            identity.RequestSha256 is null || !IsGenericObservationHex(identity.RequestSha256, 64))
            throw new ArgumentException("An exact supported generic publication identity is required.", nameof(identity));
        cancellationToken.ThrowIfCancellationRequested();
        return ClaimGenericBlobCaptureCoreAsync(identity with { }, cancellationToken);
    }

    public Task<GenericBlobCaptureAttemptObservation> ObserveGenericBlobCaptureAttemptAsync(
        string accountId, string operationId, CancellationToken cancellationToken)
    {
        if (!IsGenericObservationIdentity(accountId, 4096) || !IsGenericObservationIdentity(operationId, 4096))
            throw new ArgumentException("A bounded exact generic publication account and operation identity are required.");
        cancellationToken.ThrowIfCancellationRequested();
        return ObserveGenericBlobCaptureCoreAsync(accountId, operationId, cancellationToken);
    }

    private async Task<GenericBlobCaptureClaimResult> ClaimGenericBlobCaptureCoreAsync(
        GenericBlobPublicationIdentity identity, CancellationToken ct)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primary = null;
        GenericBlobCaptureClaimResult? acknowledged = null;
        try
        {
            lease = await AcquireOperationLeaseAsync(ct);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(ct);
            connection = await OpenConnectionAsync(ct);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            var original = await ReadGenericBlobCaptureAttemptAsync(connection, transaction,
                identity.AccountId, identity.OperationId, ct);
            if (original.Publication.Receipt is not { } receipt)
                return new(GenericBlobCaptureClaimKind.NotAdmitted, Reason: GenericBlobCaptureClaimReason.Unavailable);
            if (receipt.Identity != identity)
                return new(GenericBlobCaptureClaimKind.Conflict, Reason: GenericBlobCaptureClaimReason.IdentityConflict);
            // Retained history wins over terminal/currentness checks. Returning it
            // never renews the original invocation's one-shot admission.
            if (original.Attempt is not null)
                return new(GenericBlobCaptureClaimKind.Existing, original);
            if (original.CapturePolicyVersion != GenericCapturePolicyVersion)
                return new(GenericBlobCaptureClaimKind.NotAdmitted, original, GenericBlobCaptureClaimReason.PolicyMissing);
            if (receipt.State != GenericBlobPublicationState.Capturing)
                return new(GenericBlobCaptureClaimKind.NotAdmitted, original, GenericBlobCaptureClaimReason.NotCapturing);
            if (original.TargetIsCurrent != true)
                return new(GenericBlobCaptureClaimKind.NotAdmitted, original, GenericBlobCaptureClaimReason.TargetChanged);

            var details = original.Publication.Details ?? throw InvalidGenericObservation();
            var token = Guid.NewGuid().ToString("N");
            var claimedAt = DateTimeOffset.UtcNow;
            await GenericPreparationExecuteAsync(connection, transaction, """
                INSERT INTO generic_blob_capture_attempts(operation_id,account_id,message_id,request_sha256,
                    publication_token,target_witness_sha256,capture_policy_version,attempt_token,claimed_at_utc)
                VALUES($operation,$account,$message,$request,$publication,$witness,$policy,$attempt,$claimed);
                """, ct, ("$operation", identity.OperationId), ("$account", identity.AccountId),
                ("$message", identity.MessageId), ("$request", identity.RequestSha256),
                ("$publication", details.PublicationToken), ("$witness", details.Request.TargetWitnessSha256),
                ("$policy", GenericCapturePolicyVersion), ("$attempt", token), ("$claimed", FormatInstant(claimedAt)));
            var staged = await ReadGenericBlobCaptureAttemptAsync(connection, transaction,
                identity.AccountId, identity.OperationId, ct);
            var expected = new GenericBlobCaptureAttemptReceipt(identity, token, GenericCapturePolicyVersion, claimedAt);
            if (staged.Attempt != expected || staged.CapturePolicyVersion != GenericCapturePolicyVersion ||
                staged.TargetIsCurrent != true || staged.Publication.Receipt != receipt ||
                staged.Publication.Details != details)
                throw InvalidGenericObservation();
            var result = new GenericBlobCaptureClaimResult(GenericBlobCaptureClaimKind.Claimed, staged);
            await transaction.CommitAsync(ct);
            acknowledged = result; // No cleanup error may erase this returned commit acknowledgement.
            return result;
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally
        {
            Exception? cleanup = null;
            if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction); } catch (Exception error) { cleanup ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { cleanup ??= error; }
            if (lease is not null) try { leaseExecution?.Dispose(); leaseExecution = null; await lease.DisposeAsync(); } catch (Exception error) { cleanup ??= error; }
            // A thrown commit is uncertain: the next same-ID call can observe an
            // Existing attempt, but must never manufacture Claimed or consume bytes.
            if (primary is null && acknowledged is null && cleanup is not null) ExceptionDispatchInfo.Capture(cleanup).Throw();
        }
    }

    private async Task<GenericBlobCaptureAttemptObservation> ObserveGenericBlobCaptureCoreAsync(
        string accountId, string operationId, CancellationToken ct)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primary = null;
        try
        {
            lease = await AcquireOperationLeaseAsync(ct);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(ct);
            connection = await OpenConnectionAsync(ct);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            var observed = await ReadGenericBlobCaptureAttemptAsync(connection, transaction, accountId, operationId, ct);
            await transaction.CommitAsync(ct);
            return observed;
        }
        catch (Exception error) { primary = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        finally { await DisposeGenericObservationAsync(primary, transaction, connection, lease); }
    }

    private static async Task<GenericBlobCaptureAttemptObservation> ReadGenericBlobCaptureAttemptAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, string operationId,
        CancellationToken ct)
    {
        // The existing reader validates all original fields and global duplicate
        // operation IDs before any unscoped child row may be associated with them.
        var publication = await ReadGenericBlobPublicationAsync(connection, transaction, accountId, operationId, ct);
        if (publication.Receipt is not { } receipt)
        {
            if (await GenericObservationScalarAsync(connection,
                    "SELECT EXISTS(SELECT 1 FROM generic_blob_publications WHERE operation_id=$id);",
                    ct, transaction, ("$id", operationId)) == 0 &&
                await GenericObservationScalarAsync(connection, """
                    SELECT EXISTS(SELECT 1 FROM generic_blob_capture_attempts WHERE operation_id=$id)
                        OR EXISTS(SELECT 1 FROM generic_blob_target_admissions WHERE operation_id=$id);
                    """, ct, transaction, ("$id", operationId)) != 0)
                throw InvalidGenericObservation();
            return new(publication); // Scoped absence is not absence of files or permission to retry.
        }
        var details = publication.Details ?? throw InvalidGenericObservation();
        var encoding = await GenericObservationEncodingAsync(connection, transaction, ct);
        var policyRow = await GenericObservationRowAsync(connection, transaction, "generic_blob_publications",
            ["operation_id", "account_id"], ["capture_policy_version"], accountId, operationId, encoding, ct)
            ?? throw InvalidGenericObservation();
        if (policyRow.Text("operation_id") != operationId || policyRow.Text("account_id") != accountId)
            throw InvalidGenericObservation();
        var policy = policyRow.Number("capture_policy_version", 0, int.MaxValue);
        if (policy is not (0 or GenericCapturePolicyVersion))
            throw new NotSupportedException("The retained generic capture policy is unsupported.");
        var current = await ReadGenericTargetAdmissionAsync(connection, transaction, publication, ct);
        if (policy == GenericCapturePolicyVersion && current is null) throw InvalidGenericObservation();
        var row = await GenericObservationRowAsync(connection, transaction, "generic_blob_capture_attempts",
            ["operation_id", "account_id", "message_id", "request_sha256", "publication_token",
                "target_witness_sha256", "attempt_token", "claimed_at_utc"], ["capture_policy_version"],
            null, operationId, encoding, ct);
        GenericBlobCaptureAttemptReceipt? attempt = null;
        if (row is not null)
        {
            var token = row.Text("attempt_token");
            if (policy != GenericCapturePolicyVersion ||
                row.Number("capture_policy_version", 0, int.MaxValue) != GenericCapturePolicyVersion ||
                row.Text("operation_id") != operationId || row.Text("account_id") != accountId ||
                row.Text("message_id") != receipt.Identity.MessageId || row.Text("request_sha256") != receipt.Identity.RequestSha256 ||
                row.Text("publication_token") != details.PublicationToken ||
                row.Text("target_witness_sha256") != details.Request.TargetWitnessSha256 ||
                !IsGenericObservationHex(token, 32) || token == "00000000000000000000000000000000")
                throw InvalidGenericObservation();
            if (await GenericObservationScalarAsync(connection, """
                    SELECT EXISTS(SELECT 1 FROM generic_blob_capture_attempts
                        WHERE operation_id IS NOT $operation AND attempt_token=$token);
                    """, ct, transaction, ("$operation", operationId), ("$token", token)) != 0)
                throw InvalidGenericObservation();
            attempt = new(receipt.Identity, token, (int)policy, GenericObservationInstant(row.Text("claimed_at_utc")));
        }
        if (policy == GenericCapturePolicyVersion && attempt is null &&
            (details.Plan is not null || receipt.State is GenericBlobPublicationState.Sealed or GenericBlobPublicationState.Committed))
            throw InvalidGenericObservation();
        ct.ThrowIfCancellationRequested();
        return new(publication, (int)policy, attempt, current);
    }
}
