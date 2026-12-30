using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Security;
using Tapal.Platform;

namespace Tapal.Platform.iOS;

public sealed partial class IosKeychainSecretStore
{
    private const int MaximumSelectedPhysicalReads = 64;
    private readonly object selectedReadGate = new();
    private readonly HashSet<PlatformSecretReadOperation> selectedReads = new();

    private PlatformSecretReadOperation ReservePhysicalRead(string name) => ReservePhysicalRead(name, null);

    private PlatformSecretReadOperation ReservePhysicalRead(string name, PlatformHistoricalKeyInputBudget? mutableBudget)
    {
        ValidateName(name);
        ThrowIfDisposed();
        lock (selectedReadGate)
        {
            if (selectedReads.Count == MaximumSelectedPhysicalReads)
                throw new InvalidOperationException("The iOS selected secret read limit is held.");
            // All group fields, native slots and blocked child-close producers
            // exist in memory before the receiving caller can launch SDK work.
            mutableBudget?.ReserveKnownControls(32768, 512);
            var group = new SelectedReadGroup(this, name);
            var actual = new PlatformSecretReadOperation(
                name, group.ReadAsync, ConfirmPhysicalReadRetirement, mutableBudget);
            actual.ReserveActualPhysicalOwner(group);
            selectedReads.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalReadRetirement(PlatformSecretReadOperation actual, Task retained)
    {
        lock (selectedReadGate)
        {
            actual.RequireActualProviderRetirement(retained);
            if (!selectedReads.Contains(actual))
                throw new InvalidOperationException("The actual iOS secret retirement is unconfirmed.");
            selectedReads.Remove(actual);
        }
    }

    private sealed class SelectedReadGroup : IAsyncDisposable
    {
        private static readonly AsyncLocal<PhysicalProducerFrame?> currentProducer = new();
        private readonly object admissionGate = new();
        private readonly IosKeychainSecretStore store;
        private readonly string reservedName;
        private PlatformSecretReadOperation? actualOperation;
        private readonly ManagedBuffer nameBytes;
        private readonly ManagedBuffer nameHash;
        private readonly ManagedBuffer copied;
        private readonly NativeResult result;
        private readonly NativeReference query;
        private readonly NativeString service;
        private readonly NativeString account;
        private readonly FrameworkReference securityFramework;
        private readonly FrameworkReference coreFramework;
        private readonly ProcessGate processGate;
        private Task<string?>? readProducer;
        private Task? physicalClose;
        private Exception? readFrameRetirementFailure;

        internal SelectedReadGroup(IosKeychainSecretStore store, string name)
        {
            this.store = store;
            reservedName = name;
            nameBytes = new(this);
            nameHash = new(this);
            copied = new(this);
            result = new(this, copied);
            query = new(this, result);
            service = new(this, query);
            account = new(this, query);
            securityFramework = new(this, query);
            coreFramework = new(this, service, account, query, result);
            processGate = new(this);
        }

        internal Task<string?> ReadAsync(PlatformSecretReadOperation operation,
            string name, CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> start;
            Task<string?> retained;
            lock (admissionGate)
            {
                if (readProducer is not null || physicalClose is not null)
                    throw new InvalidOperationException("The actual iOS secret read is already admitted or closing.");
                if (!string.Equals(reservedName, name, StringComparison.Ordinal))
                    throw new InvalidOperationException("The actual iOS read is bound to another secret name.");
                actualOperation = operation;
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var frame = new PhysicalProducerFrame(this, this, currentProducer.Value);
                var actual = ReadActualAsync(start.Task, frame, cancellationToken);
                readProducer = retained = actual;
            }
            start.TrySetResult(true);
            return retained;
        }

        private async Task<string?> ReadActualAsync(Task start, PhysicalProducerFrame frame,
            CancellationToken cancellationToken)
        {
            string? value = null;
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                currentProducer.Value = frame;
                frame.Active = true;
                store.ThrowIfDisposed();
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                processGate.Acquired = true;
                store.ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                value = ReadNativeCore();
            }
            catch (Exception error) { first = error; }
            finally
            {
                frame.Active = false;
                try { currentProducer.Value = frame.Previous; }
                catch (Exception error)
                {
                    lock (admissionGate) readFrameRetirementFailure ??= error;
                    first ??= error;
                }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return value;
        }

        private string? ReadNativeCore()
        {
            nameBytes.Allocate((nuint)Encoding.UTF8.GetByteCount(reservedName));
            Encoding.UTF8.GetBytes(reservedName.AsSpan(), nameBytes.Bytes!.AsSpan());
            nameHash.Allocate(32);
            SHA256.HashData(nameBytes.Bytes!, nameHash.Bytes!);
            actualOperation!.ReserveMutableControls(256, 4);
            var storageKey = Convert.ToHexString(nameHash.Bytes!);

            // These actual loader references also retain the borrowed constant
            // and callback addresses until every dependent CF owner is closed.
            coreFramework.Pointer = NativeLibrary.Load(SelectedKeychainNative.CoreFoundationLibrary);
            securityFramework.Pointer = NativeLibrary.Load(SelectedKeychainNative.SecurityLibrary);
            service.Create(ServiceName);
            account.Create(storageKey);
            query.Pointer = SelectedKeychainNative.CFDictionaryCreateMutable(IntPtr.Zero, 0,
                NativeLibrary.GetExport(coreFramework.Pointer, "kCFTypeDictionaryKeyCallBacks"),
                NativeLibrary.GetExport(coreFramework.Pointer, "kCFTypeDictionaryValueCallBacks"));
            if (query.Pointer == IntPtr.Zero) throw new OutOfMemoryException();
            var nativeSecurity = securityFramework.Pointer;
            SelectedKeychainNative.CFDictionarySetValue(query.Pointer,
                SelectedKeychainNative.BorrowConstant(nativeSecurity, "kSecClass"),
                SelectedKeychainNative.BorrowConstant(nativeSecurity, "kSecClassGenericPassword"));
            SelectedKeychainNative.CFDictionarySetValue(query.Pointer,
                SelectedKeychainNative.BorrowConstant(nativeSecurity, "kSecAttrService"), service.Pointer);
            SelectedKeychainNative.CFDictionarySetValue(query.Pointer,
                SelectedKeychainNative.BorrowConstant(nativeSecurity, "kSecAttrAccount"), account.Pointer);
            SelectedKeychainNative.CFDictionarySetValue(query.Pointer,
                SelectedKeychainNative.BorrowConstant(nativeSecurity, "kSecMatchLimit"),
                SelectedKeychainNative.BorrowConstant(nativeSecurity, "kSecMatchLimitOne"));
            SelectedKeychainNative.CFDictionarySetValue(query.Pointer,
                SelectedKeychainNative.BorrowConstant(nativeSecurity, "kSecReturnData"),
                SelectedKeychainNative.BorrowConstant(coreFramework.Pointer, "kCFBooleanTrue"));

            // The out value lands in its genuine slot before any status/error
            // classification, native length query or managed copy can fail.
            var status = SelectedKeychainNative.SecItemCopyMatching(query.Pointer, out result.Pointer);
            result.ReturnedStatus = status;
            if (status == (int)SecStatusCode.ItemNotFound) return null;
            if (status != (int)SecStatusCode.Success || result.Pointer == IntPtr.Zero)
                throw SecureStorageFailure("read", (SecStatusCode)status);

            var registry = string.Equals(reservedName, SecretRegistryStorage.Name, StringComparison.Ordinal);
            var nativeLength = (nuint)SelectedKeychainNative.CFDataGetLength(result.Pointer);
            if (registry && nativeLength > (nuint)MaximumRegistryUtf8Bytes)
                throw RegistryUnavailable();
            copied.Allocate(nativeLength);
            var bytes = copied.Bytes!;
            if (bytes.Length > 0)
                Marshal.Copy(SelectedKeychainNative.CFDataGetBytePtr(result.Pointer), bytes, 0, bytes.Length);
            if (!registry) return actualOperation!.CompleteDecodedSecret(Encoding.UTF8, bytes);
            if (bytes.Length > MaximumRegistryUtf8Bytes || (nuint)bytes.Length != nativeLength)
                throw RegistryUnavailable();
            try
            {
                if (StrictRegistryUtf8.GetCharCount(bytes) > MaximumRegistryUtf16Units) throw RegistryUnavailable();
                return actualOperation!.CompleteDecodedSecret(StrictRegistryUtf8, bytes);
            }
            catch (DecoderFallbackException) { throw RegistryUnavailable(); }
        }

        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer(this, wholeGroup: true);
            TaskCompletionSource<bool>? start = null;
            Task retained;
            lock (admissionGate)
            {
                if (physicalClose is null)
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var frame = new PhysicalProducerFrame(this, this, currentProducer.Value);
                    var actual = CloseActualAsync(start.Task, frame);
                    physicalClose = actual;
                }
                retained = physicalClose;
            }
            start?.TrySetResult(true);
            return new(retained);
        }

        private async Task CloseActualAsync(Task start, PhysicalProducerFrame frame)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                currentProducer.Value = frame;
                frame.Active = true;
                Task<string?>? actualRead;
                lock (admissionGate) actualRead = readProducer;
                if (actualRead is not null)
                {
                    // ReadActualAsync records context retirement separately and
                    // propagates historical read A only after its actual finally.
                    try { await actualRead.ConfigureAwait(false); }
                    catch (Exception) { }
                }
                lock (admissionGate) first = readFrameRetirementFailure;
                if (first is null)
                {
                    // Each child task is a preowned actual producer. Dependencies
                    // are exact object edges, never a caller-supplied close flag.
                    try { await nameBytes.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await nameHash.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await copied.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await result.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await query.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await account.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await service.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await securityFramework.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await coreFramework.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                }
            }
            catch (Exception error) { first ??= error; }
            finally
            {
                frame.Active = false;
                try { currentProducer.Value = frame.Previous; }
                catch (Exception error) { first ??= error; }
            }
            // Context and every higher physical owner retire before the actual
            // process gate. A failed higher join retains that exact lower gate.
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            await processGate.RetireAsync().ConfigureAwait(false);
        }

