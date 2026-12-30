using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class RuleOriginalContinuityStoreCoordinator : IRuleOriginalSourceContinuityInspector
{
    private const int MaximumSourceInspectionLeases = 16;
    private readonly object sourceInspectionGate = new();
    private readonly HashSet<SourceInspectionLease> sourceInspectionLeases = new(MaximumSourceInspectionLeases);
    private readonly HashSet<SourceFacts> sourceInspectionFacts = new(64);
    private IRuleOriginalSourceReadOwnerIssuer? sourceReadOwnerIssuer;

    public string PrivateRulesRoot => existingPrivateRulesRoot;

    public void BindSourceReadOwnerIssuer(IRuleOriginalSourceReadOwnerIssuer issuer)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        lock (sourceInspectionGate)
        {
            if (sourceReadOwnerIssuer is not null && !ReferenceEquals(sourceReadOwnerIssuer, issuer))
                throw new InvalidOperationException("Rules source read issuer is already bound.");
            sourceReadOwnerIssuer = issuer;
        }
    }

    public Task<RuleOriginalSourceInspectionLease> AcquireSourceInspectionAsync(
        RuleOriginalSourceReadContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context); cancellationToken.ThrowIfCancellationRequested();
        if (!OwnsSourceContext(context)) throw SourceHeld();
        SourceInspectionLease lease;
        lock (sourceInspectionGate)
        {
            if (sourceInspectionLeases.Count >= MaximumSourceInspectionLeases || sourceInspectionFacts.Count >= 64) throw SourceHeld();
            lease = new(this, context);
            // No physical producer is launched by registration.
            sourceInspectionLeases.Add(lease);
            sourceInspectionFacts.Add(lease.Facts);
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OwnsSourceInspectionLease(lease)) throw SourceHeld();
            return Task.FromResult<RuleOriginalSourceInspectionLease>(lease);
        }
        catch
        {
            ForgetSourceLease(lease);
            ForgetSourceFacts(lease.Facts);
            throw;
        }
    }

    public bool OwnsSourceInspectionLease(RuleOriginalSourceInspectionLease lease)
    {
        if (lease is not SourceInspectionLease exact || !ReferenceEquals(exact.Owner, this) || !exact.Open) return false;
        lock (sourceInspectionGate) if (!sourceInspectionLeases.Contains(exact)) return false;
        // Trusted issuer callbacks are outside the inspector's registry lock.
        return OwnsSourceContext(exact.Context) && exact.Open;
    }

    public bool OwnsSourceInspectionFacts(RuleOriginalSourceContinuityFacts facts)
    {
        if (facts is not SourceFacts exact || !ReferenceEquals(exact.Owner, this) || !exact.OriginIssued || !exact.BuffersOwned) return false;
        lock (sourceInspectionGate) return sourceInspectionFacts.Contains(exact) && exact.OriginIssued && exact.BuffersOwned;
    }

    private bool OwnsSourceContext(RuleOriginalSourceReadContext context)
    {
        IRuleOriginalSourceReadOwnerIssuer? expected;
        lock (sourceInspectionGate) expected = sourceReadOwnerIssuer;
        return expected is not null && ReferenceEquals(context.Issuer, expected) &&
            context.Binding == Binding && string.Equals(context.PrivateRulesRoot, existingPrivateRulesRoot, StringComparison.Ordinal) &&
            context.IsCurrentlyOwned && expected.OwnsSourceReadContext(context) && context.IsCurrentlyOwned;
    }
    private void ForgetSourceLease(SourceInspectionLease lease)
    { lock (sourceInspectionGate) sourceInspectionLeases.Remove(lease); }
    private void ForgetSourceFacts(SourceFacts facts)
    { lock (sourceInspectionGate) sourceInspectionFacts.Remove(facts); }
    private static InvalidOperationException SourceHeld() => new("Rules source read ownership is held.");

    // Actual invocation frames are retained before callbacks and remain linked
    // through nested owners. A copied execution context alone cannot keep an
    // already settled producer live or grant any read/retirement authority.
    private static readonly AsyncLocal<SourceInvocation?> CurrentSourceInvocation = new();

    private sealed class SourceInvocation(object owner)
    {
        internal readonly object Owner = owner;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal SourceInvocation? Parent;
        internal Task? ActualTask;
        internal Task? ActualConsumerTask;
        internal Exception? RetirementFailure;
        internal bool IsLive => !Settlement.Task.IsCompleted || ActualTask is { IsCompleted: false };
    }

    private static void RequireNotCurrentSourceProducer(object owner)
    {
        for (var frame = CurrentSourceInvocation.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, owner) && frame.IsLive) throw SourceHeld();
    }

    private sealed class SourceInspectionLease : RuleOriginalSourceInspectionLease
    {
        private readonly object gate = new();
        private readonly SourceFacts facts;
        private Task<RuleOriginalSourceContinuityFacts>? actualRead;
        // One-shot private read registry: this exact invocation and its actual
        // producer task are retained through physical close, including failure.
        private SourceInvocation? readInvocation;
        private Task? closeProducer;
        private readonly PlatformPhysicalResourceCustody sourceHelpers = new();
        private readonly PlatformPhysicalResourceCustody.Slot anchorCopyHelper;
        private byte[]? actualAnchorCopy;
        private Task? close;
        private int closing;
        private bool factsTransferred;
        private readonly TaskCompletionSource physicalRetirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Exception? firstPhysicalRetirementFailure;
        private RuleContinuityNativeAcquisitionCustody? actualNativeAcquisition;
        private bool ordinaryNativeAcquisitionStarted, ordinaryNativeRetirementConfirmed;
        private RuleContinuityNativeLease? actualNative;
        private RuleContinuityMarkerFileSession? actualMarker;
        internal SourceInspectionLease(RuleOriginalContinuityStoreCoordinator owner, RuleOriginalSourceReadContext context)
            : base(owner, context)
        {
            Owner = owner; facts = new(owner, context);
            // Reserve and adopt the cleanup delegate before CopyExistingBytes
            // can create the returned helper. Failed erasure keeps this field,
            // the exact helper slot and its cached retirement attempt alive.
            anchorCopyHelper = sourceHelpers.Reserve();
            anchorCopyHelper.AdoptCleanup(() =>
            {
                if (actualAnchorCopy is { } actual) CryptographicOperations.ZeroMemory(actual);
                actualAnchorCopy = null;
            });
        }
        internal RuleOriginalContinuityStoreCoordinator Owner { get; }
        internal SourceFacts Facts => facts;
        internal bool Open => Volatile.Read(ref closing) == 0;
        public override Exception? FirstFailure => facts.FirstFailure;

        public override Task<RuleOriginalSourceContinuityFacts> ReadSourceDomainsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Owner.OwnsSourceInspectionLease(this)) throw SourceHeld();
            var invocation = new SourceInvocation(this); // memory before admission
            Task<RuleOriginalSourceContinuityFacts> retained;
            try
            {
                lock (gate)
                {
                    if (!Open || actualRead is not null || readInvocation is not null) throw SourceHeld();
                    readInvocation = invocation;
                    actualRead = retained = ReadActualAsync(invocation, cancellationToken);
                    invocation.ActualTask = retained;
                }
                invocation.Start.TrySetResult();
                return retained;
            }
            catch (Exception error)
            {
                // A failed task/admission cannot strand an admitted start. The
                // actual producer, when returned, stays in the one private slot.
                lock (gate)
                    if (ReferenceEquals(readInvocation, invocation)) facts.Record(error, RuleOriginalSourceInspectionFault.OwnershipUnavailable);
                invocation.Start.TrySetException(error);
                if (invocation.ActualTask is null) invocation.Settlement.TrySetResult();
                throw;
            }
        }

        private bool SourceCurrent() => Owner.OwnsSourceInspectionLease(this);
        private void RequireSource()
        { if (!SourceCurrent()) throw SourceHeld(); }
        private void RequireNative()
        { RequireSource(); if (actualNative is null || !actualNative.IsCurrentlyOwned || actualNative.Binding != Context.Binding) throw SourceHeld(); }

        private async Task<RuleOriginalSourceContinuityFacts> ReadActualAsync(SourceInvocation invocation,
            CancellationToken admissionCancellation)
        {
            SourceInvocation? previous = null;
            var installed = false;
            try
            {
                await invocation.Start.Task.ConfigureAwait(false);
                previous = CurrentSourceInvocation.Value;
                invocation.Parent = previous;
                CurrentSourceInvocation.Value = invocation;
                installed = true;
                RequireSource();
                // Existing-only actual acquisition remains inside the caller's
                // retained Data lifecycle. Cancellation cannot detach this task.
                if (Owner.backing is DesktopRuleContinuityNativeBacking desktop)
                {
                    actualNativeAcquisition = desktop.ReserveAcquisition(Context.Binding, admissionCancellation);
                    actualNative = await actualNativeAcquisition.AcquireAsync().ConfigureAwait(false);
                }
                else
                {
                    // An unreturned generic/mobile factory has no independently
                    // confirmed actual owner. Keep the encompassing read held.
                    ordinaryNativeAcquisitionStarted = true;
                    actualNative = await Owner.backing.AcquireAsync(Context.Binding, admissionCancellation).ConfigureAwait(false);
                }
                RequireNative();
                actualMarker = new(Owner.existingPrivateRulesRoot, actualNative);
                await actualNative.RunRetainedAsync(async () =>
                {
                    await InspectActualDomainsAsync().ConfigureAwait(false);
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                facts.Record(error, actualNative is null ?
                    RuleOriginalSourceInspectionFault.NativeAcquisitionFailed : RuleOriginalSourceInspectionFault.OwnershipUnavailable);
            }
            finally
            {
                // Keep physical native/marker exclusion through the subsequent
                // Data SQL snapshot. Dispose joins this task before retiring
                // either owner; this producer never awaits its encompassing close.
                facts.ReadComplete = true;
                try { if (installed) CurrentSourceInvocation.Value = previous; }
                catch (Exception error)
                {
                    invocation.RetirementFailure ??= error;
                    RecordPhysicalRetirementFailure(error);
                }
                finally { invocation.Settlement.TrySetResult(); }
            }
            factsTransferred = true;
            facts.OriginIssued = true;
            if (facts.FirstFailure is OutOfMemoryException fatal)
                throw new RuleOriginalSourceInspectionKnownException(facts, fatal);
            return facts;
        }

        private async Task InspectActualDomainsAsync()
        {
            RuleContinuityNativeItemReceipt? key = null;
            try
            {
                RequireNative();
                var read = await actualNative!.ReadExistingAsync(RuleContinuityNativeItem.MarkerKey, CancellationToken.None).ConfigureAwait(false);
                facts.KeyHeldReason = read.HeldReason;
                if (read.Failure is not null) facts.Record(read.Failure, RuleOriginalSourceInspectionFault.KeyReadHeld);
                if (read.Operation == RuleContinuityNativeOperation.ExistingRead && read.NativeWriteState == RuleContinuityNativeWriteState.NotAttempted &&
                    read.HeldReason is null && read.Failure is null && read.Receipt is { Item: RuleContinuityNativeItem.MarkerKey, Kind: RuleContinuityNativeReceiptKind.ExistingRead } exact &&
                    actualNative.OwnsReceipt(exact))
                {
                    key = exact; facts.KeyState = RuleOriginalSourceDomainReadState.Observed;
                    RequireNative();
                    facts.KeyBinding = await actualMarker!.ReadExistingKeyBindingAsync(exact, CancellationToken.None).ConfigureAwait(false);
                }
                else { facts.KeyState = RuleOriginalSourceDomainReadState.Unavailable; facts.Hold(RuleOriginalSourceInspectionFault.KeyReadHeld); }
            }
            catch (Exception error)
            {
                facts.Record(error, RuleOriginalSourceInspectionFault.KeyReadHeld);
                if (facts.KeyState != RuleOriginalSourceDomainReadState.Observed) facts.KeyState = RuleOriginalSourceDomainReadState.Unavailable;
            }

            try
            {
                RequireNative();
                // Marker read/authentication precedes the independent anchor.
                // Missing key can still retain the bounded encrypted file.
                await actualMarker!.InspectSourceExistingAsync(key, SourceCurrent, facts.Marker).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                facts.Marker.Record(error, RuleOriginalSourceInspectionFault.MarkerFileReadFailed);
                if (facts.Marker.FileState != RuleOriginalSourceDomainReadState.Observed)
                    facts.Marker.FileState = RuleOriginalSourceDomainReadState.Unavailable;
                if (facts.Marker.AuthenticationState != RuleOriginalSourceDomainReadState.Observed)
                    facts.Marker.AuthenticationState = RuleOriginalSourceDomainReadState.Unavailable;
            }
            if (facts.Marker.FirstFailure is { } markerFailure) facts.Record(markerFailure, facts.Marker.FirstFault);
            if (facts.Marker.PhysicalRetirementFailed) facts.PhysicalRetirementFailed = true;

            try
            {
                RequireNative();
                var read = await actualNative!.ReadExistingAsync(RuleContinuityNativeItem.Anchor, CancellationToken.None).ConfigureAwait(false);
                facts.AnchorHeldReason = read.HeldReason;
                if (read.Failure is not null) facts.Record(read.Failure, RuleOriginalSourceInspectionFault.AnchorReadHeld);
                if (read.Operation != RuleContinuityNativeOperation.ExistingRead || read.NativeWriteState != RuleContinuityNativeWriteState.NotAttempted ||
                    read.HeldReason is not null || read.Failure is not null || read.Receipt is not { Item: RuleContinuityNativeItem.Anchor, Kind: RuleContinuityNativeReceiptKind.ExistingRead } exact ||
                    !actualNative.OwnsReceipt(exact))
                { facts.AnchorState = RuleOriginalSourceDomainReadState.Unavailable; facts.Hold(RuleOriginalSourceInspectionFault.AnchorReadHeld); }
                else
                {
                    RequireNative();
                    actualAnchorCopy = actualNative.CopyExistingBytes(exact);
                    if (actualAnchorCopy.Length > RuleContinuityAnchorCodec.MaximumUtf8Bytes ||
                        !RuleContinuityAnchorCodec.TryDecode(actualAnchorCopy, out var data) || data!.Binding != Context.Binding)
                        throw new InvalidDataException("Rules source anchor is malformed.");
                    // Transfer the actual returned buffer by plain assignments;
                    // its facts owner is already in the issuer's finite registry.
                    facts.AnchorBytes = actualAnchorCopy; actualAnchorCopy = null;
                    facts.Anchor = data; facts.AnchorState = RuleOriginalSourceDomainReadState.Observed;
                    RequireNative();
                }
            }
            catch (Exception error)
            {
                facts.Record(error, RuleOriginalSourceInspectionFault.AnchorReadHeld);
                if (facts.AnchorState != RuleOriginalSourceDomainReadState.Observed) facts.AnchorState = RuleOriginalSourceDomainReadState.Unavailable;
            }
            finally
            {
                try { await anchorCopyHelper.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { RecordPhysicalRetirementFailure(error); }
            }
        }

        public override Task JoinPhysicalRetirementAsync()
        {
            RequireNotCurrentSourceProducer(this);
            lock (gate)
            {
                if (close is null) throw SourceHeld();
                return physicalRetirement.Task;
            }
        }

        public override ValueTask DisposeAsync()
        {
            RequireNotCurrentSourceProducer(this);
            TaskCompletionSource? start = null;
            TaskCompletionSource? completion = null;
            Task<RuleOriginalSourceContinuityFacts>? read = null;
            SourceInvocation? invocation = null;
            Task retained;
            lock (gate)
            {
                if (close is null)
                {
                    // Both promises exist before sealing; actual retirement is
                    // held behind start until its concrete task is retained.
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    read = actualRead; invocation = readInvocation;
                    close = completion.Task;
                    Interlocked.Exchange(ref closing, 1);
                }
                retained = close;
            }
            if (start is not null)
            {
                try
                {
                    closeProducer = CloseAndPublishAsync(start.Task, read, invocation, completion!);
                    start.TrySetResult();
                }
                catch (Exception error)
                {
                    RecordPhysicalRetirementFailure(error);
                    start.TrySetException(error);
                    physicalRetirement.TrySetException(firstPhysicalRetirementFailure ?? error);
                    completion!.TrySetException(facts.FirstFailure ?? error);
                }
            }
            return new(retained);
        }
        private async Task CloseAndPublishAsync(Task start, Task<RuleOriginalSourceContinuityFacts>? read,
            SourceInvocation? invocation, TaskCompletionSource completion)
        {
            try
            {
                await start.ConfigureAwait(false);
                await CloseActualAsync(read, invocation).ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception error)
            {
                // Settle both cached promises even when close plumbing fails.
                // Historical A never becomes a successful physical confirmation.
                physicalRetirement.TrySetException(firstPhysicalRetirementFailure ?? error);
                completion.TrySetException(facts.FirstFailure ?? error);
            }
        }
        private async Task CloseActualAsync(Task<RuleOriginalSourceContinuityFacts>? read, SourceInvocation? invocation)
        {
            if (read is not null)
                try { await read.ConfigureAwait(false); }
                catch (RuleOriginalSourceInspectionKnownException error) { facts.Record(error.InnerException ?? error, RuleOriginalSourceInspectionFault.OwnershipUnavailable); }
                catch (Exception error) { facts.Record(error, RuleOriginalSourceInspectionFault.OwnershipUnavailable); }

            if (invocation is not null)
            {
                try { await invocation.Settlement.Task.ConfigureAwait(false); }
                catch (Exception error) { RecordPhysicalRetirementFailure(error); }
                if (invocation.RetirementFailure is { } invocationFailure) RecordPhysicalRetirementFailure(invocationFailure);
            }
            facts.PhysicalRetirementAttempted = true;
            try { await sourceHelpers.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { RecordPhysicalRetirementFailure(error); }
            // Marker/helper confirmation precedes dependent native/exclusion
            // retirement, including an exact failed factory that returned no lease.
            if (firstPhysicalRetirementFailure is null && actualMarker is { } marker)
                try { await marker.DisposeAsync().ConfigureAwait(false); actualMarker = null; }
                catch (Exception error) { RecordPhysicalRetirementFailure(error); }
            if (firstPhysicalRetirementFailure is null && actualMarker is null)
            {
                if (actualNativeAcquisition is { } acquisition)
                    try
                    {
                        await acquisition.DisposeAsync().ConfigureAwait(false);
                        actualNativeAcquisition = null;
                        actualNative = null;
                    }
                    catch (Exception error) { RecordPhysicalRetirementFailure(error); }
                else if (actualNative is { } native)
                    try
                    {
                        await native.DisposeAsync().ConfigureAwait(false);
                        actualNative = null;
                        ordinaryNativeRetirementConfirmed = true;
                    }
                    catch (Exception error) { RecordPhysicalRetirementFailure(error); }
            }
            if (ordinaryNativeAcquisitionStarted && !ordinaryNativeRetirementConfirmed)
                RecordPhysicalRetirementFailure(SourceHeld());

            if (actualMarker is null && actualNative is null && actualNativeAcquisition is null &&
                firstPhysicalRetirementFailure is null)
            {
                // This exact promise is confirmation, not the serialized facts flag
                // or outward close that may report a historical read A.
                physicalRetirement.TrySetResult();
                facts.PhysicalCloseComplete = true;
                Owner.ForgetSourceLease(this);
                if (!factsTransferred)
                    try { await facts.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { facts.Record(error, RuleOriginalSourceInspectionFault.PhysicalRetirementFailed); }
            }
            else physicalRetirement.TrySetException(firstPhysicalRetirementFailure ?? SourceHeld());
            // On uncertainty the finite registry retains this exact lease,
            // actual resources, buffers, and the one cached close promise.
            if (facts.FirstFailure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
        }
        private void RecordPhysicalRetirementFailure(Exception error)
        {
            Interlocked.CompareExchange(ref firstPhysicalRetirementFailure, error, null);
            facts.PhysicalRetirementFailed = true;
            facts.Record(error, RuleOriginalSourceInspectionFault.PhysicalRetirementFailed);
        }
    }

    private sealed class SourceFacts : RuleOriginalSourceContinuityFacts
    {
        private readonly object gate = new();
        private readonly RuleContinuityProfileBinding binding;
        private readonly HashSet<SourceInvocation> consumers = new(64);
        private SourceInvocation[]? closingConsumers;
        private readonly TaskCompletionSource bufferRetirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? close;
        private Task? closeProducer;
        private Exception? firstBufferRetirementFailure;
        private int closing;
        private Exception? firstFailure;
        private int firstFault;
        internal SourceFacts(RuleOriginalContinuityStoreCoordinator owner, RuleOriginalSourceReadContext context)
            : base(owner, context) { Owner = owner; binding = context.Binding; }
        internal RuleOriginalContinuityStoreCoordinator Owner { get; }
        internal bool BuffersOwned => Volatile.Read(ref closing) == 0;
        internal volatile bool OriginIssued;
        internal readonly RuleContinuityMarkerFileSession.SourceInspectionRead Marker = new();
        internal RuleOriginalSourceDomainReadState KeyState, AnchorState;
        internal RuleContinuityAuthorityHeldReason? KeyHeldReason, AnchorHeldReason;
        internal string? KeyBinding;
        internal byte[]? AnchorBytes;
        internal RuleContinuityAnchorData? Anchor;
        internal bool PhysicalRetirementAttempted, PhysicalRetirementFailed;
        internal volatile bool ReadComplete, PhysicalCloseComplete;
        public override Exception? FirstFailure => Volatile.Read(ref firstFailure);
        internal void Hold(RuleOriginalSourceInspectionFault fault)
        { Interlocked.CompareExchange(ref firstFault, (int)fault, (int)RuleOriginalSourceInspectionFault.None); }
        internal void Record(Exception error, RuleOriginalSourceInspectionFault fault)
        { Interlocked.CompareExchange(ref firstFailure, error, null); Hold(fault); }

        public override Task<T> RunRetainedUseAsync<T>(Func<RuleOriginalSourceContinuityObservation, Task<T>> consumer,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(consumer); cancellationToken.ThrowIfCancellationRequested();
            var invocation = new SourceInvocation(this); // promises before admission
            Task<T> retained;
            try
            {
                lock (gate)
                {
                    if (closing != 0 || !OriginIssued || !ReadComplete || !PhysicalCloseComplete) throw SourceHeld();
                    // Completed tasks may leave the finite live registry only
                    // after both the actual runner and its settlement completed.
                    PruneCompletedConsumers();
                    // Data must finish SQL and physical close before export use.
                    if (consumers.Count >= 64) throw SourceHeld();
                    consumers.Add(invocation);
                    retained = UseActualAsync(invocation, consumer);
                    invocation.ActualTask = retained;
                }
                invocation.Start.TrySetResult();
                return retained;
            }
            catch (Exception error)
            {
                lock (gate)
                    if (consumers.Contains(invocation)) Record(error, RuleOriginalSourceInspectionFault.ConsumerFailed);
                invocation.Start.TrySetException(error);
                if (invocation.ActualTask is null) invocation.Settlement.TrySetResult();
                throw;
            }
        }
        private void PruneCompletedConsumers()
        {
            // No snapshot allocation or producer callback under this old lock.
            while (true)
            {
                SourceInvocation? completed = null;
                foreach (var invocation in consumers)
                    if (!invocation.IsLive) { completed = invocation; break; }
                if (completed is null) return;
                consumers.Remove(completed);
            }
        }
        private async Task<T> UseActualAsync<T>(SourceInvocation invocation,
            Func<RuleOriginalSourceContinuityObservation, Task<T>> consumer)
        {
            SourceInvocation? previous = null;
            var installed = false;
            Exception? first = null;
            T result = default!;
            try
            {
                await invocation.Start.Task.ConfigureAwait(false);
                previous = CurrentSourceInvocation.Value;
                invocation.Parent = previous;
                CurrentSourceInvocation.Value = invocation;
                installed = true;
                var view = new RuleOriginalSourceContinuityObservation(binding, KeyState, KeyHeldReason,
                    KeyBinding ?? Marker.KeyBinding, Marker.FileState, new ReadOnlyMemory<byte>(Marker.Envelope ?? Array.Empty<byte>()),
                    Marker.AuthenticationState, new ReadOnlyMemory<byte>(Marker.Canonical ?? Array.Empty<byte>()), Marker.Sha256,
                    AnchorState, AnchorHeldReason, new ReadOnlyMemory<byte>(AnchorBytes ?? Array.Empty<byte>()), Anchor,
                    (RuleOriginalSourceInspectionFault)Volatile.Read(ref firstFault), PhysicalRetirementAttempted, PhysicalRetirementFailed);
                var actualConsumer = consumer(view);
                invocation.ActualConsumerTask = actualConsumer;
                result = await actualConsumer.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                first = error;
                Record(error, RuleOriginalSourceInspectionFault.ConsumerFailed);
            }
            finally
            {
                try { if (installed) CurrentSourceInvocation.Value = previous; }
                catch (Exception error)
                {
                    invocation.RetirementFailure ??= error;
                    RecordBufferRetirementFailure(error);
                    first ??= error;
                }
                finally { invocation.Settlement.TrySetResult(); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result;
        }
        public override Task JoinBufferRetirementAsync()
        {
            RequireNotCurrentSourceProducer(this);
            lock (gate)
            {
                if (close is null) throw SourceHeld();
                return bufferRetirement.Task;
            }
        }
        public override ValueTask DisposeAsync()
        {
            RequireNotCurrentSourceProducer(this);
            TaskCompletionSource? start = null;
            TaskCompletionSource? completion = null;
            SourceInvocation[]? actual = null;
            Task retained;
            lock (gate)
            {
                if (close is null)
                {
                    // Snapshot and both promises precede the seal. The concrete
                    // close task is retained before it can await any consumers.
                    actual = consumers.ToArray();
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    closingConsumers = actual;
                    close = completion.Task;
                    closing = 1;
                }
                retained = close;
            }
            if (start is not null)
            {
                try
                {
                    closeProducer = CloseAndPublishAsync(start.Task, actual!, completion!);
                    start.TrySetResult();
                }
                catch (Exception error)
                {
                    RecordBufferRetirementFailure(error);
                    start.TrySetException(error);
                    bufferRetirement.TrySetException(firstBufferRetirementFailure ?? error);
                    completion!.TrySetException(FirstFailure ?? error);
                }
            }
            return new(retained);
        }
        private async Task CloseAndPublishAsync(Task start, SourceInvocation[] actual, TaskCompletionSource completion)
        {
            try
            {
                await start.ConfigureAwait(false);
                await CloseActualAsync(actual).ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception error)
            {
                // An outward historical A is independent of actual erasure B.
                bufferRetirement.TrySetException(firstBufferRetirementFailure ?? error);
                completion.TrySetException(FirstFailure ?? error);
            }
        }
        private async Task CloseActualAsync(SourceInvocation[] actual)
        {
            // Join every real invocation task independently before erasing any
            // borrowed bytes. Body A is recorded without replacing cleanup B.
            foreach (var invocation in actual)
            {
                if (invocation.ActualTask is { } task)
                    try { await task.ConfigureAwait(false); }
                    catch (Exception error) { Record(error, RuleOriginalSourceInspectionFault.ConsumerFailed); }
                try { await invocation.Settlement.Task.ConfigureAwait(false); }
                catch (Exception error) { RecordBufferRetirementFailure(error); }
                if (invocation.RetirementFailure is { } retirementFailure) RecordBufferRetirementFailure(retirementFailure);
            }
            // Keep each exact buffer until its actual zeroing succeeds. Attempt
            // independent erasures even if one fails; never detach failed bytes.
            try
            {
                if (Marker.Envelope is { } envelope) CryptographicOperations.ZeroMemory(envelope);
                Marker.Envelope = null;
            }
            catch (Exception error) { RecordBufferRetirementFailure(error); }
            try
            {
                if (Marker.Canonical is { } canonical) CryptographicOperations.ZeroMemory(canonical);
                Marker.Canonical = null;
            }
            catch (Exception error) { RecordBufferRetirementFailure(error); }
            try
            {
                if (AnchorBytes is { } anchor) CryptographicOperations.ZeroMemory(anchor);
                AnchorBytes = null;
            }
            catch (Exception error) { RecordBufferRetirementFailure(error); }
            if (firstBufferRetirementFailure is null)
            {
                bufferRetirement.TrySetResult();
                lock (gate) { consumers.Clear(); closingConsumers = null; }
                Owner.ForgetSourceFacts(this);
            }
            else bufferRetirement.TrySetException(firstBufferRetirementFailure);
            if (FirstFailure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
        }
        private void RecordBufferRetirementFailure(Exception error)
        {
            Interlocked.CompareExchange(ref firstBufferRetirementFailure, error, null);
            Record(error, RuleOriginalSourceInspectionFault.ConsumerFailed);
        }

    }
}
