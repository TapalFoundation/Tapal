using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Dedicated distinct-target fence. Trusted composition supplies the real Data
/// target issuer and dedicated native backing; the target lifecycle already
/// exists. No existing-profile restore, imported writer, completion, cached
/// permission, implicit enrollment or Ready write is available here.
/// </summary>
public sealed class RuleSupportedRestoreTargetFenceSession : IAsyncDisposable
{
    private readonly IRuleSupportedRestoreTargetIssuer trustedIssuer;
    private readonly RuleSupportedRestoreTargetLease target;
    private readonly IRuleContinuityNativeBacking backing;
    private readonly Action<RuleSupportedRestoreFenceFact> retainKnown;
    private readonly object gate = new();
    private readonly RuleContinuityCatalogPhysicalPrerequisites? catalogPhysical;
    private readonly IAsyncDisposable physicalRetirementOwner;
    private Task? physicalClose;
    private Task<RuleSupportedRestoreFenceFact>? producer;
    private Task? close;
    private bool closing;
    private RuleContinuityNativeLease? native;
    private RuleContinuityMarkerFileSession? marker;
    private RuleContinuityNativeItemReceipt? anchorReceipt, keyReceipt;
    private RuleContinuityMarkerAcknowledgement? markerReceipt;
    private RuleSupportedRestoreFenceFact? known;
    private Exception? firstFailure;
    private RuleContinuityNativeWriteState nativeIntentState;
    private RuleContinuityMarkerWriteState markerState;

    public RuleSupportedRestoreTargetFenceSession(IRuleSupportedRestoreTargetIssuer trustedIssuer,
        RuleSupportedRestoreTargetLease actualTarget, IRuleContinuityNativeBacking actualBacking,
        Action<RuleSupportedRestoreFenceFact> callbackFreeKnownRetention)
        : this(trustedIssuer, actualTarget, actualBacking, callbackFreeKnownRetention, null)
    {
    }

    public RuleSupportedRestoreTargetFenceSession(IRuleSupportedRestoreTargetIssuer trustedIssuer,
        RuleSupportedRestoreTargetLease actualTarget, IRuleContinuityNativeBacking actualBacking,
        Action<RuleSupportedRestoreFenceFact> callbackFreeKnownRetention,
        Action? actualPhysicalRetirementGuard)
    {
        ArgumentNullException.ThrowIfNull(trustedIssuer); ArgumentNullException.ThrowIfNull(actualTarget);
        ArgumentNullException.ThrowIfNull(actualBacking); ArgumentNullException.ThrowIfNull(callbackFreeKnownRetention);
        this.trustedIssuer = trustedIssuer; target = actualTarget; backing = actualBacking;
        retainKnown = callbackFreeKnownRetention;
        catalogPhysical = actualPhysicalRetirementGuard is not null &&
            actualBacking is DesktopRuleContinuityNativeBacking desktop
            ? new RuleContinuityCatalogPhysicalPrerequisites(desktop) : null;
        if (catalogPhysical is not null && actualPhysicalRetirementGuard is not null)
            catalogPhysical.RetainLowerPhysicalRetirementGuard(actualPhysicalRetirementGuard);
        physicalRetirementOwner = new PhysicalRetirementOwner(this);
        RequireTarget();
    }
    // This exact owner joins physical B only; it grants no fence/effect authority.
    public IAsyncDisposable ActualPhysicalRetirementOwner => physicalRetirementOwner;
    public RuleContinuityNativeWriteState NativeIntentWriteState => nativeIntentState;
    public RuleContinuityMarkerWriteState FenceMarkerWriteState => markerState;
    public RuleSupportedRestoreFenceFact? KnownFence => Volatile.Read(ref known);
    public Exception? FirstFailure { get { lock (gate) return firstFailure; } }
    private void Record(Exception error) { lock (gate) firstFailure ??= error; }
    public bool OwnsKnownFence => !closing && KnownFence is not null && TargetCurrent() &&
        native is { IsCurrentlyOwned: true } actual && actual.OwnsReceipt(anchorReceipt) &&
        actual.OwnsReceipt(keyReceipt) && marker is { } file && markerReceipt is { } receipt &&
        file.OwnsAcknowledgement(receipt) && receipt.WholeMarkerSha256 == KnownFence.WholeMarkerSha256;

