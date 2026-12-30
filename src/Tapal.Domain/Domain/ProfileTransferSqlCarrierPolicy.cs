using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Closed data policy only. The real Data page owner and future global
/// assembler must bind this at an actual retained source callback. A dictionary,
/// schema hash, archive reference or DTO cannot establish capture/publication.</summary>
public static class ProfileTransferSqlCarrierPolicy
{
    private static readonly UTF8Encoding Utf8 = new(false,true);
    // Append-only wire identities. The first88 equal the original Data roster
    // in both name and order; catalogue selection never renumbers these IDs.
    public const int LegacyCaptureKnownTableCount = 88;
    public const int Tpca5KnownTableCount = 100;
    public const int Tpca6KnownTableCount = 102;
    public const int Tpca7KnownTableCount = 104;
    public const int Tpca8KnownTableCount = 106;
    public const int Tpca9KnownTableCount = 108;
    public const int Tpca10KnownTableCount = 110;
    public const int Tpca11KnownTableCount = 112;
    public const int Tpca14KnownTableCount = 116;
    public const int FilesSearchSourceCatalog = 110;
    public const int FilesSearchKnownTableCount = 123;
    public const int HistoricalHeadersSourceCatalog = 111;
    public const int ReplyWatchSourceCatalog = 112;
    public const int SpecialFolderPolicySourceCatalog = 113;
    public const int GraphClaimInstancesSourceCatalog = 114;
    public const int MimeImportanceSourceCatalog = 115;
    public const int HistoricalHeadersKnownTableCount = 129;
    public const int MailSubscriptionSourceCatalog = MailSubscriptionCatalogueStorageFormat.MinimumCatalog;
    public const int MailSubscriptionKnownTableCount = 130;
    public const int MailSubscriptionUserMarkSourceCatalog = MailSubscriptionCatalogueStorageFormat.UserMarkMinimumCatalog;
    public const int MailFutureRoutingSourceCatalog = 118;
    public const int FutureRuleExecutionSourceCatalog = 119;
    // Exact data-shape selection; neither frame nor catalog grants a source.
    public static bool UsesSqlArchiveSchema6(int? catalog) =>
        catalog is GraphClaimInstancesSourceCatalog or MimeImportanceSourceCatalog or MailSubscriptionSourceCatalog or MailSubscriptionUserMarkSourceCatalog or MailFutureRoutingSourceCatalog or FutureRuleExecutionSourceCatalog;
    public static int CaptureKnownTableCount => Registry.Length;
    public static bool IsSupportedSourceCatalog(int catalog) => StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog) || MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) || MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) || MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(catalog) || catalog is 94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or FilesSearchSourceCatalog or HistoricalHeadersSourceCatalog or ReplyWatchSourceCatalog or SpecialFolderPolicySourceCatalog or GraphClaimInstancesSourceCatalog or MimeImportanceSourceCatalog or MailSubscriptionSourceCatalog or MailSubscriptionUserMarkSourceCatalog or MailFutureRoutingSourceCatalog or FutureRuleExecutionSourceCatalog;
    public static bool IsSelectedTable(string name, int catalog) => IsSupportedSourceCatalog(catalog) &&
        Specification(name, catalog).MinimumCatalog <= catalog &&
        !(((StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog) || MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) || MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) || MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(catalog) || catalog is FilesSearchSourceCatalog or HistoricalHeadersSourceCatalog or ReplyWatchSourceCatalog or SpecialFolderPolicySourceCatalog or GraphClaimInstancesSourceCatalog or MimeImportanceSourceCatalog or MailSubscriptionSourceCatalog or MailSubscriptionUserMarkSourceCatalog or MailFutureRoutingSourceCatalog or FutureRuleExecutionSourceCatalog)) && name == "attachments_fts");
    public static ushort CaptureKnownTableId(string name)
    {
        for (var index = 0; index < Registry.Length; index++)
            if (Registry[index].Name == name) return checked((ushort)index);
        throw Invalid();
    }
    public static int CaptureKnownTableCountForSchema(int schema) => StopRetentionAndVcardOriginFormat.IsCapture(schema) ?
        StopRetentionAndVcardOriginFormat.KnownTableCount : MailSubscriptionCurrentActionsFormat.IsCapture(schema) ?
        MailCleaningCohortStorageFormat.KnownTableCount : MailCleaningCohortStorageFormat.IsCapture(schema) ?
        MailCleaningCohortStorageFormat.KnownTableCount : ProfileTransferCaptureArchiveCodec.HasMailFutureRoutingCatalogSyntax(schema) ?
        MailFutureRoutingLedgerStorageFormat.KnownTableCount : ProfileTransferCaptureArchiveCodec.HasMailSubscriptionUserMarkCatalogSyntax(schema) ?
        MailSubscriptionKnownTableCount : ProfileTransferCaptureArchiveCodec.HasMailSubscriptionCatalogSyntax(schema) ?
        MailSubscriptionKnownTableCount : ProfileTransferCaptureArchiveCodec.HasGraphClaimInstancesCatalogSyntax(schema) || ProfileTransferCaptureArchiveCodec.HasSpecialFolderPolicyCatalogSyntax(schema) || ProfileTransferCaptureArchiveCodec.HasReplyWatchCatalogSyntax(schema) || ProfileTransferCaptureArchiveCodec.HasHistoricalHeadersCatalogSyntax(schema) ?
        HistoricalHeadersKnownTableCount : ProfileTransferCaptureArchiveCodec.HasFilesSearchCatalogSyntax(schema) ?
        FilesSearchKnownTableCount : ProfileTransferCaptureArchiveCodec.InheritedSyntaxSchema(schema) switch
    {
        1 or 2 or 3 or 4 => LegacyCaptureKnownTableCount,
        5 => Tpca5KnownTableCount,
        6 => Tpca6KnownTableCount,
        7 => Tpca7KnownTableCount,
        8 => Tpca8KnownTableCount,
        9 => Tpca9KnownTableCount,
        10 => Tpca10KnownTableCount,
        11 => Tpca11KnownTableCount,
        12 => Tpca11KnownTableCount,
        13 => Tpca11KnownTableCount,
        14 or 15 or 16 => Tpca14KnownTableCount,
        _ => throw Invalid()
    };
    public static ProfileTransferCapturePeerKind? CapturedPeerKind(string table) => table switch
    {
        "peer_chat_store_identity" => ProfileTransferCapturePeerKind.Store,
        "peer_chat_accounts" => ProfileTransferCapturePeerKind.Account,
        "peer_chat_conversations" => ProfileTransferCapturePeerKind.Conversation,
        "peer_chat_messages" => ProfileTransferCapturePeerKind.Message,
        _ => null
    };
    public static ProfileTransferSqlTablePolicy Specification(string name) =>
        Registry.SingleOrDefault(x => x.Name == name) ?? throw Invalid();
    // The genuine capture KnownTableId names the unfiltered compiled roster,
    // while SourceTableOrdinal names its catalog-selected prefix. Pure closed
    // data lookup only; neither coordinate issues source or restore authority.
    public static (int SourceTableOrdinal, int SelectedTableCount, ProfileTransferSqlTablePolicy Policy)
        SelectCapturedTable(ushort knownTableId, int sourceCatalog)
    {
        if (!IsSupportedSourceCatalog(sourceCatalog) || knownTableId >= Registry.Length) throw Invalid();
        var selected = Specification(Registry[knownTableId].Name, sourceCatalog);
        if (!IsSelectedTable(selected.Name, sourceCatalog)) throw Invalid();
        var ordinal = 0; var count = 0;
        for (var index = 0; index < Registry.Length; index++)
            if (IsSelectedTable(Registry[index].Name, sourceCatalog))
            { if (index < knownTableId) ordinal++; count++; }
        return (ordinal, count, selected);
    }
    // Original catalog98+ captures append table families to the stable known
    // roster. This is pure exact metadata admission, never source authority.
    public static void RequireCapturedSectionTable(ProfileLogicalSqlTable table, int sourceCatalog,
        int ordinal, int observedTableCount, bool complete)
    {
        var selected = SelectCapturedTable(CaptureKnownTableId(table.Name), sourceCatalog);
        if (selected.SourceTableOrdinal != ordinal || (complete && observedTableCount != selected.SelectedTableCount))
            throw Invalid();
        RequireShape(table, sourceCatalog);
    }
    // Pure exact catalog/schema selection. Neither the version nor the hash
    // issues a source read, writer, key, asset, or restored effect.
    public static ProfileTransferSqlTablePolicy Specification(string name, int sourceCatalog) =>
        StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog) ? StopRetentionAndVcardOriginPolicies.SingleOrDefault(value => value.Name == name) ??
            Specification(name, MailSubscriptionCurrentActionsFormat.SourceCatalog) :
        MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) ? CurrentSubscriptionActionPolicies.SingleOrDefault(value => value.Name == name) ??
            Specification(name, MailCleaningCohortStorageFormat.SourceCatalog) :
        MailCleaningCohortStorageFormat.IsSourceCatalog(sourceCatalog) ? FrozenCleaningReceiptPolicies.SingleOrDefault(value => value.Name == name) ??
            Specification(name, MimeCleaningProtectionEvidenceFormat.SourceCatalog) :
        MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(sourceCatalog) ? CleaningProtectionPolicies.SingleOrDefault(value=>value.Name==name) ??
            Specification(name,FutureRuleExecutionSourceCatalog) :
        sourceCatalog==FutureRuleExecutionSourceCatalog ? FutureExecutionPolicies.SingleOrDefault(value=>value.Name==name) ??
            Specification(name,MailFutureRoutingSourceCatalog) :
        sourceCatalog == MailFutureRoutingSourceCatalog ? FutureReceiptPolicies.SingleOrDefault(value => value.Name == name) ??
            (name == "rule_original_preview_captures" ? FuturePreviewPolicy : name is MailFutureRoutingLedgerStorageFormat.ActivationTable or MailFutureRoutingLedgerStorageFormat.WorkTable
                ? Specification(name) : Specification(name,MailSubscriptionUserMarkSourceCatalog)) :
        sourceCatalog == MailSubscriptionUserMarkSourceCatalog ? UserMarkReceiptPolicies.SingleOrDefault(value => value.Name == name) ??
            (name == MailSubscriptionCatalogueStorageFormat.TableName ? UserMarkCataloguePolicy : Specification(name, MailSubscriptionSourceCatalog)) :
        sourceCatalog == MailSubscriptionSourceCatalog ? MailSubscriptionReceiptPolicies.SingleOrDefault(value => value.Name == name) ??
            (name == MailSubscriptionCatalogueStorageFormat.TableName ? Specification(name) : Specification(name, MimeImportanceSourceCatalog)) :
        sourceCatalog == MimeImportanceSourceCatalog ? ImportanceReceiptPolicies.SingleOrDefault(value => value.Name == name) ??
            (name == "messages" ? ImportanceMessagesPolicy : name == "provider_content_publications" ? ImportancePublicationPolicy :
                Specification(name, GraphClaimInstancesSourceCatalog)) :
        sourceCatalog == GraphClaimInstancesSourceCatalog ? GraphClaimReceiptPolicies.SingleOrDefault(value => value.Name == name) ??
            (name == "graph_contact_link_claims" ? GraphClaimInstancesPolicy : Specification(name, SpecialFolderPolicySourceCatalog)) :
        sourceCatalog == SpecialFolderPolicySourceCatalog ? SpecialFolderPolicyReceiptPolicies.SingleOrDefault(value => value.Name == name) ??
            (name == "accounts" ? SpecialFolderAccountsPolicy :
                name == "provider_content_publications" ? ReplyWatchPublicationPolicy :
                WriterRegistry.SingleOrDefault(value => value.Name == name) ?? Specification(name)) :
        sourceCatalog == ReplyWatchSourceCatalog ? ReplyWatchReceiptPolicies.SingleOrDefault(value => value.Name == name) ??
            (name == "provider_content_publications" ? ReplyWatchPublicationPolicy :
                WriterRegistry.SingleOrDefault(value => value.Name == name) ?? Specification(name)) :
        sourceCatalog >= 97 ? WriterRegistry.SingleOrDefault(value => value.Name == name) ?? Specification(name) : Specification(name);
    public static ProfileTransferSqlTablePolicy Specification(string name, string sourceSchemaSha256)
    {
        var old = Specification(name);
        if (old.SchemaSha256 == sourceSchemaSha256) return old;
        // Current118 may deliberately retain a byte-identical old table
        // (quarantine). Select that exact same shape once, never duplicate
        // candidates in the original historical SingleOrDefault chain.
        var future = StopRetentionAndVcardOriginPolicies.Concat(CurrentSubscriptionActionPolicies).Concat(FrozenCleaningReceiptPolicies).Concat(CleaningProtectionPolicies).Concat(FutureExecutionPolicies).Concat(FutureReceiptPolicies).Append(FuturePreviewPolicy).FirstOrDefault(value => value.Name==name && value.SchemaSha256==sourceSchemaSha256);
        if(future is not null) return future;
        var successor = UserMarkReceiptPolicies.Append(UserMarkCataloguePolicy).Concat(MailSubscriptionReceiptPolicies).Concat(ImportanceReceiptPolicies).Append(ImportanceMessagesPolicy).Append(ImportancePublicationPolicy).Concat(GraphClaimReceiptPolicies).Append(GraphClaimInstancesPolicy).Concat(SpecialFolderPolicyReceiptPolicies).Append(SpecialFolderAccountsPolicy).Concat(ReplyWatchReceiptPolicies).SingleOrDefault(value => value.Name == name && value.SchemaSha256 == sourceSchemaSha256);
        if (successor is not null) return successor;
        if (name == ReplyWatchPublicationPolicy.Name && sourceSchemaSha256 == ReplyWatchPublicationPolicy.SchemaSha256)
            return ReplyWatchPublicationPolicy;
        return WriterRegistry.SingleOrDefault(value => value.Name == name && value.SchemaSha256 == sourceSchemaSha256) ?? throw Invalid();
    }
    /// <summary>Closed current-capture relationship layout only. The names are
    /// compiled source-column names, never sorted queued Content positions.
    /// No returned scalar issues a source, alias, row or target capability.</summary>
    public static (ProfileTransferCaptureParentFamily Family, int Role, string? Key, string? SecondKey)
        CapturedParentRole(int pass, string table)
    {
        (ProfileTransferCaptureParentFamily Family, string Table, string Key, string? Second) parent = pass switch
        {
            0 => (ProfileTransferCaptureParentFamily.Message, "messages", "id", null),
            1 => (ProfileTransferCaptureParentFamily.HistoricalEpisode, "provider_content_previous_messages", "id", "fetch_token"),
            2 => (ProfileTransferCaptureParentFamily.Publication, "draft_publications", "operation_id", null),
            3 => (ProfileTransferCaptureParentFamily.Publication, "generic_blob_publication_plans", "operation_id", null),
            4 => (ProfileTransferCaptureParentFamily.Publication, "provider_content_publications", "fetch_token", null),
            5 => (ProfileTransferCaptureParentFamily.HistoricalEpisode, "local_import_message_creations", "creation_token", "message_id"),
            6 => (ProfileTransferCaptureParentFamily.Account, "accounts", "id", null),
            _ => throw Invalid()
        };
        if (table == parent.Table) return (parent.Family, 0, parent.Key, parent.Second);
        (string? Key, string? Second) child = (pass, table) switch
        {
            (0, "attachments" or "mime_parts" or "deferred_blob_deletion_candidates" or "generic_blob_retirement_observations") => ("message_id", null),
            (1, "provider_content_previous_attachments" or "provider_content_previous_parts") => ("message_id", "fetch_token"),
            (2, "draft_publication_blobs") => ("operation_id", null),
            (3, "generic_blob_publications") => ("operation_id", null),
            (4, "provider_content_publication_blobs" or "provider_content_previous_messages") => ("fetch_token", null),
            (5, "local_import_blob_publications") => ("creation_token", "message_id"),
            (6, "messages" or "local_import_message_creations" or "generic_blob_publications" or
                "deferred_blob_deletion_candidates" or "generic_blob_retirement_observations" or "account_removal_photo_pointer_entries") => ("account_id", null),
            _ => (null, null)
        };
        return (parent.Family, child.Key is null ? -1 : 1, child.Key, child.Second);
    }
    public static ProfileTransferAssetRootKind? CapturedAssetRoot(string table, string column) => (table, column) switch
    {
        ("account_removal_photo_pointer_entries", "raw_photo_uri") or ("contacts", "photo_uri") => ProfileTransferAssetRootKind.ContactPhotoCache,
        ("attachments", "storage_key") or ("deferred_blob_deletion_candidates", "storage_key") or
        ("draft_publication_blobs", "storage_key") or ("generic_blob_publications", "spool_storage_key" or "final_storage_key") or
        ("generic_blob_retirement_observations", "storage_key") or ("local_import_blob_publications", "storage_key") or
        ("local_import_message_creations", "raw_storage_key") or ("messages", "raw_mime_storage_key") or
        ("mime_parts", "storage_key") or ("provider_content_previous_attachments", "storage_key") or
        ("provider_content_previous_messages", "raw_mime_storage_key" or "creation_raw_storage_key") or
        ("provider_content_previous_parts", "storage_key") or ("provider_content_publication_blobs", "storage_key") or
        ("restore_import_quarantine_items", "storage_key" or "spool_storage_key") => ProfileTransferAssetRootKind.ManagedMailboxBlob,
        _ => null
    };
    public static bool CapturedAssetTypeMatches(string table, string column, ProfileTransferAssetType actualType) => (table, column) switch
    {
        ("contacts", "photo_uri") => actualType == ProfileTransferAssetType.PhotoImage,
        ("account_removal_photo_pointer_entries", "raw_photo_uri") => actualType == ProfileTransferAssetType.RemovalOrHistoricalPhoto,
        ("attachments", "storage_key") or ("draft_publication_blobs", "storage_key") or
        ("mime_parts", "storage_key") or ("provider_content_previous_attachments", "storage_key") or
        ("provider_content_previous_parts", "storage_key") => actualType == ProfileTransferAssetType.Attachment,
        ("local_import_message_creations", "raw_storage_key") or ("messages", "raw_mime_storage_key") or
        ("provider_content_previous_messages", "raw_mime_storage_key" or "creation_raw_storage_key") => actualType == ProfileTransferAssetType.RawMime,
        ("deferred_blob_deletion_candidates", "storage_key") or ("generic_blob_retirement_observations", "storage_key") or
        ("local_import_blob_publications", "storage_key") or ("provider_content_publication_blobs", "storage_key") or
        ("generic_blob_publications", "spool_storage_key" or "final_storage_key") =>
            actualType is ProfileTransferAssetType.RawMime or ProfileTransferAssetType.Attachment,
        ("restore_import_quarantine_items", "storage_key" or "spool_storage_key") => actualType == ProfileTransferAssetType.Attachment,
        _ => false
    };
    public static void RequireShape(ProfileLogicalSqlTable table, int sourceCatalog)
    {
        var expected = Specification(table.Name,sourceCatalog);
        if (!IsSelectedTable(expected.Name, sourceCatalog) || table.SchemaSha256 != expected.SchemaSha256 ||
            table.HasSourceRowId != expected.HasSourceRowId ||
            table.Classification != (expected.Derived ? ProfileLogicalSqlTableClass.DerivedCountOnly : ProfileLogicalSqlTableClass.Persisted) ||
            table.Columns.Count != expected.Columns.Count) throw Invalid();
        for (var index = 0; index < table.Columns.Count; index++)
        {
            var a = table.Columns[index]; var b = expected.Columns[index];
            if (a.Name != b.Name || a.DeclaredType != b.DeclaredType || a.PrimaryKeyOrder != b.PrimaryKeyOrder ||
                a.ReferenceKind != b.ReferenceKind || a.ReferencedTable != b.ReferencedTable) throw Invalid();
        }
    }
    public static ProfileTransferSqlValue ProjectCell(ProfileTransferQueuedProjection actualMemoryOwner,
        ProfileTransferSqlColumnPolicy column, ProfileLogicalSqlCellKind kind, long numberBits,
        string? observedText, ProfileTransferSqlPresence presence, string sourceTableName, long sourceRowOrdinal,
        IReadOnlyDictionary<ProfileTransferSqlRelationshipKey,string>? archivalRelationships,
        IReadOnlyDictionary<string,string>? assetReferences, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var action = column.Disposition;
        if (action is ProfileTransferSqlDisposition.ExistingQueuedPolicy or ProfileTransferSqlDisposition.ExistingActualRulesProjection or
            ProfileTransferSqlDisposition.DerivedCountObservationOnly) throw Held();
        if (action is ProfileTransferSqlDisposition.AuthorityDetailsOmitted or ProfileTransferSqlDisposition.DiagnosticDetailsOmitted or
            ProfileTransferSqlDisposition.PrivatePathDetailsOmitted)
            return new(ProfileTransferSqlValueKind.DetailsOmitted,0,null,presence,action);
        if (kind == ProfileLogicalSqlCellKind.Null) return new(ProfileTransferSqlValueKind.Null,0,null,ProfileTransferSqlPresence.Null,action);
        if (action == ProfileTransferSqlDisposition.InertCleaningBatchDocument)
            throw Held(); // Actual same-row phase and genuine nested aliases are required; no raw BLOB fallback.
        if (action == ProfileTransferSqlDisposition.RemappedArchivalRelationship)
        {
            if (kind != ProfileLogicalSqlCellKind.TextBytes || observedText is null || column.RelationKind is not { } relation ||
                string.IsNullOrEmpty(sourceTableName) || sourceRowOrdinal < 0 || archivalRelationships is null ||
                !archivalRelationships.TryGetValue(new(relation,observedText,sourceTableName,sourceRowOrdinal,column.Name),out var reference)) throw Held();
            RequireReference(reference);
            if (reference == observedText) throw Held(); // No renamed raw source episode identity.
            return new(ProfileTransferSqlValueKind.ArchivalRelationship,0,reference,presence,action,relation);
        }
        if (action is ProfileTransferSqlDisposition.AssembledAssetReference or ProfileTransferSqlDisposition.ClassifiedPhotoReference)
        {
            if (kind != ProfileLogicalSqlCellKind.TextBytes || observedText is null || assetReferences is null ||
                !assetReferences.TryGetValue(observedText,out var reference)) throw Held();
            RequireReference(reference);
            if (reference == observedText) throw Held(); // No raw storage key/private URI fallback.
            return new(ProfileTransferSqlValueKind.AssetReference,0,reference,presence,action);
        }
        if (action is ProfileTransferSqlDisposition.ClosedStringListJson or ProfileTransferSqlDisposition.ClosedInt32ListJson or
            ProfileTransferSqlDisposition.ClosedCalendarTemporalJson)
        {
            if (kind != ProfileLogicalSqlCellKind.TextBytes || observedText is null) throw Invalid();
            ValidateClosedJson(actualMemoryOwner,observedText,action,token);
            var outputKind = action switch
            {
                ProfileTransferSqlDisposition.ClosedStringListJson => ProfileTransferSqlValueKind.ClosedStringListJson,
                ProfileTransferSqlDisposition.ClosedInt32ListJson => ProfileTransferSqlValueKind.ClosedInt32ListJson,
                _ => ProfileTransferSqlValueKind.ClosedCalendarTemporalJson
            };
            return new(outputKind,0,observedText,presence,action); // Fully validated closed text, never opaque JSON fallback.
        }
        return kind switch
        {
            ProfileLogicalSqlCellKind.Integer => new(ProfileTransferSqlValueKind.Integer,numberBits,null,presence,action),
            ProfileLogicalSqlCellKind.Real when action == ProfileTransferSqlDisposition.SequenceHistoricalScalar &&
                double.IsFinite(BitConverter.Int64BitsToDouble(numberBits)) => new(ProfileTransferSqlValueKind.RealBits,numberBits,null,presence,action),
            ProfileLogicalSqlCellKind.TextBytes when observedText is not null => new(ProfileTransferSqlValueKind.Text,0,observedText,presence,action),
            _ => throw Invalid()
        };
    }
    /// <summary>Pure closed archive-value validation under the actual caller's
    /// memory producer. It cannot confirm a source, mapping issuer, stage or
    /// target writer. Closed JSON is parsed again; SQL121 nested node bytes are inspected without model factories. Semantic cohort validation belongs to the actual funded source/input/target owners; DTO labels are not proof.</summary>
    public static void ValidateArchiveValue(ProfileTransferQueuedProjection actualMemoryOwner,
        ProfileTransferSqlColumnPolicy exactColumn,ProfileTransferSqlValue value,CancellationToken token,
        int sourceCatalog=MailCleaningCohortStorageFormat.SourceCatalog,int rowActionFormat=1)
    {
        ArgumentNullException.ThrowIfNull(actualMemoryOwner); ArgumentNullException.ThrowIfNull(exactColumn);
        ArgumentNullException.ThrowIfNull(value); token.ThrowIfCancellationRequested();
        if (!Registry.Concat(WriterRegistry).Concat(StopRetentionAndVcardOriginPolicies).Concat(CurrentSubscriptionActionPolicies).Concat(FrozenCleaningReceiptPolicies).Concat(CleaningProtectionPolicies).Concat(FutureExecutionPolicies).Concat(FutureReceiptPolicies).Append(FuturePreviewPolicy).Append(UserMarkCataloguePolicy).Concat(UserMarkReceiptPolicies).Concat(MailSubscriptionReceiptPolicies).Append(ImportanceMessagesPolicy).Append(ImportancePublicationPolicy).Concat(ImportanceReceiptPolicies).Append(GraphClaimInstancesPolicy).Concat(GraphClaimReceiptPolicies).Append(ReplyWatchPublicationPolicy).Concat(ReplyWatchReceiptPolicies).Append(SpecialFolderAccountsPolicy).Concat(SpecialFolderPolicyReceiptPolicies).Any(table => table.Columns.Any(column => ReferenceEquals(column,exactColumn))) ||
            value.Disposition != exactColumn.Disposition || !Enum.IsDefined(value.Presence)) throw Invalid();
        var action = exactColumn.Disposition;
        if (action == ProfileTransferSqlDisposition.InertCleaningBatchDocument && value.Kind != ProfileTransferSqlValueKind.Null)
        {
            if (exactColumn.DeclaredType != "blob" || value.Kind != ProfileTransferSqlValueKind.Blob || value.NumberBits != 0 ||
                value.Text is not null || value.RelationKind is not null || value.Presence != ProfileTransferSqlPresence.Present) throw Invalid();
            _ = ProfileTransferDocumentArchiveCodec.InspectCleaningSqlPortableValue(exactColumn.Name, value.Bytes.Span, token,
                sourceCatalog:sourceCatalog,rowActionFormat:rowActionFormat);
            // Representation only: no unfunded nested graph at generic row
            // Decode/Measure. Actual source/input/target owners separately fund
            // and validate the exact semantic model before emission/acceptance.
            return;
        }
        if (!value.Bytes.IsEmpty) throw Invalid();
        if (action is ProfileTransferSqlDisposition.ExistingQueuedPolicy or ProfileTransferSqlDisposition.ExistingActualRulesProjection or
            ProfileTransferSqlDisposition.DerivedCountObservationOnly) throw Held();
        if (action is ProfileTransferSqlDisposition.AuthorityDetailsOmitted or ProfileTransferSqlDisposition.DiagnosticDetailsOmitted or
            ProfileTransferSqlDisposition.PrivatePathDetailsOmitted)
        {
            if (value.Kind != ProfileTransferSqlValueKind.DetailsOmitted || value.NumberBits != 0 || value.Text is not null ||
                value.RelationKind is not null || value.Presence == ProfileTransferSqlPresence.Empty && exactColumn.DeclaredType != "text") throw Invalid();
            return;
        }
        if (value.Kind == ProfileTransferSqlValueKind.Null)
        {
            if (value.NumberBits != 0 || value.Text is not null || value.RelationKind is not null || value.Presence != ProfileTransferSqlPresence.Null) throw Invalid();
            return;
        }
        if (value.Presence == ProfileTransferSqlPresence.Null) throw Invalid();
        if (action == ProfileTransferSqlDisposition.RemappedArchivalRelationship)
        {
            if (value.Kind != ProfileTransferSqlValueKind.ArchivalRelationship || value.NumberBits != 0 ||
                value.RelationKind != exactColumn.RelationKind || value.RelationKind is null) throw Invalid();
            RequireReference(value.Text); return; // Fresh issuance remains the genuine assembler's obligation.
        }
        if (action is ProfileTransferSqlDisposition.AssembledAssetReference or ProfileTransferSqlDisposition.ClassifiedPhotoReference)
        {
            if (value.Kind != ProfileTransferSqlValueKind.AssetReference || value.NumberBits != 0 || value.RelationKind is not null) throw Invalid();
            RequireReference(value.Text); return; // Actual asset union and ownership remain outside pure data validation.
        }
        if (value.RelationKind is not null) throw Invalid();
        if (action is ProfileTransferSqlDisposition.ClosedStringListJson or ProfileTransferSqlDisposition.ClosedInt32ListJson or
            ProfileTransferSqlDisposition.ClosedCalendarTemporalJson)
        {
            var expected = action switch
            {
                ProfileTransferSqlDisposition.ClosedStringListJson => ProfileTransferSqlValueKind.ClosedStringListJson,
                ProfileTransferSqlDisposition.ClosedInt32ListJson => ProfileTransferSqlValueKind.ClosedInt32ListJson,
                _ => ProfileTransferSqlValueKind.ClosedCalendarTemporalJson
            };
            if (value.Kind != expected || value.NumberBits != 0 || value.Text is null ||
                value.Presence != (value.Text.Length == 0 ? ProfileTransferSqlPresence.Empty : ProfileTransferSqlPresence.Present)) throw Invalid();
            ValidateClosedJson(actualMemoryOwner,value.Text,action,token); return;
        }
        if (value.Kind == ProfileTransferSqlValueKind.Integer && (exactColumn.DeclaredType == "integer" ||
            action == ProfileTransferSqlDisposition.SequenceHistoricalScalar))
        {
            if (value.Text is not null || value.Presence != ProfileTransferSqlPresence.Present) throw Invalid(); return;
        }
        if (value.Kind == ProfileTransferSqlValueKind.RealBits && action == ProfileTransferSqlDisposition.SequenceHistoricalScalar)
        {
            if (value.Text is not null || value.Presence != ProfileTransferSqlPresence.Present ||
                !double.IsFinite(BitConverter.Int64BitsToDouble(value.NumberBits))) throw Invalid(); return;
        }
        if (value.Kind == ProfileTransferSqlValueKind.Text && (exactColumn.DeclaredType == "text" ||
            action == ProfileTransferSqlDisposition.SequenceHistoricalScalar))
        {
            if (value.NumberBits != 0 || value.Text is null ||
                value.Presence != (value.Text.Length == 0 ? ProfileTransferSqlPresence.Empty : ProfileTransferSqlPresence.Present)) throw Invalid();
            Utf8.GetByteCount(value.Text); return;
        }
        throw Invalid();
    }
    private static void RequireReference(string? reference)
    {
        if (string.IsNullOrEmpty(reference) || reference.Length > 4096 || reference.Any(c => c < 33 || c > 126)) throw Held();
    }
    private static void ValidateClosedJson(ProfileTransferQueuedProjection owner,string json,
        ProfileTransferSqlDisposition action,CancellationToken token)
    {
        // Source SQL scalar is <=64 MiB in its actual observed encoding. Strict
        // UTF16 can expand to 96 MiB UTF8. This is not a new source budget.
        var count = Utf8.GetByteCount(json);
        if (count > 96 * 1024 * 1024 || action == ProfileTransferSqlDisposition.ClosedCalendarTemporalJson && count > 32 * 1024 * 1024) throw Invalid();
        byte[]? bytes = null; char[]? scratch = null; Exception? first = null;
        try
        {
            bytes = owner.AllocateTemporaryBytes(count);
            scratch = owner.AllocateCharacters(json.Length); // Reused for every token; no per-item tree/retained array.
            Utf8.GetBytes(json,bytes);
            var parser = new ClosedReader(bytes,scratch,token,action == ProfileTransferSqlDisposition.ClosedCalendarTemporalJson);
            if (action == ProfileTransferSqlDisposition.ClosedCalendarTemporalJson)
                parser.Temporal().ValidateAndSnapshot(token);
            else parser.List(action == ProfileTransferSqlDisposition.ClosedInt32ListJson);
            parser.End();
        }
        catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
        finally
        {
            if (scratch is not null) try { owner.RetireTemporary(scratch); } catch (Exception error) { first ??= error; }
            if (bytes is not null) try { owner.RetireTemporary(bytes); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private ref struct ClosedReader
    {
        private Utf8JsonReader reader;
        private readonly char[] scratch;
        private readonly CancellationToken token;
        private readonly bool temporal;
        private int nodes;
        internal ClosedReader(ReadOnlySpan<byte> source,char[] scratch,CancellationToken token,bool temporal)
        {
            reader = new(source,new JsonReaderOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            this.scratch = scratch; this.token = token; this.temporal = temporal; nodes = 0;
            if (!Next()) throw Invalid();
        }
        private bool Next()
        {
            token.ThrowIfCancellationRequested(); var present = reader.Read();
            if (present && temporal && reader.TokenType is not (JsonTokenType.PropertyName or JsonTokenType.EndObject or JsonTokenType.EndArray) && ++nodes > 150_000) throw Invalid();
            return present;
        }
        internal void End() { if (Next()) throw Invalid(); }
        internal void List(bool integers)
        {
            if (reader.TokenType == JsonTokenType.Null) return;
            if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
            while (Next() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (integers) { if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out _)) throw Invalid(); }
                else if (reader.TokenType == JsonTokenType.String) Text(keep:false);
                else if (reader.TokenType != JsonTokenType.Null) throw Invalid();
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
        }
        private string? Text(bool keep = true,bool nullable = false,bool property = false)
        {
            if (nullable && reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType != JsonTokenType.String && !(property && reader.TokenType == JsonTokenType.PropertyName) || reader.HasValueSequence) throw Invalid();
            var written = Utf8.GetChars(reader.ValueSpan,scratch); written = Unescape(scratch.AsSpan(0,written));
            return keep ? new string(scratch,0,written) : null;
        }
        private int I32() { if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var value)) throw Invalid(); return value; }
        private long I64() { if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var value)) throw Invalid(); return value; }
        private int Property(string[] names,ref int seen)
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.HasValueSequence) throw Invalid();
            var maximumNameCharacters = 0;
            foreach (var name in names) maximumNameCharacters = Math.Max(maximumNameCharacters,name.Length);
            // A known literal cannot exceed six escaped bytes per ASCII
            // character. Decode into the already-owned reusable scratch rather
            // than invoking GetString/ValueTextEquals pooled hidden helpers.
            if (reader.ValueSpan.Length > maximumNameCharacters * 6) throw Invalid();
            var nameValue = Text(property:true); var index = -1;
            for (var i = 0; i < names.Length; i++) if (nameValue == names[i]) { index = i; break; }
            if (index < 0 || (seen & (1 << index)) != 0) throw Invalid();
            seen |= 1 << index; if (!Next()) throw Invalid(); return index;
        }
        internal CalendarTemporalMetadata Temporal()
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            string[] names = ["version","start","end","recurrenceId","endForm","duration","timeZones","recurrenceDates","exclusionDates"];
            var seen = 0; var version = 0; CalendarTemporalValue? start = null,end = null,recurrenceId = null;
            var form = default(CalendarTemporalEndForm); CalendarTemporalDuration? duration = null;
            IReadOnlyList<CalendarTimeZoneDefinition>? zones = null; IReadOnlyList<CalendarTemporalValue>? dates = null,exclusions = null;
            while (Next() && reader.TokenType != JsonTokenType.EndObject)
            {
                switch (Property(names,ref seen))
                {
                    case 0: version = I32(); break;
                    case 1: start = Value(false); break;
                    case 2: end = Value(true); break;
                    case 3: recurrenceId = Value(true); break;
                    case 4: form = (CalendarTemporalEndForm)I32(); break;
                    case 5: duration = Duration(); break;
                    case 6: zones = Zones(); break;
                    case 7: dates = Values(); break;
                    case 8: exclusions = Values(); break;
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject || seen != 511 || start is null || zones is null || dates is null || exclusions is null) throw Invalid();
            return new(version,start,end,recurrenceId,form,duration,zones,dates,exclusions);
        }
        private CalendarTemporalValue? Value(bool nullable)
        {
            if (nullable && reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            string[] names = ["kind","value","timeZoneId"]; var seen = 0; var kind = default(CalendarTemporalKind); var value = default(DateTime); string? id = null;
            while (Next() && reader.TokenType != JsonTokenType.EndObject)
                switch (Property(names,ref seen))
                {
                    case 0: kind = (CalendarTemporalKind)I32(); break;
                    case 1: value = DateValue(); break;
                    case 2: id = Text(nullable:true); break;
                }
            if (reader.TokenType != JsonTokenType.EndObject || seen != 7) throw Invalid();
            return new(kind,value,id);
        }
        private DateTime DateValue()
        {
            if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length > 252) throw Invalid();
            var observed = Text()!;
            // The original typed model permits Utc or Unspecified DateTime,
            // never Local. Numeric offsets would produce LocalDateTime and
            // be rejected by that model; reject them before the SDK could
            // inspect the machine timezone. Zulu/offset-free parsing uses only
            // the pinned bounded stack/value ISO path, not native timezone IO.
            for (var index = 10; index < observed.Length; index++)
                if (observed[index] is '+' or '-') throw Invalid();
            if (!reader.TryGetDateTime(out var value)) throw Invalid();
            return value;
        }
        private CalendarTemporalDuration? Duration()
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            string[] names = ["nominalDays","elapsedSeconds"]; var seen = 0; var days = 0; long seconds = 0;
            while (Next() && reader.TokenType != JsonTokenType.EndObject)
                switch (Property(names,ref seen)) { case 0: days = I32(); break; case 1: seconds = I64(); break; }
            if (reader.TokenType != JsonTokenType.EndObject || seen != 3) throw Invalid();
            return new(days,seconds);
        }
        private IReadOnlyList<CalendarTimeZoneDefinition> Zones()
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw Invalid(); var values = new List<CalendarTimeZoneDefinition>();
            while (Next() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (values.Count >= CalendarTemporalLimits.MaximumTimeZones || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
                string[] names = ["sourceScope","timeZoneId","componentText"]; var seen = 0; string? scope = null,id = null,component = null;
                while (Next() && reader.TokenType != JsonTokenType.EndObject)
                    switch (Property(names,ref seen)) { case 0: scope = Text(); break; case 1: id = Text(); break; case 2: component = Text(); break; }
                if (reader.TokenType != JsonTokenType.EndObject || seen != 7 || scope is null || id is null || component is null) throw Invalid();
                values.Add(new(scope,id,component));
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw Invalid(); return values.AsReadOnly();
        }
        private IReadOnlyList<CalendarTemporalValue> Values()
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw Invalid(); var values = new List<CalendarTemporalValue>();
            while (Next() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (values.Count >= CalendarTemporalLimits.MaximumRecurrenceValues) throw Invalid(); values.Add(Value(false)!);
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw Invalid(); return values.AsReadOnly();
        }
        // Same strict scalar escape handling as the reviewed queued parser. The
        // reusable scratch belongs to the actual capture loan before any fill.
        private static int Unescape(Span<char> characters)
        {
            var write = 0; var read = 0;
            while (read < characters.Length)
            {
                var value = characters[read++];
                if (value == '\\')
                {
                    if (read == characters.Length) throw Invalid();
                    value = characters[read++] switch
                    {
                        '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f',
                        'n' => '\n', 'r' => '\r', 't' => '\t', 'u' => Unicode(characters,ref read), _ => throw Invalid()
                    };
                }
                if (char.IsHighSurrogate(value))
                {
                    char lower;
                    if (read+1 < characters.Length && characters[read] == '\\' && characters[read+1] == 'u')
                    { read += 2; lower = Unicode(characters,ref read); }
                    else { if (read == characters.Length) throw Invalid(); lower = characters[read++]; }
                    if (!char.IsLowSurrogate(lower)) throw Invalid(); characters[write++] = value; characters[write++] = lower;
                }
                else { if (char.IsLowSurrogate(value)) throw Invalid(); characters[write++] = value; }
            }
            return write;
        }
        private static char Unicode(ReadOnlySpan<char> characters,ref int position)
        {
            if (position > characters.Length-4) throw Invalid(); var value = 0;
            for (var i = 0; i < 4; i++)
            {
                var c = characters[position++]; var digit = c is >= '0' and <= '9' ? c-'0' : c is >= 'a' and <= 'f' ? c-'a'+10 : c is >= 'A' and <= 'F' ? c-'A'+10 : -1;
                if (digit < 0) throw Invalid(); value = value*16+digit;
            }
            return (char)value;
        }
    }
    private static InvalidDataException Invalid() => new("SQL archive source has an unsupported closed shape.");
    private static ProfileTransferSqlMappingRequiredException Held() => new();

    private static readonly ProfileTransferSqlTablePolicy[] WriterRegistry =
    [
        new("generic_blob_publications","d367ed790b704b3e46068d47cb9efebee4ec05e9a4f14e818b99a8264a4ff6e5",97,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentPublicationEpisode),
            new("spool_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("final_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("maximum_plaintext_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("prepared_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("hold_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
            new("capture_policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("writer_binding_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("writer_mode","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("writer_key_configuration","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("generic_blob_publication_plans","199717f8e7e51de987e8603c746cf901ad4d2ed98304d0ee463f08d8617bc29b",97,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("plaintext_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("sealed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("generic_blob_publication_witnesses","729856dc8c5bf66a45590a2c6a9770d42533035b98ada8264188bfcdde775c30",97,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("witness_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("storage_binding_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("native_object_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("observed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("generic_blob_capture_attempts","2e2c8ff89b900f24236447465e9b3f82ba5c1d362f4193aa278186e4bbaff950",97,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentPublicationEpisode),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("capture_policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("attempt_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.BlobCaptureAttempt),
            new("claimed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
    ];

    private static readonly ProfileTransferSqlTablePolicy[] Registry =
    [
        new("account_removal_generations","d30f835383dd40ecf4d16f9f9d3ece076a66a44ab178624367e8326c3892312a",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("account_removal_intents","de688707afd143bc982a00727306fd550bb8786b62023a4e6d633933db513d17",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.AccountRemovalEpisode),
            new("local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("mode","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("stage","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_sealed","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("updated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("personal_info_deleted_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("deleted_contact_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("deleted_calendar_event_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("account_removal_photo_pointer_entries","eb97e3677165d54d841c082385b52b0d684b8ebd6e5987b2711db6f8c155a664",94,false,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"account_removal_photo_pointer_preimages",ProfileTransferSqlDisposition.TextObservation,null),
            new("contact_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("raw_photo_uri","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.ClassifiedPhotoReference,null),
        ]),
        new("account_removal_photo_pointer_preimages","0c114e8e736f1f2d4cc73447b140bbcfb923ab52ee558f05e549ffdf68c2747c",94,false,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"account_removal_intents",ProfileTransferSqlDisposition.TextObservation,null),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.AccountRemovalEpisode),
            new("local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("mode","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("contact_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("pointer_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("pointer_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("recorded_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("account_removal_pop_outcomes","bf4f5384ebfae08ebb4ccfd409688a50cff2dec5172d073b8397fa631dd12c9e",94,false,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"account_removal_pop_preimages",ProfileTransferSqlDisposition.TextObservation,null),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.AccountRemovalEpisode),
            new("local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("after_enabled","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("after_anchor_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("after_anchor_live","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("after_anchor_head","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.PopScopeEpisode),
            new("observed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("account_removal_pop_preimages","7cb1bd8f742ad693d38ad23a764262735ee1de6d79ef40178b6ce2c1b6c2b5ad",94,false,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"account_removal_intents",ProfileTransferSqlDisposition.TextObservation,null),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.AccountRemovalEpisode),
            new("local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("mode","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("before_enabled","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("before_anchor_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("before_anchor_live","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("before_anchor_head","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.PopScopeEpisode),
            new("recorded_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("accounts","ad0d91adec97c1d4f8e22299099a610393636d61e21152ec52609f1d8d9ea2c3",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_enabled","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("agent_audit_events","dd8ef1a74d746b21fd27100f812b677dabe6969da62aa2bfcfd7ebcc79208aaf",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("timestamp_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("client_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("client_display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("surface","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("action","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("outcome","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("detail","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
        ]),
        new("attachment_memory_cohort","f54c15752c124ad6fb93283969de2198c3949109490c04f69f4d9d170e465fb6",94,false,true,[
            new("singleton","integer",1,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
        ]),
        new("attachment_row_incarnations","d701c51bf4e7723516cbd8520d1f3114ae414d603beefb6f17e6785f77e7337e",94,false,false,[
            new("attachment_id","text",1,(ProfileLogicalSqlReferenceKind)5,"attachments",ProfileTransferSqlDisposition.TextObservation,null),
            new("incarnation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("attachments","4ad06df74dcdf5e9b3f5081f773606a4a7cfe99082e07c2cfa1443a67593f33d",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)5,"messages",ProfileTransferSqlDisposition.TextObservation,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("size_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("mime_metadata_known","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("attachments_fts","4f26ac714e722d24eed5a834627f86f173b45b3d9dfca52bdea1e400d78a8e75",94,true,true,[
            new("attachment_id","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("file_name","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("content_type","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("message_subject","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("sender","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
        ]),
        new("calendar_event_versions","59bca1ea081c8e306ae46bec9f2a95953e7e9123d6899ea1f21659a2cdec1028",94,true,false,[
            new("event_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("incarnation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("calendar_events","b6e9a891cba1707a53c8bf577686abbf5133f2e1553d84bf3840f9ce5639fe17",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("external_uid","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("summary","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("starts_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("ends_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("location","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("organizer_email","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("attendee_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedStringListJson,null),
            new("recurrence_rule","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reminder_minutes_before","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("time_zone_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("availability_status","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("recurrence_parent_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("recurrence_original_starts_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("recurrence_exception_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reminder_offsets_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedInt32ListJson,null),
            new("source_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("temporal_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedCalendarTemporalJson,null),
        ]),
        new("cleaning_search_candidates","ced02a1b8d7398cc058a2d06bc1b5e0e9c4cb6edf6cd0607417350be7fbc9529",94,true,true,[
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages",ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("generated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
        ]),
        new("contacts","aa7389c5d44ff2bbabacebb030150c7e62cfcbae291167a7249e83205deaa3f3",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("email_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedStringListJson,null),
            new("organization","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("notes","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_favorite","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("external_uid","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("photo_uri","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.ClassifiedPhotoReference,null),
            new("source_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_witness_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("provider_witness_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_witness_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("provider_witness_issuer","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("provider_witness_subject","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("provider_witness_resource_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("deferred_blob_deletion_candidates","cc106587e9be6cda77e36d326627ea7f2e6c4aeb0136fb1f79bb7d2560b17a21",94,true,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reason","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reference_kind","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reference_id","text",3,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("observed_plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("observed_content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("observed_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("captured_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("draft_preparation_cancellations","3a835864bebbb700dfcb8a83099d315b9733498c6ad670f00bd0f901dfb707b9",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("serialized_payload_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("drafts_provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("attachment_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("created_at","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("available_at","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("cancelled_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_binding_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_identity_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
        ]),
        new("draft_publication_blobs","bda3ab8c887781e9e82451007800e01b0376aa08474286cfe0c8707daad8eb32",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
        ]),
        new("draft_publications","355e470e4c45f5d12a4358547134c6303aa32199d0ec031205f5d9bfff86c813",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("serialized_payload_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("account_provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("account_primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("account_is_enabled","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("drafts_provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("created_at","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("available_at","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("attachment_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("prepared_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("is_current","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("hold_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_binding_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_identity_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
        ]),
        new("folders","efcf4b5667495368453502e14eb5e96073ce2702e2213172bf7dc976fdb39015",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("total_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("unread_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("generic_blob_capture_attempts","1984cc103884bcb93ecf1d4f54cb195b534e20dbe83d792ff05dcc7cab6f0205",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentPublicationEpisode),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("capture_policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("attempt_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.BlobCaptureAttempt),
            new("claimed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("generic_blob_publication_plans","349e5e59b36928b5ddbd90f91b6e0993a677f6917e0d7613bb83ad1cc8a3f1d2",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("plaintext_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("sealed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("generic_blob_publication_witnesses","a3e47c34e0a9d181c5f0307fa2f1e9f9eba71fb1bafa029c1c0ba21a2a90022d",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("witness_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("storage_binding_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("native_object_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("observed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("generic_blob_publications","cfc0294c5572e196e154a20bad05c6ab3f7f42b4da29a9214be8674daee843bf",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentPublicationEpisode),
            new("spool_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("final_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("maximum_plaintext_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("prepared_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("hold_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
            new("capture_policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("generic_blob_retirement_observations","f806d1b9b38782951652b149473f29dbbba6f9214c1b2fc969486240ad91c0b7",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reason","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reference_kind","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reference_id","text",3,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("observed_plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("observed_content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("observed_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("captured_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("generic_blob_target_admissions","fc4db92ee4f7983c9a70fdc09045e968804cf699eefaaf3fa93becc69152bb83",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("admitted_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_current","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("gmail_category_observations","bbdeaa5d5121f6debc861e53d702b0260b98697c894a7c062ee1f587cd1c66a3",94,false,false,[
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages",ProfileTransferSqlDisposition.TextObservation,null),
            new("format_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("message_row_incarnation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("requested_provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("response_provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("mailbox_email_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("credential_secret_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("principal_issuer","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("principal_subject","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("history_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("observation_state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("category_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("graph_contact_folder_checkpoints","cddcf4e90c516aae3b1198197685e87a1176c26ea8d2ecd18d6730cc8f6fbc2c",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("tenant_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("user_object_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("issuer","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("scope_kind","text",3,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("scope_folder_id","text",4,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_kind","text",5,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",6,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("inventory_run_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderInventoryEpisode),
            new("issuance_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderIssuanceEpisode),
            new("generation","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("terminal_delta_link","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("completed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("graph_contact_folder_issuances","23aa3cdd33b116b93cf2021c75c7b36ed6d3ce1f48eef9b62be68e186aae3628",94,false,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("folder_id","text",3,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("generation","integer",4,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("inventory_run_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderInventoryEpisode),
            new("issuance_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderIssuanceEpisode),
            new("terminal_link_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("graph_contact_link_claims","d877b7bca5aef4f462cbf2844f1b90eb6c16266738a50ae7c70b40b57d2b7d59",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("tenant_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("user_object_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("folder_kind","text",3,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",4,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_contact_id","text",5,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("contact_id","text",0,(ProfileLogicalSqlReferenceKind)5,"contacts",ProfileTransferSqlDisposition.TextObservation,null),
            new("reported_parent_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("identities","5f95ac1c5cebeb4e101f6c0f472d7733debdba471c9bdac0909f123062ba6810",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("email_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("signature_html","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("imap_destination_scan_admissions","7534644ec4aa98cd56f414441ed18f867def4fdabac0e897ad1b639051635066",94,false,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"imap_destination_scan_intents",ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",2,(ProfileLogicalSqlReferenceKind)5,"imap_destination_scan_intents",ProfileTransferSqlDisposition.TextObservation,null),
            new("intent_scan_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImapScanIntent),
            new("admitted_writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("scan_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImapScanEpisode),
            new("uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("high_water_exclusive","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("scanned_through_uid","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("started_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("imap_destination_scan_intents","36463cc05521e4a8f7529e94b6418319a348ea16601bb343e562130787a69b0b",94,false,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("pending_operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("source_folder_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("source_uid","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("source_uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("destination_folder_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("scan_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImapScanIntent),
            new("issued_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("imap_destination_scan_page_decisions","b3549c3f7b9b474cbf263086fcf06b1558916e4484266dcbdbde64b866d309eb",94,false,false,[
            new("scan_generation","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImapScanEpisode),
            new("through_uid","integer",2,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("observed_uid","integer",3,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("incoming_summary_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImapSummaryEpisode),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("candidate_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("imap_destination_scan_pages","130b25cc07eb9b673ca5a89ff96e45d1fd985988bcc30ca52240312bbde46570",94,false,false,[
            new("scan_generation","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImapScanEpisode),
            new("after_uid","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("through_uid","integer",2,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("requested_uid_span","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("observed_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("applied_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("not_applied_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("committed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("labels","e9761c2ec43d53b778a6cff1149a8c1880b8e4b9a0bc80d05b588ebc7ba86f3b",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("color","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("local_import_active_thunderbird_runs","815c73cc48f5c48ba34df70c20368f7f3fdcf51e3d80c3172c854771992cb737",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("run_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)5,"local_import_source_runs",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("is_active","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("local_import_blob_cleanup_requests","53c2a21c4347f20fcd441494b924dc0ee9aa26ed0e9d0c9c39b65b6bc7629707",94,true,false,[
            new("creation_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("requested_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reason","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("local_import_blob_publications","5db171354aedac59561938c7001032d8412828371a32cf7fda60823b2d81e3fb",94,true,false,[
            new("creation_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("local_import_contact_creations","6283b8410781b166c27b8ef011585594e43a18a73ce71435a2b6ce24d9b05436",94,true,false,[
            new("contact_id","text",1,(ProfileLogicalSqlReferenceKind)5,"contacts",ProfileTransferSqlDisposition.TextObservation,null),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("run_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_pristine","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("local_import_emlx_message_links","7972f398a0b13e7f7e03bd7f074b4d6862df0408c33b2b8cf504aa0e82cb3672",94,true,false,[
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_emlx_source_observations",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("source_id","text",2,(ProfileLogicalSqlReferenceKind)5,"local_import_emlx_source_observations",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportSource),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("mime_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("linked_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("local_import_emlx_source_observations","fea0aaf8dba3e37e89e3ac8f896d35ca7fd242720167eb8b96f5523a9d322a0f",94,true,false,[
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("source_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportSource),
            new("target_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("destination_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("private_absolute_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.PrivatePathDetailsOmitted,null),
            new("policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_mime_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_trailer_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_mime_depth","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_entities","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_decoded_attachment_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_aggregate_decoded_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_projected_text_characters","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("envelope_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("mime_offset","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("mime_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("trailer_offset","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("trailer_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("container_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("envelope_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("mime_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("trailer_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("container_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("observed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("local_import_legacy_aliases","d1345fda62291214a18a952f77a6bb6e17c896f1f74cfb2edbcc461e78ac2800",94,true,false,[
            new("item_kind","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("canonical_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("legacy_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("migrated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("last_verified_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("local_import_message_creations","b176a63fda50e7bf78718c280001cc7baeb4e2886cc089786eb436ed159e8a11",94,true,false,[
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages",ProfileTransferSqlDisposition.TextObservation,null),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("raw_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("is_pristine","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("local_import_owned_items","7bea8f407d5b3e2a4959c0ac7c596a0e3400f39e0233d2e05301244aee1189de",94,true,false,[
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("item_kind","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("local_id","text",3,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("recorded_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("updated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("rule_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.RuleCreationEpisode),
            new("rule_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("contact_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
        ]),
        new("local_import_source_files","1d9e25d0de76aaf2221aefa421efedc9ae39ad580d9f2aeef6472663517f577c",94,true,false,[
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_source_runs",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("source_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportSource),
            new("kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("private_absolute_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.PrivatePathDetailsOmitted,null),
            new("destination_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("registered_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("local_import_source_observations","f82ea335684edf5d4f83b06f4f08e09e70c7e3cf160ef5c09a920c48995652a2",94,true,false,[
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_source_files",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("source_id","text",2,(ProfileLogicalSqlReferenceKind)5,"local_import_source_files",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportSource),
            new("kind","integer",3,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("source_offset","integer",4,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("encoded_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("wire_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("mime_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("detail_code","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
        ]),
        new("local_import_source_runs","530da460917974d98117c6af288e9221089ca2b29eebefe33a60f8889ab759a8",94,true,false,[
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("target_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("reader_policy","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_raw_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_mime_depth","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_entities","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_decoded_attachment_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_aggregate_decoded_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_projected_text_characters","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_encoded_record_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_envelope_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("maximum_header_lookahead_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("local_import_thunderbird_activated_supersessions","5fe2e5104bd7f8ad09f6799146bf7d64d672a6c40dc54af93a620284a956e061",94,false,false,[
            new("successor_run","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_thunderbird_predecessor_nominations",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"local_import_thunderbird_predecessor_nominations",ProfileTransferSqlDisposition.TextObservation,null),
            new("predecessor_run","text",0,(ProfileLogicalSqlReferenceKind)5,"local_import_thunderbird_predecessor_nominations",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
        ]),
        new("local_import_thunderbird_predecessor_nominations","7f3a3750b7f38a695363382bb62fd750cbb2341edb4e117675ba2781f9008793",94,false,false,[
            new("successor_run","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_source_runs",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("predecessor_run","text",0,(ProfileLogicalSqlReferenceKind)5,"local_import_source_runs",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
        ]),
        new("message_folder_placements","26ca158a51b16b2b85ceb72610d49272e0d98aebfea1f37244c29ff2d6560642",94,false,false,[
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("message_labels","f804e549552c3d9b56f01e87d75560bcaae708ee1b7b9c5a39adae81c8d4d145",94,true,false,[
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages",ProfileTransferSqlDisposition.TextObservation,null),
            new("label_id","text",2,(ProfileLogicalSqlReferenceKind)5,"labels",ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("message_mime_list_evidence","f1a8ce29f67319d7ac4280d4227f3765cece9fea01c9ee6a23de0697a530ac13",94,false,false,[
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages",ProfileTransferSqlDisposition.TextObservation,null),
            new("observed_list_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("source","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("local_import_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("local_import_raw_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("message_row_incarnations","4b4b72f77c502823d16cd63210a8d3630f6c9807bee8cb693d44289bbda9dddc",94,false,false,[
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("incarnation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("messages","5f7876193a2dbe544e5465ceaca4edc20a4a8ad939f8689a531b80c1e2c84ff4",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)5,"folders",ProfileTransferSqlDisposition.TextObservation,null),
            new("thread_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("from_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("to_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedStringListJson,null),
            new("cc_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedStringListJson,null),
            new("subject","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("body_preview","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("date_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_read","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("is_flagged","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("has_attachments","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("raw_mime_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("plain_text_body","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("html_body","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_body_truncated","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("bcc_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedStringListJson,null),
            new("has_known_date","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_projection_status","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_diagnostic_codes_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
            new("content_publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentPublicationEpisode),
        ]),
        new("messages_fts","ccdb80b7b0f5dca66a685a72c147e811db21a959cfe0e30b62b0b6f20045d28c",94,true,true,[
            new("message_id","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("subject","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("sender","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("recipients","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("body_preview","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("attachment_names","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
        ]),
        new("mime_parts","66d131acce54c41f17e7a439105987172c6a3895ed4fb1670aeb4a60a7ad934b",94,true,false,[
            new("id","integer",1,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)5,"messages",ProfileTransferSqlDisposition.TextObservation,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("size_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
        ]),
        new("operation_queue","eb9745a81f8a03d938f1cb122dd0e9f459de3d1e32661df6b90fc473e00dc19e",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("payload","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("attempt_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("last_attempt_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("last_error","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("status","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("available_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("lease_owner","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("lease_expires_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("undo_presentation_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("review_generation","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("original_available_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_principal_issuer","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_principal_subject","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_principal_tenant_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_imap_writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("creation_imap_authority_digest","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("undo_window_seconds","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
        ]),
        new("operation_review_decisions","64269f7854c34f7a43c12fe9a5b39111cbfb9cab269c44c1a84597cb6e80110c",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)5,"operation_queue",ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("review_generation","integer",2,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("operation_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("decision","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("decided_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("observed_last_attempt_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
        ]),
        new("pop3_account_scope_anchors","90f7f0bdafb14de445875d8fecb740b909586cdd707f622811c05b39fc9cfcfb",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("lifecycle_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("is_live","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("latest_scope_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.PopScopeEpisode),
        ]),
        new("pop3_maildrop_scopes","a58314be10948bcc4b673b99a1232a386c0f0ec6398c79ee0e86528bc5b71be6",94,true,false,[
            new("scope_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.PopScopeEpisode),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_lifecycle_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("predecessor_scope_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.PopScopeEpisode),
            new("host","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("port","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("security","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("auth_kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("principal","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("enrolled_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("retired_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("retirement_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("pop3_uidl_targets","ed12719563fabda0402ee950d879df7c64424b35bf935df5ef4a824a828250d6",94,true,false,[
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("scope_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.PopScopeEpisode),
            new("account_lifecycle_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("uidl","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("initial_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reserved_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_message_current","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("first_publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentPublicationEpisode),
            new("first_raw_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("first_raw_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("provider_content_fetch_tickets","23ba4737e8050d0913c2f48fd6926a1771294b03aa7ee57cd46e1ae6c11da93e",94,true,false,[
            new("token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("route","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("imap_mailbox_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("imap_uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_current","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("is_cancelled","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("provider_content_previous_attachments","79e2b4adc49f1701db5ec50e3fb7f35d996a3275f3132100ed9281689702981e",94,true,false,[
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("size_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("mime_metadata_known","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_content_previous_labels","b8929b3689936637140f648d7a6077ec7c69a3d03c4322ba52d4338f3bad4bbd",94,true,false,[
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("message_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("label_id","text",3,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("label_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("label_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("label_color","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("label_provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_content_previous_messages","0ac6101d6b8e226b855fa9e2c43dd0d428c800019053665371333a8029bc6e60",94,true,false,[
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("snapshot_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("captured_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("attachment_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("part_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("label_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("thread_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("from_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("to_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedStringListJson,null),
            new("cc_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedStringListJson,null),
            new("subject","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("body_preview","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("date_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("has_known_date","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("is_read","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("is_flagged","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("has_attachments","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("raw_mime_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("plain_text_body","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("html_body","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("is_body_truncated","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("bcc_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ClosedStringListJson,null),
            new("content_projection_status","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_diagnostic_codes_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
            new("content_publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentPublicationEpisode),
            new("had_import_creation","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
            new("creation_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("creation_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("creation_content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("creation_raw_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("creation_is_pristine","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("provider_content_previous_parts","5aca305ecce3eb43cbfa76fe88f1ca0eb28cc45e970cee78dab57e5200154115",94,true,false,[
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("id","integer",2,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("size_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
        ]),
        new("provider_content_publication_blobs","7d1c9f3946ee0ed2ada6aa93a7717cb5181a62499d274933acc8d0d5b3555144",94,true,false,[
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null,ProfileTransferSqlDisposition.AssembledAssetReference,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("mime_metadata_known","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("content_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_content_publications","912fae2b0d341cf00d66a92286078fc68b9869b770f1ee19d4330d30ac9798f2",94,true,false,[
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("route","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("imap_mailbox_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("imap_uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("prepared_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("payload_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("payload_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("projection_status","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("diagnostic_codes_json","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
            new("planned_blob_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("attachment_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("completed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("hold_code","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
            new("list_evidence_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
        ]),
        new("provider_content_stop_operations","b11c0e34a30f7b710561161fdee53debaf7996f56010605f30d4b607f189fb5d",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("total_tickets","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("ready_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_content_stop_ordinary_retirement_admissions","83efd95886d77db5a42e39a739981e28fa9bf6d806550d75bd99fe23fe93221d",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("expected_ticket_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("expected_created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("expected_ready_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("retired_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_content_stop_retired_operations","a723506670a0d8f90c010a918576985b7b06d3357aaf62f9f347841dd554a84f",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("total_tickets","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("retired_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_content_stop_retired_tokens","5cfadf998623530f71a414b958161ba3e6609872cc9b710d5f8dce1689575382",94,false,false,[
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)5,"provider_content_stop_retired_operations",ProfileTransferSqlDisposition.TextObservation,null),
            new("fetch_created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_content_stop_retirement_admissions","c68accc704a7bbe925e1003967006e15a1bb4390478eb785e206b0de298767d1",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)5,"provider_content_stop_operations",ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("removal_operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.AccountRemovalEpisode),
            new("removal_local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("expected_ticket_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        new("provider_content_stop_tickets","c0b6260661c0273fec9c279dec28db46e1bedc213b3465076a0ea26f04763577",94,false,false,[
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)5,"provider_content_stop_operations",ProfileTransferSqlDisposition.TextObservation,null),
            new("ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("fetch_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ProviderFetchEpisode),
            new("fetch_created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("result_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("fetch_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("publication_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("publication_hold_code","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.DiagnosticDetailsOmitted,null),
            new("ticket_cancellation_changed","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("acknowledged_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_message_aliases","6c041e442a540e620f8dd07158da40ced187f67275dda660ce18273103258029",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_provider_path","text",2,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_message_id","text",3,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("uid_validity","integer",4,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("provider_message_locations","aedeb1f6615294ae8e74765290cf4f96303ba62de07a5eff9bffa677f012c306",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("message_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("folder_provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("pending_operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("pending_destination_path","text",0,(ProfileLogicalSqlReferenceKind)12,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
        ]),
        new("queue_scheduled_row_instances","5db52dee6addf1cd6d45bc341cc632cc9dd34e13f8a05e0d2caee71739ffd581",94,false,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
            new("instance_token","blob",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingQueuedPolicy,null),
        ]),
        new("restored_account_reservations","b5d5412ef86d6be0d352c94b4292ee1e75551770f8924202021dc11e1d08f47b",94,false,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.RestoredAccountEpisode),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
            new("writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("reservation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.RestoredAccountReservation),
            new("reserved_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("rule_original_executions","5b70fa730ccc092a49b2371f9c2989b203ce6bc3836ac9f780dd14621d2365d7",94,false,false,[
            new("execution_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("database_epoch","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_journal_identity",ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("profile_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("request_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("roster_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("roster_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("group_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("action_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("receipt_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("receipt_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
        ]),
        new("rule_original_journal_identity","2dd3a1732c52c428e2e553a503af3fbeb7897b59d471bd88317c62e45fcbc019",94,false,false,[
            new("singleton","integer",1,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("database_epoch","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("head_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
        ]),
        new("rule_original_preview_captures","7e29d615a482f6fd164a662a9b064bf0309baf85417e187f5b5bdce4e240817c",95,false,false,[
            new("execution_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("database_epoch","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_journal_identity",ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("profile_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("request_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("format_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("capture_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("capture_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("group_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("action_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("disposition","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
        ]),
        new("rule_original_undos","c8340bec0df5207f9c1d9fc43c3f86c83a59533068e762be19f0bebb12079c84",96,false,false,[
            new("undo_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("source_execution_id","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_executions",ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("prior_held_undo_id","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_undos",ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("database_epoch","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_journal_identity",ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("profile_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("undo_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("undo_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("move_group_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("reservation_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("terminal_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("receipt_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("receipt_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("held_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.ExistingActualRulesProjection,null),
        ]),
        new("schema_migrations","0a985ea7a3033bba7300049158ff1d754aa4d1c39b453d26dda8cf232c4e28a6",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("applied_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("sqlite_sequence","e84c91225cf4dc73472a4659ccd137a3464134148ee271e14fd31c82475efe59",94,true,false,[
            new("name","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.SequenceHistoricalScalar,null),
            new("seq","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.SequenceHistoricalScalar,null),
        ]),
        new("sync_checkpoints","00aada623bc632c169e5ae952ef2ba9cae0e90bb8ed3b841be2a21a8dbe493b5",94,true,false,[
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("folder_id","text",2,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("provider_state","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
            new("updated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
        ]),
        new("threads","eb972b1145448016edd590948d1d1c70c24837ae035b16c1d233f51dabf77542",94,true,false,[
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts",ProfileTransferSqlDisposition.TextObservation,null),
            new("subject","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("last_message_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            new("message_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
        ]),
        // Private Journal claims survive as historical data. The new profile's
        // genuine epoch and live source incarnations must be independently read
        // before Return; these observations never restore source permissions.
        new("journal_entries",LocalJournalStorageFormat.EntryTableFingerprint,98,false,false,
            LocalJournalStorageFormat.EntryColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),
        new("journal_links",LocalJournalStorageFormat.LinkTableFingerprint,98,false,false,
            LocalJournalStorageFormat.LinkColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),

        // Task lifetime claims are historical data from a different original store.
        // Import never restores, allocates, adopts or rebinds the referenced Task.
        new("journal_task_links",LocalJournalStorageFormat.TaskLinkTableFingerprint,99,false,false,
            LocalJournalStorageFormat.TaskLinkColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),

        // Primary peer history exports inert observations only. Live namespaces,
        // row lifetimes and sync/replay bindings are deliberately omitted.
        // Portable restore must mint fresh local bindings before activation;
        // neither an archive read nor restored provider metadata authenticates.
        new("peer_chat_store_identity",LocalPeerChatStorageFormat.StoreIdentityTableFingerprint,100,false,false,
            LocalPeerChatStorageFormat.StoreIdentityColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.Name is "namespace" or "incarnation" or "sync_cursor" or "creation_operation_id" or
                    "creation_fingerprint" or "last_batch_operation_id" or "last_batch_fingerprint"
                    ? ProfileTransferSqlDisposition.AuthorityDetailsOmitted :
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),
        new("peer_chat_accounts",LocalPeerChatStorageFormat.AccountTableFingerprint,100,false,false,
            LocalPeerChatStorageFormat.AccountColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.Name is "namespace" or "incarnation" or "sync_cursor" or "creation_operation_id" or
                    "creation_fingerprint" or "last_batch_operation_id" or "last_batch_fingerprint"
                    ? ProfileTransferSqlDisposition.AuthorityDetailsOmitted :
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),
        new("peer_chat_conversations",LocalPeerChatStorageFormat.ConversationTableFingerprint,100,false,false,
            LocalPeerChatStorageFormat.ConversationColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.Name is "namespace" or "incarnation" or "sync_cursor" or "creation_operation_id" or
                    "creation_fingerprint" or "last_batch_operation_id" or "last_batch_fingerprint"
                    ? ProfileTransferSqlDisposition.AuthorityDetailsOmitted :
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),
        new("peer_chat_messages",LocalPeerChatStorageFormat.MessageTableFingerprint,100,false,false,
            LocalPeerChatStorageFormat.MessageColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.Name is "namespace" or "incarnation" or "sync_cursor" or "creation_operation_id" or
                    "creation_fingerprint" or "last_batch_operation_id" or "last_batch_fingerprint"
                    ? ProfileTransferSqlDisposition.AuthorityDetailsOmitted :
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),

        // Exact peer lifetimes remain inert historical relationship claims.
        // Neither import nor this data policy maps them to fresh restored peers.
        new("journal_peer_links",LocalJournalStorageFormat.PeerLinkTableFingerprint,101,false,false,
            LocalJournalStorageFormat.PeerLinkColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),

        // Durable restore evidence exports historical observations, never resumable authority.
        new("restore_import_attempts",SupportedRestoreStorageFormat.RestoreImportAttemptsFingerprint,102,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportAttemptsColumns)),
        new("restore_import_items",SupportedRestoreStorageFormat.RestoreImportItemsFingerprint,102,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemsColumns)),
        new("restore_import_identity_maps",SupportedRestoreStorageFormat.RestoreImportIdentityMapsFingerprint,102,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportIdentityMapsColumns)),
        new("restore_import_quarantine_items",SupportedRestoreStorageFormat.RestoreImportQuarantineItemsFingerprint,102,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsColumns)),
        new("restore_import_item_observations_v2",SupportedRestoreStorageFormat.RestoreImportItemObservationsV2Fingerprint,103,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV2Columns)),
        new("restore_import_typed_identity_maps",SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsFingerprint,103,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsColumns)),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3TableName,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3Fingerprint,104,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV3TableName,SupportedRestoreStorageFormat.RestoreImportItemObservationsV3Fingerprint,104,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV3Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV4TableName,SupportedRestoreStorageFormat.RestoreImportItemObservationsV4Fingerprint,105,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV4Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4TableName,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4Fingerprint,105,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV5TableName,SupportedRestoreStorageFormat.RestoreImportItemObservationsV5Fingerprint,106,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV5Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5TableName,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5Fingerprint,106,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV6TableName,SupportedRestoreStorageFormat.RestoreImportItemObservationsV6Fingerprint,107,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV6Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6TableName,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6Fingerprint,107,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV7TableName,SupportedRestoreStorageFormat.RestoreImportItemObservationsV7Fingerprint,108,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV7Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7TableName,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7Fingerprint,108,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemsV8TableName,SupportedRestoreStorageFormat.RestoreImportItemsV8Fingerprint,109,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemsV8Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8TableName,SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8Fingerprint,109,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV8TableName,SupportedRestoreStorageFormat.RestoreImportItemObservationsV8Fingerprint,109,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV8Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8TableName,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8Fingerprint,109,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8Columns)),
        new("files_search_documents","f96001970db9732e824a716dde83bd88c861101ec20dd3b4a518db9b6e5be11f",FilesSearchSourceCatalog,true,true,[
            new("document_id","integer",1,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("message_subject","text",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("sender","text",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
        ]),
        new("files_search_index_state","8a0193a53221a80938e41bbeb4f70a6a659b0173ad31b014288997098db2fa89",FilesSearchSourceCatalog,false,true,[
            new("singleton","integer",1,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("definition_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("tokenizer_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("query_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("trusted","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("generation","text",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
        ]),
        new("files_search_fts","107224448ba0a4c0d00c871fa2d3c35469079e4c9afac7bf3b6dc4136429b87b",FilesSearchSourceCatalog,true,true,[
            new("attachment_id","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("file_name","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("content_type","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("message_subject","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
            new("sender","",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.DerivedCountObservationOnly,null),
        ]),
        new(SupportedRestoreStorageFormat.RestoreImportItemsV9TableName,SupportedRestoreStorageFormat.RestoreImportItemsV9Fingerprint,FilesSearchSourceCatalog,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemsV9Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV9TableName,SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV9Fingerprint,FilesSearchSourceCatalog,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV9Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV9TableName,SupportedRestoreStorageFormat.RestoreImportItemObservationsV9Fingerprint,FilesSearchSourceCatalog,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV9Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV9TableName,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV9Fingerprint,FilesSearchSourceCatalog,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV9Columns)),
        new("imap_history_sessions",ImapHistoryStorageFormat.SessionsTableFingerprint,HistoricalHeadersSourceCatalog,true,false,
            ImapHistoryStorageFormat.SessionsColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),
        new("imap_history_intervals",ImapHistoryStorageFormat.IntervalsTableFingerprint,HistoricalHeadersSourceCatalog,true,false,
            ImapHistoryStorageFormat.IntervalsColumns.Select(column => new ProfileTransferSqlColumnPolicy(
                column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
                column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation,null)).ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportItemsV10TableName,SupportedRestoreStorageFormat.RestoreImportItemsV10Fingerprint,HistoricalHeadersSourceCatalog,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemsV10Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV10TableName,SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV10Fingerprint,HistoricalHeadersSourceCatalog,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV10Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV10TableName,SupportedRestoreStorageFormat.RestoreImportItemObservationsV10Fingerprint,HistoricalHeadersSourceCatalog,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportItemObservationsV10Columns)),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV10TableName,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV10Fingerprint,HistoricalHeadersSourceCatalog,false,false,
            RestoreColumns(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV10Columns)),
        new(MailSubscriptionCatalogueStorageFormat.TableName, MailSubscriptionCatalogueStorageFormat.EntryTableFingerprint,
            MailSubscriptionSourceCatalog, true, false,
            SubscriptionColumns(MailSubscriptionCatalogueStorageFormat.EntryColumns)),
        new(MailFutureRoutingLedgerStorageFormat.ActivationTable,MailFutureRoutingLedgerStorageFormat.RuleFutureActivationsFingerprint,
            118,false,false,SubscriptionColumns(MailFutureRoutingLedgerStorageFormat.ActivationColumns)),
        new(MailFutureRoutingLedgerStorageFormat.WorkTable,MailFutureRoutingLedgerStorageFormat.RuleFutureArrivalsFingerprint,
            118,false,false,SubscriptionColumns(MailFutureRoutingLedgerStorageFormat.WorkColumns)),
        new(MailCleaningCohortStorageFormat.CohortsTable, MailCleaningCohortTransferFormat.MailCleaningCohortsFingerprint,
            MailCleaningCohortStorageFormat.SourceCatalog, false, false, SubscriptionColumns(MailCleaningCohortTransferFormat.CohortColumns)),
        new(MailCleaningCohortStorageFormat.MembersTable, MailCleaningCohortTransferFormat.MailCleaningCohortMembersFingerprint,
            MailCleaningCohortStorageFormat.SourceCatalog, false, false, SubscriptionColumns(MailCleaningCohortTransferFormat.MemberColumns)),
        new(MailCleaningCohortStorageFormat.BatchesTable, MailCleaningCohortTransferFormat.MailCleaningCohortBatchesFingerprint,
            MailCleaningCohortStorageFormat.SourceCatalog, false, false, SubscriptionColumns(MailCleaningCohortTransferFormat.BatchColumns)),
        new(StopRetentionAndVcardOriginFormat.VcardOriginWitnessesTable, StopRetentionAndVcardOriginFormat.LocalImportVcardOriginWitnessesFingerprint,
            StopRetentionAndVcardOriginFormat.SourceCatalog, false, false,
            [
                new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_owned_items",ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ImportRun),
                new("item_kind","text",2,(ProfileLogicalSqlReferenceKind)5,"local_import_owned_items",ProfileTransferSqlDisposition.TextObservation,null),
                new("local_id","text",3,(ProfileLogicalSqlReferenceKind)5,"local_import_owned_items",ProfileTransferSqlDisposition.TextObservation,null),
                new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
                new("contact_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.ContentCreationEpisode),
                new("recorded_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            ]),
        new(StopRetentionAndVcardOriginFormat.StopRemovalAdmissionsTable, StopRetentionAndVcardOriginFormat.ProviderContentStopRemovalAdmissionsFingerprint,
            StopRetentionAndVcardOriginFormat.SourceCatalog, false, false,
            [
                new("removal_operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.AccountRemovalEpisode),
                new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
                new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
                new("removal_local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
                new("expected_live_operations","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
                new("expected_live_tickets","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
                new("expected_retired_operations","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
                new("expected_retired_tokens","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
                new("retired_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            ]),
        new(StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable, StopRetentionAndVcardOriginFormat.ProviderContentStopRemovalTombstonesFingerprint,
            StopRetentionAndVcardOriginFormat.SourceCatalog, false, false,
            [
                new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
                new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
                new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
                new("removal_operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.RemappedArchivalRelationship,ProfileTransferSqlRelationKind.AccountRemovalEpisode),
                new("removal_local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null),
                new("total_tickets","integer",0,(ProfileLogicalSqlReferenceKind)0,null,ProfileTransferSqlDisposition.IntegerObservation,null),
                new("source_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
                new("retired_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
            ]),
    ];
    // Catalog112 has the same known table ID and selected ordinal as catalog111.
    // These observations are source history only; original lineage/order never grants replay after restore.
    private static readonly ProfileTransferSqlTablePolicy ReplyWatchPublicationPolicy = new(
        "provider_content_publications", "9fc160a431adb5939dd28d621f74b42ce28af077b5eb60ae08a8acb89faad89b", 94, true, false,
        Specification("provider_content_publications").Columns.Concat(new ProfileTransferSqlColumnPolicy[]
        {
            new("reply_watch_origin_version", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null,
                ProfileTransferSqlDisposition.AuthorityDetailsOmitted, null),
            new("reply_watch_message_incarnation", "text", 0, (ProfileLogicalSqlReferenceKind)4, null,
                ProfileTransferSqlDisposition.AuthorityDetailsOmitted, null),
            new("reply_watch_commit_order", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null,
                ProfileTransferSqlDisposition.AuthorityDetailsOmitted, null),
        }).ToArray());

    private static readonly ProfileTransferSqlTablePolicy[] ReplyWatchReceiptPolicies =
    [
        new("restore_import_items_v10", "39b6a407511815f39ad5af354d679150119adf3876f7f37d560edfaa04399ff3", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_items_v10").Columns),
        new("restore_import_item_observations_v10", "92bf071e6309341e929fc0f84af27f5583bba6cfa96f24c4d87157f91e650162", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_item_observations_v10").Columns),
        new("restore_import_typed_identity_maps_v10", "bb995142a2aed634283e9fb3f1063a4c3e574947136d44dc9a81d78af9db6541", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_typed_identity_maps_v10").Columns),
    ];

    // Catalog113 preserves known IDs and treats view flags/revisions as inert
    // observations. Restored values never establish a live account lifetime.
    private static readonly ProfileTransferSqlTablePolicy SpecialFolderAccountsPolicy = new(
        "accounts", "30289f67615d2aa7ffde83fb860fc1ee683434c0ed160f08e7755c8955da2dec", 94, true, false,
        Specification("accounts").Columns.Concat(new ProfileTransferSqlColumnPolicy[]
        {
            new("special_show_sent", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null, ProfileTransferSqlDisposition.IntegerObservation, null),
            new("special_show_drafts", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null, ProfileTransferSqlDisposition.IntegerObservation, null),
            new("special_include_junk", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null, ProfileTransferSqlDisposition.IntegerObservation, null),
            new("special_include_trash", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null, ProfileTransferSqlDisposition.IntegerObservation, null),
            new("special_policy_revision", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null, ProfileTransferSqlDisposition.IntegerObservation, null),
            new("special_policy_new_install_baseline", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null, ProfileTransferSqlDisposition.IntegerObservation, null),
        }).ToArray());
    private static readonly ProfileTransferSqlTablePolicy[] SpecialFolderPolicyReceiptPolicies =
    [
        new("restore_import_items_v10", "3784fdb5390addc711516740ce4807b135ccecea517488a4c77a7f43423b95f8", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_items_v10").Columns),
        new("restore_import_item_observations_v10", "aabad8159f85a684eae9b748751390efa646f14a780a868d96c98fdc1038665c", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_item_observations_v10").Columns),
        new("restore_import_typed_identity_maps_v10", "f3a8e7bbf313b103a2170155cc765162a5c48d262e6a4353a360c4dc8e8d04b6", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_typed_identity_maps_v10").Columns),
    ];

    // Catalog114 local identity is omitted from inert portable authority.
    private static readonly ProfileTransferSqlTablePolicy GraphClaimInstancesPolicy = new(
        "graph_contact_link_claims", "e3b357a52a1ba2087b3b75825464b53e4a8972ca475bebd7d77a7c982d287095", 94, true, false,
        Specification("graph_contact_link_claims").Columns.Append(
            new ProfileTransferSqlColumnPolicy("claim_instance_id", "text", 0, (ProfileLogicalSqlReferenceKind)4, null,
                ProfileTransferSqlDisposition.AuthorityDetailsOmitted, null)).ToArray());
    private static readonly ProfileTransferSqlTablePolicy[] GraphClaimReceiptPolicies =
    [
        new("restore_import_items_v10", "d810d4b69ee904a82f2acda6c4f332b9d57f24b292e49b3986438d674dd019fa", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_items_v10").Columns),
        new("restore_import_item_observations_v10", "19d5caa98ab85cefdf38d71a7679166cd1bb6df643f6168cc19a5b8d81a0d2c1", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_item_observations_v10").Columns),
        new("restore_import_typed_identity_maps_v10", "b75d6e101ac90e5d4e84d6ef83024cab957d8aa16408ba16ad2c2e9fad42d6d1", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_typed_identity_maps_v10").Columns),
    ];

    // Catalog115 keeps the same table IDs. Derived MIME evidence is never
    // portable parser authority; restore leaves both message columns Unknown.
    private static readonly ProfileTransferSqlTablePolicy ImportanceMessagesPolicy = new(
        "messages", "74d971000b1cb99c8fce80e5642cdfbcabbb3c076c925125383f23353eeaf7a6", 94, true, false,
        Specification("messages").Columns.Concat(new ProfileTransferSqlColumnPolicy[]
        {
            new("mime_importance", "integer", 0, (ProfileLogicalSqlReferenceKind)0, null,
                ProfileTransferSqlDisposition.AuthorityDetailsOmitted, null),
            new("mime_importance_raw_sha256", "text", 0, (ProfileLogicalSqlReferenceKind)4, null,
                ProfileTransferSqlDisposition.AuthorityDetailsOmitted, null),
        }).ToArray());
    private static readonly ProfileTransferSqlTablePolicy ImportancePublicationPolicy = new(
        "provider_content_publications", "d73879824bea5216d6024c0cfebc8743e911909109782934e5c5082f69ffaa56", 94, true, false,
        ReplyWatchPublicationPolicy.Columns.Append(new ProfileTransferSqlColumnPolicy(
            "importance_evidence_sha256", "text", 0, (ProfileLogicalSqlReferenceKind)4, null,
            ProfileTransferSqlDisposition.AuthorityDetailsOmitted, null)).ToArray());
    private static readonly ProfileTransferSqlTablePolicy[] ImportanceReceiptPolicies =
    [
        new("restore_import_items_v10", "cc4df7f5462b05e865d0dcb5170bed2854f92c0393234925921973630a0f417c", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_items_v10").Columns),
        new("restore_import_item_observations_v10", "778b2735c858b2dd279cbef2c417d83e48d81df13b77d057df0f908f12ca7202", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_item_observations_v10").Columns),
        new("restore_import_typed_identity_maps_v10", "853c01f3b25a8a924c5eb0f1a1fef214149b8efd44d90e912cb512ff36ee7ed5", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_typed_identity_maps_v10").Columns),
    ];

    private static ProfileTransferSqlColumnPolicy[] RestoreColumns(IReadOnlyList<ProfileLogicalSqlColumn> columns) =>
        columns.Select(column => new ProfileTransferSqlColumnPolicy(column.Name,column.DeclaredType,
            column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable,
            column.Name is "storage_key" or "spool_storage_key" ? ProfileTransferSqlDisposition.AssembledAssetReference :
            column.Name == "writer_key_configuration" ? ProfileTransferSqlDisposition.AuthorityDetailsOmitted :
            column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation :
                ProfileTransferSqlDisposition.TextObservation,null)).ToArray();
    private static readonly ProfileTransferSqlTablePolicy[] MailSubscriptionReceiptPolicies =
    [
        new("restore_import_attempts", "bb23625c4516c2b008a591df0bbb23b1e528588a3862a1aa9c7c95771bb26eca", 102, false, false,
            Specification("restore_import_attempts").Columns),
        new("restore_import_items_v10", "fdce5bbf4e5bb475c0eb058183a6099671f038b7182be386e0554877fcd98f9c", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_items_v10").Columns),
        new("restore_import_quarantine_items_v10", "033b0a6df02ad348fc909aa345ba976c4b853cff522496f03a204121ef8021a6", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_quarantine_items_v10").Columns),
        new("restore_import_item_observations_v10", "ba0bffde72b2187a643ce40493b5b95647a75cac22276394fd9362f3e16054b1", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_item_observations_v10").Columns),
        new("restore_import_typed_identity_maps_v10", "7b1da4de6368368f769a235dd769b3030b692cf4a698168f1c23aec8a65ff667", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_typed_identity_maps_v10").Columns),
    ];

    private static ProfileTransferSqlColumnPolicy[] SubscriptionColumns(IReadOnlyList<ProfileLogicalSqlColumn> columns) =>
        columns.Select(column => new ProfileTransferSqlColumnPolicy(column.Name, column.DeclaredType,
            column.PrimaryKeyOrder, column.ReferenceKind, column.ReferencedTable,
            column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation :
                column.DeclaredType == "blob" ? ProfileTransferSqlDisposition.InertCleaningBatchDocument : ProfileTransferSqlDisposition.TextObservation, null)).ToArray();
    private static readonly ProfileTransferSqlTablePolicy UserMarkCataloguePolicy = new(
        MailSubscriptionCatalogueStorageFormat.TableName, MailSubscriptionCatalogueStorageFormat.UserMarkEntryTableFingerprint,
        MailSubscriptionSourceCatalog, true, false, SubscriptionColumns(MailSubscriptionCatalogueStorageFormat.UserMarkEntryColumns));
    private static readonly ProfileTransferSqlTablePolicy[] UserMarkReceiptPolicies =
    [
        new("restore_import_items_v10", "145037d5a0fa1c24e6efa27e991fbbbc04f8e1810860cecb89ba68622ada5dbd", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_items_v10").Columns),
        new("restore_import_item_observations_v10", "24921856563566c68aa83bbd740bc41635ad325b73e925ecf2a243cedd53f2bd", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_item_observations_v10").Columns),
        new("restore_import_typed_identity_maps_v10", "c60014b6cf9d1fca77319ff32ee045231b88aaa30239cf866e61d7fb3877fcd2", HistoricalHeadersSourceCatalog, false, false,
            Specification("restore_import_typed_identity_maps_v10").Columns),
    ];

    private static readonly ProfileTransferSqlTablePolicy FuturePreviewPolicy = new(
        "rule_original_preview_captures",MailFutureRoutingLedgerStorageFormat.RuleOriginalPreviewCapturesFingerprint,
        95,false,false,Specification("rule_original_preview_captures").Columns);
    private static readonly ProfileTransferSqlTablePolicy[] FutureReceiptPolicies =
    [
        new("restore_import_items_v10",MailFutureRoutingLedgerStorageFormat.RestoreImportItemsV10Fingerprint,111,false,false,Specification("restore_import_items_v10").Columns),
        new("restore_import_quarantine_items_v10",MailFutureRoutingLedgerStorageFormat.RestoreImportQuarantineItemsV10Fingerprint,111,false,false,Specification("restore_import_quarantine_items_v10").Columns),
        new("restore_import_item_observations_v10",MailFutureRoutingLedgerStorageFormat.RestoreImportItemObservationsV10Fingerprint,111,false,false,Specification("restore_import_item_observations_v10").Columns),
        new("restore_import_typed_identity_maps_v10",MailFutureRoutingLedgerStorageFormat.RestoreImportTypedIdentityMapsV10Fingerprint,111,false,false,Specification("restore_import_typed_identity_maps_v10").Columns),
    ];

    private static readonly ProfileTransferSqlTablePolicy[] FutureExecutionPolicies =
    [
        new("restore_import_items_v10",FutureRuleExecutionStorageFormat.RestoreImportItemsV10Fingerprint,111,false,false,Specification("restore_import_items_v10",118).Columns),
        new("restore_import_quarantine_items_v10",FutureRuleExecutionStorageFormat.RestoreImportQuarantineItemsV10Fingerprint,111,false,false,Specification("restore_import_quarantine_items_v10",118).Columns),
        new("restore_import_item_observations_v10",FutureRuleExecutionStorageFormat.RestoreImportItemObservationsV10Fingerprint,111,false,false,Specification("restore_import_item_observations_v10",118).Columns),
        new("restore_import_typed_identity_maps_v10",FutureRuleExecutionStorageFormat.RestoreImportTypedIdentityMapsV10Fingerprint,111,false,false,Specification("restore_import_typed_identity_maps_v10",118).Columns),
        new("rule_original_executions",FutureRuleExecutionStorageFormat.JournalFingerprint,94,false,false,
            Specification("rule_original_executions",118).Columns.Append(new ProfileTransferSqlColumnPolicy(
                "roster_format","integer",0,(ProfileLogicalSqlReferenceKind)0,null,
                ProfileTransferSqlDisposition.ExistingActualRulesProjection,null)).ToArray()),
        new("operation_queue",FutureRuleExecutionStorageFormat.QueueFingerprint,94,true,false,
            Specification("operation_queue",118).Columns.Append(new ProfileTransferSqlColumnPolicy(
                "rules_origin_format","integer",0,(ProfileLogicalSqlReferenceKind)0,null,
                ProfileTransferSqlDisposition.IntegerObservation,null)).ToArray()),
    ];

    private static readonly ProfileTransferSqlTablePolicy[] CleaningProtectionPolicies = BuildCleaningProtectionPolicies();
    private static ProfileTransferSqlTablePolicy[] BuildCleaningProtectionPolicies()
    {
        var result=new List<ProfileTransferSqlTablePolicy>();
        foreach(var name in new[]{"restore_import_items_v10","restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10","restore_import_typed_identity_maps_v10"})
        {
            var old=Specification(name,FutureRuleExecutionSourceCatalog);
            var fingerprint=name switch
            {
                "restore_import_items_v10"=>MimeCleaningProtectionEvidenceFormat.RestoreItemsFingerprint,
                "restore_import_quarantine_items_v10"=>MimeCleaningProtectionEvidenceFormat.RestoreQuarantineFingerprint,
                "restore_import_item_observations_v10"=>MimeCleaningProtectionEvidenceFormat.RestoreObservationsFingerprint,
                _=>MimeCleaningProtectionEvidenceFormat.RestoreMapsFingerprint
            };
            result.Add(new(old.Name,fingerprint,old.MinimumCatalog,old.HasSourceRowId,old.Derived,old.Columns));
        }
        var evidence=Specification("message_mime_list_evidence",FutureRuleExecutionSourceCatalog);
        result.Add(new(evidence.Name,MimeCleaningProtectionEvidenceFormat.EvidenceTableFingerprint,
            evidence.MinimumCatalog,evidence.HasSourceRowId,evidence.Derived,
            evidence.Columns.Concat(new ProfileTransferSqlColumnPolicy[]
            {
                new("cleaning_list_id","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
                new("cleaning_list_unsubscribe","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null),
                new("cleaning_raw_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.TextObservation,null)
            }).ToArray()));
        var publication=Specification("provider_content_publications",FutureRuleExecutionSourceCatalog);
        result.Add(new(publication.Name,MimeCleaningProtectionEvidenceFormat.PublicationTableFingerprint,
            publication.MinimumCatalog,publication.HasSourceRowId,publication.Derived,
            publication.Columns.Append(new ProfileTransferSqlColumnPolicy("cleaning_protection_evidence_sha256","text",0,
                (ProfileLogicalSqlReferenceKind)4,null,ProfileTransferSqlDisposition.AuthorityDetailsOmitted,null)).ToArray()));
        return result.ToArray();
    }

    private static readonly ProfileTransferSqlTablePolicy[] FrozenCleaningReceiptPolicies =
    [
        new("restore_import_items_v10", MailCleaningCohortTransferFormat.RestoreImportItemsV10Fingerprint, 111, false, false,
            Specification("restore_import_items_v10", MimeCleaningProtectionEvidenceFormat.SourceCatalog).Columns),
        new("restore_import_quarantine_items_v10", MailCleaningCohortTransferFormat.RestoreImportQuarantineItemsV10Fingerprint, 111, false, false,
            Specification("restore_import_quarantine_items_v10", MimeCleaningProtectionEvidenceFormat.SourceCatalog).Columns),
        new("restore_import_item_observations_v10", MailCleaningCohortTransferFormat.RestoreImportItemObservationsV10Fingerprint, 111, false, false,
            Specification("restore_import_item_observations_v10", MimeCleaningProtectionEvidenceFormat.SourceCatalog).Columns),
        new("restore_import_typed_identity_maps_v10", MailCleaningCohortTransferFormat.RestoreImportTypedIdentityMapsV10Fingerprint, 111, false, false,
            Specification("restore_import_typed_identity_maps_v10", MimeCleaningProtectionEvidenceFormat.SourceCatalog).Columns),
    ];

    private static readonly ProfileTransferSqlTablePolicy[] CurrentSubscriptionActionPolicies = BuildCurrentSubscriptionActionPolicies();
    private static ProfileTransferSqlTablePolicy[] BuildCurrentSubscriptionActionPolicies()
    {
        var result = new List<ProfileTransferSqlTablePolicy>();
        result.Add(new("restore_import_items_v10", MailSubscriptionCurrentActionsTransferFormat.RestoreImportItemsV10Fingerprint, 111, false, false,
            Specification("restore_import_items_v10", MailCleaningCohortStorageFormat.SourceCatalog).Columns));
        result.Add(new("restore_import_quarantine_items_v10", MailSubscriptionCurrentActionsTransferFormat.RestoreImportQuarantineItemsV10Fingerprint, 111, false, false,
            Specification("restore_import_quarantine_items_v10", MailCleaningCohortStorageFormat.SourceCatalog).Columns));
        result.Add(new("restore_import_item_observations_v10", MailSubscriptionCurrentActionsTransferFormat.RestoreImportItemObservationsV10Fingerprint, 111, false, false,
            Specification("restore_import_item_observations_v10", MailCleaningCohortStorageFormat.SourceCatalog).Columns));
        result.Add(new("restore_import_typed_identity_maps_v10", MailSubscriptionCurrentActionsTransferFormat.RestoreImportTypedIdentityMapsV10Fingerprint, 111, false, false,
            Specification("restore_import_typed_identity_maps_v10", MailCleaningCohortStorageFormat.SourceCatalog).Columns));
        result.Add(new(MailCleaningCohortStorageFormat.CohortsTable, MailSubscriptionCurrentActionsTransferFormat.MailCleaningCohortsFingerprint,
            MailCleaningCohortStorageFormat.SourceCatalog, false, false, SubscriptionColumns(MailSubscriptionCurrentActionsTransferFormat.CohortColumns)));
        result.Add(new(MailCleaningCohortStorageFormat.MembersTable, MailSubscriptionCurrentActionsTransferFormat.MailCleaningCohortMembersFingerprint,
            MailCleaningCohortStorageFormat.SourceCatalog, false, false, SubscriptionColumns(MailSubscriptionCurrentActionsTransferFormat.MemberColumns)));
        result.Add(new(MailCleaningCohortStorageFormat.BatchesTable, MailSubscriptionCurrentActionsTransferFormat.MailCleaningCohortBatchesFingerprint,
            MailCleaningCohortStorageFormat.SourceCatalog, false, false, SubscriptionColumns(MailSubscriptionCurrentActionsTransferFormat.BatchColumns)));
        var queue = Specification("operation_queue", MailCleaningCohortStorageFormat.SourceCatalog);
        var origin = MailSubscriptionCurrentActionsTransferFormat.QueueOriginColumns.Select(column =>
            new ProfileTransferSqlColumnPolicy(column.Name, column.DeclaredType, column.PrimaryKeyOrder,
                column.ReferenceKind, column.ReferencedTable,
                ProfileTransferQueuedPayloadPolicy.IsSubscriptionQueueOperationBinding(column.Name)
                    ? ProfileTransferSqlDisposition.AuthorityDetailsOmitted
                    : column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation
                    : ProfileTransferSqlDisposition.TextObservation, null));
        result.Add(new(queue.Name, MailSubscriptionCurrentActionsTransferFormat.OperationQueueFingerprint,
            queue.MinimumCatalog, queue.HasSourceRowId, queue.Derived, queue.Columns.Concat(origin).ToArray()));
        return result.ToArray();
    }

    private static readonly ProfileTransferSqlTablePolicy[] StopRetentionAndVcardOriginPolicies =
    [
        new("provider_content_fetch_tickets", StopRetentionAndVcardOriginFormat.ProviderContentFetchTicketsFingerprint,
            94, false, false, Specification("provider_content_fetch_tickets").Columns),
        new("restore_import_items_v10", StopRetentionAndVcardOriginFormat.RestoreImportItemsV10Fingerprint,
            111, false, false, Specification("restore_import_items_v10", MailSubscriptionCurrentActionsFormat.SourceCatalog).Columns),
        new("restore_import_quarantine_items_v10", StopRetentionAndVcardOriginFormat.RestoreImportQuarantineItemsV10Fingerprint,
            111, false, false, Specification("restore_import_quarantine_items_v10", MailSubscriptionCurrentActionsFormat.SourceCatalog).Columns),
        new("restore_import_item_observations_v10", StopRetentionAndVcardOriginFormat.RestoreImportItemObservationsV10Fingerprint,
            111, false, false, Specification("restore_import_item_observations_v10", MailSubscriptionCurrentActionsFormat.SourceCatalog).Columns),
        new("restore_import_typed_identity_maps_v10", StopRetentionAndVcardOriginFormat.RestoreImportTypedIdentityMapsV10Fingerprint,
            111, false, false, Specification("restore_import_typed_identity_maps_v10", MailSubscriptionCurrentActionsFormat.SourceCatalog).Columns),
    ];


}
// Only a diagnostic that required mapping data is missing. It is no physical grant.
public sealed class ProfileTransferSqlMappingRequiredException : InvalidOperationException
{ internal ProfileTransferSqlMappingRequiredException() : base("SQL archive relationship/asset policy is held or unavailable.") { } }
