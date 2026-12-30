using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Unselected backend primitive, not a registered storage session. The caller
/// supplies and retains an admitted directory authority, including mount/ACL
/// inheritance policy and exclusion of competing writers. This class verifies
/// native object/name-edge, UID, mode and link count; bounded readback uses the
/// original descriptor. It does not issue root authority or prove power-loss
/// durability. No pathname adoption or deletion.
/// </summary>
internal sealed class UnixOwnedCaptureFile : IDisposable
{
    internal const int MaximumWriteBytes = 64 * 1024;
    internal const long MaximumPhysicalBytes = 512L * 1024 * 1024;
    private readonly object lifetime = new();
    private readonly string leaf;
    private readonly long maximumBytes;
    private readonly OwnedPair handles;
    private readonly NativeIdentity identity;
    private long writtenLength;
    private bool poisoned;
    private bool disposed;

    // Exact fixed-width native observation, valid only under the retained scope.
    // No public serialized identity or raw descriptor is returned to callers.
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIdentity
    {
        public ulong ParentDevice, ParentInode, Device, Inode, Owner;
    }

    internal sealed class CaptureException : IOException
    {
        internal CaptureException(string message, bool entryMayExist, bool collision = false, int nativeError = 0)
            : base(message, nativeError == 0 ? null : new Win32Exception(nativeError))
        {
            EntryMayExist = entryMayExist;
            Collision = collision;
        }

        internal bool EntryMayExist { get; }
        internal bool Collision { get; }
    }

    private UnixOwnedCaptureFile(OwnedPair handles, string leaf, NativeIdentity identity, long maximumBytes)
    {
        this.handles = handles;
        this.leaf = leaf;
        this.identity = identity;
        this.maximumBytes = maximumBytes;
    }

    /// <summary>
    /// Only generated ASCII leaf names are supported. Cancellation is admitted
    /// before native creation; a successful create is returned even if cancellation
    /// arrives during the synchronous call, so the created ownership is not lost.
    /// A post-create failure can leave an empty entry and must never be retried as
    /// an absent file. No old object is opened on collision.
    /// </summary>
    internal static UnixOwnedCaptureFile CreateNew(SafeFileHandle admittedDirectory,
        string leaf, long maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admittedDirectory);
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsIOS() &&
            !OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            throw new PlatformNotSupportedException("Owned capture is unavailable on this platform.");
        if (leaf is null || leaf.Length is < 1 or > 255 || leaf is "." or ".." ||
            leaf.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-')))
            throw new ArgumentException("A bounded generated ASCII capture leaf is required.", nameof(leaf));
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, MaximumPhysicalBytes);
        if (admittedDirectory.IsClosed || admittedDirectory.IsInvalid)
            throw new ArgumentException("A live admitted directory handle is required.", nameof(admittedDirectory));
        cancellationToken.ThrowIfCancellationRequested();

