using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

public sealed partial class MacOSKeychainSecretStore
{
    private const int MaximumSelectedPhysicalReads = 64;
    private readonly object selectedPhysicalReadGate = new();
    private readonly HashSet<PlatformSecretReadOperation> selectedPhysicalReads = new();

    internal PlatformSecretReadOperation ReservePhysicalRead(string name) => ReservePhysicalRead(name, null);

    internal PlatformSecretReadOperation ReservePhysicalRead(string name, PlatformHistoricalKeyInputBudget? mutableBudget)
    {
        // The ordinary injection seam is not a native ownership receipt.
        // Only the actual production lookup is qualified by this SDK helper.
        if (envelopeVault is null && lookup != LookupSecret)
            throw new PlatformNotSupportedException("The configured macOS lookup has no qualified physical owner.");
        lock (selectedPhysicalReadGate)
        {
            if (selectedPhysicalReads.Count == MaximumSelectedPhysicalReads)
                throw new InvalidOperationException("The macOS selected secret read limit is held.");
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
                throw new InvalidOperationException("The actual macOS secret retirement is unconfirmed.");
            selectedPhysicalReads.Remove(actual);
        }
    }

    private async Task<string?> ReadPhysicalSecretAsync(PlatformSecretReadOperation operation,
        string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (envelopeVault is not null)
        {
            var value = await envelopeVault.ReadAsync(name, cancellationToken).ConfigureAwait(false);
            if (value is null)
            {
                return IsFixedRegistryName(name)
                    ? DecodePhysicalRegistryLookup(ItemNotFound, null)
                    : null;
            }

            var copiedEnvelope = operation.Reserve(ClearPhysicalSecretBytes);
            var byteCount = StrictRegistryUtf8.GetByteCount(value);
            operation.ReserveMutableByteDestination(byteCount);
            copiedEnvelope.Bytes = new byte[byteCount];
            StrictRegistryUtf8.GetBytes(value, copiedEnvelope.Bytes);
            return IsFixedRegistryName(name)
                ? DecodePhysicalRegistryLookup(0, copiedEnvelope.Bytes, operation)
                : operation.CompleteDecodedSecret(Encoding.UTF8, copiedEnvelope.Bytes);
        }

        var service = operation.Reserve(ClearPhysicalSecretBytes);
        var account = operation.Reserve(ClearPhysicalSecretBytes);
        var content = operation.Reserve(FreePhysicalSecretContent);
        var item = operation.Reserve(ReleasePhysicalSecretItem, content);
        var copied = operation.Reserve(ClearPhysicalSecretBytes);
        operation.ReserveMutableByteDestination(Encoding.UTF8.GetByteCount(serviceName));
        service.Bytes = Encoding.UTF8.GetBytes(serviceName);
        operation.ReserveMutableByteDestination(Encoding.UTF8.GetByteCount(name));
        account.Bytes = Encoding.UTF8.GetBytes(name);
        // Every actual native out value is written directly into a slot owned
        // before the SDK call, including partial results on a failed lookup.
        var status = SecKeychainFindGenericPassword(IntPtr.Zero,
            (uint)service.Bytes.Length, service.Bytes,
            (uint)account.Bytes.Length, account.Bytes,
            out var passwordLength, out content.Pointer, out item.Pointer);
        if (status != 0)
        {
            if (IsFixedRegistryName(name))
                return DecodePhysicalRegistryLookup(status, null);
            if (status == ItemNotFound) return null;
            throw new InvalidOperationException($"Could not read secret from macOS Keychain. OSStatus: {status}.");
        }
        if (IsFixedRegistryName(name) && passwordLength > MaximumRegistryWireBytes)
            throw RegistryLimitFailure();
        var length = checked((int)passwordLength);
        operation.ReserveMutableByteDestination(length);
        copied.Bytes = new byte[length];
        if (copied.Bytes.Length > 0)
            Marshal.Copy(content.Pointer, copied.Bytes, 0, copied.Bytes.Length);
        return IsFixedRegistryName(name)
            ? DecodePhysicalRegistryLookup(status, copied.Bytes, operation)
            : operation.CompleteDecodedSecret(Encoding.UTF8, copied.Bytes);
    }

    private static void ClearPhysicalSecretBytes(PlatformSecretReadOperation.Resource actual)
    {
        if (actual.Bytes is not null) CryptographicOperations.ZeroMemory(actual.Bytes);
    }

    private static void FreePhysicalSecretContent(PlatformSecretReadOperation.Resource actual)
    {
        if (actual.Pointer == IntPtr.Zero) return;
        var status = SecKeychainItemFreeContent(IntPtr.Zero, actual.Pointer);
        if (status != 0)
            throw new InvalidOperationException($"Could not retire macOS Keychain secret content. OSStatus: {status}.");
    }

    private static void ReleasePhysicalSecretItem(PlatformSecretReadOperation.Resource actual)
    {
        if (actual.Pointer != IntPtr.Zero) CFRelease(actual.Pointer);
    }

    private static string? DecodePhysicalRegistryLookup(int status, byte[]? bytes, PlatformSecretReadOperation? operation = null)
    {
        if (status == ItemNotFound) return null;
        if (status != 0 || bytes is null) throw RegistryReadFailure();
        if (bytes.Length > MaximumRegistryWireBytes) throw RegistryLimitFailure();
        ReadOnlySpan<byte> wire = bytes;
        Encoding encoding = StrictRegistryUtf8;
        var prefix = 0;
        var maximumWire = MaximumRegistryUtf8Bytes + 3;
        // Preserve valid historical BOM forms while refusing damaged wire.
        // UTF-32LE must precede UTF-16LE because both start with FF FE.
        if (wire.StartsWith<byte>([0xff, 0xfe, 0x00, 0x00]))
        {
            encoding = StrictRegistryUtf32Le;
            prefix = 4;
            maximumWire = MaximumRegistryWireBytes;
        }
        else if (wire.StartsWith<byte>([0x00, 0x00, 0xfe, 0xff]))
        {
            encoding = StrictRegistryUtf32Be;
            prefix = 4;
            maximumWire = MaximumRegistryWireBytes;
        }
        else if (wire.StartsWith<byte>([0xef, 0xbb, 0xbf])) prefix = 3;
        else if (wire.StartsWith<byte>([0xff, 0xfe]))
        {
            encoding = StrictRegistryUtf16Le;
            prefix = 2;
            maximumWire = 2 * MaximumRegistryUtf16Units + 2;
        }
        else if (wire.StartsWith<byte>([0xfe, 0xff]))
        {
            encoding = StrictRegistryUtf16Be;
            prefix = 2;
            maximumWire = 2 * MaximumRegistryUtf16Units + 2;
        }
        if (wire.Length > maximumWire) throw RegistryLimitFailure();
        var content = wire[prefix..];
        try
        {
            if (encoding.GetCharCount(content) > MaximumRegistryUtf16Units)
                throw RegistryLimitFailure();
            if (operation is { HasMutableCompletion: true })
            {
                operation.CompleteDecodedSecret(encoding, content);
                operation.RequireMutableDecodedByteBound(StrictRegistryUtf8, MaximumRegistryUtf8Bytes);
                return null;
            }
            var text = encoding.GetString(content);
            RequireRegistryTextBounds(text);
            return text;
        }
        catch (DecoderFallbackException) { throw RegistryLimitFailure(); }
    }
}
