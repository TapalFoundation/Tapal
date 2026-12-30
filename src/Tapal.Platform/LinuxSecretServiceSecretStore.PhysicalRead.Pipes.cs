using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

public sealed partial class LinuxSecretServiceSecretStore
{
    private sealed partial class SelectedReadGroup
    {
        // The wire token belongs to one actual completed private pipe producer.
        // Its text was decoded at the original read boundaries, before this
        // caller uses the result. A final-buffer BOM scan changes those rules.
        private static string DecodeOrdinaryPipe(byte[] wire)
        {
            for (var frame = currentProducer.Value; frame is not null; frame = frame.Previous)
            {
                if (!frame.Active) continue;
                if (frame.Group.stdout.OwnsOrdinaryWire(wire)) return frame.Group.stdout.OrdinaryText;
                if (frame.Group.stderr.OwnsOrdinaryWire(wire)) return frame.Group.stderr.OrdinaryText;
            }
            throw new InvalidOperationException("The actual Linux pipe text producer is unavailable.");
        }

        private sealed class OwnedBytes(SelectedReadGroup group) : PhysicalResource(group)
        {
            internal byte[]? Value;
            internal void Allocate(int length)
            { OriginalGroup.actualOperation!.ReserveMutableByteDestination(length); Value = new byte[length]; }
            protected override Task CloseResourcesAsync()
            {
                if (Value is not null) { CryptographicOperations.ZeroMemory(Value); Value = null; }
                return Task.CompletedTask;
            }
        }

