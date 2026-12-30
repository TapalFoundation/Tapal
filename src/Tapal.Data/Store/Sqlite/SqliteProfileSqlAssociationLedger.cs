using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    /// <summary>The same Store-issued read/capture lifetime, with a private
    /// association ledger. The registry must reserve its three scratch credits
    /// before this memory-only call. No mapping, source fact or seal is authority.</summary>
    public ProfilePortableMailCapture ReserveProfilePortableSqlCaptureWithAssociationLedger(
        ProfileMutationReadLease actualRead, ProfileExportOutputRegistry actualOutputRegistry,
        IReadOnlyList<ProfilePortableMailTablePlan> closedTablePlans)
    {
        var issued = (PortableMailCaptureOwner)ReserveProfilePortableSqlCapture(actualRead,
            actualOutputRegistry, closedTablePlans, null, null);
        issued.ReserveAssociationLedger();
        return issued;
    }

    /// <summary>Finite scratch credit data, distinct from output item/manifest
    /// budgets. It does not reserve a file, adopt a source, or issue Prepared.</summary>
    public static ProfileExportOutputRegistry.ReferenceSpoolBudget GetProfilePortableSqlAssociationSpoolBudget() =>
        new(SqlAssociationLedger.MaximumRowTapeBytes, SqlAssociationLedger.MaximumIndexTapeBytes);

    /// <summary>Closed compiled roster only; no SQL or source read is performed.</summary>
    public static IReadOnlyList<string> GetProfilePortableSqlCaptureTableNames() =>
        Array.AsReadOnly(PortableSqlTablesForCatalog(SqliteSchema.CurrentVersion)
            .Select(table => table.Name).ToArray());

    // Private physical/data receiver, issued only through the registered actual
    // capture. The output aliases remain inert data; census/Prepared is separate.
    private sealed partial class SqlAssociationLedger : IAsyncDisposable
    {
        internal const long MaximumRowTapeBytes = ProfileLogicalSqlLimits.MaximumAggregateBytes +
            192L * ProfileLogicalSqlLimits.MaximumRows + 1024 * 1024;
        internal const long MaximumIndexTapeBytes = 5L * ProfileLogicalSqlLimits.MaximumRows * 96 + 1024 * 1024;
        private const int RowHeaderBytes = 64, PageHeaderBytes = 102, IndexBytes = 96, RunRecords = 682;
        private readonly IActualPortableSqlCaptureSource owner;
        private readonly object gate = new();
        private readonly ProfilePhysicalResourceLoan physical;
        private readonly Bytes chunk, leftKey, rightKey, digest, nonce, indexWire, indexOutput;
        private readonly Records run, runScratch;
        private readonly TableState[] tables;
        private readonly JoinState[] joins;
        private static readonly AsyncLocal<Invocation?> current = new();
        private ProfileExportReferenceSpool? spool;
        private Invocation? active, failed;
        private Task? create, prepare, close;
        private bool closing, created, prepared;
        private Exception? firstBody, firstRetirement;
        private ProfileLogicalSqlTextEncoding? encoding;
        private long rowBytes, rowCount, sourceBytes, indexCount, aliasGroups, replayIndex;
        private long admittedAliasIndexes, cleaningTailWorkingBytes;
        private string? aliasPrefix;
        private ProfileExportReferenceSpool.IndexTape resolvedTape;
        private TableState? currentTable;
        private PagePlan? activePage, failedPage;
        private Bytes? activeRow, failedRow;
        private ProfileTransferQueuedProjection? activeProjection, failedProjection;
        private long outputRecords; private int outputUsed;

        private sealed class TableState(string name)
        {
            internal readonly string Name = name;
            internal ProfileLogicalSqlTable? ActualTable;
            internal long FirstOffset = -1, EndOffset, Rows, Pages, LastRowId;
            internal bool HasLastRowId;
        }
        private sealed class JoinState(string name, string parentTable, string parentKey,
            string? parentSecond, (string Table, string Key, string? Second)[] children)
        {
            internal readonly string Name = name, ParentTable = parentTable, ParentKey = parentKey;
            internal readonly string? ParentSecond = parentSecond;
            internal readonly (string Table, string Key, string? Second)[] Children = children;
            internal long Matched, MissingHistorical;
        }
        private sealed class Invocation(SqlAssociationLedger owner, Invocation? parent)
        {
            internal readonly SqlAssociationLedger Owner = owner;
            internal readonly Invocation? Parent = parent;
            internal bool Live;
            internal Task? Actual, Body, Child;
        }
        private sealed class PagePlan(ProfileLogicalSqlTable table, ReadOnlyMemory<byte> borrowed)
        {
            internal readonly ProfileLogicalSqlTable Table = table;
            internal ReadOnlyMemory<byte> Borrowed = borrowed;
            internal readonly List<RowPlan> Rows = new(ProfileLogicalSqlLimits.MaximumRowsPerPage);
            internal long Page, FirstRow;
            internal int Catalog;
            internal long CleaningModeledBytes, CleaningReferenceDestinations;
            internal ProfileLogicalSqlTextEncoding Encoding;
        }
        private sealed record RowPlan(long Ordinal, long? RowId, Cell[] Cells)
        {
            internal WriterComparison? Writer { get; set; }
            internal SubscriptionQueueSourceObservation? SubscriptionSource { get; set; }
            // Private, physically retained UTF8 spelling of original TPDD-decoded
            // nested keys. Never an output payload or an independent alias issuer.
            internal Bytes? CleaningRelationships { get; set; }
            internal int CleaningRelationshipOffset { get; set; }
            internal int CleaningRelationshipCount { get; set; }
        }
        private readonly record struct WriterComparison(int Mode,int Match,int Material);
        private const int SubscriptionQueueObservationBytes=16;
        // Covers raw9 / two omitted comparisons / contexts / short text and
        // shared policy/spec scratch across this row's complete source/replay.
        // Same registry/spool model loan, never another quota or native claim.
        private const long SubscriptionQueueModeledBytes=32768,SubscriptionQueueReferenceDestinations=512;
        private static bool IsSubscriptionQueueRow(string table,int catalog)=>
            table=="operation_queue" && (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog));

        private void CaptureSubscriptionQueueSource(PagePlan plan,RowPlan row,ProfileTransferQueuedProjection projection)
        {
            if(!IsSubscriptionQueueRow(plan.Table.Name,plan.Catalog))return;
            owner.RequireSourceRead();
            if(!ReferenceEquals(activePage,plan) || row.SubscriptionSource is not null)throw ProfileSqlOwnership();
            AdmitReferenceModel(plan,SubscriptionQueueModeledBytes,SubscriptionQueueReferenceDestinations);
            Cell Get(string name)
            {
                for(var index=0;index<plan.Table.Columns.Count;index++)if(plan.Table.Columns[index].Name==name)return row.Cells[index];
                throw new ProfileSqlMalformedException();
            }
            string Text(Cell cell,int maximum)
            {
                if(cell.Kind!=ProfileLogicalSqlCellKind.TextBytes)throw new ProfileSqlMalformedException();
                var decoder=new QueuedPageReader(ReadOnlySpan<byte>.Empty,projection,CancellationToken.None);
                return decoder.Text(plan.Borrowed.Span.Slice(cell.Offset,cell.Length),plan.Encoding,maximum);
            }
            var fields=new List<ProfileTransferQueuedField>(MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns.Count);
            foreach(var column in MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns)
            {
                var cell=Get(column.Name);
                var maximum=column.Name is "subscription_cohort_id" or "subscription_batch_id"?32:
                    column.Name=="subscription_action_leg"?4:MailSubscriptionCurrentActionsFormat.ReadOperationIdCharacters;
                var value=cell.Kind switch
                {
                    ProfileLogicalSqlCellKind.Null=>ProfileTransferQueuedValue.Null(),
                    ProfileLogicalSqlCellKind.Integer when column.DeclaredType=="integer"=>ProfileTransferQueuedValue.Integer(cell.Number),
                    ProfileLogicalSqlCellKind.TextBytes when column.DeclaredType=="text"=>ProfileTransferQueuedValue.String(Text(cell,maximum)),
                    _=>throw new ProfileSqlMalformedException()
                };
                fields.Add(new(column.Name,value));
            }
            var rules=Get("rules_origin_format");
            if(rules.Kind!=ProfileLogicalSqlCellKind.Integer || rules.Number is not (0 or 4))throw new ProfileSqlMalformedException();
            var independent=fields.All(field=>field.Value.Kind==ProfileTransferQueuedValueKind.Null);
            ProfileTransferQueuedKind kind=default;var id=string.Empty;
            if(!independent)
            {
                var kindText=Text(Get("kind"),64);id=Text(Get("id"),MailSubscriptionCurrentActionsFormat.ReadOperationIdCharacters);
                if(!Enum.TryParse(kindText,false,out kind) || !Enum.IsDefined(kind) || kind.ToString()!=kindText)throw new ProfileSqlMalformedException();
            }
            var shape=ProfileTransferQueuedPayloadPolicy.RequireSourceSubscriptionQueueOrigin(fields,id,kind,rules.Number);
            row.SubscriptionSource=new(this,ActualSpool,plan,row,null,-1,-1,owner.Logical,plan.Table,plan.Catalog,
                plan.Page,row.Ordinal,row.RowId,shape);
        }

        internal void RequireSubscriptionQueueSourceObservation(SubscriptionQueueSourceObservation value,SqliteLocalMailStore store,
            ProfileSqlBorrowedRead read,ProfileLogicalSqlTable table,long page,long row,long? rowId)
        {
            var invocation=current.Value;
            if(invocation is not {Live:true} || !ReferenceEquals(invocation.Owner,this) ||
                !ReferenceEquals(value.Issuer,this) || !ReferenceEquals(value.ActualSpool,ActualSpool) ||
                !ReferenceEquals(store,owner.Store) || !ReferenceEquals(read,owner.Logical) || !ReferenceEquals(value.ActualRead,read) ||
                !ReferenceEquals(value.Table,table) || value.Catalog!=owner.SourceCatalog || !IsSubscriptionQueueRow(table.Name,value.Catalog) ||
                value.Page!=page || value.Row!=row || value.RowId!=rowId ||
                value.ActualPlan is not PagePlan plan || value.ActualRow is not RowPlan actual ||
                !ReferenceEquals(plan.Table,table) || plan.Catalog!=value.Catalog || plan.Page!=page || actual.Ordinal!=row || actual.RowId!=rowId ||
                !ReferenceEquals(actual.SubscriptionSource,value) || !ProfileTransferQueuedPayloadPolicy.IsSubscriptionQueueOriginShape(value.Shape))
                throw ProfileSqlOwnership();
            if(value.TapeStorage is null)
            {
                if(prepared || !ReferenceEquals(activePage,plan) || !plan.Rows.Any(candidate=>ReferenceEquals(candidate,actual)))throw ProfileSqlOwnership();
                owner.RequireSourceRead(); // Genuine original borrowed-source phase only.
            }
            else
            {
                // This is the SAME already-owned tape replay, never a fresh
                // live source read or caller flag. The original read/head/table
                // and private physical buffer remain held through projection.
                if(!prepared || activeReplayPage is null || value.TapeStorage is not Bytes held ||
                    !plan.Borrowed.Equals((ReadOnlyMemory<byte>)held.Value) || value.TapeOffset<0 ||
                    value.TapeOffset>=rowBytes || value.GlobalRow<0 || value.GlobalRow>=rowCount || ActualSpool.RowTapeLength!=rowBytes)
                    throw ProfileSqlOwnership();
            }
            RequireSubscriptionQueueTapeShape(plan,actual,value.Shape,value.TapeStorage is not null);
        }

        private ProfileTransferQueuedArchiveEntry[] ProjectQueuedRow(PagePlan plan,RowPlan row,
            ProfileLogicalSqlTableObservation observed,ReadOnlyMemory<byte> exactSyntheticPage,
            ProfileTransferQueuedProjection projection,IReadOnlyDictionary<string,string> assets)
        {
            var source=row.SubscriptionSource;
            if(source is not null)
            {
                RequireSubscriptionQueueSourceObservation(source,owner.Store,owner.Logical,plan.Table,plan.Page,row.Ordinal,row.RowId);
                source.BindProjection(exactSyntheticPage);
            }
            try
            {
                return owner.Store.ProjectBorrowedQueuedPage(owner.Logical,observed,exactSyntheticPage,projection,assets,
                    CancellationToken.None,usesTrackedSendSyntax:owner.UsesTrackedSendSyntax,subscriptionSource:source);
            }
            finally{source?.ClearProjection();}
        }

        private static void RequireSubscriptionQueueTapeShape(PagePlan plan,RowPlan row,
            ProfileTransferQueuedPayloadPolicy.SubscriptionQueueOriginShape shape,bool omittedTape)
        {
            if(!IsSubscriptionQueueRow(plan.Table.Name,plan.Catalog) || row.Cells.Length!=plan.Table.Columns.Count ||
                !ProfileTransferQueuedPayloadPolicy.IsSubscriptionQueueOriginShape(shape))throw new ProfileSqlMalformedException();
            var start=plan.Table.Columns.Count-MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns.Count;
            if(start!=26)throw new ProfileSqlMalformedException();
            for(var index=0;index<9;index++)
                if(plan.Table.Columns[start+index].Name!=MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns[index].Name)
                    throw new ProfileSqlMalformedException();
            if(!shape.HasOrigin)
            {
                for(var index=0;index<9;index++)if(row.Cells[start+index].Kind!=ProfileLogicalSqlCellKind.Null)throw new ProfileSqlMalformedException();
                return;
            }
            var rules=row.Cells[start-1];var kind=row.Cells[1];
            if(plan.Table.Columns[start-1].Name!="rules_origin_format" || plan.Table.Columns[1].Name!="kind" ||
                rules is not {Kind:ProfileLogicalSqlCellKind.Integer,Omitted:false} || rules.Number!=0 ||
                kind is not {Kind:ProfileLogicalSqlCellKind.TextBytes,Omitted:false})throw new ProfileSqlMalformedException();
            var kindBytes=plan.Borrowed.Span.Slice(kind.Offset,kind.Length);
            if(shape.Leg==MailSubscriptionCurrentActionLeg.Read
                ? !RawAsciiEquals(kindBytes,plan.Encoding,"MarkRead"u8)
                : !RawAsciiEquals(kindBytes,plan.Encoding,"Move"u8) && !RawAsciiEquals(kindBytes,plan.Encoding,"Archive"u8) &&
                    !RawAsciiEquals(kindBytes,plan.Encoding,"Delete"u8))throw new ProfileSqlMalformedException();
            var format=row.Cells[start];var ordinal=row.Cells[start+3];var actions=row.Cells[start+4];var leg=row.Cells[start+5];
            if(format is not {Kind:ProfileLogicalSqlCellKind.Integer,Omitted:false} || format.Number!=2 ||
                ordinal is not {Kind:ProfileLogicalSqlCellKind.Integer,Omitted:false} || ordinal.Number<0 ||
                actions is not {Kind:ProfileLogicalSqlCellKind.Integer,Omitted:false} || actions.Number!=(int)shape.Actions ||
                leg is not {Kind:ProfileLogicalSqlCellKind.TextBytes,Omitted:false} ||
                !RawAsciiEquals(plan.Borrowed.Span.Slice(leg.Offset,leg.Length),plan.Encoding,
                    shape.Leg==MailSubscriptionCurrentActionLeg.Read?"Read"u8:"Move"u8))throw new ProfileSqlMalformedException();
            for(var index=1;index<=2;index++)
            {
                var id=row.Cells[start+index];var width=plan.Encoding==ProfileLogicalSqlTextEncoding.Utf8?1:2;
                if(id is not {Kind:ProfileLogicalSqlCellKind.TextBytes,Omitted:false} || id.Length!=32*width)throw new ProfileSqlMalformedException();
            }
            for(var index=6;index<9;index++)
            {
                var cell=row.Cells[start+index];var present=(shape.BindingPresence&(1<<(index-6)))!=0;
                if(!cell.Omitted || cell.RetainedKey || (present?cell.Kind!=ProfileLogicalSqlCellKind.TextBytes:cell.Kind!=ProfileLogicalSqlCellKind.Null))throw new ProfileSqlMalformedException();
                if(!present || !omittedTape)continue;
                if(cell.Length!=(plan.Encoding==ProfileLogicalSqlTextEncoding.Utf8?1:2))throw new ProfileSqlMalformedException();
                foreach(var octet in plan.Borrowed.Span.Slice(cell.Offset,cell.Length))if(octet!=0)throw new ProfileSqlMalformedException();
            }
        }
        private const int CleaningRelationshipHeaderBytes = 12;
        private const int CleaningRelationshipRecordBytes = 17;
        private const int CleaningRelationshipFamily = 200;
        private readonly record struct CleaningRelationship(int Column,
            ProfileTransferDocumentRelationKind Kind, int ElementOrdinal,
            int KeyOffset, int KeyLength, int PathOffset, int PathLength);
        private static bool IsCleaningBatchRow(string table, int catalog) =>
            (MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) || MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog)) &&
            table == MailCleaningCohortStorageFormat.BatchesTable;
        private static int RequireCleaningRowActionFormat(PagePlan plan, RowPlan row)
        {
            if (MailCleaningCohortStorageFormat.IsSourceCatalog(plan.Catalog))
            {
                if (plan.Table.Columns.Count != MailCleaningCohortTransferFormat.BatchColumns.Count ||
                    row.Cells.Length != plan.Table.Columns.Count) throw new ProfileSqlMalformedException();
                return MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat;
            }
            if (!(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(plan.Catalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(plan.Catalog)) ||
                plan.Table.Columns.Count != MailSubscriptionCurrentActionsTransferFormat.BatchColumns.Count ||
                row.Cells.Length != plan.Table.Columns.Count || plan.Table.Columns[^1].Name != "row_action_format" ||
                row.Cells[^1] is not { Kind: ProfileLogicalSqlCellKind.Integer, Omitted: false } value ||
                value.Number is not (MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat or
                    MailSubscriptionCurrentActionsFormat.RowActionFormat)) throw new ProfileSqlMalformedException();
            return checked((int)value.Number);
        }
        private static bool IsCleaningRelationshipFamily(int family) =>
            family == CleaningRelationshipFamily + (int)ProfileTransferDocumentRelationKind.CleaningBatchEpisode ||
            family == CleaningRelationshipFamily + (int)ProfileTransferDocumentRelationKind.QueuedOperationEpisode;
        private static bool IsWriterRow(string name,int catalog) => (catalog >= 97 && ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog)) &&
            (name == "generic_blob_publications" || catalog >= 102 && name == "restore_import_quarantine_items" ||
             catalog >= 109 && name == "restore_import_quarantine_items_v8" ||
             catalog is 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 && name == "restore_import_quarantine_items_v9" ||
             catalog is 111 or 112 or 113 or 114 or 115 or 116 or 117 && name == "restore_import_quarantine_items_v10");
        private void CaptureWriterComparison(PagePlan plan,RowPlan row)
        {
            if (!IsWriterRow(plan.Table.Name,plan.Catalog)) return;
            owner.RequireSourceRead();
            Cell Get(string name)
            {
                for (var index=0;index<plan.Table.Columns.Count;index++) if (plan.Table.Columns[index].Name==name) return row.Cells[index];
                throw new ProfileSqlMalformedException();
            }
            if (plan.Table.Name is "restore_import_quarantine_items" or "restore_import_quarantine_items_v8" or "restore_import_quarantine_items_v9" or "restore_import_quarantine_items_v10")
            {
                // The exact raw same-Store row is still current before policy
                // omission. A path or current encryptAtRest setting is not
                // writer evidence. Only this actual mode2/config comparison
                // can issue the copied binding consumed by the original census.
                var actualMode = Get("writer_mode"); var actualConfiguration = Get("writer_key_configuration");
                var validRestore = actualMode.Kind == ProfileLogicalSqlCellKind.Integer && actualMode.Number == 2 &&
                    actualConfiguration.Kind == ProfileLogicalSqlCellKind.TextBytes;
                var matchedRestore = validRestore && owner.MatchesActualWriterConfiguration(2,
                    plan.Borrowed.Span.Slice(actualConfiguration.Offset,actualConfiguration.Length),plan.Encoding);
                row.Writer = new(validRestore ? 2 : -1,validRestore ? matchedRestore ? 1 : 2 : 3,1);
                return;
            }
            var version = Get("request_version");
            if (version.Kind != ProfileLogicalSqlCellKind.Integer) throw new ProfileSqlMalformedException();
            if (version.Number == 1) return;
            if (version.Number != 2) throw new ProfileSqlMalformedException();
            var capture = Get("capture_policy_version"); var binding = Get("writer_binding_version");
            var mode = Get("writer_mode"); var configuration = Get("writer_key_configuration"); var material = Get("kind");
            var valid = capture.Kind == ProfileLogicalSqlCellKind.Integer && capture.Number == 2 &&
                binding.Kind == ProfileLogicalSqlCellKind.Integer && binding.Number == 2 &&
                mode.Kind == ProfileLogicalSqlCellKind.Integer && mode.Number is 0 or 2 &&
                (mode.Number == 0 ? configuration.Kind == ProfileLogicalSqlCellKind.Null : configuration.Kind == ProfileLogicalSqlCellKind.TextBytes) && material.Kind == ProfileLogicalSqlCellKind.TextBytes;
            var kind = material.Kind == ProfileLogicalSqlCellKind.TextBytes && RawAsciiEquals(plan.Borrowed.Span.Slice(material.Offset,material.Length),plan.Encoding,"RawMime"u8) ? 2 :
                material.Kind == ProfileLogicalSqlCellKind.TextBytes && RawAsciiEquals(plan.Borrowed.Span.Slice(material.Offset,material.Length),plan.Encoding,"Attachment"u8) ? 1 : 0;
            var matched = valid && kind != 0 && (mode.Number == 0 ? owner.MatchesActualWriterConfiguration(0,null) :
                owner.MatchesActualWriterConfiguration(mode.Number,plan.Borrowed.Span.Slice(configuration.Offset,configuration.Length),plan.Encoding));
            row.Writer = new(valid ? (int)mode.Number : -1,valid && kind != 0 ? matched ? 1 : 2 : 3,kind);
        }
        private static bool RawAsciiEquals(ReadOnlySpan<byte> value,ProfileLogicalSqlTextEncoding encoding,ReadOnlySpan<byte> expected)
        {
            var width = encoding == ProfileLogicalSqlTextEncoding.Utf8 ? 1 : 2;
            if (value.Length != checked(expected.Length * width)) return false;
            for (var i=0;i<expected.Length;i++)
            {
                var code = width == 1 ? value[i] : encoding == ProfileLogicalSqlTextEncoding.Utf16LittleEndian ?
                    BinaryPrimitives.ReadUInt16LittleEndian(value.Slice(2*i,2)) : BinaryPrimitives.ReadUInt16BigEndian(value.Slice(2*i,2));
                if (code != expected[i]) return false;
            }
            return true;
        }
        private readonly record struct Cell(ProfileLogicalSqlCellKind Kind, long Number, int Offset, int Length, bool Omitted, bool RetainedKey = false);
        private readonly record struct Index(int Family, int Role, long RowOffset, long GlobalRow, int Table,
            int Column, long KeyOffset, int KeyLength, long SecondOffset, int SecondLength, long Alias,
            ulong D0, ulong D1, ulong D2, ulong D3);

        internal SqlAssociationLedger(IActualPortableSqlCaptureSource owner)
        {
            this.owner = owner;
            physical = new(RecordRetirement);
            chunk = new(this, 65536); leftKey = new(this, 65536); rightKey = new(this, 65536);
            digest = new(this, 32); nonce = new(this, 32);
            indexWire = new(this, IndexBytes); indexOutput = new(this, 65536);
            run = new(this); runScratch = new(this);
            tables = owner.Tables.Select(table => new TableState(table.Plan.TableName)).ToArray();
            joins = [
                new("current-message", "messages", "id", null, [("attachments","message_id",null),("mime_parts","message_id",null),
                    ("deferred_blob_deletion_candidates","message_id",null),("generic_blob_retirement_observations","message_id",null)]),
                new("previous-message", "provider_content_previous_messages", "id", "fetch_token",
                    [("provider_content_previous_attachments","message_id","fetch_token"),("provider_content_previous_parts","message_id","fetch_token")]),
                new("draft-operation", "draft_publications", "operation_id", null, [("draft_publication_blobs","operation_id",null)]),
                new("generic-sealed-plan", "generic_blob_publication_plans", "operation_id", null, [("generic_blob_publications","operation_id",null)]),
                new("provider-fetch", "provider_content_publications", "fetch_token", null,
                    [("provider_content_publication_blobs","fetch_token",null),("provider_content_previous_messages","fetch_token",null)]),
                new("import-creation", "local_import_message_creations", "creation_token", "message_id",
                    [("local_import_blob_publications","creation_token","message_id")]),
                new("account-scope", "accounts", "id", null, [("messages","account_id",null),("local_import_message_creations","account_id",null),
                    ("generic_blob_publications","account_id",null),("deferred_blob_deletion_candidates","account_id",null),
                    ("generic_blob_retirement_observations","account_id",null),("account_removal_photo_pointer_entries","account_id",null)])
            ];
            // Derive layout/cardinality from the exact compiled roster before any
            // factory. Each join is a separate pass over the same two index files.
            foreach (var table in tables)
            {
                var policy = ProfileTransferSqlCarrierPolicy.Specification(table.Name, owner.SourceCatalog);
                if (policy.Columns.Count(IsAliasColumn) > 5) throw ProfileSqlOwnership();
            }
            foreach (var join in joins)
            {
                RequireJoinShape(join.ParentTable, join.ParentKey, join.ParentSecond);
                foreach (var child in join.Children) RequireJoinShape(child.Table, child.Key, child.Second);
            }
        }
        private void RequireJoinShape(string table, string key, string? pair)
        {
            if (!tables.Any(value => value.Name == table))
            {
                // Only a genuinely absent compiled old-catalog table is inert.
                // Missing required plans and unknown/corrupt schemas still refuse.
                if (owner.SourceCatalog == SqliteSchema.CurrentVersion ||
                    PortableSqlTablesForCatalog(owner.SourceCatalog).Any(value => value.Name == table))
                    throw ProfileSqlOwnership();
                return;
            }
            var columns = ProfileTransferSqlCarrierPolicy.Specification(table, owner.SourceCatalog).Columns;
            if (columns.Single(value => value.Name == key).DeclaredType != "text" ||
                pair is not null && columns.Single(value => value.Name == pair).DeclaredType != "text") throw ProfileSqlOwnership();
        }
        internal void ReserveScratch()
        {
            owner.RequireRegisteredOwner();
            lock (gate)
            {
                if (closing || spool is not null) throw ProfileSqlOwnership();
                spool = owner.ReserveExactRowSpool(); // Memory-only actual issued child, before Start.
            }
        }
        private ProfileExportReferenceSpool ActualSpool => spool ?? throw ProfileSqlOwnership();
        private static bool IsAliasColumn(ProfileTransferSqlColumnPolicy column) =>
            column.Disposition is ProfileTransferSqlDisposition.AssembledAssetReference or
                ProfileTransferSqlDisposition.ClassifiedPhotoReference or ProfileTransferSqlDisposition.RemappedArchivalRelationship ||
            column.Disposition == ProfileTransferSqlDisposition.ExistingQueuedPolicy && column.Name == "storage_key";
        private static bool Omit(ProfileTransferSqlColumnPolicy column, string table)
        {
            if (column.Disposition is ProfileTransferSqlDisposition.AuthorityDetailsOmitted or
                ProfileTransferSqlDisposition.PrivatePathDetailsOmitted or ProfileTransferSqlDisposition.DiagnosticDetailsOmitted) return true;
            if (column.Disposition != ProfileTransferSqlDisposition.ExistingQueuedPolicy) return false;
            var carrier = QueuedCarrier(table);
            return ProfileTransferQueuedPayloadPolicy.SqlSpecification(carrier).Columns.Single(value => value.Name == column.Name).Action ==
                ProfileTransferQueuedPayloadPolicy.SqlFieldAction.ExcludedAuthority || column.Name is "last_error" or "request_sha256";
        }
        private static ProfileTransferQueuedCarrier QueuedCarrier(string table) => table switch
        {
            "operation_queue" => ProfileTransferQueuedCarrier.OperationQueue,
            "operation_review_decisions" => ProfileTransferQueuedCarrier.ReviewDecisions,
            "queue_scheduled_row_instances" => ProfileTransferQueuedCarrier.ScheduledInstances,
            "draft_publications" => ProfileTransferQueuedCarrier.DraftPublications,
            "draft_preparation_cancellations" => ProfileTransferQueuedCarrier.DraftCancellations,
            "draft_publication_blobs" => ProfileTransferQueuedCarrier.DraftBlobReferences,
            "provider_message_locations" => ProfileTransferQueuedCarrier.MessageLocations,
            _ => throw ProfileSqlOwnership()
        };

        internal Task CreateAsync() => StartOneShot(ref create, async frame =>
        {
            chunk.Allocate(); leftKey.Allocate(); rightKey.Allocate(); digest.Allocate(); nonce.Allocate();
            run.Allocate(); runScratch.Allocate(); indexWire.Allocate(); indexOutput.Allocate();
            RandomNumberGenerator.Fill(nonce.Value); // Exact preheld actual array, never source-derived alias identity.
            aliasPrefix = "a_" + Convert.ToHexStringLower(nonce.Value) + "_";
            frame.Child = ActualSpool.CreateAsync(CancellationToken.None);
            await frame.Child.ConfigureAwait(false); created = true;
        });
        private Task StartOneShot(ref Task? slot, Func<Invocation, Task> producer)
        {
            RequireNotCurrent(); owner.RequireRegisteredOwner();
            TaskCompletionSource start; Task actual;
            lock (gate)
            {
                if (slot is not null) return slot;
                RequireAdmission();
                (start, actual) = ReserveLocked(producer); slot = actual;
            }
            start.TrySetResult(); return actual;
        }
        private Task RunAsync(Func<Invocation, Task> producer)
        {
            RequireNotCurrent(); owner.RequireRegisteredOwner();
            TaskCompletionSource start; Task actual;
            lock (gate) { RequireAdmission(); (start, actual) = ReserveLocked(producer); }
            start.TrySetResult(); return actual;
        }
        private (TaskCompletionSource, Task) ReserveLocked(Func<Invocation, Task> producer)
        {
            var frame = new Invocation(this, current.Value);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = RunActualAsync(frame, start.Task, producer);
            frame.Actual = actual; frame.Live = true; active = frame;
            return (start, actual);
        }
        private async Task RunActualAsync(Invocation frame, Task start, Func<Invocation, Task> producer)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            try { current.Value = frame; frame.Body = producer(frame); await frame.Body.ConfigureAwait(false); }
            catch (Exception error) { first = error; if (!IsKnownRetirement(error)) RecordBody(error); }
            finally
            {
                try { current.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) { frame.Live = false; if (first is not null) failed ??= frame; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private void RequireAdmission()
        {
            if (closing || firstBody is not null || firstRetirement is not null || active is { Live: true } ||
                active?.Actual is { IsCompleted: false }) throw ProfileSqlOwnership();
        }
        private void RequireNotCurrent()
        {
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (ReferenceEquals(frame.Owner, this) && frame.Live) throw ProfileSqlOwnership();
        }
        internal bool IsKnownRetirement(Exception error)
        { lock (gate) return ReferenceEquals(error, firstRetirement); }
        private void RecordBody(Exception error)
        { lock (gate) { if (ReferenceEquals(error, firstRetirement)) return; firstBody ??= error; } owner.RecordBody(error); }
        private void RecordRetirement(Exception error)
        { lock (gate) firstRetirement ??= error; owner.RecordRetirement(error); }

        internal Task CopyPageAsync(ProfileSqlBorrowedRead retained, ProfileLogicalSqlTableObservation observed,
            ReadOnlyMemory<byte> borrowedPage, ProfileTransferQueuedProjection projection) => RunAsync(async frame =>
        {
            owner.Store.RequireProfileLogicalSqlRead(retained);
            owner.RequireSourceRead();
            if (!created || prepared || !ReferenceEquals(retained, owner.Logical)) throw ProfileSqlOwnership();
            var plan = new PagePlan(observed.Table, borrowedPage); activePage = plan;
            try
            {
                PreparePage(plan, retained, observed);
                // The whole original page has exact EOF before any selective row
                // copy. Semantic validation uses the existing codecs, no output sink.
                foreach (var row in plan.Rows)
                    await ValidateRowAsync(plan, row, observed, projection).ConfigureAwait(false);
                // Optional source child copies the same semantically validated
                // complete page before authority/private cells are omitted.
                await CopyCurrentPhotoPageBeforeOmissionAsync(frame, retained, plan).ConfigureAwait(false);
                await ObservePeerMembershipPageAsync(frame, retained, plan).ConfigureAwait(false);
                await ObserveCaptureProjectionPageAsync(frame, plan).ConfigureAwait(false);
                foreach (var row in plan.Rows) await AppendRowAsync(frame, plan, row).ConfigureAwait(false);
                var state = tables.Single(value => value.Name == plan.Table.Name);
                state.Pages++; state.Rows += plan.Rows.Count; state.EndOffset = rowBytes;
                plan.Borrowed = default; activePage = null;
            }
            catch { failedPage ??= plan; throw; }
        });
        private void PreparePage(PagePlan plan, ProfileSqlBorrowedRead retained, ProfileLogicalSqlTableObservation observed)
        {
            var table = plan.Table; var policy = ProfileTransferSqlCarrierPolicy.Specification(table.Name, retained.ObservedCatalog ?? throw ProfileSqlOwnership());
            ProfileTransferSqlCarrierPolicy.RequireShape(table, retained.ObservedCatalog ?? throw ProfileSqlOwnership());
            if (plan.Borrowed.Length > ProfileLogicalSqlLimits.MaximumPageBytes) throw new ProfileSqlCapacityException();
            var reader = new LedgerReader(plan.Borrowed.Span);
            reader.Expect("TPLP0001"u8); if (reader.I32() != table.Ordinal) throw new ProfileSqlMalformedException();
            foreach (var character in table.SchemaSha256) if (reader.Byte() != character) throw new ProfileSqlMalformedException();
            plan.Page = reader.I64(); plan.FirstRow = reader.I64(); var count = reader.I32();
            if (reader.I32() != table.Columns.Count || reader.Byte() != (table.HasSourceRowId ? 1 : 0)) throw new ProfileSqlMalformedException();
            plan.Encoding = (ProfileLogicalSqlTextEncoding)reader.Byte(); plan.Catalog = retained.ObservedCatalog!.Value;
            if (count <= 0 || count > ProfileLogicalSqlLimits.MaximumRowsPerPage || plan.Page != observed.DeliveredPageCount ||
                plan.FirstRow != observed.DeliveredRowCount || count > observed.ObservedRowCount - plan.FirstRow ||
                plan.Encoding != retained.TextEncoding || encoding is { } previous && previous != plan.Encoding)
                throw new ProfileSqlMalformedException();
            encoding ??= plan.Encoding; var state = tables.Single(value => value.Name == table.Name);
            if (state.Rows != plan.FirstRow || state.Pages != plan.Page) throw new ProfileSqlMalformedException();
            state.ActualTable ??= table;
            if (!ReferenceEquals(state.ActualTable, table)) throw ProfileSqlOwnership();
            var previousRowId = state.HasLastRowId ? state.LastRowId : (long?)null;
            for (var row = 0; row < count; row++)
            {
                var rowId = table.HasSourceRowId ? reader.I64() : (long?)null;
                if (rowId is not null && previousRowId is not null && rowId <= previousRowId) throw new ProfileSqlMalformedException();
                previousRowId = rowId; var cells = new Cell[table.Columns.Count];
                for (var column = 0; column < cells.Length; column++)
                {
                    var kind = (ProfileLogicalSqlCellKind)reader.Byte(); long number = 0; var offset = reader.Position; var length = 0;
                    if (kind is ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real) number = reader.I64();
                    else if (kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob)
                    { length = reader.Length(); offset = reader.Position; reader.Skip(length); }
                    else if (kind != ProfileLogicalSqlCellKind.Null) throw new ProfileSqlMalformedException();
                    var declared = table.Columns[column].DeclaredType;
                    if (kind != ProfileLogicalSqlCellKind.Null && (declared == "integer" ? kind != ProfileLogicalSqlCellKind.Integer :
                        declared == "blob" ? kind != ProfileLogicalSqlCellKind.Blob : declared == "text" ? kind != ProfileLogicalSqlCellKind.TextBytes :
                        table.Name != "sqlite_sequence" || kind is not (ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real or ProfileLogicalSqlCellKind.TextBytes)))
                        throw new ProfileSqlMalformedException();
                    cells[column] = new(kind, number, offset, length, Omit(policy.Columns[column], table.Name),
                        IsJoinKey(table.Name, table.Columns[column].Name));
                }
                plan.Rows.Add(new(checked(plan.FirstRow + row), rowId, cells));
            }
            reader.End(); // No source prefix or unknown trailing fields are accepted.
            sourceBytes = checked(sourceBytes + plan.Borrowed.Length);
            if (sourceBytes > ProfileLogicalSqlLimits.MaximumAggregateBytes || checked(rowCount + count) > ProfileLogicalSqlLimits.MaximumRows)
                throw new ProfileSqlCapacityException();
            if (previousRowId is { } last) { state.LastRowId = last; state.HasLastRowId = true; }
        }
        private async Task ValidateRowAsync(PagePlan plan, RowPlan row, ProfileLogicalSqlTableObservation observed,
            ProfileTransferQueuedProjection projection)
        {
            if(IsSubscriptionQueueRow(plan.Table.Name,plan.Catalog))
                projection.RunCapture(()=>{CaptureSubscriptionQueueSource(plan,row,projection);return true;});
            var length = SyntheticLength(row.Cells, plan.Encoding, row.RowId.HasValue);
            var held = new Bytes(this, length); activeRow = held; held.Allocate(); Exception? first = null;
            try
            {
                FillSynthetic(held.Value, plan, row);
                projection.RunCapture(() =>
                {
                    CaptureWriterComparison(plan,row); // Same original validated row, before private configuration omission.
                    var maps = ValidationMaps(plan.Table, row, plan.Borrowed, plan.Encoding, projection);
                    CaptureCleaningRelationships(plan,row,projection,maps);
                    var one = observed with { DeliveredPageCount = plan.Page, DeliveredRowCount = row.Ordinal };
                    if (IsPortableQueuedTable(plan.Table.Name))
                        ProjectQueuedRow(plan,row,one,held.Value,projection,maps.Assets);
                    else owner.Store.ProjectBorrowedSqlArchivePage(owner.Logical, one, held.Value, projection,
                        maps.Relations, maps.Assets, _ => { }, CancellationToken.None, cleaningRelations: maps.Documents,
                        admitCleaningDestinations: (bytes, references) => AdmitReferenceModel(plan, bytes, references));
                    return true;
                });
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { await physical.RetireAsync(held).ConfigureAwait(false); if (ReferenceEquals(activeRow, held)) activeRow = null; }
                catch (Exception error) { first ??= error; failedRow ??= held; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private static int SyntheticLength(Cell[] cells, ProfileLogicalSqlTextEncoding encoding, bool rowId) =>
            checked(PageHeaderBytes + (rowId ? 8 : 0) + CellBytesLength(cells, encoding, false));
        private static int CellBytesLength(Cell[] cells, ProfileLogicalSqlTextEncoding encoding, bool privateTape) =>
            checked(cells.Sum(cell => cell.Kind is ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real ? 9 :
                cell.Kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob ?
                    5 + CopiedLength(cell, encoding, privateTape) : 1));
        private static int CopiedLength(Cell cell, ProfileLogicalSqlTextEncoding encoding, bool privateTape = false) =>
            !cell.Omitted || privateTape && cell.RetainedKey ? cell.Length :
            cell.Length == 0 ? 0 : cell.Kind == ProfileLogicalSqlCellKind.TextBytes && encoding != ProfileLogicalSqlTextEncoding.Utf8 ? 2 : 1;
        private static void FillSynthetic(byte[] destination, PagePlan plan, RowPlan row)
        {
            var writer = new LedgerWriter(destination); WritePageHeader(ref writer, plan.Table, plan.Catalog, plan.Page, row.Ordinal, plan.Encoding);
            if (row.RowId is { } id) writer.I64(id);
            foreach (var cell in row.Cells) WriteCell(ref writer, cell, plan.Borrowed.Span, plan.Encoding, privateTape: false);
            writer.End();
        }
        private static void WritePageHeader(ref LedgerWriter writer, ProfileLogicalSqlTable table, int catalog,
            long page, long row, ProfileLogicalSqlTextEncoding encoding)
        {
            _ = catalog; writer.Bytes("TPLP0001"u8); writer.I32(table.Ordinal);
            foreach (var character in table.SchemaSha256) writer.Byte(checked((byte)character));
            writer.I64(page); writer.I64(row); writer.I32(1); writer.I32(table.Columns.Count);
            writer.Byte(table.HasSourceRowId ? (byte)1 : (byte)0); writer.Byte((byte)encoding);
        }
        private static void WriteCell(ref LedgerWriter writer, Cell cell, ReadOnlySpan<byte> original,
            ProfileLogicalSqlTextEncoding encoding, bool privateTape)
        {
            writer.Byte((byte)((byte)cell.Kind | (privateTape && cell.Omitted ? 128 : 0)));
            if (cell.Kind is ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real) writer.I64(cell.Omitted && !(privateTape && cell.RetainedKey) ? 0 : cell.Number);
            else if (cell.Kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob)
            {
                var length = CopiedLength(cell, encoding, privateTape); writer.I32(length);
                if (!cell.Omitted || privateTape && cell.RetainedKey) writer.Bytes(original.Slice(cell.Offset, cell.Length));
                else writer.Zeros(length); // Presence only; excluded source details are never copied or hashed.
            }
        }
        private async Task AppendRowAsync(Invocation frame, PagePlan plan, RowPlan row)
        {
            var cleaning = row.CleaningRelationships;
            var subscription=IsSubscriptionQueueRow(plan.Table.Name,plan.Catalog);
            if(subscription!=(row.SubscriptionSource is not null))throw ProfileSqlOwnership();
            if(row.SubscriptionSource is { } source)
                RequireSubscriptionQueueSourceObservation(source,owner.Store,owner.Logical,plan.Table,plan.Page,row.Ordinal,row.RowId);
            if (IsCleaningBatchRow(plan.Table.Name, plan.Catalog) != (cleaning is not null)) throw ProfileSqlOwnership();
            var length = checked(CellBytesLength(row.Cells, plan.Encoding, true) + RowHeaderBytes +
                (IsWriterRow(plan.Table.Name,plan.Catalog) ? 32 : 0) + (cleaning?.Value.Length ?? 0) +
                (subscription?SubscriptionQueueObservationBytes:0));
            if(subscription && length>ProfileLogicalSqlLimits.MaximumPageBytes+RowHeaderBytes)throw new ProfileSqlCapacityException();
            if (checked(rowBytes + length) > MaximumRowTapeBytes) throw new ProfileSqlCapacityException();
            var held = new Bytes(this, length); activeRow = held; held.Allocate(); Exception? first = null;
            try
            {
                var writer = new LedgerWriter(held.Value); writer.Bytes("TALR0001"u8); writer.I64(length); writer.I64(rowCount);
                writer.I32(plan.Table.Ordinal); writer.I32(plan.Catalog); writer.I64(plan.Page); writer.I64(row.Ordinal);
                writer.I64(row.RowId ?? 0); writer.Byte(row.RowId.HasValue ? (byte)1 : (byte)0); writer.Byte((byte)plan.Encoding);
                writer.I16(checked((short)row.Cells.Length)); writer.I32(length - RowHeaderBytes);
                foreach (var cell in row.Cells) WriteCell(ref writer, cell, plan.Borrowed.Span, plan.Encoding, privateTape: true);
                if (IsWriterRow(plan.Table.Name,plan.Catalog))
                {
                    writer.Bytes("TWBR0002"u8); writer.I32(row.Writer?.Mode ?? -1); writer.I32(row.Writer?.Match ?? 0);
                    writer.I32(row.Writer?.Material ?? 0); writer.Zeros(12);
                }
                if(subscription)
                {
                    var shape=row.SubscriptionSource!.Shape;
                    writer.Bytes("TSQO0001"u8);writer.Byte(shape.HasOrigin?(byte)1:(byte)0);writer.Byte((byte)shape.Actions);
                    writer.Byte(shape.Leg is null?(byte)0:shape.Leg==MailSubscriptionCurrentActionLeg.Read?(byte)1:(byte)2);
                    writer.Byte(shape.BindingPresence);writer.I32(0);
                }
                if (cleaning is not null) writer.Bytes(cleaning.Value);
                writer.End();
                var state = tables.Single(value => value.Name == plan.Table.Name); if (state.FirstOffset < 0) state.FirstOffset = rowBytes;
                await AppendRowBytesAsync(frame, held.Value).ConfigureAwait(false);
                rowBytes = checked(rowBytes + length); rowCount++;
                if (rowBytes > MaximumRowTapeBytes) throw new ProfileSqlCapacityException();
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { await physical.RetireAsync(held).ConfigureAwait(false); if (ReferenceEquals(activeRow, held)) activeRow = null; }
                catch (Exception error) { first ??= error; failedRow ??= held; }
                if (cleaning is not null)
                    try { var retiredLength = cleaning.Value.Length;
                        await physical.RetireAsync(cleaning).ConfigureAwait(false); row.CleaningRelationships = null;
                        cleaningTailWorkingBytes = checked(cleaningTailWorkingBytes - retiredLength); }
                    catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private async Task AppendRowBytesAsync(Invocation frame, ReadOnlyMemory<byte> bytes)
        {
            for (var offset = 0; offset < bytes.Length; offset += 65536)
            { frame.Child = ActualSpool.AppendRowChunkAsync(bytes.Slice(offset, Math.Min(65536, bytes.Length-offset)), CancellationToken.None); await frame.Child.ConfigureAwait(false); }
        }

        private bool IsJoinKey(string table, string column) => joins.Any(join =>
            join.ParentTable == table && (join.ParentKey == column || join.ParentSecond == column) ||
            join.Children.Any(child => child.Table == table && (child.Key == column || child.Second == column)));
        private sealed record Maps(Dictionary<ProfileTransferSqlRelationshipKey, string> Relations,
            Dictionary<string, string> Assets,
            Dictionary<ProfileTransferDocumentRelationshipKey, string> Documents);
        private Maps ValidationMaps(ProfileLogicalSqlTable table, RowPlan row, ReadOnlyMemory<byte> source,
            ProfileLogicalSqlTextEncoding textEncoding, ProfileTransferQueuedProjection projection)
        {
            var maps = new Maps(new(), new(StringComparer.Ordinal), new());
            var policy = ProfileTransferSqlCarrierPolicy.Specification(table.Name, table.SchemaSha256);
            for (var column = 0; column < row.Cells.Length; column++)
            {
                var cell = row.Cells[column]; var rule = policy.Columns[column];
                if (!IsAliasColumn(rule) || cell.Kind == ProfileLogicalSqlCellKind.Null) continue;
                if (cell.Kind != ProfileLogicalSqlCellKind.TextBytes) throw new ProfileSqlMalformedException();
                var raw = DecodeKey(source.Span.Slice(cell.Offset, cell.Length), textEncoding, projection);
                // Pure validation candidates are never emitted. The later actual
                // private nonce/ordinal pass supplies the canonical alias data.
                var value = raw == "validation_a" ? "validation_b" : "validation_a";
                if (rule.Disposition == ProfileTransferSqlDisposition.RemappedArchivalRelationship)
                    maps.Relations.Add(new(rule.RelationKind ?? throw ProfileSqlOwnership(), raw,
                        table.Name, row.Ordinal, rule.Name), value);
                else maps.Assets[raw] = value;
            }
            return maps;
        }
        private static string DecodeKey(ReadOnlySpan<byte> bytes, ProfileLogicalSqlTextEncoding textEncoding,
            ProfileTransferQueuedProjection projection)
        {
            var reader = new QueuedPageReader(ReadOnlySpan<byte>.Empty, projection, CancellationToken.None);
            return reader.Text(bytes, textEncoding, ProfileLogicalSqlLimits.MaximumScalarBytes);
        }
        private ProfileTransferDocumentValue? ReadCleaningRelationshipValue(PagePlan plan, RowPlan row, int column,
            ProfileTransferQueuedProjection projection)
        {
            if (!IsCleaningBatchRow(plan.Table.Name,plan.Catalog)) return null;
            var name = plan.Table.Columns[column].Name; var cell = row.Cells[column];
            if (name is not ("intent_json" or "receipt_json") || cell.Kind == ProfileLogicalSqlCellKind.Null) return null;
            if (cell.Kind != ProfileLogicalSqlCellKind.Blob) throw new ProfileSqlMalformedException();
            var phaseColumn = plan.Table.Columns.Select((value,index) => (value,index)).Single(value => value.value.Name == "phase").index;
            var phaseCell = row.Cells[phaseColumn];
            if (phaseCell.Kind != ProfileLogicalSqlCellKind.TextBytes) throw new ProfileSqlMalformedException();
            var phaseReader = new QueuedPageReader(ReadOnlySpan<byte>.Empty,projection,CancellationToken.None);
            var phaseText = phaseReader.Text(plan.Borrowed.Span.Slice(phaseCell.Offset,phaseCell.Length),plan.Encoding,32);
            if (!Enum.TryParse<MailCleaningCohortBatchPhase>(phaseText,out var phase) ||
                !Enum.IsDefined(phase) || phase.ToString() != phaseText) throw new ProfileSqlMalformedException();
            var imported = phase == MailCleaningCohortBatchPhase.ImportedInert;
            var rowActionFormat = RequireCleaningRowActionFormat(plan, row);
            var bytes = plan.Borrowed.Slice(cell.Offset,cell.Length);
            var footprint = imported
                ? ProfileTransferDocumentArchiveCodec.InspectCleaningSqlPortableValue(name,bytes.Span,CancellationToken.None, sourceCatalog: plan.Catalog, rowActionFormat: rowActionFormat)
                : ProfileTransferDocumentArchiveCodec.InspectCleaningSqlActiveValue(name,bytes.Span,CancellationToken.None, sourceCatalog: plan.Catalog, rowActionFormat: rowActionFormat);
            // The original parser plus attached-occurrence map coexist here.
            // The later SQL producer admits its own parser/map/resolve/wire
            // destinations through the same actual donor before each factory.
            AdmitReferenceModel(plan,checked(2 * footprint.ModeledBytes),checked(2 * footprint.OwnedReferenceDestinations));
            if (imported)
            {
                var parentColumn = plan.Table.Columns.Select((value,index) => (value,index)).Single(value => value.value.Name == "cohort_id").index;
                var parentCell = row.Cells[parentColumn];
                if (parentCell.Kind != ProfileLogicalSqlCellKind.TextBytes) throw new ProfileSqlMalformedException();
                var parent = phaseReader.Text(plan.Borrowed.Span.Slice(parentCell.Offset,parentCell.Length),plan.Encoding,
                    MailCleaningCohortStorageFormat.CanonicalIdentityCharacters);
                if (!MailCleaningCohortStorageFormat.IsCanonicalId(parent)) throw new ProfileSqlMalformedException();
                var portable = ProfileTransferDocumentArchiveCodec.DecodeCleaningSqlValue(projection,name,bytes,CancellationToken.None, sourceCatalog: plan.Catalog, rowActionFormat: rowActionFormat);
                return ProfileTransferDocumentArchiveCodec.ReobserveCleaningSqlRelationships(projection,plan.Table.Name,
                    row.Ordinal,name,parent,portable,CancellationToken.None, sourceCatalog: plan.Catalog, rowActionFormat: rowActionFormat);
            }
            var digestName = name == "intent_json" ? "intent_sha256" : "receipt_sha256";
            var digestColumn = plan.Table.Columns.Select((value,index) => (value,index)).Single(value => value.value.Name == digestName).index;
            var digestCell = row.Cells[digestColumn];
            if (digestCell.Kind != ProfileLogicalSqlCellKind.TextBytes) throw new ProfileSqlMalformedException();
            var sourceDigest = DecodeKey(plan.Borrowed.Span.Slice(digestCell.Offset,digestCell.Length),plan.Encoding,projection);
            ProfileTransferDocumentArchiveCodec.ValidateCleaningSqlActiveDigest(bytes.Span,sourceDigest);
            return ProfileTransferDocumentArchiveCodec.ProjectCleaningSqlValue(projection,plan.Table.Name,row.Ordinal,name,bytes,CancellationToken.None, sourceCatalog: plan.Catalog, rowActionFormat: rowActionFormat);
        }
        private void AdmitReferenceModel(PagePlan plan,long modeledBytes,long referenceDestinations,long additionalTailBytes = 0)
        {
            if (modeledBytes < 0 || referenceDestinations < 0 || additionalTailBytes < 0) throw ProfileSqlOwnership();
            var replay = activeReplayPage;
            var priorBytes = replay?.CleaningModeledBytes ?? plan.CleaningModeledBytes;
            var priorReferences = replay?.CleaningReferenceDestinations ?? plan.CleaningReferenceDestinations;
            var nextBytes = checked(priorBytes + modeledBytes); var nextReferences = checked(priorReferences + referenceDestinations);
            owner.Registry.RequireReferenceModelDestination(ActualSpool,
                checked(nextBytes + cleaningTailWorkingBytes + additionalTailBytes),nextReferences);
            if (replay is not null)
            { replay.CleaningModeledBytes = nextBytes; replay.CleaningReferenceDestinations = nextReferences; }
            else
            { plan.CleaningModeledBytes = nextBytes; plan.CleaningReferenceDestinations = nextReferences; }
        }
        private static void RequireCleaningOccurrence(PagePlan plan, RowPlan row, int column,
            ProfileTransferDocumentRelationshipKey occurrence)
        {
            var scope = occurrence.SqlOccurrence;
            if (scope is null || scope.TableName != plan.Table.Name || scope.RowOrdinal != row.Ordinal ||
                scope.ColumnName != plan.Table.Columns[column].Name || occurrence.CapturedRelativeName != plan.Table.Name ||
                occurrence.SourceRole != ProfileTransferDocumentRole.Historical || occurrence.ActualAccountContext is not null ||
                occurrence.ActualRunContext is not null || string.IsNullOrEmpty(occurrence.RawSourceKey) ||
                string.IsNullOrEmpty(occurrence.JsonPath) || scope.ImportedCohortId is { Length: 0 } || occurrence.Kind is not
                    (ProfileTransferDocumentRelationKind.CleaningBatchEpisode or ProfileTransferDocumentRelationKind.QueuedOperationEpisode))
                throw new ProfileSqlMalformedException();
        }
        private void CaptureCleaningRelationships(PagePlan plan, RowPlan row, ProfileTransferQueuedProjection projection, Maps maps)
        {
            var oldCount = ProfileTransferSqlCarrierPolicy.Specification(plan.Table.Name,plan.Catalog).Columns
                .Select((value,index) => (value,index)).Count(value => IsAliasColumn(value.value) && row.Cells[value.index].Kind != ProfileLogicalSqlCellKind.Null);
            if (!IsCleaningBatchRow(plan.Table.Name,plan.Catalog))
            {
                if (oldCount > 5 || oldCount > 5L * ProfileLogicalSqlLimits.MaximumRows - admittedAliasIndexes)
                    throw new ProfileSqlCapacityException();
                admittedAliasIndexes = checked(admittedAliasIndexes + oldCount); return;
            }
            if (row.CleaningRelationships is not null) throw ProfileSqlOwnership();
            var intentColumn = plan.Table.Columns.Select((value,index) => (value,index)).Single(value => value.value.Name == "intent_json").index;
            var receiptColumn = plan.Table.Columns.Select((value,index) => (value,index)).Single(value => value.value.Name == "receipt_json").index;
            var intent = ReadCleaningRelationshipValue(plan,row,intentColumn,projection);
            var receipt = ReadCleaningRelationshipValue(plan,row,receiptColumn,projection);
            var count = 0; var length = CleaningRelationshipHeaderBytes;
            void Measure(int column, ProfileTransferDocumentValue? value)
            {
                if (value is null) return;
                ProfileTransferDocumentArchiveCodec.VisitCleaningSqlRelationships(value,occurrence =>
                {
                    RequireCleaningOccurrence(plan,row,column,occurrence);
                    var keyBytes = CleaningKeyBytes(occurrence); var pathBytes = StrictUtf8.GetByteCount(occurrence.JsonPath);
                    if (keyBytes > ProfileLogicalSqlLimits.MaximumScalarBytes || pathBytes > ProfileLogicalSqlLimits.MaximumScalarBytes)
                        throw new ProfileSqlCapacityException();
                    count = checked(count + 1); length = checked(length + CleaningRelationshipRecordBytes + keyBytes + pathBytes);
                },CancellationToken.None);
            }
            Measure(intentColumn,intent); Measure(receiptColumn,receipt);
            var baseLength = checked(CellBytesLength(row.Cells,plan.Encoding,true) + RowHeaderBytes);
            if (length > ProfileLogicalSqlLimits.MaximumPageBytes - cleaningTailWorkingBytes ||
                checked(baseLength + length) > ProfileLogicalSqlLimits.MaximumPageBytes + RowHeaderBytes ||
                checked(rowBytes + baseLength + length) > MaximumRowTapeBytes ||
                checked(oldCount + (long)count) > 5L * ProfileLogicalSqlLimits.MaximumRows - admittedAliasIndexes)
                throw new ProfileSqlCapacityException();
            var relationFootprint = ProfileTransferDocumentArchiveCodec.CleaningSqlRelationFootprint(count, sourceCatalog: plan.Catalog, rowActionFormat: RequireCleaningRowActionFormat(plan, row));
            AdmitReferenceModel(plan,relationFootprint.ModeledBytes,relationFootprint.OwnedReferenceDestinations,length);
            // Derive the complete row/page/index charges before the private
            // byte-array factory. They are never allocation/runtime evidence.
            cleaningTailWorkingBytes = checked(cleaningTailWorkingBytes + length);
            admittedAliasIndexes = checked(admittedAliasIndexes + oldCount + count);
            var tail = new Bytes(this,length); row.CleaningRelationships = tail; tail.Allocate();
            var header = new LedgerWriter(tail.Value.AsSpan(0,CleaningRelationshipHeaderBytes));
            header.Bytes("TNHR0001"u8); header.I32(count); header.End();
            var position = CleaningRelationshipHeaderBytes; var written = 0;
            void Write(int column, ProfileTransferDocumentValue? value)
            {
                if (value is null) return; var element = 0;
                ProfileTransferDocumentArchiveCodec.VisitCleaningSqlRelationships(value,occurrence =>
                {
                    RequireCleaningOccurrence(plan,row,column,occurrence);
                    WriteCleaningRelationship(tail.Value,ref position,column,element++,occurrence); written++;
                    // Original validation-only candidate. This graph is never
                    // passed to a writer/stage; ReplayMaps supplies real ordinals.
                    var candidate = "archive-history/" + occurrence.Kind.ToString() + "/1";
                    if (candidate == occurrence.RawSourceKey) candidate = "archive-history/" + occurrence.Kind.ToString() + "/2";
                    if (!maps.Documents.TryAdd(occurrence,candidate)) throw new ProfileSqlMalformedException();
                },CancellationToken.None);
            }
            if (intentColumn > receiptColumn) throw ProfileSqlOwnership();
            Write(intentColumn,intent); Write(receiptColumn,receipt);
            if (position != length || written != count) throw new ProfileSqlMalformedException();
            row.CleaningRelationshipCount = count;
        }
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static CleaningRelationship ReadCleaningRelationship(ref LedgerReader reader, int columns)
        {
            var column = reader.I32(); var kind = (ProfileTransferDocumentRelationKind)reader.Byte();
            var element = reader.I32(); var keyLength = reader.Length(); var pathLength = reader.Length();
            var keyOffset = reader.Position; reader.Skip(keyLength); var pathOffset = reader.Position; reader.Skip(pathLength);
            if (column < 0 || column >= columns || element < 0 || keyLength < 6 || pathLength <= 0 ||
                kind is not (ProfileTransferDocumentRelationKind.CleaningBatchEpisode or ProfileTransferDocumentRelationKind.QueuedOperationEpisode))
                throw new ProfileSqlMalformedException();
            return new(column, kind, element, keyOffset, keyLength, pathOffset, pathLength);
        }
        private static CleaningRelationship ReadCleaningRelationship(TapeRow row, ref int position)
        {
            if (position < row.Row.CleaningRelationshipOffset + CleaningRelationshipHeaderBytes || position > row.Bytes.Value.Length)
                throw new ProfileSqlMalformedException();
            var reader = new LedgerReader(row.Bytes.Value.AsSpan(position));
            var relative = ReadCleaningRelationship(ref reader, row.Row.Cells.Length);
            var result = relative with { KeyOffset = checked(position + relative.KeyOffset), PathOffset = checked(position + relative.PathOffset) };
            position = checked(position + reader.Position); return result;
        }
        private static void ValidateCleaningKey(ReadOnlySpan<byte> key)
        {
            if (key.Length < 6 || key[0] > 1) throw new ProfileSqlMalformedException();
            var parentLength = BinaryPrimitives.ReadInt32LittleEndian(key.Slice(1,4));
            if (parentLength < 0 || parentLength > key.Length - 6 || (key[0] == 0) != (parentLength == 0))
                throw new ProfileSqlMalformedException();
            _ = StrictUtf8.GetCharCount(key.Slice(5,parentLength));
            _ = StrictUtf8.GetCharCount(key[(5 + parentLength)..]);
        }
        private static int CleaningKeyBytes(ProfileTransferDocumentRelationshipKey key)
        {
            var parent = key.SqlOccurrence?.ImportedCohortId;
            return checked(5 + (parent is null ? 0 : StrictUtf8.GetByteCount(parent)) + StrictUtf8.GetByteCount(key.RawSourceKey));
        }
        private static bool MatchesCleaningRelationship(TapeRow row, CleaningRelationship stored,
            ProfileTransferDocumentRelationshipKey actual, ProfileTransferQueuedProjection projection)
        {
            var scope = actual.SqlOccurrence;
            if (scope is null || scope.TableName != row.Plan.Table.Name || scope.RowOrdinal != row.Row.Ordinal ||
                scope.ColumnName != row.Plan.Table.Columns[stored.Column].Name || actual.Kind != stored.Kind ||
                actual.CapturedRelativeName != scope.TableName || actual.SourceRole != ProfileTransferDocumentRole.Historical ||
                actual.ActualAccountContext is not null || actual.ActualRunContext is not null) return false;
            var encoded = row.Bytes.Value.AsSpan(stored.KeyOffset,stored.KeyLength); ValidateCleaningKey(encoded);
            var parentLength = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(1,4));
            var parent = parentLength == 0 ? null : DecodeKey(encoded.Slice(5,parentLength),ProfileLogicalSqlTextEncoding.Utf8,projection);
            var raw = DecodeKey(encoded[(5 + parentLength)..],ProfileLogicalSqlTextEncoding.Utf8,projection);
            var path = DecodeKey(row.Bytes.Value.AsSpan(stored.PathOffset,stored.PathLength),ProfileLogicalSqlTextEncoding.Utf8,projection);
            return scope.ImportedCohortId == parent && actual.RawSourceKey == raw && actual.JsonPath == path;
        }
        private static void WriteCleaningRelationship(byte[] destination, ref int position, int column, int element,
            ProfileTransferDocumentRelationshipKey occurrence)
        {
            var keyLength = CleaningKeyBytes(occurrence); var pathLength = StrictUtf8.GetByteCount(occurrence.JsonPath);
            var writer = new LedgerWriter(destination.AsSpan(position,CleaningRelationshipRecordBytes));
            writer.I32(column); writer.Byte((byte)occurrence.Kind); writer.I32(element); writer.I32(keyLength); writer.I32(pathLength); writer.End();
            position = checked(position + CleaningRelationshipRecordBytes);
            var parent = occurrence.SqlOccurrence?.ImportedCohortId;
            destination[position] = parent is null ? (byte)0 : (byte)1;
            var parentLength = parent is null ? 0 : StrictUtf8.GetByteCount(parent);
            BinaryPrimitives.WriteInt32LittleEndian(destination.AsSpan(position + 1,4),parentLength); position += 5;
            if (parent is not null) position += StrictUtf8.GetBytes(parent.AsSpan(),destination.AsSpan(position,parentLength));
            position += StrictUtf8.GetBytes(occurrence.RawSourceKey.AsSpan(),destination.AsSpan(position,keyLength - parentLength - 5));
            position += StrictUtf8.GetBytes(occurrence.JsonPath.AsSpan(),destination.AsSpan(position,pathLength));
        }
        private async Task AddCleaningRelationshipIndexAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape,
            TapeRow row, CleaningRelationship occurrence)
        {
            ValidateCleaningKey(row.Bytes.Value.AsSpan(occurrence.KeyOffset,occurrence.KeyLength));
            var key = new Cell(ProfileLogicalSqlCellKind.Blob,0,occurrence.KeyOffset,occurrence.KeyLength,false);
            await HashKeysAsync(row,key,null).ConfigureAwait(false);
            var hash = digest.Value;
            await AppendIndexAsync(frame,tape,new(checked(CleaningRelationshipFamily + (int)occurrence.Kind),0,
                row.Offset,row.GlobalRow,row.Plan.Table.Ordinal,occurrence.Column,
                checked(row.Offset + occurrence.KeyOffset),occurrence.KeyLength,
                checked(row.Offset + occurrence.PathOffset),occurrence.PathLength,0,
                BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(0,8)),BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(8,8)),
                BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(16,8)),BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(24,8)))).ConfigureAwait(false);
        }
        private static void RequireCleaningIndex(TapeRow row, CleaningRelationship occurrence, Index value)
        {
            if (value.GlobalRow != row.GlobalRow || value.RowOffset != row.Offset || value.Table != row.Plan.Table.Ordinal ||
                value.Role != 0 || value.Alias <= 0 || value.Column != occurrence.Column ||
                value.Family != CleaningRelationshipFamily + (int)occurrence.Kind ||
                value.KeyOffset != checked(row.Offset + occurrence.KeyOffset) || value.KeyLength != occurrence.KeyLength ||
                value.SecondOffset != checked(row.Offset + occurrence.PathOffset) || value.SecondLength != occurrence.PathLength)
                throw new ProfileSqlMalformedException();
        }
        private static ProfileTransferDocumentRelationshipKey[] CaptureReplayCleaningKeys(TapeRow row,
            ProfileTransferDocumentValue? intent,ProfileTransferDocumentValue? receipt,ProfileTransferQueuedProjection projection)
        {
            // Exact original current-row destination after footprint admission;
            // never a detached/all-source dictionary or another alias issuer.
            if (row.Row.CleaningRelationshipCount == 0 && intent is null && receipt is null) return [];
            var keys = new ProfileTransferDocumentRelationshipKey[row.Row.CleaningRelationshipCount];
            var actual = 0; var position = row.Row.CleaningRelationshipOffset + CleaningRelationshipHeaderBytes;
            void Capture(string column,ProfileTransferDocumentValue? value)
            {
                if (value is null) return; var element = 0;
                ProfileTransferDocumentArchiveCodec.VisitCleaningSqlRelationships(value,key =>
                {
                    if (actual >= keys.Length) throw new ProfileSqlMalformedException();
                    var stored = ReadCleaningRelationship(row,ref position);
                    if (row.Plan.Table.Columns[stored.Column].Name != column || stored.ElementOrdinal != element++ ||
                        !MatchesCleaningRelationship(row,stored,key,projection)) throw new ProfileSqlMalformedException();
                    keys[actual++] = key;
                },CancellationToken.None);
            }
            Capture("intent_json",intent); Capture("receipt_json",receipt);
            if (actual != keys.Length) throw new ProfileSqlMalformedException(); return keys;
        }
        private string CleaningAlias(ProfileTransferDocumentRelationKind kind,long ordinal)
        {
            if (ordinal <= 0 || ordinal > aliasGroups || kind is not
                (ProfileTransferDocumentRelationKind.CleaningBatchEpisode or ProfileTransferDocumentRelationKind.QueuedOperationEpisode))
                throw new ProfileSqlMalformedException();
            return "archive-history/" + kind.ToString() + "/" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        private static Encoding KeyDecoder(ProfileLogicalSqlTextEncoding value) => value switch
        {
            ProfileLogicalSqlTextEncoding.Utf8 => new UTF8Encoding(false, true),
            ProfileLogicalSqlTextEncoding.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
            ProfileLogicalSqlTextEncoding.Utf16BigEndian => new UnicodeEncoding(true, false, true),
            _ => throw new ProfileSqlMalformedException()
        };

        // Every byte/record slot is inserted in the genuine private physical
        // loan before allocation. An uncertain helper close keeps its inputs;
        // cached failed zero never retries or discards that exact array.
        private sealed class Bytes : IAsyncDisposable
        {
            private readonly SqlAssociationLedger owner; private readonly int length;
            private byte[]? value; private Task? close;
            internal Bytes(SqlAssociationLedger owner, int length)
            { this.owner = owner; this.length = length; owner.physical.Retain(this); }
            internal byte[] Value => value ?? throw ProfileSqlOwnership();
            internal void Allocate()
            { if (value is not null || close is not null || length < 0) throw ProfileSqlOwnership(); value = new byte[length]; }
            public ValueTask DisposeAsync()
            {
                lock (owner.gate)
                {
                    if (close is not null) return new(close);
                    var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    close = admitted.Task;
                    try
                    {
                        if (value is not null)
                        {
                            if (owner.hashRetirement is { } uncertain) throw uncertain;
                            CryptographicOperations.ZeroMemory(value); value = null;
                        }
                        admitted.TrySetResult();
                    }
                    catch (Exception error) { owner.RecordRetirement(error); admitted.TrySetException(error); }
                    return new(close);
                }
            }
        }
        private sealed class Records : IAsyncDisposable
        {
            private readonly SqlAssociationLedger owner; private Index[]? value; private Task? close;
            internal Records(SqlAssociationLedger owner) { this.owner = owner; owner.physical.Retain(this); }
            internal Index[] Value => value ?? throw ProfileSqlOwnership();
            internal void Allocate() { if (value is not null || close is not null) throw ProfileSqlOwnership(); value = new Index[RunRecords]; }
            public ValueTask DisposeAsync()
            {
                lock (owner.gate)
                {
                    if (close is not null) return new(close);
                    var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
                    try { if (value is not null) { Array.Clear(value); value = null; } admitted.TrySetResult(); }
                    catch (Exception error) { owner.RecordRetirement(error); admitted.TrySetException(error); }
                    return new(close);
                }
            }
        }
        private Exception? hashRetirement;
        private ref struct LedgerReader(ReadOnlySpan<byte> bytes)
        {
            private readonly ReadOnlySpan<byte> source = bytes; private int position;
            internal int Position => position;
            private ReadOnlySpan<byte> Take(int count)
            { if (count < 0 || count > source.Length - position) throw new ProfileSqlMalformedException(); var part = source.Slice(position, count); position += count; return part; }
            internal byte Byte() => Take(1)[0];
            internal short I16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
            internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
            internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
            internal ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
            internal int Length() { var count = I32(); if (count < 0 || count > ProfileLogicalSqlLimits.MaximumScalarBytes) throw new ProfileSqlMalformedException(); return count; }
            internal void Skip(int count) => Take(count);
            internal void Expect(ReadOnlySpan<byte> expected) { if (!Take(expected.Length).SequenceEqual(expected)) throw new ProfileSqlMalformedException(); }
            internal void End() { if (position != source.Length) throw new ProfileSqlMalformedException(); }
        }
        private ref struct LedgerWriter(Span<byte> bytes)
        {
            private readonly Span<byte> destination = bytes; private int position;
            private Span<byte> Take(int count)
            { if (count < 0 || count > destination.Length - position) throw new ProfileSqlMalformedException(); var part = destination.Slice(position, count); position += count; return part; }
            internal void Byte(byte value) => Take(1)[0] = value;
            internal void I16(short value) => BinaryPrimitives.WriteInt16LittleEndian(Take(2), value);
            internal void I32(int value) => BinaryPrimitives.WriteInt32LittleEndian(Take(4), value);
            internal void I64(long value) => BinaryPrimitives.WriteInt64LittleEndian(Take(8), value);
            internal void U64(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Take(8), value);
            internal void Bytes(ReadOnlySpan<byte> value) => value.CopyTo(Take(value.Length));
            internal void Zeros(int count) => Take(count).Clear();
            internal void End() { if (position != destination.Length) throw new ProfileSqlMalformedException(); }
        }
        private sealed record TapeRow(Bytes Bytes, PagePlan Plan, RowPlan Row, long Offset, long GlobalRow, int Length);
        private async Task<TapeRow> ReadRowAsync(Invocation frame, long offset)
        {
            if (offset < 0 || offset > rowBytes - RowHeaderBytes) throw new ProfileSqlMalformedException();
            await ReadRowExactlyAsync(frame, offset, chunk.Value.AsMemory(0, RowHeaderBytes)).ConfigureAwait(false);
            var head = ParseRowHeader(chunk.Value.AsSpan(0, RowHeaderBytes));
            if (head.Length < RowHeaderBytes || head.Length > ProfileLogicalSqlLimits.MaximumPageBytes + RowHeaderBytes + (head.Catalog >= 97 && ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(head.Catalog) ? 32 : 0) ||
                head.Length > rowBytes - offset) throw new ProfileSqlMalformedException();
            var held = new Bytes(this, head.Length); activeRow = held; held.Allocate();
            try
            {
                await ReadRowExactlyAsync(frame, offset, held.Value).ConfigureAwait(false);
                var reader = new LedgerReader(held.Value); var actualHead = ReadRowHeader(ref reader);
                if (actualHead != head) throw new ProfileSqlMalformedException();
                var state = tables.SingleOrDefault(table => table.ActualTable?.Ordinal == head.Table) ?? throw ProfileSqlOwnership();
                var actual = state.ActualTable!;
                if (head.Columns != actual.Columns.Count || head.HasRow != actual.HasSourceRowId || head.Encoding != encoding ||
                    head.Catalog != owner.Logical.ObservedCatalog || head.Row < 0 || head.Row >= state.Rows ||
                    head.Page < 0 || head.Page >= state.Pages || head.Global < 0 || head.Global >= rowCount)
                    throw new ProfileSqlMalformedException();
                var policy = ProfileTransferSqlCarrierPolicy.Specification(actual.Name, actual.SchemaSha256); var cells = new Cell[head.Columns];
                for (var index = 0; index < cells.Length; index++)
                {
                    var tag = reader.Byte(); var omitted = (tag & 128) != 0; var kind = (ProfileLogicalSqlCellKind)(tag & 127);
                    long number = 0; var length = 0; var cellOffset = reader.Position;
                    if (kind is ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real) number = reader.I64();
                    else if (kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob)
                    { length = reader.Length(); cellOffset = reader.Position; reader.Skip(length); }
                    else if (kind != ProfileLogicalSqlCellKind.Null) throw new ProfileSqlMalformedException();
                    if (omitted != Omit(policy.Columns[index], actual.Name)) throw new ProfileSqlMalformedException();
                    cells[index] = new(kind, number, cellOffset, length, omitted, IsJoinKey(actual.Name, actual.Columns[index].Name));
                }
                WriterComparison? comparison = null;
                if (IsWriterRow(actual.Name,head.Catalog))
                {
                    reader.Expect("TWBR0002"u8); var mode = reader.I32(); var match = reader.I32(); var material = reader.I32();
                    if (reader.I64()!=0 || reader.I32()!=0 || match is < 0 or > 3 || material is < 0 or > 2 ||
                        match == 0 && (mode != -1 || material != 0) || match == 1 && (mode is not (0 or 2) || material == 0)) throw new ProfileSqlMalformedException();
                    if (match != 0) comparison = new(mode,match,material);
                }
                ProfileTransferQueuedPayloadPolicy.SubscriptionQueueOriginShape subscriptionShape=default;
                if(IsSubscriptionQueueRow(actual.Name,head.Catalog))
                {
                    reader.Expect("TSQO0001"u8);var present=reader.Byte();var actions=reader.Byte();var leg=reader.Byte();var mask=reader.Byte();
                    if(present>1 || leg>2 || reader.I32()!=0)throw new ProfileSqlMalformedException();
                    subscriptionShape=new(present==1,(MailSubscriptionCurrentActions)actions,
                        leg==0?null:leg==1?MailSubscriptionCurrentActionLeg.Read:MailSubscriptionCurrentActionLeg.Move,mask);
                    if(!ProfileTransferQueuedPayloadPolicy.IsSubscriptionQueueOriginShape(subscriptionShape))throw new ProfileSqlMalformedException();
                }
                var nestedOffset = 0; var nestedCount = 0;
                if (IsCleaningBatchRow(actual.Name, head.Catalog))
                {
                    nestedOffset = reader.Position;
                    reader.Expect("TNHR0001"u8); nestedCount = reader.I32();
                    if (nestedCount < 0 || nestedCount > (head.Length - reader.Position) / CleaningRelationshipRecordBytes)
                        throw new ProfileSqlMalformedException();
                    var previousColumn = -1; var previousElement = -1;
                    for (var nested = 0; nested < nestedCount; nested++)
                    {
                        var occurrence = ReadCleaningRelationship(ref reader, cells.Length);
                        if (actual.Columns[occurrence.Column].Name is not ("intent_json" or "receipt_json") ||
                            cells[occurrence.Column].Kind != ProfileLogicalSqlCellKind.Blob ||
                            occurrence.Column < previousColumn || occurrence.ElementOrdinal !=
                                (occurrence.Column == previousColumn ? previousElement + 1 : 0))
                            throw new ProfileSqlMalformedException();
                        ValidateCleaningKey(held.Value.AsSpan(occurrence.KeyOffset, occurrence.KeyLength));
                        _ = StrictUtf8.GetCharCount(held.Value.AsSpan(occurrence.PathOffset, occurrence.PathLength));
                        previousColumn = occurrence.Column; previousElement = occurrence.ElementOrdinal;
                    }
                }
                reader.End();
                var plan = new PagePlan(actual, held.Value) { Page = head.Page, FirstRow = head.Row, Catalog = head.Catalog, Encoding = head.Encoding };
                if(IsSubscriptionQueueRow(actual.Name,head.Catalog))
                    AdmitReferenceModel(plan,SubscriptionQueueModeledBytes,SubscriptionQueueReferenceDestinations);
                var restoredRow=new RowPlan(head.Row, head.HasRow ? head.RowId : null, cells)
                    { Writer = comparison, CleaningRelationshipOffset = nestedOffset, CleaningRelationshipCount = nestedCount };
                if(IsSubscriptionQueueRow(actual.Name,head.Catalog))
                {
                    RequireSubscriptionQueueTapeShape(plan,restoredRow,subscriptionShape,omittedTape:true);
                    restoredRow.SubscriptionSource=new(this,ActualSpool,plan,restoredRow,held,offset,head.Global,owner.Logical,
                        actual,head.Catalog,head.Page,head.Row,restoredRow.RowId,subscriptionShape);
                }
                return new(held, plan, restoredRow, offset, head.Global, head.Length);
            }
            catch (Exception error) { RecordBody(error); failedRow ??= held; throw; }
        }
        private readonly record struct RowHeader(int Length, long Global, int Table, int Catalog, long Page,
            long Row, long RowId, bool HasRow, ProfileLogicalSqlTextEncoding Encoding, int Columns);
        private static RowHeader ParseRowHeader(ReadOnlySpan<byte> bytes)
        { var reader = new LedgerReader(bytes); var result = ReadRowHeader(ref reader); reader.End(); return result; }
        private static RowHeader ReadRowHeader(ref LedgerReader reader)
        {
            reader.Expect("TALR0001"u8); var length = reader.I64(); var global = reader.I64();
            var table = reader.I32(); var catalog = reader.I32(); var page = reader.I64(); var row = reader.I64(); var id = reader.I64();
            var hasRow = reader.Byte(); var textEncoding = reader.Byte(); var columns = reader.I16(); var body = reader.I32();
            if (length > int.MaxValue || length < RowHeaderBytes || body != length - RowHeaderBytes || hasRow > 1 ||
                textEncoding > 2 || columns <= 0 || columns > ProfileLogicalSqlLimits.MaximumColumns) throw new ProfileSqlMalformedException();
            return new((int)length, global, table, catalog, page, row, id, hasRow == 1, (ProfileLogicalSqlTextEncoding)textEncoding, columns);
        }
        private async Task RetireRowAsync(TapeRow row)
        {
            try { await physical.RetireAsync(row.Bytes).ConfigureAwait(false); if (ReferenceEquals(activeRow, row.Bytes)) activeRow = null; }
            catch { failedRow ??= row.Bytes; throw; }
        }
        private async Task ReadRowExactlyAsync(Invocation frame, long offset, Memory<byte> target)
        {
            for (var written = 0; written < target.Length;)
            {
                var actual = ActualSpool.ReadRowChunkAsync(checked(offset + written), target.Slice(written, Math.Min(65536, target.Length - written)), CancellationToken.None);
                frame.Child = actual; var count = await actual.ConfigureAwait(false);
                if (count <= 0 || count > Math.Min(65536, target.Length - written)) throw new ProfileSqlMalformedException(); written += count;
            }
        }

        internal Task PrepareForReplayAsync(SourceSnapshotResult actual)
        {
            owner.RequireActualCurrentResult(actual);
            return PrepareActualSourceReplayAsync();
        }
        // This port does not accept a completed model as a source grant. The
        // actual privately issued owner supplies its retained completed result.
        internal Task PrepareActualSourceReplayAsync() => StartOneShot(ref prepare, async frame =>
        {
            owner.RequireSourceRead();
            var actual = owner.RequireCompletedSourceSection();
            if (!created || prepared || actual.ReadState != ProfileLogicalSqlReadState.Complete ||
                actual.Fault is not null || ActualSpool.RowTapeLength != rowBytes) throw ProfileSqlOwnership();
            foreach (var table in tables)
            {
                var observed = actual.Tables.Single(value => value.Table.Name == table.Name);
                if (observed.ObservedRowCount != table.Rows || observed.DeliveredRowCount != table.Rows || observed.DeliveredPageCount != table.Pages)
                    throw new ProfileSqlMalformedException();
            }
            // One genuine spool consumer beneath the already admitted result
            // consumer; no new source query, transaction or Result admission.
            var consumer = ActualSpool.RunRetainedUseAsync(async () =>
            {
                frame.Child = ActualSpool.BeginRowReadPassAsync(CancellationToken.None); await frame.Child.ConfigureAwait(false);
                for (var pass = 0; pass < joins.Length; pass++)
                {
                    await GenerateIndexesAsync(frame, pass).ConfigureAwait(false);
                    var sorted = await SortIndexesAsync(frame, ProfileExportReferenceSpool.IndexTape.First, byRow: false).ConfigureAwait(false);
                    await InspectJoinAsync(frame, sorted, joins[pass]).ConfigureAwait(false);
                }
                await GenerateIndexesAsync(frame, -1).ConfigureAwait(false);
                var aliases = await SortIndexesAsync(frame, ProfileExportReferenceSpool.IndexTape.First, byRow: false).ConfigureAwait(false);
                var assigned = Other(aliases); await AssignAliasesAsync(frame, aliases, assigned).ConfigureAwait(false);
                resolvedTape = await SortIndexesAsync(frame, assigned, byRow: true).ConfigureAwait(false);
                replayIndex = 0; prepared = true; return true;
            }, CancellationToken.None);
            frame.Child = consumer; await consumer.ConfigureAwait(false);
        });
        private static ProfileExportReferenceSpool.IndexTape Other(ProfileExportReferenceSpool.IndexTape tape) =>
            tape == ProfileExportReferenceSpool.IndexTape.First ? ProfileExportReferenceSpool.IndexTape.Second : ProfileExportReferenceSpool.IndexTape.First;
        private async Task ResetOutputAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape)
        {
            frame.Child = ActualSpool.ResetIndexPassAsync(tape, CancellationToken.None); await frame.Child.ConfigureAwait(false);
            outputUsed = 0; outputRecords = 0; indexOutput.Value.AsSpan().Clear();
            var writer = new LedgerWriter(indexWire.Value.AsSpan(0, 16)); writer.Bytes("TALI0001"u8); writer.I64(1); writer.End();
            frame.Child = ActualSpool.AppendIndexChunkAsync(tape, indexWire.Value.AsMemory(0, 16), CancellationToken.None); await frame.Child.ConfigureAwait(false);
        }
        private async Task AppendIndexAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape, Index value)
        {
            if (outputRecords >= 5L * ProfileLogicalSqlLimits.MaximumRows) throw new ProfileSqlCapacityException();
            WriteIndex(indexOutput.Value.AsSpan(outputUsed, IndexBytes), value); outputUsed += IndexBytes; outputRecords++;
            if (outputUsed + IndexBytes > indexOutput.Value.Length) await FlushIndexAsync(frame, tape).ConfigureAwait(false);
        }
        private async Task FlushIndexAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape)
        {
            if (outputUsed == 0) return;
            frame.Child = ActualSpool.AppendIndexChunkAsync(tape, indexOutput.Value.AsMemory(0, outputUsed), CancellationToken.None);
            await frame.Child.ConfigureAwait(false); indexOutput.Value.AsSpan(0, outputUsed).Clear(); outputUsed = 0;
        }
        private async Task FinishOutputAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape)
        {
            await FlushIndexAsync(frame, tape).ConfigureAwait(false);
            var writer = new LedgerWriter(indexWire.Value.AsSpan(0, 16)); writer.Bytes("TALEND01"u8); writer.I64(outputRecords); writer.End();
            frame.Child = ActualSpool.AppendIndexChunkAsync(tape, indexWire.Value.AsMemory(0, 16), CancellationToken.None); await frame.Child.ConfigureAwait(false);
            if (ActualSpool.GetIndexTapeLength(tape) != checked(32 + IndexBytes * outputRecords)) throw new ProfileSqlMalformedException();
        }
        private async Task BeginIndexAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape, long expected)
        {
            if (expected < 0 || expected > 5L * ProfileLogicalSqlLimits.MaximumRows ||
                ActualSpool.GetIndexTapeLength(tape) != checked(32 + expected * IndexBytes)) throw new ProfileSqlMalformedException();
            frame.Child = ActualSpool.BeginIndexReadPassAsync(tape, CancellationToken.None); await frame.Child.ConfigureAwait(false);
            await ReadIndexExactlyAsync(frame, tape, 0, indexWire.Value.AsMemory(0, 16)).ConfigureAwait(false);
            CheckIndexBoundary(indexWire.Value.AsSpan(0, 16), "TALI0001"u8, 1);
            await ReadIndexExactlyAsync(frame, tape, checked(16 + expected * IndexBytes), indexWire.Value.AsMemory(0, 16)).ConfigureAwait(false);
            CheckIndexBoundary(indexWire.Value.AsSpan(0, 16), "TALEND01"u8, expected);
            var actual = ActualSpool.ReadIndexChunkAsync(tape, checked(32 + expected * IndexBytes), indexWire.Value.AsMemory(0, 1), CancellationToken.None);
            frame.Child = actual; if (await actual.ConfigureAwait(false) != 0) throw new ProfileSqlMalformedException();
        }
        private static void CheckIndexBoundary(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> magic, long expected)
        { var reader = new LedgerReader(bytes); reader.Expect(magic); if (reader.I64() != expected) throw new ProfileSqlMalformedException(); reader.End(); }
        private async Task ReadIndexExactlyAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape, long offset, Memory<byte> target)
        {
            for (var written = 0; written < target.Length;)
            {
                var actual = ActualSpool.ReadIndexChunkAsync(tape, checked(offset + written), target.Slice(written), CancellationToken.None);
                frame.Child = actual; var count = await actual.ConfigureAwait(false);
                if (count <= 0 || count > target.Length - written) throw new ProfileSqlMalformedException(); written += count;
            }
        }
        private async Task<Index> ReadIndexAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape, long ordinal)
        {
            if (ordinal < 0 || ordinal >= indexCount) throw new ProfileSqlMalformedException();
            await ReadIndexExactlyAsync(frame, tape, checked(16 + ordinal * IndexBytes), indexWire.Value).ConfigureAwait(false);
            return ParseIndex(indexWire.Value);
        }
        private static void WriteIndex(Span<byte> bytes, Index value)
        {
            var writer = new LedgerWriter(bytes); writer.I32(value.Family); writer.I32(value.Role); writer.I64(value.RowOffset); writer.I64(value.GlobalRow);
            writer.I32(value.Table); writer.I32(value.Column); writer.I64(value.KeyOffset); writer.I32(value.KeyLength); writer.I32(value.SecondLength);
            writer.I64(value.SecondOffset); writer.I64(value.Alias); writer.U64(value.D0); writer.U64(value.D1); writer.U64(value.D2); writer.U64(value.D3); writer.End();
        }
        private Index ParseIndex(ReadOnlySpan<byte> bytes)
        {
            var reader = new LedgerReader(bytes); var family = reader.I32(); var role = reader.I32(); var row = reader.I64(); var global = reader.I64();
            var table = reader.I32(); var column = reader.I32(); var key = reader.I64(); var keyLength = reader.I32(); var secondLength = reader.I32();
            var second = reader.I64(); var alias = reader.I64(); var d0 = reader.U64(); var d1 = reader.U64(); var d2 = reader.U64(); var d3 = reader.U64(); reader.End();
            if (family < 0 || role is < 0 or > 1 || row < 0 || row >= rowBytes || global < 0 || global >= rowCount || column < 0 ||
                key < row || keyLength < 0 || keyLength > ProfileLogicalSqlLimits.MaximumScalarBytes || key > rowBytes - keyLength ||
                secondLength < 0 || secondLength > ProfileLogicalSqlLimits.MaximumScalarBytes || second < 0 || secondLength > 0 && second > rowBytes - secondLength ||
                alias < 0 || !tables.Any(state => state.ActualTable is { } actual && actual.Ordinal == table && column < actual.Columns.Count))
                throw new ProfileSqlMalformedException();
            return new(family, role, row, global, table, column, key, keyLength, second, secondLength, alias, d0, d1, d2, d3);
        }
        private async Task GenerateIndexesAsync(Invocation frame, int joinPass)
        {
            var tape = ProfileExportReferenceSpool.IndexTape.First; await ResetOutputAsync(frame, tape).ConfigureAwait(false);
            long offset = 0, global = 0;
            while (offset < rowBytes)
            {
                var row = await ReadRowAsync(frame, offset).ConfigureAwait(false); Exception? first = null;
                try
                {
                    if (row.GlobalRow != global) throw new ProfileSqlMalformedException();
                    var policy = ProfileTransferSqlCarrierPolicy.Specification(row.Plan.Table.Name, row.Plan.Catalog); var roles = 0;
                    if (joinPass < 0)
                    {
                        for (var column = 0; column < row.Row.Cells.Length; column++)
                        {
                            var rule = policy.Columns[column]; if (!IsAliasColumn(rule)) continue;
                            var family = rule.Disposition == ProfileTransferSqlDisposition.RemappedArchivalRelationship ?
                                checked(100 + (int)(rule.RelationKind ?? throw ProfileSqlOwnership())) : 10;
                            if (row.Row.Cells[column].Kind == ProfileLogicalSqlCellKind.Null) continue;
                            await AddIndexAsync(frame, tape, row, column, null, family, 0).ConfigureAwait(false); roles++;
                        }
                        var nestedPosition = row.Row.CleaningRelationshipOffset + CleaningRelationshipHeaderBytes;
                        for (var nested = 0; nested < row.Row.CleaningRelationshipCount; nested++)
                        {
                            var occurrence = ReadCleaningRelationship(row, ref nestedPosition);
                            await AddCleaningRelationshipIndexAsync(frame, tape, row, occurrence).ConfigureAwait(false); roles++;
                        }
                    }
                    else
                    {
                        var join = joins[joinPass];
                        if (row.Plan.Table.Name == join.ParentTable)
                        { await AddNamedIndexAsync(frame, tape, row, join.ParentKey, join.ParentSecond, joinPass, 0).ConfigureAwait(false); roles++; }
                        foreach (var child in join.Children)
                            if (child.Table == row.Plan.Table.Name)
                            { await AddNamedIndexAsync(frame, tape, row, child.Key, child.Second, joinPass, 1).ConfigureAwait(false); roles++; }
                    }
                    if (roles > 5 && !(joinPass < 0 && IsCleaningBatchRow(row.Plan.Table.Name, row.Plan.Catalog)))
                        throw ProfileSqlOwnership(); // New nested rows still spend the unchanged whole index-tape ceiling.
                    offset = checked(offset + row.Length); global++;
                }
                catch (Exception error) { first = error; RecordBody(error); }
                finally { try { await RetireRowAsync(row).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            if (offset != rowBytes || global != rowCount) throw new ProfileSqlMalformedException();
            var eof = ActualSpool.ReadRowChunkAsync(rowBytes, chunk.Value.AsMemory(0, 1), CancellationToken.None); frame.Child = eof;
            if (await eof.ConfigureAwait(false) != 0) throw new ProfileSqlMalformedException();
            await FinishOutputAsync(frame, tape).ConfigureAwait(false); indexCount = outputRecords;
        }
        private Task AddNamedIndexAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape, TapeRow row,
            string name, string? second, int family, int role)
        {
            var columns = row.Plan.Table.Columns;
            var first = columns.Select((value, index) => (value, index)).Single(value => value.value.Name == name).index;
            int? other = second is null ? null : columns.Select((value, index) => (value, index)).Single(value => value.value.Name == second).index;
            if (row.Row.Cells[first].Kind == ProfileLogicalSqlCellKind.Null || other is { } pair && row.Row.Cells[pair].Kind == ProfileLogicalSqlCellKind.Null)
                return Task.CompletedTask; // Preserve NULL as absence; no empty/current-winner surrogate.
            return AddIndexAsync(frame, tape, row, first, other, family, role);
        }
        private async Task AddIndexAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape tape, TapeRow row,
            int column, int? second, int family, int role)
        {
            var key = row.Row.Cells[column]; var pair = second is { } other ? row.Row.Cells[other] : default;
            if (key.Kind != ProfileLogicalSqlCellKind.TextBytes || second.HasValue && pair.Kind != ProfileLogicalSqlCellKind.TextBytes)
                throw new ProfileSqlMalformedException();
            _ = KeyDecoder(row.Plan.Encoding).GetCharCount(row.Bytes.Value.AsSpan(key.Offset, key.Length));
            if (second.HasValue) _ = KeyDecoder(row.Plan.Encoding).GetCharCount(row.Bytes.Value.AsSpan(pair.Offset, pair.Length));
            await HashKeysAsync(row, key, second.HasValue ? pair : null).ConfigureAwait(false);
            var hash = digest.Value;
            await AppendIndexAsync(frame, tape, new(family, role, row.Offset, row.GlobalRow, row.Plan.Table.Ordinal, column,
                checked(row.Offset + key.Offset), key.Length, second.HasValue ? checked(row.Offset + pair.Offset) : 0, second.HasValue ? pair.Length : 0, 0,
                BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(0, 8)), BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(8, 8)),
                BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(16, 8)), BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(24, 8)))).ConfigureAwait(false);
        }
        private async Task HashKeysAsync(TapeRow row, Cell key, Cell? pair)
        {
            ProfilePhysicalResourceScope<IncrementalHash>? scope = null; Exception? first = null;
            try
            {
                scope = ProfilePhysicalResourceScope<IncrementalHash>.Create(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), physical);
                BinaryPrimitives.WriteInt32LittleEndian(chunk.Value.AsSpan(0, 4), key.Length);
                scope.Value.AppendData(chunk.Value.AsSpan(0, 4)); scope.Value.AppendData(row.Bytes.Value.AsSpan(key.Offset, key.Length));
                BinaryPrimitives.WriteInt32LittleEndian(chunk.Value.AsSpan(0, 4), pair?.Length ?? -1);
                scope.Value.AppendData(chunk.Value.AsSpan(0, 4));
                if (pair is { } second) scope.Value.AppendData(row.Bytes.Value.AsSpan(second.Offset, second.Length));
                if (!scope.Value.TryGetHashAndReset(digest.Value, out var written) || written != 32) throw new ProfileSqlMalformedException();
            }
            catch (Exception error) { first = error; RecordBody(error); scope?.RecordBodyFailure(error); }
            finally
            {
                if (scope is not null)
                    try { await scope.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { hashRetirement ??= error; first ??= error; RecordRetirement(error); }
                if (physical.FirstRetirementFailure is { } failedHash)
                { hashRetirement ??= failedHash; first ??= failedHash; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private async Task<int> CompareKeysAsync(Invocation frame, Index left, Index right)
        {
            var compared = left.Family.CompareTo(right.Family); if (compared != 0) return compared;
            compared = left.D0.CompareTo(right.D0); if (compared != 0) return compared;
            compared = left.D1.CompareTo(right.D1); if (compared != 0) return compared;
            compared = left.D2.CompareTo(right.D2); if (compared != 0) return compared;
            compared = left.D3.CompareTo(right.D3); if (compared != 0) return compared;
            compared = await CompareBytesAsync(frame, left.KeyOffset, left.KeyLength, right.KeyOffset, right.KeyLength).ConfigureAwait(false);
            if (compared != 0) return compared;
            // A path locates an occurrence; it must not split one decoded key
            // into unrelated historical identities merely because JSON spelling
            // or a list position differs. The path is checked again at replay.
            if (IsCleaningRelationshipFamily(left.Family)) return 0;
            return await CompareBytesAsync(frame, left.SecondOffset, left.SecondLength, right.SecondOffset, right.SecondLength).ConfigureAwait(false);
        }
        private async Task<int> CompareBytesAsync(Invocation frame, long firstOffset, int firstLength, long secondOffset, int secondLength)
        {
            var common = Math.Min(firstLength, secondLength);
            for (var copied = 0; copied < common; copied += 65536)
            {
                var count = Math.Min(65536, common - copied);
                await ReadRowExactlyAsync(frame, checked(firstOffset + copied), leftKey.Value.AsMemory(0, count)).ConfigureAwait(false);
                await ReadRowExactlyAsync(frame, checked(secondOffset + copied), rightKey.Value.AsMemory(0, count)).ConfigureAwait(false);
                var compared = leftKey.Value.AsSpan(0, count).SequenceCompareTo(rightKey.Value.AsSpan(0, count)); if (compared != 0) return compared;
            }
            return firstLength.CompareTo(secondLength);
        }
        private async Task<int> CompareAsync(Invocation frame, Index left, Index right, bool byRow)
        {
            if (byRow)
            {
                var row = left.GlobalRow.CompareTo(right.GlobalRow); if (row != 0) return row;
                var column = left.Column.CompareTo(right.Column); if (column != 0) return column;
                if (IsCleaningRelationshipFamily(left.Family) && IsCleaningRelationshipFamily(right.Family))
                    return left.KeyOffset.CompareTo(right.KeyOffset); // Same private visitor order within the actual column.
                return left.Family.CompareTo(right.Family);
            }
            var key = await CompareKeysAsync(frame, left, right).ConfigureAwait(false); if (key != 0) return key;
            var role = left.Role.CompareTo(right.Role); if (role != 0) return role;
            var global = left.GlobalRow.CompareTo(right.GlobalRow); return global != 0 ? global : left.Column.CompareTo(right.Column);
        }

        private async Task<ProfileExportReferenceSpool.IndexTape> SortIndexesAsync(Invocation frame,
            ProfileExportReferenceSpool.IndexTape input, bool byRow)
        {
            await BeginIndexAsync(frame, input, indexCount).ConfigureAwait(false);
            var output = Other(input); await ResetOutputAsync(frame, output).ConfigureAwait(false);
            for (long first = 0; first < indexCount; first += RunRecords)
            {
                var count = (int)Math.Min(RunRecords, indexCount - first);
                for (var item = 0; item < count; item++) run.Value[item] = await ReadIndexAsync(frame, input, first + item).ConfigureAwait(false);
                await SortRunAsync(frame, count, byRow).ConfigureAwait(false);
                for (var item = 0; item < count; item++) await AppendIndexAsync(frame, output, run.Value[item]).ConfigureAwait(false);
                Array.Clear(run.Value); Array.Clear(runScratch.Value);
            }
            await FinishOutputAsync(frame, output).ConfigureAwait(false);
            if (outputRecords != indexCount) throw new ProfileSqlMalformedException();
            var sorted = output;
            for (long width = RunRecords; width < indexCount; width = checked(width * 2))
            {
                input = sorted; output = Other(input);
                await BeginIndexAsync(frame, input, indexCount).ConfigureAwait(false); await ResetOutputAsync(frame, output).ConfigureAwait(false);
                for (long start = 0; start < indexCount; start += checked(2 * width))
                {
                    var mid = Math.Min(indexCount, checked(start + width)); var end = Math.Min(indexCount, checked(mid + width));
                    var left = start; var right = mid;
                    Index? a = left < mid ? await ReadIndexAsync(frame, input, left).ConfigureAwait(false) : null;
                    Index? b = right < end ? await ReadIndexAsync(frame, input, right).ConfigureAwait(false) : null;
                    while (a.HasValue || b.HasValue)
                    {
                        if (b is null || a is { } av && await CompareAsync(frame, av, b.Value, byRow).ConfigureAwait(false) <= 0)
                        {
                            await AppendIndexAsync(frame, output, a!.Value).ConfigureAwait(false); left++;
                            a = left < mid ? await ReadIndexAsync(frame, input, left).ConfigureAwait(false) : null;
                        }
                        else
                        {
                            await AppendIndexAsync(frame, output, b.Value).ConfigureAwait(false); right++;
                            b = right < end ? await ReadIndexAsync(frame, input, right).ConfigureAwait(false) : null;
                        }
                    }
                }
                await FinishOutputAsync(frame, output).ConfigureAwait(false);
                if (outputRecords != indexCount) throw new ProfileSqlMalformedException(); sorted = output;
            }
            return sorted;
        }
        private async Task SortRunAsync(Invocation frame, int count, bool byRow)
        {
            for (var width = 1; width < count; width *= 2)
            {
                for (var start = 0; start < count; start += 2 * width)
                {
                    var mid = Math.Min(count, start + width); var end = Math.Min(count, mid + width);
                    var left = start; var right = mid; var target = start;
                    while (left < mid || right < end)
                    {
                        if (right >= end || left < mid && await CompareAsync(frame, run.Value[left], run.Value[right], byRow).ConfigureAwait(false) <= 0)
                            runScratch.Value[target++] = run.Value[left++];
                        else runScratch.Value[target++] = run.Value[right++];
                    }
                }
                runScratch.Value.AsSpan(0, count).CopyTo(run.Value);
            }
        }
        private async Task InspectJoinAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape sorted, JoinState join)
        {
            await BeginIndexAsync(frame, sorted, indexCount).ConfigureAwait(false);
            Index? previous = null; long parents = 0, children = 0;
            for (long item = 0; item < indexCount; item++)
            {
                var value = await ReadIndexAsync(frame, sorted, item).ConfigureAwait(false);
                if (previous is { } before && await CompareKeysAsync(frame, before, value).ConfigureAwait(false) != 0)
                { FinishJoinGroup(join, parents, children); parents = children = 0; }
                if (value.Role == 0) parents++; else children++; previous = value;
            }
            if (previous is not null) FinishJoinGroup(join, parents, children);
        }
        private static void FinishJoinGroup(JoinState join, long parents, long children)
        {
            // All occurrences survive. Duplicate parents are an explicit
            // conflict, never a first/current/hash winner. Missing historical
            // parents remain data for the later genuine global asset census.
            if (parents > 1) throw ProfileSqlOwnership();
            if (parents == 1) join.Matched = checked(join.Matched + children);
            else join.MissingHistorical = checked(join.MissingHistorical + children);
        }
        private async Task AssignAliasesAsync(Invocation frame, ProfileExportReferenceSpool.IndexTape source,
            ProfileExportReferenceSpool.IndexTape destination)
        {
            await BeginIndexAsync(frame, source, indexCount).ConfigureAwait(false); await ResetOutputAsync(frame, destination).ConfigureAwait(false);
            Index? previous = null; aliasGroups = 0;
            for (long ordinal = 0; ordinal < indexCount; ordinal++)
            {
                var value = await ReadIndexAsync(frame, source, ordinal).ConfigureAwait(false);
                if (previous is null || await CompareKeysAsync(frame, previous.Value, value).ConfigureAwait(false) != 0)
                    aliasGroups = checked(aliasGroups + 1);
                await AppendIndexAsync(frame, destination, value with { Alias = aliasGroups }).ConfigureAwait(false); previous = value;
            }
            await FinishOutputAsync(frame, destination).ConfigureAwait(false);
            if (outputRecords != indexCount) throw new ProfileSqlMalformedException();
        }
        private string Alias(long ordinal)
        {
            if (ordinal <= 0 || ordinal > aliasGroups) throw new ProfileSqlMalformedException();
            return (aliasPrefix ?? throw ProfileSqlOwnership()) + ordinal.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        }
        private async Task<Maps> ReplayMapsAsync(Invocation frame, TapeRow row, ProfileTransferQueuedProjection projection)
        {
            var maps = new Maps(new(), new(StringComparer.Ordinal), new()); var policy = ProfileTransferSqlCarrierPolicy.Specification(row.Plan.Table.Name, row.Plan.Catalog);
            var expected = row.Row.CleaningRelationshipCount;
            ProfileTransferDocumentValue? intent = null, receipt = null;
            var nestedPosition = row.Row.CleaningRelationshipOffset + CleaningRelationshipHeaderBytes;
            var nestedRead = 0;
            if (IsCleaningBatchRow(row.Plan.Table.Name,row.Plan.Catalog))
                for (var column = 0; column < row.Row.Cells.Length; column++)
                {
                    if (row.Plan.Table.Columns[column].Name == "intent_json") intent = ReadCleaningRelationshipValue(row.Plan,row.Row,column,projection);
                    if (row.Plan.Table.Columns[column].Name == "receipt_json") receipt = ReadCleaningRelationshipValue(row.Plan,row.Row,column,projection);
                }
            for (var column = 0; column < row.Row.Cells.Length; column++)
                if (IsAliasColumn(policy.Columns[column]) && row.Row.Cells[column].Kind != ProfileLogicalSqlCellKind.Null) expected++;
            if (IsCleaningBatchRow(row.Plan.Table.Name,row.Plan.Catalog))
            {
                var relationFootprint = ProfileTransferDocumentArchiveCodec.CleaningSqlRelationFootprint(row.Row.CleaningRelationshipCount, sourceCatalog: row.Plan.Catalog, rowActionFormat: RequireCleaningRowActionFormat(row.Plan, row.Row));
                AdmitReferenceModel(row.Plan,relationFootprint.ModeledBytes,relationFootprint.OwnedReferenceDestinations);
            }
            var actualCleaningKeys = CaptureReplayCleaningKeys(row,intent,receipt,projection);
            for (var item = 0; item < expected; item++)
            {
                if (replayIndex >= indexCount) throw new ProfileSqlMalformedException();
                var value = await ReadIndexAsync(frame, resolvedTape, replayIndex).ConfigureAwait(false);
                if (value.GlobalRow != row.GlobalRow || value.RowOffset != row.Offset || value.Table != row.Plan.Table.Ordinal ||
                    value.Role != 0 || value.Alias <= 0 || value.Column >= row.Row.Cells.Length) throw new ProfileSqlMalformedException();
                if (IsCleaningRelationshipFamily(value.Family))
                {
                    if (nestedRead >= actualCleaningKeys.Length) throw new ProfileSqlMalformedException();
                    var stored = ReadCleaningRelationship(row,ref nestedPosition); RequireCleaningIndex(row,stored,value);
                    var actual = actualCleaningKeys[nestedRead++];
                    var mapped = CleaningAlias(stored.Kind,value.Alias);
                    // An imported historical alias may have the same decimal
                    // spelling in this new archive. Equality is allowed only
                    // after genuine reobserve, namespace match and issued index.
                    if (actual.SqlOccurrence!.ImportedCohortId is null && mapped == actual.RawSourceKey ||
                        !maps.Documents.TryAdd(actual,mapped)) throw ProfileSqlOwnership();
                    replayIndex++; continue;
                }
                var cell = row.Row.Cells[value.Column]; var rule = policy.Columns[value.Column];
                var family = rule.Disposition == ProfileTransferSqlDisposition.RemappedArchivalRelationship ?
                    checked(100 + (int)(rule.RelationKind ?? throw ProfileSqlOwnership())) : 10;
                if (!IsAliasColumn(rule) || cell.Kind != ProfileLogicalSqlCellKind.TextBytes || value.Family != family ||
                    value.KeyOffset != checked(row.Offset + cell.Offset) || value.KeyLength != cell.Length ||
                    value.SecondOffset != 0 || value.SecondLength != 0) throw new ProfileSqlMalformedException();
                var raw = DecodeKey(row.Bytes.Value.AsSpan(cell.Offset, cell.Length), row.Plan.Encoding, projection); var alias = Alias(value.Alias);
                if (alias == raw) throw ProfileSqlOwnership(); // No raw identity fallback, including an adversarial coincident value.
                if (rule.Disposition == ProfileTransferSqlDisposition.RemappedArchivalRelationship)
                    maps.Relations.Add(new(rule.RelationKind!.Value, raw, row.Plan.Table.Name, row.Row.Ordinal, rule.Name), alias);
                else
                {
                    if (maps.Assets.TryGetValue(raw, out var existing) && existing != alias) throw ProfileSqlOwnership();
                    maps.Assets[raw] = alias;
                }
                replayIndex++;
            }
            if (nestedRead != row.Row.CleaningRelationshipCount) throw new ProfileSqlMalformedException();
            if (replayIndex < indexCount)
            {
                var next = await ReadIndexAsync(frame, resolvedTape, replayIndex).ConfigureAwait(false);
                if (next.GlobalRow <= row.GlobalRow) throw new ProfileSqlMalformedException();
            }
            return maps;
        }
        internal Task ReplayTableAsync(PortableMailCaptureOwner.TableSlot slot, ProfileTransferSqlTableObservation observed,
            ProfileTransferQueuedProjection headerControl) => RunAsync(async frame =>
        {
            owner.RequireSourceRead();
            if (!prepared) throw ProfileSqlOwnership();
            _ = owner.RequireCompletedSourceSection();
            var state = tables.Single(value => value.Name == observed.TableName);
            if (observed.SourceReadState != ProfileLogicalSqlReadState.Complete || observed.SourceFault is not null ||
                observed.DeliveredRowCount != state.Rows || observed.ObservedRowCount != state.Rows || observed.DeliveredPageCount != state.Pages)
                throw new ProfileSqlMalformedException();
            if (state.Rows == 0) return; // The original header/terminal path represents empty tables.
            if (currentTable is { } previous && previous.EndOffset > state.FirstOffset) throw new ProfileSqlMalformedException();
            currentTable = state;
            var pageRowLimit = ProfileSqlCapturePageRowLimit(state.Name,owner.Logical.ObservedCatalog);
            var consumer = ActualSpool.RunRetainedUseAsync(async () =>
            {
                await BeginIndexAsync(frame, resolvedTape, indexCount).ConfigureAwait(false);
                long offset = state.FirstOffset, rows = 0;
                ReplayPage? page = null; Exception? first = null;
                try
                {
                    while (offset < state.EndOffset)
                    {
                        if (page is null || page.Rows == pageRowLimit)
                        {
                            if (page is not null) await RetireReplayPageAsync(page).ConfigureAwait(false);
                            page = ReserveReplayPage();
                        }
                        var row = await ReadRowAsync(frame, offset).ConfigureAwait(false); Exception? rowFailure = null;
                        Bytes? synthetic = null;
                        try
                        {
                            if (!ReferenceEquals(row.Plan.Table, state.ActualTable) || row.Row.Ordinal != rows)
                                throw new ProfileSqlMalformedException();
                            var projection = page.Projection;
                            // Raw mapping keys are decoded under the same actual
                            // retained projection that owns the original row codec.
                            var length = SyntheticLength(row.Row.Cells, row.Plan.Encoding, row.Row.RowId.HasValue);
                            if (length > ProfileLogicalSqlLimits.MaximumPageBytes) throw new ProfileSqlCapacityException();
                            synthetic = new Bytes(this, length); activeRow = synthetic; synthetic.Allocate(); FillSynthetic(synthetic.Value, row.Plan, row.Row);
                            await projection.ConsumeAsync(async () =>
                            {
                                var maps = await ReplayMapsAsync(frame, row, projection).ConfigureAwait(false);
                                var actualObserved = owner.Logical.ObservedTables.Single(value => ReferenceEquals(value.Table, row.Plan.Table)) with
                                { DeliveredPageCount = row.Plan.Page, DeliveredRowCount = row.Row.Ordinal };
                                await owner.EnsureTableHeaderAsync(slot, headerControl, CancellationToken.None).ConfigureAwait(false);
                                if (IsPortableQueuedTable(row.Plan.Table.Name))
                                {
                                    var entries = projection.RunCapture(() => ProjectQueuedRow(row.Plan,row.Row,actualObserved,
                                        synthetic.Value,projection,maps!.Assets));
                                    if (entries.Length != 1) throw new ProfileSqlMalformedException();
                                    await slot.Writer!.WriteQueuedRowAsync(projection, entries[0], slot.Producer!.WriteAsync, CancellationToken.None).ConfigureAwait(false);
                                }
                                else
                                {
                                    var values = projection.RunCapture(() => owner.Store.ProjectBorrowedSqlArchivePage(owner.Logical, actualObserved,
                                        synthetic.Value, projection, maps!.Relations, maps.Assets, _ => { }, CancellationToken.None, cleaningRelations: maps.Documents,
                                        admitCleaningDestinations: (bytes, references) => AdmitReferenceModel(row.Plan, bytes, references)));
                                    if (values.Length != 1) throw new ProfileSqlMalformedException();
                                    await slot.Writer!.WriteRowAsync(projection, values[0], slot.Producer!.WriteAsync, CancellationToken.None).ConfigureAwait(false);
                                }
                            }).ConfigureAwait(false);
                            page.Rows++; offset = checked(offset + row.Length); rows++;
                        }
                        catch (Exception error) { rowFailure = error; RecordBody(error); page.Projection.RecordBodyFailure(error); }
                        finally
                        {
                            if (synthetic is not null)
                                try { await physical.RetireAsync(synthetic).ConfigureAwait(false); if (ReferenceEquals(activeRow, synthetic)) activeRow = null; }
                                catch (Exception error) { failedRow ??= synthetic; rowFailure ??= error; }
                            try { await RetireRowAsync(row).ConfigureAwait(false); } catch (Exception error) { rowFailure ??= error; }
                        }
                        if (rowFailure is not null) ExceptionDispatchInfo.Capture(rowFailure).Throw();
                    }
                    if (offset != state.EndOffset || rows != state.Rows) throw new ProfileSqlMalformedException();
                    if (state.EndOffset == rowBytes && replayIndex != indexCount) throw new ProfileSqlMalformedException();
                }
                catch (Exception error) { first = error; RecordBody(error); }
                finally
                {
                    if (page is not null) try { await RetireReplayPageAsync(page).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return true;
            }, CancellationToken.None);
            frame.Child = consumer; await consumer.ConfigureAwait(false);
        });
        private sealed class ReplayPage(ProfilePhysicalResourceLoan loan, ProfileTransferQueuedProjection projection)
        {
            internal readonly ProfilePhysicalResourceLoan Loan = loan;
            internal readonly ProfileTransferQueuedProjection Projection = projection;
            internal long Rows;
            internal long CleaningModeledBytes, CleaningReferenceDestinations;
            internal Task? TemporaryClose, OutputClose;
        }
        private ReplayPage? activeReplayPage, failedReplayPage;
        private ReplayPage ReserveReplayPage()
        {
            var loan = new ProfilePhysicalResourceLoan(RecordRetirement); physical.Retain(loan);
            var projection = ProfileTransferQueuedProjection.ForSqlPage(RecordBody, RecordRetirement, RecordRetirement);
            loan.Retain(projection); activeProjection = projection;
            var page = new ReplayPage(loan, projection); activeReplayPage = page; return page;
        }
        private async Task RetireReplayPageAsync(ReplayPage page)
        {
            Exception? first = null;
            try { page.TemporaryClose ??= CloseReplayTemporaryAsync(page.Projection); await page.TemporaryClose.ConfigureAwait(false); }
            catch (Exception error) { first = error; RecordRetirement(error); }
            try { page.OutputClose ??= physical.RetireAsync(page.Loan); await page.OutputClose.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            if (first is null)
            { if (ReferenceEquals(activeReplayPage, page)) activeReplayPage = null; if (ReferenceEquals(activeProjection, page.Projection)) activeProjection = null; }
            else { failedReplayPage ??= page; failedProjection ??= page.Projection; ExceptionDispatchInfo.Capture(first).Throw(); }
        }

        private Task? associationCopy;
        private ProfileExportAssetLedger.OccurrenceProducer? ingressOccurrence, failedIngressOccurrence;
        private Task? actualIngressOccurrenceClose;
        private readonly record struct AssetRoute(string Table, string Column, ProfileExportAssetLedger.AssetType Type, bool Photo);
        private static readonly AssetRoute[] assetRoutes =
        [
            new("account_removal_photo_pointer_entries", "raw_photo_uri", ProfileExportAssetLedger.AssetType.RemovalOrHistoricalPhoto, true),
            new("attachments", "storage_key", ProfileExportAssetLedger.AssetType.Attachment, false),
            new("contacts", "photo_uri", ProfileExportAssetLedger.AssetType.PhotoImage, true),
            new("deferred_blob_deletion_candidates", "storage_key", ProfileExportAssetLedger.AssetType.PublicationOrHistoricalBlob, false),
            new("draft_publication_blobs", "storage_key", ProfileExportAssetLedger.AssetType.Attachment, false),
            new("generic_blob_publications", "spool_storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("generic_blob_publications", "final_storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("generic_blob_retirement_observations", "storage_key", ProfileExportAssetLedger.AssetType.PublicationOrHistoricalBlob, false),
            new("local_import_blob_publications", "storage_key", ProfileExportAssetLedger.AssetType.PublicationOrHistoricalBlob, false),
            new("local_import_message_creations", "raw_storage_key", ProfileExportAssetLedger.AssetType.RawMime, false),
            new("messages", "raw_mime_storage_key", ProfileExportAssetLedger.AssetType.RawMime, false),
            new("mime_parts", "storage_key", ProfileExportAssetLedger.AssetType.Attachment, false),
            new("provider_content_previous_attachments", "storage_key", ProfileExportAssetLedger.AssetType.Attachment, false),
            new("provider_content_previous_messages", "raw_mime_storage_key", ProfileExportAssetLedger.AssetType.RawMime, false),
            new("provider_content_previous_messages", "creation_raw_storage_key", ProfileExportAssetLedger.AssetType.RawMime, false),
            new("provider_content_previous_parts", "storage_key", ProfileExportAssetLedger.AssetType.Attachment, false),
            new("provider_content_publication_blobs", "storage_key", ProfileExportAssetLedger.AssetType.PublicationOrHistoricalBlob, false),
            new("restore_import_quarantine_items", "spool_storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("restore_import_quarantine_items", "storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("restore_import_quarantine_items_v8", "spool_storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("restore_import_quarantine_items_v8", "storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("restore_import_quarantine_items_v9", "spool_storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("restore_import_quarantine_items_v9", "storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("restore_import_quarantine_items_v10", "spool_storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false),
            new("restore_import_quarantine_items_v10", "storage_key", ProfileExportAssetLedger.AssetType.GenericContent, false)
        ];
        private ProfileExportAssetLedger.SourceReceiver? copiedWriterReceiver;
        private long? copiedGlobalRowBase;
        private long CopiedGlobalRow(long local) => checked((copiedGlobalRowBase ?? 0) + local);
        internal ProfileExportAssetLedger.CapturedSqlNamespace CopyClosedNamespaceObservation()
        {
            lock (gate)
            {
                if (associationCopy is not { IsCompletedSuccessfully: true } || aliasPrefix is null ||
                    aliasPrefix.Length != 67 || firstBody is not null || firstRetirement is not null || !prepared) throw ProfileSqlOwnership();
                // Fresh string and value record: no row/projection/spool loan
                // leaves this same privately issued source callback.
                return new(rowCount, aliasGroups, new string(aliasPrefix.AsSpan()));
            }
        }
        internal void RequireCopiedWriterDestination(ProfileExportAssetLedger exactLedger,ProfileExportOutputRegistry exactRegistry)
        {
            if (associationCopy is not { IsCompletedSuccessfully:true } || copiedWriterReceiver is null ||
                !ReferenceEquals(owner.Registry,exactRegistry) || firstBody is not null || firstRetirement is not null) throw ProfileSqlOwnership();
            copiedWriterReceiver.RequireCapturedWriterDestination(exactLedger,exactRegistry);
        }
        internal Task CopyCapturedAssociationsAsync(ProfileExportAssetLedger.SourceReceiver mailbox,
            ProfileExportAssetLedger.SourceReceiver photos, CancellationToken token, bool copyCapturedNamespace = false,
            string? historicalEpisode = null) => StartOneShot(ref associationCopy, async frame =>
        {
            owner.RequireSourceRead();
            if (!prepared || replayIndex != indexCount || firstBody is not null || firstRetirement is not null ||
                owner.RequireCompletedSourceSection().ReadState != ProfileLogicalSqlReadState.Complete) throw ProfileSqlOwnership();
            var actual = ActualSpool.RunRetainedUseAsync(async () =>
            {
                if (copyCapturedNamespace)
                {
                    copiedWriterReceiver=mailbox; // Exact private destination retained through the later same-Store phase.
                    if (aliasPrefix is null || aliasPrefix.Length != 67) throw ProfileSqlOwnership();
                    for (var i = 0; i < 67; i++) chunk.Value[i] = checked((byte)aliasPrefix[i]);
                    frame.Child = historicalEpisode is null
                        ? mailbox.AppendCapturedSqlNamespaceAsync(photos, chunk.Value.AsMemory(0, 67), rowCount, aliasGroups, token)
                        : mailbox.AppendCapturedHistoricalSqlNamespaceAsync(photos, chunk.Value.AsMemory(0, 67), rowCount, aliasGroups, historicalEpisode, token);
                    await frame.Child.ConfigureAwait(false);
                    copiedGlobalRowBase = mailbox.CapturedSqlRowBase;
                }
                frame.Child = ActualSpool.BeginRowReadPassAsync(token); await frame.Child.ConfigureAwait(false);
                await BeginIndexAsync(frame, resolvedTape, indexCount).ConfigureAwait(false);
                long offset = 0, global = 0, aliasRead = 0;
                while (offset < rowBytes)
                {
                    token.ThrowIfCancellationRequested();
                    var row = await ReadRowAsync(frame, offset).ConfigureAwait(false); Exception? first = null;
                    try
                    {
                        if (row.GlobalRow != global) throw new ProfileSqlMalformedException();
                        var policy = ProfileTransferSqlCarrierPolicy.Specification(row.Plan.Table.Name, row.Plan.Catalog);
                        (ProfileExportAssetLedger.OccurrenceLocator Location,ProfileExportAssetLedger.OccurrenceProducer Producer)? spoolOccurrence = null, finalOccurrence = null;
                        var cleaningPosition = row.Row.CleaningRelationshipOffset + CleaningRelationshipHeaderBytes; var cleaningRead = 0;
                        for (var column = 0; column < row.Row.Cells.Length; column++)
                        {
                            var cell = row.Row.Cells[column]; long alias = 0;
                            if (IsAliasColumn(policy.Columns[column]) && cell.Kind != ProfileLogicalSqlCellKind.Null)
                            {
                                if (aliasRead >= indexCount) throw new ProfileSqlMalformedException();
                                var value = await ReadIndexAsync(frame, resolvedTape, aliasRead++).ConfigureAwait(false);
                                var family = policy.Columns[column].Disposition == ProfileTransferSqlDisposition.RemappedArchivalRelationship
                                    ? checked(100 + (int)(policy.Columns[column].RelationKind ?? throw ProfileSqlOwnership())) : 10;
                                if (value.GlobalRow != row.GlobalRow || value.RowOffset != row.Offset || value.Table != row.Plan.Table.Ordinal ||
                                    value.Column != column || value.Family != family || value.Role != 0 || value.Alias <= 0 ||
                                    value.KeyOffset != checked(row.Offset + cell.Offset) || value.KeyLength != cell.Length ||
                                    value.SecondOffset != 0 || value.SecondLength != 0 || cell.Kind != ProfileLogicalSqlCellKind.TextBytes)
                                    throw new ProfileSqlMalformedException();
                                alias = value.Alias; // Same original nonce-bound alias, never a source locator.
                            }
                            var route = -1;
                            for (var i = 0; i < assetRoutes.Length; i++)
                                if (assetRoutes[i].Table == row.Plan.Table.Name && assetRoutes[i].Column == policy.Columns[column].Name) { route = i; break; }
                            await ObserveCaptureAliasCellAsync(frame, row, column, alias, route, token).ConfigureAwait(false);
                            while (cleaningRead < row.Row.CleaningRelationshipCount)
                            {
                                var nextPosition = cleaningPosition; var nested = ReadCleaningRelationship(row,ref nextPosition);
                                if (nested.Column > column) break;
                                if (nested.Column != column || aliasRead >= indexCount) throw new ProfileSqlMalformedException();
                                var nestedIndex = await ReadIndexAsync(frame,resolvedTape,aliasRead++).ConfigureAwait(false);
                                RequireCleaningIndex(row,nested,nestedIndex);
                                await ObserveCaptureCleaningRelationshipAsync(frame,row,nested,nestedIndex.Alias,token).ConfigureAwait(false);
                                cleaningPosition = nextPosition; cleaningRead++;
                            }
                            if (route < 0) continue;
                            if (cell.Omitted || cell.Kind is not (ProfileLogicalSqlCellKind.Null or ProfileLogicalSqlCellKind.TextBytes))
                                throw new ProfileSqlMalformedException();
                            var copied = await CopyOccurrenceAsync(frame, row, column, route, alias, assetRoutes[route].Photo ? photos : mailbox, token).ConfigureAwait(false);
                            if (assetRoutes[route].Photo && historicalEpisode is null)
                                await CopyCurrentPhotoOccurrenceBindingAsync(frame, row, column, route, photos, copied, token).ConfigureAwait(false);
                            if (route is 5 or 17 or 19 or 21 or 23) spoolOccurrence = copied; if (route is 6 or 18 or 20 or 22 or 24) finalOccurrence = copied;
                        }
                        if (cleaningRead != row.Row.CleaningRelationshipCount) throw new ProfileSqlMalformedException();
                        if (row.Row.Writer is { } comparison)
                        {
                            if (!copyCapturedNamespace || spoolOccurrence is null || finalOccurrence is null) throw ProfileSqlOwnership();
                            frame.Child = mailbox.AppendCapturedWriterObservationAsync(new(row.Plan.Catalog,row.Plan.Table.Ordinal,CopiedGlobalRow(row.GlobalRow),
                                row.Row.Ordinal,spoolOccurrence.Value.Location,finalOccurrence.Value.Location,comparison.Mode,comparison.Match,comparison.Material),
                                spoolOccurrence.Value.Producer,finalOccurrence.Value.Producer,token);
                            await frame.Child.ConfigureAwait(false);
                        }
                        for (var pass = 0; pass < joins.Length; pass++)
                            if (row.Plan.Table.Name == joins[pass].ParentTable)
                            {
                                var scalars = ObserveScalars(row);
                                await ObserveCaptureParentAsync(frame, row, pass, scalars, token).ConfigureAwait(false);
                                frame.Child = mailbox.AppendCapturedParentObservationAsync(new(owner.MailboxSqlSlot, JoinFamily(pass), CopiedGlobalRow(row.GlobalRow), row.Plan.Table.Ordinal,
                                    row.Row.Ordinal, scalars.Flags, scalars.Length, scalars.D0, scalars.D1, scalars.D2, scalars.D3, scalars.State), token);
                                await frame.Child.ConfigureAwait(false); break;
                            }
                        offset = checked(offset + row.Length); global++;
                    }
                    catch (Exception error) { first = error; RecordBody(error); }
                    finally { if (ingressOccurrence is null) try { await RetireRowAsync(row).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                }
                if (offset != rowBytes || global != rowCount || aliasRead != indexCount) throw new ProfileSqlMalformedException();
                var eof = ActualSpool.ReadRowChunkAsync(rowBytes, chunk.Value.AsMemory(0, 1), token); frame.Child = eof;
                if (await eof.ConfigureAwait(false) != 0) throw new ProfileSqlMalformedException();
                // The resolved alias tape is no longer borrowed. Reuse only the
                // original two index files for these original seven passes.
                for (var pass = 0; pass < joins.Length; pass++)
                {
                    token.ThrowIfCancellationRequested();
                    await GenerateIndexesAsync(frame, pass).ConfigureAwait(false);
                    var sorted = await SortIndexesAsync(frame, ProfileExportReferenceSpool.IndexTape.First, byRow: false).ConfigureAwait(false);
                    await BeginIndexAsync(frame, sorted, indexCount).ConfigureAwait(false);
                    Index? previous = null, parent = null;
                    for (long item = 0; item < indexCount; item++)
                    {
                        token.ThrowIfCancellationRequested();
                        var value = await ReadIndexAsync(frame, sorted, item).ConfigureAwait(false);
                        if (previous is { } before && await CompareKeysAsync(frame, before, value).ConfigureAwait(false) != 0) parent = null;
                        if (value.Role == 0)
                        { if (parent is not null) throw ProfileSqlOwnership(); parent = value; }
                        else if (value.Role == 1 && parent is { } actualParent)
                        {
                            await ObserveCaptureEdgeAsync(frame, value, actualParent, pass, token).ConfigureAwait(false);
                            frame.Child = mailbox.AppendTypedParentAsync(new(JoinFamily(pass), CopiedGlobalRow(value.GlobalRow), CopiedGlobalRow(actualParent.GlobalRow)), token);
                            await frame.Child.ConfigureAwait(false);
                        }
                        else if (value.Role != 1) throw new ProfileSqlMalformedException();
                        previous = value;
                    }
                    // Original Matched/MissingHistorical diagnostics are not
                    // incremented a second time. Missing/null remain unjoined.
                }
                return true;
            }, token);
            frame.Child = actual; await actual.ConfigureAwait(false);
        });
        private static ProfileExportAssetLedger.ParentFamily JoinFamily(int pass) => pass switch
        {
            0 => ProfileExportAssetLedger.ParentFamily.Message,
            1 or 5 => ProfileExportAssetLedger.ParentFamily.HistoricalEpisode,
            2 or 3 or 4 => ProfileExportAssetLedger.ParentFamily.Publication,
            6 => ProfileExportAssetLedger.ParentFamily.Account, _ => throw ProfileSqlOwnership()
        };
        private async Task<(ProfileExportAssetLedger.OccurrenceLocator Location,ProfileExportAssetLedger.OccurrenceProducer Producer)> CopyOccurrenceAsync(Invocation frame, TapeRow row, int column, int route, long alias,
            ProfileExportAssetLedger.SourceReceiver receiver, CancellationToken token)
        {
            var cell = row.Row.Cells[column]; var photo = assetRoutes[route].Photo;
            var presence = cell.Kind == ProfileLogicalSqlCellKind.Null ? ProfileExportAssetLedger.Presence.Null :
                cell.Length == 0 ? ProfileExportAssetLedger.Presence.Empty : ProfileExportAssetLedger.Presence.Value;
            var keyEncoding = row.Plan.Encoding switch
            {
                ProfileLogicalSqlTextEncoding.Utf8 => ProfileExportAssetLedger.KeyEncoding.Utf8,
                ProfileLogicalSqlTextEncoding.Utf16LittleEndian => ProfileExportAssetLedger.KeyEncoding.Utf16LittleEndian,
                ProfileLogicalSqlTextEncoding.Utf16BigEndian => ProfileExportAssetLedger.KeyEncoding.Utf16BigEndian,
                _ => throw new ProfileSqlMalformedException()
            };
            var historical = owner.MailboxSqlSlot.Root == ProfileExportAssetLedger.RootKind.HistoricalRecovery;
            var type = historical ? photo ? ProfileExportAssetLedger.AssetType.RemovalOrHistoricalPhoto : ProfileExportAssetLedger.AssetType.HistoricalBlob : assetRoutes[route].Type;
            var occurrence = receiver.ReserveOccurrence(new(photo ? owner.PhotoSqlSlot : owner.MailboxSqlSlot, type,
                presence, presence == ProfileExportAssetLedger.Presence.Value ? keyEncoding : ProfileExportAssetLedger.KeyEncoding.None,
                CopiedGlobalRow(row.GlobalRow), column, 0, alias, cell.Length, 256));
            ingressOccurrence = occurrence; actualIngressOccurrenceClose = null; Exception? first = null; ProfileExportAssetLedger.OccurrenceLocator? known = null;
            try
            {
                frame.Child = occurrence.CreateAsync(token); await frame.Child.ConfigureAwait(false);
                for (var read = 0; read < cell.Length;)
                {
                    token.ThrowIfCancellationRequested(); var count = Math.Min(65536, cell.Length - read);
                    row.Bytes.Value.AsSpan(cell.Offset + read, count).CopyTo(chunk.Value);
                    frame.Child = occurrence.WriteKeyChunkAsync(chunk.Value.AsMemory(0, count), token);
                    await frame.Child.ConfigureAwait(false); read += count;
                }
                var tuple = chunk.Value; tuple.AsSpan(0, 256).Clear();
                (historical ? "TSAC0002"u8 : "TSAC0001"u8).CopyTo(tuple);
                BinaryPrimitives.WriteInt64LittleEndian(tuple.AsSpan(8), row.GlobalRow);
                BinaryPrimitives.WriteInt32LittleEndian(tuple.AsSpan(16), row.Plan.Catalog);
                BinaryPrimitives.WriteInt32LittleEndian(tuple.AsSpan(20), row.Plan.Table.Ordinal);
                BinaryPrimitives.WriteInt64LittleEndian(tuple.AsSpan(24), row.Row.Ordinal);
                var scalars = ObserveScalars(row);
                BinaryPrimitives.WriteUInt32LittleEndian(tuple.AsSpan(32), scalars.Flags);
                BinaryPrimitives.WriteInt32LittleEndian(tuple.AsSpan(36), scalars.State);
                BinaryPrimitives.WriteInt64LittleEndian(tuple.AsSpan(40), scalars.Length);
                BinaryPrimitives.WriteUInt64LittleEndian(tuple.AsSpan(48), scalars.D0); BinaryPrimitives.WriteUInt64LittleEndian(tuple.AsSpan(56), scalars.D1);
                BinaryPrimitives.WriteUInt64LittleEndian(tuple.AsSpan(64), scalars.D2); BinaryPrimitives.WriteUInt64LittleEndian(tuple.AsSpan(72), scalars.D3);
                tuple[83] = checked((byte)route); // Deferred seven parent slots remain zero, never rewritten.
                frame.Child = occurrence.WriteTupleChunkAsync(tuple.AsMemory(0, 256), token); await frame.Child.ConfigureAwait(false);
                var sealedTask = occurrence.SealAsync(token); frame.Child = sealedTask; known = await sealedTask.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { actualIngressOccurrenceClose ??= CloseIngressOccurrenceAsync(occurrence); frame.Child = actualIngressOccurrenceClose; await actualIngressOccurrenceClose.ConfigureAwait(false); ingressOccurrence = null; }
                catch (Exception error) { first ??= error; failedIngressOccurrence ??= occurrence; RecordRetirement(error); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return (known ?? throw ProfileSqlOwnership(),occurrence);
        }
        private static async Task CloseIngressOccurrenceAsync(ProfileExportAssetLedger.OccurrenceProducer actual) => await actual.DisposeAsync().ConfigureAwait(false);
        private readonly record struct ScalarObservation(uint Flags, long Length, ulong D0, ulong D1, ulong D2, ulong D3, int State);
        private static ScalarObservation ObserveScalars(TapeRow row)
        {
            Cell? length = null, hash = null, state = null;
            for (var i = 0; i < row.Row.Cells.Length; i++)
            {
                var name = row.Plan.Table.Columns[i].Name;
                if (name is "plaintext_length" or "size_bytes" or "observed_plaintext_length") length ??= row.Row.Cells[i];
                if (name is "sha256" or "content_hash" or "observed_sha256" or "plaintext_sha256" or "observed_content_hash") hash ??= row.Row.Cells[i];
                if (name == "state") state = row.Row.Cells[i];
            }
            uint flags; long expected = -1;
            if (length is null || length.Value.Kind == ProfileLogicalSqlCellKind.Null) flags = 2;
            else if (length.Value.Kind == ProfileLogicalSqlCellKind.Integer && length.Value.Number >= 0) { flags = 1; expected = length.Value.Number; }
            else flags = 4;
            ulong d0 = 0, d1 = 0, d2 = 0, d3 = 0;
            if (hash is null || hash.Value.Kind == ProfileLogicalSqlCellKind.Null) flags |= 16;
            else if (TryObservedDigest(row, hash.Value, out d0, out d1, out d2, out d3)) flags |= 8;
            else flags |= 32;
            var inert = 0;
            if (state is null || state.Value.Kind == ProfileLogicalSqlCellKind.Null) flags |= 128;
            else if (state.Value.Kind == ProfileLogicalSqlCellKind.Integer && state.Value.Number is >= int.MinValue and <= int.MaxValue)
            { flags |= 64; inert = (int)state.Value.Number; }
            else if (TryObservedTextState(row, state.Value, out inert)) flags |= 64;
            else flags |= 256;
            return new(flags, expected, d0, d1, d2, d3, inert);
        }
        // Stable inert TEXT codes in the existing scalar: Planned1, Committed2,
        // Held3, Capturing4, Sealed5, Pending6, PendingVerification7. The exact
        // source table supplies the TEXT domain; integer states remain unchanged.
        // These observations never resume publication, cleanup or content access.
        private static bool TryObservedTextState(TapeRow row, Cell cell, out int inert)
        {
            inert = 0;
            if (cell.Kind != ProfileLogicalSqlCellKind.TextBytes) return false;
            inert = row.Plan.Table.Name switch
            {
                "draft_publications" or "provider_content_publications" =>
                    ObservedStateEquals(row, cell, "Planned"u8) ? 1 :
                    ObservedStateEquals(row, cell, "Committed"u8) ? 2 :
                    ObservedStateEquals(row, cell, "Held"u8) ? 3 : 0,
                "generic_blob_publications" =>
                    ObservedStateEquals(row, cell, "Capturing"u8) ? 4 :
                    ObservedStateEquals(row, cell, "Sealed"u8) ? 5 :
                    ObservedStateEquals(row, cell, "Committed"u8) ? 2 :
                    ObservedStateEquals(row, cell, "Held"u8) ? 3 : 0,
                "restore_import_quarantine_items" or "restore_import_quarantine_items_v8" or "restore_import_quarantine_items_v9" or "restore_import_quarantine_items_v10" => ObservedStateEquals(row, cell, "Committed"u8) ? 2 :
                    ObservedStateEquals(row, cell, "Planned"u8) ? 4 : 0,
                "local_import_blob_publications" =>
                    ObservedStateEquals(row, cell, "Pending"u8) ? 6 :
                    ObservedStateEquals(row, cell, "Committed"u8) ? 2 : 0,
                "deferred_blob_deletion_candidates" =>
                    ObservedStateEquals(row, cell, "PendingVerification"u8) ? 7 : 0,
                _ => 0
            };
            return inert != 0;
        }
        private static bool ObservedStateEquals(TapeRow row, Cell cell, ReadOnlySpan<byte> ascii)
        {
            var width = row.Plan.Encoding switch
            {
                ProfileLogicalSqlTextEncoding.Utf8 => 1,
                ProfileLogicalSqlTextEncoding.Utf16LittleEndian or ProfileLogicalSqlTextEncoding.Utf16BigEndian => 2,
                _ => 0
            };
            if (width == 0 || cell.Length != checked(ascii.Length * width)) return false;
            var actual = row.Bytes.Value.AsSpan(cell.Offset, cell.Length);
            // At most19 ASCII characters/38 retained source bytes, no decoder,
            // string allocation or caller buffer; the same actual row owns them.
            for (var i = 0; i < ascii.Length; i++)
            {
                var code = width == 1 ? actual[i] : row.Plan.Encoding == ProfileLogicalSqlTextEncoding.Utf16LittleEndian ?
                    BinaryPrimitives.ReadUInt16LittleEndian(actual.Slice(i * 2, 2)) :
                    BinaryPrimitives.ReadUInt16BigEndian(actual.Slice(i * 2, 2));
                if (code != ascii[i]) return false;
            }
            return true;
        }
        private static bool TryObservedDigest(TapeRow row, Cell cell, out ulong d0, out ulong d1, out ulong d2, out ulong d3)
        {
            d0 = d1 = d2 = d3 = 0;
            if (cell.Kind != ProfileLogicalSqlCellKind.TextBytes) return false;
            var width = row.Plan.Encoding == ProfileLogicalSqlTextEncoding.Utf8 ? 1 : 2;
            if (cell.Length != 64 * width) return false;
            Span<ulong> words = stackalloc ulong[4]; words.Clear();
            var bytes = row.Bytes.Value.AsSpan(cell.Offset, cell.Length);
            for (var i = 0; i < 64; i++)
            {
                var c = width == 1 ? bytes[i] : row.Plan.Encoding == ProfileLogicalSqlTextEncoding.Utf16LittleEndian ?
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(i * 2, 2)) : BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(i * 2, 2));
                var digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
                if (digit < 0) return false;
                words[i / 16] |= (ulong)digit << (((i % 16) / 2) * 8 + (i % 2 == 0 ? 4 : 0));
            }
            d0 = words[0]; d1 = words[1]; d2 = words[2]; d3 = words[3]; return true;
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrent(); owner.RequireRegisteredOwner();
            TaskCompletionSource admitted, start; Task actual;
            lock (gate)
            {
                if (close is not null) return new(close);
                var joined = active?.Actual;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = CloseActualAsync(start.Task, admitted, joined); close = admitted.Task; closing = true; closeProducer = actual;
            }
            start.TrySetResult(); return new(close);
        }
        private Task? closeProducer, actualSpoolClose, actualPhysicalClose;
        private async Task CloseActualAsync(Task start, TaskCompletionSource completion, Task? joined)
        {
            try
            {
                await start.ConfigureAwait(false);
                if (joined is not null) try { await joined.ConfigureAwait(false); } catch (Exception error) { RecordBody(error); }
                if (currentPhotoSourceContext is { } actualPhotoContext)
                    await actualPhotoContext.DisposeAsync().ConfigureAwait(false);
                // The actual private tape producers/borrowers retire before any
                // ledger data. A cached scratch B preserves every exact field.
                if (spool is not null)
                { actualSpoolClose ??= CloseSpoolActualAsync(spool); await actualSpoolClose.ConfigureAwait(false); }
                if (activeReplayPage is { } page) await RetireReplayPageAsync(page).ConfigureAwait(false);
                actualPhysicalClose ??= ClosePhysicalActualAsync(); await actualPhysicalClose.ConfigureAwait(false);
                Exception? retirement; lock (gate) retirement = firstRetirement;
                if (retirement is not null) throw retirement;
                activeRow = null; activePage = null; activeProjection = null; completion.TrySetResult();
            }
            catch (Exception error) { RecordRetirement(error); completion.TrySetException(error); }
        }
        private static async Task CloseReplayTemporaryAsync(ProfileTransferQueuedProjection actual) =>
            await actual.CaptureTemporaryRetirement.DisposeAsync().ConfigureAwait(false);
        private static async Task CloseSpoolActualAsync(ProfileExportReferenceSpool actual) => await actual.DisposeAsync().ConfigureAwait(false);
        private async Task ClosePhysicalActualAsync() => await physical.DisposeAsync().ConfigureAwait(false);
    }
}
