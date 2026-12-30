using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// Explicit descriptor transfer. After passing this owner to a codec, the caller must not use or
/// close the FileStream through another reference. Envelope data never supplies a filesystem path.
/// </summary>
public sealed class ProfileTransferOwnedFile : IAsyncDisposable
{
    private FileStream? stream;
    private ProfileExportOutputRegistry.EnvelopeEntry? selectedEnvelope;
    private ProfileExportOutputRegistry.StageEntry? stagedSource;
    private FileStream? selectedDescriptor;
    private Task? selectedClose, actualCloseProducer;
    private ValueTask actualDescriptorClose;
    private bool ordinaryDescriptorAdmitted;
    private readonly object selectedGate = new();
    private static readonly AsyncLocal<SelectedCloseFrame?> currentSelectedClose = new();
    private sealed class SelectedCloseFrame(ProfileTransferOwnedFile owner, SelectedCloseFrame? parent)
    {
        internal readonly ProfileTransferOwnedFile Owner = owner;
        internal readonly SelectedCloseFrame? Parent = parent;
        internal bool Active;
        internal Task? Actual;
    }
    private ProfileTransferOwnedFile() { }
    internal static ProfileTransferOwnedFile ReserveStagedSource(ProfileExportOutputRegistry.StageEntry source,
        ProfileExportOutputRegistry.EnvelopeEntry envelope)
    {
        envelope.RequireRegistered();
        return new() { stagedSource = source, selectedEnvelope = envelope };
    }
    internal void BindEnvelopeOutput(ProfileExportOutputRegistry.EnvelopeEntry envelope)
    {
        envelope.RequireRegistered();
        lock (selectedGate)
        {
            if (ordinaryDescriptorAdmitted || selectedEnvelope is not null || stream is null) throw SelectedUnavailable();
            selectedEnvelope = envelope;
        }
    }
    internal FileStream DetachSelected(ProfileExportOutputRegistry.EnvelopeEntry envelope)
    {
        envelope.RequireRegistered();
        lock (selectedGate)
        {
            if (!ReferenceEquals(selectedEnvelope, envelope) || selectedDescriptor is not null || selectedClose is not null)
                throw SelectedUnavailable();
            var actual = stagedSource is { } source ? source.Stage.BorrowForEnvelope(this) : stream ?? throw SelectedUnavailable();
            selectedDescriptor = actual; // Exact custody precedes clearing the old slot.
            stream = null;
            return actual;
        }
    }
    internal void RequireExactSourceRetirement(ProfileExportPrivateStage actualStage)
    {
        var envelope = selectedEnvelope ?? throw SelectedUnavailable();
        envelope.RequireFileRetirement();
        var source = stagedSource ?? throw SelectedUnavailable();
        source.RequireExact(actualStage, this);
    }
    internal Task RetireSelectedAsync(ProfileExportOutputRegistry.EnvelopeEntry envelope)
    {
        RequireNotCurrentSelectedClose(); envelope.RequireFileRetirement();
        TaskCompletionSource start; Task actual;
        lock (selectedGate)
        {
            if (!ReferenceEquals(selectedEnvelope, envelope)) throw SelectedUnavailable();
            if (selectedClose is not null) return selectedClose;
            var frame = new SelectedCloseFrame(this, currentSelectedClose.Value);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = CloseSelectedActualAsync(frame, start.Task, envelope);
            frame.Actual = actual; frame.Active = true;
            actualCloseProducer = actual; selectedClose = actual;
        }
        start.TrySetResult(); return actual;
    }
    private async Task CloseSelectedActualAsync(SelectedCloseFrame frame, Task start,
        ProfileExportOutputRegistry.EnvelopeEntry envelope)
    {
        await start.ConfigureAwait(false); Exception? first = null;
        try
        {
            currentSelectedClose.Value = frame;
            if (stagedSource is { } source)
                await source.Stage.RetireEnvelopeOwnedAsync(this).ConfigureAwait(false);
            else if ((selectedDescriptor ?? stream) is { } actual)
            {
                actualDescriptorClose = actual.DisposeAsync();
                await actualDescriptorClose.ConfigureAwait(false);
            }
            selectedDescriptor = null; stream = null;
        }
        catch (Exception error) { first = error; envelope.RecordRetirement(error); }
        finally
        {
            try { currentSelectedClose.Value = frame.Parent; }
            catch (Exception error) { first ??= error; envelope.RecordRetirement(error); }
            frame.Active = false;
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
    private void RequireNotCurrentSelectedClose()
    {
        for (var frame = currentSelectedClose.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active) throw SelectedUnavailable();
    }
    private static InvalidOperationException SelectedUnavailable() => new("The exact issued staged file lifetime is unavailable.");
    private ProfileTransferOwnedFile(FileStream ownedStream) => stream = ownedStream;
    public static ProfileTransferOwnedFile TakeOwnership(FileStream ownedStream)
    {
        ArgumentNullException.ThrowIfNull(ownedStream);
        if (ownedStream.GetType() != typeof(FileStream) || !ownedStream.CanSeek)
            throw new ArgumentException("An actual seekable FileStream descriptor is required.", nameof(ownedStream));
        return new ProfileTransferOwnedFile(ownedStream);
    }
    internal void RequireBindableOutput()
    {
        lock (selectedGate)
            if (ordinaryDescriptorAdmitted || selectedEnvelope is not null || stream is null) throw SelectedUnavailable();
    }
    internal FileStream Detach()
    {
        lock (selectedGate)
        {
            if (selectedEnvelope is not null) throw SelectedUnavailable();
            ordinaryDescriptorAdmitted = true;
            return Interlocked.Exchange(ref stream, null) ??
                throw new ObjectDisposedException(nameof(ProfileTransferOwnedFile));
        }
    }
    public async ValueTask DisposeAsync()
    {
        Task? actual, exactCloseProducer;
        FileStream? owned;
        lock (selectedGate)
        {
            if (selectedEnvelope is not null)
            {
                RequireNotCurrentSelectedClose();
                actual = selectedClose ?? throw SelectedUnavailable();
                exactCloseProducer = actualCloseProducer;
                owned = null;
            }
            else
            {
                ordinaryDescriptorAdmitted = true;
                owned = Interlocked.Exchange(ref stream, null);
                actual = null;
                exactCloseProducer = null;
            }
        }
        if (actual is not null)
        {
            await actual.ConfigureAwait(false);
            if (exactCloseProducer is { } exact) await exact.ConfigureAwait(false);
            return;
        }
        if (owned is not null) await owned.DisposeAsync();
    }
}

public sealed record ProfileTransferSourceItem(ProfileTransferItem Item, ProfileTransferOwnedFile File);

/// <summary>Closed source-owner list. Construction does not launch IO; StartWrite consumes it once.</summary>
public sealed class ProfileTransferSourceSet : IReadOnlyList<ProfileTransferSourceItem>
{
    private readonly IReadOnlyList<ProfileTransferSourceItem> items;
    public ProfileTransferSourceSet(IEnumerable<ProfileTransferSourceItem> orderedSources)
    {
        ArgumentNullException.ThrowIfNull(orderedSources);
        var copy = new List<ProfileTransferSourceItem>();
        foreach (var item in orderedSources)
        {
            if (copy.Count == ProfileTransferEnvelopeLimits.MaximumItems)
                throw new InvalidDataException("The complete source-owner list exceeds its limit.");
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(item.Item);
            ArgumentNullException.ThrowIfNull(item.File);
            copy.Add(new ProfileTransferSourceItem(item.Item with { }, item.File));
        }
        items = copy.AsReadOnly();
    }
    public int Count => items.Count;
    public ProfileTransferSourceItem this[int index] => items[index];
    public IEnumerator<ProfileTransferSourceItem> GetEnumerator() => items.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

public enum ProfileTransferAcknowledgementKind { CompleteEnvelopeWritten = 1, CompleteEnvelopeAuthenticated = 2 }

/// <summary>Closed actual byte/crypto fact only: no target mutation, native authority or restore permission.</summary>
public sealed class ProfileTransferAcknowledgement
{
    internal ProfileTransferAcknowledgement(ProfileTransferAcknowledgementKind kind,
        byte[] header, byte[] manifestHash, long encodedBytes, ProfileTransferManifest manifest)
    {
        Kind = kind; BundleId = Convert.ToHexStringLower(header.AsSpan(40, 16));
        ManifestSha256 = Convert.ToHexStringLower(manifestHash); EncryptedBytes = encodedBytes;
        var totals = ProfileTransferManifestCodec.Totals(manifest);
        PlaintextBytes = totals.Bytes; Items = manifest.Items.Count; Chunks = totals.Chunks;
    }
    public ProfileTransferAcknowledgementKind Kind { get; }
    public string BundleId { get; }
    public string ManifestSha256 { get; }
    public long EncryptedBytes { get; }
    public long PlaintextBytes { get; }
    public int Items { get; }
    public int Chunks { get; }
}

public sealed class ProfileTransferKnownFactException : IOException
{
    internal ProfileTransferKnownFactException(ProfileTransferAcknowledgement known, Exception first)
        : base("The complete transfer byte fact was retained, but a later required step failed.", first) => Known = known;
    public ProfileTransferAcknowledgement Known { get; }
}

/// <summary>
/// Prelaunch retained producer owner. TakeResultAsync transfers one completed result; Close joins
/// the actual producer and any admitted take, then retires an unclaimed read session. The producer
/// must never await this encompassing owner. Ordinary consumers retain this owner before callbacks.
/// </summary>
public sealed class ProfileTransferOperation<T> : IAsyncDisposable where T : class
{
    private readonly object gate = new();
    private readonly Task producer;
    private readonly Func<T, ValueTask> retireUnclaimed;
    private readonly ProfileExportOutputRegistry.EnvelopeEntry? selectedEnvelope;
    private readonly TaskCompletionSource<bool> takeSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private T? result;
    private Exception? firstProducerFailure;
    private bool takeStarted, transferred, closing;
    private Task? close;
    internal ProfileTransferOperation(Func<Task<T>> actualProducer, Func<T, ValueTask> retireUnclaimed,
        ProfileExportOutputRegistry.EnvelopeEntry? selectedEnvelope = null)
    {
        this.selectedEnvelope = selectedEnvelope;
        this.retireUnclaimed = retireUnclaimed;
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        producer = RunAsync(start.Task, actualProducer); // stored BEFORE actualProducer can start
        start.TrySetResult(true);
    }
    public Task ProducerSettlement => producer;
    private async Task RunAsync(Task<bool> start, Func<Task<T>> actualProducer)
    {
        await start;
        try
        {
            var actual = actualProducer(); var known = await actual;
            lock (gate) result = known;
        }
        catch (Exception error) { lock (gate) firstProducerFailure ??= error; throw; }
    }
    public Task<T> TakeResultAsync()
    {
        selectedEnvelope?.RequireNotCurrentProducer();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            if (takeStarted) throw new InvalidOperationException("The completed transfer result can be taken only once.");
            // TakeCore's await cannot start until this admission and promise are retained.
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = TakeCoreAsync(start.Task); takeStarted = true; start.TrySetResult(true);
            return actual;
        }
    }
    private async Task<T> TakeCoreAsync(Task<bool> start)
    {
        await start;
        try
        {
            await producer;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                var known = result ?? throw new InvalidOperationException("The complete transfer result is unavailable.");
                transferred = true; return known;
            }
        }
        finally { takeSettled.TrySetResult(true); }
    }
    public ValueTask DisposeAsync()
    {
        selectedEnvelope?.RequireNotCurrentProducer();
        lock (gate)
        {
            if (close is not null) return new ValueTask(close);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = CloseAsync(start.Task);
            closing = true; close = actual;
            if (!takeStarted) takeSettled.TrySetResult(true);
            start.TrySetResult(true); return new ValueTask(actual);
        }
    }
    private async Task CloseAsync(Task<bool> start)
    {
        await start;
        try { await producer; } catch (Exception) { /* exact producer fault retained by RunAsync */ }
        await takeSettled.Task;
        Exception? first; T? unclaimed;
        lock (gate) { first = firstProducerFailure; unclaimed = transferred ? null : result; result = null; }
        if (unclaimed is not null)
            try { var actual = retireUnclaimed(unclaimed); await actual; } catch (Exception error) { first ??= error; }
        ProfileTransferEnvelopeWire.Throw(first);
    }
}

public abstract class ProfileTransferRetainedFileOwner : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly List<Task> admitted;
    private readonly int capacity;
    private Task? close;
    private bool closing;
    private Exception? firstProducerFailure;
    private Task? transferDrain;
    internal ProfileTransferRetainedFileOwner(int maximumProducers)
    {
        capacity = maximumProducers;
        // All task slots are allocated before any payload read/producer launch.
        admitted = new List<Task>(maximumProducers);
    }
    private protected Task<T> Admit<T>(Func<Task<T>> actualProducer)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            if (admitted.Count == capacity)
                throw new InvalidOperationException("This finite transfer owner's producer capacity is exhausted.");
            var start = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = RunAsync(start.Task, actualProducer);
            try { admitted.Add(actual); }
            catch (Exception error) { start.TrySetResult(error); return actual; }
            // Admission retention precedes every physical read, write and user continuation.
            start.TrySetResult(null);
            return actual;
        }
    }
    private async Task<T> RunAsync<T>(Task<Exception?> start, Func<Task<T>> producer)
    {
        ProfileTransferEnvelopeWire.Throw(await start);
        try { var actual = producer(); return await actual; }
        catch (Exception error)
        {
            lock (gate) firstProducerFailure ??= error;
            throw;
        }
    }
    // Only the additive restore transfer uses this gate. Seal admission before
    // joining every earlier actual child; retain staging/key for the new owner.
    // It never awaits that new owner's encompassing target producer or Close.
    private protected Task SealAdmissionAndJoinForTransferAsync()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = JoinTransferChildrenAsync(start.Task);
            closing = true; transferDrain = actual; start.TrySetResult(true); return actual;
        }
    }
    private async Task JoinTransferChildrenAsync(Task start)
    {
        await start.ConfigureAwait(false);
        for (var i = 0; i < admitted.Count; i++)
            try { await admitted[i].ConfigureAwait(false); } catch (Exception) { /* first retained by actual runner */ }
        Exception? first; lock (gate) first = firstProducerFailure;
        ProfileTransferEnvelopeWire.Throw(first);
    }
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (transferDrain is not null)
                throw new InvalidOperationException("The transferred envelope must be closed by its actual new owner.");
            return CloseOwnedUnderGate();
        }
    }
    private protected ValueTask DisposeTransferredAsync()
    {
        lock (gate)
        {
            if (transferDrain is null) throw new InvalidOperationException("No envelope transfer was admitted.");
            return CloseOwnedUnderGate();
        }
    }
    private ValueTask CloseOwnedUnderGate()
    {
        if (close is not null) return new ValueTask(close);
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = CloseAsync(start.Task);
        closing = true; close = actual; start.TrySetResult(true);
        return new ValueTask(actual);
    }
    private async Task CloseAsync(Task<bool> start)
    {
        await start;
        // closing blocks further list mutation. Never await this owner's Close from its own producer.
        for (var i = 0; i < admitted.Count; i++)
            try { await admitted[i]; } catch (Exception) { /* RunAsync retained the first actual producer fault. */ }
        Exception? first;
        lock (gate) first = firstProducerFailure;
        if (transferDrain is { } exactDrain)
            try { await exactDrain.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        try { await RetireOwnedAsync(); } catch (Exception error) { first ??= error; }
        ProfileTransferEnvelopeWire.Throw(first);
    }
    private protected abstract Task RetireOwnedAsync();
}