        private sealed class OwnedCharacters(SelectedReadGroup group) : PhysicalResource(group)
        {
            internal char[]? Value;
            internal void Allocate(int length)
            { OriginalGroup.actualOperation!.ReserveMutableCharacterDestination(length); Value = new char[length]; }
            protected override Task CloseResourcesAsync()
            {
                if (Value is not null)
                {
                    CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Value.AsSpan()));
                    Value = null;
                }
                return Task.CompletedTask;
            }
        }

        private sealed class OwnedDecoder(SelectedReadGroup group) : PhysicalResource(group)
        {
            internal Decoder? Value;
            internal void Create(Encoding encoding)
            { OriginalGroup.actualOperation!.ReserveMutableControls(2048, 32); Value = encoding.GetDecoder(); }
            protected override Task CloseResourcesAsync()
            {
                Value?.Reset();
                Value = null;
                return Task.CompletedTask;
            }
        }

        // Same read/detect/decode ordering as the actual default StreamReader,
        // with finite actual owners for every produced temporary buffer/state.
        private sealed class OrdinaryPipeDecoder : PhysicalResource
        {
            private readonly SelectedReadGroup group;
            private readonly OwnedCharacters characters;
            private OwnedCharacters output;
            private OwnedCharacters? previousOutput;
            private OwnedCharacters? candidateOutput;
            private OwnedDecoder decoder;
            private OwnedDecoder? previousDecoder;
            private OwnedDecoder? candidateDecoder;
            private Encoding? encoding;
            private byte[]? preamble;
            private bool checkPreamble;
            private bool detectEncoding = true;
            private int bytePosition;
            private int byteLength;
            private int characterCount;
            private int maxCharacters;
            private int written;
            private string? result;
            internal int CharacterCount => written;
            internal void CopyActualMutableOutput(PlatformSecretReadOperation actual)
            {
                if (!ReferenceEquals(group.actualOperation, actual) || !actual.HasMutableCompletion || result is null)
                    throw new InvalidOperationException("The actual Linux mutable text output is unavailable.");
                actual.AppendMutableSecretCharacters(output.Value.AsSpan(0, written));
                actual.CompleteCollectedMutableSecret();
            }
            internal string Result => result ?? throw new InvalidOperationException("The actual Linux text output is unavailable.");

            internal OrdinaryPipeDecoder(SelectedReadGroup group) : base(group)
            {
                this.group = group;
                characters = new(group);
                output = new(group);
                decoder = new(group);
            }

            internal void Initialize(Encoding initialEncoding, int byteCapacity)
            {
                if (encoding is not null) throw new InvalidOperationException("The actual Linux decoder is already initialized.");
                encoding = initialEncoding;
                decoder.Create(initialEncoding);
                maxCharacters = initialEncoding.GetMaxCharCount(byteCapacity);
                characters.Allocate(maxCharacters);
                group.actualOperation!.ReserveMutableByteDestination(initialEncoding.Preamble.Length);
                preamble = initialEncoding.GetPreamble();
                checkPreamble = preamble.Length > 0 && preamble.Length <= byteCapacity;
            }

            internal async Task<int> ReadBufferAsync(NativePipe source, byte[] bytes, CancellationToken token)
            {
                characterCount = 0;
                if (!checkPreamble) byteLength = 0;
                var eof = false;
                do
                {
                    if (checkPreamble)
                    {
                        var count = await source.ReadAsync(bytes, bytePosition, bytes.Length - bytePosition, token).ConfigureAwait(false);
                        if (count == 0) { eof = true; break; }
                        byteLength += count;
                    }
                    else
                    {
                        byteLength = await source.ReadAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
                        if (byteLength == 0) { eof = true; break; }
                    }
                    if (CheckPreamble(bytes)) continue;
                    if (detectEncoding && byteLength >= 2)
                        await DetectEncodingAsync(bytes).ConfigureAwait(false);
                    characterCount = decoder.Value!.GetChars(bytes, 0, byteLength, characters.Value!, 0, flush: false);
                } while (characterCount == 0);
                if (eof)
                {
                    // A partial configured preamble remains real input at EOF;
                    // otherwise the decoder flushes its previous partial scalar.
                    characterCount = decoder.Value!.GetChars(bytes, 0, byteLength, characters.Value!, 0, flush: true);
                    bytePosition = byteLength = 0;
                }
                return characterCount;
            }

            private bool CheckPreamble(byte[] bytes)
            {
                if (!checkPreamble) return false;
                var expected = preamble!;
                var count = Math.Min(byteLength, expected.Length);
                for (var index = bytePosition; index < count; index++)
                    if (bytes[index] != expected[index])
                    {
                        bytePosition = 0;
                        checkPreamble = false;
                        return false;
                    }
                bytePosition = count;
                if (bytePosition == expected.Length)
                {
                    Compress(bytes, expected.Length);
                    bytePosition = 0;
                    checkPreamble = false;
                    detectEncoding = false;
                }
                return checkPreamble;
            }

            private async Task DetectEncodingAsync(byte[] bytes)
            {
                detectEncoding = false;
                Encoding? selected = null;
                var first = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes);
                if (first == 0xfffe)
                {
                    selected = Encoding.BigEndianUnicode;
                    Compress(bytes, 2);
                }
                else if (first == 0xfeff)
                {
                    // The first actual read decides UTF16 if it has fewer than
                    // four bytes, even if the later full wire begins UTF32 BOM.
                    if (byteLength < 4 || bytes[2] != 0 || bytes[3] != 0)
                    {
                        selected = Encoding.Unicode;
                        Compress(bytes, 2);
                    }
                    else
                    {
                        selected = Encoding.UTF32;
                        Compress(bytes, 4);
                    }
                }
                else if (byteLength >= 3 && first == 0xbbef && bytes[2] == 0xbf)
                {
                    selected = Encoding.UTF8;
                    Compress(bytes, 3);
                }
                else if (byteLength >= 4 && first == 0 && bytes[2] == 0xfe && bytes[3] == 0xff)
                {
                    group.actualOperation!.ReserveMutableControls(2048, 32);
                    selected = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
                    Compress(bytes, 4);
                }
                else if (byteLength == 2) detectEncoding = true;
                if (selected is null) return;
                encoding = selected;
                // Reserve the real replacement state before its pure factory.
                // A failed old state reset cannot be retried into confirmation.
                group.actualOperation!.ReserveMutableControls(2048, 32);
                candidateDecoder = new(group);
                candidateDecoder.Create(selected);
                previousDecoder = decoder;
                decoder = candidateDecoder;
                candidateDecoder = null;
                await previousDecoder.RetireAsync().ConfigureAwait(false);
                previousDecoder = null;
                var count = selected.GetMaxCharCount(bytes.Length);
                // Default Linux UTF8 reserves 4097 characters for 4096 bytes; each of
                // the original detected UTF8/16/32 alternatives fits that array.
                if (count > maxCharacters && count > characters.Value!.Length)
                    throw new InvalidOperationException("The actual Linux default decoder buffer is unavailable.");
                maxCharacters = count;
            }

            private void Compress(byte[] bytes, int count)
            {
                bytes.AsSpan(count, byteLength - count).CopyTo(bytes);
                byteLength -= count;
            }

            internal async Task AppendCharactersAsync()
            {
                var required = checked(written + characterCount);
                var actual = output.Value;
                if (actual is null || actual.Length < required)
                {
                    group.actualOperation!.ReserveMutableControls(2048, 32);
                    candidateOutput = new(group);
                    var capacity = Math.Max(required, 256);
                    if (actual is not null)
                        capacity = (int)Math.Max(capacity, Math.Min((long)actual.Length * 2, Array.MaxLength));
                    candidateOutput.Allocate(capacity);
                    Exception? first = null;
                    try { actual.AsSpan(0, written).CopyTo(candidateOutput.Value); }
                    catch (Exception error) { first = error; }
                    if (first is not null)
                    {
                        try { await candidateOutput.RetireAsync().ConfigureAwait(false); } catch (Exception) { }
                        ExceptionDispatchInfo.Capture(first).Throw();
                    }
                    previousOutput = output;
                    output = candidateOutput;
                    candidateOutput = null;
                    await previousOutput.RetireAsync().ConfigureAwait(false);
                    previousOutput = null;
                }
                characters.Value.AsSpan(0, characterCount).CopyTo(output.Value!.AsSpan(written));
                written = required;
            }

            internal void ProduceText() => result = written == 0 ? string.Empty
                : group.actualOperation!.HasMutableCompletion ? "present" : new string(output.Value!, 0, written);

            protected override async Task CloseResourcesAsync()
            {
                Exception? first = null;
                try { await decoder.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (previousDecoder is not null)
                    try { await previousDecoder.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (candidateDecoder is not null)
                    try { await candidateDecoder.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await characters.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await output.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (previousOutput is not null)
                    try { await previousOutput.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (candidateOutput is not null)
                    try { await candidateOutput.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                encoding = null;
                preamble = null;
                result = null;
            }
        }

        private sealed class PhysicalPipe : PhysicalResource
        {
            private readonly object readGate = new();
            private readonly SelectedReadGroup group;
            private readonly TaskCompletionSource<bool> requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly ProducerFrame readFrame;
            private readonly OwnedBytes scratch;
            private readonly OwnedBytes returned;
            private readonly OrdinaryPipeDecoder ordinary;
            private readonly NativePipe native;
            private OwnedBytes current;
            private OwnedBytes? previous;
            private OwnedBytes? candidate;
            private int? maximumBytes;
            private CancellationToken token;
            private bool readStarted;
            private int length;
            private Exception? readFrameRetirementFailure;
            private Exception? readBodyFailure;
            private ValueTask actualSourceRetirement;
            internal StreamReader? Reader;
            internal Stream? Source;
            internal Task ReadProducer { get; }
            internal byte[] Bytes => returned.Value ?? Array.Empty<byte>();
            internal int Length => length;

            internal PhysicalPipe(SelectedReadGroup group) : base(group)
            {
                this.group = group;
                readFrame = new(this, group, null);
                scratch = new(group);
                returned = new(group);
                current = new(group);
                ordinary = new(group);
                native = new(group);
                // The actual producer exists before a reader, pipe, array or
                // stream factory can be reached. Unused producers settle empty.
                ReadProducer = ReadWhenRequestedAsync(requested.Task);
            }

            internal void Begin(int? maximumBytes, CancellationToken token)
            {
                lock (readGate)
                {
                    if (readStarted) throw new InvalidOperationException("The actual Linux secret pipe read is already admitted.");
                    this.maximumBytes = maximumBytes;
                    this.token = token;
                    readFrame.Previous = currentProducer.Value;
                    readStarted = true;
                }
                requested.TrySetResult(true);
            }

            private async Task ReadWhenRequestedAsync(Task<bool> requested)
            {
                Exception? first = null;
                try
                {
                    if (!await requested.ConfigureAwait(false)) return;
                    currentProducer.Value = readFrame;
                    readFrame.Active = true;
                    scratch.Allocate(4 * 1024);
                    native.Initialize(Source!, scratch.Value!, token);
                    if (maximumBytes is null)
                    {
                        await ReadOrdinaryAsync(scratch.Value!).ConfigureAwait(false);
                        return;
                    }
                    while (true)
                    {
                        var chunk = scratch.Value!;
                        var countLimit = maximumBytes is int bound
                            ? Math.Min(chunk.Length, checked(bound - length + 1)) : chunk.Length;
                        var count = await native.ReadAsync(chunk, 0, countLimit, token).ConfigureAwait(false);
                        if (count == 0)
                        {
                            returned.Allocate(length);
                            current.Value.AsSpan(0, length).CopyTo(returned.Value);
                            break;
                        }
                        if (maximumBytes is int maximum && count > maximum - length)
                            throw RegistryToolLimitFailure();
                        var required = checked(length + count);
                        await EnsureCapacityAsync(required).ConfigureAwait(false);
                        chunk.AsSpan(0, count).CopyTo(current.Value!.AsSpan(length));
                        length = required;
                    }
                }
                catch (Exception error)
                {
                    first = error;
                    lock (readGate) readBodyFailure ??= error;
                }
                finally
                {
                    readFrame.Active = false;
                    try { currentProducer.Value = readFrame.Previous; }
                    catch (Exception error)
                    {
                        lock (readGate) readFrameRetirementFailure ??= error;
                        first ??= error;
                    }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }

            internal bool OwnsOrdinaryWire(byte[] wire) => maximumBytes is null &&
                ReadProducer.IsCompletedSuccessfully && ReferenceEquals(returned.Value, wire);
            internal string OrdinaryText => ordinary.Result;
            internal int OrdinaryCharacterCount => ordinary.CharacterCount;
            internal void CopyActualMutableOutput(PlatformSecretReadOperation actual)
            {
                if (maximumBytes is not null || !ReadProducer.IsCompletedSuccessfully ||
                    !ReferenceEquals(group.stdout, this))
                    throw new InvalidOperationException("The actual Linux mutable stdout producer is unavailable.");
                ordinary.CopyActualMutableOutput(actual);
            }

            private async Task ReadOrdinaryAsync(byte[] bytes)
            {
                // Process creates this actual reader with its default encoding,
                // detection enabled and a 4096-byte buffer. Preserve its preamble
                // and per-read detection before decoding through owned state.
                ordinary.Initialize(Reader!.CurrentEncoding, bytes.Length);
                while (await ordinary.ReadBufferAsync(native, bytes, token).ConfigureAwait(false) != 0)
                    await ordinary.AppendCharactersAsync().ConfigureAwait(false);
                ordinary.ProduceText();
                // Ordinary callers receive immutable text. A privately held
                // empty wire token transports only this exact producer identity.
                returned.Allocate(0);
            }

            private async Task EnsureCapacityAsync(int required)
            {
                var actual = current.Value;
                if (actual is not null && actual.Length >= required) return;
                // At most current/candidate/previous real arrays are live. Each
                // new memory-only owner and its close task precedes allocation.
                group.actualOperation!.ReserveMutableControls(2048, 32);
                candidate = new(group);
                var capacity = Math.Max(required, 256);
                if (actual is not null)
                {
                    var doubled = (long)actual.Length * 2;
                    capacity = (int)Math.Max(capacity, Math.Min(doubled, Array.MaxLength));
                }
                candidate.Allocate(capacity);
                try { actual.AsSpan(0, length).CopyTo(candidate.Value); }
                catch (Exception first)
                {
                    lock (readGate) readBodyFailure ??= first;
                    // Cached candidate zero B remains on the exact owner; it
                    // cannot replace the earlier copy A or lose this array.
                    try { await candidate.RetireAsync().ConfigureAwait(false); } catch (Exception) { }
                    ExceptionDispatchInfo.Capture(first).Throw();
                    throw;
                }
                previous = current;
                current = candidate;
                candidate = null;
                await previous.RetireAsync().ConfigureAwait(false);
                previous = null;
            }

            protected override async Task CloseResourcesAsync()
            {
                Exception? first = null;
                lock (readGate)
                {
                    if (!readStarted) requested.TrySetResult(false);
                }
                // The real child actor settles every admitted native request,
                // joins its Thread/callbacks and releases its pins/borrow before
                // the SDK Source or the producer's scratch can be retired.
                try { await native.RetireAsync().ConfigureAwait(false); }
                catch (Exception error) { first = error; }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                // Historical read A is not physical B. Joining the real parent
                // task also closes its actual decoder/copy/frame body.
                try { await ReadProducer.ConfigureAwait(false); } catch (Exception) { }
                lock (readGate) first = readFrameRetirementFailure;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                if (Source is null && Reader is not null)
                    first = new InvalidOperationException("The actual Linux secret redirected stream ownership is unconfirmed.");
                else if (Source is not null)
                {
                    try
                    {
                        // Store the exact returned SDK awaitable before its
                        // actual join; never call Dispose again after a fault.
                        actualSourceRetirement = Source.DisposeAsync();
                        await actualSourceRetirement.ConfigureAwait(false);
                    }
                    catch (Exception error) { first = error; }
                }
                if (first is null)
                {
                    try { Reader?.Dispose(); } catch (Exception error) { first = error; }
                }
                // All byte/decoder producers and native borrowers are joined.
                // Attempt every genuine independent memory retirement even if
                // the SDK Source has reported an uncertain close.
                try { await ordinary.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await scratch.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await returned.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await current.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (previous is not null)
                    try { await previous.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (candidate is not null)
                    try { await candidate.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                Reader = null;
                Source = null;
            }
        }
    }
}
