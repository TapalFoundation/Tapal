// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using SQLitePCL;
using Tapal.Platform;

namespace Tapal.SqliteRecoveryBridge;

/// <summary>Selected SDK borrower bound to the genuine opaque copied namespace.
/// Provider admission alone cannot construct that namespace. No raw adoption exists.</summary>
public sealed class RecoveryOwnedSdkBorrower : IAsyncDisposable,
    ProfileRecoverySqlNamespace.IActualSdkOwner, raw.IOwnedSqliteNativeAttachment
{
    private readonly ProfileRecoverySqlNamespace.MemberBorrow native;
    private raw.OwnedSqliteScope? scope;
    private ISQLite3Provider? exactProvider;
    private Exception? firstBody, firstRetirement;
    private readonly object gate = new();
    private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource reserveSettlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task closeRunner;
    private Task? close;
    private RecoveryOwnedSdkBorrower(ProfileRecoverySqlNamespace.MemberBorrow actual)
    { native = actual; closeRunner = CloseCoreAsync(); }

    public static RecoveryOwnedSdkBorrower Reserve(ProfileRecoverySqlNamespace.MemberBorrow actual,
        int databases, int statements, int ownedArrays, long ownedWorkingBytes)
    {
        ArgumentNullException.ThrowIfNull(actual);
        var borrower = new RecoveryOwnedSdkBorrower(actual);
        try
        {
            actual.BindActualSdkOwner(borrower); // Concrete parent roster before all subordinate effects.
            borrower.exactProvider = raw.RequireOwnedProviderForNativeBinding();
            actual.ReserveActualMembers(borrower, borrower.exactProvider,
                databases, statements, ownedArrays, ownedWorkingBytes);
            borrower.scope = raw.ReserveOwnedSqliteScope(databases, statements, ownedArrays, ownedWorkingBytes);
            borrower.scope.AttachActualNativeOwner(borrower);
            return borrower;
        }
        catch (Exception failure) { borrower.firstBody = failure; throw; }
        finally { borrower.reserveSettlement.TrySetResult(); }
    }
    public raw.OwnedSqliteInvocation EnterSynchronous()
    {
        lock (gate)
        {
            if (close is not null || firstBody is not null || firstRetirement is not null || scope is null)
                throw new InvalidOperationException();
        }
        return scope.EnterSynchronous();
    }
    private void Require(raw.OwnedSqliteScope actual, raw.OwnedSqliteMember? member = null)
    {
        if (!ReferenceEquals(scope, actual) || !ReferenceEquals(exactProvider, actual.CapturedProvider) ||
            member is not null && !ReferenceEquals(member.Owner, actual)) throw new InvalidOperationException();
        native.RequireExactProvider(this, actual.CapturedProvider);
    }
    void raw.IOwnedSqliteNativeAttachment.RequireExactScopeProvider(raw.OwnedSqliteScope actual) => Require(actual);
    void raw.IOwnedSqliteNativeAttachment.AdmitActualMember(raw.OwnedSqliteScope actual, raw.OwnedSqliteMember member)
    {
        Require(actual, member);
        native.Admit(this, member.Index, member.Parent?.Index ?? -1, member.Parent?.NativeGeneration ?? 0,
            ref member.NativeGeneration);
    }
    void raw.IOwnedSqliteNativeAttachment.EnterActualSdkCall(raw.OwnedSqliteScope actual)
    { Require(actual); native.EnterSdk(this); }
    void raw.IOwnedSqliteNativeAttachment.LeaveActualSdkCall(raw.OwnedSqliteScope actual)
    { Require(actual); native.LeaveSdk(this); }
    int raw.IOwnedSqliteNativeAttachment.OpenActualMember(raw.OwnedSqliteScope actual, raw.OwnedSqliteMember member,
        byte[] filename, byte[] vfs, int flags)
    {
        Require(actual, member);
        var namePointer = actual.PinActualNativeInput(member, filename);
        var vfsPointer = actual.PinActualNativeInput(member, vfs);
        try { return native.Open(this, member.Index, member.NativeGeneration,
            namePointer, vfsPointer, flags, ref member.NativeRawOutput); }
        finally { member.Raw = unchecked((nint)(nuint)member.NativeRawOutput); }
    }
    int raw.IOwnedSqliteNativeAttachment.PrepareActualMember(raw.OwnedSqliteScope actual,
        raw.OwnedSqliteMember member, byte[] sql, uint flags, out int tailLength)
    {
        Require(actual, member); var pointer = actual.PinActualNativeInput(member, sql);
        try { return native.Prepare(this, member.Index, member.NativeGeneration,
            pointer, sql.Length, flags, ref member.NativeRawOutput, out tailLength); }
        finally { member.Raw = unchecked((nint)(nuint)member.NativeRawOutput); }
    }
    int raw.IOwnedSqliteNativeAttachment.CloseActualMember(raw.OwnedSqliteScope actual,
        raw.OwnedSqliteMember member, bool closeV2)
    { Require(actual, member); return native.Close(this, member.Index, member.NativeGeneration, closeV2); }
    void raw.IOwnedSqliteNativeAttachment.RequireActualNativeDestruction(raw.OwnedSqliteScope actual,
        raw.OwnedSqliteMember member)
    { Require(actual, member); native.RequireDestroyed(this, member.Index, member.NativeGeneration); }
    void raw.IOwnedSqliteNativeAttachment.ConsumeActualRetiredStorage(raw.OwnedSqliteScope actual,
        raw.OwnedSqliteMember member)
    {
        Require(actual, member);
        if (!member.NativeRetirementAttempted || !member.StorageZeroed || member.StorageConsumed ||
            member.StorageRetirementFailure is not null) throw new InvalidOperationException();
        native.ConsumeStorage(this, member.Index, member.NativeGeneration);
    }
    void raw.IOwnedSqliteNativeAttachment.CloseActualLedger(raw.OwnedSqliteScope actual)
    { Require(actual); native.CloseLedger(this); }

    /// <summary>Configures only this exact admitted read database within its live
    /// synchronous SDK frame. Cancellation/configuration data conveys no source authority.</summary>
    public void ConfigureActualReadConnection(sqlite3 database, CancellationToken cancellation)
    {
        raw.OwnedSqliteScope actual;
        lock (gate)
        {
            if (close is not null || firstBody is not null || firstRetirement is not null || scope is null)
                throw new InvalidOperationException();
            actual = scope;
        }
        try { actual.ConfigureActualReadConnection(database, cancellation); }
        catch (Exception failure) { lock (gate) firstBody ??= failure; throw; }
    }
    /// <summary>Propagates an actual private read-callback failure after its SDK call.
    /// A normal return is no permission or native-retirement receipt.</summary>
    public void RequireActualReadCallbackSuccess() =>
        (scope ?? throw new InvalidOperationException()).RequireActualReadCallbackSuccess();

    /// <summary>Retires only this SDK owner's exact admitted statement.
    /// No body invocation, new member, SQL execution or replacement is admitted.</summary>
    public void RetireActualStatement(sqlite3_stmt statement)
    {
        raw.OwnedSqliteScope actual;
        lock (gate)
        {
            if (close is not null || scope is null) throw new InvalidOperationException();
            actual = scope;
        }
        try { actual.RetireActualStatement(statement); }
        catch (Exception failure)
        {
            lock (gate) firstRetirement ??= failure;
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        scope?.RequireNotCurrentNativeOwnerRetirement();
        lock (gate) close ??= closeRunner;
        closeStart.TrySetResult();
        return new(closeRunner);
    }
    void ProfileRecoverySqlNamespace.IActualSdkOwner.RequireNotCurrentNativeUse()
        => scope?.RequireNotCurrentNativeOwnerRetirement();
    ValueTask ProfileRecoverySqlNamespace.IActualSdkOwner.JoinActualSdkRetirementAsync() => DisposeAsync();
    private async Task CloseCoreAsync()
    {
        await closeStart.Task.ConfigureAwait(false);
        await reserveSettlement.Task.ConfigureAwait(false); // Exact registered reserve producer, not a supplied task.
        try
        {
            if (scope is { } actual) await actual.CloseMembersAsync().ConfigureAwait(false);
            native.CloseLedger(this);
        }
        catch (Exception failure)
        {
            firstRetirement ??= failure;
            ExceptionDispatchInfo.Capture(firstRetirement).Throw();
        }
        // The actual parent holds this scope/provider/native borrower until namespace
        // retirement and ledger destruction. Successful SDK close is no native-root grant.
    }
}
