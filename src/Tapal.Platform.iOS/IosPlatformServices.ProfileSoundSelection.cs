using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using Avalonia.Controls;
using Avalonia.iOS;
using Avalonia.Threading;
using Tapal.App.ViewModels;
using Tapal.Platform;
using UIKit;

namespace Tapal.Platform.iOS;

public sealed partial class IosPlatformServices
{
    private static NotificationSoundAssets.ProfileSoundPickerPhysical CreateOwnedSoundPicker(
        object origin, object main, Func<bool> ownsView, Func<IDisposable> enterCallback,
        Action<Exception> body, Action<Exception> retirement) =>
        new OwnedSoundPicker(origin, main, ownsView, enterCallback, body, retirement); // Pure memory, no UIKit query.

    private sealed class OwnedSoundPicker : NotificationSoundAssets.ProfileSoundPickerPhysical
    {
        private readonly object gate = new();
        private readonly object origin, main;
        private readonly Func<bool> owns;
        private readonly Func<IDisposable> enter;
        private readonly Action<Exception> observeBody, observeRetirement;
        private readonly SoundSelectionCallback callback;
        private readonly TaskCompletionSource<bool> picked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource dismissed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource stopStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource stopDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task stopRunner, closeRunner;
        private readonly List<UiInvocation> actors = new(10); // Two current-view checks, present, open, stop barrier/dismiss, fd close, native close/destroy.
        private readonly OwnedFdStream input;
        private Task<bool>? pickProducer;
        private Task<Stream>? openProducer;
        private CancellationTokenRegistration cancellationRegistration;
        private bool registrationAttempted, registrationReturned;
        private GCHandle callbackRoot;
        private bool rootAttempted, rootReturned, factoryAttempted, factoryReturned, nativeUnsettled;
        private bool closing, inputOpened;
        private readonly IDisposable?[] nativeCallbacks = new IDisposable?[8];
        private int nativeCallbackDepth;
        private IntPtr native;
        private int actualDismissalAcknowledged;
        private Exception? firstBody, firstRetirement;
        private Control? actualControl;
        private MainWindowViewModel? actualMain;
        private TopLevel? actualTopLevel;
        private UIViewControlHandle? actualHandle;
        private AvaloniaView? actualView;
        private UIWindow? actualWindow;
        private UIViewController? actualPresenter;

