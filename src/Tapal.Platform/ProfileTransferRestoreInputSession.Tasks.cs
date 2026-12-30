using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

// Copied historical data checks under the real retained input Session only.
// No target, SQL source, native schedule or replay capability is created here.
internal sealed partial class ProfileTransferRestoreInputSession
{
    private const long TaskFixedControlBytes = 16 * 1024;
    private const long TaskFixedControlReferences = 256;
    private long[]? taskOutcomeSlots;
    private uint[]? taskRowsGroups, taskMetadataGroups;
    private int[]? taskItems;
    private bool[]? taskItemsValidated;
    private byte[]? taskControl, taskCapabilities, taskStorage;
    private ProfileTransferTaskArchiveContainerCodec.Reader? taskReader;
    private ProfileTransferDocumentProjection? taskProjection;
    private ProfileTransferTaskArchiveContainerCodec.Record? taskRecord;
    private Task? taskReadTask, taskProjectionClose;
    private Task<int>? taskFrameReadTask;
    private long taskMemoryCharge, taskContainersValidated, taskRowsValidated;
    private bool taskBindingsComplete = true;

    private static long TaskInitialOwnedBytes() => checked(TaskCreationInitialOwnedBytes() + TaskRestoreEligibilityInitialBytes() + TaskFixedControlBytes +
        TaskFixedControlReferences * IntPtr.Size +
        ProfileTransferCaptureArchiveCodec.MaximumSources *
        (sizeof(long) + 2L * sizeof(uint) + sizeof(int) + sizeof(bool) + 2L * sizeof(byte)) + SlotBytes);

    private void AllocateTaskControls()
    {
        // Preflight holds these fixed destinations before any factory.
        var count = ProfileTransferCaptureArchiveCodec.MaximumSources;
        taskOutcomeSlots = new long[count]; Array.Fill(taskOutcomeSlots, -1L);
        taskRowsGroups = new uint[count]; taskMetadataGroups = new uint[count];
        taskItems = new int[count]; Array.Fill(taskItems, -1);
        taskItemsValidated = new bool[count]; taskControl = new byte[SlotBytes];
        taskCapabilities = new byte[count]; Array.Fill(taskCapabilities, byte.MaxValue);
        taskStorage = new byte[count];
        AllocateTaskCreationControls();
        AllocateTaskRestoreEligibility();
    }

    private void CaptureTaskSource(ProfileTransferCaptureSourceDeclaration value)
    {
        if (value.Family != ProfileTransferCaptureSourceFamily.TaskSql) return;
        if (taskCapabilities![value.SourceId] != byte.MaxValue) throw Invalid();
        taskCapabilities[value.SourceId] = (byte)value.Capability;
        taskStorage![value.SourceId] = (byte)value.Storage;
        if (value.Capability != ProfileTransferCaptureCapability.Supported) taskBindingsComplete = false;
    }

    private Task CaptureTaskPayloadAsync(ProfileTransferCapturePayloadDeclaration value)
    {
        if (value.GroupKind != ProfileTransferCaptureGroupKind.TaskContainer) return Task.CompletedTask;
        var sourceId = value.SourceId;
        if (families![sourceId] != (byte)ProfileTransferCaptureSourceFamily.TaskSql ||
            value.ManifestKind != ProfileTransferPayloadKind.PortableConfigurationArchive || value.PayloadSchema != 1 ||
            value.SourceRole != ProfileTransferDocumentRole.Current || value.FirstLogicalOrdinal != 0 ||
            value.Selector is not (ProfileTransferCaptureSelector.Rows or ProfileTransferCaptureSelector.LateTaskMetadata)) throw Invalid();
        var item = ManifestIndex(value.ManifestItemId);
        if (taskItems![sourceId] >= 0 && taskItems[sourceId] != item) throw Invalid();
        taskItems[sourceId] = item;
        if (value.Selector == ProfileTransferCaptureSelector.Rows)
        {
            if (taskRowsGroups![sourceId] != 0 || value.LogicalCount > ProfileTransferTaskArchiveContainerCodec.MaximumRows) throw Invalid();
            taskRowsGroups[sourceId] = value.GroupOrdinal;
        }
        else
        {
            if (taskMetadataGroups![sourceId] != 0 || value.LogicalCount != 1) throw Invalid();
            taskMetadataGroups[sourceId] = value.GroupOrdinal;
        }
        return Task.CompletedTask;
    }

