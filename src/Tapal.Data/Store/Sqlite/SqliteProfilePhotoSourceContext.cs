using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Platform;
using FrameWire = Tapal.Platform.ProfileExportPrivateContextFrame;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Internal opt-in source plumbing only. The ordinary capture path never
    // calls this. The actual retained Store/read/ledger issues the source child.
    internal IAsyncDisposable ReserveCurrentPhotoSourceContext(ProfilePortableMailCapture actualCapture,
        ProfileExportOutputRegistry actualRegistry, PhotoContextSpool actualSpool)
    {
        if (actualCapture is not PortableMailCaptureOwner exact || !ReferenceEquals(exact.Store, this))
            throw SourceSnapshotHeld();
        return exact.ReserveCurrentPhotoSourceContext(actualRegistry, actualSpool);
    }
    internal IAsyncDisposable ReserveCurrentPhotoSourceContext(ProfilePortableMailCapture actualCapture,
        ProfileExportOutputRegistry actualRegistry, PhotoContextSpool actualSpool,
        IProfilePhotoSourcePathMapping actualPhotoMapping)
    {
        ArgumentNullException.ThrowIfNull(actualPhotoMapping);
        actualPhotoMapping.RequireRetainedSource();
        if (actualCapture is not PortableMailCaptureOwner exact || !ReferenceEquals(exact.Store, this))
            throw SourceSnapshotHeld();
        return exact.ReserveCurrentPhotoSourceContext(actualRegistry, actualSpool, actualPhotoMapping);
    }
    private sealed partial class PortableMailCaptureOwner
    {
        internal IAsyncDisposable ReserveCurrentPhotoSourceContext(ProfileExportOutputRegistry actualRegistry,
            PhotoContextSpool actualSpool, IProfilePhotoSourcePathMapping? actualPhotoMapping = null)
        {
            Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            lock (gate)
            {
                if (started || closing || !ReferenceEquals(registry, actualRegistry) || associationLedger is null)
                    throw SourceSnapshotHeld();
                return associationLedger.ReserveCurrentPhotoSourceContext(actualSpool, actualPhotoMapping);
            }
        }
    }
    private sealed partial class SqlAssociationLedger
    {
        private CurrentPhotoSourceContext? currentPhotoSourceContext;
        private PortableMailCaptureOwner ExactCurrentPhotoOwner =>
            owner as PortableMailCaptureOwner ?? throw ProfileSqlOwnership();
        internal IAsyncDisposable ReserveCurrentPhotoSourceContext(PhotoContextSpool actualSpool,
            IProfilePhotoSourcePathMapping? actualPhotoMapping = null)
        {
            ExactCurrentPhotoOwner.Store.RequirePortableMailOwner(ExactCurrentPhotoOwner);
            ExactCurrentPhotoOwner.read.RequireCurrentOwnership(ExactCurrentPhotoOwner.Store.ProfileMutationParticipant ?? throw ProfileSqlOwnership(), ExactCurrentPhotoOwner.Store);
            lock (gate)
            {
                if (create is not null || closing || currentPhotoSourceContext is not null) throw ProfileSqlOwnership();
                var actual = new CurrentPhotoSourceContext(this, ExactCurrentPhotoOwner, actualPhotoMapping);
                currentPhotoSourceContext = actual; // Retain partial admission before any next effect.
                physical.Retain(actual);
                if (actualPhotoMapping is not null) physical.Retain(actualPhotoMapping);
                actual.Bind(actualSpool); return actual;
            }
        }
        private Task CopyCurrentPhotoPageBeforeOmissionAsync(Invocation actualFrame,
            ProfileSqlBorrowedRead retained, PagePlan plan)
        {
            if (currentPhotoSourceContext is not { } actual) return Task.CompletedTask;
            RequireCurrentPhotoPage(actualFrame, retained, plan);
            return actual.CopyPageAsync(actualFrame, retained, plan);
        }
        private void RequireCurrentPhotoPage(Invocation actualFrame, ProfileSqlBorrowedRead retained, PagePlan plan)
        {
            ExactCurrentPhotoOwner.Store.RequirePortableMailOwner(ExactCurrentPhotoOwner);
            ExactCurrentPhotoOwner.Store.RequireProfileLogicalSqlRead(retained);
            ExactCurrentPhotoOwner.read.RequireCurrentOwnership(ExactCurrentPhotoOwner.Store.ProfileMutationParticipant ?? throw ProfileSqlOwnership(), ExactCurrentPhotoOwner.Store);
            if (!ReferenceEquals(actualFrame.Owner, this) || !actualFrame.Live ||
                !ReferenceEquals(current.Value, actualFrame) || !ReferenceEquals(activePage, plan) ||
                !ReferenceEquals(retained, ExactCurrentPhotoOwner.logical) || prepared || !created ||
                firstBody is not null || firstRetirement is not null) throw ProfileSqlOwnership();
        }
        private Task CopyCurrentPhotoOccurrenceBindingAsync(Invocation actualFrame, TapeRow row,
            int column, int route, ProfileExportAssetLedger.SourceReceiver actualReceiver,
            (ProfileExportAssetLedger.OccurrenceLocator Location, ProfileExportAssetLedger.OccurrenceProducer Producer) actualCopied,
            CancellationToken token)
        {
            if (currentPhotoSourceContext is not { } actual || route is not (0 or 2)) return Task.CompletedTask;
            RequireCurrentPhotoOccurrence(actualFrame, row, column, route, actualReceiver, actualCopied);
            return actual.CopyOccurrenceBindingAsync(actualFrame, row, column, route, actualReceiver, actualCopied, token);
        }
        private void RequireCurrentPhotoOccurrence(Invocation actualFrame, TapeRow row, int column, int route,
            ProfileExportAssetLedger.SourceReceiver actualReceiver,
            (ProfileExportAssetLedger.OccurrenceLocator Location, ProfileExportAssetLedger.OccurrenceProducer Producer) actualCopied)
        {
            ExactCurrentPhotoOwner.Store.RequirePortableMailOwner(ExactCurrentPhotoOwner);
            ExactCurrentPhotoOwner.read.RequireCurrentOwnership(ExactCurrentPhotoOwner.Store.ProfileMutationParticipant ?? throw ProfileSqlOwnership(), ExactCurrentPhotoOwner.Store);
            ExactCurrentPhotoOwner.Store.RequireProfileLogicalSqlRead(ExactCurrentPhotoOwner.logical ?? throw ProfileSqlOwnership());
            if (!ReferenceEquals(actualFrame.Owner, this) || !actualFrame.Live || !ReferenceEquals(current.Value, actualFrame) ||
                !ReferenceEquals(activeRow, row.Bytes) || !prepared || !created || firstBody is not null || firstRetirement is not null ||
                ExactCurrentPhotoOwner.result?.ProfileSql.ReadState != ProfileLogicalSqlReadState.Complete || route is not (0 or 2) ||
                row.Plan.Table.Name != assetRoutes[route].Table || column < 0 || column >= row.Row.Cells.Length ||
                row.Plan.Table.Columns[column].Name != assetRoutes[route].Column) throw ProfileSqlOwnership();
            actualReceiver.Owner.RequireOutputRegistry(ExactCurrentPhotoOwner.registry);
            actualCopied.Producer.RequireClosed();
            var layout = actualCopied.Producer.Layout; var cell = row.Row.Cells[column];
            if (!ReferenceEquals(actualCopied.Producer.Receiver, actualReceiver) ||
                !ReferenceEquals(actualCopied.Location.Owner, actualReceiver.Owner) ||
                actualCopied.Producer.Known is not { } known || !ReferenceEquals(known.Owner, actualReceiver.Owner) ||
                known.TapeOffset != actualCopied.Location.TapeOffset || actualCopied.Location.TapeOffset != actualCopied.Producer.Offset ||
                actualReceiver.Slot != new ProfileExportAssetLedger.SourceSlot(1, ProfileExportAssetLedger.RootKind.ContactPhotoCache,
                    ProfileExportAssetLedger.CarrierKind.Sql) || layout.Source != actualReceiver.Slot ||
                layout.CarrierOrdinal != row.GlobalRow || layout.FieldOrdinal != column || layout.ElementOrdinal != 0 ||
                layout.Type != assetRoutes[route].Type || layout.KeyLength != cell.Length || cell.Omitted ||
                cell.Kind is not (ProfileLogicalSqlCellKind.Null or ProfileLogicalSqlCellKind.TextBytes)) throw ProfileSqlOwnership();
        }
        // Canonical managed current kinds2/3 retain genuine raw URI bytes and
        // separate derived components. Kind6 is issued only after the actual
        // same-Result copied occurrence has completed its own real close.
        private sealed class CurrentPhotoSourceContext : IAsyncDisposable
        {
            private readonly object photoGate = new();
            private SqlAssociationLedger? ledger;
            private PortableMailCaptureOwner? source;
            private PhotoContextSpool.SqlIngress? ingress;
            private IProfilePhotoSourcePathMapping? pathMapping;
            private Task? page, append, close;
            private byte[]? frameBytes, nativeComponents;
            private FrameWire.Field[]? fields;
            private Exception? retirement, bufferRetirement;
            private bool closing;
            internal CurrentPhotoSourceContext(SqlAssociationLedger ledger, PortableMailCaptureOwner source,
                IProfilePhotoSourcePathMapping? pathMapping)
            { this.ledger = ledger; this.source = source; this.pathMapping = pathMapping; }
            internal void Bind(PhotoContextSpool actualSpool)
            {
                var actualSource = source ?? throw ProfileSqlOwnership();
                actualSource.Store.RequirePortableMailOwner(actualSource);
                actualSource.read.RequireCurrentOwnership(actualSource.Store.ProfileMutationParticipant ?? throw ProfileSqlOwnership(), actualSource.Store);
                pathMapping?.RequireRetainedSource();
                ingress = actualSource.registry.BindPhotoSqlIngress(actualSpool, this, 0, historical: false);
            }
            internal Task CopyPageAsync(Invocation actualFrame, ProfileSqlBorrowedRead retained, PagePlan plan)
            {
                var kind = plan.Table.Name switch
                { "accounts" => (ushort)1, "contacts" => (ushort)2,
                    "account_removal_photo_pointer_entries" => (ushort)3, "account_removal_photo_pointer_preimages" => (ushort)4,
                    "account_removal_intents" => (ushort)5, _ => (ushort)0 };
                if (kind == 0) return Task.CompletedTask;
                lock (photoGate)
                {
                    if (closing || retirement is not null || page is { IsCompleted: false } || ingress is null) throw ProfileSqlOwnership();
                    var actual = ingress.RunAsync(async (exactIngress, token) =>
                    {
                        foreach (var row in plan.Rows)
                        {
                            ledger!.RequireCurrentPhotoPage(actualFrame, retained, plan);
                            await CopyRowAsync(exactIngress, plan, row, kind, token).ConfigureAwait(false);
                            if (retirement is not null) return; // B is surfaced outside the spool body frame.
                        }
                    }, CancellationToken.None);
                    var joined = JoinPageCopyAsync(actual);
                    page = joined; return joined;
                }
            }
            internal Task CopyOccurrenceBindingAsync(Invocation actualFrame, TapeRow row, int column, int route,
                ProfileExportAssetLedger.SourceReceiver actualReceiver,
                (ProfileExportAssetLedger.OccurrenceLocator Location, ProfileExportAssetLedger.OccurrenceProducer Producer) actualCopied,
                CancellationToken token)
            {
                var cell = row.Row.Cells[column];
                if (pathMapping is null || cell.Kind != ProfileLogicalSqlCellKind.TextBytes || cell.Length == 0 ||
                    pathMapping.MeasureNativeComponents(row.Bytes.Value.AsSpan(cell.Offset, cell.Length), row.Plan.Encoding) == 0)
                    return Task.CompletedTask;
                lock (photoGate)
                {
                    if (closing || retirement is not null || page is { IsCompleted: false } || ingress is null) throw ProfileSqlOwnership();
                    var actual = ingress.RunAsync(async (exactIngress, ct) =>
                    {
                        ledger!.RequireCurrentPhotoOccurrence(actualFrame, row, column, route, actualReceiver, actualCopied);
                        exactIngress.ReserveOwnedFrameDestinations(FrameWire.HeaderBytes, 2);
                        Exception? first = null;
                        try
                        {
                            frameBytes = new byte[FrameWire.HeaderBytes];
                            FrameWire.Begin(frameBytes, 6, 0, exactIngress.NextFactOrdinal, 0, 1);
                            exactIngress.CopyCaptureNonce(frameBytes.AsSpan(32, 16));
                            FrameWire.BindSql(frameBytes, 0, row.Plan.Catalog, row.Plan.Table.Ordinal, row.Row.Ordinal, row.Row.RowId);
                            FrameWire.BindOccurrence(frameBytes, actualCopied.Location.TapeOffset);
                            append = exactIngress.AppendAsync(frameBytes, ct); await append.ConfigureAwait(false);
                        }
                        catch (Exception error)
                        { if (!ReferenceEquals(error, retirement)) { first = error; ledger?.RecordBody(error); } }
                        finally { TryRetireOwnBuffers(); }
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    }, token);
                    var joined = JoinPageCopyAsync(actual); page = joined; return joined;
                }
            }
            private async Task JoinPageCopyAsync(Task actualIngressCopy)
            {
                Exception? first = null;
                try { await actualIngressCopy.ConfigureAwait(false); }
                catch (Exception error) { first = error; }
                // The genuine ingress frame has ended. Cached cleanup B must
                // not pass through its producer/body error classifier.
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                if (retirement is { } failed) ExceptionDispatchInfo.Capture(failed).Throw();
            }
            private async Task CopyRowAsync(PhotoContextSpool.SqlIngress exactIngress,
                PagePlan plan, RowPlan row, ushort kind, CancellationToken token)
            {
                var derived = kind is 2 or 3;
                var count = kind == 2 ? 11 : kind is 1 or 3 ? 4 : kind == 4 ? 8 : 6;
                var rawCount = derived ? count - 1 : count; var nativeLength = 0;
                var rawUri = derived ? SelectCell(plan, row, kind == 2 ? "photo_uri" : "raw_photo_uri") : default;
                if (derived)
                {
                    if (pathMapping is null || rawUri.Kind != ProfileLogicalSqlCellKind.TextBytes || rawUri.Length == 0) return;
                    nativeLength = pathMapping.MeasureNativeComponents(plan.Borrowed.Span.Slice(rawUri.Offset, rawUri.Length), plan.Encoding);
                    if (nativeLength == 0) return; // Non-managed/unqualified forms remain original ordinary source data.
                }
                var length = checked(FrameWire.HeaderBytes + FrameWire.DescriptorBytes * count + nativeLength);
                for (var index = 0; index < rawCount; index++)
                {
                    var cell = SelectCell(plan, row, Column(kind, index));
                    if (cell.Kind == ProfileLogicalSqlCellKind.TextBytes) length = checked(length + cell.Length);
                    else if (cell.Kind is not (ProfileLogicalSqlCellKind.Null or ProfileLogicalSqlCellKind.Integer))
                        throw new ProfileSqlMalformedException();
                }
                // Include the admitted component array and its complete frame
                // copy overlap before either source destination is allocated.
                exactIngress.ReserveOwnedFrameDestinations(checked(length + nativeLength + 64L * count), checked(3 * count + (derived ? 3 : 2)));
                Exception? first = null;
                try
                {
                    fields = new FrameWire.Field[count]; frameBytes = new byte[length];
                    if (derived)
                    {
                        nativeComponents = new byte[nativeLength];
                        pathMapping!.WriteNativeComponents(plan.Borrowed.Span.Slice(rawUri.Offset, rawUri.Length), plan.Encoding, nativeComponents);
                        fields[count - 1] = FrameWire.Field.NativeComponents(nativeComponents);
                    }
                    for (var index = 0; index < rawCount; index++)
                    {
                        var cell = SelectCell(plan, row, Column(kind, index));
                        fields[index] = cell.Kind == ProfileLogicalSqlCellKind.Integer ? FrameWire.Field.Integer(cell.Number) :
                            cell.Kind == ProfileLogicalSqlCellKind.Null ? FrameWire.Field.RawText(default, 1, 0) :
                            FrameWire.Field.RawText(plan.Borrowed.Slice(cell.Offset, cell.Length), cell.Length == 0 ? (byte)2 : (byte)3,
                                checked((byte)((int)plan.Encoding + 1)));
                    }
                    FrameWire.Begin(frameBytes, kind, count, exactIngress.NextFactOrdinal, 0, 1);
                    exactIngress.CopyCaptureNonce(frameBytes.AsSpan(32, 16));
                    FrameWire.BindSql(frameBytes, 0, plan.Catalog, plan.Table.Ordinal, row.Ordinal, row.RowId);
                    FrameWire.WriteFields(frameBytes, fields);
                    append = exactIngress.AppendAsync(frameBytes, token);
                    await append.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    if (!ReferenceEquals(error, retirement)) { first = error; ledger?.RecordBody(error); }
                }
                finally { TryRetireOwnBuffers(); }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            private static Cell SelectCell(PagePlan plan, RowPlan row, string name)
            {
                for (var index = 0; index < plan.Table.Columns.Count; index++)
                    if (plan.Table.Columns[index].Name == name) return row.Cells[index];
                throw new ProfileSqlMalformedException();
            }
            private static string Column(ushort kind, int index) => (kind, index) switch
            {
                (1, 0) => "id", (1, 1) => "provider_kind", (1, 2) => "account_incarnation_id", (1, 3) => "is_enabled",
                (2, 0) => "id", (2, 1) => "source_account_id", (2, 2) => "external_uid", (2, 3) => "photo_uri",
                (2, 4) => "provider_witness_id", (2, 5) => "provider_witness_account_id", (2, 6) => "provider_witness_incarnation_id",
                (2, 7) => "provider_witness_issuer", (2, 8) => "provider_witness_subject", (2, 9) => "provider_witness_resource_id",
                (3, 0) => "account_id", (3, 1) => "contact_id", (3, 2) => "raw_photo_uri",
                (4 or 5, 0) => "account_id", (4 or 5, 1) => "operation_id", (4 or 5, 2) => "local_generation",
                (4 or 5, 3) => "mode", (4, 4) => "account_incarnation_id", (4, 5) => "contact_count",
                (4, 6) => "pointer_count", (4, 7) => "pointer_bytes", (5, 4) => "stage", (5, 5) => "is_sealed",
                _ => throw new ProfileSqlMalformedException()
            };
            private void RecordRetirement(Exception error)
            {
                retirement ??= error;
                ledger?.RecordRetirement(error);
                source?.registry.RecordRetirementFailure(error);
            }
            private void TryRetireOwnBuffers()
            {
                if (bufferRetirement is not null) return; // A failed zero never grants reuse or a second attempt.
                if (append is { IsCompleted: false })
                {
                    bufferRetirement = ProfileSqlOwnership(); RecordRetirement(bufferRetirement); return;
                }
                try
                {
                    if (nativeComponents is { } actualNative) CryptographicOperations.ZeroMemory(actualNative);
                    nativeComponents = null;
                    if (frameBytes is { } actual) CryptographicOperations.ZeroMemory(actual);
                    frameBytes = null;
                    if (fields is { } actualFields) Array.Clear(actualFields);
                    fields = null; append = null;
                }
                catch (Exception error) { bufferRetirement ??= error; RecordRetirement(error); }
            }
            public ValueTask DisposeAsync()
            {
                TaskCompletionSource start; Task actual;
                lock (photoGate)
                {
                    if (close is not null) return new(close);
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    actual = CloseAsync(start.Task, page); close = actual; closing = true;
                }
                start.TrySetResult(); return new(actual);
            }
            private async Task CloseAsync(Task start, Task? actualPage)
            {
                await start.ConfigureAwait(false);
                if (actualPage is not null) try { await actualPage.ConfigureAwait(false); } catch { /* Actual source A/B already retained independently. */ }
                if (append is { } actualAppend)
                    try { await actualAppend.ConfigureAwait(false); } catch { /* Actual borrower has settled; body A is retained. */ }
                if (ingress is { } actualIngress)
                    try { await actualIngress.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirement(error); }
                TryRetireOwnBuffers();
                if (pathMapping is { } actualMapping)
                    try { await actualMapping.DisposeAsync().ConfigureAwait(false); pathMapping = null; }
                    catch (Exception error) { RecordRetirement(error); }
                if (retirement is { } failed) ExceptionDispatchInfo.Capture(failed).Throw();
                // The original Result/read remains in its ordinary close graph;
                // the private spool retains only this now-empty source identity.
                ingress = null; source = null; ledger = null;
            }
        }
    }
}
