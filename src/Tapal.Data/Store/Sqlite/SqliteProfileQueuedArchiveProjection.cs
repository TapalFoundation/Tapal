using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Only the same private original ledger can issue this context after raw
    // source validation or after reading its own exact typed row-tape trailer.
    // The semantic shape carries no source binding IDs, hash or live grant.
    private sealed class SubscriptionQueueSourceObservation(SqlAssociationLedger issuer,object actualSpool,
        object actualPlan,object actualRow,object? tapeStorage,long tapeOffset,long globalRow,
        ProfileSqlBorrowedRead actualRead,ProfileLogicalSqlTable table,int catalog,long page,long row,long? rowId,
        ProfileTransferQueuedPayloadPolicy.SubscriptionQueueOriginShape shape)
    {
        internal readonly SqlAssociationLedger Issuer=issuer;
        internal readonly object ActualSpool=actualSpool,ActualPlan=actualPlan,ActualRow=actualRow;
        internal readonly object? TapeStorage=tapeStorage;
        internal readonly long TapeOffset=tapeOffset,GlobalRow=globalRow;
        internal readonly ProfileSqlBorrowedRead ActualRead=actualRead;
        internal readonly ProfileLogicalSqlTable Table=table;
        internal readonly int Catalog=catalog;
        internal readonly long Page=page,Row=row;
        internal readonly long? RowId=rowId;
        internal readonly ProfileTransferQueuedPayloadPolicy.SubscriptionQueueOriginShape Shape=shape;
        private ReadOnlyMemory<byte> projectedPage;
        internal void BindProjection(ReadOnlyMemory<byte> page)
        {
            if(page.IsEmpty || !projectedPage.IsEmpty)throw ProfileSqlOwnership();
            projectedPage=page;
        }
        internal void ClearProjection()=>projectedPage=default;
        internal void Require(SqliteLocalMailStore store,ProfileSqlBorrowedRead read,ProfileLogicalSqlTable actualTable,
            long actualPage,long actualRow,long? actualRowId,ReadOnlyMemory<byte> exactPage)
        {
            if(projectedPage.IsEmpty || !projectedPage.Equals(exactPage))throw ProfileSqlOwnership();
            Issuer.RequireSubscriptionQueueSourceObservation(this,store,read,actualTable,actualPage,actualRow,actualRowId);
        }
    }

    // This is a dormant pure P1 page consumer. The real P3 assembler must supply
    // its retained output loan and bind this method at the actual borrowed page
    // callback. No DTO or caller-chosen path can construct ProfileSqlBorrowedRead.
    private async Task ProjectBorrowedQueuedArchivePageAsync(ProfileSqlBorrowedRead retained,
        ProfileLogicalSqlTable table,ReadOnlyMemory<byte> borrowedPage,
        ProfilePhysicalResourceLoan actualOutputResources,
        Func<ProfileTransferQueuedArchiveEntry,ProfileTransferQueuedProjection,CancellationToken,Task> retainedConsumer,
        IReadOnlyDictionary<string,string>? assembledAssetReferences,CancellationToken token)
    {
        RequireProfileLogicalSqlRead(retained);
        var read = retained.Context.Operation.ProfileRead ?? throw ProfileSqlOwnership();
        read.RequireCurrentOwnership(ProfileMutationParticipant ?? throw ProfileSqlOwnership(),this);
        var observed = retained.ObservedTables.SingleOrDefault(x => ReferenceEquals(x.Table,table)) ?? throw ProfileSqlOwnership();
        var physical = retained.Context.Operation.Physical;
        // Exact actual source debt and independent output lifetime. The source
        // barrier never closes output attachments or joins the source producer.
        var phase = ProfileLogicalSqlFault.Read;
        var owner = ProfileTransferQueuedProjection.ForSqlPage(
            error => { retained.Record(error,ProfileQueuedProjectionClassify(error,phase)); read.RecordBodyFailure(error); },
            error => { retained.Record(error,ProfileLogicalSqlFault.Read); physical.SqlChildren.RecordRetirementFailure(error); },
            actualOutputResources.RecordRetirementFailure);
        actualOutputResources.Retain(owner);
        physical.SqlChildren.Retain(owner.CaptureTemporaryRetirement);
        Exception? first = null;
        try
        {
            var entries = owner.RunCapture(() => ProjectBorrowedQueuedPage(retained,observed,borrowedPage,owner,assembledAssetReferences,token));
            phase = ProfileLogicalSqlFault.Consumer;
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested(); RequireProfileLogicalSqlRead(retained);
                await owner.ConsumeAsync(() => retainedConsumer(entry,owner,token)).ConfigureAwait(false);
            }
        }
        catch (Exception error) { first = error; retained.Record(error,ProfileQueuedProjectionClassify(error,phase)); owner.RecordBodyFailure(error); }
        finally
        {
            try { await physical.SqlChildren.RetireAsync(owner.CaptureTemporaryRetirement).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private ProfileTransferQueuedArchiveEntry[] ProjectBorrowedQueuedPage(ProfileSqlBorrowedRead retained,
        ProfileLogicalSqlTableObservation observed,ReadOnlyMemory<byte> page,ProfileTransferQueuedProjection owner,
        IReadOnlyDictionary<string,string>? assets,CancellationToken token, bool usesTrackedSendSyntax = false,
        SubscriptionQueueSourceObservation? subscriptionSource = null)
    {
        var table = observed.Table;
        var carrier = table.Name switch
        {
            "operation_queue" => ProfileTransferQueuedCarrier.OperationQueue,
            "operation_review_decisions" => ProfileTransferQueuedCarrier.ReviewDecisions,
            "queue_scheduled_row_instances" => ProfileTransferQueuedCarrier.ScheduledInstances,
            "draft_publications" => ProfileTransferQueuedCarrier.DraftPublications,
            "draft_preparation_cancellations" => ProfileTransferQueuedCarrier.DraftCancellations,
            "draft_publication_blobs" => ProfileTransferQueuedCarrier.DraftBlobReferences,
            "provider_message_locations" => ProfileTransferQueuedCarrier.MessageLocations,
            _ => throw ProfileQueuedProjectionInvalid() // Other SQL carriers need their own P3 policy.
        };
        var specification = ProfileTransferQueuedPayloadPolicy.SqlSpecification(carrier,retained.ObservedCatalog);
        var definition = ProfileSqlTablesForCatalog(retained.ObservedCatalog??throw ProfileQueuedProjectionInvalid()).SingleOrDefault(x => x.Name == table.Name) ?? throw ProfileQueuedProjectionInvalid();
        if (table.Classification != ProfileLogicalSqlTableClass.Persisted || table.SchemaSha256 != definition.SchemaSha ||
            table.HasSourceRowId != definition.HasRowId || !table.Columns.SequenceEqual(definition.Columns) ||
            !table.Columns.Select(x => x.Name).SequenceEqual(specification.Input)) throw ProfileQueuedProjectionInvalid();
        if (page.Length > ProfileLogicalSqlLimits.MaximumPageBytes) throw new ProfileSqlCapacityException();
        var wire = new QueuedPageReader(page.Span,owner,token);
        wire.Expect("TPLP0001"u8); if (wire.I32() != table.Ordinal) throw ProfileQueuedProjectionInvalid();
        wire.ExpectAscii(table.SchemaSha256); var pageOrdinal = wire.I64(); var firstRow = wire.I64();
        var count = wire.Count(ProfileLogicalSqlLimits.MaximumRowsPerPage);
        if (wire.I32() != table.Columns.Count || wire.Byte() != (table.HasSourceRowId ? 1 : 0)) throw ProfileQueuedProjectionInvalid();
        var encoding = (ProfileLogicalSqlTextEncoding)wire.Byte();
        if (retained.TextEncoding != encoding || pageOrdinal != observed.DeliveredPageCount || firstRow != observed.DeliveredRowCount ||
            count <= 0 || count > observed.ObservedRowCount - firstRow) throw ProfileQueuedProjectionInvalid();
        var result = new ProfileTransferQueuedArchiveEntry[count]; long? previousRow = null;
        for (var row = 0; row < count; row++)
        {
            token.ThrowIfCancellationRequested(); long? sourceRow = table.HasSourceRowId ? wire.I64() : null;
            if (sourceRow is not null && previousRow is not null && sourceRow <= previousRow) throw ProfileQueuedProjectionInvalid(); previousRow = sourceRow;
            subscriptionSource?.Require(this,retained,table,pageOrdinal,checked(firstRow+row),sourceRow,page);
            var fields = new List<ProfileTransferQueuedField>(specification.Output.Length);
            // Actual source122 alone has the appended9 cells. The temporary
            // complete source DATA includes omitted operation bindings only for
            // strict comparison before the existing payload parser can enter.
            var sourceOriginFields=carrier==ProfileTransferQueuedCarrier.OperationQueue &&
                (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(retained.ObservedCatalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(retained.ObservedCatalog))
                    ? new List<ProfileTransferQueuedField>(MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns.Count) : null;
            string? payloadText = null, provider = null; ProfileTransferQueuedKind? kind = null; bool hadSourceLease = false;
            ReadOnlySpan<byte> subscriptionPayloadBytes=default;var hasSubscriptionPayload=false;
            for (var column = 0; column < table.Columns.Count; column++)
            {
                var cellKind = (ProfileLogicalSqlCellKind)wire.Byte(); long bits = 0; ReadOnlySpan<byte> bytes = default;
                if (cellKind == ProfileLogicalSqlCellKind.Integer) bits = wire.I64();
                else if (cellKind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob) bytes = wire.Blob();
                else if (cellKind != ProfileLogicalSqlCellKind.Null) throw ProfileQueuedProjectionInvalid();
                var expected = table.Columns[column].DeclaredType;
                if (cellKind != ProfileLogicalSqlCellKind.Null && (expected == "integer" ? cellKind != ProfileLogicalSqlCellKind.Integer :
                    expected == "blob" ? cellKind != ProfileLogicalSqlCellKind.Blob : expected != "text" || cellKind != ProfileLogicalSqlCellKind.TextBytes)) throw ProfileQueuedProjectionInvalid();
                var policy = specification.Columns[column]; var name = policy.Name;
                var originColumn=sourceOriginFields is not null &&
                    column>=table.Columns.Count-MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns.Count;
                if(name=="rules_origin_format" && (cellKind!=ProfileLogicalSqlCellKind.Integer || bits is not (0 or 4)))
                    throw ProfileQueuedProjectionInvalid(); // Before the original payload JSON parser.

                if (name is "lease_owner" or "lease_expires_at_utc") hadSourceLease |= cellKind != ProfileLogicalSqlCellKind.Null;
                if (policy.Action == ProfileTransferQueuedPayloadPolicy.SqlFieldAction.ExcludedAuthority && !originColumn) continue; // Old authority fields are never copied, hashed or logged.
                if(sourceOriginFields is not null && name=="payload")
                {
                    if(cellKind!=ProfileLogicalSqlCellKind.TextBytes)throw ProfileQueuedProjectionInvalid();
                    // The original borrowed page stays owned. Defer even the
                    // payload string/scratch factories until all9 origin cells
                    // have passed their exact shared source comparison below.
                    subscriptionPayloadBytes=bytes;hasSubscriptionPayload=true;continue;
                }
                if (name == "last_error")
                {
                    fields.Add(new("diagnosticpresence",ProfileTransferQueuedValue.Integer(cellKind == ProfileLogicalSqlCellKind.Null ? 1 : bytes.Length == 0 ? 2 : 3)));
                    fields.Add(new("diagnosticdetailsomitted",ProfileTransferQueuedValue.Boolean(cellKind != ProfileLogicalSqlCellKind.Null))); continue;
                }
                if (name == "request_sha256")
                { fields.Add(new("requestfingerprintomitted",ProfileTransferQueuedValue.Boolean(true)));
                  fields.Add(new("requestfingerprintpresence",ProfileTransferQueuedValue.Integer(cellKind == ProfileLogicalSqlCellKind.Null ? 1 : bytes.Length == 0 ? 2 : 3))); continue; }
                ProfileTransferQueuedValue value = cellKind switch
                {
                    ProfileLogicalSqlCellKind.Null => ProfileTransferQueuedValue.Null(),
                    ProfileLogicalSqlCellKind.Integer => ProfileTransferQueuedValue.Integer(bits),
                    ProfileLogicalSqlCellKind.TextBytes => ProfileTransferQueuedValue.String(wire.Text(bytes,encoding,
                        originColumn ? name switch
                        {
                            "subscription_cohort_id" or "subscription_batch_id" => 32,
                            "subscription_action_leg" => 4,
                            _ => MailSubscriptionCurrentActionsFormat.ReadOperationIdCharacters
                        } : name == "payload" ? ProfileTransferQueuedPayloadPolicy.MaximumWireBytes : 65536)),
                    _ => throw ProfileQueuedProjectionInvalid()
                };
                ProfileTransferQueuedField? originField=null;
                if(originColumn)
                {
                    originField=new(name,value);sourceOriginFields!.Add(originField);
                    // Only the complete raw source check below may consume these
                    // bindings. They never enter portable content or a witness.
                    if(policy.Action==ProfileTransferQueuedPayloadPolicy.SqlFieldAction.ExcludedAuthority)continue;
                }
                if (name == "payload")
                { if (value.Kind != ProfileTransferQueuedValueKind.Text) throw ProfileQueuedProjectionInvalid(); payloadText = value.Text; continue; }
                if (name == "storage_key")
                {
                    if (value.Kind != ProfileTransferQueuedValueKind.Text || assets is null || !assets.TryGetValue(value.Text!,out var asset) ||
                        string.IsNullOrEmpty(asset) || asset.Length > 4096) throw ProfileQueuedProjectionInvalid();
                    fields.Add(new("asset_reference",ProfileTransferQueuedValue.String(asset))); continue;
                }
                if (name == "kind")
                {
                    if (value.Kind != ProfileTransferQueuedValueKind.Text || !Enum.TryParse<ProfileTransferQueuedKind>(value.Text,false,out var parsedKind) ||
                        !Enum.IsDefined(parsedKind) || parsedKind.ToString() != value.Text) throw ProfileQueuedProjectionInvalid();
                    kind = parsedKind;
                }
                if (name == "creation_provider_kind" && value.Kind == ProfileTransferQueuedValueKind.Text) provider = value.Text;
                fields.Add(originField ?? new(name == "is_current" ? "was_current_observation" : name,value));
            }
            if(sourceOriginFields is not null)
            {
                var id=fields.Single(field=>field.Name=="id").Value;
                var rules=fields.Single(field=>field.Name=="rules_origin_format").Value;
                if(id.Kind!=ProfileTransferQueuedValueKind.Text || rules.Kind!=ProfileTransferQueuedValueKind.Integer || kind is null)
                    throw ProfileQueuedProjectionInvalid();
                if(subscriptionSource is null)
                    _=ProfileTransferQueuedPayloadPolicy.RequireSourceSubscriptionQueueOrigin(sourceOriginFields,id.Text!,kind.Value,rules.Number);
                else
                    ProfileTransferQueuedPayloadPolicy.RequireOmittedSubscriptionQueueOrigin(sourceOriginFields,kind.Value,rules.Number,subscriptionSource.Shape);
                if(!hasSubscriptionPayload)throw ProfileQueuedProjectionInvalid();
                payloadText=wire.Text(subscriptionPayloadBytes,encoding,ProfileTransferQueuedPayloadPolicy.MaximumWireBytes);
            }
            ProfileTransferQueuedPayloadSlot[] payloads = [];
            if (carrier == ProfileTransferQueuedCarrier.OperationQueue)
            {
                fields.Add(new("hadsourcereplaylease",ProfileTransferQueuedValue.Boolean(hadSourceLease)));
                if (payloadText is null || kind is null) throw ProfileQueuedProjectionInvalid();
                var utf8 = new UTF8Encoding(false,true); var input = owner.AllocateTemporaryBytes(utf8.GetByteCount(payloadText));
                Exception? first = null; ProfileTransferQueuedPayload? payload = null;
                try { utf8.GetBytes(payloadText,input); payload = ProfileTransferQueuedPayloadPolicy.ParsePayload(owner,kind.Value,input,provider,token,usesTrackedSendSyntax); }
                catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
                finally { try { owner.RetireTemporary(input); } catch (Exception error) { first ??= error; } }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); payloads = [new(0,payload!)];
            }
            var excluded = specification.Columns.Count(x => x.Action == ProfileTransferQueuedPayloadPolicy.SqlFieldAction.ExcludedAuthority);
            if (excluded != 0)
            {
                fields.Add(new("authorityfieldsomitted",ProfileTransferQueuedValue.Boolean(true)));
                fields.Add(new("authorityfieldpolicycount",ProfileTransferQueuedValue.Integer(excluded)));
            }
            var entry = new ProfileTransferQueuedArchiveEntry(carrier,table.Name,"Current",retained.ObservedCatalog ?? throw ProfileQueuedProjectionInvalid(),
                pageOrdinal,checked(firstRow+row),sourceRow,ProfileTransferQueuedValue.Object(fields),payloads,usesTrackedSendSyntax);
            ProfileTransferQueuedPayloadPolicy.ValidateEntry(entry, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog,
                entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog,
                entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog, !(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(entry.SourceSchemaVersion) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(entry.SourceSchemaVersion)) && ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(entry.SourceSchemaVersion),
                cleaningEvidenceFrame:MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(entry.SourceSchemaVersion),
                frozenCleaningFrame:MailCleaningCohortStorageFormat.IsSourceCatalog(entry.SourceSchemaVersion),
                currentActionsFrame:MailSubscriptionCurrentActionsFormat.IsSourceCatalog(entry.SourceSchemaVersion),
                stopRetentionFrame:StopRetentionAndVcardOriginFormat.IsSourceCatalog(entry.SourceSchemaVersion)); result[row] = entry;
        }
        wire.End(); // No prefix or hidden trailing page data.
        return result;
    }
    private static ProfileSqlMalformedException ProfileQueuedProjectionInvalid() => new();
    private static ProfileLogicalSqlFault ProfileQueuedProjectionClassify(Exception error,ProfileLogicalSqlFault fallback) => error switch
    {
        ProfileTransferQueuedCapacityException => ProfileLogicalSqlFault.Capacity,
        ProfileTransferQueuedOwnershipException => ProfileLogicalSqlFault.Ownership,
        _ when fallback == ProfileLogicalSqlFault.Consumer => ProfileSqlClassify(error,fallback),
        InvalidDataException or System.Text.Json.JsonException or EncoderFallbackException => ProfileLogicalSqlFault.Corrupt,
        _ => ProfileSqlClassify(error,fallback)
    };
    private ref struct QueuedPageReader(ReadOnlySpan<byte> bytes,ProfileTransferQueuedProjection owner,CancellationToken token)
    {
        private ReadOnlySpan<byte> data = bytes;
        private int position;
        private ReadOnlySpan<byte> Take(int count)
        { token.ThrowIfCancellationRequested(); if (count < 0 || count > data.Length-position) throw ProfileQueuedProjectionInvalid(); var result = data.Slice(position,count); position += count; return result; }
        internal byte Byte() => Take(1)[0]; internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal int Count(int maximum) { var count = I32(); if (count < 0 || count > maximum) throw ProfileQueuedProjectionInvalid(); return count; }
        internal ReadOnlySpan<byte> Blob() => Take(Count(ProfileLogicalSqlLimits.MaximumScalarBytes));
        internal void Expect(ReadOnlySpan<byte> value) { if (!Take(value.Length).SequenceEqual(value)) throw ProfileQueuedProjectionInvalid(); }
        internal void ExpectAscii(string value)
        { foreach (var character in value) if (character > 127 || Byte() != (byte)character) throw ProfileQueuedProjectionInvalid(); }
        internal void End() { if (position != data.Length) throw ProfileQueuedProjectionInvalid(); }
        internal string Text(ReadOnlySpan<byte> bytes,ProfileLogicalSqlTextEncoding encoding,int maximum)
        {
            Encoding decoder = encoding switch
            { ProfileLogicalSqlTextEncoding.Utf8 => new UTF8Encoding(false,true),
              ProfileLogicalSqlTextEncoding.Utf16LittleEndian => new UnicodeEncoding(false,false,true),
              ProfileLogicalSqlTextEncoding.Utf16BigEndian => new UnicodeEncoding(true,false,true), _ => throw ProfileQueuedProjectionInvalid() };
            var count = decoder.GetCharCount(bytes); if (count > maximum) throw ProfileQueuedProjectionInvalid();
            var scratch = owner.AllocateCharacters(count); Exception? first = null; string? known = null;
            try { var written = decoder.GetChars(bytes,scratch); known = new string(scratch,0,written); }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally { try { owner.RetireTemporary(scratch); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known!;
        }
    }
}
