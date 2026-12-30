using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

public sealed partial class WindowsCredentialManagerSecretStore
{
    // Internal integration entry point only. Do not expose the capability until
    // provisioning/recovery, coordinated UI and native acceptance are complete.
    [SupportedOSPlatform("windows")]
    internal static Task<ISecretRegistryTransaction> OpenEstablishedRegistryAsync(CancellationToken cancellationToken) =>
        WindowsRegistryOwnershipDomain.OpenExistingAsync(cancellationToken);

    [SupportedOSPlatform("windows")]
    internal static Task<NativeSecretRegistryRecoveryObservation> ObserveEstablishedRegistryRecoveryAsync(CancellationToken cancellationToken) =>
        WindowsRegistryOwnershipDomain.RecoverExistingAsync(null, cancellationToken);

    // The future UI must obtain a separate explicit reset confirmation for this
    // exact observation and coordinate helper transports before invoking this.
    [SupportedOSPlatform("windows")]
    internal static Task<NativeSecretRegistryRecoveryObservation> ResetEstablishedRegistryAsync(
        NativeSecretRegistryRecoveryObservation expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return WindowsRegistryOwnershipDomain.RecoverExistingAsync(expected, cancellationToken);
    }

    /// <summary>
    /// Opens an already provisioned Windows ownership domain. Deliberately unselected:
    /// provisioning/recovery acceptance and coordinated helper activation/rollout
    /// must be supplied before production can use this factory.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private sealed partial class WindowsRegistryOwnershipDomain : IAsyncDisposable
    {
        private const string PrivateDirectory = "com.tapal.secret-transactions-v1";
        private const string LockName = "windows-credential-manager.lock";
        private const string StateName = "windows-tapal-registry-state-v1";
        private const uint MetadataAccess = 0x00120080; // SYNCHRONIZE | READ_CONTROL | READ_ATTRIBUTES.
        private readonly object lifetime = new();
        private readonly List<Node> nodes = [];
        private SafeAccessTokenHandle? processToken;
        private string userSid = "";
        private string localAppData = "";
        private bool disposed;

        private WindowsRegistryOwnershipDomain() { }

        internal static async Task<NativeSecretRegistryRecoveryObservation> RecoverExistingAsync(
            NativeSecretRegistryRecoveryObservation? expected, CancellationToken cancellationToken)
        {
            var domain = new WindowsRegistryOwnershipDomain();
            FileStream? stream = null;
            var transferred = false;
            try
            {
                if (!OperatingSystem.IsWindows()) throw Unavailable();
                cancellationToken.ThrowIfCancellationRequested();
                await domain.AcquireAsync(cancellationToken, forRecovery: expected is not null).ConfigureAwait(false);
                // A failed setup can leave an empty state file. Presence alone is
                // not proof that its namespace was durably established. Reset must
                // re-establish the same barrier before admitting any Clean record.
                if (expected is not null) domain.FlushNamespaceCandidate();
                stream = new FileStream(domain.nodes[^1].Handle, FileAccess.ReadWrite, 1, isAsync: false);
                var authority = domain.CaptureAuthorityFingerprint();
                // Arguments are known valid. The recovery helper owns cleanup
                // from this point, including failure after reset admission.
                transferred = true;
                return expected is null
                    ? await NativeSecretRegistryRecovery.ObserveAsync(stream, domain, domain.ValidateAsync,
                        authority, cancellationToken).ConfigureAwait(false)
                    : await NativeSecretRegistryRecovery.ResetAsync(stream, domain, domain.ValidateAsync,
                        authority, expected, cancellationToken).ConfigureAwait(false);
            }
            catch (NativeSecretRegistryRecoveryConflictException) { throw; }
            catch (NativeSecretRegistryResetIndeterminateException) { throw; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { throw Unavailable(); }
            finally
            {
                if (!transferred) await ReleaseFailedOpenAsync(stream, domain).ConfigureAwait(false);
            }
        }

        private byte[] CaptureAuthorityFingerprint()
        {
            lock (lifetime)
            {
                if (disposed) throw Unavailable();
                ValidateCore();
                using var bytes = new MemoryStream();
                using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write("Tapal.Windows.RegistryAuthority.v1");
                    writer.Write(userSid);
                    writer.Write(localAppData);
                    writer.Write(nodes.Count);
                    foreach (var node in nodes)
                    {
                        writer.Write(node.Snapshot.Identity.VolumeSerial);
                        writer.Write(node.Snapshot.Identity.FileId.ToByteArray());
                        writer.Write(node.Snapshot.FinalPath);
                        writer.Write(node.Snapshot.SecurityHash);
                    }
                }
                // Neither raw ownership metadata nor its digest is surfaced to UI.
                return SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)));
            }
        }

        // No externally supplied callbacks: native target, token admission, capacity
        // preflight and synchronous completion are bound by this implementation.
        internal static async Task<ISecretRegistryTransaction> OpenExistingAsync(
            CancellationToken cancellationToken)
        {
            var domain = new WindowsRegistryOwnershipDomain();
            FileStream? stream = null;
            try
            {
                if (!OperatingSystem.IsWindows()) throw Unavailable();
                cancellationToken.ThrowIfCancellationRequested();
                await domain.AcquireAsync(cancellationToken).ConfigureAwait(false);
                // The synchronous native handle requires a synchronous FileStream.
                // Async calls still remain awaited by the publication engine.
                stream = new FileStream(domain.nodes[^1].Handle, FileAccess.ReadWrite, 1, isAsync: false);
                return await NativeSecretRegistryTransaction.OpenAsync(stream, domain,
                    domain.ValidateAsync, domain.ReadNativeAsync, ValidatePublication, domain.PublishNativeAsync,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseFailedOpenAsync(stream, domain).ConfigureAwait(false);
                throw;
            }
            catch
            {
                await ReleaseFailedOpenAsync(stream, domain).ConfigureAwait(false);
                throw Unavailable();
            }
        }

        private Task<string?> ReadNativeAsync(Guid targetGeneration, CancellationToken cancellationToken)
        {
            lock (lifetime)
            {
                ValidateForNativeCall(cancellationToken);
                // Direct private native primitive, with no injected store delegate,
                // await, thread switch or post-call cancellation reinterpretation.
                var result = LookupSecret(WindowsCredentialTargetPolicy.RegistryTarget(targetGeneration),
                    (uint)MaximumCredentialBlobBytes);
                return Task.FromResult(result.Decode(
                    ErrorNotFound, Encoding.Unicode, "Windows Credential Manager", "Win32 error"));
            }
        }

        private Task PublishNativeAsync(Guid targetGeneration, string value, CancellationToken cancellationToken)
        {
            lock (lifetime)
            {
                ValidateForNativeCall(cancellationToken);
                WriteSecret(WindowsCredentialTargetPolicy.RegistryTarget(targetGeneration), value);
                // Success follows the actual CredWrite acknowledgement and cleanup.
                // The engine passes None after persisting Pending; never detach work.
                return Task.CompletedTask;
            }
        }

        private void ValidateForNativeCall(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (disposed) throw Unavailable();
            try { ValidateCore(); }
            catch { throw Unavailable(); }
            cancellationToken.ThrowIfCancellationRequested();
        }

        private static async Task ReleaseFailedOpenAsync(FileStream? stream, WindowsRegistryOwnershipDomain domain)
        {
            try
            {
                try { if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false); }
                finally { await domain.DisposeAsync().ConfigureAwait(false); }
            }
            catch { throw Unavailable(); }
        }

        private void AcquireAncestry(CancellationToken cancellationToken, bool writableLocalAppData)
        {
            RequireNoThreadToken();
            processToken = OpenSupportedProcessToken();
            userSid = ReadUserSid(processToken);
            localAppData = ResolveLocalAppData(processToken);
            var components = PathComponents(localAppData);
            var root = OpenDriveRoot(localAppData[..3]);
            AddNode(root, directory: true, privateNode: false);
            RequireVolumeRoot(nodes[0].Snapshot.FinalPath);
            if (GetDriveTypeW(nodes[0].Snapshot.FinalPath) != 3) throw Unavailable();

            for (var index = 0; index < components.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddNode(OpenChild(nodes[^1].Handle, components[index], directory: true, exclusive: false,
                        writable: writableLocalAppData && index == components.Length - 1),
                    directory: true, privateNode: false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            ValidateCore();
        }

        private async Task AcquireAsync(CancellationToken cancellationToken, bool forRecovery = false)
        {
            AcquireAncestry(cancellationToken, writableLocalAppData: forRecovery);
            AddNode(OpenChild(nodes[^1].Handle, PrivateDirectory, directory: true, exclusive: false,
                    writable: forRecovery),
                directory: true, privateNode: true);
            var parent = nodes[^1].Handle;
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateCore();
                SafeFileHandle gate;
                try { gate = OpenChild(parent, LockName, directory: false, exclusive: true, writable: forRecovery); }
                catch (ContendedException)
                {
                    if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(30)) throw Unavailable();
                    await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                AddNode(gate, directory: false, privateNode: true);
                break;
            }
            // No create disposition, no SetLength, and no repair of absent/torn state.
            AddNode(OpenChild(parent, StateName, directory: false, exclusive: true, writable: true),
                directory: false, privateNode: true);
            cancellationToken.ThrowIfCancellationRequested();
            ValidateCore();
        }

        private void AddNode(SafeFileHandle handle, bool directory, bool privateNode)
        {
            try
            {
                var snapshot = Inspect(handle, directory, privateNode);
                if (nodes.Count != 0 && snapshot.Identity.VolumeSerial != nodes[0].Snapshot.Identity.VolumeSerial)
                    throw Unavailable();
                nodes.Add(new Node(handle, directory, privateNode, snapshot));
            }
            catch { handle.Dispose(); throw; }
        }

        private ValueTask ValidateAsync(CancellationToken cancellationToken)
        {
            lock (lifetime)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (disposed) throw Unavailable();
                ValidateCore();
                return ValueTask.CompletedTask;
            }
        }

        private void ValidateCore()
        {
            RequireNoThreadToken();
            using var currentToken = OpenSupportedProcessToken();
            if (!string.Equals(ReadUserSid(currentToken), userSid, StringComparison.Ordinal) ||
                !string.Equals(ResolveLocalAppData(currentToken), localAppData, StringComparison.Ordinal))
                throw Unavailable();
            // Detect changed drive mappings/root registration. Child opens are relative
            // to retained parents, never reconstructed through the mutable DOS mapping.
            using var currentRoot = OpenDriveRoot(localAppData[..3]);
            var rootSnapshot = Inspect(currentRoot, directory: true, privateNode: false);
            if (rootSnapshot != nodes[0].Snapshot) throw Unavailable();
            foreach (var node in nodes)
            {
                if (Inspect(node.Handle, node.Directory, node.Private) != node.Snapshot)
                    throw Unavailable();
            }
            RequireNoThreadToken();
        }

        public ValueTask DisposeAsync()
        {
            lock (lifetime)
            {
                if (disposed) return ValueTask.CompletedTask;
                disposed = true;
                // The engine drains I/O and closes its FileStream first. Disposing its
                // shared SafeFileHandle again is idempotent; no detached I/O is allowed.
                for (var i = nodes.Count - 1; i >= 0; i--) nodes[i].Handle.Dispose();
                processToken?.Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private Snapshot Inspect(SafeFileHandle handle, bool directory, bool privateNode)
        {
            WindowsStorageHandleMetadata metadata;
            try
            {
                metadata = WindowsStorageHandleMetadata.ReadLocalNtfsObject(handle,
                    directory ? LocalStorageEntryKind.Directory : LocalStorageEntryKind.RegularFile,
                    requireWritableFile: true);
            }
            catch (IOException) { throw Unavailable(); }
            IntPtr descriptor = IntPtr.Zero;
            string securityHash;
            try
            {
                if (GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out descriptor) != 0 ||
                    descriptor == IntPtr.Zero) throw Unavailable();
                var length = GetSecurityDescriptorLength(descriptor);
                if (length == 0 || length > 1048576) throw Unavailable();
                var bytes = new byte[length];
                Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                WindowsRegistrySecurityPolicy.Validate(new RawSecurityDescriptor(bytes, 0), userSid, privateNode);
                securityHash = Convert.ToHexString(SHA256.HashData(bytes));
            }
            finally { if (descriptor != IntPtr.Zero) LocalFree(descriptor); }
            // Recheck type/reparse/offline/link policy on every observation, but don't
            // freeze archive bits or directory link counts changed by ordinary use.
            return new Snapshot(metadata.Identity, metadata.FinalPath, securityHash);
        }

        private static SafeFileHandle OpenDriveRoot(string path)
        {
            RequireNoThreadToken();
            var handle = CreateFileW(path, MetadataAccess | 0x20u, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            throw Unavailable();
        }

        private static SafeFileHandle OpenChild(SafeFileHandle parent, string name,
            bool directory, bool exclusive, bool writable = false) =>
            OpenRelativeChild(parent, name, directory, exclusive, writable, creationDescriptor: null)
            ?? throw Unavailable();

        // A null result means ONLY FILE_CREATE encountered a name collision.
        // The caller may inspect that winner; this method never opens it implicitly.
        private static SafeFileHandle? OpenRelativeChild(SafeFileHandle parent, string name,
            bool directory, bool exclusive, bool writable, byte[]? creationDescriptor)
        {
            RequireNoThreadToken();
            WindowsStorageRelativeOpen.Result result;
            try
            {
                result = WindowsStorageRelativeOpen.Open(parent, name, directory, exclusive,
                    writable, creationDescriptor);
            }
            catch (IOException) { throw Unavailable(); }
            if (result.Outcome is WindowsStorageRelativeOpen.Outcome.Opened or WindowsStorageRelativeOpen.Outcome.Created)
                return result.Handle ?? throw Unavailable();
            // Shared native primitive exposes a missing leaf for read-only identity
            // resolution. The registry's existing-only open still rejects absence.
            if (result.Outcome == WindowsStorageRelativeOpen.Outcome.NameCollision && creationDescriptor is not null)
                return null;
            if (result.Outcome == WindowsStorageRelativeOpen.Outcome.Contended) throw new ContendedException();
            throw Unavailable();
        }

        private static string[] PathComponents(string path)
        {
            if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
                throw Unavailable();
            var parts = path[3..].Split('\\');
            foreach (var part in parts)
            {
                if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.IndexOfAny([':', '/', '*', '?', '"', '<', '>', '|']) >= 0 || part.Any(c => c < 32))
                    throw Unavailable();
            }
            return parts;
        }

        private static void RequireVolumeRoot(string path)
        {
            const string prefix = @"\\?\Volume";
            if (path.Length != prefix.Length + 39 || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                path[^1] != '\\' || !Guid.TryParseExact(path.AsSpan(prefix.Length, 38), "B", out _))
                throw Unavailable();
        }

        private static SafeAccessTokenHandle OpenSupportedProcessToken()
        {
            RequireNoThreadToken();
            if (!OpenProcessToken(GetCurrentProcess(), 0x000e, out var token))
            {
                token.Dispose();
                throw Unavailable();
            }
            try
            {
                uint length = 0;
                if (TokenDword(token, 8) != 1 || TokenDword(token, 29) != 0 || IsTokenRestricted(token) ||
                    GetCurrentPackageFullName(ref length, IntPtr.Zero) != 15700) throw Unavailable();
                return token;
            }
            catch { token.Dispose(); throw; }
        }

        private static void RequireNoThreadToken()
        {
            var exists = OpenThreadToken(GetCurrentThread(), 8, true, out var token);
            var error = Marshal.GetLastWin32Error();
            token.Dispose();
            if (exists || error != 1008) throw Unavailable();
        }

        private static uint TokenDword(SafeAccessTokenHandle token, int kind)
        {
            if (!GetTokenDword(token, kind, out var value, 4, out var length) || length != 4)
                throw Unavailable();
            return value;
        }

        private static string ReadUserSid(SafeAccessTokenHandle token)
        {
            var unexpected = GetTokenInformation(token, 1, IntPtr.Zero, 0, out var length);
            var error = Marshal.GetLastWin32Error();
            if (unexpected || error != 122 || length < IntPtr.Size + 4 || length > 1048576) throw Unavailable();
            var memory = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetTokenInformation(token, 1, memory, length, out var returned) || returned > length ||
                    returned < IntPtr.Size + 4) throw Unavailable();
                return new SecurityIdentifier(Marshal.ReadIntPtr(memory)).Value;
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        private static string ResolveLocalAppData(SafeAccessTokenHandle token)
        {
            var actual = KnownFolder(token, 0x4000); // DONT_VERIFY: no redirected network access.
            var defaultPath = KnownFolder(token, 0x4600); // Also DEFAULT_PATH | NOT_PARENT_RELATIVE.
            // Exact agreement avoids assuming managed Unicode case folding matches
            // every NTFS directory's native name-comparison policy.
            if (!string.Equals(actual, defaultPath, StringComparison.Ordinal)) throw Unavailable();
            return actual;
        }

        private static string KnownFolder(SafeAccessTokenHandle token, uint flags)
        {
            var folder = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
            var path = IntPtr.Zero;
            try
            {
                if (SHGetKnownFolderPath(ref folder, flags, token, out path) != 0 || path == IntPtr.Zero)
                    throw Unavailable();
                return Marshal.PtrToStringUni(path) ?? throw Unavailable();
            }
            finally { Marshal.FreeCoTaskMem(path); }
        }

        private static InvalidOperationException Unavailable() => new(
            "Helper registrations require an established, supported Windows ownership domain.");
        private sealed class ContendedException : Exception { }
        private sealed record Node(SafeFileHandle Handle, bool Directory, bool Private, Snapshot Snapshot);
        private sealed record Snapshot(WindowsStorageObjectIdentity Identity, string FinalPath, string SecurityHash);
        [StructLayout(LayoutKind.Sequential)] private struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool self, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr data, uint size, out uint returned);
        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenDword(SafeAccessTokenHandle token, int kind, out uint data, uint size, out uint returned);
        [DllImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsTokenRestricted(SafeAccessTokenHandle token);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, SafeAccessTokenHandle token, out IntPtr path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetCurrentPackageFullName(ref uint size, IntPtr name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetDriveTypeW(string root);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("advapi32.dll")] private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
        [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
    }
}
