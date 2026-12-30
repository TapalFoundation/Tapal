using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Resolves an absolute source through retained verified directories and returns
/// only a verified regular-file handle. Parent directory links may be explicitly
/// permitted; the final leaf never follows links. This is not a containment or
/// alias-authority proof. The application-owned native
/// shim uses SDK stat layouts and nonblocking opens. This prevents ordinary FIFO
/// rendezvous waits; it does not promise a deadline for native filesystem/driver
/// operations or an immutable source snapshot. No runtime-internal API fallback.
/// </summary>
internal static class UnixRegularFileSource
{
    private const string LibraryName = "tapal_source";
    private const int InterruptedReason = 5;
    private const int MaximumInterruptedAttempts = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static SafeFileHandle Open(string fullPath, bool allowDirectoryLinks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsIOS() &&
            !OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPlatform,
                "Regular-file source admission is unavailable on this platform.");
        if (string.IsNullOrEmpty(fullPath) || fullPath[0] != '/' || fullPath.Contains('\0') ||
            fullPath.StartsWith("//", StringComparison.Ordinal) || fullPath.EndsWith('/'))
            throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPath,
                "A normalized absolute path to a source file is required.");
        try { _ = StrictUtf8.GetByteCount(fullPath); }
        catch (EncoderFallbackException error)
        {
            throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPath,
                "The source path contains invalid Unicode.", error);
        }
        var components = fullPath[1..].Split('/');
        if (components.Length > 4096 || components.Any(component => component.Length == 0 || component is "." or ".."))
            throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPath,
                "The source path contains unsupported components.");

        SafeFileHandle? current = null;
        try
        {
            current = OpenRoot(cancellationToken);
            for (var index = 0; index < components.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = OpenChild(current, components[index], index < components.Length - 1,
                    allowDirectoryLinks, cancellationToken);
                current.Dispose();
                current = next;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = current;
            current = null;
            return result;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPlatform,
                "The native regular-file source component is unavailable.", error);
        }
        finally { current?.Dispose(); }
    }

    private static SafeFileHandle OpenRoot(CancellationToken cancellationToken)
    {
        var interruptedAttempts = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int error, reason;
            var descriptor = OperatingSystem.IsIOS()
                ? OpenRootIos(out error, out reason) : OpenRootNative(out error, out reason);
            if (descriptor >= 0) return OwnDescriptor(descriptor, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (reason != InterruptedReason || ++interruptedAttempts >= MaximumInterruptedAttempts)
                throw Failure(error, reason);
        }
    }

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string component, bool directory,
        bool allowDirectoryLinks, CancellationToken cancellationToken)
    {
        var retained = false;
        try
        {
            parent.DangerousAddRef(ref retained);
            var parentDescriptor = checked((int)parent.DangerousGetHandle());
            var interruptedAttempts = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int error, reason;
                var descriptor = OperatingSystem.IsIOS()
                    ? OpenAtIos(parentDescriptor, component, directory ? 1 : 0, allowDirectoryLinks ? 1 : 0, out error, out reason)
                    : OpenAtNative(parentDescriptor, component, directory ? 1 : 0, allowDirectoryLinks ? 1 : 0, out error, out reason);
                if (descriptor >= 0) return OwnDescriptor(descriptor, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (reason != InterruptedReason || ++interruptedAttempts >= MaximumInterruptedAttempts)
                    throw Failure(error, reason);
            }
        }
        finally { if (retained) parent.DangerousRelease(); }
    }

    private static SafeFileHandle OwnDescriptor(int descriptor, CancellationToken cancellationToken)
    {
        SafeFileHandle? handle = null;
        try
        {
            handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
            cancellationToken.ThrowIfCancellationRequested();
            return handle;
        }
        catch
        {
            if (handle is not null) handle.Dispose();
            else if (OperatingSystem.IsIOS()) _ = CloseIos(descriptor);
            else _ = CloseNative(descriptor);
            throw;
        }
    }

    private static SourceAdmissionException Failure(int error, int reason) =>
        new(reason switch
        {
            1 => SourceAdmissionFailureReason.UnsupportedPath,
            2 => SourceAdmissionFailureReason.NotRegular,
            3 => SourceAdmissionFailureReason.LinkOrReparse,
            _ => SourceAdmissionFailureReason.Unavailable
        }, "The source could not be opened as a regular file under the selected link policy.", new Win32Exception(error));

    [DllImport(LibraryName, EntryPoint = "tapal_source_open_root_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OpenRootNative(out int error, out int reason);
    [DllImport(LibraryName, EntryPoint = "tapal_source_open_at_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OpenAtNative(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string component,
        int wantDirectory, int allowDirectoryLinks, out int error, out int reason);
    [DllImport(LibraryName, EntryPoint = "tapal_source_close_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int CloseNative(int descriptor);

    [DllImport("__Internal", EntryPoint = "tapal_source_open_root_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OpenRootIos(out int error, out int reason);
    [DllImport("__Internal", EntryPoint = "tapal_source_open_at_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OpenAtIos(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string component,
        int wantDirectory, int allowDirectoryLinks, out int error, out int reason);
    [DllImport("__Internal", EntryPoint = "tapal_source_close_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int CloseIos(int descriptor);
}
