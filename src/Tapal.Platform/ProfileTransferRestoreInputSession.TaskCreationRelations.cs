using System.Buffers.Binary;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

// A current portable field/fact correspondence, not an original episode issuer
// or complete journal. Only the genuine retained input Session owns this tape.
internal sealed partial class ProfileTransferRestoreInputSession
{
    private const int TaskCreationWitnessBytes = 64;
    private const long TaskCreationFixedControlBytes = 16 * 1024;
    private const long TaskCreationFixedControlReferences = 128;
    private PrivateFile? taskCreationFile;
    private byte[]? taskCreationFactControl, taskCreationWitnessControl;
    private long[]? taskCreationRangeFirst, taskCreationRangeCount;
    private int[]? taskCreationColumns, taskCreationTableOrdinals;
    private bool[]? taskCreationMetadataSeen;
    private long taskCreationFactCount, taskCreationSyntaxBytes = -1, taskCreationRowBytes;
    private long taskCreationRelationsValidated;
    private bool taskCreationBindingsComplete = true;

    private static long TaskCreationInitialOwnedBytes() => checked(
        TaskCreationFixedControlBytes + TaskCreationFixedControlReferences * IntPtr.Size +
        SlotBytes + TaskCreationWitnessBytes + ProfileTransferCaptureArchiveCodec.MaximumSources *
        (2L * sizeof(long) + 2L * sizeof(int) + sizeof(bool)));

    private void AllocateTaskCreationControls()
    {
        var count = ProfileTransferCaptureArchiveCodec.MaximumSources;
        taskCreationFactControl = new byte[SlotBytes];
        taskCreationWitnessControl = new byte[TaskCreationWitnessBytes];
        taskCreationRangeFirst = new long[count]; Array.Fill(taskCreationRangeFirst, -1L);
        taskCreationRangeCount = new long[count];
        taskCreationColumns = new int[count]; Array.Fill(taskCreationColumns, -1);
        taskCreationTableOrdinals = new int[count]; Array.Fill(taskCreationTableOrdinals, -1);
        taskCreationMetadataSeen = new bool[count];
    }

    private void OpenTaskCreationRelations()
    {
        if (taskCreationFile is not null) throw Invalid();
        taskCreationFile = new(this); taskCreationFile.Open();
    }

    private async Task CaptureTaskHistoricalOccurrenceAsync(ProfileTransferCaptureRecord record, int schema)
    {
        if (record is not ProfileTransferCaptureHistoricalOccurrence value ||
            value.Locator.Carrier != ProfileTransferCaptureCarrier.Task) return;
        if (taskCreationSyntaxBytes >= 0 || taskCreationFile is null) throw Invalid();
        // Bare record decoding always uses the actual observation item's schema.
        // Every retained extent is admitted by the real PrivateFile before IO.
        await WriteSyntaxSlotAsync(taskCreationFile, taskCreationFactCount, value, schema).ConfigureAwait(false);
        taskCreationFactCount = checked(taskCreationFactCount + 1);
    }

    private void FreezeTaskCreationFacts()
    {
        if (taskCreationSyntaxBytes >= 0) throw Invalid();
        taskCreationSyntaxBytes = checked(taskCreationFactCount * SlotBytes);
    }

    private static long TaskCreationOrdinal(ProfileTransferDocumentValue value)
    {
        if (value.Kind != ProfileTransferDocumentValueKind.ArchiveHistoricalReference ||
            value.HistoricalKind != ProfileTransferDocumentRelationKind.TaskCreationEpisode || value.Text is null) throw Invalid();
        const string prefix = "archive-history/TaskCreationEpisode/";
        var text = value.Text.AsSpan();
        if (!text.StartsWith(prefix.AsSpan(), StringComparison.Ordinal)) throw Invalid();
        var digits = text[prefix.Length..];
        if (digits.IsEmpty || digits[0] is < '1' or > '9') throw Invalid();
        long ordinal = 0;
        foreach (var digit in digits)
        {
            if (digit is < '0' or > '9' || ordinal > (long.MaxValue - (digit - '0')) / 10) throw Invalid();
            ordinal = ordinal * 10 + digit - '0';
        }
        return ordinal;
    }

