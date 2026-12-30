using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Buffers;
using Innvt.Framework.Core.Buffers;

namespace Tapal.App.Services;

// Inert wire prerequisite. This checks finite JSON syntax and canonical scalar
// encoding; it does not bind registry records or grant credential authority.
internal static class AccountCredentialRegistryV1RawCodec
{
    internal const int MaximumPayloadBytes = 16 * 1024 * 1024;
    private const int MaximumDepth = 12;
    private const int MaximumTokens = 250_000;
    private const int MaximumObjectMembers = 32;
    private const int MaximumRecords = 16_384;
    private const int MaximumMemberNameBytes = 512;
    private const int MaximumDecodedStringBytes = 16_384;

    private sealed class Container(bool isObject, bool isRecordsArray)
    {
        internal bool IsObject { get; } = isObject;
        internal bool IsRecordsArray { get; } = isRecordsArray;
        internal HashSet<string>? Names { get; } =
            isObject ? new(StringComparer.Ordinal) : null;
        internal HashSet<string>? FoldedNames { get; } =
            isObject ? new(StringComparer.Ordinal) : null;
        internal int Count;
        internal bool ExpectsValue;
        internal string? PendingName;
    }

    // A future typed parser must additionally require every field/type, exact
    // member order, sorted records, state grammar and semantic size bound.
    internal static void RequireBoundedCanonicalLexicalPayload(ReadOnlyMemory<byte> payload) =>
        RequireBoundedCanonicalLexicalPayloadCore(payload, forObservation: false);

    internal static void RequireBoundedCanonicalLexicalPayloadForObservation(ReadOnlyMemory<byte> payload) =>
        RequireBoundedCanonicalLexicalPayloadCore(payload, forObservation: true);

