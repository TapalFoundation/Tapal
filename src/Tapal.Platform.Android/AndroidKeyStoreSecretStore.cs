using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Tapal.Platform;

namespace Tapal.Platform.Android;

public sealed partial class AndroidKeyStoreSecretStore : ISecretStore, ISecretRegistryTransactionProvider, IDisposable
{
    private const string KeyAlias = "com.tapal.app.master-key.v1";
    private const string PreferencesName = "com.tapal.app.encrypted-secrets.v1";
    private const string PayloadVersion = "2";
    private readonly ISharedPreferences preferences;
    // SharedPreferences is supported only in Tapal's primary process. One gate must
    // cover every wrapper and every name, including first creation of the master key.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool writeFailureRequiresRestart;
    private int disposed;

    public AndroidKeyStoreSecretStore(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var application = global::Android.App.Application.Context;
        if (application is null || context.IsDeviceProtectedStorage || application.IsDeviceProtectedStorage ||
            !Java.Interop.JniEnvironment.Types.IsSameObject(context.PeerReference, application.PeerReference) ||
            application.ApplicationInfo?.Uid != global::Android.OS.Process.MyUid())
        {
            throw new InvalidOperationException(
                "Tapal's Android secure storage requires this process's credential-protected application context.");
        }

        if (string.IsNullOrEmpty(context.PackageName) ||
            !string.Equals(global::Android.App.Application.ProcessName, context.PackageName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Tapal's Android secure storage is available only in the application's primary process.");
        }

        preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private) ??
            throw new InvalidOperationException("Android could not open Tapal's private secret container.");
        PlatformSecretReadProviderBridge.Register(this, ReservePhysicalRead, ReservePhysicalRead);
        PlatformSecretCreationProviderBridge.Register(this, ReservePhysicalCreation);
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        ValidateName(name);
        RejectRegistryMutation(name);
        ArgumentNullException.ThrowIfNull(secret);
        ThrowIfDisposed();
        await Gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfWriteFailed();
            SaveCore(name, secret);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        ValidateName(name);
        RejectRegistryMutation(name);
        ArgumentNullException.ThrowIfNull(candidate);
        ThrowIfDisposed();
        await Gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfWriteFailed();
            var existing = ReadCore(name);
            if (existing is not null)
            {
                return existing;
            }

            SaveCore(name, candidate);
            return candidate;
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ThrowIfDisposed();
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
        {
            await using var transaction = await AcquireRegistryAsync(cancellationToken).ConfigureAwait(false);
            return await transaction.ReadAsync(cancellationToken).ConfigureAwait(false);
        }

        await Gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfWriteFailed();
            return ReadCore(name);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        RejectRegistryMutation(name);
        ThrowIfDisposed();
        await Gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfWriteFailed();
            using var editor = preferences.Edit() ??
                throw new InvalidOperationException("Android secure storage could not begin a private update.");
            try
            {
                editor.Remove(StorageKey(name));
                if (!editor.Commit())
                {
                    throw new InvalidOperationException("Android secure storage did not delete the requested secret.");
                }
            }
            catch (Exception exception)
            {
                writeFailureRequiresRestart = true;
                throw WriteFailure(exception);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref disposed, 1);
        // Gate is process-owned. Android also owns and caches the SharedPreferences
        // JNI peer; disposing either from one wrapper would invalidate other stores.
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    private static void ThrowIfWriteFailed()
    {
        if (writeFailureRequiresRestart)
        {
            throw WriteFailure();
        }
    }

    private static InvalidOperationException WriteFailure(Exception? innerException = null) =>
        new("Android secure storage could not confirm a persisted update. Restart Tapal before retrying secure storage.",
            innerException);

    // Caller holds Gate. These helpers never acquire it recursively.
    private void SaveCore(string name, string secret, bool enforceRegistryBudget = false)
    {
        // Do this before the UTF-8 byte array, Keystore work or Commit. Ordinary
        // secrets retain their historical behavior; only the fixed helper name
        // arrives through the transaction with this budget enabled.
        if (enforceRegistryBudget) RequireRegistryTextBounds(secret);
        try
        {
            var storageKey = StorageKey(name);
            var associatedData = Encoding.UTF8.GetBytes(storageKey);
            var plaintext = Encoding.UTF8.GetBytes(secret);
            try
            {
                var (initializationVector, ciphertext) = Encrypt(plaintext, associatedData);
                try
                {
                    // JNI has supplied these arrays. Reject unexpected sizes
                    // before Tapal creates Base64 strings or submits a write.
                    if (enforceRegistryBudget)
                        RequireRegistryCipherBounds(initializationVector, ciphertext);
                    var payload = string.Join(
                        ':',
                        PayloadVersion,
                        Convert.ToBase64String(initializationVector),
                        Convert.ToBase64String(ciphertext));
                    using var editor = preferences.Edit() ??
                        throw new InvalidOperationException("Android secure storage could not begin a private update.");
                    try
                    {
                        editor.PutString(storageKey, payload);
                        if (!editor.Commit())
                        {
                            throw new InvalidOperationException("Android secure storage did not commit the requested secret.");
                        }
                    }
                    catch (Exception exception)
                    {
                        // Commit can update the process cache even when persistence fails.
                        // Never return that uncertain cached value as a durable key later.
                        writeFailureRequiresRestart = true;
                        throw WriteFailure(exception);
                    }
                }
                finally
                {
                    if (enforceRegistryBudget) CryptographicOperations.ZeroMemory(ciphertext);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                CryptographicOperations.ZeroMemory(associatedData);
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "Android Keystore could not save the requested Tapal secret.",
                exception);
        }
    }

    private string? ReadCore(string name, bool enforceRegistryBudget = false)
    {
        try
        {
            var storageKey = StorageKey(name);
            var payload = preferences.GetString(storageKey, null);
            if (payload is null)
            {
                return null;
            }

            if (enforceRegistryBudget) RequireRegistryEnvelopeBounds(payload);
            var parts = payload.Split(':');
            if (parts.Length != 3 || !string.Equals(parts[0], PayloadVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Android secure storage found an unsupported secret record.");
            }

            byte[] initializationVector;
            byte[] ciphertext;
            try
            {
                initializationVector = Convert.FromBase64String(parts[1]);
                ciphertext = Convert.FromBase64String(parts[2]);
            }
            catch (FormatException exception)
            {
                throw new InvalidOperationException("Android secure storage found a damaged secret record.", exception);
            }

            try
            {
                // Bound the decoded ciphertext before AES/JNI can create a
                // plaintext array. The encrypted preference string was already
                // supplied by Android before our envelope preflight.
                if (enforceRegistryBudget)
                    RequireRegistryCipherBounds(initializationVector, ciphertext);
                var associatedData = Encoding.UTF8.GetBytes(storageKey);
                try
                {
                    var plaintext = Decrypt(initializationVector, ciphertext, associatedData);
                    try
                    {
                        if (!enforceRegistryBudget) return Encoding.UTF8.GetString(plaintext);
                        if (plaintext.Length > MaximumRegistryUtf8Bytes) throw RegistryBudgetFailure();
                        string decoded;
                        try { decoded = StrictRegistryUtf8.GetString(plaintext); }
                        catch (DecoderFallbackException) { throw RegistryBudgetFailure(); }
                        RequireRegistryTextBounds(decoded);
                        return decoded;
                    }
                    finally { CryptographicOperations.ZeroMemory(plaintext); }
                }
                finally { CryptographicOperations.ZeroMemory(associatedData); }
            }
            finally
            {
                if (enforceRegistryBudget)
                {
                    CryptographicOperations.ZeroMemory(initializationVector);
                    CryptographicOperations.ZeroMemory(ciphertext);
                }
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "Android Keystore could not read the requested Tapal secret.",
                exception);
        }
    }

    private (byte[] InitializationVector, byte[] Ciphertext) Encrypt(
        byte[] plaintext,
        byte[] associatedData)
    {
        // Missing master keys must not replace the key for any existing record,
        // including damaged records whose contents cannot currently be decoded.
        var records = preferences.All ??
            throw new InvalidOperationException("Android secure storage could not inspect its existing records.");
        using var key = GetKey(allowCreation: records.Count == 0);
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding") ??
            throw new InvalidOperationException("Android Keystore AES-GCM is unavailable.");
        cipher.Init(Javax.Crypto.CipherMode.EncryptMode, key);
        var initializationVector = cipher.GetIV() ??
            throw new InvalidOperationException("Android Keystore did not create an initialization vector.");
        cipher.UpdateAAD(associatedData);
        var ciphertext = cipher.DoFinal(plaintext) ??
            throw new InvalidOperationException("Android Keystore did not encrypt the requested secret.");
        return (initializationVector, ciphertext);
    }

    private static byte[] Decrypt(
        byte[] initializationVector,
        byte[] ciphertext,
        byte[] associatedData)
    {
        if (initializationVector.Length is < 12 or > 16 || ciphertext.Length < 16)
        {
            throw new InvalidOperationException("Android secure storage found a damaged secret record.");
        }

        using var key = GetKey(allowCreation: false);
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding") ??
            throw new InvalidOperationException("Android Keystore AES-GCM is unavailable.");
        using var parameters = new GCMParameterSpec(128, initializationVector);
        cipher.Init(Javax.Crypto.CipherMode.DecryptMode, key, parameters);
        cipher.UpdateAAD(associatedData);
        return cipher.DoFinal(ciphertext) ??
            throw new InvalidOperationException("Android Keystore did not decrypt the requested secret.");
    }

    private static Java.Security.IKey GetKey(bool allowCreation)
    {
        using var keyStore = Java.Security.KeyStore.GetInstance("AndroidKeyStore") ??
            throw new InvalidOperationException("Android Keystore is unavailable.");
        keyStore.Load(null, null);
        var existing = keyStore.GetKey(KeyAlias, null);
        if (existing is not null)
        {
            return existing;
        }

        if (!allowCreation)
        {
            throw new InvalidOperationException(
                "Android secure storage's master key is unavailable. Existing secret records were preserved.");
        }

        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore") ??
            throw new InvalidOperationException("Android Keystore AES key generation is unavailable.");
        using var builder = new KeyGenParameterSpec.Builder(
            KeyAlias,
            KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        builder.SetBlockModes(KeyProperties.BlockModeGcm);
        builder.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone);
        using var specification = builder.Build();
        generator.Init(specification);
        return generator.GenerateKey() ??
            throw new InvalidOperationException("Android Keystore did not create Tapal's master key.");
    }

    private static string StorageKey(string name) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 512 || name.Any(char.IsControl))
        {
            throw new ArgumentException("A valid secure-storage name is required.", nameof(name));
        }
    }
}