        internal OwnedSoundPicker(object origin, object main, Func<bool> owns, Func<IDisposable> enter,
            Action<Exception> body, Action<Exception> retirement)
        {
            this.origin = origin; this.main = main; this.owns = owns; this.enter = enter;
            observeBody = body; observeRetirement = retirement; callback = ReceiveNative;
            input = new(this); // The real stream receiver precedes native descriptor acquisition.
            stopRunner = StopCoreAsync(); closeRunner = CloseCoreAsync();
        }
        private void Body(Exception error) { lock (gate) firstBody ??= error; try { observeBody(error); } catch { } }
        private void Retirement(Exception error)
        { lock (gate) firstRetirement ??= error; try { observeRetirement(error); } catch { } }
        private static IOException Held() => new("The selected sound access has unconfirmed retirement.");
        private static IOException NativeError(int error) => new($"The selected sound native operation returned {error}.");
        private bool Current()
        {
            if (!Dispatcher.UIThread.CheckAccess() || !owns()) return false;
            if (!ReferenceEquals(actualControl?.DataContext, actualMain) ||
                !ReferenceEquals(TopLevel.GetTopLevel(actualControl!), actualTopLevel) ||
                !ReferenceEquals(actualTopLevel?.TryGetPlatformHandle(), actualHandle) ||
                !ReferenceEquals(actualHandle?.View, actualView) ||
                !ReferenceEquals(actualView?.Window, actualWindow) ||
                !ReferenceEquals(actualWindow?.RootViewController, actualPresenter)) return false;
            return actualWindow is not null && actualPresenter is not null;
        }
        private void CaptureOrigin()
        {
            if (!Dispatcher.UIThread.CheckAccess() || origin is not Control control || main is not MainWindowViewModel model ||
                !ReferenceEquals(control.DataContext, model) || !owns()) throw new InvalidOperationException("The originating sound view is no longer current.");
            actualControl = control; actualMain = model; actualTopLevel = TopLevel.GetTopLevel(control);
            actualHandle = actualTopLevel?.TryGetPlatformHandle() as UIViewControlHandle;
            actualView = actualHandle?.View as AvaloniaView;
            actualWindow = actualView?.Window; actualPresenter = actualWindow?.RootViewController;
            if (!Current()) throw new NotSupportedException("The originating native sound presenter is unavailable.");
        }
        private Task InvokeUiAsync(Action action)
        {
            UiInvocation actual;
            lock (gate)
            {
                if (actors.Count >= 10) throw Held();
                actual = new(this, action); actors.Add(actual); // Exact actor receiver before dispatcher factory.
            }
            return actual.Start();
        }
        private sealed class UiInvocation
        {
            private readonly OwnedSoundPicker owner; private readonly Action action;
            private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task runner;
            private object? actualDispatcherOperation;
            private IDisposable? actualFrame;
            private bool attempted, returned, entered, exited, started;
            private Exception? error;
            internal UiInvocation(OwnedSoundPicker owner, Action action) { this.owner = owner; this.action = action; runner = RunAsync(); }
            internal Task Start() { if (started) return settled.Task; started = true; start.TrySetResult(); return settled.Task; }
            private async Task RunAsync()
            {
                try
                {
                    await start.Task.ConfigureAwait(false); attempted = true;
                    var dispatched = Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        entered = true; Exception? first = null;
                        try { actualFrame = owner.enter(); action(); }
                        catch (Exception failure) { error ??= failure; first = failure; owner.Body(failure); }
                        finally
                        {
                            if (actualFrame is { } frame)
                            {
                                try { frame.Dispose(); actualFrame = null; }
                                catch (Exception failure) { first ??= failure; owner.Retirement(failure); }
                            }
                            exited = true;
                        }
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    });
                    actualDispatcherOperation = dispatched; returned = true;
                    await dispatched.GetTask().ConfigureAwait(false);
                    settled.TrySetResult();
                }
                catch (Exception failure) { error ??= failure; owner.Body(failure); settled.TrySetException(failure); }
            }
            internal async Task JoinAsync()
            {
                try { await settled.Task.ConfigureAwait(false); } catch { /* Native/body A remains separate. */ }
                if (attempted && (!returned || !entered || !exited || actualFrame is not null)) throw Held();
            }
        }
        public override async Task<bool> IsCurrentAsync()
        {
            var value = false;
            await InvokeUiAsync(() =>
            {
                if (!owns()) return;
                if (actualControl is null) CaptureOrigin();
                value = Current();
            }).ConfigureAwait(false);
            return value;
        }
        public override Task<bool> PickAsync(CancellationToken token)
        {
            lock (gate)
            {
                if (closing || pickProducer is not null) throw Held();
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var actual = PickCoreAsync(start.Task, token); pickProducer = actual; start.TrySetResult(); return actual;
            }
        }
        private async Task<bool> PickCoreAsync(Task start, CancellationToken token)
        {
            try
            {
                await start.ConfigureAwait(false); token.ThrowIfCancellationRequested();
                registrationAttempted = true;
                cancellationRegistration = token.UnsafeRegister(static state =>
                {
                    var actual = (OwnedSoundPicker)state!;
                    try { using var callbackFrame = actual.enter(); actual.RequestStopAsync(); }
                    catch (Exception error) { actual.Body(error); }
                }, this); registrationReturned = true;
                await InvokeUiAsync(() =>
                {
                    token.ThrowIfCancellationRequested(); if (!Current()) throw new InvalidOperationException("The originating sound view is no longer current.");
                    rootAttempted = true; callbackRoot = GCHandle.Alloc(this, GCHandleType.Normal); rootReturned = true;
                    factoryAttempted = true; nativeUnsettled = true;
                    var code = SelectionCreate(ref native); nativeUnsettled = false; factoryReturned = native != IntPtr.Zero;
                    if (code != 0 || !factoryReturned) throw NativeError(code);
                    nativeUnsettled = true;
                    code = SelectionPresent(native, actualView!.Handle, actualWindow!.Handle, actualPresenter!.Handle,
                        callback, GCHandle.ToIntPtr(callbackRoot)); nativeUnsettled = false;
                    if (code != 0) throw NativeError(code);
                }).ConfigureAwait(false);
                return await picked.Task.ConfigureAwait(false);
            }
            catch (Exception error) { Body(error); throw; }
        }
        // Called only by the native actual owner; its native callback depth holds
        // the context until this exact linked callback returns.
        private int ReceiveNative(IntPtr cookie, int kind, int value)
        {
            try
            {
                if (!Dispatcher.UIThread.CheckAccess() || !rootReturned || GCHandle.ToIntPtr(callbackRoot) != cookie) throw Held();
                if (kind == 0)
                {
                    if (nativeCallbackDepth >= nativeCallbacks.Length) throw Held();
                    nativeCallbacks[nativeCallbackDepth] = enter(); nativeCallbackDepth++;
                    return 0;
                }
                if (kind == 4)
                {
                    if (nativeCallbackDepth <= 0) throw Held();
                    var slot = nativeCallbackDepth - 1; var actual = nativeCallbacks[slot] ?? throw Held();
                    actual.Dispose(); nativeCallbacks[slot] = null; nativeCallbackDepth = slot; return 0;
                }
                using var callbackFrame = enter();
                if (kind == 1) picked.TrySetResult(value != 0);
                else if (kind == 2) dismissed.TrySetResult();
                else if (kind == 3) { var error = NativeError(value); Body(error); picked.TrySetException(error); }
                else throw Held();
                return 0;
            }
            catch (Exception error) { Body(error); Retirement(error); return 5; }
        }
        public override Task<Stream> OpenReadAsync(CancellationToken token)
        {
            lock (gate)
            {
                if (closing || openProducer is not null) throw Held();
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var actual = OpenCoreAsync(start.Task, token); openProducer = actual; start.TrySetResult(); return actual;
            }
        }
        private async Task<Stream> OpenCoreAsync(Task start, CancellationToken token)
        {
            try
            {
                await start.ConfigureAwait(false); token.ThrowIfCancellationRequested();
                await InvokeUiAsync(() =>
                {
                    token.ThrowIfCancellationRequested(); if (!Current()) throw new InvalidOperationException("The originating sound view is no longer current.");
                    nativeUnsettled = true; var error = SelectionOpen(native); nativeUnsettled = false;
                    if (error != 0) throw NativeError(error); inputOpened = true;
                }).ConfigureAwait(false);
                return input;
            }
            catch (Exception error) { Body(error); throw; }
        }
        public override ValueTask RequestStopAsync() { stopStart.TrySetResult(); return new(stopDone.Task); }
        private async Task StopCoreAsync()
        {
            Exception? first = null;
            try
            {
                await stopStart.Task.ConfigureAwait(false);
                lock (gate) closing = true;
                if (native == IntPtr.Zero)
                {
                    // Pick producer may still be preparing its real native context.
                    Task? actual; lock (gate) actual = pickProducer;
                    if (actual is not null)
                    {
                        await InvokeUiAsync(() => { }).ConfigureAwait(false); // Queue behind its actual preheld present actor.
                    }
                }
                if (native != IntPtr.Zero)
                {
                    await InvokeUiAsync(() =>
                    {
                        nativeUnsettled = true; var error = SelectionStop(native, ref actualDismissalAcknowledged); nativeUnsettled = false;
                        if (error != 0) throw NativeError(error);
                        if (actualDismissalAcknowledged != 0) dismissed.TrySetResult();
                    }).ConfigureAwait(false);
                    await dismissed.Task.ConfigureAwait(false);
                }
                picked.TrySetResult(false);
            }
            catch (Exception error) { first = error; Retirement(error); }
            if (first is null) stopDone.TrySetResult(); else stopDone.TrySetException(first);
        }
        public override ValueTask CloseInputAsync() => new(input.CloseOwnedAsync());
        private async Task CloseFdAsync()
        {
            if (native == IntPtr.Zero) return;
            await InvokeUiAsync(() =>
            {
                nativeUnsettled = true; var error = SelectionCloseInput(native); nativeUnsettled = false;
                if (error != 0) throw NativeError(error); inputOpened = false;
            }).ConfigureAwait(false);
        }
        public override ValueTask DisposeAsync() { closeStart.TrySetResult(); return new(closed.Task); }
        private async Task CloseCoreAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false);
                await RequestStopAsync().ConfigureAwait(false); // Seal/request actual dismissal before picker join.
                Task? pick, open; lock (gate) { pick = pickProducer; open = openProducer; }
                if (pick is not null) try { await pick.ConfigureAwait(false); } catch { }
                if (open is not null) try { await open.ConfigureAwait(false); } catch { }
                await input.CloseOwnedAsync().ConfigureAwait(false);
                if (registrationAttempted && !registrationReturned) throw Held();
                if (registrationReturned) { await cancellationRegistration.DisposeAsync().ConfigureAwait(false); registrationReturned = false; }
                UiInvocation[] actualActors; lock (gate) actualActors = actors.ToArray();
                foreach (var actor in actualActors) await actor.JoinAsync().ConfigureAwait(false);
                if (nativeUnsettled || nativeCallbackDepth != 0 || (factoryAttempted && !factoryReturned)) throw Held();
                if (native != IntPtr.Zero)
                {
                    await InvokeUiAsync(() =>
                    {
                        nativeUnsettled = true; var error = SelectionClose(native); nativeUnsettled = false;
                        if (error != 0) throw NativeError(error);
                    }).ConfigureAwait(false);
                    await InvokeUiAsync(() =>
                    {
                        nativeUnsettled = true; var error = SelectionDestroy(native); nativeUnsettled = false;
                        if (error != 0) throw NativeError(error); native = IntPtr.Zero;
                    }).ConfigureAwait(false);
                }
                if (rootAttempted && !rootReturned) throw Held();
                if (rootReturned) { var actual = callbackRoot; actual.Free(); rootReturned = false; }
                lock (gate) first = firstRetirement;
            }
            catch (Exception error) { first = error; Retirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }

        private sealed class OwnedFdStream(OwnedSoundPicker owner) : Stream
        {
            private readonly object gate = new();
            private ReadInvocation? read;
            private Task? close;
            private bool closing;
            public override bool CanRead => !closing;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
            public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default)
            {
                token.ThrowIfCancellationRequested();
                ReadInvocation actual;
                lock (gate)
                {
                    if (closing || !owner.inputOpened || read is not null) throw Held();
                    actual = new(owner, destination, token); read = actual; // Receiver, worker and task before pin/native read.
                    return new(ReadAndRetireAsync(actual)); // Start admission is indivisible with the real stream seal.
                }
            }
            private async Task<int> ReadAndRetireAsync(ReadInvocation actual)
            {
                Exception? first = null; int result = 0;
                try { result = await actual.StartAsync().ConfigureAwait(false); }
                catch (Exception error) { first = error; owner.Body(error); }
                try { await actual.CloseAsync().ConfigureAwait(false); lock (gate) if (ReferenceEquals(read, actual)) read = null; }
                catch (Exception error) { first ??= error; owner.Retirement(error); }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                return result;
            }
            internal Task CloseOwnedAsync()
            {
                lock (gate)
                {
                    if (close is not null) return close;
                    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    closing = true; close = CloseCoreAsync(start.Task); start.TrySetResult(); return close;
                }
            }
            private async Task CloseCoreAsync(Task start)
            {
                await start.ConfigureAwait(false);
                ReadInvocation? actual; lock (gate) actual = read;
                if (actual is not null) await actual.CloseAsync().ConfigureAwait(false);
                await owner.CloseFdAsync().ConfigureAwait(false); // FD first, then native successful scope stop.
            }
            protected override void Dispose(bool disposing) { if (disposing) CloseOwnedAsync().GetAwaiter().GetResult(); base.Dispose(disposing); }
            public override ValueTask DisposeAsync() => new(CloseOwnedAsync());
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long length) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
        private sealed class ReadInvocation
        {
            private readonly object gate = new();
            private readonly OwnedSoundPicker owner;
            private readonly Memory<byte> destination;
            private readonly CancellationToken token;
            private readonly Thread worker;
            private readonly TaskCompletionSource<int> produced = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task closeRunner;
            private GCHandle pin;
            private ArraySegment<byte> actualArray;
            private bool startAttempted, startReturned, workerEntered, workerExited, pinAttempted, pinned, started, nativeAttempted, nativeReturned;
            private Exception? body;
            private IDisposable? actualFrame;
            internal ReadInvocation(OwnedSoundPicker owner, Memory<byte> destination, CancellationToken token)
            {
                this.owner = owner; this.destination = destination; this.token = token;
                worker = new(Work) { IsBackground = true, Name = "Tapal sound input" }; closeRunner = CloseCoreAsync();
            }
            internal Task<int> StartAsync()
            {
                lock (gate)
                {
                    if (started) return produced.Task; started = true;
                    try { startAttempted = true; worker.Start(); startReturned = true; }
                    catch (Exception error) { body = error; owner.Body(error); produced.TrySetException(error); }
                }
                return produced.Task;
            }
            private void Work()
            {
                Exception? first = null; int result = 0;
                try
                {
                    lock (gate) workerEntered = true;
                    actualFrame = owner.enter(); token.ThrowIfCancellationRequested();
                    if (!MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)destination, out actualArray) || actualArray.Array is null)
                        throw new NotSupportedException("The sound input requires its actual retained import array.");
                    pinAttempted = true; pin = GCHandle.Alloc(actualArray.Array, GCHandleType.Pinned); pinned = true;
                    var pointer = IntPtr.Add(pin.AddrOfPinnedObject(), actualArray.Offset);
                    nativeAttempted = true; var error = SelectionRead(owner.native, pointer, destination.Length, ref result); nativeReturned = true;
                    if (error != 0) throw NativeError(error);
                    if (result < 0 || result > destination.Length) throw Held();
                }
                catch (Exception error) { first = error; lock (gate) body ??= error; owner.Body(error); }
                finally
                {
                    if (actualFrame is { } frame)
                    {
                        try { frame.Dispose(); actualFrame = null; }
                        catch (Exception error) { first ??= error; owner.Retirement(error); }
                    }
                    lock (gate) workerExited = true;
                }
                if (first is null) produced.TrySetResult(result); else produced.TrySetException(first);
            }
            internal Task CloseAsync() { closeStart.TrySetResult(); return closed.Task; }
            private async Task CloseCoreAsync()
            {
                Exception? first = null;
                try
                {
                    await closeStart.Task.ConfigureAwait(false);
                    bool attempted, returned; lock (gate) { attempted = startAttempted; returned = startReturned; }
                    if (attempted && !returned) throw Held(); // Failed Start has no guessed OS-thread confirmation.
                    if (returned)
                    {
                        try { await produced.Task.ConfigureAwait(false); } catch { }
                        worker.Join(); // Exact actual worker exit, independent of its result task.
                        lock (gate) if (!workerEntered || !workerExited || actualFrame is not null) throw Held();
                    }
                    if (nativeAttempted && !nativeReturned) throw Held();
                    if (pinAttempted && !pinned) throw Held();
                    if (pinned) { var actualPin = pin; actualPin.Free(); pinned = false; }
                }
                catch (Exception error) { first = error; owner.Retirement(error); }
                if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SoundSelectionCallback(IntPtr cookie, int kind, int value);
    [DllImport("__Internal", EntryPoint = "tapal_sound_selection_create_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int SelectionCreate(ref IntPtr context);
    [DllImport("__Internal", EntryPoint = "tapal_sound_selection_present_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int SelectionPresent(IntPtr context, IntPtr view, IntPtr window, IntPtr presenter, SoundSelectionCallback callback, IntPtr cookie);
    [DllImport("__Internal", EntryPoint = "tapal_sound_selection_stop_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int SelectionStop(IntPtr context, ref int actualDismissalAcknowledged);
    [DllImport("__Internal", EntryPoint = "tapal_sound_selection_open_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int SelectionOpen(IntPtr context);
    [DllImport("__Internal", EntryPoint = "tapal_sound_selection_read_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int SelectionRead(IntPtr context, IntPtr bytes, int count, ref int actual);
    [DllImport("__Internal", EntryPoint = "tapal_sound_selection_close_input_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int SelectionCloseInput(IntPtr context);
    [DllImport("__Internal", EntryPoint = "tapal_sound_selection_close_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int SelectionClose(IntPtr context);
    [DllImport("__Internal", EntryPoint = "tapal_sound_selection_destroy_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)] private static extern int SelectionDestroy(IntPtr context);
}