        private static void RequireNotCurrentProducer(object actual, bool wholeGroup)
        {
            for (var frame = currentProducer.Value; frame is not null; frame = frame.Previous)
                if (frame.Active && (wholeGroup
                    ? ReferenceEquals(frame.Group, actual)
                    : ReferenceEquals(frame.Owner, actual)))
                    throw new InvalidOperationException("The actual iOS secret producer cannot join its own physical retirement.");
        }

        private sealed class PhysicalProducerFrame(object owner, SelectedReadGroup group,
            PhysicalProducerFrame? previous)
        {
            internal object Owner { get; } = owner;
            internal SelectedReadGroup Group { get; } = group;
            internal PhysicalProducerFrame? Previous = previous;
            internal volatile bool Active;
        }

        private abstract class PhysicalResource
        {
            private readonly object retirementGate = new();
            private readonly TaskCompletionSource<bool> requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly PhysicalProducerFrame frame;
            private readonly Task physicalProducer;
            private bool started;

            protected PhysicalResource(SelectedReadGroup group, params PhysicalResource[] prerequisites)
            {
                frame = new(this, group, previous: null);
                // The actual blocked close task exists before the derived owner
                // can allocate a buffer or receive any native return value.
                physicalProducer = CloseWhenRequestedAsync(requested.Task, prerequisites);
            }

