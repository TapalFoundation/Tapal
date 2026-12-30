using Microsoft.Data.Sqlite;
using System.Text;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IClaimedOperationReplayAdmissionStore
{
    private static readonly UTF8Encoding StrictReplayPayloadEncoding = new(false, true);

    public async Task<bool> AdmitClaimedOperationReplayAsync(
        QueuedMailOperation operation, string leaseOwner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        cancellationToken.ThrowIfCancellationRequested();
        if (operation.Id is null || operation.Id.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(operation.Id) ||
            operation.AccountId is null || operation.AccountId.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(operation.AccountId) ||
            operation.MessageId?.Length > MaximumQueueReferenceCharacters ||
            operation.SerializedPayload is null ||
            operation.SerializedPayload.Length > MaximumQueuedOutboundPayloadBytes ||
            leaseOwner.Length > MaximumQueueReferenceCharacters ||
            operation.ReplayLeaseExpiresAt is null || operation.LastAttemptAt is null ||
            !string.Equals(operation.QueueStatus, "processing", StringComparison.Ordinal) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(operation.AccountId))
            return false;
        // The provider callback receives this exact typed claim. A current
        // stored row alone cannot authorize an injected claim for another
        // saved principal within the same account lifetime.
        if (operation.CreationIdentity is not { } creationIdentity) return false;
        try { RequireQueueCreationIdentityShape(creationIdentity, operation.AccountId); }
        catch (InvalidOperationException) { return false; }
        // Count without allocating a UTF-8 byte array. Invalid UTF-16 cannot
        // be rebound as a different SQLite text value for provider dispatch.
        int payloadBytes;
        try
        {
            payloadBytes = StrictReplayPayloadEncoding.GetByteCount(operation.SerializedPayload);
            if (payloadBytes > MaximumQueuedOutboundPayloadBytes)
                return false;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }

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
                    var targetAdmitted = await AdmitClaimedOperationReplayCoreAsync(
                        connection, transaction, operation, leaseOwner, payloadBytes, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return targetAdmitted;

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

    private static async Task<bool> AdmitClaimedOperationReplayCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, QueuedMailOperation operation, string leaseOwner,
        int payloadBytes, CancellationToken cancellationToken, CompletionFlight? preclaimOwner=null)
    {
        if(operation.RulesOriginFormat is not (0 or 4))return false;
        if(operation.RulesOriginFormat==4)
        {
            if(preclaimOwner is { } pending)
            {
                // Only the actual original claim transaction can supply this
                // private flight/candidate. No Current/Claim is forged before ACK.
                pending.Store.RequireCompletion(pending,false);
                if(completionSqlFaultScope.Value is not { } scope || !ReferenceEquals(scope.Owner,pending) ||
                    !ReferenceEquals(pending.PreclaimCandidate,operation) || pending.Claim is not null ||
                    pending.PendingClaim is not null || pending.ClaimSnapshotCommitted || pending.BodyStarted ||
                    pending.ProviderStarted || pending.FutureExecutionId is null || pending.FutureDocumentOperation is null ||
                    operation.Id!="rules-"+pending.FutureExecutionId+"-000-0000" || operation.AccountId!=pending.AccountId ||
                    operation.Kind!=MessageOperationKind.Move || operation.AttemptCount!=0)return false;
            }
            else if(OperationReplayCompletionFlight.Current is not CompletionContext actual ||
                !ReferenceEquals(actual.Claim,operation) || actual.Owner.FutureExecutionId is null ||
                actual.Owner.FutureDocumentOperation is null || !ReferenceEquals(actual.Owner.Store,actual.Store))return false;
        }
        var creationIdentity = operation.CreationIdentity ?? throw CompletionHeld();
        if (operation.ReplayLeaseExpiresAt is not { } replayLeaseExpiresAt ||
            operation.LastAttemptAt is not { } lastAttemptAt) return false;
        // Capture now after obtaining the writer lock; a caller timestamp could
        // become stale during lock wait. This transaction joins row, lease and
        // actual message-owner checks in one SQLite observation.
        var checkedAt = DateTimeOffset.UtcNow;
        if (replayLeaseExpiresAt <= checkedAt)
            return false;
        var admitted = await ScalarAsync<long>(connection, $"""
            SELECT EXISTS(SELECT 1 FROM operation_queue AS claim
                WHERE claim.id = $id COLLATE BINARY
                  AND claim.account_id = $accountId COLLATE BINARY
                  AND claim.account_id <> $reservedAccount COLLATE BINARY
                  AND claim.kind = $kind COLLATE BINARY
                  AND typeof(claim.payload) = 'text'
                  AND length(CAST(claim.payload AS BLOB)) <= $maximumPayloadBytes
                  AND claim.payload = $payload COLLATE BINARY
                  AND claim.status = 'processing' AND claim.rules_origin_format=$rulesOrigin
                  AND ({ClaimedQueueCreationWitnessSql})
                  AND ({QueueCreationIdentityExactMatchSql})
                  AND claim.lease_owner = $leaseOwner COLLATE BINARY
                  AND claim.lease_expires_at_utc = $expectedLeaseExpires COLLATE BINARY
                  AND claim.lease_expires_at_utc > $checkedAt COLLATE BINARY
                  AND claim.created_at_utc = $createdAt COLLATE BINARY
                  AND claim.attempt_count = $attemptCount
                  AND claim.last_attempt_at_utc = $lastAttemptAt COLLATE BINARY
                  AND ((claim.message_id IS NULL AND $messageId IS NULL) OR
                       (claim.message_id = $messageId COLLATE BINARY AND EXISTS(
                           SELECT 1 FROM messages AS actual
                           WHERE actual.id = claim.message_id COLLATE BINARY
                             AND actual.account_id = claim.account_id COLLATE BINARY
                             AND actual.account_id <> $reservedAccount COLLATE BINARY))));
            """, cancellationToken, transaction,
            ("$id", operation.Id),("$rulesOrigin",operation.RulesOriginFormat),
            ("$accountId", operation.AccountId),
            ("$reservedAccount", LegacySampleMailboxIdentity.AccountId),
            ("$kind", operation.Kind.ToString()),
            ("$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes),
            ("$payload", operation.SerializedPayload),
            ("$leaseOwner", leaseOwner),
            ("$expectedLeaseExpires", FormatInstant(replayLeaseExpiresAt)),
            ("$checkedAt", FormatInstant(checkedAt)),
            ("$createdAt", FormatInstant(operation.CreatedAt)),
            ("$attemptCount", operation.AttemptCount),
            ("$lastAttemptAt", FormatInstant(lastAttemptAt)),
            ("$messageId", operation.MessageId),
            ("$creationIncarnationId", creationIdentity.AccountIncarnationId),
            ("$creationProviderKind", creationIdentity.ProviderKind.ToString()),
            ("$creationPrimaryAddress", creationIdentity.PrimaryAddress),
            ("$creationPrincipalIssuer", creationIdentity.PrincipalIssuer),
            ("$creationPrincipalSubject", creationIdentity.PrincipalSubject),
            ("$creationPrincipalTenantId", creationIdentity.PrincipalTenantId),
            ("$creationImapWriterGeneration", creationIdentity.ImapWriterGeneration),
            ("$creationImapAuthorityDigest", creationIdentity.ImapAuthorityDigest));
        // The durable claim proves the lease and local owner. A message action
        // must additionally prove that its immutable provider target names
        // that very item before the callback can issue a provider request.
        var targetAdmitted = admitted == 1 &&
            (operation.Kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft ||
             await AdmitClaimedProviderItemTargetAsync(
                 connection, transaction, operation, payloadBytes, cancellationToken));
        return targetAdmitted;
    }

}
