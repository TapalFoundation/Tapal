using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

public sealed partial class WindowsCredentialManagerSecretStore
{
    private static async Task WritePhysicalSecretAsync(PlatformSecretCreationOperation operation, string targetName, string candidate)
    {
        // These are exact input owners, distinct from the caller's generated32.
        var inputs = new PhysicalPublicationInputs();
        var nativeCall = operation.Reserve(_ => ValueTask.CompletedTask);
        var secret = operation.Reserve(_ =>
        {
            if (inputs.Bytes is not null) CryptographicOperations.ZeroMemory(inputs.Bytes);
            return ValueTask.CompletedTask;
        }, nativeCall);
        var target = operation.Reserve(RetirePhysicalCharacters, nativeCall);
        var user = operation.Reserve(RetirePhysicalCharacters, nativeCall);
        var blob = operation.Reserve(actual =>
        {
            if (actual.Pointer != IntPtr.Zero)
            {
                if (inputs.Bytes is not null && inputs.Bytes.Length > 0)
                    Marshal.Copy(inputs.Bytes, 0, actual.Pointer, inputs.Bytes.Length);
                Marshal.FreeCoTaskMem(actual.Pointer);
                actual.Pointer = IntPtr.Zero;
            }
            inputs.Bytes = null;
            return ValueTask.CompletedTask;
        }, secret);
        var earlyRetirement = new[] { nativeCall, blob, user, target, secret };
        Exception? first = null;
        try
        {
            // Encoding.Unicode replacement behavior is the original GetBytes path;
            // raw UTF16 code units are used only for the original LPWSTR strings.
            inputs.Bytes = new byte[Encoding.Unicode.GetByteCount(candidate)];
            secret.Bytes = inputs.Bytes;
            Encoding.Unicode.GetBytes(candidate, inputs.Bytes);
            FillPhysicalCharacters(target, targetName);
            FillPhysicalCharacters(user, Environment.UserName);
            blob.Pointer = Marshal.AllocCoTaskMem(inputs.Bytes.Length);
            if (inputs.Bytes.Length > 0) Marshal.Copy(inputs.Bytes, 0, blob.Pointer, inputs.Bytes.Length);
            inputs.Credential = new PhysicalCredential
            {
                Type = CredentialTypeGeneric,
                TargetName = target.Pin.AddrOfPinnedObject(),
                CredentialBlobSize = (uint)inputs.Bytes.Length,
                CredentialBlob = blob.Pointer,
                Persist = CredentialPersistLocalMachine,
                UserName = user.Pin.AddrOfPinnedObject()
            };
            nativeCall.ProduceSdk(() =>
            {
                inputs.WriteReturn = WritePhysicalCredential(ref inputs.Credential, 0);
                if (inputs.WriteReturn == 0) inputs.LastError = Marshal.GetLastPInvokeError();
                return inputs;
            }, actual =>
            {
                if (actual.WriteReturn == 0)
                    throw new InvalidOperationException($"Could not save secret to Windows Credential Manager. Win32 error: {actual.LastError}.");
                operation.ObserveProduced(candidate);
            });
        }
        catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
        foreach (var actual in earlyRetirement)
            try { await actual.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { operation.RecordRetirementFailure(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static void FillPhysicalCharacters(PlatformSecretCreationOperation.Resource actual, string text)
    {
        actual.Actual = new char[checked(text.Length + 1)];
        text.AsSpan().CopyTo(((char[])actual.Actual).AsSpan());
        actual.Pin = GCHandle.Alloc(actual.Actual, GCHandleType.Pinned);
    }

    private static ValueTask RetirePhysicalCharacters(PlatformSecretCreationOperation.Resource actual)
    {
        if (actual.Pin.IsAllocated) { var actualPin = actual.Pin; actualPin.Free(); actual.Pin = default; }
        if (actual.Actual is char[] characters) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(characters.AsSpan()));
        return ValueTask.CompletedTask;
    }

    private sealed class PhysicalPublicationInputs
    {
        internal byte[]? Bytes;
        internal PhysicalCredential Credential;
        internal int WriteReturn = int.MinValue;
        internal int LastError;
    }

    // CREDENTIALW: DWORD fields and FILETIME's two DWORDs retain natural pointer
    // alignment on the qualified 64-bit Windows ABI. No managed strings marshal.
    [StructLayout(LayoutKind.Sequential)]
    private struct PhysicalCredential
    {
        internal uint Flags;
        internal uint Type;
        internal IntPtr TargetName;
        internal IntPtr Comment;
        internal uint LastWrittenLow;
        internal uint LastWrittenHigh;
        internal uint CredentialBlobSize;
        internal IntPtr CredentialBlob;
        internal uint Persist;
        internal uint AttributeCount;
        internal IntPtr Attributes;
        internal IntPtr TargetAlias;
        internal IntPtr UserName;
    }

    [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    private static extern int WritePhysicalCredential(ref PhysicalCredential credential, uint flags);
}
