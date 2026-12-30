// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Tapal.Platform;

public sealed partial class ProfileRecoverySqlNamespace : IAsyncDisposable
{
    // Only the actual Data context implements this internal contract. The exact
    // source binds this namespace into its private roster before any pins/native
    // factories and validates its genuine Store/read/root/Census frame on every
    // body callback. Returned lengths/names/pointers supply no independent grant.
    internal interface IActualHistoricalSource
    {
        void BindActualNamespace(ProfileRecoverySqlNamespace actual);
        void RequireCurrent(ProfileRecoverySqlNamespace actual);
        void ProduceActualPinnedCopies(ProfileRecoverySqlNamespace actual,
            out nint main, out ulong mainLength, out nint wal, out ulong walLength, out bool walPresent);
        void ReserveActualNativeWorking(ProfileRecoverySqlNamespace actual, ulong bytes);
        void ObserveBody(Exception failure);
        void ObserveRetirement(Exception failure);
    }
    private IActualHistoricalSource? source;
    private NamespaceMethods.Exports namespaceExports;
    private NamespaceMethods.Source sourceDescriptor;
    private NamespaceMethods.RequireCurrentCallback? currentCallback;
    private NamespaceMethods.ChargeCallback? chargeCallback;
    private GCHandle callbackRoot;
    private bool callbackRootCreated, nativeFactoryAttempted, nativeFactoryReturned;
    private bool physicalClosed;
    private byte[]? databaseUtf8, vfsUtf8;
    private string? databaseName, vfsName;
    private Exception? namespaceBody, namespaceRetirement;
    private Task? namespaceClose, namespaceCloseProducer;
    private readonly TaskCompletionSource namespacePrepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource namespaceCloseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource namespaceClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static ProfileRecoverySqlNamespace ReserveActualSourceMemory(ProfileExportOutputRegistry actualRegistry,
        ProfileRecoveryEngineModule actualModule) => new(actualRegistry, actualModule);
    internal void PrepareActualSource(IActualHistoricalSource exact)
    {
        source = exact; namespaceCloseProducer = CloseNamespaceAsync();
        try
        {
            exact.BindActualNamespace(this); exact.RequireCurrent(this);
            currentCallback = RequireCurrentFromNative; chargeCallback = ChargeFromNative;
            callbackRoot = GCHandle.Alloc(this, GCHandleType.Normal); callbackRootCreated = true;
            // This receiver uses the genuinely observed actual provider; the SDK
            // later independently requires its exact admitted/frozen instance.
            var exports = module.RequireActualRecoveryNamespaceExports();
            namespaceExports = exports;
            exact.ProduceActualPinnedCopies(this, out var main, out var mainLength,
                out var wal, out var walLength, out var walPresent);
            sourceDescriptor = new(unchecked((ulong)(nuint)GCHandle.ToIntPtr(callbackRoot)),
                unchecked((ulong)(nuint)Marshal.GetFunctionPointerForDelegate(currentCallback)),
                unchecked((ulong)(nuint)Marshal.GetFunctionPointerForDelegate(chargeCallback)),
                unchecked((ulong)(nuint)main), mainLength, unchecked((ulong)(nuint)wal), walLength, walPresent ? 1 : 0);
            ulong bytes = 0; RequireNative(NamespaceMethods.Measure(ref bytes));
            exact.ReserveActualNativeWorking(this, bytes); // Actual native sizeof before calloc/registration.
            nativeFactoryAttempted = true;
            var code = NamespaceMethods.Reserve(ref namespaceExports, ref sourceDescriptor, bytes, ref nativeNamespace);
            nativeFactoryReturned = true; RequireNative(code);
            if (nativeNamespace == 0) throw Invalid(); namespaceFactoryReturned = true;
            databaseUtf8 = new byte[64]; vfsUtf8 = new byte[64]; // In the preheld fixed controls/name budget.
            RequireNative(NamespaceMethods.Names(nativeNamespace, databaseUtf8, vfsUtf8));
            databaseName = DecodeProducedName(databaseUtf8); vfsName = DecodeProducedName(vfsUtf8);
        }
        catch (Exception failure) { namespaceBody ??= failure; exact.ObserveBody(failure); throw; }
        finally { namespacePrepared.TrySetResult(); }
    }
    private static string DecodeProducedName(byte[] exact)
    {
        var end = Array.IndexOf(exact, (byte)0);
        if (end <= 0 || end >= exact.Length) throw Invalid();
        for (var i = 0; i < end; ++i)
            if (!(exact[i] >= (byte)'a' && exact[i] <= (byte)'z') &&
                !(exact[i] >= (byte)'0' && exact[i] <= (byte)'9') && exact[i] != (byte)'-') throw Invalid();
        return Encoding.UTF8.GetString(exact, 0, end); // Actual native name is data; C checks exact private output.
    }
    private void RequireCurrentSource()
    {
        RequireRegisteredNamespace();
        if (namespaceClose is not null || namespaceBody is not null || namespaceRetirement is not null) throw Invalid();
        (source ?? throw Invalid()).RequireCurrent(this);
    }
    internal string CopiedDatabaseName { get { RequireCurrentSource(); return databaseName ?? throw Invalid(); } }
    internal string RegisteredVfsName { get { RequireCurrentSource(); return vfsName ?? throw Invalid(); } }
    internal MemberBorrow ReserveActualSdkBorrow() { RequireCurrentSource(); return IssueActualMemberBorrow(); }
    internal bool PhysicalCloseConfirmed => physicalClosed && namespaceRetirement is null;
    private static ProfileRecoverySqlNamespace FromActualCallback(ulong context, ulong native)
    {
        if (context == 0 || context > (ulong)nuint.MaxValue || native == 0 || native > (ulong)nuint.MaxValue) throw Invalid();
        var actual = GCHandle.FromIntPtr(unchecked((nint)(nuint)context)).Target as ProfileRecoverySqlNamespace ?? throw Invalid();
        if (!actual.callbackRootCreated || actual.nativeNamespace != unchecked((nint)(nuint)native)) throw Invalid();
        return actual;
    }
    private static int RequireCurrentFromNative(ulong context, ulong native)
    {
        ProfileRecoverySqlNamespace? exact = null;
        try { exact = FromActualCallback(context, native); exact.RequireCurrentSource(); return 0; }
        catch (Exception failure) { exact?.HoldCallbackBody(failure); return -1; }
    }
    private static int ChargeFromNative(ulong context, ulong native, ulong bytes)
    {
        ProfileRecoverySqlNamespace? exact = null;
        try
        {
            exact = FromActualCallback(context, native); exact.RequireCurrentSource();
            (exact.source ?? throw Invalid()).ReserveActualNativeWorking(exact, bytes); return 0;
        }
        catch (Exception failure) { exact?.HoldCallbackBody(failure); return -1; }
    }
    private void HoldCallbackBody(Exception failure)
    {
        namespaceBody ??= failure;
        try { source?.ObserveBody(failure); } catch (Exception secondary) { namespaceBody ??= secondary; }
        // No managed exception can escape the reverse P/Invoke callback.
    }
    public ValueTask DisposeAsync()
    {
        memberBorrow?.RequireNotCurrentNativeUse(); // Reject a child-to-parent close before caching admission.
        if (namespaceClose is not null) return new(namespaceClose);
        namespaceClose = namespaceClosed.Task; namespaceCloseStart.TrySetResult(); return new(namespaceClose);
    }
    private async Task CloseNamespaceAsync()
    {
        try
        {
            await namespaceCloseStart.Task.ConfigureAwait(false); await namespacePrepared.Task.ConfigureAwait(false);
            // Exact SDK close reaches real native member destruction, all child
            // finalizes, input pin/zero/sever and ledger storage consumption first.
            await JoinActualMembersBeforeNamespaceRetirementAsync().ConfigureAwait(false);
            if (nativeFactoryAttempted && !nativeFactoryReturned) throw namespaceBody ?? Invalid();
            if (nativeNamespace != 0)
            {
                RequireNative(NamespaceMethods.Retire(nativeNamespace));
                namespaceRetirementReturned = true; // Still-live base retained for ledger require_retired.
                DestroyActualMembersAfterNamespaceRetirement(); // Actual ledger unbind precedes its free.
                RequireNative(NamespaceMethods.Destroy(nativeNamespace));
                nativeNamespace = 0;
            }
            else { namespaceRetirementReturned = true; DestroyActualMembersAfterNamespaceRetirement(); }
            if (callbackRootCreated) { callbackRoot.Free(); callbackRootCreated = false; }
            if (databaseUtf8 is { } name) Array.Clear(name);
            if (vfsUtf8 is { } vfs) Array.Clear(vfs);
            databaseUtf8 = vfsUtf8 = null; databaseName = vfsName = null;
            namespaceExports = default; sourceDescriptor = default;
            currentCallback = null; chargeCallback = null;
            physicalClosed = true; namespaceClosed.TrySetResult();
        }
        catch (Exception failure)
        {
            namespaceRetirement ??= failure;
            try { source?.ObserveRetirement(failure); } catch (Exception) { }
            // Unknown native return/failed unregister/free/pin cleanup retains
            // exact source, callback, module, key/copy aliases and charged capacity.
            namespaceClosed.TrySetException(namespaceRetirement);
        }
    }
    private static void RequireNative(int code) { if (code != 0) throw Invalid(); }
}
