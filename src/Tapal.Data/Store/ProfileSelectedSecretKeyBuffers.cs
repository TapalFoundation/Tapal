using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>Owns selected initialization buffers through their real consumers.</summary>
internal static class ProfileSelectedSecretKeyBuffers
{
    private const int KeySize = 32;

    internal static async Task<string> GenerateAsync(ISecretStore actualStore, string name,
        ProfilePhysicalResourceLoan actualLoan, CancellationToken cancellationToken)
    {
        var owned = ProfilePhysicalResourceScope<GeneratedKey>.Create(() => new GeneratedKey(), actualLoan);
        string? value = null;
        Exception? first = null;
        try
        {
            // Both the provider and the exact loan retain this name-bound operation
            // before the first candidate byte exists. Reservation performs no I/O.
            owned.Value.Reservation = ProfileSecretCreation.ReserveAsync(
                actualStore, name, actualLoan, cancellationToken);
            owned.Value.Operation = await owned.Value.Reservation.ConfigureAwait(false);
            owned.Value.Bytes = new byte[KeySize];
            RandomNumberGenerator.Fill(owned.Value.Bytes);
            owned.Value.Candidate = Convert.ToBase64String(owned.Value.Bytes);
            owned.Value.Producer = ProfileSecretCreation.CreateAsync(owned.Value.Operation,
                owned.Value.Candidate, actualLoan, cancellationToken,
                error => ObserveBody(owned, error));
            value = await owned.Value.Producer.ConfigureAwait(false);
            owned.Value.KnownValue = value; // Historical data; never physical confirmation.
        }
        catch (Exception error)
        {
            first = error;
            ObserveBody(owned, error);
        }
        try { await actualLoan.RetireAsync(owned.ActualPhysicalOwner).ConfigureAwait(false); }
        catch (Exception error) { actualLoan.RecordRetirementFailure(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return value!;
    }

    // Initialization consumes a decoded key immediately. Other Blob AES callers
    // retain their existing bodies and require their own later consumer integration.
    internal static async Task ValidateAndRetireBlobKeyAsync(string encoded,
        ProfilePhysicalResourceLoan actualLoan)
    {
        var owned = ProfilePhysicalResourceScope<DecodedKey>.Create(() => new DecodedKey(), actualLoan);
        Exception? first = null;
        try
        {
            var (inputLength, resultLength) = DecodeLengths(encoded);
            owned.Value.Bytes = new byte[resultLength];
            if (!Convert.TryFromBase64Chars(encoded.AsSpan(0, inputLength), owned.Value.Bytes, out _))
                throw FrameworkInvalidBase64();
            if (owned.Value.Bytes.Length != KeySize)
                throw new InvalidDataException("The mailbox blob encryption key has an invalid length.");
        }
        catch (FormatException error)
        {
            first = new InvalidDataException("The mailbox blob encryption key is invalid.", error);
            ObserveBody(owned, first);
        }
        catch (Exception error) { first = error; ObserveBody(owned, error); }
        try { await actualLoan.RetireAsync(owned.ActualPhysicalOwner).ConfigureAwait(false); }
        catch (Exception error) { actualLoan.RecordRetirementFailure(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static void ObserveBody<T>(ProfilePhysicalResourceScope<T> owned, Exception error)
        where T : class, IDisposable
    {
        try { owned.RecordBodyFailure(error); }
        catch (Exception) { /* The caller keeps the already known raw body error. */ }
    }

    // Exact .NET 10.0.11 FromBase64CharPtr allocation policy. Its permissive
    // length scan is separate from the actual decoder's four whitespace chars.
    private static (int InputLength, int ResultLength) DecodeLengths(string encoded)
    {
        var inputLength = encoded.Length;
        while (inputLength > 0 && (encoded[inputLength - 1] is ' ' or '\n' or '\r' or '\t'))
            inputLength--;
        var useful = inputLength;
        var padding = 0;
        for (var index = 0; index < inputLength; index++)
        {
            var value = encoded[index];
            if (value <= ' ') useful--;
            else if (value == '=') { useful--; padding++; }
        }
        var tail = padding switch
        {
            0 => 0,
            1 => 2,
            2 => 1,
            _ => throw FrameworkInvalidBase64()
        };
        return (inputLength, useful / 4 * 3 + tail);
    }

    private static FormatException FrameworkInvalidBase64()
    {
        // The same framework resource/message, with a constant rejected by its
        // padding scan before allocation; no private input is decoded here.
        try { _ = Convert.FromBase64String("==="); }
        catch (FormatException error) { return error; }
        throw new InvalidOperationException("The runtime Base64 validation contract changed.");
    }

    private sealed class DecodedKey : IDisposable
    {
        internal byte[]? Bytes;
        public void Dispose()
        {
            if (Bytes is { } actual) CryptographicOperations.ZeroMemory(actual);
            Bytes = null; // A failed zero leaves the exact array in its retained scope.
        }
    }

    private sealed class GeneratedKey : IDisposable, IAsyncDisposable
    {
        internal byte[]? Bytes;
        internal PlatformSecretCreationOperation? Operation;
        internal Task<PlatformSecretCreationOperation>? Reservation;
        internal Task<string>? Producer;
        internal string? Candidate, KnownValue;
        private readonly object gate = new();
        private Task? retirement, actualCloseProducer;

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted;
            lock (gate)
            {
                if (retirement is not null) return new(retirement);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                retirement = admitted.Task;
            }
            actualCloseProducer = CloseAsync(admitted);
            return new(admitted.Task);
        }

        private async Task CloseAsync(TaskCompletionSource admitted)
        {
            try
            {
                if (Reservation is { } reservation)
                    try { Operation ??= await reservation.ConfigureAwait(false); }
                    catch (Exception) { /* Failed memory-only preparation never produced candidate bytes. */ }
                if (Producer is { } producer)
                    try { KnownValue ??= await producer.ConfigureAwait(false); }
                    catch (Exception) { /* Raw body A is separate from the genuine child's physical close. */ }
                if (Operation is { } operation)
                {
                    KnownValue ??= operation.ActualProduced;
                    await operation.DisposeAsync().ConfigureAwait(false);
                }
                if (Bytes is { } actual) CryptographicOperations.ZeroMemory(actual);
                Bytes = null;
                Operation = null;
                Candidate = null;
                admitted.TrySetResult();
            }
            catch (Exception error)
            {
                // Actual operation, candidate, buffer and failed close stay held.
                admitted.TrySetException(error);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (retirement is not null)
                {
                    if (!retirement.IsCompleted)
                        throw new InvalidOperationException("Selected key retirement requires its asynchronous child join.");
                    retirement.GetAwaiter().GetResult();
                    return;
                }
                if (Reservation is not null || Producer is not null || Operation is not null)
                    throw new InvalidOperationException("Selected key retirement requires its asynchronous child join.");
                if (Bytes is { } actual) CryptographicOperations.ZeroMemory(actual);
                Bytes = null;
            }
        }
    }
}
