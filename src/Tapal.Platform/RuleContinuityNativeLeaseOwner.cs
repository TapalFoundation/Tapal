using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>First-error retention shared by the actual call and every cleanup.</summary>
public sealed class RuleContinuityNativeCallFacts
{
    private readonly PlatformPhysicalResourceCustody physical = new();
    public Exception? FirstFailure { get; private set; }
    public RuleContinuityNativeWriteState WriteState { get; set; }
    internal Exception? FirstRetirementFailure { get; private set; }
    public void Record(Exception error) => FirstFailure ??= error;
    private void RecordRetirement(Exception error)
    {
        FirstRetirementFailure ??= error;
        FirstFailure ??= error;
        physical.RecordRetirementFailure(error);
    }
    internal PlatformPhysicalResourceCustody.Slot ReserveHelper() => physical.Reserve();
    internal void RetireHelper(PlatformPhysicalResourceCustody.Slot actual)
    { try { actual.DisposeSynchronous(); } catch (Exception error) { RecordRetirement(error); } }
    internal async ValueTask RetireHelpersAsync()
    {
        try { await physical.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { RecordRetirement(error); throw; }
    }
    public void Cleanup(Action action)
    {
        // Preserve the existing adapter API. Desktop adapters reserve these
        // slots before the OS factory; legacy mobile callers remain separate.
        try
        {
            var slot = ReserveHelper();
            slot.AdoptCleanup(action);
            RetireHelper(slot);
        }
        catch (Exception error) { RecordRetirement(error); }
    }
}

/// <summary>
/// Actual adapter coordinator. No platform factory is selected by current UI.
/// The operation gate is retained until synchronous OS/JNI calls and readback
/// settle. After gate admission, cancellation is not passed into those calls.
/// A failed mutation poisons this lease; a later read cannot clear uncertainty.
/// </summary>
public abstract class RuleContinuityNativeLeaseOwner : RuleContinuityNativeLease
{
    public const string NativeService = "com.tapal.rules.continuity.v1";
    public const int MarkerKeyBytes = 32;
    private readonly IRuleFreshProfileCreationIssuer? trustedFreshIssuer;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly object closeGate = new();
    private const int MaximumRetainedOperations = 64;
    private static readonly AsyncLocal<NativeProducer?> CurrentProducer = new();
    private readonly List<NativeProducer> producers = new();
    private readonly List<RuleContinuityNativeCallFacts> calls = new();
    private readonly List<RuleContinuityMarkerFileSession> markers = new();
    private readonly TaskCompletionSource<bool> physicalCloseCompletion =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> outwardCloseCompletion =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RuleContinuityNativeCallFacts closeFacts = new();
    private RuleContinuityNativeAcquisitionCustody? desktopAcquisition;
    private Task? closeTask;
    private Task? actualCloseRunner;
    private Exception? firstRetirementFailure;
    private int closing;
    private int poisoned;
    private Exception? firstLeaseFailure;

    protected RuleContinuityNativeLeaseOwner(RuleContinuityProfileBinding binding,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer) : base(binding)
    { RequireBinding(binding); this.trustedFreshIssuer = trustedFreshIssuer; }

