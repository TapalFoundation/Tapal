using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed class CompletionSqlFaultScope(CompletionFlight owner)
    {
        internal readonly CompletionFlight Owner = owner;
        internal readonly ClaimedProviderDiagnosticFaultScope Diagnostics = new(owner.Record, owner.RecordRetirement);
        internal SqliteConnection? Connection;
    }
    private static readonly AsyncLocal<CompletionSqlFaultScope?> completionSqlFaultScope = new();
    private static ClaimedProviderDiagnosticFaultScope? CompletionSqlDiagnostics(SqliteConnection connection)
    {
        var scope = completionSqlFaultScope.Value;
        return scope is not null && ReferenceEquals(scope.Connection, connection) ? scope.Diagnostics : null;
    }
    private static IAsyncDisposable RetireCompletionSqlResource(SqliteConnection connection, IAsyncDisposable resource)
    {
        var loan = RetainActualProfileSqlResource(resource);
        var physical = loan is null ? resource : new ProfileSqlResourceRetirement<IAsyncDisposable>(resource, loan);
        return CompletionSqlDiagnostics(connection)?.Wrap(physical) ?? physical;
    }
    private static void RecordCompletionSqlBodyFailure(SqliteConnection connection, Exception error)
    {
        ProfileMutationDomain.RecordCurrentBodyFailure(error);
            CompletionSqlDiagnostics(connection)?.RecordBodyFailure(error);
    }
        private static void RecordCompletionSqlRetirementFailure(SqliteConnection connection, Exception error) =>
        CompletionSqlDiagnostics(connection)?.RecordRetirementFailure(error);

    private async Task ClaimCompletionAsync(CompletionFlight owner)
    {
        await RunCompletionPhysicalAsync(owner, async (connection, transaction) =>
        {
            lock (sourceSnapshotGate)
            lock (selectedInitializationFlightGate)
                if (sourceStoreClosing || selectedInitializationClosing) throw CompletionHeld();
            // An actual reserved child can be visible before its original
            // finalizer full return seals the manifest. Defer BEFORE claiming
            // or provider entry; never wait while holding this transaction.
            if(owner.CompletionCapture is { } capture &&
                await DeferUnsealedCompletionEvidenceAsync(connection,transaction,capture,owner.AccountId).ConfigureAwait(false))
            {owner.PendingClaim=null;return true;}
            var now=DateTimeOffset.UtcNow;
            var claims=await ClaimPendingOperationsCoreAsync(connection, transaction, owner.AccountId, 1,
                owner.LeaseOwner, now, now+owner.Options.Duration, true, CancellationToken.None,
                owner.FutureExecutionId is null?null:"rules-"+owner.FutureExecutionId+"-000-0000").ConfigureAwait(false);
            var claim=claims.SingleOrDefault();
            if (claim is not null)
            {
                owner.PreclaimCandidate=claim; // Exact returned candidate, not PendingClaim or known Claim.
                try
                {
                    RequireNoLiveSubscriptionReadPredecessor(claim);
                    var bytes=StrictReplayPayloadEncoding.GetByteCount(claim.SerializedPayload);
                    if (bytes > MaximumQueuedOutboundPayloadBytes || claim.CreationIdentity is null ||
                        !await AdmitClaimedOperationReplayCoreAsync(connection, transaction, claim, owner.LeaseOwner,
                            bytes, CancellationToken.None,owner).ConfigureAwait(false)) throw CompletionHeld();
                    if(OperationReplayRecovery.IsSubscriptionRead(claim))
                        await ReserveSubscriptionReadCompletionWorkingAsync(connection,transaction,owner,claim,bytes).ConfigureAwait(false);
                    else if (RequiresSubscriptionReadPrerequisite(claim))
                        await ReserveSubscriptionReadPrerequisiteAsync(connection, transaction, owner, claim, bytes).ConfigureAwait(false);
                    if(owner.CompletionCapture is not null)
                        CaptureCompletionEvidenceOrigin(owner,claim);
                }
                finally { owner.PreclaimCandidate=null; }
            }
            // Merely read/materialized data are not a committed processing claim.
            owner.PendingClaim=claim;
            return true;
        }, _ =>
        {
            // Actual commit first-known assignment; no allocation/callback here.
            owner.Claim=owner.PendingClaim; owner.PendingClaim=null; owner.ClaimSnapshotCommitted=true;
        }, async connection =>
        {
            lock (sourceSnapshotGate)
            lock (selectedInitializationFlightGate)
                if (sourceStoreClosing || selectedInitializationClosing) throw CompletionHeld();
            var now=DateTimeOffset.UtcNow;
            await QuarantineExpiredUncertainOperationsAsync(connection, owner.AccountId, now, CancellationToken.None).ConfigureAwait(false);
            await RecoverExpiredIdempotentOperationsAsync(connection, owner.AccountId, now, CancellationToken.None).ConfigureAwait(false);
            await QuarantineOversizedPendingOutboundOperationsAsync(connection, owner.AccountId, now, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);
        lock (completionGate)
        {
            if (owner.Claim is not null)
            {
                var used=owner.SubscriptionReadPrerequisite?.RequiredCredit ?? owner.SubscriptionReadWorking?.Bound.RequiredFlightCredit ??
                    checked(StrictReplayPayloadEncoding.GetByteCount(owner.Claim.SerializedPayload)+
                        (owner.Claim.SubscriptionCurrentActions is null?0:SubscriptionActionRetainedWorkingCredit));
                if(used>owner.Credit)throw CompletionHeld();
                completionPayloadCredit-=owner.Credit-used; owner.Credit=used;
            }
        }
    }

    private Task<bool> StartCompletionCommand(CompletionFlight owner, string disposition, string? reason,
        DateTimeOffset at, DateTimeOffset? expires=null, RemoteMessageLocation? destination=null,
        string? destinationPath=null)
    {
        RequireCompletion(owner);
        if (disposition=="completed" && !(owner.ProviderStarted &&
            (owner.Observation is ClaimedProviderObservation.Acknowledged or ClaimedProviderObservation.RecoveredApplied or ClaimedProviderObservation.LocalNoAction ||
             (owner.ActualProviderFailure is ProviderMessageNotFoundException &&
              !OperationReplayRecovery.RequiresManualReview(owner.Claim!.Kind) && OperationReplayRecovery.MissingMessageSatisfiesOperation(owner.Claim)))))
            throw CompletionHeld();
        if (disposition=="move" && (!owner.HasMoveResponse || owner.MoveDestination!=destination ||
            owner.MoveSourceUidValidity==0 || owner.MoveDestinationUidValidity!=destination?.UidValidity)) throw CompletionHeld();
        if (disposition=="abort" && !owner.MoveNotStarted) throw CompletionHeld();
        // A real known ACK cannot become a fresh pending retry because a later
        // provider/attachment/terminal step failed. Retain it for explicit review.
        if (disposition=="pending" && owner.Observation is ClaimedProviderObservation.Acknowledged or
            ClaimedProviderObservation.RecoveredApplied or ClaimedProviderObservation.LocalNoAction or ClaimedProviderObservation.MoveResponse)
            disposition="review_required";
        if(disposition=="pending" && owner.Claim?.RulesOriginFormat==4)disposition="review_required";
        if (owner.Claim is null || reason?.Length > MaximumQueueDiagnosticCharacters ||
            ((disposition is "pending" or "review_required" or "conflict" or "abort") && string.IsNullOrWhiteSpace(reason)))
            throw CompletionHeld();
        var start=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (completionGate)
        {
            if (owner.TerminalCommitted || owner.Settled) throw CompletionHeld();
            if (disposition=="renew" && (!owner.ProviderStarted || owner.ActualProvider is not { IsCompleted: false }))
                throw CompletionHeld();
            if (owner.ActualCommand is { IsCompleted: false } active)
            {
                if (owner.OtherCommand is { IsCompleted: false }) throw CompletionHeld();
                owner.OtherCommand=active;
            }
            var actual=RunAsync(); owner.ActualCommand=actual; start.TrySetResult(true); return actual;
        }
        async Task<bool> RunAsync()
        {
            await start.Task.ConfigureAwait(false);
            await owner.Commands.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                RequireCompletion(owner);
                if (owner.TerminalCommitted) return false;
                bool changed=false;
                await RunCompletionPhysicalAsync(owner, async (connection, transaction) =>
                {
                    if (!await RequireExactCompletionClaimAsync(connection, transaction, owner,
                        disposition is "review_required" or "abort").ConfigureAwait(false)) return false;
                    var claim=owner.Claim!;
                    var affected=disposition switch
                    {
                        "renew" => await RenewClaimedOperationLeaseCoreAsync(connection, transaction, claim.Id,
                            owner.LeaseOwner, at, expires ?? throw CompletionHeld(), CancellationToken.None).ConfigureAwait(false),
                        "completed" => await MarkClaimedOperationCompletedCoreAsync(connection, transaction,
                            claim.Id, owner.LeaseOwner, at, CancellationToken.None).ConfigureAwait(false),
                        "pending" => await MarkClaimedOperationFailedCoreAsync(connection, transaction,
                            claim, owner.LeaseOwner, reason!, at, CancellationToken.None).ConfigureAwait(false),
                        "review_required" => await MarkClaimedOperationRequiresReviewCoreAsync(connection, transaction,
                            claim.Id, owner.LeaseOwner, reason!, at, CancellationToken.None).ConfigureAwait(false),
                        "conflict" => await MarkClaimedOperationConflictCoreAsync(connection, transaction,
                            claim.Id, owner.LeaseOwner, reason!, at, CancellationToken.None).ConfigureAwait(false),
                        "move" => await CompleteClaimedProviderMoveCoreAsync(connection, transaction, claim,
                            owner.LeaseOwner, destination ?? throw CompletionHeld(), at, CancellationToken.None).ConfigureAwait(false),
                        "abort" => await AbortClaimedProviderMoveCoreAsync(connection, transaction, claim,
                            owner.LeaseOwner, destination ?? throw CompletionHeld(), destinationPath!, reason!, at, CancellationToken.None).ConfigureAwait(false),
                        _ => throw CompletionHeld()
                    };
                    if(affected && OperationReplayRecovery.IsSubscriptionRead(claim) && disposition!="renew")
                        await SetSubscriptionReadClaimedTerminalAsync(connection,transaction,owner,disposition).ConfigureAwait(false);
                    if(affected && claim.RulesOriginFormat==4 && disposition!="renew")
                        await SetFutureClaimedTerminalAsync(connection,transaction,owner,disposition).ConfigureAwait(false);
                    return affected;
                }, committed =>
                {
                    // Commit truth is stored BEFORE transaction/connection/life
                    // retirement, and remains known even if any cleanup faults.
                    changed=committed;
                    if (!committed) return;
                    if (disposition=="renew") { owner.ExpectedExpires=expires; owner.FirstRenewedExpires ??= expires; }
                    else { owner.TerminalDisposition=disposition; owner.TerminalCommitted=true; }
                }).ConfigureAwait(false);
                return changed;
            }
            catch (Exception error) { owner.Record(error); throw; }
            finally { owner.Commands.Release(); }
        }
    }

    private async Task<bool> RequireExactCompletionClaimAsync(SqliteConnection connection,
        SqliteTransaction transaction, CompletionFlight owner, bool hold)
    {
        var claim=owner.Claim!;
        var command=CreateCommand(connection, $"""
            SELECT EXISTS(SELECT 1 FROM operation_queue
            WHERE id=$id COLLATE BINARY AND account_id=$accountId COLLATE BINARY
              AND kind=$kind COLLATE BINARY AND message_id IS $messageId
              AND created_at_utc=$createdAt COLLATE BINARY AND attempt_count=$attemptCount
              AND last_attempt_at_utc=$lastAttemptAt COLLATE BINARY
              AND typeof(payload)='text' AND length(CAST(payload AS BLOB))<=$maximumPayloadBytes
              AND payload=$payload COLLATE BINARY AND rules_origin_format=$rulesOrigin AND status='processing'
              AND lease_owner=$leaseOwner COLLATE BINARY AND lease_expires_at_utc=$expires COLLATE BINARY
              AND ({QueueCreationIdentityExactMatchSql})
              AND ({(hold ? QueueReviewHoldOwnerSql : OrdinaryQueueOwnerSql)})
              {(hold ? "" : "AND lease_expires_at_utc > $checkedAt COLLATE BINARY AND ("+OrdinaryQueueCreationWitnessSql+")")});
            """, transaction);
        await using var commandRetirementScope = RetireCompletionSqlResource(connection, command);
        try
        {
            AddParameter(command, "$id", claim.Id);
            AddParameter(command, "$accountId", claim.AccountId);
            AddParameter(command, "$rulesOrigin", claim.RulesOriginFormat);
            AddParameter(command, "$kind", claim.Kind.ToString());
            AddParameter(command, "$messageId", claim.MessageId);
            AddParameter(command, "$createdAt", FormatInstant(claim.CreatedAt));
            AddParameter(command, "$attemptCount", claim.AttemptCount);
            AddParameter(command, "$lastAttemptAt", FormatInstant(claim.LastAttemptAt!.Value));
            AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
            AddParameter(command, "$payload", claim.SerializedPayload);
            AddParameter(command, "$leaseOwner", owner.LeaseOwner);
            AddParameter(command, "$expires", FormatInstant(owner.ExpectedExpires ?? claim.ReplayLeaseExpiresAt!.Value));
            AddParameter(command, "$checkedAt", FormatInstant(DateTimeOffset.UtcNow));
            AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
            AddQueueCreationIdentityParameters(command, claim.CreationIdentity);
            return Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false)) == 1;
        }
        catch (Exception diagnosticError)
        {
            RecordCompletionSqlBodyFailure(connection, diagnosticError);
            throw;
        }
    }

    private async Task RunCompletionPhysicalAsync(CompletionFlight owner,
        Func<SqliteConnection, SqliteTransaction, Task<bool>> body, Action<bool> knownCommit,
        Func<SqliteConnection,Task>? beforeTransaction=null)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? lifeExecution = null; ProfileOwnedDatabaseLease? life=null; SqliteConnection? connection=null; SqliteTransaction? transaction=null;
        Exception? first=null;
        var priorDiagnostic = completionSqlFaultScope.Value;
        var diagnostic = new CompletionSqlFaultScope(owner);
        completionSqlFaultScope.Value = diagnostic;
        try
        {
            RequirePhysicalCompletionPurpose(owner);
            life=await AcquireOperationLeaseAsync(CancellationToken.None).ConfigureAwait(false);
            lifeExecution = life.EnterExecution();
            RequirePhysicalCompletionPurpose(owner);
            // Existing encrypted selected database/key/epoch, no initializer,
            // Ready bypass, new DB, imported owner, or lifecycle across network.
            connection=await OpenConnectionAsync(CancellationToken.None,owner.Record,owner.RecordRetirement).ConfigureAwait(false);
            diagnostic.Diagnostics.ThrowIfFailed();
            RequirePhysicalCompletionPurpose(owner);
            if (beforeTransaction is not null) await beforeTransaction(connection).ConfigureAwait(false);
            transaction=AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred:false));
            var changed=await body(connection,transaction).ConfigureAwait(false);
            RequirePhysicalCompletionPurpose(owner);
            diagnostic.Diagnostics.ThrowIfFailed();
            if (owner.Claim is null && owner.PendingClaim is not null) owner.ClaimCommitAttempted=true;
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            knownCommit(changed);
        }
        catch (Exception error) { first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error); owner.Record(error); }
        finally
        {
            if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false); } catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection).ConfigureAwait(false); } catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
            if (life is not null) try { lifeExecution?.Dispose(); lifeExecution = null; await life.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
            completionSqlFaultScope.Value = priorDiagnostic;
        }
        if (owner.HistoryRemoval is { } history && owner.RetirementFailure is null)
            history.SqlRetired=true; // SAME original resource finally completed.
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private void RequirePhysicalCompletionPurpose(CompletionFlight owner)
    {
        if (owner.HistoryRemoval is not null) RequireHistoryRemoval(owner);
        else RequireCompletion(owner,false);
    }
    private async Task ReadHistoryRemovalQueueAsync(CompletionFlight owner)
    {
        var history=owner.HistoryRemoval ?? throw CompletionHeld();
        await RunCompletionPhysicalAsync(owner,async (connection,transaction) =>
        {
            var command=CreateCommand(connection,$"""
                SELECT {HeldSendProjection} FROM operation_queue
                WHERE id=$id COLLATE BINARY AND account_id=$accountId COLLATE BINARY
                  AND kind='Send' AND status IN ('completed','cancelled')
                  AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
                  AND ({QueueCreationIdentityExactMatchSql})
                  AND EXISTS(SELECT 1 FROM accounts a WHERE a.id=operation_queue.account_id COLLATE BINARY
                    AND a.account_incarnation_id=$creationIncarnationId COLLATE BINARY
                    AND a.provider_kind=$creationProviderKind COLLATE BINARY
                    AND a.primary_address=$creationPrimaryAddress COLLATE BINARY
                    AND typeof(a.is_enabled)='integer' AND a.is_enabled IN (0,1))
                  AND NOT EXISTS(SELECT 1 FROM account_removal_intents r
                    WHERE r.account_id=operation_queue.account_id COLLATE BINARY)
                  AND NOT EXISTS(SELECT 1 FROM restored_account_reservations r
                    WHERE r.account_id=operation_queue.account_id COLLATE BINARY);
                """,transaction);
            await using var retainedCommand=RetainProfileSqlResource(command);
            try
            {
                AddParameter(command,"$id",history.Original.OperationId);
                AddParameter(command,"$accountId",owner.AccountId);
                AddParameter(command,"$maximumPayloadBytes",MaximumQueuedOutboundPayloadBytes);
                AddQueueCreationIdentityParameters(command,history.Original.CreationIdentity);
                var reader=await AcquireProfileSqlPhysicalResourceAsync(async ()=>
                    await command.ExecuteReaderAsync(owner.Cancellation).ConfigureAwait(false));
                await using var retainedReader=RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(owner.Cancellation).ConfigureAwait(false)) return false;
                    var actual=ReadQueuedOperation(reader);
                    if (await reader.ReadAsync(owner.Cancellation).ConfigureAwait(false) ||
                        !TrackedSendHistoryRemovalPolicy.MatchesQueue(history.Original,actual)) return false;
                    var witness=TrackedSendOperationPayloads.CaptureWitness(actual,MailProviderKind.MicrosoftGraph,owner.Cancellation);
                    if (witness.CorrelationId!=history.Original.CorrelationId ||
                        witness.Utf8Length!=history.Original.RequestUtf8Length || witness.Sha256!=history.Original.RequestSha256) return false;
                    history.Payload=witness;
                    return true;
                }
                catch (Exception error) { retainedReader.RecordBodyFailure(error); owner.Record(error); throw; }
            }
            catch (Exception error) { retainedCommand.RecordBodyFailure(error); owner.Record(error); throw; }
        },matched=>history.SqlMatched=matched).ConfigureAwait(false);
        lock (completionGate)
        {
            var used = history.Payload is null ? 0L : 4096L;
            if (used > owner.Credit) throw CompletionHeld();
            completionPayloadCredit -= owner.Credit - used;
            owner.Credit = used;
        }
    }
}


