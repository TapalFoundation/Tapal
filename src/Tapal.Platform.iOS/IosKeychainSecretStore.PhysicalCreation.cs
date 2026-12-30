using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Security;
using Tapal.Platform;

namespace Tapal.Platform.iOS;

public sealed partial class IosKeychainSecretStore
{
    private const int MaximumSelectedPhysicalCreations = 64;
    private readonly object selectedCreationGate = new();
    private readonly HashSet<PlatformSecretCreationOperation> selectedCreations = new(MaximumSelectedPhysicalCreations);

    private PlatformSecretCreationOperation ReservePhysicalCreation(string name)
    {
        ValidateName(name);
        ThrowIfDisposed();
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
            throw new PlatformNotSupportedException("The fixed iOS registry requires its actual registry transaction owner.");
        lock (selectedCreationGate)
        {
            if (selectedCreations.Count == MaximumSelectedPhysicalCreations)
                throw new InvalidOperationException("The iOS selected secret creation limit is held.");
            // All group fields, native slots and blocked child-close producers
            // exist in memory before the receiving caller can launch SDK work.
            var group = new SelectedCreationGroup(this, name);
            var actual = new PlatformSecretCreationOperation(
                name, group.CreateAsync, ConfirmPhysicalCreationRetirement);
            actual.RetainActual(group, lower: true);
            selectedCreations.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalCreationRetirement(PlatformSecretCreationOperation actual)
    {
        lock (selectedCreationGate)
        {
            if (!selectedCreations.Contains(actual))
                throw new InvalidOperationException("The actual iOS secret retirement is unconfirmed.");
            selectedCreations.Remove(actual);
        }
    }

    private sealed class SelectedCreationGroup : IAsyncDisposable
    {
        private static readonly AsyncLocal<PhysicalProducerFrame?> currentProducer = new();
        private readonly object admissionGate = new();
        private readonly IosKeychainSecretStore store;
        private readonly string reservedName;
        private readonly ManagedBuffer nameBytes;
        private readonly ManagedBuffer nameHash;
        private readonly ManagedBuffer copied;
        private readonly NativeResult result;
        private readonly NativeReference query;
        private readonly NativeReference record;
        private readonly NativeData candidate;
        private string? actualProduced;
        private int? addStatus;
        private readonly NativeString service;
        private readonly NativeString account;
        private readonly FrameworkReference securityFramework;
        private readonly FrameworkReference coreFramework;
        private readonly ProcessGate processGate;
        private Task<string>? creationProducer;
        private Task? physicalClose;
        private Exception? creationFrameRetirementFailure;

        internal SelectedCreationGroup(IosKeychainSecretStore store, string name)
        {
            this.store = store;
            reservedName = name;
            nameBytes = new(this);
            nameHash = new(this);
            copied = new(this);
            result = new(this, copied);
            query = new(this, result);
            record = new(this);
            candidate = new(this, record);
            service = new(this, query, record);
            account = new(this, query, record);
            securityFramework = new(this, query, record);
            coreFramework = new(this, service, account, query, result, candidate, record);
            processGate = new(this);
        }

        internal Task<string> CreateAsync(PlatformSecretCreationOperation operation,
            string name, string value, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(value);
            TaskCompletionSource<bool> start;
            Task<string> retained;
            lock (admissionGate)
            {
                if (creationProducer is not null || physicalClose is not null)
                    throw new InvalidOperationException("The actual iOS creation is already admitted or closing.");
                if (!string.Equals(reservedName, name, StringComparison.Ordinal))
                    throw new InvalidOperationException("The actual iOS creation is bound to another secret name.");
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var frame = new PhysicalProducerFrame(this, this, currentProducer.Value);
                creationProducer = retained = CreateActualAsync(start.Task, frame, operation, value, cancellationToken);
            }
            start.TrySetResult(true);
            return retained;
        }

        private async Task<string> CreateActualAsync(Task start, PhysicalProducerFrame frame,
            PlatformSecretCreationOperation operation, string value, CancellationToken cancellationToken)
        {
            string? produced = null;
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
                RequireBoundedRegistryPublication(reservedName, value);
                PrepareIdentity();
                candidate.Create(value);
                record.Pointer = CreateDictionary();
                SetIdentity(record.Pointer);
                Set(record.Pointer, "kSecValueData", candidate.Pointer);
                Set(record.Pointer, "kSecAttrAccessible",
                    SelectedKeychainNative.BorrowConstant(securityFramework.Pointer, "kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly"));
                // Add-only: a null result matches the original native binding.
                addStatus = SelectedKeychainCreationNative.SecItemAdd(record.Pointer, IntPtr.Zero);
                if (addStatus == (int)SecStatusCode.Success) produced = value;
                else if (addStatus == (int)SecStatusCode.DuplicateItem)
                    produced = ReadNativeCore() ?? throw new InvalidOperationException(
                        "iOS Keychain's existing Tapal secret disappeared during creation.");
                else throw SecureStorageFailure("create", (SecStatusCode)addStatus.Value);
                actualProduced = produced;
                operation.ObserveProduced(produced);
            }
            catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
            finally
            {
                frame.Active = false;
                try { currentProducer.Value = frame.Previous; }
                catch (Exception error)
                {
                    lock (admissionGate) creationFrameRetirementFailure ??= error;
                    operation.RecordRetirementFailure(error);
                    first ??= error;
                }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return produced!;
        }

        private void PrepareIdentity()
        {
            nameBytes.Allocate((nuint)Encoding.UTF8.GetByteCount(reservedName));
            Encoding.UTF8.GetBytes(reservedName.AsSpan(), nameBytes.Bytes!.AsSpan());
            nameHash.Allocate(32);
            SHA256.HashData(nameBytes.Bytes!, nameHash.Bytes!);
            var storageKey = Convert.ToHexString(nameHash.Bytes!);
            coreFramework.Pointer = NativeLibrary.Load(SelectedKeychainNative.CoreFoundationLibrary);
            securityFramework.Pointer = NativeLibrary.Load(SelectedKeychainNative.SecurityLibrary);
            service.Create(ServiceName);
            account.Create(storageKey);
        }

        private IntPtr CreateDictionary() => SelectedKeychainNative.CFDictionaryCreateMutable(IntPtr.Zero, 0,
            NativeLibrary.GetExport(coreFramework.Pointer, "kCFTypeDictionaryKeyCallBacks"),
            NativeLibrary.GetExport(coreFramework.Pointer, "kCFTypeDictionaryValueCallBacks"));

        private void Set(IntPtr dictionary, string key, IntPtr value) =>
            SelectedKeychainNative.CFDictionarySetValue(dictionary,
                SelectedKeychainNative.BorrowConstant(securityFramework.Pointer, key), value);

        private void SetIdentity(IntPtr dictionary)
        {
            if (dictionary == IntPtr.Zero) throw new OutOfMemoryException();
            Set(dictionary, "kSecClass", SelectedKeychainNative.BorrowConstant(securityFramework.Pointer, "kSecClassGenericPassword"));
            Set(dictionary, "kSecAttrService", service.Pointer);
            Set(dictionary, "kSecAttrAccount", account.Pointer);
        }

        private string? ReadNativeCore()
        {
            // This is a genuine child of the exact creation group: no second
            // gate acquisition or public read operation is involved.
            query.Pointer = CreateDictionary();
            SetIdentity(query.Pointer);
            var nativeSecurity = securityFramework.Pointer;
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
            if (!registry) return Encoding.UTF8.GetString(bytes);
            if (bytes.Length > MaximumRegistryUtf8Bytes || (nuint)bytes.Length != nativeLength)
                throw RegistryUnavailable();
            try
            {
                var value = StrictRegistryUtf8.GetString(bytes);
                if (value.Length > MaximumRegistryUtf16Units) throw RegistryUnavailable();
                return value;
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
                Task<string>? actualCreation;
                lock (admissionGate) actualCreation = creationProducer;
                if (actualCreation is not null)
                {
                    // CreateActualAsync records context retirement separately and
                    // propagates historical creation A only after its actual finally.
                    try { await actualCreation.ConfigureAwait(false); }
                    catch (Exception) { }
                }
                lock (admissionGate) first = creationFrameRetirementFailure;
                if (first is null)
                {
                    // Each child task is a preowned actual producer. Dependencies
                    // are exact object edges, never a caller-supplied close flag.
                    try { await nameBytes.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await nameHash.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await copied.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await result.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await query.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await record.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await candidate.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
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

        private sealed class PhysicalProducerFrame(object owner, SelectedCreationGroup group,
            PhysicalProducerFrame? previous)
        {
            internal object Owner { get; } = owner;
            internal SelectedCreationGroup Group { get; } = group;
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

            protected PhysicalResource(SelectedCreationGroup group, params PhysicalResource[] prerequisites)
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

        private sealed class ManagedBuffer(SelectedCreationGroup group) : PhysicalResource(group)
        {
            internal byte[]? Bytes;
            internal void Allocate(nuint length) => Bytes = new byte[length];
            protected override void ClosePhysical()
            {
                if (Bytes is null) return;
                CryptographicOperations.ZeroMemory(Bytes);
                Bytes = null;
            }
        }

        private class NativeReference(SelectedCreationGroup group, params PhysicalResource[] prerequisites)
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

        private sealed class NativeResult(SelectedCreationGroup group, ManagedBuffer copied)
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

        private sealed class NativeString(SelectedCreationGroup group, params PhysicalResource[] prerequisites)
            : NativeReference(group, prerequisites)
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

        private sealed class NativeData(SelectedCreationGroup group, NativeReference record)
            : NativeReference(group, record)
        {
            private byte[]? input;
            private GCHandle pinnedInput;
            internal void Create(string value)
            {
                input = new byte[Encoding.UTF8.GetByteCount(value)];
                Encoding.UTF8.GetBytes(value.AsSpan(), input.AsSpan());
                pinnedInput = GCHandle.Alloc(input, GCHandleType.Pinned);
                Pointer = SelectedKeychainCreationNative.CFDataCreate(IntPtr.Zero,
                    pinnedInput.AddrOfPinnedObject(), input.Length);
                if (Pointer == IntPtr.Zero) throw new OutOfMemoryException();
            }
            protected override void ClosePhysical()
            {
                base.ClosePhysical();
                if (pinnedInput.IsAllocated)
                {
                    var actualPin = pinnedInput;
                    actualPin.Free();
                    pinnedInput = default;
                }
                if (input is not null) CryptographicOperations.ZeroMemory(input);
                input = null;
            }
        }

        private sealed class FrameworkReference(SelectedCreationGroup group, params PhysicalResource[] prerequisites)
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

        private sealed class ProcessGate(SelectedCreationGroup group) : PhysicalResource(group)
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
