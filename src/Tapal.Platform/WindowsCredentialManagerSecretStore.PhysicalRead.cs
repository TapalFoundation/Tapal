using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

public sealed partial class WindowsCredentialManagerSecretStore
{
    private const int MaximumSelectedPhysicalReads = 64;
    private readonly object selectedPhysicalReadGate = new();
    private readonly HashSet<PlatformSecretReadOperation> selectedPhysicalReads = new();

    internal PlatformSecretReadOperation ReservePhysicalRead(string name) => ReservePhysicalRead(name, null);

    internal PlatformSecretReadOperation ReservePhysicalRead(string name, PlatformHistoricalKeyInputBudget? mutableBudget)
    {
        // An injected lookup is not the native producer qualified here.
        if (lookup != LookupSecret)
            throw new PlatformNotSupportedException("The configured Windows lookup has no qualified physical owner.");
        lock (selectedPhysicalReadGate)
        {
            if (selectedPhysicalReads.Count == MaximumSelectedPhysicalReads)
                throw new InvalidOperationException("The Windows selected secret read limit is held.");
            var actual = new PlatformSecretReadOperation(name, ReadPhysicalSecretAsync, ConfirmPhysicalReadRetirement, mutableBudget);
            selectedPhysicalReads.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalReadRetirement(PlatformSecretReadOperation actual, Task retained)
    {
        lock (selectedPhysicalReadGate)
        {
            actual.RequireActualProviderRetirement(retained);
            if (!selectedPhysicalReads.Contains(actual))
                throw new InvalidOperationException("The actual Windows secret retirement is unconfirmed.");
            selectedPhysicalReads.Remove(actual);
        }
    }

    private Task<string?> ReadPhysicalSecretAsync(PlatformSecretReadOperation operation,
        string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        operation.ReserveMutableControls(checked(4096L + 4L * (name.Length + (long)serviceName.Length + 1)), 16);
        var targetName = TargetName(name);
        var nativeRead = new NativeCredentialRead();
        var credential = operation.Reserve(actual => FreePhysicalCredential(actual, nativeRead));
        var copied = operation.Reserve(ClearPhysicalSecretBytes);
        // The out pointer is held by an actual slot reserved before the SDK call.
        // Its successful native return is distinct from reading or decoding data.
        if (!CredRead(targetName, CredentialTypeGeneric, 0, out credential.Pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return Task.FromResult<string?>(null);
            throw new InvalidOperationException($"Could not read secret from Windows Credential Manager. Win32 error: {error}.");
        }
        nativeRead.Succeeded = true;
        // A pointer-only header avoids marshaling native metadata strings while
        // preserving the same genuine blob layout and physical owner.
        var actualCredential = Marshal.PtrToStructure<PhysicalCredentialHeader>(credential.Pointer);
        // Ordinary reads keep their established full native blob length.
        // Publication and registry limits remain in their existing paths.
        var length = checked((int)actualCredential.CredentialBlobSize);
        operation.ReserveMutableByteDestination(length);
        copied.Bytes = new byte[length];
        if (copied.Bytes.Length > 0)
            Marshal.Copy(actualCredential.CredentialBlob, copied.Bytes, 0, copied.Bytes.Length);
        return Task.FromResult<string?>(operation.CompleteDecodedSecret(Encoding.Unicode, copied.Bytes));
    }

    private static void ClearPhysicalSecretBytes(PlatformSecretReadOperation.Resource actual)
    {
        if (actual.Bytes is not null) CryptographicOperations.ZeroMemory(actual.Bytes);
    }

    private static void FreePhysicalCredential(PlatformSecretReadOperation.Resource actual,
        NativeCredentialRead nativeRead)
    {
        if (actual.Pointer == IntPtr.Zero) return;
        // CredFree owns the single block returned by a successful CredRead.
        // A nonzero out value after failure has no documented ownership grant;
        // retain it as unconfirmed instead of guessing how to free it.
        if (!nativeRead.Succeeded)
            throw new InvalidOperationException("Windows credential output ownership is unconfirmed.");
        CredFree(actual.Pointer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PhysicalCredentialHeader
    {
        internal uint Flags, Type;
        internal nint TargetName, Comment;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        internal uint CredentialBlobSize;
        internal nint CredentialBlob;
        internal uint Persist, AttributeCount;
        internal nint Attributes, TargetAlias, UserName;
    }

    private sealed class NativeCredentialRead
    {
        internal bool Succeeded;
    }
}
