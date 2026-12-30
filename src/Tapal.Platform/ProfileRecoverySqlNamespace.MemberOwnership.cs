// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Tapal.Platform;

// The source/copy/VFS issuer must complete the other partial before this owner
// can be issued. No public constructor, raw adoption, filename-based capability,
// namespace factory or historical reader is fabricated by this member unit.
public sealed partial class ProfileRecoverySqlNamespace
{
    private readonly ProfileExportOutputRegistry registry;
    private readonly ProfileRecoveryEngineModule module;
    private nint nativeNamespace; // Actual out destination for the genuine namespace producer.
    private bool namespaceFactoryReturned, namespaceRetirementReturned;
    private MemberBorrow? memberBorrow;
    private ProfileRecoverySqlNamespace(ProfileExportOutputRegistry actualRegistry,
        ProfileRecoveryEngineModule actualModule)
    { registry = actualRegistry; module = actualModule; }

    private void RequireRegisteredNamespace()
    {
        registry.RequireHistoricalSqlNamespace(this);
        if (!namespaceFactoryReturned || nativeNamespace == 0 || namespaceRetirementReturned)
            throw Invalid();
    }
    private MemberBorrow IssueActualMemberBorrow()
    {
        RequireRegisteredNamespace();
        if (memberBorrow is not null) throw Invalid();
        // The private selected source issuer reaches this only through the actual
        // Registry/source/copy/native context, which remains held through retirement.
        registry.ReserveHistoricalMemberOwnership(this, 8192, 128);
        return memberBorrow = MemberBorrow.CreateForActualNamespace(this);
    }
    private static InvalidOperationException Invalid() =>
        new("The actual historical namespace/member owner is unavailable.");

    internal interface IActualSdkOwner
    {
        void RequireNotCurrentNativeUse();
        ValueTask JoinActualSdkRetirementAsync();
    }

