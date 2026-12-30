using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using static Tapal.Platform.RuleContinuityMarkerFileSession;

namespace Tapal.Platform;

internal static class RuleContinuityWholeMarkerEnvelope
{
    private static readonly byte[] Magic = "TRME0001"u8.ToArray();
    internal const int OverheadBytes = 8 + 12 + 4 + 16;
    internal const int MaximumBytes = RuleContinuityWholeMarkerCodec.MaximumPlaintextBytes + OverheadBytes;
    internal static string KeyBinding(ReadOnlySpan<byte> key)
    {
        RequireKey(key);
        // The actual heap buffer has a retained owner before copying. Its exact
        // cached zeroing attempt can remain strong after a failed retirement.
        var bound = MarkerResourceContext.ProduceBuffer(() => new byte[64]);
        var context = "Tapal Rules marker key v1\0"u8;
        try
        {
            context.CopyTo(bound); key.CopyTo(bound.AsSpan(context.Length));
            return RuleContinuityWholeMarkerCodec.Hash(bound.AsSpan(0, context.Length + key.Length));
        }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); throw; }
        finally { MarkerResourceContext.ZeroMemory(bound); }
    }
    internal static byte[] Seal(RuleContinuityWholeMarker marker, ReadOnlySpan<byte> key)
    {
        RequireKey(key);
        if (marker.Header.MarkerKeyBindingSha256 != KeyBinding(key)) throw RuleContinuityWholeMarkerCodec.Invalid();
        var envelope = MarkerResourceContext.ProduceBuffer(() => new byte[checked(marker.Bytes.Length + OverheadBytes)]);
        var cipherKey = MarkerResourceContext.Copy(key);
        byte[]? aad = null;
        try
        {
            Magic.CopyTo(envelope, 0);
            RandomNumberGenerator.Fill(envelope.AsSpan(8, 12));
            BinaryPrimitives.WriteInt32LittleEndian(envelope.AsSpan(20, 4), marker.Bytes.Length);
            using var cipher = new MarkerOwnedDisposable<AesGcm>(() => new AesGcm(cipherKey, 16));
            try
            {
                aad = AssociatedData(marker.Header.Binding, envelope.AsSpan(0, 24));
                cipher.Value.Encrypt(envelope.AsSpan(8, 12), marker.Bytes,
                    envelope.AsSpan(24, marker.Bytes.Length), envelope.AsSpan(24 + marker.Bytes.Length, 16), aad);
                return envelope;
            }
            catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); throw; }
        }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); MarkerResourceContext.ZeroMemory(envelope); throw; }
        finally { MarkerResourceContext.ZeroMemory(aad); MarkerResourceContext.ZeroMemory(cipherKey); }
    }
    internal static RuleContinuityWholeMarker Open(ReadOnlySpan<byte> envelope,
        ReadOnlySpan<byte> key, RuleContinuityProfileBinding expectedBinding)
    {
        RequireKey(key);
        if (envelope.Length <= OverheadBytes || envelope.Length > MaximumBytes ||
            !envelope[..8].SequenceEqual(Magic)) throw RuleContinuityWholeMarkerCodec.Invalid();
        var length = BinaryPrimitives.ReadInt32LittleEndian(envelope.Slice(20, 4));
        if (length is < 1 or > RuleContinuityWholeMarkerCodec.MaximumPlaintextBytes ||
            envelope.Length != length + OverheadBytes) throw RuleContinuityWholeMarkerCodec.Invalid();
        var plaintext = MarkerResourceContext.ProduceBuffer(() => new byte[length]);
        var cipherKey = MarkerResourceContext.Copy(key);
        byte[]? aad = null;
        try
        {
            using var cipher = new MarkerOwnedDisposable<AesGcm>(() => new AesGcm(cipherKey, 16));
            try
            {
                aad = AssociatedData(expectedBinding, envelope[..24]);
                cipher.Value.Decrypt(envelope.Slice(8, 12), envelope.Slice(24, length), envelope.Slice(24 + length, 16), plaintext, aad);
                var marker = RuleContinuityWholeMarkerCodec.Decode(plaintext);
                if (marker.Header.Binding != expectedBinding || marker.Header.MarkerKeyBindingSha256 != KeyBinding(key))
                throw RuleContinuityWholeMarkerCodec.Invalid();
                return marker;
            }
            catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); throw; }
        }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); throw; }
        finally { MarkerResourceContext.ZeroMemory(aad); MarkerResourceContext.ZeroMemory(cipherKey); MarkerResourceContext.ZeroMemory(plaintext); }
    }
    private static void RequireKey(ReadOnlySpan<byte> key)
    { if (key.Length != 32) throw RuleContinuityWholeMarkerCodec.Invalid(); }
    private static byte[] AssociatedData(RuleContinuityProfileBinding binding, ReadOnlySpan<byte> header)
    {
        var identity = MarkerResourceContext.ProduceBuffer(() => Encoding.ASCII.GetBytes("com.tapal.rules.whole-marker.v1|" +
            binding.InstallationId + "|" + binding.ProfileFingerprint + "|" + binding.DatabaseEpoch));
        var length = checked(identity.Length + header.Length);
        try
        {
            var aad = MarkerResourceContext.ProduceBuffer(() => new byte[length]);
            identity.CopyTo(aad, 0); header.CopyTo(aad.AsSpan(identity.Length)); return aad;
        }
        catch (Exception error) { MarkerResourceContext.RecordBodyFailure(error); throw; }
        finally { MarkerResourceContext.ZeroMemory(identity); }
    }
}
