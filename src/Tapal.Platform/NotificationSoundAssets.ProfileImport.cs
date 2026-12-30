using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Tapal.Platform;

public static partial class NotificationSoundAssets
{
    public sealed partial class ProfileSoundSource
    {
        // Same finite 256 intents as the genuine Domain ticket budget. Successful
        // physical children retire from this registry; every failed child stays.
        private readonly HashSet<ProfileSoundImport> imports = new(256, ReferenceEqualityComparer.Instance);
        private ProfileSoundImportBinding? importBinding;

        /// <summary>Memory-only composition seam. The configured Data owner must
        /// verify its genuine same-Domain participant before installing this dispatcher.</summary>
        public ProfileSoundImportBinding BindConfiguredImportOwner(object actualOwner,
            Func<Stream, CancellationToken, Task<NotificationSoundImportResult>> actualDispatcher)
        {
            ArgumentNullException.ThrowIfNull(actualOwner); ArgumentNullException.ThrowIfNull(actualDispatcher);
            lock (gate)
            {
                if (close is not null) throw Held();
                if (importBinding is { } old)
                {
                    if (!ReferenceEquals(old.Owner, actualOwner) || !ReferenceEquals(old.Dispatcher, actualDispatcher)) throw Held();
                    return old;
                }
                return importBinding = new(this, actualOwner, actualDispatcher);
            }
        }

        /// <summary>Null only for the original unconfigured route. A bound closed
        /// owner never falls back to the ordinary untracked import.</summary>
        public Task<NotificationSoundImportResult>? TryImportConfiguredAsync(Stream source, CancellationToken token)
        {
            ProfileSoundImportBinding? actual;
            lock (gate) { actual = importBinding; if (actual is not null && close is not null) throw Held(); }
            return actual?.Dispatcher(source, token);
        }

        internal ProfileSoundImport ReserveImport(ProfileSoundImportBinding exact,
            Action<Exception> bodyObserver, Action<Exception> retirementObserver)
        {
            ArgumentNullException.ThrowIfNull(bodyObserver); ArgumentNullException.ThrowIfNull(retirementObserver);
            lock (gate)
            {
                if (!ReferenceEquals(importBinding, exact) || close is not null || imports.Count >= 256) throw Held();
                var actual = new ProfileSoundImport(this, bodyObserver, retirementObserver);
                imports.Add(actual); // Exact blocked producer/close owners before any effects.
                return actual;
            }
        }
        internal void BindSelectionIssuer(ProfileSoundImportBinding binding, object exactOwner,
            Func<object, object, Func<bool>, CancellationToken, ProfileSoundSelection> actualIssuer)
        {
            ArgumentNullException.ThrowIfNull(actualIssuer);
            lock (gate)
            {
                if (close is not null || !ReferenceEquals(importBinding, binding) || !ReferenceEquals(binding.Owner, exactOwner)) throw Held();
                if (binding.SelectionIssuer is not null && !ReferenceEquals(binding.SelectionIssuer, actualIssuer)) throw Held();
                binding.SelectionIssuer = actualIssuer;
            }
        }
        internal ProfileSoundSelection AttachPhysicalSelection(ProfileSoundImportBinding binding, ProfileSoundImport anchor,
            object origin, object main, Func<bool> ownsView,
            Func<ProfileSoundPickerPhysical, CancellationToken, Task<NotificationSoundImportResult>> import,
            Func<Task> closeIssuer, Action<Exception> body, Action<Exception> retirement, CancellationToken token)
        {
            lock (gate)
            {
                if (close is not null || !ReferenceEquals(importBinding, binding) || !ReferenceEquals(anchor.Source, this) || !imports.Contains(anchor)) throw Held();
                var actual = new ProfileSoundSelection(anchor, selectionFactory ?? throw Held(), origin, main, ownsView, import, closeIssuer, body, retirement, token);
                anchor.AttachActualSelection(actual); return actual;
            }
        }
        internal void RequireActualSelection(ProfileSoundImport anchor, ProfileSoundSelection actual)
        { lock (gate) if (!ReferenceEquals(anchor.Source, this) || (!imports.Contains(anchor) && !actual.HasActualCallerProducer()) || !anchor.HasActualSelection(actual)) throw Held(); }
        internal void ConfigureSelectionFactory(ProfileSoundPickerFactory actual)
        { lock (gate) { if (close is not null || selectionFactory is not null) throw Held(); selectionFactory = actual; } }
        internal void RetireConfirmedImport(ProfileSoundImport actual)
        { lock (gate) imports.Remove(actual); }
        private void RequireNotCurrentImportProducer()
        {
            RequireNotCurrentSelectionProducer();
            for (var frame = ProfileSoundImport.active.Value; frame is not null; frame = frame.Parent)
                if (frame.Active && ReferenceEquals(frame.Owner.Source, this)) throw Held();
        }
    }