    protected abstract bool ExclusionIsHeld { get; }
    protected abstract void ValidateExclusion();
    protected abstract byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts);
    // False is a duplicate/refusal, never a successful fresh add.
    protected abstract bool AddCore(RuleContinuityNativeItem item, byte[] candidate,
        RuleContinuityNativeCallFacts facts);
    protected abstract void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate,
        RuleContinuityNativeCallFacts facts);
    protected abstract ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts);

    public override bool IsCurrentlyOwned => Volatile.Read(ref closing) == 0 &&
    Volatile.Read(ref poisoned) == 0 && ExclusionIsHeld;

    public static void RequireBinding(RuleContinuityProfileBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!LowerHex(binding.InstallationId, 32) || !LowerHex(binding.ProfileFingerprint, 64) ||
            !LowerHex(binding.DatabaseEpoch, 32)) throw new ArgumentException("Invalid Rules binding.");
    }
    private static bool LowerHex(string? value, int count) => value is not null && value.Length == count &&
    value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    protected string ItemName(RuleContinuityNativeItem item) =>
    $"{Binding.InstallationId}/{Binding.ProfileFingerprint}/{(item == RuleContinuityNativeItem.Anchor ? "anchor" : "marker-key")}";

    protected void RequireValue(RuleContinuityNativeItem item, ReadOnlySpan<byte> value)
    {
        if (!Enum.IsDefined(item)) throw new ArgumentException("Unknown Rules native slot.");
        if (item == RuleContinuityNativeItem.MarkerKey)
        {
            if (value.Length != MarkerKeyBytes) throw new InvalidDataException("Rules marker key has invalid size.");
            return;
        }
        if (!RuleContinuityAnchorCodec.TryDecode(value, out var data) || data!.Binding != Binding)
        throw new InvalidDataException("Rules anchor is malformed or belongs to a different binding.");
    }

    protected static int MaximumItemBytes(RuleContinuityNativeItem item) =>
    item == RuleContinuityNativeItem.MarkerKey ? MarkerKeyBytes : RuleContinuityAnchorCodec.MaximumUtf8Bytes;

    public override Task<RuleContinuityNativeOperationResult> ReadExistingAsync(
        RuleContinuityNativeItem item, CancellationToken cancellationToken) =>
    ExecuteOwnedAsync(RuleContinuityNativeOperation.ExistingRead, item, null, null, null, cancellationToken);

    public override Task<RuleContinuityNativeOperationResult> AddFreshIfAbsentAsync(
        RuleContinuityNativeItem item, ReadOnlyMemory<byte> candidate,
        IRuleFreshProfileCreationReceipt actualCreation, CancellationToken cancellationToken) =>
    ExecuteOwnedAsync(RuleContinuityNativeOperation.AddFreshIfAbsent, item, candidate, null, actualCreation, cancellationToken);

    public override Task<RuleContinuityNativeOperationResult> ReplaceExistingAsync(
        RuleContinuityNativeItemReceipt expected, ReadOnlyMemory<byte> candidate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Item != RuleContinuityNativeItem.Anchor)
        throw new InvalidOperationException("Established Rules marker keys cannot be replaced.");
        return ExecuteOwnedAsync(RuleContinuityNativeOperation.ReplaceExisting, expected.Item,
            candidate, expected, null, cancellationToken);
    }

    private bool OwnsFresh(IRuleFreshProfileCreationReceipt? creation) => creation is not null &&
    trustedFreshIssuer is not null && ReferenceEquals(creation.Issuer, trustedFreshIssuer) &&
    creation.Binding == Binding && creation.IsCurrentlyOwned &&
    trustedFreshIssuer.OwnsReceipt(creation);

    private Task<RuleContinuityNativeOperationResult> ExecuteOwnedAsync(
        RuleContinuityNativeOperation operation, RuleContinuityNativeItem item,
        ReadOnlyMemory<byte>? candidate, RuleContinuityNativeItemReceipt? expected,
        IRuleFreshProfileCreationReceipt? creation, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(item)) return Task.FromException<RuleContinuityNativeOperationResult>(
            new ArgumentException("Unknown Rules native slot."));
        var completion = new TaskCompletionSource<RuleContinuityNativeOperationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new NativeProducer(this) { Outward = ObserveActualResultAsync(completion.Task) };
        producer.Factory = (Func<Task<RuleContinuityNativeOperationResult>>)(() => ExecuteAndConfirmAsync(
            operation, item, candidate, expected, creation, cancellationToken));
        lock (closeGate)
        {
            if (!IsCurrentlyOwned)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(Held(operation, new(), RuleContinuityAuthorityHeldReason.OwnershipUnavailable));
            }
            AdmitProducer(producer);
        }
        producer.Runner = RunActualRetainedAsync((Func<Task<RuleContinuityNativeOperationResult>>)producer.Factory,
            producer, completion, recordFailure: false);
        return (Task<RuleContinuityNativeOperationResult>)producer.Outward;
    }

    private async Task<RuleContinuityNativeOperationResult> ExecuteAndConfirmAsync(
        RuleContinuityNativeOperation operation, RuleContinuityNativeItem item,
        ReadOnlyMemory<byte>? candidate, RuleContinuityNativeItemReceipt? expected,
        IRuleFreshProfileCreationReceipt? creation, CancellationToken cancellationToken)
    {
        var result = await ExecuteAsync(operation, item, candidate, expected, creation,
            cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref firstRetirementFailure) is not { } retirement) return result;
        // The original body result preserves actual acceptance/readback facts.
        // Failed physical helper retirement cannot yield a live native receipt.
        return result with
        {
            HeldReason = result.NativeWriteState is RuleContinuityNativeWriteState.Accepted or RuleContinuityNativeWriteState.Unknown
            ? RuleContinuityAuthorityHeldReason.PublicationUncertain : RuleContinuityAuthorityHeldReason.OwnershipUnavailable,
            Receipt = null,
            Failure = result.Failure ?? Volatile.Read(ref firstLeaseFailure) ?? retirement
        };
    }

    private async Task<RuleContinuityNativeOperationResult> ExecuteAsync(
        RuleContinuityNativeOperation operation, RuleContinuityNativeItem item,
        ReadOnlyMemory<byte>? candidate, RuleContinuityNativeItemReceipt? expected,
        IRuleFreshProfileCreationReceipt? creation, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(item)) throw new ArgumentException("Unknown Rules native slot.");
        byte[]? ownedCandidate = null;
        byte[]? observed = null;
        byte[]? expectedCopy = null;
        PlatformPhysicalResourceCustody.Slot? candidateSlot = null;
        PlatformPhysicalResourceCustody.Slot? observedSlot = null;
        PlatformPhysicalResourceCustody.Slot? expectedSlot = null;
        var gateHeld = false;
        var admitted = false;
        var facts = new RuleContinuityNativeCallFacts();
        lock (closeGate)
        {
            if (calls.Count >= MaximumRetainedOperations)
            throw new InvalidOperationException("Rules native call custody is full.");
            calls.Add(facts);
        }
        RuleContinuityNativeItemReceipt? retained = null;
        RuleContinuityAuthorityHeldReason? held = null;
        var kind = RuleContinuityNativeReceiptKind.ExistingRead;
        try
        {
            // Adopt private buffer fields before copy/read/receipt factories.
            candidateSlot = facts.ReserveHelper();
            candidateSlot.AdoptCleanup(() =>
            { if (ownedCandidate is not null) { CryptographicOperations.ZeroMemory(ownedCandidate); ownedCandidate = null; } });
            observedSlot = facts.ReserveHelper();
            observedSlot.AdoptCleanup(() =>
            { if (observed is not null) { CryptographicOperations.ZeroMemory(observed); observed = null; } });
            expectedSlot = facts.ReserveHelper();
            expectedSlot.AdoptCleanup(() =>
            { if (expectedCopy is not null) { CryptographicOperations.ZeroMemory(expectedCopy); expectedCopy = null; } });
            // Bound before copying caller memory; marker-key stays private.
            if (candidate is { } source)
            {
                if (source.Length > MaximumItemBytes(item)) throw new InvalidDataException("Rules native candidate exceeds its finite slot.");
                ownedCandidate = source.ToArray(); RequireValue(item, ownedCandidate);
                if (operation == RuleContinuityNativeOperation.AddFreshIfAbsent && item == RuleContinuityNativeItem.Anchor &&
                    (!RuleContinuityAnchorCodec.TryDecode(ownedCandidate, out var freshData) ||
                    freshData!.Stage != RuleContinuityAnchorStage.EnrollmentPending))
                throw new InvalidDataException("Fresh Rules anchor must be enrollment-pending data.");
            }
            await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateHeld = true;
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentlyOwned) return Held(operation, facts, RuleContinuityAuthorityHeldReason.OwnershipUnavailable);
            ValidateExclusion();
            if (operation == RuleContinuityNativeOperation.AddFreshIfAbsent && !OwnsFresh(creation))
            return Held(operation, facts, RuleContinuityAuthorityHeldReason.EnrollmentUncertain);
            if (operation == RuleContinuityNativeOperation.ReplaceExisting && !OwnsReceipt(expected))
            return Held(operation, facts, RuleContinuityAuthorityHeldReason.OwnershipUnavailable);
            // Recheck after the trusted creator's synchronous ownership hook.
            if (!IsCurrentlyOwned) return Held(operation, facts, RuleContinuityAuthorityHeldReason.OwnershipUnavailable);

            admitted = true;
            observed = ReadCore(item, facts);
            if (observed is not null) RequireValue(item, observed);
            if (facts.FirstFailure is not null) throw facts.FirstFailure;
            if (operation == RuleContinuityNativeOperation.ExistingRead)
            {
                if (observed is null) held = item == RuleContinuityNativeItem.MarkerKey ?
                RuleContinuityAuthorityHeldReason.ChangedOrMissingKey : RuleContinuityAuthorityHeldReason.MissingPriorAuthority;
            }
            else if (operation == RuleContinuityNativeOperation.AddFreshIfAbsent)
            {
                if (observed is not null) kind = RuleContinuityNativeReceiptKind.DuplicateObserved;
                else
                {
                    if (!OwnsFresh(creation) || !IsCurrentlyOwned)
                    return Held(operation, facts, RuleContinuityAuthorityHeldReason.EnrollmentUncertain);
                    facts.WriteState = RuleContinuityNativeWriteState.Unknown;
                    var added = AddCore(item, ownedCandidate!, facts);
                    kind = added ? RuleContinuityNativeReceiptKind.AddedAndReadBack : RuleContinuityNativeReceiptKind.DuplicateObserved;
                    observed = ReadCore(item, facts);
                    if (observed is null) throw new InvalidDataException("Rules native add readback is missing.");
                    RequireValue(item, observed);
                    if (added && !CryptographicOperations.FixedTimeEquals(observed, ownedCandidate!))
                    throw new InvalidDataException("Rules native add readback differs.");
                    if (!added) held = RuleContinuityAuthorityHeldReason.EnrollmentUncertain;
                }
                // Duplicate data is still not fresh creation or enrollment.
                if (kind == RuleContinuityNativeReceiptKind.DuplicateObserved)
                held = RuleContinuityAuthorityHeldReason.EnrollmentUncertain;
                if (!OwnsFresh(creation)) held = RuleContinuityAuthorityHeldReason.EnrollmentUncertain;
            }
            else
            {
                expectedCopy = CopyExistingBytes(expected!);
                if (observed is null || !CryptographicOperations.FixedTimeEquals(observed, expectedCopy))
                {
                    Interlocked.Exchange(ref poisoned, 1); RetireNativeReceipts();
                    return Held(operation, facts, RuleContinuityAuthorityHeldReason.RestoredOrRegressedHistory);
                }
                if (!RuleContinuityAnchorCodec.TryDecode(expectedCopy, out var previousData) ||
                    !RuleContinuityAnchorCodec.TryDecode(ownedCandidate!, out var proposedData) ||
                    proposedData!.AuthorityGeneration != previousData!.AuthorityGeneration ||
                    proposedData.MarkerKeyBindingSha256 != previousData.MarkerKeyBindingSha256 ||
                    proposedData.Sequence < previousData.Sequence || proposedData.JournalHeadFloor < previousData.JournalHeadFloor)
                {
                    RetireNativeReceipts(); Interlocked.Exchange(ref poisoned, 1);
                    return Held(operation, facts, RuleContinuityAuthorityHeldReason.RestoredOrRegressedHistory);
                }
                facts.RetireHelper(observedSlot);
                if (facts.FirstFailure is { } retirement) throw retirement;
                observedSlot = facts.ReserveHelper();
                observedSlot.AdoptCleanup(() =>
                { if (observed is not null) { CryptographicOperations.ZeroMemory(observed); observed = null; } });
                if (!IsCurrentlyOwned || !OwnsReceipt(expected))
                return Held(operation, facts, RuleContinuityAuthorityHeldReason.OwnershipUnavailable);
                facts.WriteState = RuleContinuityNativeWriteState.Unknown;
                ReplaceCore(item, ownedCandidate!, facts);
                observed = ReadCore(item, facts);
                if (observed is null) throw new InvalidDataException("Rules native replacement readback is missing.");
                RequireValue(item, observed);
                if (!CryptographicOperations.FixedTimeEquals(observed, ownedCandidate!))
                throw new InvalidDataException("Rules native replacement readback differs.");
                kind = RuleContinuityNativeReceiptKind.ReplacedAndReadBack;
            }
            ValidateExclusion();
            if (facts.FirstFailure is not null) throw facts.FirstFailure;
            if (!IsCurrentlyOwned) held = RuleContinuityAuthorityHeldReason.OwnershipUnavailable;
            if (facts.WriteState == RuleContinuityNativeWriteState.Unknown)
            held = RuleContinuityAuthorityHeldReason.PublicationUncertain;
            if (held is not null)
            {
                RetireNativeReceipt(item);
                if (facts.WriteState is RuleContinuityNativeWriteState.Accepted or RuleContinuityNativeWriteState.Unknown)
                {
                    Interlocked.Exchange(ref poisoned, 1); RetireNativeReceipts();
                    held = RuleContinuityAuthorityHeldReason.PublicationUncertain;
                }
            }
            if (held is null && observed is not null)
            {
                retained = RetainActualNativeReceipt(item, kind, observed);
                observed = null; // Receipt owns bytes only after all native cleanup/readback.
            }
        }
        catch (OperationCanceledException error) when (!admitted && cancellationToken.IsCancellationRequested)
        { facts.Record(error); throw; }
        catch (Exception error)
        {
            facts.Record(error); RecordLeaseFailure(facts.FirstFailure!);
            Interlocked.Exchange(ref poisoned, 1);
            facts.Cleanup(RetireNativeReceipts);
            held = facts.WriteState is RuleContinuityNativeWriteState.Accepted or RuleContinuityNativeWriteState.Unknown ?
            RuleContinuityAuthorityHeldReason.PublicationUncertain : RuleContinuityAuthorityHeldReason.OwnershipUnavailable;
        }
        finally
        {
            // Preserve the original private-buffer cleanup order and attempt
            // every independent helper through its cached actual close.
            if (candidateSlot is not null) facts.RetireHelper(candidateSlot);
            if (observedSlot is not null) facts.RetireHelper(observedSlot);
            if (expectedSlot is not null) facts.RetireHelper(expectedSlot);
            try
            {
                await facts.RetireHelpersAsync().ConfigureAwait(false);
                lock (closeGate) calls.Remove(facts);
            }
            catch (Exception retirement)
            {
                if (facts.FirstFailure is { } prior && !ReferenceEquals(prior, retirement)) RecordLeaseFailure(prior);
                RecordNativeRetirementFailure(retirement);
            }
            finally
            {
                if (gateHeld)
                {
                    try { operationGate.Release(); }
                    catch (Exception retirement)
                    {
                        if (facts.FirstFailure is { } prior) RecordLeaseFailure(prior);
                        RecordNativeRetirementFailure(retirement);
                    }
                }
            }
        }
        if (!IsCurrentlyOwned && retained is not null)
        { held = RuleContinuityAuthorityHeldReason.OwnershipUnavailable; retained = null; }
        return new(operation, facts.WriteState, held, retained, facts.FirstFailure);
    }

    private static RuleContinuityNativeOperationResult Held(RuleContinuityNativeOperation operation,
        RuleContinuityNativeCallFacts facts, RuleContinuityAuthorityHeldReason reason) =>
    new(operation, facts.WriteState, reason, null, facts.FirstFailure);

    private void RecordLeaseFailure(Exception failure) =>
    Interlocked.CompareExchange(ref firstLeaseFailure, failure, null);

    internal void RetainActualMarkerPhysicalPrerequisite(RuleContinuityMarkerFileSession actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        lock (closeGate)
        {
            // Only genuine cached completed physical tasks reclaim successful
            // slots. A caller's receipt/facts/Boolean cannot clear this registry.
            for (var i = markers.Count - 1; i >= 0; i--)
            if (markers[i].ActualCachedPhysicalRetirement is { IsCompletedSuccessfully: true }) markers.RemoveAt(i);
            if (!actual.HasActualNativeOwner(this) || closeTask is not null || closing != 0 ||
                markers.Contains(actual) || markers.Count >= MaximumRetainedOperations)
            throw new InvalidOperationException("Rules marker physical prerequisite admission is held.");
            markers.Add(actual); // exact constructed memory owner before its first operation
        }
    }
    internal void AttachDesktopAcquisitionCustody(RuleContinuityNativeAcquisitionCustody actual)
    {
        lock (closeGate)
        {
            if (desktopAcquisition is not null || closeTask is not null)
            throw new InvalidOperationException("Rules native acquisition owner is already assigned.");
            desktopAcquisition = actual;
        }
    }
    internal void RecordNativeAcquisitionFailure(Exception error) => RecordLeaseFailure(error);
    protected void RecordNativeRetirementFailure(Exception error)
    {
        Interlocked.CompareExchange(ref firstRetirementFailure, error, null);
        Interlocked.Exchange(ref poisoned, 1);
    }

    private void AdmitProducer(NativeProducer producer)
    {
        if (producers.Count >= MaximumRetainedOperations)
        throw new InvalidOperationException("Rules native producer custody is full.");
        producers.Add(producer);
    }

    public override Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        // Allocate only memory before admission. The exact factory and its
        // actual task remain retained through the genuine settlement promise.
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new NativeProducer(this) { Factory = actualProducer,
            Outward = ObserveActualResultAsync(completion.Task) };
        lock (closeGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentlyOwned) throw new InvalidOperationException("Rules native producer admission is held.");
            AdmitProducer(producer);
        }
        producer.Runner = RunActualRetainedAsync(actualProducer, producer, completion, recordFailure: true);
        return (Task<T>)producer.Outward;
    }

    private static async Task<T> ObserveActualResultAsync<T>(Task<T> actual) =>
    await actual.ConfigureAwait(false);

    private async Task RunActualRetainedAsync<T>(Func<Task<T>> actualProducer, NativeProducer producer,
        TaskCompletionSource<T> completion, bool recordFailure)
    {
        var previous = CurrentProducer.Value;
        producer.Previous = previous;
        T? value = default;
        Exception? first = null;
        try
        {
            CurrentProducer.Value = producer;
            producer.Actual = actualProducer() ?? throw new InvalidOperationException("Rules producer returned no task.");
            value = await ((Task<T>)producer.Actual).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            first = error;
            if (recordFailure) RecordLeaseFailure(error);
        }
        finally
        {
            try { CurrentProducer.Value = previous; }
            catch (Exception retirement)
            {
                RecordNativeRetirementFailure(retirement);
                first ??= retirement;
            }
            finally
            {
                // Publication follows this exact producer's context retirement.
                // A cleanup failure never replaces its previously retained A.
                if (first is null) completion.TrySetResult(value!);
                else completion.TrySetException(first);
                producer.Settled.TrySetResult(true);
                lock (closeGate) producers.Remove(producer);
            }
        }
    }

    internal void RequireNotCurrentNativeProducer()
    {
        for (var current = CurrentProducer.Value; current is not null; current = current.Previous)
        if (ReferenceEquals(current.Owner, this) && !current.Settled.Task.IsCompleted)
        throw new InvalidOperationException("Rules native close cannot wait for its own producer.");
    }

    private Task StartActualClose()
    {
        RequireNotCurrentNativeProducer();
        RuleContinuityMarkerFileSession[] markerAncestors;
        lock (closeGate) markerAncestors = markers.ToArray();
        foreach (var marker in markerAncestors) marker.RequireNotCurrentMarkerProducer();
        NativeProducer[]? actual = null;
        var start = false;
        lock (closeGate)
        {
            if (closeTask is null)
            {
                actual = producers.ToArray(); // before publishing a close promise
                Interlocked.Exchange(ref closing, 1);
                closeTask = outwardCloseCompletion.Task;
                start = true;
            }
        }
        if (start) actualCloseRunner = CloseActualAsync(actual!);
        return closeTask;
    }

    public override ValueTask DisposeAsync() => new(StartActualClose());

    internal Task ClosePhysicalAsync()
    {
        _ = StartActualClose();
        return physicalCloseCompletion.Task;
    }

    private async Task CloseActualAsync(NativeProducer[] actualProducers)
    {
        Exception? physicalFailure = null;
        var gateHeld = false;
        try
        {
            foreach (var producer in actualProducers)
            {
                await producer.Settled.Task.ConfigureAwait(false);
                if (producer.Outward is { } outward)
                {
                    // This async observation preserves the original exception
                    // and cancellation shape. Its body failure is not close B.
                    try { await outward.ConfigureAwait(false); } catch { }
                }
            }
            RuleContinuityMarkerFileSession[] actualMarkers;
            lock (closeGate) actualMarkers = markers.ToArray();
            foreach (var marker in actualMarkers)
            {
                try { await marker.JoinPhysicalRetirementAsync().ConfigureAwait(false); lock (closeGate) markers.Remove(marker); }
                catch (Exception error) { physicalFailure ??= error; RecordNativeRetirementFailure(error); }
            }
            // Failed marker resources/queued gate tasks stay strong in the exact
            // retained sessions. Native receipts and exclusion stay underneath.
            if (physicalFailure is not null)
            ExceptionDispatchInfo.Capture(physicalFailure).Throw();
            await operationGate.WaitAsync().ConfigureAwait(false);
            gateHeld = true;
            RuleContinuityNativeCallFacts[] actualCalls;
            lock (closeGate) actualCalls = calls.ToArray();
            // All independent helper owners receive their one cached attempt.
            // Any uncertainty keeps the lower native exclusion physically held.
            foreach (var call in actualCalls)
            {
                try
                {
                    await call.RetireHelpersAsync().ConfigureAwait(false);
                    lock (closeGate) calls.Remove(call);
                }
                catch (Exception error) { physicalFailure ??= error; RecordNativeRetirementFailure(error); }
            }
            physicalFailure = Volatile.Read(ref firstRetirementFailure) ?? physicalFailure;
            // Issued receipt buffers are independent of failed OS call helpers.
            // Attempt their actual retirement while lower exclusion stays held.
            try { RetireNativeReceipts(); }
            catch (Exception error) { physicalFailure ??= error; RecordNativeRetirementFailure(error); }
            // Domain copies and displaced receipt bytes are independent of
            // call helper slots. Their actual cached retirement must be joined
            // even after an earlier helper B, before lower exclusion release.
            try { await RetireNativeBufferCustodyAsync().ConfigureAwait(false); }
            catch (Exception error) { physicalFailure ??= error; RecordNativeRetirementFailure(error); }
            // The semaphore belongs above native exclusion. Retire its actual
            // hold before releasing the lower descriptor; no producer is live.
            if (gateHeld)
            {
                gateHeld = false;
                try { operationGate.Release(); }
                catch (Exception error) { physicalFailure ??= error; RecordNativeRetirementFailure(error); }
            }
            if (physicalFailure is null)
            {
                try
                {
                    await ReleaseExclusionAsync(closeFacts).ConfigureAwait(false);
                    await closeFacts.RetireHelpersAsync().ConfigureAwait(false);
                }
                catch (Exception error) { physicalFailure = error; RecordNativeRetirementFailure(error); }
            }
            if (physicalFailure is null) desktopAcquisition?.ConfirmActualNativeRetirement(this);
        }
        catch (Exception error) { physicalFailure ??= error; RecordNativeRetirementFailure(error); }
        finally
        {
            if (gateHeld)
            {
                try { operationGate.Release(); }
                catch (Exception error) { physicalFailure ??= error; RecordNativeRetirementFailure(error); }
            }
            physicalFailure = Volatile.Read(ref firstRetirementFailure) ?? physicalFailure;
            if (physicalFailure is null) physicalCloseCompletion.TrySetResult(true);
            else physicalCloseCompletion.TrySetException(physicalFailure);
            var outwardFailure = Volatile.Read(ref firstLeaseFailure) ?? physicalFailure;
            if (outwardFailure is null) outwardCloseCompletion.TrySetResult(true);
            else outwardCloseCompletion.TrySetException(outwardFailure);
        }
    }

    private sealed class NativeProducer(RuleContinuityNativeLeaseOwner owner)
    {
        internal readonly RuleContinuityNativeLeaseOwner Owner = owner;
        internal readonly TaskCompletionSource<bool> Settled =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal NativeProducer? Previous;
        internal Delegate? Factory;
        internal Task? Actual;
        internal Task? Runner;
        internal Task? Outward;
    }
}
