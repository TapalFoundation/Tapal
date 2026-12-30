using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Tapal.Platform;

public sealed partial class MacOSKeychainSecretStore
{
    private readonly object physicalCreationGate = new();
    private readonly HashSet<PlatformSecretCreationOperation> physicalCreations = new();

    internal PlatformSecretCreationOperation ReservePhysicalCreation(string name)
    {
        if (!OperatingSystem.IsMacOS() || IntPtr.Size != 8 ||
            (envelopeVault is null && (lookup != LookupSecret || add != AddSecret)))
            throw new PlatformNotSupportedException("The configured macOS creation has no qualified physical owner.");
        lock (physicalCreationGate)
        {
            if (physicalCreations.Count == 64) throw new InvalidOperationException("The macOS selected creation limit is held.");
            var actual = new PlatformSecretCreationOperation(name, CreatePhysicalSecretAsync, ConfirmPhysicalCreation);
            physicalCreations.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalCreation(PlatformSecretCreationOperation actual)
    {
        lock (physicalCreationGate)
            if (!physicalCreations.Remove(actual)) throw new InvalidOperationException("The actual macOS creation owner is unconfirmed.");
    }

    private async Task<string> CreatePhysicalSecretAsync(PlatformSecretCreationOperation operation,
        string name, string candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(candidate);
        if (envelopeVault is not null)
        {
            if (IsFixedRegistryName(name)) RequireRegistryTextBounds(candidate);
            var created = await envelopeVault.GetOrCreateAsync(name, candidate, cancellationToken).ConfigureAwait(false);
            operation.ObserveProduced(created);
            return created;
        }
        var state = new NativeCreationState();
        var nativeCall = operation.Reserve(_ => ValueTask.CompletedTask);
        var candidateBytes = operation.Reserve(ClearCreationBytes, nativeCall);
        var service = operation.Reserve(ClearCreationBytes, nativeCall);
        var account = operation.Reserve(ClearCreationBytes, nativeCall);
        var item = operation.Reserve(actual =>
        {
            if (actual.Pointer != IntPtr.Zero)
            {
                if (state.Status != 0) throw state.UnconfirmedItem;
                CFRelease(actual.Pointer);
            }
            return ValueTask.CompletedTask;
        }, nativeCall);
        var earlyRetirement = new[] { nativeCall, item, account, service, candidateBytes };
        Exception? first = null;
        try
        {
            FillCreationBytes(candidateBytes, candidate);
            FillCreationBytes(service, serviceName);
            FillCreationBytes(account, name);
            nativeCall.ProduceSdk(() =>
            {
                state.Status = AddPhysicalGenericPassword(IntPtr.Zero,
                    (uint)service.Bytes!.Length, service.Pin.AddrOfPinnedObject(),
                    (uint)account.Bytes!.Length, account.Pin.AddrOfPinnedObject(),
                    (uint)candidateBytes.Bytes!.Length, candidateBytes.Pin.AddrOfPinnedObject(), out item.Pointer);
                return state;
            }, actual =>
            {
                if (actual.Status == 0) operation.ObserveProduced(candidate);
                else if (actual.Status != DuplicateItem)
                    throw new InvalidOperationException($"Could not create secret in macOS Keychain. OSStatus: {actual.Status}.");
            });
        }
        catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
        // Original Add releases its item and candidate before the Duplicate read.
        foreach (var actual in earlyRetirement)
            try { await actual.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { operation.RecordRetirementFailure(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        if (state.Status == 0) return candidate;
        if (state.Status == DuplicateItem)
        {
            var holder = new CreationReadReceiver();
            var child = operation.Reserve(_ => holder.Actual is null ? ValueTask.CompletedTask : holder.Actual.DisposeAsync());
            lock (selectedPhysicalReadGate)
            {
                if (selectedPhysicalReads.Count == MaximumSelectedPhysicalReads)
                    throw new InvalidOperationException("The macOS selected secret read limit is held.");
                holder.Actual = new PlatformSecretReadOperation(name, async (actual, accountName, token) =>
                {
                    var value = await ReadPhysicalSecretAsync(actual, accountName, token).ConfigureAwait(false);
                    if (value is not null) operation.ObserveProduced(value);
                    return value;
                }, ConfirmPhysicalReadRetirement);
                selectedPhysicalReads.Add(holder.Actual);
            }
            string? existing = null;
            first = null;
            try
            {
                existing = await holder.Actual.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (existing is null)
                    throw new InvalidOperationException("The existing macOS Keychain secret became unavailable during creation. Retry without replacing it.");
            }
            catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
            try { await child.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { operation.RecordRetirementFailure(error); first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return existing!;
        }
        throw new InvalidOperationException($"Could not create secret in macOS Keychain. OSStatus: {state.Status}.");
    }

    private static void FillCreationBytes(PlatformSecretCreationOperation.Resource resource, string text)
    {
        resource.Bytes = new byte[Encoding.UTF8.GetByteCount(text)];
        Encoding.UTF8.GetBytes(text, resource.Bytes);
        resource.Pin = GCHandle.Alloc(resource.Bytes, GCHandleType.Pinned);
    }

    private static ValueTask ClearCreationBytes(PlatformSecretCreationOperation.Resource resource)
    {
        if (resource.Pin.IsAllocated) { var actualPin = resource.Pin; actualPin.Free(); resource.Pin = default; }
        return DesktopSecretCreationLock.ClearBytes(resource);
    }

    private sealed class NativeCreationState
    {
        internal int Status = int.MinValue;
        internal readonly InvalidOperationException UnconfirmedItem = new("macOS creation output ownership is unconfirmed.");
    }

    private sealed class CreationReadReceiver { internal PlatformSecretReadOperation? Actual; }

    [DllImport("/System/Library/Frameworks/Security.framework/Security", EntryPoint = "SecKeychainAddGenericPassword", CallingConvention = CallingConvention.Cdecl)]
    private static extern int AddPhysicalGenericPassword(IntPtr keychain, uint serviceLength, IntPtr service,
        uint accountLength, IntPtr account, uint passwordLength, IntPtr password, out IntPtr item);
}