    private static void RequireBoundedCanonicalLexicalPayloadCore(
        ReadOnlyMemory<byte> payload, bool forObservation)
    {
        if (payload.Length == 0 || payload.Length > MaximumPayloadBytes ||
            payload.Span.StartsWith<byte>([0xef, 0xbb, 0xbf]))
            throw Unsupported();

        var reader = new Utf8JsonReader(payload.Span,
            new JsonReaderOptions
            {
                MaxDepth = MaximumDepth,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
        var writer = forObservation
            ? RegistryV1CanonicalUtf8Writer.CreateFixedCapacity()
            : new RegistryV1CanonicalUtf8Writer();
        Exception? bodyFailure = null;
        try
        {
            var containers = new Stack<Container>();
            var tokens = 0;
            var rootStarted = false;

            while (reader.Read())
            {
                if (++tokens > MaximumTokens)
                    throw Unsupported();

                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        BeginValue(JsonTokenType.StartObject);
                        writer.WriteByte((byte)'{');
                        containers.Push(new Container(isObject: true, isRecordsArray: false));
                        break;
                    case JsonTokenType.EndObject:
                        if (containers.Count == 0 || !containers.Peek().IsObject ||
                            containers.Peek().ExpectsValue)
                            throw Unsupported();
                        containers.Pop();
                        writer.WriteByte((byte)'}');
                        break;
                    case JsonTokenType.StartArray:
                        var recordsArray = containers.Count == 1 &&
                            containers.Peek().IsObject &&
                            string.Equals(containers.Peek().PendingName, "records", StringComparison.Ordinal);
                        BeginValue(JsonTokenType.StartArray);
                        writer.WriteByte((byte)'[');
                        containers.Push(new Container(isObject: false, isRecordsArray: recordsArray));
                        break;
                    case JsonTokenType.EndArray:
                        if (containers.Count == 0 || containers.Peek().IsObject)
                            throw Unsupported();
                        containers.Pop();
                        writer.WriteByte((byte)']');
                        break;
                    case JsonTokenType.PropertyName:
                        if (containers.Count == 0 || !containers.Peek().IsObject)
                            throw Unsupported();
                        var owner = containers.Peek();
                        if (owner.ExpectsValue || ++owner.Count > MaximumObjectMembers)
                            throw Unsupported();
                        var name = DecodeString(reader.ValueSpan, MaximumMemberNameBytes);
                        if (!owner.Names!.Add(name) || !owner.FoldedNames!.Add(FoldAscii(name)))
                            throw Unsupported();
                        if (owner.Count > 1) writer.WriteByte((byte)',');
                        writer.WriteString(name);
                        writer.WriteByte((byte)':');
                        owner.PendingName = name;
                        owner.ExpectsValue = true;
                        break;
                    case JsonTokenType.String:
                        BeginValue(JsonTokenType.String);
                        writer.WriteString(DecodeString(reader.ValueSpan, MaximumDecodedStringBytes));
                        break;
                    case JsonTokenType.Number:
                        BeginValue(JsonTokenType.Number);
                        if (!reader.TryGetUInt64(out var number))
                            throw Unsupported();
                        writer.WriteUInt64(number);
                        break;
                    case JsonTokenType.True:
                        BeginValue(JsonTokenType.True);
                        writer.WriteRaw("true"u8);
                        break;
                    case JsonTokenType.False:
                        BeginValue(JsonTokenType.False);
                        writer.WriteRaw("false"u8);
                        break;
                    case JsonTokenType.Null:
                        BeginValue(JsonTokenType.Null);
                        writer.WriteRaw("null"u8);
                        break;
                    default:
                        throw Unsupported();
                }
            }

            if (!rootStarted || containers.Count != 0 ||
                reader.BytesConsumed != payload.Length ||
                !(forObservation ? writer.WrittenEquals(payload.Span) :
                    writer.WrittenSpan.SequenceEqual(payload.Span)))
                throw Unsupported();

            void BeginValue(JsonTokenType token)
            {
                if (containers.Count == 0)
                {
                    if (rootStarted || token != JsonTokenType.StartObject)
                        throw Unsupported();
                    rootStarted = true;
                    return;
                }

                var parent = containers.Peek();
                if (parent.IsObject)
                {
                    if (!parent.ExpectsValue || parent.PendingName is null)
                        throw Unsupported();
                    parent.ExpectsValue = false;
                    parent.PendingName = null;
                    return;
                }

                if (++parent.Count > MaximumTokens ||
                    (parent.IsRecordsArray && parent.Count > MaximumRecords))
                    throw Unsupported();
                if (parent.Count > 1)
                    writer.WriteByte((byte)',');
            }
        }
        catch (Exception error)
        {
            bodyFailure = error;
            throw;
        }
        finally
        {
            if (forObservation) writer.RetireFixedCapacity(bodyFailure);
        }
    }

    private static string DecodeString(ReadOnlySpan<byte> raw, int maximumUtf8Bytes)
    {
        var result = new StringBuilder();
        var decodedBytes = 0;
        for (var index = 0; index < raw.Length;)
        {
            Rune rune;
            if (raw[index] == (byte)'\\')
            {
                if (++index >= raw.Length)
                    throw Unsupported();
                var escape = raw[index++];
                rune = escape switch
                {
                    (byte)'"' => new Rune('"'),
                    (byte)'\\' => new Rune('\\'),
                    (byte)'/' => new Rune('/'),
                    (byte)'b' => new Rune('\b'),
                    (byte)'f' => new Rune('\f'),
                    (byte)'n' => new Rune('\n'),
                    (byte)'r' => new Rune('\r'),
                    (byte)'t' => new Rune('\t'),
                    (byte)'u' => DecodeEscapedRune(raw, ref index),
                    _ => throw Unsupported()
                };
            }
            else if (raw[index] < 0x20)
            {
                throw Unsupported();
            }
            else if (Rune.DecodeFromUtf8(raw[index..], out rune, out var consumed) ==
                     OperationStatus.Done)
            {
                index += consumed;
            }
            else
            {
                throw Unsupported();
            }

            if (decodedBytes > maximumUtf8Bytes - rune.Utf8SequenceLength)
                throw Unsupported();
            decodedBytes += rune.Utf8SequenceLength;
            result.Append(rune.ToString());
        }
        return result.ToString();
    }

    private static Rune DecodeEscapedRune(ReadOnlySpan<byte> raw, ref int index)
    {
        var first = DecodeHex4(raw, ref index);
        if (first is >= 0xdc00 and <= 0xdfff)
            throw Unsupported();
        if (first is not (>= 0xd800 and <= 0xdbff))
            return new Rune(first);

        if (index + 6 > raw.Length || raw[index++] != (byte)'\\' ||
            raw[index++] != (byte)'u')
            throw Unsupported();
        var second = DecodeHex4(raw, ref index);
        if (second is not (>= 0xdc00 and <= 0xdfff))
            throw Unsupported();
        return new Rune(0x10000 + ((first - 0xd800) << 10) + second - 0xdc00);
    }

    private static int DecodeHex4(ReadOnlySpan<byte> raw, ref int index)
    {
        if (index > raw.Length - 4)
            throw Unsupported();
        var value = 0;
        for (var end = index + 4; index < end; index++)
        {
            var digit = raw[index];
            var part = digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - (byte)'0',
                >= (byte)'a' and <= (byte)'f' => digit - (byte)'a' + 10,
                >= (byte)'A' and <= (byte)'F' => digit - (byte)'A' + 10,
                _ => -1
            };
            if (part < 0) throw Unsupported();
            value = (value << 4) | part;
        }
        return value;
    }

    private static string FoldAscii(string value)
    {
        var folded = value.ToCharArray();
        for (var index = 0; index < folded.Length; index++)
            if (folded[index] is >= 'A' and <= 'Z')
                folded[index] = (char)(folded[index] + ('a' - 'A'));
        return new string(folded);
    }

    private static InvalidDataException Unsupported() =>
        new("The account-credential registry v1 payload is not bounded canonical JSON.");
}

