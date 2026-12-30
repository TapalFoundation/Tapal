namespace Tapal.Platform;

/// <summary>
/// Publication protocol for a native service that may outlive its caller. Not a
/// provider: an OS adapter must first establish authoritative identity, a durable
/// existing state file and exclusive ownership, and exclude raw/old writers.
/// </summary>
internal sealed class NativeSecretRegistryTransaction : ISecretRegistryTransaction
{
    // Existing fixed-size records are updated in place. Initial file/root creation,
    // namespace durability and rollback/replacement protection belong to the adapter.
    // Target identity and publication state share one versioned record. A target
    // pointer in a separate file could select a different target's clean history.

    private readonly FileStream stateFile;
    private readonly IAsyncDisposable ownership;
    private readonly Func<CancellationToken, ValueTask> validateOwnership;
    private readonly Func<Guid, CancellationToken, Task<string?>> readNative;
    private readonly Action<string> validatePublication;
    private readonly Func<Guid, string, CancellationToken, Task> publishNative;
    private readonly object lifetime = new();
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool closing;
    private int admittedOperations;
    // Accessed only while operations is held, or before OpenAsync exposes the object.
    private bool recoveryRequired;
    private NativeSecretRegistryRecord? establishedRecord;

    private NativeSecretRegistryTransaction(FileStream stateFile, IAsyncDisposable ownership,
        Func<CancellationToken, ValueTask> validateOwnership,
        Func<Guid, CancellationToken, Task<string?>> readNative,
        Action<string> validatePublication,
        Func<Guid, string, CancellationToken, Task> publishNative)
    {
        this.stateFile = stateFile;
        this.ownership = ownership;
        this.validateOwnership = validateOwnership;
        this.readNative = readNative;
        this.validatePublication = validatePublication;
        this.publishNative = publishNative;
    }

    /// <summary>
    /// After argument validation, transfers both handles to this transaction even
    /// on failure. Never creates, truncates or repairs a missing/invalid state file.
    /// The validator must reject lost identity/root binding and unsupported domains.
    /// Native callbacks must report actual acknowledgement, never a detached timeout.
    /// They must derive the native target from the supplied target generation;
    /// no cached target or legacy-target fallback is allowed.
    /// Publication validation is synchronous and side-effect-free; reject known
    /// payload/capacity errors before creating a persistent pending condition.
    /// A release failure takes precedence over the opening error/cancellation and
    /// is reported as a fixed recovery error, without handle/path metadata.
    /// </summary>
    internal static async Task<ISecretRegistryTransaction> OpenAsync(
        FileStream stateFile, IAsyncDisposable ownership,
        Func<CancellationToken, ValueTask> validateOwnership,
        Func<Guid, CancellationToken, Task<string?>> readNative,
        Action<string> validatePublication,
        Func<Guid, string, CancellationToken, Task> publishNative,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(ownership);
        ArgumentNullException.ThrowIfNull(validateOwnership);
        ArgumentNullException.ThrowIfNull(readNative);
        ArgumentNullException.ThrowIfNull(validatePublication);
        ArgumentNullException.ThrowIfNull(publishNative);
        NativeSecretRegistryTransaction? transaction = null;
        try
        {
            transaction = new NativeSecretRegistryTransaction(stateFile, ownership,
                validateOwnership, readNative, validatePublication, publishNative);
            if (!stateFile.CanRead || !stateFile.CanWrite || !stateFile.CanSeek)
                throw RecoveryFailure();
            await transaction.RequireCleanAsync(cancellationToken).ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            if (transaction is not null)
                await transaction.DisposeAsync().ConfigureAwait(false);
            else
            {
                await ReleaseOwnedHandlesAsync(stateFile, ownership).ConfigureAwait(false);
            }
            throw;
        }
    }

