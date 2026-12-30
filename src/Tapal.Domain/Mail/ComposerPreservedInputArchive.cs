// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

// This is product data, never an observation, user choice or mutation issuer.
// The same conditional document owns either the exact original pair or the
// independently managed two slots. It does not introduce another store/path.
public abstract record ComposerPreservedInputArchive
{
    private ComposerPreservedInputArchive() { }
    public sealed record Legacy(ComposerPreservedPair Pair) : ComposerPreservedInputArchive;
    public sealed record Managed(ComposerPreservedInputSlot First, ComposerPreservedInputSlot Second)
        : ComposerPreservedInputArchive;
}

public enum ComposerPreservedInputSlotState : byte { Active = 1, Retired = 2 }

// Retiring one slot removes only its canonical payload. Its bounded identity
// facts remain so an old selection cannot acquire authority over a newer copy.
public sealed record ComposerPreservedInputSlot(
    long Generation,
    ComposerPreservedInputSlotState State,
    int ContentSchemaVersion,
    string SnapshotSha256,
    string? Snapshot);

// Scope this token to the genuine original archive record identity/revision.
// A token/digest by itself never proves that a slot is still current.
public sealed record ComposerPreservedInputSlotToken(int Slot, long Generation, string SnapshotSha256);

public static class ComposerPreservedInputArchiveWire
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static ReadOnlySpan<byte> LegacyMagic => "TPCP0001"u8;
    private static ReadOnlySpan<byte> ManagedMagic => "TPCP0002"u8;
    public const int SlotCount = 2;
    // state1 + generation8 + contentVersion4 + SHA25632 + payloadLength4.
    public const int SlotHeaderBytes = 49;
    public const int ManagedHeaderBytes = 8 + SlotCount * SlotHeaderBytes;
    public const int MaximumManagedPayloadBytes =
        SlotCount * ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes + ManagedHeaderBytes;
    public const int MaximumConditionalPlaintextBytes = 4 * ((MaximumManagedPayloadBytes + 2) / 3) + 1024;
    public const int MaximumEncryptedFileBytes = 4 * ((MaximumConditionalPlaintextBytes + 2) / 3) + 1024;

    // Format data only: no full payload validation, observation or authority.
    // Transport callers may inspect their own bounded eight-byte prefix and
    // must still use Decode plus the original UI canonical/link validator.
    public static ComposerPreservedArchiveFormat InspectFormatPrefix(ReadOnlySpan<byte> exactEightBytes)
    {
        if (exactEightBytes.Length != 8) throw Invalid();
        if (exactEightBytes.SequenceEqual(LegacyMagic)) return ComposerPreservedArchiveFormat.LegacyPair;
        if (exactEightBytes.SequenceEqual(ManagedMagic)) return ComposerPreservedArchiveFormat.ManagedSlots;
        throw Invalid();
    }

    public static byte[] Encode(ComposerPreservedInputArchive archive)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (archive is ComposerPreservedInputArchive.Legacy legacy)
            return ComposerPreservedPairWire.Encode(legacy.Pair); // Original bytes/policy unchanged.
        if (archive is not ComposerPreservedInputArchive.Managed managed) throw Invalid();
        var firstLength = ValidateSlot(managed.First);
        var secondLength = ValidateSlot(managed.Second);
        var output = new byte[checked(ManagedHeaderBytes + firstLength + secondLength)];
        try
        {
            ManagedMagic.CopyTo(output);
            var offset = WriteSlot(output, 8, managed.First, firstLength);
            offset = WriteSlot(output, offset, managed.Second, secondLength);
            if (offset != output.Length) throw Invalid();
            return output; // The original conditional encoder owns/clears it.
        }
        catch { CryptographicOperations.ZeroMemory(output); throw; }
    }

    public static ComposerPreservedInputArchive Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length >= 8 && payload[..8].SequenceEqual(LegacyMagic))
            return new ComposerPreservedInputArchive.Legacy(ComposerPreservedPairWire.Decode(payload));
        if (payload.Length < ManagedHeaderBytes || payload.Length > MaximumManagedPayloadBytes ||
            !payload[..8].SequenceEqual(ManagedMagic)) throw Invalid();
        var offset = 8;
        var first = ReadSlot(payload, ref offset);
        var second = ReadSlot(payload, ref offset);
        if (offset != payload.Length) throw Invalid();
        return new ComposerPreservedInputArchive.Managed(first, second);
    }

    public static string ComputeSha256(ComposerPreservedInputArchive archive)
    {
        var bytes = Encode(archive);
        try { return ComputeSha256(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static string ComputeSha256(ReadOnlySpan<byte> bytes)
    {
        var hash = SHA256.HashData(bytes);
        try { return Convert.ToHexString(hash).ToLowerInvariant(); }
        finally { CryptographicOperations.ZeroMemory(hash); }
    }

    public static ComposerPreservedInputSlotToken CaptureToken(ComposerPreservedInputArchive.Managed archive, int slot)
    {
        var selected = GetSlot(archive, slot);
        _ = ValidateSlot(selected);
        return new(slot, selected.Generation, selected.SnapshotSha256);
    }

    public static ComposerPreservedInputSlot GetSlot(ComposerPreservedInputArchive.Managed archive, int slot)
    {
        ArgumentNullException.ThrowIfNull(archive);
        return slot switch { 0 => archive.First, 1 => archive.Second, _ => throw Invalid() };
    }

    public static bool Matches(ComposerPreservedInputArchive.Managed archive, ComposerPreservedInputSlotToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var selected = GetSlot(archive, token.Slot);
        // The actual chosen action separately requires Active or Retired; this
        // token also binds the explicitly available slot used by KeepCurrent.
        return selected.Generation == token.Generation &&
            string.Equals(selected.SnapshotSha256, token.SnapshotSha256, StringComparison.Ordinal);
    }

    private static int ValidateSlot(ComposerPreservedInputSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (slot.Generation <= 0 || !ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(slot.ContentSchemaVersion) ||
            !ComposerPreservedInputContract.IsLowerHex(slot.SnapshotSha256, 64)) throw Invalid();
        if (slot.State == ComposerPreservedInputSlotState.Retired)
        {
            if (slot.Snapshot is not null) throw Invalid();
            return 0;
        }
        if (slot.State != ComposerPreservedInputSlotState.Active || slot.Snapshot is null) throw Invalid();
        var length = Utf8.GetByteCount(slot.Snapshot);
        if (length <= 0 || length > ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes) throw Invalid();
        return length;
    }

    private static int WriteSlot(byte[] output, int offset, ComposerPreservedInputSlot slot, int payloadLength)
    {
        var header = output.AsSpan(offset, SlotHeaderBytes);
        header[0] = (byte)slot.State;
        BinaryPrimitives.WriteInt64LittleEndian(header[1..], slot.Generation);
        BinaryPrimitives.WriteInt32LittleEndian(header[9..], slot.ContentSchemaVersion);
        var digest = Convert.FromHexString(slot.SnapshotSha256);
        try { digest.CopyTo(header[13..45]); }
        finally { CryptographicOperations.ZeroMemory(digest); }
        BinaryPrimitives.WriteInt32LittleEndian(header[45..], payloadLength);
        var next = checked(offset + SlotHeaderBytes);
        if (payloadLength > 0)
        {
            Utf8.GetBytes(slot.Snapshot!.AsSpan(), output.AsSpan(next, payloadLength));
            RequireDigest(output.AsSpan(next, payloadLength), slot.SnapshotSha256);
        }
        return checked(next + payloadLength);
    }

    private static ComposerPreservedInputSlot ReadSlot(ReadOnlySpan<byte> payload, ref int offset)
    {
        if (offset < 0 || offset > payload.Length - SlotHeaderBytes) throw Invalid();
        var header = payload.Slice(offset, SlotHeaderBytes);
        var state = (ComposerPreservedInputSlotState)header[0];
        var generation = BinaryPrimitives.ReadInt64LittleEndian(header[1..]);
        var contentVersion = BinaryPrimitives.ReadInt32LittleEndian(header[9..]);
        var digest = Convert.ToHexString(header[13..45]).ToLowerInvariant();
        var length = BinaryPrimitives.ReadInt32LittleEndian(header[45..]);
        offset = checked(offset + SlotHeaderBytes);
        if (generation <= 0 || !ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(contentVersion) ||
            length < 0 || length > ComposerPreservedInputContract.MaximumUnpreparedSnapshotUtf8Bytes ||
            length > payload.Length - offset) throw Invalid();
        string? snapshot = null;
        if (state == ComposerPreservedInputSlotState.Active)
        {
            if (length == 0) throw Invalid();
            var bytes = payload.Slice(offset, length);
            RequireDigest(bytes, digest);
            snapshot = Utf8.GetString(bytes);
        }
        else if (state != ComposerPreservedInputSlotState.Retired || length != 0) throw Invalid();
        offset = checked(offset + length);
        return new(generation, state, contentVersion, digest, snapshot);
    }

    private static void RequireDigest(ReadOnlySpan<byte> payload, string expected)
    {
        if (!string.Equals(ComputeSha256(payload), expected, StringComparison.Ordinal)) throw Invalid();
    }

    private static InvalidDataException Invalid() => ComposerPreservedInputContract.Invalid();
}
