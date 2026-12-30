using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

internal static partial class LinuxSecretServiceMetadataLookup
{
    // This owner is issued only by the concrete production Linux read group.
    // The ordinary metadata API and injected provider route remain unchanged.
    internal sealed class PhysicalRead : IAsyncDisposable
    {
        private static readonly AsyncLocal<ProducerFrame?> currentProducer = new();
        private readonly object gate = new();
        private readonly string service;
        private readonly string name;
        private readonly PlatformHistoricalKeyInputBudget? mutableBudget;
        private readonly ProducerFrame readFrame;
        private readonly Task<LinuxSecretServiceMetadata> readProducer;
        private readonly CancellationRegistration registration;
        private readonly NativeResource serviceError;
        private readonly NativeResource searchError;
        private readonly NativeResource items;
        private readonly NativeResource nativeService;
        private readonly NativeResource cancellable;
        private readonly NativeResource attributes;
        private readonly Utf8Attribute serviceKey;
        private readonly Utf8Attribute serviceValue;
        private readonly Utf8Attribute accountKey;
        private readonly Utf8Attribute accountValue;
        private readonly NativeResource glib;
        private readonly NativeResource gobject;
        private readonly NativeResource gio;
        private readonly NativeResource secret;
        private readonly PhysicalResource[] retirementOrder;
        private CancellationToken token;
        private bool readAdmitted;
        private Exception? schedulingFailure;
        private Exception? frameRetirementFailure;
        private Task? physicalClose;
        private IntPtr unrefItem;

        internal PhysicalRead(string service, string name, PlatformHistoricalKeyInputBudget? mutableBudget = null)
        {
            this.mutableBudget = mutableBudget;
            this.service = service;
            this.name = name;
            readFrame = new(this, this, null);
            // Keep the actual scheduled task before Task.Start can reach the
            // scheduler. No Task.Run return is the first custody boundary.
            readProducer = new Task<LinuxSecretServiceMetadata>(ReadActual,
                CancellationToken.None, TaskCreationOptions.DenyChildAttach);
            registration = new(this);
            serviceError = new(this, NativeKind.Error, registration);
            searchError = new(this, NativeKind.Error, registration);
            items = new(this, NativeKind.Items, registration);
            nativeService = new(this, NativeKind.Object, registration, items);
            cancellable = new(this, NativeKind.Object, registration, nativeService);
            attributes = new(this, NativeKind.Table, registration, items, nativeService, cancellable);
            serviceKey = new(this, attributes);
            serviceValue = new(this, attributes);
            accountKey = new(this, attributes);
            accountValue = new(this, attributes);
            glib = new(this, NativeKind.Library, serviceError, searchError, items, attributes,
                serviceKey, serviceValue, accountKey, accountValue);
            gobject = new(this, NativeKind.Library, items, nativeService, cancellable);
            gio = new(this, NativeKind.Library, registration, cancellable);
            secret = new(this, NativeKind.Library, items, nativeService, cancellable);
            retirementOrder = [registration, items, serviceError, searchError, nativeService,
                cancellable, attributes, serviceKey, serviceValue, accountKey, accountValue,
                secret, gio, gobject, glib];
        }

        internal Task<LinuxSecretServiceMetadata> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(name);
            if (service.Contains('\0') || name.Contains('\0'))
                throw new ArgumentException("Secret metadata attributes must not contain NUL characters.");
            lock (gate)
            {
                if (readAdmitted || physicalClose is not null)
                    throw new InvalidOperationException("The actual Linux metadata read is already admitted or closing.");
                token = cancellationToken;
                readFrame.Previous = currentProducer.Value;
                readAdmitted = true;
                try { readProducer.Start(TaskScheduler.Default); }
                catch (Exception error)
                {
                    // A scheduler may have admitted work before reporting its
                    // failure. Keep the exact task and every borrowed owner.
                    schedulingFailure = error;
                    throw;
                }
                return readProducer;
            }
        }