    private async Task CaptureTaskOutcomeAsync(ProfileTransferCaptureSourceOutcome value, int schema)
    {
        if (families![value.SourceId] != (byte)ProfileTransferCaptureSourceFamily.TaskSql) return;
        if (value.StateFamily != ProfileTransferCaptureStateFamily.LogicalSql ||
            taskOutcomeSlots![value.SourceId] >= 0 || value.HistoryPayloadGroup != 0) throw Invalid();
        // Tables remain the original sqlFacts prefix. Outcomes are serial tail
        // records; a distinct retained index never reuses a MailSql slot.
        var slot = sqlFactRecords;
        await WriteSyntaxSlotAsync(sqlFactsFile!, slot, value, schema).ConfigureAwait(false);
        sqlFactRecords++; taskOutcomeSlots[value.SourceId] = slot;
    }

    private async Task<ProfileTransferCaptureSourceOutcome> ReadTaskOutcomeAsync(ushort sourceId)
    {
        var slot = taskOutcomeSlots![sourceId]; if (slot < 0) throw Invalid();
        var value = await ReadSyntaxSlotAsync(sqlFactsFile!, slot, taskControl!).ConfigureAwait(false);
        return value is ProfileTransferCaptureSourceOutcome outcome && outcome.SourceId == sourceId &&
            outcome.StateFamily == ProfileTransferCaptureStateFamily.LogicalSql ? outcome : throw Invalid();
    }

    private async Task ValidateTaskObservationRosterAsync()
    {
        var sourceCount = 0;
        for (ushort sourceId = 0; sourceId < ProfileTransferCaptureArchiveCodec.MaximumSources; sourceId++)
        {
            if (families![sourceId] != (byte)ProfileTransferCaptureSourceFamily.TaskSql) continue;
            sourceCount++;
            if (taskCapabilities![sourceId] == byte.MaxValue || taskOutcomeSlots![sourceId] < 0) throw Invalid();
            if (taskItems![sourceId] < 0)
            {
                if (taskRowsGroups![sourceId] != 0 || taskMetadataGroups![sourceId] != 0 ||
                    taskCapabilities[sourceId] == (byte)ProfileTransferCaptureCapability.Supported) throw Invalid();
                taskBindingsComplete = false;
                holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage;
                continue;
            }
            if (taskRowsGroups![sourceId] == 0 || taskMetadataGroups![sourceId] == 0) throw Invalid();
            var rows = await ReadGroupAsync(taskRowsGroups[sourceId]).ConfigureAwait(false);
            var metadata = await ReadGroupAsync(taskMetadataGroups[sourceId]).ConfigureAwait(false);
            if (rows.SourceId != sourceId || metadata.SourceId != sourceId ||
                rows.ManifestItemId != metadata.ManifestItemId || rows.GroupKind != ProfileTransferCaptureGroupKind.TaskContainer ||
                metadata.GroupKind != ProfileTransferCaptureGroupKind.TaskContainer ||
                rows.Selector != ProfileTransferCaptureSelector.Rows || metadata.Selector != ProfileTransferCaptureSelector.LateTaskMetadata ||
                rows.FirstLogicalOrdinal != 0 || metadata.FirstLogicalOrdinal != 0 || metadata.LogicalCount != 1) throw Invalid();
            for (var previous = 0; previous < sourceId; previous++)
                if (taskItems[previous] == taskItems[sourceId]) throw Invalid();
            _ = await ReadTaskOutcomeAsync(sourceId).ConfigureAwait(false);
        }
        // A missing configured TaskSQL family cannot turn syntax into coverage.
        if (sourceCount == 0) taskBindingsComplete = false;
    }

