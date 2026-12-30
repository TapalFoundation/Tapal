using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

public static class OperationReplayCompletionFlight
{
    // Set only around the actual registered per-claim body. Ordinary callers
    // continue their existing route. Sqlite independently checks private origin.
    private static readonly AsyncLocal<ClaimedProviderCompletionContext?> current = new();
    internal static ClaimedProviderCompletionContext? Current => current.Value;
    internal static async Task RunBodyAsync(ClaimedProviderCompletionContext owner,
        Func<ClaimedProviderCompletionContext, CancellationToken, Task> body, CancellationToken cancellationToken)
    {
        if (current.Value is not null) throw new InvalidOperationException("Nested claimed replay is held.");
        current.Value = owner;
        try { await body(owner, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) { owner.RecordFirstFailure(error); throw; }
        finally { current.Value = null; }
    }

    public static ClaimedProviderCompletionContext RequireOriginalClaim(
        ILocalMailStore store, Tapal.Core.Domain.QueuedMailOperation operation)
    {
        if (current.Value is not { } owner || !ReferenceEquals(owner.Store, store) ||
            !ReferenceEquals(owner.Claim, operation))
            throw new OperationReplayLeaseLostException(operation.Id);
        return owner;
    }

    public static ClaimedGraphTrackedSendPhase RetainGraphTrackedSendPhase(
        ILocalMailStore store, Tapal.Core.Domain.QueuedMailOperation operation) =>
        RequireOriginalClaim(store, operation).RetainGraphTrackedSendPhase();

    public static void Record(ClaimedProviderObservation observation)
    { current.Value?.RecordProviderObservation(observation); }
    public static void RequireOriginalSubscriptionReadSource(ILocalMailStore store,Tapal.Core.Domain.QueuedMailOperation actual)
    {
        if(!OperationReplayRecovery.IsSubscriptionRead(actual))return;
        var owner=current.Value;
        if(owner is null || !ReferenceEquals(owner.Store,store) || owner.Claim.Id!=actual.Id ||
            owner.Claim.CreationIdentity!=actual.CreationIdentity || owner.Claim.SubscriptionCurrentActions!=actual.SubscriptionCurrentActions)
            throw new OperationReplayLeaseLostException(actual.Id);
        owner.RequireOriginalSubscriptionReadSource(Tapal.Core.Domain.ProviderNeutralMailOperationPayloads.Deserialize<Tapal.Core.Domain.MarkReadMailOperation>(actual).Message);
    }
    public static void RecordOriginalSubscriptionReadObservation(Tapal.Core.Domain.QueuedMailOperation actual,
        MailSubscriptionReadProviderObservation observation)
    {
        if(!OperationReplayRecovery.IsSubscriptionRead(actual))return;
        var owner=current.Value ?? throw new OperationReplayLeaseLostException(actual.Id);
        RequireOriginalSubscriptionReadSource(owner.Store,actual);
        owner.RecordOriginalSubscriptionReadObservation(observation,
            Tapal.Core.Domain.ProviderNeutralMailOperationPayloads.Deserialize<Tapal.Core.Domain.MarkReadMailOperation>(actual).Message);
    }
    public static Task VerifyRequiredSubscriptionReadBeforeMoveAsync(ILocalMailStore store,
        Tapal.Core.Domain.QueuedMailOperation actual,
        Func<Tapal.Core.Domain.RemoteMessageLocation, CancellationToken, Task<bool>> observe,
        CancellationToken cancellationToken)
    {
        if (actual.SubscriptionCurrentActions is not
            { Leg: MailSubscriptionCurrentActionLeg.Move, Actions: MailSubscriptionCurrentActions.MarkReadAndMove })
            return Task.CompletedTask; // Existing independent/move-only paths stay original.
        return RequireOriginalClaim(store, actual)
            .VerifyRequiredSubscriptionReadBeforeMoveAsync(observe, cancellationToken);
    }
    // Resource-purpose data for the actual original state receiver. Neither a
    // limit nor a public state record is a successful provider observation.
    public static int? TakeRequiredSubscriptionReadResponseLimit(Tapal.Core.Domain.MailProviderKind provider,
        string providerMessageId, Tapal.Core.Domain.RemoteMessageLocation? exactLocation = null) =>
        current.Value?.TakeRequiredSubscriptionReadResponseLimit(provider, providerMessageId, exactLocation);
    public static void AdmitRequiredSubscriptionReadJson(ReadOnlyMemory<byte> responseBytes) =>
        (current.Value ?? throw new InvalidOperationException("Original state response ownership is unavailable."))
            .AdmitRequiredSubscriptionReadJson(responseBytes);
    public static void RequireKnownSubscriptionReadBeforeMove(ILocalMailStore store,
        Tapal.Core.Domain.QueuedMailOperation actual)
    {
        if (actual.SubscriptionCurrentActions is
            { Leg: MailSubscriptionCurrentActionLeg.Move, Actions: MailSubscriptionCurrentActions.MarkReadAndMove })
            RequireOriginalClaim(store, actual).RequireKnownSubscriptionReadBeforeMove();
    }
    public static Task<ProviderOperationStateMatch> ObserveSubscriptionMoveRecoveryStateAsync(ILocalMailStore store,
        Tapal.Core.Domain.QueuedMailOperation actual,
        Func<CancellationToken, Task<ProviderOperationStateMatch>> observe, CancellationToken cancellationToken)
    {
        if (actual.SubscriptionCurrentActions is not
            { Leg: MailSubscriptionCurrentActionLeg.Move, Actions: MailSubscriptionCurrentActions.MarkReadAndMove })
            return observe(cancellationToken); // Same original independent matcher, no new scope.
        var owner = current.Value;
        // Original IMAP resolution can return a descriptive route-adjusted
        // record. It never replaces the actual private claim or grants Read.
        if (owner is null || !ReferenceEquals(owner.Store, store) || owner.Claim.Id != actual.Id ||
            owner.Claim.AccountId != actual.AccountId || owner.Claim.MessageId != actual.MessageId ||
            owner.Claim.Kind != actual.Kind || owner.Claim.CreationIdentity != actual.CreationIdentity ||
            owner.Claim.SubscriptionCurrentActions != actual.SubscriptionCurrentActions)
            throw new OperationReplayLeaseLostException(actual.Id);
        return owner.ObserveSubscriptionMoveRecoveryStateAsync(observe, cancellationToken);
    }
    public static void RecordMoveResponse(Tapal.Core.Domain.RemoteMessageLocation? destination, uint sourceUidValidity, uint? destinationUidValidity)
    { current.Value?.RecordProviderMoveResponse(destination,sourceUidValidity,destinationUidValidity); }
    public static void RecordMoveNotStarted() { current.Value?.RecordProviderMoveNotStarted(); }
    internal static void RecordMoveIntentCommit(ILocalMailStore store,
        Tapal.Core.Domain.QueuedMailOperation claim, string lease, Tapal.Core.Domain.RemoteMessageLocation source, string destination)
    {
        if (current.Value is not { } owner) return;
        RequireTarget(owner,store,claim.Id,lease);
        if (!ReferenceEquals(owner.Claim,claim)) throw new OperationReplayLeaseLostException(claim.Id);
        owner.RecordMoveIntentCommitted(source,destination);
    }
    public static void RecordFailure(Exception error) { current.Value?.RecordFirstFailure(error); }

    public static Task<bool> CompleteAsync(ILocalMailStore store, string id,
        string lease, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (current.Value is not { } owner) return store.MarkClaimedOperationCompletedAsync(id,lease,at,cancellationToken);
        RequireTarget(owner,store,id,lease); return owner.CompleteAsync(at);
    }
    public static Task<bool> CompleteMoveAsync(IProviderMessageIdentityStore store,
        Tapal.Core.Domain.QueuedMailOperation claim, string lease, Tapal.Core.Domain.RemoteMessageLocation destination,
        DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (current.Value is not { } owner) return store.CompleteClaimedProviderMoveAsync(claim,lease,destination,at,cancellationToken);
        RequireTarget(owner,store,claim.Id,lease);
        if (!ReferenceEquals(owner.Claim,claim)) throw new OperationReplayLeaseLostException(claim.Id);
        return owner.CompleteMoveAsync(destination,at);
    }
    public static Task<bool> AbortMoveAsync(IProviderMessageIdentityStore store,
        Tapal.Core.Domain.QueuedMailOperation claim, string lease, Tapal.Core.Domain.RemoteMessageLocation source,
        string destination, string reason, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (current.Value is not { } owner) return store.AbortClaimedProviderMoveAsync(claim,lease,source,destination,reason,at,cancellationToken);
        RequireTarget(owner,store,claim.Id,lease);
        if (!ReferenceEquals(owner.Claim,claim)) throw new OperationReplayLeaseLostException(claim.Id);
        return owner.AbortMoveAsync(source,destination,reason,at);
    }
    private static void RequireTarget(ClaimedProviderCompletionContext owner, object store, string id, string lease)
    {
        if (!ReferenceEquals(owner.Store,store) || owner.Claim.Id != id || owner.LeaseOwner != lease)
            throw new OperationReplayLeaseLostException(id);
    }

    internal static async Task RunProviderAsync(ClaimedProviderCompletionContext owner,
        OperationReplayLeaseOptions options, Func<CancellationToken, Task> body, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? provider = null; Exception? first = null;
        try
        {
            // The Sqlite owner records the actual task before the provider body
            // can run. This wrapper is itself part of its retained outer producer.
            provider = owner.RunOwnedProviderAsync(body, stop.Token);
            while (!provider.IsCompleted)
            {
                using var wake=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay=Task.Delay(options.RenewalInterval,wake.Token);
                var providerWon=false;
                try
                {
                    providerWon=await Task.WhenAny(provider,delay).ConfigureAwait(false)==provider;
                    if (!providerWon) await delay.ConfigureAwait(false);
                }
                finally
                {
                    wake.Cancel();
                    try { await delay.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (wake.IsCancellationRequested) { }
                }
                if (providerWon) break;
                var now = DateTimeOffset.UtcNow;
                if (!await owner.RenewAsync(now, now + options.Duration).ConfigureAwait(false))
                    throw new OperationReplayLeaseLostException(owner.Claim.Id);
            }
            await provider.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            first = error; owner.RecordFirstFailure(error);
            try { stop.Cancel(); } catch (Exception cleanup) { owner.RecordFirstFailure(cleanup); }
        }
        finally
        {
            if (provider is not null)
                try { await provider.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; owner.RecordFirstFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
