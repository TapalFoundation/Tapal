using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileTransferValidatedEnvelope
{
    private readonly object restoreTransferGate = new();
    private ProfileTransferRestoreEnvelopeOwner? restoreOwner;

    /// <summary>
    /// Explicit one-shot live owner transfer, not permission from the closed ACK.
    /// After transfer the caller must not use or dispose the original session.
    /// Ordinary item extraction is refused. This real owner can validate typed
    /// input compatibility; imported target writes/completion remain unavailable.
    /// The receiving target owner must join and close this owner.
    /// </summary>
    public ProfileTransferRestoreEnvelopeOwner TransferToSupportedRestore()
    {
        lock (restoreTransferGate)
        {
            if (restoreOwner is not null || !HasLiveRestoreStaging()) throw HeldRestoreTransfer();
            var owner = new ProfileTransferRestoreEnvelopeOwner(this);
            var drain = SealAdmissionAndJoinForTransferAsync();
            owner.RetainPriorDrain(drain); restoreOwner = owner;
            return owner;
        }
    }
    internal bool OwnsRestoreOwner(ProfileTransferRestoreEnvelopeOwner exact)
    {
        lock (restoreTransferGate)
            return ReferenceEquals(restoreOwner, exact) && HasLiveRestoreStaging();
    }
    internal ValueTask CloseRestoreOwnerAsync(ProfileTransferRestoreEnvelopeOwner exact)
    {
        lock (restoreTransferGate)
        {
            if (!ReferenceEquals(restoreOwner, exact)) throw HeldRestoreTransfer();
            return DisposeTransferredAsync();
        }
    }
    private bool HasLiveRestoreStaging()
    {
        var stage = Volatile.Read(ref encryptedStage);
        return Acknowledgement.Kind == ProfileTransferAcknowledgementKind.CompleteEnvelopeAuthenticated &&
            stage is not null && !stage.SafeFileHandle.IsClosed && stage.CanRead &&
            Volatile.Read(ref envelopeKey) is { Length: 32 } && Volatile.Read(ref header) is not null &&
            Volatile.Read(ref manifestHash) is { Length: 32 };
    }
    private void RefuseOrdinaryExtractionAfterRestoreTransfer()
    {
        lock (restoreTransferGate)
            if (restoreOwner is not null) throw HeldRestoreTransfer();
    }
    private static InvalidOperationException HeldRestoreTransfer() => new("The transferred restore input owner is held.");
}

/// <summary>
/// Constructible only by a complete authenticated live session. It retains that
/// actual session, not copied bytes/manifest/ACK as authority. This gives no SQL
/// write or target fence right. Closing joins the original session's real tasks.
/// </summary>
public sealed partial class ProfileTransferRestoreEnvelopeOwner : IAsyncDisposable
{
    private readonly ProfileTransferValidatedEnvelope source;
    private readonly object gate = new();
    private Task priorChildren = Task.CompletedTask;
    private IRuleSupportedRestoreTargetIssuer? admittedIssuer;
    private bool closing;
    private Task? close;
    internal ProfileTransferRestoreEnvelopeOwner(ProfileTransferValidatedEnvelope source) => this.source = source;
    internal void RetainPriorDrain(Task actualDrain) => priorChildren = actualDrain;
    public Task JoinPriorEnvelopeProducersAsync() => priorChildren;
    public ProfileTransferAcknowledgement AuthenticatedByteFact => source.Acknowledgement;
    public bool IsCurrentlyOwned { get { lock (gate) return !closing && source.OwnsRestoreOwner(this); } }
    public bool TryAdmitDistinctTarget(IRuleSupportedRestoreTargetIssuer actualIssuer)
    {
        ArgumentNullException.ThrowIfNull(actualIssuer);
        lock (gate)
        {
            if (closing || admittedIssuer is not null || !CanAdmitTargetAfterTypedInput() || !source.OwnsRestoreOwner(this)) return false;
            admittedIssuer = actualIssuer; return true;
        }
    }
    public bool OwnsDistinctTargetIssuer(IRuleSupportedRestoreTargetIssuer exact)
    { lock (gate) return ReferenceEquals(admittedIssuer, exact) && !closing && source.OwnsRestoreOwner(this); }
    public ValueTask DisposeAsync()
    {
        ProfileTransferRestoreInputSession.RequireNotCurrent(this);
        lock (gate)
        {
            if (close is not null) return new(close);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = CloseAsync(start.Task); closing = true; close = task; start.TrySetResult(true); return new(task);
        }
    }
    private async Task CloseAsync(Task start)
    {
        await start.ConfigureAwait(false); Exception? first = null;
        try { await priorChildren.ConfigureAwait(false); } catch (Exception error) { first = error; }
        try { await JoinTypedInputBeforeSourceCloseAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            first ??= error;
            // An uncertain typed child still owns actual buffers/staging and
            // this original source/key. A-only failure does not block retirement.
            if (typedInput is { PhysicalRetirementConfirmed: false }) ExceptionDispatchInfo.Capture(first).Throw();
        }
        try { await source.CloseRestoreOwnerAsync(this).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
