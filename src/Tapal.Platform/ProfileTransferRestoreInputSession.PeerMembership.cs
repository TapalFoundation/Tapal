// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    // Preflight charges these two fixed source/kind count vectors, transient
    // immutable32-character identities and scalar frames before their factory.
    // The same existing private tapes, physical actors and two index files are
    // reused; neither a history dictionary nor additional descriptor is created.
    // The original Session.Preflight contributor charges1024 BEFORE Session:
    // declaration128 + outcome192 + retained schema text160 + binding192 +
    // scalar/reference controls96 + bounded alignment/continuation allowance256.
    private const long MainSqlSourceOwnedBytes = 128 + 192 + 160 + 192 + 96 + 256;
    private const long PeerMembershipOwnedBytes = 64L * 1024 + MailInitialScalarOwnedBytes + FutureRoutingInitialScalarOwnedBytes + MailCleaningCohortInitialScalarOwnedBytes + MainSqlSourceOwnedBytes;
    private ProfileTransferCaptureSourceDeclaration? mainSqlDeclaration;
    private int mainSqlDeclarationCount;
    private MainSqlSourceBinding? mainSqlSourceBinding;
    // Actual declaration and complete outcome from this retained input's tapes.
    // It observes no peer Store, namespace, imported lifetime or new issuer.
    internal sealed record MainSqlSourceBinding(ProfileTransferCaptureSourceDeclaration Declaration,
        ProfileTransferCaptureSourceOutcome Outcome, string SourceEpoch);
    private void CaptureMainSqlDeclaration(ProfileTransferCaptureSourceDeclaration declaration)
    {
        if (declaration.Family != ProfileTransferCaptureSourceFamily.MailSql) return;
        if (++mainSqlDeclarationCount > ProfileTransferCaptureArchiveCodec.MaximumSources) throw Invalid();
        mainSqlDeclaration ??= declaration; // Additional declarations occupy the existing relation tape prefix.
    }
    private async Task CompleteMainSqlSourceBindingAsync(CancellationToken token)
    {
        if (mainSqlSourceBinding is not null) throw Invalid();
        // Additional declaration/role replay uses the original fixed tape controls.
        // Charge its retained async/record control overlap before those reads.
        if (mainSqlDeclarationCount > 1) AdmitMemory(4096);
        var firstDeclaration = mainSqlDeclaration;
        ProfileTransferCaptureSourceDeclaration? selected = null; var currentSources = 0; var declarationsSupported = true;
        for (var index = 0; index < mainSqlDeclarationCount; index++)
        {
            token.ThrowIfCancellationRequested();
            var declarationFact = index == 0 ? firstDeclaration :
                await ReadSyntaxSlotAsync(sqlRelationsFile!, index - 1, sqlRelationControl!).ConfigureAwait(false)
                    as ProfileTransferCaptureSourceDeclaration;
            if (declarationFact is null || declarationFact.Family != ProfileTransferCaptureSourceFamily.MailSql) throw Invalid();
            if (declarationFact.SourceId != declarationFact.ConfiguredRosterOrdinal ||
                declarationFact.Capability != ProfileTransferCaptureCapability.Supported ||
                declarationFact.Storage is not (ProfileTransferCaptureStorage.Unobserved or ProfileTransferCaptureStorage.Present) ||
                declarationFact.Policy != ProfileTransferCapturePolicy.InertPayload) declarationsSupported = false;
            if (await ReadSqlSourceRoleAsync(declarationFact.SourceId, token).ConfigureAwait(false) != ProfileTransferDocumentRole.Current) continue;
            currentSources++; selected ??= declarationFact;
        }
        mainSqlDeclaration = currentSources == 1 && declarationsSupported ? selected : null;
        // The original declaration gates above apply before selection to every
        // actual Mail source; the selected immutable Current fact is not recaptured.
        if (mainSqlDeclaration is not { } declaration ||
            !sqlBindingsComplete || !sqlCurrentRelationsComplete) return;
        var outcome = await ReadSqlOutcomeAsync(declaration.SourceId).ConfigureAwait(false);
        if (outcome.StateFamily != ProfileTransferCaptureStateFamily.LogicalSql ||
            outcome.OriginalReadState != (byte)ProfileLogicalSqlReadState.Complete || outcome.OriginalFault is not null ||
            outcome.Commit != ProfileTransferCaptureCommit.OriginalCommitKnown ||
            outcome.FirstFailurePresence != ProfileTransferDocumentExcludedPresence.Absent || outcome.RetirementFailureCount != 0 ||
            outcome.ObservedCatalog is not (94 or 95 or 96 or 97 or 98 or 99) ||
            outcome.ObservedCatalog != manifest.Source.SchemaCatalogVersion || outcome.ObservedTextEncoding is null ||
            outcome.ObservedSchemaSha256 is not { Length: 64 } || sqlOutcomeSlots![declaration.SourceId] < 0) return;
        // ValidateSqlObservationRoster already proved every exact original94–99
        // table ordinal, known ID, classification, schema, encoding and terminal.
        mainSqlSourceBinding = new(declaration, outcome, manifest.Source.DatabaseEpoch);
    }
    private long[]? peerExpectedRows, peerObservedRows;
    private long peerWitnessesValidated, peerJoinCount;
    private bool peerMembershipComplete;
    internal const int MaximumPeerImportParentBindings = 4096;
    private Task<PeerImportPlan>? peerImportPreparation;
    private PeerImportPlan? peerImportPlan;
    private long peerImportMemory;
    private Task<ConfiguredImportPlan>? configuredImportPreparation;
    private ConfiguredImportPlan? configuredImportPlan;
    private long configuredImportMemory;
    internal sealed class ConfiguredImportPlan(ProfileTransferRestoreInputSession issuer,
        ProfileTransferRestoreApplicabilityObservation observation, PeerImportPlan? peerPlan, PeerImportPlan? durablePlan)
    {
        internal ProfileTransferRestoreApplicabilityObservation Observation { get; } = observation;
        internal PeerImportPlan? PeerPlan { get; } = peerPlan;
        // Same cached producer and same privately issued plan. This is not a
        // second admission, source factory or imported permission.
        internal PeerImportPlan? DurablePlan { get; } = durablePlan;
        internal bool IssuedBy(ProfileTransferRestoreInputSession actual) => ReferenceEquals(issuer, actual);
    }

    // A privately issued same-input plan. The retained target cannot replace its
    // manifest, observation/tapes or source lifetime with supplied data.
    internal sealed class PeerImportPlan
    {
        private readonly ProfileTransferRestoreInputSession issuer;
        private readonly int[] order;
        private readonly PeerImportEntry[] entries;
        private readonly ProfileTransferCapturePeerMembershipWitness[] parents;
        private readonly IReadOnlyList<ProfileTransferCapturePeerMembershipWitness> parentView;
        private readonly Dictionary<string, bool> conversationPlaintext;
        private readonly MailRestoreRoot[] mailParents;
        private readonly IReadOnlyList<MailRestoreRoot> mailParentView;
        private readonly MailAssetRecord[] mailAssets;
        private readonly MailAssetUse[] mailAssetUses;
        private readonly IReadOnlyList<MailAssetRecord> mailAssetView;
        private readonly IReadOnlyList<MailAssetUse> mailAssetUseView;
        internal PeerImportPlan(ProfileTransferRestoreInputSession issuer, int[] order,
            PeerImportEntry[] entries, ProfileTransferCapturePeerMembershipWitness[] parents,
            ProfileTransferCapturePeerMembershipWitness? store, Dictionary<string, bool> conversationPlaintext, int sourceCatalog, MailRestoreRoot[] mailParents, MainSqlSourceBinding? mainSource,
            MailAssetRecord[] mailAssets, MailAssetUse[] mailAssetUses)
        { this.issuer = issuer; this.order = order; this.entries = entries; this.parents = parents;
            parentView = Array.AsReadOnly(parents); this.mailParents = mailParents; mailParentView = Array.AsReadOnly(mailParents); Store = store; MainSource = mainSource; this.conversationPlaintext = conversationPlaintext; SourceCatalog = sourceCatalog;
            this.mailAssets = mailAssets; this.mailAssetUses = mailAssetUses;
            mailAssetView = Array.AsReadOnly(mailAssets); mailAssetUseView = Array.AsReadOnly(mailAssetUses);
            MaximumTargetReceiverBytes = checked(issuer.budget.MaximumOwnedMemoryBytes - issuer.initialMemory - issuer.transientMemory);
            MaximumTargetStagingBytes = checked(issuer.budget.MaximumPrivateStagingBytes - issuer.diskUsed -
                issuer.manifest.Items.Max(item => item.PlaintextLength)); }
        internal ProfileTransferCapturePeerMembershipWitness? Store { get; }
        internal MainSqlSourceBinding? MainSource { get; }
        internal bool IsLegacyLocalMainSql => MainSource is not null && SourceCatalog is >= 94 and <= 99 && Store is null;
        internal ushort SourceId => Store?.SourceId ?? MainSource?.Declaration.SourceId ?? throw Invalid();
        internal string SourceEpoch => issuer.manifest.Source.DatabaseEpoch;
        internal int SourceCatalog { get; }
        internal int ManifestCount => issuer.manifest.Items.Count;
        internal bool HasHistoricalHeaders => entries.Any(entry => entry.HistoricalSessions || entry.HistoricalIntervals);
        internal long HistoricalSessionRows => entries.Where(entry => entry.HistoricalSessions).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long HistoricalIntervalRows => entries.Where(entry => entry.HistoricalIntervals).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long HistoricalReceiverBytes => HistoricalSessionRows == 0 && HistoricalIntervalRows == 0 ? 0 :
            checked(2L * ImapHistoryInput.MaximumMetadataBytes + (HistoricalSessionRows + HistoricalIntervalRows) * 512 +
                (long)ImapHistoryInput.MaximumPages * ImapHistoryInput.MaximumUidSpan * sizeof(uint));
        internal long JournalRows => entries.Where(entry => entry.JournalEntries).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long CalendarRows => entries.Where(entry => entry.CalendarRoots && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long ContactRows => entries.Where(entry => entry.LocalContacts && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long MailAccountRows => entries.Where(entry => entry.MailAccounts && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long MailFolderRows => entries.Where(entry => entry.MailFolders && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long MailMessageRows => entries.Where(entry => entry.MailMessages && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long MailReceiverBytes => entries.Where(entry => !entry.Quarantine && (entry.MailAccounts || entry.MailFolders || entry.MailMessages)).Sum(entry => entry.MailReceiverAdmitted);
        internal IReadOnlyList<MailRestoreRoot> MailRoots => mailParentView;
        internal IReadOnlyList<MailAssetRecord> MailAssets => mailAssetView;
        internal IReadOnlyList<MailAssetUse> MailAssetUses => mailAssetUseView;
        internal long MailAssetReceiverBytes => HasMailAssets ? issuer.mailAssetReceiverBytes : 0;
        internal bool HasMailAssets => mailAssets.Length != 0;
        internal bool HasMailCleaningCohorts => entries.Any(entry => entry.CleaningCohortParents || entry.CleaningCohortMembers || entry.CleaningCohortBatches);
        internal long CleaningCohortParentRows => entries.Where(entry => entry.CleaningCohortParents && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows??0);
        internal long CleaningCohortMemberRows => entries.Where(entry => entry.CleaningCohortMembers && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows??0);
        internal long CleaningCohortBatchRows => entries.Where(entry => entry.CleaningCohortBatches && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows??0);
        internal long CleaningCohortReceiverBytes => entries.Where(entry => !entry.Quarantine &&
            (entry.CleaningCohortParents || entry.CleaningCohortMembers || entry.CleaningCohortBatches)).Sum(entry => entry.CleaningCohortReceiverAdmitted);
        internal long FutureRoutingActivationRows => entries.Where(entry => entry.FutureRoutingActivation && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows??0);
        internal long FutureRoutingWorkRows => entries.Where(entry => entry.FutureRoutingWork && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows??0);
        internal long FutureRoutingReceiverBytes => entries.Where(entry => entry.FutureRoutingActivation || entry.FutureRoutingWork).Sum(entry => entry.FutureRoutingReceiverAdmitted);
        internal long MailSubscriptionRows => entries.Where(entry => entry.MailSubscriptions && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal long MailChildRows => entries.Where(entry => entry.MailChildren && !entry.Quarantine).Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal void RequireMailAssetFileMainOutcome()
        {
            issuer.RequirePeerImportPlan(this);
            // Only the same input's complete, supported and capacity-safe
            // cohort can reach the original File/Main outcome factories.
            if ((HasMailAssets || MailChildRows != 0) &&
                (!HasMailAssets || !issuer.mailAssetCohortComplete || issuer.mailAssetCapacityExceeded ||
                    issuer.mailAssetUnsupported || mailAssets.Length != issuer.mailAssetRecordCount ||
                    mailAssetUses.Length != issuer.mailAssetUseCount))
                throw new ProfileTransferRestoreApplicabilityRefusedException(
                    issuer.configuredImportPlan?.Observation ?? throw Invalid());
        }
        internal long TaskReceiverBytes => entries.Sum(entry => entry.TaskCarrier?.ReceiverBytes ?? 0);
        internal long AppearanceReceiverBytes => entries.Sum(entry => entry.AppearanceCarrier?.ReceiverBytes ?? 0);
        internal long ExpectedMappings => entries.Where(entry => !entry.Quarantine && (entry.LocalContacts || entry.CalendarRoots || entry.JournalEntries || entry.MailAccounts || entry.MailFolders || entry.MailMessages || entry.FutureRoutingActivation || entry.CleaningCohortParents || entry.Kind is not null))
            .Sum(entry => entry.Table?.ObservedRows ?? 0);
        internal int SqlItemsExpected => entries.Count(entry => entry.Table is not null);
        internal int ManifestOrdinalForSource(ushort source, uint group, ushort table) =>
            Array.FindIndex(entries, entry => entry.Table is { } actual && actual.SourceId == source &&
                actual.PayloadGroup == group && actual.SourceTableOrdinal == table);
        internal ProfileTransferItem ManifestItem(int ordinal) => issuer.manifest.Items[ordinal];
        internal string ManifestSha256 => issuer.owner.AuthenticatedByteFact.ManifestSha256;
        internal long MaximumTargetReceiverBytes { get; }
        internal long MaximumTargetStagingBytes { get; }
        internal int MaximumOpenDescriptors => issuer.budget.MaximumOpenDescriptors;
        internal IReadOnlyList<ProfileTransferCapturePeerMembershipWitness> ParentWitnesses => parentView;
        internal int ItemAt(int ordinal) => order[ordinal];
        internal PeerImportEntry Entry(int item) => entries[item];
        internal bool IssuedBy(ProfileTransferRestoreInputSession actual) => ReferenceEquals(issuer, actual);
        internal bool OriginalPlaintextAllowed(string originalConversation) => conversationPlaintext.TryGetValue(originalConversation, out var allowed) && allowed;
        internal void ClearMailRoots() => Array.Clear(mailParents);
        internal void Clear() { Array.Clear(order); Array.Clear(entries); Array.Clear(parents); Array.Clear(mailParents);
            Array.Clear(mailAssets); Array.Clear(mailAssetUses); conversationPlaintext.Clear(); }
    }
    internal sealed class PeerImportEntry(ProfileTransferCaptureTableObservation? table,
        ProfileTransferCapturePeerKind? kind, bool structuralMigration, bool journalEntries, bool calendarRoots, bool localContacts, bool mailAccounts, bool mailFolders, bool mailMessages, bool quarantine, int? observedCatalog)
    {
        internal readonly bool StructuralMigration = structuralMigration;
        internal readonly bool JournalEntries = journalEntries;
        internal readonly bool CalendarRoots = calendarRoots;
        internal readonly bool LocalContacts = localContacts;
        internal readonly bool MailAccounts = mailAccounts;
        internal readonly bool MailFolders = mailFolders;
        internal readonly bool MailMessages = mailMessages;
        internal readonly bool Quarantine = quarantine;
        internal bool MailChildren;
        internal bool MailSubscriptions;
        internal bool FutureRoutingActivation,FutureRoutingWork;
        internal bool CleaningCohortParents,CleaningCohortMembers,CleaningCohortBatches;
        internal long CleaningCohortReceiverAdmitted,CleaningCohortReceiverClaimed;
        internal long FutureRoutingReceiverAdmitted,FutureRoutingReceiverClaimed;
        internal bool MailAssetPack;
        internal bool HistoricalSessions, HistoricalIntervals;
        internal readonly int? ObservedCatalog = observedCatalog;
        internal readonly ProfileTransferCaptureTableObservation? Table = table;
        internal readonly ProfileTransferCapturePeerKind? Kind = kind;
        internal long NextWitnessSlot;
        internal long RowsClaimed;
        internal long CalendarReceiverClaimed;
        internal long CalendarReceiverAdmitted;
        internal long ContactReceiverClaimed;
        internal long ContactReceiverAdmitted;
        internal long MailReceiverClaimed;
        internal long MailReceiverAdmitted;
        internal SupportedRestoreTaskCarrier? TaskCarrier;
        internal SupportedRestoreAppearanceCarrier? AppearanceCarrier;
    }
    // Both observation and dispatch use this ONE cached source-owned producer.
    // Unsupported families yield a complete refusal observation before any
    // item claim; only this same producer can issue the private peer plan.
    internal Task<ConfiguredImportPlan> StartConfiguredImportPlan(CancellationToken token)
    {
        RequireNotCurrent(owner); RequireSettledRetainedValidation();
        lock (ConsumptionGate)
        {
            if (configuredImportPreparation is { } original) return original;
            token.ThrowIfCancellationRequested();
            if (consumption is not null) throw Invalid();
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = BuildConfiguredImportPlanAsync(barrier.Task, token);
            configuredImportPreparation = actual; barrier.TrySetResult(); return actual;
        }
    }
    internal Task<PeerImportPlan> StartPeerImportPlan(CancellationToken token)
    {
        RequireNotCurrent(owner); RequireSettledRetainedValidation();
        lock (ConsumptionGate)
        {
            if (peerImportPreparation is { } original) return original;
            token.ThrowIfCancellationRequested();
            if (consumption is not null) throw Invalid();
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = SelectPeerImportPlanAsync(barrier.Task, token);
            peerImportPreparation = actual; barrier.TrySetResult(); return actual;
        }
    }
    private async Task<PeerImportPlan> SelectPeerImportPlanAsync(Task barrier, CancellationToken token)
    {
        await barrier.ConfigureAwait(false);
        var configured = await StartConfiguredImportPlan(token).ConfigureAwait(false);
        RequireSettledRetainedValidation();
        if (!ReferenceEquals(configuredImportPlan, configured) || !configured.IssuedBy(this) ||
            configuredImportPreparation?.IsCompletedSuccessfully != true) throw Invalid();
        return configured.PeerPlan ?? throw new ProfileTransferRestoreApplicabilityRefusedException(configured.Observation);
    }
    private async Task<ConfiguredImportPlan> BuildConfiguredImportPlanAsync(Task barrier, CancellationToken token)
    {
        await barrier.ConfigureAwait(false);
        var prior = current.Value;
        try
        {
            parentInputFrame = prior; current.Value = this;
            RequireSettledRetainedValidation();
            await CompleteMainSqlSourceBindingAsync(token).ConfigureAwait(false);
            var itemCount = manifest.Items.Count; // Immutable admitted manifest; never caller Count.
            // Complete per-item evidence is bounded by the original manifest
            // and explicit caller budget. Charge records, table metadata,
            // arrays and readonly wrappers BEFORE any per-item factory.
            var evidenceCharge = checked(itemCount * 1136L + 8192 + 128 + itemCount * 2L + itemCount * 32L);
            AdmitMemory(evidenceCharge); configuredImportMemory = evidenceCharge;
            var observations = new ProfileTransferRestoreItemApplicabilityObservation[itemCount];
            var tables = new ProfileTransferCaptureTableObservation?[itemCount];
            var kinds = new ProfileTransferCapturePeerKind?[itemCount];
            var structural = new bool[itemCount];
            var journal = new bool[itemCount]; var calendar = new bool[itemCount]; var contacts = new bool[itemCount];
            var mailAccounts = new bool[itemCount]; var mailFolders = new bool[itemCount]; var mailMessages = new bool[itemCount];
            var futureRouting = new bool[itemCount]; var cleaningCohorts = new bool[itemCount];
            var mailChildren = new bool[itemCount]; var mailAssetPacks = new bool[itemCount];
            long journalRows = 0, calendarRootRows = 0, contactRootRows = 0, mailAccountRows = 0, mailFolderRows = 0, mailMessageRows = 0, mailSubscriptionRows = 0, mappedRows = 0;
            ushort? journalSource = null, calendarSource = null, contactSource = null, mailSource = null;
            var summary = BorrowSettledRetainedSummary();
            var holds = ProfileTransferRestoreApplicabilityHold.None;
            var legacySource = mainSqlSourceBinding;
            var legacy = legacySource is not null;
            if (observationItem < 0 || !sqlBindingsComplete ||
                (legacy ? summary.ObservationSchema is < 1 or > 19 || !sqlCurrentRelationsComplete :
                    !peerMembershipComplete || ProfileTransferCaptureArchiveCodec.InheritedSyntaxSchema(summary.ObservationSchema) is not (5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16)))
                holds |= ProfileTransferRestoreApplicabilityHold.PeerMembershipUnavailable;
            // Every manifest item is precharged above. The Main table limit
            // applies to that one source; historical carriers still consume the
            // unchanged combined129 quarantine/asset-writer admission below.
            var currentSqlItems = 0;
            ushort? peerSource = null, migrationSource = null; long parentCount = 0;
            var migrationItem = -1; var sourceCatalog = 0;
            // Every authentic manifest occurrence receives one disposition.
            // A nonempty unsupported carrier is refused, never consumed/skipped.
            for (var item = 0; item < itemCount; item++)
            {
                token.ThrowIfCancellationRequested();
                var member = manifest.Items[item];
                var reason = ProfileTransferRestoreApplicabilityHold.None;
                var disposition = item == observationItem ? ProfileTransferRestoreItemApplicability.ValidatedControl :
                    ProfileTransferRestoreItemApplicability.ValidatedEmptyCarrier;
                ProfileTransferCaptureTableObservation? table = null; string? name = null; int? catalog = null;
                ProfileTransferCaptureSourceOutcome? outcome = null;
                if (item != observationItem && sqlTableSlots![item] < 0)
                {
                    for (var record = 0; record < mailAssetRecordCount; record++)
                        if (mailAssetRecords![record]!.Item == item) mailAssetPacks[item] = true;
                    if (mailAssetPacks[item]) disposition = ProfileTransferRestoreItemApplicability.CandidateLocalMailAssetPack;
                    else if (member.PlaintextLength != 0) reason |= ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptyCarrier;
                }
                else if (item != observationItem)
                {
                    table = await ReadSqlTableObservationAsync(sqlTableSlots![item]).ConfigureAwait(false);
                    tables[item] = table;
                    outcome = await ReadSqlOutcomeAsync(table.SourceId).ConfigureAwait(false); catalog = outcome.ObservedCatalog;
                    if (catalog is null || outcome.OriginalReadState != (byte)ProfileLogicalSqlReadState.Complete ||
                        outcome.Commit != ProfileTransferCaptureCommit.OriginalCommitKnown ||
                        outcome.FirstFailurePresence != ProfileTransferDocumentExcludedPresence.Absent ||
                        outcome.RetirementFailureCount != 0 || table.DeliveredRows != table.ObservedRows)
                        reason |= ProfileTransferRestoreApplicabilityHold.OriginalSqlOutcomeIncomplete;
                    if (catalog is { } actualCatalog)
                    {
                        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(table.KnownTableId, actualCatalog).Policy;
                        name = policy.Name;
                        var group = await ReadGroupAsync(table.PayloadGroup).ConfigureAwait(false);
                        _ = RequireSqlPayloadRole(group);
                        if (group.SourceRole == ProfileTransferDocumentRole.Current)
                        {
                            if (mainSqlDeclaration is null || table.SourceId != mainSqlDeclaration.SourceId)
                                reason |= ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                            if (++currentSqlItems > ProfileTransferCaptureArchiveCodec.MaximumSourceTablesForSchema(summary.ObservationSchema))
                                reason |= ProfileTransferRestoreApplicabilityHold.PeerManifestCapacityExceeded;
                            kinds[item] = ProfileTransferSqlCarrierPolicy.CapturedPeerKind(name);
                        }
                        if (group.SourceRole == ProfileTransferDocumentRole.Historical)
                        {
                            // Retain the entire authentic TPST carrier, including
                            // its empty-row terminal, under the original quarantine
                            // publisher/ACK. No historical row enters Current Main.
                            reason |= ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                        }
                        else if (name == "schema_migrations")
                        {
                            disposition = ProfileTransferRestoreItemApplicability.CandidateStructuralSchemaEvidence;
                            if (migrationItem >= 0 || (legacy ? actualCatalog != legacySource!.Outcome.ObservedCatalog :
                                actualCatalog is not (100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog)) || table.ObservedRows != actualCatalog)
                                reason |= ProfileTransferRestoreApplicabilityHold.StructuralSchemaUnavailable;
                            migrationItem = item; migrationSource = table.SourceId; sourceCatalog = actualCatalog; structural[item] = true;
                        }
                        else if (kinds[item] is { } kind)
                        {
                            disposition = ProfileTransferRestoreItemApplicability.CandidateInertPeerHistory;
                            if (peerSource is { } previous && previous != table.SourceId)
                                reason |= ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                            peerSource = table.SourceId;
                            if (kind is ProfileTransferCapturePeerKind.Account or ProfileTransferCapturePeerKind.Conversation)
                                parentCount = checked(parentCount + table.ObservedRows);
                        }
                        else if(MailCleaningCohortTransferFormat.IsCohortTable(name) && MailCleaningCohortRestorePolicy.IsSourceCatalog(actualCatalog) && !legacy)
                        {
                            if(LocalMailCleaningCohortEligible(item,table.ObservedRows))
                            { cleaningCohorts[item]=true;disposition=ProfileTransferRestoreItemApplicability.CandidateInertMailCleaningCohorts; }
                            else reason|=ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                            if(mailSource is { } previous && previous!=table.SourceId) reason|=ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                            mailSource=table.SourceId;
                        }
                        else if(MailFutureRoutingLedgerStorageFormat.IsLedgerTable(name) && MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(actualCatalog) && !legacy)
                        {
                            if(LocalFutureRoutingEligible(item,table.ObservedRows))
                            { futureRouting[item]=true;disposition=ProfileTransferRestoreItemApplicability.CandidateInactiveFutureRouting; }
                            else reason|=ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                            if(mailSource is { } previous && previous!=table.SourceId) reason|=ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                            mailSource=table.SourceId;
                        }
                        else if (name == MailSubscriptionCatalogueStorageFormat.TableName && actualCatalog is 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog && !legacy)
                        {
                            mailSubscriptionRows = checked(mailSubscriptionRows + table.ObservedRows);
                            disposition = ProfileTransferRestoreItemApplicability.CandidateSavedMailSubscriptions;
                            if (mailSource is { } previous && previous != table.SourceId)
                                reason |= ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                            mailSource = table.SourceId;
                        }
                        else if (name == "journal_entries" && !legacy)
                        {
                            journal[item] = true; journalRows = checked(journalRows + table.ObservedRows);
                            disposition = ProfileTransferRestoreItemApplicability.CandidateJournalEntries;
                            if (journalSource is { } previous && previous != table.SourceId)
                                reason |= ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                            journalSource = table.SourceId;
                        }
                        else if (name == "calendar_events")
                        {
                            // This boolean/count was earned by the original held
                            // TPST validation plus genuine terminal, never a caller.
                            calendar[item] = CalendarRootsEligible(item, table.ObservedRows);
                            if (calendar[item])
                            {
                                calendarRootRows = checked(calendarRootRows + table.ObservedRows);
                                disposition = ProfileTransferRestoreItemApplicability.CandidateLocalCalendarRoots;
                                if (calendarSource is { } previous && previous != table.SourceId)
                                    reason |= ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                                calendarSource = table.SourceId;
                            }
                            else if (table.ObservedRows != 0)
                                reason |= ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                        }
                        else if (name == "contacts")
                        {
                            contacts[item] = LocalContactsEligible(item, table.ObservedRows);
                            if (contacts[item])
                            {
                                contactRootRows = checked(contactRootRows + table.ObservedRows);
                                disposition = ProfileTransferRestoreItemApplicability.CandidateLocalContacts;
                                if (contactSource is { } previous && previous != table.SourceId)
                                    reason |= ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                                contactSource = table.SourceId;
                            }
                            else if (table.ObservedRows != 0)
                                reason |= ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                        }
                        else if (name is "accounts" or "folders" or "messages" or "attachments" or "mime_parts")
                        {
                            var eligible = LocalMailEligible(item, table.ObservedRows);
                            if (name == "accounts") mailAccounts[item] = eligible;
                            else if (name == "folders") mailFolders[item] = eligible;
                            else if (name == "messages") mailMessages[item] = eligible; else mailChildren[item] = eligible;
                            if (eligible)
                            {
                                disposition = name == "accounts" ? ProfileTransferRestoreItemApplicability.CandidateLocalMailAccounts :
                                    name == "folders" ? ProfileTransferRestoreItemApplicability.CandidateLocalMailFolders :
                                    name == "messages" ? ProfileTransferRestoreItemApplicability.CandidateLocalStructuredMailMessages :
                                    ProfileTransferRestoreItemApplicability.CandidateLocalMailAssetChildren;
                                if (mailSource is { } previous && previous != table.SourceId)
                                    reason |= ProfileTransferRestoreApplicabilityHold.DifferentSqlSource;
                                mailSource = table.SourceId;
                            }
                            else if (table.ObservedRows != 0)
                                reason |= ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                        }
                        else if ((name is "imap_history_sessions" or "imap_history_intervals") && ImapHistoryLedgerPolicy.IsSourceCatalog(actualCatalog) && !legacy)
                        {
                            if (table.ObservedRows > (name == "imap_history_sessions" ? ImapHistoryInput.MaximumSessions : ImapHistoryInput.MaximumPages + ImapHistoryInput.MaximumDeclines))
                                reason |= ProfileTransferRestoreApplicabilityHold.ConfiguredMappingCapacityExceeded;
                            disposition = ProfileTransferRestoreItemApplicability.CandidateInertHistoricalHeaders;
                        }
                        else if (table.ObservedRows != 0)
                            reason |= ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                        if (kinds[item] is not null || journal[item] || calendar[item] || contacts[item])
                            mappedRows = checked(mappedRows + table.ObservedRows);
                    }
                }
                holds |= reason;
                observations[item] = new(item, member.ItemId, member.PlaintextSha256, member.Kind, member.PayloadSchemaVersion,
                    member.PlaintextLength, reason == ProfileTransferRestoreApplicabilityHold.None ? disposition :
                    ProfileTransferRestoreItemApplicability.Refused, reason)
                { SourceId = table?.SourceId, PayloadGroup = table?.PayloadGroup, SourceTableOrdinal = table?.SourceTableOrdinal,
                    KnownTableId = table?.KnownTableId, TableName = name, SourceCatalog = catalog, ObservedRows = table?.ObservedRows,
                    DeliveredRows = table?.DeliveredRows, OriginalReadState = outcome?.OriginalReadState,
                    OriginalSourceCommit = outcome?.Commit, OriginalFailurePresence = outcome?.FirstFailurePresence,
                    OriginalRetirementFailures = outcome?.RetirementFailureCount };
            }
            var originalMainSource = legacy ? legacySource!.Declaration.SourceId : peerSource;
            var assetCohortSelected = false;
            if (mainSqlDeclaration is null || originalMainSource != mainSqlDeclaration.SourceId ||
                originalMainSource is null || migrationItem < 0 || migrationSource != originalMainSource ||
                legacy && (peerSource is not null || sourceCatalog != legacySource!.Outcome.ObservedCatalog ||
                    legacySource.SourceEpoch != manifest.Source.DatabaseEpoch) ||
                journalSource is { } originalJournalSource && originalJournalSource != originalMainSource ||
                calendarSource is { } originalCalendarSource && originalCalendarSource != originalMainSource ||
                contactSource is { } originalContactSource && originalContactSource != originalMainSource ||
                mailSource is { } originalMailSource && originalMailSource != originalMainSource)
                holds |= ProfileTransferRestoreApplicabilityHold.StructuralSchemaUnavailable;
            if (originalMainSource is { } actualMailSource)
            {
                _ = CompleteMailAssetCohort(actualMailSource, sourceCatalog);
                ResolveMailParents(mailAccounts,mailFolders,mailMessages,actualMailSource,tables,sourceCatalog);
                assetCohortSelected = mailAssetRecordCount != 0 && mailAssetCohortComplete && MailAssetParentsSelected(mailMessages);
            }
            if (!assetCohortSelected)
            {
                // Preserve the original unsupported WHOLE-carrier quarantine
                // route when no complete asset cohort can be admitted. A new
                // message with raw/child assets never becomes a false empty
                // structured message or an accepted prefix of that carrier.
                for (var index = 0; index < mailRootCount; index++)
                    if (mailRoots![index] is { Message: { } message } root &&
                        (message.HasAttachments || message.RawMimeAlias is not null)) mailMessages[root.Item] = false;
                Array.Clear(mailChildren);
                for (var item = 0; item < itemCount; item++)
                    if (mailAssetPacks[item])
                    {
                        mailAssetPacks[item] = false;
                        var reason = ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptyCarrier;
                        holds |= reason; observations[item] = observations[item] with
                        { Applicability = ProfileTransferRestoreItemApplicability.Refused, Holds = observations[item].Holds | reason };
                    }
            }
            if (mailAssetCapacityExceeded) holds |= ProfileTransferRestoreApplicabilityHold.MailAssetWriterCapacityExceeded;
            for (var item = 0; item < itemCount; item++)
            {
                if (tables[item] is not { } table) continue;
                if (mailAccounts[item]) mailAccountRows = checked(mailAccountRows + table.ObservedRows);
                if (mailFolders[item]) mailFolderRows = checked(mailFolderRows + table.ObservedRows);
                if (mailMessages[item]) mailMessageRows = checked(mailMessageRows + table.ObservedRows);
                if (mailAccounts[item] || mailFolders[item] || mailMessages[item]) mappedRows = checked(mappedRows + table.ObservedRows);
                else if (!mailChildren[item] && observations[item].TableName is ("accounts" or "folders" or "messages" or "attachments" or "mime_parts") && table.ObservedRows != 0)
                {
                    var reason = ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                    holds |= reason; observations[item] = observations[item] with
                        { Applicability = ProfileTransferRestoreItemApplicability.Refused, Holds = observations[item].Holds | reason };
                }
            }
            // Catalogue ownership follows genuine restored account roots. No
            // empty/default account or old ID is adopted when roots are absent.
            if (mailSubscriptionRows != 0 && mailAccountRows == 0)
                holds |= ProfileTransferRestoreApplicabilityHold.StructuralSchemaUnavailable;
            if(futureRouting.Any(value=>value) && (originalMainSource is not { } futureSource ||
                !FutureRoutingParentsSelected(mailAccounts,futureSource)))
            {
                for(var item=0;item<itemCount;item++) if(futureRouting[item])
                { futureRouting[item]=false;var reason=ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                  holds|=reason;observations[item]=observations[item] with {Applicability=ProfileTransferRestoreItemApplicability.Refused,
                      Holds=observations[item].Holds|reason}; }
            }
            if(cleaningCohorts.Any(value=>value) && (originalMainSource is not { } cleaningSource ||
                Enumerable.Range(0,itemCount).Count(item=>cleaningCohorts[item])!=3 ||
                !MailCleaningCohortParentsSelected(mailAccounts,cleaningSource)))
            {
                // A missing/over-capacity/invalid sibling refuses this entire
                // three-table family. No validated prefix can become a plan.
                for(var item=0;item<itemCount;item++) if(cleaningCohorts[item])
                { cleaningCohorts[item]=false;var reason=ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
                  holds|=reason;observations[item]=observations[item] with {Applicability=ProfileTransferRestoreItemApplicability.Refused,
                      Holds=observations[item].Holds|reason}; }
            }
            var quarantines = 0;
            for (var item = 0; item < itemCount; item++)
                if ((observations[item].Holds & (ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptyCarrier |
                    ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily)) != 0) quarantines++;
            if (checked(quarantines + (assetCohortSelected ? mailAssetRecordCount : 0)) > MaximumMailAssetWriterSlots)
                holds |= ProfileTransferRestoreApplicabilityHold.MailAssetWriterCapacityExceeded;
            mappedRows=checked(mappedRows+Enumerable.Range(0,itemCount).Where(item=>futureRouting[item] &&
                observations[item].TableName==MailFutureRoutingLedgerStorageFormat.ActivationTable).Sum(item=>tables[item]?.ObservedRows??0));
            mappedRows=checked(mappedRows+Enumerable.Range(0,itemCount).Where(item=>cleaningCohorts[item] &&
                observations[item].TableName==MailCleaningCohortStorageFormat.CohortsTable).Sum(item=>tables[item]?.ObservedRows??0));
            if (mappedRows > ProfileLogicalSqlLimits.MaximumRows)
                holds |= ProfileTransferRestoreApplicabilityHold.ConfiguredMappingCapacityExceeded;
            if (parentCount > MaximumPeerImportParentBindings)
                holds |= ProfileTransferRestoreApplicabilityHold.PeerParentCapacityExceeded;
            ConfiguredImportPlan Finish(PeerImportPlan? peer)
            {
                token.ThrowIfCancellationRequested();
                RequireSettledRetainedValidation();
                var observation = new ProfileTransferRestoreApplicabilityObservation(manifest.Source.DatabaseEpoch,
                    summary.Format, summary.ObservationSchema, Array.AsReadOnly(observations), holds)
                    { IncludesInertHistoricalHeaders = observations.Any(value => value.Applicability == ProfileTransferRestoreItemApplicability.CandidateInertHistoricalHeaders && value.ObservedRows != 0), IncludesJournalEntries = journalRows != 0, IncludesLocalCalendarRoots = calendarRootRows != 0,
                        IncludesLocalContacts = contactRootRows != 0,
                        IncludesLocalMailAccounts = mailAccountRows != 0, IncludesLocalMailFolders = mailFolderRows != 0,
                        IncludesLocalStructuredMailMessages = mailMessageRows != 0,
                        IncludesSavedMailSubscriptions = mailSubscriptionRows != 0,
                        IncludesLocalMailAssets = mailAssetRecordCount != 0 || mailAssetCapacityExceeded,
                        IncludesLegacyMainSqlSource = legacy,
                        IncludesLocalTaskWriterPrerequisite = Enumerable.Range(0, itemCount).Any(item => LocalTaskCarrierEligible(item, out _)),
                        IncludesAppearanceWriterPrerequisite = Enumerable.Range(0, itemCount).Any(LocalAppearanceEligible) };
                var result = new ConfiguredImportPlan(this, observation,
                    !legacy && holds == ProfileTransferRestoreApplicabilityHold.None && journalRows == 0 && calendarRootRows == 0 && contactRootRows == 0 && mailAccountRows == 0 && mailFolderRows == 0 && mailMessageRows == 0 && mailSubscriptionRows == 0 && !futureRouting.Any(value=>value) && !cleaningCohorts.Any(value=>value) ? peer : null, peer);
                configuredImportPlan = result; return result;
            }
            const ProfileTransferRestoreApplicabilityHold quarantineOnly =
                ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptyCarrier |
                ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily;
            if ((holds & ~quarantineOnly) != ProfileTransferRestoreApplicabilityHold.None) return Finish(null);
            long taskSourcePeak = 0;
            for (var item = 0; item < itemCount; item++)
                if (LocalTaskCarrierEligible(item, out _)) taskSourcePeak = checked(taskSourcePeak + TaskModelPeakOwnedBytes(item));
            // The second original Task reader peak is held alongside SQL and
            // target receiver credit before any target factory. Its per-row
            // return never refunds this complete original plan admission.
            var appearancePeak = appearanceItem >= 0 && LocalAppearanceEligible(appearanceItem) ? appearanceSourcePeak : 0;
            // Additional arrays/views retain references to the genuine frozen
            // record/use models, rather than copying metadata or creating a
            // second source decoder. Include the one record borrower and its
            // request/completion/continuation controls before any callback.
            var charge = checked(SqlModelPeakOwnedBytes() + taskSourcePeak + appearancePeak + itemCount * 512L +
                parentCount * 2048L + MaximumMailRestoreRoots * 64L + 65536 + 1024 +
                (!assetCohortSelected ? 0 : 16384L + mailAssetRecordCount * 32L + mailAssetUseCount * 32L));
            AdmitMemory(charge); peerImportMemory = charge;
            var entries = new PeerImportEntry[itemCount]; var order = new int[itemCount];
            var parents = new ProfileTransferCapturePeerMembershipWitness[checked((int)parentCount)];
            var plaintext = new Dictionary<string, bool>(parents.Length, StringComparer.Ordinal);
            for (var item = 0; item < itemCount; item++)
            { entries[item] = new(tables[item], kinds[item], structural[item], journal[item], calendar[item], contacts[item], mailAccounts[item], mailFolders[item], mailMessages[item],
                    (observations[item].Holds & (ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptyCarrier |
                        ProfileTransferRestoreApplicabilityHold.UnsupportedNonemptySqlFamily)) != 0, observations[item].SourceCatalog);
                entries[item].HistoricalSessions = observations[item].Holds == ProfileTransferRestoreApplicabilityHold.None && observations[item].TableName == "imap_history_sessions" && ImapHistoryLedgerPolicy.IsSourceCatalog(observations[item].SourceCatalog);
                entries[item].HistoricalIntervals = observations[item].Holds == ProfileTransferRestoreApplicabilityHold.None && observations[item].TableName == "imap_history_intervals" && ImapHistoryLedgerPolicy.IsSourceCatalog(observations[item].SourceCatalog);
                entries[item].MailSubscriptions = observations[item].Holds == ProfileTransferRestoreApplicabilityHold.None &&
                    observations[item].Applicability == ProfileTransferRestoreItemApplicability.CandidateSavedMailSubscriptions;
                entries[item].FutureRoutingActivation=futureRouting[item] && observations[item].TableName==MailFutureRoutingLedgerStorageFormat.ActivationTable;
                entries[item].FutureRoutingWork=futureRouting[item] && observations[item].TableName==MailFutureRoutingLedgerStorageFormat.WorkTable;
                entries[item].FutureRoutingReceiverAdmitted=futureRoutingReceiverBytes![item];
                entries[item].CleaningCohortParents=cleaningCohorts[item] && observations[item].TableName==MailCleaningCohortStorageFormat.CohortsTable;
                entries[item].CleaningCohortMembers=cleaningCohorts[item] && observations[item].TableName==MailCleaningCohortStorageFormat.MembersTable;
                entries[item].CleaningCohortBatches=cleaningCohorts[item] && observations[item].TableName==MailCleaningCohortStorageFormat.BatchesTable;
                entries[item].CleaningCohortReceiverAdmitted=cleaningCohortReceiverBytes?[item]??0;
                entries[item].MailChildren = mailChildren[item]; entries[item].MailAssetPack = mailAssetPacks[item];
                entries[item].CalendarReceiverAdmitted = calendarReceiverBytes![item];
                entries[item].ContactReceiverAdmitted = contactReceiverBytes![item];
                entries[item].MailReceiverAdmitted = mailReceiverBytes![item];
                if (entries[item].Quarantine)
                { entries[item].TaskCarrier = CreateTaskRestoreCarrier(item);
                    entries[item].AppearanceCarrier = CreateAppearanceRestoreCarrier(item); }
                order[item] = item; }
            void NotePeerRefusal(ProfileTransferCapturePeerMembershipWitness witness, ProfileTransferRestoreApplicabilityHold reason)
            {
                // Resolve only this same already authenticated group binding.
                // No fresh provider lookup or saved-ID rebinding can issue it.
                holds |= reason;
                for (var item = 0; item < itemCount; item++)
                    if (tables[item]?.SourceId == witness.SourceId && tables[item]?.PayloadGroup == witness.PayloadGroup)
                    { var old = observations[item];
                        if ((old.Holds & reason) == 0) observations[item] = old with
                            { Applicability = ProfileTransferRestoreItemApplicability.Refused, Holds = old.Holds | reason };
                        return; }
                throw Invalid();
            }
            // Parent witnesses already passed the deferred unique-parent phase.
            // Resolve the complete bounded parent mapping before consuming rows,
            // regardless of the manifest's original item ordering.
            ProfileTransferCapturePeerMembershipWitness? store = null; var parent = 0; var activeAccounts = 0;
            for (long slot = 0; slot < sqlRelationRecords; slot++)
            {
                token.ThrowIfCancellationRequested();
                if (await ReadSyntaxSlotAsync(sqlRelationsFile!, slot, sqlRelationControl!).ConfigureAwait(false)
                    is not ProfileTransferCapturePeerMembershipWitness witness || witness.SourceId != peerSource) continue;
                if (witness.Kind == ProfileTransferCapturePeerKind.Store)
                { if (store is not null) throw Invalid(); store = witness; }
                else if (witness.Kind is ProfileTransferCapturePeerKind.Account or ProfileTransferCapturePeerKind.Conversation)
                {
                    if (parent == parents.Length) throw Invalid(); parents[parent++] = witness;
                    if (witness.Kind == ProfileTransferCapturePeerKind.Account && !witness.Removed &&
                        ++activeAccounts > LocalPeerChatInput.MaximumAccounts)
                        NotePeerRefusal(witness, ProfileTransferRestoreApplicabilityHold.PeerAccountCapacityExceeded);
                    if (witness.Kind == ProfileTransferCapturePeerKind.Conversation)
                    {
                        var encryption = await ReadPeerImportFieldAsync(witness, "encryption_state").ConfigureAwait(false);
                        if (encryption.Kind != (byte)ProfileTransferSqlValueKind.Integer || encryption.Number is < 0 or > 2 ||
                            !plaintext.TryAdd(witness.OriginalId, encryption.Number == 1)) throw Invalid();
                    }
                }
            }
            if (parent != parents.Length) throw Invalid();
            if (legacy ? store is not null || parent != 0 :
                store is null || store.OriginalId != manifest.Source.DatabaseEpoch || store.Removed)
                holds |= ProfileTransferRestoreApplicabilityHold.PeerStoreUnavailable;
            // Unsupported encrypted/unknown-content carriers refuse BEFORE a
            // target transaction or one-shot consumption. Reuse the actual
            // validated field tape; no second TPST decoder or provider lookup.
            for (long slot = 0; slot < sqlRelationRecords; slot++)
            {
                token.ThrowIfCancellationRequested();
                if (await ReadSyntaxSlotAsync(sqlRelationsFile!, slot, sqlRelationControl!).ConfigureAwait(false)
                    is not ProfileTransferCapturePeerMembershipWitness witness || witness.SourceId != peerSource ||
                    witness.Kind != ProfileTransferCapturePeerKind.Message) continue;
                var kind = await ReadPeerImportFieldAsync(witness, "content_kind").ConfigureAwait(false);
                var content = await ReadPeerImportFieldAsync(witness, "content").ConfigureAwait(false);
                if (kind.Kind != (byte)ProfileTransferSqlValueKind.Integer || kind.Number is < 0 or > 3 ||
                    content.Kind != (byte)ProfileTransferSqlValueKind.Text ||
                    content.TextBytes != 0 && (kind.Number != 0 || witness.ParentId is null ||
                        !plaintext.TryGetValue(witness.ParentId, out var allowed) || !allowed))
                    NotePeerRefusal(witness, ProfileTransferRestoreApplicabilityHold.PeerContentNeedsUnsupportedCrypto);
            }
            if ((holds & ~quarantineOnly) != ProfileTransferRestoreApplicabilityHold.None) return Finish(null);
            static int ImportOrder(PeerImportEntry entry) => entry.StructuralMigration ? 0 :
                entry.Kind is { } kind ? (int)kind : entry.JournalEntries ? 5 : entry.CalendarRoots ? 6 :
                entry.LocalContacts ? 7 : entry.MailAccounts ? 8 : entry.MailFolders ? 9 : entry.MailAssetPack ? 10 :
                    entry.MailMessages ? 11 : entry.MailChildren ? 12 : entry.HistoricalSessions ? 13 : entry.HistoricalIntervals ? 14 : entry.MailSubscriptions ? 15 : entry.FutureRoutingActivation ? 16 : entry.FutureRoutingWork ? 17 : entry.CleaningCohortParents ? 18 : entry.CleaningCohortMembers ? 19 : entry.CleaningCohortBatches ? 20 : 21;
            Array.Sort(order, (left, right) =>
            {
                var comparison = ImportOrder(entries[left]).CompareTo(ImportOrder(entries[right]));
                return comparison != 0 ? comparison : left.CompareTo(right);
            });
            if (order[0] != migrationItem) throw Invalid();
            var selectedMailRoots = new MailRestoreRoot[checked((int)(mailAccountRows + mailFolderRows + mailMessageRows))]; var selectedMailCount = 0;
            for (var index = 0; index < mailRootCount; index++)
                if (mailRoots![index] is { } root && (root.Account is not null ? mailAccounts[root.Item] : root.Folder is not null ? mailFolders[root.Item] : mailMessages[root.Item]))
                    selectedMailRoots[selectedMailCount++] = root;
            if (selectedMailCount != selectedMailRoots.Length) throw Invalid();
            var selectedAssets = new MailAssetRecord[assetCohortSelected ? mailAssetRecordCount : 0];
            var selectedUses = new MailAssetUse[assetCohortSelected ? mailAssetUseCount : 0];
            for (var index = 0; index < selectedAssets.Length; index++) selectedAssets[index] = mailAssetRecords![index]!;
            for (var index = 0; index < selectedUses.Length; index++) selectedUses[index] = mailAssetUses![index]!;
            var peerPlan = new PeerImportPlan(this, order, entries, parents, store, plaintext, sourceCatalog, selectedMailRoots,
                legacySource, selectedAssets, selectedUses);
            peerImportPlan = peerPlan; return Finish(peerPlan);
        }
        catch (Exception error) { ConsumptionBody(error); throw; }
        finally
        {
            try { current.Value = prior; parentInputFrame = null; }
            catch (Exception error)
            {
                Retirement(error);
                if (FirstBodyFailure is { } first) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                throw;
            }
        }
    }
    private Task<SqlWitness> ReadPeerImportFieldAsync(ProfileTransferCapturePeerMembershipWitness witness, string field)
    {
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(witness.KnownTableId, witness.SourceCatalog).Policy;
        var locator = new ProfileTransferCaptureLocator(witness.SourceId, ProfileTransferCaptureCarrier.Sql,
            witness.PayloadGroup, witness.RowOrdinal, 0, 0, ProfileTransferDocumentRole.Current, 0);
        return LocateSqlWitnessAsync(locator, SqlFieldIndex(policy, field));
    }
    private void RequirePeerImportPlan(PeerImportPlan exact)
    {
        if (!ReferenceEquals(peerImportPlan, exact) || !exact.IssuedBy(this) ||
            !(peerImportPreparation?.IsCompletedSuccessfully == true ||
                configuredImportPreparation?.IsCompletedSuccessfully == true &&
                ReferenceEquals(configuredImportPlan?.DurablePlan, exact)) ||
            (exact.IsLegacyLocalMainSql ? !ReferenceEquals(exact.MainSource, mainSqlSourceBinding) ||
                !sqlBindingsComplete || !sqlCurrentRelationsComplete || exact.SourceEpoch != mainSqlSourceBinding!.SourceEpoch :
                !peerMembershipComplete || exact.Store is null) || retired ||
            resourcesClose is not null) throw Invalid();
    }
    private async Task<ProfileTransferCapturePeerMembershipWitness?> BorrowCurrentImportRowAsync(
        OwnedConsumptionItem actualItem, PeerImportPlan exact, ProfileTransferSqlArchiveRow actualRow,
        CancellationToken token)
    {
        RequirePeerImportPlan(exact);
        if (consumption is not { } actual) throw Invalid();
        RequireOwnedConsumptionBorrow(actual, actualItem);
        if (!ReferenceEquals(currentConsumedSqlRow, actualRow)) throw Invalid();
        var entry = exact.Entry(currentItem); var table = entry.Table ?? throw Invalid();
        if ((!entry.StructuralMigration && !entry.JournalEntries && !entry.CalendarRoots && !entry.LocalContacts && !entry.MailAccounts && !entry.MailFolders && !entry.MailMessages && !entry.MailChildren && !entry.HistoricalSessions && !entry.HistoricalIntervals && !entry.MailSubscriptions && !entry.FutureRoutingActivation && !entry.FutureRoutingWork && !entry.CleaningCohortParents && !entry.CleaningCohortMembers && !entry.CleaningCohortBatches && entry.Kind is null) || actualRow.SourceRowOrdinal != entry.RowsClaimed ||
            actualRow.TableName != sqlHeader?.TableName || actualRow.SourceCatalog != sqlHeader.SourceCatalog ||
            actualRow.SourceSchemaSha256 != table.SchemaSha256) throw Invalid();
        if (entry.StructuralMigration)
        {
            if (actualRow.TableName != "schema_migrations" || actualRow.SourceCatalog != exact.SourceCatalog ||
                table.SourceId != exact.SourceId) throw Invalid();
            entry.RowsClaimed++; return null; // No fabricated peer-lifetime witness.
        }
        if (entry.HistoricalSessions || entry.HistoricalIntervals)
        {
            if (actualRow.TableName != (entry.HistoricalSessions ? "imap_history_sessions" : "imap_history_intervals") ||
                !ImapHistoryLedgerPolicy.IsSourceCatalog(actualRow.SourceCatalog) || actualRow.SourceCatalog != exact.SourceCatalog || table.SourceId != exact.SourceId) throw Invalid();
            entry.RowsClaimed++; return null; // Historical data only, no account/source lifetime witness.
        }
        if(entry.CleaningCohortParents || entry.CleaningCohortMembers || entry.CleaningCohortBatches)
        {
            if(!MailCleaningCohortRestorePolicy.IsSourceCatalog(actualRow.SourceCatalog) ||
                !MailCleaningCohortRestorePolicy.IsSourceCatalog(exact.SourceCatalog) || actualRow.SourceCatalog!=exact.SourceCatalog ||
                table.SourceId!=exact.SourceId || actualRow.SourceRowId is not null ||
                actualRow.TableName!=(entry.CleaningCohortParents ? MailCleaningCohortStorageFormat.CohortsTable :
                    entry.CleaningCohortMembers ? MailCleaningCohortStorageFormat.MembersTable : MailCleaningCohortStorageFormat.BatchesTable)) throw Invalid();
            RequireCleaningSourceRowContext(actualRow);
            entry.RowsClaimed++;return null;
        }
        if(entry.FutureRoutingActivation || entry.FutureRoutingWork)
        {
            if(!MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(actualRow.SourceCatalog) || !MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(exact.SourceCatalog) || actualRow.SourceCatalog!=exact.SourceCatalog || table.SourceId!=exact.SourceId ||
                actualRow.SourceRowId is not null || actualRow.TableName!=(entry.FutureRoutingActivation ?
                    MailFutureRoutingLedgerStorageFormat.ActivationTable:MailFutureRoutingLedgerStorageFormat.WorkTable)) throw Invalid();
            entry.RowsClaimed++;return null;
        }
        if (entry.JournalEntries || entry.CalendarRoots || entry.LocalContacts || entry.MailAccounts || entry.MailFolders || entry.MailMessages || entry.MailChildren || entry.MailSubscriptions)
        {
            if (actualRow.TableName != (entry.MailAccounts ? "accounts" : entry.MailFolders ? "folders" : entry.MailMessages ? "messages" :
                    entry.MailChildren ? sqlHeader!.TableName : entry.MailSubscriptions ? MailSubscriptionCatalogueStorageFormat.TableName : entry.LocalContacts ? "contacts" : entry.CalendarRoots ? "calendar_events" : "journal_entries") ||
                entry.MailChildren && actualRow.TableName is not ("attachments" or "mime_parts") || actualRow.SourceCatalog != exact.SourceCatalog ||
                table.SourceId != exact.SourceId) throw Invalid();
            entry.RowsClaimed++; return null; // Actual Journal/Calendar/Contact content; no invented source-lifetime witness.
        }
        while (entry.NextWitnessSlot < sqlRelationRecords)
        {
            token.ThrowIfCancellationRequested();
            var slot = entry.NextWitnessSlot++;
            if (await ReadSyntaxSlotAsync(sqlRelationsFile!, slot, sqlRelationControl!).ConfigureAwait(false)
                is not ProfileTransferCapturePeerMembershipWitness witness || witness.SourceId != table.SourceId ||
                witness.Kind != entry.Kind) continue;
            if (witness.RowOrdinal != actualRow.SourceRowOrdinal || witness.PageOrdinal != actualRow.SourcePageOrdinal ||
                witness.SourceRowId != actualRow.SourceRowId || witness.SourceCatalog != actualRow.SourceCatalog ||
                witness.PayloadGroup != table.PayloadGroup || witness.SourceTableOrdinal != table.SourceTableOrdinal ||
                witness.KnownTableId != table.KnownTableId) throw Invalid();
            entry.RowsClaimed++; return witness;
        }
        throw Invalid();
    }
    private PeerImportEntry RequireCurrentImportRow(OwnedConsumptionItem actualItem,
        PeerImportPlan exact, ProfileTransferSqlArchiveRow actualRow)
    {
        RequirePeerImportPlan(exact);
        if (consumption is not { } actual) throw Invalid();
        RequireOwnedConsumptionBorrow(actual, actualItem);
        var entry = exact.Entry(currentItem); var table = entry.Table ?? throw Invalid();
        if (!ReferenceEquals(currentConsumedSqlRow, actualRow) || entry.RowsClaimed != actualRow.SourceRowOrdinal + 1 ||
            actualRow.TableName != sqlHeader?.TableName || actualRow.SourceCatalog != sqlHeader.SourceCatalog ||
            actualRow.SourceSchemaSha256 != table.SchemaSha256 || table.SourceId != exact.SourceId)
            throw Invalid();
        return entry;
    }
    private static int PeerSlot(ushort source, ProfileTransferCapturePeerKind kind) =>
        checked(4 * source + (int)kind - 1);
    private void AllocatePeerMembershipControls()
    {
        peerExpectedRows = new long[4 * ProfileTransferCaptureArchiveCodec.MaximumSources];
        Array.Fill(peerExpectedRows, -1L);
        peerObservedRows = new long[4 * ProfileTransferCaptureArchiveCodec.MaximumSources];
    }
    private async Task ValidatePeerMembershipRowsAsync(CancellationToken token)
    {
        if (ProfileTransferCaptureArchiveCodec.InheritedSyntaxSchema(manifest.Items[observationItem].PayloadSchemaVersion) is not (5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16)) return;
        // These counts come from the authenticated observed table roster and
        // actual successfully parsed TPST rows, not a supplied membership DTO.
        for (long ordinal = 0; ordinal < sqlTableRecords; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            var table = await ReadSqlTableObservationAsync(ordinal).ConfigureAwait(false);
            var outcome = await ReadSqlOutcomeAsync(table.SourceId).ConfigureAwait(false);
            if (outcome.ObservedCatalog is not { } catalog) throw Invalid();
            var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(table.KnownTableId, catalog).Policy;
            if (ProfileTransferSqlCarrierPolicy.CapturedPeerKind(policy.Name) is not { } kind) continue;
            var slot = PeerSlot(table.SourceId, kind);
            if (peerExpectedRows![slot] != -1 || table.PayloadGroup == 0 ||
                outcome.OriginalReadState != (byte)ProfileLogicalSqlReadState.Complete ||
                outcome.Commit != ProfileTransferCaptureCommit.OriginalCommitKnown ||
                outcome.FirstFailurePresence != ProfileTransferDocumentExcludedPresence.Absent ||
                outcome.RetirementFailureCount != 0 || table.DeliveredRows != table.ObservedRows)
                throw Invalid();
            peerExpectedRows[slot] = table.ObservedRows;
        }
        for (long ordinal = 0; ordinal < sqlRelationRecords; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            var record = await ReadSyntaxSlotAsync(sqlRelationsFile!, ordinal, sqlRelationControl!).ConfigureAwait(false);
            if (record is not ProfileTransferCapturePeerMembershipWitness peer) continue;
            if (peer.WitnessOrdinal != peerWitnessesValidated) throw Invalid();
            await ValidatePeerMembershipRowAsync(peer).ConfigureAwait(false);
            peerWitnessesValidated = checked(peerWitnessesValidated + 1);
        }
        if (observationSummary?.Counts.PeerMembershipWitnesses != peerWitnessesValidated) throw Invalid();
        for (ushort source = 0; source < ProfileTransferCaptureArchiveCodec.MaximumSources; source++)
        {
            var first = PeerSlot(source, ProfileTransferCapturePeerKind.Store);
            var hasPeer = peerExpectedRows![first] >= 0;
            for (var kind = 0; kind < 4; kind++)
            {
                var expected = peerExpectedRows[first + kind]; var observed = peerObservedRows![first + kind];
                if (hasPeer ? expected < 0 || expected != observed : expected != -1 || observed != 0) throw Invalid();
            }
            if (hasPeer && (peerExpectedRows[first] > 1 ||
                peerExpectedRows[first] == 0 && (peerExpectedRows[first + 1] != 0 ||
                    peerExpectedRows[first + 2] != 0 || peerExpectedRows[first + 3] != 0))) throw Invalid();
        }
        // Parent/unique-ID checks still own the terminal evidence decision.
    }
    private async Task ValidatePeerMembershipRowAsync(ProfileTransferCapturePeerMembershipWitness peer)
    {
        var slot = PeerSlot(peer.SourceId, peer.Kind);
        if (peerExpectedRows![slot] < 0 || peer.RowOrdinal != peerObservedRows![slot] ||
            peer.RowOrdinal >= peerExpectedRows[slot]) throw Invalid();
        var group = await ReadGroupAsync(peer.PayloadGroup).ConfigureAwait(false);
        var item = ManifestIndex(group.ManifestItemId);
        if (group.SourceId != peer.SourceId || group.GroupKind != ProfileTransferCaptureGroupKind.LogicalPayload ||
            sqlTableSlots![item] < 0) throw Invalid();
        var occurrence = RequireSqlPayloadRole(group);
        var table = await ReadSqlTableObservationAsync(sqlTableSlots[item]).ConfigureAwait(false);
        if (table.SourceId != peer.SourceId || table.KnownTableId != peer.KnownTableId ||
            table.SourceTableOrdinal != peer.SourceTableOrdinal || table.PayloadGroup != peer.PayloadGroup) throw Invalid();
        var outcome = await ReadSqlOutcomeAsync(peer.SourceId).ConfigureAwait(false);
        if (outcome.ObservedCatalog != peer.SourceCatalog) throw Invalid();
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(peer.KnownTableId, peer.SourceCatalog).Policy;
        var location = new ProfileTransferCaptureLocator(peer.SourceId, ProfileTransferCaptureCarrier.Sql,
            peer.PayloadGroup, peer.RowOrdinal, 0, 0, group.SourceRole, occurrence);
        var marker = await LocateSqlWitnessAsync(location, -1).ConfigureAwait(false);
        if (marker.Known != peer.KnownTableId || marker.Page != peer.PageOrdinal || marker.RowId != peer.SourceRowId ||
            marker.Catalog != peer.SourceCatalog || marker.Item != item) throw Invalid();
        async Task<SqlWitness> Field(string name) => await LocateSqlWitnessAsync(location,
            SqlFieldIndex(policy, name)).ConfigureAwait(false);
        if (peer.Kind == ProfileTransferCapturePeerKind.Store)
        {
            var singleton = await Field("id").ConfigureAwait(false);
            var sourceNamespace = await Field("namespace").ConfigureAwait(false);
            if (singleton.Kind != (byte)ProfileTransferSqlValueKind.Integer || singleton.Number != 1 ||
                group.SourceRole == ProfileTransferDocumentRole.Current && peer.OriginalId != manifest.Source.DatabaseEpoch ||
                sourceNamespace.Kind != (byte)ProfileTransferSqlValueKind.DetailsOmitted ||
                sourceNamespace.Presence != (byte)ProfileTransferSqlPresence.Present) throw Invalid();
        }
        else
        {
            var id = await Field("id").ConfigureAwait(false);
            await RequirePeerTextAsync(id, peer.OriginalId).ConfigureAwait(false);
            var incarnation = await Field("incarnation").ConfigureAwait(false);
            if (incarnation.Kind != (byte)ProfileTransferSqlValueKind.DetailsOmitted ||
                incarnation.Presence != (byte)ProfileTransferSqlPresence.Present) throw Invalid();
            var removal = await Field("removed_at_utc").ConfigureAwait(false);
            if (peer.Removed ? removal.Kind != (byte)ProfileTransferSqlValueKind.Text || removal.TextBytes == 0 :
                removal.Kind != (byte)ProfileTransferSqlValueKind.Null) throw Invalid();
            // Only exact original IDs define parent membership. Provider IDs,
            // titles, ordinal proximity and hashes are never fallback matches.
            if (peer.Kind == ProfileTransferCapturePeerKind.Account)
                await AppendPeerJoinAsync(new(id.Offset, -1, 20, 0)).ConfigureAwait(false);
            else if (peer.Kind == ProfileTransferCapturePeerKind.Conversation)
            {
                var parent = await Field("account_id").ConfigureAwait(false);
                await RequirePeerTextAsync(parent, peer.ParentId!).ConfigureAwait(false);
                await AppendPeerJoinAsync(new(parent.Offset, -1, 20, 1)).ConfigureAwait(false);
                await AppendPeerJoinAsync(new(id.Offset, -1, 21, 0)).ConfigureAwait(false);
            }
            else
            {
                var parent = await Field("conversation_id").ConfigureAwait(false);
                await RequirePeerTextAsync(parent, peer.ParentId!).ConfigureAwait(false);
                await AppendPeerJoinAsync(new(parent.Offset, -1, 21, 1)).ConfigureAwait(false);
                await AppendPeerJoinAsync(new(id.Offset, -1, 22, 0)).ConfigureAwait(false);
            }
        }
        peerObservedRows![slot] = checked(peerObservedRows[slot] + 1);
    }
    private async Task RequirePeerTextAsync(SqlWitness field, string exact)
    {
        if (field.Kind != (byte)ProfileTransferSqlValueKind.Text || field.TextBytes != 64 || exact.Length != 32) throw Invalid();
        await sqlValuesFile!.ReadAsync(field.TextOffset, sqlTextLeft!.AsMemory(0, 64)).ConfigureAwait(false);
        for (var index = 0; index < exact.Length; index++)
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(sqlTextLeft.AsSpan(2 * index, 2)) != exact[index]) throw Invalid();
    }
    private long PeerJoinOffset(long ordinal) => checked(sqlRelationRecords * SlotBytes +
        (sqlJoinCount + sqlClaimCount + ordinal) * IndexBytes);
    private async Task AppendPeerJoinAsync(SqlJoin join)
    {
        PutSqlJoin(join, indexControl!);
        await sqlRelationsFile!.WriteAsync(PeerJoinOffset(peerJoinCount), indexControl!).ConfigureAwait(false);
        peerJoinCount = checked(peerJoinCount + 1);
    }
    private async Task ValidatePeerMembershipParentsAsync(CancellationToken token)
    {
        if (ProfileTransferCaptureArchiveCodec.InheritedSyntaxSchema(manifest.Items[observationItem].PayloadSchemaVersion) is not (5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16)) return;
        // Reuse the original externally sorted bounded index. Both actual
        // input/payload traversals and the row-coordinate comparisons settled
        // before these two physical files are reused, including late cleanup.
        for (var pass = 20; pass <= 22; pass++)
        {
            long count = 0;
            for (long ordinal = 0; ordinal < peerJoinCount; ordinal++)
            {
                token.ThrowIfCancellationRequested();
                await sqlRelationsFile!.ReadAsync(PeerJoinOffset(ordinal), indexControl!).ConfigureAwait(false);
                if (SqlJoinFrom(indexControl!).Pass != pass) continue;
                await indexA!.WriteAsync(checked(count++ * IndexBytes), indexControl!).ConfigureAwait(false);
            }
            var sorted = await SortSqlIndexAsync(count, 1, token).ConfigureAwait(false);
            SqlJoin? previous = null; long parents = 0, children = 0;
            void FinishGroup()
            {
                if (parents > 1 || children != 0 && parents != 1) throw Invalid();
                parents = children = 0;
            }
            for (long ordinal = 0; ordinal < count; ordinal++)
            {
                token.ThrowIfCancellationRequested();
                await sorted.ReadAsync(checked(ordinal * IndexBytes), indexRight!).ConfigureAwait(false);
                var next = SqlJoinFrom(indexRight!);
                if (previous is { } before)
                {
                    PutSqlJoin(before, indexLeft!);
                    if (await CompareSqlIndexAsync(indexLeft!, indexRight!, 1).ConfigureAwait(false) != 0) FinishGroup();
                }
                if (next.Role == 0) parents++; else if (next.Role == 1 && pass != 22) children++; else throw Invalid();
                previous = next;
            }
            if (previous is not null) FinishGroup();
        }
        peerMembershipComplete = true;
        // This is archival membership only. Existing original import/whole
        // coverage/Chat restore-policy holds and unavailable links stay intact.
    }
    private void RetirePeerMembershipControls()
    {
        if (peerExpectedRows is not null) Array.Clear(peerExpectedRows);
        if (peerObservedRows is not null) Array.Clear(peerObservedRows);
        peerExpectedRows = peerObservedRows = null;
        mainSqlDeclaration = null; mainSqlSourceBinding = null; mainSqlDeclarationCount = 0;
    }
}
