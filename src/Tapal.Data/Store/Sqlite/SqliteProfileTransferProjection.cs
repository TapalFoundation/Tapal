using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Pure dormant actual-P1 adapter. A later genuine assembler must bind it in
    // the real borrowed callback; it cannot manufacture the private read context.
    // Queue7 and Rules4 deliberately retain their existing actual-owned routes.
    private async Task ProjectBorrowedSqlArchivePageAsync(ProfileSqlBorrowedRead retained,
        ProfileLogicalSqlTable table,ReadOnlyMemory<byte> borrowedPage,ProfilePhysicalResourceLoan actualOutputResources,
        Func<ProfileTransferSqlArchiveRow,ProfileTransferQueuedProjection,CancellationToken,Task> retainedConsumer,
        IReadOnlyDictionary<ProfileTransferSqlRelationshipKey,string>? archivalRelationships,
        IReadOnlyDictionary<string,string>? assembledAssetReferences,CancellationToken token)
    {
        RequireProfileLogicalSqlRead(retained);
        var read = retained.Context.Operation.ProfileRead ?? throw ProfileSqlOwnership();
        read.RequireCurrentOwnership(ProfileMutationParticipant ?? throw ProfileSqlOwnership(),this);
        var observed = retained.ObservedTables.SingleOrDefault(x => ReferenceEquals(x.Table,table)) ?? throw ProfileSqlOwnership();
        var physical = retained.Context.Operation.Physical; var phase = ProfileLogicalSqlFault.Read;
        var owner = ProfileTransferQueuedProjection.ForSqlPage(
            error => { retained.Record(error,ProfileSqlArchiveClassify(error,phase)); read.RecordBodyFailure(error); },
            error => { retained.Record(error,ProfileLogicalSqlFault.Read); physical.SqlChildren.RecordRetirementFailure(error); },
            actualOutputResources.RecordRetirementFailure);
        actualOutputResources.Retain(owner);
        physical.SqlChildren.Retain(owner.CaptureTemporaryRetirement); // Before decoder/parser factories.
        Exception? first = null;
        try
        {
            var rows = owner.RunCapture(() => ProjectBorrowedSqlArchivePage(retained,observed,borrowedPage,owner,archivalRelationships,assembledAssetReferences,value => phase = value,token));
            phase = ProfileLogicalSqlFault.Consumer;
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested(); RequireProfileLogicalSqlRead(retained);
                await owner.ConsumeAsync(() => retainedConsumer(row,owner,token)).ConfigureAwait(false);
            }
        }
        catch (Exception error) { first = error; retained.Record(error,ProfileSqlArchiveClassify(error,phase)); owner.RecordBodyFailure(error); }
        finally
        {
            try { await physical.SqlChildren.RetireAsync(owner.CaptureTemporaryRetirement).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private ProfileTransferSqlArchiveRow[] ProjectBorrowedSqlArchivePage(ProfileSqlBorrowedRead retained,
        ProfileLogicalSqlTableObservation observed,ReadOnlyMemory<byte> page,ProfileTransferQueuedProjection owner,
        IReadOnlyDictionary<ProfileTransferSqlRelationshipKey,string>? relations,IReadOnlyDictionary<string,string>? assets,Action<ProfileLogicalSqlFault> setPhase,CancellationToken token,
        IReadOnlyDictionary<ProfileTransferDocumentRelationshipKey,string>? cleaningRelations = null,
        Action<long,long>? admitCleaningDestinations = null)
    {
        var table = observed.Table; var catalog = retained.ObservedCatalog ?? throw ProfileSqlOwnership();
        ProfileTransferSqlCarrierPolicy.RequireShape(table,catalog);
        var policy = ProfileTransferSqlCarrierPolicy.Specification(table.Name,catalog);
        if (policy.Derived || policy.Columns.Any(column => column.Disposition is ProfileTransferSqlDisposition.ExistingQueuedPolicy or
            ProfileTransferSqlDisposition.ExistingActualRulesProjection)) throw ProfileSqlOwnership();
        var actualDefinition = ProfileSqlTablesForCatalog(catalog).SingleOrDefault(x => x.Name == table.Name) ?? throw ProfileSqlOwnership();
        if (table.SchemaSha256 != actualDefinition.SchemaSha || table.HasSourceRowId != actualDefinition.HasRowId ||
            !table.Columns.SequenceEqual(actualDefinition.Columns)) throw new ProfileSqlMalformedException();
        if (page.Length > ProfileLogicalSqlLimits.MaximumPageBytes) throw new ProfileSqlCapacityException();
        var wire = new QueuedPageReader(page.Span,owner,token); // Same exact reviewed TPLP0001 reader.
        wire.Expect("TPLP0001"u8); if (wire.I32() != table.Ordinal) throw new ProfileSqlMalformedException();
        wire.ExpectAscii(table.SchemaSha256); var pageOrdinal = wire.I64(); var firstRow = wire.I64();
        var count = wire.Count(ProfileLogicalSqlLimits.MaximumRowsPerPage);
        if (wire.I32() != table.Columns.Count || wire.Byte() != (table.HasSourceRowId ? 1 : 0)) throw new ProfileSqlMalformedException();
        var encoding = (ProfileLogicalSqlTextEncoding)wire.Byte();
        if (retained.TextEncoding != encoding || pageOrdinal != observed.DeliveredPageCount || firstRow != observed.DeliveredRowCount ||
            count <= 0 || count > observed.ObservedRowCount-firstRow) throw new ProfileSqlMalformedException();
        var result = new ProfileTransferSqlArchiveRow[count]; long? previousRow = null;
        for (var row = 0; row < count; row++)
        {
            token.ThrowIfCancellationRequested(); long? rowId = table.HasSourceRowId ? wire.I64() : null;
            if (rowId is not null && previousRow is not null && rowId <= previousRow) throw new ProfileSqlMalformedException(); previousRow = rowId;
            var fields = new ProfileTransferSqlField[table.Columns.Count];
            var cleaning = (MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) ||
                MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog)) &&
                table.Name == MailCleaningCohortStorageFormat.BatchesTable;
            ReadOnlyMemory<byte> intentSource = default, receiptSource = default;
            var intentPresent = false; var receiptPresent = false;
            for (var columnIndex = 0; columnIndex < table.Columns.Count; columnIndex++)
            {
                setPhase(ProfileLogicalSqlFault.Read); // Do not carry a prior JSON phase into this cell's decoder/factory.
                var column = policy.Columns[columnIndex]; var kind = (ProfileLogicalSqlCellKind)wire.Byte();
                long number = 0; ReadOnlySpan<byte> bytes = default;
                if (kind is ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real) number = wire.I64();
                else if (kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob) bytes = wire.Blob();
                else if (kind != ProfileLogicalSqlCellKind.Null) throw new ProfileSqlMalformedException();
                if (kind != ProfileLogicalSqlCellKind.Null && (column.DeclaredType == "integer" ? kind != ProfileLogicalSqlCellKind.Integer :
                    column.DeclaredType == "text" ? kind != ProfileLogicalSqlCellKind.TextBytes :
                    column.DeclaredType == "blob" && column.Disposition == ProfileTransferSqlDisposition.InertCleaningBatchDocument
                        ? kind != ProfileLogicalSqlCellKind.Blob :
                    column.DeclaredType == "" && table.Name == "sqlite_sequence" ? kind is not (ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real or ProfileLogicalSqlCellKind.TextBytes) : true))
                    throw new ProfileSqlMalformedException();
                var presence = kind == ProfileLogicalSqlCellKind.Null ? ProfileTransferSqlPresence.Null :
                    (kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob) && bytes.Length == 0 ? ProfileTransferSqlPresence.Empty : ProfileTransferSqlPresence.Present;
                string? text = null;
                // Excluded authority/path/technical values are not decoded,
                // copied, hashed or logged. Structural presence stays explicit.
                if (kind == ProfileLogicalSqlCellKind.TextBytes && column.Disposition is not (ProfileTransferSqlDisposition.AuthorityDetailsOmitted or
                    ProfileTransferSqlDisposition.DiagnosticDetailsOmitted or ProfileTransferSqlDisposition.PrivatePathDetailsOmitted))
                    text = wire.Text(bytes,encoding,ProfileLogicalSqlLimits.MaximumScalarBytes);
                // Genuine private phase assignment before known closed JSON work.
                // Model validation ArgumentException is malformed source A;
                // cancellation/capacity/ownership remain separately classified,
                // and the actual temporary B observer always records Read.
                setPhase(column.Disposition is ProfileTransferSqlDisposition.ClosedStringListJson or ProfileTransferSqlDisposition.ClosedInt32ListJson or
                    ProfileTransferSqlDisposition.ClosedCalendarTemporalJson ? ProfileLogicalSqlFault.Corrupt : ProfileLogicalSqlFault.Read);
                if (column.Disposition == ProfileTransferSqlDisposition.InertCleaningBatchDocument)
                {
                    if (!cleaning || column.Name is not ("intent_json" or "receipt_json")) throw ProfileSqlOwnership();
                    if (kind == ProfileLogicalSqlCellKind.Null)
                        fields[columnIndex] = new(column.Name, new(ProfileTransferSqlValueKind.Null, 0, null,
                            ProfileTransferSqlPresence.Null, column.Disposition));
                    else
                    {
                        if (kind != ProfileLogicalSqlCellKind.Blob || bytes.IsEmpty ||
                            bytes.Length > ProfileTransferDocumentArchiveCodec.MaximumCleaningSqlValueBytes(column.Name) ||
                            !page.Span.Overlaps(bytes, out var offset)) throw new ProfileSqlMalformedException();
                        // Genuine memory borrowed from this exact retained page;
                        // no raw payload copy or parser before same-row phase.
                        var source = page.Slice(offset, bytes.Length);
                        if (column.Name == "intent_json") { intentSource = source; intentPresent = true; }
                        else { receiptSource = source; receiptPresent = true; }
                    }
                    continue;
                }
                var value = ProfileTransferSqlCarrierPolicy.ProjectCell(owner,column,kind,number,text,presence,table.Name,checked(firstRow+row),relations,assets,token);
                fields[columnIndex] = new(column.Name,value);
            }
            if (cleaning)
            {
                var rowActionFormat = RequireCleaningRowActionFormat(fields, catalog);
                var phaseText = RequireCleaningRowText(fields, 15, "phase");
                if (!Enum.TryParse<MailCleaningCohortBatchPhase>(phaseText, out var phase) ||
                    !Enum.IsDefined(phase) || phase.ToString() != phaseText) throw new ProfileSqlMalformedException();
                var parent = RequireCleaningRowText(fields, 0, "cohort_id");
                if (!MailCleaningCohortStorageFormat.IsCanonicalId(parent)) throw new ProfileSqlMalformedException();
                setPhase(ProfileLogicalSqlFault.Corrupt);
                ProjectCleaningColumn(12, "intent_json", 11, "intent_sha256", intentPresent, intentSource);
                ProjectCleaningColumn(14, "receipt_json", 13, "receipt_sha256", receiptPresent, receiptSource);

                void ProjectCleaningColumn(int columnIndex, string column, int digestIndex, string digestColumn,
                    bool present, ReadOnlyMemory<byte> source)
                {
                    var digestValue = fields[digestIndex];
                    if (digestValue.Name != digestColumn) throw new ProfileSqlMalformedException();
                    if (!present)
                    {
                        if (digestValue.Value.Kind != ProfileTransferSqlValueKind.Null) throw new ProfileSqlMalformedException();
                        return;
                    }
                    var digest = RequireCleaningRowText(fields, digestIndex, digestColumn);
                    if (!MailCleaningCohortStorageFormat.IsHash(digest)) throw new ProfileSqlMalformedException();
                    if (cleaningRelations is null || admitCleaningDestinations is null) throw ProfileSqlOwnership();
                    var footprint = phase == MailCleaningCohortBatchPhase.ImportedInert
                        ? ProfileTransferDocumentArchiveCodec.InspectCleaningSqlPortableValue(column, source.Span, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat)
                        : ProfileTransferDocumentArchiveCodec.InspectCleaningSqlActiveValue(column, source.Span, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                    // These roots may coexist until this actual page projection
                    // physically retires: parser/decode, attached occurrence map,
                    // and resolved map. The donor accumulates every real row.
                    admitCleaningDestinations(checked(3 * footprint.ModeledBytes),
                        checked(3 * footprint.OwnedReferenceDestinations));
                    ProfileTransferDocumentValue graph;
                    if (phase == MailCleaningCohortBatchPhase.ImportedInert)
                    {
                        // Stored source digest describes the original active
                        // history, not these transformed portable node bytes.
                        _ = ProfileTransferDocumentArchiveCodec.InspectCleaningSqlPortableValue(column, source.Span, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                        var portable = ProfileTransferDocumentArchiveCodec.DecodeCleaningSqlValue(owner, column, source, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                        graph = ProfileTransferDocumentArchiveCodec.ReobserveCleaningSqlRelationships(owner,
                            table.Name, checked(firstRow + row), column, parent, portable, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                    }
                    else
                    {
                        ProfileTransferDocumentArchiveCodec.ValidateCleaningSqlActiveDigest(source.Span, digest);
                        _ = ProfileTransferDocumentArchiveCodec.InspectCleaningSqlActiveValue(column, source.Span, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                        graph = ProfileTransferDocumentArchiveCodec.ProjectCleaningSqlValue(owner,
                            table.Name, checked(firstRow + row), column, source, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                    }
                    var resolved = ProfileTransferDocumentArchiveCodec.ResolveCleaningSqlRelationships(owner,
                        column, graph, occurrence =>
                        {
                            var scope = occurrence.SqlOccurrence;
                            if (scope is null || scope.TableName != table.Name || scope.RowOrdinal != firstRow + row ||
                                scope.ColumnName != column || scope.ImportedCohortId !=
                                    (phase == MailCleaningCohortBatchPhase.ImportedInert ? parent : null) ||
                                !cleaningRelations.TryGetValue(occurrence, out var alias) || string.IsNullOrEmpty(alias) ||
                                phase != MailCleaningCohortBatchPhase.ImportedInert && alias == occurrence.RawSourceKey)
                                throw ProfileSqlOwnership();
                            return alias;
                        }, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                    var encodedLength = ProfileTransferDocumentArchiveCodec.MeasureCleaningSqlValue(column, resolved, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                    // Exact result body, original writer chunk and bounded
                    // writer/sink state precede their owned-memory factories.
                    admitCleaningDestinations(checked(encodedLength + 64 * 1024 + 4096), 32);
                    var encoded = ProfileTransferDocumentArchiveCodec.EncodeCleaningSqlValue(owner, column, resolved, token, sourceCatalog: catalog, rowActionFormat: rowActionFormat);
                    fields[columnIndex] = new(column, new(ProfileTransferSqlValueKind.Blob, 0, null,
                        ProfileTransferSqlPresence.Present, ProfileTransferSqlDisposition.InertCleaningBatchDocument)
                        { Bytes = encoded });
                }
            }
            result[row] = new(table.Name,table.SchemaSha256,catalog,pageOrdinal,checked(firstRow+row),rowId,fields);
        }
        wire.End(); // Validate the entire known page before its first output callback.
        return result;
    }
    private static int RequireCleaningRowActionFormat(ProfileTransferSqlField[] fields, int catalog)
    {
        if (MailCleaningCohortStorageFormat.IsSourceCatalog(catalog))
        {
            if (fields.Length != MailCleaningCohortTransferFormat.BatchColumns.Count) throw new ProfileSqlMalformedException();
            return MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat;
        }
        if (!(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog)) ||
            fields.Length != MailSubscriptionCurrentActionsTransferFormat.BatchColumns.Count ||
            fields[^1] is not { Name: "row_action_format", Value: { Kind: ProfileTransferSqlValueKind.Integer,
                Presence: ProfileTransferSqlPresence.Present } value } ||
            value.NumberBits is not (MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat or
                MailSubscriptionCurrentActionsFormat.RowActionFormat)) throw new ProfileSqlMalformedException();
        return checked((int)value.NumberBits);
    }

    private static string RequireCleaningRowText(ProfileTransferSqlField[] fields, int index, string name)
    {
        if (index < 0 || index >= fields.Length || fields[index] is not { } field || field.Name != name ||
            field.Value.Kind != ProfileTransferSqlValueKind.Text || field.Value.Presence != ProfileTransferSqlPresence.Present ||
            field.Value.Text is not { Length: > 0 } text) throw new ProfileSqlMalformedException();
        return text;
    }

    // Empty and derived tables have no page callback. Their coverage is observed
    // through this same actual result, under its real retained consumer, after
    // SQL settles. No parsed section or caller-chosen table can enter this seam.
    private Task<bool> ProjectObservedSqlArchiveTablesAsync(SourceSnapshotResult actualResult,
        ProfilePhysicalResourceLoan actualOutputResources,
        Func<ProfileTransferSqlTableObservation,ProfileTransferQueuedProjection,CancellationToken,Task> retainedConsumer,CancellationToken token)
    {
        return actualResult.RunRetainedExportUseAsync(async _ =>
        {
            var section = GetObservedProfileSqlSection(actualResult);
            var owner = ProfileTransferQueuedProjection.ForSqlPage(
                error => actualResult.Record(error,RuleOriginalSourceSnapshotFault.Consumer),
                actualOutputResources.RecordRetirementFailure,actualOutputResources.RecordRetirementFailure);
            actualOutputResources.Retain(owner); // Pure owned data: no parser/native/source helper factory.
            var observations = owner.Run(() => ProjectOwnedSqlArchiveTableObservations(section));
            foreach (var observed in observations)
            {
                token.ThrowIfCancellationRequested();
                await owner.ConsumeAsync(() => retainedConsumer(observed,owner,token)).ConfigureAwait(false);
            }
            return true;
        },token);
    }
    private static ProfileTransferSqlTableObservation[] ProjectOwnedSqlArchiveTableObservations(ProfileLogicalSqlSection section) =>
        section.Tables.Select(observed =>
        {
            ProfileTransferSqlCarrierPolicy.RequireShape(observed.Table, section.ObservedCatalogCount ?? throw ProfileSqlOwnership());
            return new ProfileTransferSqlTableObservation(observed.Table.Name, observed.Table.SchemaSha256, observed.Table.Classification,
                observed.ObservedRowCount, observed.DeliveredRowCount, observed.DeliveredPageCount, observed.DeliveredEncodedBytes, section.ReadState, section.Fault);
        }).ToArray();

    private static ProfileLogicalSqlFault ProfileSqlArchiveClassify(Exception error,ProfileLogicalSqlFault fallback) => error switch
    {
        ProfileTransferQueuedCapacityException => ProfileLogicalSqlFault.Capacity,
        ProfileTransferQueuedOwnershipException or ProfileTransferSqlMappingRequiredException => ProfileLogicalSqlFault.Ownership,
        _ when fallback == ProfileLogicalSqlFault.Consumer => ProfileSqlClassify(error,fallback),
        InvalidDataException or System.Text.Json.JsonException or System.Text.EncoderFallbackException => ProfileLogicalSqlFault.Corrupt,
        _ => ProfileSqlClassify(error,fallback)
    };
}
