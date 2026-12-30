using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private readonly HashSet<PortableMailCaptureOwner> portableMailCaptures = new();
    private static readonly AsyncLocal<PortableMailInvocation?> currentPortableMailInvocation = new();

    /// <summary>Closed table metadata and bounded output credit only. Neither an
    /// item ID nor a stage fact grants mapping, source or Prepared authority.</summary>
    public sealed record ProfilePortableMailTablePlan(string TableName, string ItemId, long MaximumPlaintextLength);

    /// <summary>Reserve and retain the actual registry before this memory-only
    /// call. The returned owner is additionally retained by this exact read before
    /// Start. Episode/asset maps are data; their genuine assembler remains required.</summary>
    public ProfilePortableMailCapture ReserveProfilePortableSqlCapture(
        ProfileMutationReadLease actualRead, ProfileExportOutputRegistry actualOutputRegistry,
        IReadOnlyList<ProfilePortableMailTablePlan> closedTablePlans,
        IReadOnlyDictionary<ProfileTransferSqlRelationshipKey, string>? archivalRelationships,
        IReadOnlyDictionary<string, string>? assembledAssetReferences)
    {
        ArgumentNullException.ThrowIfNull(actualRead);
        ArgumentNullException.ThrowIfNull(actualOutputRegistry);
        ArgumentNullException.ThrowIfNull(closedTablePlans);
        actualRead.RequireCurrentOwnership(ProfileMutationParticipant ?? throw SourceSnapshotHeld(), this);
        var plans = CopyPortableMailPlans(closedTablePlans);
        lock (sourceSnapshotGate)
        {
            if (sourceSnapshotClosing || sourceStoreClosing || portableMailCaptures.Count >= MaximumSourceSnapshotOwners ||
                sourceSnapshotInspector is null || options.RequiredExistingProfile is null) throw SourceSnapshotHeld();
            var owner = new PortableMailCaptureOwner(this, actualRead, actualOutputRegistry,
                plans, archivalRelationships, assembledAssetReferences);
            portableMailCaptures.Add(owner); // Strong actual custody before read admission or effects.
            try { actualRead.RetainPhysicalOwner(owner); }
            catch
            {
                owner.AbandonBeforeStart();
                portableMailCaptures.Remove(owner); // No stage/source factory has run.
                throw;
            }
            return owner;
        }
    }

    private static IEnumerable<ProfileSqlTableDefinition> PortableSqlTablesForCatalog(int catalog) =>
        ProfileSqlTablesForCatalog(catalog).Where(table => !table.Derived && !IsPortableRulesTable(table.Name));

    private static ProfilePortableMailTablePlan[] CopyPortableMailPlans(IReadOnlyList<ProfilePortableMailTablePlan> input) =>
        CopyPortableMailPlans(input, SqliteSchema.CurrentVersion);

    private static ProfilePortableMailTablePlan[] CopyPortableMailPlans(IReadOnlyList<ProfilePortableMailTablePlan> input, int catalog)
    {
        var definitions = PortableSqlTablesForCatalog(catalog).ToArray();
        // This roster comes from the closed compiled source registry, not row
        // cardinality. No new per-row item quota is imposed on valid P1 pages.
        if (input.Count != definitions.Length) throw SourceSnapshotHeld();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new ProfilePortableMailTablePlan[definitions.Length];
        for (var index = 0; index < input.Count; index++)
        {
            var item = input[index] ?? throw SourceSnapshotHeld();
            if (!names.Add(item.TableName) || !ids.Add(item.ItemId) ||
                !definitions.Any(table => table.Name == item.TableName) || item.ItemId is null || item.ItemId.Length != 64 ||
                !item.ItemId.All(static value => value is >= '0' and <= '9' or >= 'a' and <= 'f') ||
                item.MaximumPlaintextLength <= 0 || item.MaximumPlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
                throw SourceSnapshotHeld();
            result[index] = item with { };
        }
        return result;
    }

    private static int PortableTablePayloadSchema(string table, int catalog, bool usesTrackedSendSyntax) =>
        StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog)?StopRetentionAndVcardOriginFormat.SqlTable:
        MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog)?MailSubscriptionCurrentActionsFormat.SqlTable:
        MailCleaningCohortStorageFormat.IsSourceCatalog(catalog)?MailCleaningCohortStorageFormat.SqlTable:
        MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(catalog)?MimeCleaningProtectionEvidenceFormat.SqlTable:catalog==119 && table=="operation_queue"?10:usesTrackedSendSyntax && IsPortableQueuedTable(table) ? 7 :
            ProfileTransferSqlTableArchiveCodec.PayloadSchemaForCatalog(catalog);

    private static void EnsurePortableTableWriter(PortableMailCaptureOwner.TableSlot slot, int catalog,
        bool usesTrackedSendSyntax)
    {
        if (slot.Writer is not null) return;
        var definition = ProfileSqlTablesForCatalog(catalog).Single(table => table.Name == slot.Plan.TableName);
        slot.Writer = ProfileTransferSqlTableArchiveCodec.CreateWriter(new(slot.Plan.TableName,
            definition.SchemaSha, catalog, IsPortableQueuedTable(slot.Plan.TableName) ?
                ProfileTransferSqlTableArchiveRecordKind.QueuedRow : ProfileTransferSqlTableArchiveRecordKind.SqlRow)
            { UsesTrackedSendSyntax = usesTrackedSendSyntax && IsPortableQueuedTable(slot.Plan.TableName) });
    }
    private static async Task EnsurePortableTableHeaderAsync(PortableMailCaptureOwner.TableSlot slot,
        ProfileTransferQueuedProjection control, CancellationToken token)
    {
        if (slot.Created) return;
        var producer = slot.Producer ?? throw SourceSnapshotHeld();
        await producer.CreateAsync(token).ConfigureAwait(false);
        await slot.Writer!.WriteHeaderAsync(control, producer.WriteAsync, token).ConfigureAwait(false);
        slot.Created = true; // Known successful header; actual failed tasks remain registry-owned.
    }

    private static bool IsPortableRulesTable(string table) => table is "rule_original_executions" or
        "rule_original_journal_identity" or "rule_original_preview_captures" or "rule_original_undos";
    private static bool IsPortableQueuedTable(string table) => table is "operation_queue" or
        "operation_review_decisions" or "queue_scheduled_row_instances" or "draft_publications" or
        "draft_preparation_cancellations" or "draft_publication_blobs" or "provider_message_locations";

    private void RequirePortableMailOwner(PortableMailCaptureOwner owner)
    {
        lock (sourceSnapshotGate)
            if (!portableMailCaptures.Contains(owner) || !ReferenceEquals(owner.Store, this)) throw SourceSnapshotHeld();
    }
    private void ForgetPortableMailOwner(PortableMailCaptureOwner owner)
    { lock (sourceSnapshotGate) portableMailCaptures.Remove(owner); }
    private void RequireNotCurrentPortableMailProducer()
    {
        for (var frame = currentPortableMailInvocation.Value; frame is not null; frame = frame.Parent)
            if (frame.Live && ReferenceEquals(frame.Owner.Store, this)) throw SourceSnapshotHeld();
    }
    private static void RequireNotCurrentPortableMailProducer(PortableMailCaptureOwner owner)
    {
        for (var frame = currentPortableMailInvocation.Value; frame is not null; frame = frame.Parent)
            if (frame.Live && ReferenceEquals(frame.Owner, owner)) throw SourceSnapshotHeld();
    }

    private sealed class PortableMailInvocation(PortableMailCaptureOwner owner, PortableMailInvocation? parent)
    {
        internal readonly PortableMailCaptureOwner Owner = owner;
        internal readonly PortableMailInvocation? Parent = parent;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? ActualTask, ActualCallback;
        internal Exception? RetirementFailure;
        internal bool Live = true;
    }

    /// <summary>Only this Store's private registered implementation is issued.
    /// Public facts and copied metadata do not implement or mint this lifetime.</summary>
    public abstract class ProfilePortableMailCapture : IAsyncDisposable
    {
        internal ProfilePortableMailCapture() { }
        public abstract ProfilePortableSqlAssociationRead ReserveSqlAssociationRead(ProfileExportAssetLedger actualLedger);
        public abstract Task StartAsync(CancellationToken token);
        public abstract Exception? FirstFailure { get; }
        public abstract ProfileLogicalSqlSection? ObservedSqlSection { get; }
        public abstract bool RulesPrivacyProjectionRequired { get; }
        public abstract bool GenuineEpisodeAndAssetIssuanceRequired { get; }
        public abstract bool WholeProfilePreparedIssuerRequired { get; }
        public abstract ProfileExportPrivateStage.StageFact? GetKnownTableSeal(string exactTableName);
        public abstract ProfileTransferSqlTableObservation? GetKnownTableObservation(string exactTableName);
        public abstract Task<T> RunRetainedRulesSourceUseAsync<T>(Func<RuleOriginalSourceSqlSnapshot, Task<T>> consumer, CancellationToken token);
        public abstract Task<ProfileExportPrivateStage.StageFact> CaptureRulesArchiveAsync(string itemId,
            long maximumPlaintextLength,
            IReadOnlyDictionary<ProfileTransferRulesRelationshipKey, string>? historicalRelationships,
            CancellationToken token);
        public abstract ProfileTransferRulesArchiveData? KnownRulesArchive { get; }
        public abstract ProfileExportPrivateStage.StageFact? KnownRulesArchiveSeal { get; }
        public abstract ValueTask DisposeAsync();
    }

    /// <summary>The genuine store-issued mail capture lifetime. Table stages and
    /// SQL facts remain data; Rules privacy, real episode/asset issuance, all other
    /// source coverage and the global Prepared issuer are separately required.</summary>
    private sealed partial class PortableMailCaptureOwner : ProfilePortableMailCapture, IActualPortableSqlCaptureSource
    {
        private readonly object gate = new();
        internal readonly ProfileMutationReadLease read;
        internal readonly ProfileExportOutputRegistry registry;
        private readonly IReadOnlyDictionary<ProfileTransferSqlRelationshipKey, string>? relations;
        private readonly IReadOnlyDictionary<string, string>? assets;
        internal readonly TableSlot[] tables;
        private readonly TaskCompletionSource<bool> start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly PortableMailInvocation driverFrame;
        private readonly HashSet<PortableMailInvocation> consumers = new(64);
        private readonly Task actualDriver;
        private readonly TaskCompletionSource readDriverStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<bool>? actualReadDriver;
        private SourceSnapshotOperation? source;
        internal SourceSnapshotResult? result;
        internal ProfileSqlBorrowedRead? logical;
        private RuleOriginalSourceSqlSnapshot? actualRulesCandidate;
        private PageLoan? currentPage;
        private RulesArchiveSlot? rulesArchive;
        private SqlAssociationLedger? associationLedger;
        private Exception? firstBodyFailure, firstRetirementFailure;
        private Task? close, actualCloseProducer;
        private bool started, closing;
        internal readonly SqliteLocalMailStore Store;

        internal sealed class TableSlot(ProfilePortableMailTablePlan plan)
        {
            internal readonly ProfilePortableMailTablePlan Plan = plan;
            internal ProfileExportOutputRegistry.StageProducer? Producer;
            internal ProfileTransferSqlTableArchiveCodec.Writer? Writer;
            internal bool Created;
            internal ProfileExportPrivateStage.StageFact? KnownSeal;
            internal ProfileTransferSqlTableObservation? KnownObservation;
            internal ProfileExportOutputRegistry.ProjectedSqlTableRead? ProjectedRead;
        }
        private sealed class RulesArchiveSlot(string itemId, long maximumPlaintextLength,
            IReadOnlyDictionary<ProfileTransferRulesRelationshipKey, string>? historicalRelationships)
        {
            internal readonly string ItemId = itemId;
            internal readonly long MaximumPlaintextLength = maximumPlaintextLength;
            internal PageLoan? Page;
            internal ProfileExportOutputRegistry.StageProducer? Producer;
            internal RuleOriginalSourceSqlCodecInvocation<ProfileTransferRulesArchiveData>? Receiver;
            internal ProfileTransferRulesArchiveData? KnownData;
            internal ProfileExportPrivateStage.StageFact? KnownSeal;
            internal long? MeasuredLength;
            internal Task<ProfileExportPrivateStage.StageFact>? ActualCapture, ActualSeal;
            internal Task? ActualCreate, ActualWrite;
            internal string? Resolve(ProfileTransferRulesRelationshipKey key) =>
                historicalRelationships is not null && historicalRelationships.TryGetValue(key, out var reference)
                    ? reference : null;
        }

        private sealed class PageLoan(PortableMailCaptureOwner owner, bool sourcePhase)
        {
            internal readonly ProfilePhysicalResourceLoan Resources = new(owner.RecordRetirement);
            internal readonly bool SourcePhase = sourcePhase;
            internal ProfileTransferQueuedProjection? Control, SourceProjection;
            internal Task? ActualTemporaryClose, ActualOutputClose;
        }

        internal PortableMailCaptureOwner(SqliteLocalMailStore store, ProfileMutationReadLease read,
            ProfileExportOutputRegistry registry, ProfilePortableMailTablePlan[] plans,
            IReadOnlyDictionary<ProfileTransferSqlRelationshipKey, string>? relations,
            IReadOnlyDictionary<string, string>? assets)
        {
            Store = store; this.read = read; this.registry = registry; this.relations = relations; this.assets = assets;
            tables = plans.Select(plan => new TableSlot(plan)).ToArray();
            driverFrame = new(this, currentPortableMailInvocation.Value);
            actualDriver = RunDriverAsync(); // Blocked before registry/read publication.
            driverFrame.ActualTask = actualDriver;
        }

        internal void ReserveAssociationLedger()
        {
            Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            lock (gate)
            {
                if (started || closing || associationLedger is not null) throw SourceSnapshotHeld();
                associationLedger = new SqlAssociationLedger(this); // Memory-only actual child before scratch registration.
                associationLedger.ReserveScratch();
            }
        }

        /// <summary>Start once from the exact read. The returned task is the
        /// actual driver; its first A is independent of this owner's cached B.</summary>
        public override Task StartAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            Store.RequirePortableMailOwner(this);
            lock (gate)
            {
                if (started || closing) throw SourceSnapshotHeld();
                started = true; start.TrySetResult(true); return actualDriver;
            }
        }
        internal void AbandonBeforeStart() { lock (gate) { closing = true; start.TrySetResult(false); } }
        public override Exception? FirstFailure { get { lock (gate) return firstBodyFailure ?? firstRetirementFailure; } }
        public override ProfileLogicalSqlSection? ObservedSqlSection => result?.ProfileSql;
        public override bool RulesPrivacyProjectionRequired => true;
        public override bool GenuineEpisodeAndAssetIssuanceRequired => true;
        public override bool WholeProfilePreparedIssuerRequired => true;
        // This is the actual retained seal data, not a source/completion grant.
        public override ProfileExportPrivateStage.StageFact? GetKnownTableSeal(string exactTableName)
        { lock (gate) return tables.SingleOrDefault(table => table.Plan.TableName == exactTableName)?.KnownSeal; }
        public override ProfileTransferSqlTableObservation? GetKnownTableObservation(string exactTableName)
        { lock (gate) return tables.SingleOrDefault(table => table.Plan.TableName == exactTableName)?.KnownObservation; }
        public override ProfileTransferRulesArchiveData? KnownRulesArchive
        { get { lock (gate) return rulesArchive?.KnownData; } }
        public override ProfileExportPrivateStage.StageFact? KnownRulesArchiveSeal
        { get { lock (gate) return rulesArchive?.KnownSeal; } }

        internal void RecordBody(Exception error)
        {
            // This exact private child has already retained actual physical B.
            // Do not turn its cached retirement into a new source/body diagnosis.
            if (registry.IsRecordedCaptureRetirement(error) || associationLedger is { } ledger && ledger.IsKnownRetirement(error) ||
                rulesCorrespondence is { } rules && rules.IsKnownRetirement(error) ||
                rulesTargetBridge is { } targets && targets.IsKnownRetirement(error))
            { RecordRetirement(error); return; }
            lock (gate) firstBodyFailure ??= error;
            result?.Record(error, RuleOriginalSourceSnapshotFault.Consumer);
            read.RecordBodyFailure(error);
        }
        internal void RecordRetirement(Exception error)
        {
            lock (gate) firstRetirementFailure ??= error;
            result?.RecordRetirement(error);
            read.RecordRetirementFailure(error);
        }
        internal void AdoptSource(SourceSnapshotOperation actual)
        {
            Store.RequirePortableMailOwner(this);
            lock (gate)
            {
                if (source is not null || !ReferenceEquals(actual.Store, Store) ||
                    !ReferenceEquals(actual.ProfileRead, read) || !ReferenceEquals(actual.PortableCapture, this)) throw SourceSnapshotHeld();
                source = actual; result = actual.Result; // Before the real source producer starts.
            }
        }
        internal void BindLogicalRead(ProfileSqlBorrowedRead actual)
        {
            Store.RequireProfileLogicalSqlRead(actual);
            lock (gate)
            {
                if (logical is not null || source is null || !ReferenceEquals(actual.Context.Operation, source) ||
                    !ReferenceEquals(actual.Context, source.Context)) throw SourceSnapshotHeld();
                logical = actual;
            }
        }
        internal void AdoptRulesCandidate(RuleOriginalSourceSqlSnapshot? candidate)
        {
            lock (gate)
            {
                rulesCorrespondence?.BindCandidate(candidate);
                actualRulesCandidate = candidate; // Actual same-read first-known data only.
            }
        }

        private async Task RunDriverAsync()
        {
            var previous = currentPortableMailInvocation.Value; Exception? first = null;
            try
            {
                if (!await start.Task.ConfigureAwait(false)) return;
                currentPortableMailInvocation.Value = driverFrame;
                actualReadDriver = read.RunRetainedAsync(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store,
                    async () =>
                    {
                        await readDriverStart.Task.ConfigureAwait(false);
                        // All actual stage slots are strongly assigned before the
                        // first SQL/provider/layout/lifecycle/source callback.
                        foreach (var table in tables)
                            table.Producer = registry.ReserveCaptureItem(new(table.Plan.ItemId,
                                IsPortableQueuedTable(table.Plan.TableName) ? ProfileTransferPayloadKind.NonRunnableProviderQueueArchive :
                                    ProfileTransferPayloadKind.LogicalMailboxData,
                                PortableTablePayloadSchema(table.Plan.TableName, SqliteSchema.CurrentVersion,
                                    UsesTrackedSendSyntax),
                                table.Plan.MaximumPlaintextLength));
                        await ObserveCapturePayloadDeclarationsAsync(CancellationToken.None).ConfigureAwait(false);
                        if (associationLedger is { } ledger) await ledger.CreateAsync().ConfigureAwait(false);
                        Store.StartSourceSnapshotCore(CancellationToken.None, read, ConsumePageAsync, this);
                        var operation = source ?? throw SourceSnapshotHeld();
                        await operation.ProducerSettlement.ConfigureAwait(false);
                        try { result = (SourceSnapshotResult)await operation.TakeResultAsync(CancellationToken.None).ConfigureAwait(false); }
                        catch (RuleOriginalSourceSnapshotKnownException known)
                        {
                            if (!ReferenceEquals(known.Result, operation.Result)) throw SourceSnapshotHeld();
                            result = operation.Result;
                            var failure = result.FirstKnownFailure;
                            if (failure.Fault == RuleOriginalSourceSnapshotFault.PhysicalRetirement)
                                RecordRetirement(failure.Failure ?? known.InnerException ?? known);
                            else RecordBody(failure.Failure ?? known.InnerException ?? known);
                        }
                        var actual = result ?? throw SourceSnapshotHeld();
                        actual.RecordIfPresent(FirstFailure, RuleOriginalSourceSnapshotFault.Consumer);
                        var sourceKnown = actual.FirstKnownFailure;
                        if (sourceKnown.Failure is { } sourceFailure)
                        {
                            if (sourceKnown.Fault == RuleOriginalSourceSnapshotFault.PhysicalRetirement) RecordRetirement(sourceFailure);
                            else RecordBody(sourceFailure);
                        }
                        await ObserveCaptureSourceAsync(actual, CancellationToken.None).ConfigureAwait(false);
                        // This helper itself admits a real result consumer. Do not
                        // nest it beneath another retained result consumer.
                        if (actual.ProfileSql.ObservedCatalogCount is not null)
                            await ConsumeObservationsAsync(actual).ConfigureAwait(false);
                        return true;
                    }, CancellationToken.None);
                readDriverStart.TrySetResult();
                await actualReadDriver.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { currentPortableMailInvocation.Value = previous; }
                catch (Exception error) { driverFrame.RetirementFailure ??= error; RecordRetirement(error); first ??= error; }
                driverFrame.Live = false; driverFrame.Settlement.TrySetResult();
            }
            lock (gate) first ??= firstBodyFailure ?? firstRetirementFailure;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }

        private PageLoan ReservePage(SourceSnapshotOperation operation, bool sourcePhase)
        {
            var page = new PageLoan(this, sourcePhase);
            lock (gate)
            {
                if (currentPage is not null) throw SourceSnapshotHeld();
                currentPage = page; // Before parser/control/output factories.
            }
            var control = ProfileTransferQueuedProjection.ForSqlPage(RecordBody,
                error =>
                {
                    RecordRetirement(error);
                    if (sourcePhase) operation.Physical.SqlChildren.RecordRetirementFailure(error);
                }, RecordRetirement);
            page.Control = control;
            page.Resources.Retain(control);
            if (sourcePhase) operation.Physical.SqlChildren.Retain(control.CaptureTemporaryRetirement);
            return page;
        }
        private async Task RetirePageAsync(PageLoan page, SourceSnapshotOperation operation)
        {
            Exception? first = null;
            if (page.SourceProjection is { } sourceProjection)
                try { await operation.Physical.SqlChildren.RetireAsync(sourceProjection.CaptureTemporaryRetirement).ConfigureAwait(false); }
                catch (Exception error) { first = error; RecordRetirement(error); }
            if (page.Control is { } control)
                try
                {
                    page.ActualTemporaryClose ??= page.SourcePhase
                        ? operation.Physical.SqlChildren.RetireAsync(control.CaptureTemporaryRetirement)
                        : CloseResultTemporaryAsync(control);
                    await page.ActualTemporaryClose.ConfigureAwait(false);
                }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
            try
            {
                // Strongly cache the real loan before any callback/zero producer.
                // ValueTask is consumed once; no posteffect AsTask conversion.
                page.ActualOutputClose ??= ClosePageOutputsAsync(page);
                await page.ActualOutputClose.ConfigureAwait(false);
            }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            if (first is null) lock (gate) if (ReferenceEquals(currentPage, page)) currentPage = null;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private static async Task ClosePageOutputsAsync(PageLoan page) => await page.Resources.DisposeAsync().ConfigureAwait(false);
        private static async Task CloseResultTemporaryAsync(ProfileTransferQueuedProjection control) =>
            await control.CaptureTemporaryRetirement.DisposeAsync().ConfigureAwait(false);

        private async Task ConsumePageAsync(ProfileLogicalSqlTable table, ReadOnlyMemory<byte> borrowedPage)
        {
            var retained = logical ?? throw SourceSnapshotHeld();
            Store.RequireProfileLogicalSqlRead(retained);
            var operation = source ?? throw SourceSnapshotHeld();
            if (table.Classification == ProfileLogicalSqlTableClass.DerivedCountOnly) throw SourceSnapshotHeld();
            if (IsPortableRulesTable(table.Name))
            {
                CopyRulesEpisodePageBeforeOmission(retained, table, borrowedPage);
                return; // Retain only scalar source coordinates; never raw TPLP/roster authority.
            }
            var slot = tables.Single(value => value.Plan.TableName == table.Name);
            var page = ReservePage(operation, sourcePhase: true); Exception? first = null;
            try
            {
                var control = page.Control ?? throw SourceSnapshotHeld();
                EnsureTableWriter(slot, retained.ObservedCatalog ?? throw SourceSnapshotHeld());
                var observed = retained.ObservedTables.SingleOrDefault(value => ReferenceEquals(value.Table, table)) ?? throw SourceSnapshotHeld();
                var phase = ProfileLogicalSqlFault.Read;
                var projection = ProfileTransferQueuedProjection.ForSqlPage(
                    error =>
                    {
                        // This exact callback observes raw A before an internal
                        // parser/helper cached B can reach the Source result.
                        RecordBody(error);
                        retained.Record(error, IsPortableQueuedTable(table.Name) ?
                            ProfileQueuedProjectionClassify(error, phase) : ProfileSqlArchiveClassify(error, phase));
                    },
                    error =>
                    {
                        RecordRetirement(error); retained.Record(error, ProfileLogicalSqlFault.Read);
                        operation.Physical.SqlChildren.RecordRetirementFailure(error);
                    }, RecordRetirement);
                page.SourceProjection = projection;
                page.Resources.Retain(projection);
                operation.Physical.SqlChildren.Retain(projection.CaptureTemporaryRetirement);
                if (associationLedger is { } ledger)
                {
                    await ledger.CopyPageAsync(retained, observed, borrowedPage, projection).ConfigureAwait(false);
                }
                else if (IsPortableQueuedTable(table.Name))
                {
                    var entries = projection.RunCapture(() => Store.ProjectBorrowedQueuedPage(
                        retained, observed, borrowedPage, projection, assets, CancellationToken.None, usesTrackedSendSyntax: UsesTrackedSendSyntax));
                    phase = ProfileLogicalSqlFault.Consumer;
                    foreach (var entry in entries)
                        await projection.ConsumeAsync(async () =>
                        {
                            Store.RequireProfileLogicalSqlRead(retained);
                            await EnsureTableHeaderAsync(slot, control, CancellationToken.None).ConfigureAwait(false);
                            await slot.Writer!.WriteQueuedRowAsync(control, entry, slot.Producer!.WriteAsync, CancellationToken.None).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                }
                else
                {
                    var rows = projection.RunCapture(() => Store.ProjectBorrowedSqlArchivePage(
                        retained, observed, borrowedPage, projection, relations, assets, value => phase = value, CancellationToken.None));
                    phase = ProfileLogicalSqlFault.Consumer;
                    foreach (var row in rows)
                        await projection.ConsumeAsync(async () =>
                        {
                            Store.RequireProfileLogicalSqlRead(retained);
                            await EnsureTableHeaderAsync(slot, control, CancellationToken.None).ConfigureAwait(false);
                            await slot.Writer!.WriteRowAsync(control, row, slot.Producer!.WriteAsync, CancellationToken.None).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                }
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { await RetirePageAsync(page, operation).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        internal void EnsureTableWriter(TableSlot slot, int catalog) => EnsurePortableTableWriter(slot, catalog, UsesTrackedSendSyntax);
        internal Task EnsureTableHeaderAsync(TableSlot slot, ProfileTransferQueuedProjection control, CancellationToken token) =>
            EnsurePortableTableHeaderAsync(slot, control, token);

        private async Task ConsumeObservationsAsync(SourceSnapshotResult actual)
        {
            var operation = source ?? throw SourceSnapshotHeld();
            // SQL is already retired. These pure observed-data controls have
            // their own retained result/output phase, never a late SqlChildren admission.
            var page = ReservePage(operation, sourcePhase: false); Exception? first = null;
            try
            {
                await Store.ProjectObservedSqlArchiveTablesAsync(actual, page.Resources,
                    async (observed, _, token) =>
                    {
                        if (observed.SourceClassification == ProfileLogicalSqlTableClass.DerivedCountOnly || IsPortableRulesTable(observed.TableName))
                            return; // Their truthful observations stay in this exact actual result.
                        var slot = tables.Single(value => value.Plan.TableName == observed.TableName);
                        if (associationLedger is { } ledger)
                        {
                            await ledger.PrepareForReplayAsync(actual).ConfigureAwait(false);
                            EnsureTableWriter(slot, actual.ProfileSql.ObservedCatalogCount ?? throw SourceSnapshotHeld());
                            await ledger.ReplayTableAsync(slot, observed, page.Control ?? throw SourceSnapshotHeld()).ConfigureAwait(false);
                        }
                        slot.KnownObservation = observed; // Plain first-known before framing/seal/cleanup.
                        var control = page.Control ?? throw SourceSnapshotHeld();
                        EnsureTableWriter(slot, actual.ProfileSql.ObservedCatalogCount ?? throw SourceSnapshotHeld());
                        await EnsureTableHeaderAsync(slot, control, token).ConfigureAwait(false);
                        await slot.Writer!.WriteTerminalAsync(control, observed, slot.Producer!.WriteAsync, token).ConfigureAwait(false);
                        slot.KnownSeal = await slot.Producer.SealAsync(token).ConfigureAwait(false);
                    }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { await RetirePageAsync(page, operation).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }

        /// <summary>Writes one inert Rules history from this actual same-read
        /// candidate to this owner's real registry. Item metadata, relationship
        /// mappings and the returned seal remain data, never Prepared permission.</summary>
        public override Task<ProfileExportPrivateStage.StageFact> CaptureRulesArchiveAsync(string itemId,
            long maximumPlaintextLength,
            IReadOnlyDictionary<ProfileTransferRulesRelationshipKey, string>? historicalRelationships,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RequireNotCurrentPortableMailProducer(this);
            Store.RequireNotCurrentSourceSnapshotProducer(source);
            if (itemId is null || itemId.Length != 64 ||
                !itemId.All(static value => value is >= '0' and <= '9' or >= 'a' and <= 'f') ||
                maximumPlaintextLength <= 0 || maximumPlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
                throw SourceSnapshotHeld();
            var slot = new RulesArchiveSlot(itemId, maximumPlaintextLength, historicalRelationships);
            lock (gate)
            {
                if (closing || firstRetirementFailure is not null || rulesArchive is not null ||
                    !actualDriver.IsCompleted || result is null || actualRulesCandidate is null) throw SourceSnapshotHeld();
                rulesArchive = slot; // Memory-only one-shot owner before the actual retained consumer.
                try
                {
                    slot.ActualCapture = RunRetainedRulesSourceUseAsync(candidate =>
                        CaptureRulesArchiveCoreAsync(slot, candidate, token), token);
                    return slot.ActualCapture;
                }
                catch (Exception error) { RecordBody(error); throw; }
            }
        }
        private async Task<ProfileExportPrivateStage.StageFact> CaptureRulesArchiveCoreAsync(
            RulesArchiveSlot slot, RuleOriginalSourceSqlSnapshot candidate, CancellationToken token)
        {
            PageLoan? page = null; Exception? first = null;
            try
            {
                var operation = source ?? throw SourceSnapshotHeld();
                var actualResult = result ?? throw SourceSnapshotHeld();
                Store.RequirePortableMailOwner(this);
                page = ReservePage(operation, sourcePhase: false);
                slot.Page = page; // Exact writer loan is retained before parser/output factories.
                slot.Producer = registry.ReserveCaptureItem(new(slot.ItemId,
                    ProfileTransferPayloadKind.WholeOriginalHistoryArchive, 1, slot.MaximumPlaintextLength));
                // One same-result Codec receiver is held before Invoke. The
                // actual source consumer was already admitted by the existing port.
                var receiver = actualResult.Codec.PrepareRulesArchiveProjection(candidate, slot.Resolve, token);
                slot.Receiver = receiver;
                var data = receiver.Invoke();
                lock (gate) slot.KnownData = data;
                var measured = ProfileTransferRulesArchiveCodec.Measure(data, token);
                slot.MeasuredLength = measured;
                if (measured > slot.MaximumPlaintextLength) throw SourceSnapshotHeld();
                var producer = slot.Producer ?? throw SourceSnapshotHeld();
                slot.ActualCreate = producer.CreateAsync(token);
                await slot.ActualCreate.ConfigureAwait(false);
                var offered = await ProfileTransferRulesArchiveCodec.WriteStreamingAsync(page.Control ?? throw SourceSnapshotHeld(),
                    data, async (bytes, writeToken) =>
                    {
                        slot.ActualWrite = producer.WriteAsync(bytes, writeToken);
                        await slot.ActualWrite.ConfigureAwait(false);
                    }, token).ConfigureAwait(false);
                if (offered != measured) throw SourceSnapshotHeld();
                slot.ActualSeal = producer.SealAsync(token);
                var known = await slot.ActualSeal.ConfigureAwait(false);
                lock (gate) slot.KnownSeal = known; // Real seal before later failure or retirement.
                if (known.PlaintextLength != measured) throw SourceSnapshotHeld();
            }
            catch (Exception error)
            {
                first = error;
                if (error is RuleOriginalSourceSqlCodecRetirementException physical &&
                    ReferenceEquals(physical.Ownership, result?.Codec))
                    RecordRetirement(physical.InnerException ?? physical);
                else RecordBody(error);
            }
            finally
            {
                // A successful pure value stays first-known even when its
                // genuine temporary retirement B prevented a normal return.
                lock (gate) slot.KnownData ??= slot.Receiver?.ActualProduced;
                if (page is not null && source is { } operation)
                    try { await RetirePageAsync(page, operation).ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return slot.KnownSeal ?? throw SourceSnapshotHeld();
        }

        /// <summary>Borrow only the exact same-read Rules candidate under the
        /// actual retained result. It is not yet an inert portable Rules archive.</summary>
        public override Task<T> RunRetainedRulesSourceUseAsync<T>(Func<RuleOriginalSourceSqlSnapshot, Task<T>> consumer, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(consumer); token.ThrowIfCancellationRequested();
            RequireNotCurrentPortableMailProducer(this);
            Store.RequireNotCurrentSourceSnapshotProducer(source);
            var frame = new PortableMailInvocation(this, currentPortableMailInvocation.Value);
            lock (gate)
            {
                consumers.RemoveWhere(value => !value.Live && value.ActualTask is { IsCompleted: true } && value.RetirementFailure is null);
                if (closing || firstRetirementFailure is not null || !actualDriver.IsCompleted || result is null || actualRulesCandidate is null || consumers.Count >= 64)
                    throw SourceSnapshotHeld();
                consumers.Add(frame);
                try
                {
                    var task = RunRulesConsumerAsync(frame, consumer); frame.ActualTask = task;
                    frame.Start.TrySetResult(); return task;
                }
                catch (Exception error)
                {
                    RecordBody(error); frame.Start.TrySetException(error);
                    if (frame.ActualTask is null) { frame.Live = false; frame.Settlement.TrySetResult(); }
                    throw;
                }
            }
        }
        private async Task<T> RunRulesConsumerAsync<T>(PortableMailInvocation frame, Func<RuleOriginalSourceSqlSnapshot, Task<T>> consumer)
        {
            var previous = currentPortableMailInvocation.Value; Exception? first = null; T known = default!;
            try
            {
                await frame.Start.Task.ConfigureAwait(false); currentPortableMailInvocation.Value = frame;
                frame.ActualCallback = result!.RunRetainedExportUseAsync(async _ =>
                    {
                        var candidate = actualRulesCandidate ?? throw SourceSnapshotHeld();
                        known = await consumer(candidate).ConfigureAwait(false); return known;
                    }, CancellationToken.None);
                await frame.ActualCallback.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { currentPortableMailInvocation.Value = previous; }
                catch (Exception error) { frame.RetirementFailure ??= error; RecordRetirement(error); first ??= error; }
                frame.Live = false; frame.Settlement.TrySetResult();
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known;
        }

        public override ValueTask DisposeAsync()
        {
            RequireNotCurrentPortableMailProducer(this);
            Store.RequireNotCurrentSourceSnapshotProducer(source);
            foreach (var table in tables) table.ProjectedRead?.RequireNotCurrentUse();
            lock (gate)
            {
                if (close is not null) return new(close);
                var actualConsumers = consumers.ToArray();
                var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var closeStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                close = admitted.Task; closing = true;
                // A never-started reservation has no physical source/stage work.
                start.TrySetResult(false);
                try
                {
                    actualCloseProducer = CloseAsync(closeStart.Task, admitted, actualConsumers);
                    closeStart.TrySetResult();
                }
                catch (Exception error)
                {
                    RecordRetirement(error); closeStart.TrySetException(error); admitted.TrySetException(error);
                }
                return new(close);
            }
        }
        private async Task CloseAsync(Task closeStart, TaskCompletionSource completion, PortableMailInvocation[] actualConsumers)
        {
            try
            {
                await closeStart.ConfigureAwait(false);
                try { await actualDriver.ConfigureAwait(false); } catch (Exception error) { RecordBody(error); }
                await driverFrame.Settlement.Task.ConfigureAwait(false);
                if (driverFrame.RetirementFailure is { } driverB) RecordRetirement(driverB);
                foreach (var frame in actualConsumers)
                {
                    if (frame.ActualTask is { } task)
                        try { await task.ConfigureAwait(false); } catch (Exception error) { RecordBody(error); }
                    await frame.Settlement.Task.ConfigureAwait(false);
                    if (frame.RetirementFailure is { } consumerB) RecordRetirement(consumerB);
                }
                // Join the genuine target bridge after every real driver and
                // consumer/frame, before original collector/source/result data.
                // Its identity-known uncertain B deliberately stops this tail.
                await JoinRulesTargetBridgeBeforeSourceRetirementAsync().ConfigureAwait(false);
                // The source-coordinate child owns no file. Join its actual
                // callbacks and retire scalar arrays before source/result aliases.
                if (rulesCorrespondence is { } rules)
                    try { await rules.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirement(error); }
                // These are the actual Registry-issued borrowers of our sealed
                // TableSlots, not observations or late SQL source grants.
                foreach (var table in tables)
                    if (table.ProjectedRead is { } projected)
                        try { await projected.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception error) { RecordRetirement(error); }
                if (currentPage is { } page && source is { } actualSource)
                    try { await RetirePageAsync(page, actualSource).ConfigureAwait(false); } catch (Exception error) { RecordRetirement(error); }
                if (sqlAssociationRead is { } reader)
                {
                    // Its exact receiver/consumer close settles before any
                    // source row tape or Result buffer can retire.
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
                if (associationLedger is { } ledger)
                    try { await ledger.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirement(error); }
                if (source is { } operation)
                {
                    // Failed source task publication can leave the genuine
                    // memory-only operation adopted but not returned. Drive its
                    // actual registered physical owner, never infer retirement
                    // from a null Task or from the acquisition exception.
                    if (operation.Producer is null)
                        try { await operation.CompletePhysicalFromProducerAsync().ConfigureAwait(false); }
                        catch (Exception error) { RecordRetirement(error); }
                    try { await operation.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { RecordBody(error); }
                    try { await operation.JoinPhysicalRetirementAsync().ConfigureAwait(false); } catch (Exception error) { RecordRetirement(error); }
                }
                if (result is { } actualResult)
                {
                    try { await actualResult.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { RecordBody(error); }
                    try { await actualResult.JoinBufferRetirementAsync().ConfigureAwait(false); } catch (Exception error) { RecordRetirement(error); }
                }
                Exception? physical; lock (gate) physical = firstRetirementFailure;
                if (physical is not null) throw physical;
                Store.ForgetPortableMailOwner(this);
                completion.TrySetResult(); // Cached actual child retirement B-only.
            }
            catch (Exception error) { RecordRetirement(error); completion.TrySetException(firstRetirementFailure ?? error); }
        }
    }
}
