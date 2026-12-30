using System.Buffers.Binary;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed partial class ProfileExportCoordinator
{
    private sealed partial class Operation
    {
        private CaptureObservationState? observations;
        private Task? actualObservationCommand, actualObservationReader, actualObservationClose;
        private ProfileExportPrivateStage.StageFact? observationStage;
        private ProfileTransferCaptureSummary? observationSummary;
        private NotificationSoundAssets.ProfileSoundCensus? observedSoundCensus;
        private void ReserveCaptureObservations()
        {
            if (photoBudget is null) return; // Ordinary foundation is unchanged.
            var actual = registry ?? throw Held();
            // Separate retained copied control/table/document/source slots and
            // transient scalar DTOs; no source JSON, key or row alias is copied.
            actual.ReserveCopiedDocumentOwnership(262144 + 16384 + 2048, 4096 + 128 + 32);
            // One appended table record/reference slot, known-group uint/bool,
            // ushort mapping and copied async scalar overlap are preheld.
            actual.ReserveCopiedDocumentOwnership(1024, 32);
            // Two new table/source observation slots, compact known/selected
            // mappings and copied async controls, before their factories.
            actual.ReserveCopiedDocumentOwnership(4096, 128);
            if (StopRetentionAndVcardOriginFormat.IsSourceCatalog(SqliteSchema.CurrentVersion) ||
                MailSubscriptionCurrentActionsFormat.IsSourceCatalog(SqliteSchema.CurrentVersion) ||
                MailCleaningCohortStorageFormat.IsSourceCatalog(SqliteSchema.CurrentVersion))
            {
                var currentTables = StopRetentionAndVcardOriginFormat.IsSourceCatalog(SqliteSchema.CurrentVersion)
                    ? StopRetentionAndVcardOriginFormat.SelectedTableCount
                    : MailCleaningCohortStorageFormat.SelectedTableCount;
                var newTables = currentTables - MailFutureRoutingLedgerStorageFormat.SelectedTableCount;
                actual.ReserveCopiedDocumentOwnership(checked(2048L * newTables),checked(64 * newTables));
            }
            if (historicalBudget is not null)
                actual.ReserveCopiedDocumentOwnership(checked(65536L + 512L * maximumHistoricalEpisodes),
                    checked(1024 + 8 * maximumHistoricalEpisodes));
            // The extra preheld allowance covers one same-page peer witness,
            // three32-character strings, coordinator scalar and catalogue slots.
            // It is explicit payload/reference credit, not total CLR heap.
            var maximum = ProfileTransferEnvelopeLimits.MaximumPayloadBytes;
            var captureSchema = StopRetentionAndVcardOriginFormat.IsSourceCatalog(SqliteSchema.CurrentVersion)
                ? historyBudget is null?StopRetentionAndVcardOriginFormat.Capture:
                    historyBudget.BodyCoverage is null?StopRetentionAndVcardOriginFormat.CaptureMailHistory:StopRetentionAndVcardOriginFormat.CaptureMailBodyHistory
                : MailSubscriptionCurrentActionsFormat.IsSourceCatalog(SqliteSchema.CurrentVersion)
                ? historyBudget is null?MailSubscriptionCurrentActionsFormat.Capture:
                    historyBudget.BodyCoverage is null?MailSubscriptionCurrentActionsFormat.CaptureMailHistory:MailSubscriptionCurrentActionsFormat.CaptureMailBodyHistory
                : MailCleaningCohortStorageFormat.IsSourceCatalog(SqliteSchema.CurrentVersion)
                ? historyBudget is null?MailCleaningCohortStorageFormat.Capture:
                    historyBudget.BodyCoverage is null?MailCleaningCohortStorageFormat.CaptureMailHistory:MailCleaningCohortStorageFormat.CaptureMailBodyHistory
                : MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(SqliteSchema.CurrentVersion)
                ? historyBudget is null?MimeCleaningProtectionEvidenceFormat.Capture:
                    historyBudget.BodyCoverage is null?MimeCleaningProtectionEvidenceFormat.CaptureMailHistory:MimeCleaningProtectionEvidenceFormat.CaptureMailBodyHistory
                : SqliteSchema.CurrentVersion==119
                ? historyBudget is null?101:historyBudget.BodyCoverage is null?102:103
                : historyBudget is null ? 98 : historyBudget.BodyCoverage is null ? 99 : 100;
            //149-byte fixed private source slots are a genuine private-file capacity,
            // not a completeness theorem or a new source scalar length limit.
            var records = (maximum - ProfileTransferCaptureArchiveCodec.HeaderBytes -
                ProfileTransferCaptureArchiveCodec.MeasureTerminal(captureSchema)) / ProfileTransferCaptureArchiveCodec.MaximumControlBytes;
            var receiver = actual.ReserveCaptureObservations(this, new(ProfileExportAssetUnion.NewItemId(),
                ProfileTransferPayloadKind.SourceSnapshotObservations, captureSchema, maximum),
                new ProfileTransferCaptureHeader(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), historicalBudget is not null ? checked(8 + maximumHistoricalEpisodes) : historyBudget is null ? 8 : 9) { SchemaVersion = captureSchema },
                new(records, Math.Min(records, checked(mailboxBudget.MaximumEntries + photoBudget.MaximumEntries + 8 + RuleOriginalExecutionCodec.MaximumSourceSqlRows + (historicalBudget?.MaximumFiles ?? 0) + (historyBudget?.MaximumAttempts ?? 0)+(historyBudget?.BodyCoverage is null ? 0 : 1))),
                    50_000_000L, maximumCaptureItems), bindActualHistoricalRoster: historicalBudget is not null);
            // Exact Operation is already retained by the Coordinator. Receiver
            // and its true close remain owned before any pause/source factory.
            observations = new(this, receiver, captureSchema);
        }
        private async Task ObserveDeclaredSourcesAsync(CancellationToken token)
        {
            if (observations is null) return;
            await observations.DeclareSourcesAsync(token).ConfigureAwait(false);
        }
        private async Task FinishCaptureObservationsAsync(CancellationToken token)
        {
            if (observations is null) return;
            // All true source and read retirements have already settled. These
            // counts are the original bounded retained diagnostic histories.
            await observations.AppendRootsAndOutcomesAsync(token).ConfigureAwait(false);
            actualObservationCommand = observations.Receiver.FinishAsync(this, token);
            observationStage = await ((Task<ProfileExportPrivateStage.StageFact>)actualObservationCommand).ConfigureAwait(false);
            observationSummary = observations.Receiver.KnownSummary ?? throw Held();
            actualObservationClose = observations.Receiver.DisposeAsync().AsTask();
            await actualObservationClose.ConfigureAwait(false);
        }
        private static int CurrentCaptureSelectedTableCount =>
            StopRetentionAndVcardOriginFormat.IsSourceCatalog(SqliteSchema.CurrentVersion)
                ? StopRetentionAndVcardOriginFormat.SelectedTableCount :
            MailSubscriptionCurrentActionsFormat.IsSourceCatalog(SqliteSchema.CurrentVersion) ||
            MailCleaningCohortStorageFormat.IsSourceCatalog(SqliteSchema.CurrentVersion)
                ? MailCleaningCohortStorageFormat.SelectedTableCount : MailFutureRoutingLedgerStorageFormat.SelectedTableCount;
        private sealed class CaptureObservationState
        {
            private readonly Operation actual;
            private readonly int captureSchema;
            internal readonly ProfileExportOutputRegistry.CaptureObservations Receiver;
            private readonly uint[] groups = new uint[ProfileTransferSqlCarrierPolicy.CaptureKnownTableCount];
            private readonly ProfileTransferCaptureTableObservation?[] tables = new ProfileTransferCaptureTableObservation?[CurrentCaptureSelectedTableCount];
            private readonly ushort[] tableKnown = new ushort[CurrentCaptureSelectedTableCount];
            private readonly bool[] rulesTables = new bool[ProfileTransferSqlCarrierPolicy.CaptureKnownTableCount];
            private readonly ProfileDocumentTransferProjection.CaptureSourceFact?[] documents = new ProfileDocumentTransferProjection.CaptureSourceFact?[128];
            private readonly uint[] documentGroups = new uint[128];
            private readonly ProfileExportPrivateStage.StageFact?[] documentStages = new ProfileExportPrivateStage.StageFact?[128];
            private int tableCount, documentCount;
            private long peerWitnessCount;
            private long occurrenceCount, managedUnreferenced, managedCurrent, photoUnreferenced, photoCurrent;
            private readonly long[] soundMatches = new long[8];
            private ProfileTransferCaptureSourceOutcome? mailOutcome, rulesOutcome, taskOutcome;
            private readonly string?[] historicalEpisodes;
            private readonly ProfileTransferCaptureSourceOutcome?[] historicalOutcomes;
            private readonly ProfileExportAssetLedger.CapturedSqlNamespace?[] historicalNamespaces;
            private readonly uint[] historicalGroups;
            private int historicalCount = -1, activeHistoricalEpisode = -1, historicalTableOrdinal;
            private ProfileLogicalSqlTextEncoding historicalEncoding;
            private int historicalCatalog;
            private long historicalRecords;
            private uint taskGroup, taskMetadataGroup, rulesGroup;
            private ProfileExportOutputRegistry.StageProducer? rulesStage;
            internal uint ActualRulesGroup => rulesGroup != 0 ? rulesGroup : throw Held();
            private bool rawDocumentsObserved, finalized, soundNamespaceObserved;
            private ProfileExportAssetLedger.CapturedDocumentSoundNamespace? actualDocumentSoundNamespace;
            internal CaptureObservationState(Operation actual, ProfileExportOutputRegistry.CaptureObservations receiver,int captureSchema)
            {
                this.actual = actual; Receiver = receiver; this.captureSchema = captureSchema;
                historicalEpisodes = actual.historicalBudget is null ? Array.Empty<string?>() : new string?[actual.maximumHistoricalEpisodes];
                historicalOutcomes = actual.historicalBudget is null ? Array.Empty<ProfileTransferCaptureSourceOutcome?>() : new ProfileTransferCaptureSourceOutcome?[actual.maximumHistoricalEpisodes];
                historicalNamespaces = actual.historicalBudget is null ? Array.Empty<ProfileExportAssetLedger.CapturedSqlNamespace?>() : new ProfileExportAssetLedger.CapturedSqlNamespace?[actual.maximumHistoricalEpisodes];
                historicalGroups = actual.historicalBudget is null ? Array.Empty<uint>() : new uint[ProfileTransferSqlCarrierPolicy.CaptureKnownTableCount];
            }
            private async Task AppendAsync(ProfileTransferCaptureRecord record, CancellationToken token)
            {
                if (finalized) throw Held();
                actual.actualObservationCommand = Receiver.AppendCapturedRecordAsync(actual, record, token);
                await actual.actualObservationCommand.ConfigureAwait(false);
            }
            internal async Task DeclareSourcesAsync(CancellationToken token)
            {
                // Required configured coverage slots. Recovery has no genuine
                // reader yet; unconfigured Sound is not observed physical absence.
                for (ushort id = 0; id < 8; id++)
                {
                    var capability = id == 6 && actual.historicalBudget is null ? ProfileTransferCaptureCapability.Unqualified :
                        id == 7 && actual.sources.Sound is null ? ProfileTransferCaptureCapability.Unsupported :
                        ProfileTransferCaptureCapability.Supported;
                    var policy = id == 6 && actual.historicalBudget is null ? ProfileTransferCapturePolicy.PresenceOnly : ProfileTransferCapturePolicy.InertPayload;
                    await AppendAsync(new ProfileTransferCaptureSourceDeclaration(id,
                        (ProfileTransferCaptureSourceFamily)(id + 1), id, capability,
                        ProfileTransferCaptureStorage.Unobserved, policy), token).ConfigureAwait(false);
                }
                if(actual.historyBudget is not null)await AppendAsync(new ProfileTransferCaptureSourceDeclaration(8,ProfileTransferCaptureSourceFamily.MailOutcomeHistory,8,
                    ProfileTransferCaptureCapability.Supported,ProfileTransferCaptureStorage.Unobserved,ProfileTransferCapturePolicy.InertPayload),token).ConfigureAwait(false);
            }
            internal async Task ObserveHistoricalRosterAsync(int count, CancellationToken token)
            {
                if (actual.historicalRoot is null || historicalCount != -1 || count < 0 || count > historicalEpisodes.Length)
                    throw Held();
                actual.actualObservationCommand = Receiver.BindActualHistoricalRosterAsync(actual, count, token);
                await actual.actualObservationCommand.ConfigureAwait(false); historicalCount = count;
            }
            internal async Task DeclareHistoricalEpisodeAsync(int ordinal, string name, CancellationToken token)
            {
                if (ordinal < 0 || ordinal >= historicalCount || historicalEpisodes[ordinal] is not null ||
                    ordinal > 0 && historicalEpisodes[ordinal - 1] is null) throw Held();
                for (var prior = 0; prior < ordinal; prior++)
                    if (string.Equals(historicalEpisodes[prior], name, StringComparison.Ordinal)) throw Held();
                await AppendAsync(new ProfileTransferCaptureSourceDeclaration(checked((ushort)(8 + ordinal)),
                    ProfileTransferCaptureSourceFamily.MailSql, checked((ushort)(8 + ordinal)),
                    ProfileTransferCaptureCapability.Supported, ProfileTransferCaptureStorage.Present,
                    ProfileTransferCapturePolicy.InertPayload), token).ConfigureAwait(false);
                historicalEpisodes[ordinal] = name;
            }
            private int HistoricalEpisode(string name)
            {
                for (var i = 0; i < historicalCount; i++)
                    if (string.Equals(historicalEpisodes[i], name, StringComparison.Ordinal)) return i;
                throw Held();
            }
            internal Task StartHistoricalEpisodeAsync(string name, int catalog, ProfileLogicalSqlTextEncoding encoding, CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); var ordinal = HistoricalEpisode(name);
                if (ordinal != activeHistoricalEpisode + 1 || ordinal > 0 && historicalOutcomes[ordinal - 1] is null ||
                    !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog)) throw Held();
                activeHistoricalEpisode = ordinal; historicalTableOrdinal = 0;
                historicalCatalog = catalog; historicalEncoding = encoding; Array.Clear(historicalGroups);
                return Task.CompletedTask;
            }
            private void RequireHistoricalEpisode(string name)
            { if (HistoricalEpisode(name) != activeHistoricalEpisode || historicalOutcomes[activeHistoricalEpisode] is not null) throw Held(); }
            internal async Task ObserveHistoricalPayloadAsync(string name, ushort known,
                ProfileExportOutputRegistry.StageProducer item, CancellationToken token)
            {
                RequireHistoricalEpisode(name);
                if (known >= historicalGroups.Length || historicalGroups[known] != 0) throw Held();
                historicalGroups[known] = await Receiver.DeclareActualPayloadAsync(actual, item,
                    checked((ushort)(8 + activeHistoricalEpisode)), ProfileTransferCaptureGroupKind.LogicalPayload,
                    ProfileTransferCaptureSelector.WholeItem, 0, 1, ProfileTransferDocumentRole.Historical, token).ConfigureAwait(false);
            }
            internal async Task ObserveHistoricalTableAsync(string name, ProfileLogicalSqlTableObservation source, ushort known,
                bool rulesTable, ProfileExportOutputRegistry.StageProducer? item, CancellationToken token)
            {
                RequireHistoricalEpisode(name); var table = source.Table;
                if (table.Ordinal != historicalTableOrdinal || historicalTableOrdinal >= ProfileLogicalSqlLimits.MaximumTablesForCatalog(historicalCatalog) || known >= historicalGroups.Length ||
                    item is not null && historicalGroups[known] == 0 || item is null && source.DeliveredRowCount != 0) throw Held();
                ProfileTransferSqlCarrierPolicy.RequireShape(table, historicalCatalog);
                await AppendAsync(new ProfileTransferCaptureTableObservation(checked((ushort)(8 + activeHistoricalEpisode)),
                    checked((ushort)table.Ordinal), known, table.Classification, table.HasSourceRowId, historicalEncoding,
                    table.SchemaSha256, source.ObservedRowCount, source.ObservedRawBytes, source.DeliveredRowCount,
                    source.DeliveredPageCount, source.DeliveredEncodedBytes, source.DirectBlobCarrierCount,
                    source.SerializedOrInlineCarrierCount, source.DeliveredPageSequenceSha256, historicalGroups[known]), token).ConfigureAwait(false);
                historicalTableOrdinal++;
            }
            internal Task ObserveHistoricalSourceAsync(string name, ProfileLogicalSqlSection source, CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); RequireHistoricalEpisode(name);
                if (source.ReadState != ProfileLogicalSqlReadState.Complete || source.Fault is not null ||
                    source.ObservedCatalogCount != historicalCatalog || source.ObservedTextEncoding != historicalEncoding ||
                    historicalTableOrdinal != source.Tables.Count) throw Held();
                historicalOutcomes[activeHistoricalEpisode] = new(checked((ushort)(8 + activeHistoricalEpisode)),
                    ProfileTransferCaptureStateFamily.LogicalSql, (byte)source.ReadState, null,
                    ProfileTransferCaptureCommit.OriginalCommitKnown, ProfileTransferDocumentExcludedPresence.Absent, 0,
                    source.ObservedCatalogCount, null, source.ObservedJournalHeadRevision, source.ObservedTextEncoding,
                    source.ObservedSchemaSha256, 0);
                return Task.CompletedTask;
            }
            internal Task ObserveHistoricalRelationAsync(string name, SqliteLocalMailStore.ProfileCaptureSqlRelationObservation value,
                CancellationToken token)
            {
                RequireHistoricalEpisode(name);
                return ObserveSqlRelationCoreAsync(value, token, checked((ushort)(8 + activeHistoricalEpisode)),
                    ProfileTransferDocumentRole.Historical, activeHistoricalEpisode, checked((ushort)(3 + activeHistoricalEpisode)));
            }
            internal async Task ObserveHistoricalPackAsync(ProfileExportOutputRegistry.AssetPackProducer pack, CancellationToken token)
            {
                if (actual.historicalRoot is null) throw Held();
                await Receiver.DeclareActualPackPayloadAsync(actual, pack, 6, 0, 1, token, ProfileTransferDocumentRole.Historical).ConfigureAwait(false);
            }
            internal async Task ObserveHistoricalRecordAsync(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer record, CancellationToken token)
            {
                var summary = record.RequireClosedSummary(actual.registry!);
                if (record.Reference.Root != ProfileTransferAssetRootKind.HistoricalRecovery ||
                    record.Reference.RecordOrdinal != historicalRecords) throw Held();
                await Receiver.AppendActualClosedPackTargetAsync(actual, record, token).ConfigureAwait(false);
                historicalRecords = checked(historicalRecords + 1);
            }
            internal async Task ObserveClosedHistoryAsync(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer record,CancellationToken token)
            {
                var summary=record.RequireClosedSummary(actual.registry!);
                if(actual.history is null||summary.Header.ReferenceDisposition!=ProfileTransferAssetReferenceDisposition.Historical)throw Held();
                if(actual.historyBudget?.BodyCoverage is not null)
                {
                    if(summary.Header.Type is not (ProfileTransferAssetType.MailOutcomeHistory or ProfileTransferAssetType.MailOutcomeBodyCoverage)||
                        summary.Header.PortableContentSchemaVersion!=(summary.Header.Type==ProfileTransferAssetType.MailOutcomeHistory?1:2))throw Held();
                    await Receiver.AppendActualClosedPackTargetAsync(actual,record,actual.history.ActualHistoryTargetRetention,token).ConfigureAwait(false);
                }
                else
                {
                    if(summary.Header.Type!=ProfileTransferAssetType.MailOutcomeHistory)throw Held();
                    await Receiver.AppendActualClosedPackTargetAsync(actual,record,token).ConfigureAwait(false);
                }
            }
            internal async Task ObserveSqlPayloadAsync(ushort known, ProfileExportOutputRegistry.StageProducer item, CancellationToken token)
            {
                if (known >= groups.Length || groups[known] != 0) throw Held();
                groups[known] = await Receiver.DeclareActualPayloadAsync(actual, item, 0,
                    ProfileTransferCaptureGroupKind.LogicalPayload, ProfileTransferCaptureSelector.WholeItem,
                    0, 1, ProfileTransferDocumentRole.Current, token).ConfigureAwait(false);
            }
            internal Task ObserveSqlSourceAsync(SqliteLocalMailStore.ProfileCaptureSqlSourceObservation source, CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); if (mailOutcome is not null) throw Held();
                var section = source.Section;
                mailOutcome = new(0, ProfileTransferCaptureStateFamily.LogicalSql, (byte)section.ReadState,
                    section.Fault is { } fault ? (byte)fault : null,
                    source.OriginalCommitKnown ? ProfileTransferCaptureCommit.OriginalCommitKnown : ProfileTransferCaptureCommit.Unobserved,
                    source.FirstFailurePresence, source.RetirementFailureCount, section.ObservedCatalogCount, null,
                    section.ObservedJournalHeadRevision, section.ObservedTextEncoding, section.ObservedSchemaSha256, 0);
                rulesOutcome = new(2, ProfileTransferCaptureStateFamily.RulesSql, (byte)source.RulesState,
                    source.RulesFault is { } rulesFault ? (byte)rulesFault : null,
                    source.OriginalCommitKnown ? ProfileTransferCaptureCommit.OriginalCommitKnown : ProfileTransferCaptureCommit.Unobserved,
                    source.FirstFailurePresence, source.RetirementFailureCount, source.RulesFormat, null,
                    source.RulesJournalHead, null, source.RulesCatalogSha256, 0);
                return Task.CompletedTask;
            }
            internal Task ObserveSqlTableAsync(ProfileLogicalSqlTableObservation source, ushort known, bool actualRulesTable,
                ProfileExportOutputRegistry.StageProducer? actualItem, CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); var table = source.Table;
                if (table.Ordinal != tableCount || tableCount >= tables.Length || known >= groups.Length || mailOutcome is null ||
                    mailOutcome.ObservedTextEncoding is not { } encoding) throw Held();
                if (actualItem is not null && groups[known] == 0) throw Held();
                rulesTables[known] = actualRulesTable;
                tableKnown[tableCount] = known;
                tables[tableCount++] = new(0, checked((ushort)table.Ordinal), known, table.Classification,
                    table.HasSourceRowId, encoding, table.SchemaSha256, source.ObservedRowCount, source.ObservedRawBytes,
                    source.DeliveredRowCount, source.DeliveredPageCount, source.DeliveredEncodedBytes,
                    source.DirectBlobCarrierCount, source.SerializedOrInlineCarrierCount, source.DeliveredPageSequenceSha256,
                    groups[known]);
                return Task.CompletedTask;
            }
            private uint SqlGroup(ushort known)
            {
                if (known >= groups.Length) throw Held();
                return groups[known] != 0 ? groups[known] : rulesTables[known] && rulesGroup != 0 ? rulesGroup : throw Held();
            }
            private uint CapturedSqlGroup(ushort known, ushort source)
            {
                if (source == 0) return SqlGroup(known);
                if (source != 8 + activeHistoricalEpisode || known >= historicalGroups.Length || historicalGroups[known] == 0) throw Held();
                return historicalGroups[known];
            }
            private ProfileTransferCaptureLocator SqlLocator(SqliteLocalMailStore.ProfileCaptureSqlRelationObservation value,
                bool parent = false, ushort source = 0, ProfileTransferDocumentRole role = ProfileTransferDocumentRole.Current,
                int occurrence = 0) => new(source, ProfileTransferCaptureCarrier.Sql,
                    CapturedSqlGroup(parent ? value.ParentKnownTableId : value.KnownTableId, source),
                    parent ? value.ParentRowOrdinal : value.RowOrdinal,
                    parent ? value.ParentFieldOrdinal : value.FieldOrdinal, parent ? 0 : value.ElementOrdinal,
                    role, occurrence);
            internal Task ObserveSqlRelationAsync(SqliteLocalMailStore.ProfileCaptureSqlRelationObservation value,
                CancellationToken token) => ObserveSqlRelationCoreAsync(value, token);
            private async Task ObserveSqlRelationCoreAsync(SqliteLocalMailStore.ProfileCaptureSqlRelationObservation value,
                CancellationToken token, ushort source = 0, ProfileTransferDocumentRole role = ProfileTransferDocumentRole.Current,
                int occurrence = 0, ushort namespaceOrdinal = 1)
            {
                if (value.Kind == SqliteLocalMailStore.ProfileCaptureSqlRelationKind.PeerMembership)
                {
                    var peer = value.PeerMembership ?? throw Held();
                    await AppendAsync(new ProfileTransferCapturePeerMembershipWitness(source,
                        CapturedSqlGroup(value.KnownTableId, source), checked((ushort)value.TableOrdinal), value.KnownTableId,
                        peer.PageOrdinal, value.RowOrdinal, peer.SourceRowId, peer.Kind, peerWitnessCount,
                        peer.OriginalId, peer.Incarnation, peer.ParentId, peer.Removed, peer.SourceCatalog), token).ConfigureAwait(false);
                    peerWitnessCount = checked(peerWitnessCount + 1); return;
                }
                var locator = SqlLocator(value, source: source, role: role, occurrence: occurrence);
                switch (value.Kind)
                {
                    case SqliteLocalMailStore.ProfileCaptureSqlRelationKind.Asset:
                        // This is the actual source observation at alias copy.
                        // A later alias target comes only from true settled receipts.
                        await AppendAsync(new ProfileTransferCaptureAssetOccurrence(occurrenceCount++, locator,
                            value.Presence, value.Encoding,
                            value.Presence == ProfileTransferCaptureAssetPresence.Value ? ProfileTransferCaptureAliasSpace.SqlAsset : ProfileTransferCaptureAliasSpace.None,
                            0, value.Presence == ProfileTransferCaptureAssetPresence.Value ? namespaceOrdinal : (ushort)0,
                            value.PositiveAlias, value.Presence == ProfileTransferCaptureAssetPresence.Value ?
                                ProfileTransferCaptureResolution.Unresolved : ProfileTransferCaptureResolution.NoValue), token).ConfigureAwait(false); break;
                    case SqliteLocalMailStore.ProfileCaptureSqlRelationKind.Historical:
                        await AppendAsync(new ProfileTransferCaptureHistoricalOccurrence(locator,
                            ProfileTransferCaptureAliasSpace.SqlHistory, value.OriginalRelationKind, value.PositiveAlias,
                            ProfileTransferCaptureJoin.Unqualified), token).ConfigureAwait(false); break;
                    case SqliteLocalMailStore.ProfileCaptureSqlRelationKind.DocumentHistorical:
                    {
                        var kind = (ProfileTransferDocumentRelationKind)value.OriginalRelationKind;
                        if (value.SourceCatalog is not { } sourceCatalog || value.RowActionFormat is not { } rowActionFormat ||
                            value.KnownTableId != ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(MailCleaningCohortStorageFormat.BatchesTable) ||
                            !ProfileTransferCaptureArchiveCodec.IsFrozenCleaningSqlHistoricalLocation(captureSchema,locator,kind,
                                sourceCatalog:sourceCatalog,rowActionFormat:rowActionFormat) ||
                            !ProfileTransferCaptureArchiveCodec.IsFrozenCleaningSqlHistoricalPath(value.FieldOrdinal,value.ElementOrdinal,kind,value.NestedJsonPath,
                                sourceCatalog:sourceCatalog,rowActionFormat:rowActionFormat))
                            throw Held();
                        await AppendAsync(new ProfileTransferCaptureHistoricalOccurrence(locator,
                            ProfileTransferCaptureAliasSpace.DocumentHistory,value.OriginalRelationKind,value.PositiveAlias,
                            ProfileTransferCaptureJoin.Unqualified),token).ConfigureAwait(false); break;
                    }
                    case SqliteLocalMailStore.ProfileCaptureSqlRelationKind.Parent:
                        await AppendAsync(new ProfileTransferCaptureParentObservation(value.ParentFamily, locator,
                            value.LengthPresence, value.ObservedLength, value.HashPresence, value.ObservedHash,
                            value.StateFamily, value.OriginalState), token).ConfigureAwait(false); break;
                    case SqliteLocalMailStore.ProfileCaptureSqlRelationKind.Edge:
                        await AppendAsync(new ProfileTransferCaptureParentEdge(value.ParentFamily, locator,
                            SqlLocator(value, true, source, role, occurrence), ProfileTransferCaptureJoin.Resolved), token).ConfigureAwait(false); break;
                    case SqliteLocalMailStore.ProfileCaptureSqlRelationKind.Projection:
                        await AppendAsync(new ProfileTransferCaptureProjectionObservation(source, locator,
                            value.Disposition, value.OriginalPresence), token).ConfigureAwait(false); break;
                    default: throw Held();
                }
            }
            internal async Task ObserveRulesAsync(ProfileExportOutputRegistry.StageProducer item,
                ProfileTransferRulesArchiveData source, CancellationToken token)
            {
                if (rulesGroup != 0 || rulesOutcome is null) throw Held();
                rulesGroup = await Receiver.DeclareActualPayloadAsync(actual, item, 2,
                    ProfileTransferCaptureGroupKind.RulesHistory, ProfileTransferCaptureSelector.WholeItem,
                    0, 1, ProfileTransferDocumentRole.Current, token).ConfigureAwait(false);
                rulesStage = item; // Same registered producer, never a DTO issuer.
                // Its real source-owned target bridge follows this declaration.
                // Complete history/omitted source identity remains held.
            }
            internal Task ObserveRulesCorrespondenceSummaryAsync(ProfileExportOutputRegistry.StageProducer item,
                SqliteLocalMailStore.ProfileRulesEpisodeCorrespondenceSummary summary, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(item, rulesStage) || rulesGroup == 0 || summary.CapturedEpisodes < 0 ||
                    summary.MatchedEpisodes < 0 || summary.MatchedEpisodes > summary.CapturedEpisodes) throw Held();
                // Diagnostic data cannot issue targets or complete journal/source
                // authority. The genuine bridge and persisted targets do that join.
                return Task.CompletedTask;
            }
            internal async Task ObserveRulesCoordinateAsync(SqliteLocalMailStore.ProfileRulesEpisodeCoordinate value,
                CancellationToken token)
            {
                if (value.SourceTableOrdinal < 0 || value.SourceTableOrdinal >= tableCount ||
                    tables[value.SourceTableOrdinal] is not { } table || table.KnownTableId != value.KnownTableId ||
                    !rulesTables[value.KnownTableId] || rulesGroup == 0 || actual.sql is null) throw Held();
                var target = await actual.sources.Mail.ReadProfileRulesEpisodeTargetOrdinalAsync(actual.sql,
                    value.EpisodeOrdinal, checked((byte)value.RosterFormat), token).ConfigureAwait(false);
                await AppendAsync(new ProfileTransferCaptureRulesEpisodeCorrespondence(0, rulesGroup,
                    value.SourceTableOrdinal, value.KnownTableId, value.KeyFieldOrdinal, value.PageOrdinal, value.RowOrdinal,
                    value.SourceRowId, value.EpisodeOrdinal, target, checked((byte)value.RosterFormat),
                    ProfileTransferDocumentRole.Current, 0, ProfileTransferCaptureJoin.Unqualified), token).ConfigureAwait(false);
            }
            internal Task ObserveRawDocumentsAsync(ProfileDocumentSnapshot snapshot, CancellationToken token)
            {
                if (rawDocumentsObserved) throw Held(); rawDocumentsObserved = true;
                long names = 0;
                foreach (var fact in snapshot.Documents) names = checked(names + 2L * fact.RelativeName.Length);
                // Genuine names are retained internally for exact composer role
                // mapping only; they never appear in TPCA or become source grants.
                actual.registry!.ReserveCopiedDocumentOwnership(names + 65536, 2048);
                return ProfileDocumentTransferProjection.ObserveCapturedSourceFactsAsync(snapshot, (value, ct) =>
                {
                    if (value.Ordinal != documentCount || documentCount >= documents.Length) throw Held();
                    documents[documentCount++] = value; return Task.CompletedTask;
                }, token);
            }
            private int DocumentIndex(ProfileTransferDocumentSourceSlot slot)
            {
                var found = -1;
                for (var i = 0; i < documentCount; i++) if (documents[i]!.Slot == slot)
                { if (found >= 0) throw Held(); found = i; }
                return found >= 0 ? found : throw Held();
            }
            internal async Task ObserveCopiedDocumentAsync(ProfileTransferDocumentArchiveEntry? document,
                ProfileTransferQueuedArchiveEntry? composer, ProfileExportOutputRegistry.StageProducer item,
                ProfileExportPrivateStage.StageFact seal, CancellationToken token)
            {
                int index;
                if (document is not null) index = DocumentIndex(document.SourceSlot);
                else if (composer is { Carrier: ProfileTransferQueuedCarrier.ComposerRecovery })
                {
                    index = -1;
                    for (var i = 0; i < documentCount; i++) if (documents[i]!.ActualSourceName == composer.SourceName &&
                        ComposerRole(documents[i]!.Slot.Role) == composer.SourceRole)
                    { if (index >= 0) throw Held(); index = i; }
                    if (index < 0) throw Held();
                }
                else throw Held();
                var source = documents[index]!;
                if (documentStages[index] is not null || source.Presence == ProfileTransferDocumentPresence.Present &&
                    document is { Presence: ProfileTransferDocumentPresence.Absent }) throw Held();
                // Absent/grant-only archive representations still exist as
                // separate payloads, but do not claim raw content was observed.
                if (source.Presence == ProfileTransferDocumentPresence.Present && source.Slot.DefinitionOrdinal != 16)
                {
                    documentGroups[index] = await Receiver.DeclareActualPayloadAsync(actual, item, 3,
                        ProfileTransferCaptureGroupKind.DocumentPayload, ProfileTransferCaptureSelector.WholeItem,
                        0, 1, source.Slot.Role, token).ConfigureAwait(false);
                    documentStages[index] = seal;
                }
                if (document is not null)
                {
                    var field = 0;
                    async Task Visit(ProfileTransferDocumentValue node)
                    {
                        var ordinal = field++;
                        if (node.Kind == ProfileTransferDocumentValueKind.Excluded)
                            await AppendAsync(new ProfileTransferCaptureProjectionObservation(3,
                                new(3, ProfileTransferCaptureCarrier.Document,
                                    documentGroups[index],
                                    source.Ordinal, ordinal, 0, source.Slot.Role, source.Slot.SourceOccurrence),
                                node.Text is "SourceRepairStoragePath" ? ProfileTransferCaptureDisposition.PrivatePathOmitted :
                                    ProfileTransferCaptureDisposition.AuthorityOmitted, node.ExcludedPresence), token).ConfigureAwait(false);
                        foreach (var child in node.Items) await Visit(child).ConfigureAwait(false);
                        foreach (var pair in node.Fields) await Visit(pair.Value).ConfigureAwait(false);
                    }
                    // AuthorizationOnly payload is already expressly recorded
                    // by the raw fact; it cannot create a borrowed content locator.
                    if (documentGroups[index] != 0) await Visit(document.Content).ConfigureAwait(false);
                }
            }
            private static string ComposerRole(ProfileTransferDocumentRole role) => role switch
            {
                ProfileTransferDocumentRole.Current => "Current", ProfileTransferDocumentRole.LegacyBackup => "LegacyBackup",
                ProfileTransferDocumentRole.PreparedTemporary => "PreparedTemporary", ProfileTransferDocumentRole.ResetHeld => "ResetHeld",
                ProfileTransferDocumentRole.ResetNew => "ResetNew", ProfileTransferDocumentRole.ResetJournal => "ResetJournal", _ => throw Held()
            };
            internal async Task DeclareTaskAsync(CancellationToken token)
            {
                taskGroup = await Receiver.DeclareActualPayloadAsync(actual, actual.taskStage!, 1,
                    ProfileTransferCaptureGroupKind.TaskContainer, ProfileTransferCaptureSelector.Rows,
                    0, actual.actualTaskRowCount, ProfileTransferDocumentRole.Current, token).ConfigureAwait(false);
            }
            internal Task ObserveTaskMetadataAsync(ProfileTransferTaskSqlMetadata metadata, CancellationToken token)
            {
                token.ThrowIfCancellationRequested(); if (taskOutcome is not null) throw Held();
                taskOutcome = new(1, ProfileTransferCaptureStateFamily.LogicalSql, metadata.ReadState, metadata.Fault,
                    metadata.SourceReadCommitWasActuallyKnown ? ProfileTransferCaptureCommit.OriginalCommitKnown : ProfileTransferCaptureCommit.Unobserved,
                    metadata.SourceFirstFailurePresence, metadata.SourceRetirementFailureCount, null, metadata.UserVersion, null,
                    metadata.TextEncoding is { } encoding ? (ProfileLogicalSqlTextEncoding)encoding : null, null, 0);
                return Task.CompletedTask;
            }
            internal async Task ObserveTaskCreationAsync(SqliteLocalTaskStore.CapturedTaskCreationCoordinate actualCoordinate,
                CancellationToken token)
            {
                if (taskGroup == 0 || taskMetadataGroup == 0 || taskOutcome is null) throw Held();
                // Coordinates came from the genuine TaskSqlRead receiver after
                // exact page/projection retirement. This names an observed
                // current-row creation relation, not a complete episode journal.
                var locator = new ProfileTransferCaptureLocator(1, ProfileTransferCaptureCarrier.Task, taskGroup,
                    actualCoordinate.SourceRowOrdinal, actualCoordinate.FieldOrdinal, 0, ProfileTransferDocumentRole.Current, 0);
                await AppendAsync(new ProfileTransferCaptureHistoricalOccurrence(locator,
                    ProfileTransferCaptureAliasSpace.DocumentHistory, (byte)ProfileTransferDocumentRelationKind.TaskCreationEpisode,
                    actualCoordinate.CanonicalPositiveOrdinal, ProfileTransferCaptureJoin.Unqualified), token).ConfigureAwait(false);
            }
            internal async Task DeclareLateTaskMetadataAsync(CancellationToken token)
            {
                if (taskOutcome is null || taskMetadataGroup != 0) throw Held();
                taskMetadataGroup = await Receiver.DeclareActualPayloadAsync(actual, actual.taskStage!, 1,
                    ProfileTransferCaptureGroupKind.TaskContainer, ProfileTransferCaptureSelector.LateTaskMetadata,
                    0, 1, ProfileTransferDocumentRole.Current, token).ConfigureAwait(false);
            }
            internal async Task ObserveClosedManagedAsync(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer record,
                CancellationToken token)
            {
                var summary = record.RequireClosedSummary(actual.registry!);
                if (summary.Header.ReferenceDisposition == ProfileTransferAssetReferenceDisposition.Unreferenced) managedUnreferenced++;
                else if (summary.Header.ReferenceDisposition == ProfileTransferAssetReferenceDisposition.Current) managedCurrent++;
                if(actual.historyBudget?.BodyCoverage is not null)
                    await Receiver.AppendActualClosedPackTargetAsync(actual,record,(actual.managed??throw Held()).ActualBodyTargetRetention??throw Held(),token).ConfigureAwait(false);
                else
                    await Receiver.AppendActualClosedPackTargetAsync(actual, record, token).ConfigureAwait(false);
            }
            internal async Task ObserveClosedPhotoAsync(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer record,
                CancellationToken token)
            {
                var summary = record.RequireClosedSummary(actual.registry!);
                if (summary.Header.ReferenceDisposition == ProfileTransferAssetReferenceDisposition.Unreferenced) photoUnreferenced++;
                else if (summary.Header.ReferenceDisposition == ProfileTransferAssetReferenceDisposition.Current) photoCurrent++;
                await Receiver.AppendActualClosedPackTargetAsync(actual, record, token).ConfigureAwait(false);
            }
            internal async Task CopyFinalAliasesAndModelOccurrencesAsync(ProfileExportAssetLedger.LedgerReader reader,
                CancellationToken token)
            {
                if (actual.historicalBudget is not null)
                {
                    if (historicalCount < 0) throw Held();
                    while (await reader.ReadNextSourceAsync(token).ConfigureAwait(false) is { } source)
                    {
                        if (source.SqlNamespace is not { Episode: not null } value) continue;
                        var episode = HistoricalEpisode(value.Episode);
                        if (historicalNamespaces[episode] is not null ||
                            value.MailboxSource != new ProfileExportAssetLedger.SourceSlot(checked(4 + 2 * episode),
                                ProfileExportAssetLedger.RootKind.HistoricalRecovery, ProfileExportAssetLedger.CarrierKind.Sql) ||
                            value.PhotoSource != new ProfileExportAssetLedger.SourceSlot(checked(5 + 2 * episode),
                                ProfileExportAssetLedger.RootKind.ContactPhotoCache, ProfileExportAssetLedger.CarrierKind.Sql) ||
                            value.Rows < 0 || value.RowBase < 0 || value.AliasGroups < 0) throw Held();
                        _ = checked(value.RowBase + value.Rows);
                        historicalNamespaces[episode] = value;
                    }
                    for (var i = 0; i < historicalCount; i++) if (historicalNamespaces[i] is null) throw Held();
                }
                while (await reader.ReadNextGlobalPortableMatchedRelationAsync(token).ConfigureAwait(false) is { } relation)
                {
                    var layout = relation.Occurrence;
                    if (layout.Source.Carrier != ProfileExportAssetLedger.CarrierKind.Sql || layout.ExistingAliasOrdinal <= 0) continue;
                    var target = await Receiver.ReadActualPackTargetOrdinalAsync(actual, relation.Record, token).ConfigureAwait(false);
                    ushort ns = 1;
                    if (actual.historicalBudget is not null && layout.Source.Ordinal >= 4)
                    {
                        var found = false;
                        for (var i = 0; i < historicalCount; i++)
                        {
                            var value = historicalNamespaces[i] ?? throw Held();
                            if (layout.Source != value.MailboxSource && layout.Source != value.PhotoSource) continue;
                            if (layout.ExistingAliasOrdinal > value.AliasGroups) throw Held();
                            ns = checked((ushort)(3 + i)); found = true; break;
                        }
                        if (!found) throw Held();
                    }
                    await AppendAsync(new ProfileTransferCaptureAliasDefinition(ProfileTransferCaptureAliasSpace.SqlAsset,
                        0, ns, layout.ExistingAliasOrdinal, target), token).ConfigureAwait(false);
                }
            }
            internal async Task CopyDocumentSoundRelationsAsync(ProfileExportAssetLedger.LedgerReader reader,
                CancellationToken token)
            {
                if (soundNamespaceObserved) throw Held();
                // This immutable copied namespace remains inert after the true
                // Ledger loan retires. Existing UI ownership holds its one ref.
                actualDocumentSoundNamespace = await reader.ReadActualDocumentSoundNamespaceAsync(token).ConfigureAwait(false);
                soundNamespaceObserved = true;
                while (await reader.ReadNextDocumentSoundMatchedRelationWithLeafAsync(async (borrow, ct) =>
                {
                    // The exact Ledger source/leaf loan stays current until the
                    // receiver's real copied target/alias command has settled.
                    var issued = Receiver.AppendActualDocumentSoundLeafAliasAsync(actual, borrow, 2, ct);
                    actual.actualObservationCommand = issued;
                    await issued.ConfigureAwait(false);
                }, token).ConfigureAwait(false) is { } relation)
                {
                    var value = relation.Occurrence;
                    // The original TDAS tuple remains in the genuine source tape;
                    // it is copied through this actual reader before its loan ends.
                    var tuple = new byte[64];
                    try
                    {
                        var copied = 0;
                        while (copied < tuple.Length)
                        {
                            var count = await reader.ReadKeyOrTupleChunkAsync(relation.Source, value.KeyLength + copied,
                                tuple.AsMemory(copied), token).ConfigureAwait(false);
                            if (count <= 0 || count > tuple.Length - copied) throw Held(); copied += count;
                        }
                        if (!tuple.AsSpan(0, 8).SequenceEqual("TDAS0001"u8)) throw Held();
                        var slot = new ProfileTransferDocumentSourceSlot(BinaryPrimitives.ReadInt32LittleEndian(tuple.AsSpan(8)),
                            (ProfileTransferDocumentRole)tuple[12], BinaryPrimitives.ReadInt32LittleEndian(tuple.AsSpan(16)));
                        var index = DocumentIndex(slot); var group = documentGroups[index]; if (group == 0) throw Held();
                        var field = BinaryPrimitives.ReadInt32LittleEndian(tuple.AsSpan(20));
                        if (field != value.FieldOrdinal || value.Presence != ProfileExportAssetLedger.Presence.Value ||
                            value.Source.Carrier != ProfileExportAssetLedger.CarrierKind.Document || relation.AliasOrdinal <= 0) throw Held();
                        await AppendAsync(new ProfileTransferCaptureAssetOccurrence(occurrenceCount++,
                            new(3, ProfileTransferCaptureCarrier.Document, group, documents[index]!.Ordinal,
                                field, value.ElementOrdinal, slot.Role, slot.SourceOccurrence), ProfileTransferCaptureAssetPresence.Value,
                            (ProfileTransferCaptureKeyEncoding)value.Encoding, ProfileTransferCaptureAliasSpace.DocumentAsset,
                            (byte)ProfileTransferCaptureDocumentAssetKind.ImportedNotificationSound, 2, relation.AliasOrdinal,
                            ProfileTransferCaptureResolution.Matched), token).ConfigureAwait(false);
                    }
                    finally { Array.Clear(tuple); }
                }
            }
            internal async Task CopyDocumentModelOccurrencesAsync(ProfileExportAssetLedger.LedgerReader reader, CancellationToken token)
            {
                while (await reader.ReadNextSourceAsync(token).ConfigureAwait(false) is { } observed)
                {
                    if (actual.sound is null && observed.Occurrence is { Source.Root: ProfileExportAssetLedger.RootKind.ImportedNotificationSounds })
                    { await ObserveSoundOccurrenceAsync(reader, observed, token).ConfigureAwait(false); continue; }
                    if (observed.Occurrence is not { Source.Root: ProfileExportAssetLedger.RootKind.LocalModelDependency } value) continue;
                    if (value.Source.Carrier != ProfileExportAssetLedger.CarrierKind.Document || value.CarrierOrdinal < 0 ||
                        value.CarrierOrdinal >= documentCount) throw Held();
                    var fact = documents[checked((int)value.CarrierOrdinal)]!;
                    var group = documentGroups[checked((int)value.CarrierOrdinal)]; if (group == 0) throw Held();
                    var presence = (ProfileTransferCaptureAssetPresence)value.Presence;
                    await AppendAsync(new ProfileTransferCaptureAssetOccurrence(occurrenceCount++,
                        new(3, ProfileTransferCaptureCarrier.Document, group, fact.Ordinal, value.FieldOrdinal,
                            value.ElementOrdinal, fact.Slot.Role, fact.Slot.SourceOccurrence), presence,
                        presence == ProfileTransferCaptureAssetPresence.Value ? (ProfileTransferCaptureKeyEncoding)value.Encoding :
                            ProfileTransferCaptureKeyEncoding.None, ProfileTransferCaptureAliasSpace.None, 0, 0, 0,
                        presence == ProfileTransferCaptureAssetPresence.Value ? ProfileTransferCaptureResolution.PrivateModelOmitted :
                            ProfileTransferCaptureResolution.NoValue), token).ConfigureAwait(false);
                }
            }
            internal void NoteMatchedSound(NotificationSoundAssets.ProfileSoundArchiveGroup group,
                NotificationSoundAssets.ProfileSoundCapture.SoundOutput actualOutput)
            {
                var selected = -1;
                for (var index = 0; index < group.OutputCount; index++) if (ReferenceEquals(group.GetOutput(index), actualOutput))
                { if (selected >= 0) throw Held(); selected = index; }
                if (selected < 0 || selected >= soundMatches.Length) throw Held();
                soundMatches[selected] = checked(soundMatches[selected] + 1);
            }
            internal ProfileTransferAssetReferenceDisposition SoundDisposition(int index)
            {
                if ((uint)index >= (uint)soundMatches.Length) throw Held();
                return soundMatches[index] == 0 ? ProfileTransferAssetReferenceDisposition.Unreferenced : ProfileTransferAssetReferenceDisposition.Current;
            }
            internal async Task ObserveSoundOccurrenceAsync(ProfileExportAssetLedger.LedgerReader reader,
                ProfileExportAssetLedger.TapeRecord record, CancellationToken token)
            {
                var value = record.Occurrence ?? throw Held();
                // Successful Value references are emitted only from real settled
                // receipts below. Null/empty references remain exact NoValue.
                if (value.Presence == ProfileExportAssetLedger.Presence.Value && actual.sound is not null) return;
                if (value.Source.Carrier != ProfileExportAssetLedger.CarrierKind.Document || value.TupleLength != 64) throw Held();
                var tuple = new byte[64]; // The fixed preheld control reserve owns this serial scratch.
                try
                {
                    var copied = 0;
                    while (copied < tuple.Length)
                    {
                        var count = await reader.ReadKeyOrTupleChunkAsync(record.Location, value.KeyLength + copied,
                            tuple.AsMemory(copied), token).ConfigureAwait(false);
                        if (count <= 0 || count > tuple.Length - copied) throw Held(); copied += count;
                    }
                    if (!tuple.AsSpan(0, 8).SequenceEqual("TDAS0001"u8)) throw Held();
                    var slot = new ProfileTransferDocumentSourceSlot(BinaryPrimitives.ReadInt32LittleEndian(tuple.AsSpan(8)),
                        (ProfileTransferDocumentRole)tuple[12], BinaryPrimitives.ReadInt32LittleEndian(tuple.AsSpan(16)));
                    var index = DocumentIndex(slot); var group = documentGroups[index]; if (group == 0) throw Held();
                    var presence = (ProfileTransferCaptureAssetPresence)value.Presence;
                    await AppendAsync(new ProfileTransferCaptureAssetOccurrence(occurrenceCount++,
                        new(3, ProfileTransferCaptureCarrier.Document, group, documents[index]!.Ordinal,
                            BinaryPrimitives.ReadInt32LittleEndian(tuple.AsSpan(20)), value.ElementOrdinal,
                            slot.Role, slot.SourceOccurrence), presence,
                        presence == ProfileTransferCaptureAssetPresence.Value ? (ProfileTransferCaptureKeyEncoding)value.Encoding :
                            ProfileTransferCaptureKeyEncoding.None, ProfileTransferCaptureAliasSpace.None, 0, 0, 0,
                        presence == ProfileTransferCaptureAssetPresence.Value ? ProfileTransferCaptureResolution.Unresolved :
                            ProfileTransferCaptureResolution.NoValue), token).ConfigureAwait(false);
                }
                finally { Array.Clear(tuple); }
            }
            internal async Task AppendRootsAndOutcomesAsync(CancellationToken token)
            {
                if (actual.sourceClose is not { IsCompletedSuccessfully: true } || mailOutcome is null || rulesOutcome is null ||
                    taskOutcome is null || !rawDocumentsObserved || !soundNamespaceObserved || tableCount == 0 || actual.copiedNamespace is null ||
                    actual.mailboxCensus is null || actual.imageInventory is null || actual.sidecarInventory is null) throw Held();
                for (var i = 0; i < tableCount; i++)
                {
                    var value = tables[i]!; var group = value.PayloadGroup;
                    if (group == 0 && value.DeliveredRows != 0) group = SqlGroup(tableKnown[i]);
                    await AppendAsync(value with { PayloadGroup = group }, token).ConfigureAwait(false);
                }
                for (var i = 0; i < documentCount; i++)
                {
                    var value = documents[i]!; var stage = documentStages[i]; var group = documentGroups[i];
                    if (value.Presence == ProfileTransferDocumentPresence.Present && value.Slot.DefinitionOrdinal != 16 &&
                        (group == 0 || stage is null)) throw Held();
                    var disposition = value.Presence == ProfileTransferDocumentPresence.Absent ? ProfileTransferCaptureDisposition.Absent :
                        value.Slot.DefinitionOrdinal == 16 ? ProfileTransferCaptureDisposition.FreshConsentRequired :
                        value.Slot.DefinitionOrdinal == 1 ? ProfileTransferCaptureDisposition.AuthorityOmitted : ProfileTransferCaptureDisposition.Included;
                    await AppendAsync(new ProfileTransferCaptureDocumentFact(3, checked((byte)value.Slot.DefinitionOrdinal),
                        value.Slot.Role, value.Slot.SourceOccurrence, value.Ordinal, value.Presence, value.Schema, value.Form,
                        value.Encoding, value.PhysicalLength, stage?.PlaintextLength ?? 0, stage?.PlaintextSha256,
                        group, value.RepairHeld, disposition), token).ConfigureAwait(false);
                }
                var mailbox = actual.mailboxCensus;
                await AppendAsync(new ProfileTransferCaptureRootObservation(4, ProfileTransferCaptureRoot.ManagedBlob,
                    ProfileTransferCaptureCapability.Supported, mailbox.RootPresent ? ProfileTransferCaptureStorage.Present : ProfileTransferCaptureStorage.Absent,
                    mailbox.ObservedEntries, mailbox.ObservedFiles, mailbox.ObservedDirectories, managedUnreferenced,
                    null, managedCurrent, null, null, ProfileTransferCaptureDisposition.Included), token).ConfigureAwait(false);
                var photos = actual.imageInventory.ActualInventory;
                await AppendAsync(new ProfileTransferCaptureRootObservation(5, ProfileTransferCaptureRoot.Photo,
                    ProfileTransferCaptureCapability.Supported, photos.RootPresent ? ProfileTransferCaptureStorage.Present : ProfileTransferCaptureStorage.Absent,
                    photos.ObservedEntries, photos.ObservedFiles, photos.ObservedDirectories, photoUnreferenced,
                    null, photoCurrent, null, actual.sidecarInventory.PendingOtherFiles, ProfileTransferCaptureDisposition.Included), token).ConfigureAwait(false);
                await AppendAsync(new ProfileTransferCaptureRootObservation(3, ProfileTransferCaptureRoot.HistoricalModelReference,
                    ProfileTransferCaptureCapability.Unobserved, ProfileTransferCaptureStorage.Unobserved,
                    null, null, null, null, null, null, null, null, ProfileTransferCaptureDisposition.UnresolvedModelReference), token).ConfigureAwait(false);
                if (actual.historicalBudget is null)
                    await AppendAsync(new ProfileTransferCaptureRootObservation(6, ProfileTransferCaptureRoot.Recovery,
                        ProfileTransferCaptureCapability.Unqualified, ProfileTransferCaptureStorage.Unobserved,
                        null, null, null, null, null, null, null, null, ProfileTransferCaptureDisposition.Unqualified), token).ConfigureAwait(false);
                else
                {
                    if (actual.actualHistoricalRun is not { IsCompletedSuccessfully: true } ||
                        actual.actualHistoricalClose is not { IsCompletedSuccessfully: true } ||
                        actual.historicalCensus is not { } census || historicalCount < 0 ||
                        !census.RootPresent && (historicalCount != 0 || historicalRecords != 0 || census.ObservedEntries != 0 ||
                            census.ObservedFiles != 0 || census.ObservedDirectories != 0 || census.ObservedPhysicalBytes != 0)) throw Held();
                    await AppendAsync(new ProfileTransferCaptureRootObservation(6, ProfileTransferCaptureRoot.Recovery,
                        ProfileTransferCaptureCapability.Supported, census.RootPresent ? ProfileTransferCaptureStorage.Present : ProfileTransferCaptureStorage.Absent,
                        census.ObservedEntries, census.ObservedFiles, census.ObservedDirectories,
                        null, null, null, null, null, ProfileTransferCaptureDisposition.Included), token).ConfigureAwait(false);
                }
                if(actual.history is { } history)
                {
                    if(actual.actualHistoryClose is not {IsCompletedSuccessfully:true}||history.KnownCensus is not {RootPresent:true} census||history.KnownPack is null)throw Held();
                    await AppendAsync(new ProfileTransferCaptureRootObservation(8,ProfileTransferCaptureRoot.MailOutcomeHistory,
                        ProfileTransferCaptureCapability.Supported,ProfileTransferCaptureStorage.Present,census.ObservedEntries,census.ObservedFiles,census.ObservedDirectories,
                        null,null,null,null,null,ProfileTransferCaptureDisposition.Included),token).ConfigureAwait(false);
                }
                var sounds = actual.observedSoundCensus;
                await AppendAsync(new ProfileTransferCaptureRootObservation(7, ProfileTransferCaptureRoot.Sound,
                    sounds is null ? ProfileTransferCaptureCapability.Unsupported : ProfileTransferCaptureCapability.Supported,
                    sounds is null ? ProfileTransferCaptureStorage.Unobserved : sounds.SourceDirectoryAbsent ?
                        ProfileTransferCaptureStorage.Absent : ProfileTransferCaptureStorage.Present,
                    null, sounds?.RetainedSounds.Count, null, null, null, null, null,
                    sounds?.IgnoredNameCount, sounds is null ? ProfileTransferCaptureDisposition.Unsupported :
                        sounds.IgnoredNameCount == 0 ? ProfileTransferCaptureDisposition.Included : ProfileTransferCaptureDisposition.Unqualified), token).ConfigureAwait(false);
                await AppendAsync(new ProfileTransferCaptureSqlNamespace(0, 1, actual.copiedNamespace.Prefix,
                    actual.copiedNamespace.AliasGroups), token).ConfigureAwait(false);
                var copiedSoundNamespace = actualDocumentSoundNamespace ?? throw Held();
                await AppendAsync(new ProfileTransferCaptureDocumentAssetNamespace(3, 2,
                    copiedSoundNamespace.Prefix, copiedSoundNamespace.AliasGroups), token).ConfigureAwait(false);
                if (actual.historicalBudget is not null)
                    for (var i = 0; i < historicalCount; i++)
                    {
                        var value = historicalNamespaces[i] ?? throw Held();
                        await AppendAsync(new ProfileTransferCaptureSqlNamespace(checked((ushort)(8 + i)),
                            checked((ushort)(3 + i)), value.Prefix, value.AliasGroups), token).ConfigureAwait(false);
                    }
                await AppendAsync(FinalSqlOutcome(mailOutcome, actual.mailRead!, 0), token).ConfigureAwait(false);
                await AppendAsync(FinalSqlOutcome(taskOutcome, actual.taskRead!, 0), token).ConfigureAwait(false);
                await AppendAsync(FinalSqlOutcome(rulesOutcome, actual.mailRead!, rulesGroup), token).ConfigureAwait(false);
                // NoOriginalReadEnum has no invented SQL state or commit. Actual
                // source diagnostic presence is sampled after genuine close.
                for (ushort id = 3; id < 8; id++)
                {
                    var read = id switch { 4 => actual.mailRead, 5 => actual.photoRead, 7 => actual.soundRead, _ => null };
                    var presence = id == 3 && actual.actualDocuments is { IsCompletedSuccessfully: true } ? ProfileTransferDocumentExcludedPresence.Absent :
                        read is null ? ProfileTransferDocumentExcludedPresence.Unobserved :
                        read.FirstFailure is null ? ProfileTransferDocumentExcludedPresence.Absent : ProfileTransferDocumentExcludedPresence.Present;
                    await AppendAsync(new ProfileTransferCaptureSourceOutcome(id, ProfileTransferCaptureStateFamily.NoOriginalReadEnum,
                        0, null, ProfileTransferCaptureCommit.Unobserved, presence,
                        read?.RetainedRetirementFailureCount ?? 0, null, null, null, null, null, 0), token).ConfigureAwait(false);
                }
                if(actual.history is not null)await AppendAsync(new ProfileTransferCaptureSourceOutcome(8,ProfileTransferCaptureStateFamily.NoOriginalReadEnum,
                    0,null,ProfileTransferCaptureCommit.Unobserved,actual.mailRead!.FirstFailure is null?ProfileTransferDocumentExcludedPresence.Absent:ProfileTransferDocumentExcludedPresence.Present,
                    actual.mailRead.RetainedRetirementFailureCount,null,null,null,null,null,0),token).ConfigureAwait(false);
                if (actual.historicalBudget is not null)
                    for (var i = 0; i < historicalCount; i++)
                        await AppendAsync(FinalSqlOutcome(historicalOutcomes[i] ?? throw Held(), actual.mailRead!, 0), token).ConfigureAwait(false);
                finalized = true;
            }
            private static ProfileTransferCaptureSourceOutcome FinalSqlOutcome(ProfileTransferCaptureSourceOutcome value,
                ProfileMutationReadLease actualRead, uint history) => value with
            {
                FirstFailurePresence = value.FirstFailurePresence == ProfileTransferDocumentExcludedPresence.Present || actualRead.FirstFailure is not null ?
                    ProfileTransferDocumentExcludedPresence.Present : ProfileTransferDocumentExcludedPresence.Absent,
                RetirementFailureCount = Math.Max(value.RetirementFailureCount, actualRead.RetainedRetirementFailureCount),
                HistoryPayloadGroup = history
            };
        }
    }
}