    private async Task CaptureTaskCreationRowAsync(ushort sourceId, ProfileTransferTaskSqlRow row)
    {
        if (row.Table != "local_tasks") return;
        if (taskCreationSyntaxBytes < 0 || taskCreationMetadataSeen![sourceId] ||
            taskRowsGroups![sourceId] == 0 || taskItems![sourceId] != currentItem ||
            row.SourceRowOrdinal != taskCreationRangeCount![sourceId]) throw Invalid();
        var first = taskCreationRangeFirst![sourceId];
        if (first < 0) first = taskCreationRowBytes;
        if (checked(first + taskCreationRangeCount[sourceId] * TaskCreationWitnessBytes) != taskCreationRowBytes) throw Invalid();
        byte state = 0; long alias = 0;
        foreach (var field in row.Content.Fields)
        {
            if (field.Name != "creation_operation_id") continue;
            if (state != 0) throw Invalid();
            if (field.Value.Kind == ProfileTransferDocumentValueKind.Null) state = 1;
            else { state = 2; alias = TaskCreationOrdinal(field.Value); }
        }
        var bytes = taskCreationWitnessControl!; Array.Clear(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, sourceId);
        bytes[2] = state; bytes[3] = row.SourceRowId.HasValue ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), taskRowsGroups[sourceId]);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), row.SourceRowOrdinal);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), row.SourcePageOrdinal);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), row.SourceRowId ?? 0);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(32), alias);
        await taskCreationFile!.WriteAsync(checked(taskCreationSyntaxBytes + taskCreationRowBytes), bytes).ConfigureAwait(false);
        taskCreationRangeFirst[sourceId] = first;
        taskCreationRangeCount[sourceId] = checked(taskCreationRangeCount[sourceId] + 1);
        taskCreationRowBytes = checked(taskCreationRowBytes + TaskCreationWitnessBytes);
    }

    private void CaptureTaskCreationMetadata(ushort sourceId, ProfileTransferTaskSqlMetadata metadata)
    {
        if (taskCreationMetadataSeen![sourceId]) throw Invalid();
        ProfileTransferTaskSqlTableObservation? actual = null;
        foreach (var table in metadata.Tables)
        {
            if (table.Name != "local_tasks") continue;
            if (actual is not null) throw Invalid(); actual = table;
        }
        if (actual is null)
        {
            if (taskCreationRangeCount![sourceId] != 0) throw Invalid();
            taskCreationBindingsComplete = false;
        }
        else
        {
            if (actual.DeliveredRowCount != taskCreationRangeCount![sourceId]) throw Invalid();
            var visibleColumn = 0; var creationColumn = -1;
            foreach (var column in actual.Columns)
            {
                // Genuine PageColumns removes Hidden==1 without reordering.
                // Content fields are name-sorted and cannot supply this ordinal.
                if (column.Hidden == 1) continue;
                if (column.Name == "creation_operation_id")
                { if (creationColumn >= 0) throw Invalid(); creationColumn = visibleColumn; }
                visibleColumn++;
            }
            taskCreationColumns![sourceId] = creationColumn;
            taskCreationTableOrdinals![sourceId] = actual.SourceTableOrdinal;
        }
        taskCreationMetadataSeen[sourceId] = true;
    }

    private readonly record struct TaskCreationWitness(ushort Source, uint Group, long Row,
        long Page, long? RowId, byte State, long Alias, bool Matched);

    private TaskCreationWitness ReadTaskCreationWitnessControl()
    {
        var bytes = taskCreationWitnessControl!;
        var state = bytes[2]; var hasRowId = bytes[3]; var matched = bytes[40];
        for (var i = 41; i < TaskCreationWitnessBytes; i++) if (bytes[i] != 0) throw Invalid();
        var sourceId = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        var group = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        var row = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8));
        var page = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16));
        var rowId = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24));
        var alias = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(32));
        if (sourceId >= ProfileTransferCaptureArchiveCodec.MaximumSources ||
            families![sourceId] != (byte)ProfileTransferCaptureSourceFamily.TaskSql ||
            group != taskRowsGroups![sourceId] || row < 0 || row >= taskCreationRangeCount![sourceId] || page < 0 ||
            state > 2 || hasRowId > 1 || matched > 1 || hasRowId == 0 && rowId != 0 ||
            (state == 2 ? alias <= 0 : alias != 0) || matched != 0 && state != 2) throw Invalid();
        return new(sourceId, group, row, page, hasRowId == 1 ? rowId : null, state, alias, matched == 1);
    }

    private async Task<TaskCreationWitness> ReadTaskCreationWitnessAsync(ushort sourceId, long row)
    {
        if (taskCreationSyntaxBytes < 0 || row < 0 || row >= taskCreationRangeCount![sourceId] ||
            taskCreationRangeFirst![sourceId] < 0) throw Invalid();
        var position = checked(taskCreationSyntaxBytes + taskCreationRangeFirst[sourceId] + row * TaskCreationWitnessBytes);
        await taskCreationFile!.ReadAsync(position, taskCreationWitnessControl!).ConfigureAwait(false);
        var witness = ReadTaskCreationWitnessControl();
        if (witness.Source != sourceId || witness.Row != row) throw Invalid();
        return witness;
    }

    private async Task ValidateTaskCreationRelationsAsync(CancellationToken token)
    {
        if (taskCreationSyntaxBytes < 0) throw Invalid();
        var sourceCount = 0;
        for (ushort sourceId = 0; sourceId < ProfileTransferCaptureArchiveCodec.MaximumSources; sourceId++)
        {
            if (families![sourceId] != (byte)ProfileTransferCaptureSourceFamily.TaskSql) continue;
            sourceCount++;
            if (taskItems![sourceId] < 0 || !taskItemsValidated![sourceId] || !taskCreationMetadataSeen![sourceId])
                taskCreationBindingsComplete = false;
        }
        if (sourceCount == 0) taskCreationBindingsComplete = false;
        for (long slot = 0; slot < taskCreationFactCount; slot++)
        {
            token.ThrowIfCancellationRequested();
            var record = await ReadSyntaxSlotAsync(taskCreationFile!, slot, taskCreationFactControl!).ConfigureAwait(false);
            if (record is not ProfileTransferCaptureHistoricalOccurrence value ||
                value.Locator.Carrier != ProfileTransferCaptureCarrier.Task) throw Invalid();
            var locator = value.Locator; var sourceId = locator.SourceId;
            if (families![sourceId] != (byte)ProfileTransferCaptureSourceFamily.TaskSql) throw Invalid();
            if (value.OriginalRelationKind != (byte)ProfileTransferDocumentRelationKind.TaskCreationEpisode ||
                locator.Role != ProfileTransferDocumentRole.Current || locator.SourceOccurrence != 0 || locator.ElementOrdinal != 0)
            { taskCreationBindingsComplete = false; continue; }
            if (value.AliasSpace != ProfileTransferCaptureAliasSpace.DocumentHistory ||
                !taskCreationMetadataSeen![sourceId] || taskCreationTableOrdinals![sourceId] < 0 ||
                locator.PayloadGroup != taskRowsGroups![sourceId] || locator.FieldOrdinal != taskCreationColumns![sourceId]) throw Invalid();
            var witness = await ReadTaskCreationWitnessAsync(sourceId, locator.RowOrNodeOrdinal).ConfigureAwait(false);
            if (witness.State != 2 || witness.Group != locator.PayloadGroup || witness.Alias != value.CanonicalPositiveOrdinal) throw Invalid();
            if (witness.Matched)
            {
                // Bare TPCA permits repeated identical facts. They cannot be
                // promoted into unique episode/journal coverage here.
                taskCreationBindingsComplete = false;
            }
            else
            {
                taskCreationWitnessControl![40] = 1;
                var position = checked(taskCreationSyntaxBytes + taskCreationRangeFirst![sourceId] + witness.Row * TaskCreationWitnessBytes);
                await taskCreationFile!.WriteAsync(position, taskCreationWitnessControl).ConfigureAwait(false);
                taskCreationRelationsValidated = checked(taskCreationRelationsValidated + 1);
            }
            if (value.Observation != ProfileTransferCaptureJoin.Unqualified) taskCreationBindingsComplete = false;
        }
        // The grammar does not promise exhaustive creation facts. Missing older
        // producer correspondence remains incomplete, never evidence of absence.
        for (ushort sourceId = 0; sourceId < ProfileTransferCaptureArchiveCodec.MaximumSources; sourceId++)
        {
            for (long row = 0; row < taskCreationRangeCount![sourceId]; row++)
            {
                token.ThrowIfCancellationRequested();
                var witness = await ReadTaskCreationWitnessAsync(sourceId, row).ConfigureAwait(false);
                if (witness.State == 2 && !witness.Matched) taskCreationBindingsComplete = false;
                if (witness.State == 0 && taskCreationColumns![sourceId] >= 0 ||
                    witness.State != 0 && taskCreationColumns![sourceId] < 0) throw Invalid();
            }
        }
        // Historical and Task carrier holds stay set even for this exact subset.
        holds |= ProfileTransferRestoreInputHold.TaskCarrierRelationsNotImplemented |
            ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
    }

    private void RetireTaskCreationControls()
    {
        if (taskCreationFactControl is not null) CryptographicOperations.ZeroMemory(taskCreationFactControl);
        if (taskCreationWitnessControl is not null) CryptographicOperations.ZeroMemory(taskCreationWitnessControl);
        if (taskCreationRangeFirst is not null) Array.Clear(taskCreationRangeFirst);
        if (taskCreationRangeCount is not null) Array.Clear(taskCreationRangeCount);
        if (taskCreationColumns is not null) Array.Clear(taskCreationColumns);
        if (taskCreationTableOrdinals is not null) Array.Clear(taskCreationTableOrdinals);
        if (taskCreationMetadataSeen is not null) Array.Clear(taskCreationMetadataSeen);
        taskCreationFactControl = taskCreationWitnessControl = null;
        taskCreationRangeFirst = taskCreationRangeCount = null;
        taskCreationColumns = taskCreationTableOrdinals = null; taskCreationMetadataSeen = null;
        taskCreationFile = null;
    }
}