    public Task<RuleSupportedRestoreFenceFact> FenceAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (closing || producer is not null) throw Held();
            RequireTarget();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = catalogPhysical is null ? RunAsync(start.Task)
                : catalogPhysical.RunProducerAsync(() => RunAsync(start.Task));
            producer = actual;
            start.TrySetResult(true); return actual;
        }
    }
    private async Task<RuleSupportedRestoreFenceFact> RunAsync(Task start)
    {
        await start.ConfigureAwait(false);
        byte[]? encodedBytes = null;
        try
        {
            RequireTarget(); await RequirePristineAsync().ConfigureAwait(false);
            native = catalogPhysical is null
                ? await backing.AcquireAsync(target.TargetBinding, CancellationToken.None).ConfigureAwait(false)
                : await catalogPhysical.AcquireNativeAsync(target.TargetBinding).ConfigureAwait(false);
            var actualNative = native;
            if (actualNative.Binding != target.TargetBinding || !actualNative.IsCurrentlyOwned) throw Held();
            return await actualNative.RunRetainedAsync(async () =>
            {
                RequireTarget(); await RequirePristineAsync().ConfigureAwait(false);
                anchorReceipt = RequireRead(await actualNative.ReadExistingAsync(RuleContinuityNativeItem.Anchor,
                    CancellationToken.None).ConfigureAwait(false), actualNative, RuleContinuityNativeItem.Anchor);
                keyReceipt = RequireRead(await actualNative.ReadExistingAsync(RuleContinuityNativeItem.MarkerKey,
                    CancellationToken.None).ConfigureAwait(false), actualNative, RuleContinuityNativeItem.MarkerKey);
                marker = catalogPhysical is null ? new(target.PrivateRulesRoot, actualNative)
                    : catalogPhysical.CreateMarker(target.PrivateRulesRoot, actualNative);
                var observed = await marker.ReadExistingAsync(anchorReceipt, keyReceipt, CancellationToken.None).ConfigureAwait(false);
                var prior = RequireMarkerRead(observed, marker);
                var header = prior.Marker.Header;
                var actualAnchor = DecodeActualAnchor(actualNative, anchorReceipt, catalogPhysical);
                if (header.Binding != target.TargetBinding || header.AuthorityGeneration != target.AuthorityGeneration ||
                    header.Sequence != 1 || header.JournalHeadFloor != 0 || header.Stage != RuleContinuityAnchorStage.Ready ||
                    header.PublicationPending || header.CurrentOriginalId is not null || prior.Marker.Originals.Count != 0 ||
                    prior.WholeMarkerSha256 != target.EnrollmentWholeMarkerSha256 ||
                    RuleContinuityWholeMarkerCodec.Capture(header, Array.Empty<RuleContinuityMarkerOriginal>()).Sha256 != prior.WholeMarkerSha256 ||
                    actualAnchor.Stage != RuleContinuityAnchorStage.Ready || actualAnchor.PublicationPending ||
                    actualAnchor.WholeMarkerSha256 != prior.WholeMarkerSha256) throw Held();
                var candidate = RuleContinuityWholeMarkerCodec.Capture(header with
                    { Sequence = checked(header.Sequence + 1), Stage = RuleContinuityAnchorStage.SupportedRestoreHeld,
                      PublicationPending = true }, Array.Empty<RuleContinuityMarkerOriginal>());
                var h = candidate.Header;
                if (!RuleContinuityAnchorCodec.TryEncode(new(RuleContinuityAnchorCodec.FormatVersion,
                    h.AuthorityGeneration, h.Binding, h.Sequence, h.JournalHeadFloor, candidate.Sha256,
                    h.MarkerKeyBindingSha256, h.Stage, h.PublicationPending, null), out var encoded)) throw Held();
                encodedBytes = catalogPhysical is null ? encoded!.CopyUtf8Bytes()
                    : catalogPhysical.ProduceBuffer(encoded!.CopyUtf8Bytes);
                // Allocate the entire known fact before the first lower write.
                // Target generation/key and actual SQL head stay unchanged.
                var fact = new RuleSupportedRestoreFenceFact(h.Binding, target.CreationAttemptId,
                    h.AuthorityGeneration, h.Sequence, h.JournalHeadFloor, candidate.Sha256, h.MarkerKeyBindingSha256);
                RequireTarget(); await RequirePristineAsync().ConfigureAwait(false);
                nativeIntentState = RuleContinuityNativeWriteState.Unknown;
                var written = await actualNative.ReplaceExistingAsync(anchorReceipt, encodedBytes,
                    CancellationToken.None).ConfigureAwait(false);
                nativeIntentState = written.NativeWriteState; // first after actual completion
                anchorReceipt = RequireWrite(written, actualNative);
                // Actual native pending=true intent must precede the full file.
                RequireTarget(); await RequirePristineAsync().ConfigureAwait(false);
                markerState = RuleContinuityMarkerWriteState.Unknown;
                var published = await marker.PublishSupportedRestoreHeldAsync(prior, anchorReceipt, keyReceipt,
                    candidate, trustedIssuer, target).ConfigureAwait(false);
                markerState = published.WriteState; // first after actual completion
                markerReceipt = RequireMarkerWrite(published, marker, candidate);
                RequireTarget(); await RequirePristineAsync().ConfigureAwait(false);
                // Physical existing-native reread replaces the lower receipt;
                // read the whole authenticated file again using that exact one.
                anchorReceipt = RequireRead(await actualNative.ReadExistingAsync(RuleContinuityNativeItem.Anchor,
                    CancellationToken.None).ConfigureAwait(false), actualNative, RuleContinuityNativeItem.Anchor);
                RequireExact(actualNative, anchorReceipt, encodedBytes, catalogPhysical);
                var finalFile = await marker.ReadExistingAsync(anchorReceipt, keyReceipt, CancellationToken.None).ConfigureAwait(false);
                markerReceipt = RequireMarkerRead(finalFile, marker);
                if (markerReceipt.WholeMarkerSha256 != candidate.Sha256 ||
                    !markerReceipt.Marker.Bytes.AsSpan().SequenceEqual(candidate.Bytes)) throw Held();
                RequireTarget(); await RequirePristineAsync().ConfigureAwait(false);
                // FIRST retain the acknowledged physical fact before any later
                // callbacks/outer cleanup. Neither retention grants import.
                Volatile.Write(ref known, fact);
                retainKnown(fact);
                return fact;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { Record(error); throw; }
        finally
        {
            if (encodedBytes is not null)
                try
                {
                    if (catalogPhysical is null) CryptographicOperations.ZeroMemory(encodedBytes);
                    else catalogPhysical.RetireBuffer(encodedBytes);
                }
                catch (Exception retirementError) { Record(retirementError); }
            if (FirstFailure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
            // Native/marker remain real owned prerequisites of the target. Close
            // is outside this producer and performs no Ready/completion writes.
        }
    }
    private bool TargetCurrent() => ReferenceEquals(target.Issuer, trustedIssuer) && target.IsCurrentlyOwned &&
        trustedIssuer.OwnsTargetLease(target);
    private void RequireTarget()
    { if (!TargetCurrent() || closing) throw Held(); }
    private async Task RequirePristineAsync()
    {
        RequireTarget();
        var actual = await target.ObservePristineTargetAsync(CancellationToken.None).ConfigureAwait(false);
        if (actual.DatabaseEpoch != target.TargetBinding.DatabaseEpoch || actual.JournalHead != 0 ||
            actual.CompleteOriginalCount != 0 || !actual.AccountsEmpty) throw Held();
        RequireTarget();
    }
    private static RuleContinuityNativeItemReceipt RequireRead(RuleContinuityNativeOperationResult result,
        RuleContinuityNativeLease actual, RuleContinuityNativeItem item)
    {
        if (result.Failure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
        if (result.Operation != RuleContinuityNativeOperation.ExistingRead || result.NativeWriteState != RuleContinuityNativeWriteState.NotAttempted ||
            result.HeldReason is not null || result.Receipt is not { } receipt || receipt.Item != item ||
            receipt.Kind != RuleContinuityNativeReceiptKind.ExistingRead || !actual.OwnsReceipt(receipt)) throw Held();
        return receipt;
    }
    private static RuleContinuityNativeItemReceipt RequireWrite(RuleContinuityNativeOperationResult result, RuleContinuityNativeLease actual)
    {
        if (result.Failure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
        if (result.Operation != RuleContinuityNativeOperation.ReplaceExisting || result.NativeWriteState != RuleContinuityNativeWriteState.Accepted ||
            result.HeldReason is not null || result.Receipt is not { Item: RuleContinuityNativeItem.Anchor,
                Kind: RuleContinuityNativeReceiptKind.ReplacedAndReadBack } receipt || !actual.OwnsReceipt(receipt)) throw Held();
        return receipt;
    }
    private static RuleContinuityMarkerAcknowledgement RequireMarkerRead(RuleContinuityMarkerResult result, RuleContinuityMarkerFileSession file)
    {
        if (result.Failure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
        if (result.HeldReason is not null || result.WriteState != RuleContinuityMarkerWriteState.NotAttempted ||
            result.Acknowledgement is not { } receipt || !file.OwnsAcknowledgement(receipt)) throw Held();
        return receipt;
    }
    private static RuleContinuityMarkerAcknowledgement RequireMarkerWrite(RuleContinuityMarkerResult result,
        RuleContinuityMarkerFileSession file, RuleContinuityWholeMarker expected)
    {
        if (result.Failure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
        if (result.HeldReason is not null || result.WriteState != RuleContinuityMarkerWriteState.Accepted ||
            result.Acknowledgement is not { } receipt || receipt.WholeMarkerSha256 != expected.Sha256 || !file.OwnsAcknowledgement(receipt)) throw Held();
        return receipt;
    }
    private static RuleContinuityAnchorData DecodeActualAnchor(RuleContinuityNativeLease actual,
        RuleContinuityNativeItemReceipt receipt, RuleContinuityCatalogPhysicalPrerequisites? physical = null)
    {
        if (physical is null)
        {
            var bytes = actual.CopyExistingBytes(receipt);
            try { if (!RuleContinuityAnchorCodec.TryDecode(bytes, out var data)) throw Held(); return data!; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        var owned = physical.ProduceBuffer(() => actual.CopyExistingBytes(receipt));
        Exception? first = null;
        try { if (!RuleContinuityAnchorCodec.TryDecode(owned, out var data)) throw Held(); return data!; }
        catch (Exception error) { first = error; throw; }
        finally
        {
            try { physical.RetireBuffer(owned); }
            catch (Exception) when (first is not null) { /* The exact cached zeroing B remains under raw A. */ }
        }
    }
    private static void RequireExact(RuleContinuityNativeLease actual, RuleContinuityNativeItemReceipt receipt,
        byte[] expected, RuleContinuityCatalogPhysicalPrerequisites? physical = null)
    {
        if (physical is null)
        {
            var bytes = actual.CopyExistingBytes(receipt);
            try { if (!bytes.AsSpan().SequenceEqual(expected) || !actual.OwnsReceipt(receipt)) throw Held(); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return;
        }
        var owned = physical.ProduceBuffer(() => actual.CopyExistingBytes(receipt));
        Exception? first = null;
        try { if (!owned.AsSpan().SequenceEqual(expected) || !actual.OwnsReceipt(receipt)) throw Held(); }
        catch (Exception error) { first = error; throw; }
        finally
        {
            try { physical.RetireBuffer(owned); }
            catch (Exception) when (first is not null) { /* The actual failed array and task remain retained. */ }
        }
    }
    public ValueTask DisposeAsync()
    {
        if (catalogPhysical is not null)
        {
            catalogPhysical.RequireNotCurrentProducer();
            TaskCompletionSource admitted;
            lock (gate)
            {
                if (close is not null) return new(close);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                closing = true; close = admitted.Task;
            }
            _ = CloseOwnedPublicAsync(admitted); return new(admitted.Task);
        }
        lock (gate)
        {
            if (close is not null) return new(close);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = CloseAsync(start.Task, producer); closing = true; close = actual; start.TrySetResult(true); return new(actual);
        }
    }
    private async Task CloseOwnedPublicAsync(TaskCompletionSource completion)
    {
        try
        {
            try { await JoinPhysicalRetirementAsync().ConfigureAwait(false); }
            catch (Exception error) { Record(error); }
            if (FirstFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    // The dedicated desktop owner distinguishes actual physical retirement B
    // from an earlier failed fence producer A. Other public adapters preserve
    // their existing conservative close contract and ordinary public behavior.
    public Task JoinPhysicalRetirementAsync()
    {
        if (catalogPhysical is null) return DisposeAsync().AsTask();
        catalogPhysical.RequireNotCurrentProducer();
        TaskCompletionSource admitted;
        Task? actualProducer;
        lock (gate)
        {
            if (physicalClose is not null) return physicalClose;
            actualProducer = producer;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = true; physicalClose = admitted.Task;
        }
        _ = CloseOwnedPhysicalAsync(actualProducer, admitted); return admitted.Task;
    }

    private async Task CloseOwnedPhysicalAsync(Task? actualProducer, TaskCompletionSource completion)
    {
        try
        {
            if (actualProducer is not null)
                try { await actualProducer.ConfigureAwait(false); }
                catch (Exception error) { Record(error); }
            await catalogPhysical!.DisposeAsync().ConfigureAwait(false);
            marker = null; native = null; // genuine physical completion only
            completion.TrySetResult();
        }
        catch (Exception error) { Record(error); completion.TrySetException(error); }
    }

    private sealed class PhysicalRetirementOwner(RuleSupportedRestoreTargetFenceSession actual) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(actual.JoinPhysicalRetirementAsync());
    }

    private async Task CloseAsync(Task start, Task? actualProducer)
    {
        await start.ConfigureAwait(false);
        if (actualProducer is not null) try { await actualProducer.ConfigureAwait(false); } catch (Exception error) { Record(error); }
        var file = marker; marker = null;
        if (file is not null) try { await file.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { Record(error); }
        var actual = native; native = null;
        if (actual is not null) try { await actual.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { Record(error); }
        if (FirstFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private static InvalidOperationException Held() => new("Distinct restore target continuity remains held.");
}