    /// <summary>Opaque actual namespace/member borrower; no public construction or raw handle.</summary>
    public sealed class MemberBorrow
    {
        private readonly ProfileRecoverySqlNamespace owner;
        private IActualSdkOwner? sdkOwner;
        private NativeMembers? native;
        private MemberBorrow(ProfileRecoverySqlNamespace actual) => owner = actual;
        internal static MemberBorrow CreateForActualNamespace(ProfileRecoverySqlNamespace actual)
        {
            actual.RequireRegisteredNamespace();
            if (actual.memberBorrow is not null) throw Invalid();
            return new MemberBorrow(actual); // Unregistered copies cannot pass the parent's exact roster.
        }
        internal void RequireNotCurrentNativeUse() => sdkOwner?.RequireNotCurrentNativeUse();
        internal async ValueTask JoinActualSdkRetirementAsync()
        {
            if (sdkOwner is { } actual) await actual.JoinActualSdkRetirementAsync().ConfigureAwait(false);
            native?.CloseLedger();
        }
        internal void DestroyAfterActualParentRetirement() => native?.DestroyAfterActualNamespaceRetirement();
        internal void BindActualSdkOwner(IActualSdkOwner actual)
        {
            owner.RequireRegisteredNamespace();
            if (!ReferenceEquals(owner.memberBorrow, this) || sdkOwner is not null) throw Invalid();
            sdkOwner = actual;
        }
        private void RequireActualOwner(IActualSdkOwner actual)
        {
            owner.RequireRegisteredNamespace();
            if (!ReferenceEquals(owner.memberBorrow, this) || !ReferenceEquals(sdkOwner, actual)) throw Invalid();
        }
        internal void ReserveActualMembers(IActualSdkOwner actual, object actualProvider,
            int databases, int statements, int arrays, long bytes)
        {
            RequireActualOwner(actual);
            if (native is not null || databases <= 0 || statements <= 0 || arrays <= 0 || bytes < 0) throw Invalid();
            var count = checked(databases + statements);
            // Genuine Registry logical credit precedes Core/bridge arrays/control factories.
            // Provider/CLR/SQLite private heap is not presented as universally capped.
            // Every input slot can retain a zero-length receiver after a provider B.
            // Prehold its receiver/array-header/pin controls independently of payload
            // bytes and member controls; the full roster stays charged until close.
            owner.registry.ReserveHistoricalMemberOwnership(owner,
                checked(bytes + 8192L + 1024L * count + 512L * arrays),
                checked(128 + arrays + 32 * count + 8 * arrays));
            var exports = owner.module.RequireActualRecoveryExports(actualProvider);
            native = new NativeMembers(owner, databases, statements, exports);
            native.ReserveActual();
        }
        internal void RequireExactProvider(IActualSdkOwner actual, object actualProvider)
        { RequireActualOwner(actual); owner.module.RequireExactRecoveryProvider(actualProvider); }
        private NativeMembers RequireNative(IActualSdkOwner actual)
        {
            RequireActualOwner(actual);
            if (native is not { Reserved: true } real) throw Invalid();
            return real;
        }
        internal void Admit(IActualSdkOwner actual, int member, int parent, ulong parentGeneration, ref ulong generation)
            => RequireNative(actual).Admit(member, parent, parentGeneration, ref generation);
        internal void EnterSdk(IActualSdkOwner actual) => RequireNative(actual).EnterSdk();
        internal void LeaveSdk(IActualSdkOwner actual) => RequireNative(actual).LeaveSdk();
        internal int Open(IActualSdkOwner actual, int member, ulong generation,
            nint filename, nint vfs, int flags, ref ulong raw)
            => RequireNative(actual).Open(member, generation, filename, vfs, flags, ref raw);
        internal int Prepare(IActualSdkOwner actual, int member, ulong generation, nint sql, int bytes,
            uint flags, ref ulong raw, out int tailLength)
            => RequireNative(actual).Prepare(member, generation, sql, bytes, flags, ref raw, out tailLength);
        internal int Close(IActualSdkOwner actual, int member, ulong generation, bool closeV2)
            => RequireNative(actual).Close(member, generation, closeV2);
        internal void RequireDestroyed(IActualSdkOwner actual, int member, ulong generation)
            => RequireNative(actual).RequireDestroyed(member, generation);
        internal void ConsumeStorage(IActualSdkOwner actual, int member, ulong generation)
            => RequireNative(actual).ConsumeStorage(member, generation);
        internal void CloseLedger(IActualSdkOwner actual)
        {
            RequireActualOwner(actual);
            native?.CloseLedger(); // Also reaches a retained failed-reserve out receiver.
        }
    }

    // The actual namespace close producer joins the registered SDK and member
    // ledger before unregistering the VFS and retiring derived SHM. The still-live
    // namespace base then admits ledger destruction; no supplied Task grants it.
    private async ValueTask JoinActualMembersBeforeNamespaceRetirementAsync()
    {
        if (memberBorrow is { } actual) await actual.JoinActualSdkRetirementAsync().ConfigureAwait(false);
    }
    private void DestroyActualMembersAfterNamespaceRetirement()
    {
        if (!namespaceRetirementReturned) throw Invalid();
        memberBorrow?.DestroyAfterActualParentRetirement();
        memberBorrow = null;
    }

