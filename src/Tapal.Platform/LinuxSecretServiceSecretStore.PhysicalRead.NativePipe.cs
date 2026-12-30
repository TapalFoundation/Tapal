using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Tapal.Platform;

public sealed partial class LinuxSecretServiceSecretStore
{
    private sealed partial class SelectedReadGroup
    {
        internal static void RequireNativePipeTarget() => NativePipe.RequireSupportedTarget();

        // This actor borrows only the successful default Process pipe. It owns
        // its request, worker and wake resources; it never closes that pipe fd.
        private sealed class NativePipe : PhysicalResource
        {
            private const int Interrupted = 4, WouldBlock = 11;
            private const short Input = 1, Error = 8, Hangup = 16, Invalid = 32;
            private const int EventNonBlocking = 0x800, EventCloseOnExec = 0x80000;
            // A failed wake must not leave a native frame permanently blocked.
            // This is an actor wake check, not a secret-tool/read deadline.
            private const int WakeCheckMilliseconds = 1000;
            private readonly object gate = new();
            private readonly SelectedReadGroup group;
            private readonly ProducerFrame workerFrame;
            private readonly ProducerFrame callbackFrame;
            private readonly ThreadStart workerStart;
            private readonly TaskCompletionSource<bool> workerReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly PinnedBytes scratch = new();
            private readonly PinnedBytes poll = new();
            private readonly PinnedBytes signal = new();
            private readonly PinnedBytes drain = new();
            private SafePipeHandle? borrowedHandle;
            private bool handleAddRef;
            private int pipeDescriptor = -1;
            private int eventDescriptor = -1;
            private Thread? worker;
            private bool threadConstructionAttempted, threadConstructionReturned;
            private bool threadStartAttempted, threadStartReturned;
            private bool workerEntered;
            private bool initializationAttempted, initialized, closing;
            private bool registrationAttempted, registrationReturned;
            private CancellationTokenRegistration registration;
            private ValueTask actualRegistrationRetirement;
            private CancellationToken token;
            private ReadRequest? request;
            private Exception? firstPhysicalFailure;
            private int? firstRawNativeError;
            private bool eventCloseAttempted;

            internal NativePipe(SelectedReadGroup group) : base(group)
            {
                this.group = group;
                workerFrame = new(this, group, null);
                callbackFrame = new(this, group, null);
                workerStart = Worker;
            }

            internal static void RequireSupportedTarget()
            {
                var architecture = RuntimeInformation.ProcessArchitecture;
                var rid = RuntimeInformation.RuntimeIdentifier;
                if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess || !BitConverter.IsLittleEndian ||
                    !((architecture == Architecture.X64 && rid == "linux-x64") ||
                      (architecture == Architecture.Arm64 && rid == "linux-arm64")))
                    throw new PlatformNotSupportedException("The selected Linux pipe reader requires a qualified glibc LP64 target.");
            }

