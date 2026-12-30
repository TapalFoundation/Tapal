using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

internal sealed partial class SqlCipherDerivedKeyCache
{
    // Selected producers already hold the real connection's lifecycle owner.
    // This route supplies physical custody only; cache facts grant no authority.
    private async Task<bool> TryKeyExistingOwnedAsync(SqliteConnection connection,
        string path, string currentSecret, CancellationToken cancellationToken,
        ClaimedProviderDiagnosticFaultScope? diagnostics, ProfilePhysicalResourceLoan actualLoan)
    {
        ProfilePhysicalResourceScope<KeyMaterialBuffer>? currentPassword = null;
        ProfilePhysicalResourceScope<KeyMaterialBuffer>? currentSalt = null;
        ProfilePhysicalResourceScope<KeyMaterialBuffer>? candidate = null;
        ProfilePhysicalResourceScope<KeyMaterialBuffer>? keyspec = null;
        ProfilePhysicalResourceScope<KeyMaterialBuffer>? afterSalt = null;
        Exception? firstBodyFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (currentSecret.Length > 4096 || currentSecret.Contains('\0')
                || currentSecret.StartsWith("x'", StringComparison.OrdinalIgnoreCase))
                return BypassOwned(actualLoan, diagnostics);

            currentPassword = ReserveKeyMaterial(actualLoan);
            try
            {
                var count = StrictUtf8.GetByteCount(currentSecret);
                var destination = currentPassword.Value.Allocate(count);
                StrictUtf8.GetBytes(currentSecret.AsSpan(), destination.AsSpan());
            }
            catch (EncoderFallbackException) { return BypassOwned(actualLoan, diagnostics); }
            if (currentPassword.Value.Bytes.Length is 0 or > 4096)
                return BypassOwned(actualLoan, diagnostics);

            currentSalt = ReserveKeyMaterial(actualLoan);
            var saltBytes = await ReadExistingSaltOwnedAsync(path, currentSalt, actualLoan,
                cancellationToken, diagnostics).ConfigureAwait(false);
            if (saltBytes is null) return BypassOwned(actualLoan, diagnostics);
            var currentRuntime = await ScalarTextAsync(connection, "PRAGMA cipher_version;", cancellationToken, diagnostics);
            if (!(currentRuntime == "4.5.2 community"
                || (OperatingSystem.IsAndroid() && currentRuntime == "4.17.0 community")
                || (OperatingSystem.IsMacOS() && currentRuntime == "4.19.0 community"))
                || !await SettingsEqualAsync(connection, "PRAGMA cipher_default_settings;", DefaultSettings, cancellationToken, diagnostics))
                return BypassOwned(actualLoan, diagnostics);

            var hit = password is not null && salt is not null && derived is not null
                && runtime == currentRuntime
                && CryptographicOperations.FixedTimeEquals(password, currentPassword.Value.Bytes)
                && CryptographicOperations.FixedTimeEquals(salt, saltBytes);
            candidate = ReserveKeyMaterial(actualLoan);
            if (hit)
            {
                var cachedDerived = derived!;
                cachedDerived.AsSpan().CopyTo(candidate.Value.Allocate(cachedDerived.Length));
            }
            else
            {
                ClearOwnedCache(actualLoan, diagnostics);
                Rfc2898DeriveBytes.Pbkdf2(currentPassword.Value.Bytes, saltBytes,
                    candidate.Value.Allocate(32), 256000, HashAlgorithmName.SHA512);
            }
            cancellationToken.ThrowIfCancellationRequested();
            keyspec = ReserveKeyMaterial(actualLoan);
            FillOwnedKeySpec(candidate.Value.Bytes, saltBytes, keyspec.Value.Allocate(99));
            var result = SQLitePCL.raw.sqlite3_key(connection.Handle!, keyspec.Value.Bytes);
            if (result != SQLitePCL.raw.SQLITE_OK)
                throw new SqliteException("SQLCipher could not apply the mailbox key.", result);

            if (!await SettingsEqualAsync(connection, "PRAGMA cipher_settings;", ConnectionSettings, cancellationToken, diagnostics))
                throw new InvalidOperationException("SQLCipher mailbox settings changed while opening the database.");
            await ScalarTextAsync(connection, "SELECT count(*) FROM sqlite_master;", cancellationToken, diagnostics);
            afterSalt = ReserveKeyMaterial(actualLoan);
            var verifiedSalt = await ReadExistingSaltOwnedAsync(path, afterSalt, actualLoan,
                cancellationToken, diagnostics).ConfigureAwait(false);
            Exception? verificationFailure = null;
            try
            {
                if (verifiedSalt is null || !CryptographicOperations.FixedTimeEquals(saltBytes, verifiedSalt))
                    throw new InvalidOperationException("The mailbox changed while its key was being verified.");
            }
            catch (Exception error)
            {
                verificationFailure = error;
                ObserveKeyBodyFailure(error, diagnostics, afterSalt);
                throw;
            }
            finally
            {
                RetireKeyMaterial(afterSalt, actualLoan, diagnostics, verificationFailure);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!hit)
            {
                // The actual cache receives each array before its temporary
                // owner relinquishes it. Clear() remains its original consumer.
                currentPassword.Value.TransferTo(ref password);
                currentSalt.Value.TransferTo(ref salt);
                candidate.Value.TransferTo(ref derived);
                runtime = currentRuntime;
            }
            return true;
        }
        catch (Exception error)
        {
            firstBodyFailure = error;
            ObserveKeyBodyFailure(error, diagnostics, currentPassword);
            ObserveKeyBodyFailure(error, null, currentSalt);
            ObserveKeyBodyFailure(error, null, candidate);
            ObserveKeyBodyFailure(error, null, keyspec);
            ObserveKeyBodyFailure(error, null, afterSalt);
            try { ClearOwnedCache(actualLoan, diagnostics); }
            catch (Exception) { /* Actual cache fields and loan B remain held; keep this invocation's A. */ }
            throw;
        }
        finally
        {
            Exception? firstRetirementFailure = null;
            Retire(currentPassword);
            Retire(currentSalt);
            Retire(candidate);
            Retire(keyspec);
            Retire(afterSalt);
            if (firstBodyFailure is null && firstRetirementFailure is not null)
                ExceptionDispatchInfo.Capture(firstRetirementFailure).Throw();

            void Retire(ProfilePhysicalResourceScope<KeyMaterialBuffer>? actual)
            {
                try { RetireKeyMaterial(actual, actualLoan, diagnostics, bodyFailure: null); }
                catch (Exception error) { firstRetirementFailure ??= error; }
            }
        }
    }

    private bool BypassOwned(ProfilePhysicalResourceLoan actualLoan, ClaimedProviderDiagnosticFaultScope? diagnostics)
    {
        ClearOwnedCache(actualLoan, diagnostics);
        return false;
    }

    private void ClearOwnedCache(ProfilePhysicalResourceLoan actualLoan, ClaimedProviderDiagnosticFaultScope? diagnostics)
    {
        try { Clear(); }
        catch (Exception error)
        {
            // Clear's fields remain intact until every actual zero succeeds.
            actualLoan.RecordRetirementFailure(error);
            try { diagnostics?.RecordRetirementFailure(error); }
            catch (Exception) { /* The actual loan already retains B. */ }
            throw;
        }
    }

    private static ProfilePhysicalResourceScope<KeyMaterialBuffer> ReserveKeyMaterial(ProfilePhysicalResourceLoan actualLoan) =>
        ProfilePhysicalResourceScope<KeyMaterialBuffer>.Create(() => new KeyMaterialBuffer(), actualLoan);

    private static void ObserveKeyBodyFailure(Exception error, ClaimedProviderDiagnosticFaultScope? diagnostics,
        ProfilePhysicalResourceScope<KeyMaterialBuffer>? actual = null)
    {
        try
        {
            if (actual is not null) actual.RecordBodyFailure(error);
            else ProfileMutationDomain.RecordCurrentBodyFailure(error);
        }
        catch (Exception) { /* The caller's plain first A is already stored. */ }
        try { diagnostics?.RecordBodyFailure(error); }
        catch (Exception) { /* Diagnostics cannot replace the invocation's raw A. */ }
    }

    private static void RetireKeyMaterial(ProfilePhysicalResourceScope<KeyMaterialBuffer>? actual,
        ProfilePhysicalResourceLoan actualLoan, ClaimedProviderDiagnosticFaultScope? diagnostics, Exception? bodyFailure)
    {
        if (actual is null) return;
        try { actualLoan.RetireSynchronously(actual.ActualPhysicalOwner); }
        catch (Exception error)
        {
            // Also cover a failed retirement admission before the real cached
            // attempt starts; the exact pre-owned buffer remains in the loan.
            actualLoan.RecordRetirementFailure(error);
            try { diagnostics?.RecordRetirementFailure(error); }
            catch (Exception) { /* Actual B is already retained before the observer. */ }
            if (bodyFailure is null) throw;
        }
    }

    private static async Task<byte[]?> ReadExistingSaltOwnedAsync(string path,
        ProfilePhysicalResourceScope<KeyMaterialBuffer> receiver, ProfilePhysicalResourceLoan actualLoan,
        CancellationToken token, ClaimedProviderDiagnosticFaultScope? diagnostics)
    {
        ProfilePhysicalResourceScope<FileStream>? streamOwner = null;
        Exception? firstBodyFailure = null;
        try
        {
            try
            {
                streamOwner = ProfilePhysicalResourceScope<FileStream>.Create(
                    () => new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan), actualLoan);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            var stream = streamOwner.Value;
            if (stream.Length < 4096 || stream.Length % 4096 != 0) return null;
            var bytes = receiver.Value.Allocate(16);
            await stream.ReadExactlyAsync(bytes, token);
            if (bytes.AsSpan().SequenceEqual("SQLite format 3\0"u8))
            {
                RetireKeyMaterial(receiver, actualLoan, diagnostics, bodyFailure: null);
                return null;
            }
            return bytes;
        }
        catch (Exception error)
        {
            firstBodyFailure = error;
            ObserveKeyBodyFailure(error, diagnostics, receiver);
            try { streamOwner?.RecordBodyFailure(error); }
            catch (Exception) { /* Raw A precedes either actual cleanup. */ }
            // On a failed read, the receiving owner retires before the stream,
            // preserving the original method's buffer-zero boundary.
            RetireKeyMaterial(receiver, actualLoan, diagnostics, error);
            throw;
        }
        finally
        {
            if (streamOwner is not null)
            {
                try { await actualLoan.RetireAsync(streamOwner.ActualPhysicalOwner).ConfigureAwait(false); }
                catch (Exception error)
                {
                    actualLoan.RecordRetirementFailure(error);
                    try { diagnostics?.RecordRetirementFailure(error); }
                    catch (Exception) { /* The exact actual stream and B stay in the loan. */ }
                    if (firstBodyFailure is null) throw;
                }
            }
        }
    }

    private static void FillOwnedKeySpec(ReadOnlySpan<byte> key, ReadOnlySpan<byte> salt, Span<byte> result)
    {
        const string digits = "0123456789abcdef";
        result[0] = (byte)'x'; result[1] = (byte)'\''; result[^1] = (byte)'\'';
        for (var i = 0; i < 48; i++)
        {
            var value = i < 32 ? key[i] : salt[i - 32];
            result[2 + i * 2] = (byte)digits[value >> 4];
            result[3 + i * 2] = (byte)digits[value & 15];
        }
    }

    private sealed class KeyMaterialBuffer : IDisposable
    {
        private byte[]? bytes;
        internal byte[] Bytes => bytes ?? throw new InvalidOperationException("The actual key-material buffer has not been allocated.");
        internal byte[] Allocate(int length)
        {
            if (bytes is not null) throw new InvalidOperationException("The key-material receiver already holds its actual buffer.");
            bytes = new byte[length];
            return bytes;
        }
        internal void TransferTo(ref byte[]? actualCacheField)
        {
            var actual = Bytes;
            actualCacheField = actual;
            bytes = null;
        }
        public void Dispose()
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            bytes = null;
        }
    }
}
