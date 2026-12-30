using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Owns one private staged file and its actual producers. The caller must retain
/// this memory-only reservation before CreateAsync. This supplies physical
/// custody only; it cannot issue a profile read, prepared export or publication.
/// </summary>
/// <remarks>
/// Existing private-file and SDK factory internals remain separate qualification
/// boundaries. An attempted factory that supplies no object cannot be declared
/// physically retired from its faulted Task. No descriptor handoff is exposed.
/// </remarks>
public sealed partial class ProfileExportPrivateStage : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly long expectedLength;
    private readonly bool deferredLength;
    private readonly ProfileExportReferenceSpool? referenceSpool;
    private readonly PhotoContextSpool? privateContextSpool;
    private readonly int privateContextTape;
    private readonly int referenceTape;
    private readonly bool? assetIndexTape;
    private bool referenceReading;
    private long referenceReadableLength;
    private readonly Action<Exception> recordBody, recordRetirement;
    private readonly BufferSlot chunk = new(ProfileTransferEnvelopeLimits.PlaintextChunkBytes);
    private readonly BufferSlot digest = new(32);
    private readonly BufferSlot eof = new(1);
    private readonly StageFact fact;
    private static readonly AsyncLocal<Invocation?> current = new();
    private Invocation? active, failedProducer;
    private ProfileTransferOwnedFile? envelopeOwner;
    private ProfileExportOutputRegistry.ProjectedSqlTableRead? projectedSqlRead;
    private FileStream? file;
    private IncrementalHash? hash;
    private bool fileFactoryAttempted, fileFactoryReturned, hashFactoryAttempted, hashFactoryReturned;
    private bool created, sealedStage, closing;
    private long written;
    private Task? create, close, hashRetirement, fileRetirement, actualFileRetirementProducer;
    private Task<StageFact>? seal;
    private ValueTask actualFileRetirement;
    private Exception? firstBodyFailure, firstRetirementFailure;

    private ProfileExportPrivateStage(long expectedLength, Action<Exception> recordBody,
        Action<Exception> recordRetirement, bool deferredLength = false,
        ProfileExportReferenceSpool? referenceSpool = null, int referenceTape = -1, bool? assetIndexTape = null,
        PhotoContextSpool? privateContextSpool = null, int privateContextTape = -1)
    {
        this.expectedLength = expectedLength;
        this.deferredLength = deferredLength;
        this.referenceSpool = referenceSpool; this.referenceTape = referenceTape;
        this.assetIndexTape = assetIndexTape;
        this.privateContextSpool = privateContextSpool; this.privateContextTape = privateContextTape;
        this.recordBody = recordBody;
        this.recordRetirement = recordRetirement;
        fact = new(expectedLength);
    }

    /// <summary>Only finite memory is reserved here. No file or SDK factory runs.</summary>
    public static ProfileExportPrivateStage Reserve(long expectedPlaintextLength,
        Action<Exception> recordBodyFailure, Action<Exception> recordPhysicalRetirementFailure)
    {
        if (expectedPlaintextLength < 0 || expectedPlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(expectedPlaintextLength));
        ArgumentNullException.ThrowIfNull(recordBodyFailure);
        ArgumentNullException.ThrowIfNull(recordPhysicalRetirementFailure);
        return new(expectedPlaintextLength, recordBodyFailure, recordPhysicalRetirementFailure);
    }

    // Only the actual registry issues this bounded mode. Its maximum is credit,
    // never a claimed final length or permission to adopt another file/fact.
    internal static ProfileExportPrivateStage ReserveCaptured(long maximumPlaintextLength,
        Action<Exception> recordBodyFailure, Action<Exception> recordPhysicalRetirementFailure)
    {
        if (maximumPlaintextLength < 0 || maximumPlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumPlaintextLength));
        ArgumentNullException.ThrowIfNull(recordBodyFailure);
        ArgumentNullException.ThrowIfNull(recordPhysicalRetirementFailure);
        return new(maximumPlaintextLength, recordBodyFailure, recordPhysicalRetirementFailure, deferredLength: true);
    }

    // Only the actual registry-issued spool can bind this private scratch mode.
    internal static ProfileExportPrivateStage ReserveReferenceTape(ProfileExportReferenceSpool actualSpool,
        int exactTape, long maximumBytes, Action<Exception> body, Action<Exception> retirement)
    {
        if (maximumBytes < 0 || maximumBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            exactTape is < 0 or > 2) throw Unavailable();
        return new(maximumBytes, body, retirement, deferredLength: true,
            referenceSpool: actualSpool, referenceTape: exactTape);
    }

    // The concrete registry-issued ledger binds all four slots before effects.
    // Only its two index tapes may be reset; data and receipt tapes are append-only.
    internal static ProfileExportPrivateStage ReserveAssetReferenceTape(ProfileExportReferenceSpool actualSpool,
        int exactTape, long maximumBytes, Action<Exception> body, Action<Exception> retirement)
    {
        if (maximumBytes < 0 || maximumBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            exactTape is < 0 or > 3) throw Unavailable();
        return new(maximumBytes, body, retirement, deferredLength: true,
            referenceSpool: actualSpool, referenceTape: exactTape, assetIndexTape: exactTape >= 2);
    }

    // This dedicated mode never hashes private principals/URIs and cannot
    // produce a public StageFact or be bound to an envelope source.
    internal static ProfileExportPrivateStage ReservePrivateContextTape(PhotoContextSpool actualSpool,
        int tape, long maximumBytes, Action<Exception> body, Action<Exception> retirement)
    {
        if (tape is < 0 or > 5 || maximumBytes < 0 ||
            maximumBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Unavailable();
        return new(maximumBytes, body, retirement, deferredLength: true, privateContextSpool: actualSpool, privateContextTape: tape);
    }
    private void RequirePrivateContextCommand(PhotoContextSpool actual)
    {
        if (!ReferenceEquals(privateContextSpool, actual)) throw Unavailable();
        actual.RequireCurrentStageCommand(privateContextTape, this);
    }
    internal long PrivateContextLength(PhotoContextSpool actual)
    {
        if (!ReferenceEquals(privateContextSpool, actual)) throw Unavailable();
        lock (gate) return written;
    }
    internal Task FreezePrivateContextReadAsync(PhotoContextSpool actual, CancellationToken token)
    {
        RequirePrivateContextCommand(actual); RequireNotCurrentProducer();
        Admission<bool> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (!created || referenceReading || sealedStage || seal is not null) throw Unavailable();
            admitted = ReserveLocked(frame => BeginReferenceReadActualAsync(frame, token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    internal Task<int> ReadPrivateContextChunkAsync(PhotoContextSpool actual, long offset,
        Memory<byte> borrowedDestination, CancellationToken token)
    {
        RequirePrivateContextCommand(actual); RequireNotCurrentProducer();
        Admission<int> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (!created || !referenceReading || sealedStage || offset < 0 || offset > referenceReadableLength ||
                borrowedDestination.Length <= 0 || borrowedDestination.Length > ProfileTransferEnvelopeLimits.PlaintextChunkBytes)
                throw Unavailable();
            admitted = ReserveLocked(frame => ReadReferenceChunkActualAsync(frame, offset, borrowedDestination, token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    internal Task ResetPrivateContextScratchAsync(PhotoContextSpool actual, CancellationToken token)
    {
        RequirePrivateContextCommand(actual); RequireNotCurrentProducer();
        Admission<bool> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (privateContextTape is not (2 or 3) || !created || sealedStage || seal is not null) throw Unavailable();
            admitted = ReserveLocked(_ => ResetReferenceIndexActualAsync(token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    // A separate internal command borrows this exact sealed payload. The
    // FileStream never escapes; the envelope-only BorrowForEnvelope stays intact.
    internal void BindProjectedSqlRead(ProfileExportOutputRegistry.StageEntry exactEntry,
        ProfileExportOutputRegistry.ProjectedSqlTableRead actual)
    {
        RequireNotCurrentProducer(); actual.RequireExactStage(exactEntry, this);
        lock (gate)
        {
            if (projectedSqlRead is not null || envelopeOwner is not null || closing ||
                referenceSpool is not null || privateContextSpool is not null || !sealedStage ||
                active?.Actual is not { IsCompletedSuccessfully: true } || firstRetirementFailure is not null)
                throw Unavailable();
            projectedSqlRead = actual;
        }
    }
    internal Task<int> ReadProjectedSqlChunkAsync(ProfileExportOutputRegistry.ProjectedSqlTableRead actual,
        long offset, Memory<byte> borrowedDestination, CancellationToken token)
    {
        actual.RequireCurrentStageCommand(this); RequireNotCurrentProducer();
        Admission<int> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (!ReferenceEquals(projectedSqlRead, actual) || envelopeOwner is not null ||
                !created || !sealedStage || file is null || offset < 0 || offset > written ||
                borrowedDestination.Length <= 0 || borrowedDestination.Length > ProfileTransferEnvelopeLimits.PlaintextChunkBytes)
                throw Unavailable();
            referenceReadableLength = written;
            admitted = ReserveLocked(frame => ReadReferenceChunkActualAsync(frame, offset, borrowedDestination, token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    internal void RequireConfirmedPhysicalRetirement()
    {
        RequireNotCurrentProducer();
        lock (gate)
            if (close is not { IsCompletedSuccessfully: true } || firstRetirementFailure is not null ||
                file is not null || hash is not null) throw Unavailable();
    }

    private void RequireReferenceCommand(ProfileExportReferenceSpool actualSpool)
    {
        if (!ReferenceEquals(referenceSpool, actualSpool)) throw Unavailable();
        actualSpool.RequireCurrentStageCommand(referenceTape, this);
    }
    internal long ReferenceLength(ProfileExportReferenceSpool actualSpool)
    {
        if (!ReferenceEquals(referenceSpool, actualSpool)) throw Unavailable();
        lock (gate) return written; // Captured data, never a source/retirement grant.
    }
    internal Task BeginReferenceReadAsync(ProfileExportReferenceSpool actualSpool, CancellationToken token)
    {
        RequireReferenceCommand(actualSpool); RequireNotCurrentProducer();
        Admission<bool> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (!created || sealedStage || seal is not null) throw Unavailable();
            admitted = ReserveLocked(frame => BeginReferenceReadActualAsync(frame, token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    private async Task<bool> BeginReferenceReadActualAsync(Invocation frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actualFile = file ?? throw Unavailable();
        if (actualFile.Length != written) throw Unavailable();
        frame.ActualFlush = actualFile.FlushAsync(CancellationToken.None);
        await frame.ActualFlush.ConfigureAwait(false);
        actualFile.Flush(flushToDisk: true);
        if (actualFile.Length != written) throw Unavailable();
        actualFile.Position = 0;
        lock (gate) { referenceReadableLength = written; referenceReading = true; }
        return true;
    }
    internal Task<int> ReadReferenceChunkAsync(ProfileExportReferenceSpool actualSpool, long offset,
        Memory<byte> borrowedDestination, CancellationToken token)
    {
        RequireReferenceCommand(actualSpool); RequireNotCurrentProducer();
        Admission<int> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (!created || !referenceReading || sealedStage || offset < 0 || offset > referenceReadableLength ||
                borrowedDestination.Length <= 0 || borrowedDestination.Length > ProfileTransferEnvelopeLimits.PlaintextChunkBytes)
                throw Unavailable();
            admitted = ReserveLocked(frame => ReadReferenceChunkActualAsync(frame, offset, borrowedDestination, token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    private async Task<int> ReadReferenceChunkActualAsync(Invocation frame, long offset,
        Memory<byte> borrowedDestination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var actualFile = file ?? throw Unavailable();
        if (actualFile.Length != referenceReadableLength) throw Unavailable();
        actualFile.Position = offset;
        if (offset == referenceReadableLength)
        {
            frame.ActualRead = actualFile.ReadAsync(eof.Bytes.AsMemory(), CancellationToken.None);
            var terminal = await frame.ActualRead.ConfigureAwait(false);
            if (terminal != 0 || actualFile.Position != referenceReadableLength || actualFile.Length != referenceReadableLength)
                throw Unavailable();
            return 0;
        }
        var count = (int)Math.Min(borrowedDestination.Length, referenceReadableLength - offset);
        // Native I/O receives only this exact retained stage's own buffer.
        frame.ActualRead = actualFile.ReadAsync(chunk.Bytes.AsMemory(0, count), CancellationToken.None);
        var amount = await frame.ActualRead.ConfigureAwait(false);
        if (amount <= 0 || amount > count || actualFile.Position != checked(offset + amount) ||
            actualFile.Length != referenceReadableLength) throw new EndOfStreamException("The private reference tape is truncated.");
        chunk.Bytes.AsSpan(0, amount).CopyTo(borrowedDestination.Span);
        return amount;
    }
    internal Task ResetReferenceIndexAsync(ProfileExportReferenceSpool actualSpool, CancellationToken token)
    {
        RequireReferenceCommand(actualSpool); RequireNotCurrentProducer();
        Admission<bool> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if ((assetIndexTape is { } assetIndex ? !assetIndex : referenceTape == 0) ||
                !created || sealedStage || seal is not null) throw Unavailable();
            admitted = ReserveLocked(frame => ResetReferenceIndexActualAsync(token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    private Task<bool> ResetReferenceIndexActualAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var actualFile = file ?? throw Unavailable();
        actualFile.Position = 0; actualFile.SetLength(0);
        if (actualFile.Length != 0 || actualFile.Position != 0) throw Unavailable();
        lock (gate) { written = 0; referenceReadableLength = 0; referenceReading = false; }
        return Task.FromResult(true);
    }

    // Only the exact ledger-bound selected phase may repurpose asset tape1.
    // This is neither the ordinary SQL index reset nor a credit return.
    internal Task ResetAssetSelectedPhaseScratchAsync(ProfileExportReferenceSpool actualSpool, CancellationToken token)
    {
        RequireReferenceCommand(actualSpool);
        actualSpool.RequireCurrentAssetPhaseReset(referenceTape, this);
        RequireNotCurrentProducer();
        Admission<bool> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (referenceTape != 1 || assetIndexTape != false || !created || sealedStage || seal is not null)
                throw Unavailable();
            admitted = ReserveLocked(frame => ResetReferenceIndexActualAsync(token));
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }

    /// <summary>The same admitted creation is returned on subsequent calls.</summary>
    public Task CreateAsync(CancellationToken cancellationToken)
    {
        if (referenceSpool is { } actualSpool) RequireReferenceCommand(actualSpool);
        if (privateContextSpool is { } privateSpool) RequirePrivateContextCommand(privateSpool);
        RequireNotCurrentProducer();
        try
        {
            Admission<bool> admitted;
            lock (gate)
            {
                if (create is not null) return create;
                RequireAdmission(cancellationToken);
                admitted = ReserveLocked(frame => CreateActualAsync(frame, cancellationToken));
                create = admitted.Actual;
            }
            admitted.Start.TrySetResult();
            return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }

    /// <summary>
    /// Append at most one chunk. The borrowed memory is copied into this stage's
    /// retained buffer before SDK I/O; callers await this actual producer before
    /// retiring their own input. Concurrent producer admission is refused.
    /// </summary>
    public Task WriteAsync(ReadOnlyMemory<byte> borrowedChunk, CancellationToken cancellationToken)
    {
        if (referenceSpool is { } actualSpool) RequireReferenceCommand(actualSpool);
        if (privateContextSpool is { } privateSpool) RequirePrivateContextCommand(privateSpool);
        RequireNotCurrentProducer();
        try
        {
            Admission<bool> admitted;
            lock (gate)
            {
                RequireAdmission(cancellationToken);
                if ((referenceSpool is not null || privateContextSpool is not null) && referenceReading) throw Unavailable();
                if (!created || sealedStage || seal is not null ||
                    borrowedChunk.Length > ProfileTransferEnvelopeLimits.PlaintextChunkBytes ||
                    borrowedChunk.Length > expectedLength - written)
                    throw Unavailable();
                admitted = ReserveLocked(frame => WriteActualAsync(frame, borrowedChunk, cancellationToken));
            }
            admitted.Start.TrySetResult();
            return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }

    /// <summary>
    /// Measures the complete file, digest, terminal EOF and flush. The result is
    /// data only and remains known if a later required physical retirement fails.
    /// </summary>
    public Task<StageFact> SealAsync(CancellationToken cancellationToken)
    {
        if (privateContextSpool is not null) throw Unavailable();
        RequireNotCurrentProducer();
        try
        {
            Admission<StageFact> admitted;
            lock (gate)
            {
                if (seal is not null) return seal;
                RequireAdmission(cancellationToken);
                if (!created || (!deferredLength && written != expectedLength)) throw Unavailable();
                admitted = ReserveLocked(frame => SealActualAsync(frame, cancellationToken));
                seal = admitted.Actual;
            }
            admitted.Start.TrySetResult();
            return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }

    // A single active invocation and one failed invocation are sufficient because
    // producer admission is serial. Completed successful invocation objects need
    // not accumulate with the number of chunks in a large stage.
    private sealed class Invocation(ProfileExportPrivateStage owner, Invocation? parent)
    {
        internal readonly ProfileExportPrivateStage Owner = owner;
        internal readonly Invocation? Parent = parent;
        internal bool Active;
        internal Task? Actual, ActualBody;
        internal ValueTask ActualWrite;
        internal ValueTask<int> ActualRead;
        internal Task? ActualFlush;
    }
    private sealed record Admission<T>(Invocation Frame, TaskCompletionSource Start, Task<T> Actual);

    private Admission<T> ReserveLocked<T>(Func<Invocation, Task<T>> actualProducer)
    {
        var frame = new Invocation(this, current.Value);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunActualAsync(frame, start.Task, actualProducer);
        var admitted = new Admission<T>(frame, start, actual);
        frame.Actual = actual;
        frame.Active = true;
        active = frame; // All memory and the blocked actual producer precede admission.
        return admitted;
    }

    private async Task<T> RunActualAsync<T>(Invocation frame, Task start,
        Func<Invocation, Task<T>> actualProducer)
    {
        await start.ConfigureAwait(false);
        Exception? first = null;
        T? known = default;
        try
        {
            current.Value = frame;
            var actual = actualProducer(frame);
            frame.ActualBody = actual;
            known = await actual.ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordBodyFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate)
            {
                frame.Active = false;
                if (first is not null) failedProducer ??= frame;
                // Retain this exact bridge through its final Task settlement.
                // A later serial admission may replace only a completed producer.
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return known!;
    }

    private void RequireAdmission(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (closing || firstBodyFailure is not null || firstRetirementFailure is not null ||
            active is { Active: true } || active?.Actual is { IsCompleted: false })
            throw Unavailable();
    }

    private Task<bool> CreateActualAsync(Invocation frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        privateContextSpool?.RequireStageFactory(privateContextTape, this);
        chunk.Allocate(); if (privateContextSpool is null) digest.Allocate(); eof.Allocate();
        token.ThrowIfCancellationRequested();
        fileFactoryAttempted = true;
        var actualFile = ProfileTransferEnvelopeWire.CreatePrivateStage();
        file = actualFile; // Plain custody precedes observers.
        if (actualFile is null) throw Unavailable();
        fileFactoryReturned = true;
        if (actualFile.GetType() != typeof(FileStream) || !actualFile.CanRead || !actualFile.CanWrite || !actualFile.CanSeek ||
            actualFile.Position != 0 || actualFile.Length != 0)
            throw Unavailable();
        token.ThrowIfCancellationRequested();
        if (privateContextSpool is not null)
        { lock (gate) created = true; return Task.FromResult(true); }
        hashFactoryAttempted = true;
        var actualHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash = actualHash;
        if (actualHash is null) throw Unavailable();
        hashFactoryReturned = true;
        lock (gate) created = true;
        return Task.FromResult(true);
    }

    private async Task<bool> WriteActualAsync(Invocation frame, ReadOnlyMemory<byte> borrowed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actualFile = file ?? throw Unavailable();
        var owned = chunk.Bytes;
        borrowed.Span.CopyTo(owned);
        // Even a caller-backed MemoryManager cannot expose caller memory to the
        // SDK. The actual ValueTask is retained before awaiting its one attempt.
        frame.ActualWrite = actualFile.WriteAsync(owned.AsMemory(0, borrowed.Length), CancellationToken.None);
        await frame.ActualWrite.ConfigureAwait(false);
        lock (gate) written = checked(written + borrowed.Length);
        return true;
    }

    private async Task<StageFact> SealActualAsync(Invocation frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actualFile = file ?? throw Unavailable();
        var actualHash = hash ?? throw Unavailable();
        var sealLength = deferredLength ? written : expectedLength;
        if (written != sealLength || actualFile.Position != sealLength || actualFile.Length != sealLength)
            throw Unavailable();
        frame.ActualFlush = actualFile.FlushAsync(CancellationToken.None);
        await frame.ActualFlush.ConfigureAwait(false);
        actualFile.Flush(flushToDisk: true);
        actualFile.Position = 0;
        long observed = 0;
        while (observed < sealLength)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(chunk.Bytes.Length, sealLength - observed);
            frame.ActualRead = actualFile.ReadAsync(chunk.Bytes.AsMemory(0, count), CancellationToken.None);
            var amount = await frame.ActualRead.ConfigureAwait(false);
            if (amount <= 0 || amount > count) throw new EndOfStreamException("The complete private stage is truncated.");
            actualHash.AppendData(chunk.Bytes.AsSpan(0, amount));
            observed = checked(observed + amount);
        }
        // Hash every actual staged byte, then confirm exact terminal EOF before
        // restoring the descriptor for a separately reviewed reader/handoff.
        frame.ActualRead = actualFile.ReadAsync(eof.Bytes.AsMemory(), CancellationToken.None);
        var terminal = await frame.ActualRead.ConfigureAwait(false);
        if (terminal != 0 || observed != sealLength ||
            actualFile.Position != sealLength || actualFile.Length != sealLength)
            throw Unavailable();
        token.ThrowIfCancellationRequested();
        var digestBytes = actualHash.GetHashAndReset(digest.Bytes);
        if (digestBytes != 32) throw Unavailable();
        var sha256 = Convert.ToHexStringLower(digest.Bytes);
        actualFile.Position = 0;
        if (deferredLength) fact.SetCapturedKnown(sealLength, sha256);
        else fact.SetKnown(sha256); // Preallocated actual result, known before future cleanup B.
        lock (gate) sealedStage = true;
        return fact;
    }

    private void RecordBodyFailure(Exception error)
    {
        lock (gate)
        {
            if (ReferenceEquals(error, firstRetirementFailure)) return;
            firstBodyFailure ??= error;
        }
        try { recordBody(error); } catch { /* Stored raw A cannot be replaced by diagnostic callbacks. */ }
    }
    private void RecordRetirementFailure(Exception error)
    {
        lock (gate) firstRetirementFailure ??= error;
        try { recordRetirement(error); } catch { /* Exact cached physical B remains held. */ }
    }
    private void RequireNotCurrentProducer()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active)
                throw new InvalidOperationException("The stage cannot join its current or enclosing actual producer.");
    }

    // Only an exact preheld registry/file binding can take or retire this stage.
    // No fact, identifier, callback or caller-supplied Boolean grants the handoff.
    internal void BindEnvelopeOwner(ProfileExportOutputRegistry.StageEntry entry, ProfileTransferOwnedFile owner)
    {
        RequireNotCurrentProducer(); entry.RequireExact(this, owner);
        projectedSqlRead?.RequireConfirmedBorrowerClose();
        if (referenceSpool is not null || privateContextSpool is not null) throw Unavailable();
        lock (gate)
        {
            if (envelopeOwner is not null || closing || !sealedStage ||
                active?.Actual is not { IsCompletedSuccessfully: true } || firstRetirementFailure is not null)
                throw Unavailable();
            envelopeOwner = owner;
        }
    }
    internal FileStream BorrowForEnvelope(ProfileTransferOwnedFile owner)
    {
        RequireNotCurrentProducer();
        lock (gate)
        {
            if (!ReferenceEquals(envelopeOwner, owner) || closing || !sealedStage || file is not { } actual)
                throw Unavailable();
            // The stage and exact selected owner both retain this descriptor.
            // Its physical close is consumed through the same cached Stage task.
            return actual;
        }
    }
    internal ValueTask RetireEnvelopeOwnedAsync(ProfileTransferOwnedFile owner)
    {
        RequireNotCurrentProducer();
        lock (gate) if (!ReferenceEquals(envelopeOwner, owner)) throw Unavailable();
        owner.RequireExactSourceRetirement(this);
        return StartPhysicalClose();
    }

    /// <summary>Cached physical-only retirement; historical body A is separate.</summary>
    public ValueTask DisposeAsync()
    {
        projectedSqlRead?.RequireNotCurrentUse();
        projectedSqlRead?.RequireSettledReadBorrower();
        RequireNotCurrentProducer(); // Before consulting an existing cached join.
        lock (gate)
            if (envelopeOwner is not null && close is null)
                throw new InvalidOperationException("The actual envelope owner must retire its handed-off stage.");
        return StartPhysicalClose();
    }
    private ValueTask StartPhysicalClose()
    {
        TaskCompletionSource start;
        Task actual;
        lock (gate)
        {
            if (close is not null) return new(close);
            var producer = active?.Actual; // Plain exact reference before cached close admission.
            var frame = new Invocation(this, current.Value);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = CloseActualAsync(frame, start.Task, producer);
            frame.Actual = actual;
            frame.Active = true;
            closing = true;
            close = actual;
        }
        start.TrySetResult();
        return new(actual);
    }

    private async Task CloseActualAsync(Invocation frame, Task start, Task? actualProducer)
    {
        await start.ConfigureAwait(false);
        Exception? first = null;
        try
        {
            current.Value = frame;
            if (actualProducer is not null)
                try { await actualProducer.ConfigureAwait(false); }
                catch (Exception) { /* The invocation's raw A was retained before this physical join. */ }
            if (firstRetirementFailure is not null) throw firstRetirementFailure;
            // These are actual reached factory states, not inferred from a DTO,
            // missing output or a faulted Task. Existing factory-internal cleanup
            // cannot supply its hidden owner/B to this outer stage reservation.
            if (fileFactoryAttempted && !fileFactoryReturned || hashFactoryAttempted && !hashFactoryReturned)
                throw new IOException("A reached private-stage SDK factory has no confirmed physical retirement boundary.");
            // Keep every native-facing array intact through the actual file's
            // cached physical close and the complete retirement producer bridge.
            await RetireFileAsync().ConfigureAwait(false);
            if (actualFileRetirementProducer is { } actualRetirement)
                await actualRetirement.ConfigureAwait(false);
            await RetireHashAsync().ConfigureAwait(false);
            await digest.RetireAsync().ConfigureAwait(false);
            await eof.RetireAsync().ConfigureAwait(false);
            await chunk.RetireAsync().ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordRetirementFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) frame.Active = false;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private Task RetireHashAsync()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (hashRetirement is not null) return hashRetirement;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            hashRetirement = completion.Task;
        }
        try
        {
            hash?.Dispose();
            hash = null;
            completion.TrySetResult();
        }
        catch (Exception error) { RecordRetirementFailure(error); completion.TrySetException(error); }
        return completion.Task;
    }
    private Task RetireFileAsync()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (fileRetirement is not null) return fileRetirement;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fileRetirement = completion.Task;
        }
        actualFileRetirementProducer = RetireFileCoreAsync(completion);
        return completion.Task;
    }
    private async Task RetireFileCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            if (file is { } actualFile)
            {
                actualFileRetirement = actualFile.DisposeAsync();
                await actualFileRetirement.ConfigureAwait(false);
            }
            file = null;
            completion.TrySetResult();
        }
        catch (Exception error) { RecordRetirementFailure(error); completion.TrySetException(error); }
    }

    private sealed class BufferSlot(int length)
    {
        private byte[]? bytes;
        private Task? retirement;
        internal byte[] Bytes => bytes ?? throw Unavailable();
        internal void Allocate()
        {
            if (bytes is not null) throw Unavailable();
            bytes = new byte[length]; // The enclosing retained stage owns this slot first.
        }
        internal Task RetireAsync()
        {
            if (retirement is not null) return retirement;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            retirement = completion.Task;
            try
            {
                if (bytes is { } actual) CryptographicOperations.ZeroMemory(actual);
                bytes = null;
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
            return completion.Task;
        }
    }

    /// <summary>Complete measured bytes only; never a source/coverage/publication grant.</summary>
    public sealed class StageFact
    {
        private string? sha256;
        private long plaintextLength;
        internal StageFact(long length) => plaintextLength = length;
        internal void SetKnown(string actualSha256) => sha256 = actualSha256;
        internal void SetCapturedKnown(long actualLength, string actualSha256)
        { plaintextLength = actualLength; sha256 = actualSha256; }
        public long PlaintextLength => plaintextLength;
        public string PlaintextSha256 => sha256 ?? throw Unavailable();
    }
    private static InvalidOperationException Unavailable() => new("The actual private stage is unavailable, closed or incomplete.");
}
