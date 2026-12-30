using System.Security.Cryptography;

namespace Tapal.Core.Contracts;

public enum RuleContinuityNativeItem { Anchor = 0, MarkerKey = 1 }
public enum RuleContinuityNativeOperation { ExistingRead = 0, AddFreshIfAbsent = 1, ReplaceExisting = 2 }
public enum RuleContinuityNativeWriteState { NotAttempted = 0, Accepted = 1, Refused = 2, Unknown = 3 }
public enum RuleContinuityNativeReceiptKind { ExistingRead = 0, AddedAndReadBack = 1, ReplacedAndReadBack = 2, DuplicateObserved = 3 }

/// <summary>
/// Trusted composition selects this dedicated Rules provider and its actual
/// fresh-profile issuer. This prerequisite supplies native operations only;
/// acquiring a namespace from data does not enroll it or grant Rule authority.
/// Missing/unsupported/foreign/uncertain state has no successful fallback.
/// </summary>
public interface IRuleContinuityNativeBacking
{
    Task<RuleContinuityNativeLease> AcquireAsync(
        RuleContinuityProfileBinding expectedBinding, CancellationToken cancellationToken);
}

/// <summary>
/// Retained native read/write/readback bytes, not a profile creator, marker or
/// full authority acknowledgement. Only the issuing live lease recognizes this
/// exact latest receipt for its slot. Key bytes have no public property or log
/// representation; the actual marker owner may borrow an owned finite copy.
/// </summary>
public sealed class RuleContinuityNativeItemReceipt
{
    internal RuleContinuityNativeItemReceipt(object issuer, RuleContinuityNativeItem item,
        RuleContinuityNativeReceiptKind kind, byte[] ownedBytes)
    { Issuer = issuer; Item = item; Kind = kind; Bytes = ownedBytes; }
    internal object Issuer { get; }
    internal byte[] Bytes { get; }
    public RuleContinuityNativeItem Item { get; }
    public RuleContinuityNativeReceiptKind Kind { get; }
}

/// <summary>
/// Known native write state survives a failed readback/cleanup. Unknown never
/// becomes accepted through a later matching read. Failure is the earliest
/// observed operation/cleanup error. A receipt alone is not enrollment, an
/// authenticated whole marker, no-call proof, SQL reconciliation or effect/Undo
/// permission. Every held shape remains held even if native bytes were changed.
/// </summary>
public sealed record RuleContinuityNativeOperationResult(
    RuleContinuityNativeOperation Operation,
    RuleContinuityNativeWriteState NativeWriteState,
    RuleContinuityAuthorityHeldReason? HeldReason,
    RuleContinuityNativeItemReceipt? Receipt,
    Exception? Failure);

/// <summary>
/// After the outer document/account/lifecycle owners, one dedicated cooperating
/// native lease is acquired before the marker-file owner. This prerequisite
/// does not acquire Data lifecycle or authorize an effect outside that order.
/// The same retained native lease must survive key use, marker publication,
/// anchor operation and their cleanup; do not acquire another opposite-order
/// native lease. Desktop writers share one fixed per-user installation/profile
/// exclusion domain. Mobile adapters explicitly restrict the primary process.
/// Raw/generic secret writers and older wrappers are not cooperating writers.
/// Cancellation may refuse before admission, but cannot detach admitted native
/// calls/readback/cleanup. Disposal revokes new admission and joins those calls.
/// </summary>
public abstract class RuleContinuityNativeLease : IAsyncDisposable
{
    private readonly object issuer = new();
    private readonly RuleContinuityNativeBufferCustody nativeBuffers = new();
    private readonly RuleContinuityNativeItemReceipt?[] latest = new RuleContinuityNativeItemReceipt?[2];
    protected RuleContinuityNativeLease(RuleContinuityProfileBinding binding) => Binding = binding;
    public RuleContinuityProfileBinding Binding { get; }
    public abstract bool IsCurrentlyOwned { get; }

    public bool OwnsReceipt(RuleContinuityNativeItemReceipt? receipt) =>
        receipt is not null && IsCurrentlyOwned && Enum.IsDefined(receipt.Item) &&
        ReferenceEquals(receipt.Issuer, issuer) &&
        ReferenceEquals(Volatile.Read(ref latest[(int)receipt.Item]), receipt);

