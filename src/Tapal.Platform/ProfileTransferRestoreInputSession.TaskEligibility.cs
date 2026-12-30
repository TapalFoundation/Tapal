using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private bool[]? localTaskEligible;
    private long[]? localTaskRows, localTaskListRows;
    private byte[]? localTaskMetadataMask;
    private const long TaskRestoreEligibilityFixedBytes = 32 * 1024;
    private static long TaskRestoreEligibilityInitialBytes() => checked(TaskRestoreEligibilityFixedBytes +
        ProfileTransferCaptureArchiveCodec.MaximumSources * (sizeof(bool) + 2 * sizeof(long) + sizeof(byte)));
    private void AllocateTaskRestoreEligibility()
    {
        var count = ProfileTransferCaptureArchiveCodec.MaximumSources;
        localTaskEligible = new bool[count]; Array.Fill(localTaskEligible, true);
        localTaskRows = new long[count]; localTaskListRows = new long[count]; localTaskMetadataMask = new byte[count];
    }
    private static bool AcceptTaskMetadataRow(ProfileTransferTaskSqlRow row, ref byte mask)
    {
        if (row.Table != "local_task_metadata" || row.Content.Kind != ProfileTransferDocumentValueKind.Object ||
            row.Content.Fields.Count != 2 || row.Content.Fields[0].Name != "key" || row.Content.Fields[1].Name != "value") return false;
        var key = row.Content.Fields[0].Value; var value = row.Content.Fields[1].Value;
        if (key.Kind != ProfileTransferDocumentValueKind.Text) return false;
        byte bit;
        if (key.Text is LocalTaskReferenceIdentity.StoreMetadataKey or LocalTaskReferenceIdentity.CounterMetadataKey)
        {
            bit = key.Text == LocalTaskReferenceIdentity.StoreMetadataKey ? (byte)1 : (byte)2;
            if (value.Kind != ProfileTransferDocumentValueKind.Excluded ||
                value.Text != LocalTaskReferenceIdentity.PortableBindingCategory ||
                value.ExcludedPresence is not (ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present) ||
                value.Relationship is not null || value.HistoricalKind is not null || value.Fields.Count != 0 || value.Items.Count != 0) return false;
        }
        else if (key.Text == "legacy-encrypted-json-v2-imported")
        { bit = 4; if (value.Kind != ProfileTransferDocumentValueKind.Text || value.Text is not { Length: <= 40 }) return false; }
        else return false;
        if ((mask & bit) != 0) return false;
        mask |= bit; return true;
    }
    private void ObserveTaskRestoreRow(ushort sourceId, ProfileTransferTaskSqlRow row)
    {
        if (row.Table == "local_tasks")
        {
            localTaskRows![sourceId] = checked(localTaskRows[sourceId] + 1);
            if (!TaskRestoreProjection.IsOrdinaryLocalRow(row)) localTaskEligible![sourceId] = false;
        }
        else if (row.Table == "local_task_lists")
        {
            localTaskListRows![sourceId] = checked(localTaskListRows[sourceId] + 1);
            if (!TaskRestoreProjection.IsOrdinaryListRow(row)) localTaskEligible![sourceId] = false;
        }
        else if (!AcceptTaskMetadataRow(row, ref localTaskMetadataMask![sourceId])) localTaskEligible![sourceId] = false;
    }
    private static bool CompleteTaskSource(ProfileTransferTaskSqlMetadata metadata,
        ProfileTransferCaptureSourceOutcome outcome, long taskRows, long listRows)
    {
        if (metadata.ReadState != (byte)ProfileLogicalSqlReadState.Complete || metadata.Fault is not null ||
            metadata.StoragePresence != (byte)ProfileTransferCaptureStorage.Present ||
            !metadata.SourceReadCommitWasActuallyKnown || metadata.SourceFirstFailurePresence != ProfileTransferDocumentExcludedPresence.Absent ||
            metadata.SourceRetirementFailureCount != 0 || outcome.OriginalReadState != (byte)ProfileLogicalSqlReadState.Complete ||
            outcome.OriginalFault is not null || outcome.Commit != ProfileTransferCaptureCommit.OriginalCommitKnown ||
            outcome.FirstFailurePresence != ProfileTransferDocumentExcludedPresence.Absent || outcome.RetirementFailureCount != 0) return false;
        var tasks = 0; var control = 0; var lists = 0;
        foreach (var table in metadata.Tables)
        {
            if (table.Name == "local_tasks")
            {
                tasks++;
                if (table.Columns.Count is not (23 or 24 or 25) ||
                    !TaskRestoreProjection.HasOrdinaryTaskColumns(table.Columns.Select(column => column.Name)) ||
                    table.ObservedRowCount != taskRows || table.DeliveredRowCount != taskRows ||
                    table.DerivedSourcePayloadStructurallyExcluded) return false;
            }
            else if (table.Name == "local_task_lists")
            { lists++; if (table.Columns.Count != LocalTaskListPolicy.StorageColumns.Count || table.ObservedRowCount != listRows ||
                    table.DeliveredRowCount != listRows || table.DerivedSourcePayloadStructurallyExcluded) return false; }
            else if (table.Name == "local_task_metadata")
            { control++; if (table.Columns.Count != 2 || table.ObservedRowCount != 3 || table.DeliveredRowCount != 3 ||
                    table.DerivedSourcePayloadStructurallyExcluded) return false; }
            else if (!ProfileTransferDocumentArchiveCodec.IsDerivedTaskTable(table.Name) ||
                !table.DerivedSourcePayloadStructurallyExcluded) return false;
        }
        return tasks == 1 && control == 1 && lists <= 1 && (lists == 1 || listRows == 0) && checked(taskRows + listRows) > 0;
    }
    private void ObserveTaskRestoreTerminal(ushort sourceId,
        ProfileTransferTaskArchiveContainerCodec.Summary terminal, ProfileTransferCaptureSourceOutcome outcome)
    {
        if (taskCapabilities![sourceId] != (byte)ProfileTransferCaptureCapability.Supported ||
            localTaskMetadataMask![sourceId] != 7 ||
            !CompleteTaskSource(terminal.Metadata, outcome, localTaskRows![sourceId], localTaskListRows![sourceId])) localTaskEligible![sourceId] = false;
    }
    private bool LocalTaskCarrierEligible(int item, out ushort sourceId)
    {
        sourceId = 0; var source = TaskSourceForItem(item);
        if (source is not { } found || !taskItemsValidated![found] || !localTaskEligible![found] || checked(localTaskRows![found] + localTaskListRows![found]) <= 0) return false;
        // The first source slice is one whole ordinary carrier, never an
        // independently committed prefix of several configured Task sources.
        var carriers = 0;
        for (var i = 0; i < taskItems!.Length; i++) if (taskItems[i] >= 0) carriers++;
        if (carriers != 1) return false;
        sourceId = found; return true;
    }
    private SupportedRestoreTaskCarrier? CreateTaskRestoreCarrier(int item)
    {
        if (!LocalTaskCarrierEligible(item, out var source)) return null;
        var declared = manifest.Items[item];
        return new(item, source, taskRowsGroups![source], taskMetadataGroups![source],
            declared.ItemId, declared.PlaintextSha256, localTaskRows![source],
            TaskRestoreProjection.ReceiverCharge(localTaskRows[source], localTaskListRows![source])) { ListRows = localTaskListRows[source] };
    }
    private void RetireTaskRestoreEligibility()
    {
        if (localTaskEligible is not null) Array.Clear(localTaskEligible);
        if (localTaskRows is not null) Array.Clear(localTaskRows);
        if (localTaskListRows is not null) Array.Clear(localTaskListRows);
        if (localTaskMetadataMask is not null) Array.Clear(localTaskMetadataMask);
        localTaskEligible = null; localTaskRows = null; localTaskListRows = null; localTaskMetadataMask = null;
    }
}
