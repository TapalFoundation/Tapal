using System.Buffers.Binary;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal static class ProfileTransferManifestCodec
{
    // Fixed binary fields admit no unknown/duplicate property aliases, lossy text or implicit defaults.
    private const int SourceBytes = 4 + 16 + 32 + 16 + 4 + 8 + 4;
    private const int ItemBytes = 32 + 4 + 4 + 8 + 32;
    internal static byte[] Encode(ProfileTransferManifest manifest)
    {
        Validate(manifest);
        var size = checked(SourceBytes + manifest.Items.Count * ItemBytes);
        if (size > ProfileTransferEnvelopeLimits.MaximumManifestBytes)
            throw new InvalidDataException("The complete transfer manifest exceeds its byte limit.");
        var bytes = new byte[size];
        try
        {
            var p = 0;
            Put32(bytes, ref p, ManifestFormat(manifest));
            PutHex(bytes, ref p, manifest.Source.InstallationId);
            PutHex(bytes, ref p, manifest.Source.ProfileFingerprint);
            PutHex(bytes, ref p, manifest.Source.DatabaseEpoch);
            Put32(bytes, ref p, manifest.Source.SchemaCatalogVersion);
            Put64(bytes, ref p, manifest.Source.CapturedAtUnixMilliseconds);
            Put32(bytes, ref p, manifest.Items.Count);
            foreach (var item in manifest.Items)
            {
                PutHex(bytes, ref p, item.ItemId);
                Put32(bytes, ref p, (int)item.Kind);
                Put32(bytes, ref p, item.PayloadSchemaVersion);
                Put64(bytes, ref p, item.PlaintextLength);
                PutHex(bytes, ref p, item.PlaintextSha256);
            }
            return bytes;
        }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }
    internal static ProfileTransferManifest Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < SourceBytes || bytes.Length > ProfileTransferEnvelopeLimits.MaximumManifestBytes)
            throw new InvalidDataException("The transfer manifest has an invalid finite length.");
        var p = 0;
        var format = Get32(bytes, ref p);
        if (format is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8)) throw new InvalidDataException("Unknown transfer manifest schema.");
        var source = new ProfileTransferSourceBinding(GetHex(bytes, ref p, 16),
            GetHex(bytes, ref p, 32), GetHex(bytes, ref p, 16),
            Get32(bytes, ref p), Get64(bytes, ref p));
        if ((format is 7 or 8) ? !(ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(source.SchemaCatalogVersion) || MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(source.SchemaCatalogVersion) || MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) || MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion)) :
            format != LegacyFormat(source.SchemaCatalogVersion))
            throw new InvalidDataException("Transfer manifest schema and source catalogue disagree.");
        var count = Get32(bytes, ref p);
        if (count < 1 || count > ProfileTransferEnvelopeLimits.MaximumItems ||
            bytes.Length != checked(SourceBytes + count * ItemBytes))
            throw new InvalidDataException("The transfer manifest count or trailing fields are invalid.");
        var items = new ProfileTransferItem[count];
        for (var i = 0; i < count; i++)
            items[i] = new ProfileTransferItem(GetHex(bytes, ref p, 32),
                (ProfileTransferPayloadKind)Get32(bytes, ref p), Get32(bytes, ref p),
                Get64(bytes, ref p), GetHex(bytes, ref p, 32));
        var result = new ProfileTransferManifest(source, items,usesTrackedSendSyntax: format is 7 or 8);
        Validate(result);
        if (format != ManifestFormat(result))
            throw new InvalidDataException("The manifest format and explicit managed-copy observation grammar disagree.");
        return result;
    }
    private static bool HasManagedComposerSyntax(ProfileTransferManifest manifest) =>
        manifest.Items.Any(item => item.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations &&
            ProfileTransferCaptureArchiveCodec.HasComposerManagedInputSyntax(item.PayloadSchemaVersion));
    private static int ManifestFormat(ProfileTransferManifest manifest) =>
        HasManagedComposerSyntax(manifest) ? 8 : manifest.UsesTrackedSendSyntax ? 7 : LegacyFormat(manifest.Source.SchemaCatalogVersion);

    private static int LegacyFormat(int catalog) =>
        (StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog) || MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) || MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) || MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(catalog) || ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(catalog)) ? 6 :
        catalog == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog ? 5 :
        catalog == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog ? 4 :
        catalog == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog ? 3 :
        catalog == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog ? 2 : 1;

    internal static bool SupportsPayloadSchema(ProfileTransferPayloadKind kind, int schema) =>
        schema == StopRetentionAndVcardOriginFormat.SqlTable && kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive ||
        schema == MailSubscriptionCurrentActionsFormat.SqlTable && kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive ||
        schema == MailCleaningCohortStorageFormat.SqlTable && kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive ||
        schema == MimeCleaningProtectionEvidenceFormat.SqlTable && kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive ||
        schema == 1 || (schema is 2 or 3 or 4 or 5 or 6) && kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive ||
        (schema is 7 or 8 or 9 or 10) && kind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive ||
        (schema is 2 or 3) && kind == ProfileTransferPayloadKind.PrivateDocumentArchive ||
        kind == ProfileTransferPayloadKind.SourceSnapshotObservations &&
        ProfileTransferCaptureArchiveCodec.SupportsArchiveSchema(schema);
    internal static void Validate(ProfileTransferManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var source = manifest.Source;
        if (!Hex(source.InstallationId, 32) || !Hex(source.ProfileFingerprint, 64) ||
            !Hex(source.DatabaseEpoch, 32) || !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(source.SchemaCatalogVersion) ||
            source.CapturedAtUnixMilliseconds is < 0 or > 253402300799999L ||
            manifest.Items.Count is < 1 or > ProfileTransferEnvelopeLimits.MaximumItems ||
            checked(SourceBytes + manifest.Items.Count * ItemBytes) > ProfileTransferEnvelopeLimits.MaximumManifestBytes)
            throw new InvalidDataException("The complete transfer source manifest is unsupported.");
        if (manifest.UsesTrackedSendSyntax &&
            !(ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(source.SchemaCatalogVersion) || MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(source.SchemaCatalogVersion) || MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) || MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion)))
            throw new InvalidDataException("The tracked-send format requires its original physical source catalogue.");
        // New format7 can carry old historical SQL grammars. Its mandatory
        // TPCA80–82 source/group/table/header witnesses distinguish those from
        // the current source0's exact Logical6/Queue7; manifest metadata alone
        // never grants a source binding or runnable queue restoration.
        var managedComposerSyntax = HasManagedComposerSyntax(manifest);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0; long chunks = 0; var observations = 0;
        foreach (var item in manifest.Items)
        {
            if (!Hex(item.ItemId, 64) || !Hex(item.PlaintextSha256, 64) ||
                !Enum.IsDefined(item.Kind) || !SupportsPayloadSchema(item.Kind, item.PayloadSchemaVersion) ||
                item.PlaintextLength is < 0 or > ProfileTransferEnvelopeLimits.MaximumPayloadBytes || !seen.Add(item.ItemId))
                throw new InvalidDataException("A transfer item is unknown, duplicated or unsupported.");
            if (ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(source.SchemaCatalogVersion) &&
                (item.Kind == ProfileTransferPayloadKind.LogicalMailboxData &&
                    (manifest.UsesTrackedSendSyntax ? item.PayloadSchemaVersion is < 1 or > 6 : item.PayloadSchemaVersion != 6) ||
                 item.Kind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive &&
                    (manifest.UsesTrackedSendSyntax ? item.PayloadSchemaVersion < 1 ||
                        item.PayloadSchemaVersion > (source.SchemaCatalogVersion==119?10:managedComposerSyntax ? 9 : 8) : item.PayloadSchemaVersion != 6 && !(source.SchemaCatalogVersion==119 && item.PayloadSchemaVersion==10))))
                throw new InvalidDataException("The original source catalogue and declared portable grammar disagree.");
            if(StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                (item.Kind==ProfileTransferPayloadKind.LogicalMailboxData && item.PayloadSchemaVersion is not
                    (1 or 2 or 3 or 4 or 5 or 6 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable or MailSubscriptionCurrentActionsFormat.SqlTable or StopRetentionAndVcardOriginFormat.SqlTable) ||
                 item.Kind==ProfileTransferPayloadKind.NonRunnableProviderQueueArchive && item.PayloadSchemaVersion is not
                    (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable or MailSubscriptionCurrentActionsFormat.SqlTable or StopRetentionAndVcardOriginFormat.SqlTable)))
                throw new InvalidDataException("The Stop-retention and vCard-origin catalogue and declared portable grammar disagree.");
            if(item.PayloadSchemaVersion==StopRetentionAndVcardOriginFormat.SqlTable &&
                item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive &&
                !StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion))
                throw new InvalidDataException("The Stop-retention and vCard-origin table frame requires its exact source catalogue.");
            if(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                (item.Kind==ProfileTransferPayloadKind.LogicalMailboxData && item.PayloadSchemaVersion is not
                    (1 or 2 or 3 or 4 or 5 or 6 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable or MailSubscriptionCurrentActionsFormat.SqlTable) ||
                 item.Kind==ProfileTransferPayloadKind.NonRunnableProviderQueueArchive && item.PayloadSchemaVersion is not
                    (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable or MailSubscriptionCurrentActionsFormat.SqlTable)))
                throw new InvalidDataException("The current-action catalogue and declared portable grammar disagree.");
            if(item.PayloadSchemaVersion==MailSubscriptionCurrentActionsFormat.SqlTable &&
                item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive &&
                !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion))
                throw new InvalidDataException("The current-action table frame requires its exact source catalogue.");
            if(MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                (item.Kind==ProfileTransferPayloadKind.LogicalMailboxData && item.PayloadSchemaVersion is not
                    (1 or 2 or 3 or 4 or 5 or 6 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable) ||
                 item.Kind==ProfileTransferPayloadKind.NonRunnableProviderQueueArchive && item.PayloadSchemaVersion is not
                    (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable)))
                throw new InvalidDataException("The frozen Cleaning catalogue and declared portable grammar disagree.");
            if(item.PayloadSchemaVersion==MailCleaningCohortStorageFormat.SqlTable &&
                item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive &&
                !MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion))
                throw new InvalidDataException("The frozen Cleaning table frame requires its exact source catalogue.");
            if(MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                (item.Kind==ProfileTransferPayloadKind.LogicalMailboxData && item.PayloadSchemaVersion is not (1 or 2 or 3 or 4 or 5 or 6 or MimeCleaningProtectionEvidenceFormat.SqlTable) ||
                 item.Kind==ProfileTransferPayloadKind.NonRunnableProviderQueueArchive && item.PayloadSchemaVersion is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or MimeCleaningProtectionEvidenceFormat.SqlTable)))
                throw new InvalidDataException("The cleaning input catalogue and declared portable grammar disagree.");
            if(item.PayloadSchemaVersion==MimeCleaningProtectionEvidenceFormat.SqlTable &&
                item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive &&
                !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion))
                throw new InvalidDataException("The cleaning input table frame requires its exact current source context.");
            if(item.Kind==ProfileTransferPayloadKind.NonRunnableProviderQueueArchive && item.PayloadSchemaVersion==10 &&
                source.SchemaCatalogVersion!=119 && !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                !StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion))
                throw new InvalidDataException("The future-origin queue shape requires its exact119 source.");
            if ((item.Kind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive && item.PayloadSchemaVersion is 7 or 8 or 9 ||
                 item.Kind == ProfileTransferPayloadKind.PrivateDocumentArchive && item.PayloadSchemaVersion is 2 or 3) &&
                !manifest.UsesTrackedSendSyntax)
                throw new InvalidDataException("The tracked historical payload requires its explicit manifest format.");
            if (!managedComposerSyntax &&
                (item.Kind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive && item.PayloadSchemaVersion == 9 ||
                 item.Kind == ProfileTransferPayloadKind.PrivateDocumentArchive && item.PayloadSchemaVersion == 3))
                throw new InvalidDataException("The managed-copy payload requires its distinct source-observation and manifest format.");
            if (!manifest.UsesTrackedSendSyntax && item.PayloadSchemaVersion == 6 && (item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                !(ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(source.SchemaCatalogVersion) || MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(source.SchemaCatalogVersion) || MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) || MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion)))
                throw new InvalidDataException("The Graph claim SQL framing requires its exact source catalogue.");
            if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog &&
                (item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                item.PayloadSchemaVersion != 5)
                throw new InvalidDataException("Catalogue113 requires its exact SQL payload framing.");
            if (!manifest.UsesTrackedSendSyntax && item.PayloadSchemaVersion == 5 && (item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                source.SchemaCatalogVersion != ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog)
                throw new InvalidDataException("The special-folder SQL framing requires its exact source catalogue.");
            if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog &&
                (item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                item.PayloadSchemaVersion != 4)
                throw new InvalidDataException("Catalogue112 requires its exact SQL payload framing.");
            if (!manifest.UsesTrackedSendSyntax && item.PayloadSchemaVersion == 4 && (item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                source.SchemaCatalogVersion != ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog)
                throw new InvalidDataException("The reply-watch SQL framing requires its exact source catalogue.");
            if (!manifest.UsesTrackedSendSyntax && item.PayloadSchemaVersion == 3 && (item.Kind is ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                source.SchemaCatalogVersion != ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog)
                throw new InvalidDataException("The historical-header SQL framing requires its exact source catalogue.");
            if (item.Kind == ProfileTransferPayloadKind.SourceSnapshotObservations)
            {
                observations++;
                if (manifest.UsesTrackedSendSyntax != ProfileTransferCaptureArchiveCodec.HasTrackedSendSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("The original source observations and manifest grammar disagree.");
                if(MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                    (!ProfileTransferCaptureArchiveCodec.HasCleaningProtectionEvidenceSyntax(item.PayloadSchemaVersion) ||
                     ProfileTransferCaptureArchiveCodec.HasFrozenCleaningCohortSyntax(item.PayloadSchemaVersion)))
                    throw new InvalidDataException("The cleaning input catalogue requires its exact source-observation framing.");
                if(ProfileTransferCaptureArchiveCodec.HasCleaningProtectionEvidenceSyntax(item.PayloadSchemaVersion) &&
                    !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                    !MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                    !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) &&
                    !StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion))
                    throw new InvalidDataException("The cleaning input source-observation frame requires its exact catalogue.");
                if(StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion) !=
                    ProfileTransferCaptureArchiveCodec.HasStopRetentionAndVcardOriginSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("The Stop-retention and vCard-origin catalogue requires its exact source-observation framing.");
                if((MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) ||
                    StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion)) !=
                    ProfileTransferCaptureArchiveCodec.HasSubscriptionCurrentActionsSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("The current-action catalogue requires its exact source-observation framing.");
                if((MailCleaningCohortStorageFormat.IsSourceCatalog(source.SchemaCatalogVersion) ||
                    MailSubscriptionCurrentActionsFormat.IsSourceCatalog(source.SchemaCatalogVersion) ||
                    StopRetentionAndVcardOriginFormat.IsSourceCatalog(source.SchemaCatalogVersion)) !=
                    ProfileTransferCaptureArchiveCodec.HasFrozenCleaningCohortSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("The frozen Cleaning catalogue requires its exact source-observation framing.");
                if(source.SchemaCatalogVersion==119 && !ProfileTransferCaptureArchiveCodec.HasFutureRuleExecutionSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue119 requires its explicit execution-origin source framing.");
                if (source.SchemaCatalogVersion == MailFutureRoutingLedgerStorageFormat.MinimumCatalog &&
                    !ProfileTransferCaptureArchiveCodec.HasMailFutureRoutingCatalogSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue118 requires its explicit future-ledger source framing.");
                if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog &&
                    !ProfileTransferCaptureArchiveCodec.HasMailSubscriptionUserMarkCatalogSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue117 requires its explicit user-tracking source framing.");
                if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog &&
                    !ProfileTransferCaptureArchiveCodec.HasMailSubscriptionCatalogSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue116 requires its explicit current source-observation framing.");
                if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog &&
                    item.PayloadSchemaVersion != 88)
                    throw new InvalidDataException("Catalogue115 requires its explicit current source-observation framing.");
                if (ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(source.SchemaCatalogVersion) &&
                    !ProfileTransferCaptureArchiveCodec.HasGraphClaimInstancesCatalogSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue114 requires its explicit source-observation framing.");
                if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog &&
                    !ProfileTransferCaptureArchiveCodec.HasSpecialFolderPolicyCatalogSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue113 requires its explicit source-observation framing.");
                if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog &&
                    !ProfileTransferCaptureArchiveCodec.HasReplyWatchCatalogSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue112 requires its explicit source-observation framing.");
                if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog &&
                    !ProfileTransferCaptureArchiveCodec.HasHistoricalHeadersCatalogSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue111 requires its explicit source-observation framing.");
                if (source.SchemaCatalogVersion == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog &&
                    !ProfileTransferCaptureArchiveCodec.HasFilesSearchCatalogSyntax(item.PayloadSchemaVersion))
                    throw new InvalidDataException("Catalogue110 requires its explicit source-observation framing.");
                if (item.PlaintextLength == 0)
                    throw new InvalidDataException("The complete source observation payload is absent.");
            }
            total = checked(total + item.PlaintextLength);
            chunks = checked(chunks + (item.PlaintextLength + ProfileTransferEnvelopeLimits.PlaintextChunkBytes - 1) /
                ProfileTransferEnvelopeLimits.PlaintextChunkBytes);
            if (total > ProfileTransferEnvelopeLimits.MaximumPayloadBytes || chunks > ProfileTransferEnvelopeLimits.MaximumChunks)
                throw new InvalidDataException("The complete transfer payload exceeds its independent limits.");
        }
        if (observations != 1)
            throw new InvalidDataException("Exactly one complete source-observation payload is required.");
    }
    internal static (long Bytes, int Chunks) Totals(ProfileTransferManifest manifest)
    {
        long bytes = 0; var chunks = 0;
        foreach (var item in manifest.Items)
        {
            bytes = checked(bytes + item.PlaintextLength);
            chunks = checked(chunks + (int)((item.PlaintextLength + ProfileTransferEnvelopeLimits.PlaintextChunkBytes - 1) /
                ProfileTransferEnvelopeLimits.PlaintextChunkBytes));
        }
        return (bytes, chunks);
    }
    private static bool Hex(string? value, int size) => value is not null && value.Length == size &&
        value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void PutHex(byte[] bytes, ref int p, string value)
    {
        var copy = Convert.FromHexString(value);
        try { copy.CopyTo(bytes, p); p += copy.Length; }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }
    private static string GetHex(ReadOnlySpan<byte> bytes, ref int p, int size)
    { var result = Convert.ToHexStringLower(bytes.Slice(p, size)); p += size; return result; }
    private static void Put32(byte[] bytes, ref int p, int value)
    { BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(p), value); p += 4; }
    private static void Put64(byte[] bytes, ref int p, long value)
    { BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(p), value); p += 8; }
    private static int Get32(ReadOnlySpan<byte> bytes, ref int p)
    { var result = BinaryPrimitives.ReadInt32BigEndian(bytes[p..]); p += 4; return result; }
    private static long Get64(ReadOnlySpan<byte> bytes, ref int p)
    { var result = BinaryPrimitives.ReadInt64BigEndian(bytes[p..]); p += 8; return result; }
}