    public Task<string?> ReadAsync(CancellationToken cancellationToken) =>
        RunAsync(async () =>
        {
            var record = await RequireCleanAsync(cancellationToken).ConfigureAwait(false);
            await ValidateOwnershipAsync(cancellationToken).ConfigureAwait(false);
            return await readNative(record.TargetGeneration, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task PublishAsync(string value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        return RunAsync(async () =>
        {
            var record = await RequireCleanAsync(cancellationToken).ConfigureAwait(false);
            validatePublication(value);
            cancellationToken.ThrowIfCancellationRequested();
            var pending = record with { Pending = true, PublicationGeneration = Guid.NewGuid() };
            // This is publication admission. Cancellation cannot detach pending
            // persistence, native completion, or retirement after this boundary.
            recoveryRequired = true;
            await WriteRecordAsync(pending).ConfigureAwait(false);
            await ValidateOwnershipAsync(CancellationToken.None).ConfigureAwait(false);
            await RequireMatchingRecordAsync(pending).ConfigureAwait(false);
            await publishNative(pending.TargetGeneration, value, CancellationToken.None).ConfigureAwait(false);

            // A successful callback must mean acknowledged completion of the actual
            // native write. No error/cancellation path reaches clean retirement.
            await ValidateOwnershipAsync(CancellationToken.None).ConfigureAwait(false);
            await RequireMatchingRecordAsync(pending).ConfigureAwait(false);
            var clean = pending with { Pending = false };
            await WriteRecordAsync(clean).ConfigureAwait(false);
            establishedRecord = clean;
            recoveryRequired = false;
            return true;
        }, cancellationToken);
    }

    private async Task<NativeSecretRegistryRecord> RequireCleanAsync(CancellationToken cancellationToken)
    {
        if (recoveryRequired) throw RecoveryFailure();
        try
        {
            await ValidateOwnershipAsync(cancellationToken).ConfigureAwait(false);
            var record = await ReadRecordAsync(cancellationToken).ConfigureAwait(false);
            if (record.Pending || (establishedRecord is { } established && record != established))
                throw RecoveryFailure();
            establishedRecord ??= record;
            return record;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            recoveryRequired = true;
            // Do not expose state-file paths or ownership metadata through helpers.
            throw RecoveryFailure();
        }
    }

    private async Task RequireMatchingRecordAsync(NativeSecretRegistryRecord expected)
    {
        var current = await ReadRecordAsync(CancellationToken.None).ConfigureAwait(false);
        if (current != expected)
        {
            recoveryRequired = true;
            throw RecoveryFailure();
        }
    }

    private async Task<NativeSecretRegistryRecord> ReadRecordAsync(CancellationToken cancellationToken)
    {
        try { return await ReadRecordCoreAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            recoveryRequired = true;
            throw RecoveryFailure();
        }
    }

    private async Task<NativeSecretRegistryRecord> ReadRecordCoreAsync(CancellationToken cancellationToken)
    {
        if (stateFile.Length != NativeSecretRegistryRecord.Length) throw RecoveryFailure();
        var bytes = new byte[NativeSecretRegistryRecord.Length];
        stateFile.Position = 0;
        await stateFile.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (stateFile.Length != NativeSecretRegistryRecord.Length) throw RecoveryFailure();
        return NativeSecretRegistryRecord.Decode(bytes);
    }

    private async Task WriteRecordAsync(NativeSecretRegistryRecord record)
    {
        try { await WriteRecordCoreAsync(record).ConfigureAwait(false); }
        catch
        {
            recoveryRequired = true;
            throw RecoveryFailure();
        }
    }

    private async Task WriteRecordCoreAsync(NativeSecretRegistryRecord record)
    {
        if (stateFile.Length != NativeSecretRegistryRecord.Length) throw RecoveryFailure();
        var bytes = record.Encode();
        stateFile.Position = 0;
        await stateFile.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
        await stateFile.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        stateFile.Flush(flushToDisk: true);
        if (stateFile.Length != NativeSecretRegistryRecord.Length) throw RecoveryFailure();
        // A failed clean flush may nevertheless leave valid clean bytes readable.
        // They are safe only because native acknowledgement preceded their write.
        // The current transaction still fails/poisons if any retirement step fails.
    }

    private async ValueTask ValidateOwnershipAsync(CancellationToken cancellationToken)
    {
        try { await validateOwnership(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            recoveryRequired = true;
            throw RecoveryFailure();
        }
    }

    private async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            cancellationToken.ThrowIfCancellationRequested();
            admittedOperations++;
        }

        var holdsOperationGate = false;
        try
        {
            await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
            holdsOperationGate = true;
            cancellationToken.ThrowIfCancellationRequested();
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            if (holdsOperationGate) operations.Release();
            lock (lifetime)
            {
                admittedOperations--;
                if (closing && admittedOperations == 0) drained.TrySetResult();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifetime)
        {
            if (closing) return new ValueTask(released.Task);
            closing = true;
            if (admittedOperations == 0) drained.TrySetResult();
        }

        _ = ReleaseAfterDrainAsync();
        return new ValueTask(released.Task);
    }

    private async Task ReleaseAfterDrainAsync()
    {
        try
        {
            await drained.Task.ConfigureAwait(false);
            try
            {
                await ReleaseOwnedHandlesAsync(stateFile, ownership).ConfigureAwait(false);
            }
            finally { operations.Dispose(); }
            released.TrySetResult();
        }
        catch
        {
            released.TrySetException(RecoveryFailure());
        }
    }

    private static async Task ReleaseOwnedHandlesAsync(FileStream stateFile, IAsyncDisposable ownership)
    {
        try
        {
            try { await stateFile.DisposeAsync().ConfigureAwait(false); }
            finally { await ownership.DisposeAsync().ConfigureAwait(false); }
        }
        catch { throw RecoveryFailure(); }
    }

    private static InvalidOperationException RecoveryFailure() =>
        new("Helper registrations require recovery before secure registry access can continue.");
}
