using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

// One entry per mail wrapper, called only while its database lifecycle lease is
// held. This caches a deterministic KDF result, never a connection, page, health
// result, schema state, recovery permission, or database-generation assertion.
internal sealed partial class SqlCipherDerivedKeyCache
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] DefaultSettings =
    [
        "PRAGMA cipher_default_kdf_iter = 256000;",
        "PRAGMA cipher_default_page_size = 4096;",
        "PRAGMA cipher_default_use_hmac = 1;",
        "PRAGMA cipher_default_plaintext_header_size = 0;",
        "PRAGMA cipher_default_hmac_algorithm = HMAC_SHA512;",
        "PRAGMA cipher_default_kdf_algorithm = PBKDF2_HMAC_SHA512;"
    ];
    private static readonly string[] ConnectionSettings = DefaultSettings
        .Select(value => value.Replace("cipher_default_kdf_iter", "kdf_iter", StringComparison.Ordinal)
            .Replace("cipher_default_", "cipher_", StringComparison.Ordinal)).ToArray();

    private byte[]? password;
    private byte[]? salt;
    private byte[]? derived;
    private string? runtime;

    // Best-effort final cleanup if a composition owner drops its mail wrapper.
    // This does not claim prompt GC, locked memory, or wiping the ISecretStore's
    // immutable returned string. Clear() wipes owned buffers on replacement/error.
    ~SqlCipherDerivedKeyCache() => Clear();

    public void Clear()
    {
        if (password is not null) CryptographicOperations.ZeroMemory(password);
        if (salt is not null) CryptographicOperations.ZeroMemory(salt);
        if (derived is not null) CryptographicOperations.ZeroMemory(derived);
        password = null;
        salt = null;
        derived = null;
        runtime = null;
    }

    // False leaves the fresh connection UNKEYED for the unchanged native path.
    // Once a raw key is applied, every failure throws and the caller disposes the
    // handle; never retry another key on a partially accessed SQLite connection.
    public async Task<bool> TryKeyExistingAsync(SqliteConnection connection,
        string path, string currentSecret, CancellationToken cancellationToken, ClaimedProviderDiagnosticFaultScope? diagnostics = null)
    {
        if (ProfileMutationDomain.CurrentPhysicalResources is { } actualLoan)
            return await TryKeyExistingOwnedAsync(connection, path, currentSecret, cancellationToken, diagnostics, actualLoan);

        byte[]? currentPassword = null;
        byte[]? currentSalt = null;
        byte[]? candidate = null;
        byte[]? keyspec = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Preserve native parsing for legacy x'...' key specifications and
            // encoding edge cases. Do not reinterpret already-raw key material.
            if (currentSecret.Length > 4096 || currentSecret.Contains('\0')
                || currentSecret.StartsWith("x'", StringComparison.OrdinalIgnoreCase))
                return Bypass();
            try { currentPassword = StrictUtf8.GetBytes(currentSecret); }
            catch (EncoderFallbackException) { return Bypass(); }
            if (currentPassword.Length is 0 or > 4096) return Bypass();

            currentSalt = await ReadExistingSaltAsync(path, cancellationToken, diagnostics);
            if (currentSalt is null) return Bypass();
            var currentRuntime = await ScalarTextAsync(connection, "PRAGMA cipher_version;", cancellationToken, diagnostics);
            // Retained cross-open proof covers the existing 4.5.2 build family,
            // verified Android 4.17.0, and verified macOS CommonCrypto 4.19.0.
            // Other platform/version pairs retain native keying until verified.
            if (!(currentRuntime == "4.5.2 community"
                || (OperatingSystem.IsAndroid() && currentRuntime == "4.17.0 community")
                || (OperatingSystem.IsMacOS() && currentRuntime == "4.19.0 community"))
                || !await SettingsEqualAsync(connection, "PRAGMA cipher_default_settings;", DefaultSettings, cancellationToken, diagnostics))
                return Bypass();

            var hit = password is not null && salt is not null && derived is not null
                && runtime == currentRuntime
                && CryptographicOperations.FixedTimeEquals(password, currentPassword)
                && CryptographicOperations.FixedTimeEquals(salt, currentSalt);
            if (hit)
                candidate = derived!.ToArray();
            else
            {
                Clear();
                candidate = Rfc2898DeriveBytes.Pbkdf2(currentPassword, currentSalt,
                    256000, HashAlgorithmName.SHA512, 32);
            }
            cancellationToken.ThrowIfCancellationRequested();
            keyspec = EncodeKeySpec(candidate, currentSalt);
            var result = SQLitePCL.raw.sqlite3_key(connection.Handle!, keyspec);
            if (result != SQLitePCL.raw.SQLITE_OK)
                throw new SqliteException("SQLCipher could not apply the mailbox key.", result);

            // Defaults may not be assumed to equal the actual keyed connection.
            // No policy-changing pragma is issued anywhere in this optimization.
            if (!await SettingsEqualAsync(connection, "PRAGMA cipher_settings;", ConnectionSettings, cancellationToken, diagnostics))
                throw new InvalidOperationException("SQLCipher mailbox settings changed while opening the database.");

            // PRAGMA key/cipher_version success does not authenticate a database.
            // Authenticate each fresh handle, including cache hits, before caller
            // writes or before publishing a derived value into the wrapper cache.
            await ScalarTextAsync(connection, "SELECT count(*) FROM sqlite_master;", cancellationToken, diagnostics);
            var afterSalt = await ReadExistingSaltAsync(path, cancellationToken, diagnostics);
            try
            {
                if (afterSalt is null || !CryptographicOperations.FixedTimeEquals(currentSalt, afterSalt))
                    throw new InvalidOperationException("The mailbox changed while its key was being verified.");
            }
            finally { if (afterSalt is not null) CryptographicOperations.ZeroMemory(afterSalt); }
            cancellationToken.ThrowIfCancellationRequested();
            if (!hit)
            {
                password = currentPassword;
                currentPassword = null;
                salt = currentSalt;
                currentSalt = null;
                derived = candidate;
                candidate = null;
                runtime = currentRuntime;
            }
            return true;
        }
        catch (Exception error)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
            diagnostics?.RecordBodyFailure(error);
            Clear();
            throw;
        }
        finally
        {
            if (currentPassword is not null) CryptographicOperations.ZeroMemory(currentPassword);
            if (currentSalt is not null) CryptographicOperations.ZeroMemory(currentSalt);
            if (candidate is not null) CryptographicOperations.ZeroMemory(candidate);
            if (keyspec is not null) CryptographicOperations.ZeroMemory(keyspec);
        }
    }

    private bool Bypass()
    {
        Clear();
        return false;
    }

    private static async Task<byte[]?> ReadExistingSaltAsync(string path, CancellationToken token, ClaimedProviderDiagnosticFaultScope? diagnostics = null)
    {
        try
        {
            var streamPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
                () => new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan), ProfileMutationDomain.CurrentPhysicalResources);
            var stream = streamPhysicalScope.Value;
            await using var streamRetirementScope = diagnostics?.Wrap(streamPhysicalScope) ?? streamPhysicalScope;
            try
            {
                // Fresh, incomplete, unknown-page-layout databases use native keying.
                // Do not create a salt or read it from a prior cache entry in this case.
                if (stream.Length < 4096 || stream.Length % 4096 != 0) return null;
                var bytes = new byte[16];
                try
                {
                    await stream.ReadExactlyAsync(bytes, token);
                    // A plaintext SQLite header is not a SQLCipher salt.
                    if (bytes.AsSpan().SequenceEqual("SQLite format 3\0"u8))
                    {
                        CryptographicOperations.ZeroMemory(bytes);
                        return null;
                    }
                    return bytes;
                }
                catch { CryptographicOperations.ZeroMemory(bytes); throw; }
            }
            catch (Exception diagnosticError)
            {
                streamPhysicalScope.RecordBodyFailure(diagnosticError);
                diagnostics?.RecordBodyFailure(diagnosticError);
                throw;
            }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static byte[] EncodeKeySpec(ReadOnlySpan<byte> key, ReadOnlySpan<byte> salt)
    {
        // ASCII x'<64 key hex><32 salt hex>'; no immutable raw-key string, SQL
        // command text, logging, error details, persistence, or key export API.
        const string digits = "0123456789abcdef";
        var result = new byte[99];
        result[0] = (byte)'x'; result[1] = (byte)'\''; result[^1] = (byte)'\'';
        for (var i = 0; i < 48; i++)
        {
            var value = i < 32 ? key[i] : salt[i - 32];
            result[2 + i * 2] = (byte)digits[value >> 4];
            result[3 + i * 2] = (byte)digits[value & 15];
        }
        return result;
    }

    private static async Task<bool> SettingsEqualAsync(SqliteConnection connection,
        string sql, string[] expected, CancellationToken token, ClaimedProviderDiagnosticFaultScope? diagnostics = null)
    {
        var commandPhysicalScope = ProfilePhysicalResourceScope<SqliteCommand>.Create(
            () => connection.CreateCommand(), ProfileMutationDomain.CurrentPhysicalResources);
        var command = commandPhysicalScope.Value;
        await using var commandRetirementScope = diagnostics?.Wrap(commandPhysicalScope) ?? commandPhysicalScope;
        try
        {
            command.CommandText = sql;
            var readerPhysicalScope = await ProfilePhysicalResourceScope<SqliteDataReader>.CreateAsync(
                async () => await command.ExecuteReaderAsync(token), ProfileMutationDomain.CurrentPhysicalResources).ConfigureAwait(false);
            var reader = readerPhysicalScope.Value;
            await using var readerRetirementScope = diagnostics?.Wrap(readerPhysicalScope) ?? readerPhysicalScope;
            try
            {
                var actual = new List<string>();
                while (await reader.ReadAsync(token))
                {
                    if (actual.Count == expected.Length || reader.IsDBNull(0)) return false;
                    actual.Add(reader.GetString(0));
                }
                return actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal));
            }
            catch (Exception diagnosticError)
            {
                readerPhysicalScope.RecordBodyFailure(diagnosticError);
                diagnostics?.RecordBodyFailure(diagnosticError);
                throw;
            }
        }
        catch (Exception diagnosticError)
        {
            commandPhysicalScope.RecordBodyFailure(diagnosticError);
            diagnostics?.RecordBodyFailure(diagnosticError);
            throw;
        }
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection,
        string sql, CancellationToken token, ClaimedProviderDiagnosticFaultScope? diagnostics = null)
    {
        var commandPhysicalScope = ProfilePhysicalResourceScope<SqliteCommand>.Create(
            () => connection.CreateCommand(), ProfileMutationDomain.CurrentPhysicalResources);
        var command = commandPhysicalScope.Value;
        await using var commandRetirementScope = diagnostics?.Wrap(commandPhysicalScope) ?? commandPhysicalScope;
        try
        {
            command.CommandText = sql;
            var result = await command.ExecuteScalarAsync(token);
            return result is null or DBNull ? null : Convert.ToString(result, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception diagnosticError)
        {
            commandPhysicalScope.RecordBodyFailure(diagnosticError);
            diagnostics?.RecordBodyFailure(diagnosticError);
            throw;
        }
    }
}
