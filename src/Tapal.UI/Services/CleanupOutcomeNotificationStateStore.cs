using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Innvt.Framework.Core.Lifetime;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum CleanupOutcomeNotificationKind
{
    InProgress,
    Completed,
    NeedsReview,
    Cancelled
}

public sealed record CleanupOutcomeNotificationCandidate(
    string BatchId,
    string GroupTitle,
    string ActionLabel,
    CleanupOutcomeNotificationKind Outcome,
    int RequestedCount,
    int ResolvedCount,
    int AttentionCount,
    IReadOnlyList<string>? AccountIds = null)
{
    internal bool UsesCurrentActions { get; init; }
    internal OriginalMailingListCleaningScope? CurrentSourceScope { get; init; }
    internal string? RecordedResultDetail { get; init; }
    internal OriginalSubscriptionProviderFinishedObservation? CompletionEvidence { get; init; }
    internal OriginalSubscriptionProviderFinishedObservation? ProviderFinished => CompletionEvidence is
        { Disposition: OriginalSubscriptionCompletionDisposition.ProviderFinished } ? CompletionEvidence : null;
}

public sealed record CleanupOutcomeObservationResult(
    bool Persisted,
    bool BaselineCreated,
    IReadOnlyList<CleanupOutcomeNotificationCandidate> Pending)
{
    internal bool ProviderBaselineCreated { get; init; }
    internal bool ProviderPurposeHeld { get; init; }
    internal bool ProviderEvidenceSettled { get; init; }
}

public sealed record CleanupOutcomeNotificationState(
    string BatchFingerprint,
    CleanupOutcomeNotificationKind LastOutcome,
    bool IsPending,
    bool IsDelivered,
    DateTimeOffset UpdatedAtUtc);

public sealed record CleanupOutcomeNotificationStateDocument(
    int SchemaVersion,
    bool IsInitialized,
    IReadOnlyList<CleanupOutcomeNotificationState> States);

public sealed class CleanupOutcomeNotificationStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxCandidates = 128;
    public const int MaxStates = 512;
    // Private metadata in this SAME bounded state collection. This is never
    // a mail batch, pending alert, provider result or effect permission.
    private static readonly string CurrentResultsBaseline = Fingerprint("tapal-current-action-results-v1");
    // First24 SHA256 hex of the fixed private purpose name
    // "tapal-current-action-provider-finished-v1". A literal needs no new
    // hash/UTF8 factories before actual optional-purpose credit is reserved.
    private const string ProviderFinishedBaseline = "a9a42bad869c68e58bb28cad";
    private const string ProviderFinishedFingerprintPrefix = "provider-finished-v1:";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public CleanupOutcomeNotificationStateStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "cleanup-outcome-notifications.json");
    }

    // The native binding owns the one prepaid scope array/view. The bounded
    // frames below retain only genuine Framework accounting until its caller
    // Full and every received observer have actually returned.
    private OriginalSubscriptionCompletionNotificationBinding? originalCompletionBinding;
    private OperationAdmission? originalCompletionUses;
    private AsyncLocal<OriginalCompletionUse?>? currentOriginalCompletionUse;
    private object? originalCompletionAccountingGate;
    private OriginalCompletionUse? originalCompletionAccountingHead;
    private OriginalCompletionUse? originalCompletionNotificationFrame;
    private int originalCompletionAccountingCount;
    private TaskCompletionSource? originalCompletionCloseBound;
    private Task? originalCompletionCloseTask;
    private Task? originalCompletionCloseBody;
    private Task? originalCompletionBusinessDrain;
    private Exception? originalCompletionAdmissionFailure;
    private Exception? originalCompletionUncertainDelivery;
    private Task? originalCompletionHeldTask;
    private Task<OriginalSubscriptionCompletionInvocation?>? originalCompletionNoInvocation;
    private Task<OriginalSubscriptionCompletionCoverage?>? originalCompletionNoCoverage;
    private bool originalCompletionCloseStarted;

    internal sealed class OriginalCompletionUse
    {
        internal readonly CleanupOutcomeNotificationStateStore Owner;
        internal OperationAdmission.InvocationReservation? Invocation;
        internal readonly TaskCompletionSource Begin = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FullBound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Unknown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal InvocationMarker<CleanupOutcomeNotificationStateStore>? Marker;
        internal Task? Business;
        internal Task? Full;
        internal OriginalCompletionUse? Next;
        internal Exception? InvocationFailure;
        internal Exception? BindingFailure;
        internal bool NoEntry;
        internal bool AccountingJoined;
        internal IReadOnlyList<CleanupOutcomeNotificationCandidate>? EvidenceCandidates;
        internal IReadOnlyList<CleanupOutcomeNotificationCandidate>? DeliveredEvidenceCandidates;
        internal bool ProviderPurposeSettled;
        internal OriginalSubscriptionCompletionInvocation? OwnedInvocation;

        internal OriginalCompletionUse(CleanupOutcomeNotificationStateStore owner,
            OperationAdmission.InvocationReservation invocation)
        { Owner=owner;Invocation=invocation;Marker=new(owner); }
    }

    internal bool UsesOriginalCompletionEvidence => originalCompletionBinding is not null;
    internal Task OriginalCompletionAdmissionHeld => originalCompletionHeldTask ??
        throw new InvalidOperationException("Original completion notification initialization is held.");

    internal void BindOriginalCompletionStore(IClaimedProviderCompletionStore? store)
    {
        if(store is null)return;
        // This is a synchronous constructor/retry cut only. It performs no
        // actor/native/source await while holding the existing owner monitor.
        lock(mutationGate)
        {
            if(originalCompletionBinding is { } existing)
            {
                if(!ReferenceEquals(existing.Store,store))
                    throw new InvalidOperationException("The original notification source owner changed.");
                return;
            }
            var binding=store.TryBindOriginalSubscriptionCompletionNotifications(this);
            if(binding is null)return;
            originalCompletionBinding=binding;
            // All fields, maximum retained frames, receivers/receipts/proofs,
            // barriers/tasks and delegates require the final SAME SSOT owner
            // allowance before coherent adoption. The native binding's own
            // representation allowance alone does not fund these UI roles.
            originalCompletionUses=new OperationAdmission(MaxCandidates);
            currentOriginalCompletionUse=new();
            originalCompletionAccountingGate=new();
            originalCompletionCloseBound=new(TaskCreationOptions.RunContinuationsAsynchronously);
            originalCompletionCloseTask=JoinOriginalCompletionCloseBodyAsync(originalCompletionCloseBound.Task);
            originalCompletionHeldTask=Task.FromException(new InvalidOperationException("Original completion notification admission is held."));
            originalCompletionNoInvocation=Task.FromResult<OriginalSubscriptionCompletionInvocation?>(null);
            originalCompletionNoCoverage=Task.FromResult<OriginalSubscriptionCompletionCoverage?>(null);
        }
    }

    internal void RequireIndependentCompletionEvidenceClose()
    {
        if(currentOriginalCompletionUse?.Value?.Marker?.IsActiveFor(this)==true)
            throw new InvalidOperationException("A mail-action notification cannot close its own evidence owner.");
    }

    internal OriginalCompletionUse? TryReserveOriginalCompletionNotification(bool notificationBody=false)
    {
        if(originalCompletionBinding is null)return null;
        if(currentOriginalCompletionUse?.Value is { } nested && nested.Marker?.IsActiveFor(this)==true)
            return nested;
        var gate=originalCompletionAccountingGate ??
            throw new InvalidOperationException("Original completion notification initialization is held.");
        lock(gate)
        {
            if(originalCompletionCloseStarted)return null;
            // F may retire its business slot while its observer/full tail is
            // still live. Bound these actual tails BEFORE ANY new frame,
            // receiver/proof/receipt/barrier/task/delegate factory.
            OriginalCompletionUse? prior=null;
            for(var at=originalCompletionAccountingHead;at is not null;)
            {
                var next=at.Next;
                if(at.AccountingJoined && at.Full is {IsCompleted:true} && at.OwnedInvocation is null)
                {
                    if(prior is null)originalCompletionAccountingHead=next;
                    else prior.Next=next;
                    at.Next=null;at.Full=null;originalCompletionAccountingCount--;
                    if(ReferenceEquals(originalCompletionNotificationFrame,at))originalCompletionNotificationFrame=null;
                }
                else prior=at;
                at=next;
            }
            // The original dispatch lease ends inside business. Retain ONE
            // full notification workspace until another owner observes its
            // actual post-observer Full terminal; business-slot reuse alone
            // must not accumulate candidate arrays behind slow observer tails.
            if(notificationBody && originalCompletionNotificationFrame is not null)return null;
            if(originalCompletionAccountingCount>=MaxCandidates ||
                originalCompletionUses is not { } admission ||
                !admission.TryReserveInvocationWithAccountingReceipts(out var invocation))return null;
            OriginalCompletionUse frame;
            try {frame=new(this,invocation);}
            catch
            {
                if(!invocation.TryAbortBeforeInvoke(out var proof) || !invocation.IsNoEntryProofFor(admission,proof))
                    Interlocked.CompareExchange(ref originalCompletionAdmissionFailure,
                        new InvalidOperationException("The original notification frame reservation is unconfirmed."),null);
                throw;
            }
            frame.Next=originalCompletionAccountingHead;
            originalCompletionAccountingHead=frame;
            originalCompletionAccountingCount++;
            if(notificationBody)originalCompletionNotificationFrame=frame;
            return frame;
        }
    }

    private Task<T> StartOriginalCompletionUse<T>(OriginalCompletionUse frame,Func<Task<T>> body)
    {
        if(!ReferenceEquals(frame.Owner,this))throw new InvalidOperationException("The original notification frame changed.");
        if(ReferenceEquals(currentOriginalCompletionUse?.Value,frame) && frame.Marker?.IsActiveFor(this)==true)
            return body();
        var invocation=frame.Invocation ?? throw new InvalidOperationException("The original notification frame is unavailable.");
        if(frame.Full is not null)throw new InvalidOperationException("The original notification frame already entered.");
        // Full is retained before InvokeOnce can enter even its waiting Core.
        var joined=JoinOriginalCompletionUseAsync<T>(frame);
        var full=FinishOriginalCompletionUseAsync(frame,joined);
        frame.Full=full;
        frame.FullBound.TrySetResult();
        try
        {
            var actual=invocation.InvokeOnce(()=>RunOriginalCompletionBusinessAsync(frame,body),out var bindingFailure);
            frame.BindingFailure=bindingFailure;
            frame.Business=actual;
            if(actual is null)
            {
                frame.InvocationFailure=new InvalidOperationException("The original notification producer returned no actual task.");
                Interlocked.CompareExchange(ref originalCompletionAdmissionFailure,frame.InvocationFailure,null);
                return full; // Genuine unknown: do not invent a terminal result.
            }
            frame.Returned.TrySetResult();
            if(bindingFailure is null)frame.Begin.TrySetResult();
            else frame.Begin.TrySetException(bindingFailure); // No body/effect entry after failed accounting receipt.
        }
        catch(Exception error)
        {
            frame.InvocationFailure=error;
            if(!invocation.InvocationStarted && originalCompletionUses is { } admission &&
                invocation.TryAbortBeforeInvoke(out var proof) && invocation.IsNoEntryProofFor(admission,proof))
            {frame.NoEntry=true;frame.Returned.TrySetResult();}
            else Interlocked.CompareExchange(ref originalCompletionAdmissionFailure,error,null);
            // An entered call without an actual Task stays held by Full.
        }
        return full;
    }

    private async Task<T> RunOriginalCompletionBusinessAsync<T>(OriginalCompletionUse frame,Func<Task<T>> body)
    {
        await frame.Begin.Task.ConfigureAwait(false);
        var context=currentOriginalCompletionUse!;var prior=context.Value;
        context.Value=frame;
        Task<T>? actual=null;
        try
        {
            actual=body();body=null!;
            return await actual.ConfigureAwait(false);
        }
        finally {actual=null;frame.Marker!.End();context.Value=prior;}
    }

    private async Task<T> JoinOriginalCompletionUseAsync<T>(OriginalCompletionUse frame)
    {
        await frame.Returned.Task.ConfigureAwait(false); // Actual InvokeOnce call returned or genuine no-entry proof.
        if(frame.NoEntry)
        {
            frame.AccountingJoined=true;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(frame.InvocationFailure!).Throw();
        }
        OperationAdmission.InvocationReservation? invocation=frame.Invocation!;
        Task<T>? actual=frame.Business as Task<T>;
        if(actual is null)await frame.Unknown.Task.ConfigureAwait(false);
        T result=default!;Exception? first=null;
        try {result=await actual!.ConfigureAwait(false);}
        catch(Exception error){first=error;}
        if(frame.BindingFailure is not null)
        {
            // Explicit SAME-task accounting only, after the actual business
            // Task returned. This never invokes the producer/mail action again.
            try {invocation.RetryBinding();}
            catch(Exception error)
            {
                Interlocked.CompareExchange(ref originalCompletionAdmissionFailure,error,null);
                first??=error;
            }
        }
        for(var receipt=invocation.LatestAccountingReceipt;receipt is not null;receipt=receipt.Previous)
        {
            if(receipt.FirstFailure is { } bindingError)
            {Interlocked.CompareExchange(ref originalCompletionAdmissionFailure,bindingError,null);first??=bindingError;}
            if(receipt.ActualObserverTask is { } observer)
            {
                try {await observer.ConfigureAwait(false);}
                catch(Exception error)
                {Interlocked.CompareExchange(ref originalCompletionAdmissionFailure,error,null);first??=error;}
            }
            else if(!(receipt.BindingBodyEnded && receipt.DirectTerminalObservationStarted &&
                receipt.DirectTerminalObservationBodyEnded))
            {
                // Null observer plus an ended registration/body is not a
                // received return. Preserve the exact unknown tail and credit.
                Interlocked.CompareExchange(ref originalCompletionAdmissionFailure,
                    new InvalidOperationException("The original notification accounting observer is unconfirmed."),null);
                await frame.Unknown.Task.ConfigureAwait(false);
            }
        }
        if(invocation.LatestAccountingReceipt is null)
            await frame.Unknown.Task.ConfigureAwait(false);
        // No business/native/receiver/receipt graph is cached after actual
        // joins. The bounded node remains until ANOTHER owner observes Full
        // terminal, or close joins that exact Full itself.
        invocation=null;actual=null;frame.Business=null;frame.Invocation=null;frame.Marker=null;
        frame.AccountingJoined=true;
        if(first is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    private async Task<T> FinishOriginalCompletionUseAsync<T>(OriginalCompletionUse frame,Task<T> actualJoined)
    {
        T result=default!;Exception? first=null;
        // This is a different actual task: it observes the original business,
        // invocation-return and every accounting observer Full terminal before
        // asking the original native owner to retire optional proof metadata.
        try {result=await actualJoined.ConfigureAwait(false);}catch(Exception error){first=error;}
        actualJoined=null!;
        if(frame.EvidenceCandidates is { } candidates)
            for(var at=0;at<candidates.Count;at++)
            {
                var candidate=candidates[at];var evidence=candidate.CompletionEvidence;
                if(evidence is null)continue;
                var retire=evidence.Disposition==OriginalSubscriptionCompletionDisposition.NotApplicable ||
                    frame.ProviderPurposeSettled && candidate.ProviderFinished is not null;
                if(!retire && frame.DeliveredEvidenceCandidates is { } delivered)
                    for(var item=0;item<delivered.Count;item++)
                        if(ReferenceEquals(delivered[item],candidate)){retire=true;break;}
                if(!retire)continue;
                try {await evidence.Coverage.RejectAsync().ConfigureAwait(false);}
                catch(Exception error){first=first is null?error:new AggregateException(first,error);}
            }
        frame.EvidenceCandidates=null;frame.DeliveredEvidenceCandidates=null;
        if(first is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    internal Task RunOriginalCompletionNotificationAsync(OriginalCompletionUse frame,Func<Task> originalBody) =>
        StartOriginalCompletionUse(frame,async()=>
        {await originalBody().ConfigureAwait(false);return true;});

    internal Task<OriginalSubscriptionCompletionInvocation?> CreateOriginalCompletionInvocationAsync()
    {
        var frame=TryReserveOriginalCompletionNotification();
        if(frame is null)return originalCompletionNoInvocation ??
            throw new InvalidOperationException("Original completion notifications are unavailable.");
        return CreateOriginalCompletionInvocationAfterReservation(frame,originalCompletionBinding!);
    }

    // Separate method entry matters: its closure factory cannot run before
    // the caller has genuinely reserved the retained-frame allowance.
    private Task<OriginalSubscriptionCompletionInvocation?> CreateOriginalCompletionInvocationAfterReservation(
        OriginalCompletionUse frame,OriginalSubscriptionCompletionNotificationBinding binding)
    {
        return StartOriginalCompletionUse(frame,()=>
        {
            var actual=binding.Store.CreateOriginalSubscriptionCompletionInvocation(this,binding.Scopes);
            // Retain actual native custody before the result/Task can escape.
            // A failed later Reject must not live only in a faulted caller Task.
            frame.OwnedInvocation=actual;
            return Task.FromResult(actual);
        });
    }

    internal Task<OriginalSubscriptionCompletionCoverage?> ReserveOriginalCompletionCoverageAsync(CleaningOperationBatchActiveIntent proposed)
    {
        var frame=TryReserveOriginalCompletionNotification();
        if(frame is null)return originalCompletionNoCoverage ??
            throw new InvalidOperationException("Original completion notifications are unavailable.");
        return ReserveOriginalCompletionCoverageAfterReservation(frame,originalCompletionBinding!,proposed);
    }

    private Task<OriginalSubscriptionCompletionCoverage?> ReserveOriginalCompletionCoverageAfterReservation(
        OriginalCompletionUse frame,OriginalSubscriptionCompletionNotificationBinding binding,CleaningOperationBatchActiveIntent proposed)
    {
        return StartOriginalCompletionUse(frame,()=>Task.FromResult(
            binding.Store.TryReserveOriginalSubscriptionCompletionCoverage(proposed,this)));
    }

    internal Task AcceptOriginalCompletionInvocationAsync(OriginalSubscriptionCompletionInvocation invocation,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var frame=TryReserveOriginalCompletionNotification();
        if(frame is null)return OriginalCompletionAdmissionHeld;
        return AcceptOriginalCompletionInvocationAfterReservation(frame,invocation,token);
    }

    private Task AcceptOriginalCompletionInvocationAfterReservation(OriginalCompletionUse frame,
        OriginalSubscriptionCompletionInvocation invocation,CancellationToken token)
    {
        return StartOriginalCompletionUse(frame,async()=>{await invocation.AcceptAsync(this,token).ConfigureAwait(false);return true;});
    }

    internal Task RejectOriginalCompletionInvocationAsync(OriginalSubscriptionCompletionInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var frame=TryReserveOriginalCompletionNotification();
        if(frame is null)return OriginalCompletionAdmissionHeld;
        OriginalCompletionUse? owner=null;
        lock(originalCompletionAccountingGate!)
        {
            for(var at=originalCompletionAccountingHead;at is not null;at=at.Next)
                if(ReferenceEquals(at.OwnedInvocation,invocation)){owner=at;break;}
            // A genuinely returned consumer may already have settled this
            // exact native handle. The native owner's idempotent Reject is
            // still the only authority; retain this caller's exact handle
            // before asking it, rather than infer retirement from absence.
            if(owner is null)
            {
                if(frame.OwnedInvocation is not null)throw new InvalidOperationException("The original invocation custody is occupied.");
                frame.OwnedInvocation=invocation;owner=frame;
            }
        }
        return RejectOriginalCompletionInvocationAfterReservation(frame,owner,invocation);
    }

    private Task RejectOriginalCompletionInvocationAfterReservation(OriginalCompletionUse frame,OriginalCompletionUse owner,
        OriginalSubscriptionCompletionInvocation invocation)
    {
        return StartOriginalCompletionUse(frame,async()=>
        {
            await invocation.RejectAsync().ConfigureAwait(false);
            lock(originalCompletionAccountingGate!)
                if(ReferenceEquals(owner.OwnedInvocation,invocation))owner.OwnedInvocation=null;
            return true;
        });
    }

    internal async ValueTask<(OriginalSubscriptionProviderFinishedObservation? Observation,bool Complete)> ObserveOriginalProviderFinishedAsync(string batchId,CancellationToken token)
    {
        if(originalCompletionBinding is not { } binding)return (null,false);
        if(currentOriginalCompletionUse?.Value?.Marker?.IsActiveFor(this)!=true)
            throw new InvalidOperationException("The original notification Full is required.");
        if(!Guid.TryParse(batchId,out var id))throw new InvalidDataException("The original recorded batch identity is unavailable.");
        OriginalSubscriptionCompletionCoverage? selected=null;
        for(var at=0;at<binding.Scopes.Count;at++)
        {
            var scope=binding.Scopes[at];if(scope is null || scope.BatchId!=id)continue;
            if(selected is not null)throw new InvalidDataException("The original completion scope is ambiguous.");
            selected=scope;
        }
        if(selected is null)return (null,true);
        // PendingObservation is the SAME one originally issued private
        // observation. It is historical Close DATA only: the caller must still
        // qualify the complete fresh recorded/native/file/account scope.
        var observation=selected.PendingObservation ?? await selected.ObserveProviderFinishedAsync(token).ConfigureAwait(false);
        if(!ReferenceEquals(observation.Coverage,selected))throw new InvalidDataException("The original completion observation changed.");
        switch(observation.Disposition)
        {
            case OriginalSubscriptionCompletionDisposition.AwaitingOriginalClose:return (null,true);
            case OriginalSubscriptionCompletionDisposition.NotApplicable:
                return (observation,true);
            case OriginalSubscriptionCompletionDisposition.ProviderFinished:
                return (observation,originalCompletionUncertainDelivery is null);
            default:return (null,false);
        }
    }

    internal void RetainOriginalCompletionCandidates(IReadOnlyList<CleanupOutcomeNotificationCandidate> candidates,
        bool providerPurposeSettled=false)
    {
        var frame=currentOriginalCompletionUse?.Value;
        if(frame?.Marker?.IsActiveFor(this)!=true)throw new InvalidOperationException("The actual notification owner is unavailable.");
        frame.EvidenceCandidates=candidates;frame.ProviderPurposeSettled=providerPurposeSettled;
    }

    internal void RetainDeliveredOriginalCompletionCandidates(IReadOnlyList<CleanupOutcomeNotificationCandidate> actualDelivered)
    {
        var frame=currentOriginalCompletionUse?.Value;
        if(frame?.Marker?.IsActiveFor(this)!=true)throw new InvalidOperationException("The actual notification owner is unavailable.");
        frame.DeliveredEvidenceCandidates=actualDelivered;
    }

    internal void RetainUncertainOriginalCompletionDelivery(Exception actualFailure) =>
        Interlocked.CompareExchange(ref originalCompletionUncertainDelivery,actualFailure,null);

    internal Task CloseTransientCompletionEvidenceAsync()
    {
        if(originalCompletionBinding is null)return Task.CompletedTask;
        RequireIndependentCompletionEvidenceClose();
        var bound=originalCompletionCloseBound ?? throw new InvalidOperationException("Original completion notification initialization is held.");
        var start=false;
        lock(originalCompletionAccountingGate!)
        {
            if(!originalCompletionCloseStarted)
            {
                originalCompletionCloseStarted=true;
                originalCompletionBusinessDrain=originalCompletionUses!.CloseAdmission();
                start=true;
            }
        }
        if(start)
        {originalCompletionCloseBody=RunOriginalCompletionCloseBodyAsync();bound.TrySetResult();}
        return originalCompletionCloseTask!;
    }

    private async Task JoinOriginalCompletionCloseBodyAsync(Task bound)
    {
        await bound.ConfigureAwait(false);
        var actual=originalCompletionCloseBody ?? throw new InvalidOperationException("The actual notification evidence close task is unavailable.");
        await actual.ConfigureAwait(false);
    }

    private async Task RunOriginalCompletionCloseBodyAsync()
    {
        await originalCompletionBusinessDrain!.ConfigureAwait(false);
        Exception? first=null;
        // Additions are sealed. Await every original Full, including actual
        // observer returns, outside ALL owner/source/native monitors.
        OriginalCompletionUse? previous=null;
        for(var frame=originalCompletionAccountingHead;frame is not null;)
        {
            await frame.FullBound.Task.ConfigureAwait(false);
            Task? full=frame.Full;
            if(full is null)await frame.Unknown.Task.ConfigureAwait(false);
            try {await full!.ConfigureAwait(false);}catch(Exception error){first??=error;}
            // This caller has now observed the actual Full terminal outside
            // that Full. Detach every closed accounting/result reference before
            // native owner-credit retirement. Unknown tails never reach here.
            frame.Full=null;frame.Business=null;
            frame.Invocation=null;frame.Marker=null;full=null;
            if(ReferenceEquals(originalCompletionNotificationFrame,frame))originalCompletionNotificationFrame=null;
            if(frame.OwnedInvocation is { } actualInvocation)
            {
                try
                {
                    await actualInvocation.RejectAsync().ConfigureAwait(false);
                    frame.OwnedInvocation=null;
                }
                catch(Exception error){first=first is null?error:new AggregateException(first,error);}
            }
            var next=frame.Next;
            if(frame.OwnedInvocation is null)
            {
                if(previous is null)originalCompletionAccountingHead=next;
                else previous.Next=next;
                originalCompletionAccountingCount--;frame.Next=null;
            }
            else previous=frame; // Exact held native custody remains strongly owned.
            frame=next;
        }
        first??=originalCompletionAdmissionFailure;
        first??=originalCompletionUncertainDelivery;
        // A completed failed UI task does not authorize skipping independent
        // optional cleanup. Native cleanup retains its own unknown/debt guards.
        var binding=originalCompletionBinding!;
        IReadOnlyList<OriginalSubscriptionCompletionCoverage?>? scopes=null;
        OriginalSubscriptionCompletionCoverage? scope=null;
        try
        {
            scopes=binding.Scopes;
            for(var slot=0;slot<scopes.Count;slot++)
            {
                scope=scopes[slot];
                if(scope is null)continue;
                try {await scope.RejectAsync().ConfigureAwait(false);}
                catch(Exception error){first=first is null?error:new AggregateException(first,error);}
                finally {scope=null;}
            }
        }
        catch(Exception error){first=first is null?error:new AggregateException(first,error);}
        finally {scope=null;scopes=null;}
        // A held native read/borrow keeps its real slot and loan. Only the
        // original binding can decide whether all metadata actually retired.
        try {await binding.CloseAsync().ConfigureAwait(false);}
        catch(Exception error){first=first is null?error:new AggregateException(first,error);}
        if(first is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    internal void RequireOriginalCompletionEvidenceClosed()
    {
        if(originalCompletionBinding is null)return;
        if(originalCompletionCloseTask is not {IsCompleted:true} actual)
            throw new InvalidOperationException("Original completion notification cleanup has not returned.");
        actual.GetAwaiter().GetResult();
    }

    public Task<CleanupOutcomeObservationResult> ObserveAsync(
        IReadOnlyCollection<CleanupOutcomeNotificationCandidate> candidates,
        bool isCompleteSnapshot,
        bool suppressNotifications,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken,
        bool observeCurrentResults = false, Func<Task<bool>>? stillCurrent = null,
        Func<Action, Task<bool>>? publishWhileCurrent = null, bool observeProviderFinished = false,
        bool providerPurposeComplete = false)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ObserveAsyncProfileDocumentCore1(candidates, isCompleteSnapshot, suppressNotifications, observedAtUtc, cancellationToken, observeCurrentResults, stillCurrent, publishWhileCurrent, observeProviderFinished, providerPurposeComplete), cancellationToken);

    private async Task<CleanupOutcomeObservationResult> ObserveAsyncProfileDocumentCore1(
        IReadOnlyCollection<CleanupOutcomeNotificationCandidate> candidates,
        bool isCompleteSnapshot,
        bool suppressNotifications,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken, bool observeCurrentResults, Func<Task<bool>>? stillCurrent,
        Func<Action, Task<bool>>? publishWhileCurrent, bool observeProviderFinished, bool providerPurposeComplete)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            Task<bool> CurrentAsync() => stillCurrent?.Invoke() ?? Task.FromResult(true);
            var capturedCount = candidates.Count;
            if (!await CurrentAsync() || (observeCurrentResults || observeProviderFinished) && (!isCompleteSnapshot || capturedCount > MaxCandidates))
                return new(false, false, []);
            var document = await ReadCoreAsync(cancellationToken);
            if (!await CurrentAsync()) return new(false, false, []);
            var baseline = document?.IsInitialized != true || suppressNotifications;
            var states = (document?.States ?? [])
                .GroupBy(state => state.BatchFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var current = candidates
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate.BatchId))
                .GroupBy(candidate => candidate.ProviderFinished is null ? candidate.BatchId : ProviderFinishedFingerprintPrefix + candidate.BatchId, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(MaxCandidates)
                .ToArray();
            if ((observeCurrentResults || observeProviderFinished) && (current.Length != capturedCount || candidates.Count != capturedCount))
                return new(false, false, []);
            var currentFingerprints = current
                .Select(CandidateFingerprint)
                .ToHashSet(StringComparer.Ordinal);
            var changed = document?.IsInitialized != true || states.Count > MaxStates;
            if (states.TryGetValue(CurrentResultsBaseline, out var marker) &&
                (marker.LastOutcome != CleanupOutcomeNotificationKind.InProgress || marker.IsPending || !marker.IsDelivered))
                throw NotificationStateFileReader.Unavailable();
            if (currentFingerprints.Contains(CurrentResultsBaseline))
                throw NotificationStateFileReader.Unavailable();
            var currentBaseline = observeCurrentResults && marker is null;
            if (states.TryGetValue(ProviderFinishedBaseline, out var providerMarker) &&
                (providerMarker.LastOutcome != CleanupOutcomeNotificationKind.InProgress || providerMarker.IsPending || !providerMarker.IsDelivered))
                throw NotificationStateFileReader.Unavailable();
            if (currentFingerprints.Contains(ProviderFinishedBaseline))
                throw NotificationStateFileReader.Unavailable();

            // A pending positive-purpose key is dedupe DATA only. If its
            // genuine in-process evidence is absent (including after restart),
            // hold this complete pass; do not delete it or manufacture a fresh
            // FullClose observation from old durable queue flags.
            var providerComplete=observeProviderFinished && providerPurposeComplete &&
                !states.Any(pair => pair.Value.IsPending &&
                pair.Key.StartsWith(ProviderFinishedFingerprintPrefix, StringComparison.Ordinal) &&
                !currentFingerprints.Contains(pair.Key));
            var providerBaseline = providerComplete && providerMarker is null;

            if (isCompleteSnapshot)
            {
                foreach (var missing in states
                             .Where(pair => pair.Value.IsPending && !currentFingerprints.Contains(pair.Key) &&
                                 !pair.Key.StartsWith(ProviderFinishedFingerprintPrefix, StringComparison.Ordinal))
                             .Select(pair => pair.Key)
                             .ToArray())
                {
                    states.Remove(missing);
                    changed = true;
                }
            }

            var pending = new List<CleanupOutcomeNotificationCandidate>();
            foreach (var candidate in current)
            {
                // Positive-purpose incompleteness does not baseline/delete any
                // of its pending states or block the separately complete saved
                // result purpose in this SAME serialized state document.
                if(candidate.ProviderFinished is not null && !providerComplete)continue;
                var fingerprint = CandidateFingerprint(candidate);
                var purposeBaseline = candidate.ProviderFinished is null
                    ? currentBaseline && candidate.UsesCurrentActions : providerBaseline;
                if (!states.TryGetValue(fingerprint, out var existing))
                {
                    var shouldNotify = !baseline && !purposeBaseline && IsNotifiable(candidate.Outcome);
                    var state = new CleanupOutcomeNotificationState(
                        fingerprint,
                        candidate.Outcome,
                        IsPending: shouldNotify,
                        IsDelivered: !shouldNotify,
                        observedAtUtc.ToUniversalTime());
                    states[fingerprint] = state;
                    changed = true;
                    if (state.IsPending)
                    {
                        pending.Add(candidate);
                    }

                    continue;
                }

                if (existing.LastOutcome != candidate.Outcome || baseline && existing.IsPending ||
                    purposeBaseline)
                {
                    var shouldNotify = !baseline && !purposeBaseline && IsNotifiable(candidate.Outcome);
                    states[fingerprint] = existing with
                    {
                        LastOutcome = candidate.Outcome,
                        IsPending = shouldNotify,
                        IsDelivered = !shouldNotify,
                        UpdatedAtUtc = observedAtUtc.ToUniversalTime()
                    };
                    changed = true;
                    if (shouldNotify)
                    {
                        pending.Add(candidate);
                    }

                    continue;
                }

                if (existing.IsPending)
                {
                    pending.Add(candidate);
                }
            }

            if (currentBaseline)
            {
                states[CurrentResultsBaseline] = new(CurrentResultsBaseline, CleanupOutcomeNotificationKind.InProgress,
                    IsPending: false, IsDelivered: true, observedAtUtc.ToUniversalTime());
                changed = true;
            }
            if (providerBaseline)
            {
                states[ProviderFinishedBaseline] = new(ProviderFinishedBaseline, CleanupOutcomeNotificationKind.InProgress,
                    IsPending: false, IsDelivered: true, observedAtUtc.ToUniversalTime());
                changed = true;
            }
            var retainedStates = RetainStates(states.Values);
            if (retainedStates is null || !await CurrentAsync()) return new(false, false, []);
            var retainedFingerprints = retainedStates
                .Select(state => state.BatchFingerprint)
                .ToHashSet(StringComparer.Ordinal);
            var persisted = !changed || await TryWriteAsync(retainedStates, cancellationToken, stillCurrent, publishWhileCurrent);
            return new CleanupOutcomeObservationResult(
                persisted,
                BaselineCreated: baseline,
                persisted
                    ? pending
                        .Where(candidate => retainedFingerprints.Contains(CandidateFingerprint(candidate)))
                        .ToArray()
                    : [])
            {
                ProviderBaselineCreated=persisted && providerBaseline,
                ProviderPurposeHeld=observeProviderFinished && !providerComplete,
                ProviderEvidenceSettled=persisted && providerComplete && current.Where(candidate=>candidate.ProviderFinished is not null)
                    .All(candidate=>retainedFingerprints.Contains(CandidateFingerprint(candidate)) &&
                        states.TryGetValue(CandidateFingerprint(candidate),out var state) && state.IsDelivered && !state.IsPending)
            };
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<bool> MarkDeliveredAsync(
        IReadOnlyCollection<CleanupOutcomeNotificationCandidate> delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkDeliveredAsyncProfileDocumentCore2(delivered, deliveredAtUtc, cancellationToken), cancellationToken);

    private async Task<bool> MarkDeliveredAsyncProfileDocumentCore2(
        IReadOnlyCollection<CleanupOutcomeNotificationCandidate> delivered,
        DateTimeOffset deliveredAtUtc,
        CancellationToken cancellationToken)
    {
        if (delivered.Count == 0)
        {
            return true;
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                path, cancellationToken);
            var document = await ReadCoreAsync(cancellationToken);
            if (document?.IsInitialized != true)
            {
                return false;
            }

            var states = document.States
                .GroupBy(state => state.BatchFingerprint, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(state => state.UpdatedAtUtc).First(),
                    StringComparer.Ordinal);
            var matched = 0;
            foreach (var candidate in delivered)
            {
                var fingerprint = CandidateFingerprint(candidate);
                if (states.TryGetValue(fingerprint, out var existing) &&
                    existing.IsPending &&
                    existing.LastOutcome == candidate.Outcome)
                {
                    matched++;
                    states[fingerprint] = existing with
                    {
                        IsPending = false,
                        IsDelivered = true,
                        UpdatedAtUtc = deliveredAtUtc.ToUniversalTime()
                    };
                }
            }

            if (matched != delivered.Count)
            {
                return false;
            }

            var retained = RetainStates(states.Values);
            return retained is not null && await TryWriteAsync(retained, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<IReadOnlyList<CleanupOutcomeNotificationState>> ListAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore3(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<CleanupOutcomeNotificationState>> ListAsyncProfileDocumentCore3(
        CancellationToken cancellationToken) =>
        (await ReadCoreAsync(cancellationToken))?.States ?? [];

    private async Task<CleanupOutcomeNotificationStateDocument?> ReadCoreAsync(
        CancellationToken cancellationToken)
    {
        var text = await NotificationStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        if (text is null) return null;
        try
        {
            var document = AppJsonSerializer.Deserialize<CleanupOutcomeNotificationStateDocument>(text, JsonOptions);
            if (document is null || document.SchemaVersion != CurrentSchemaVersion || !document.IsInitialized ||
                document.States is null || document.States.Any(state => state is null ||
                    string.IsNullOrWhiteSpace(state.BatchFingerprint)))
                throw NotificationStateFileReader.Unavailable();
            return document;
        }
        catch (Exception exception) when (
            exception is JsonException or NotSupportedException)
        {
            throw NotificationStateFileReader.Unavailable();
        }
    }

    private async Task<bool> TryWriteAsync(
        IReadOnlyList<CleanupOutcomeNotificationState> states,
        CancellationToken cancellationToken, Func<Task<bool>>? stillCurrent = null,
        Func<Action, Task<bool>>? publishWhileCurrent = null)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (stillCurrent is not null && !await stillCurrent()) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var document = new CleanupOutcomeNotificationStateDocument(
                CurrentSchemaVersion,
                IsInitialized: true,
                states);
            await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
                temporaryPath,
                AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
                cancellationToken);
            // Revalidate after the actual temporary-file producer/retirement,
            // immediately before the original synchronous publication. A stale
            // pass cannot publish a baseline merely from its earlier entry check.
            if (publishWhileCurrent is null)
            {
                if (stillCurrent is not null && !await stillCurrent()) return false;
                File.Move(temporaryPath, path, overwrite: true);
                return true;
            }
            var published = false;
            await publishWhileCurrent(() =>
            {
                File.Move(temporaryPath, path, overwrite: true);
                published = true; // Actual publication, not a later currentness guess.
            });
            return published;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsNotifiable(CleanupOutcomeNotificationKind outcome) =>
        outcome is CleanupOutcomeNotificationKind.Completed or CleanupOutcomeNotificationKind.NeedsReview;

    private static CleanupOutcomeNotificationState[]? RetainStates(IEnumerable<CleanupOutcomeNotificationState> source)
    {
        var marker = source.FirstOrDefault(state => state.BatchFingerprint == CurrentResultsBaseline);
        var providerMarker = source.FirstOrDefault(state => state.BatchFingerprint == ProviderFinishedBaseline);
        if (marker is null && providerMarker is null)
            return source.OrderByDescending(state => state.UpdatedAtUtc)
                .ThenBy(state => state.BatchFingerprint, StringComparer.Ordinal).Take(MaxStates).ToArray();
        if (marker is not null && (marker.LastOutcome != CleanupOutcomeNotificationKind.InProgress || marker.IsPending || !marker.IsDelivered) ||
            providerMarker is not null && (providerMarker.LastOutcome != CleanupOutcomeNotificationKind.InProgress || providerMarker.IsPending || !providerMarker.IsDelivered))
            throw NotificationStateFileReader.Unavailable();
        var ordinary = source.Where(state => state.BatchFingerprint != CurrentResultsBaseline && state.BatchFingerprint != ProviderFinishedBaseline).ToArray();
        var markerCount = (marker is null ? 0 : 1) + (providerMarker is null ? 0 : 1);
        if (ordinary.Count(state => state.IsPending) > MaxStates - markerCount) return null;
        var retained = ordinary.OrderByDescending(state => state.IsPending)
            .ThenByDescending(state => state.UpdatedAtUtc)
            .ThenBy(state => state.BatchFingerprint, StringComparer.Ordinal).Take(MaxStates - markerCount);
        if (marker is not null) retained = retained.Append(marker);
        if (providerMarker is not null) retained = retained.Append(providerMarker);
        return retained.OrderByDescending(state => state.UpdatedAtUtc)
            .ThenBy(state => state.BatchFingerprint, StringComparer.Ordinal).ToArray();
    }

    internal static string CandidateFingerprint(CleanupOutcomeNotificationCandidate candidate) =>
        candidate.ProviderFinished is null ? Fingerprint(candidate.BatchId) :
            ProviderFinishedFingerprintPrefix + Fingerprint(candidate.BatchId);

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