            internal Task RetireAsync()
            {
                RequireNotCurrentProducer(this, wholeGroup: false);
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

            private async Task CloseWhenRequestedAsync(Task requested, PhysicalResource[] prerequisites)
            {
                Exception? first = null;
                try
                {
                    await requested.ConfigureAwait(false);
                    currentProducer.Value = frame;
                    frame.Active = true;
                    foreach (var actual in prerequisites)
                        await actual.RetireAsync().ConfigureAwait(false);
                    ClosePhysical();
                }
                catch (Exception error) { first = error; }
                finally
                {
                    frame.Active = false;
                    try { currentProducer.Value = frame.Previous; }
                    catch (Exception error) { first ??= error; }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }

            protected abstract void ClosePhysical();
        }

        private sealed class ManagedBuffer(SelectedReadGroup group) : PhysicalResource(group)
        {
            internal byte[]? Bytes;
            internal void Allocate(nuint length)
            {
                var actualLength = checked((int)length);
                group.actualOperation!.ReserveMutableByteDestination(actualLength);
                Bytes = new byte[actualLength];
            }
            protected override void ClosePhysical()
            {
                if (Bytes is null) return;
                CryptographicOperations.ZeroMemory(Bytes);
                Bytes = null;
            }
        }

        private class NativeReference(SelectedReadGroup group, params PhysicalResource[] prerequisites)
            : PhysicalResource(group, prerequisites)
        {
            internal IntPtr Pointer;
            protected override void ClosePhysical()
            {
                if (Pointer == IntPtr.Zero) return;
                SelectedKeychainNative.CFRelease(Pointer);
                Pointer = IntPtr.Zero;
            }
        }

        private sealed class NativeResult(SelectedReadGroup group, ManagedBuffer copied)
            : NativeReference(group, copied)
        {
            internal int? ReturnedStatus;
            protected override void ClosePhysical()
            {
                if (Pointer != IntPtr.Zero && ReturnedStatus != (int)SecStatusCode.Success)
                    throw new InvalidOperationException("iOS Keychain output ownership is unconfirmed.");
                base.ClosePhysical();
            }
        }

        private sealed class NativeString(SelectedReadGroup group, NativeReference query)
            : NativeReference(group, query)
        {
            private string? input;
            private GCHandle pinnedInput;
            internal void Create(string value)
            {
                var actualInput = input = value;
                pinnedInput = GCHandle.Alloc(actualInput, GCHandleType.Pinned);
                Pointer = SelectedKeychainNative.CFStringCreateWithCharacters(
                    IntPtr.Zero, pinnedInput.AddrOfPinnedObject(), actualInput.Length);
                if (Pointer == IntPtr.Zero) throw new OutOfMemoryException();
            }
            protected override void ClosePhysical()
            {
                base.ClosePhysical();
                if (pinnedInput.IsAllocated)
                {
                    // Free a copy; a failing native bridge must not erase the
                    // genuine stored handle before its retirement is confirmed.
                    var actualPin = pinnedInput;
                    actualPin.Free();
                    pinnedInput = default;
                }
                input = null;
            }
        }

        private sealed class FrameworkReference(SelectedReadGroup group, params PhysicalResource[] prerequisites)
            : PhysicalResource(group, prerequisites)
        {
            internal IntPtr Pointer;
            protected override void ClosePhysical()
            {
                if (Pointer == IntPtr.Zero) return;
                NativeLibrary.Free(Pointer);
                Pointer = IntPtr.Zero;
            }
        }

        private sealed class ProcessGate(SelectedReadGroup group) : PhysicalResource(group)
        {
            internal bool Acquired;
            protected override void ClosePhysical()
            {
                if (!Acquired) return;
                gate.Release();
                Acquired = false;
            }
        }
    }
}