/// <summary>
/// Complete authenticated encrypted staging, held under one private descriptor. Each item can be
/// extracted once; extraction validates its entire item before returning a private payload owner.
/// This session never imports or publishes data. Close joins admitted extractions before key zero.
/// </summary>
public sealed partial class ProfileTransferValidatedEnvelope : ProfileTransferRetainedFileOwner
{
    private FileStream? encryptedStage;
    private byte[]? envelopeKey;
    private byte[]? header;
    private byte[]? manifestHash;
    private readonly bool[] claimedItems;
    private readonly SemaphoreSlim readGate = new(1, 1);
    internal ProfileTransferValidatedEnvelope(FileStream stage, byte[] ownedKey, byte[] ownedHeader,
        byte[] ownedManifestHash, ProfileTransferManifest manifest, ProfileTransferAcknowledgement acknowledgement)
        : base(manifest.Items.Count)
    {
        encryptedStage = stage; envelopeKey = ownedKey; header = ownedHeader;
        manifestHash = ownedManifestHash; Manifest = manifest; Acknowledgement = acknowledgement;
        claimedItems = new bool[manifest.Items.Count];
    }
    internal Task FlushEncryptedStageAsync() => encryptedStage!.FlushAsync(CancellationToken.None);
    public ProfileTransferManifest Manifest { get; }
    public ProfileTransferAcknowledgement Acknowledgement { get; }
    public Task<ProfileTransferValidatedPayload> ExtractItemAsync(string opaqueItemId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opaqueItemId);
        RefuseOrdinaryExtractionAfterRestoreTransfer();
        var index = -1;
        for (var i = 0; i < Manifest.Items.Count; i++)
            if (string.Equals(Manifest.Items[i].ItemId, opaqueItemId, StringComparison.Ordinal)) { index = i; break; }
        if (index < 0) throw new InvalidDataException("The complete transfer manifest has no such item.");
        var exact = index;
        return Admit(async () =>
        {
            await readGate.WaitAsync(CancellationToken.None);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (claimedItems[exact]) throw new InvalidOperationException("This transfer item was already claimed.");
                claimedItems[exact] = true;
                return await ProfileTransferEnvelopeCodec.ExtractItemCoreAsync(encryptedStage!, envelopeKey!,
                    header!, manifestHash!, Manifest, exact, cancellationToken);
            }
            finally { readGate.Release(); }
        });
    }
    private protected override Task RetireOwnedAsync() => RetireActualEnvelopeResourcesAsync();
}

