using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Trusted composition supplies the already acquired dedicated native lease,
/// private Rules root and optional actual fresh creator. Fixed binding paths
/// contain encrypted whole history. All cooperating versions use that same
/// native exclusion; no second differently ordered process lock is acquired.
/// This file prerequisite does not acknowledge native publication, enroll a
/// profile, fence a restore, reconcile SQL, or grant an effect/replay/Undo right.
/// </summary>
public sealed partial class RuleContinuityMarkerFileSession : IRuleContinuityMarkerIssuer, IAsyncDisposable
{
    private readonly RuleContinuityNativeLease native;
    private readonly IRuleFreshProfileCreationIssuer? trustedFreshIssuer;
    private readonly string directory;
    private readonly string path;
    private sealed class SharedMarkerOwner(string path)
    {
        internal string Path { get; } = path;
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal RuleContinuityMarkerAcknowledgement? Latest;
        internal MarkerResourceGroup Receipts { get; } = new();
        internal TaskCompletionSource<Exception> PhysicalDebt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void RecordPhysicalFailure(Exception error) => PhysicalDebt.TrySetResult(error);
    }
    private static readonly ConditionalWeakTable<RuleContinuityNativeLease, SharedMarkerOwner> SharedOwners = new();
    private readonly SemaphoreSlim operationGate;
    private readonly SharedMarkerOwner sharedOwner;
    private readonly object closeGate = new();
    private int closing;
    private int poisoned;
    private Task? closeTask;
    private RuleContinuityMarkerAcknowledgement? latest;
    private RuleContinuityNativeItemReceipt? retainedKey;

    public RuleContinuityMarkerFileSession(string existingPrivateRulesRoot,
        RuleContinuityNativeLease actualNativeLease,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer = null)
    {
        ArgumentNullException.ThrowIfNull(actualNativeLease);
        var binding = actualNativeLease.Binding;
        if (binding is null || !RuleContinuityWholeMarkerCodec.Hex(binding.InstallationId, 32) ||
            !RuleContinuityWholeMarkerCodec.Hex(binding.ProfileFingerprint, 64) ||
            !RuleContinuityWholeMarkerCodec.Hex(binding.DatabaseEpoch, 32)) throw RuleContinuityWholeMarkerCodec.Invalid();
        native = actualNativeLease; this.trustedFreshIssuer = trustedFreshIssuer;
        var root = Path.GetFullPath(existingPrivateRulesRoot);
        directory = Path.Combine(root, native.Binding.InstallationId, native.Binding.ProfileFingerprint, native.Binding.DatabaseEpoch);
        path = Path.Combine(directory, "whole-marker.v1");
        var shared = SharedOwners.GetValue(native, _ => new SharedMarkerOwner(path));
        if (!string.Equals(shared.Path, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        throw RuleContinuityWholeMarkerCodec.Invalid();
        operationGate = shared.Gate;
        sharedOwner = shared;
        if (native is not RuleContinuityNativeLeaseOwner actualOwner)
        throw new InvalidOperationException("The actual native owner cannot retain marker physical prerequisites.");
        actualOwner.RetainActualMarkerPhysicalPrerequisite(this);
        // No Directory.CreateDirectory, environment fallback or key creation.
        // The retained creator/lifecycle owner must establish this exact root.
    }

    public bool OwnsAcknowledgement(IRuleContinuityMarkerAcknowledgement acknowledgement) =>
    acknowledgement is RuleContinuityMarkerAcknowledgement actual &&
    ReferenceEquals(actual.Owner, this) && ReferenceEquals(Volatile.Read(ref latest), actual) &&
    ReferenceEquals(Volatile.Read(ref sharedOwner.Latest), actual) &&
    Current() && native.OwnsReceipt(Volatile.Read(ref retainedKey));

    /// <summary>Only a key binding digest is exposed; the existing private key is never returned.</summary>
    public Task<string> ReadExistingKeyBindingAsync(RuleContinuityNativeItemReceipt exactKeyReceipt,
        CancellationToken cancellationToken) => Admit(async () =>
    {
            byte[]? key = null;
            var operation = ActualMarkerOperation();
            Exception? first = null;
            try
        {
                await operation.WaitGateAsync().ConfigureAwait(false);
                RequireCurrent(); key = CopyKey(exactKeyReceipt);
                return RuleContinuityWholeMarkerEnvelope.KeyBinding(key);
        }
            catch (Exception error) { first = error; operation.RecordBody(error); throw; }
            finally
        {
                if (key is not null) MarkerResourceContext.ZeroMemory(key);
                // The genuine runner joins all helpers before releasing this gate.
                if (first is null && operation.Resources.FirstRetirementFailure is { } retirement)
                ExceptionDispatchInfo.Capture(retirement).Throw();
        }
    }, cancellationToken);

    public Task<RuleContinuityMarkerResult> ReadExistingAsync(
        RuleContinuityNativeItemReceipt exactAnchorReceipt, RuleContinuityNativeItemReceipt exactKeyReceipt,
        CancellationToken cancellationToken) => Admit(() => ExecuteAsync(
        exactAnchorReceipt, exactKeyReceipt, null, null, null), cancellationToken);

    public Task<RuleContinuityMarkerResult> PublishExistingAsync(
        RuleContinuityMarkerAcknowledgement exactPrior,
        RuleContinuityNativeItemReceipt exactAnchorReceipt, RuleContinuityNativeItemReceipt exactKeyReceipt,
        RuleContinuityWholeMarker proposed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exactPrior); ArgumentNullException.ThrowIfNull(proposed);
        return Admit(() => ExecuteAsync(exactAnchorReceipt, exactKeyReceipt, exactPrior, proposed, null), cancellationToken);
    }

    /// <summary>
    /// Only the established coordinator uses this interstitial after actual
    /// pending native write/readback. The former file receipt and full fresh
    /// authenticated bytes remain the predecessor; intent is not effect authority.
    /// </summary>
    internal Task<RuleContinuityMarkerResult> PublishPendingExistingAsync(
        RuleContinuityMarkerAcknowledgement exactPrior,
        RuleContinuityNativeItemReceipt exactPendingAnchor, RuleContinuityNativeItemReceipt exactKeyReceipt,
        RuleContinuityWholeMarker proposed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exactPrior); ArgumentNullException.ThrowIfNull(proposed);
        return Admit(() => ExecuteAsync(exactPendingAnchor, exactKeyReceipt, exactPrior, proposed,
            null, pendingPublication: true), cancellationToken);
    }

