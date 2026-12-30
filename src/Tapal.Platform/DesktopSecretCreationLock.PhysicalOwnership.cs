using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

internal static partial class DesktopSecretCreationLock
{
    internal static void RequirePhysicalPlatform()
    {
        if (IntPtr.Size != 8 || (!OperatingSystem.IsWindowsVersionAtLeast(10) && !OperatingSystem.IsMacOS()))
            throw new PlatformNotSupportedException("This selected desktop creation native ABI is not qualified on the current platform.");
        NativeFile.RequireCachedConfiguration();
    }

    internal sealed class PhysicalLock : IAsyncDisposable
    {
        private readonly PlatformSecretCreationOperation operation;
        private readonly string backend;
        private readonly string service;
        private readonly string name;
        private readonly string? directory;
        private readonly object gate = new();
        private NativeFile? currentAttempt;
        private Task? acquisition;
        private Task? close;
        private Task? closeRunner;

        internal PhysicalLock(PlatformSecretCreationOperation operation, string backend, string service, string name, string? directory)
        {
            this.operation = operation; this.backend = backend; this.service = service;
            this.name = name; this.directory = directory;
        }

        internal Task AcquireAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource start;
            Task result;
            lock (gate)
            {
                if (acquisition is not null || close is not null)
                    throw new InvalidOperationException("The actual creation lock acquisition is already admitted or closing.");
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                result = acquisition = AcquireCoreAsync(start.Task, cancellationToken);
            }
            start.TrySetResult();
            return result;
        }

