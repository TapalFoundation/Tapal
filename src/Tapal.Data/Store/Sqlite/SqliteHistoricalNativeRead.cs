// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using SQLitePCL;
using Tapal.Platform;
using Tapal.SqliteRecoveryBridge;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public sealed partial class ProfileRecoveryRootCapture
    {
        // Data capture adapters supply finite SDK scratch data, not source/key/
        // namespace authority. A single historical DB is opened per real episode.
        internal sealed record HistoricalSqlReadBudget(int MaximumLiveStatements,
            int MaximumOwnedArrays, long MaximumWorkingBytes)
        {
            // An original output-format choice, not a live source/provider grant.
            // Default false preserves existing historical TPST/TPQA1..6 writers.
            public bool UsesTrackedSendPortableSyntax { get; init; }
        }
        internal interface IActualHistoricalReadSource
        {
            T RunActual<T>(HistoricalSqlRead actual, Func<sqlite3, T> synchronousConsumer);
        }
        internal sealed class HistoricalSqlRead
        {
            private readonly IActualHistoricalReadSource source;
            internal HistoricalSqlRead(IActualHistoricalReadSource actual) => source = actual;
            // No SDK invocation crosses an await. Native spans must be copied by
            // the genuine separately budgeted capture adapter before returning;
            // a returned Task/DTO/span is never a live-source capability.
            internal T RunSynchronous<T>(Func<sqlite3, T> consumer)
            { ArgumentNullException.ThrowIfNull(consumer); return source.RunActual(this, consumer); }
        }
        internal Task<ProfileManagedBlobSourceRead.CensusObservation> RunHistoricalSqlAsync(
            HistoricalSqlReadBudget budget, Func<HistoricalSqlRead, CancellationToken, Task> actualCaptureConsumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(budget); ArgumentNullException.ThrowIfNull(actualCaptureConsumer);
            if (budget.MaximumLiveStatements <= 0 || budget.MaximumOwnedArrays < 4 || budget.MaximumWorkingBytes < 0)
                throw RecoveryHeld();
            var actual = historical ?? throw RecoveryHeld();
            read.RequireCurrentOwnership(participant, store);
            // Receiver/selected callback/closure before the actual once-only
            // Census producer. No parallel scan, arbitrary file or fake row is used.
            actual.Registry.ReserveHistoricalSourceOwnership(8192, 128);
            return RunHistoricalAsync((context, cancellation) => context.RunActualSqlAsync(
                budget, actualCaptureConsumer, cancellation), token);
        }
        private sealed partial class HistoricalSourceContext
        {
            private HistoricalNativeSource? nativeSource;
            internal void RequireActualNativeDependencyRetired() => nativeSource?.RequireActualClosedDependency();
            internal async Task RunActualSqlAsync(HistoricalSqlReadBudget budget,
                Func<HistoricalSqlRead, CancellationToken, Task> consumer, CancellationToken token)
            {
                RequireSourceForNativeFactory();
                if (nativeSource is not null) throw RecoveryHeld();
                owner.Registry.ReserveHistoricalSourceOwnership(32768, 512);
                nativeSource = new HistoricalNativeSource(this); // Strong exact context before every pin/factory.
                Exception? first = null;
                try
                {
                    nativeSource.Produce(budget);
                    await consumer(nativeSource.ActualReader ?? throw RecoveryHeld(), token).ConfigureAwait(false);
                    nativeSource.RequireCompletedBody();
                }
                catch (Exception failure) { first = failure; firstBody ??= failure; owner.Root.ObserveBody(failure); }
                try { await nativeSource.DisposeAsync().ConfigureAwait(false); }
                catch (Exception failure)
                { first ??= failure; firstRetirement ??= failure; owner.Root.ObserveRetirement(failure); }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            private sealed partial class HistoricalNativeSource : IAsyncDisposable,
                ProfileRecoverySqlNamespace.IActualHistoricalSource, IActualHistoricalReadSource
            {
                private readonly HistoricalSourceContext context;
                private ProfileRecoverySqlNamespace? actualNamespace;
                private ProfileRecoveryEngineModule? actualModule;
                private RecoveryOwnedSdkBorrower? actualSdk;
                private HistoricalSqlRead? actualReader;
                private sqlite3? actualDatabase;
                private GCHandle mainPin, walPin;
                private bool mainPinned, walPinned, copiesProduced, pinRetirementAttempted;
                private Exception? firstBody, firstRetirement;
                private bool producing, produced, physicallyClosed;
                private Task? close;
                private readonly TaskCompletionSource prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
                private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
                private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                private readonly Task closeRunner;
                [ThreadStatic] private static HistoricalNativeSource? currentRead;
                internal HistoricalSqlRead? ActualReader => actualReader;
                internal HistoricalNativeSource(HistoricalSourceContext actual)
                { context = actual; closeRunner = CloseAsync(); }
                private void RequireActualContext()
                {
                    if (firstBody is { } body) ExceptionDispatchInfo.Capture(body).Throw();
                    if (firstRetirement is { } retirement) ExceptionDispatchInfo.Capture(retirement).Throw();
                    if (!ReferenceEquals(context.nativeSource, this) || close is not null) throw RecoveryHeld();
                    context.RequireSourceForNativeFactory();
                }
                internal void Produce(HistoricalSqlReadBudget budget)
                {
                    try
                    {
                        RequireActualContext();
                        if (producing || produced) throw RecoveryHeld(); producing = true;
                        // This consumes the genuine already initialized host and
                        // actual observed probe candidate; foreign/frozen/static
                        // unsupported routes refuse, with no reset or replacement.
                        actualModule = SqliteRuntime.RequireActualHistoricalEngine();
                        var ns = context.owner.Registry.ReserveActualHistoricalNamespace(actualModule, this);
                        if (!ReferenceEquals(actualNamespace, ns)) throw RecoveryHeld();
                        var key = (context.owner.keyContext ?? throw RecoveryHeld()).canonicalUtf8Key ?? throw RecoveryHeld();
                        var minimum = checked((long)IntPtr.Size * (1L + budget.MaximumLiveStatements + budget.MaximumOwnedArrays)
                            + key.Length + 128L); // Two actual <=63-byte NUL-terminated native names and SDK K.
                        if (budget.MaximumWorkingBytes < minimum) throw RecoveryHeld();
                        // New optional read-control member link/padding for this
                        // real finite SDK roster, before all receiver factories.
                        context.owner.Registry.ReserveHistoricalSourceOwnership(
                            checked(64L * (1L + budget.MaximumLiveStatements)),
                            checked(2 * (1 + budget.MaximumLiveStatements)));
                        actualSdk = RecoveryOwnedSdkBorrower.Reserve(ns.ReserveActualSdkBorrow(), 1,
                            budget.MaximumLiveStatements, budget.MaximumOwnedArrays, budget.MaximumWorkingBytes);
                        using (actualSdk.EnterSynchronous())
                        {
                            var code = raw.sqlite3_open_v2(ns.CopiedDatabaseName, out actualDatabase,
                                raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_PRIVATECACHE, ns.RegisteredVfsName);
                            if (code != raw.SQLITE_OK || actualDatabase is null) throw new InvalidOperationException(
                                "The genuine copied historical database could not be opened.");
                            // Core's owned-only key receiver copies these already
                            // canonical UTF8 bytes into charged SDK storage. It
                            // never mutates/zeros the upstream shared Data K.
                            code = raw.sqlite3_key(actualDatabase, key);
                            if (code != raw.SQLITE_OK) throw new InvalidOperationException(
                                "The actual historical database key was not accepted.");
                        }
                        RequireActualContext(); // Includes failures from void native callbacks.
                        actualReader = new HistoricalSqlRead(this); produced = true;
                    }
                    catch (Exception failure) { ObserveBody(failure); throw; }
                    finally { producing = false; prepared.TrySetResult(); }
                }
                public T RunActual<T>(HistoricalSqlRead reader, Func<sqlite3, T> consumer)
                {
                    RequireActualContext();
                    if (!produced || !ReferenceEquals(actualReader, reader) || currentRead is not null ||
                        actualSdk is null || actualDatabase is null) throw RecoveryHeld();
                    currentRead = this;
                    try
                    {
                        T result; using (actualSdk.EnterSynchronous()) result = consumer(actualDatabase);
                        actualSdk.RequireActualReadCallbackSuccess(); // Original callback failure before model/publication.
                        RequireActualContext(); // A void callback failure cannot be published as a row success.
                        return result;
                    }
                    catch (Exception failure)
                    {
                        // A private callback returns interrupt after retaining its
                        // original error. Native prepare/step may then throw before
                        // the normal-return diagnostic, so inspect that exact slot
                        // after this SDK frame settled on the failure path too.
                        Exception original = failure;
                        try { actualSdk.RequireActualReadCallbackSuccess(); }
                        catch (Exception callbackFailure) { original = callbackFailure; }
                        ObserveBody(original);
                        ExceptionDispatchInfo.Capture(original).Throw(); throw;
                    }
                    finally { currentRead = null; }
                }
                void ProfileRecoverySqlNamespace.IActualHistoricalSource.BindActualNamespace(ProfileRecoverySqlNamespace actual)
                {
                    RequireActualContext();
                    if (!producing || actualNamespace is not null) throw RecoveryHeld(); actualNamespace = actual;
                }
                void ProfileRecoverySqlNamespace.IActualHistoricalSource.RequireCurrent(ProfileRecoverySqlNamespace actual)
                { RequireActualContext(); if (!ReferenceEquals(actualNamespace, actual)) throw RecoveryHeld(); }
                void ProfileRecoverySqlNamespace.IActualHistoricalSource.ProduceActualPinnedCopies(ProfileRecoverySqlNamespace actual,
                    out nint main, out ulong mainLength, out nint wal, out ulong walLength, out bool walPresent)
                {
                    main = wal = 0; mainLength = walLength = 0; walPresent = false;
                    RequireActualContext();
                    if (!ReferenceEquals(actualNamespace, actual) || copiesProduced) throw RecoveryHeld();
                    copiesProduced = true;
                    var family = context.episode;
                    family.RequireRetainedBoundFamily();
                    var mainCopy = family.Main ?? throw RecoveryHeld();
                    mainPin = GCHandle.Alloc(mainCopy.Bytes ?? throw RecoveryHeld(), GCHandleType.Pinned); mainPinned = true;
                    main = mainPin.AddrOfPinnedObject(); mainLength = checked((ulong)mainCopy.Length);
                    if (family.Wal is { } walCopy)
                    {
                        walPin = GCHandle.Alloc(walCopy.Bytes ?? throw RecoveryHeld(), GCHandleType.Pinned); walPinned = true;
                        wal = walPin.AddrOfPinnedObject(); walLength = checked((ulong)walCopy.Length); walPresent = true;
                    }
                    // family.Shm stays inert captured evidence. Only native-owned
                    // newly allocated zeroed SHM/WAL-index regions are used.
                }
                void ProfileRecoverySqlNamespace.IActualHistoricalSource.ReserveActualNativeWorking(
                    ProfileRecoverySqlNamespace actual, ulong bytes)
                {
                    RequireActualContext();
                    if (!ReferenceEquals(actualNamespace, actual) || bytes > long.MaxValue) throw RecoveryHeld();
                    context.owner.Registry.ReserveHistoricalSourceOwnership(checked((long)bytes), 0);
                }
                private void ObserveBody(Exception failure)
                { firstBody ??= failure; context.firstBody ??= failure; context.owner.Root.ObserveBody(failure); }
                private void ObserveRetirement(Exception failure)
                { firstRetirement ??= failure; context.firstRetirement ??= failure; context.owner.Root.ObserveRetirement(failure); }
                void ProfileRecoverySqlNamespace.IActualHistoricalSource.ObserveBody(Exception failure) => ObserveBody(failure);
                void ProfileRecoverySqlNamespace.IActualHistoricalSource.ObserveRetirement(Exception failure) => ObserveRetirement(failure);
                internal void RequireCompletedBody() => RequireActualContext();
                internal void RequireActualClosedDependency()
                {
                    if (firstRetirement is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                    if (!physicallyClosed || close is null || mainPinned || walPinned || actualSdk is not null ||
                        actualDatabase is not null || actualReader is not null || actualNamespace is { PhysicalCloseConfirmed: false })
                        throw RecoveryHeld();
                }
                public ValueTask DisposeAsync()
                {
                    if (ReferenceEquals(currentRead, this)) throw RecoveryHeld();
                    if (close is not null) return new(close);
                    close = closed.Task; closeStart.TrySetResult(); return new(close);
                }
                private async Task CloseAsync()
                {
                    try
                    {
                        await closeStart.Task.ConfigureAwait(false); await prepared.Task.ConfigureAwait(false);
                        if (portableCapture is { } portable)
                            await portable.DisposeAsync().ConfigureAwait(false);
                        if (canonicalQuery is { } query)
                            await query.DisposeAsync().ConfigureAwait(false);
                        if (actualNamespace is { } ns)
                        {
                            // Namespace joins the exact registered SDK even if
                            // Reserve threw before the Data out receiver returned.
                            await ns.DisposeAsync().ConfigureAwait(false);
                            if (!ns.PhysicalCloseConfirmed) throw RecoveryHeld();
                        }
                        if (pinRetirementAttempted) throw RecoveryHeld(); pinRetirementAttempted = true;
                        if (walPinned) { walPin.Free(); walPinned = false; }
                        if (mainPinned) { mainPin.Free(); mainPinned = false; }
                        actualDatabase = null; actualReader = null; actualSdk = null; canonicalQuery = null; portableCapture = null;
                        actualModule = null; // Process root still retains genuine module; never unload it.
                        physicallyClosed = true; closed.TrySetResult();
                    }
                    catch (Exception failure)
                    {
                        ObserveRetirement(failure);
                        // Unknown native/SDK/pin close retains actual namespace,
                        // callbacks, copied family/shared K and capacity. No retry.
                        closed.TrySetException(firstRetirement ?? failure);
                    }
                }
            }
        }
    }
}
