using Android.Content;
using Android.Security.Keystore;
using Javax.Crypto;
using Javax.Crypto.Spec;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Platform.Android;

/// <summary>
/// Dedicated primary-process Keystore + required NoBackupFilesDir backing.
/// No SharedPreferences/cache/key fallback and no native monotonic counter.
/// Existing ciphertext with a missing/changed wrapping key is held unchanged.
/// </summary>
public sealed class AndroidRuleContinuityNativeBacking : IRuleContinuityNativeBacking
{
    private static readonly SemaphoreSlim PrimaryGate = new(1, 1);
    private readonly Context application;
    private readonly IRuleFreshProfileCreationIssuer? trustedFreshIssuer;
    public AndroidRuleContinuityNativeBacking(Context application, IRuleFreshProfileCreationIssuer? trustedFreshIssuer)
    { RequirePrimary(application); this.application = application; this.trustedFreshIssuer = trustedFreshIssuer; }
    private static void RequirePrimary(Context context)
    {
        var actual = global::Android.App.Application.Context;
        if (actual is null || context.IsDeviceProtectedStorage || actual.IsDeviceProtectedStorage ||
            !Java.Interop.JniEnvironment.Types.IsSameObject(context.PeerReference, actual.PeerReference) ||
            context.PackageName != "com.tapal.app" || actual.ApplicationInfo?.Uid != global::Android.OS.Process.MyUid() ||
            global::Android.App.Application.ProcessName != context.PackageName || string.IsNullOrWhiteSpace(context.NoBackupFilesDir?.AbsolutePath))
            throw new PlatformNotSupportedException("Rules Android continuity requires the primary credential-protected application and no-backup directory.");
    }
    public async Task<RuleContinuityNativeLease> AcquireAsync(
        RuleContinuityProfileBinding expectedBinding, CancellationToken cancellationToken)
    {
        RuleContinuityNativeLeaseOwner.RequireBinding(expectedBinding); RequirePrimary(application);
        await PrimaryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested(); RequirePrimary(application);
            return new Lease(application, expectedBinding, trustedFreshIssuer);
        }
        catch { PrimaryGate.Release(); throw; }
    }
    private sealed class Lease : RuleContinuityNativeLeaseOwner
    {
        private readonly Context application;
        private readonly string root;
        private readonly string alias;
        private int released;
        internal Lease(Context context, RuleContinuityProfileBinding binding, IRuleFreshProfileCreationIssuer? issuer) : base(binding, issuer)
        {
            application = context;
            root = Path.Combine(context.NoBackupFilesDir!.AbsolutePath!, "Tapal", "rules-continuity-v1", binding.InstallationId, binding.ProfileFingerprint);
            alias = NativeService + "/" + binding.InstallationId + "/" + binding.ProfileFingerprint + "/wrapping-key";
            // Acquisition never creates the key or item directory. Absence is
            // not enrollment; only the trusted fresh-add route may create them.
        }
        protected override bool ExclusionIsHeld => Volatile.Read(ref released) == 0;
        protected override void ValidateExclusion()
        {
            RequirePrimary(application);
            if (!ExclusionIsHeld) throw new InvalidOperationException("Rules Android ownership was released.");
            RejectAlias(root, directory: true, allowMissing: true);
        }
        private string ItemPath(RuleContinuityNativeItem item) => Path.Combine(root,
            item == RuleContinuityNativeItem.Anchor ? "anchor.bin" : "marker-key.bin");
        private static void RejectAlias(string path, bool directory, bool allowMissing = false)
        {
            try
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0 || ((attrs & FileAttributes.Directory) != 0) != directory)
                    throw new IOException("Rules no-backup path has an unsupported alias/type.");
            }
            catch (FileNotFoundException) when (allowMissing) { }
            catch (DirectoryNotFoundException) when (allowMissing) { }
        }
        protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts)
        {
            var path = ItemPath(item); RejectAlias(path, directory: false, allowMissing: true);
            FileStream? stream = null; byte[]? envelope = null; byte[]? plaintext = null;
            try
            {
                try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                var length = stream.Length;
                if (length is < 30 || length > 1 + 12 + 16 + MaximumItemBytes(item))
                    throw new InvalidDataException("Rules encrypted native item exceeds its finite envelope.");
                envelope = new byte[checked((int)length)]; stream.ReadExactly(envelope);
                if (stream.ReadByte() != -1 || stream.Length != length || envelope[0] != 1)
                    throw new InvalidDataException("Rules encrypted native item changed or has an unknown version.");
                plaintext = Crypt(item, envelope.AsSpan(13).ToArray(), envelope.AsSpan(1,12).ToArray(), encrypt: false, allowFreshWrappingKey: false, facts);
                RequireValue(item, plaintext);
                var result = plaintext; plaintext = null; return result;
            }
            catch (Exception error) { facts.Record(error); throw; }
            finally
            {
                if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
                if (envelope is not null) CryptographicOperations.ZeroMemory(envelope);
                if (stream is not null) facts.Cleanup(stream.Dispose);
            }
        }
        protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts) =>
            WriteCore(item, candidate, replace: false, facts);
        protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts) =>
            _ = WriteCore(item, candidate, replace: true, facts);
        private bool WriteCore(RuleContinuityNativeItem item, byte[] candidate, bool replace, RuleContinuityNativeCallFacts facts)
        {
            var path = ItemPath(item); FileStream? stream = null; byte[]? encrypted = null;
            string? temporary = null;
            try
            {
                if (!replace)
                {
                    // Only the coordinator's positive trusted creator admission
                    // reaches this add route. No unknown/missing established key
                    // is repaired, even if its ciphertext cannot be decoded.
                    Directory.CreateDirectory(root); File.SetUnixFileMode(root,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                RejectAlias(root, directory: true); RejectAlias(path, directory: false, allowMissing: !replace);
                encrypted = Crypt(item, (byte[])candidate.Clone(), null, encrypt: true, allowFreshWrappingKey: !replace, facts);
                temporary = Path.Combine(root, ".pending-" + Guid.NewGuid().ToString("N"));
                stream = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew,
                    Access = FileAccess.Write, Share = FileShare.None, BufferSize = 1,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
                stream.Write(encrypted); stream.Flush(flushToDisk: true);
                facts.Cleanup(stream.Dispose); stream = null;
                if (facts.FirstFailure is not null) throw facts.FirstFailure;
                // One primary-process lease covers every cooperating wrapper.
                // This rename is not a native DB/Keychain transaction or CAS.
                try { File.Move(temporary, path, overwrite: replace); }
                catch (IOException) when (!replace && File.Exists(path))
                { facts.WriteState = RuleContinuityNativeWriteState.Refused; return false; }
                facts.WriteState = RuleContinuityNativeWriteState.Accepted;
                FlushDirectory(facts); // Known rename acceptance survives a failed directory flush.
                return true;
            }
            catch (Exception error) { facts.Record(error); throw; }
            finally
            {
                if (stream is not null) facts.Cleanup(stream.Dispose);
                if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
                if (temporary is not null) facts.Cleanup(() => File.Delete(temporary));
            }
        }
        private void FlushDirectory(RuleContinuityNativeCallFacts facts)
        {
            Java.IO.FileDescriptor? actual = null;
            try
            {
                actual = global::Android.Systems.Os.Open(root, global::Android.Systems.OsConstants.ORdonly |
                    global::Android.Systems.OsConstants.ONofollow | global::Android.Systems.OsConstants.OCloexec, 0);
                global::Android.Systems.Os.Fsync(actual);
            }
            catch (Exception error) { facts.Record(error); throw; }
            finally
            {
                if (actual is not null)
                { facts.Cleanup(() => global::Android.Systems.Os.Close(actual)); facts.Cleanup(actual.Dispose); }
            }
        }
        private byte[] Crypt(RuleContinuityNativeItem item, byte[] input, byte[]? iv,
            bool encrypt, bool allowFreshWrappingKey, RuleContinuityNativeCallFacts facts)
        {
            Java.Security.KeyStore? store = null; Java.Security.IKey? key = null;
            Cipher? cipher = null; GCMParameterSpec? parameters = null;
            byte[]? aad = null; byte[]? output = null;
            try
            {
                store = Java.Security.KeyStore.GetInstance("AndroidKeyStore") ?? throw new InvalidOperationException("Rules Android Keystore is unavailable.");
                store.Load(null, null); key = store.GetKey(alias, null);
                if (key is null)
                {
                    if (!allowFreshWrappingKey || Directory.EnumerateFileSystemEntries(root).Any())
                        throw new InvalidOperationException("Rules established wrapping key is missing; native items were preserved.");
                    KeyGenerator? generator = null; KeyGenParameterSpec.Builder? builder = null; KeyGenParameterSpec? spec = null;
                    try
                    {
                        generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore") ?? throw new InvalidOperationException("Rules Android key generation is unavailable.");
                        builder = new(alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
                        builder.SetKeySize(256); builder.SetBlockModes(KeyProperties.BlockModeGcm); builder.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone);
                        spec = builder.Build(); generator.Init(spec); key = generator.GenerateKey() ?? throw new InvalidOperationException("Rules Android key creation returned no key.");
                    }
                    catch (Exception error) { facts.Record(error); throw; }
                    finally
                    { if (spec is not null) facts.Cleanup(spec.Dispose); if (builder is not null) facts.Cleanup(builder.Dispose); if (generator is not null) facts.Cleanup(generator.Dispose); }
                }
                cipher = Cipher.GetInstance("AES/GCM/NoPadding") ?? throw new InvalidOperationException("Rules Android AES-GCM is unavailable.");
                if (encrypt) cipher.Init(global::Javax.Crypto.CipherMode.EncryptMode, key);
                else { parameters = new(128, iv!); cipher.Init(global::Javax.Crypto.CipherMode.DecryptMode, key, parameters); }
                aad = System.Text.Encoding.ASCII.GetBytes(NativeService + "/" + ItemName(item)); cipher.UpdateAAD(aad);
                output = cipher.DoFinal(input) ?? throw new InvalidOperationException("Rules Android cipher returned no output.");
                if (!encrypt) { var plain = output; output = null; return plain; }
                iv = cipher.GetIV() ?? throw new InvalidOperationException("Rules Android cipher returned no IV.");
                if (iv.Length != 12 || output.Length != input.Length + 16) throw new InvalidDataException("Rules Android cipher envelope is unsupported.");
                var envelope = new byte[1+12+output.Length]; envelope[0]=1; iv.CopyTo(envelope,1); output.CopyTo(envelope,13); return envelope;
            }
            catch (Exception error) { facts.Record(error); throw; }
            finally
            {
                CryptographicOperations.ZeroMemory(input);
                if (iv is not null) CryptographicOperations.ZeroMemory(iv);
                if (aad is not null) CryptographicOperations.ZeroMemory(aad);
                if (output is not null) CryptographicOperations.ZeroMemory(output);
                if (parameters is not null) facts.Cleanup(parameters.Dispose);
                if (cipher is not null) facts.Cleanup(cipher.Dispose);
                if (key is not null) facts.Cleanup(key.Dispose);
                if (store is not null) facts.Cleanup(store.Dispose);
            }
        }
        protected override ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
        {
            if (Interlocked.Exchange(ref released,1)==0) facts.Cleanup(() => PrimaryGate.Release());
            return ValueTask.CompletedTask;
        }
    }
}
