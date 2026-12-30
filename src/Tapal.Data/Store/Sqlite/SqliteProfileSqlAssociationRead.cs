using System.Runtime.ExceptionServices;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Only the registered Capture's private implementation can issue this
    // lifetime. Aliases, counters and received observations remain data.
    public abstract class ProfilePortableSqlAssociationRead : IAsyncDisposable
    {
        internal ProfilePortableSqlAssociationRead() { }
        public abstract Task CopyToAssetLedgerAsync(CancellationToken token);
        public abstract ProfileExportAssetLedger.CapturedSqlNamespace CopyCapturedNamespaceObservation();
        public abstract ValueTask DisposeAsync();
    }

    private sealed partial class PortableMailCaptureOwner
    {
        private SqlAssociationRead? sqlAssociationRead;
        internal void RequireCapturedUnionCopiedWriterDestination(ProfileExportAssetLedger exactLedger,
            ProfileExportOutputRegistry exactRegistry)
        {
            (associationLedger ?? throw SourceSnapshotHeld()).RequireCopiedWriterDestination(exactLedger,exactRegistry);
        }
        internal ProfilePortableSqlAssociationRead ReserveCapturedUnionAssociation(ProfileManagedAssetCapture actualDriver,
            ProfileExportAssetLedger exactLedger)
        {
            actualDriver.RequireCapturedUnionIdentity(Store, read, registry, exactLedger);
            var issued = (SqlAssociationRead)ReserveSqlAssociationRead(exactLedger);
            issued.BindCapturedUnion(actualDriver); return issued;
        }

        public override ProfilePortableSqlAssociationRead ReserveSqlAssociationRead(ProfileExportAssetLedger actualLedger)
        {
            ArgumentNullException.ThrowIfNull(actualLedger);
            RequireNotCurrentPortableMailProducer(this); Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            lock (gate)
            {
                if (started || closing || sqlAssociationRead is not null || associationLedger is null) throw SourceSnapshotHeld();
                var child = new SqlAssociationRead(this, actualLedger);
                sqlAssociationRead = child; // Actual child before receiver admission, never a DTO grant.
                child.ReserveReceivers(); return child;
            }
        }

        private sealed class SqlAssociationRead(PortableMailCaptureOwner owner, ProfileExportAssetLedger ledger)
        : ProfilePortableSqlAssociationRead
    {
        private readonly object gate = new();
        private ProfileExportAssetLedger.SourceReceiver? mailbox, photos;
        private PortableMailInvocation? invocation, closeInvocation;
        private Task? copy, close, actualClose, actualMailboxClose, actualPhotoClose, actualLedgerCreate, actualLedgerCopy;
        private Exception? retirement;
        private bool closing;
        private ProfileManagedAssetCapture? capturedUnionDriver;
        internal void BindCapturedUnion(ProfileManagedAssetCapture exactDriver)
        {
            owner.Store.RequirePortableMailOwner(owner);
            lock (gate)
            {
                if (closing || copy is not null || capturedUnionDriver is not null) throw SourceSnapshotHeld();
                exactDriver.RequireCapturedUnionIdentity(owner.Store, owner.read, owner.registry, ledger);
                capturedUnionDriver = exactDriver;
            }
        }

        internal void ReserveReceivers()
        {
            mailbox = ledger.ReserveSourceReceiver(owner.registry,
                new(0, ProfileExportAssetLedger.RootKind.ManagedMailboxBlob, ProfileExportAssetLedger.CarrierKind.Sql));
            photos = ledger.ReserveSourceReceiver(owner.registry,
                new(1, ProfileExportAssetLedger.RootKind.ContactPhotoCache, ProfileExportAssetLedger.CarrierKind.Sql));
        }
        public override Task CopyToAssetLedgerAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); RequireNotCurrentPortableMailProducer(owner);
            owner.Store.RequireNotCurrentSourceSnapshotProducer(owner.source);
            owner.Store.RequirePortableMailOwner(owner);
            owner.read.RequireCurrentOwnership(owner.Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), owner.Store);
            lock (owner.gate)
            lock (gate)
            {
                if (copy is not null) return copy;
                if (closing || owner.closing || owner.FirstFailure is not null || !owner.actualDriver.IsCompletedSuccessfully ||
                    owner.result is null || owner.associationLedger is null || mailbox is null || photos is null) throw SourceSnapshotHeld();
                owner.consumers.RemoveWhere(value => !value.Live && value.ActualTask is { IsCompleted: true } && value.RetirementFailure is null);
                if (owner.consumers.Count >= 64) throw SourceSnapshotHeld();
                var frame = new PortableMailInvocation(owner, currentPortableMailInvocation.Value);
                invocation = frame; owner.consumers.Add(frame);
                var actual = RunAsync(frame, token); frame.ActualTask = actual; copy = actual;
                frame.Start.TrySetResult(); return actual;
            }
        }
        private async Task RunAsync(PortableMailInvocation frame, CancellationToken token)
        {
            var previous = currentPortableMailInvocation.Value; Exception? first = null;
            try
            {
                await frame.Start.Task.ConfigureAwait(false); currentPortableMailInvocation.Value = frame;
                // Exactly one actual Result consumer and the same captured row
                // tape. No Rules wrapper, query, transaction or second snapshot.
                var actual = owner.result!.RunRetainedExportUseAsync(async _ =>
                {
                    try
                    {
                        actualLedgerCreate = ledger.CreateAsync(token); await actualLedgerCreate.ConfigureAwait(false);
                        actualLedgerCopy = capturedUnionDriver is null
                            ? owner.associationLedger!.CopyCapturedAssociationsAsync(mailbox!, photos!, token)
                            : owner.associationLedger!.CopyCapturedAssociationsAsync(mailbox!, photos!, token, copyCapturedNamespace: true);
                        await actualLedgerCopy.ConfigureAwait(false); return true;
                    }
                    catch (Exception error) { owner.RecordBody(error); throw; } // Raw A before this Result consumer's retirement.
                }, token);
                frame.ActualCallback = actual; await actual.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; owner.RecordBody(error); }
            finally
            {
                try { currentPortableMailInvocation.Value = previous; }
                catch (Exception error) { frame.RetirementFailure ??= error; RecordRetirement(error); first ??= error; }
                frame.Live = false; frame.Settlement.TrySetResult();
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        public override ProfileExportAssetLedger.CapturedSqlNamespace CopyCapturedNamespaceObservation()
        {
            owner.Store.RequirePortableMailOwner(owner);
            owner.read.RequireCurrentOwnership(owner.Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), owner.Store);
            lock (gate)
            {
                if (closing || copy is not { IsCompletedSuccessfully: true } || capturedUnionDriver is null ||
                    owner.associationLedger is null || owner.FirstFailure is not null) throw SourceSnapshotHeld();
                return owner.associationLedger.CopyClosedNamespaceObservation();
            }
        }
        private void RecordRetirement(Exception error)
        { lock (gate) retirement ??= error; owner.RecordRetirement(error); }
        public override ValueTask DisposeAsync()
        {
            RequireNotCurrentPortableMailProducer(owner);
            owner.Store.RequireNotCurrentSourceSnapshotProducer(owner.source);
            lock (gate)
            {
                if (close is not null) return new(close);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var frame = new PortableMailInvocation(owner, currentPortableMailInvocation.Value);
                closeInvocation = frame;
                var actual = CloseAsync(frame, start.Task); actualClose = actual; frame.ActualTask = actual;
                close = actual; closing = true; frame.Start.TrySetResult(); start.TrySetResult(); return new(close);
            }
        }
        private async Task CloseAsync(PortableMailInvocation closeFrame, Task start)
        {
            Exception? first = null; var previous = currentPortableMailInvocation.Value;
            try
            {
                await start.ConfigureAwait(false); currentPortableMailInvocation.Value = closeFrame;
                if (copy is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception error) { owner.RecordBody(error); }
                if (invocation is { } frame)
                {
                    await frame.Settlement.Task.ConfigureAwait(false);
                    if (frame.RetirementFailure is { } failed) RecordRetirement(failed);
                }
                if (mailbox is { } actualMailbox)
                    try { actualMailboxClose ??= CloseReceiverAsync(actualMailbox); await actualMailboxClose.ConfigureAwait(false); }
                    catch (Exception error) { first = error; RecordRetirement(error); }
                if (photos is { } actualPhotos)
                    try { actualPhotoClose ??= CloseReceiverAsync(actualPhotos); await actualPhotoClose.ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (retirement is { } failedClose) first ??= failedClose;
            }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            finally
            {
                try { currentPortableMailInvocation.Value = previous; }
                catch (Exception error) { first ??= error; closeFrame.RetirementFailure ??= error; RecordRetirement(error); }
                closeFrame.Live = false; closeFrame.Settlement.TrySetResult();
            }
            if (retirement is { } physical) first ??= physical;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private static async Task CloseReceiverAsync(ProfileExportAssetLedger.SourceReceiver actual) =>
            await actual.DisposeAsync().ConfigureAwait(false);
    }
}
}
