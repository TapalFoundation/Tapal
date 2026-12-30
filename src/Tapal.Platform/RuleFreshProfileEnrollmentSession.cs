using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

public enum RuleFreshProfileEnrollmentDisposition { Held = 0, ReadyWrittenAndReadBack = 1 }

/// <summary>
/// Known local operation facts survive a later publication/cleanup failure.
/// Ready data is not a current authority lease, SQL effect/replay/no-call/Undo
/// permission, provider delivery, or supported restore. Public details omit
/// private paths, credentials and native key bytes.
/// </summary>
public sealed record RuleFreshProfileEnrollmentResult(
    RuleFreshProfileEnrollmentDisposition Disposition, RuleContinuityAuthorityHeldReason? HeldReason,
    RuleContinuityProfileBinding Binding, string CreationAttemptId,
    RuleContinuityNativeWriteState KeyAddState, RuleContinuityNativeWriteState AnchorAddState,
    RuleContinuityMarkerWriteState InitialMarkerState, RuleContinuityMarkerWriteState ReadyMarkerState,
    RuleContinuityNativeWriteState ReadyAnchorState, bool ReadyWriteAndReadbackKnown,
    string? AuthorityGeneration, string? WholeMarkerSha256, string? FailureType)
{
    internal Exception? Failure { get; init; }

    // Routing callers preserve the retained actual first fault through their
    // own cleanup. This returns no lease or enrollment/effect authority.
    public void RequireCompletedRoutingFacts()
    {
        if (Failure is not null) ExceptionDispatchInfo.Capture(Failure).Throw();
        if (Disposition != RuleFreshProfileEnrollmentDisposition.ReadyWrittenAndReadBack ||
            !ReadyWriteAndReadbackKnown || HeldReason is not null || FailureType is not null)
            throw new InvalidOperationException("The new profile enrollment remains held.");
    }

}

/// <summary>
/// Trusted composition must configure the exact actual Data creator and a
/// dedicated native provider configured with that same issuer (desktop or
/// reviewed mobile primary-process provider). There is no default/fallback
/// native adapter, GetOrCreate secret, existing-profile adoption or restore.
/// This explicit route is dormant until production profile creation/selection
/// is composed; it never runs because fixed-path startup found missing inputs.
/// </summary>
public sealed class RuleFreshProfileEnrollmentSession
{
    private readonly IRuleFreshProfileCreationIssuer trustedCreator;
    private readonly IRuleContinuityNativeBacking nativeBacking;

    public RuleFreshProfileEnrollmentSession(IRuleFreshProfileCreationIssuer actualTrustedCreator,
        IRuleContinuityNativeBacking dedicatedNativeBacking)
    {
        ArgumentNullException.ThrowIfNull(actualTrustedCreator); ArgumentNullException.ThrowIfNull(dedicatedNativeBacking);
        trustedCreator = actualTrustedCreator; nativeBacking = dedicatedNativeBacking;
    }

