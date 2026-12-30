// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// Historical row data only. These records cannot issue an account, publisher,
// original source, replay witness or approval, including after an inert import.
public sealed record MailCleaningCohortRestoreParent(
    string Id, string OwnerAccountId, string SourceEpoch,
    OriginalMailingListCleaningScope Scope, string MembershipFingerprint,
    long FrozenCount, long FolderCount, long UnknownListCount,
    long Revision, long ReviewGeneration, string? ReviewFingerprint,
    long ReviewedCount, long EligibleCount, long ProtectedCount, long UnknownCount, long ChangedCount,
    string? DestinationFolderId, string? DestinationProviderPath, string? DestinationDisplayName,
    bool UsesPublishedHeaders, MailCleaningCohortPhase Phase,
    long HeaderBytes, long MemberBytes, long IntentBytes, long ReceiptBytes,
    string? OriginalCohortId, string? OriginalDatabaseEpoch, long? OriginalRevision, MailCleaningCohortPhase? OriginalPhase)
{
    public int SourceCatalog { get; init; } = MailCleaningCohortStorageFormat.SourceCatalog;
    public int RowActionFormat { get; init; } = 1;
    public MailSubscriptionCurrentActions Actions { get; init; } = MailSubscriptionCurrentActions.Move;
    public string SourceLinkedCohortId => OriginalCohortId ?? Id;
    public long SourceRevision => OriginalRevision ?? Revision;
    public override string ToString() => "Historical frozen-list parent; identities omitted.";
}

public sealed record MailCleaningCohortRestoreMember(string CohortId, OriginalMailingListFrozenMember Value)
{
    public int SourceCatalog { get; init; } = MailCleaningCohortStorageFormat.SourceCatalog;
    public MailSubscriptionCurrentActionMemberState? Read => Value.CurrentActionRead;
    public override string ToString() => "Historical frozen-list member; identities omitted.";
}

public sealed record MailCleaningCohortRestoreBatchMetadata(
    string CohortId, string Id, long FirstOrdinal, int MemberCount, long ParentRevision, long ReviewGeneration,
    string MembershipFingerprint, string ReviewFingerprint, string? DestinationFolderId, string? DestinationProviderPath,
    bool UsesPublishedHeaders, string IntentFingerprint, string? ReceiptFingerprint,
    MailCleaningCohortBatchPhase Phase, long Revision, bool FilePublicationKnown, bool PhysicalSettlementKnown,
    bool FileRetirementKnown, MailCleaningCohortBatchPhase? OriginalPhase, long HeaderBytes,
    int PortableIntentBytes, int PortableReceiptBytes)
{
    public int SourceCatalog { get; init; } = MailCleaningCohortStorageFormat.SourceCatalog;
    public int RowActionFormat { get; init; } = 1;
    public override string ToString() => "Historical frozen-list batch metadata; identities omitted.";
}

/// <summary>Product row/type/field and destination-byte policy. The original
/// row codec has already framed the row; this is not another wire/JSON parser.</summary>
public static class MailCleaningCohortRestorePolicy
{
    private static InvalidDataException Invalid() => new("The inert frozen-list row is not a supported complete shape.");