// Primitive writer only. A future record-aware writer must choose and validate
// the contract's fixed member order, array order and exact state grammar.
internal sealed class RegistryV1CanonicalUtf8Writer
{
    private readonly ArrayBufferWriter<byte>? bytes;
    private readonly IFixedCapacityByteBuffer? fixedBytes;
    private static ReadOnlySpan<byte> Hex => "0123456789abcdef"u8;

    // The reviewed subset entry points retain their original storage route.
    internal RegistryV1CanonicalUtf8Writer() => bytes = new();

    private RegistryV1CanonicalUtf8Writer(int capacity) =>
        fixedBytes = FixedCapacityByteBuffer.Create(capacity);

    internal static RegistryV1CanonicalUtf8Writer CreateFixedCapacity() =>
        new(AccountCredentialRegistryV1RawCodec.MaximumPayloadBytes);

    internal ReadOnlySpan<byte> WrittenSpan => bytes is { } original
        ? original.WrittenSpan
        : throw new InvalidOperationException("The fixed canonical owner does not expose a reusable byte view.");

    private ArrayBufferWriter<byte> GrowingBytes => bytes ??
        throw new InvalidOperationException("The original growing canonical owner is unavailable.");

    internal bool WrittenEquals(ReadOnlySpan<byte> expected) => fixedBytes is { } original
        ? original.WrittenEquals(expected)
        : GrowingBytes.WrittenSpan.SequenceEqual(expected);

    // This synchronous caller owns the full comparison return before clearing.
    // Keep an unconfirmed owner reachable through the actual failure object;
    // neither a null Failure nor a terminal body certifies capacity retirement.
    internal void RetireFixedCapacity(Exception? bodyFailure)
    {
        var original = fixedBytes ??
            throw new InvalidOperationException("A fixed canonical owner is required for retirement.");
        ByteBufferClearReceipt receipt;
        try { receipt = original.ClearOwnedCapacity(); }
        catch (Exception error) { receipt = new(ByteBufferClearStatus.Held, error); }
        if (receipt.Failure is null && receipt.Status is
            ByteBufferClearStatus.Cleared or ByteBufferClearStatus.AlreadyCleared)
            return;
        var retirementFailure = new CanonicalBufferRetirementException(this, receipt);
        if (bodyFailure is not null)
            throw new AggregateException(bodyFailure, retirementFailure);
        throw retirementFailure;
    }

    private sealed class CanonicalBufferRetirementException(
        RegistryV1CanonicalUtf8Writer owner, ByteBufferClearReceipt receipt)
        : InvalidOperationException("The owned canonical byte capacity could not be confirmed cleared.", receipt.Failure)
    {
        internal RegistryV1CanonicalUtf8Writer HeldOwner { get; } = owner;
        internal ByteBufferClearReceipt Receipt { get; } = receipt;
    }

    internal void WriteByte(byte value)
    {
        EnsureSpace(1);
        if (fixedBytes is { } original)
        {
            original.AppendByte(value);
            return;
        }
        var originalBytes = GrowingBytes;
        originalBytes.GetSpan(1)[0] = value;
        originalBytes.Advance(1);
    }

    internal void WriteRaw(ReadOnlySpan<byte> value)
    {
        EnsureSpace(value.Length);
        if (fixedBytes is { } original)
        {
            if (!value.IsEmpty) original.Append(value);
            return;
        }
        var originalBytes = GrowingBytes;
        value.CopyTo(originalBytes.GetSpan(value.Length));
        originalBytes.Advance(value.Length);
    }

    internal void WriteUInt64(ulong value)
    {
        Span<byte> digits = stackalloc byte[20];
        if (!Utf8Formatter.TryFormat(value, digits, out var written))
            throw new InvalidDataException("The account-credential registry number is unsupported.");
        WriteRaw(digits[..written]);
    }

    internal void WriteString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        WriteByte((byte)'"');
        var input = value.AsSpan();
        Span<byte> encoded = stackalloc byte[4];
        for (var index = 0; index < input.Length;)
        {
            if (Rune.DecodeFromUtf16(input[index..], out var rune, out var consumed) !=
                OperationStatus.Done)
                throw new InvalidDataException("The account-credential registry string is not valid Unicode.");
            index += consumed;
            if (rune.Value is '"' or '\\')
            {
                WriteByte((byte)'\\');
                WriteByte((byte)rune.Value);
            }
            else if (rune.Value <= 0x1f)
            {
                WriteByte((byte)'\\');
                WriteByte((byte)'u');
                WriteByte((byte)'0');
                WriteByte((byte)'0');
                WriteByte(Hex[rune.Value >> 4]);
                WriteByte(Hex[rune.Value & 0xf]);
            }
            else
            {
                var written = rune.EncodeToUtf8(encoded);
                WriteRaw(encoded[..written]);
            }
        }
        WriteByte((byte)'"');
    }

    private void EnsureSpace(int count)
    {
        if (count < 0 || (fixedBytes?.WrittenCount ?? GrowingBytes.WrittenCount) >
            AccountCredentialRegistryV1RawCodec.MaximumPayloadBytes - count)
            throw new InvalidDataException("The account-credential registry v1 payload exceeds its size limit.");
    }
}
