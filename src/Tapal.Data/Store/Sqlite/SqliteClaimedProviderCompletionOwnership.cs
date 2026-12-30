using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IClaimedProviderCompletionStore, ITrackedSendHistoryRemovalStore
{
    private const int MaximumCompletionFlights = 64;
    private const long MaximumCompletionPayloadCredit = MailSubscriptionCurrentActionsFormat.MaximumCompletionPayloadCredit;
    private readonly object completionGate = new();
    private readonly HashSet<CompletionFlight> completionFlights = new();
    private long completionPayloadCredit;
    private bool completionClosing;
    public bool RequiresOwnedClaimedCompletion => options.RequiredExistingProfile is not null;
    private static InvalidOperationException CompletionHeld() => new("Claimed provider completion is held.");

    public ClaimedProviderCompletionOperation StartNextClaimedReplay(string accountId, string leaseOwner,
        OperationReplayLeaseOptions replayOptions, IRetainedQueueCreationIdentityIssuer accountIssuer,
        object accountOwner, Func<ClaimedProviderCompletionContext, CancellationToken, Task> body,
        CancellationToken cancellationToken)
        => StartClaimedReplayCore(accountId,leaseOwner,replayOptions,accountIssuer,accountOwner,body,cancellationToken,null,null);

    public ClaimedProviderCompletionOperation StartExactFutureRuleReplay(string accountId,string leaseOwner,
        OperationReplayLeaseOptions replayOptions,IRetainedQueueCreationIdentityIssuer accountIssuer,object accountOwner,
        IRetainedMailRuleDocumentAdmission document,string executionId,
        Func<ClaimedProviderCompletionContext,CancellationToken,Task> body,CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        if(!MailFutureRoutingLedgerStorageFormat.Identity(executionId))throw CompletionHeld();
        return StartClaimedReplayCore(accountId,leaseOwner,replayOptions,accountIssuer,accountOwner,body,cancellationToken,document,executionId);
    }

    private ClaimedProviderCompletionOperation StartClaimedReplayCore(string accountId,string leaseOwner,
        OperationReplayLeaseOptions replayOptions,IRetainedQueueCreationIdentityIssuer accountIssuer,object accountOwner,
        Func<ClaimedProviderCompletionContext,CancellationToken,Task> body,CancellationToken cancellationToken,
        IRetainedMailRuleDocumentAdmission? futureDocument,string? futureExecutionId,
        CompletionEvidenceAccountContext? completionCapture=null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId); ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentNullException.ThrowIfNull(body); ArgumentNullException.ThrowIfNull(accountOwner);
        replayOptions.Validate(); cancellationToken.ThrowIfCancellationRequested();
        if (!RequiresOwnedClaimedCompletion || !ReferenceEquals(accountIssuer, boundQueueCreationIdentityIssuer) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(accountId) ||
            accountId.Length > MaximumQueueReferenceCharacters || leaseOwner.Length > MaximumReplayLeaseOwnerBytes ||
            leaseOwner.Contains('\0') || Encoding.UTF8.GetByteCount(leaseOwner) > MaximumReplayLeaseOwnerBytes)
            throw CompletionHeld();
        // Reserve the actual participant before callbacks or physical claim
        // work. Its registered producer activates the intent after publication.
        var intent = ProfileMutationParticipant?.ReserveWriter();
        try
        {
            lock (sourceSnapshotGate)
            lock (selectedInitializationFlightGate)
            lock (completionGate)
            {
                RemoveClosedSubscriptionReadFlightsLocked();
                if (sourceStoreClosing || selectedInitializationClosing || completionClosing ||
                    !initializedBacking || selectedInitializationFlight?.Producer is not { IsCompletedSuccessfully: true } ||
                    completionFlights.Any(item => item.AccountId == accountId && item.HistoryRemoval is not null) ||
                    completionFlights.Count >= MaximumCompletionFlights ||
                    completionPayloadCredit + MaximumQueuedOutboundPayloadBytes > MaximumCompletionPayloadCredit)
                    throw CompletionHeld();
                var owner = new CompletionFlight(this, accountId, leaseOwner, replayOptions,
                    accountIssuer, accountOwner, body, cancellationToken, selectedInitializationFlight, intent)
                    {FutureDocument=futureDocument,FutureExecutionId=futureExecutionId,CompletionCapture=completionCapture};
                // Actual producer/result/start slots exist before SQL or any account callback.
                completionFlights.Add(owner); completionPayloadCredit += owner.Credit;
                owner.Producer = RunCompletionFlightAsync(owner);
                owner.Start.TrySetResult(true);
                return owner.ReplayOperation;
            }
        }
        catch (Exception error)
        {
            intent?.RecordBodyFailure(error);
            try { intent?.AbandonSynchronous(); }
            catch (Exception retirement) { intent?.RecordRetirementFailure(retirement); }
            ExceptionDispatchInfo.Capture(error).Throw(); throw;
        }
    }

    public bool OwnsClaimedCompletionOperation(ClaimedProviderCompletionOperation operation)
    { lock (completionGate) {RemoveClosedSubscriptionReadFlightsLocked();return operation is ReplayCompletionOperation replay && ReferenceEquals(replay.Owner.Store, this) &&
        replay.Owner.IsReplay && completionFlights.Contains(replay.Owner); } }

    private void RequireCompletion(CompletionFlight owner, bool requireBody = true)
    {
        if (!owner.IsReplay) throw CompletionHeld();
        lock (sourceSnapshotGate)
        lock (selectedInitializationFlightGate)
        lock (completionGate)
            if (!ReferenceEquals(owner.Store, this) || !completionFlights.Contains(owner) ||
                !ReferenceEquals(owner.Initialization, selectedInitializationFlight) ||
                owner.Initialization.Producer is not { IsCompletedSuccessfully: true } ||
                !ReferenceEquals(owner.AccountIssuer, boundQueueCreationIdentityIssuer) ||
                (requireBody && !ReferenceEquals(OperationReplayCompletionFlight.Current, owner.Context)))
                throw CompletionHeld();
        if (owner.AccountOwner is ProviderAccountWriterLease writer)
            writer.RequireRetainedOperation(AccountWriter, owner.AccountId);
        else if (owner.AccountOwner is not IQueueCreationIdentityAdmission admission || admission.Identity.AccountId != owner.AccountId)
            throw CompletionHeld();
    }

    private CompletionFlight? CaptureCompletionMoveOrigin(QueuedMailOperation operation, string leaseOwner)
    {
        if (OperationReplayCompletionFlight.Current is not { } context) return null;
        lock (completionGate)
        {
            foreach (var owner in completionFlights)
                if (owner.IsReplay && ReferenceEquals(owner.Context, context) && ReferenceEquals(owner.Store, this) &&
                    ReferenceEquals(owner.Claim, operation) && owner.LeaseOwner == leaseOwner && !owner.Settled)
                {
                    RequireKnownSubscriptionReadPrerequisite(owner);
                    return owner;
                }
        }
            throw CompletionHeld();
    }

    private void RequireCompletionOrigin(CompletionFlight owner)
    {
        lock (completionGate)
            if (!owner.IsReplay || !ReferenceEquals(owner.Store,this) || !completionFlights.Contains(owner) || owner.Settled ||
                !ReferenceEquals(OperationReplayCompletionFlight.Current,owner.Context)) throw CompletionHeld();
        // A later account/initializer revocation cannot erase an actual provider
        // response. This is data retention only; commands still require live
        // exact account, initializer, connection epoch and physical claim.
    }

    private async Task RunCompletionFlightAsync(CompletionFlight owner)
    {
        if (owner.ProfileIntent is not { } intent)
        {
            await RunCompletionFlightCoreAsync(owner).ConfigureAwait(false);
            return;
        }
        await owner.Start.Task.ConfigureAwait(false);
        Exception? first = null;
        try
        {
            await intent.ActivateAsync(CancellationToken.None).ConfigureAwait(false);
            await intent.RunRetainedAsync(async () =>
                {
                    await RunCompletionFlightCoreAsync(owner).ConfigureAwait(false);
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); owner.Record(error); intent.RecordBodyFailure(error); }
        try
        {
            if (owner.HistoryRemoval is { } history)
            {
                var retirement = intent.DisposeAsync().AsTask();
                history.ProfileRetirement = retirement;
                await retirement.ConfigureAwait(false);
                history.ProfileRetired = intent.RetirementFailures.Count == 0;
            }
            else await intent.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { first ??= error; owner.RecordRetirement(error); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task RunCompletionFlightCoreAsync(CompletionFlight owner)
    {
        await owner.Start.Task.ConfigureAwait(false);
        if (owner.HistoryRemoval is not null)
        {
            await RunHistoryRemovalCoreAsync(owner).ConfigureAwait(false);
            return;
        }
        IDisposable? accountRetention = null;
        try
        {
            if (owner.AccountOwner is IQueueCreationIdentityAdmission admission)
                accountRetention = owner.AccountIssuer.RetainOperation(admission, owner.AccountId);
            if(owner.FutureDocument is not null)owner.FutureDocumentOperation=RetainRuleDocumentOperation(owner.FutureDocument);
            RequireCompletion(owner, false);
            await ClaimCompletionAsync(owner).ConfigureAwait(false);
            if (owner.Claim is not null)
            {
                owner.BodyStarted=true;
                await OperationReplayCompletionFlight.RunBodyAsync(owner.Context, owner.Body, owner.Cancellation).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            owner.Record(error);
            owner.BodyFailed=owner.BodyStarted;
            // Includes a real committed claim followed by failed preparation
            // retirement. No provider starts; attempt only its exact one-way hold.
            if (owner.Claim is not null && !owner.TerminalCommitted)
                try { await RunCompletionHoldAfterFailureAsync(owner).ConfigureAwait(false); }
                catch (Exception cleanup) { owner.RecordRetirement(cleanup); }
        }
        finally
        {
            if (owner.ActualProvider is { } provider)
                try { await provider.ConfigureAwait(false); } catch (Exception error) { owner.Record(error); }
            if (owner.ActualCommand is { } command)
                try { await command.ConfigureAwait(false); } catch (Exception error) { owner.RecordRetirement(error); }
            if (owner.OtherCommand is { } otherCommand)
                try { await otherCommand.ConfigureAwait(false); } catch (Exception error) { owner.RecordRetirement(error); }
            // SAME registered producer and live original ProfileIntent/account
            // retention own this data-only Read retirement. No post-producer
            // admission, Close self-join, or writer held awaiting later Close.
            if(owner.Claim is { } read && OperationReplayRecovery.IsSubscriptionRead(read))
                try{await RetainSubscriptionReadFlightRetirementAsync(owner).ConfigureAwait(false);}
                catch(Exception error){owner.RecordRetirement(error);}
            try{owner.FutureDocumentOperation?.Dispose();}catch(Exception error){owner.RecordRetirement(error);}
            if (accountRetention is not null)
                try { accountRetention.Dispose(); } catch (Exception error) { owner.RecordRetirement(error); }
            owner.Settled = true;
        }
        // The result is privately retained even when the actual producer faults.
        if (owner.FirstFailure is not null && (!owner.TerminalCommitted || owner.RetirementFailure is not null || owner.BodyFailed))
            ExceptionDispatchInfo.Capture(owner.FirstFailure).Throw();
    }

    private async Task RunCompletionHoldAfterFailureAsync(CompletionFlight owner)
    {
        await OperationReplayCompletionFlight.RunBodyAsync(owner.Context, async (context, _) =>
        {
            if (!await context.HoldAsync("Tapal could not safely finish this admitted queued action. Review its known result before retrying.",
                DateTimeOffset.UtcNow).ConfigureAwait(false)) throw CompletionHeld();
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private sealed class CompletionFlight
    {
        internal readonly SqliteLocalMailStore Store;
        internal readonly IProfileMutationWriter? ProfileIntent;
        internal readonly string AccountId;
        private readonly ReplayCompletionState? replay;
        internal readonly HistoryRemovalState? HistoryRemoval;
        internal bool IsReplay => replay is not null;
        private ReplayCompletionState Replay => replay ?? throw CompletionHeld();
        internal string LeaseOwner => Replay.LeaseOwner;
        internal OperationReplayLeaseOptions Options => Replay.Options;
        internal IRetainedQueueCreationIdentityIssuer AccountIssuer => Replay.AccountIssuer;
        internal object AccountOwner => Replay.AccountOwner;
        internal Func<ClaimedProviderCompletionContext, CancellationToken, Task> Body => Replay.Body;
        internal CompletionContext Context => Replay.Context;
        internal ClaimedProviderCompletionOperation ReplayOperation => Replay.Operation;
        internal readonly CancellationToken Cancellation;
        internal readonly SelectedInitializationFlight Initialization;
        internal readonly TaskCompletionSource<bool> Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly SemaphoreSlim Commands = new(1, 1);
        internal Task? Producer, ActualProvider, ActualCommand, OtherCommand, Take, Close;
        internal QueuedMailOperation? Claim, PendingClaim;
        // Actual materialized pre-commit candidate only; never a claim/ACK.
        internal QueuedMailOperation? PreclaimCandidate;
        internal DateTimeOffset? ExpectedExpires, FirstRenewedExpires;
        internal bool ClaimSnapshotCommitted, ClaimCommitAttempted;
        internal long Credit = MaximumQueuedOutboundPayloadBytes;
        internal bool TerminalCommitted, Settled, BodyFailed, BodyStarted, ProviderStarted;
        internal string? TerminalDisposition;
        internal ClaimedProviderObservation Observation;
        internal RemoteMessageLocation? MoveDestination;
        internal uint MoveSourceUidValidity;
        internal uint? MoveDestinationUidValidity;
        internal bool HasMoveResponse, MoveNotStarted, MoveDestinationPresent, MoveDestinationWithinBound;
        internal bool MoveIntentCommitted;
        internal RemoteMessageLocation? MoveIntentSource;
        internal string? MoveIntentDestination;
        internal CompletionGraphPhase? GraphPhase;
        internal IRetainedMailRuleDocumentAdmission? FutureDocument;
        internal IRetainedMailRuleDocumentOperation? FutureDocumentOperation;
        internal string? FutureExecutionId;
        internal FutureReplayEvidence? FutureEvidence;
        internal MailSubscriptionReadProviderObservation SubscriptionReadObservation=MailSubscriptionReadProviderObservation.Unconfirmed;
        internal RemoteMessageLocation? SubscriptionReadSource;
        // Facts set only by the original transaction's known-commit callback
        // and its full returned physical helper Task, respectively.
        internal bool SubscriptionReadRetirementCommitted, SubscriptionReadRetirementSettled;
        internal SubscriptionReadCompletionWorking? SubscriptionReadWorking;
        internal SubscriptionReadPrerequisite? SubscriptionReadPrerequisite;
        internal bool SubscriptionReadTerminalWorkingEntered,SubscriptionReadRetirementWorkingEntered;
        internal CompletionEvidenceAccountContext? CompletionCapture;
        // Compact private origin survives the original live-flight reaper.
        // Optional evidence E is NEVER part of this flight's Credit.
        internal CompletionEvidenceOrigin? CompletionEvidence;
        internal Exception? ActualProviderFailure;
        internal Exception? FirstFailure, RetirementFailure;
        internal CompletionFlight(SqliteLocalMailStore store, string account, string lease,
            OperationReplayLeaseOptions options, IRetainedQueueCreationIdentityIssuer issuer, object accountOwner,
            Func<ClaimedProviderCompletionContext, CancellationToken, Task> body, CancellationToken cancellation,
            SelectedInitializationFlight initialization, IProfileMutationWriter? profileIntent = null)
        {
            ProfileIntent=profileIntent; Store=store; AccountId=account;
            Cancellation=cancellation; Initialization=initialization;
            replay=new(this,lease,options,issuer,accountOwner,body);
        }
        internal CompletionFlight(SqliteLocalMailStore store, TrackedSendIntent original,
            Func<TrackedSendHistoryRemovalContext,CancellationToken,Task<bool>> body,
            CancellationToken cancellation, SelectedInitializationFlight initialization,
            IProfileMutationWriter profileIntent, GraphHistoryBinding binding)
        {
            Store=store; AccountId=original.CreationIdentity.AccountId; Cancellation=cancellation;
            Initialization=initialization; ProfileIntent=profileIntent;
            HistoryRemoval=new(this,original,body,binding);
        }
        internal void Record(Exception error) { lock (Store.completionGate) FirstFailure ??= error; }
        internal void RecordRetirement(Exception error) { lock (Store.completionGate) { FirstFailure ??= error; RetirementFailure ??= error; } }
        public Task ProducerSettlement => Producer ?? throw CompletionHeld();
        public Task<ClaimedProviderCompletionResult> TakeResultAsync()
        {
            if (!IsReplay || ReferenceEquals(OperationReplayCompletionFlight.Current, Context)) throw CompletionHeld();
            lock (Store.completionGate)
            {
                if (Take is not null) throw CompletionHeld();
                var actual = TakeCoreAsync(); Take=actual; return actual;
            }
        }
        private async Task<ClaimedProviderCompletionResult> TakeCoreAsync()
        {
            try { await ProducerSettlement.ConfigureAwait(false); } catch (Exception error) { Record(error); }
            return new(ClaimSnapshotCommitted, Claim is not null, Claim?.Id, Observation,
                HasMoveResponse ? new(MoveDestination,MoveSourceUidValidity,MoveDestinationUidValidity,MoveDestinationPresent,MoveDestinationWithinBound) : null,
                TerminalCommitted, TerminalDisposition, FirstFailure, RetirementFailure, BodyFailed, GraphPhase?.Snapshot);
        }
        public Task CloseAsync()
        {
            if (HistoryRemoval is not null)
            {
                if (ProfileIntent is null) throw CompletionHeld();
                ProfileMutationDomain.RequireNotCurrentExecution(ProfileIntent);
            }
            else if (ReferenceEquals(OperationReplayCompletionFlight.Current, Context)) throw CompletionHeld();
            lock (Store.completionGate) return Close ??= CloseCoreAsync();
        }
        private async Task CloseCoreAsync()
        {
            try { await ProducerSettlement.ConfigureAwait(false); } catch (Exception error) { Record(error); }
            if (Take is { } take) try { await take.ConfigureAwait(false); } catch (Exception error) { RecordRetirement(error); }
            lock (Store.completionGate)
            {
                // A durable generic hold cannot serialize a known native ACK
                // or an unresolved MOVE response. Until a genuine reconciliation
                // owner consumes that fact, this private owner remains strongly
                // retained and shutdown cannot claim successful retirement.
                var knownNeedsCustody = (Observation is ClaimedProviderObservation.Acknowledged or
                    ClaimedProviderObservation.RecoveredApplied or ClaimedProviderObservation.MoveResponse) &&
                    TerminalDisposition is not ("completed" or "move");
                knownNeedsCustody |= MoveIntentCommitted && TerminalDisposition is not ("move" or "abort");
                if (HistoryRemoval is { } data && !data.FullyRetired)
                    ExceptionDispatchInfo.Capture(FirstFailure ?? CompletionHeld()).Throw();
                var readRetirementHeld=Claim is { } readClaim && OperationReplayRecovery.IsSubscriptionRead(readClaim) &&
                    TerminalDisposition=="completed" && (!SubscriptionReadRetirementCommitted || !SubscriptionReadRetirementSettled);
                if ((Claim is not null && !TerminalCommitted) || (PendingClaim is not null && ClaimCommitAttempted) ||
                    RetirementFailure is not null || knownNeedsCustody || readRetirementHeld || GraphPhase?.RequiresCustody == true)
                    ExceptionDispatchInfo.Capture(FirstFailure ?? CompletionHeld()).Throw();
                // Keep new Read and prerequisite-bearing Move owners until
                // their ACTUAL Close Task is complete.
                // The original next factory/lifetime join removes it afterward;
                // a dependent Move cannot outrun this final full-task boundary.
                if(SubscriptionReadPrerequisite is null &&
                    (Claim is not { } independentClaim || !OperationReplayRecovery.IsSubscriptionRead(independentClaim)))
                    if (Store.completionFlights.Remove(this)) Store.completionPayloadCredit -= Credit;
            }
        }
    }

    private sealed class CompletionContext(CompletionFlight owner) : ClaimedProviderCompletionContext
    {
        internal CompletionFlight Owner=>owner;
        public override ClaimedGraphTrackedSendPhase RetainGraphTrackedSendPhase()
            => owner.Store.RetainGraphTrackedSendPhase(owner);
        public override ClaimedGraphTrackedSendPhase? RetainedGraphTrackedSendPhase
        { get { owner.Store.RequireCompletionOrigin(owner); return owner.GraphPhase; } }
        public override ILocalMailStore Store => owner.Store;
        public override QueuedMailOperation Claim => owner.Claim ?? throw CompletionHeld();
        public override string LeaseOwner => owner.LeaseOwner;
        public override bool TerminalCommitted => owner.TerminalCommitted;
        public override void RecordFirstFailure(Exception error) { owner.Store.RequireCompletionOrigin(owner); owner.Record(error); }
        public override void RecordProviderObservation(ClaimedProviderObservation observation)
        {
            owner.Store.RequireCompletionOrigin(owner);
            if (!owner.ProviderStarted || owner.ActualProvider is not { IsCompleted: false } ||
                !Enum.IsDefined(observation) || observation == ClaimedProviderObservation.Unconfirmed) throw CompletionHeld();
            lock (owner.Store.completionGate) { owner.Observation=observation; }
        }
        public override void RequireOriginalSubscriptionReadSource(RemoteMessageLocation source) =>
            owner.Store.RequireSubscriptionReadSource(owner,source);
        public override void RecordOriginalSubscriptionReadObservation(MailSubscriptionReadProviderObservation observation,RemoteMessageLocation source) =>
            owner.Store.RecordSubscriptionReadObservation(owner,observation,source);
        public override Task VerifyRequiredSubscriptionReadBeforeMoveAsync(
            Func<RemoteMessageLocation, CancellationToken, Task<bool>> observe, CancellationToken cancellationToken) =>
            owner.Store.VerifyRequiredSubscriptionReadBeforeMoveAsync(owner, observe, cancellationToken);
        public override int? TakeRequiredSubscriptionReadResponseLimit(MailProviderKind provider, string providerMessageId,
            RemoteMessageLocation? exactLocation = null) =>
            owner.Store.TakeRequiredSubscriptionReadResponseLimit(owner, provider, providerMessageId, exactLocation);
        public override void AdmitRequiredSubscriptionReadJson(ReadOnlyMemory<byte> responseBytes) =>
            owner.Store.AdmitRequiredSubscriptionReadJson(owner,responseBytes);
        public override void RequireKnownSubscriptionReadBeforeMove()
        {
            owner.Store.RequireCompletion(owner); owner.Store.RequireCompletionOrigin(owner);
            RequireKnownSubscriptionReadPrerequisite(owner);
        }
        public override Task<ProviderOperationStateMatch> ObserveSubscriptionMoveRecoveryStateAsync(
            Func<CancellationToken, Task<ProviderOperationStateMatch>> observe, CancellationToken cancellationToken) =>
            owner.Store.ObserveSubscriptionMoveRecoveryStateAsync(owner, observe, cancellationToken);
        public override void RecordProviderMoveResponse(RemoteMessageLocation? destination, uint sourceUidValidity, uint? destinationUidValidity)
        {
            owner.Store.RequireCompletionOrigin(owner);
            if (!owner.ProviderStarted || owner.ActualProvider is not { IsCompleted: false }) throw CompletionHeld();
            lock (owner.Store.completionGate)
            {
                owner.MoveSourceUidValidity=sourceUidValidity;
                owner.MoveDestinationUidValidity=destinationUidValidity; owner.HasMoveResponse=true;
                owner.Observation=ClaimedProviderObservation.MoveResponse;
                owner.MoveDestinationPresent=destination is not null;
                owner.MoveDestinationWithinBound=destination is null || BoundedLocation(destination);
                owner.MoveDestination=owner.MoveDestinationWithinBound ? destination : null;
            }
            static bool BoundedLocation(RemoteMessageLocation value)
            {
                try { return value.FolderProviderPath is { Length: <= 4096 } && value.ProviderMessageId is { Length: <= 4096 } &&
                    StrictReplayPayloadEncoding.GetByteCount(value.FolderProviderPath)<=16384 &&
                    StrictReplayPayloadEncoding.GetByteCount(value.ProviderMessageId)<=16384; }
                catch (EncoderFallbackException) { return false; }
            }
        }
        public override void RecordProviderMoveNotStarted()
        {
            owner.Store.RequireCompletionOrigin(owner);
            if (!owner.ProviderStarted || owner.ActualProvider is not { IsCompleted: false }) throw CompletionHeld();
            owner.MoveNotStarted=true;
        }
        public override void RecordMoveIntentCommitted(RemoteMessageLocation source,string destination)
        {
            owner.Store.RequireCompletionOrigin(owner);
            if (!owner.ProviderStarted || owner.ActualProvider is not { IsCompleted: false }) throw CompletionHeld();
            owner.MoveIntentSource=source; owner.MoveIntentDestination=destination; owner.MoveIntentCommitted=true;
        }
        public override Task RunOwnedProviderAsync(Func<CancellationToken, Task> body, CancellationToken cancellationToken)
            => owner.Store.StartCompletionProvider(owner, body, cancellationToken);
        public override Task<bool> RenewAsync(DateTimeOffset at, DateTimeOffset expires) => owner.Store.StartCompletionCommand(owner, "renew", null, at, expires);
        public override Task<bool> CompleteAsync(DateTimeOffset at) => owner.Store.StartCompletionCommand(owner, "completed", null, at);
        public override Task<bool> FailAsync(string reason, DateTimeOffset at) => owner.Store.StartCompletionCommand(owner, "pending", reason, at);
        public override Task<bool> HoldAsync(string reason, DateTimeOffset at) => owner.Store.StartCompletionCommand(owner, "review_required", reason, at);
        public override Task<bool> ConflictAsync(string reason, DateTimeOffset at) => owner.Store.StartCompletionCommand(owner, "conflict", reason, at);
        public override Task<bool> CompleteMoveAsync(RemoteMessageLocation destination, DateTimeOffset at) => owner.Store.StartCompletionCommand(owner, "move", null, at, destination: destination);
        public override Task<bool> AbortMoveAsync(RemoteMessageLocation source, string destination, string reason, DateTimeOffset at) => owner.Store.StartCompletionCommand(owner, "abort", reason, at, destination: source, destinationPath: destination);
    }

    private Task StartCompletionProvider(CompletionFlight owner, Func<CancellationToken, Task> body, CancellationToken cancellation)
    {
        RequireCompletion(owner);
        lock (sourceSnapshotGate)
        lock (selectedInitializationFlightGate)
        lock (completionGate)
        {
            if (sourceStoreClosing || selectedInitializationClosing || completionClosing || owner.ProviderStarted ||
                owner.Claim is { } subscriptionRead && OperationReplayRecovery.IsSubscriptionRead(subscriptionRead) &&
                    owner.SubscriptionReadWorking is null ||
                owner.Claim is { } dependentMove && RequiresSubscriptionReadPrerequisite(dependentMove) &&
                    owner.SubscriptionReadPrerequisite is null) throw CompletionHeld();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.ActualProvider = RunAsync(); owner.ProviderStarted=true; start.TrySetResult(true); return owner.ActualProvider;
            async Task RunAsync()
            {
                await start.Task.ConfigureAwait(false);
                try
                {
                    if(owner.Claim?.RulesOriginFormat==4)await PrepareFutureClaimedProviderAsync(owner,cancellation).ConfigureAwait(false);
                    else if(owner.FutureExecutionId is not null)throw CompletionHeld();
                    await body(cancellation).ConfigureAwait(false);
                }
                catch (Exception error) { owner.ActualProviderFailure=error; owner.Record(error); throw; }
            }
        }
    }
    private sealed class ReplayCompletionState
    {
        internal readonly string LeaseOwner;
        internal readonly OperationReplayLeaseOptions Options;
        internal readonly IRetainedQueueCreationIdentityIssuer AccountIssuer;
        internal readonly object AccountOwner;
        internal readonly Func<ClaimedProviderCompletionContext,CancellationToken,Task> Body;
        internal readonly CompletionContext Context;
        internal readonly ClaimedProviderCompletionOperation Operation;
        internal ReplayCompletionState(CompletionFlight owner,string lease,OperationReplayLeaseOptions options,
            IRetainedQueueCreationIdentityIssuer issuer,object accountOwner,
            Func<ClaimedProviderCompletionContext,CancellationToken,Task> body)
        { LeaseOwner=lease; Options=options; AccountIssuer=issuer; AccountOwner=accountOwner;
          Body=body; Context=new(owner); Operation=new ReplayCompletionOperation(owner); }
    }
    private sealed class ReplayCompletionOperation(CompletionFlight owner) : ClaimedProviderCompletionOperation
    {
        internal CompletionFlight Owner => owner;
        public override Task ProducerSettlement => owner.ProducerSettlement;
        public override Task<ClaimedProviderCompletionResult> TakeResultAsync() => owner.TakeResultAsync();
        public override Task CloseAsync() => owner.CloseAsync();
    }
    private sealed class HistoryRemovalOperation(CompletionFlight owner) : TrackedSendHistoryRemovalOperation
    {
        public override Task ProducerSettlement => owner.ProducerSettlement;
        public override Task<TrackedSendHistoryRemovalResult> TakeResultAsync()
        {
            if (owner.ProfileIntent is null || owner.HistoryRemoval is not { } data) throw CompletionHeld();
            ProfileMutationDomain.RequireNotCurrentExecution(owner.ProfileIntent);
            lock (owner.Store.completionGate)
            {
                if (owner.Take is not null) throw CompletionHeld();
                var actual=TakeAsync(); owner.Take=actual; return actual;
            }
            async Task<TrackedSendHistoryRemovalResult> TakeAsync()
            {
                try { await owner.ProducerSettlement.ConfigureAwait(false); } catch (Exception error) { owner.Record(error); }
                return new(data.Outcome,data.Request?.RemovalKnown == true,owner.FirstFailure,owner.RetirementFailure);
            }
        }
        public override Task CloseAsync() => owner.CloseAsync();
    }
    private sealed class HistoryRemovalState
    {
        internal readonly TrackedSendIntent Original;
        internal readonly Func<TrackedSendHistoryRemovalContext,CancellationToken,Task<bool>> Body;
        internal readonly GraphHistoryBinding Binding;
        internal readonly TrackedSendHistoryRemovalContext Context;
        internal readonly TrackedSendHistoryRemovalOperation Operation;
        internal ProviderAccountWriter? Writer;
        internal ProviderAccountWriterLease? Lease;
        internal IDisposable? RetainedOperation;
        internal Task? SqlTask, CallbackTask, InactiveOriginTask, AccountRetirement, ProfileRetirement;
        internal TrackedSendPayloadWitness? Payload;
        internal TrackedSendHistoryRemovalRequest? Request;
        internal TrackedSendHistoryRemovalReceipt? Receipt;
        internal bool AcquireEntered, AcquireReturned, SqlRetired, SqlMatched,
            CallbackEntered, CallbackJoined, CallbackReturned, OperationRetired, AccountRetired, ProfileRetired, BodyFinished;
        internal TrackedSendHistoryRemovalOutcome Outcome=TrackedSendHistoryRemovalOutcome.Changed;
        internal bool FullyRetired => BodyFinished && ProfileRetired &&
            (SqlTask is null || SqlRetired && SqlTask.IsCompleted) &&
            (CallbackTask is null || CallbackJoined && CallbackTask.IsCompleted) &&
            (Lease is null || OperationRetired && AccountRetired && AccountRetirement is { IsCompletedSuccessfully:true }) &&
            (Request is null || Receipt is not null && Request.ActualOuterTask is { IsCompletedSuccessfully:true });
        internal HistoryRemovalState(CompletionFlight owner,TrackedSendIntent original,
            Func<TrackedSendHistoryRemovalContext,CancellationToken,Task<bool>> body,GraphHistoryBinding binding)
        { Original=original; Body=body; Binding=binding; Context=new HistoryRemovalContext(owner); Operation=new HistoryRemovalOperation(owner); }
    }
    public TrackedSendHistoryRemovalOperation? TryStartTrackedSendHistoryRemoval(TrackedSendIntent original,
        Func<TrackedSendHistoryRemovalContext,CancellationToken,Task<bool>> inactiveOriginBody,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original); ArgumentNullException.ThrowIfNull(inactiveOriginBody);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TrackedSendIntentInput.Valid(original)) throw CompletionHeld();
        var identity=original.CreationIdentity;
        RequireQueueCreationIdentityShape(identity,identity.AccountId);
        if (!RequiresOwnedClaimedCompletion || !TrackedSendHistoryRemovalPolicy.HasPotential(original) ||
            !TrackedSendOperationPayloads.IsCanonicalCorrelation(original.CorrelationId) ||
            original.OperationId != "send-"+original.CorrelationId) throw CompletionHeld();
        var intent=ProfileMutationParticipant?.ReserveWriter() ?? throw CompletionHeld();
        try
        {
            CompletionFlight? admitted=null;
            lock (sourceSnapshotGate)
            lock (selectedInitializationFlightGate)
            lock (completionGate)
            {
                RemoveClosedSubscriptionReadFlightsLocked();
                if (!sourceStoreClosing && !selectedInitializationClosing && !completionClosing && initializedBacking &&
                    selectedInitializationFlight?.Producer is { IsCompletedSuccessfully:true } &&
                    graphHistoryBinding is { } binding && !completionFlights.Any(item=>item.AccountId==identity.AccountId) &&
                    completionFlights.Count<MaximumCompletionFlights &&
                    completionPayloadCredit+MaximumQueuedOutboundPayloadBytes<=MaximumCompletionPayloadCredit)
                {
                    admitted=new CompletionFlight(this,original,inactiveOriginBody,cancellationToken,
                        selectedInitializationFlight,intent,binding);
                    completionFlights.Add(admitted); completionPayloadCredit+=admitted.Credit;
                    admitted.Producer=RunCompletionFlightAsync(admitted); admitted.Start.TrySetResult(true);
                }
            }
            if (admitted is not null) return admitted.HistoryRemoval?.Operation ?? throw CompletionHeld();
            // No account factory or document task was entered. A failed abandon
            // still throws/retains its actual profile graph; null is clean only
            // after this original synchronous retirement returns.
            intent.AbandonSynchronous();
            return null;
        }
        catch (Exception error)
        {
            intent.RecordBodyFailure(error);
            try { intent.AbandonSynchronous(); } catch (Exception retirement) { intent.RecordRetirementFailure(retirement); }
            ExceptionDispatchInfo.Capture(error).Throw(); throw;
        }
    }
    private void RequireHistoryRemoval(CompletionFlight owner,bool requireAccount=true)
    {
        lock (sourceSnapshotGate)
        lock (selectedInitializationFlightGate)
        lock (completionGate)
            if (owner.IsReplay || owner.HistoryRemoval is not { } data || !ReferenceEquals(owner.Store,this) ||
                !completionFlights.Contains(owner) || sourceStoreClosing || selectedInitializationClosing ||
                !ReferenceEquals(owner.Initialization,selectedInitializationFlight) ||
                owner.Initialization.Producer is not { IsCompletedSuccessfully:true } ||
                !ReferenceEquals(data.Binding,graphHistoryBinding)) throw CompletionHeld();
        if (requireAccount)
        {
            var retainedData=owner.HistoryRemoval ?? throw CompletionHeld();
            (retainedData.Lease ?? throw CompletionHeld()).RequireRetainedOperation(AccountWriter,owner.AccountId);
        }
    }
    private bool HistoryRemovalCurrent(CompletionFlight owner)
    {
        lock (sourceSnapshotGate)
        lock (selectedInitializationFlightGate)
        lock (completionGate)
            return !owner.IsReplay && owner.HistoryRemoval is { } data && ReferenceEquals(owner.Store,this) &&
                completionFlights.Contains(owner) && !sourceStoreClosing && !selectedInitializationClosing &&
                ReferenceEquals(owner.Initialization,selectedInitializationFlight) &&
                owner.Initialization.Producer is { IsCompletedSuccessfully:true } &&
                ReferenceEquals(data.Binding,graphHistoryBinding);
    }
    private async Task RunHistoryRemovalCoreAsync(CompletionFlight owner)
    {
        var data=owner.HistoryRemoval ?? throw CompletionHeld();
        try
        {
            if (!HistoryRemovalCurrent(owner)) return;
            owner.Cancellation.ThrowIfCancellationRequested();
            var writer=AccountWriter; data.Writer=writer; data.AcquireEntered=true;
            var lease=writer.TryAcquire(owner.AccountId); data.Lease=lease; data.AcquireReturned=true;
            if (lease is null) { data.Outcome=TrackedSendHistoryRemovalOutcome.Busy; return; }
            data.RetainedOperation=lease.RetainOperation(writer,owner.AccountId);
            RequireHistoryRemoval(owner);
            var start=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sql=ReadAsync(); data.SqlTask=sql; start.TrySetResult(true); await sql.ConfigureAwait(false);
            if (!data.SqlMatched) return;
            if (!HistoryRemovalCurrent(owner)) return;
            RequireHistoryRemoval(owner); owner.Cancellation.ThrowIfCancellationRequested();
            var callbackStart=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callback=RunCallbackAsync(); data.CallbackTask=callback; callbackStart.TrySetResult(true);
            var removed=await callback.ConfigureAwait(false);
            if (data.Request?.ActualOuterTask is not null &&
                (data.Receipt is null || !data.Request.Matches(data.Receipt))) throw CompletionHeld();
            if (removed != (data.Receipt?.Candidate.Removed == true)) throw CompletionHeld();
            data.Outcome=removed ? TrackedSendHistoryRemovalOutcome.Removed : TrackedSendHistoryRemovalOutcome.Changed;
            async Task ReadAsync()
            { await start.Task.ConfigureAwait(false); await ReadHistoryRemovalQueueAsync(owner).ConfigureAwait(false); }
            async Task<bool> RunCallbackAsync()
            {
                await callbackStart.Task.ConfigureAwait(false); data.CallbackEntered=true;
                var actual=data.Body(data.Context,owner.Cancellation) ?? throw CompletionHeld();
                data.InactiveOriginTask=actual;
                // Join this SAME actual callback without projecting its logical
                // result into physical debt. SQL/account/profile retirement and
                // any issued Doc24 request still have their own strict checks.
                await ((Task)actual).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                data.CallbackJoined=true;
                var result=actual.GetAwaiter().GetResult(); data.CallbackReturned=true; return result;
            }
        }
        catch (Exception error) { owner.Record(error); owner.BodyFailed=true; }
        finally
        {
            if (data.RetainedOperation is not null)
                try { data.RetainedOperation.Dispose(); data.OperationRetired=true; }
                catch (Exception error) { owner.RecordRetirement(error); }
            else data.OperationRetired=true;
            if (data.Lease is not null)
                try
                {
                    var retirement=data.Lease.DisposeAsync().AsTask(); data.AccountRetirement=retirement;
                    await retirement.ConfigureAwait(false); data.AccountRetired=true;
                }
                catch (Exception error) { owner.RecordRetirement(error); }
            else data.AccountRetired=true;
            data.BodyFinished=true; owner.Settled=true;
        }
        if (owner.FirstFailure is not null) ExceptionDispatchInfo.Capture(owner.FirstFailure).Throw();
    }
    private sealed class HistoryRemovalContext(CompletionFlight owner) : TrackedSendHistoryRemovalContext
    {
        public override async Task<bool> RemoveHistoryAsync(object observation,Func<Task<bool>> current,CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(observation); ArgumentNullException.ThrowIfNull(current);
            if (!owner.Store.HistoryRemovalCurrent(owner)) return false;
            owner.Store.RequireHistoryRemoval(owner);
            var data=owner.HistoryRemoval ?? throw CompletionHeld();
            if (!data.SqlMatched || !data.SqlRetired || !data.CallbackEntered || data.CallbackReturned || data.Request is not null) throw CompletionHeld();
            async Task<bool> Admit()
            {
                if (!owner.Store.HistoryRemovalCurrent(owner)) return false;
                owner.Store.RequireHistoryRemoval(owner);
                // Same original UI admission task, outside all monitors. The
                // data writer stays on its original retained execution flow.
                return await current().ConfigureAwait(false);
            }
            var request=new TrackedSendHistoryRemovalRequest(owner,data.Binding.Receiver,data.Original,observation,Admit);
            data.Request=request;
            var start=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var outer=data.Binding.Receiver.RemoveTerminalHistoryAsync(request,start.Task,token);
            request.ActualOuterTask=outer; start.TrySetResult(true);
            var receipt=await outer.ConfigureAwait(false); data.Receipt=receipt;
            if (!outer.IsCompletedSuccessfully || !request.Matches(receipt)) throw CompletionHeld();
            return receipt.Candidate.Removed;
        }
    }
}
