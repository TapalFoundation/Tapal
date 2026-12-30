using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed partial class SqlAssociationLedger
    {
        private static ushort CaptureKnownTable(ProfileLogicalSqlTable table)
        {
            return ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(table.Name);
        }
        private async Task ObserveCaptureAsync(Invocation frame, ProfileCaptureSqlRelationObservation copied,
            CancellationToken token)
        {
            if (owner.RelationObserver is not { } consumer) return;
            var actual = consumer(copied, token); frame.Child = actual;
            try { await actual.ConfigureAwait(false); }
            catch (Exception error) { owner.RecordCaptureObservationFailure(error); throw; }
        }
        private async Task ObserveCaptureProjectionPageAsync(Invocation frame, PagePlan plan)
        {
            if (owner.RelationObserver is null) return;
            var policy = ProfileTransferSqlCarrierPolicy.Specification(plan.Table.Name, plan.Catalog);
            var known = CaptureKnownTable(plan.Table);
            foreach (var row in plan.Rows)
                for (var column = 0; column < row.Cells.Length; column++)
                {
                    var rule = policy.Columns[column]; var cell = row.Cells[column];
                    if (!Omit(rule, plan.Table.Name)) continue;
                    var disposition = rule.Disposition switch
                    {
                        ProfileTransferSqlDisposition.AuthorityDetailsOmitted => ProfileTransferCaptureDisposition.AuthorityOmitted,
                        ProfileTransferSqlDisposition.PrivatePathDetailsOmitted => ProfileTransferCaptureDisposition.PrivatePathOmitted,
                        ProfileTransferSqlDisposition.DiagnosticDetailsOmitted => ProfileTransferCaptureDisposition.DiagnosticOmitted,
                        _ => ProfileTransferCaptureDisposition.AuthorityOmitted
                    };
                    var presence = cell.Kind == ProfileLogicalSqlCellKind.Null ? ProfileTransferDocumentExcludedPresence.Null :
                        cell.Kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob && cell.Length == 0 ?
                            ProfileTransferDocumentExcludedPresence.Empty : ProfileTransferDocumentExcludedPresence.Present;
                    await ObserveCaptureAsync(frame, new(ProfileCaptureSqlRelationKind.Projection, plan.Table.Ordinal,
                        row.Ordinal, column, 0, KnownTableId: known, Disposition: disposition, OriginalPresence: presence),
                        CancellationToken.None).ConfigureAwait(false);
                }
        }
        private async Task ObserveCaptureAliasCellAsync(Invocation frame, TapeRow row, int column, long alias,
            int route, CancellationToken token)
        {
            if (owner.RelationObserver is null) return;
            var policy = ProfileTransferSqlCarrierPolicy.Specification(row.Plan.Table.Name, row.Plan.Catalog);
            var rule = policy.Columns[column]; var cell = row.Row.Cells[column]; var known = CaptureKnownTable(row.Plan.Table);
            if (rule.Disposition == ProfileTransferSqlDisposition.RemappedArchivalRelationship && cell.Kind != ProfileLogicalSqlCellKind.Null)
            {
                if (alias <= 0 || rule.RelationKind is null) throw new ProfileSqlMalformedException();
                await ObserveCaptureAsync(frame, new(ProfileCaptureSqlRelationKind.Historical, row.Plan.Table.Ordinal,
                    row.Row.Ordinal, column, 0, KnownTableId: known, PositiveAlias: alias,
                    OriginalRelationKind: (byte)rule.RelationKind.Value), token).ConfigureAwait(false);
            }
            if (route < 0) return;
            var presence = cell.Kind == ProfileLogicalSqlCellKind.Null ? ProfileTransferCaptureAssetPresence.Null :
                cell.Length == 0 ? ProfileTransferCaptureAssetPresence.Empty : ProfileTransferCaptureAssetPresence.Value;
            var encoding = presence != ProfileTransferCaptureAssetPresence.Value ? ProfileTransferCaptureKeyEncoding.None :
                row.Plan.Encoding switch
                {
                    ProfileLogicalSqlTextEncoding.Utf8 => ProfileTransferCaptureKeyEncoding.Utf8,
                    ProfileLogicalSqlTextEncoding.Utf16LittleEndian => ProfileTransferCaptureKeyEncoding.Utf16LittleEndian,
                    ProfileLogicalSqlTextEncoding.Utf16BigEndian => ProfileTransferCaptureKeyEncoding.Utf16BigEndian,
                    _ => throw new ProfileSqlMalformedException()
                };
            await ObserveCaptureAsync(frame, new(ProfileCaptureSqlRelationKind.Asset, row.Plan.Table.Ordinal,
                row.Row.Ordinal, column, 0, KnownTableId: known,
                PositiveAlias: presence == ProfileTransferCaptureAssetPresence.Value ? alias : 0,
                Presence: presence, Encoding: encoding), token).ConfigureAwait(false);
        }
        private async Task ObserveCaptureCleaningRelationshipAsync(Invocation frame,TapeRow row,
            CleaningRelationship occurrence,long alias,CancellationToken token)
        {
            if (owner.RelationObserver is null) return;
            if (!IsCleaningBatchRow(row.Plan.Table.Name,row.Plan.Catalog) || alias <= 0 || alias > aliasGroups)
                throw new ProfileSqlMalformedException();
            var actionFormat=RequireCleaningRowActionFormat(row.Plan,row.Row);
            // Exact original SQL row/column and original TPDD visitor ordinal;
            // this cannot be mistaken for a file or a live queue permission.
            var path = StrictUtf8.GetString(row.Bytes.Value.AsSpan(occurrence.PathOffset,occurrence.PathLength));
            await ObserveCaptureAsync(frame,new(ProfileCaptureSqlRelationKind.DocumentHistorical,row.Plan.Table.Ordinal,
                row.Row.Ordinal,occurrence.Column,occurrence.ElementOrdinal,KnownTableId:CaptureKnownTable(row.Plan.Table),
                PositiveAlias:alias,OriginalRelationKind:(byte)occurrence.Kind)
                { NestedJsonPath = path, SourceCatalog = row.Plan.Catalog, RowActionFormat = actionFormat },token).ConfigureAwait(false);
        }
        private async Task ObserveCaptureParentAsync(Invocation frame, TapeRow row, int pass,
            ScalarObservation observed, CancellationToken token)
        {
            if (owner.RelationObserver is null) return;
            Cell? length = null, hash = null, state = null;
            for (var index = 0; index < row.Row.Cells.Length; index++)
            {
                var name = row.Plan.Table.Columns[index].Name;
                if (name is "plaintext_length" or "size_bytes" or "observed_plaintext_length") length ??= row.Row.Cells[index];
                if (name is "sha256" or "content_hash" or "observed_sha256" or "plaintext_sha256" or "observed_content_hash") hash ??= row.Row.Cells[index];
                if (name == "state") state = row.Row.Cells[index];
            }
            var lp = length is null ? ProfileTransferCaptureScalarPresence.Unobserved :
                length.Value.Kind == ProfileLogicalSqlCellKind.Null ? ProfileTransferCaptureScalarPresence.Null :
                (observed.Flags & 1) != 0 ? ProfileTransferCaptureScalarPresence.Known : ProfileTransferCaptureScalarPresence.Malformed;
            var hp = hash is null ? ProfileTransferCaptureScalarPresence.Unobserved :
                hash.Value.Kind == ProfileLogicalSqlCellKind.Null ? ProfileTransferCaptureScalarPresence.Null :
                (observed.Flags & 8) != 0 ? ProfileTransferCaptureScalarPresence.Known : ProfileTransferCaptureScalarPresence.Malformed;
            var sf = state is null ? ProfileTransferCaptureInertStateFamily.Unobserved :
                state.Value.Kind == ProfileLogicalSqlCellKind.Null ? ProfileTransferCaptureInertStateFamily.Null :
                (observed.Flags & 64) == 0 ? ProfileTransferCaptureInertStateFamily.Malformed :
                state.Value.Kind == ProfileLogicalSqlCellKind.Integer ? ProfileTransferCaptureInertStateFamily.SqlInteger :
                row.Plan.Table.Name switch
                {
                    "draft_publications" or "provider_content_publications" => ProfileTransferCaptureInertStateFamily.DraftOrProviderPublicationText,
                    "generic_blob_publications" => ProfileTransferCaptureInertStateFamily.GenericBlobPublicationText,
                    "local_import_blob_publications" => ProfileTransferCaptureInertStateFamily.ImportBlobPublicationText,
                    "deferred_blob_deletion_candidates" => ProfileTransferCaptureInertStateFamily.DeferredDeletionText,
                    _ => ProfileTransferCaptureInertStateFamily.Malformed
                };
            string? digest = null;
            if (hp == ProfileTransferCaptureScalarPresence.Known)
            {
                Span<byte> bytes = stackalloc byte[32]; BinaryPrimitives.WriteUInt64LittleEndian(bytes, observed.D0);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], observed.D1); BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], observed.D2);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[24..], observed.D3); digest = Convert.ToHexStringLower(bytes);
            }
            await ObserveCaptureAsync(frame, new(ProfileCaptureSqlRelationKind.Parent, row.Plan.Table.Ordinal,
                row.Row.Ordinal, 0, 0, KnownTableId: CaptureKnownTable(row.Plan.Table),
                ParentFamily: (ProfileTransferCaptureParentFamily)JoinFamily(pass), LengthPresence: lp,
                ObservedLength: lp == ProfileTransferCaptureScalarPresence.Known ? observed.Length : 0,
                HashPresence: hp, ObservedHash: digest, StateFamily: sf,
                OriginalState: sf is ProfileTransferCaptureInertStateFamily.Unobserved or ProfileTransferCaptureInertStateFamily.Null or
                    ProfileTransferCaptureInertStateFamily.Malformed ? 0 : observed.State), token).ConfigureAwait(false);
        }
        private readonly record struct CaptureCoordinate(int Table, ushort Known, long Row, int Column);
        private async Task<CaptureCoordinate> ObserveCaptureCoordinateAsync(Invocation frame, Index index)
        {
            var row = await ReadRowAsync(frame, index.RowOffset).ConfigureAwait(false); Exception? first = null;
            CaptureCoordinate copied = default;
            try
            {
                if (row.GlobalRow != index.GlobalRow || row.Plan.Table.Ordinal != index.Table || index.Column < 0 ||
                    index.Column >= row.Row.Cells.Length) throw new ProfileSqlMalformedException();
                copied = new(row.Plan.Table.Ordinal, CaptureKnownTable(row.Plan.Table), row.Row.Ordinal, index.Column);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            try { await RetireRowAsync(row).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return copied;
        }
        private async Task ObserveCaptureEdgeAsync(Invocation frame, Index child, Index parent, int pass, CancellationToken token)
        {
            if (owner.RelationObserver is null) return;
            var actualChild = await ObserveCaptureCoordinateAsync(frame, child).ConfigureAwait(false);
            var actualParent = await ObserveCaptureCoordinateAsync(frame, parent).ConfigureAwait(false);
            await ObserveCaptureAsync(frame, new(ProfileCaptureSqlRelationKind.Edge, actualChild.Table, actualChild.Row,
                actualChild.Column, 0, KnownTableId: actualChild.Known, ParentKnownTableId: actualParent.Known,
                ParentFamily: (ProfileTransferCaptureParentFamily)JoinFamily(pass), ParentTableOrdinal: actualParent.Table,
                ParentRowOrdinal: actualParent.Row, ParentFieldOrdinal: actualParent.Column), token).ConfigureAwait(false);
        }
    }
}
