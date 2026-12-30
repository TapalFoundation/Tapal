using System.Security.Cryptography;

namespace Tapal.Platform;

internal enum NativeSecretRegistryRecoveryState { Clean, Pending, Invalid, UnsupportedVersion }

/// <summary>Opaque, immutable confirmation snapshot. Never serialize its private fingerprints.</summary>
internal sealed class NativeSecretRegistryRecoveryObservation
{
    private readonly byte[] authority;
    private readonly byte[] contentHash;
    private readonly int length;
    internal NativeSecretRegistryRecoveryState State { get; }
    internal Guid? TargetGeneration { get; }
    internal Guid? PublicationGeneration { get; }

    internal NativeSecretRegistryRecoveryObservation(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> authority)
    {
        this.authority = authority.ToArray();
        contentHash = SHA256.HashData(bytes);
        length = bytes.Length;
        // A recognizable newer/unknown protocol is not silently downgraded by reset.
        if (bytes.Length >= 8 && bytes[..6].SequenceEqual("TPLREG"u8) &&
            !bytes.Slice(6, 2).SequenceEqual("01"u8) && !bytes.Slice(6, 2).SequenceEqual("02"u8))
        {
            State = NativeSecretRegistryRecoveryState.UnsupportedVersion;
            return;
        }
        try
        {
            var record = NativeSecretRegistryRecord.Decode(bytes);
            State = record.Pending ? NativeSecretRegistryRecoveryState.Pending : NativeSecretRegistryRecoveryState.Clean;
            TargetGeneration = record.TargetGeneration;
            PublicationGeneration = record.PublicationGeneration;
        }
        catch (InvalidOperationException) { State = NativeSecretRegistryRecoveryState.Invalid; }
    }

    internal bool Matches(NativeSecretRegistryRecoveryObservation other) =>
        length == other.length && CryptographicOperations.FixedTimeEquals(authority, other.authority) &&
        CryptographicOperations.FixedTimeEquals(contentHash, other.contentHash);
}

internal sealed class NativeSecretRegistryRecoveryConflictException : InvalidOperationException
{
    internal NativeSecretRegistryRecoveryConflictException()
        : base("Helper access changed. Review its current state before resetting.") { }
}

internal sealed class NativeSecretRegistryResetIndeterminateException : InvalidOperationException
{
    internal NativeSecretRegistryResetIndeterminateException()
        : base("Helper access may have changed. Review its current state before taking further action.") { }
}

/// <summary>
/// Explicit reset of an EXISTING, authoritatively owned state file. No native
/// credential access, provisioning, transport shutdown or user confirmation UI.
/// The adapter must acquire the same canonical gate used by normal transactions.
/// </summary>
internal static class NativeSecretRegistryRecovery
{
    private const int MaximumObservedBytes = 4096;

