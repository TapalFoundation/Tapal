using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Tapal.Platform;

namespace Tapal.Platform.Android;

public sealed class AndroidKeyStoreSecretStore : ISecretStore, IDisposable
{
    private const string KeyAlias = "com.tapal.app.master-key.v1";
    private const string PreferencesName = "com.tapal.app.encrypted-secrets.v1";
    private const string PayloadVersion = "2";
    private readonly ISharedPreferences preferences;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;

    public AndroidKeyStoreSecretStore(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private) ??
            throw new InvalidOperationException("Android could not open Tapal's private secret container.");
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(secret);
        ObjectDisposedException.ThrowIf(disposed, this);

        await gate.WaitAsync(cancellationToken);
        try
        {
            var storageKey = StorageKey(name);
            var associatedData = Encoding.UTF8.GetBytes(storageKey);
            var plaintext = Encoding.UTF8.GetBytes(secret);
            try
            {
                var (initializationVector, ciphertext) = Encrypt(plaintext, associatedData);
                var payload = string.Join(
                    ':',
                    PayloadVersion,
                    Convert.ToBase64String(initializationVector),
                    Convert.ToBase64String(ciphertext));
                using var editor = preferences.Edit() ??
                    throw new InvalidOperationException("Android secure storage could not begin a private update.");
                editor.PutString(storageKey, payload);
                if (!editor.Commit())
                {
                    throw new InvalidOperationException("Android secure storage did not commit the requested secret.");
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
        finally
        {
            gate.Release();
        }
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ObjectDisposedException.ThrowIf(disposed, this);

        await gate.WaitAsync(cancellationToken);
        try
        {
            var storageKey = StorageKey(name);
            var payload = preferences.GetString(storageKey, null);
            if (payload is null)
            {
                return null;
            }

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

            var associatedData = Encoding.UTF8.GetBytes(storageKey);
            try
            {
                var plaintext = Decrypt(initializationVector, ciphertext, associatedData);
                try
                {
                    return Encoding.UTF8.GetString(plaintext);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                }
            }
            finally
            {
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
                "Android Keystore could not read the requested Tapal secret.",
                exception);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ObjectDisposedException.ThrowIf(disposed, this);

        await gate.WaitAsync(cancellationToken);
        try
        {
            using var editor = preferences.Edit() ??
                throw new InvalidOperationException("Android secure storage could not begin a private update.");
            editor.Remove(StorageKey(name));
            if (!editor.Commit())
            {
                throw new InvalidOperationException("Android secure storage did not delete the requested secret.");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        gate.Dispose();
        preferences.Dispose();
    }

    private static (byte[] InitializationVector, byte[] Ciphertext) Encrypt(
        byte[] plaintext,
        byte[] associatedData)
    {
        using var key = GetOrCreateKey();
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

        using var key = GetOrCreateKey();
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding") ??
            throw new InvalidOperationException("Android Keystore AES-GCM is unavailable.");
        using var parameters = new GCMParameterSpec(128, initializationVector);
        cipher.Init(Javax.Crypto.CipherMode.DecryptMode, key, parameters);
        cipher.UpdateAAD(associatedData);
        return cipher.DoFinal(ciphertext) ??
            throw new InvalidOperationException("Android Keystore did not decrypt the requested secret.");
    }

    private static Java.Security.IKey GetOrCreateKey()
    {
        using var keyStore = Java.Security.KeyStore.GetInstance("AndroidKeyStore") ??
            throw new InvalidOperationException("Android Keystore is unavailable.");
        keyStore.Load(null, null);
        var existing = keyStore.GetKey(KeyAlias, null);
        if (existing is not null)
        {
            return existing;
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