    /// <summary>Privately issued exact binding, not a serializable permission or
    /// proof of writer coverage. Only the configured Data dispatcher retains it.</summary>
    public sealed class ProfileSoundImportBinding
    {
        private readonly ProfileSoundSource source;
        internal readonly object Owner;
        internal readonly Func<Stream, CancellationToken, Task<NotificationSoundImportResult>> Dispatcher;
        internal Func<object, object, Func<bool>, CancellationToken, ProfileSoundSelection>? SelectionIssuer;
        internal ProfileSoundImportBinding(ProfileSoundSource source, object owner,
            Func<Stream, CancellationToken, Task<NotificationSoundImportResult>> dispatcher)
        { this.source = source; Owner = owner; Dispatcher = dispatcher; }
        public ProfileSoundImport ReservePhysicalImport(Action<Exception> bodyObserver, Action<Exception> retirementObserver) =>
            source.ReserveImport(this, bodyObserver, retirementObserver);
        public void BindSelectionIssuer(object exactOwner,
            Func<object, object, Func<bool>, CancellationToken, ProfileSoundSelection> actualIssuer) =>
            source.BindSelectionIssuer(this, exactOwner, actualIssuer);
        public ProfileSoundSelection AttachPhysicalSelection(ProfileSoundImport exactAnchor, object origin, object main,
            Func<bool> ownsView, Func<ProfileSoundPickerPhysical, CancellationToken, Task<NotificationSoundImportResult>> import,
            Func<Task> closeIssuer, Action<Exception> body, Action<Exception> retirement, CancellationToken token) =>
            source.AttachPhysicalSelection(this, exactAnchor, origin, main, ownsView, import, closeIssuer, body, retirement, token);

    }

    /// <summary>One actual selected publication child. The Data dispatcher retains
    /// it in its genuine writer loan before Run. It never closes that writer,
    /// Source, Domain, caller-owned stream or any encompassing output owner.</summary>
    public sealed class ProfileSoundImport : IAsyncDisposable
    {
        internal readonly ProfileSoundSource Source;
        private readonly object gate = new();
        private readonly Action<Exception> observeBody, observeRetirement;
        internal static readonly AsyncLocal<ImportFrame?> active = new();
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeProducer;
        private Task<NotificationSoundImportResult>? producer;
        private Stream? inputSource;
        private Task<int>? actualInputRead;
        private ValueTask<int> actualInputValue;
        private bool inputReadAttempted, inputReadReturned, inputReadTaskReturned;
        private Task? actualGateWait;
        private bool gateWaitAttempted, gateWaitReturned;
        private Exception? firstBody, firstRetirement, outwardBody;
        private NotificationSoundImportResult? produced;
        private IntPtr native;
        private bool factoryAttempted, factoryReturned, nativeUnsettled, ownsImportGate;
        private bool closing;
        private ProfileSoundSelection? selectedPhysical;
        private readonly ImportBuffer input = new(MaximumWaveBytes);
        private readonly ImportBuffer inputChunk = new(65536);
        private readonly ImportBuffer canonical = new(MaximumWaveBytes);
        private readonly ImportBuffer digest = new(32);
        private readonly ImportBuffer leafName = new(52);
        private readonly ImportBuffer nativeChunk = new(65536);
        private readonly ImportBuffer createdReadback = new(MaximumWaveBytes);
        private readonly ImportBuffer[] admitted = [new(MaximumWaveBytes), new(MaximumWaveBytes), new(MaximumWaveBytes)];
        private readonly ImportHash hash = new();
        private readonly ImportBuffer[] buffers;
        private int inputLength, canonicalLength;
        private int nativeRetirement, createDisposition;
        private string? knownLeaf;

        internal ProfileSoundImport(ProfileSoundSource source, Action<Exception> body, Action<Exception> retirement)
        { Source = source; observeBody = body; observeRetirement = retirement;
            buffers = [input, inputChunk, canonical, digest, leafName, nativeChunk, createdReadback, admitted[0], admitted[1], admitted[2]];
            closeProducer = CloseAsync(); }
        internal void AttachActualSelection(ProfileSoundSelection actual)
        { lock (gate) { if (closing || producer is not null || selectedPhysical is not null) throw Held(); selectedPhysical = actual; } }
        internal bool HasActualSelection(ProfileSoundSelection actual) { lock (gate) return ReferenceEquals(selectedPhysical, actual); }
        public NotificationSoundImportResult? ActualProduced { get { lock (gate) return produced; } }
        public int ActualCreationDisposition { get { lock (gate) return createDisposition; } }
        public string? ActualObservedLeaf { get { lock (gate) return knownLeaf; } }

