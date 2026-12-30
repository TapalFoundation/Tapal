using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private PrivateFile? sqlFactsFile;
    private byte[]? sqlControl;
    private long[]? sqlTableSlots, sqlOutcomeSlots;
    private ushort[]? sqlTableCounts;
    private long sqlFactRecords, sqlTableRecords, sqlTablesValidated, sqlRowsValidated;
    private bool sqlBindingsComplete = true;
    internal bool RequiresPeerChatRestorePolicy =>
        (holds & ProfileTransferRestoreInputHold.PeerChatRestorePolicyRequired) != 0;

    private void RetainPeerChatRestorePolicyHold(int actualCatalog)
    {
        // Only the original authenticated typed SQL observation/header can
        // retain this hold. Copied local identities are never reconnect rights.
        if (actualCatalog is 100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110) holds |= ProfileTransferRestoreInputHold.PeerChatRestorePolicyRequired;
    }
    private ProfileTransferSqlTableArchiveCodec.Reader? sqlReader;
    private ProfileTransferQueuedProjection? sqlProjection;
    private Task? sqlReadTask, sqlProjectionClose, sqlConsumeTask;
    private ProfileTransferSqlArchiveRow? currentConsumedSqlRow;
    private ProfileTransferSqlTableArchiveRecord? sqlRecord;
    private ProfileTransferSqlTableArchiveHeader? sqlHeader;
    private long sqlMemoryCharge;

    private void AllocateSqlControls(int count)
    {
        // The per-item long index and fixed bounded source/control payloads are
        // preadmitted by the genuine Session's initial memory policy.
        sqlTableSlots = new long[count]; Array.Fill(sqlTableSlots, -1L);
        sqlOutcomeSlots = new long[ProfileTransferCaptureArchiveCodec.MaximumSources];
        Array.Fill(sqlOutcomeSlots, -1L);
        sqlTableCounts = new ushort[ProfileTransferCaptureArchiveCodec.MaximumSources];
        sqlControl = new byte[SlotBytes];
        AllocateCalendarEligibility(count);
        AllocateContactEligibility(count); AllocateMailEligibility(count); AllocateFutureRoutingEligibility(count); AllocateMailCleaningCohortEligibility(count);
    }
    private async Task CaptureSqlTableAsync(ProfileTransferCaptureTableObservation value, int schema)
    {
        if (families![value.SourceId] != (byte)ProfileTransferCaptureSourceFamily.MailSql ||
            value.SourceTableOrdinal != sqlTableCounts![value.SourceId] ||
            sqlTableCounts[value.SourceId] >= ProfileTransferCaptureArchiveCodec.MaximumSourceTablesForSchema(schema)) throw Invalid();
        var slot = sqlFactRecords;
        await WriteSyntaxSlotAsync(sqlFactsFile!, slot, value, schema).ConfigureAwait(false);
        sqlFactRecords++; sqlTableRecords++; sqlTableCounts[value.SourceId]++;
        if (value.PayloadGroup == 0) return;
        var group = await ReadGroupAsync(value.PayloadGroup).ConfigureAwait(false);
        if (group.GroupKind == ProfileTransferCaptureGroupKind.RulesHistory)
        {
            // TPRA transformed Rules episodes are not TPST rows. Retain the
            // original table observation, without claiming its decoder/join.
            return;
        }
        if (group.GroupKind != ProfileTransferCaptureGroupKind.LogicalPayload || group.SourceId != value.SourceId ||
            group.Selector != ProfileTransferCaptureSelector.WholeItem || group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1)
            throw Invalid();
        var item = ManifestIndex(group.ManifestItemId);
        var inertQueuedArchive = manifest.UsesTrackedSendSyntax &&
            manifest.Items[item].Kind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive &&
            (value.SourceId == 0 && group.SourceRole == ProfileTransferDocumentRole.Current &&
                manifest.Items[item].PayloadSchemaVersion is 7 or 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable ||
             value.SourceId >= 8 && group.SourceRole == ProfileTransferDocumentRole.Historical &&
                manifest.Items[item].PayloadSchemaVersion is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable);
        if (manifest.Items[item].Kind != ProfileTransferPayloadKind.LogicalMailboxData && !inertQueuedArchive)
        { sqlBindingsComplete = false; return; }
        if (manifest.Items[item].PayloadSchemaVersion is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable) || sqlTableSlots![item] >= 0) throw Invalid();
        if (inertQueuedArchive)
        {
            // Decode historical fields under the original input owner, while
            // retaining the explicit absence of any runnable queue restore.
            sqlBindingsComplete = false;
            holds |= ProfileTransferRestoreInputHold.SqlCarrierRelationsNotImplemented;
        }
        sqlTableSlots[item] = slot;
    }
    private async Task CaptureSqlOutcomeAsync(ProfileTransferCaptureSourceOutcome value, int schema)
    {
        if (families![value.SourceId] != (byte)ProfileTransferCaptureSourceFamily.MailSql) return;
        if (value.StateFamily != ProfileTransferCaptureStateFamily.LogicalSql || sqlOutcomeSlots![value.SourceId] >= 0) throw Invalid();
        var slot = sqlFactRecords;
        await WriteSyntaxSlotAsync(sqlFactsFile!, slot, value, schema).ConfigureAwait(false);
        sqlFactRecords++; sqlOutcomeSlots[value.SourceId] = slot;
    }
    private async Task<ProfileTransferCaptureSourceOutcome> ReadSqlOutcomeAsync(ushort sourceId)
    {
        var ordinal = sqlOutcomeSlots![sourceId]; if (ordinal < 0) throw Invalid();
        var value = await ReadSyntaxSlotAsync(sqlFactsFile!, ordinal, sqlControl!).ConfigureAwait(false);
        return value is ProfileTransferCaptureSourceOutcome outcome && outcome.SourceId == sourceId ? outcome : throw Invalid();
    }
    private async Task<ProfileTransferCaptureTableObservation> ReadSqlTableObservationAsync(long ordinal)
    {
        if (ordinal < 0 || ordinal >= sqlTableRecords) throw Invalid();
        var value = await ReadSyntaxSlotAsync(sqlFactsFile!, ordinal, sqlControl!).ConfigureAwait(false);
        return value is ProfileTransferCaptureTableObservation table ? table : throw Invalid();
    }
    private async Task ValidateSqlObservationRosterAsync(CancellationToken token)
    {
        // Tables occupy the exact tape prefix; genuine source outcomes arrive
        // last in TPCA. One pass binds known IDs and actual compact ordinals.
        for (long ordinal = 0; ordinal < sqlTableRecords; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            var table = await ReadSqlTableObservationAsync(ordinal).ConfigureAwait(false);
            var outcome = await ReadSqlOutcomeAsync(table.SourceId).ConfigureAwait(false);
            if (outcome.ObservedCatalog is not { } catalog || !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog))
            { sqlBindingsComplete = false; holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage; continue; }
            RetainPeerChatRestorePolicyHold(catalog);
            var selected = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(table.KnownTableId, catalog);
            if (selected.SourceTableOrdinal != table.SourceTableOrdinal || selected.Policy.SchemaSha256 != table.SchemaSha256 ||
                selected.Policy.HasSourceRowId != table.HasRowId ||
                table.Classification != (selected.Policy.Derived ? ProfileLogicalSqlTableClass.DerivedCountOnly : ProfileLogicalSqlTableClass.Persisted)) throw Invalid();
            if (outcome.ObservedTextEncoding is { } encoding)
            { if (encoding != table.Encoding) throw Invalid(); }
            else { sqlBindingsComplete = false; holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage; }
            var rules = selected.Policy.Columns.Any(column => column.Disposition == ProfileTransferSqlDisposition.ExistingActualRulesProjection);
            if (table.PayloadGroup == 0 && !selected.Policy.Derived && !rules) sqlBindingsComplete = false;
        }
        var hasMailSource = false;
        for (ushort sourceId = 0; sourceId < ProfileTransferCaptureArchiveCodec.MaximumSources; sourceId++)
        {
            if (families![sourceId] != (byte)ProfileTransferCaptureSourceFamily.MailSql) continue;
            hasMailSource = true;
            var outcome = await ReadSqlOutcomeAsync(sourceId).ConfigureAwait(false);
            if (outcome.ObservedCatalog is not { } catalog || !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog))
            { sqlBindingsComplete = false; holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage; continue; }
            RetainPeerChatRestorePolicyHold(catalog);
            var selected = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(0, catalog);
            if (outcome.OriginalReadState == (byte)ProfileLogicalSqlReadState.Complete)
            { if (sqlTableCounts![sourceId] != selected.SelectedTableCount) throw Invalid(); }
            else { sqlBindingsComplete = false; holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage; }
        }
        if (!hasMailSource) sqlBindingsComplete = false;
    }
    private static long SqlModelPeakOwnedBytes()
    {
        // The existing serial projected-table loan admits its mutable decoder
        // arrays plus retained UTF16 field strings. Queue decoder provisional
        // nested arrays and immutable node/field copies have separate finite
        // destinations; no whole-table row model is retained.
        var columns = ProfileLogicalSqlLimits.MaximumColumns;
        var bytes = checked(ProfileTransferQueuedProjection.MaximumSqlRecordReadBytes +
            2L * ProfileTransferQueuedProjection.MaximumSqlRecordWireBytes + 64L * columns + 8192);
        var references = checked(3L * 4096 + 8L * columns + 128 +
            2L * (ProfileTransferQueuedPayloadPolicy.MaximumDepth + 1) * ProfileTransferQueuedPayloadPolicy.MaximumNodes +
            8L * ProfileTransferQueuedPayloadPolicy.MaximumNodes);
        var queuedModel = checked(64L * ProfileTransferQueuedPayloadPolicy.MaximumNodes);
        return checked(bytes + references * IntPtr.Size + queuedModel);
    }
    private void AdmitSqlModelPeak()
    {
        if (sqlMemoryCharge != 0 || sqlProjection is not null || sqlReader is not null) throw Invalid();
        sqlMemoryCharge = SqlModelPeakOwnedBytes();
        try { AdmitMemory(sqlMemoryCharge); }
        catch { sqlMemoryCharge = 0; throw; }
    }
    private void ReserveSqlProjection()
    {
        if (sqlProjection is not null || sqlProjectionClose is not null || sqlReadTask is not null || sqlRecord is not null || sqlConsumeTask is not null) throw Invalid();
        sqlProjection = ProfileTransferQueuedProjection.ForSqlRecordRead(Body, Retirement, Retirement);
    }
    private async Task ReadSqlTableAsync(int item, CancellationToken token,
        Func<ProfileTransferSqlArchiveRow, CancellationToken, Task>? currentRowConsumer = null)
    {
        if (currentRowConsumer is not null)
        {
            var plan = peerImportPlan ?? throw Invalid(); RequirePeerImportPlan(plan);
            var borrow = consumption?.CurrentBorrow ?? throw Invalid(); RequireOwnedConsumptionBorrow(consumption!, borrow);
            if (currentItem != item || plan.Entry(item).Table is null || peerImportMemory < SqlModelPeakOwnedBytes() ||
                sqlProjection is not null || sqlReader is not null || sqlMemoryCharge != 0) throw Invalid();
        }
        var input = payloadRead ?? throw Invalid(); input.Reset();
        var table = await ReadSqlTableObservationAsync(sqlTableSlots![item]).ConfigureAwait(false);
        var outcome = await ReadSqlOutcomeAsync(table.SourceId).ConfigureAwait(false);
        var group = await ReadGroupAsync(table.PayloadGroup).ConfigureAwait(false);
        if (group.ManifestItemId != manifest.Items[item].ItemId || group.SourceId != table.SourceId ||
            group.GroupKind != ProfileTransferCaptureGroupKind.LogicalPayload) throw Invalid();
        if (currentRowConsumer is null) AdmitSqlModelPeak();
        sqlReader = ProfileTransferSqlTableArchiveCodec.CreateReader();
        try
        {
            ReserveSqlProjection();
            Task<ProfileTransferSqlTableArchiveHeader>? headerRead = sqlReader.ReadHeaderAsync(sqlProjection!, input.ReadForPackAsync, token);
            sqlReadTask = headerRead; sqlHeader = await headerRead.ConfigureAwait(false);
            // The exact actual table header, not a requested writer-plan index,
            // supplies catalog. A missing original observation stays held.
            if (manifest.Items[item].PayloadSchemaVersion != ProfileTransferSqlTableArchiveCodec.PayloadSchemaForHeader(sqlHeader)) throw Invalid();
            var selected = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(table.KnownTableId, sqlHeader.SourceCatalog);
            if (selected.SourceTableOrdinal != table.SourceTableOrdinal || selected.Policy.Name != sqlHeader.TableName ||
                table.SchemaSha256 != sqlHeader.SourceSchemaSha256 || selected.Policy.HasSourceRowId != table.HasRowId ||
                table.Classification != ProfileLogicalSqlTableClass.Persisted ||
                outcome.ObservedCatalog is { } observedCatalog && observedCatalog != sqlHeader.SourceCatalog) throw Invalid();
            RetainPeerChatRestorePolicyHold(sqlHeader.SourceCatalog);
            if (outcome.ObservedCatalog is null) sqlBindingsComplete = false;
            if (currentRowConsumer is null)
            { BeginCalendarEligibility(item, sqlHeader); BeginContactEligibility(item, sqlHeader); BeginMailEligibility(item, sqlHeader); BeginFutureRoutingEligibility(item, sqlHeader); BeginMailCleaningCohortEligibility(item, sqlHeader); }
            await RetireSqlProjectionAsync().ConfigureAwait(false); headerRead = null;
            while (true)
            {
                token.ThrowIfCancellationRequested(); ReserveSqlProjection();
                Task<ProfileTransferSqlTableArchiveRecord>? recordRead = sqlReader.ReadNextAsync(sqlProjection!, input.ReadForPackAsync, token);
                sqlReadTask = recordRead; sqlRecord = await recordRead.ConfigureAwait(false);
                ProfileTransferSqlTableArchiveSummary? terminal = sqlRecord.Terminal;
                if (terminal is not null)
                {
                    ProfileTransferSqlTableObservation? original = terminal.SourceObservation;
                    if (terminal.Header != sqlHeader || terminal.EncodedBytes != manifest.Items[item].PlaintextLength ||
                        terminal.EmittedRows != table.DeliveredRows || terminal.EmittedPages != table.DeliveredPages ||
                        original.TableName != sqlHeader.TableName || original.SourceSchemaSha256 != table.SchemaSha256 ||
                        original.SourceClassification != table.Classification || original.ObservedRowCount != table.ObservedRows ||
                        original.DeliveredRowCount != table.DeliveredRows || original.DeliveredPageCount != table.DeliveredPages ||
                        original.DeliveredEncodedBytes != table.DeliveredEncodedBytes ||
                        original.SourceReadState != (ProfileLogicalSqlReadState)outcome.OriginalReadState ||
                        original.SourceFault != (outcome.OriginalFault is { } fault ? (ProfileLogicalSqlFault?)fault : null)) throw Invalid();
                    if (currentRowConsumer is null)
                    { CompleteCalendarEligibility(item, sqlHeader, terminal.EmittedRows);
                        CompleteContactEligibility(item, sqlHeader, terminal.EmittedRows);
                        CompleteMailEligibility(item, sqlHeader, terminal.EmittedRows); CompleteFutureRoutingEligibility(item,sqlHeader,terminal.EmittedRows); CompleteMailCleaningCohortEligibility(item,sqlHeader,terminal.EmittedRows);
                        sqlTablesValidated++; sqlRowsValidated = checked(sqlRowsValidated + terminal.EmittedRows); }
                    else if (peerImportPlan!.Entry(item).RowsClaimed != terminal.EmittedRows) throw Invalid();
                    original = null;
                }
                else if (sqlRecord.SqlRow is { } row)
                {
                    if (sqlRecord.QueuedRow is not null || row.TableName != sqlHeader.TableName || row.SourceCatalog != sqlHeader.SourceCatalog ||
                        row.SourceSchemaSha256 != table.SchemaSha256 || row.SourceRowId.HasValue != table.HasRowId) throw Invalid();
                    if (currentRowConsumer is null)
                    {
                        CaptureCalendarEligibility(item, row, token);
                        CaptureContactEligibility(item, row, token);
                        CaptureMailEligibility(item, table, row, token); CaptureFutureRoutingEligibility(item,table,row,token); CaptureMailCleaningCohortEligibility(item,table,row,token);
                        await CaptureSqlRowWitnessesAsync(table, group, row, null, token).ConfigureAwait(false);
                    }
                    else
                    {
                        // The exact decoder model and its copied/native frame
                        // remain held throughout the complete original consumer.
                        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        sqlConsumeTask = ConsumeCurrentSqlRowAsync(start.Task, row, currentRowConsumer, token);
                        start.TrySetResult(); await sqlConsumeTask.ConfigureAwait(false);
                    }
                }
                else if (sqlRecord.QueuedRow is { } queued)
                {
                    if (queued.SourceName != sqlHeader.TableName || queued.SourceSchemaVersion != sqlHeader.SourceCatalog ||
                        queued.SourceRowId.HasValue != table.HasRowId) throw Invalid();
                    if (currentRowConsumer is not null) throw Invalid();
                    await CaptureSqlRowWitnessesAsync(table, group, null, queued, token).ConfigureAwait(false);
                }
                else throw Invalid();
                // The actual decoder task has settled every copied IO before
                // offered memory can retire. The enclosing bridge stays open
                // between records and is joined once at whole-table retirement.
                var done = terminal is not null;
                await RetireSqlProjectionAsync().ConfigureAwait(false); terminal = null; recordRead = null;
                if (done) break;
            }
            await JoinActualCopiedReadAsync(input).ConfigureAwait(false);
            sqlReader = null; sqlHeader = null;
            if (currentRowConsumer is null)
            { transientMemory = checked(transientMemory - sqlMemoryCharge); sqlMemoryCharge = 0; }
        }
        catch (Exception error) { Body(error); throw; }
        finally { await RetireSqlProjectionAsync().ConfigureAwait(false); }
    }
    private async Task ConsumeCurrentSqlRowAsync(Task start, ProfileTransferSqlArchiveRow row,
        Func<ProfileTransferSqlArchiveRow, CancellationToken, Task> consumer, CancellationToken token)
    {
        await start.ConfigureAwait(false); currentConsumedSqlRow = row;
        try { await consumer(row, token).ConfigureAwait(false); }
        catch (Exception error) { ConsumptionBody(error); throw; }
        finally { currentConsumedSqlRow = null; }
    }
    private async Task RetireSqlProjectionAsync()
    {
        if (sqlProjection is not { } actual) return;
        // A body failure in a settled decoder is separate from cached physical
        // retirement; the producer has already awaited that exact task.
        if (sqlReadTask is { } read) try { await read.ConfigureAwait(false); } catch (Exception error) { Body(error); }
        if (sqlConsumeTask is { } consumed) try { await consumed.ConfigureAwait(false); } catch (Exception error) { ConsumptionBody(error); }
        try
        {
            sqlProjectionClose ??= actual.DisposeAsync().AsTask();
            await sqlProjectionClose.ConfigureAwait(false);
            sqlProjection = null; sqlProjectionClose = null; sqlReadTask = null; sqlConsumeTask = null; sqlRecord = null;
            RetireCleaningSqlModelMemory();
        }
        catch (Exception error) { Retirement(error); throw; }
    }
    private void RetireSqlControls()
    {
        if (sqlControl is not null) CryptographicOperations.ZeroMemory(sqlControl);
        if (sqlTableSlots is not null) Array.Clear(sqlTableSlots);
        if (sqlOutcomeSlots is not null) Array.Clear(sqlOutcomeSlots);
        if (sqlTableCounts is not null) Array.Clear(sqlTableCounts);
        sqlControl = null; sqlTableSlots = sqlOutcomeSlots = null; sqlTableCounts = null;
        sqlReader = null; sqlHeader = null; sqlFactsFile = null;
        RetireCalendarEligibility();
        RetireContactEligibility(); RetireMailEligibility(); RetireFutureRoutingEligibility(); RetireMailCleaningCohortEligibility();
    }
}