    private sealed class NativeMembers
    {
        private readonly ProfileRecoverySqlNamespace owner;
        private readonly int databases, statements;
        private NativeMethods.Exports exports;
        private nint actualOutput;
        private ulong explicitBytes;
        private bool reserveAttempted, reserved, closeAttempted, closeReturned, destroyAttempted, destroyed;
        private bool nativeReserveAttempted, nativeReserveReturned;
        private Exception? reserveFailure, closeFailure, destroyFailure;
        internal bool Reserved => reserved && !destroyed;
        internal NativeMembers(ProfileRecoverySqlNamespace actual, int databaseCount,
            int statementCount, ProfileRecoveryEngineModule.NativeExportReceiver actualExports)
        {
            owner = actual; databases = databaseCount; statements = statementCount;
            exports = new(actualExports.Address(0), actualExports.Address(1), actualExports.Address(2),
                actualExports.Address(3), actualExports.Address(4), actualExports.Address(5),
                actualExports.Address(6), actualExports.Address(7));
        }
        internal void ReserveActual()
        {
            if (reserveAttempted) throw Invalid();
            reserveAttempted = true;
            try
            {
                Require(NativeMethods.Measure((uint)databases, (uint)statements, ref explicitBytes));
                if (explicitBytes > long.MaxValue) throw Invalid();
                owner.registry.ReserveHistoricalMemberOwnership(owner, (long)explicitBytes, 0);
                nativeReserveAttempted = true;
                var code = NativeMethods.Reserve(ref exports, owner.nativeNamespace,
                    (uint)databases, (uint)statements, explicitBytes, ref actualOutput);
                nativeReserveReturned = true;
                Require(code);
                if (actualOutput == 0) throw Invalid();
                reserved = true;
            }
            catch (Exception error) { reserveFailure = error; throw; }
        }
        private void RequireAlive()
        {
            if (!reserved || actualOutput == 0 || destroyed || closeAttempted || reserveFailure is not null) throw Invalid();
        }
        internal void Admit(int member, int parent, ulong parentGeneration, ref ulong generation)
        {
            RequireAlive();
            Require(NativeMethods.Admit(actualOutput, checked((uint)member),
                parent < 0 ? uint.MaxValue : checked((uint)parent), parentGeneration, ref generation));
            if (generation == 0) throw Invalid();
        }
        internal void EnterSdk() { RequireAlive(); Require(NativeMethods.Enter(actualOutput)); }
        internal void LeaveSdk() { RequireAlive(); Require(NativeMethods.Leave(actualOutput)); }
        internal int Open(int member, ulong generation, nint filename, nint vfs, int flags, ref ulong raw)
        {
            RequireAlive(); int result = 0;
            Require(NativeMethods.Open(actualOutput, checked((uint)member), generation, filename, vfs, flags, ref raw, ref result));
            return result;
        }
        internal int Prepare(int member, ulong generation, nint sql, int bytes, uint flags, ref ulong raw, out int tailLength)
        {
            RequireAlive(); int result = 0, tail = 0;
            Require(NativeMethods.Prepare(actualOutput, checked((uint)member), generation, sql,
                bytes, flags, ref raw, ref result, ref tail));
            tailLength = tail; return result;
        }
        internal int Close(int member, ulong generation, bool closeV2)
        {
            RequireAlive(); int result = 0;
            Require(NativeMethods.Close(actualOutput, checked((uint)member), generation, closeV2 ? 1 : 0, ref result));
            return result;
        }
        internal void RequireDestroyed(int member, ulong generation)
        { RequireAlive(); Require(NativeMethods.RequireDestroyed(actualOutput, checked((uint)member), generation)); }
        internal void ConsumeStorage(int member, ulong generation)
        { RequireAlive(); Require(NativeMethods.Consume(actualOutput, checked((uint)member), generation)); }
        internal void CloseLedger()
        {
            if (closeAttempted)
            {
                if (closeFailure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                if (!closeReturned) throw Invalid();
                return;
            }
            closeAttempted = true;
            try
            {
                // Even a failed reserve keeps its actual native out receiver reachable.
                if (nativeReserveAttempted && !nativeReserveReturned) throw reserveFailure ?? Invalid();
                if (actualOutput != 0) Require(NativeMethods.CloseLedger(actualOutput));
                closeReturned = true;
            }
            catch (Exception error) { closeFailure = error; throw; }
        }
        internal void DestroyAfterActualNamespaceRetirement()
        {
            if (destroyAttempted)
            {
                if (destroyFailure is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                if (!destroyed) throw Invalid();
                return;
            }
            destroyAttempted = true; // Unknown free return is cached; never touch/retry its pointer.
            try
            {
                if (!closeReturned || !owner.namespaceRetirementReturned) throw Invalid();
                if (actualOutput != 0) Require(NativeMethods.Destroy(actualOutput));
                destroyed = true; actualOutput = 0; exports = default;
            }
            catch (Exception error) { destroyFailure = error; throw; }
        }
        private static void Require(int code) { if (code != 0) throw Invalid(); }
    }
}