        public Task<NotificationSoundImportResult> RunAsync(Stream source, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(source); RequireNotCurrentProducer(); token.ThrowIfCancellationRequested();
            TaskCompletionSource start; Task<NotificationSoundImportResult> actual;
            lock (gate)
            {
                if (producer is not null || closing) throw Held();
                var frame = new ImportFrame(this, active.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); inputSource = source;
                actual = ProduceAsync(frame, start.Task, token); frame.Active = true; frame.Actual = actual; producer = actual;
            }
            start.TrySetResult(); return actual;
        }

        private async Task<NotificationSoundImportResult> ProduceAsync(ImportFrame frame, Task start, CancellationToken token)
        {
            NotificationSoundImportResult? result = null; Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); active.Value = frame;
                if (!OperatingSystem.IsIOS() || IntPtr.Size != 8) throw new PlatformNotSupportedException();
                input.Allocate(MaximumWaveBytes); inputChunk.Allocate(65536);
                var inputChunkBytes = inputChunk.Bytes ?? throw Held();
                while (true)
                {
                    inputReadAttempted = true; inputReadReturned = inputReadTaskReturned = false;
                    actualInputValue = inputSource!.ReadAsync(inputChunkBytes.AsMemory(), token); inputReadReturned = true;
                    actualInputRead = actualInputValue.AsTask(); inputReadTaskReturned = true;
                    var read = await actualInputRead.ConfigureAwait(false);
                    if (read == 0) break;
                    if (read < 0 || read > inputChunkBytes.Length) throw new IOException("The sound stream returned an invalid read length.");
                    if (read > MaximumWaveBytes - inputLength)
                        throw new SoundInputException("A notification sound must be no larger than 8 MiB.");
                    inputChunkBytes.AsSpan(0, read).CopyTo(input.Bytes!.AsSpan(inputLength)); inputLength += read;
                }
                CanonicalizeOwned(input.Bytes!.AsSpan(0, inputLength));
                digest.Allocate(32); hash.Create(); hash.Value!.AppendData(canonical.Bytes!.AsSpan(0, canonicalLength));
                if (!hash.Value.TryGetHashAndReset(digest.Bytes!, out var written) || written != 32) throw Held();
                var name = Prefix + Convert.ToHexStringLower(digest.Bytes.AsSpan(0, 16)) + ".wav";
                leafName.Allocate(52); System.Text.Encoding.ASCII.GetBytes(name.AsSpan(), leafName.Bytes!); leafName.Pin();
                lock (gate) knownLeaf = name;
                gateWaitAttempted = true; actualGateWait = ImportGate.WaitAsync(token); gateWaitReturned = true;
                await actualGateWait.ConfigureAwait(false); ownsImportGate = true;
                factoryAttempted = true; nativeUnsettled = true;
                var error = ImportNativeCreate(ref native); nativeUnsettled = false;
                factoryReturned = native != IntPtr.Zero;
                if (error != 0 || !factoryReturned) throw NativeError(error);
                nativeUnsettled = true; error = ImportNativeStart(native, ref nativeRetirement); nativeUnsettled = false;
                RequireNative(error);
                if (ReadAdmittedOwned(0, token) && CryptographicOperations.FixedTimeEquals(admitted[0].Bytes!, canonical.Bytes!.AsSpan(0, canonicalLength)))
                    result = new(true, new(NotificationSoundMode.Imported, name), "The local sound is already retained for Apple notifications.");
                else
                {
                    nativeUnsettled = true; error = ImportNativeCapacity(native, canonicalLength, ref nativeRetirement); nativeUnsettled = false;
                    if (error == 28 && nativeRetirement == 0) throw new SoundCapacityException();
                    RequireNative(error); token.ThrowIfCancellationRequested();
                    nativeUnsettled = true; error = ImportNativeCreateCandidate(native, leafName.Pointer, ref createDisposition, ref nativeRetirement); nativeUnsettled = false;
                    if (error == 17 && createDisposition == 3 && nativeRetirement == 0)
                    {
                        if (!ReadAdmittedOwned(1, token) || !CryptographicOperations.FixedTimeEquals(admitted[1].Bytes!, canonical.Bytes!.AsSpan(0, canonicalLength)))
                            throw new IOException("The imported sound name is occupied by different or incomplete bytes.");
                    }
                    else
                    {
                        RequireNative(error); nativeChunk.Allocate(65536); nativeChunk.Pin();
                        for (var offset = 0; offset < canonicalLength; offset += 65536)
                        {
                            token.ThrowIfCancellationRequested(); var count = Math.Min(65536, canonicalLength - offset);
                            canonical.Bytes!.AsSpan(offset, count).CopyTo(nativeChunk.Bytes!);
                            nativeUnsettled = true; error = ImportNativeWrite(native, offset, nativeChunk.Pointer, count); nativeUnsettled = false; RequireNative(error);
                        }
                        token.ThrowIfCancellationRequested(); nativeUnsettled = true; error = ImportNativeVerifyCandidate(native, canonicalLength); nativeUnsettled = false; RequireNative(error);
                        createdReadback.Allocate(canonicalLength);
                        for (var offset = 0; offset < canonicalLength; offset += 65536)
                        {
                            token.ThrowIfCancellationRequested(); var count = Math.Min(65536, canonicalLength - offset);
                            nativeUnsettled = true; error = ImportNativeReadCandidate(native, canonicalLength, offset, nativeChunk.Pointer, count); nativeUnsettled = false; RequireNative(error);
                            nativeChunk.Bytes!.AsSpan(0, count).CopyTo(createdReadback.Bytes!.AsSpan(offset));
                        }
                        if (!CryptographicOperations.FixedTimeEquals(createdReadback.Bytes!, canonical.Bytes!.AsSpan(0, canonicalLength)))
                            throw new IOException("The imported sound did not match the admitted bytes.");
                        token.ThrowIfCancellationRequested(); nativeUnsettled = true; error = ImportNativeFlush(native, canonicalLength); nativeUnsettled = false; RequireNative(error);
                    }
                    if (!ReadAdmittedOwned(2, token) || !CryptographicOperations.FixedTimeEquals(admitted[2].Bytes!, canonical.Bytes!.AsSpan(0, canonicalLength)))
                        throw new IOException("The imported sound could not be verified after publication.");
                    result = new(true, new(NotificationSoundMode.Imported, name), "The local sound was imported for Apple notifications.");
                }
            }
            catch (OperationCanceledException error) when (token.IsCancellationRequested) { first = error; RecordOutwardBody(error); }
            catch (SoundInputException error) { RememberBody(error); result = new(false, null, $"Unsupported sound file: {error.Message}"); }
            catch (SoundCapacityException error) { RememberBody(error); result = new(false, null, "The retained custom-sound limit is reached (8 sounds or 16 MiB)."); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or
                OperationCanceledException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidDataException)
            { RememberBody(error); result = FailedImportResult(); }
            catch (Exception error) { first = error; RecordOutwardBody(error); }
            finally
            {
                if (result is not null) lock (gate) produced = result; // Known result before any cached cleanup/diagnostics.
                try { active.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Active = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw Held();
        }

        private bool ReadAdmittedOwned(int slot, CancellationToken token)
        {
            long length = 0;
            nativeUnsettled = true; var error = ImportNativeOpenRead(native, leafName.Pointer, slot, ref length, ref nativeRetirement); nativeUnsettled = false;
            if (nativeRetirement != 0) throw NativeError(error != 0 ? error : nativeRetirement);
            if (error != 0 || length < HeaderBytes || length > MaximumWaveBytes) return false;
            var bytes = admitted[slot]; bytes.Allocate(checked((int)length));
            nativeChunk.Allocate(65536); nativeChunk.Pin();
            for (var offset = 0; offset < length; offset += 65536)
            {
                var count = checked((int)Math.Min(65536, length - offset));
                nativeUnsettled = true; error = ImportNativeReadAdmitted(native, slot, offset, nativeChunk.Pointer, count); nativeUnsettled = false;
                if (error != 0) return false;
                nativeChunk.Bytes!.AsSpan(0, count).CopyTo(bytes.Bytes!.AsSpan(offset));
            }
            nativeUnsettled = true; error = ImportNativeVerifyRead(native, slot, length, ref nativeRetirement); nativeUnsettled = false;
            if (nativeRetirement != 0) throw NativeError(error != 0 ? error : nativeRetirement);
            return error == 0;
        }

        private void RequireNative(int error)
        { if (error != 0 || nativeRetirement != 0) throw NativeError(error != 0 ? error : nativeRetirement); }
        private void RememberBody(Exception error) { lock (gate) firstBody ??= error; }
        private void RecordOutwardBody(Exception error)
        { lock (gate) { firstBody ??= error; outwardBody ??= error; } try { observeBody(error); } catch { } }
        private void RecordRetirement(Exception error)
        {
            Exception? actualA; lock (gate) { firstRetirement ??= error; actualA = outwardBody ?? firstBody; }
            // Ordinary negative results do not poison a healthy writer. If a
            // real B exists, preserve its earlier actual A before reporting B.
            if (actualA is not null) try { observeBody(actualA); } catch { }
            try { observeRetirement(error); } catch { }
        }
        private void RequireNotCurrentProducer()
        { for (var frame = active.Value; frame is not null; frame = frame.Parent) if (frame.Active && ReferenceEquals(frame.Owner, this)) throw Held(); }
        public ValueTask DisposeAsync()
        { RequireNotCurrentProducer(); lock (gate) closing = true; closeStart.TrySetResult(); return new(closeCompletion.Task); }
        private async Task CloseAsync()
        {
            Exception? first = null; ImportFrame? frame = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false);
                frame = new(this, active.Value) { Active = true }; active.Value = frame;
                // This distinct child joins its selected body/native resources, never this anchor or issuer.
                if (selectedPhysical is { } selected) await selected.ClosePhysicalAsync().ConfigureAwait(false);
                Task? actual; lock (gate) actual = producer;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Actual body outcome is separate. */ }
                if (actualInputRead is not null) try { await actualInputRead.ConfigureAwait(false); } catch { }
                if (actualGateWait is not null) try { await actualGateWait.ConfigureAwait(false); } catch { }
                if ((inputReadAttempted && (!inputReadReturned || !inputReadTaskReturned)) || (gateWaitAttempted && !gateWaitReturned))
                    throw new IOException("The actual sound input or gate producer has unconfirmed retirement.");
                if (nativeUnsettled || (factoryAttempted && !factoryReturned)) throw new IOException("The actual sound native factory or invocation has unconfirmed retirement.");
                if (native != IntPtr.Zero)
                {
                    var error = ImportNativeClose(native); if (error != 0) throw NativeError(error);
                    error = ImportNativeDestroy(native); if (error != 0) throw NativeError(error); native = IntPtr.Zero;
                }
                hash.Dispose(); // No hash/input/native-facing array retires before the actual native context.
                foreach (var buffer in buffers)
                    try { buffer.Dispose(); } catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();

            }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            finally
            {
                if (frame is not null)
                { try { active.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); } frame.Active = false; }
            }
            lock (gate) first ??= firstRetirement;
            if (first is null)
            {
                try
                {
                    if (ownsImportGate) { ImportGate.Release(); ownsImportGate = false; }
                    inputSource = null; Source.RetireConfirmedImport(this);
                }
                catch (Exception error) { first = error; RecordRetirement(error); }
            }
            if (first is null) closeCompletion.TrySetResult(); else closeCompletion.TrySetException(first);
        }

        private void CanonicalizeOwned(ReadOnlySpan<byte> input)
        {
            if (input.Length < 44 || input.Length > MaximumWaveBytes || !input[..4].SequenceEqual("RIFF"u8) ||
                !input.Slice(8, 4).SequenceEqual("WAVE"u8) ||
                BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(4, 4)) != input.Length - 8)
                throw new SoundInputException("The sound must be a complete RIFF/WAVE file.");
            var offset = 12;
            var haveFormat = false;
            var haveData = false;
            ushort channels = 0, bits = 0, alignment = 0;
            uint rate = 0, byteRate = 0;
            ReadOnlySpan<byte> data = default;
            while (offset < input.Length)
            {
                if (input.Length - offset < 8) throw new SoundInputException("The WAVE chunk header is incomplete.");
                var tag = input.Slice(offset, 4);
                var size = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(offset + 4, 4));
                offset += 8;
                if (size > input.Length - offset || ((size & 1) != 0 && size == input.Length - offset))
                    throw new SoundInputException("The WAVE chunk is incomplete.");
                var chunk = input.Slice(offset, checked((int)size));
                if (tag.SequenceEqual("fmt "u8))
                {
                    if (haveFormat || size != 16 || BinaryPrimitives.ReadUInt16LittleEndian(chunk) != 1)
                        throw new SoundInputException("Only one uncompressed PCM format chunk is supported.");
                    haveFormat = true;
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(2, 2));
                    rate = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(4, 4));
                    byteRate = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(8, 4));
                    alignment = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(12, 2));
                    bits = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(14, 2));
                }
                else if (tag.SequenceEqual("data"u8))
                {
                    if (haveData) throw new SoundInputException("Multiple sound data chunks are unsupported.");
                    haveData = true; data = chunk;
                }
                offset += checked((int)size + (int)(size & 1));
            }
            if (!haveFormat || !haveData || data.IsEmpty || channels is < 1 or > 2 || bits != 16 ||
                rate is not (8000 or 11025 or 16000 or 22050 or 32000 or 44100 or 48000) ||
                alignment != channels * 2 || byteRate != rate * alignment ||
                data.Length % alignment != 0 || (long)data.Length >= (long)rate * alignment * 30 ||
                data.Length > MaximumWaveBytes - HeaderBytes)
                throw new SoundInputException("Use mono/stereo 16-bit PCM WAVE shorter than 30 seconds.");
            canonicalLength = HeaderBytes + data.Length;
            canonical.Allocate(canonicalLength);
            var output = canonical.Bytes!;
            "RIFF"u8.CopyTo(output);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), checked((uint)(output.Length - 8)));
            "WAVEfmt "u8.CopyTo(output.AsSpan(8));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), 16);
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(22, 2), channels);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24, 4), rate);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(28, 4), byteRate);
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(32, 2), alignment);
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(34, 2), bits);
            "data"u8.CopyTo(output.AsSpan(36));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(40, 4), checked((uint)data.Length));
            data.CopyTo(output.AsSpan(HeaderBytes));
        }

        internal sealed class ImportFrame(ProfileSoundImport owner, ImportFrame? parent)
        { internal readonly ProfileSoundImport Owner = owner; internal readonly ImportFrame? Parent = parent; internal bool Active; internal Task? Actual; }
        private sealed class ImportBuffer(int maximum) : IDisposable
        {
            internal byte[]? Bytes; private GCHandle pin; private bool pinAttempted, pinned, retired; private Exception? first;
            internal void Allocate(int length)
            { if (length < 0 || length > maximum || retired) throw Held(); if (Bytes is null) Bytes = new byte[length]; else if (Bytes.Length != length) throw Held(); }
            internal void Pin()
            { if (pinned) return; if (pinAttempted || Bytes is null) throw Held(); pinAttempted = true; pin = GCHandle.Alloc(Bytes, GCHandleType.Pinned); pinned = true; }
            internal IntPtr Pointer => pinned ? pin.AddrOfPinnedObject() : throw Held();
            public void Dispose()
            {
                if (retired) { if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return; } retired = true;
                try
                { if (pinAttempted && !pinned) throw Held(); if (pinned) { var actual = pin; actual.Free(); pinned = false; } if (Bytes is { } bytes) { CryptographicOperations.ZeroMemory(bytes); Bytes = null; } }
                catch (Exception error) { first = error; throw; }
            }
        }
        private sealed class ImportHash : IDisposable
        {
            internal IncrementalHash? Value; private bool attempted, returned, retired; private Exception? first;
            internal void Create() { attempted = true; Value = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); returned = true; }
            public void Dispose()
            {
                if (retired) { if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return; } retired = true;
                try { if (attempted && !returned) throw Held(); Value?.Dispose(); Value = null; }
                catch (Exception error) { first = error; throw; }
            }
        }
    }

    public static NotificationSoundImportResult FailedImportResult() => new(false, null, "The local sound could not be imported on this device.");
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_create_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeCreate(ref IntPtr context);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_start_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeStart(IntPtr context, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_open_read_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeOpenRead(IntPtr context, IntPtr leaf, int slot, ref long length, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_read_admitted_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeReadAdmitted(IntPtr context, int slot, long offset, IntPtr bytes, int count);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_verify_read_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeVerifyRead(IntPtr context, int slot, long length, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_capacity_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeCapacity(IntPtr context, long incoming, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_candidate_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeCreateCandidate(IntPtr context, IntPtr leaf, ref int disposition, ref int retirement);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_write_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeWrite(IntPtr context, long length, IntPtr bytes, int count);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_verify_candidate_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeVerifyCandidate(IntPtr context, long length);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_read_candidate_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeReadCandidate(IntPtr context, long length, long offset, IntPtr bytes, int count);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_flush_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeFlush(IntPtr context, long length);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeClose(IntPtr context);
    [DllImport("__Internal", EntryPoint = "tapal_sound_import_destroy_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int ImportNativeDestroy(IntPtr context);

    // Pure memory factory installed only by the actual iOS source constructor.
    public delegate ProfileSoundPickerPhysical ProfileSoundPickerFactory(object originatingControl,
        object actualMain, Func<bool> ownsView, Func<IDisposable> enterActualCallback,
        Action<Exception> observeBody, Action<Exception> observeRetirement);

    public abstract class ProfileSoundPickerPhysical : IAsyncDisposable
    {
        public abstract Task<bool> IsCurrentAsync();
        public abstract Task<bool> PickAsync(CancellationToken cancellationToken);
        public abstract Task<Stream> OpenReadAsync(CancellationToken cancellationToken);
        public abstract ValueTask RequestStopAsync();
        public abstract ValueTask CloseInputAsync();
        public abstract ValueTask DisposeAsync();
    }

    public static ProfileSoundSource CreateProfileSoundSourceWithSelectionFactory(ProfileSoundPickerFactory actualFactory)
    {
        ArgumentNullException.ThrowIfNull(actualFactory);
        var actual = new ProfileSoundSource(); actual.ConfigureSelectionFactory(actualFactory); return actual;
    }

    public sealed partial class ProfileSoundSource
    {
        private ProfileSoundPickerFactory? selectionFactory;
        public ProfileSoundSelection? TryReserveConfiguredSelection(object originatingControl, object actualMain,
            Func<bool> ownsView, CancellationToken token)
        {
            Func<object, object, Func<bool>, CancellationToken, ProfileSoundSelection>? issuer;
            lock (gate)
            {
                if (importBinding is null) return null;
                if (close is not null) throw Held();
                issuer = importBinding.SelectionIssuer ?? throw Held();
            }
            return issuer(originatingControl, actualMain, ownsView, token);
        }
        public void RequireNotCurrentSelectionProducer()
        {
            for (var callback = ProfileSoundSelection.synchronous; callback is not null; callback = callback.Parent)
                if (callback.Live && ReferenceEquals(callback.Owner.anchor.Source, this)) throw Held();
            for (var frame = ProfileSoundSelection.current.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner.anchor.Source, this)) throw Held();
        }
    }

    public sealed class ProfileSoundSelection
    {
        internal static readonly AsyncLocal<SelectionFrame?> current = new();
        [ThreadStatic] internal static SynchronousSelectionFrame? synchronous;
        internal readonly ProfileSoundImport anchor;
        private readonly object gate = new();
        private ProfileSoundPickerPhysical? picker;
        private readonly ProfileSoundPickerFactory factory;
        private readonly object origin, main;
        private readonly CancellationToken externalToken;
        private bool initialized, factoryAttempted, factoryReturned, cancellationAttempted, cancellationReturned;
        private readonly Func<ProfileSoundPickerPhysical, CancellationToken, Task<NotificationSoundImportResult>> import;
        private readonly Func<Task> closeIssuer;
        private readonly Func<bool> ownsView;
        private readonly Action<Exception> bodyObserver, retirementObserver;
        private CancellationTokenSource? cancellation;
        private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task physicalCloseRunner;
        private Task<NotificationSoundImportResult?>? producer;
        private Func<NotificationSoundImportResult?, Task>? publish;
        private bool committed, closing;
        private Exception? firstBody, firstRetirement;
        private NotificationSoundImportResult? known;
        private Exception? callerBody, publicationBody;
        private SelectionFrame? producerFrame;
        private Task? actualCaller;
        private Task admissionStart = Task.CompletedTask;
        private readonly TaskCompletionSource callerStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task callerMonitor;
        private bool callerSettled;
        public NotificationSoundImportResult? ActualProduced { get { lock (gate) return known; } }
        public Exception? ActualCallerBodyFailure { get { lock (gate) return callerBody; } }
        public Exception? ActualPublicationFailure { get { lock (gate) return publicationBody; } }
        public Exception? ActualProducerBodyFailure { get { lock (gate) return firstBody; } }
        internal ProfileSoundSelection(ProfileSoundImport anchor, ProfileSoundPickerFactory factory,
            object origin, object main, Func<bool> owns,
            Func<ProfileSoundPickerPhysical, CancellationToken, Task<NotificationSoundImportResult>> import,
            Func<Task> closeIssuer, Action<Exception> body, Action<Exception> retirement, CancellationToken token)
        {
            this.anchor = anchor; ownsView = owns; this.import = import; this.closeIssuer = closeIssuer;
            bodyObserver = body; retirementObserver = retirement;
            this.factory = factory; this.origin = origin; this.main = main; externalToken = token;
            physicalCloseRunner = ClosePhysicalCoreAsync(); callerMonitor = MonitorCallerAsync();
        }
        public void InitializeMemory()
        {
            lock (gate)
            {
                if (closing || initialized) throw Held();
                cancellationAttempted = true; cancellation = CancellationTokenSource.CreateLinkedTokenSource(externalToken); cancellationReturned = true;
                factoryAttempted = true;
                picker = factory(origin, main, ownsView, EnterSynchronousCallback, RememberBody, RememberRetirement);
                factoryReturned = true; initialized = true; // Selected factory is a qualified pure-memory constructor.
            }
        }
        public IDisposable EnterPreparationCallback() => EnterSynchronousCallback();
        public void BindActualCallerProducer(object exactMain, Task actualProducer)
        {
            ArgumentNullException.ThrowIfNull(actualProducer); anchor.Source.RequireActualSelection(anchor, this);
            lock (gate)
            {
                if (!ReferenceEquals(exactMain, main) || actualCaller is not null || closing) throw Held();
                actualCaller = actualProducer;
            }
            callerStart.TrySetResult();
        }
        internal bool HasActualCallerProducer() { lock (gate) return actualCaller is not null && !callerSettled; }
        private async Task MonitorCallerAsync()
        {
            await callerStart.Task.ConfigureAwait(false);
            Task actual; lock (gate) actual = actualCaller ?? throw Held();
            try { await actual.ConfigureAwait(false); } catch { /* Caller outcome is not native physical confirmation. */ }
            lock (gate) callerSettled = true;
        }
        public Task<NotificationSoundImportResult?> RunBodyAsync(Func<NotificationSoundImportResult?, Task> actualPublish, Task actualAdmissionStart)
        {
            ArgumentNullException.ThrowIfNull(actualPublish); ArgumentNullException.ThrowIfNull(actualAdmissionStart); RequireNotCurrent();
            Task<NotificationSoundImportResult?> actual;
            lock (gate)
            {
                if (committed || closing || !initialized) throw Held();
                publish = actualPublish; admissionStart = actualAdmissionStart; actual = ProduceAsync(); producer = actual; committed = true;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<NotificationSoundImportResult?> ProduceAsync()
        {
            Exception? first = null; NotificationSoundImportResult? result = null;
            try
            {
                await start.Task.ConfigureAwait(false); await admissionStart.ConfigureAwait(false); EnterActualCallback();
                if (ActualCallerBodyFailure is { } admissionError) ExceptionDispatchInfo.Capture(admissionError).Throw();
                var token = cancellation!.Token; token.ThrowIfCancellationRequested();
                if (await picker!.IsCurrentAsync().ConfigureAwait(false) && await picker.PickAsync(token).ConfigureAwait(false) &&
                    !token.IsCancellationRequested && await picker.IsCurrentAsync().ConfigureAwait(false))
                {
                    result = await import(picker, token).ConfigureAwait(false);
                    lock (gate) known = result; // Actual historical result before UI callbacks and physical B.
                }
            }
            catch (OperationCanceledException error) when (cancellation?.IsCancellationRequested == true && ActualCallerBodyFailure is null)
            { RememberBody(error); }
            catch (Exception error) when (ActualCallerBodyFailure is null &&
                error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
            {
                RememberBody(error);
                try { result = FailedImportResult(); } catch { lock (gate) first = firstBody; }
            }
            catch (Exception error) { RememberBody(error); first = ActualCallerBodyFailure ?? error; }
            finally
            {
                // UI finish is a real part of this retained child producer. It
                // precedes native selection closure and the outer writer retirement.
                if (producerFrame is not null)
                {
                    try { await publish!(result).ConfigureAwait(false); }
                    catch (Exception error) { lock (gate) publicationBody ??= error; RememberBody(error); first ??= ActualCallerBodyFailure ?? error; }
                }
                if (producerFrame is { } frame)
                {
                    try { frame.Dispose(); producerFrame = null; }
                    catch (Exception error) { RememberRetirement(error); lock (gate) first ??= firstBody ?? error; }
                }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result;
        }
        private void EnterActualCallback()
        {
            anchor.Source.RequireActualSelection(anchor, this);
            var frame = new SelectionFrame(this, current.Value); producerFrame = frame; current.Value = frame;
        }
        private IDisposable EnterSynchronousCallback()
        {
            anchor.Source.RequireActualSelection(anchor, this);
            var actual = new SynchronousSelectionFrame(this, synchronous); synchronous = actual; return actual;
        }
        internal sealed class SynchronousSelectionFrame(ProfileSoundSelection owner, SynchronousSelectionFrame? parent) : IDisposable
        {
            internal readonly ProfileSoundSelection Owner = owner;
            internal readonly SynchronousSelectionFrame? Parent = parent;
            internal bool Live = true;
            private readonly int thread = Environment.CurrentManagedThreadId;
            public void Dispose()
            {
                if (thread != Environment.CurrentManagedThreadId || !ReferenceEquals(synchronous, this)) throw Held();
                synchronous = Parent; Live = false;
            }
        }
        private void RememberBody(Exception error) { lock (gate) firstBody ??= error; }
        private void RememberRetirement(Exception error)
        {
            Exception? a; lock (gate) { firstRetirement ??= error; a = firstBody; }
            if (a is not null) try { bodyObserver(a); } catch { }
            try { retirementObserver(error); } catch { }
        }
        private void RequireNotCurrent()
        {
            for (var callback = synchronous; callback is not null; callback = callback.Parent)
                if (callback.Live && ReferenceEquals(callback.Owner, this)) throw Held();
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Held();
        }
        public void RequireNotCurrentProducer() => RequireNotCurrent();
        public void RecordCallerBodyFailure(Exception error) { lock (gate) callerBody ??= error; RememberBody(error); }
        public Task CloseAfterBodyAsync() { RequireNotCurrent(); return closeIssuer(); }
        internal ValueTask ClosePhysicalAsync()
        {
            RequireNotCurrent(); lock (gate) closing = true;
            closeStart.TrySetResult(); return new(closed.Task);
        }
        private async Task ClosePhysicalCoreAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false);
                try { cancellation?.Cancel(); } catch (Exception error) { RememberBody(error); first ??= error; }
                // Real dismissal starts BEFORE joining a still-visible picker.
                try { await (picker?.RequestStopAsync() ?? ValueTask.CompletedTask).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RememberRetirement(error); }
                Task? actual; lock (gate) actual = producer;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Original A stays separate. */ }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                await (picker?.CloseInputAsync() ?? ValueTask.CompletedTask).ConfigureAwait(false);
                await (picker?.DisposeAsync() ?? ValueTask.CompletedTask).ConfigureAwait(false);
                if ((factoryAttempted && !factoryReturned) || (cancellationAttempted && !cancellationReturned)) throw Held();
                cancellation?.Dispose();
                lock (gate) first = firstRetirement;
            }
            catch (Exception error) { first ??= error; RememberRetirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
        internal sealed class SelectionFrame(ProfileSoundSelection owner, SelectionFrame? parent) : IDisposable
        {
            internal readonly ProfileSoundSelection Owner = owner;
            internal readonly SelectionFrame? Parent = parent;
            internal bool Live = true;
            public void Dispose() { Live = false; current.Value = Parent; }
        }
    }
}