    /// <summary>
    /// Separate initial file creation, never recovery from an absent established
    /// read. Require configured trusted creator identity and its exact live
    /// positive receipt, plus this native lease's AddedAndReadBack key/anchor.
    /// File.Move overwrite:false refuses an existing marker. This is only the
    /// marker portion of enrollment; full enrollment still requires the later
    /// reviewed protocol and cannot be inferred from this file acknowledgement.
    /// </summary>
    public Task<RuleContinuityMarkerResult> InitializeFreshAsync(
        IRuleFreshProfileCreationReceipt actualCreation,
        RuleContinuityNativeItemReceipt addedAnchorReceipt, RuleContinuityNativeItemReceipt addedKeyReceipt,
        RuleContinuityWholeMarker initial, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualCreation); ArgumentNullException.ThrowIfNull(initial);
        return Admit(() => ExecuteAsync(addedAnchorReceipt, addedKeyReceipt, null, initial, actualCreation), cancellationToken);
    }

    private Task<T> Admit<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken, SourceInspectionRead? sourceObservation = null)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        // Only memory and actual promises exist before private admission.
        var operation = new MarkerOperation(this) { SourceObservation = sourceObservation };
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (closeGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireCurrent();
            if (closing != 0 || markerOperations.Count >= MaximumMarkerOperations)
            throw new InvalidOperationException("Rules marker ownership is held.");
            markerOperations.Add(operation);
        }
        try
        {
            operation.Runner = RunAdmittedAsync(actualProducer, operation, completion, cancellationToken);
            operation.Start.TrySetResult();
        }
        catch (Exception error)
        {
            operation.RecordBody(error);
            operation.Start.TrySetException(error);
            operation.Settlement.TrySetResult();
            completion.TrySetException(error);
        }
        return completion.Task;
    }
    private async Task RunAdmittedAsync<T>(Func<Task<T>> producer, MarkerOperation operation,
        TaskCompletionSource<T> completion, CancellationToken cancellationToken)
    {
        T? result = default; Exception? first = null;
        var previous = currentMarkerOperation.Value;
        operation.Parent = previous;
        try
        {
            await operation.Start.Task.ConfigureAwait(false);
            currentMarkerOperation.Value = operation;
            operation.ActualNativeProducer = native.RunRetainedAsync(async () =>
            {
                    operation.ActualBody = producer();
                    var produced = await ((Task<T>)operation.ActualBody).ConfigureAwait(false);
                    result = produced; // known body data survives later native context retirement B
                    return produced;
            }, cancellationToken);
            result = await ((Task<T>)operation.ActualNativeProducer).ConfigureAwait(false);
            if (result is RuleContinuityMarkerResult known) operation.Resources.TransferReturnedMarker(known.ObservedData);
            if (result is SourceInspectionRead source)
            {
                operation.Resources.TransferReturnedBuffer(source.Envelope);
                operation.Resources.TransferReturnedBuffer(source.Canonical);
            }
        }
        catch (Exception error) { first = error; operation.RecordBody(error); }
        finally
        {
            try { await operation.JoinResourcesAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                first ??= error; Interlocked.Exchange(ref poisoned, 1);
                sharedOwner.RecordPhysicalFailure(error);
                if (operation.SourceObservation is { } source)
                {
                    source.PhysicalRetirementFailed = true;
                    source.Record(error, RuleOriginalSourceInspectionFault.PhysicalRetirementFailed);
                }
            }
            if (operation.Resources.FirstRetirementFailure is null)
            try { operation.ReleaseActualGate(); }
            catch (Exception error) { operation.Resources.RecordRetirementFailure(error); sharedOwner.RecordPhysicalFailure(error); first ??= error; }
            try { currentMarkerOperation.Value = previous; }
            catch (Exception error) { operation.Resources.RecordRetirementFailure(error); sharedOwner.RecordPhysicalFailure(error); first ??= error; }
            finally
            {
                operation.Settlement.TrySetResult();
                if (operation.Resources.FirstRetirementFailure is null)
                lock (closeGate) markerOperations.Remove(operation);
                try
                {
                    if (result is RuleContinuityMarkerResult known && first is not null)
                    {
                        // Preserve genuine whole-file/readback/write-state facts in
                        // the original result shape when later resource cleanup B
                        // holds this operation. Only its exact earlier A stays first.
                        var retained = known with
                        {
                            Acknowledgement = null,
                            HeldReason = known.WriteState == RuleContinuityMarkerWriteState.NotAttempted
                            ? known.HeldReason ?? RuleContinuityAuthorityHeldReason.OwnershipUnavailable
                            : RuleContinuityAuthorityHeldReason.PublicationUncertain,
                            FailureType = (known.Failure ?? first).GetType().Name,
                            Failure = known.Failure ?? first
                        };
                        completion.TrySetResult((T)(object)retained);
                    }
                    else if (first is null) completion.TrySetResult(result!);
                    else completion.TrySetException(first);
                }
                catch (Exception resultConstructionFailure)
                {
                    // Result shaping is a body/publication failure, never proof
                    // of physical retirement. Preserve the earlier actual error
                    // and settle the already returned public promise.
                    operation.RecordBody(resultConstructionFailure);
                    var earlierKnownFailure = result is RuleContinuityMarkerResult knownFailure
                    ? knownFailure.Failure : null;
                    completion.TrySetException(earlierKnownFailure ?? first ?? resultConstructionFailure);
                }
            }
        }
    }

    private async Task<RuleContinuityMarkerResult> ExecuteAsync(
        RuleContinuityNativeItemReceipt anchorReceipt, RuleContinuityNativeItemReceipt keyReceipt,
        RuleContinuityMarkerAcknowledgement? expected, RuleContinuityWholeMarker? proposed,
        IRuleFreshProfileCreationReceipt? creation, bool pendingPublication = false, Func<bool>? restoreOwnership = null)
    {
        byte[]? key = null; byte[]? observed = null; byte[]? candidate = null; byte[]? readback = null;
        string? temporary = null; bool createdTemporary = false; bool fileReadStarted = false;
        FileStream? writer = null;
        MarkerResourceSlot? writerOwner = null;
        var operation = ActualMarkerOperation();
        var temporaryOwner = operation.Resources.Reserve(_ =>
        {
                if (createdTemporary && temporary is not null) { File.Delete(temporary); createdTemporary = false; }
                return ValueTask.CompletedTask;
        });
        temporaryOwner.AdoptExternal(new object());
        Exception? firstFailure = null;
        RuleContinuityMarkerAcknowledgement? acknowledgement = null;
        RuleContinuityAuthorityHeldReason? held = null;
        var writeState = RuleContinuityMarkerWriteState.NotAttempted;
        RuleContinuityWholeMarker? retainedMarker = null;
        void Record(Exception error) => firstFailure ??= error;
        void Cleanup(Action cleanup) { try { cleanup(); } catch (Exception error) { operation.Resources.RecordRetirementFailure(error); Record(error); } }
        try
        {
            await operation.WaitGateAsync().ConfigureAwait(false);
            RequireCurrent();
            if (restoreOwnership is not null && !restoreOwnership()) throw RuleContinuityWholeMarkerCodec.Invalid();
            key = CopyKey(keyReceipt);
            var anchor = CopyAnchor(anchorReceipt);
            RequirePrivateDirectory();
            if (creation is not null)
            {
                if (expected is not null || proposed is null || !OwnsFresh(creation) ||
                    anchorReceipt.Kind != RuleContinuityNativeReceiptKind.AddedAndReadBack ||
                    keyReceipt.Kind != RuleContinuityNativeReceiptKind.AddedAndReadBack ||
                    proposed.Originals.Count != 0 || proposed.ArchiveEntries.Count != 0 || proposed.Header.Sequence != 0 ||
                    proposed.Header.JournalHeadFloor != 0 || proposed.Header.Stage != RuleContinuityAnchorStage.EnrollmentPending ||
                    !proposed.Header.PublicationPending || !MatchesAnchor(proposed, anchor) ||
                    File.Exists(path) || Directory.Exists(path)) throw RuleContinuityWholeMarkerCodec.Invalid();
            }
            else
            {
                if (proposed is not null && (expected is null || !OwnsAcknowledgement(expected)))
                throw RuleContinuityWholeMarkerCodec.Invalid();
                fileReadStarted = true;
                observed = await ReadBoundedExistingAsync(path).ConfigureAwait(false);
                var advertised = Volatile.Read(ref sharedOwner.Latest);
                if (advertised is not null && !observed.AsSpan().SequenceEqual(advertised.Envelope))
                RevokeShared(advertised);
                var prior = RuleContinuityWholeMarkerEnvelope.Open(observed, key, native.Binding);
                retainedMarker = prior;
                if ((restoreOwnership is not null ? proposed is null || expected is null ||
                    !restoreOwnership() || !MatchesRestoreFencePredecessor(prior, proposed, anchor) :
                    pendingPublication ? proposed is null || expected is null ||
                    !MatchesPendingPredecessor(prior, proposed, anchor) : !MatchesAnchor(prior, anchor)) ||
                    expected is not null &&
                    (!observed.AsSpan().SequenceEqual(expected.Envelope) || prior.Sha256 != expected.WholeMarkerSha256))
                { held = RuleContinuityAuthorityHeldReason.RestoredOrRegressedHistory; }
                else if (proposed is null) { retainedMarker = prior; readback = observed; observed = null; }
                else if (restoreOwnership is null && !RuleContinuityWholeMarkerCodec.PreservesHistory(prior, proposed))
                { held = RuleContinuityAuthorityHeldReason.RestoredOrRegressedHistory; }
            }
            if (held is null && proposed is not null)
            {
                if (proposed.Header.Binding != native.Binding ||
                    proposed.Header.MarkerKeyBindingSha256 != RuleContinuityWholeMarkerEnvelope.KeyBinding(key))
                throw RuleContinuityWholeMarkerCodec.Invalid();
                candidate = RuleContinuityWholeMarkerEnvelope.Seal(proposed, key);
                RequireCurrent(); RequirePrivateDirectory();
                temporary = Path.Combine(directory, ".whole-marker-" + Guid.NewGuid().ToString("N") + ".tmp");
                writer = await CreatePrivateTemporaryAsync(temporary, () => createdTemporary = true,
                    actual => writerOwner = actual).ConfigureAwait(false);
                await writer.WriteAsync(candidate, CancellationToken.None).ConfigureAwait(false);
                await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                writer.Flush(flushToDisk: true);
                // The actual preowned slot keeps this same stream and its cached
                // failed promise. Publication follows genuine writer retirement.
                await writerOwner!.DisposeAsync().ConfigureAwait(false);
                writer = null;
                RequireCurrent(); RequirePrivateDirectory();
                if (creation is not null)
                {
                    if (!OwnsFresh(creation) || File.Exists(path) || Directory.Exists(path)) throw RuleContinuityWholeMarkerCodec.Invalid();
                }
                else
                {
                    // A fresh actual authenticated whole-file comparison before
                    // replacement, not cached/digest-only success.
                    var immediate = await ReadBoundedExistingAsync(path).ConfigureAwait(false);
                    try
                    {
                        var currentMarker = RuleContinuityWholeMarkerEnvelope.Open(immediate, key, native.Binding);
                        var immediateAnchor = CopyAnchor(anchorReceipt);
                        if (!OwnsAcknowledgement(expected!) || !immediate.AsSpan().SequenceEqual(expected!.Envelope) ||
                            (restoreOwnership is not null ? !restoreOwnership() ||
                            !MatchesRestoreFencePredecessor(currentMarker, proposed, immediateAnchor) :
                            pendingPublication ? !MatchesPendingPredecessor(currentMarker, proposed, immediateAnchor) :
                            !MatchesAnchor(currentMarker, immediateAnchor))) throw RuleContinuityWholeMarkerCodec.Invalid();
                    }
                    catch (Exception error) { operation.RecordBody(error); throw; }
                    finally { MarkerResourceContext.ZeroMemory(immediate); }
                }
                RequireCurrent(); RequirePrivateDirectory();
                if (!native.OwnsReceipt(keyReceipt) || !native.OwnsReceipt(anchorReceipt) ||
                    restoreOwnership is not null && !restoreOwnership()) throw RuleContinuityWholeMarkerCodec.Invalid();
                // Revoke the former receipt before any physical mutation. This
                // also covers another session sharing the same native lease.
                RevokeShared(Volatile.Read(ref sharedOwner.Latest));
                writeState = RuleContinuityMarkerWriteState.Unknown;
                File.Move(temporary, path, overwrite: creation is null);
                createdTemporary = false; writeState = RuleContinuityMarkerWriteState.Accepted;
                readback = await ReadBoundedExistingAsync(path).ConfigureAwait(false);
                var decoded = RuleContinuityWholeMarkerEnvelope.Open(readback, key, native.Binding);
                if (!readback.AsSpan().SequenceEqual(candidate) || !decoded.Bytes.AsSpan().SequenceEqual(proposed.Bytes))
                throw RuleContinuityWholeMarkerCodec.Invalid();
                retainedMarker = decoded;
                if (creation is not null && !OwnsFresh(creation)) throw RuleContinuityWholeMarkerCodec.Invalid();
            }
        }
        catch (Exception error)
        {
            operation.RecordBody(error); Record(error); Interlocked.Exchange(ref poisoned, 1);
            if (fileReadStarted) Cleanup(() => RevokeShared(Volatile.Read(ref sharedOwner.Latest)));
            held = writeState == RuleContinuityMarkerWriteState.NotAttempted ?
            error is FileNotFoundException or DirectoryNotFoundException ? RuleContinuityAuthorityHeldReason.MissingPriorAuthority :
            RuleContinuityAuthorityHeldReason.OwnershipUnavailable : RuleContinuityAuthorityHeldReason.PublicationUncertain;
        }
        finally
        {
            if (writer is not null)
            {
                try { await writerOwner!.DisposeAsync().ConfigureAwait(false); writer = null; }
                catch (Exception error) { operation.Resources.RecordRetirementFailure(error); Record(error); }
            }
            try { await temporaryOwner.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { operation.Resources.RecordRetirementFailure(error); Record(error); }
            if (key is not null) Cleanup(() => MarkerResourceContext.ZeroMemory(key));
            if (observed is not null) Cleanup(() => MarkerResourceContext.ZeroMemory(observed));
            if (candidate is not null) Cleanup(() => MarkerResourceContext.ZeroMemory(candidate));
            // Keep exact returned data and the prospective shared receipt strong
            // before sealing its temporary resources. None grants effect rights.
            try
            {
                operation.Resources.TransferReturnedMarker(retainedMarker);
                if (readback is not null) sharedOwner.Receipts.RetainTransferredBuffer(readback, operation.Resources);
                RequireCurrent(); RequirePrivateDirectory();
            }
            catch (Exception error) { operation.RecordBody(error); Record(error); }
            try { await operation.JoinResourcesAsync().ConfigureAwait(false); }
            catch (Exception error) { Record(error); }
            Cleanup(sharedOwner.Receipts.JoinKnownRetirementDebt);
            if (operation.Resources.FirstRetirementFailure is { } retirement) Record(retirement);
            // Acknowledge only after the actual file/crypto/temp owners retire.
            if (firstFailure is not null)
            {
                Interlocked.Exchange(ref poisoned, 1);
                held = writeState == RuleContinuityMarkerWriteState.NotAttempted ?
                held ?? RuleContinuityAuthorityHeldReason.OwnershipUnavailable : RuleContinuityAuthorityHeldReason.PublicationUncertain;
            }
            if (held is null && retainedMarker is not null && readback is not null)
            {
                try
                {
                    RequireCurrent();
                    if (!native.OwnsReceipt(anchorReceipt) || !native.OwnsReceipt(keyReceipt) ||
                        restoreOwnership is not null && !restoreOwnership()) throw RuleContinuityWholeMarkerCodec.Invalid();
                    var actual = new RuleContinuityMarkerAcknowledgement(this, retainedMarker, readback);
                    retainedKey = keyReceipt;
                    var old = Interlocked.Exchange(ref latest, actual);
                    if (old is not null) sharedOwner.Receipts.RetireBuffer(old.Envelope);
                    var sharedOld = Interlocked.Exchange(ref sharedOwner.Latest, actual);
                    if (sharedOld is not null && !ReferenceEquals(sharedOld, old)) sharedOwner.Receipts.RetireBuffer(sharedOld.Envelope);
                    acknowledgement = actual; readback = null;
                }
                catch (Exception error) { Record(error); Interlocked.Exchange(ref poisoned, 1); held = RuleContinuityAuthorityHeldReason.PublicationUncertain; }
            }
            if (readback is not null) Cleanup(() => sharedOwner.Receipts.RetireBuffer(readback));
            // The actual admitted runner releases the shared gate only after
            // both this operation and shared receipt retirement are confirmed.
            if (sharedOwner.Receipts.FirstRetirementFailure is { } sharedFailure)
            { operation.Resources.RecordRetirementFailure(sharedFailure); sharedOwner.RecordPhysicalFailure(sharedFailure); }
            if (firstFailure is not null && acknowledgement is not null)
            { acknowledgement = null; Interlocked.Exchange(ref poisoned, 1); held = RuleContinuityAuthorityHeldReason.PublicationUncertain; }
        }
        // Bounded fatal propagation after actual admitted work and cleanup;
        // no general OOM recovery or allocation-free guarantee is asserted.
        if (firstFailure is OutOfMemoryException) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return new(held, writeState, retainedMarker, acknowledgement, firstFailure?.GetType().Name)
        { Failure = firstFailure };
    }

    private void RevokeShared(RuleContinuityMarkerAcknowledgement? exact)
    {
        if (exact is not null && ReferenceEquals(Interlocked.CompareExchange(ref sharedOwner.Latest, null, exact), exact))
        sharedOwner.Receipts.RetireBuffer(exact.Envelope);
    }

    private bool Current() => Volatile.Read(ref closing) == 0 && Volatile.Read(ref poisoned) == 0 && !sharedOwner.PhysicalDebt.Task.IsCompleted && native.IsCurrentlyOwned;
    private void RequireCurrent() { if (!Current()) throw new InvalidOperationException("Rules marker ownership is held."); }
    private bool OwnsFresh(IRuleFreshProfileCreationReceipt creation) => trustedFreshIssuer is not null &&
    ReferenceEquals(creation.Issuer, trustedFreshIssuer) && creation.Binding == native.Binding &&
    creation.IsCurrentlyOwned && trustedFreshIssuer.OwnsReceipt(creation);
    private byte[] CopyKey(RuleContinuityNativeItemReceipt receipt)
    {
        if (receipt.Item != RuleContinuityNativeItem.MarkerKey ||
            receipt.Kind is not (RuleContinuityNativeReceiptKind.ExistingRead or RuleContinuityNativeReceiptKind.AddedAndReadBack) ||
            !native.OwnsReceipt(receipt)) throw RuleContinuityWholeMarkerCodec.Invalid();
        var bytes = MarkerResourceContext.ProduceBuffer(() => native.CopyExistingBytes(receipt));
        if (bytes.Length == 32) return bytes;
        var error = RuleContinuityWholeMarkerCodec.Invalid(); ActualMarkerOperation().RecordBody(error);
        MarkerResourceContext.ZeroMemory(bytes); throw error;
    }
    private RuleContinuityAnchorData CopyAnchor(RuleContinuityNativeItemReceipt receipt)
    {
        if (receipt.Item != RuleContinuityNativeItem.Anchor || receipt.Kind == RuleContinuityNativeReceiptKind.DuplicateObserved ||
            !native.OwnsReceipt(receipt)) throw RuleContinuityWholeMarkerCodec.Invalid();
        var bytes = MarkerResourceContext.ProduceBuffer(() => native.CopyExistingBytes(receipt));
        try
        {
            if (!RuleContinuityAnchorCodec.TryDecode(bytes, out var anchor) || anchor!.Binding != native.Binding) throw RuleContinuityWholeMarkerCodec.Invalid();
            return anchor;
        }
        catch (Exception error) { ActualMarkerOperation().RecordBody(error); throw; }
        finally { MarkerResourceContext.ZeroMemory(bytes); }
    }
    private static bool MatchesAnchor(RuleContinuityWholeMarker marker, RuleContinuityAnchorData anchor)
    {
        var header = marker.Header;
        var original = header.CurrentOriginalId is null ? null : marker.Originals.Single(entry => entry.Request.ExecutionId == header.CurrentOriginalId);
        var tuple = original is null ? null : new RuleContinuityOriginalData(original.Request.ExecutionId,
            original.Request.RequestFingerprint, original.Request.RosterSha256);
        return anchor.Binding == header.Binding && anchor.AuthorityGeneration == header.AuthorityGeneration &&
        anchor.Sequence == header.Sequence && anchor.JournalHeadFloor == header.JournalHeadFloor &&
        anchor.WholeMarkerSha256 == marker.Sha256 && anchor.MarkerKeyBindingSha256 == header.MarkerKeyBindingSha256 &&
        anchor.Stage == header.Stage && anchor.PublicationPending == header.PublicationPending && anchor.Original == tuple;
    }

    private static bool MatchesPendingPredecessor(RuleContinuityWholeMarker prior,
        RuleContinuityWholeMarker proposed, RuleContinuityAnchorData actualPending)
    {
        var before = prior.Header;
        return actualPending.PublicationPending && !proposed.Header.PublicationPending &&
        actualPending.Sequence == proposed.Header.Sequence && before.Sequence != long.MaxValue &&
        actualPending.Sequence == before.Sequence + 1 &&
        actualPending.Binding == before.Binding &&
        actualPending.AuthorityGeneration == before.AuthorityGeneration &&
        actualPending.MarkerKeyBindingSha256 == before.MarkerKeyBindingSha256 &&
        actualPending.JournalHeadFloor >= before.JournalHeadFloor &&
        MatchesAnchor(proposed, actualPending with { PublicationPending = false }) &&
        RuleContinuityWholeMarkerCodec.PreservesHistory(prior, proposed);
    }

    private void RequirePrivateDirectory()
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists) throw new DirectoryNotFoundException("Rules private marker directory is missing.");
        for (FileSystemInfo? node = info; node is not null; node = (node as DirectoryInfo)?.Parent)
        if ((node.Attributes & FileAttributes.ReparsePoint) != 0 || node.LinkTarget is not null) throw RuleContinuityWholeMarkerCodec.Invalid();
        if (OperatingSystem.IsWindows()) RequireWindowsPrivate(info, directory: true);
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
        {
            if (File.GetUnixFileMode(directory) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) throw RuleContinuityWholeMarkerCodec.Invalid();
        }
        else throw new PlatformNotSupportedException("Rules private marker storage is unsupported.");
    }
    private void RequirePrivateFile(string existingPath)
    {
        RequirePrivateDirectory();
        var info = new FileInfo(existingPath);
        if (!info.Exists) throw new FileNotFoundException("Rules established whole marker is missing.");
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || info.LinkTarget is not null) throw RuleContinuityWholeMarkerCodec.Invalid();
        if (OperatingSystem.IsWindows()) RequireWindowsPrivate(info, directory: false);
        else if (File.GetUnixFileMode(existingPath) != (UnixFileMode.UserRead | UnixFileMode.UserWrite)) throw RuleContinuityWholeMarkerCodec.Invalid();
    }
    [SupportedOSPlatform("windows")]
    private static void RequireWindowsPrivate(FileSystemInfo info, bool directory)
    {
        using var impersonated = new MarkerOwnedDisposable<WindowsIdentity>(() => WindowsIdentity.GetCurrent(ifImpersonating: true)!);
        try
        {
            if (impersonated.Value is not null) throw RuleContinuityWholeMarkerCodec.Invalid();
            using var identity = new MarkerOwnedDisposable<WindowsIdentity>(() => WindowsIdentity.GetCurrent(TokenAccessLevels.Query));
            try
            {
                var owner = identity.Value.User ?? throw RuleContinuityWholeMarkerCodec.Invalid();
                FileSystemSecurity security = directory ? ((DirectoryInfo)info).GetAccessControl() : ((FileInfo)info).GetAccessControl();
                var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
                if (security.GetOwner(typeof(SecurityIdentifier)) != owner || !security.AreAccessRulesProtected || rules.Count != 1 ||
                    rules[0] is not FileSystemAccessRule rule || rule.IsInherited || rule.IdentityReference != owner ||
                    rule.AccessControlType != AccessControlType.Allow || rule.FileSystemRights != FileSystemRights.FullControl ||
                    rule.PropagationFlags != PropagationFlags.None ||
                    rule.InheritanceFlags != (directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None))
                throw RuleContinuityWholeMarkerCodec.Invalid();
            }
            catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); throw; }
        }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); throw; }
    }
    private async Task<FileStream> CreatePrivateTemporaryAsync(string temporary, Action recordCreated,
        Action<MarkerResourceSlot> retainWriterSlot)
    {
        var operation = ActualMarkerOperation();
        var streamOwner = operation.Resources.Reserve(actual => actual is IAsyncDisposable resource ? resource.DisposeAsync() : ValueTask.CompletedTask, requireActualFactoryReturn: true);
        retainWriterSlot(streamOwner); // before native file creation
        RequireCurrent(); RequirePrivateDirectory();
        if (OperatingSystem.IsWindows())
        {
            var helperOwner = operation.Resources.Reserve(actual => actual is IAsyncDisposable resource ? resource.DisposeAsync() : ValueTask.CompletedTask, requireActualFactoryReturn: true);
            var factoryOwner = operation.Resources.Reserve(_ => ValueTask.CompletedTask);
            var stream = await factoryOwner.ProduceAsync(() =>
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Rules private marker storage is unsupported.");
                return WindowsOwnerOnlyTemporaryFile.CreateOwnedAsync(temporary,
                    actual => { if (actual is FileStream file) streamOwner.AdoptExternal(file); else helperOwner.AdoptExternal(actual); },
                    async actual => { await helperOwner.DisposeAsync().ConfigureAwait(false); },
                    CancellationToken.None, recordCreated);
            }).ConfigureAwait(false);
            RequirePrivateFile(temporary);
            return stream;
        }
        var created = streamOwner.Produce(() =>
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Rules private marker storage is unsupported.");
            var actualStream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough, BufferSize = 16384,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            // The sole private caller records a plain createdTemporary assignment.
            // Record the real file creation before fallible factory-context reset.
            recordCreated();
            return actualStream;
        });
        RequirePrivateFile(temporary);
        return created;
    }
    private async Task<byte[]> ReadBoundedExistingAsync(string existingPath)
    {
        var operation = ActualMarkerOperation();
        var descriptor = operation.Resources.Reserve(actual => actual is IAsyncDisposable resource ? resource.DisposeAsync() : ValueTask.CompletedTask, requireActualFactoryReturn: true);
        FileStream? stream = null; byte[]? bytes = null; byte[]? trailing = null; Exception? first = null;
        try
        {
            RequireCurrent(); RequirePrivateFile(existingPath);
            stream = descriptor.Produce(() => new FileStream(existingPath, FileMode.Open, FileAccess.Read, FileShare.None, 16384, FileOptions.Asynchronous));
            if (stream.Length <= RuleContinuityWholeMarkerEnvelope.OverheadBytes || stream.Length > RuleContinuityWholeMarkerEnvelope.MaximumBytes)
            throw RuleContinuityWholeMarkerCodec.Invalid();
            bytes = MarkerResourceContext.ProduceBuffer(() => new byte[checked((int)stream.Length)]);
            await stream.ReadExactlyAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            trailing = MarkerResourceContext.ProduceBuffer(() => new byte[1]);
            if (await stream.ReadAsync(trailing, CancellationToken.None).ConfigureAwait(false) != 0) throw RuleContinuityWholeMarkerCodec.Invalid();
            RequireCurrent(); RequirePrivateFile(existingPath);
        }
        catch (Exception error) { first = error; operation.RecordBody(error); }
        finally
        {
            try { await descriptor.DisposeAsync().ConfigureAwait(false); stream = null; }
            catch (Exception error) { operation.Resources.RecordRetirementFailure(error); sharedOwner.RecordPhysicalFailure(error); first ??= error; }
            MarkerResourceContext.ZeroMemory(trailing);
            if (first is not null) MarkerResourceContext.ZeroMemory(bytes);
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return bytes!;
    }

    public ValueTask DisposeAsync() => new(JoinPhysicalRetirementAsync());

    internal Task JoinPhysicalRetirementAsync()
    {
        RequireNotCurrentMarkerProducer(); // pure guard before closing/cache publication
        MarkerOperation[]? actual = null;
        var start = false;
        lock (closeGate)
        {
            if (closeTask is null)
            {
                actual = markerOperations.ToArray();
                Interlocked.Exchange(ref closing, 1);
                closeTask = markerPhysicalCompletion.Task;
                start = true;
            }
        }
        if (start) markerPhysicalRunner = CloseActualAsync(actual!);
        return closeTask;
    }
    private async Task CloseActualAsync(MarkerOperation[] actual)
    {
        Exception? physical = null;
        try
        {
            foreach (var operation in actual)
            {
                await operation.Settlement.Task.ConfigureAwait(false);
                try { await operation.JoinResourcesAsync().ConfigureAwait(false); }
                catch (Exception error) { physical ??= error; }
            }
            // Old local and shared references already have the same exact
            // retained slot; cache prevents a second zero attempt on one array.
            var old = Interlocked.Exchange(ref latest, null);
            if (old is not null) Interlocked.CompareExchange(ref sharedOwner.Latest, null, old);
            if (old is not null)
            try { sharedOwner.Receipts.RetireBuffer(old.Envelope); }
            catch (Exception error) { physical ??= error; }
            try { sharedOwner.Receipts.JoinKnownRetirementDebt(); }
            catch (Exception error) { physical ??= error; }
            if (physical is null)
            {
                retainedKey = null;
                markerPhysicalCompletion.TrySetResult();
            }
            else markerPhysicalCompletion.TrySetException(physical);
        }
        catch (Exception error) { markerPhysicalCompletion.TrySetException(physical ?? error); }
        // Native remains the outer owner. No native Dispose/self-join here.
    }
}