    private ushort? TaskSourceForItem(int item)
    {
        ushort? result = null;
        for (ushort sourceId = 0; sourceId < ProfileTransferCaptureArchiveCodec.MaximumSources; sourceId++)
            if (taskItems![sourceId] == item)
            { if (result is not null) throw Invalid(); result = sourceId; }
        return result;
    }

    private async Task FillTaskFrameControlAsync(ProfileTransferValidatedPayload.RestoreCopiedRead input,
        int length, CancellationToken token)
    {
        // Native copied IO uses ioBuffer from offset0. Accumulate framing in
        // the distinct preheld control, so a short read cannot overwrite it.
        var offset = 0;
        while (offset < length)
        {
            token.ThrowIfCancellationRequested();
            var offered = taskControl!.AsMemory(offset, length - offset);
            taskFrameReadTask = input.ReadForPackAsync(offered, token);
            var count = await taskFrameReadTask.ConfigureAwait(false);
            if (count <= 0 || count > offered.Length) throw Invalid();
            taskFrameReadTask = null; offset = checked(offset + count);
        }
    }

    private async Task PreflightTaskRecordLengthsAsync(ProfileTransferValidatedPayload.RestoreCopiedRead input,
        long itemLength, CancellationToken token)
    {
        // The actual Reader allocates each declared complete record before
        // EOF. Check every extent in the same immutable authenticated stage
        // before the item-length-based model loan or any decoder factory.
        if (itemLength < 8 + 9 + 1 + 41) throw Invalid();
        await FillTaskFrameControlAsync(input, 8, token).ConfigureAwait(false);
        if (!taskControl!.AsSpan(0, 8).SequenceEqual("TPTC0001"u8)) throw Invalid();
        long consumed = 8, rowCount = 0;
        while (true)
        {
            if (itemLength - consumed < 9) throw Invalid();
            await FillTaskFrameControlAsync(input, 9, token).ConfigureAwait(false); consumed = checked(consumed + 9);
            var tag = taskControl![0];
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(taskControl.AsSpan(1, 8));
            var maximum = tag switch
            {
                1 => ProfileTransferTaskArchiveContainerCodec.MaximumRowRecordBytes,
                2 => ProfileTransferTaskArchiveContainerCodec.MaximumMetadataRecordBytes,
                _ => throw Invalid()
            };
            if (length <= 0 || length > maximum || length > itemLength - consumed ||
                tag == 2 && itemLength - consumed - length != 41) throw Invalid();
            if (tag == 1 && ++rowCount > ProfileTransferTaskArchiveContainerCodec.MaximumRows) throw Invalid();
            var remaining = length;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                // Discard-only scratch is offered from0; no prefix bytes alias
                // the genuine bridge's native destination during this read.
                var actualBuffer = ioBuffer ?? throw Invalid();
                var offered = actualBuffer.AsMemory(0, (int)Math.Min(remaining, actualBuffer.Length));
                taskFrameReadTask = input.ReadForPackAsync(offered, token);
                var count = await taskFrameReadTask.ConfigureAwait(false);
                if (count <= 0 || count > offered.Length) throw Invalid();
                taskFrameReadTask = null; remaining -= count; consumed = checked(consumed + count);
            }
            if (tag == 1) continue;
            await FillTaskFrameControlAsync(input, 41, token).ConfigureAwait(false); consumed = checked(consumed + 41);
            if (taskControl![0] != 255 ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(taskControl.AsSpan(1, 8)) != 32 ||
                consumed != itemLength) throw Invalid();
            taskFrameReadTask = input.ReadForPackAsync(ioBuffer!.AsMemory(0, 1), token);
            if (await taskFrameReadTask.ConfigureAwait(false) != 0) throw Invalid();
            taskFrameReadTask = null;
            // Reset only this still-open, source-issued copied stage. No
            // terminal borrower join or encrypted-source claim reset occurs.
            input.Reset(); return;
        }
    }

    private long TaskModelPeakOwnedBytes(int item)
    {
        var length = manifest.Items[item].PlaintextLength;
        var recordBytes = Math.Min(length, ProfileTransferTaskArchiveContainerCodec.MaximumRowRecordBytes);
        var metadataBytes = Math.Min(length, ProfileTransferTaskArchiveContainerCodec.MaximumMetadataRecordBytes);
        // The real Reader retains its prior produced record/tasks while the
        // next row is decoded. The pure TPTR preflight refuses nested/count-
        // driven generic models before their factories; accepted rows are flat
        // compiled22-field objects. Include both graphs, complete input plus
        // UTF16 scratch/strings and bounded metadata snapshot vectors here.
        var textAndInput = checked(7L * recordBytes + 4L * metadataBytes);
        var references = checked(3L * 4096 + 6L * (32 * 128 + 256) + 512);
        var modelScalars = checked(1024L * 1024 + 128L * (32 * 128 + 256));
        var charge = checked(textAndInput + references * IntPtr.Size + modelScalars);
        return charge;
    }
    private void AdmitTaskModelPeak(int item, bool originalPlanPrecharged = false)
    {
        if (taskMemoryCharge != 0 || taskReader is not null || taskProjection is not null) throw Invalid();
        if (!originalPlanPrecharged)
        { var charge = TaskModelPeakOwnedBytes(item); AdmitMemory(charge); taskMemoryCharge = charge; }
    }

    private void ReserveTaskProjection()
    {
        if (taskProjection is not null || taskProjectionClose is not null || taskReadTask is not null || taskRecord is not null) throw Invalid();
        taskProjection = new(Body, Retirement, Retirement);
    }

    private void RequireTaskOutcome(ushort sourceId, ProfileTransferTaskSqlMetadata metadata,
        ProfileTransferCaptureSourceOutcome outcome)
    {
        var commit = metadata.SourceReadCommitWasActuallyKnown ? ProfileTransferCaptureCommit.OriginalCommitKnown :
            ProfileTransferCaptureCommit.Unobserved;
        if (taskStorage![sourceId] != (byte)ProfileTransferCaptureStorage.Unobserved && taskStorage[sourceId] != metadata.StoragePresence ||
            outcome.OriginalReadState != metadata.ReadState || outcome.OriginalFault != metadata.Fault ||
            outcome.Commit != commit || outcome.ObservedUserVersion != metadata.UserVersion ||
            outcome.ObservedTextEncoding != (metadata.TextEncoding is { } encoding ? (ProfileLogicalSqlTextEncoding?)encoding : null) ||
            outcome.ObservedCatalog is not null || outcome.ObservedSchemaSha256 is not null || outcome.ObservedJournalHead is not null ||
            metadata.SourceFirstFailurePresence == ProfileTransferDocumentExcludedPresence.Present &&
                outcome.FirstFailurePresence == ProfileTransferDocumentExcludedPresence.Absent ||
            outcome.RetirementFailureCount < metadata.SourceRetirementFailureCount) throw Invalid();
        if (outcome.FirstFailurePresence == ProfileTransferDocumentExcludedPresence.Unobserved)
        {
            taskBindingsComplete = false;
            holds |= ProfileTransferRestoreInputHold.SourceReportsIncompleteCoverage;
        }
        // The genuine exporter strengthens diagnostics after source close.
        // Earlier Absent may become Present; retirement count is the max.
        // Foreign Unobserved diagnostics remain held, never called equal.
    }

    private Task? taskConsumeTask;
    private ProfileTransferTaskSqlRow? currentConsumedTaskRow;
    private async Task ReadTaskContainerAsync(int item, ushort sourceId, CancellationToken token,
        OwnedConsumptionItem? originalBorrow = null, PeerImportPlan? exactPlan = null,
        Func<ProfileTransferTaskSqlRow, CancellationToken, Task>? consumeOriginalRow = null)
    {
        var importing = consumeOriginalRow is not null;
        var actualValidatedItems = taskItemsValidated ?? throw Invalid();
        if (taskItems![sourceId] != item || (!importing && actualValidatedItems[sourceId]) ||
            importing && (originalBorrow is null || exactPlan is null || !actualValidatedItems[sourceId])) throw Invalid();
        if (importing) originalBorrow!.RequireCurrentTaskCarrier(exactPlan!);
        long importedRows = 0, importedLists = 0; byte importedMetadata = 0;
        var input = payloadRead ?? throw Invalid(); input.Reset();
        var rows = await ReadGroupAsync(taskRowsGroups![sourceId]).ConfigureAwait(false);
        var metadataGroup = await ReadGroupAsync(taskMetadataGroups![sourceId]).ConfigureAwait(false);
        var outcome = await ReadTaskOutcomeAsync(sourceId).ConfigureAwait(false);
        var declared = manifest.Items[item];
        if (declared.Kind != ProfileTransferPayloadKind.PortableConfigurationArchive || declared.PayloadSchemaVersion != 1 ||
            declared.PlaintextLength > ProfileTransferTaskArchiveContainerCodec.MaximumContainerBytes ||
            rows.ManifestItemId != declared.ItemId || metadataGroup.ManifestItemId != declared.ItemId) throw Invalid();
        try
        {
            await PreflightTaskRecordLengthsAsync(input, declared.PlaintextLength, token).ConfigureAwait(false);
            AdmitTaskModelPeak(item, importing);
            taskReader = ProfileTransferTaskArchiveContainerCodec.CreateReader(input.ReadForPackAsync);
            ReserveTaskProjection();
            taskReadTask = taskReader.ReadHeaderAsync(taskProjection!, token);
            await taskReadTask.ConfigureAwait(false); await RetireTaskProjectionAsync().ConfigureAwait(false);
            while (true)
            {
                token.ThrowIfCancellationRequested(); ReserveTaskProjection();
                Task<ProfileTransferTaskArchiveContainerCodec.Record>? operation = taskReader.ReadNextAsync(taskProjection!, token);
                taskReadTask = operation; taskRecord = await operation.ConfigureAwait(false);
                ProfileTransferTaskArchiveContainerCodec.Summary? terminal = taskRecord.FinalSummary;
                if (terminal is not null)
                {
                    if (taskRecord.Row is not null || terminal.Length != declared.PlaintextLength ||
                        rows.LogicalCount != terminal.Rows || metadataGroup.LogicalCount != 1) throw Invalid();
                    RequireTaskOutcome(sourceId, terminal.Metadata, outcome);
                    if (importing)
                    {
                        var carrier = originalBorrow!.RequireCurrentTaskCarrier(exactPlan!);
                        if (importedMetadata != 7 || importedRows != carrier.TaskRows || importedLists != carrier.ListRows ||
                            !CompleteTaskSource(terminal.Metadata, outcome, importedRows, importedLists)) throw Invalid();
                    }
                    else
                    { CaptureTaskCreationMetadata(sourceId, terminal.Metadata); ObserveTaskRestoreTerminal(sourceId, terminal, outcome); }
                }
                else if (taskRecord.Row is null) throw Invalid();
                else if (importing)
                {
                    var row = taskRecord.Row;
                    originalBorrow!.RequireCurrentTaskCarrier(exactPlan!);
                    if (row.Table == "local_task_metadata")
                    { if (!AcceptTaskMetadataRow(row, ref importedMetadata)) throw Invalid(); }
                    else
                    {
                        var list = row.Table == "local_task_lists";
                        if (row.SourceRowOrdinal != (list ? importedLists : importedRows) ||
                            !(list ? TaskRestoreProjection.IsOrdinaryListRow(row) : TaskRestoreProjection.IsOrdinaryLocalRow(row))) throw Invalid();
                        currentConsumedTaskRow = row;
                        var rowStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        taskConsumeTask = ConsumeOriginalTaskRowAfterStartAsync(rowStart.Task, consumeOriginalRow!, row, token);
                        rowStart.TrySetResult(); await taskConsumeTask.ConfigureAwait(false);
                        originalBorrow.RequireCurrentTaskRow(exactPlan!, row);
                        taskConsumeTask = null; currentConsumedTaskRow = null;
                        if (list) importedLists++; else importedRows++;
                    }
                }
                else
                { ObserveTaskRestoreRow(sourceId, taskRecord.Row); await CaptureTaskCreationRowAsync(sourceId, taskRecord.Row).ConfigureAwait(false); }
                // Dense table-local row/page/nullable signed RowId and field
                // masks are checked by the same real retained Reader Sequence.
                var done = terminal is not null;
                var completedRows = terminal?.Rows ?? 0;
                await RetireTaskProjectionAsync().ConfigureAwait(false);
                terminal = null; operation = null;
                if (done)
                {
                    // Validation permanently closes its copied bridge. The
                    // second original consumed pass must leave that same
                    // stage open for complete quarantine after every read,
                    // model and row callback has actually settled.
                    if (!importing) await JoinActualCopiedReadAsync(input).ConfigureAwait(false);
                    else originalBorrow!.RequireCurrentTaskCarrier(exactPlan!);
                    taskReader = null;
                    transientMemory = checked(transientMemory - taskMemoryCharge); taskMemoryCharge = 0;
                    if (!importing)
                    { actualValidatedItems[sourceId] = true;
                        taskContainersValidated++; taskRowsValidated = checked(taskRowsValidated + completedRows); }
                    break;
                }
            }
        }
        catch (Exception error) { Body(error); throw; }
        finally { await RetireTaskProjectionAsync().ConfigureAwait(false); }
    }

    private static async Task ConsumeOriginalTaskRowAfterStartAsync(Task start,
        Func<ProfileTransferTaskSqlRow, CancellationToken, Task> consumer, ProfileTransferTaskSqlRow row, CancellationToken token)
    { await start.ConfigureAwait(false); await (consumer(row, token) ?? throw Invalid()).ConfigureAwait(false); }
    private async Task RetireTaskProjectionAsync()
    {
        if (taskConsumeTask is { } consumer)
        { try { await consumer.ConfigureAwait(false); } catch (Exception error) { Body(error); }
            taskConsumeTask = null; }
        currentConsumedTaskRow = null;
        if (taskFrameReadTask is { } frameRead)
        {
            try { await frameRead.ConfigureAwait(false); } catch (Exception error) { Body(error); }
            taskFrameReadTask = null;
        }
        if (taskProjection is not { } actual) return;
        if (taskReadTask is { } read)
            try { await read.ConfigureAwait(false); } catch (Exception error) { Body(error); }
        try
        {
            taskProjectionClose ??= actual.DisposeAsync().AsTask();
            await taskProjectionClose.ConfigureAwait(false);
            taskProjection = null; taskProjectionClose = null; taskReadTask = null; taskRecord = null;
        }
        catch (Exception error) { Retirement(error); throw; }
    }

    private void RequireTaskItemCoverage()
    {
        for (var sourceId = 0; sourceId < ProfileTransferCaptureArchiveCodec.MaximumSources; sourceId++)
            if (families![sourceId] == (byte)ProfileTransferCaptureSourceFamily.TaskSql &&
                taskItems![sourceId] >= 0 && !taskItemsValidated![sourceId]) throw Invalid();
    }

    private void RetireTaskControls()
    {
        if (taskControl is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(taskControl);
        if (taskOutcomeSlots is not null) Array.Clear(taskOutcomeSlots);
        if (taskRowsGroups is not null) Array.Clear(taskRowsGroups);
        if (taskMetadataGroups is not null) Array.Clear(taskMetadataGroups);
        if (taskItems is not null) Array.Clear(taskItems);
        if (taskItemsValidated is not null) Array.Clear(taskItemsValidated);
        if (taskCapabilities is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(taskCapabilities);
        if (taskStorage is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(taskStorage);
        taskOutcomeSlots = null; taskRowsGroups = taskMetadataGroups = null; taskItems = null;
        taskItemsValidated = null; taskControl = taskCapabilities = taskStorage = null; taskReader = null;
        taskFrameReadTask = null;
        RetireTaskCreationControls();
        RetireTaskRestoreEligibility();
        if (taskMemoryCharge != 0)
        { transientMemory = checked(transientMemory - taskMemoryCharge); taskMemoryCharge = 0; }
    }
}