// Diagnostic data only. This type cannot install a private completion scope,
// admit SQL, change readiness, or issue a claim/effect receipt.
internal sealed class ClaimedProviderDiagnosticFaultScope(Action<Exception> body, Action<Exception> retirement)
{
    private Exception? firstBodyFailure, firstRetirementFailure;
    internal void RecordBodyFailure(Exception error)
    {
        Interlocked.CompareExchange(ref firstBodyFailure, error, null);
        body(error);
    }
    internal void RecordRetirementFailure(Exception error)
    {
        Interlocked.CompareExchange(ref firstRetirementFailure, error, null);
        retirement(error);
    }
    internal void ThrowIfFailed()
    {
        var error = Volatile.Read(ref firstBodyFailure) ?? Volatile.Read(ref firstRetirementFailure);
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
    internal IAsyncDisposable Wrap(IAsyncDisposable resource) => new Retirement(this, resource);
    private sealed class Retirement(ClaimedProviderDiagnosticFaultScope owner, IAsyncDisposable resource) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await resource.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                owner.RecordRetirementFailure(error);
                // The ongoing body/translated throw must survive this B. Every
                // actual cleanup is awaited and its separate debt is retained.
                if (Volatile.Read(ref owner.firstBodyFailure) is null) throw;
            }
        }
    }
}
