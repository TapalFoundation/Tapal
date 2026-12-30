using System.Text;
using Tapal.Platform;

namespace Tapal.Platform.Android;

public sealed partial class AndroidKeyStoreSecretStore
{
    private const int MaximumRegistryUtf16Units = 1_048_576;
    private const int MaximumRegistryUtf8Bytes = 1_048_576;
    private const int MaximumRegistryCiphertextBytes = MaximumRegistryUtf8Bytes + 16;
    private const int MaximumRegistryIvBase64Characters = 24; // 16 native IV bytes.
    private const int MaximumRegistryCipherBase64Characters =
        ((MaximumRegistryCiphertextBytes + 2) / 3) * 4;
    // Convert.FromBase64String has historically accepted whitespace. Allow a
    // bounded amount, including in existing records, but never an unbounded
    // preference string, Split result or decode allocation.
    private const int MaximumRegistryBase64Whitespace = 1_024;
    private const int MaximumRegistryEnvelopeCharacters = 3 + MaximumRegistryIvBase64Characters +
        MaximumRegistryCipherBase64Characters + MaximumRegistryBase64Whitespace;
    private static readonly UTF8Encoding StrictRegistryUtf8 = new(false, true);

    // One fixed, credential-protected application container in the primary process.
    // Lock order is RegistryGate -> Gate. SharedPreferences is not multi-process safe.
    // An uncertain Commit may leave a process-local disk worker running. The shared
    // poison latch excludes all later access until actual process exit; disposing a
    // store/transaction or recreating an Activity must never clear that condition.
    private static readonly SemaphoreSlim RegistryGate = new(1, 1);

    public async ValueTask<ISecretRegistryTransaction> AcquireRegistryAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await RegistryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfWriteFailed();
            }
            finally { Gate.Release(); }

            return new RegistryTransaction(this);
        }
        catch
        {
            RegistryGate.Release();
            throw;
        }
    }

    private static void RejectRegistryMutation(string name)
    {
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
            throw new InvalidOperationException("Helper registry changes require a registry transaction.");
    }

    private sealed class RegistryTransaction(AndroidKeyStoreSecretStore owner) : ISecretRegistryTransaction
    {
        private readonly object lifetime = new();
        private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool closing;
        private int admittedOperations;

        public Task<string?> ReadAsync(CancellationToken cancellationToken) =>
            RunAsync(() => owner.ReadCore(SecretRegistryStorage.Name, enforceRegistryBudget: true),
                cancellationToken);

        public Task PublishAsync(string value, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(value);
            return RunAsync(() =>
            {
                owner.SaveCore(SecretRegistryStorage.Name, value, enforceRegistryBudget: true);
                return true;
            }, cancellationToken);
        }

        private async Task<T> RunAsync<T>(Func<T> operation, CancellationToken cancellationToken)
        {
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                cancellationToken.ThrowIfCancellationRequested();
                admittedOperations++;
            }

            var holdsPrimitiveGate = false;
            try
            {
                // Gate serializes all operations, including calls admitted through
                // this same transaction and updates to other secrets/master keys.
                await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                holdsPrimitiveGate = true;
                owner.ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfWriteFailed();
                // Commit is synchronous. Never detach it or report cancellation
                // after publication. False/exception poisons ALL wrappers before
                // Gate is released; waiting/new operations check that shared latch.
                return operation();
            }
            finally
            {
                if (holdsPrimitiveGate) Gate.Release();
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

            // No synchronous wait and no caller cancellation: all admitted work
            // must settle before this ownership may be released. Repeated callers
            // await the same release, including any failure to release.
            _ = ReleaseAfterDrainAsync();
            return new ValueTask(released.Task);
        }

        private async Task ReleaseAfterDrainAsync()
        {
            try
            {
                await drained.Task.ConfigureAwait(false);
                RegistryGate.Release();
                released.TrySetResult();
            }
            catch (Exception exception)
            {
                released.TrySetException(exception);
            }
        }
    }

    private static void RequireRegistryTextBounds(string value)
    {
        if (value.Length > MaximumRegistryUtf16Units) throw RegistryBudgetFailure();
        try
        {
            if (StrictRegistryUtf8.GetByteCount(value) > MaximumRegistryUtf8Bytes)
                throw RegistryBudgetFailure();
        }
        catch (EncoderFallbackException) { throw RegistryBudgetFailure(); }
    }

    // The OS/JNI has already materialized payload. This scan precedes Tapal's
    // Split, Base64, AES and managed plaintext allocations. The old canonical
    // 2:IV:ciphertext wire remains readable, plus at most 1,024 whitespace chars.
    private static void RequireRegistryEnvelopeBounds(string payload)
    {
        if (payload.Length > MaximumRegistryEnvelopeCharacters) throw RegistryBudgetFailure();
        var first = payload.IndexOf(':');
        if (first != PayloadVersion.Length || first < 0 ||
            !payload.AsSpan(0, first).SequenceEqual(PayloadVersion.AsSpan()))
            throw new InvalidOperationException("Android secure storage found an unsupported secret record.");
        var second = payload.IndexOf(':', first + 1);
        if (second < 0 || payload.IndexOf(':', second + 1) >= 0)
            throw new InvalidOperationException("Android secure storage found an unsupported secret record.");

        var whitespace = 0;
        RequireBase64Segment(payload.AsSpan(first + 1, second - first - 1),
            MaximumRegistryIvBase64Characters, ref whitespace);
        RequireBase64Segment(payload.AsSpan(second + 1),
            MaximumRegistryCipherBase64Characters, ref whitespace);
    }

    private static void RequireBase64Segment(ReadOnlySpan<char> encoded, int maximumDataCharacters,
        ref int whitespace)
    {
        var data = 0;
        foreach (var character in encoded)
        {
            if (char.IsWhiteSpace(character))
            {
                if (++whitespace > MaximumRegistryBase64Whitespace) throw RegistryBudgetFailure();
            }
            else if (++data > maximumDataCharacters) throw RegistryBudgetFailure();
        }
    }

    private static void RequireRegistryCipherBounds(byte[] initializationVector, byte[] ciphertext)
    {
        if (initializationVector.Length is < 12 or > 16 ||
            ciphertext.Length is < 16 or > MaximumRegistryCiphertextBytes)
            throw RegistryBudgetFailure();
    }

    private static InvalidDataException RegistryBudgetFailure() =>
        new("The helper registry exceeds its supported text or storage limit.");
}