        var retained = false;
        var file = -1;
        var parent = -1;
        OwnedPair? pair = null;
        try
        {
            admittedDirectory.DangerousAddRef(ref retained);
            cancellationToken.ThrowIfCancellationRequested();
            var source = checked((int)admittedDirectory.DangerousGetHandle());
            NativeIdentity identity;
            int disposition, error;
            file = OperatingSystem.IsIOS()
                ? CreateIos(source, leaf, out parent, out identity, out disposition, out error)
                : CreateNative(source, leaf, out parent, out identity, out disposition, out error);
            if (file < 0)
                throw new CaptureException("The owned capture entry could not be created and admitted.",
                    disposition != 0, disposition == 3, error);
            if (parent < 0 || file == parent || disposition != 2 || error != 0)
                throw new CaptureException("The native owned capture result is inconsistent.", entryMayExist: true);
            pair = new OwnedPair(file, parent);
            file = -1; parent = -1; // Pair owns both descriptors, including descriptor zero.
            var result = new UnixOwnedCaptureFile(pair, leaf, identity, maximumBytes);
            pair = null;
            return result;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new PlatformNotSupportedException("The owned capture native component is unavailable or incompatible.", error);
        }
        finally
        {
            // Constructor/allocation failure still closes both descriptors. Never
            // unlink the recorded name. The primary failure retains precedence.
            try
            {
                pair?.Dispose();
                if (file >= 0 || parent >= 0)
                {
                    try { _ = Close(file, parent); }
                    catch { /* Preserve the creation failure; never retry a close. */ }
                }
            }
            finally
            {
                if (retained) admittedDirectory.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Synchronous bounded append: no asynchronous producer or I/O task escapes.
    /// Native calls have no promised time deadline. On any admitted native failure
    /// partial bytes may exist and this scope is poisoned against further work.
    /// Caller-owned input is captured once into a bounded buffer and then cleared.
    /// </summary>
    internal void Write(ReadOnlySpan<byte> bytes, CancellationToken cancellationToken)
    {
        if (bytes.Length > MaximumWriteBytes) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (lifetime)
        {
            RequireLive(cancellationToken);
            if (bytes.Length > maximumBytes - writtenLength)
                throw new InvalidDataException("The owned capture exceeds its physical byte budget.");
            var snapshot = bytes.ToArray();
            try
            {
                var error = OperatingSystem.IsIOS()
                    ? WriteIos(handles.File, handles.Parent, leaf, in identity, writtenLength, snapshot, snapshot.Length)
                    : WriteNative(handles.File, handles.Parent, leaf, in identity, writtenLength, snapshot, snapshot.Length);
                RequireSuccess(error);
                writtenLength += snapshot.Length;
            }
            catch { poisoned = true; throw; }
            finally { CryptographicOperations.ZeroMemory(snapshot); }
        }
    }

    /// <summary>
    /// Read exact bytes from the original owned descriptor for subsequent
    /// authentication. No path is reopened and pread does not disturb append
    /// position. This is byte evidence only, not a recovery ownership witness.
    /// A native or verification failure poisons the capture; no partial result
    /// is copied to the caller on failure.
    /// </summary>
    internal void ReadExact(long offset, Span<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length > MaximumWriteBytes) throw new ArgumentOutOfRangeException(nameof(destination));
        lock (lifetime)
        {
            RequireLive(cancellationToken);
            if (offset < 0 || offset > writtenLength || destination.Length > writtenLength - offset)
                throw new ArgumentOutOfRangeException(nameof(offset));
            var scratch = new byte[destination.Length];
            try
            {
                int error;
                try
                {
                    error = OperatingSystem.IsIOS()
                        ? ReadIos(handles.File, handles.Parent, leaf, in identity, writtenLength,
                            offset, scratch, scratch.Length)
                        : ReadNative(handles.File, handles.Parent, leaf, in identity, writtenLength,
                            offset, scratch, scratch.Length);
                    RequireSuccess(error);
                }
                catch { poisoned = true; throw; }
                cancellationToken.ThrowIfCancellationRequested();
                scratch.AsSpan().CopyTo(destination);
            }
            finally { CryptographicOperations.ZeroMemory(scratch); }
        }
    }

    internal long Verify(CancellationToken cancellationToken)
    {
        lock (lifetime)
        {
            RequireLive(cancellationToken);
            try
            {
                RequireSuccess(OperatingSystem.IsIOS()
                    ? VerifyIos(handles.File, handles.Parent, leaf, in identity, writtenLength)
                    : VerifyNative(handles.File, handles.Parent, leaf, in identity, writtenLength));
                return writtenLength;
            }
            catch { poisoned = true; throw; }
        }
    }

    /// <summary>
    /// Reports successful fsync(file) and fsync(retained parent) with identity and
    /// name-edge checks surrounding them. Does not promise F_FULLFSYNC, power-loss
    /// survival, remote filesystem semantics or a durable recovery ownership token.
    /// </summary>
    internal void Flush(CancellationToken cancellationToken)
    {
        lock (lifetime)
        {
            RequireLive(cancellationToken);
            try
            {
                RequireSuccess(OperatingSystem.IsIOS()
                    ? FlushIos(handles.File, handles.Parent, leaf, in identity, writtenLength)
                    : FlushNative(handles.File, handles.Parent, leaf, in identity, writtenLength));
            }
            catch { poisoned = true; throw; }
        }
    }

    private void RequireLive(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (poisoned) throw new CaptureException("The owned capture requires review after an uncertain operation.", true);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void RequireSuccess(int error)
    {
        if (error != 0) throw new CaptureException("The owned capture operation could not be verified.", true, nativeError: error);
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed) return;
            disposed = true; // A failed close cannot be retried against reused descriptors.
            int error;
            try { error = handles.CloseExplicitly(); }
            catch (Exception failure) when (failure is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                throw new CaptureException("The owned capture handles could not be released through the native component.", true);
            }
            finally { handles.Dispose(); }
            if (error != 0) throw new CaptureException("The owned capture handles could not be released cleanly.", true, nativeError: error);
        }
    }