    // Both APIs transfer stream/ownership after argument checks and release them
    // after all admitted I/O settles. The authority digest must bind OS identity,
    // root, lock and state-file identities across the two separate acquisitions.
    internal static async Task<NativeSecretRegistryRecoveryObservation> ObserveAsync(
        FileStream stateFile, IAsyncDisposable ownership, Func<CancellationToken, ValueTask> validateOwnership,
        ReadOnlyMemory<byte> authorityFingerprint, CancellationToken cancellationToken)
    {
        ValidateArguments(stateFile, ownership, validateOwnership, authorityFingerprint);
        try
        {
            var authority = authorityFingerprint.ToArray();
            return await ReadObservationAsync(stateFile, validateOwnership, authority, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { throw Unavailable(); }
        finally { await ReleaseAsync(stateFile, ownership, mutationAdmitted: false).ConfigureAwait(false); }
    }

    internal static async Task<NativeSecretRegistryRecoveryObservation> ResetAsync(
        FileStream stateFile, IAsyncDisposable ownership, Func<CancellationToken, ValueTask> validateOwnership,
        ReadOnlyMemory<byte> authorityFingerprint, NativeSecretRegistryRecoveryObservation expected,
        CancellationToken cancellationToken)
    {
        ValidateArguments(stateFile, ownership, validateOwnership, authorityFingerprint);
        ArgumentNullException.ThrowIfNull(expected);
        var mutationAdmitted = false;
        try
        {
            var authority = authorityFingerprint.ToArray();
            var current = await ReadObservationAsync(stateFile, validateOwnership, authority, cancellationToken).ConfigureAwait(false);
            if (!expected.Matches(current)) throw new NativeSecretRegistryRecoveryConflictException();
            if (current.State == NativeSecretRegistryRecoveryState.UnsupportedVersion) throw Unavailable();

            NativeSecretRegistryRecord fresh;
            do { fresh = NativeSecretRegistryRecord.CreateFreshBinding(); }
            while (fresh.TargetGeneration == current.TargetGeneration);
            var bytes = fresh.Encode();
            var intended = new NativeSecretRegistryRecoveryObservation(bytes, authority);
            await validateOwnership(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            mutationAdmitted = true;

            // Persist the fresh prefix BEFORE truncating an invalid longer file.
            // Call order alone is insufficient: a crash must not persist shorter
            // length while restoring an older valid prefix. No old target repair.
            stateFile.Position = 0;
            await stateFile.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            await stateFile.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            stateFile.Flush(flushToDisk: true);
            await validateOwnership(CancellationToken.None).ConfigureAwait(false);
            if (stateFile.Length != NativeSecretRegistryRecord.Length)
            {
                stateFile.SetLength(NativeSecretRegistryRecord.Length);
                await stateFile.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                stateFile.Flush(flushToDisk: true);
            }
            var actual = await ReadObservationAsync(stateFile, validateOwnership, authority, CancellationToken.None).ConfigureAwait(false);
            if (!intended.Matches(actual)) throw new NativeSecretRegistryResetIndeterminateException();
            return actual;
        }
        catch (NativeSecretRegistryRecoveryConflictException) when (!mutationAdmitted) { throw; }
        catch (OperationCanceledException) when (!mutationAdmitted && cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            // No rollback: an unacknowledged reset may nevertheless have persisted
            // its new valid binding. A later observation must determine the state.
            if (mutationAdmitted) throw new NativeSecretRegistryResetIndeterminateException();
            throw Unavailable();
        }
        finally { await ReleaseAsync(stateFile, ownership, mutationAdmitted).ConfigureAwait(false); }
    }

    private static async Task<NativeSecretRegistryRecoveryObservation> ReadObservationAsync(
        FileStream stateFile, Func<CancellationToken, ValueTask> validateOwnership, byte[] authority,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!stateFile.CanRead || !stateFile.CanWrite || !stateFile.CanSeek) throw Unavailable();
        await validateOwnership(cancellationToken).ConfigureAwait(false);
        var length = stateFile.Length;
        if (length < 0 || length > MaximumObservedBytes) throw Unavailable();
        var bytes = new byte[(int)length];
        try
        {
            stateFile.Position = 0;
            await stateFile.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (stateFile.Length != length) throw Unavailable();
            await validateOwnership(cancellationToken).ConfigureAwait(false);
            return new NativeSecretRegistryRecoveryObservation(bytes, authority);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void ValidateArguments(FileStream stateFile, IAsyncDisposable ownership,
        Func<CancellationToken, ValueTask> validateOwnership, ReadOnlyMemory<byte> authorityFingerprint)
    {
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(ownership);
        ArgumentNullException.ThrowIfNull(validateOwnership);
        if (authorityFingerprint.Length != 32) throw new ArgumentException("An ownership fingerprint is required.", nameof(authorityFingerprint));
    }

    private static async Task ReleaseAsync(FileStream stateFile, IAsyncDisposable ownership, bool mutationAdmitted)
    {
        try
        {
            try { await stateFile.DisposeAsync().ConfigureAwait(false); }
            finally { await ownership.DisposeAsync().ConfigureAwait(false); }
        }
        catch
        {
            if (mutationAdmitted) throw new NativeSecretRegistryResetIndeterminateException();
            throw Unavailable();
        }
    }

    private static InvalidOperationException Unavailable() =>
        new("Helper access recovery requires an established, supported ownership domain and readable state.");
}