    /// <summary>Caller owns this private copy and must zero it after actual use.</summary>
    public byte[] CopyExistingBytes(RuleContinuityNativeItemReceipt receipt)
    {
        if (!OwnsReceipt(receipt)) throw new InvalidOperationException("Rules native receipt is held.");
        var slot = nativeBuffers.Reserve();
        try
        {
            var copy = slot.Capture(() => (byte[])receipt.Bytes.Clone())!;
            if (!OwnsReceipt(receipt))
                throw new InvalidOperationException("Rules native receipt changed during key borrowing.");
            slot.TransferActualToCaller(copy);
            return copy;
        }
        catch (Exception body)
        {
            // The exact unreturned copy stays in its pre-owned cached slot if
            // zeroing fails. Preserve the original validation/factory A outward.
            try { slot.DisposeSynchronous(); } catch { }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(body).Throw(); throw;
        }
    }

    /// <summary>
    /// Admit and retain the actual marker/file/crypto producer under this same
    /// lease. Close revokes new admission but cannot release native exclusion
    /// until every admitted producer settles. The producer must join all actual
    /// tasks it starts and preserve its first failure through its own cleanup.
    /// Close this lease outside an admitted producer; awaiting its own close
    /// from inside that producer would wait for itself.
    /// This boundary does not hold the operation semaphore: the producer may
    /// call this lease's existing-read/anchor-replace operations in that order.
    /// </summary>
    public abstract Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer,
        CancellationToken cancellationToken);

    public abstract Task<RuleContinuityNativeOperationResult> ReadExistingAsync(
        RuleContinuityNativeItem item, CancellationToken cancellationToken);

    /// <summary>
    /// Actual trusted creator identity+owned receipt is mandatory. Existing,
    /// duplicate, missing established key or uncertain publication is not fresh
    /// enrollment. This low-level operation does not implement that enrollment.
    /// </summary>
    public abstract Task<RuleContinuityNativeOperationResult> AddFreshIfAbsentAsync(
        RuleContinuityNativeItem item, ReadOnlyMemory<byte> candidate,
        IRuleFreshProfileCreationReceipt actualCreation, CancellationToken cancellationToken);

    /// <summary>
    /// Require this lease's exact prior native receipt, same binding and a fresh
    /// existing-item byte comparison before anchor mutation. MarkerKey rotation
    /// is unavailable here. A parsed expected binding
    /// or a caller-constructed nominal acknowledgement cannot authorize it.
    /// </summary>
    public abstract Task<RuleContinuityNativeOperationResult> ReplaceExistingAsync(
        RuleContinuityNativeItemReceipt expected, ReadOnlyMemory<byte> candidate,
        CancellationToken cancellationToken);

    // Reviewed adapters call this only after actual native completion, finite
    // validation, exact readback and cleanup under the retained exclusion lease.
    protected RuleContinuityNativeItemReceipt RetainActualNativeReceipt(
        RuleContinuityNativeItem item, RuleContinuityNativeReceiptKind kind, byte[] ownedBytes)
    {
        if (!IsCurrentlyOwned || !Enum.IsDefined(item) || !Enum.IsDefined(kind))
            throw new InvalidOperationException("Rules native ownership is held.");
        var displaced = nativeBuffers.Reserve();
        try
        {
            var receipt = new RuleContinuityNativeItemReceipt(issuer, item, kind, ownedBytes);
            // This registered actual factory adopts the displaced bytes
            // immediately after exchange, before their actual zero can fail.
            displaced.Capture(() => Interlocked.Exchange(ref latest[(int)item], receipt)?.Bytes);
            displaced.DisposeSynchronous();
            return receipt;
        }
        catch (Exception body)
        {
            try { displaced.DisposeSynchronous(); } catch { }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(body).Throw(); throw;
        }
    }

    protected void RetireNativeReceipt(RuleContinuityNativeItem item)
    {
        var displaced = nativeBuffers.Reserve();
        try
        {
            displaced.Capture(() => Interlocked.Exchange(ref latest[(int)item], null)?.Bytes);
            displaced.DisposeSynchronous();
        }
        catch (Exception body)
        {
            try { displaced.DisposeSynchronous(); } catch { }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(body).Throw(); throw;
        }
    }
    protected void RetireNativeReceipts()
    {
        Exception? first = null;
        for (var i = 0; i < latest.Length; i++)
            try { RetireNativeReceipt((RuleContinuityNativeItem)i); }
            catch (Exception retirement) { first ??= retirement; }
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
    // A concrete native owner must join actual retained copy/displaced-buffer
    // retirement before releasing its lower exclusion. No facts flag grants it.
    protected ValueTask RetireNativeBufferCustodyAsync() => nativeBuffers.DisposeAsync();
    public abstract ValueTask DisposeAsync();
}