/// <summary>
/// Whole verified source payload in private DeleteOnClose staging. Copying is data-only and has no
/// target/SQL permission. The caller retains its unpublished destination; this owner never closes it.
/// The caller must discard this unpublished destination on any copy failure; copying is not target import.
/// Plain staging is logically removed on Close; no physical disk erasure is promised.
/// </summary>
public sealed partial class ProfileTransferValidatedPayload : ProfileTransferRetainedFileOwner
{
    private FileStream? plaintextStage;
    internal ProfileTransferValidatedPayload(FileStream stage, ProfileTransferItem item) : base(1)
    { plaintextStage = stage; Item = item; }
    public ProfileTransferItem Item { get; }
    public Task<long> CopyToUnpublishedDestinationAsync(FileStream borrowedDestination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(borrowedDestination);
        if (borrowedDestination.GetType() != typeof(FileStream) || !borrowedDestination.CanWrite)
            throw new ArgumentException("An actual writable unpublished FileStream is required.", nameof(borrowedDestination));
        return Admit(async () =>
        {
            var buffer = new byte[ProfileTransferEnvelopeLimits.PlaintextChunkBytes];
            Exception? first = null; IncrementalHash? hash = null; long total = 0;
            try
            {
                hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                plaintextStage!.Position = 0;
                while (total < Item.PlaintextLength)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var amount = (int)Math.Min(buffer.Length, Item.PlaintextLength - total);
                    await ProfileTransferEnvelopeWire.ReadExactlyAsync(plaintextStage, buffer.AsMemory(0, amount));
                    hash.AppendData(buffer, 0, amount);
                    await ProfileTransferEnvelopeWire.WriteAsync(borrowedDestination, buffer.AsMemory(0, amount));
                    total += amount; CryptographicOperations.ZeroMemory(buffer);
                }
                if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), Item.PlaintextSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("The private transfer payload changed after validation.");
            }
            catch (Exception error) { first ??= error; }
            finally { first = ProfileTransferEnvelopeWire.Retire(hash, first); CryptographicOperations.ZeroMemory(buffer); }
            ProfileTransferEnvelopeWire.Throw(first);
            return total;
        });
    }
    private protected override async Task RetireOwnedAsync()
    {
        if (actualRestoreSession is not null)
        { await RetireActualRestoreStageAsync().ConfigureAwait(false); return; }
        var stage = plaintextStage; plaintextStage = null; if (stage is not null) await stage.DisposeAsync();
    }
}
