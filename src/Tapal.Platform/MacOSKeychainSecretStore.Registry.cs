using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

public sealed partial class MacOSKeychainSecretStore
{
    // This is a fixed-name resource boundary, not a Keychain capacity or
    // registry transaction promise. Native Keychain allocation precedes the
    // length it returns; Tapal's own byte-array copy is checked first.
    private const int MaximumRegistryUtf16Units = 1_048_576;
    private const int MaximumRegistryUtf8Bytes = 1_048_576;
    private const int MaximumRegistryWireBytes = 4 * MaximumRegistryUtf16Units + 4;
    private static readonly UTF8Encoding StrictRegistryUtf8 = new(false, true);
    private static readonly UnicodeEncoding StrictRegistryUtf16Le = new(false, false, true);
    private static readonly UnicodeEncoding StrictRegistryUtf16Be = new(true, false, true);
    private static readonly UTF32Encoding StrictRegistryUtf32Le = new(false, false, true);
    private static readonly UTF32Encoding StrictRegistryUtf32Be = new(true, false, true);

    private static bool IsFixedRegistryName(string name) =>
        string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal);

    private static void RequireRegistryTextBounds(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > MaximumRegistryUtf16Units) throw RegistryLimitFailure();
        try
        {
            if (StrictRegistryUtf8.GetByteCount(value) > MaximumRegistryUtf8Bytes)
                throw RegistryLimitFailure();
        }
        catch (EncoderFallbackException) { throw RegistryLimitFailure(); }
    }

    private static string? DecodeRegistryLookupResult(DesktopSecretLookupResult result)
    {
        var bytes = result.Secret;
        try
        {
            if (result.Status == ItemNotFound) return null;
            if (result.Status != 0 || bytes is null) throw RegistryReadFailure();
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
                var text = encoding.GetString(content);
                RequireRegistryTextBounds(text);
                return text;
            }
            catch (DecoderFallbackException) { throw RegistryLimitFailure(); }
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static InvalidDataException RegistryLimitFailure() =>
        new("The helper registry exceeds its supported text or storage limit.");

    private static InvalidOperationException RegistryReadFailure() =>
        new("The macOS helper registry could not be read; outcome unconfirmed.");
}