            internal void Initialize(Stream actualSource, byte[] actualScratch, CancellationToken actualToken)
            {
                actualToken.ThrowIfCancellationRequested();
                RequireSupportedTarget();
                lock (gate)
                {
                    if (closing || initializationAttempted)
                        throw new InvalidOperationException("The actual Linux native pipe admission is closed.");
                    initializationAttempted = true;
                    token = actualToken;
                    if (actualSource.GetType() != typeof(AnonymousPipeClientStream) || actualScratch.Length != 4096)
                        throw new InvalidOperationException("The actual default Linux redirected pipe is unavailable.");
                    // Adopt each exact SDK/native output before validation or
                    // callbacks. No injected stream or numeric fd grants access.
                    var pipe = (AnonymousPipeClientStream)actualSource;
                    borrowedHandle = pipe.SafePipeHandle;
                    borrowedHandle.DangerousAddRef(ref handleAddRef);
                    pipeDescriptor = checked((int)borrowedHandle.DangerousGetHandle());
                    if (!handleAddRef || pipeDescriptor < 0)
                        throw new InvalidOperationException("The actual Linux pipe borrow is unavailable.");
                    scratch.BorrowAndPin(actualScratch);
                    group.actualOperation!.ReserveMutableByteDestination(16);
                    poll.AllocateAndPin(16);
                    group.actualOperation!.ReserveMutableByteDestination(8);
                    signal.AllocateAndPin(8);
                    group.actualOperation!.ReserveMutableByteDestination(8);
                    drain.AllocateAndPin(8);
                    // Only the worker mutates poll/drain. All signal producers
                    // share this immutable little-endian counter word.
                    BinaryPrimitives.WriteUInt64LittleEndian(signal.Value!, 1);
                    eventDescriptor = NativeEventFd(0, EventNonBlocking | EventCloseOnExec);
                    if (eventDescriptor < 0) throw NativeFailure(Marshal.GetLastPInvokeError(), actualToken);
                    WritePollEntry(0, pipeDescriptor);
                    WritePollEntry(8, eventDescriptor);
                    callbackFrame.Previous = currentProducer.Value;
                    registrationAttempted = true;
                    registration = actualToken.Register(static actual => ((NativePipe)actual!).Cancelled(), this);
                    registrationReturned = true;
                    workerFrame.Previous = currentProducer.Value;
                    threadConstructionAttempted = true;
                    worker = new Thread(workerStart);
                    threadConstructionReturned = true;
                    worker.IsBackground = true;
                    threadStartAttempted = true;
                    worker.Start();
                    threadStartReturned = true;
                    initialized = true;
                }
            }

            internal Task<int> ReadAsync(byte[] actualScratch, int offset, int count, CancellationToken actualToken)
            {
                actualToken.ThrowIfCancellationRequested();
                // This memory-only real request and promise exist before
                // admission, wake effects or the worker can use its range.
                group.actualOperation!.ReserveMutableControls(2048, 32);
                var next = new ReadRequest(this, actualScratch, offset, count, workerFrame);
                lock (gate)
                {
                    if (!initialized || closing || request is not null || firstPhysicalFailure is not null ||
                        !ReferenceEquals(actualScratch, scratch.Value) || actualToken != token ||
                        offset < 0 || count < 0 || offset > actualScratch.Length - count)
                        throw new InvalidOperationException("The actual Linux native read request is unavailable.");
                    request = next;
                    try { SignalLocked(); }
                    catch (Exception error)
                    {
                        next.RecordBodyFailure(error);
                        RecordPhysicalFailure(error);
                        closing = true;
                    }
                }
                return next.Completion.Task;
            }

            private void Cancelled()
            {
                var previous = currentProducer.Value;
                try
                {
                    currentProducer.Value = callbackFrame;
                    callbackFrame.Active = true;
                    lock (gate)
                    {
                        // Callback does not close or join a group, pipe, worker,
                        // request or Process. Returned registration owns its join.
                        if (eventDescriptor >= 0 && !eventCloseAttempted) SignalLocked();
                    }
                }
                catch (Exception error) { RecordPhysicalFailure(error); }
                finally
                {
                    callbackFrame.Active = false;
                    try { currentProducer.Value = previous; }
                    catch (Exception error) { RecordPhysicalFailure(error); }
                }
                // Actual callback B is retained independently. Cancellation
                // itself remains the original token's body result.
            }

            private void SignalLocked()
            {
                if (eventDescriptor < 0 || eventCloseAttempted) return;
                while (true)
                {
                    var result = NativeWrite(eventDescriptor, signal.Pointer, 8);
                    if (result == 8) return;
                    var nativeError = result < 0 ? Marshal.GetLastPInvokeError() : 0;
                    if (nativeError == Interrupted) continue;
                    if (nativeError == WouldBlock) return; // counter already readable
                    throw NativeFailure(nativeError, CancellationToken.None);
                }
            }