    public static IReadOnlyList<ProfileLogicalSqlColumn> ColumnsForSourceCatalog(string table, int sourceCatalog)
    {
        if (MailCleaningCohortStorageFormat.IsSourceCatalog(sourceCatalog)) return table switch
        {
            MailCleaningCohortStorageFormat.CohortsTable => MailCleaningCohortTransferFormat.CohortColumns,
            MailCleaningCohortStorageFormat.MembersTable => MailCleaningCohortTransferFormat.MemberColumns,
            MailCleaningCohortStorageFormat.BatchesTable => MailCleaningCohortTransferFormat.BatchColumns,
            _ => throw Invalid()
        };
        if (!MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) &&
            !StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog)) throw Invalid();
        return table switch
        {
            MailCleaningCohortStorageFormat.CohortsTable => MailSubscriptionCurrentActionsTransferFormat.CohortColumns,
            MailCleaningCohortStorageFormat.MembersTable => MailSubscriptionCurrentActionsTransferFormat.MemberColumns,
            MailCleaningCohortStorageFormat.BatchesTable => MailSubscriptionCurrentActionsTransferFormat.BatchColumns,
            _ => throw Invalid()
        };
    }
    public static bool IsSourceCatalog(int sourceCatalog) => MailCleaningCohortStorageFormat.IsSourceCatalog(sourceCatalog) ||
        MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) ||
        StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog);
    public static int RowActionFormat(ProfileTransferSqlArchiveRow row) =>
        MailSubscriptionCurrentActionsFormat.IsSourceCatalog(row.SourceCatalog) ||
        StopRetentionAndVcardOriginFormat.IsSourceCatalog(row.SourceCatalog)
            ? checked((int)Number(row, "row_action_format", 1, 2)!.Value) : 1;

    public static void RequireRow(ProfileTransferSqlArchiveRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!IsSourceCatalog(row.SourceCatalog) || row.SourceRowId is not null) throw Invalid();
        var columns = ColumnsForSourceCatalog(row.TableName, row.SourceCatalog);
        var policy = ProfileTransferSqlCarrierPolicy.Specification(row.TableName, row.SourceCatalog);
        if (row.SourceSchemaSha256 != policy.SchemaSha256 || row.Fields.Count != columns.Count || policy.Columns.Count != columns.Count) throw Invalid();
        for (var at = 0; at < columns.Count; at++)
        {
            var value = row.Fields[at].Value;
            if (row.Fields[at].Name != columns[at].Name || value.Disposition != policy.Columns[at].Disposition || value.RelationKind is not null) throw Invalid();
            if (value.Kind == ProfileTransferSqlValueKind.Null)
            {
                if (value.Presence != ProfileTransferSqlPresence.Null || value.NumberBits != 0 || value.Text is not null || !value.Bytes.IsEmpty) throw Invalid();
            }
            else if (columns[at].DeclaredType == "integer")
            {
                if (value.Kind != ProfileTransferSqlValueKind.Integer || value.Presence != ProfileTransferSqlPresence.Present || value.Text is not null || !value.Bytes.IsEmpty) throw Invalid();
            }
            else if (columns[at].DeclaredType == "text")
            {
                if (value.Kind != ProfileTransferSqlValueKind.Text || value.Text is not { } text || value.NumberBits != 0 || !value.Bytes.IsEmpty ||
                    value.Presence != (text.Length == 0 ? ProfileTransferSqlPresence.Empty : ProfileTransferSqlPresence.Present)) throw Invalid();
            }
            else if (columns[at].DeclaredType == "blob")
            {
                if (row.TableName != MailCleaningCohortStorageFormat.BatchesTable ||
                    value.Kind != ProfileTransferSqlValueKind.Blob || value.Disposition != ProfileTransferSqlDisposition.InertCleaningBatchDocument ||
                    value.Presence != ProfileTransferSqlPresence.Present || value.Text is not null || value.NumberBits != 0 ||
                    value.Bytes.IsEmpty || value.Bytes.Length > MailCleaningCohortTransferFormat.MaximumRetainedJsonBytes(columns[at].Name)) throw Invalid();
            }
            else throw Invalid();
        }
    }

    private static ProfileTransferSqlValue Field(ProfileTransferSqlArchiveRow row, string name)
    {
        foreach (var field in row.Fields) if (field.Name == name) return field.Value;
        throw Invalid();
    }
    private static string? Text(ProfileTransferSqlArchiveRow row, string name, int maximum, bool optional = false, bool reference = true)
    {
        var value = Field(row, name);
        if (optional && value.Kind == ProfileTransferSqlValueKind.Null) return null;
        if (value.Kind != ProfileTransferSqlValueKind.Text || value.Text is not { } text || text.Length > maximum ||
            reference && !OriginalCleaningDurableFormat.IsFolderReference(text)) throw Invalid();
        return text;
    }
    private static long? Number(ProfileTransferSqlArchiveRow row, string name, long minimum, long maximum = long.MaxValue, bool optional = false)
    {
        var value = Field(row, name);
        if (optional && value.Kind == ProfileTransferSqlValueKind.Null) return null;
        if (value.Kind != ProfileTransferSqlValueKind.Integer || value.NumberBits < minimum || value.NumberBits > maximum) throw Invalid();
        return value.NumberBits;
    }
    private static string Identity(ProfileTransferSqlArchiveRow row, string name)
    {
        var value = Text(row, name, 32)!;
        if (!MailCleaningCohortStorageFormat.IsCanonicalId(value)) throw Invalid();
        return value;
    }
    private static string? OptionalIdentity(ProfileTransferSqlArchiveRow row, string name)
    {
        var value = Text(row, name, 32, optional: true);
        if (value is not null && !MailCleaningCohortStorageFormat.IsCanonicalId(value)) throw Invalid();
        return value;
    }
    private static string? Hash(ProfileTransferSqlArchiveRow row, string name, bool optional = false)
    {
        var value = Text(row, name, 64, optional);
        if (value is not null && !MailCleaningCohortStorageFormat.IsHash(value)) throw Invalid();
        return value;
    }
    private static T Phase<T>(ProfileTransferSqlArchiveRow row, string name) where T : struct, Enum
    {
        var text = Text(row, name, 32)!;
        if (!Enum.TryParse<T>(text, out var result) || !Enum.IsDefined(result) || result.ToString() != text) throw Invalid();
        return result;
    }
    private static T? OptionalPhase<T>(ProfileTransferSqlArchiveRow row, string name) where T : struct, Enum =>
        Field(row, name).Kind == ProfileTransferSqlValueKind.Null ? null : Phase<T>(row, name);

    // Pure pre-factory dimensions. The caller admits these independently in
    // original input and target ledgers; there is no GC/disposal refund here.
    public static long EncodedMetadataBytes(ProfileTransferSqlArchiveRow row, ProfileLogicalSqlTextEncoding encoding)
    {
        RequireRow(row);
        long total = 0;
        foreach (var field in row.Fields)
            total = checked(total + (field.Value.Kind switch
            {
                ProfileTransferSqlValueKind.Null => 0,
                ProfileTransferSqlValueKind.Integer => 8,
                ProfileTransferSqlValueKind.Text => encoding == ProfileLogicalSqlTextEncoding.Utf8
                    ? MailCleaningCohortStorageFormat.StrictUtf8ByteCount(field.Value.Text!) : 2L * field.Value.Text!.Length,
                ProfileTransferSqlValueKind.Blob => field.Value.Bytes.Length,
                _ => throw Invalid()
            }));
        return total;
    }
    public static long RequiredValidationBytes(ProfileTransferSqlArchiveRow row, ProfileLogicalSqlTextEncoding encoding) =>
        checked(4L * EncodedMetadataBytes(row, encoding) + 256 + 32L * row.Fields.Count);
    public static long RequiredReceiverBytes(ProfileTransferSqlArchiveRow row, ProfileLogicalSqlTextEncoding encoding, CancellationToken token = default)
    {
        var targetColumns = ColumnsForSourceCatalog(row.TableName, MailSubscriptionCurrentActionsFormat.SourceCatalog).Count;
        var bytes = checked(16L * EncodedMetadataBytes(row, encoding) + 32768 + 512L * Math.Max(row.Fields.Count, targetColumns));
        foreach (var field in row.Fields)
        {
            if (field.Value.Kind != ProfileTransferSqlValueKind.Blob) continue;
            var footprint = ProfileTransferDocumentArchiveCodec.InspectCleaningSqlPortableValue(
                field.Name, field.Value.Bytes.Span, token, row.SourceCatalog, RowActionFormat(row));
            // Source row decode, native parameter copy and genuine target
            // readback can overlap; both inert graphs are separate destinations.
            bytes = checked(bytes + 2L * (footprint.ModeledBytes + footprint.OwnedReferenceDestinations * IntPtr.Size) +
                4L * field.Value.Bytes.Length);
        }
        return bytes;
    }

    public static MailCleaningCohortRestoreParent CaptureParent(ProfileTransferSqlArchiveRow row)
    {
        RequireRow(row);
        if (row.TableName != MailCleaningCohortStorageFormat.CohortsTable) throw Invalid();
        var budget = MailCleaningCohortStorageFormat.SelectedBudget;
        var result = new MailCleaningCohortRestoreParent(Identity(row,"id"),Text(row,"owner_account_id",1000)!,Identity(row,"source_epoch"),
            new(Text(row,"source_account_id",1000)!,Identity(row,"source_account_incarnation"),Identity(row,"source_account_generation"),
                Phase<MailProviderKind>(row,"source_provider_kind"),Text(row,"source_folder_id",4096)!,Text(row,"observed_list_id",ObservedMailingListIdentity.MaximumCharacters)!),
            Hash(row,"membership_sha256")!,Number(row,"frozen_count",0,budget.MaximumMembers)!.Value,
            Number(row,"folder_count",0)!.Value,Number(row,"unknown_list_count",0)!.Value,
            Number(row,"revision",1)!.Value,Number(row,"review_generation",0)!.Value,Hash(row,"review_sha256",true),
            Number(row,"reviewed_count",0)!.Value,Number(row,"eligible_count",0)!.Value,Number(row,"protected_count",0)!.Value,
            Number(row,"unknown_count",0)!.Value,Number(row,"changed_count",0)!.Value,
            Text(row,"destination_folder_id",4096,true),Text(row,"destination_provider_path",4096,true),Text(row,"destination_display_name",16384,true,reference:false),
            Number(row,"uses_published_headers",0,1)==1,Phase<MailCleaningCohortPhase>(row,"phase"),
            Number(row,"header_bytes",0,budget.MaximumParentBytes)!.Value,Number(row,"member_bytes",0,budget.MaximumMemberBytes)!.Value,
            Number(row,"intent_bytes",0,budget.MaximumIntentBytes)!.Value,Number(row,"receipt_bytes",0,budget.MaximumReceiptBytes)!.Value,
            OptionalIdentity(row,"original_cohort_id"),OptionalIdentity(row,"original_database_epoch"),Number(row,"original_revision",1,optional:true),
            OptionalPhase<MailCleaningCohortPhase>(row,"original_phase"))
        {
            SourceCatalog = row.SourceCatalog, RowActionFormat = RowActionFormat(row),
            Actions = MailSubscriptionCurrentActionsFormat.IsSourceCatalog(row.SourceCatalog) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(row.SourceCatalog)
                ? (MailSubscriptionCurrentActions)Number(row,"requested_actions",1,3)!.Value : MailSubscriptionCurrentActions.Move
        };
        if (result.RowActionFormat == 1 && result.Actions != MailSubscriptionCurrentActions.Move ||
            !MailSubscriptionCurrentActionsFormat.IsActions(result.Actions) ||
            result.RowActionFormat == 2 && !MailSubscriptionCurrentActionsFormat.HasMove(result.Actions) && result.DestinationFolderId is not null)
            throw Invalid();
        if (result.FolderCount < result.FrozenCount || result.UnknownListCount > result.FolderCount - result.FrozenCount || result.ReviewedCount > result.FrozenCount ||
            result.EligibleCount > result.ReviewedCount || result.ProtectedCount > result.ReviewedCount ||
            result.UnknownCount > result.ReviewedCount || result.ChangedCount > result.ReviewedCount ||
            result.EligibleCount + result.ProtectedCount + result.UnknownCount + result.ChangedCount != result.ReviewedCount ||
            (result.DestinationFolderId is null) != (result.DestinationProviderPath is null) ||
            (result.DestinationFolderId is null) != (result.DestinationDisplayName is null) ||
            (result.Phase == MailCleaningCohortPhase.ImportedInert
                ? result.OriginalPhase is null || result.OriginalRevision is null
                : result.OriginalPhase is not null || result.OriginalRevision is not null) ||
            result.Phase is MailCleaningCohortPhase.ReviewComplete or MailCleaningCohortPhase.Approved &&
                (result.ReviewedCount != result.FrozenCount || result.ReviewFingerprint is null)) throw Invalid();
        return result;
    }

    public static MailCleaningCohortRestoreMember CaptureMember(ProfileTransferSqlArchiveRow row)
    {
        RequireRow(row);
        if (row.TableName != MailCleaningCohortStorageFormat.MembersTable) throw Invalid();
        var member = new OriginalMailingListFrozenMember(Number(row,"ordinal",0,MailCleaningCohortStorageFormat.SelectedBudget.MaximumMembers-1)!.Value,
            Text(row,"message_id",1000)!,Identity(row,"message_incarnation"),Number(row,"review_generation",0)!.Value,
            Phase<MailCleaningMemberReview>(row,"review_state"),Hash(row,"review_sha256",true),OptionalIdentity(row,"batch_id"),
            Phase<MailCleaningMemberOutcome>(row,"outcome"),Text(row,"operation_id",40,true),Text(row,"queue_operation_id",2048,true),
            OptionalIdentity(row,"committed_placement_generation"),Number(row,"physical_settlement_known",0,1)==1,Number(row,"cleanup_held",0,1)==1);
        if (member.Review != MailCleaningMemberReview.Unreviewed && member.ReviewFingerprint is null ||
            member.OperationId is not null && !MailCleaningCohortStorageFormat.IsOperationId(member.OperationId) ||
            member.Outcome == MailCleaningMemberOutcome.ProviderQueued && member.QueueOperationId is null ||
            member.Outcome is MailCleaningMemberOutcome.LocalCommitted or MailCleaningMemberOutcome.ProviderQueued && member.CommittedPlacementGeneration is null)
            throw Invalid();
        if (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(row.SourceCatalog) ||
            StopRetentionAndVcardOriginFormat.IsSourceCatalog(row.SourceCatalog))
            member = member with { CurrentActionRead = CaptureReadObservation(row) };
        return new(Identity(row,"cohort_id"),member) { SourceCatalog = row.SourceCatalog };
    }
    private static MailSubscriptionCurrentActionMemberState CaptureReadObservation(ProfileTransferSqlArchiveRow row)
    {
        var before = Number(row,"read_before_is_read",0,1,true);
        var value = new MailSubscriptionCurrentActionMemberState(Text(row,"read_operation_id",41,true),
            Phase<MailSubscriptionReadLocalOutcome>(row,"read_local_outcome"), before is null ? null : before == 1,
            OptionalIdentity(row,"read_source_placement_generation"),Text(row,"read_queue_operation_id",41,true),
            Number(row,"read_physical_settlement_known",0,1)==1,Number(row,"read_cleanup_held",0,1)==1,
            Phase<MailSubscriptionReadProviderObservation>(row,"read_provider_observation"),
            Number(row,"read_provider_terminal_known",0,1)==1,Number(row,"read_provider_retirement_known",0,1)==1,
            Number(row,"read_provider_cleanup_held",0,1)==1,Text(row,"read_provider_folder_path",4096,true),
            Text(row,"read_provider_message_id",4096,true),
            Number(row,"read_provider_uid_validity",1,uint.MaxValue,true) is { } validity ? checked((uint)validity) : null);
        if (value.ReadOperationId is not null && !MailSubscriptionCurrentActionsFormat.IsReadOperationId(value.ReadOperationId) ||
            value.ReadQueueOperationId is not null && value.ReadQueueOperationId != value.ReadOperationId ||
            value.ReadLocalOutcome == MailSubscriptionReadLocalOutcome.AlreadyRead && value.ReadBeforeIsRead is not true ||
            value.ReadLocalOutcome == MailSubscriptionReadLocalOutcome.Committed && value.ReadBeforeIsRead is not false ||
            value.ReadLocalOutcome == MailSubscriptionReadLocalOutcome.Unconfirmed && value.ReadPhysicalSettlementKnown ||
            value.ReadProviderRetirementKnown && !value.ReadProviderTerminalKnown ||
            value.ReadProviderObservation is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead &&
                (value.ReadQueueOperationId is null || !value.ReadProviderTerminalKnown || value.ReadProviderFolderPath is null || value.ReadProviderMessageId is null) ||
            value.ReadProviderObservation == MailSubscriptionReadProviderObservation.Pending && value.ReadQueueOperationId is null ||
            value.ReadProviderObservation == MailSubscriptionReadProviderObservation.NotQueued &&
                (value.ReadQueueOperationId is not null || value.ReadProviderTerminalKnown || value.ReadProviderRetirementKnown ||
                    value.ReadProviderFolderPath is not null || value.ReadProviderMessageId is not null || value.ReadProviderUidValidity is not null)) throw Invalid();
        return value;
    }

    public static MailCleaningCohortRestoreBatchMetadata CaptureBatchMetadata(ProfileTransferSqlArchiveRow row)
    {
        RequireRow(row);
        if (row.TableName != MailCleaningCohortStorageFormat.BatchesTable) throw Invalid();
        var intent = Field(row,"intent_json"); var receipt = Field(row,"receipt_json");
        var actionFormat = RowActionFormat(row);
        var result = new MailCleaningCohortRestoreBatchMetadata(Identity(row,"cohort_id"),Identity(row,"id"),
            Number(row,"first_ordinal",0)!.Value,checked((int)Number(row,"member_count",1,MailCleaningCohortStorageFormat.MaximumChildRows)!.Value),
            Number(row,"parent_revision",1)!.Value,Number(row,"review_generation",1)!.Value,
            Hash(row,"membership_sha256")!,Hash(row,"review_sha256")!,Text(row,"destination_folder_id",4096,actionFormat==2),
            Text(row,"destination_provider_path",4096,actionFormat==2),Number(row,"uses_published_headers",0,1)==1,
            Hash(row,"intent_sha256")!,Hash(row,"receipt_sha256",true),Phase<MailCleaningCohortBatchPhase>(row,"phase"),
            Number(row,"revision",1)!.Value,Number(row,"file_publication_known",0,1)==1,
            Number(row,"physical_settlement_known",0,1)==1,Number(row,"file_retirement_known",0,1)==1,
            OptionalPhase<MailCleaningCohortBatchPhase>(row,"original_phase"),
            Number(row,"header_bytes",0,MailCleaningCohortStorageFormat.SelectedBudget.MaximumBatchBytes)!.Value,
            intent.Bytes.Length,receipt.Bytes.Length) { SourceCatalog = row.SourceCatalog, RowActionFormat = actionFormat };
        if ((result.DestinationFolderId is null) != (result.DestinationProviderPath is null)) throw Invalid();
        if (intent.Kind != ProfileTransferSqlValueKind.Blob ||
            (receipt.Kind == ProfileTransferSqlValueKind.Null) != (result.ReceiptFingerprint is null) ||
            result.FirstOrdinal > long.MaxValue-result.MemberCount ||
            (result.Phase == MailCleaningCohortBatchPhase.ImportedInert
                ? result.OriginalPhase is null : result.OriginalPhase is not null) ||
            (result.OriginalPhase ?? result.Phase) == MailCleaningCohortBatchPhase.Settled &&
                (receipt.Kind != ProfileTransferSqlValueKind.Blob || result.ReceiptFingerprint is null ||
                 !result.FilePublicationKnown || !result.PhysicalSettlementKnown || !result.FileRetirementKnown)) throw Invalid();
        // Root's original portable-fragment owner validates and decodes the
        // transformed inert graph separately. Source digests stay historical:
        // they are never falsely compared with transformed portable bytes.
        return result;
    }

    private static ProfileTransferDocumentValue PortableField(ProfileTransferDocumentValue value, string name)
    {
        if (value.Kind != ProfileTransferDocumentValueKind.Object) throw Invalid();
        foreach (var field in value.Fields) if (field.Name == name) return field.Value;
        throw Invalid();
    }
    private static string PortableText(ProfileTransferDocumentValue value, string name)
    {
        var field = PortableField(value, name);
        return field.Kind == ProfileTransferDocumentValueKind.Text && field.Text is { } text ? text : throw Invalid();
    }
    private static long PortableNumber(ProfileTransferDocumentValue value, string name)
    {
        var field = PortableField(value, name);
        return field.Kind == ProfileTransferDocumentValueKind.Number && long.TryParse(field.Text,
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var result) && result >= 0
            ? result : throw Invalid();
    }

    private static long PortableUnconfirmedCount(ProfileTransferDocumentValue value)
    {
        // The original V3/V5 JSON contract omits this one known default-zero
        // member. Other counts remain required and retain their strict checks.
        foreach (var field in value.Fields)
            if (field.Name == "unconfirmedCount") return PortableNumber(value, "unconfirmedCount");
        return 0;
    }

    private static void RequirePortableReceiptHeader(ProfileTransferDocumentValue value,
        ProfileTransferDocumentValue admittedIntent)
    {
        foreach (var name in new[] { "groupId", "groupTitle", "actionKey", "actionLabel" })
            if (PortableText(admittedIntent, name) != PortableText(value, name)) throw Invalid();
        if (!DateTimeOffset.TryParse(PortableText(admittedIntent, "admittedAtUtc"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var admittedAt) ||
            !DateTimeOffset.TryParse(PortableText(value, "startedAtUtc"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var startedAt) || admittedAt != startedAt) throw Invalid();
    }

    public static void RequireMemberActionShape(MailCleaningCohortRestoreParent parent,
        MailCleaningCohortRestoreMember member)
    {
        if (parent.SourceCatalog != member.SourceCatalog || member.CohortId != parent.Id) throw Invalid();
        RequireMemberActionShape(parent, member.Value);
    }
    private static void RequireMemberActionShape(MailCleaningCohortRestoreParent parent,
        OriginalMailingListFrozenMember member)
    {
        if (!MailSubscriptionCurrentActionsFormat.IsSourceCatalog(parent.SourceCatalog) &&
            !StopRetentionAndVcardOriginFormat.IsSourceCatalog(parent.SourceCatalog))
        { if (member.CurrentActionRead is not null) throw Invalid(); return; }
        var read = member.CurrentActionRead ?? throw Invalid();
        if (parent.Scope.ExpectedProviderKind == MailProviderKind.ImapSmtp &&
            read.ReadProviderObservation is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead &&
            read.ReadProviderUidValidity is null) throw Invalid();
        if (!MailSubscriptionCurrentActionsFormat.HasRead(parent.Actions) &&
            (read.ReadLocalOutcome != MailSubscriptionReadLocalOutcome.NotRequested || read.ReadOperationId is not null ||
             read.ReadBeforeIsRead is not null || read.ReadSourcePlacementGeneration is not null || read.ReadQueueOperationId is not null ||
             read.ReadPhysicalSettlementKnown || read.ReadCleanupHeld || read.ReadProviderObservation != MailSubscriptionReadProviderObservation.NotQueued ||
             read.ReadProviderTerminalKnown || read.ReadProviderRetirementKnown || read.ReadProviderCleanupHeld ||
             read.ReadProviderFolderPath is not null || read.ReadProviderMessageId is not null || read.ReadProviderUidValidity is not null)) throw Invalid();
        if (parent.RowActionFormat == 2 && !MailSubscriptionCurrentActionsFormat.HasMove(parent.Actions) &&
            (member.OperationId is not null || member.QueueOperationId is not null ||
             member.CommittedPlacementGeneration is not null ||
             member.Outcome is not (MailCleaningMemberOutcome.Excluded or MailCleaningMemberOutcome.Unentered))) throw Invalid();
    }

    private static string? PortableOptionalText(ProfileTransferDocumentValue value, string name) =>
        PortableField(value, name).Kind == ProfileTransferDocumentValueKind.Null ? null : PortableText(value, name);

    private static void RequirePortableCurrentActionValue(string column, ProfileTransferDocumentValue value,
        MailCleaningCohortRestoreBatchMetadata batch, MailCleaningCohortRestoreParent parent,
        IReadOnlyList<OriginalMailingListFrozenMember> members, CancellationToken token,
        ProfileTransferDocumentValue? admittedIntent)
    {
        if (members.Count != batch.MemberCount) throw Invalid();
        for (var at = 0; at < members.Count; at++)
        {
            RequireMemberActionShape(parent, members[at]);
            if (members[at].Ordinal != batch.FirstOrdinal + at) throw Invalid();
        }
        var receipt = column == "receipt_json";
        var variant = PortableField(value, receipt ? "currentActionsReceipt" : "currentActionsPlan");
        var link = PortableField(variant, "link"); var rows = PortableField(variant, "rows");
        var identity = PortableField(value, "id");
        if (identity.Kind != ProfileTransferDocumentValueKind.ArchiveHistoricalReference ||
            identity.HistoricalKind != ProfileTransferDocumentRelationKind.CleaningBatchEpisode ||
            ProfileTransferDocumentArchiveCodec.CurrentActionEnum<MailSubscriptionCurrentActions>(link,"actions") != parent.Actions ||
            PortableNumber(link,"firstOrdinal") != batch.FirstOrdinal || PortableNumber(link,"memberCount") != batch.MemberCount ||
            PortableNumber(link,"parentRevision") != batch.ParentRevision || PortableNumber(link,"reviewGeneration") != batch.ReviewGeneration ||
            ProfileTransferDocumentArchiveCodec.CurrentActionBoolean(link,"usesPublishedHeaders") != batch.UsesPublishedHeaders ||
            PortableOptionalText(link,"destinationFolderId") != batch.DestinationFolderId ||
            PortableOptionalText(link,"destinationProviderPath") != batch.DestinationProviderPath ||
            (batch.DestinationFolderId is null) != !MailSubscriptionCurrentActionsFormat.HasMove(parent.Actions)) throw Invalid();
        ProfileTransferDocumentValue? admittedRows = null;
        if (receipt)
        {
            if (admittedIntent is null || PortableField(admittedIntent,"id").Text != identity.Text) throw Invalid();
            ProfileTransferDocumentArchiveCodec.ValidateCleaningSqlValue("intent_json",admittedIntent,token,batch.SourceCatalog,batch.RowActionFormat);
            var admitted = PortableField(admittedIntent,"currentActionsPlan"); admittedRows = PortableField(admitted,"rows");
            if (admittedRows.Items.Count != rows.Items.Count) throw Invalid();
            RequirePortableReceiptHeader(value, admittedIntent);
        }
        for (var at = 0; at < rows.Items.Count; at++)
        {
            token.ThrowIfCancellationRequested(); var row = rows.Items[at];
            var ordinal = PortableNumber(row,"ordinal");
            if (ordinal < batch.FirstOrdinal || ordinal >= batch.FirstOrdinal + batch.MemberCount) throw Invalid();
            var member = members[checked((int)(ordinal - batch.FirstOrdinal))];
            if (PortableText(row,"accountId") != parent.Scope.AccountId || PortableText(row,"messageId") != member.MessageId) throw Invalid();
            ProfileTransferDocumentValue? admittedRow = null;
            if (receipt)
            {
                admittedRow = admittedRows!.Items[at];
                if (PortableNumber(admittedRow,"ordinal") != ordinal || PortableText(admittedRow,"accountId") != PortableText(row,"accountId") ||
                    PortableText(admittedRow,"messageId") != PortableText(row,"messageId")) throw Invalid();
            }
            if (MailSubscriptionCurrentActionsFormat.HasRead(parent.Actions))
            {
                var read = PortableField(row,"read"); var actual = member.CurrentActionRead ?? throw Invalid();
                if (receipt)
                {
                    var local = ProfileTransferDocumentArchiveCodec.CurrentActionEnum<MailSubscriptionReadLocalOutcome>(read,"localOutcome");
                    var provider = ProfileTransferDocumentArchiveCodec.CurrentActionEnum<MailSubscriptionReadProviderObservation>(read,"providerObservation");
                    var before = PortableField(read,"actualBeforeIsRead");
                    var queued = ProfileTransferDocumentArchiveCodec.CurrentActionQueuePresent(PortableField(read,"queueOperationId"));
                    // A stored receipt may precede later provider/cleanup progress.
                    // Preserve it as that historical observation; known positive
                    // local/terminal facts must not contradict the actual member.
                    if (queued && actual.ReadQueueOperationId is null ||
                        local is MailSubscriptionReadLocalOutcome.Committed or MailSubscriptionReadLocalOutcome.AlreadyRead &&
                            (actual.ReadLocalOutcome != local || before.Kind != ProfileTransferDocumentValueKind.Boolean || actual.ReadBeforeIsRead != before.Boolean) ||
                        ProfileTransferDocumentArchiveCodec.CurrentActionBoolean(read,"physicalSettlementKnown") && !actual.ReadPhysicalSettlementKnown ||
                        ProfileTransferDocumentArchiveCodec.CurrentActionBoolean(read,"providerTerminalKnown") && !actual.ReadProviderTerminalKnown ||
                        ProfileTransferDocumentArchiveCodec.CurrentActionBoolean(read,"providerRetirementKnown") && !actual.ReadProviderRetirementKnown ||
                        provider is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead &&
                            actual.ReadProviderObservation is not (MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead)) throw Invalid();
                    if (local is MailSubscriptionReadLocalOutcome.Committed or MailSubscriptionReadLocalOutcome.AlreadyRead &&
                        ProfileTransferDocumentArchiveCodec.CurrentActionBoolean(PortableField(PortableField(admittedRow!,"read"),"request"),"expectedCurrentValue") != before.Boolean)
                        throw Invalid();
                }
            }
            if (MailSubscriptionCurrentActionsFormat.HasMove(parent.Actions) && receipt)
            {
                var move = PortableField(row,"move"); var admittedMove = PortableField(admittedRow!,"move");
                if (PortableText(move,"operationKind") != PortableText(admittedMove,"operationKind")) throw Invalid();
                var state = ProfileTransferDocumentArchiveCodec.CurrentActionEnum<CleaningOperationItemState>(move,"state");
                if (OriginalCleaningBatchPolicy.ClassifyCurrentActionRow(MailSubscriptionCurrentActions.Move,null,state).Completed &&
                    member.Outcome is not (MailCleaningMemberOutcome.LocalCommitted or MailCleaningMemberOutcome.ProviderQueued) ||
                    ProfileTransferDocumentArchiveCodec.CurrentActionQueuePresent(PortableField(move,"queueOperationId")) && member.QueueOperationId is null)
                    throw Invalid();
            }
        }
    }

    // Validate an already decoded inert graph against actual sibling rows.
    // No active intent, queue writer, link or replay DTO is reconstructed.
    public static void RequirePortableBatchValue(string column, ProfileTransferDocumentValue value,
        MailCleaningCohortRestoreBatchMetadata batch, MailCleaningCohortRestoreParent parent,
        IReadOnlyList<OriginalMailingListFrozenMember> members, CancellationToken token,
        ProfileTransferDocumentValue? admittedIntent = null)
    {
        ProfileTransferDocumentArchiveCodec.ValidateCleaningSqlValue(column, value, token, batch.SourceCatalog, batch.RowActionFormat);
        if (batch.SourceCatalog != parent.SourceCatalog || batch.RowActionFormat != parent.RowActionFormat) throw Invalid();
        if (batch.RowActionFormat == 2)
        {
            RequirePortableCurrentActionValue(column, value, batch, parent, members, token, admittedIntent);
            return;
        }
        var identity = PortableField(value, "id");
        var link = PortableField(value, "cohortLink");
        var items = PortableField(value, "items");
        if (identity.Kind != ProfileTransferDocumentValueKind.ArchiveHistoricalReference ||
            identity.HistoricalKind != ProfileTransferDocumentRelationKind.CleaningBatchEpisode ||
            link.Kind != ProfileTransferDocumentValueKind.Excluded ||
            items.Kind != ProfileTransferDocumentValueKind.List || items.Items.Count < 1 || items.Items.Count > batch.MemberCount ||
            members.Count != batch.MemberCount) throw Invalid();
        var available = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (member.Ordinal < batch.FirstOrdinal || member.Ordinal >= batch.FirstOrdinal + batch.MemberCount ||
                !available.Add(member.MessageId)) throw Invalid();
        }
        var expectedCount = items.Items.Count;
        ProfileTransferDocumentValue? admittedItems = null;
        if (column == "receipt_json")
        {
            if (admittedIntent is null) throw Invalid();
            admittedItems = PortableField(admittedIntent, "items");
            if (admittedItems.Kind != ProfileTransferDocumentValueKind.List || admittedItems.Items.Count != expectedCount ||
                PortableField(admittedIntent, "id").Text != identity.Text) throw Invalid();
            RequirePortableReceiptHeader(value, admittedIntent);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long completed = 0, skipped = 0, failed = 0, unconfirmed = 0;
        foreach (var item in items.Items)
        {
            token.ThrowIfCancellationRequested();
            var message = PortableText(item, "messageId");
            var operationKind = PortableText(item, "operationKind");
            if (!available.Contains(message) || !seen.Add(message) ||
                PortableText(item, "accountId") != parent.Scope.AccountId || operationKind is not
                    (nameof(MessageOperationKind.Move) or nameof(MessageOperationKind.Archive) or nameof(MessageOperationKind.Delete))) throw Invalid();
            if (column == "intent_json")
            {
                if (PortableNumber(item, "exactMoveScopeVersion") != 2 ||
                    PortableText(item, "targetFolderId") != batch.DestinationFolderId ||
                    PortableText(item, "targetProviderPath") != batch.DestinationProviderPath) throw Invalid();
            }
            else
            {
                if (admittedItems is null || !admittedItems.Items.Any(admitted =>
                    PortableText(admitted, "messageId") == message && PortableText(admitted, "accountId") == parent.Scope.AccountId &&
                    PortableText(admitted, "operationKind") == PortableText(item, "operationKind"))) throw Invalid();
                var text = PortableText(item, "state");
                if (!Enum.TryParse<CleaningOperationItemState>(text, out var state) || !Enum.IsDefined(state) || state.ToString() != text) throw Invalid();
                switch (state)
                {
                    case CleaningOperationItemState.QueuedForProviderReplay:
                    case CleaningOperationItemState.CompletedLocalOnly: completed++; break;
                    case CleaningOperationItemState.Skipped: skipped++; break;
                    case CleaningOperationItemState.Failed: failed++; break;
                    case CleaningOperationItemState.EffectUnconfirmed: unconfirmed++; break;
                    case CleaningOperationItemState.Cancelled: break;
                    default: throw Invalid();
                }
            }
        }
        if (column == "receipt_json" && (PortableNumber(value, "requestedCount") != expectedCount ||
            PortableNumber(value, "completedCount") != completed || PortableNumber(value, "skippedCount") != skipped ||
            PortableNumber(value, "failedCount") != failed || PortableUnconfirmedCount(value) != unconfirmed)) throw Invalid();
    }

}
