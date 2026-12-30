using System.Buffers.Binary;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

// Only the genuine one-shot Session writes/reads these inert portable witnesses.
// Exact archived values are compared while its private tapes remain owned; no
// returned coordinate, count, alias or parsed observation grants import/replay.
internal sealed partial class ProfileTransferRestoreInputSession
{
    private const long SqlRelationOwnedBytes = 512L * 1024;
    private const int SqlWitnessBytes = 96;
    private PrivateFile? sqlRelationsFile, sqlValuesFile;
    private byte[]? sqlRelationControl, sqlValueControl, sqlValueLeft, sqlValueRight, sqlTextLeft, sqlTextRight;
    private long[]? sqlRowFields, sqlNamespaceGroups, sqlObservedEdges, sqlExpectedRelations, sqlObservedRelations;
    private ushort[]? sqlNamespaceSources;
    private string?[]? sqlNamespacePrefixes;
    private long sqlRelationRecords, sqlAliasFirst = -1, sqlAliasCount, sqlValueBytes, sqlWitnessCount;
    private long sqlJoinCount, sqlClaimCount, sqlValidatedRelations, sqlValidatedEdges;
    private PrivateFile? sqlCoordinateIndex;
    private bool sqlPortableRelationsComplete = true, sqlCurrentRelationsComplete = true, sqlSkippedRelationCarriers;

    private readonly record struct SqlWitness(long Offset, int Item, uint Group, ushort Source, ushort Known,
        int Field, long Row, long Page, long? RowId, byte Kind, byte Presence, byte Disposition,
        byte Relation, byte Availability, long Number, long TextBytes, long TextOffset, int Catalog, long PhotoRowLength = 0, int NestedElement = -1, int RowActionFormat = 0);
    private readonly record struct SqlCoordinate(int Item, long Row, int Field, long Offset, int NestedElement = -1);
    private readonly record struct SqlJoin(long First, long Second, int Pass, int Role);