    private sealed class OwnedPair : SafeHandle
    {
        internal int File => checked((int)handle);
        internal int Parent { get; }
        internal OwnedPair(int file, int parent) : base(new IntPtr(-1), ownsHandle: true)
        {
            Parent = parent;
            SetHandle(new IntPtr(file));
        }
        public override bool IsInvalid => handle.ToInt64() < 0;
        internal int CloseExplicitly()
        {
            var file = File;
            SetHandleAsInvalid();
            return UnixOwnedCaptureFile.Close(file, Parent);
        }
        protected override bool ReleaseHandle()
        {
            try { return UnixOwnedCaptureFile.Close(File, Parent) == 0; }
            catch { return false; } // Finalization cannot publish success or throw.
        }
    }

    private static int Close(int file, int parent)
    {
        try
        {
            return OperatingSystem.IsIOS() ? CloseIos(file, parent) : CloseNative(file, parent);
        }
        catch (Exception failure) when (failure is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Binding failed before the shim was entered: neither close ran.
            // Use the runtime's independent Unix close path, including fd zero.
            // Never enter this fallback for a returned errno (even EINTR), since
            // that could close a reused descriptor. Attempt the parent regardless
            // of file cleanup failure, and retain the binding error as uncertain.
            try
            {
                if (file >= 0) new SafeFileHandle(new IntPtr(file), ownsHandle: true).Dispose();
            }
            finally
            {
                if (parent >= 0 && parent != file)
                    new SafeFileHandle(new IntPtr(parent), ownsHandle: true).Dispose();
            }
            throw;
        }
    }

    [DllImport("tapal_source", EntryPoint = "tapal_owned_capture_create_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int CreateNative(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        out int retainedParent, out NativeIdentity identity, out int disposition, out int error);
    [DllImport("__Internal", EntryPoint = "tapal_owned_capture_create_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int CreateIos(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        out int retainedParent, out NativeIdentity identity, out int disposition, out int error);
    [DllImport("tapal_source", EntryPoint = "tapal_owned_capture_verify_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int VerifyNative(int file, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        in NativeIdentity identity, long expectedLength);
    [DllImport("__Internal", EntryPoint = "tapal_owned_capture_verify_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int VerifyIos(int file, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        in NativeIdentity identity, long expectedLength);
    [DllImport("tapal_source", EntryPoint = "tapal_owned_capture_write_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int WriteNative(int file, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        in NativeIdentity identity, long expectedLength, [In] byte[] bytes, int count);
    [DllImport("__Internal", EntryPoint = "tapal_owned_capture_write_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int WriteIos(int file, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        in NativeIdentity identity, long expectedLength, [In] byte[] bytes, int count);
    [DllImport("tapal_source", EntryPoint = "tapal_owned_capture_read_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ReadNative(int file, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        in NativeIdentity identity, long expectedLength, long offset, [Out] byte[] bytes, int count);
    [DllImport("__Internal", EntryPoint = "tapal_owned_capture_read_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ReadIos(int file, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        in NativeIdentity identity, long expectedLength, long offset, [Out] byte[] bytes, int count);
    [DllImport("tapal_source", EntryPoint = "tapal_owned_capture_flush_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int FlushNative(int file, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        in NativeIdentity identity, long expectedLength);
    [DllImport("__Internal", EntryPoint = "tapal_owned_capture_flush_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int FlushIos(int file, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        in NativeIdentity identity, long expectedLength);
    [DllImport("tapal_source", EntryPoint = "tapal_owned_capture_close_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int CloseNative(int file, int parent);
    [DllImport("__Internal", EntryPoint = "tapal_owned_capture_close_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int CloseIos(int file, int parent);
}