    public Task<RuleFreshProfileEnrollmentResult> EnrollAsync(RuleFreshProfileCreationLease actualCreation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualCreation);
        var binding = actualCreation.Binding; var attempt = actualCreation.CreationAttemptId;
        var root = actualCreation.PrivateRulesRoot;
        RequireCreation(actualCreation, binding, attempt);
        // The actual Data creator retains the encompassing promise before
        // producer launch, consumes this receipt on every exit, and joins it
        // before releasing its already acquired lifecycle. No nested Data lease.
        return EnrollAndRetireCreationAsync(actualCreation, binding, attempt, root, cancellationToken);
    }

    private async Task<RuleFreshProfileEnrollmentResult> EnrollAndRetireCreationAsync(RuleFreshProfileCreationLease creation,
        RuleContinuityProfileBinding binding, string attempt, string root, CancellationToken cancellationToken)
    {
        RuleFreshProfileEnrollmentResult? result = null; Exception? first = null;
        try
        {
            // Await the actual retained admission, including every native/marker
            // producer and cleanup, before the creator's connection/lifecycle.
            if (creation is IRuleFreshProfileEnrollmentPhysicalCustody actualCustody &&
                nativeBacking is DesktopRuleContinuityNativeBacking desktopBacking)
            {
                var prerequisites = new RuleContinuityCatalogPhysicalPrerequisites(desktopBacking);
                result = await creation.RunEnrollmentOnceAsync(async () =>
                {
                    actualCustody.RetainEnrollmentPhysicalOwner(prerequisites);
                    prerequisites.RetainLowerPhysicalRetirementGuard(actualCustody.CaptureEnrollmentPhysicalRetirementGuard());
                    return await EnrollOwnedActualAsync(creation, binding, attempt, root, prerequisites).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
            }
            else
                result = await creation.RunEnrollmentOnceAsync(() => EnrollActualAsync(creation, binding, attempt, root), cancellationToken).ConfigureAwait(false);
            first = result.Failure;
        }
        catch (Exception error) { first = error; }
        finally
        {
            // This is outside the encompassing producer; no self-close await.
            // Refused/cancelled admission also retires the positive creator.
            try { await creation.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (result is null || first is OutOfMemoryException)
        { ExceptionDispatchInfo.Capture(first ?? Held(RuleContinuityAuthorityHeldReason.EnrollmentUncertain)).Throw(); }
        return first is null ? result! : result! with
        {
            Disposition = RuleFreshProfileEnrollmentDisposition.Held,
            HeldReason = result.HeldReason ?? RuleContinuityAuthorityHeldReason.EnrollmentUncertain,
            FailureType = first.GetType().Name, Failure = first
        };
    }

    private async Task<RuleFreshProfileEnrollmentResult> EnrollOwnedActualAsync(RuleFreshProfileCreationLease creation,
        RuleContinuityProfileBinding binding, string attempt, string root,
        RuleContinuityCatalogPhysicalPrerequisites prerequisites)
    {
        RuleFreshProfileEnrollmentResult? result = null; Exception? first = null;
        try
        {
            result = await prerequisites.RunProducerAsync(() =>
                EnrollActualAsync(creation, binding, attempt, root, prerequisites)).ConfigureAwait(false);
            first = result.Failure;
        }
        catch (Exception error) { first = error; }
        finally
        {
            // This runs outside the actual prerequisite producer. Its physical
            // close joins that producer before zeroing buffers or releasing native.
            try { await prerequisites.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        }
        if (result is null || first is OutOfMemoryException)
            ExceptionDispatchInfo.Capture(first ?? Held(RuleContinuityAuthorityHeldReason.EnrollmentUncertain)).Throw();
        try
        {
            return first is null ? result! : result! with
            {
                Disposition = RuleFreshProfileEnrollmentDisposition.Held,
                HeldReason = result.HeldReason ?? RuleContinuityAuthorityHeldReason.EnrollmentUncertain,
                FailureType = first.GetType().Name, Failure = first
            };
        }
        catch (Exception) when (first is not null)
        {
            // A fallible result clone cannot replace the already retained A.
            ExceptionDispatchInfo.Capture(first).Throw();
            throw;
        }
    }

    private async Task<RuleFreshProfileEnrollmentResult> EnrollActualAsync(RuleFreshProfileCreationLease creation,
        RuleContinuityProfileBinding binding, string attempt, string root,
        RuleContinuityCatalogPhysicalPrerequisites? prerequisites = null)
    {
        RuleContinuityNativeLease? native = null;
        RuleContinuityMarkerFileSession? marker = null;
        byte[]? keyBytes = null; byte[]? initialAnchorBytes = null; byte[]? readyAnchorBytes = null;
        Exception? first = null; RuleContinuityAuthorityHeldReason? held = null;
        var keyState = RuleContinuityNativeWriteState.NotAttempted;
        var anchorState = RuleContinuityNativeWriteState.NotAttempted;
        var initialMarkerState = RuleContinuityMarkerWriteState.NotAttempted;
        var readyMarkerState = RuleContinuityMarkerWriteState.NotAttempted;
        var readyAnchorState = RuleContinuityNativeWriteState.NotAttempted;
        var readyKnown = false; string? generation = null; string? markerSha = null;
        void Record(Exception error) { first ??= error; }

        try
        {
            RequireCreation(creation, binding, attempt);
            await RequireFreshActualJournalAsync(creation, binding, attempt).ConfigureAwait(false);
            // Lifecycle is already owned before this native exclusion. No native
            // producer reacquires Data lifecycle or chooses a different lock.
            native = prerequisites is null
                ? await nativeBacking.AcquireAsync(binding, CancellationToken.None).ConfigureAwait(false)
                : await prerequisites.AcquireNativeAsync(binding).ConfigureAwait(false);
            if (native.Binding != binding || !native.IsCurrentlyOwned) throw Held(RuleContinuityAuthorityHeldReason.OwnershipUnavailable);
            await native.RunRetainedAsync(async () =>
            {
                try
                {
                    RequireCreation(creation, binding, attempt);
                    RequireMissing(await native.ReadExistingAsync(RuleContinuityNativeItem.Anchor, CancellationToken.None).ConfigureAwait(false),
                        RuleContinuityNativeItem.Anchor);
                    RequireMissing(await native.ReadExistingAsync(RuleContinuityNativeItem.MarkerKey, CancellationToken.None).ConfigureAwait(false),
                        RuleContinuityNativeItem.MarkerKey);
                    RequireCreation(creation, binding, attempt);

                    if (prerequisites is null) keyBytes = RandomNumberGenerator.GetBytes(32);
                    else
                    {
                        keyBytes = prerequisites.ProduceBuffer(() => new byte[32]);
                        RandomNumberGenerator.Fill(keyBytes);
                    }
                    var keyBinding = RuleContinuityWholeMarkerEnvelope.KeyBinding(keyBytes);
                    generation = Guid.NewGuid().ToString("N");
                    var initial = RuleContinuityWholeMarkerCodec.Capture(new(binding, generation, keyBinding,
                        0, 0, RuleContinuityAnchorStage.EnrollmentPending, true, null), Array.Empty<RuleContinuityMarkerOriginal>());
                    var ready = RuleContinuityWholeMarkerCodec.Capture(initial.Header with
                        { Sequence = 1, Stage = RuleContinuityAnchorStage.Ready, PublicationPending = false }, Array.Empty<RuleContinuityMarkerOriginal>());
                    if (!RuleContinuityWholeMarkerCodec.PreservesHistory(initial, ready)) throw Held(RuleContinuityAuthorityHeldReason.EnrollmentUncertain);
                    var initialAnchor = Encode(initial); var readyAnchor = Encode(ready);
                    initialAnchorBytes = prerequisites is null ? initialAnchor.CopyUtf8Bytes()
                        : prerequisites.ProduceBuffer(initialAnchor.CopyUtf8Bytes);
                    readyAnchorBytes = prerequisites is null ? readyAnchor.CopyUtf8Bytes()
                        : prerequisites.ProduceBuffer(readyAnchor.CopyUtf8Bytes);
                    // Both finite candidates are canonical before the first native
                    // write; no history is imported or reconstructed from a digest.
                    await RequireFreshActualJournalAsync(creation, binding, attempt).ConfigureAwait(false);
                    keyState = RuleContinuityNativeWriteState.Unknown;
                    var keyAdded = await native.AddFreshIfAbsentAsync(RuleContinuityNativeItem.MarkerKey,
                        keyBytes, creation, CancellationToken.None).ConfigureAwait(false);
                    keyState = keyAdded.NativeWriteState;
                    var keyReceipt = RequireNative(keyAdded, native, RuleContinuityNativeItem.MarkerKey,
                        RuleContinuityNativeReceiptKind.AddedAndReadBack);
                    marker = prerequisites is null ? new(root, native, trustedCreator)
                        : prerequisites.CreateMarker(root, native, trustedCreator);
                    if (await marker.ReadExistingKeyBindingAsync(keyReceipt, CancellationToken.None).ConfigureAwait(false) != keyBinding)
                        throw Held(RuleContinuityAuthorityHeldReason.ChangedOrMissingKey);

                    await RequireFreshActualJournalAsync(creation, binding, attempt).ConfigureAwait(false);
                    anchorState = RuleContinuityNativeWriteState.Unknown;
                    var anchorAdded = await native.AddFreshIfAbsentAsync(RuleContinuityNativeItem.Anchor,
                        initialAnchorBytes, creation, CancellationToken.None).ConfigureAwait(false);
                    anchorState = anchorAdded.NativeWriteState;
                    var anchorReceipt = RequireNative(anchorAdded, native, RuleContinuityNativeItem.Anchor,
                        RuleContinuityNativeReceiptKind.AddedAndReadBack);

                    await RequireFreshActualJournalAsync(creation, binding, attempt).ConfigureAwait(false);
                    initialMarkerState = RuleContinuityMarkerWriteState.Unknown;
                    var initialWritten = await marker.InitializeFreshAsync(creation, anchorReceipt, keyReceipt,
                        initial, CancellationToken.None).ConfigureAwait(false);
                    initialMarkerState = initialWritten.WriteState;
                    var initialReceipt = RequireMarker(initialWritten, marker, initial);

                    await RequireFreshActualJournalAsync(creation, binding, attempt).ConfigureAwait(false);
                    readyMarkerState = RuleContinuityMarkerWriteState.Unknown;
                    var readyWritten = await marker.PublishExistingAsync(initialReceipt, anchorReceipt, keyReceipt,
                        ready, CancellationToken.None).ConfigureAwait(false);
                    readyMarkerState = readyWritten.WriteState;
                    var readyReceipt = RequireMarker(readyWritten, marker, ready);
                    // The durable initial EnrollmentPending anchor is the intent
                    // throughout this transition. A crash after Ready file rename
                    // and before final native readback stays held/mismatched; there
                    // is no invalid PublicationPending Ready state or atomic SQL/
                    // file/native promise, and no implicit completion/retry route.
                    await RequireFreshActualJournalAsync(creation, binding, attempt).ConfigureAwait(false);
                    readyAnchorState = RuleContinuityNativeWriteState.Unknown;
                    var readyWrittenNative = await native.ReplaceExistingAsync(anchorReceipt,
                        readyAnchorBytes, CancellationToken.None).ConfigureAwait(false);
                    readyAnchorState = readyWrittenNative.NativeWriteState;
                    var readyNativeReceipt = RequireNative(readyWrittenNative, native, RuleContinuityNativeItem.Anchor,
                        RuleContinuityNativeReceiptKind.ReplacedAndReadBack);
                    await RequireFreshActualJournalAsync(creation, binding, attempt).ConfigureAwait(false);
                    RequireExactAnchor(native, readyNativeReceipt, readyAnchorBytes, prerequisites);
                    if (!marker.OwnsAcknowledgement(readyReceipt) || readyReceipt.WholeMarkerSha256 != ready.Sha256 ||
                        !native.OwnsReceipt(keyReceipt)) throw Held(RuleContinuityAuthorityHeldReason.OwnershipUnavailable);
                    // Retain known actual readback before any later retirement.
                    readyKnown = true; markerSha = ready.Sha256;
                    return true;
                }
                catch (FreshEnrollmentHeldException) { throw; }
                catch (Exception error) { Record(error); throw; }
                finally
                {
                    // Join marker admission/file/crypto/temp cleanup inside this
                    // native retained producer. Never close native from within it.
                    var closingMarker = marker; marker = null;
                    if (closingMarker is not null)
                        try
                        {
                            if (prerequisites is null) await closingMarker.DisposeAsync().ConfigureAwait(false);
                            else await prerequisites.RetireMarkerAsync().ConfigureAwait(false);
                        }
                        catch (Exception error) { Record(error); }
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (FreshEnrollmentHeldException error) { held = error.Reason; }
        catch (Exception error) { Record(error); held = error is PlatformNotSupportedException
            ? RuleContinuityAuthorityHeldReason.Unsupported : RuleContinuityAuthorityHeldReason.EnrollmentUncertain; }
        finally
        {
            // RunRetained has settled before native receipt-zero/exclusion release.
            // An earlier actual fault remains first even if cleanup also fails.
            if (prerequisites is null)
            {
                var closingMarker = marker; marker = null;
                if (closingMarker is not null) try { await closingMarker.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { Record(error); }
                var closingNative = native; native = null;
                if (closingNative is not null) try { await closingNative.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { Record(error); }
                if (keyBytes is not null) try { CryptographicOperations.ZeroMemory(keyBytes); } catch (Exception error) { Record(error); }
                if (initialAnchorBytes is not null) try { CryptographicOperations.ZeroMemory(initialAnchorBytes); } catch (Exception error) { Record(error); }
                if (readyAnchorBytes is not null) try { CryptographicOperations.ZeroMemory(readyAnchorBytes); } catch (Exception error) { Record(error); }
            }
        }
        if (first is not null) held ??= RuleContinuityAuthorityHeldReason.EnrollmentUncertain;
        // Fatal propagation is bounded to this admitted producer after joins;
        // this does not claim general allocation-free recovery.
        if (first is OutOfMemoryException) ExceptionDispatchInfo.Capture(first).Throw();
        return new(held is null && readyKnown ? RuleFreshProfileEnrollmentDisposition.ReadyWrittenAndReadBack : RuleFreshProfileEnrollmentDisposition.Held,
            held ?? (readyKnown ? null : RuleContinuityAuthorityHeldReason.EnrollmentUncertain), binding, attempt,
            keyState, anchorState, initialMarkerState, readyMarkerState, readyAnchorState, readyKnown,
            generation, markerSha, first?.GetType().Name) { Failure = first };
    }

    private void RequireCreation(RuleFreshProfileCreationLease creation, RuleContinuityProfileBinding binding, string attempt)
    {
        if (!ReferenceEquals(creation.Issuer, trustedCreator) || creation.Binding != binding || creation.CreationAttemptId != attempt ||
            !RuleContinuityWholeMarkerCodec.Hex(attempt, 32) || !creation.IsCurrentlyOwned || !trustedCreator.OwnsReceipt(creation) ||
            !creation.IsCurrentlyOwned) throw Held(RuleContinuityAuthorityHeldReason.EnrollmentUncertain);
    }
    private async Task RequireFreshActualJournalAsync(RuleFreshProfileCreationLease creation,
        RuleContinuityProfileBinding binding, string attempt)
    {
        RequireCreation(creation, binding, attempt);
        var observed = await creation.ObserveJournalAsync(CancellationToken.None).ConfigureAwait(false);
        if (observed.DatabaseEpoch != binding.DatabaseEpoch || observed.JournalHead != 0 ||
            observed.CompleteOriginalCount != 0 || !observed.AccountsEmpty) throw Held(RuleContinuityAuthorityHeldReason.RestoredOrRegressedHistory);
        RequireCreation(creation, binding, attempt);
    }
    private static RuleContinuityEncodedAnchor Encode(RuleContinuityWholeMarker marker)
    {
        var header = marker.Header;
        if (!RuleContinuityAnchorCodec.TryEncode(new(RuleContinuityAnchorCodec.FormatVersion, header.AuthorityGeneration,
            header.Binding, header.Sequence, header.JournalHeadFloor, marker.Sha256, header.MarkerKeyBindingSha256,
            header.Stage, header.PublicationPending, null), out var encoded)) throw Held(RuleContinuityAuthorityHeldReason.EnrollmentUncertain);
        return encoded!;
    }
    private static void RequireMissing(RuleContinuityNativeOperationResult result, RuleContinuityNativeItem item)
    {
        if (result.Failure is not null) ExceptionDispatchInfo.Capture(result.Failure).Throw();
        var expected = item == RuleContinuityNativeItem.Anchor ? RuleContinuityAuthorityHeldReason.MissingPriorAuthority :
            RuleContinuityAuthorityHeldReason.ChangedOrMissingKey;
        if (result.Operation != RuleContinuityNativeOperation.ExistingRead || result.NativeWriteState != RuleContinuityNativeWriteState.NotAttempted ||
            result.Receipt is not null || result.HeldReason != expected) throw Held(RuleContinuityAuthorityHeldReason.EnrollmentUncertain);
    }
    private static RuleContinuityNativeItemReceipt RequireNative(RuleContinuityNativeOperationResult result,
        RuleContinuityNativeLease native, RuleContinuityNativeItem item, RuleContinuityNativeReceiptKind kind)
    {
        if (result.Failure is not null) ExceptionDispatchInfo.Capture(result.Failure).Throw();
        if (result.NativeWriteState != RuleContinuityNativeWriteState.Accepted || result.HeldReason is not null ||
            result.Receipt is not { } receipt || receipt.Item != item || receipt.Kind != kind || !native.OwnsReceipt(receipt))
            throw Held(result.HeldReason ?? RuleContinuityAuthorityHeldReason.EnrollmentUncertain);
        return receipt;
    }
    private static RuleContinuityMarkerAcknowledgement RequireMarker(RuleContinuityMarkerResult result,
        RuleContinuityMarkerFileSession marker, RuleContinuityWholeMarker expected)
    {
        if (result.Failure is not null) ExceptionDispatchInfo.Capture(result.Failure).Throw();
        if (result.WriteState != RuleContinuityMarkerWriteState.Accepted || result.HeldReason is not null ||
            result.Acknowledgement is not { } receipt || receipt.WholeMarkerSha256 != expected.Sha256 || !marker.OwnsAcknowledgement(receipt))
            throw Held(result.HeldReason ?? RuleContinuityAuthorityHeldReason.EnrollmentUncertain);
        return receipt;
    }
    private static void RequireExactAnchor(RuleContinuityNativeLease native, RuleContinuityNativeItemReceipt receipt,
        byte[] expected, RuleContinuityCatalogPhysicalPrerequisites? prerequisites = null)
    {
        if (prerequisites is null)
        {
            var observed = native.CopyExistingBytes(receipt);
            try { if (!observed.AsSpan().SequenceEqual(expected) || !native.OwnsReceipt(receipt)) throw Held(RuleContinuityAuthorityHeldReason.PublicationUncertain); }
            finally { CryptographicOperations.ZeroMemory(observed); }
            return;
        }
        var owned = prerequisites.ProduceBuffer(() => native.CopyExistingBytes(receipt));
        Exception? first = null;
        try { if (!owned.AsSpan().SequenceEqual(expected) || !native.OwnsReceipt(receipt)) throw Held(RuleContinuityAuthorityHeldReason.PublicationUncertain); }
        catch (Exception error) { first = error; throw; }
        finally
        {
            try { prerequisites.RetireBuffer(owned); }
            catch (Exception) when (first is not null) { /* Exact cached buffer B remains retained beneath raw A. */ }
        }
    }
    private sealed class FreshEnrollmentHeldException(RuleContinuityAuthorityHeldReason reason) : Exception
    { internal RuleContinuityAuthorityHeldReason Reason { get; } = reason; }
    private static FreshEnrollmentHeldException Held(RuleContinuityAuthorityHeldReason reason) => new(reason);
}