    private void AllocateSqlRelationControls()
    {
        // The separate fixed policy was admitted before Session construction.
        // Includes both 64 KiB copied text buffers, fixed 256 namespace strings/
        // references/slots, per-row 256 offsets, controls and two file actors.
        sqlRelationControl = new byte[SlotBytes]; sqlValueControl = new byte[SqlWitnessBytes];
        sqlValueLeft = new byte[SqlWitnessBytes]; sqlValueRight = new byte[SqlWitnessBytes];
        sqlTextLeft = new byte[65536]; sqlTextRight = new byte[65536];
        sqlRowFields = new long[ProfileLogicalSqlLimits.MaximumColumns];
        sqlNamespaceGroups = new long[ProfileTransferCaptureArchiveCodec.MaximumSources];
        sqlNamespaceSources = new ushort[ProfileTransferCaptureArchiveCodec.MaximumSources];
        sqlNamespacePrefixes = new string?[ProfileTransferCaptureArchiveCodec.MaximumSources];
        sqlObservedEdges = new long[7]; sqlExpectedRelations = new long[4]; sqlObservedRelations = new long[4];
    }
    private async Task CaptureSqlRelationAsync(ProfileTransferCaptureRecord value, int schema)
    {
        var retain = value switch
        {
            ProfileTransferCaptureSqlNamespace or ProfileTransferCapturePeerMembershipWitness => true,
            ProfileTransferCaptureSourceDeclaration v => v.Family == ProfileTransferCaptureSourceFamily.MailSql && mainSqlDeclarationCount != 0,
            ProfileTransferCaptureAliasDefinition v => v.AliasSpace == ProfileTransferCaptureAliasSpace.SqlAsset,
            ProfileTransferCaptureAssetOccurrence v => v.Locator.Carrier == ProfileTransferCaptureCarrier.Sql,
            ProfileTransferCaptureParentEdge v => v.Child.Carrier == ProfileTransferCaptureCarrier.Sql && v.Parent.Carrier == ProfileTransferCaptureCarrier.Sql,
            ProfileTransferCaptureParentObservation v => v.Locator.Carrier == ProfileTransferCaptureCarrier.Sql,
            ProfileTransferCaptureHistoricalOccurrence v => v.Locator.Carrier == ProfileTransferCaptureCarrier.Sql,
            ProfileTransferCaptureProjectionObservation v => v.Locator.Carrier == ProfileTransferCaptureCarrier.Sql,
            _ => false
        };
        if (!retain) return;
        if (value is ProfileTransferCaptureSqlNamespace ns)
        {
            var index = ns.NamespaceOrdinal - 1;
            if (sqlNamespacePrefixes![index] is not null) throw Invalid();
            // The decoder's immutable 67-character prefix is inert copied data;
            // the fixed admitted roster retains it through actual tape close.
            sqlNamespacePrefixes[index] = ns.ExactActualPrefix;
            sqlNamespaceSources![index] = ns.SourceId; sqlNamespaceGroups![index] = ns.ActualAliasGroupCount;
        }
        if (value is ProfileTransferCaptureAliasDefinition)
        {
            if (sqlAliasFirst < 0) sqlAliasFirst = sqlRelationRecords;
            if (sqlRelationRecords != sqlAliasFirst + sqlAliasCount) throw Invalid();
            sqlAliasCount++;
        }
        await WriteSyntaxSlotAsync(sqlRelationsFile!, sqlRelationRecords, value, schema).ConfigureAwait(false);
        sqlRelationRecords++;
    }
    // Only the configured TPCA14/17 route assigns these historical source/namespace
    // coordinates. A role bit alone never selects an episode or Current Main.
    private bool IsConfiguredHistoricalSqlSource(ushort source)
    {
        if (ProfileTransferCaptureArchiveCodec.InheritedSyntaxSchema(manifest.Items[observationItem].PayloadSchemaVersion) != 14 || source < 8 ||
            families![source] != (byte)ProfileTransferCaptureSourceFamily.MailSql) return false;
        var index = source - 6; // namespace3+episode, zero-based; source8+episode.
        return index < sqlNamespaceSources!.Length && sqlNamespacePrefixes![index] is not null &&
            sqlNamespaceSources[index] == source;
    }
    private int RequireSqlPayloadRole(ProfileTransferCapturePayloadDeclaration group)
    {
        if (families![group.SourceId] != (byte)ProfileTransferCaptureSourceFamily.MailSql ||
            group.GroupKind != ProfileTransferCaptureGroupKind.LogicalPayload) throw Invalid();
        if (group.SourceRole == ProfileTransferDocumentRole.Current)
        {
            if (IsConfiguredHistoricalSqlSource(group.SourceId)) throw Invalid();
            return 0;
        }
        if (group.SourceRole != ProfileTransferDocumentRole.Historical ||
            !IsConfiguredHistoricalSqlSource(group.SourceId)) throw Invalid();
        holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
        return group.SourceId - 8;
    }
    private async Task<ProfileTransferDocumentRole?> ReadSqlSourceRoleAsync(ushort source, CancellationToken token)
    {
        ProfileTransferDocumentRole? role = null;
        for (long slot = 0; slot < sqlTableRecords; slot++)
        {
            token.ThrowIfCancellationRequested();
            var table = await ReadSqlTableObservationAsync(slot).ConfigureAwait(false);
            if (table.SourceId != source || table.PayloadGroup == 0) continue;
            var group = await ReadGroupAsync(table.PayloadGroup).ConfigureAwait(false);
            if (group.GroupKind == ProfileTransferCaptureGroupKind.RulesHistory) continue;
            if (group.SourceId != source) throw Invalid();
            _ = RequireSqlPayloadRole(group);
            if (role is { } previous && previous != group.SourceRole) throw Invalid();
            role = group.SourceRole;
        }
        return role;
    }
    private void HoldSqlRelations(ProfileTransferDocumentRole? role = null)
    {
        sqlPortableRelationsComplete = false;
        if (role != ProfileTransferDocumentRole.Historical) sqlCurrentRelationsComplete = false;
    }
    private static int SqlFieldIndex(ProfileTransferSqlTablePolicy policy, string name)
    {
        for (var index = 0; index < policy.Columns.Count; index++) if (policy.Columns[index].Name == name) return index;
        throw Invalid();
    }
    private static bool RequiredSqlWitness(ProfileTransferSqlTablePolicy policy, int field,
        ProfileTransferQueuedPayloadPolicy.SqlTableSpecification? queuedPolicy)
    {
        var column = policy.Columns[field];
        if (ProfileTransferSqlCarrierPolicy.CapturedPeerKind(policy.Name) is not null &&
            column.Name is "id" or "account_id" or "conversation_id" or "removed_at_utc") return true;
        if (column.Disposition == ProfileTransferSqlDisposition.InertCleaningBatchDocument) return true;
        if (column.Disposition is ProfileTransferSqlDisposition.AssembledAssetReference or ProfileTransferSqlDisposition.ClassifiedPhotoReference or
            ProfileTransferSqlDisposition.RemappedArchivalRelationship or ProfileTransferSqlDisposition.AuthorityDetailsOmitted or
            ProfileTransferSqlDisposition.PrivatePathDetailsOmitted or ProfileTransferSqlDisposition.DiagnosticDetailsOmitted) return true;
        if (column.Disposition == ProfileTransferSqlDisposition.ExistingQueuedPolicy && column.Name is "storage_key" or "last_error" or "request_sha256") return true;
        if ((policy.Name == "accounts" && column.Name is "id" or "provider_kind" or "is_enabled") ||
            (policy.Name == "contacts" && column.Name is "id" or "external_uid" or "photo_uri" or "source_account_id" or
                "provider_witness_account_id" or "provider_witness_resource_id")) return true;
        for (var pass = 0; pass < 7; pass++)
        {
            var role = ProfileTransferSqlCarrierPolicy.CapturedParentRole(pass, policy.Name);
            if (role.Role < 0) continue;
            if (column.Name == role.Key || column.Name == role.SecondKey) return true;
            if (role.Role == 0 && column.Name is "plaintext_length" or "size_bytes" or "observed_plaintext_length" or
                "sha256" or "content_hash" or "observed_sha256" or "plaintext_sha256" or "observed_content_hash" or "state") return true;
        }
        if (column.Disposition == ProfileTransferSqlDisposition.ExistingQueuedPolicy)
        {
            var carrier = SqlQueuedCarrier(policy.Name);
            return (queuedPolicy ?? ProfileTransferQueuedPayloadPolicy.SqlSpecification(carrier)).Columns[field].Action ==
                ProfileTransferQueuedPayloadPolicy.SqlFieldAction.ExcludedAuthority;
        }
        return false;
    }
    private static ProfileTransferQueuedCarrier SqlQueuedCarrier(string table) => table switch
    {
        "operation_queue" => ProfileTransferQueuedCarrier.OperationQueue,
        "operation_review_decisions" => ProfileTransferQueuedCarrier.ReviewDecisions,
        "queue_scheduled_row_instances" => ProfileTransferQueuedCarrier.ScheduledInstances,
        "draft_publications" => ProfileTransferQueuedCarrier.DraftPublications,
        "draft_preparation_cancellations" => ProfileTransferQueuedCarrier.DraftCancellations,
        "draft_publication_blobs" => ProfileTransferQueuedCarrier.DraftBlobReferences,
        "provider_message_locations" => ProfileTransferQueuedCarrier.MessageLocations,
        _ => throw Invalid()
    };
    private static ProfileTransferQueuedValue? QueuedField(ProfileTransferQueuedValue value, string name)
    {
        foreach (var field in value.Fields) if (field.Name == name) return field.Value;
        return null;
    }
    private void PutSqlWitness(SqlWitness value, byte[] bytes)
    {
        Array.Clear(bytes); "TSRW0001"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), value.Item);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), value.Group);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), value.Source);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), value.Known);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), value.Field);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), value.Row);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(32), value.Page);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(40), value.RowId ?? 0); bytes[48] = value.RowId.HasValue ? (byte)1 : (byte)0;
        bytes[49] = value.Kind; bytes[50] = value.Presence; bytes[51] = value.Disposition; bytes[52] = value.Relation; bytes[53] = value.Availability;
        // Same96-byte private witness. Only actual122 batch rows use the
        // previously reserved byte54; all old sources retain literal zero.
        bytes[54]=checked((byte)value.RowActionFormat);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(56), value.Number);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(64), value.TextBytes);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(72), value.TextOffset);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(80), value.PhotoRowLength);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(88), value.Catalog);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(92), checked(value.NestedElement + 1));
    }
    private async Task<SqlWitness> ReadSqlWitnessAsync(long offset, byte[] bytes)
    {
        if (offset < 0 || offset > sqlValueBytes - SqlWitnessBytes) throw Invalid();
        await sqlValuesFile!.ReadAsync(offset, bytes).ConfigureAwait(false);
        if (!bytes.AsSpan(0, 8).SequenceEqual("TSRW0001"u8) || bytes[48] > 1 || bytes[55] != 0) throw Invalid();
        var value = new SqlWitness(offset, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8)), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(16)), BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(18)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20)), BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24)),
            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(32)), bytes[48] == 1 ? BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(40)) : null,
            bytes[49], bytes[50], bytes[51], bytes[52], bytes[53], BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(56)),
            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64)), BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(72)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(88)), BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(80)),
            checked(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(92)) - 1), bytes[54]);
        if (value.Item < 0 || value.Item >= manifest.Items.Count || value.Group == 0 || value.Group > groups || value.Row < 0 ||
            value.Page < 0 || value.Field < -1 || value.Field >= ProfileLogicalSqlLimits.MaximumColumns || value.TextBytes < 0 ||
            (value.TextBytes & 1) != 0 || value.TextOffset != offset + SqlWitnessBytes || value.TextBytes > sqlValueBytes - value.TextOffset ||
            !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(value.Catalog)) throw Invalid();
        var currentBatch=(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(value.Catalog) ||
            StopRetentionAndVcardOriginFormat.IsSourceCatalog(value.Catalog)) &&
            value.Known==MailCleaningCohortStorageFormat.BatchesKnownTableId;
        if(currentBatch ? value.RowActionFormat is not (1 or 2) : value.RowActionFormat!=0)throw Invalid();
        var historicalLimit=currentBatch
            ? ProfileTransferCaptureArchiveCodec.FrozenCleaningSqlHistoricalRelationLimit(value.Catalog,value.RowActionFormat)
            : MailCleaningCohortStorageFormat.MaximumChildRows+2;
        if (value.NestedElement < -1 || value.NestedElement >= historicalLimit ||
            value.NestedElement >= 0 && (!(MailCleaningCohortStorageFormat.IsSourceCatalog(value.Catalog) ||
                MailSubscriptionCurrentActionsFormat.IsSourceCatalog(value.Catalog) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(value.Catalog)) ||
                value.Known != MailCleaningCohortStorageFormat.BatchesKnownTableId || value.Field < 0 ||
                value.Kind != (byte)ProfileTransferSqlValueKind.ArchivalRelationship ||
                value.Disposition != (byte)ProfileTransferSqlDisposition.InertCleaningBatchDocument || value.Number <= 0 ||
                !Enum.IsDefined((ProfileTransferDocumentRelationKind)value.Relation))) throw Invalid();
        if (value.PhotoRowLength < 0 || value.PhotoRowLength > ProfileTransferQueuedProjection.MaximumSqlRecordWireBytes ||
            value.PhotoRowLength != 0 && (value.Field != -1 || value.Kind != 255 || value.Number < 0 ||
                checked(value.Number + value.PhotoRowLength) > photoContentBytes)) throw Invalid();
        return value;
    }
    private async Task<long> AppendSqlWitnessAsync(SqlWitness value, string? text)
    {
        var offset = sqlValueBytes; var bytes = checked(2L * (text?.Length ?? 0));
        value = value with { Offset = offset, TextBytes = bytes, TextOffset = checked(offset + SqlWitnessBytes) };
        PutSqlWitness(value, sqlValueControl!);
        await sqlValuesFile!.WriteAsync(offset, sqlValueControl!).ConfigureAwait(false);
        if (text is not null)
            for (var position = 0; position < text.Length;)
            {
                var count = Math.Min(sqlTextLeft!.Length / 2, text.Length - position);
                for (var i = 0; i < count; i++) BinaryPrimitives.WriteUInt16LittleEndian(sqlTextLeft.AsSpan(2 * i), text[position + i]);
                await sqlValuesFile.WriteAsync(checked(value.TextOffset + 2L * position), sqlTextLeft.AsMemory(0, 2 * count)).ConfigureAwait(false);
                position += count;
            }
        sqlValueBytes = checked(value.TextOffset + bytes); sqlWitnessCount++; return offset;
    }
    private async Task CaptureSqlRowWitnessesAsync(ProfileTransferCaptureTableObservation table,
        ProfileTransferCapturePayloadDeclaration group, ProfileTransferSqlArchiveRow? general, ProfileTransferQueuedArchiveEntry? queued, CancellationToken token)
    {
        if ((general is null) == (queued is null) || sqlProjection is null || sqlReadTask is not { IsCompletedSuccessfully: true }) throw Invalid();
        if (group.SourceRole != ProfileTransferDocumentRole.Current &&
            (group.SourceRole != ProfileTransferDocumentRole.Historical || !IsConfiguredHistoricalSqlSource(group.SourceId)))
        { HoldSqlRelations(); sqlSkippedRelationCarriers = true; return; }
        _ = RequireSqlPayloadRole(group);
        var catalog = general?.SourceCatalog ?? queued!.SourceSchemaVersion;
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(table.KnownTableId, catalog).Policy;
        var row = general?.SourceRowOrdinal ?? queued!.RowOrdinal; var page = general?.SourcePageOrdinal ?? queued!.PageOrdinal;
        var rowId = general?.SourceRowId ?? queued?.SourceRowId;
        var rowActionFormat=0;
        if(general is not null && (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) ||
            StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog)) &&
            policy.Name==MailCleaningCohortStorageFormat.BatchesTable)
        {
            // Actual exact23-field physical row and actual INTEGER/PRESENT
            // row_action_format are checked before any Cleaning parser/model.
            MailCleaningCohortRestorePolicy.RequireRow(general);
            rowActionFormat=MailCleaningCohortRestorePolicy.RowActionFormat(general);
        }
        var marker = new SqlWitness(0, currentItem, group.GroupOrdinal, table.SourceId, table.KnownTableId,
            -1, row, page, rowId, 255, 255, 255, 255, 0, 0, 0, 0, catalog, RowActionFormat:rowActionFormat);
        if (photoCurrentGraphDeclared && general is not null && group.SourceRole == ProfileTransferDocumentRole.Current &&
            policy.Name is "accounts" or "contacts")
        {
            if (sqlConsumeTask is not null) throw Invalid();
            // Retain the actual canonical copy task before its codec/chunk/IO factories.
            // The serial TPST row and its original SqlModelPeak remain owned throughout.
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var copied = CopyCompletePhotoSqlRowAsync(start.Task, general, photoValidationToken);
            sqlConsumeTask = copied; start.TrySetResult();
            var boundary = await copied.ConfigureAwait(false); sqlConsumeTask = null;
            marker = marker with { Number = boundary.Offset, PhotoRowLength = boundary.Length };
        }
        await AppendSqlWitnessAsync(marker, null).ConfigureAwait(false);
        Array.Fill(sqlRowFields!, -1L);
        var queuedPolicy = queued is null ? null : ProfileTransferQueuedPayloadPolicy.SqlSpecification(queued.Carrier,queued.SourceSchemaVersion);
        for (var field = 0; field < policy.Columns.Count; field++)
        {
            if (!RequiredSqlWitness(policy, field, queuedPolicy)) continue;
            var column = policy.Columns[field]; byte kind, presence, availability = 0; long number = 0; string? text = null;
            var relation = column.RelationKind is { } relationKind ? (byte)relationKind : (byte)255;
            if (general is not null)
            {
                var value = general.Fields[field].Value;
                kind = (byte)value.Kind; presence = (byte)value.Presence; number = value.NumberBits; text = value.Text;
            }
            else
            {
                var action = queuedPolicy!.Columns[field].Action;
                var outputName = column.Name switch { "storage_key" => "asset_reference", "is_current" => "was_current_observation", _ => column.Name };
                if (action == ProfileTransferQueuedPayloadPolicy.SqlFieldAction.ExcludedAuthority)
                { kind = (byte)ProfileTransferSqlValueKind.DetailsOmitted; presence = 255; availability = 1; }
                else if (column.Name is "last_error" or "request_sha256")
                {
                    var output = column.Name == "last_error" ? "diagnosticpresence" : "requestfingerprintpresence";
                    var value = QueuedField(queued!.Content, output) ?? throw Invalid();
                    if (value.Kind != ProfileTransferQueuedValueKind.Integer || value.Number is < 1 or > 3) throw Invalid();
                    kind = (byte)ProfileTransferSqlValueKind.DetailsOmitted; presence = (byte)(value.Number - 1);
                }
                else
                {
                    var value = QueuedField(queued!.Content, outputName) ?? throw Invalid();
                    kind = value.Kind switch
                    {
                        ProfileTransferQueuedValueKind.Null => (byte)ProfileTransferSqlValueKind.Null,
                        ProfileTransferQueuedValueKind.Integer => (byte)ProfileTransferSqlValueKind.Integer,
                        ProfileTransferQueuedValueKind.Text when action == ProfileTransferQueuedPayloadPolicy.SqlFieldAction.AssetReference => (byte)ProfileTransferSqlValueKind.AssetReference,
                        ProfileTransferQueuedValueKind.Text => (byte)ProfileTransferSqlValueKind.Text,
                        _ => throw Invalid()
                    };
                    number = value.Number; text = value.Text;
                    presence = value.Kind == ProfileTransferQueuedValueKind.Null ? (byte)0 : text is { Length: 0 } ? (byte)1 : (byte)2;
                    // Non-null empty source storage key is remapped. Queue syntax
                    // exposes the alias but not the original Empty/Value bit.
                    if (action == ProfileTransferQueuedPayloadPolicy.SqlFieldAction.AssetReference) availability = 2;
                }
            }
            if (ProfileTransferSqlCarrierPolicy.CapturedAssetRoot(policy.Name, column.Name) is not null) sqlExpectedRelations![0]++;
            if (column.Disposition == ProfileTransferSqlDisposition.RemappedArchivalRelationship && kind != (byte)ProfileTransferSqlValueKind.Null) sqlExpectedRelations![1]++;
            if (kind == (byte)ProfileTransferSqlValueKind.DetailsOmitted) sqlExpectedRelations![2]++;
            sqlRowFields![field] = await AppendSqlWitnessAsync(marker with { Field = field, Kind = kind, Presence = presence,
                Disposition = (byte)column.Disposition, Relation = relation, Availability = availability, Number = number }, text).ConfigureAwait(false);
        }
        if (general is not null && (MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) ||
            MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) ||
            StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog)) && policy.Name == MailCleaningCohortStorageFormat.BatchesTable)
            await CaptureCleaningSqlHistoricalWitnessesAsync(marker, general, policy, token).ConfigureAwait(false);
        var parentObserved = false;
        for (var pass = 0; pass < 7; pass++)
        {
            var shape = ProfileTransferSqlCarrierPolicy.CapturedParentRole(pass, policy.Name); if (shape.Role < 0) continue;
            if (shape.Role == 0 && !parentObserved) { sqlExpectedRelations![3]++; parentObserved = true; }
            var first = sqlRowFields![SqlFieldIndex(policy, shape.Key!)];
            var second = shape.SecondKey is { } key ? sqlRowFields[SqlFieldIndex(policy, key)] : -1;
            if (first < 0 || shape.SecondKey is not null && second < 0) throw Invalid();
            var a = await ReadSqlWitnessAsync(first, sqlValueLeft!).ConfigureAwait(false);
            var b = second >= 0 ? await ReadSqlWitnessAsync(second, sqlValueRight!).ConfigureAwait(false) : default;
            if (a.Kind == (byte)ProfileTransferSqlValueKind.Null || second >= 0 && b.Kind == (byte)ProfileTransferSqlValueKind.Null) continue;
            if (!SqlTextKind(a.Kind) || second >= 0 && !SqlTextKind(b.Kind)) throw Invalid();
            PutSqlJoin(new(first, second, pass, shape.Role), indexControl!);
            await sqlRelationsFile!.WriteAsync(checked(sqlRelationRecords * SlotBytes + sqlJoinCount * IndexBytes), indexControl!).ConfigureAwait(false);
            sqlJoinCount++;
        }
    }
    private async Task CaptureCleaningSqlHistoricalWitnessesAsync(SqlWitness marker,
        ProfileTransferSqlArchiveRow row, ProfileTransferSqlTablePolicy policy, CancellationToken token)
    {
        var memory = sqlProjection ?? throw Invalid();
        var actionFormat=(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(row.SourceCatalog) ||
            StopRetentionAndVcardOriginFormat.IsSourceCatalog(row.SourceCatalog))?marker.RowActionFormat:1;
        if(marker.Catalog!=row.SourceCatalog || actionFormat!=MailCleaningCohortRestorePolicy.RowActionFormat(row))throw Invalid();
        var relationLimit=ProfileTransferCaptureArchiveCodec.FrozenCleaningSqlHistoricalRelationLimit(row.SourceCatalog,actionFormat);
        var wholeRowLimit=ProfileTransferCaptureArchiveCodec.FrozenCleaningSqlHistoricalRelationLimit(row.SourceCatalog,actionFormat,includeIntent:true);
        if(relationLimit==0 || wholeRowLimit==0)throw Invalid();
        var totalRelations=0;
        for (var field = 0; field < policy.Columns.Count; field++)
        {
            if (policy.Columns[field].Disposition != ProfileTransferSqlDisposition.InertCleaningBatchDocument) continue;
            var cell = row.Fields[field].Value;
            if (cell.Kind == ProfileTransferSqlValueKind.Null) continue;
            var column = policy.Columns[field].Name;
            var footprint = ProfileTransferDocumentArchiveCodec.InspectCleaningSqlPortableValue(column, cell.Bytes.Span, token,sourceCatalog:row.SourceCatalog,rowActionFormat:actionFormat);
            AdmitCleaningSqlModel(footprint);
            var value = ProfileTransferDocumentArchiveCodec.DecodeCleaningSqlValue(memory, column, cell.Bytes, token,sourceCatalog:row.SourceCatalog,rowActionFormat:actionFormat);
            var dimensions = ProfileTransferDocumentArchiveCodec.CleaningSqlRelationFootprint(
                relationLimit,sourceCatalog:row.SourceCatalog,rowActionFormat:actionFormat);
            var charge = checked(dimensions.ModeledBytes + dimensions.OwnedReferenceDestinations * IntPtr.Size);
            AdmitMemory(charge); cleaningSqlModelMemory = checked(cleaningSqlModelMemory + charge);
            var references = memory.RunCapture(() => new List<(ProfileTransferDocumentRelationKind Kind, string Alias, int Element, string Path)>());
            ProfileTransferDocumentArchiveCodec.VisitCleaningSqlHistoricalReferences(value, (kind, alias, element, path) =>
            {
                if (references.Count >= relationLimit || totalRelations>=wholeRowLimit ||
                    !ProfileTransferCaptureArchiveCodec.IsFrozenCleaningSqlHistoricalPath(field, element, kind, path,
                        sourceCatalog:row.SourceCatalog,rowActionFormat:actionFormat)) throw Invalid();
                references.Add((kind, alias, element, path));totalRelations++;
            }, token);
            foreach (var reference in references)
            {
                var positive = long.Parse(reference.Alias.AsSpan(reference.Alias.LastIndexOf('/') + 1),
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
                sqlExpectedRelations![1]++;
                await AppendSqlWitnessAsync(marker with { Field = field,
                    NestedElement = reference.Element, Kind = (byte)ProfileTransferSqlValueKind.ArchivalRelationship,
                    Presence = (byte)ProfileTransferSqlPresence.Present,
                    Disposition = (byte)ProfileTransferSqlDisposition.InertCleaningBatchDocument,
                    Relation = (byte)reference.Kind, Number = positive }, reference.Path).ConfigureAwait(false);
            }
        }
        if (retainValidation && !IsConfiguredHistoricalSqlSource(marker.Source) &&
            cleaningCohortEligibility?[marker.Item] == 1) cleaningPortableRows++;
    }
    private static bool SqlTextKind(byte kind) => kind is (byte)ProfileTransferSqlValueKind.Text or
        (byte)ProfileTransferSqlValueKind.AssetReference or (byte)ProfileTransferSqlValueKind.ArchivalRelationship;
    private void PutSqlCoordinate(SqlCoordinate value, byte[] bytes)
    {
        Array.Clear(bytes); BinaryPrimitives.WriteInt32LittleEndian(bytes, value.Item);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), value.Row); BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), value.Field);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), value.Offset);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), checked(value.NestedElement + 1));
    }
    private static SqlCoordinate SqlCoordinateFrom(byte[] bytes) => new(BinaryPrimitives.ReadInt32LittleEndian(bytes),
        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(4)), BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)),
        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16)), checked(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24)) - 1));
    private void PutSqlJoin(SqlJoin value, byte[] bytes)
    {
        Array.Clear(bytes); BinaryPrimitives.WriteInt64LittleEndian(bytes, value.First);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), value.Second); BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), value.Pass);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), value.Role);
    }
    private static SqlJoin SqlJoinFrom(byte[] bytes) => new(BinaryPrimitives.ReadInt64LittleEndian(bytes),
        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)), BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16)),
        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20)));
    private static int CompareSqlCoordinate(SqlCoordinate a, SqlCoordinate b)
    { var c = a.Item.CompareTo(b.Item); if (c == 0) c = a.Row.CompareTo(b.Row); if (c == 0) c = a.Field.CompareTo(b.Field);
        return c == 0 ? a.NestedElement.CompareTo(b.NestedElement) : c; }
    private async Task BuildSqlCoordinateIndexAsync(CancellationToken token)
    {
        long offset = 0;
        for (long index = 0; index < sqlWitnessCount; index++)
        {
            token.ThrowIfCancellationRequested(); var value = await ReadSqlWitnessAsync(offset, sqlValueControl!).ConfigureAwait(false);
            PutSqlCoordinate(new(value.Item, value.Row, value.Field, offset, value.NestedElement), indexControl!);
            await indexA!.WriteAsync(checked(index * IndexBytes), indexControl!).ConfigureAwait(false);
            offset = checked(value.TextOffset + value.TextBytes);
        }
        if (offset != sqlValueBytes) throw Invalid();
        sqlCoordinateIndex = await SortSqlIndexAsync(sqlWitnessCount, 0, token).ConfigureAwait(false);
    }
    private async Task<PrivateFile> SortSqlIndexAsync(long count, int mode, CancellationToken token)
    {
        var input = indexA!; var output = indexB!;
        for (long width = 1; width < count; width = checked(width * 2))
        {
            for (long begin = 0; begin < count; begin = checked(begin + 2 * width))
            {
                var left = begin; var leftEnd = Math.Min(begin + width, count);
                var right = leftEnd; var rightEnd = Math.Min(begin + 2 * width, count); var destination = begin;
                while (left < leftEnd || right < rightEnd)
                {
                    token.ThrowIfCancellationRequested(); var chooseLeft = right >= rightEnd;
                    if (left < leftEnd && right < rightEnd)
                    {
                        await input.ReadAsync(checked(left * IndexBytes), indexLeft!).ConfigureAwait(false);
                        await input.ReadAsync(checked(right * IndexBytes), indexRight!).ConfigureAwait(false);
                        var cmp = await CompareSqlIndexAsync(indexLeft!, indexRight!, mode).ConfigureAwait(false);
                        if ((mode is 0 or 2) && cmp == 0) throw Invalid(); chooseLeft = cmp <= 0;
                    }
                    else if (left >= leftEnd) chooseLeft = false;
                    var selected = chooseLeft ? left++ : right++;
                    await input.ReadAsync(checked(selected * IndexBytes), indexControl!).ConfigureAwait(false);
                    await output.WriteAsync(checked(destination++ * IndexBytes), indexControl!).ConfigureAwait(false);
                }
            }
            (input, output) = (output, input);
        }
        return input;
    }
    private async Task<int> CompareSqlIndexAsync(byte[] left, byte[] right, int mode)
    {
        if (mode == 0) return CompareSqlCoordinate(SqlCoordinateFrom(left), SqlCoordinateFrom(right));
        var a = SqlJoinFrom(left); var b = SqlJoinFrom(right); var cmp = a.Pass.CompareTo(b.Pass); if (cmp != 0) return cmp;
        if (mode == 3) { cmp = a.First.CompareTo(b.First); return cmp == 0 ? a.Second.CompareTo(b.Second) : cmp; }
        var av = await ReadSqlWitnessAsync(a.First, sqlValueLeft!).ConfigureAwait(false);
        var bv = await ReadSqlWitnessAsync(b.First, sqlValueRight!).ConfigureAwait(false);
        if (mode == 2) return CompareSqlCoordinate(new(av.Item, av.Row, av.Field, 0, av.NestedElement), new(bv.Item, bv.Row, bv.Field, 0, bv.NestedElement));
        cmp = av.Source.CompareTo(bv.Source); if (cmp != 0) return cmp;
        cmp = await CompareSqlTextAsync(av, bv).ConfigureAwait(false); if (cmp != 0) return cmp;
        if ((a.Second >= 0) != (b.Second >= 0)) throw Invalid();
        if (a.Second >= 0)
        {
            av = await ReadSqlWitnessAsync(a.Second, sqlValueLeft!).ConfigureAwait(false);
            bv = await ReadSqlWitnessAsync(b.Second, sqlValueRight!).ConfigureAwait(false);
            cmp = await CompareSqlTextAsync(av, bv).ConfigureAwait(false);
        }
        return cmp;
    }
    private async Task<int> CompareSqlTextAsync(SqlWitness a, SqlWitness b)
    {
        if (!SqlTextKind(a.Kind) || !SqlTextKind(b.Kind)) throw Invalid();
        for (long offset = 0; offset < Math.Min(a.TextBytes, b.TextBytes);)
        {
            var bytes = checked((int)Math.Min(sqlTextLeft!.Length, Math.Min(a.TextBytes, b.TextBytes) - offset));
            await sqlValuesFile!.ReadAsync(checked(a.TextOffset + offset), sqlTextLeft.AsMemory(0, bytes)).ConfigureAwait(false);
            await sqlValuesFile.ReadAsync(checked(b.TextOffset + offset), sqlTextRight!.AsMemory(0, bytes)).ConfigureAwait(false);
            var cmp = CompareUtf16(sqlTextLeft, sqlTextRight!, bytes); if (cmp != 0) return cmp; offset += bytes;
        }
        return a.TextBytes.CompareTo(b.TextBytes);
    }
    private static int CompareUtf16(byte[] left, byte[] right, int bytes)
    {
        for (var i = 0; i < bytes; i += 2)
        { var a = BinaryPrimitives.ReadUInt16LittleEndian(left.AsSpan(i)); var b = BinaryPrimitives.ReadUInt16LittleEndian(right.AsSpan(i)); if (a != b) return a.CompareTo(b); }
        return 0;
    }
    private async Task<SqlWitness> LocateSqlWitnessAsync(ProfileTransferCaptureLocator locator, int? requestedField = null, bool nestedCleaning = false)
    {
        var group = await ReadGroupAsync(locator.PayloadGroup).ConfigureAwait(false);
        var item = ManifestIndex(group.ManifestItemId);
        if (group.SourceId != locator.SourceId || group.GroupKind != ProfileTransferCaptureGroupKind.LogicalPayload ||
            locator.Role != group.SourceRole || locator.SourceOccurrence != RequireSqlPayloadRole(group) || sqlTableSlots![item] < 0) throw Invalid();
        if(nestedCleaning)
        {
            var observedTable=await ReadSqlTableObservationAsync(sqlTableSlots[item]).ConfigureAwait(false);
            var observedOutcome=await ReadSqlOutcomeAsync(observedTable.SourceId).ConfigureAwait(false);
            var maximum=(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(observedOutcome.ObservedCatalog) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(observedOutcome.ObservedCatalog))
                ? ProfileTransferCaptureArchiveCodec.FrozenCleaningSqlHistoricalRelationLimit(observedOutcome.ObservedCatalog!.Value,2)
                : MailCleaningCohortStorageFormat.MaximumChildRows+2;
            // The exact located private witness below refines actual122 row1
            // back to its literal old bound; this is only the lookup envelope.
            if(locator.ElementOrdinal<0 || locator.ElementOrdinal>=maximum)throw Invalid();
        }
        else if(locator.ElementOrdinal!=0)throw Invalid();
        var key = new SqlCoordinate(item, locator.RowOrNodeOrdinal, requestedField ?? locator.FieldOrdinal, 0,
            nestedCleaning ? checked((int)locator.ElementOrdinal) : -1);
        long lo = 0, hi = sqlWitnessCount - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2); await sqlCoordinateIndex!.ReadAsync(checked(mid * IndexBytes), indexControl!).ConfigureAwait(false);
            var actual = SqlCoordinateFrom(indexControl!); var cmp = CompareSqlCoordinate(actual, key);
            if (cmp == 0)
            {
                var value = await ReadSqlWitnessAsync(actual.Offset, sqlValueControl!).ConfigureAwait(false);
                if (value.Group != locator.PayloadGroup || value.Source != locator.SourceId || value.Row != locator.RowOrNodeOrdinal) throw Invalid();
                return value;
            }
            if (cmp < 0) lo = mid + 1; else hi = mid - 1;
        }
        throw Invalid();
    }
    private async Task<bool> SupportedSqlLocatorAsync(ProfileTransferCaptureLocator locator)
    {
        var group = await ReadGroupAsync(locator.PayloadGroup).ConfigureAwait(false);
        if (group.GroupKind == ProfileTransferCaptureGroupKind.RulesHistory)
        { HoldSqlRelations(); sqlSkippedRelationCarriers = true; holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented; return false; }
        if (locator.Role != group.SourceRole || group.SourceRole != ProfileTransferDocumentRole.Current &&
            (group.SourceRole != ProfileTransferDocumentRole.Historical || !IsConfiguredHistoricalSqlSource(group.SourceId)))
        { HoldSqlRelations(); sqlSkippedRelationCarriers = true; holds |= ProfileTransferRestoreInputHold.SqlCarrierRelationsNotImplemented; return false; }
        _ = RequireSqlPayloadRole(group);
        var item = ManifestIndex(group.ManifestItemId);
        if (sqlTableSlots![item] < 0)
        { HoldSqlRelations(); sqlSkippedRelationCarriers = true; holds |= ProfileTransferRestoreInputHold.SqlCarrierRelationsNotImplemented; return false; }
        return true;
    }
    private async Task<ProfileTransferCaptureAliasDefinition?> FindSqlAliasAsync(ushort ns, long ordinal)
    {
        long lo = 0, hi = sqlAliasCount - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            var record = await ReadSyntaxSlotAsync(sqlRelationsFile!, sqlAliasFirst + mid, sqlRelationControl!).ConfigureAwait(false);
            if (record is not ProfileTransferCaptureAliasDefinition value || value.AliasSpace != ProfileTransferCaptureAliasSpace.SqlAsset) throw Invalid();
            var cmp = value.NamespaceOrdinal.CompareTo(ns); if (cmp == 0) cmp = value.CanonicalPositiveOrdinal.CompareTo(ordinal);
            if (cmp == 0) return value; if (cmp < 0) lo = mid + 1; else hi = mid - 1;
        }
        return null;
    }
    private async Task<(ushort Namespace, long Ordinal)> ReadPortableSqlAliasAsync(SqlWitness value, bool historicalRelationship = false)
    {
        if (!SqlTextKind(value.Kind) || value.TextBytes is < 136 or > 166) throw Invalid();
        var actualText = sqlTextLeft ?? throw Invalid();
        await sqlValuesFile!.ReadAsync(value.TextOffset, actualText.AsMemory(0, checked((int)value.TextBytes))).ConfigureAwait(false);
        return ParsePortableSqlAlias(actualText, checked((int)value.TextBytes), value.Source, historicalRelationship);
    }
    private (ushort Namespace, long Ordinal) ParsePortableSqlAlias(byte[] bytes, int count, ushort sourceId, bool historicalRelationship)
    {
        long ordinal = 0; var units = count / 2;
        if (units is < 68 or > 83 || BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(134)) == '0') throw Invalid();
        for (var i = 67; i < units; i++)
        {
            var c = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2 * i));
            var digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : -1;
            if (digit < 0 || ordinal > (long.MaxValue - digit) / 16) throw Invalid(); ordinal = checked(ordinal * 16 + digit);
        }
        ushort found = 0;
        for (ushort index = 0; index < sqlNamespacePrefixes!.Length; index++)
        {
            if (sqlNamespacePrefixes[index] is not { } prefix || sqlNamespaceSources![index] != sourceId) continue;
            var same = true;
            for (var i = 0; i < 67; i++) if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2 * i)) != prefix[i]) { same = false; break; }
            if (!same) continue;
            if (found != 0)
            {
                if (IsConfiguredHistoricalSqlSource(sourceId)) throw Invalid();
                HoldSqlRelations(); continue;
            }
            found = checked((ushort)(index + 1));
        }
        if (found == 0 || ordinal <= 0 ||
            IsConfiguredHistoricalSqlSource(sourceId) && found != sourceId - 5 ||
            (!historicalRelationship || !IsConfiguredHistoricalSqlSource(sourceId)) && ordinal > sqlNamespaceGroups![found - 1]) throw Invalid();
        return (found, ordinal);
    }
    private async Task ValidateSqlAssetAsync(ProfileTransferCaptureAssetOccurrence value)
    {
        if (!await SupportedSqlLocatorAsync(value.Locator).ConfigureAwait(false)) return;
        var witness = await LocateSqlWitnessAsync(value.Locator).ConfigureAwait(false);
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(witness.Known, witness.Catalog).Policy;
        var column = policy.Columns[witness.Field]; var root = ProfileTransferSqlCarrierPolicy.CapturedAssetRoot(policy.Name, column.Name);
        if (root is null || witness.Kind != (byte)ProfileTransferSqlValueKind.AssetReference && witness.Kind != (byte)ProfileTransferSqlValueKind.Null) throw Invalid();
        if (value.Presence == ProfileTransferCaptureAssetPresence.Null)
        { if (witness.Kind != (byte)ProfileTransferSqlValueKind.Null) throw Invalid(); }
        else
        {
            if (witness.Kind != (byte)ProfileTransferSqlValueKind.AssetReference) throw Invalid();
            if (witness.Availability != 2 && witness.Presence != (value.Presence == ProfileTransferCaptureAssetPresence.Empty ? (byte)1 : (byte)2)) throw Invalid();
            if (witness.Availability == 2) HoldSqlRelations(value.Locator.Role);
            var alias = await ReadPortableSqlAliasAsync(witness).ConfigureAwait(false);
            if (value.Presence == ProfileTransferCaptureAssetPresence.Value)
            {
                ProfileTransferCapturePackTarget? capturedMailPack = null;
                if (alias.Namespace != value.NamespaceOrdinal || alias.Ordinal != value.AliasOrdinal || value.AliasSpace != ProfileTransferCaptureAliasSpace.SqlAsset) throw Invalid();
                var table = await ReadSqlTableObservationAsync(sqlTableSlots![witness.Item]).ConfigureAwait(false);
                var expectedEncoding = table.Encoding switch
                {
                    ProfileLogicalSqlTextEncoding.Utf8 => ProfileTransferCaptureKeyEncoding.Utf8,
                    ProfileLogicalSqlTextEncoding.Utf16LittleEndian => ProfileTransferCaptureKeyEncoding.Utf16LittleEndian,
                    ProfileLogicalSqlTextEncoding.Utf16BigEndian => ProfileTransferCaptureKeyEncoding.Utf16BigEndian,
                    _ => throw Invalid()
                };
                if (value.Encoding != expectedEncoding) throw Invalid();
                var definition = await FindSqlAliasAsync(alias.Namespace, alias.Ordinal).ConfigureAwait(false);
                if (definition is not null)
                {
                    var target = await ReadTargetAsync(definition.TargetOrdinal).ConfigureAwait(false);
                    var historical = value.Locator.Role == ProfileTransferDocumentRole.Historical;
                    var expectedRoot = historical && root == ProfileTransferAssetRootKind.ManagedMailboxBlob ?
                        ProfileTransferAssetRootKind.HistoricalRecovery : root;
                    if (target is not ProfileTransferCapturePackTarget pack || pack.Root != expectedRoot ||
                        (historical && root == ProfileTransferAssetRootKind.ManagedMailboxBlob ?
                            pack.Type != ProfileTransferAssetType.HistoricalBlob :
                            !ProfileTransferSqlCarrierPolicy.CapturedAssetTypeMatches(policy.Name, column.Name, pack.Type)) ||
                        pack.Disposition == ProfileTransferAssetReferenceDisposition.Unreferenced) throw Invalid();
                    if (historical)
                    {
                        var packGroup = await ReadGroupAsync(pack.PayloadGroup).ConfigureAwait(false);
                        if (packGroup.SourceRole != ProfileTransferDocumentRole.Historical ||
                            packGroup.GroupKind != ProfileTransferCaptureGroupKind.AssetPack ||
                            expectedRoot == ProfileTransferAssetRootKind.HistoricalRecovery &&
                                (packGroup.SourceId != 6 || families![packGroup.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Recovery ||
                                    pack.Disposition != ProfileTransferAssetReferenceDisposition.Historical)) throw Invalid();
                    }
                    capturedMailPack = pack;
                    await AppendSqlAliasUseAsync(alias.Namespace, alias.Ordinal).ConfigureAwait(false);
                    // Current producer leaves original Resolution.Unresolved
                    // even after a genuine later target receipt is recorded.
                }
                else if (value.Resolution == ProfileTransferCaptureResolution.Matched) throw Invalid();
                if (root == ProfileTransferAssetRootKind.ManagedMailboxBlob && value.Locator.Role == ProfileTransferDocumentRole.Current)
                    CaptureMailAssetUse(witness, value, capturedMailPack);
            }
            // Empty/None/alias0/NoValue is not a positive target relation.
        }
        await AppendSqlMembershipClaimAsync(witness.Offset, 7).ConfigureAwait(false); sqlObservedRelations![0]++; sqlValidatedRelations++;
    }
    private async Task ValidateSqlHistoricalAsync(ProfileTransferCaptureHistoricalOccurrence value)
    {
        if (!await SupportedSqlLocatorAsync(value.Locator).ConfigureAwait(false)) return;
        if (value.AliasSpace == ProfileTransferCaptureAliasSpace.DocumentHistory)
        {
            var nested = await LocateSqlWitnessAsync(value.Locator, nestedCleaning: true).ConfigureAwait(false);
            var actionFormat=(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(nested.Catalog) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(nested.Catalog))?nested.RowActionFormat:1;
            if (!ProfileTransferCaptureArchiveCodec.IsFrozenCleaningSqlHistoricalLocation(
                manifest.Items[observationItem].PayloadSchemaVersion, value.Locator,
                (ProfileTransferDocumentRelationKind)value.OriginalRelationKind,
                sourceCatalog:nested.Catalog,rowActionFormat:actionFormat)) throw Invalid();
            if (!(MailCleaningCohortStorageFormat.IsSourceCatalog(nested.Catalog) ||
                MailSubscriptionCurrentActionsFormat.IsSourceCatalog(nested.Catalog) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(nested.Catalog)) ||
                nested.Known != MailCleaningCohortStorageFormat.BatchesKnownTableId || nested.NestedElement < 0 ||
                nested.Disposition != (byte)ProfileTransferSqlDisposition.InertCleaningBatchDocument ||
                nested.Relation != value.OriginalRelationKind || nested.Number != value.CanonicalPositiveOrdinal ||
                nested.Kind != (byte)ProfileTransferSqlValueKind.ArchivalRelationship) throw Invalid();
            // Deterministic original TPDD relation order binds the captured
            // element to its exact JSON path on this same SQL field. History
            // equality here grants no replay or active writer authority.
            await AppendSqlMembershipClaimAsync(nested.Offset, 8).ConfigureAwait(false);
            sqlObservedRelations![1]++; sqlValidatedRelations++; return;
        }
        var witness = await LocateSqlWitnessAsync(value.Locator).ConfigureAwait(false);
        if (witness.Kind != (byte)ProfileTransferSqlValueKind.ArchivalRelationship || witness.Relation != value.OriginalRelationKind ||
            value.AliasSpace != ProfileTransferCaptureAliasSpace.SqlHistory) throw Invalid();
        var alias = await ReadPortableSqlAliasAsync(witness,
            historicalRelationship: value.Locator.Role == ProfileTransferDocumentRole.Historical).ConfigureAwait(false);
        if (alias.Ordinal != value.CanonicalPositiveOrdinal) throw Invalid();
        // The archived field's exact family/alias is checked; no source episode,
        // historical native target or fresh original authority is reconstructed.
        holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
        await AppendSqlMembershipClaimAsync(witness.Offset, 8).ConfigureAwait(false); sqlObservedRelations![1]++; sqlValidatedRelations++;
    }
    private async Task ValidateSqlProjectionAsync(ProfileTransferCaptureProjectionObservation value)
    {
        if (!await SupportedSqlLocatorAsync(value.Locator).ConfigureAwait(false)) return;
        var witness = await LocateSqlWitnessAsync(value.Locator).ConfigureAwait(false);
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(witness.Known, witness.Catalog).Policy;
        var column = policy.Columns[witness.Field];
        var expected = column.Disposition switch
        {
            ProfileTransferSqlDisposition.AuthorityDetailsOmitted => ProfileTransferCaptureDisposition.AuthorityOmitted,
            ProfileTransferSqlDisposition.PrivatePathDetailsOmitted => ProfileTransferCaptureDisposition.PrivatePathOmitted,
            ProfileTransferSqlDisposition.DiagnosticDetailsOmitted => ProfileTransferCaptureDisposition.DiagnosticOmitted,
            ProfileTransferSqlDisposition.ExistingQueuedPolicy when column.Name == "last_error" => ProfileTransferCaptureDisposition.AuthorityOmitted,
            ProfileTransferSqlDisposition.ExistingQueuedPolicy when column.Name == "request_sha256" => ProfileTransferCaptureDisposition.AuthorityOmitted,
            ProfileTransferSqlDisposition.ExistingQueuedPolicy when witness.Availability == 1 => ProfileTransferCaptureDisposition.AuthorityOmitted,
            _ => throw Invalid()
        };
        if (witness.Kind != (byte)ProfileTransferSqlValueKind.DetailsOmitted || value.Disposition != expected) throw Invalid();
        if (witness.Availability == 1) HoldSqlRelations(value.Locator.Role);
        else if (value.OriginalPresence != (witness.Presence switch
            { 0 => ProfileTransferDocumentExcludedPresence.Null, 1 => ProfileTransferDocumentExcludedPresence.Empty, 2 => ProfileTransferDocumentExcludedPresence.Present, _ => throw Invalid() })) throw Invalid();
        await AppendSqlMembershipClaimAsync(witness.Offset, 9).ConfigureAwait(false); sqlObservedRelations![2]++; sqlValidatedRelations++;
    }
    private async Task ValidateSqlEdgeAsync(ProfileTransferCaptureParentEdge value)
    {
        if (!await SupportedSqlLocatorAsync(value.Child).ConfigureAwait(false) || !await SupportedSqlLocatorAsync(value.Parent).ConfigureAwait(false)) return;
        var child = await LocateSqlWitnessAsync(value.Child).ConfigureAwait(false);
        var parent = await LocateSqlWitnessAsync(value.Parent).ConfigureAwait(false);
        var cp = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(child.Known, child.Catalog).Policy;
        var pp = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(parent.Known, parent.Catalog).Policy;
        var passFound = -1; long childSecond = -1, parentSecond = -1;
        for (var pass = 0; pass < 7; pass++)
        {
            var c = ProfileTransferSqlCarrierPolicy.CapturedParentRole(pass, cp.Name);
            var p = ProfileTransferSqlCarrierPolicy.CapturedParentRole(pass, pp.Name);
            if (c.Role != 1 || p.Role != 0 || c.Family != value.Family || p.Family != value.Family) continue;
            if (child.Field != SqlFieldIndex(cp, c.Key!) || parent.Field != SqlFieldIndex(pp, p.Key!)) throw Invalid();
            if (passFound >= 0) throw Invalid(); passFound = pass;
            if (c.SecondKey is { } ck) childSecond = (await LocateSqlWitnessAsync(value.Child, SqlFieldIndex(cp, ck)).ConfigureAwait(false)).Offset;
            if (p.SecondKey is { } pk) parentSecond = (await LocateSqlWitnessAsync(value.Parent, SqlFieldIndex(pp, pk)).ConfigureAwait(false)).Offset;
        }
        if (passFound < 0 || value.Observation != ProfileTransferCaptureJoin.Resolved || child.Source != parent.Source ||
            child.Catalog != parent.Catalog || await CompareSqlTextAsync(child, parent).ConfigureAwait(false) != 0 || (childSecond >= 0) != (parentSecond >= 0)) throw Invalid();
        if (childSecond >= 0)
        {
            var c = await ReadSqlWitnessAsync(childSecond, sqlValueLeft!).ConfigureAwait(false);
            var p = await ReadSqlWitnessAsync(parentSecond, sqlValueRight!).ConfigureAwait(false);
            if (await CompareSqlTextAsync(c, p).ConfigureAwait(false) != 0) throw Invalid();
        }
        PutSqlJoin(new(child.Offset, parent.Offset, passFound, 0), indexControl!);
        await sqlRelationsFile!.WriteAsync(checked(sqlRelationRecords * SlotBytes + (sqlJoinCount + sqlClaimCount) * IndexBytes), indexControl!).ConfigureAwait(false);
        sqlClaimCount++; sqlObservedEdges![passFound]++; sqlValidatedEdges++;
    }
    private async Task ValidateSqlParentAsync(ProfileTransferCaptureParentObservation value)
    {
        if (!await SupportedSqlLocatorAsync(value.Locator).ConfigureAwait(false)) return;
        var row = await LocateSqlWitnessAsync(value.Locator, -1).ConfigureAwait(false);
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(row.Known, row.Catalog).Policy;
        var found = false;
        for (var pass = 0; pass < 7; pass++)
        { var role = ProfileTransferSqlCarrierPolicy.CapturedParentRole(pass, policy.Name); if (role.Role == 0 && role.Family == value.Family) found = true; }
        if (!found || value.Locator.FieldOrdinal != 0) throw Invalid();
        var length = FirstSqlMetadataColumn(policy, 0); var hash = FirstSqlMetadataColumn(policy, 1); var state = FirstSqlMetadataColumn(policy, 2);
        var lp = ProfileTransferCaptureScalarPresence.Unobserved; long number = 0;
        if (length >= 0)
        {
            var cell = await LocateSqlWitnessAsync(value.Locator, length).ConfigureAwait(false);
            lp = cell.Kind == (byte)ProfileTransferSqlValueKind.Null ? ProfileTransferCaptureScalarPresence.Null :
                cell.Kind == (byte)ProfileTransferSqlValueKind.Integer && cell.Number >= 0 ? ProfileTransferCaptureScalarPresence.Known : ProfileTransferCaptureScalarPresence.Malformed;
            if (lp == ProfileTransferCaptureScalarPresence.Known) number = cell.Number;
        }
        if (value.LengthPresence != lp || value.ObservedLength != number) throw Invalid();
        var hp = ProfileTransferCaptureScalarPresence.Unobserved; string? expectedHash = null;
        if (hash >= 0)
        {
            var cell = await LocateSqlWitnessAsync(value.Locator, hash).ConfigureAwait(false);
            if (cell.Kind == (byte)ProfileTransferSqlValueKind.Null) hp = ProfileTransferCaptureScalarPresence.Null;
            else if (cell.Kind == (byte)ProfileTransferSqlValueKind.Text && cell.TextBytes == 128)
            {
                var actualText = sqlTextLeft ?? throw Invalid();
                await sqlValuesFile!.ReadAsync(cell.TextOffset, actualText.AsMemory(0, 128)).ConfigureAwait(false);
                expectedHash = SqlObservedHash(actualText); hp = expectedHash is null ? ProfileTransferCaptureScalarPresence.Malformed : ProfileTransferCaptureScalarPresence.Known;
            }
            else hp = ProfileTransferCaptureScalarPresence.Malformed;
        }
        if (value.HashPresence != hp || value.ObservedContentHash != expectedHash) throw Invalid();
        var sf = ProfileTransferCaptureInertStateFamily.Unobserved; var code = 0;
        if (state >= 0)
        {
            var cell = await LocateSqlWitnessAsync(value.Locator, state).ConfigureAwait(false);
            if (cell.Kind == (byte)ProfileTransferSqlValueKind.Null) sf = ProfileTransferCaptureInertStateFamily.Null;
            else if (cell.Kind == (byte)ProfileTransferSqlValueKind.Integer && cell.Number is >= int.MinValue and <= int.MaxValue)
            { sf = ProfileTransferCaptureInertStateFamily.SqlInteger; code = (int)cell.Number; }
            else if (cell.Kind == (byte)ProfileTransferSqlValueKind.Text && cell.TextBytes <= 38)
            {
                var actualText = sqlTextLeft ?? throw Invalid();
                await sqlValuesFile!.ReadAsync(cell.TextOffset, actualText.AsMemory(0, checked((int)cell.TextBytes))).ConfigureAwait(false);
                code = SqlObservedTextState(policy.Name, actualText, checked((int)cell.TextBytes));
                sf = code == 0 ? ProfileTransferCaptureInertStateFamily.Malformed : policy.Name switch
                {
                    "draft_publications" or "provider_content_publications" => ProfileTransferCaptureInertStateFamily.DraftOrProviderPublicationText,
                    "generic_blob_publications" => ProfileTransferCaptureInertStateFamily.GenericBlobPublicationText,
                    "local_import_blob_publications" => ProfileTransferCaptureInertStateFamily.ImportBlobPublicationText,
                    "deferred_blob_deletion_candidates" => ProfileTransferCaptureInertStateFamily.DeferredDeletionText,
                    _ => ProfileTransferCaptureInertStateFamily.Malformed
                };
            }
            else sf = ProfileTransferCaptureInertStateFamily.Malformed;
        }
        if (value.StateFamily != sf || value.OriginalInertState != code) throw Invalid();
        await AppendSqlMembershipClaimAsync(row.Offset, 10).ConfigureAwait(false); sqlObservedRelations![3]++; sqlValidatedRelations++;
    }
    private static int FirstSqlMetadataColumn(ProfileTransferSqlTablePolicy policy, int category)
    {
        for (var field = 0; field < policy.Columns.Count; field++)
        {
            var name = policy.Columns[field].Name;
            if ((category == 0 && name is "plaintext_length" or "size_bytes" or "observed_plaintext_length") ||
                (category == 1 && name is "sha256" or "content_hash" or "observed_sha256" or "plaintext_sha256" or "observed_content_hash") ||
                (category == 2 && name == "state")) return field;
        }
        return -1;
    }
    private static string? SqlObservedHash(byte[] source)
    {
        Span<char> digits = stackalloc char[64];
        for (var i = 0; i < 64; i++)
        {
            var c = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(2 * i));
            if (c is >= '0' and <= '9' or >= 'a' and <= 'f') digits[i] = (char)c;
            else if (c is >= 'A' and <= 'F') digits[i] = (char)(c + ('a' - 'A'));
            else return null;
        }
        return new string(digits); // one bounded 128-byte text value, within fixed controls policy
    }
    private static bool SqlAsciiEquals(byte[] value, int bytes, string expected)
    {
        if (bytes != checked(expected.Length * 2)) return false;
        for (var i = 0; i < expected.Length; i++) if (BinaryPrimitives.ReadUInt16LittleEndian(value.AsSpan(2 * i)) != expected[i]) return false;
        return true;
    }
    private static int SqlObservedTextState(string table, byte[] value, int bytes) => table switch
    {
        "draft_publications" or "provider_content_publications" => SqlAsciiEquals(value, bytes, "Planned") ? 1 : SqlAsciiEquals(value, bytes, "Committed") ? 2 : SqlAsciiEquals(value, bytes, "Held") ? 3 : 0,
        "generic_blob_publications" => SqlAsciiEquals(value, bytes, "Capturing") ? 4 : SqlAsciiEquals(value, bytes, "Sealed") ? 5 : SqlAsciiEquals(value, bytes, "Committed") ? 2 : SqlAsciiEquals(value, bytes, "Held") ? 3 : 0,
        "local_import_blob_publications" => SqlAsciiEquals(value, bytes, "Pending") ? 6 : SqlAsciiEquals(value, bytes, "Committed") ? 2 : 0,
        "deferred_blob_deletion_candidates" => SqlAsciiEquals(value, bytes, "PendingVerification") ? 7 : 0,
        _ => 0
    };
    private async Task AppendSqlMembershipClaimAsync(long offset, int kind)
    {
        PutSqlJoin(new(offset, -1, kind, 0), indexControl!);
        await sqlRelationsFile!.WriteAsync(checked(sqlRelationRecords * SlotBytes + (sqlJoinCount + sqlClaimCount) * IndexBytes), indexControl!).ConfigureAwait(false);
        sqlClaimCount++;
    }
    private async Task AppendSqlAliasUseAsync(ushort ns, long ordinal)
    {
        PutSqlJoin(new(ns, ordinal, 11, 0), indexControl!);
        await sqlRelationsFile!.WriteAsync(checked(sqlRelationRecords * SlotBytes + (sqlJoinCount + sqlClaimCount) * IndexBytes), indexControl!).ConfigureAwait(false);
        sqlClaimCount++;
    }
    private async Task ValidateSqlAliasUsesAsync(CancellationToken token)
    {
        long count = 0;
        for (long index = 0; index < sqlClaimCount; index++)
        {
            token.ThrowIfCancellationRequested();
            await sqlRelationsFile!.ReadAsync(checked(sqlRelationRecords * SlotBytes + (sqlJoinCount + index) * IndexBytes), indexControl!).ConfigureAwait(false);
            if (SqlJoinFrom(indexControl!).Pass != 11) continue;
            await indexA!.WriteAsync(checked(count++ * IndexBytes), indexControl!).ConfigureAwait(false);
        }
        var sorted = await SortSqlIndexAsync(count, 3, token).ConfigureAwait(false); long position = 0;
        for (long index = 0; index < sqlAliasCount; index++)
        {
            var syntax = await ReadSyntaxSlotAsync(sqlRelationsFile!, sqlAliasFirst + index, sqlRelationControl!).ConfigureAwait(false);
            if (syntax is not ProfileTransferCaptureAliasDefinition alias) throw Invalid();
            var found = false;
            while (position < count)
            {
                await sorted.ReadAsync(checked(position * IndexBytes), indexControl!).ConfigureAwait(false); var use = SqlJoinFrom(indexControl!);
                var cmp = use.First.CompareTo(alias.NamespaceOrdinal); if (cmp == 0) cmp = use.Second.CompareTo(alias.CanonicalPositiveOrdinal);
                if (cmp < 0) throw Invalid(); if (cmp > 0) break; found = true; position++;
            }
            if (!found)
            {
                if (!sqlSkippedRelationCarriers) throw Invalid();
                // A skipped original Rules/noncurrent carrier may own this
                // mapping. Its membership stays explicitly unverified.
                HoldSqlRelations();
            }
        }
        if (position != count) throw Invalid();
    }
    private async Task ValidateSqlRelationMembershipAsync(CancellationToken token)
    {
        // Whole target traversal settled before these two admitted index files
        // are reused; original target/manifest/record facts remain in their tape.
        await BuildSqlCoordinateIndexAsync(token).ConfigureAwait(false);
        for (long ordinal = 0; ordinal < sqlRelationRecords; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            var value = await ReadSyntaxSlotAsync(sqlRelationsFile!, ordinal, sqlRelationControl!).ConfigureAwait(false);
            switch (value)
            {
                case ProfileTransferCaptureAssetOccurrence v: await ValidateSqlAssetAsync(v).ConfigureAwait(false); break;
                case ProfileTransferCaptureHistoricalOccurrence v: await ValidateSqlHistoricalAsync(v).ConfigureAwait(false); break;
                case ProfileTransferCaptureProjectionObservation v: await ValidateSqlProjectionAsync(v).ConfigureAwait(false); break;
                case ProfileTransferCaptureParentObservation v: await ValidateSqlParentAsync(v).ConfigureAwait(false); break;
                case ProfileTransferCaptureParentEdge v: await ValidateSqlEdgeAsync(v).ConfigureAwait(false); break;
            }
        }
        // The coordinate index is still the actual original row index here.
        // Subsequent alias/edge sorts reuse its two physical files.
        await ValidatePeerMembershipRowsAsync(token).ConfigureAwait(false);
        // Reject repeated claims to the same actual child/pass before comparing
        // observed counts with independently derived one-parent key groups.
        long observedClaims = 0;
        for (long index = 0; index < sqlClaimCount; index++)
        {
            await sqlRelationsFile!.ReadAsync(checked(sqlRelationRecords * SlotBytes + (sqlJoinCount + index) * IndexBytes), indexControl!).ConfigureAwait(false);
            if (SqlJoinFrom(indexControl!).Pass == 11) continue;
            await indexA!.WriteAsync(checked(observedClaims++ * IndexBytes), indexControl!).ConfigureAwait(false);
        }
        _ = await SortSqlIndexAsync(observedClaims, 2, token).ConfigureAwait(false);
        for (var category = 0; category < 4; category++) if (sqlExpectedRelations![category] != sqlObservedRelations![category]) throw Invalid();
        await ValidateSqlAliasUsesAsync(token).ConfigureAwait(false);
        for (var pass = 0; pass < 7; pass++) await ValidateSqlExpectedEdgesAsync(pass, token).ConfigureAwait(false);
        await ValidatePeerMembershipParentsAsync(token).ConfigureAwait(false);
        // Queued per-authority-cell presence and transformed Rules/complete
        // history semantics cannot be recovered from these portable witnesses.
        // Broad SQL/history and import/Prepared holds deliberately remain.
    }
    private async Task ValidateSqlExpectedEdgesAsync(int pass, CancellationToken token)
    {
        long count = 0;
        for (long index = 0; index < sqlJoinCount; index++)
        {
            token.ThrowIfCancellationRequested();
            await sqlRelationsFile!.ReadAsync(checked(sqlRelationRecords * SlotBytes + index * IndexBytes), indexControl!).ConfigureAwait(false);
            if (SqlJoinFrom(indexControl!).Pass != pass) continue;
            await indexA!.WriteAsync(checked(count++ * IndexBytes), indexControl!).ConfigureAwait(false);
        }
        var sorted = await SortSqlIndexAsync(count, 1, token).ConfigureAwait(false);
        SqlJoin? previous = null; long parents = 0, children = 0, expected = 0;
        void FinishGroup()
        { if (parents > 1) throw Invalid(); if (parents == 1) expected = checked(expected + children); parents = children = 0; }
        for (long index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            await sorted.ReadAsync(checked(index * IndexBytes), indexRight!).ConfigureAwait(false); var next = SqlJoinFrom(indexRight!);
            if (previous is { } before)
            {
                PutSqlJoin(before, indexLeft!);
                if (await CompareSqlIndexAsync(indexLeft!, indexRight!, 1).ConfigureAwait(false) != 0) FinishGroup();
            }
            if (next.Role == 0) parents++; else if (next.Role == 1) children++; else throw Invalid(); previous = next;
        }
        if (previous is not null) FinishGroup();
        if (expected != sqlObservedEdges![pass]) throw Invalid();
    }
    private void RetireSqlRelationControls()
    {
        foreach (var bytes in new[] { sqlRelationControl, sqlValueControl, sqlValueLeft, sqlValueRight, sqlTextLeft, sqlTextRight })
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        if (sqlRowFields is not null) Array.Clear(sqlRowFields);
        if (sqlNamespaceGroups is not null) Array.Clear(sqlNamespaceGroups);
        if (sqlNamespaceSources is not null) Array.Clear(sqlNamespaceSources);
        if (sqlNamespacePrefixes is not null) Array.Clear(sqlNamespacePrefixes);
        if (sqlObservedEdges is not null) Array.Clear(sqlObservedEdges);
        if (sqlExpectedRelations is not null) Array.Clear(sqlExpectedRelations);
        if (sqlObservedRelations is not null) Array.Clear(sqlObservedRelations);
        sqlRelationControl = sqlValueControl = sqlValueLeft = sqlValueRight = sqlTextLeft = sqlTextRight = null;
        sqlRowFields = sqlNamespaceGroups = sqlObservedEdges = sqlExpectedRelations = sqlObservedRelations = null; sqlNamespaceSources = null; sqlNamespacePrefixes = null;
        sqlRelationsFile = sqlValuesFile = sqlCoordinateIndex = null;
    }
}