            private void Worker()
            {
                ReadRequest? actual = null;
                Exception? first = null;
                try
                {
                    lock (gate) workerEntered = true;
                    currentProducer.Value = workerFrame;
                    workerFrame.Active = true;
                    while (true)
                    {
                        bool stop;
                        lock (gate) { actual = request; stop = closing; }
                        if (stop)
                        {
                            if (actual is not null)
                                CompleteRequest(actual, token.IsCancellationRequested ?
                                    new OperationCanceledException(token) :
                                    new ObjectDisposedException(nameof(NativePipe)), 0);
                            break;
                        }
                        if (actual is null)
                        {
                            PollIdle();
                            continue;
                        }
                        RunRequest(actual);
                        actual = null;
                    }
                }
                catch (Exception error)
                {
                    first = error;
                    lock (gate) actual ??= request;
                    if (actual is not null) actual.RecordBodyFailure(error);
                    else RecordGroupBodyFailure(error);
                    // A broken actor cannot accept further native reads.
                    RecordPhysicalFailure(error);
                }
                finally
                {
                    workerFrame.Active = false;
                    try { currentProducer.Value = workerFrame.Previous; }
                    catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                    lock (gate)
                    {
                        closing = true;
                        actual ??= request;
                    }
                    try
                    {
                        if (actual is not null)
                            CompleteRequest(actual, actual.FirstBodyFailure ?? first ??
                                new ObjectDisposedException(nameof(NativePipe)), 0);
                    }
                    catch (Exception error)
                    {
                        RecordPhysicalFailure(error);
                        if (actual is not null)
                            actual.Completion.TrySetException(actual.FirstBodyFailure ?? error);
                    }
                    finally
                    {
                        // This settles the managed worker frame. Close still
                        // joins the exact Thread before any lower retirement.
                        workerReturned.TrySetResult(true);
                    }
                }
            }

            private void PollIdle()
            {
                ClearPollResult(8);
                var result = NativePoll(IntPtr.Add(poll.Pointer, 8), 1, WakeCheckMilliseconds);
                if (result < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == Interrupted) return;
                    throw NativeFailure(error, token);
                }
                if (result == 0) return;
                var events = PollResult(8);
                if ((events & (Error | Hangup | Invalid)) != 0)
                    throw NativeFailure(9, token);
                if ((events & Input) != 0) DrainWakeCounter();
            }