        private LinuxSecretServiceMetadata ReadActual()
        {
            LinuxSecretServiceMetadata facts = default;
            Exception? first = null;
            try
            {
                currentProducer.Value = readFrame;
                readFrame.Active = true;
                token.ThrowIfCancellationRequested();
                glib.Value = NativeLibrary.Load(LibGlib);
                gobject.Value = NativeLibrary.Load(LibGObject);
                unrefItem = NativeLibrary.GetExport(gobject.Value, "g_object_unref");
                attributes.Value = g_hash_table_new(
                    NativeLibrary.GetExport(glib.Value, "g_str_hash"),
                    NativeLibrary.GetExport(glib.Value, "g_str_equal"));
                if (attributes.Value == IntPtr.Zero)
                    throw new InvalidOperationException("Could not allocate Linux secret metadata attributes.");
                serviceKey.Allocate("service");
                serviceValue.Allocate(service);
                g_hash_table_insert(attributes.Value, serviceKey.Value, serviceValue.Value);
                accountKey.Allocate("account");
                accountValue.Allocate(name);
                g_hash_table_insert(attributes.Value, accountKey.Value, accountValue.Value);
                // Explicit held library references outlive every native object
                // and the fixed cancellation callback that borrows its target.
                gio.Value = NativeLibrary.Load(LibGio);
                cancellable.Value = g_cancellable_new();
                if (cancellable.Value == IntPtr.Zero)
                    throw new InvalidOperationException("Could not allocate Linux secret metadata cancellation.");
                registration.Register(token);
                secret.Value = NativeLibrary.Load(LibSecret);
                nativeService.Value = secret_service_get_sync(0, cancellable.Value, out serviceError.Value);
                ThrowIfFailed(serviceError.Value, token);
                if (nativeService.Value == IntPtr.Zero)
                    throw new InvalidOperationException("Linux Secret Service metadata is unavailable.");
                items.Value = secret_service_search_sync(nativeService.Value, IntPtr.Zero,
                    attributes.Value, SearchAll, cancellable.Value, out searchError.Value);
                ThrowIfFailed(searchError.Value, token);
                var matching = 0;
                var locked = 0;
                for (var node = items.Value; node != IntPtr.Zero;)
                {
                    var entry = Marshal.PtrToStructure<NativeList>(node);
                    matching = checked(matching + 1);
                    if (secret_item_get_locked(entry.Data) != 0) locked = checked(locked + 1);
                    node = entry.Next;
                }
                token.ThrowIfCancellationRequested();
                facts = new(matching, locked);
            }
            catch (Exception error)
            {
                // Preserve the original public classification before any real
                // cached retirement can publish its independent cleanup error.
                try { first = PublicFailure(error); }
                catch (Exception classificationFailure) { first = classificationFailure; }
            }
            finally
            {
                readFrame.Active = false;
                try { currentProducer.Value = readFrame.Previous; }
                catch (Exception error)
                {
                    lock (gate) frameRetirementFailure ??= error;
                    first ??= error;
                }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return facts;
        }

        private static Exception PublicFailure(Exception error) =>
            error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                ? new InvalidOperationException("Linux production secrets require libsecret metadata support.", error)
                : error;

        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer(this, wholeRead: true);
            TaskCompletionSource<bool>? start = null;
            Task retained;
            lock (gate)
            {
                if (physicalClose is null)
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var frame = new ProducerFrame(this, this, currentProducer.Value);
                    var actual = CloseActualAsync(start.Task, frame);
                    physicalClose = actual;
                }
                retained = physicalClose;
            }
            start?.TrySetResult(true);
            return new(retained);
        }

        private async Task CloseActualAsync(Task start, ProducerFrame frame)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                currentProducer.Value = frame;
                frame.Active = true;
                bool admitted;
                lock (gate) { admitted = readAdmitted; first = schedulingFailure; }
                if (admitted && first is null)
                {
                    // A native/body failure is historical A, not evidence that
                    // any native object or borrowed pointer has retired.
                    try { await readProducer.ConfigureAwait(false); } catch (Exception) { }
                }
                lock (gate) first ??= frameRetirementFailure;
                if (first is null)
                {
                    foreach (var resource in retirementOrder)
                        try { await resource.RetireAsync().ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; }
                }
            }
            catch (Exception error) { first ??= error; }
            finally
            {
                frame.Active = false;
                try { currentProducer.Value = frame.Previous; } catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }

        private static void RequireNotCurrentProducer(object actual, bool wholeRead)
        {
            for (var frame = currentProducer.Value; frame is not null; frame = frame.Previous)
                if (frame.Active && (wholeRead ? ReferenceEquals(frame.Read, actual) : ReferenceEquals(frame.Owner, actual)))
                    throw new InvalidOperationException("The actual Linux metadata producer cannot join its own physical retirement.");
        }

        private sealed class ProducerFrame(object owner, PhysicalRead read, ProducerFrame? previous)
        {
            internal object Owner { get; } = owner;
            internal PhysicalRead Read { get; } = read;
            internal ProducerFrame? Previous = previous;
            internal volatile bool Active;
        }

        private abstract class PhysicalResource
        {
            private readonly object retirementGate = new();
            private readonly TaskCompletionSource<bool> requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly ProducerFrame frame;
            private readonly PhysicalResource[] prerequisites;
            private readonly Task physicalProducer;
            private bool started;
            protected PhysicalRead Read { get; }
            protected PhysicalResource(PhysicalRead read, params PhysicalResource[] prerequisites)
            {
                Read = read;
                this.prerequisites = prerequisites;
                frame = new(this, read, null);
                physicalProducer = CloseWhenRequestedAsync(requested.Task);
            }
            internal Task RetireAsync()
            {
                RequireNotCurrentProducer(this, wholeRead: false);
                lock (retirementGate)
                {
                    if (!started)
                    {
                        frame.Previous = currentProducer.Value;
                        started = true;
                        requested.TrySetResult(true);
                    }
                }
                return physicalProducer;
            }
            private async Task CloseWhenRequestedAsync(Task start)
            {
                Exception? first = null;
                try
                {
                    await start.ConfigureAwait(false);
                    currentProducer.Value = frame;
                    frame.Active = true;
                    foreach (var prerequisite in prerequisites)
                        try { await prerequisite.RetireAsync().ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; }
                    if (first is null) await CloseResourcesAsync().ConfigureAwait(false);
                }
                catch (Exception error) { first ??= error; }
                finally
                {
                    frame.Active = false;
                    try { currentProducer.Value = frame.Previous; } catch (Exception error) { first ??= error; }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            protected abstract Task CloseResourcesAsync();
        }

        private enum NativeKind { Library, Error, Items, Object, Table }

        private sealed class NativeResource(PhysicalRead read, NativeKind kind,
            params PhysicalResource[] prerequisites) : PhysicalResource(read, prerequisites)
        {
            internal IntPtr Value;
            protected override Task CloseResourcesAsync()
            {
                if (Value != IntPtr.Zero)
                {
                    switch (kind)
                    {
                        case NativeKind.Library: NativeLibrary.Free(Value); break;
                        case NativeKind.Error: g_error_free(Value); break;
                        case NativeKind.Items: g_list_free_full(Value, Read.unrefItem); break;
                        case NativeKind.Object: g_object_unref(Value); break;
                        case NativeKind.Table: g_hash_table_unref(Value); break;
                    }
                    Value = IntPtr.Zero;
                }
                return Task.CompletedTask;
            }
        }

        private sealed class Utf8Attribute(PhysicalRead read, PhysicalResource table) : PhysicalResource(read, table)
        {
            internal IntPtr Value;
            private byte[]? encoded;
            internal void Allocate(string text)
            {
                var count = Encoding.UTF8.GetByteCount(text);
                var length = checked(count + 1);
                Read.mutableBudget?.ReserveOwnedBytes(length);
                encoded = new byte[length];
                Encoding.UTF8.GetBytes(text, encoded);
                Read.mutableBudget?.ReserveOwnedBytes(encoded.Length);
                Value = Marshal.AllocCoTaskMem(encoded.Length);
                Marshal.Copy(encoded, 0, Value, encoded.Length);
            }
            protected override Task CloseResourcesAsync()
            {
                if (encoded is not null) CryptographicOperations.ZeroMemory(encoded);
                if (Value != IntPtr.Zero)
                {
                    if (encoded is not null) Marshal.Copy(encoded, 0, Value, encoded.Length);
                    Marshal.FreeCoTaskMem(Value);
                    Value = IntPtr.Zero;
                }
                encoded = null;
                return Task.CompletedTask;
            }
        }

        private sealed class CancellationRegistration : PhysicalResource
        {
            private readonly object callbackGate = new();
            private readonly Action callback;
            private readonly ProducerFrame callbackFrame;
            private readonly TaskCompletionSource<bool> callbackCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private CancellationTokenRegistration actual;
            private bool attempted;
            private bool adopted;
            private bool callbackStarted;
            private Exception? callbackFailure;
            internal CancellationRegistration(PhysicalRead read) : base(read)
            {
                callbackFrame = new(this, read, null);
                callback = CancelActual;
            }
            internal void Register(CancellationToken token)
            {
                // Register can synchronously invoke this exact callback. Its
                // real target, frame, task and delegate already have custody.
                attempted = true;
                actual = token.Register(callback);
                adopted = true;
            }
            private void CancelActual()
            {
                Exception? first = null;
                lock (callbackGate) callbackStarted = true;
                callbackFrame.Previous = currentProducer.Value;
                try
                {
                    currentProducer.Value = callbackFrame;
                    callbackFrame.Active = true;
                    g_cancellable_cancel(Read.cancellable.Value);
                }
                catch (Exception error) { first = error; }
                finally
                {
                    callbackFrame.Active = false;
                    try { currentProducer.Value = callbackFrame.Previous; } catch (Exception error) { first ??= error; }
                    lock (callbackGate) callbackFailure ??= first;
                    callbackCompletion.TrySetResult(true);
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            protected override async Task CloseResourcesAsync()
            {
                if (attempted && !adopted)
                    throw new InvalidOperationException("The actual Linux native cancellation registration is unconfirmed.");
                // The original stored registration remains present if its
                // real join fails. Never infer callback closure from a DTO.
                var retained = actual;
                retained.Dispose();
                lock (callbackGate)
                {
                    if (!callbackStarted) callbackCompletion.TrySetResult(true);
                }
                await callbackCompletion.Task.ConfigureAwait(false);
                Exception? first;
                lock (callbackGate) first = callbackFailure;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                actual = default;
            }
        }
    }
}
