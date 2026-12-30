// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public sealed partial class ProfileRecoveryRootCapture
    {
        // A real SQL feed prerequisite, not whole history/material coverage or
        // Prepared authority. Each episode uses the existing canonical read and
        // original row/join/replay engine; no current Result is manufactured.
        internal Task<ProfileManagedBlobSourceRead.CensusObservation> RunCanonicalHistoricalPortableSqlAsync(
            HistoricalSqlReadBudget budget,
            Func<string, int, IReadOnlyList<string>, IReadOnlyList<ProfilePortableMailTablePlan>> selectPlans,
            Func<string, ProfileTransferSqlTableObservation, ProfileExportPrivateStage.StageFact, CancellationToken, Task> tableConsumer,
            Func<string, RuleOriginalSourceSqlSnapshot, ProfileLogicalSqlSection, CancellationToken, Task> completedConsumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(budget); ArgumentNullException.ThrowIfNull(selectPlans);
            ArgumentNullException.ThrowIfNull(tableConsumer); ArgumentNullException.ThrowIfNull(completedConsumer);
            if (budget.MaximumLiveStatements <= 0 || budget.MaximumOwnedArrays < 4 || budget.MaximumWorkingBytes < 0)
                throw RecoveryHeld();
            var actual = historical ?? throw RecoveryHeld();
            var usesTrackedSendPortableSyntax = budget.UsesTrackedSendPortableSyntax;
            read.RequireCurrentOwnership(participant, store);
            actual.Registry.ReserveHistoricalSourceOwnership(16384, 256);
            return RunHistoricalAsync((context, cancellation) => context.RunActualCanonicalPortableSqlAsync(
                budget, usesTrackedSendPortableSyntax, selectPlans, tableConsumer, completedConsumer, cancellation), token);
        }

        private sealed partial class HistoricalSourceContext
        {
            private ProfileExportAssetLedger.SourceReceiver? globalSqlMailbox, globalSqlPhotos;
            private SqlAssociationLedger? materialAssociation;
            private int materialCatalog;
            internal ProfileExportAssetLedger.SourceSlot? MaterialSource => globalSqlMailbox?.Source;
            internal int MaterialCatalog => materialCatalog;
            internal void RequireMaterialCopiedAssociation(ProfileExportAssetLedger exactLedger)
            {
                if(!owner.OwnsBlobMaterial||materialAssociation is null||!ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(materialCatalog)||
                    firstRetirement is not null||actualGlobalMailboxClose is not {IsCompletedSuccessfully:true}||actualGlobalPhotoClose is not {IsCompletedSuccessfully:true})throw RecoveryHeld();
                materialAssociation.RequireCopiedWriterDestination(exactLedger,owner.Registry);
            }
            internal void RequireMaterialRow(ProfileExportAssetLedger exactLedger,long localRow,long globalRow)
            {
                RequireMaterialCopiedAssociation(exactLedger);
                var actual=globalSqlMailbox??throw RecoveryHeld();
                if(localRow<0||localRow>=actual.CapturedSqlRowCount||checked(actual.CapturedSqlRowBase+localRow)!=globalRow)throw RecoveryHeld();
            }
            internal void RetainMaterialAssociation(SqlAssociationLedger actual,int catalog)
            {
                if(!owner.OwnsBlobMaterial||materialAssociation is not null||!ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog))throw RecoveryHeld();
                materialAssociation=actual;materialCatalog=catalog;
            }
            private Task? actualGlobalMailboxClose, actualGlobalPhotoClose;
            internal void ReserveGlobalSqlReceivers(ProfileExportAssetLedger actualLedger, int actualEpisodeOrdinal)
            {
                owner.RequireCurrent(this, episode); episode.RequireRetainedBoundFamily();
                if (close is not null || globalSqlMailbox is not null || globalSqlPhotos is not null || actualEpisodeOrdinal is < 0 or >= 126) throw RecoveryHeld();
                owner.Registry.ReserveHistoricalSourceOwnership(8192, 128);
                globalSqlMailbox = actualLedger.ReserveSourceReceiver(owner.Registry,
                    new(checked(4 + 2 * actualEpisodeOrdinal), ProfileExportAssetLedger.RootKind.HistoricalRecovery, ProfileExportAssetLedger.CarrierKind.Sql));
                globalSqlPhotos = actualLedger.ReserveSourceReceiver(owner.Registry,
                    new(checked(5 + 2 * actualEpisodeOrdinal), ProfileExportAssetLedger.RootKind.ContactPhotoCache, ProfileExportAssetLedger.CarrierKind.Sql));
            }
            private void RecordGlobalSqlRetirement(Exception error)
            {
                firstRetirement ??= error;
                try { owner.Root.ObserveRetirement(error); }
                catch (Exception) { /* Reporting cannot replace actual retirement debt. */ }
            }
            private async Task RetireGlobalSqlReceiversAsync()
            {
                Exception? first = null;
                if (globalSqlMailbox is { } mailbox)
                    try { actualGlobalMailboxClose ??= mailbox.DisposeAsync().AsTask(); await actualGlobalMailboxClose.ConfigureAwait(false); }
                    catch (Exception error) { first = error; RecordGlobalSqlRetirement(error); }
                if (globalSqlPhotos is { } photos)
                    try { actualGlobalPhotoClose ??= photos.DisposeAsync().AsTask(); await actualGlobalPhotoClose.ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordGlobalSqlRetirement(error); }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            internal Task RunActualCanonicalPortableSqlAsync(HistoricalSqlReadBudget budget, bool usesTrackedSendPortableSyntax,
                Func<string, int, IReadOnlyList<string>, IReadOnlyList<ProfilePortableMailTablePlan>> selectPlans,
                Func<string, ProfileTransferSqlTableObservation, ProfileExportPrivateStage.StageFact, CancellationToken, Task> tableConsumer,
                Func<string, RuleOriginalSourceSqlSnapshot, ProfileLogicalSqlSection, CancellationToken, Task> completedConsumer,
                CancellationToken token)
            {
                RequireSourceForNativeFactory(); token.ThrowIfCancellationRequested();
                // Before this episode's native namespace and SQL factories, prove
                // the exact predecessor's physical close and reserve one original
                // three-stage generation. Registry retains it on early failure.
                var spool = owner.Registry.ReserveHistoricalReferenceSpool();
                return RunActualSqlAsync(budget, (reader, cancelled) =>
                    (nativeSource ?? throw RecoveryHeld()).ReadCanonicalPortableSqlAsync(reader, spool, usesTrackedSendPortableSyntax, selectPlans,
                        tableConsumer, completedConsumer, cancelled), token);
            }

            private sealed partial class HistoricalNativeSource
            {
                private HistoricalPortableSqlCapture? portableCapture;
                internal async Task ReadCanonicalPortableSqlAsync(HistoricalSqlRead reader, ProfileExportReferenceSpool actualSpool, bool usesTrackedSendPortableSyntax,
                    Func<string, int, IReadOnlyList<string>, IReadOnlyList<ProfilePortableMailTablePlan>> selectPlans,
                    Func<string, ProfileTransferSqlTableObservation, ProfileExportPrivateStage.StageFact, CancellationToken, Task> tableConsumer,
                    Func<string, RuleOriginalSourceSqlSnapshot, ProfileLogicalSqlSection, CancellationToken, Task> completedConsumer,
                    CancellationToken token)
                {
                    RequireActualContext();
                    if (!ReferenceEquals(actualReader, reader) || portableCapture is not null || canonicalQuery is not null)
                        throw RecoveryHeld();
                    context.owner.Registry.ReserveHistoricalSourceOwnership(32768, 512);
                    portableCapture = new(this, actualSpool, usesTrackedSendPortableSyntax, selectPlans, tableConsumer, token);
                    var known = await ReadCanonicalProfileAsync(reader, portableCapture.CopyPageAsync, token).ConfigureAwait(false);
                    await portableCapture.CompleteAsync(known.Logical).ConfigureAwait(false);
                    RequireActualContext();
                    var consumer = completedConsumer(context.episode.Name, known.Rules, known.Logical, token)
                        ?? throw RecoveryHeld();
                    await consumer.ConfigureAwait(false);
                    RequireActualContext();
                    // RunActualSqlAsync's physical close joins this exact child
                    // before its original canonical query, namespace and pins.
                }

                private sealed class HistoricalPortableSqlCapture : IActualPortableSqlCaptureSource, IAsyncDisposable
                {
                    private readonly bool usesTrackedSendPortableSyntax;
                    // Both the original new-format choice and the actual compatible
                    // catalogue are required. No payload sniff or source authority.
                    private bool UsesTrackedSendSyntax => usesTrackedSendPortableSyntax &&
                        ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(Catalog);
                    private readonly HistoricalNativeSource native;
                    private readonly ProfileExportReferenceSpool reservedSpool;
                    private readonly Func<string, int, IReadOnlyList<string>, IReadOnlyList<ProfilePortableMailTablePlan>> selectPlans;
                    private readonly Func<string, ProfileTransferSqlTableObservation, ProfileExportPrivateStage.StageFact, CancellationToken, Task> tableConsumer;
                    private readonly CancellationToken token;
                    private readonly ProfilePhysicalResourceLoan physical;
                    private PortableMailCaptureOwner.TableSlot[]? tables;
                    private SqlAssociationLedger? ledger;
                    private Exception? firstRetirement;
                    private Task? close, actualGlobalCopy;
                    private bool completed, closing;
                    private readonly Func<ProfileCaptureSqlRelationObservation, CancellationToken, Task>? configuredRelation;
                    private Task? actualObservation;
                    private int configuredObservedTable;

                    internal HistoricalPortableSqlCapture(HistoricalNativeSource actual, ProfileExportReferenceSpool actualSpool, bool usesTrackedSendPortableSyntax,
                        Func<string, int, IReadOnlyList<string>, IReadOnlyList<ProfilePortableMailTablePlan>> selectPlans,
                        Func<string, ProfileTransferSqlTableObservation, ProfileExportPrivateStage.StageFact, CancellationToken, Task> tableConsumer,
                        CancellationToken token)
                    {
                        native = actual; reservedSpool = actualSpool;
                        this.usesTrackedSendPortableSyntax = usesTrackedSendPortableSyntax;
                        this.selectPlans = selectPlans; this.tableConsumer = tableConsumer; this.token = token;
                        physical = new(RecordRetirement);
                        if (native.context.owner.configuredRelation is not null)
                            configuredRelation = ObserveConfiguredRelationAsync;
                    }
                    private async Task ObserveConfiguredRelationAsync(ProfileCaptureSqlRelationObservation value, CancellationToken cancellation)
                    {
                        RequireRead();
                        actualObservation = native.context.owner.configuredRelation!(native.context.episode.Name, value, cancellation);
                        await actualObservation.ConfigureAwait(false); RequireRead();
                    }
                    private SqliteLocalMailStore Store => native.context.owner.Root.store;
                    private ProfileExportOutputRegistry Registry => native.context.owner.Registry;
                    private ProfileSqlBorrowedRead Logical => (native.canonicalQuery ?? throw RecoveryHeld()).Logical;
                    private int Catalog => Logical.ObservedCatalog ?? throw RecoveryHeld();
                    private void RequireRegistration()
                    {
                        // Memory identity remains valid on body failure so the
                        // original cached close can retire real physical children.
                        if (!ReferenceEquals(native.context.nativeSource, native) ||
                            !ReferenceEquals(native.portableCapture, this)) throw RecoveryHeld();
                    }
                    private void RequireRead()
                    {
                        RequireRegistration(); native.RequireActualContext();
                        if (closing || completed) throw RecoveryHeld();
                        Store.RequireProfileLogicalSqlRead(Logical);
                        token.ThrowIfCancellationRequested();
                    }
                    private void RecordBody(Exception error)
                    {
                        if (ReferenceEquals(error, firstRetirement) || ledger is { } actual && actual.IsKnownRetirement(error))
                        { RecordRetirement(error); return; }
                        native.ObserveBody(error);
                    }
                    private void RecordRetirement(Exception error)
                    { firstRetirement ??= error; native.ObserveRetirement(error); }
                    private void RecordCloseRetirement(Exception error)
                    {
                        try { RecordRetirement(error); }
                        catch (Exception) { /* Continue independent closes; original debt is retained first. */ }
                    }

                    private async Task PrepareAsync()
                    {
                        RequireRead();
                        if (tables is not null) return;
                        var catalog = Catalog;
                        if (!ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog)) throw RecoveryHeld();
                        // Actual observed scalar bounds precede names/plans/ledger
                        // arrays and every copied page/replay/parser destination.
                        // This is one serial owned working peak, reserved through
                        // Registry close, not a GC/native/private heap certificate.
                        long working = 8L * 1024 * 1024, references = 65536;
                        foreach (var observed in Logical.ObservedTables)
                        {
                            if (observed.Table.Classification == ProfileLogicalSqlTableClass.DerivedCountOnly ||
                                IsPortableRulesTable(observed.Table.Name)) continue;
                            var rows = Math.Min(observed.ObservedRowCount, ProfileLogicalSqlLimits.MaximumRowsPerPage);
                            var cells = checked(rows * observed.Table.Columns.Count);
                            var encoded = Math.Min(ProfileLogicalSqlLimits.MaximumPageBytes, checked(
                                ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(observed.Table) + observed.ObservedRawBytes +
                                rows * (9L * observed.Table.Columns.Count + (observed.Table.HasSourceRowId ? 8 : 0))));
                            working = Math.Max(working, checked(16L * encoded + 2048L * cells + 8L * 1024 * 1024));
                            references = Math.Max(references, checked(32L * cells + 65536));
                        }
                        Registry.ReserveHistoricalSourceOwnership(checked(working + 4096L * ProfileLogicalSqlLimits.MaximumTables),
                            checked((int)(references + 64L * ProfileLogicalSqlLimits.MaximumTables)));
                        if (native.context.owner.configuredStart is { } startObserver)
                        {
                            actualObservation = startObserver(native.context.episode.Name, catalog, Logical.TextEncoding ?? throw RecoveryHeld(), token);
                            await actualObservation.ConfigureAwait(false); RequireRead();
                        }
                        var names = Array.AsReadOnly(PortableSqlTablesForCatalog(catalog).Select(table => table.Name).ToArray());
                        var offered = selectPlans(native.context.episode.Name, catalog, names) ?? throw RecoveryHeld();
                        RequireRead();
                        var plans = CopyPortableMailPlans(offered, catalog);
                        tables = plans.Select(plan => new PortableMailCaptureOwner.TableSlot(plan)).ToArray();
                        ledger = new SqlAssociationLedger(this); // Exact retained child before physical scratch registration.
                        ledger.ReserveScratch(); // Confirmed predecessor close; original scoped FD/disk slots.
                        foreach (var slot in tables)
                        {
                            RequireRead();
                            slot.Producer = Registry.ReserveCaptureItem(new(slot.Plan.ItemId,
                                IsPortableQueuedTable(slot.Plan.TableName) ? ProfileTransferPayloadKind.NonRunnableProviderQueueArchive :
                                    ProfileTransferPayloadKind.LogicalMailboxData, PortableTablePayloadSchema(slot.Plan.TableName, catalog, UsesTrackedSendSyntax), slot.Plan.MaximumPlaintextLength));
                            if (native.context.owner.configuredPayload is { } payloadObserver)
                            {
                                actualObservation = payloadObserver(native.context.episode.Name,
                                    checked((ushort)ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(slot.Plan.TableName)), slot.Producer, token);
                                await actualObservation.ConfigureAwait(false); RequireRead();
                            }
                            EnsurePortableTableWriter(slot, catalog, UsesTrackedSendSyntax);
                        }
                        await ledger.CreateAsync().ConfigureAwait(false);
                        RequireRead();
                    }

                    internal async Task CopyPageAsync(ProfileLogicalSqlTable table, ReadOnlyMemory<byte> borrowed)
                    {
                        RequireRead();
                        if (IsPortableRulesTable(table.Name)) return; // Existing genuine Rules reader owns that projection.
                        await PrepareAsync().ConfigureAwait(false);
                        var observed = Logical.ObservedTables.Single(value => ReferenceEquals(value.Table, table));
                        var projection = ProfileTransferQueuedProjection.ForSqlPage(RecordBody, RecordRetirement, RecordRetirement);
                        physical.Retain(projection); // Before actual parser/temp factories; retained on unknown close.
                        Exception? first = null;
                        try
                        {
                            await (ledger ?? throw RecoveryHeld()).CopyPageAsync(Logical, observed, borrowed, projection).ConfigureAwait(false);
                            RequireRead();
                        }
                        catch (Exception error) { first = error; RecordBody(error); }
                        try { await physical.RetireAsync(projection).ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; RecordRetirement(error); }
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    }

                    internal async Task CompleteAsync(ProfileLogicalSqlSection known)
                    {
                        RequireRead();
                        if (!ReferenceEquals(known, Logical.Known) || !Logical.ReadCommitKnown ||
                            known.ReadState != ProfileLogicalSqlReadState.Complete || known.Fault is not null)
                            throw RecoveryHeld();
                        await PrepareAsync().ConfigureAwait(false); // All-empty tables still get real headers/terminals.
                        await (ledger ?? throw RecoveryHeld()).PrepareActualSourceReplayAsync().ConfigureAwait(false);
                        RequireRead();
                        var projection = ProfileTransferQueuedProjection.ForSqlPage(RecordBody, RecordRetirement, RecordRetirement);
                        physical.Retain(projection);
                        Exception? first = null;
                        try
                        {
                            var observations = projection.Run(() => ProjectOwnedSqlArchiveTableObservations(known));
                            foreach (var observed in observations)
                            {
                                RequireRead();
                                if (observed.SourceClassification == ProfileLogicalSqlTableClass.DerivedCountOnly ||
                                    IsPortableRulesTable(observed.TableName))
                                {
                                    await ObserveConfiguredTableAsync(known, observed.TableName, null).ConfigureAwait(false);
                                    continue;
                                }
                                var slot = (tables ?? throw RecoveryHeld()).Single(value => value.Plan.TableName == observed.TableName);
                                await ledger.ReplayTableAsync(slot, observed, projection).ConfigureAwait(false);
                                RequireRead();
                                slot.KnownObservation = observed;
                                await EnsurePortableTableHeaderAsync(slot, projection, token).ConfigureAwait(false);
                                await slot.Writer!.WriteTerminalAsync(projection, observed, slot.Producer!.WriteAsync, token).ConfigureAwait(false);
                                slot.KnownSeal = await slot.Producer.SealAsync(token).ConfigureAwait(false);
                                RequireRead();
                                var consumer = tableConsumer(native.context.episode.Name, observed, slot.KnownSeal, token)
                                    ?? throw RecoveryHeld();
                                await consumer.ConfigureAwait(false);
                                RequireRead();
                                await ObserveConfiguredTableAsync(known, observed.TableName, slot.Producer).ConfigureAwait(false);
                            }
                        }
                        catch (Exception error) { first = error; RecordBody(error); }
                        try { await physical.RetireAsync(projection).ConfigureAwait(false); }
                        catch (Exception error) { first ??= error; RecordRetirement(error); }
                        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                        if (native.context.globalSqlMailbox is { } mailbox)
                        {
                            var photos = native.context.globalSqlPhotos ?? throw RecoveryHeld();
                            actualGlobalCopy = ledger.CopyCapturedAssociationsAsync(mailbox, photos, token,
                                copyCapturedNamespace: true, historicalEpisode: native.context.episode.Name);
                            await actualGlobalCopy.ConfigureAwait(false); RequireRead();
                            await native.context.RetireGlobalSqlReceiversAsync().ConfigureAwait(false); RequireRead();
                        }
                        if(native.context.owner.OwnsBlobMaterial)
                        {
                            if(actualGlobalCopy is not {IsCompletedSuccessfully:true})throw RecoveryHeld();
                            native.context.RetainMaterialAssociation(ledger,Catalog);
                        }
                        if (native.context.owner.configuredSource is { } sourceObserver)
                        {
                            if (configuredObservedTable != known.Tables.Count) throw RecoveryHeld();
                            actualObservation = sourceObserver(native.context.episode.Name, known, token);
                            await actualObservation.ConfigureAwait(false); RequireRead();
                        }
                        completed = true; // Real SQL/global reference copy; no whole material/Prepared grant.
                    }

                    private async Task ObserveConfiguredTableAsync(ProfileLogicalSqlSection known, string name,
                        ProfileExportOutputRegistry.StageProducer? producer)
                    {
                        if (native.context.owner.configuredTable is not { } tableObserver) return;
                        RequireRead();
                        var observed = known.Tables.Single(value => value.Table.Name == name);
                        if (observed.Table.Ordinal != configuredObservedTable) throw RecoveryHeld();
                        // Group0 describes genuine omitted portable output, not
                        // a claim that the native logical reader saw no rows.
                        if (producer is null)
                            observed = observed with { DeliveredRowCount = 0, DeliveredPageCount = 0,
                                DeliveredEncodedBytes = 0, DirectBlobCarrierCount = 0,
                                SerializedOrInlineCarrierCount = 0, DeliveredPageSequenceSha256 = null };
                        actualObservation = tableObserver(native.context.episode.Name, observed,
                            checked((ushort)ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(name)), IsPortableRulesTable(name), producer, token);
                        await actualObservation.ConfigureAwait(false); RequireRead(); configuredObservedTable++;
                    }
                    SqliteLocalMailStore IActualPortableSqlCaptureSource.Store => Store;
                    ProfileExportOutputRegistry IActualPortableSqlCaptureSource.Registry => Registry;
                    IReadOnlyList<PortableMailCaptureOwner.TableSlot> IActualPortableSqlCaptureSource.Tables => tables ?? throw RecoveryHeld();
                    int IActualPortableSqlCaptureSource.SourceCatalog => Catalog;
                    bool IActualPortableSqlCaptureSource.UsesTrackedSendSyntax => UsesTrackedSendSyntax;
                    ProfileSqlBorrowedRead IActualPortableSqlCaptureSource.Logical => Logical;
                    Func<ProfileCaptureSqlRelationObservation, CancellationToken, Task>? IActualPortableSqlCaptureSource.RelationObserver => configuredRelation;
                    // Only the exact retained material-bound context owns these receivers.
                    ProfileExportAssetLedger.SourceSlot IActualPortableSqlCaptureSource.MailboxSqlSlot =>
                        native.context.globalSqlMailbox?.Source ?? throw RecoveryHeld();
                    ProfileExportAssetLedger.SourceSlot IActualPortableSqlCaptureSource.PhotoSqlSlot =>
                        native.context.globalSqlPhotos?.Source ?? throw RecoveryHeld();
                    void IActualPortableSqlCaptureSource.RequireRegisteredOwner() => RequireRegistration();
                    void IActualPortableSqlCaptureSource.RequireSourceRead() => RequireRead();
                    void IActualPortableSqlCaptureSource.RequireActualCurrentResult(SourceSnapshotResult actual) => throw RecoveryHeld();
                    ProfileLogicalSqlSection IActualPortableSqlCaptureSource.RequireCompletedSourceSection()
                    {
                        RequireRead(); var actual = Logical.Known;
                        if (!Logical.ReadCommitKnown || actual.ReadState != ProfileLogicalSqlReadState.Complete || actual.Fault is not null)
                            throw RecoveryHeld();
                        return actual;
                    }
                    ProfileExportReferenceSpool IActualPortableSqlCaptureSource.ReserveExactRowSpool()
                    {
                        RequireRead(); Registry.RequireHistoricalReferenceSpool(reservedSpool);
                        return reservedSpool;
                    }
                    bool IActualPortableSqlCaptureSource.MatchesActualWriterConfiguration(long mode, string? capturedKey)
                    {
                        if(!native.context.owner.OwnsBlobMaterial)return false;
                        RequireRead();return mode==2&&string.Equals(capturedKey,native.context.owner.MaterialWriterKey,StringComparison.Ordinal);
                    }
                    bool IActualPortableSqlCaptureSource.MatchesActualWriterConfiguration(long mode, ReadOnlySpan<byte> capturedKey,
                        ProfileLogicalSqlTextEncoding encoding)
                    {
                        if(!native.context.owner.OwnsBlobMaterial)return false;
                        RequireRead();return mode==2&&AttachmentBlobStore.CapturedTextEquals(capturedKey,encoding,
                            native.context.owner.MaterialWriterKey??throw RecoveryHeld());
                    }
                    Task IActualPortableSqlCaptureSource.EnsureTableHeaderAsync(PortableMailCaptureOwner.TableSlot slot,
                        ProfileTransferQueuedProjection control, CancellationToken cancelled)
                    {
                        RequireRead();
                        if (!(tables ?? throw RecoveryHeld()).Contains(slot)) throw RecoveryHeld();
                        return EnsurePortableTableHeaderAsync(slot, control, cancelled);
                    }
                    void IActualPortableSqlCaptureSource.RecordBody(Exception error) => RecordBody(error);
                    void IActualPortableSqlCaptureSource.RecordRetirement(Exception error) => RecordRetirement(error);
                    void IActualPortableSqlCaptureSource.RecordCaptureObservationFailure(Exception error) => RecordBody(error);

                    public ValueTask DisposeAsync()
                    {
                        RequireRegistration();
                        if (close is not null) return new(close);
                        closing = true; close = CloseAsync(); return new(close);
                    }
                    private async Task CloseAsync()
                    {
                        var ownsGlobalReceivers = native.context.globalSqlMailbox is not null ||
                            native.context.globalSqlPhotos is not null;
                        try
                        {
                            if (actualGlobalCopy is { } copied)
                                try { await copied.ConfigureAwait(false); }
                                catch (Exception error)
                                {
                                    if (!ownsGlobalReceivers) RecordBody(error);
                                    else try { RecordBody(error); }
                                        catch (Exception) { /* The original body/retirement error precedes reporting. */ }
                                }
                            try { await native.context.RetireGlobalSqlReceiversAsync().ConfigureAwait(false); }
                            catch (Exception error) when (ownsGlobalReceivers) { RecordCloseRetirement(error); }
                            if (ledger is { } actual)
                                try { await actual.DisposeAsync().ConfigureAwait(false); }
                                catch (Exception error) when (ownsGlobalReceivers) { RecordCloseRetirement(error); }
                            try { await physical.DisposeAsync().ConfigureAwait(false); }
                            catch (Exception error) when (ownsGlobalReceivers) { RecordCloseRetirement(error); }
                            if (firstRetirement is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                        }
                        catch (Exception error) when (!ownsGlobalReceivers) { RecordRetirement(error); throw; }
                    }
                }
            }
        }
    }
}
