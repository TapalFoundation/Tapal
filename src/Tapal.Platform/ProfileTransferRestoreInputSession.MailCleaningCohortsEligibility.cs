// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private const long MailCleaningCohortInitialScalarOwnedBytes = 512;
    private byte[]? cleaningCohortEligibility;
    private long[]? cleaningCohortRows, cleaningCohortReceiverBytes;
    private CapturedCleaningParent?[]? cleaningCohortParents;
    private CapturedCleaningMember?[]? cleaningCohortMembers;
    private CapturedCleaningBatch?[]? cleaningCohortBatches;
    private int cleaningParentCount, cleaningMemberCount, cleaningBatchCount, cleaningPortableRows;
    private long cleaningSqlModelMemory;
    private long cleaningControlMemory, cleaningValidationMemory;
    private bool cleaningCohortOverCapacity;
    private sealed record CapturedCleaningParent(int Item, ushort Source, MailCleaningCohortRestoreParent Value);
    private sealed record CapturedCleaningMember(int Item, ushort Source, MailCleaningCohortRestoreMember Value);
    private sealed record CapturedCleaningBatch(int Item, ushort Source, MailCleaningCohortRestoreBatchMetadata Value);

    private void AllocateMailCleaningCohortEligibility(int count)
    {
        if (!manifest.Items.Any(item => item.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations &&
            (MailCleaningCohortStorageFormat.IsCapture(item.PayloadSchemaVersion) ||
             MailSubscriptionCurrentActionsFormat.IsCapture(item.PayloadSchemaVersion) ||
             StopRetentionAndVcardOriginFormat.IsCapture(item.PayloadSchemaVersion)))) return;
        var policy = MailCleaningCohortStorageFormat.SelectedBudget;
        var charge = checked(8192L + count * 24L + (retainValidation
            ? (policy.MaximumCohorts + policy.MaximumMembers + policy.MaximumBatches) * IntPtr.Size : 0));
        AdmitMemory(charge); cleaningControlMemory = charge;
        cleaningCohortEligibility = new byte[count]; cleaningCohortRows = new long[count]; cleaningCohortReceiverBytes = new long[count];
        if (retainValidation)
        {
            cleaningCohortParents = new CapturedCleaningParent?[checked((int)policy.MaximumCohorts)];
            cleaningCohortMembers = new CapturedCleaningMember?[checked((int)policy.MaximumMembers)];
            cleaningCohortBatches = new CapturedCleaningBatch?[checked((int)policy.MaximumBatches)];
        }
    }
    private void BeginMailCleaningCohortEligibility(int item, ProfileTransferSqlTableArchiveHeader header)
    {
        if (!retainValidation || !MailCleaningCohortTransferFormat.IsCohortTable(header.TableName)) return;
        if (!MailCleaningCohortRestorePolicy.IsSourceCatalog(header.SourceCatalog) ||
            (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(header.SourceCatalog) ||
             StopRetentionAndVcardOriginFormat.IsSourceCatalog(header.SourceCatalog)) &&
                !ProfileTransferCaptureArchiveCodec.HasSubscriptionCurrentActionsSyntax(observationSummary?.Header.SchemaVersion)) throw Invalid();
        if (cleaningCohortEligibility![item] != 0) throw Invalid();
        cleaningCohortEligibility[item] = 1;
    }
    // Pure actual-row grammar before retained DTO/model factories. Members
    // have no row-action selector; their real captured parent supplies it later.
    private static void RequireCleaningSourceRowContext(ProfileTransferSqlArchiveRow row)
    {
        MailCleaningCohortRestorePolicy.RequireRow(row);
        if (row.TableName != MailCleaningCohortStorageFormat.MembersTable)
            _ = MailCleaningCohortRestorePolicy.RowActionFormat(row);
    }
    private void CaptureMailCleaningCohortEligibility(int item, ProfileTransferCaptureTableObservation table,
        ProfileTransferSqlArchiveRow row, CancellationToken token)
    {
        if (!retainValidation || !MailCleaningCohortTransferFormat.IsCohortTable(row.TableName)) return;
        if (cleaningCohortEligibility![item] is not (1 or 2) || cleaningCohortRows![item] != row.SourceRowOrdinal) throw Invalid();
        cleaningCohortRows[item]++; token.ThrowIfCancellationRequested();
        if (cleaningCohortEligibility[item] == 2) return;
        var limits = MailCleaningCohortStorageFormat.SelectedBudget;
        var maximum = row.TableName == MailCleaningCohortStorageFormat.CohortsTable ? limits.MaximumCohorts :
            row.TableName == MailCleaningCohortStorageFormat.MembersTable ? limits.MaximumMembers : limits.MaximumBatches;
        var captured = row.TableName == MailCleaningCohortStorageFormat.CohortsTable ? cleaningParentCount :
            row.TableName == MailCleaningCohortStorageFormat.MembersTable ? cleaningMemberCount : cleaningBatchCount;
        if (IsConfiguredHistoricalSqlSource(table.SourceId) || !MailCleaningCohortRestorePolicy.IsSourceCatalog(row.SourceCatalog) ||
            table.ObservedRows > maximum || captured == maximum)
        { cleaningCohortEligibility[item] = 2; return; }
        RequireCleaningSourceRowContext(row);
        var validation = MailCleaningCohortRestorePolicy.RequiredValidationBytes(row, table.Encoding);
        if (validation > budget.MaximumOwnedMemoryBytes - initialMemory - transientMemory)
        { cleaningCohortEligibility[item] = 2; cleaningCohortOverCapacity = true; return; }
        // Same original input admission BEFORE any retained row model or copy.
        AdmitMemory(validation); cleaningValidationMemory = checked(cleaningValidationMemory + validation);
        cleaningCohortReceiverBytes![item] = checked(cleaningCohortReceiverBytes[item] +
            MailCleaningCohortRestorePolicy.RequiredReceiverBytes(row, table.Encoding, token));
        if (row.TableName == MailCleaningCohortStorageFormat.CohortsTable)
            cleaningCohortParents![cleaningParentCount++] = new(item, table.SourceId, MailCleaningCohortRestorePolicy.CaptureParent(row));
        else if (row.TableName == MailCleaningCohortStorageFormat.MembersTable)
            cleaningCohortMembers![cleaningMemberCount++] = new(item, table.SourceId, MailCleaningCohortRestorePolicy.CaptureMember(row));
        else
        {
            var batch = MailCleaningCohortRestorePolicy.CaptureBatchMetadata(row);
            if (cleaningBatchCount > 0 && cleaningCohortBatches![cleaningBatchCount-1] is { } previous &&
                (previous.Source != table.SourceId || CompareCleaningBatchKey(previous.Value, batch.CohortId, batch.Id) >= 0)) throw Invalid();
            cleaningCohortBatches![cleaningBatchCount++] = new(item, table.SourceId, batch);
        }
    }
    private void CompleteMailCleaningCohortEligibility(int item, ProfileTransferSqlTableArchiveHeader header, long rows)
    {
        if (!retainValidation || !MailCleaningCohortTransferFormat.IsCohortTable(header.TableName)) return;
        if (cleaningCohortEligibility![item] is not (1 or 2) || cleaningCohortRows![item] != rows) throw Invalid();
        cleaningCohortEligibility[item] += 2;
    }
    private bool LocalMailCleaningCohortEligible(int item, long rows) => !cleaningCohortOverCapacity &&
        cleaningCohortEligibility![item] == 3 && cleaningCohortRows![item] == rows;

    private void AdmitCleaningSqlModel(ProfileTransferDocumentArchiveCodec.DocumentDecodeFootprint footprint)
    {
        var bytes = checked(footprint.ModeledBytes + footprint.OwnedReferenceDestinations * IntPtr.Size);
        AdmitMemory(bytes); cleaningSqlModelMemory = checked(cleaningSqlModelMemory + bytes);
    }
    private void RetireCleaningSqlModelMemory()
    {
        transientMemory = checked(transientMemory - cleaningSqlModelMemory);
        cleaningSqlModelMemory = 0;
    }
    private int CleaningParentIndex(string id, ushort source)
    {
        for (var at = 0; at < cleaningParentCount; at++)
            if (cleaningCohortParents![at] is { } value && value.Source == source && value.Value.Id == id) return at;
        return -1;
    }
    private static int CompareCleaningBatchKey(MailCleaningCohortRestoreBatchMetadata value, string parentId, string batchId)
    {
        var parent = string.CompareOrdinal(value.CohortId, parentId);
        return parent != 0 ? parent : string.CompareOrdinal(value.Id, batchId);
    }
    private MailCleaningCohortRestoreBatchMetadata? CleaningBatch(string parentId, string batchId, ushort source)
    {
        var low = 0; var high = cleaningBatchCount-1;
        while (low <= high)
        {
            var at = low + (high-low)/2; var entry = cleaningCohortBatches![at]!;
            var order = CompareCleaningBatchKey(entry.Value, parentId, batchId);
            if (order == 0) return entry.Source == source ? entry.Value : null;
            if (order < 0) low = at+1; else high = at-1;
        }
        return null;
    }
    private bool MailCleaningCohortParentsSelected(bool[] accounts, ushort source)
    {
        if (cleaningCohortOverCapacity || cleaningPortableRows != cleaningBatchCount) return false;
        for (var at = 0; at < cleaningParentCount; at++)
        {
            var captured = cleaningCohortParents![at]!; var parent = captured.Value;
            if (captured.Source != source || parent.Phase != MailCleaningCohortPhase.ImportedInert &&
                parent.SourceEpoch != manifest.Source.DatabaseEpoch) return false;
            for (var earlier = 0; earlier < at; earlier++) if (cleaningCohortParents[earlier]!.Value.Id == parent.Id) return false;
            var matches = 0;
            for (var root = 0; root < mailRootCount; root++)
                if (mailRoots![root] is { Account: { } account } current && current.Source == source && accounts[current.Item] && account.Id == parent.OwnerAccountId) matches++;
            if (matches != 1) return false;
            long ordinal = 0, reviewed = 0, eligible = 0, protectedRows = 0, unknown = 0, changed = 0;
            for (var memberAt = 0; memberAt < cleaningMemberCount; memberAt++)
            {
                var member = cleaningCohortMembers![memberAt]!;
                if (member.Value.CohortId != parent.Id) continue;
                var value = member.Value.Value;
                if (member.Source != source || value.Ordinal != ordinal++ || value.ReviewGeneration != parent.ReviewGeneration) return false;
                MailCleaningCohortRestorePolicy.RequireMemberActionShape(parent,member.Value);
                switch (value.Review)
                {
                    case MailCleaningMemberReview.Unreviewed: break;
                    case MailCleaningMemberReview.Eligible: reviewed++; eligible++; break;
                    case MailCleaningMemberReview.Protected: reviewed++; protectedRows++; break;
                    case MailCleaningMemberReview.Unknown: reviewed++; unknown++; break;
                    case MailCleaningMemberReview.ChangedMissing: reviewed++; changed++; break;
                    default: return false;
                }
            }
            if (ordinal != parent.FrozenCount || reviewed != parent.ReviewedCount || eligible != parent.EligibleCount ||
                protectedRows != parent.ProtectedCount || unknown != parent.UnknownCount || changed != parent.ChangedCount) return false;
        }
        for (var at = 0; at < cleaningMemberCount; at++)
        {
            var member = cleaningCohortMembers![at]!;
            if (member.Source != source || CleaningParentIndex(member.Value.CohortId, source) < 0) return false;
            if (member.Value.Value.BatchId is not { } batchId) continue;
            var batch = CleaningBatch(member.Value.CohortId, batchId, source);
            if (batch is null || member.Value.Value.Ordinal < batch.FirstOrdinal ||
                member.Value.Value.Ordinal >= batch.FirstOrdinal + batch.MemberCount) return false;
        }
        for (var at = 0; at < cleaningBatchCount; at++)
        {
            var captured = cleaningCohortBatches![at]!; var batch = captured.Value;
            var parentAt = CleaningParentIndex(batch.CohortId, source);
            if (captured.Source != source || parentAt < 0) return false;
            var parent = cleaningCohortParents![parentAt]!.Value;
            if (batch.SourceCatalog != parent.SourceCatalog || batch.RowActionFormat != parent.RowActionFormat ||
                (batch.RowActionFormat == 2 && (batch.DestinationFolderId is null) != !MailSubscriptionCurrentActionsFormat.HasMove(parent.Actions)) ||
                batch.FirstOrdinal > parent.FrozenCount - batch.MemberCount || batch.ParentRevision > parent.SourceRevision ||
                batch.ReviewGeneration > parent.ReviewGeneration || batch.MembershipFingerprint != parent.MembershipFingerprint ||
                batch.ReviewGeneration == parent.ReviewGeneration && (batch.ReviewFingerprint != parent.ReviewFingerprint ||
                    batch.UsesPublishedHeaders != parent.UsesPublishedHeaders)) return false;
        }
        return true;
    }
    private void RetireMailCleaningCohortEligibility()
    {
        if (cleaningCohortEligibility is not null) Array.Clear(cleaningCohortEligibility);
        if (cleaningCohortRows is not null) Array.Clear(cleaningCohortRows);
        if (cleaningCohortReceiverBytes is not null) Array.Clear(cleaningCohortReceiverBytes);
        if (cleaningCohortParents is not null) Array.Clear(cleaningCohortParents);
        if (cleaningCohortMembers is not null) Array.Clear(cleaningCohortMembers);
        if (cleaningCohortBatches is not null) Array.Clear(cleaningCohortBatches);
        cleaningCohortEligibility = null; cleaningCohortRows = cleaningCohortReceiverBytes = null;
        cleaningCohortParents = null; cleaningCohortMembers = null; cleaningCohortBatches = null;
        cleaningParentCount = cleaningMemberCount = cleaningBatchCount = cleaningPortableRows = 0;
        transientMemory = checked(transientMemory - cleaningControlMemory - cleaningValidationMemory);
        cleaningControlMemory = cleaningValidationMemory = 0;
    }
}
