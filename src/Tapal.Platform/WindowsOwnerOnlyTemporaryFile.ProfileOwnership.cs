using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Tapal.Platform;

public static partial class WindowsOwnerOnlyTemporaryFile
{
    // Selected writers pass their genuine current physical loan. This utility
    // only creates a private file; callbacks grant no profile/restore authority.
    public static async Task<FileStream> CreateOwnedAsync(string path,
        Action<IAsyncDisposable> retainActualPhysicalOwner,
        Func<IAsyncDisposable, ValueTask> retireActualPhysicalOwner,
        CancellationToken cancellationToken, Action? recordCreated = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(retainActualPhysicalOwner);
        ArgumentNullException.ThrowIfNull(retireActualPhysicalOwner);
        cancellationToken.ThrowIfCancellationRequested();
        var creation = new ActualPrivateCreation();
        retainActualPhysicalOwner(creation); // before native identity/file/ACL work
        FileStream? stream = null;
        Exception? first = null;
        try { stream = creation.Create(path, retainActualPhysicalOwner, recordCreated); }
        catch (Exception error)
        {
            first = error is SecurityException or NotSupportedException or ArgumentException or
                Win32Exception or DllNotFoundException or EntryPointNotFoundException
                ? new IOException("Private file permissions are unavailable.", error) : error;
        }
        // Native helper retirement is confirmed before content may be written.
        // The exact stream has already been retained in the caller's loan.
        try { await retireActualPhysicalOwner(creation).ConfigureAwait(false); }
        catch (Exception retirement) { first ??= retirement; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return stream!;
    }

    private sealed class ActualPrivateCreation : IAsyncDisposable
    {
        private readonly PlatformPhysicalResourceCustody physical = new();

        internal FileStream Create(string path, Action<IAsyncDisposable> retainActualStream,
            Action? recordCreated)
        {
            var impersonatedSlot = physical.Reserve();
            var identitySlot = physical.Reserve();
            var descriptorBytesSlot = physical.Reserve();
            var memorySlot = physical.Reserve();
            var handleSlot = physical.Reserve();
            var streamSlot = physical.Reserve();

            var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
            if (impersonated is not null)
            {
                impersonatedSlot.AdoptSync(impersonated);
                throw new IOException("Private files do not support an impersonated Windows identity.");
            }
            var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            identitySlot.AdoptSync(identity);
            var owner = identity.User ?? throw new IOException("Private file identity is unavailable.");
            var acl = new RawAcl(2, 1);
            acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
                OwnerFileAccess, owner, isCallback: false, opaque: null));
            var descriptor = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent |
                ControlFlags.DiscretionaryAclProtected | ControlFlags.SelfRelative, owner, owner, null, acl);
            byte[]? bytes = null;
            descriptorBytesSlot.AdoptCleanup(() => { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); });
            bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            var memory = IntPtr.Zero;
            memorySlot.AdoptCleanup(() =>
            {
                if (memory != IntPtr.Zero) { Marshal.FreeHGlobal(memory); memory = IntPtr.Zero; }
            });
            memory = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = memory, InheritHandle = 0
            };
            var handle = CreateFileW(path, WriteAndReadControl, 0, ref attributes,
                CreateNew, AsynchronousWriteThrough, IntPtr.Zero);
            handleSlot.AdoptSync(handle);
            if (handle.IsInvalid)
                throw new IOException("Private temporary file creation failed.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            recordCreated?.Invoke(); // actual creation knowledge before later failure
            RequireOwnedPrivateDescriptor(handle, owner);
            RequireLocalAclVolume(handle);
            var stream = new FileStream(handle, FileAccess.Write, 16 * 1024, isAsync: true);
            streamSlot.AdoptAsync(stream);
            handleSlot.TransferHandleToActualStream(handle, stream, streamSlot);
            retainActualStream(stream); // before any fallible helper retirement
            streamSlot.TransferActualStreamToRetainedCaller(stream);
            return stream;
        }

        private void RequireOwnedPrivateDescriptor(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
            SecurityIdentifier owner)
        {
            var nativeDescriptorSlot = physical.Reserve();
            var bytesSlot = physical.Reserve();
            var pointer = IntPtr.Zero;
            nativeDescriptorSlot.AdoptCleanup(() =>
            {
                if (pointer == IntPtr.Zero) return;
                if (LocalFree(pointer) != IntPtr.Zero)
                    throw new IOException("Private file security descriptor retirement failed.");
                pointer = IntPtr.Zero;
            });
            var status = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out pointer);
            if (status != 0 || pointer == IntPtr.Zero)
                throw new IOException("Private file permissions could not be read.");
            var length = GetSecurityDescriptorLength(pointer);
            if (length == 0 || length > 1_048_576)
                throw new IOException("Private file permissions are unsupported.");
            byte[]? bytes = null;
            bytesSlot.AdoptCleanup(() => { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); });
            bytes = new byte[length];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            var actual = new RawSecurityDescriptor(bytes, 0);
            if (actual.Owner != owner ||
                (actual.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected)) !=
                    (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected) ||
                actual.DiscretionaryAcl is not { Count: 1 } actualAcl ||
                actualAcl[0] is not CommonAce ace || ace.IsCallback || ace.OpaqueLength != 0 ||
                ace.AceQualifier != AceQualifier.AccessAllowed || ace.AceType != AceType.AccessAllowed ||
                ace.SecurityIdentifier != owner || ace.AccessMask != OwnerFileAccess || ace.AceFlags != AceFlags.None)
                throw new IOException("Private file permissions could not be established.");
        }

        public ValueTask DisposeAsync() => physical.DisposeAsync();
    }
}
