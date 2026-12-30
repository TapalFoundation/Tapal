using System.Buffers.Binary;
using System.Text;

namespace Tapal.Platform;

// Pure private record encoding. A field, header or ordinal is inert data; only
// the genuine retained source wrapper and its registered ingress can append.
internal static class ProfileExportPrivateContextFrame
{
    internal const int HeaderBytes = 160, DescriptorBytes = 24;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal readonly record struct Field(byte Kind, byte Presence, byte Encoding,
        long Numeric, string? Text, ReadOnlyMemory<byte> Borrowed)
    {
        internal int Length => Text is null ? Borrowed.Length : Utf8.GetByteCount(Text);
        internal static Field TextValue(string? actual, byte observedPresence, byte encoding = 1) =>
            new(observedPresence is 0 or 1 ? (byte)0 : (byte)3, observedPresence,
                observedPresence is 0 or 1 ? (byte)0 : encoding, 0, actual, default);
        internal static Field RawText(ReadOnlyMemory<byte> actual, byte presence, byte encoding) =>
            new(presence == 1 ? (byte)0 : (byte)3, presence, presence == 1 ? (byte)0 : encoding, 0, null, actual);
        internal static Field NativeComponents(ReadOnlyMemory<byte> actual) => new(7, 3, 0, 0, null, actual);
        internal static Field Integer(long actual, byte presence = 3) =>
            new(presence is 0 or 1 ? (byte)0 : (byte)1, presence, 0, presence is 0 or 1 ? 0 : actual, null, default);
    }
    internal static int Measure(ReadOnlySpan<Field> fields)
    {
        if (fields.Length > 16) throw new InvalidDataException("The private context field count is unsupported.");
        var length = checked(HeaderBytes + DescriptorBytes * fields.Length);
        foreach (var field in fields) length = checked(length + field.Length);
        return length;
    }
    internal static void Begin(Span<byte> destination, ushort kind, int fieldCount, long actualFactOrdinal,
        long sourceNamespace, uint sourceRole)
    {
        destination.Clear(); "TPPCTX01"u8.CopyTo(destination);
        U16(destination, 8, 1); U16(destination, 10, kind); I64(destination, 16, destination.Length);
        I64(destination, 24, actualFactOrdinal); I64(destination, 48, sourceNamespace); U32(destination, 56, sourceRole);
        I32(destination, 60, -1); I32(destination, 64, -1); I32(destination, 68, -1);
        I64(destination, 72, -1); I64(destination, 80, -1); I64(destination, 88, -1);
        I32(destination, 96, -1); I64(destination, 104, -1);
        I64(destination, 112, -1); I64(destination, 120, -1); I64(destination, 128, -1);
        U32(destination, 136, checked((uint)fieldCount));
    }
    internal static void BindSql(Span<byte> destination, int sourceSlot, int catalog,
        int tableOrdinal, long actualRowOrdinal, long? actualSourceRowId)
    {
        I32(destination, 60, sourceSlot); I32(destination, 64, catalog); I32(destination, 68, tableOrdinal);
        I64(destination, 72, actualRowOrdinal);
        // The explicit flag admits the complete signed Int64 row ID, including -1.
        U32(destination, 12, actualSourceRowId.HasValue ? 1u : 0u);
        I64(destination, 80, actualSourceRowId ?? -1);
    }
    internal static void BindOccurrence(Span<byte> destination, long actualClosedOccurrenceOffset)
    {
        if (actualClosedOccurrenceOffset < 0) throw new InvalidDataException("The actual closed occurrence offset is invalid.");
        U32(destination, 12, BinaryPrimitives.ReadUInt32LittleEndian(destination[12..]) | 2u);
        I64(destination, 88, actualClosedOccurrenceOffset);
    }
    internal static void BindDocument(Span<byte> destination, int sourceOrdinal,
        PhotoContextDocumentRole role, long arrayOrdinal, bool principalOfTerminal)
    {
        I32(destination, 96, sourceOrdinal); U32(destination, 100, (uint)role); I64(destination, 104, arrayOrdinal);
        if (principalOfTerminal) U32(destination, 12, 32);
    }
    internal static void WriteFields(Span<byte> destination, ReadOnlySpan<Field> fields)
    {
        if (destination.Length != Measure(fields)) throw new InvalidDataException("The private context destination is incomplete.");
        var at = checked(HeaderBytes + DescriptorBytes * fields.Length);
        for (var index = 0; index < fields.Length; index++)
        {
            var field = fields[index]; var descriptor = destination.Slice(HeaderBytes + index * DescriptorBytes, DescriptorBytes);
            U16(descriptor, 0, checked((ushort)index)); descriptor[2] = field.Kind;
            descriptor[3] = field.Presence; descriptor[4] = field.Encoding;
            I64(descriptor, 8, field.Numeric); I64(descriptor, 16, field.Length);
            if (field.Text is { } text)
            {
                var wrote = Utf8.GetBytes(text, destination.Slice(at, field.Length));
                if (wrote != field.Length) throw new InvalidDataException("The private context text copy is incomplete.");
            }
            else field.Borrowed.Span.CopyTo(destination.Slice(at, field.Length));
            at = checked(at + field.Length);
        }
        if (at != destination.Length) throw new InvalidDataException("The private context frame has trailing bytes.");
    }
    private static void U16(Span<byte> b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b[o..], v);
    private static void U32(Span<byte> b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b[o..], v);
    private static void I32(Span<byte> b, int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(b[o..], v);
    private static void I64(Span<byte> b, int o, long v) => BinaryPrimitives.WriteInt64LittleEndian(b[o..], v);
}