        private async Task AcquireCoreAsync(Task start, CancellationToken cancellationToken)
        {
            await start.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var actualDirectory = directory;
            if (actualDirectory is null)
            {
                var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localData))
                    throw new InvalidOperationException("The secure store creation lock directory is unavailable.");
                actualDirectory = Path.Combine(localData, "Tapal", "secret-creation-locks-v1");
            }
            var identity = $"{backend.Length}:{backend}{service.Length}:{service}{name.Length}:{name}";
            var hashCall = operation.Reserve(_ => ValueTask.CompletedTask);
            var input = operation.Reserve(ClearBytes, hashCall);
            input.Bytes = new byte[Encoding.UTF8.GetByteCount(identity)];
            Encoding.UTF8.GetBytes(identity, input.Bytes);
            var digest = operation.Reserve(ClearBytes, hashCall);
            digest.Bytes = new byte[32];
            // The original SHA256 one-shot path writes into this already-owned
            // destination; a failed native factory remains an actual held slot.
            var receiver = new HashCallReceiver();
            hashCall.ProduceSdk(() =>
            {
                receiver.Written = SHA256.HashData(input.Bytes, digest.Bytes);
                return receiver;
            });
            if (receiver.Written != 32)
                throw new InvalidOperationException("The secure store creation lock digest is incomplete.");
            var fileName = Convert.ToHexString(digest.Bytes) + ".lock";
            Directory.CreateDirectory(actualDirectory);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(actualDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = Path.Combine(actualDirectory, fileName);
            var timer = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attempt = new NativeFile(Path.GetFullPath(path), writeOnly: false, createNew: false, writeThrough: false, prerequisite: null);
                // At most this one actual attempt remains live; confirmed old
                // attempts are retired before the original retry delay.
                lock (gate) currentAttempt = attempt;
                Exception? body = null;
                try { attempt.Open(); return; }
                catch (Exception error) { operation.RecordBodyFailure(error); body = error; }
                Exception? retirement = null;
                try { await attempt.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { operation.RecordRetirementFailure(error); retirement = error; }
                if (retirement is not null) ExceptionDispatchInfo.Capture(body ?? retirement).Throw();
                lock (gate) currentAttempt = null; // actual raw closure already confirmed
                if (body is IOException && timer.Elapsed < TimeSpan.FromSeconds(15))
                    await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                else if (body is IOException exception)
                    throw new InvalidOperationException("Could not acquire the secure store creation lock. Retry after other Tapal operations finish.", exception);
                else ExceptionDispatchInfo.Capture(body!).Throw();
            }
        }

        private sealed class HashCallReceiver { internal int Written; }

        public ValueTask DisposeAsync()
        {
            NativeFile? attempt;
            TaskCompletionSource start;
            Task retained;
            lock (gate)
            {
                attempt = currentAttempt;
                attempt?.RequireNotCurrentRetirement();
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                closeRunner = CloseCoreAsync(start.Task, completion);
                retained = close = completion.Task;
            }
            start.TrySetResult();
            return new(retained);
        }

        private async Task CloseCoreAsync(Task start, TaskCompletionSource completion)
        {
            try
            {
                await start.ConfigureAwait(false);
                Task? acquire;
                lock (gate) acquire = acquisition;
                if (acquire is not null) try { await acquire.ConfigureAwait(false); } catch (Exception) { /* Historical acquisition A. */ }
                NativeFile? attempt;
                lock (gate) attempt = currentAttempt;
                if (attempt is not null) await attempt.DisposeAsync().ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception error) { operation.RecordRetirementFailure(error); completion.TrySetException(error); }
        }
    }

    internal static ValueTask ClearBytes(PlatformSecretCreationOperation.Resource actual)
    {
        if (actual.Bytes is not null) CryptographicOperations.ZeroMemory(actual.Bytes);
        return ValueTask.CompletedTask;
    }

    // The raw descriptor is owned before any optional managed stream wrapper.
    // The wrapper receives a non-owning SafeFileHandle and cannot close this fd.
    internal sealed class NativeFile : IAsyncDisposable
    {
        private static readonly AsyncLocal<NativeFrame?> current = new();
        private static readonly bool disableFileLocking = ReadDisableFileLocking();
        private readonly string path;
        private readonly bool writeOnly;
        private readonly bool createNew;
        private readonly bool writeThrough;
        private readonly PlatformSecretCreationOperation.Resource? prerequisite;
        private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private readonly NativeFrame closeFrame;
        private readonly InvalidOperationException unknown = new("The actual native file acquisition did not expose a confirmed result.");
        private IntPtr handle = new(-2); // not an OS result; the actual call stores its result directly
        private byte[]? pathBytes;
        private GCHandle pathPin;
        private Exception? unknownAcquisition;
        private Exception? contextFailure;
        private bool locked;
        private bool opened;

        internal NativeFile(string path, bool writeOnly, bool createNew, bool writeThrough,
            PlatformSecretCreationOperation.Resource? prerequisite)
        {
            this.path = path; this.writeOnly = writeOnly; this.createNew = createNew;
            this.writeThrough = writeThrough; this.prerequisite = prerequisite;
            closeFrame = new NativeFrame(this, current.Value);
            closeRunner = CloseCoreAsync(); // actual blocked cleanup retained before native effects
        }

        internal bool ActualCreated => opened && createNew;
        internal SafeFileHandle BorrowActualHandle() => new(handle, ownsHandle: false);

        internal void Open()
        {
            RequirePhysicalPlatform();
            var frame = new NativeFrame(this, current.Value);
            Exception? first = null;
            try
            {
                current.Value = frame; frame.Active = true;
                var nativePath = OperatingSystem.IsWindows() ? ExtendedWindowsPath(path) : path;
                Encoding encoding = OperatingSystem.IsWindows() ? Encoding.Unicode : Encoding.UTF8;
                int terminator = OperatingSystem.IsWindows() ? 2 : 1;
                pathBytes = new byte[checked(encoding.GetByteCount(nativePath) + terminator)];
                encoding.GetBytes(nativePath, pathBytes);
                pathPin = GCHandle.Alloc(pathBytes, GCHandleType.Pinned);
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        handle = OpenWindows(pathPin.AddrOfPinnedObject(), writeOnly ? 0x40000000u : 0xC0000000u,
                            0, IntPtr.Zero, createNew ? 1u : 4u,
                            0x40000000u | 0x00100000u | (writeThrough ? 0x80000000u : 0u), IntPtr.Zero);
                        if (handle == new IntPtr(-1)) throw NativeError(Marshal.GetLastPInvokeError(), path, windows: true);
                    }
                    else
                    {
                        handle = OpenUnix(pathPin.AddrOfPinnedObject(), (writeOnly ? 1 : 2) | 0x10 | 0x20 |
                            (createNew ? 0x40 : 0) | (writeThrough ? 0x100 : 0), 0x180);
                        if (handle.ToInt64() < 0) throw NativeError(Marshal.GetLastPInvokeError(), path, windows: false, opening: true);
                    }
                }
                catch (Exception error)
                {
                    // Only a raw documented -1 return proves no acquired file.
                    // A thrown native invocation without a return remains held.
                    if (handle == new IntPtr(-2)) unknownAcquisition ??= error;
                    throw;
                }
                opened = true; // genuine raw output, used only for the actual created-file fact
                if (!OperatingSystem.IsWindows() && !disableFileLocking)
                {
                    locked = FLockUnix(handle, 2 | 4) >= 0;
                    if (!locked)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (ConvertError(error) == 0x10006) throw NativeError(error, path, windows: false);
                        // Preserve the original SDK's best-effort non-EWOULDBLOCK policy.
                    }
                }
            }
            catch (Exception error) { first = error; }
            finally
            {
                frame.Active = false;
                try { current.Value = frame.Previous; }
                catch (Exception error) { contextFailure ??= error; first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }

        internal void RequireNotCurrentRetirement()
        {
            prerequisite?.RequireNotCurrentRetirement();
            for (var frame = current.Value; frame is not null; frame = frame.Previous)
                if (frame.Active && ReferenceEquals(frame.Owner, this))
                    throw new InvalidOperationException("An actual native file producer cannot join its own retirement.");
        }

        public ValueTask DisposeAsync()
        {
            RequireNotCurrentRetirement();
            start.TrySetResult();
            return new(completion.Task);
        }

        private async Task CloseCoreAsync()
        {
            Exception? first = null;
            try
            {
                await start.Task.ConfigureAwait(false);
                current.Value = closeFrame; closeFrame.Active = true;
                if (prerequisite is not null) await prerequisite.DisposeAsync().ConfigureAwait(false);
                if (unknownAcquisition is not null) throw unknown;
                if (contextFailure is not null) ExceptionDispatchInfo.Capture(contextFailure).Throw();
                // The exact path helpers retire before this lower descriptor.
                // Any failed pin release/zero keeps the real fd/handle held.
                if (pathPin.IsAllocated) { var actualPin = pathPin; actualPin.Free(); pathPin = default; }
                if (pathBytes is not null) CryptographicOperations.ZeroMemory(pathBytes);
                if (handle != new IntPtr(-2) && handle != new IntPtr(-1))
                {
                    Exception? unlockFailure = null;
                    if (!OperatingSystem.IsWindows() && locked)
                    {
                        try { FLockUnix(handle, 8); } // numeric unlock failure is best-effort in the original SDK
                        catch (Exception error) { unlockFailure = error; }
                    }
                    // Independently attempt the real close even if the optional
                    // proactive unlock invocation failed before returning.
                    try
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            if (!CloseWindows(handle)) throw NativeError(Marshal.GetLastPInvokeError(), path, windows: true);
                        }
                        else if (CloseUnix(handle) != 0) throw NativeError(Marshal.GetLastPInvokeError(), path, windows: false);
                        handle = new IntPtr(-1); // only after the real raw close succeeds
                    }
                    catch (Exception error) { unlockFailure ??= error; }
                    if (unlockFailure is not null) ExceptionDispatchInfo.Capture(unlockFailure).Throw();
                }
            }
            catch (Exception error) { first = error; }
            finally
            {
                closeFrame.Active = false;
                try { current.Value = closeFrame.Previous; }
                catch (Exception error) { contextFailure ??= error; first ??= error; }
            }
            if (first is null) { pathBytes = null; completion.TrySetResult(); }
            else completion.TrySetException(first);
        }

        private sealed class NativeFrame(NativeFile owner, NativeFrame? previous)
        {
            internal readonly NativeFile Owner = owner;
            internal readonly NativeFrame? Previous = previous;
            internal bool Active;
        }

        private static string ExtendedWindowsPath(string fullPath)
        {
            // All callers have already normalized this actual path with GetFullPath.
            // Preserve the exact runtime shim, including existing DOS device forms.
            if (fullPath.Length < 260 && fullPath[^1] != '.' && fullPath[^1] != ' ') return fullPath;
            static bool Separator(char value) => value is '\\' or '/';
            var extended = fullPath.Length >= 4 && fullPath[0] == '\\' &&
                (fullPath[1] == '\\' || fullPath[1] == '?') && fullPath[2] == '?' && fullPath[3] == '\\';
            var device = extended || (fullPath.Length >= 4 && Separator(fullPath[0]) &&
                Separator(fullPath[1]) && (fullPath[2] is '.' or '?') && Separator(fullPath[3]));
            if (device) return fullPath;
            return fullPath.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase)
                ? fullPath.Insert(2, @"?\UNC\") : @"\\?\" + fullPath;
        }

        internal static void RequireCachedConfiguration() => _ = disableFileLocking;

        [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicMethods, typeof(SafeFileHandle))]
        private static bool ReadDisableFileLocking()
        {
            if (!OperatingSystem.IsMacOS()) return false;
            // Read the actual runtime cache, never a second snapshot of mutable
            // environment/AppContext values. This is configuration, not custody.
            var actualGetter = typeof(SafeFileHandle).GetMethod("get_DisableFileLocking",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (actualGetter is null || actualGetter.DeclaringType != typeof(SafeFileHandle) ||
                actualGetter.ReturnType != typeof(bool) || actualGetter.GetParameters().Length != 0)
                throw new PlatformNotSupportedException("The actual runtime file-locking cache is unavailable.");
            if (actualGetter.Invoke(null, null) is not bool actual)
                throw new PlatformNotSupportedException("The actual runtime file-locking cache is unconfirmed.");
            return actual;
        }

        [DllImport("System.Native", EntryPoint = "SystemNative_Open", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        private static extern IntPtr OpenUnix(IntPtr path, int flags, int mode);
        [DllImport("System.Native", EntryPoint = "SystemNative_FLock", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        private static extern int FLockUnix(IntPtr fd, int operation);
        [DllImport("System.Native", EntryPoint = "SystemNative_Close", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
        private static extern int CloseUnix(IntPtr fd);
        [DllImport("System.Native", EntryPoint = "SystemNative_ConvertErrorPlatformToPal", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ConvertError(int error);
        [DllImport("System.Native", EntryPoint = "SystemNative_ConvertErrorPalToPlatform", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ConvertErrorToPlatform(int error);
        [DllImport("Kernel32.dll", EntryPoint = "CreateFileW", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
        private static extern IntPtr OpenWindows(IntPtr path, uint access, uint share, IntPtr attributes, uint disposition, uint flags, IntPtr template);
        [DllImport("Kernel32.dll", EntryPoint = "CloseHandle", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseWindows(IntPtr handle);

        private static Exception NativeError(int error, string path, bool windows, bool opening = false)
        {
            var code = windows ? error : ConvertError(error);
            // Open rewrites EISDIR using the runtime's actual EACCES ErrorInfo,
            // including its platform errno for the nested IOException HResult.
            if (!windows && opening && code == 0x1001F)
            {
                code = 0x10002;
                error = ConvertErrorToPlatform(code);
            }
            var message = $"{new Win32Exception(error).Message}: '{path}'.";
            var hr = windows && (error & unchecked((int)0xFFFF0000)) == 0 ? unchecked((int)(0x80070000u | (uint)error)) : error;
            if (windows)
                return code switch
                {
                    2 => new FileNotFoundException(message, path),
                    3 => new DirectoryNotFoundException(message),
                    5 => new UnauthorizedAccessException(message),
                    206 => new PathTooLongException(message),
                    995 => new OperationCanceledException(),
                    _ => new IOException(message, hr)
                };
            return code switch
            {
                0x10002 or 0x10008 or 0x10042 => new UnauthorizedAccessException(message, new IOException(message, error)),
                0x1002D => Directory.Exists(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)))
                    ? new FileNotFoundException(message, path) : new DirectoryNotFoundException(message),
                0x10039 => new DirectoryNotFoundException(message),
                0x10025 => new PathTooLongException(message),
                0x1000B => new OperationCanceledException(),
                0x10016 => new ArgumentOutOfRangeException("value", message),
                _ => new IOException(message, hr)
            };
        }
    }
}