            private void RunRequest(ReadRequest actual)
            {
                Exception? first = actual.FirstBodyFailure;
                var result = 0;
                var previous = currentProducer.Value;
                try
                {
                    currentProducer.Value = actual.Frame;
                    actual.Frame.Active = true;
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        lock (gate) if (closing) throw new ObjectDisposedException(nameof(NativePipe));
                        ClearPollResult(0);
                        ClearPollResult(8);
                        var ready = NativePoll(poll.Pointer, 2, WakeCheckMilliseconds);
                        if (ready < 0)
                        {
                            var error = Marshal.GetLastPInvokeError();
                            if (error == Interrupted) continue;
                            throw NativeFailure(error, token);
                        }
                        if (ready == 0) continue;
                        var wake = PollResult(8);
                        if ((wake & (Error | Hangup | Invalid)) != 0) throw NativeFailure(9, token);
                        if ((wake & Input) != 0) DrainWakeCounter();
                        token.ThrowIfCancellationRequested();
                        lock (gate) if (closing) throw new ObjectDisposedException(nameof(NativePipe));
                        var pipe = PollResult(0);
                        if ((pipe & Invalid) != 0) throw NativeFailure(9, token);
                        if ((pipe & (Input | Hangup | Error)) == 0) continue;
                        var count = NativeRead(pipeDescriptor, IntPtr.Add(scratch.Pointer, actual.Offset), (nuint)actual.Count);
                        if (count >= 0)
                        {
                            result = checked((int)count);
                            break; // committed positive bytes survive a later cancel
                        }
                        var nativeError = Marshal.GetLastPInvokeError();
                        if (nativeError == Interrupted || nativeError == WouldBlock) continue;
                        throw NativeFailure(nativeError, token);
                    }
                }
                catch (Exception error) { first ??= error; actual.RecordBodyFailure(first); }
                finally
                {
                    actual.Frame.Active = false;
                    try { currentProducer.Value = previous; }
                    catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                }
                CompleteRequest(actual, first, result);
            }

            private void CompleteRequest(ReadRequest actual, Exception? error, int count)
            {
                // Only this actor retires the request's real native frame. No
                // task completion flag is used to authorize lower disposal.
                if (actual.Frame.Active)
                    throw new InvalidOperationException("The actual native request frame remains live.");
                lock (gate)
                    if (ReferenceEquals(request, actual)) request = null;
                if (error is null) actual.Completion.TrySetResult(count);
                else
                {
                    actual.RecordBodyFailure(error);
                    actual.Completion.TrySetException(actual.FirstBodyFailure!);
                }
            }

            private void DrainWakeCounter()
            {
                while (true)
                {
                    var count = NativeRead(eventDescriptor, drain.Pointer, 8);
                    if (count == 8) return;
                    var error = count < 0 ? Marshal.GetLastPInvokeError() : 0;
                    if (error == Interrupted) continue;
                    if (error == WouldBlock) return;
                    throw NativeFailure(error, token);
                }
            }

            private void WritePollEntry(int offset, int descriptor)
            {
                var span = poll.Value!.AsSpan(offset, 8);
                BinaryPrimitives.WriteInt32LittleEndian(span, descriptor);
                BinaryPrimitives.WriteInt16LittleEndian(span[4..], Input);
                BinaryPrimitives.WriteInt16LittleEndian(span[6..], 0);
            }
            private void ClearPollResult(int offset) =>
                BinaryPrimitives.WriteInt16LittleEndian(poll.Value!.AsSpan(offset + 6, 2), 0);
            private short PollResult(int offset) =>
                BinaryPrimitives.ReadInt16LittleEndian(poll.Value!.AsSpan(offset + 6, 2));

            private void RecordGroupBodyFailure(Exception error)
            {
                lock (group.admissionGate) group.publicBodyFailure ??= error;
            }
            private void RecordPhysicalFailure(Exception error)
            {
                lock (gate) firstPhysicalFailure ??= error;
            }
            private Exception NativeFailure(int rawError, CancellationToken cancellationToken)
            {
                lock (gate) firstRawNativeError ??= rawError;
                var mapped = MapSocketError(rawError);
                if ((mapped == SocketError.OperationAborted || mapped == SocketError.ConnectionAborted) &&
                    cancellationToken.IsCancellationRequested)
                    return new OperationCanceledException(cancellationToken);
                // Match the actual e2 PipeStream path: native -> SocketError ->
                // public SocketException normalization -> IOException wrapper.
                var actual = new SocketException((int)mapped);
                return new IOException(actual.Message, actual);
            }

            protected override async Task CloseResourcesAsync()
            {
                Exception? first = null;
                Thread? actualWorker;
                bool startReturned, entered, registrationKnown;
                lock (gate)
                {
                    closing = true;
                    actualWorker = worker;
                    startReturned = threadStartReturned;
                    entered = workerEntered;
                    registrationKnown = !registrationAttempted || registrationReturned;
                    try { SignalLocked(); } catch (Exception error) { RecordPhysicalFailure(error); }
                }
                // A failed Register/Start factory cannot be confirmed from a
                // missing returned handle or a faulted managed producer.
                if (!registrationKnown)
                    first = new InvalidOperationException("The actual native cancellation registration is unconfirmed.");
                if (threadConstructionAttempted && !threadConstructionReturned)
                    first ??= new InvalidOperationException("The actual native worker construction is unconfirmed.");
                if (threadStartAttempted && !startReturned && !entered)
                    first ??= new InvalidOperationException("The actual native worker start is unconfirmed.");
                if (actualWorker is not null && (startReturned || entered))
                {
                    try
                    {
                        // Join the actual Thread first. SDK admission before
                        // Worker must not turn an unstarted private promise into
                        // a forever wait after that Thread has already ended.
                        actualWorker.Join();
                        lock (gate) entered = workerEntered;
                        if (!entered)
                            throw new InvalidOperationException("The actual native worker body admission is unconfirmed.");
                        await workerReturned.Task.ConfigureAwait(false);
                    }
                    catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                }
                if (registrationReturned)
                {
                    try
                    {
                        actualRegistrationRetirement = registration.DisposeAsync();
                        await actualRegistrationRetirement.ConfigureAwait(false);
                    }
                    catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                }
                lock (gate) first ??= firstPhysicalFailure;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                // Admission is sealed; actual worker and callbacks have joined.
                // Queue/stop/callback signal writes held this same gate. Never
                // retry a Linux close after a failure or recycled descriptor.
                lock (gate)
                {
                    if (eventDescriptor >= 0)
                    {
                        eventCloseAttempted = true;
                        if (NativeClose(eventDescriptor) != 0)
                        {
                            var error = NativeFailure(Marshal.GetLastPInvokeError(), CancellationToken.None);
                            RecordPhysicalFailure(error);
                            ExceptionDispatchInfo.Capture(error).Throw();
                        }
                        eventDescriptor = -1;
                    }
                }
                try { poll.ReleasePin(); } catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                try { signal.ReleasePin(); } catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                try { drain.ReleasePin(); } catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                try { scratch.ReleasePin(); } catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                if (handleAddRef)
                {
                    borrowedHandle!.DangerousRelease();
                    handleAddRef = false;
                }
                borrowedHandle = null;
                pipeDescriptor = -1;
                worker = null;
            }

            private sealed class ReadRequest
            {
                private readonly NativePipe owner;
                internal readonly byte[] ActualScratch;
                internal readonly int Offset, Count;
                internal readonly ProducerFrame Frame;
                internal readonly TaskCompletionSource<int> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                internal Exception? FirstBodyFailure;
                internal ReadRequest(NativePipe owner, byte[] scratch, int offset, int count, ProducerFrame previous)
                {
                    this.owner = owner;
                    ActualScratch = scratch;
                    Offset = offset;
                    Count = count;
                    Frame = new(this, owner.group, previous);
                }
                internal void RecordBodyFailure(Exception error)
                {
                    FirstBodyFailure ??= error;
                    owner.RecordGroupBodyFailure(FirstBodyFailure);
                }
            }

            private sealed class PinnedBytes
            {
                internal byte[]? Value;
                internal nint Pointer;
                private GCHandle actualPin;
                private bool pinAttempted, pinReturned, pinned;
                private bool ownsBytes;
                internal void AllocateAndPin(int length)
                {
                    Value = new byte[length];
                    ownsBytes = true;
                    Pin();
                }
                internal void BorrowAndPin(byte[] actual)
                {
                    Value = actual;
                    Pin();
                }
                private void Pin()
                {
                    pinAttempted = true;
                    actualPin = GCHandle.Alloc(Value!, GCHandleType.Pinned);
                    pinReturned = true;
                    pinned = true;
                    Pointer = actualPin.AddrOfPinnedObject();
                }
                internal void ReleasePin()
                {
                    if (pinAttempted && !pinReturned)
                        throw new InvalidOperationException("The actual Linux native buffer pin is unconfirmed.");
                    if (pinned)
                    {
                        // Free mutates its struct before the internal native
                        // call. Preserve our original exact handle on any B.
                        var retiring = actualPin;
                        retiring.Free();
                        actualPin = default;
                        pinned = false;
                        Pointer = 0;
                    }
                    // Scratch belongs to PhysicalPipe. Control buffers contain
                    // only poll descriptors/counters and need no secret wipe.
                    if (ownsBytes) Value = null;
                }
            }

            private static SocketError MapSocketError(int nativeError) => nativeError switch
            {
                13 => SocketError.AccessDenied, // EACCES
                98 => SocketError.AddressAlreadyInUse, // EADDRINUSE
                99 => SocketError.AddressNotAvailable, // EADDRNOTAVAIL
                97 => SocketError.AddressFamilyNotSupported, // EAFNOSUPPORT
                11 => SocketError.WouldBlock, // EAGAIN
                114 => SocketError.AlreadyInProgress, // EALREADY
                9 => SocketError.OperationAborted, // EBADF
                125 => SocketError.OperationAborted, // ECANCELED
                103 => SocketError.ConnectionAborted, // ECONNABORTED
                111 => SocketError.ConnectionRefused, // ECONNREFUSED
                104 => SocketError.ConnectionReset, // ECONNRESET
                89 => SocketError.DestinationAddressRequired, // EDESTADDRREQ
                14 => SocketError.Fault, // EFAULT
                112 => SocketError.HostDown, // EHOSTDOWN
                6 => SocketError.HostNotFound, // ENXIO
                113 => SocketError.HostUnreachable, // EHOSTUNREACH
                115 => SocketError.InProgress, // EINPROGRESS
                4 => SocketError.Interrupted, // EINTR
                22 => SocketError.InvalidArgument, // EINVAL
                106 => SocketError.IsConnected, // EISCONN
                24 => SocketError.TooManyOpenSockets, // EMFILE
                90 => SocketError.MessageSize, // EMSGSIZE
                100 => SocketError.NetworkDown, // ENETDOWN
                102 => SocketError.NetworkReset, // ENETRESET
                101 => SocketError.NetworkUnreachable, // ENETUNREACH
                23 => SocketError.TooManyOpenSockets, // ENFILE
                105 => SocketError.NoBufferSpaceAvailable, // ENOBUFS
                61 => SocketError.NoData, // ENODATA
                2 => SocketError.AddressNotAvailable, // ENOENT
                92 => SocketError.ProtocolOption, // ENOPROTOOPT
                107 => SocketError.NotConnected, // ENOTCONN
                88 => SocketError.NotSocket, // ENOTSOCK
                95 => SocketError.OperationNotSupported, // ENOTSUP
                1 => SocketError.AccessDenied, // EPERM
                32 => SocketError.Shutdown, // EPIPE
                96 => SocketError.ProtocolFamilyNotSupported, // EPFNOSUPPORT
                93 => SocketError.ProtocolNotSupported, // EPROTONOSUPPORT
                91 => SocketError.ProtocolType, // EPROTOTYPE
                94 => SocketError.SocketNotSupported, // ESOCKTNOSUPPORT
                108 => SocketError.Disconnecting, // ESHUTDOWN
                0 => SocketError.Success, // SUCCESS
                110 => SocketError.TimedOut, // ETIMEDOUT
                _ => SocketError.SocketError
            };

            // Qualified LP64 glibc primitive ABI. Buffer addresses are genuine
            // held pins; no managed array/struct peer factory runs at this edge.
            [DllImport("libc.so.6", EntryPoint = "read", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, SetLastError = true)]
            private static extern nint NativeRead(int descriptor, nint buffer, nuint count);
            [DllImport("libc.so.6", EntryPoint = "write", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, SetLastError = true)]
            private static extern nint NativeWrite(int descriptor, nint buffer, nuint count);
            [DllImport("libc.so.6", EntryPoint = "poll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, SetLastError = true)]
            private static extern int NativePoll(nint descriptors, nuint count, int timeout);
            [DllImport("libc.so.6", EntryPoint = "eventfd", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, SetLastError = true)]
            private static extern int NativeEventFd(uint initialValue, int flags);
            [DllImport("libc.so.6", EntryPoint = "close", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, SetLastError = true)]
            private static extern int NativeClose(int descriptor);
        }
    }
}
