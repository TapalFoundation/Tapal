using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Pure TPPH0002 through TPPH0015/TPPM0001 syntax. Graphs, measurements and successful
/// parses do not authorize source capture, current binding or target effects.</summary>
public static class ProfileTransferPhotoScopedArchiveCodec
{
    public const int MaximumImageBytes = 5 * 1024 * 1024;
    // Logical UTF16 payload admission, separate from the supplied projection's
    // array credits. The actual caller accounts retained graph/reference shapes
    // and explicitly owned payloads. Runtime heap/GC behavior remains an external
    // dependency; these counters do not certify process-wide memory.
    public const long MaximumDecodedTextUtf16Bytes = 256L * 1024 * 1024;
    public const long MaximumConcurrentTextUtf16Bytes = 768L * 1024 * 1024;
    private const long MaximumRecordOrdinal = 0x00ffffffffffffff;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] Names = ["AccountId", "ProviderProfileId", "ContactId", "ExternalUid",
        "ContentType", "ByteLength", "CachedAtUtc", "ExpiresAtUtc", "ContentSha256", "AccountIncarnationId",
        "WriterGeneration", "ProviderPrincipalWitness", "SourcePhotoUri"];
    private static readonly string[] SqlTables = ["contacts", "accounts", "account_removal_photo_pointer_preimages", "account_removal_intents"];
    private static ProfileTransferPhotoFieldKind Kind(int ordinal) => ordinal switch
    { 5 => ProfileTransferPhotoFieldKind.Integer, 6 or 7 => ProfileTransferPhotoFieldKind.Timestamp,
        >= 9 => ProfileTransferPhotoFieldKind.Excluded, _ => ProfileTransferPhotoFieldKind.Text };

    public sealed class ProfileTransferPhotoScopedWrite
    {
        private readonly ProfileTransferDocumentProjection projection;
        private readonly ProfileTransferPhotoScopedArchiveData data;
        private readonly ProfileTransferPhotoArchiveGraph graph;
        private readonly WriteState state = new();
        private readonly int schema;
        private ProfileTransferPhotoScopedWrite(ProfileTransferDocumentProjection projection,
            ProfileTransferPhotoScopedArchiveData data, ProfileTransferPhotoArchiveGraph graph, long length, int schema)
        { this.projection = projection; this.data = data; this.graph = graph; MeasuredLength = length; this.schema = schema; }
        public long MeasuredLength { get; }
        internal static ProfileTransferPhotoScopedWrite Create(ProfileTransferDocumentProjection projection,
            ProfileTransferPhotoScopedArchiveData data, ProfileTransferPhotoArchiveGraph graph, long length, int schema) => new(projection, data, graph, length, schema);
        internal Task<long> Run(IProfileTransferCaptureArchiveCopiedSink sink, CancellationToken token) =>
            WriteAsync(projection, state, MeasuredLength, sink, writer => EmitScoped(writer, data, MeasuredLength, schema), token);
    }
    public sealed class ProfileTransferPhotoControlWrite
    {
        private readonly ProfileTransferDocumentProjection projection;
        private readonly ProfileTransferPhotoControlArchiveData data;
        private readonly ProfileTransferPhotoArchiveGraph graph;
        private readonly WriteState state = new();
        private ProfileTransferPhotoControlWrite(ProfileTransferDocumentProjection projection,
            ProfileTransferPhotoControlArchiveData data, ProfileTransferPhotoArchiveGraph graph, long length)
        { this.projection = projection; this.data = data; this.graph = graph; MeasuredLength = length; }
        public long MeasuredLength { get; }
        internal static ProfileTransferPhotoControlWrite Create(ProfileTransferDocumentProjection projection,
            ProfileTransferPhotoControlArchiveData data, ProfileTransferPhotoArchiveGraph graph, long length) => new(projection, data, graph, length);
        internal Task<long> Run(IProfileTransferCaptureArchiveCopiedSink sink, CancellationToken token) =>
            WriteAsync(projection, state, MeasuredLength, sink, writer => EmitControl(writer, data, MeasuredLength), token);
    }
    private sealed class WriteState
    {
        internal int Started;
        internal IProfileTransferCaptureArchiveCopiedSink? Sink;
        internal Task? ActualWrite, ActualJoin, ActualConsumer;
        internal Exception? BodyFailure, RetirementFailure;
        internal WireMemory? Memory;
    }

    // A failed copied bridge must not let the projection zero its borrowed
    // controls. These arrays have a distinct registered physical owner. The
    // finite roster strongly retains the actual borrower, tasks and cached B
    // while a join is uncertain; no retry, finalizer or inferred credit return.
    private sealed class WireMemory
    {
        private const long MaximumHeldControlBytes = 256L * 1024 * 1024;
        private static readonly object CustodyGate = new();
        private static readonly HashSet<WireMemory> Held = new();
        private static long heldBytes;
        private readonly object actualBorrower;
        private readonly bool input;
        private readonly int reservedBytes;
        private Task? close;
        internal byte[]? Chunk, Scalar;
        private WireMemory(object actualBorrower, bool input)
        { this.actualBorrower = actualBorrower; this.input = input; reservedBytes = 65536 + (input ? 32 : 0); }
        internal static WireMemory Register(object actualBorrower, bool input)
        {
            var owner = new WireMemory(actualBorrower, input);
            lock (CustodyGate)
            {
                if (Held.Count >= 4096 || owner.reservedBytes > MaximumHeldControlBytes - heldBytes) throw Invalid();
                Held.Add(owner); heldBytes += owner.reservedBytes;
            }
            return owner;
        }
        internal void Allocate()
        {
            // Registration precedes both factories. A partial allocation is
            // retained by this actual owner through the same cached close.
            if (input) Scalar = new byte[32];
            Chunk = new byte[65536];
        }
        internal Task CloseAfterActualJoinAsync()
        {
            TaskCompletionSource completion;
            lock (CustodyGate)
            {
                if (close is not null) return close;
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously); close = completion.Task;
            }
            try
            {
                if (Chunk is not null) CryptographicOperations.ZeroMemory(Chunk);
                if (Scalar is not null) CryptographicOperations.ZeroMemory(Scalar);
                lock (CustodyGate)
                {
                    Chunk = null; Scalar = null;
                    if (!Held.Remove(this)) throw Invalid();
                    heldBytes -= reservedBytes;
                }
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
            return completion.Task;
        }
    }

    public static long MeasureScoped(ProfileTransferPhotoScopedArchiveData data,
        ProfileTransferPhotoArchiveGraph graph, CancellationToken token, int schema = 2)
    {
        ArgumentNullException.ThrowIfNull(data); ArgumentNullException.ThrowIfNull(graph);
        RequireScopedSchema(schema);
        RequireCurrentActionsPhotoSidecar(data, schema);
        if ((schema is 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or MimeCleaningProtectionEvidenceFormat.PhotoScope or MailCleaningCohortStorageFormat.PhotoScope or MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope) && graph.Self.Header.PortableContentSchemaVersion != schema) throw Invalid();
        long length = MeasureScopedFields(data, token);
        var p = data.Provenance;
        Defined(p.SourceRole); Defined(p.SourceForm); Defined(p.DirectoryForm); Defined(p.Resolution); Defined(p.Authentication);
        Defined(p.Integrity); Defined(p.GenerationRelation); Defined(p.ContextAvailability); Defined(p.SourceUriRedaction);
        Defined(p.SourceHistoryStatus); Defined(p.MaterialKind); Defined(p.ImageAgreement);
        if (p.DirectoryForm == ProfileTransferPhotoDirectoryForm.RootMarker ||
            (p.SourceForm == ProfileTransferPhotoSourceForm.AuthenticatedEnvelope) != (p.Authentication == ProfileTransferPhotoAuthentication.AuthenticatedEnvelope) ||
            p.SourceForm == ProfileTransferPhotoSourceForm.PlaintextLegacy && p.Authentication != ProfileTransferPhotoAuthentication.UnauthenticatedPlaintext ||
            (data.Fields[12].Presence == ProfileTransferPhotoPresence.Present) != (p.SourceUriRedaction == ProfileTransferPhotoSourceUriRedaction.PrivateSourceUriRedacted)) throw Invalid();
        Role(p.SourceRole, p.SelfReference, p.HistoryEpisode);
        Self(graph, p.SelfReference, ProfileTransferPhotoContentRole.ScopedMetadata, length: null);
        if (graph.RelatedControl is not null) throw Invalid();
        var mask = ScopedMask(p);
        ValidateSqlNodes(graph, p.ContactSql, p.AccountSql, p.RemovalPreimageSql, p.RemovalIntentSql, p.HistoryEpisode, token, schema == StopRetentionAndVcardOriginFormat.PhotoScope ? StopRetentionAndVcardOriginFormat.SourceCatalog : schema == MailSubscriptionCurrentActionsFormat.PhotoScope ? MailSubscriptionCurrentActionsFormat.SourceCatalog : schema == MailCleaningCohortStorageFormat.PhotoScope ? MailCleaningCohortStorageFormat.SourceCatalog : schema == MimeCleaningProtectionEvidenceFormat.PhotoScope ? MimeCleaningProtectionEvidenceFormat.SourceCatalog : schema == 11 ? MailFutureRoutingLedgerStorageFormat.MinimumCatalog : schema == 10 ? ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog : schema == 9 ? ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog : schema == 8 ? ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog : schema == 7 ? 114 : schema == 6 ? 113 : schema == 5 ? 112 : schema == 4 ? 111 : schema == 3 ? 110 : 0);
        ValidateDocument(graph, p.AccountDocument, p.HistoryEpisode);
        ValidateHistory(graph, p.HistoryEpisode, schema == StopRetentionAndVcardOriginFormat.PhotoScope ? StopRetentionAndVcardOriginFormat.SourceCatalog : schema == MailSubscriptionCurrentActionsFormat.PhotoScope ? MailSubscriptionCurrentActionsFormat.SourceCatalog : schema == MailCleaningCohortStorageFormat.PhotoScope ? MailCleaningCohortStorageFormat.SourceCatalog : schema == MimeCleaningProtectionEvidenceFormat.PhotoScope ? MimeCleaningProtectionEvidenceFormat.SourceCatalog : schema == 11 ? MailFutureRoutingLedgerStorageFormat.MinimumCatalog : schema == 10 ? ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog : schema == 9 ? ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog : schema == 8 ? ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog : schema == 7 ? 114 : schema == 6 ? 113 : schema == 5 ? 112 : schema == 4 ? 111 : schema == 3 ? 110 : 0);
        length = Add(length, 71L * Count(mask & 15) + ((mask & 16) != 0 ? 51 : 0) + ((mask & 32) != 0 ? 48 : 0));
        if (p.MaterialKind == ProfileTransferPhotoMaterialKind.None)
        {
            if (p.Material is not null || graph.Material is not null || p.Integrity != ProfileTransferPhotoIntegrity.ImageAbsent || p.ImageAgreement != ProfileTransferPhotoImageAgreement.NotApplicable) throw Invalid();
        }
        else
        {
            var material = p.Material ?? throw Invalid(); var node = graph.Material ?? throw Invalid();
            Reference(material.Reference); if (node.Reference != material.Reference || node.Kind != p.MaterialKind ||
                node.ObservedMediaType != material.ObservedMediaType || material.Reference.PackItemId != p.SelfReference.PackItemId ||
                material.Reference.ArchiveOperationNamespace != p.SelfReference.ArchiveOperationNamespace || material.Reference.Root != p.SelfReference.Root ||
                material.Reference.RecordOrdinal >= p.SelfReference.RecordOrdinal || !Hex(material.ComputedSha256)) throw Invalid();
            Completed(material.Reference, node.CompletedRecord);
            if (node.CompletedRecord.Terminal.ActualPlaintextLength != material.ObservedLength || node.CompletedRecord.Terminal.PlaintextSha256 != material.ComputedSha256) throw Invalid();
            if (material.Reference.Root == ProfileTransferAssetRootKind.HistoricalRecovery && node.CompletedRecord.Header.ReferenceDisposition != ProfileTransferAssetReferenceDisposition.Historical) throw Invalid();
            if (p.MaterialKind == ProfileTransferPhotoMaterialKind.AdmittedImage)
            {
                if (material.ObservedMediaType is not { } media || !Enum.IsDefined(media) || material.ObservedLength != data.Fields[5].Integer ||
                    material.ObservedLength is < 1 or > MaximumImageBytes || material.Reference.Type != (material.Reference.Root == ProfileTransferAssetRootKind.ContactPhotoCache ? ProfileTransferAssetType.PhotoImage : ProfileTransferAssetType.HistoricalBlob)) throw Invalid();
                if (p.Integrity == ProfileTransferPhotoIntegrity.StoredDigestMatched)
                { if (data.Fields[8].Presence != ProfileTransferPhotoPresence.Present || data.Fields[8].Text != material.ComputedSha256) throw Invalid(); }
                else if (p.Integrity != ProfileTransferPhotoIntegrity.NoStoredImageDigest || data.Fields[8].Presence is not (ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Null)) throw Invalid();
                var known = DeclaredMedia(data.Fields[4].Text!);
                if (known is null)
                { if (p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAgreesDeclaredTypeUnrecognized) throw Invalid(); }
                else if (p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree || known != "application/octet-stream" && known != Media(media)) throw Invalid();
                length = Add(length, 115);
            }
            else
            {
                if (p.Integrity != ProfileTransferPhotoIntegrity.UnpublishedBytesOnly || p.ImageAgreement != ProfileTransferPhotoImageAgreement.NotApplicable ||
                    material.ObservedMediaType is not null || material.ObservedLength < 0 || material.ObservedLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                    material.Reference.Type != (material.Reference.Root == ProfileTransferAssetRootKind.ContactPhotoCache ? ProfileTransferAssetType.RemovalOrHistoricalPhoto : ProfileTransferAssetType.HistoricalBlob) ||
                    node.CompletedRecord.Header.ReferenceDisposition != ProfileTransferAssetReferenceDisposition.Historical) throw Invalid();
                length = Add(length, 114);
            }
        }
        ValidateMatrix(data);
        var expectedType = p.SelfReference.Root == ProfileTransferAssetRootKind.HistoricalRecovery ? ProfileTransferAssetType.RecoveryMetadata :
            data.Variant == ProfileTransferPhotoScopedVariant.PublishedPair && p.SourceForm == ProfileTransferPhotoSourceForm.AuthenticatedEnvelope ?
                ProfileTransferAssetType.AuthenticatedPhotoSidecar : ProfileTransferAssetType.RemovalOrHistoricalPhoto;
        if (p.SelfReference.Type != expectedType) throw Invalid();
        Self(graph, p.SelfReference, ProfileTransferPhotoContentRole.ScopedMetadata, length);
        return length;
    }

    public static long MeasureControl(ProfileTransferPhotoControlArchiveData data,
        ProfileTransferPhotoArchiveGraph graph, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(data); ArgumentNullException.ThrowIfNull(graph); token.ThrowIfCancellationRequested();
        var p = data.Provenance; Defined(p.SourceRole); Defined(p.DirectoryForm); Defined(p.Kind); Defined(p.SourceFormat);
        Role(p.SourceRole, p.SelfReference, p.HistoryEpisode);
        if (p.SelfReference.Type != (p.SelfReference.Root == ProfileTransferAssetRootKind.ContactPhotoCache ? ProfileTransferAssetType.RemovalOrHistoricalPhoto : ProfileTransferAssetType.RecoveryMetadata) || graph.Material is not null) throw Invalid();
        var format = (int)p.SourceFormat;
        if (format <= 3 && (p.Kind != ProfileTransferPhotoControlKind.RootRemovalIntent || p.DirectoryForm != ProfileTransferPhotoDirectoryForm.RootMarker || p.RelatedRootControl is not null) ||
            format == 4 && (p.Kind != ProfileTransferPhotoControlKind.AccountPendingMarker || p.DirectoryForm == ProfileTransferPhotoDirectoryForm.RootMarker)) throw Invalid();
        for (var index = 0; index < 4; index++)
        {
            var present = index == 0 || index == 1 && format is 2 or 3 || index >= 2 && format == 3;
            if (data.Presences[index] != (present ? ProfileTransferPhotoPresence.Present : ProfileTransferPhotoPresence.Absent)) throw Invalid();
        }
        ValidateSqlNodes(graph, null, null, p.RemovalPreimageSql, p.RemovalIntentSql, p.HistoryEpisode, token);
        ValidateDocument(graph, p.AccountDocument, p.HistoryEpisode); ValidateHistory(graph, p.HistoryEpisode);
        if (p.RelatedRootControl is not { } related)
        { if (graph.RelatedControl is not null) throw Invalid(); }
        else
        {
            Reference(related); var node = graph.RelatedControl ?? throw Invalid();
            if (node.Reference != related || node.Kind != ProfileTransferPhotoControlKind.RootRemovalIntent ||
                node.SourceFormat is not (ProfileTransferPhotoControlSourceFormat.RootAccountHash64 or ProfileTransferPhotoControlSourceFormat.RootAccountAndLegacyHash128 or ProfileTransferPhotoControlSourceFormat.RootOperationV2_197) ||
                related.PackItemId != p.SelfReference.PackItemId || related.ArchiveOperationNamespace != p.SelfReference.ArchiveOperationNamespace || related.Root != p.SelfReference.Root ||
                related.RecordOrdinal >= p.SelfReference.RecordOrdinal || related.Type != p.SelfReference.Type || node.CompletedRecord.Header.ReferenceDisposition != ProfileTransferAssetReferenceDisposition.Historical) throw Invalid();
            Completed(related, node.CompletedRecord);
        }
        var mask = ControlMask(p);
        long length = 115 + ((mask & 1) != 0 ? 51 : 0) + ((mask & 2) != 0 ? 48 : 0) + 71 * Count((mask >> 2) & 3) + ((mask & 16) != 0 ? 74 : 0);
        Self(graph, p.SelfReference, ProfileTransferPhotoContentRole.ControlHistory, length); return length;
    }

    public static ProfileTransferPhotoScopedWrite PrepareScoped(ProfileTransferDocumentProjection projection,
        ProfileTransferPhotoScopedArchiveData data, ProfileTransferPhotoArchiveGraph graph, CancellationToken token, int schema = 2)
    {
        ArgumentNullException.ThrowIfNull(projection);
        return projection.RunOutput(() =>
        {
            if (graph.CompletedSelf is not null) throw Invalid();
            var length = MeasureScoped(data, graph, token, schema); ValidateProjectedRows(projection, graph, token);
            var result = ProfileTransferPhotoScopedWrite.Create(projection, data, graph, length, schema);
            projection.RememberActualProducedData(result); return result;
        });
    }
    public static ProfileTransferPhotoControlWrite PrepareControl(ProfileTransferDocumentProjection projection,
        ProfileTransferPhotoControlArchiveData data, ProfileTransferPhotoArchiveGraph graph, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(projection);
        return projection.RunOutput(() =>
        {
            if (graph.CompletedSelf is not null) throw Invalid();
            var length = MeasureControl(data, graph, token); ValidateProjectedRows(projection, graph, token);
            var result = ProfileTransferPhotoControlWrite.Create(projection, data, graph, length);
            projection.RememberActualProducedData(result); return result;
        });
    }
    public static Task<long> WriteScopedAsync(ProfileTransferPhotoScopedWrite invocation,
        IProfileTransferCaptureArchiveCopiedSink copiedSink, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(invocation); ArgumentNullException.ThrowIfNull(copiedSink);
        return invocation.Run(copiedSink, token);
    }
    public static Task<long> WriteControlAsync(ProfileTransferPhotoControlWrite invocation,
        IProfileTransferCaptureArchiveCopiedSink copiedSink, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(invocation); ArgumentNullException.ThrowIfNull(copiedSink);
        return invocation.Run(copiedSink, token);
    }
    private static async Task<long> WriteAsync(ProfileTransferDocumentProjection projection, WriteState state,
        long length, IProfileTransferCaptureArchiveCopiedSink sink, Func<Writer, Task> emit, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref state.Started, 1, 0) != 0) throw Invalid();
        state.Sink = sink; long written = 0;
        state.ActualConsumer = projection.ConsumeAsync(async () =>
        {
            try
            {
                state.Memory = WireMemory.Register(state, input: false); state.Memory.Allocate();
                var writer = new Writer(state.Memory.Chunk!, sink, state, token);
                await emit(writer).ConfigureAwait(false); written = await writer.FinishAsync().ConfigureAwait(false);
                if (written != length) throw Invalid();
            }
            catch (Exception error) { state.BodyFailure ??= error; projection.RecordBodyFailure(error); }
            finally
            {
                try
                {
                    state.ActualJoin = sink.JoinBorrowedMemoryAsync() ?? throw Invalid();
                    await state.ActualJoin.ConfigureAwait(false);
                    if (state.Memory is not null) await state.Memory.CloseAfterActualJoinAsync().ConfigureAwait(false);
                }
                catch (Exception error) { state.RetirementFailure ??= error; }
            }
            ThrowFirst(state.BodyFailure, null);
        });
        await state.ActualConsumer.ConfigureAwait(false);
        ThrowFirst(state.BodyFailure, state.RetirementFailure); return written;
    }

    private static void ValidateMatrix(ProfileTransferPhotoScopedArchiveData data)
    {
        var p = data.Provenance;
        bool image = p.MaterialKind == ProfileTransferPhotoMaterialKind.AdmittedImage;
        bool stored = p.Integrity == ProfileTransferPhotoIntegrity.StoredDigestMatched;
        bool auth = p.SourceForm == ProfileTransferPhotoSourceForm.AuthenticatedEnvelope;
        bool complete = p.ContextAvailability == ProfileTransferPhotoContextAvailability.CompleteCopiedContext;
        bool authorityPresent = data.Fields[9].Presence == ProfileTransferPhotoPresence.Present &&
            data.Fields[10].Presence == ProfileTransferPhotoPresence.Present && data.Fields[11].Presence == ProfileTransferPhotoPresence.Present;
        if (data.Variant == ProfileTransferPhotoScopedVariant.SourceHistoryMetadata)
        {
            if (p.Resolution != ProfileTransferPhotoResolution.SourceHistoryMetadata || p.ContextAvailability != ProfileTransferPhotoContextAvailability.NotRequiredForSourceHistory ||
                p.SourceHistoryStatus == ProfileTransferPhotoSourceHistoryStatus.NotSourceHistory || p.ContactSql is not null || p.AccountSql is not null ||
                p.RemovalPreimageSql is not null || p.RemovalIntentSql is not null ||
                p.SourceHistoryStatus == ProfileTransferPhotoSourceHistoryStatus.OrphanPublishedMetadata && image) throw Invalid();
            var generation = auth ? data.Fields[10].Presence == ProfileTransferPhotoPresence.Present ?
                ProfileTransferPhotoGenerationRelation.HistoricalCreationOnly : ProfileTransferPhotoGenerationRelation.LegacyMissing : ProfileTransferPhotoGenerationRelation.NotApplicable;
            if (p.GenerationRelation != generation) throw Invalid(); return;
        }
        if (!image || p.SourceHistoryStatus != ProfileTransferPhotoSourceHistoryStatus.NotSourceHistory || p.Resolution == ProfileTransferPhotoResolution.SourceHistoryMetadata) throw Invalid();
        switch (p.Resolution)
        {
            case ProfileTransferPhotoResolution.CurrentCachedContact:
                if (!auth || !stored || !complete || !authorityPresent || p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree ||
                    p.GenerationRelation is not (ProfileTransferPhotoGenerationRelation.ExactObservedWriter or ProfileTransferPhotoGenerationRelation.AdvancedObservedSettings) ||
                    p.ContactSql is null || p.AccountSql is null || p.AccountDocument?.Collection != ProfileTransferPhotoDocumentCollection.Account ||
                    p.ContactSql.SourceNamespaceOrdinal != 0 || p.AccountSql.SourceNamespaceOrdinal != 0 || p.AccountDocument.SourceNamespaceOrdinal != 0 ||
                    p.HistoryEpisode is not null || p.RemovalPreimageSql is not null || p.RemovalIntentSql is not null) throw Invalid();
                break;
            case ProfileTransferPhotoResolution.RemovalCachedContact:
                if (!auth || !stored || !complete || !authorityPresent || p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree ||
                    p.GenerationRelation is not (ProfileTransferPhotoGenerationRelation.ExactObservedWriter or ProfileTransferPhotoGenerationRelation.HistoricalCreationOnly) ||
                    p.ContactSql is null || p.AccountSql is null || p.RemovalPreimageSql is null || p.RemovalIntentSql is null ||
                    p.AccountDocument?.Collection != ProfileTransferPhotoDocumentCollection.TerminalAccountRemovalReceipt) throw Invalid();
                break;
            case ProfileTransferPhotoResolution.HistoricalCachedContact:
                if (!auth || !stored || !complete || !authorityPresent || p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree ||
                    p.GenerationRelation != ProfileTransferPhotoGenerationRelation.HistoricalCreationOnly || p.ContactSql is null || p.AccountSql is null ||
                    p.ContactSql.SourceNamespaceOrdinal <= 0 || p.HistoryEpisode is null || p.AccountDocument?.Collection != ProfileTransferPhotoDocumentCollection.Account ||
                    p.RemovalPreimageSql is not null || p.RemovalIntentSql is not null) throw Invalid();
                break;
            case ProfileTransferPhotoResolution.AuthenticatedSidecarOnlyHistorical:
                if (!auth || !stored || p.GenerationRelation != ProfileTransferPhotoGenerationRelation.HistoricalCreationOnly ||
                    p.ContextAvailability != ProfileTransferPhotoContextAvailability.CapturedHistoryContextUnavailable || p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree ||
                    p.ContactSql is not null || p.AccountSql is not null || p.RemovalPreimageSql is not null || p.RemovalIntentSql is not null || p.AccountDocument is not null) throw Invalid();
                break;
            case ProfileTransferPhotoResolution.LegacyAuthorityIncompleteHistory:
                if (!auth || p.GenerationRelation is not (ProfileTransferPhotoGenerationRelation.LegacyMissing or ProfileTransferPhotoGenerationRelation.HistoricalCreationOnly) ||
                    p.ContextAvailability is not (ProfileTransferPhotoContextAvailability.LegacyAuthorityIncomplete or ProfileTransferPhotoContextAvailability.CapturedHistoryContextUnavailable)) throw Invalid();
                break;
            case ProfileTransferPhotoResolution.PlaintextLegacyHistory:
                if (auth || p.GenerationRelation != ProfileTransferPhotoGenerationRelation.NotApplicable ||
                    p.ContextAvailability is not (ProfileTransferPhotoContextAvailability.LegacyAuthorityIncomplete or ProfileTransferPhotoContextAvailability.CapturedHistoryContextUnavailable)) throw Invalid();
                break;
            case ProfileTransferPhotoResolution.AuthenticatedMetadataWithoutStoredDigest:
                if (!auth || stored || p.Integrity != ProfileTransferPhotoIntegrity.NoStoredImageDigest ||
                    p.ContextAvailability == ProfileTransferPhotoContextAvailability.NotRequiredForSourceHistory ||
                    p.GenerationRelation == ProfileTransferPhotoGenerationRelation.NotApplicable) throw Invalid();
                if (complete && (!authorityPresent || p.ContactSql is null || p.AccountSql is null || p.AccountDocument is null ||
                    p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree)) throw Invalid();
                break;
            default: throw Invalid();
        }
        if (!auth && p.GenerationRelation != ProfileTransferPhotoGenerationRelation.NotApplicable) throw Invalid();
        if (p.GenerationRelation is ProfileTransferPhotoGenerationRelation.ExactObservedWriter or ProfileTransferPhotoGenerationRelation.AdvancedObservedSettings &&
            (!complete || !authorityPresent || p.ContactSql?.SourceNamespaceOrdinal != 0 || p.AccountSql?.SourceNamespaceOrdinal != 0)) throw Invalid();
    }
    private static void Reference(ProfileTransferAssetRecordReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (!Hex(reference.PackItemId) || !Hex(reference.ArchiveOperationNamespace) || reference.RecordOrdinal is < 0 or > MaximumRecordOrdinal ||
            reference.Root is not (ProfileTransferAssetRootKind.ContactPhotoCache or ProfileTransferAssetRootKind.HistoricalRecovery) ||
            !ProfileTransferAssetPackCodec.TypeAllowed(reference.Root, reference.Type)) throw Invalid();
    }
    private static void Completed(ProfileTransferAssetRecordReference reference, ProfileTransferAssetRecordSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary); ProfileTransferAssetPackCodec.ValidateRecord(reference.Root, summary.Header);
        if (summary.Header.RecordOrdinal != reference.RecordOrdinal || summary.Header.Type != reference.Type ||
            summary.Terminal.RecordOrdinal != reference.RecordOrdinal || summary.Terminal.ActualPlaintextLength < 0 ||
            summary.Terminal.ActualPlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes || !Hex(summary.Terminal.PlaintextSha256) ||
            summary.Terminal.ActualContentChunkCount < 0 || summary.Terminal.ActualContentChunkCount > ProfileTransferEnvelopeLimits.MaximumChunks ||
            (summary.Terminal.ActualPlaintextLength == 0) != (summary.Terminal.ActualContentChunkCount == 0) ||
            summary.Terminal.ActualContentChunkCount > summary.Terminal.ActualPlaintextLength ||
            summary.Terminal.ActualPlaintextLength > checked(summary.Terminal.ActualContentChunkCount * 65536)) throw Invalid();
    }
    private static void Self(ProfileTransferPhotoArchiveGraph graph, ProfileTransferAssetRecordReference reference,
        ProfileTransferPhotoContentRole role, long? length)
    {
        Reference(reference); var self = graph.Self;
        if (self.Reference != reference || self.ContentRole != role || self.Header.RecordOrdinal != reference.RecordOrdinal ||
            self.Header.Type != reference.Type || self.Header.ReferenceDisposition != ProfileTransferAssetReferenceDisposition.Historical) throw Invalid();
        ProfileTransferAssetPackCodec.ValidateRecord(reference.Root, self.Header);
        if (graph.CompletedSelf is { } summary)
        {
            Completed(reference, summary);
            if (summary.Header != self.Header || length is { } size && summary.Terminal.ActualPlaintextLength != size) throw Invalid();
        }
    }
    private static void Role(ProfileTransferPhotoSourceRole role, ProfileTransferAssetRecordReference self, ProfileTransferPhotoHistoryAnchor? history)
    {
        Reference(self);
        if (role == ProfileTransferPhotoSourceRole.CurrentPhotoCache && self.Root != ProfileTransferAssetRootKind.ContactPhotoCache ||
            role == ProfileTransferPhotoSourceRole.HistoricalRecoveryPhoto && (self.Root != ProfileTransferAssetRootKind.HistoricalRecovery || history is null)) throw Invalid();
    }
    private static void Item(ProfileTransferItem item, int expectedSchema = 1)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!Hex(item.ItemId) || !Hex(item.PlaintextSha256) || item.PayloadSchemaVersion != expectedSchema || item.PlaintextLength <= 0 ||
            item.PlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Invalid();
    }
    private static void ValidateSqlNodes(ProfileTransferPhotoArchiveGraph graph, ProfileTransferPhotoSqlAnchor? contact,
        ProfileTransferPhotoSqlAnchor? account, ProfileTransferPhotoSqlAnchor? preimage, ProfileTransferPhotoSqlAnchor? intent,
        ProfileTransferPhotoHistoryAnchor? history, CancellationToken token, int catalog = 0)
    {
        ProfileTransferPhotoSqlAnchor?[] anchors = [contact, account, preimage, intent];
        var expectedCount = 0; ProfileTransferPhotoSqlAnchor? first = null;
        for (var slot = 0; slot < anchors.Length; slot++)
        {
            if (anchors[slot] is not { } anchor) continue;
            token.ThrowIfCancellationRequested(); expectedCount++;
            if (!Hex(anchor.ManifestItemId) || anchor.SourceNamespaceOrdinal < 0 || (catalog != 0 ? anchor.Catalog != catalog : anchor.Catalog is < 94 or > 109) ||
                catalog == 0 && anchor.SourceNamespaceOrdinal == 0 && anchor.Catalog is not (97 or 98 or 99 or 100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109) || anchor.TableOrdinal >= 128 ||
                anchor.SourceRowOrdinal < 0 || anchor.SourcePageOrdinal < 0 || anchor.SourcePageOrdinal > anchor.SourceRowOrdinal) throw Invalid();
            if (first is not null && (first.SourceNamespaceOrdinal != anchor.SourceNamespaceOrdinal || first.Catalog != anchor.Catalog)) throw Invalid();
            first ??= anchor;
            for (var prior = 0; prior < slot; prior++)
                if (anchors[prior] is { } a && (a == anchor || a.TableOrdinal == anchor.TableOrdinal ||
                    anchor.SourceNamespaceOrdinal == 0 && a.ManifestItemId == anchor.ManifestItemId)) throw Invalid();
            var matches = 0;
            foreach (var node in graph.SqlRows)
            {
                if (node.Anchor != anchor) continue;
                matches++; Item(node.ArchiveItem, anchor.SourceNamespaceOrdinal == 0 ? ProfileTransferSqlTableArchiveCodec.PayloadSchemaForCatalog(anchor.Catalog) : 1);
                var row = node.ProjectedRow; var policy = ProfileTransferSqlCarrierPolicy.Specification(SqlTables[slot], anchor.Catalog);
                var declaration = node.TableDeclaration ?? throw Invalid();
                if (declaration.ManifestItemId != anchor.ManifestItemId || declaration.SourceNamespaceOrdinal != anchor.SourceNamespaceOrdinal ||
                    declaration.Catalog != anchor.Catalog || declaration.SourceTableOrdinal != anchor.TableOrdinal ||
                    declaration.TableName != SqlTables[slot] || declaration.SourceSchemaSha256 != policy.SchemaSha256) throw Invalid();
                if (node.ArchiveItem.ItemId != anchor.ManifestItemId || node.ArchiveItem.Kind != (anchor.SourceNamespaceOrdinal == 0 ? ProfileTransferPayloadKind.LogicalMailboxData : ProfileTransferPayloadKind.WholeOriginalHistoryArchive) ||
                    row.TableName != SqlTables[slot] || row.SourceSchemaSha256 != policy.SchemaSha256 || row.SourceCatalog != anchor.Catalog || row.SourcePageOrdinal != anchor.SourcePageOrdinal ||
                    row.SourceRowOrdinal != anchor.SourceRowOrdinal || row.SourceRowId != anchor.SourceRowId || row.SourceRowId.HasValue != policy.HasSourceRowId ||
                    anchor.Catalog < policy.MinimumCatalog || node.DeclaredTableRows is < 1 or > ProfileLogicalSqlLimits.MaximumRows ||
                    node.DeclaredTablePages is < 1 or > ProfileLogicalSqlLimits.MaximumRows || anchor.SourceRowOrdinal >= node.DeclaredTableRows || anchor.SourcePageOrdinal >= node.DeclaredTablePages ||
                    row.Fields.Count != policy.Columns.Count || anchor.SourceNamespaceOrdinal > 0 && (history is null || node.ParentEpisode != history || history.SourceNamespaceOrdinal != anchor.SourceNamespaceOrdinal || history.ContainerItemId != anchor.ManifestItemId) ||
                    anchor.SourceNamespaceOrdinal == 0 && node.ParentEpisode is not null) throw Invalid();
                // Only the four selected policy rows are retained. Their complete
                // nested value validation runs under the actual projection below.
                for (var column = 0; column < row.Fields.Count; column++)
                {
                    var field = row.Fields[column] ?? throw Invalid();
                    if (field.Name != policy.Columns[column].Name || field.Value is null || field.Value.Disposition != policy.Columns[column].Disposition) throw Invalid();
                }
            }
            if (matches != 1) throw Invalid();
        }
        if (catalog != 0 && expectedCount == 0) throw Invalid();
        if (graph.SqlRows.Count != expectedCount) throw Invalid();
    }
    private static void ValidateProjectedRows(ProfileTransferDocumentProjection projection, ProfileTransferPhotoArchiveGraph graph, CancellationToken token)
    {
        foreach (var node in graph.SqlRows)
            _ = ProfileTransferSqlArchiveCodec.Measure(projection.Memory, node.ProjectedRow, token);
    }
    private static void ValidateDocument(ProfileTransferPhotoArchiveGraph graph, ProfileTransferPhotoDocumentAnchor? anchor,
        ProfileTransferPhotoHistoryAnchor? history)
    {
        if (anchor is null) { if (graph.Document is not null) throw Invalid(); return; }
        var node = graph.Document ?? throw Invalid(); Item(node.ArchiveItem); Defined(anchor.DocumentRole); Defined(anchor.Collection); Defined(node.SourceForm);
        if (node.Anchor != anchor || !Hex(anchor.ManifestItemId) || anchor.SourceNamespaceOrdinal < 0 || anchor.DefinitionOrdinal != 1 ||
            anchor.DocumentRole is not (ProfileTransferDocumentRole.Current or ProfileTransferDocumentRole.PreparedTemporary) ||
            anchor.SourceOccurrence is < 0 or >= ProfileTransferDocumentArchiveCodec.MaximumFacts ||
            anchor.DocumentRole == ProfileTransferDocumentRole.Current && anchor.SourceOccurrence != 0 ||
            anchor.RowOrdinal is < 0 or >= 4096 || node.DeclaredCollectionRows is < 1 or > 4096 || anchor.RowOrdinal >= node.DeclaredCollectionRows ||
            node.Presence != ProfileTransferDocumentPresence.Present || node.SourceSchema is not (null or 2) || node.SourceForm == ProfileTransferDocumentSourceForm.RepairJournal ||
            node.SourceSchema is null && anchor.Collection != ProfileTransferPhotoDocumentCollection.Account || node.ArchiveItem.ItemId != anchor.ManifestItemId) throw Invalid();
        if (node.ArchiveItem.Kind == ProfileTransferPayloadKind.WholeOriginalHistoryArchive)
        {
            if (history is null || node.ParentEpisode != history || history.ContainerItemId != anchor.ManifestItemId || anchor.SourceNamespaceOrdinal <= 0) throw Invalid();
        }
        else if (node.ArchiveItem.Kind is not (ProfileTransferPayloadKind.PrivateDocumentArchive or ProfileTransferPayloadKind.PortableConfigurationArchive) || node.ParentEpisode is not null) throw Invalid();
    }
    private static void ValidateHistory(ProfileTransferPhotoArchiveGraph graph, ProfileTransferPhotoHistoryAnchor? anchor, int catalog = 0)
    {
        if (anchor is null) { if (graph.History is not null) throw Invalid(); return; }
        var node = graph.History ?? throw Invalid(); Item(node.ArchiveItem);
        if (node.Anchor != anchor || !Hex(anchor.ContainerItemId) || anchor.SourceNamespaceOrdinal <= 0 || anchor.EpisodeOrdinal < 0 ||
            node.DeclaredEpisodes < 1 || node.DeclaredEpisodes > ProfileTransferEnvelopeLimits.MaximumItems || anchor.EpisodeOrdinal >= node.DeclaredEpisodes ||
            node.ArchiveItem.ItemId != anchor.ContainerItemId || node.ArchiveItem.Kind != ProfileTransferPayloadKind.WholeOriginalHistoryArchive || (catalog != 0 ? node.Catalog != catalog : node.Catalog is < 94 or > 109)) throw Invalid();
        foreach (var row in graph.SqlRows)
            if (row.Anchor.SourceNamespaceOrdinal > 0 && row.Anchor.Catalog != node.Catalog) throw Invalid();
    }
    private static int ScopedMask(ProfileTransferPhotoScopedProvenance p) =>
        (p.ContactSql is null ? 0 : 1) | (p.AccountSql is null ? 0 : 2) | (p.RemovalPreimageSql is null ? 0 : 4) |
        (p.RemovalIntentSql is null ? 0 : 8) | (p.AccountDocument is null ? 0 : 16) | (p.HistoryEpisode is null ? 0 : 32);
    private static int ControlMask(ProfileTransferPhotoControlProvenance p) =>
        (p.AccountDocument is null ? 0 : 1) | (p.HistoryEpisode is null ? 0 : 2) | (p.RemovalPreimageSql is null ? 0 : 4) |
        (p.RemovalIntentSql is null ? 0 : 8) | (p.RelatedRootControl is null ? 0 : 16);
    private static int Count(int value) { var count = 0; for (; value != 0; value >>= 1) count += value & 1; return count; }
    private static string Media(ProfileTransferPhotoObservedMediaType value) => value switch
    { ProfileTransferPhotoObservedMediaType.Jpeg => "image/jpeg", ProfileTransferPhotoObservedMediaType.Png => "image/png",
        ProfileTransferPhotoObservedMediaType.Gif => "image/gif", ProfileTransferPhotoObservedMediaType.Webp => "image/webp",
        ProfileTransferPhotoObservedMediaType.Bmp => "image/bmp", _ => throw Invalid() };
    private static string? DeclaredMedia(string text)
    {
        var value = text.Trim().ToLowerInvariant(); value = value switch { "image/jpg" => "image/jpeg", "image/x-ms-bmp" => "image/bmp", _ => value };
        return value is "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/bmp" or "application/octet-stream" ? value : null;
    }
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void Defined<T>(T value) where T : struct, Enum { if (!Enum.IsDefined(value)) throw Invalid(); }
    private static long Add(long a, long b) { var value = checked(a + b); if (value < 0 || value > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Invalid(); return value; }
    private static InvalidDataException Invalid() => new("The scoped inert photo archive is invalid, incomplete or outside its closed limits.");
    private static void ThrowFirst(Exception? body, Exception? retirement)
    { if ((body ?? retirement) is { } failure) ExceptionDispatchInfo.Capture(failure).Throw(); }

    private static async Task Header(Writer writer, string magic, int version, int variant, long length, int count)
    {
        foreach (var value in magic) await writer.ByteAsync((byte)value).ConfigureAwait(false);
        await writer.IntegerAsync(version, 2).ConfigureAwait(false); await writer.ByteAsync((byte)variant).ConfigureAwait(false);
        await writer.ByteAsync(0).ConfigureAwait(false); await writer.IntegerAsync(length, 8).ConfigureAwait(false); await writer.ByteAsync((byte)count).ConfigureAwait(false);
    }
    private static void RequireScopedSchema(int schema) { if (schema is not (2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or MimeCleaningProtectionEvidenceFormat.PhotoScope or MailCleaningCohortStorageFormat.PhotoScope or MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope)) throw Invalid(); }
    private static async Task EmitScoped(Writer w, ProfileTransferPhotoScopedArchiveData data, long length, int schema)
    {
        RequireScopedSchema(schema);
        await Header(w, schema == StopRetentionAndVcardOriginFormat.PhotoScope ? "TPPH0015" : schema == MailSubscriptionCurrentActionsFormat.PhotoScope ? "TPPH0014" : schema == MailCleaningCohortStorageFormat.PhotoScope ? "TPPH0013" : schema == MimeCleaningProtectionEvidenceFormat.PhotoScope ? "TPPH0012" : schema == 11 ? "TPPH0011" : schema == 10 ? "TPPH0010" : schema == 9 ? "TPPH0009" : schema == 8 ? "TPPH0008" : schema == 7 ? "TPPH0007" : schema == 6 ? "TPPH0006" : schema == 5 ? "TPPH0005" : schema == 4 ? "TPPH0004" : schema == 3 ? "TPPH0003" : "TPPH0002", schema, (byte)data.Variant, length, 13).ConfigureAwait(false);
        for (var ordinal = 0; ordinal < 13; ordinal++)
        {
            var field = data.Fields[ordinal]; await w.ByteAsync((byte)ordinal).ConfigureAwait(false); await w.ByteAsync((byte)field.Presence).ConfigureAwait(false);
            if (field.Kind == ProfileTransferPhotoFieldKind.Text)
            {
                await w.IntegerAsync(field.Text is null ? -1 : Utf8.GetByteCount(field.Text), 8).ConfigureAwait(false);
                if (field.Text is not null) await w.TextAsync(field.Text).ConfigureAwait(false);
            }
            else if (field.Kind == ProfileTransferPhotoFieldKind.Integer) await w.IntegerAsync(field.Integer, 4).ConfigureAwait(false);
            else if (field.Kind == ProfileTransferPhotoFieldKind.Timestamp)
            {
                await w.IntegerAsync(field.Timestamp.Ticks, 8).ConfigureAwait(false);
                await w.IntegerAsync((short)field.Timestamp.Offset.TotalMinutes, 2).ConfigureAwait(false);
            }
        }
        var p = data.Provenance;
        await w.ByteAsync((byte)p.SourceRole).ConfigureAwait(false); await w.ByteAsync((byte)p.SourceForm).ConfigureAwait(false);
        await w.ByteAsync((byte)p.DirectoryForm).ConfigureAwait(false); await w.ByteAsync((byte)p.Resolution).ConfigureAwait(false);
        await w.ByteAsync((byte)p.Authentication).ConfigureAwait(false); await w.ByteAsync((byte)p.Integrity).ConfigureAwait(false);
        await w.ByteAsync((byte)p.GenerationRelation).ConfigureAwait(false); await w.ByteAsync((byte)p.ContextAvailability).ConfigureAwait(false);
        await w.ByteAsync((byte)p.SourceUriRedaction).ConfigureAwait(false); await w.ByteAsync(1).ConfigureAwait(false);
        await w.ByteAsync((byte)p.SourceHistoryStatus).ConfigureAwait(false); await w.ByteAsync((byte)p.MaterialKind).ConfigureAwait(false);
        await w.ByteAsync((byte)p.ImageAgreement).ConfigureAwait(false); await w.IntegerAsync(ScopedMask(p), 2).ConfigureAwait(false);
        await EmitReference(w, p.SelfReference).ConfigureAwait(false);
        if (p.Material is { } material)
        {
            await EmitReference(w, material.Reference).ConfigureAwait(false); await w.IntegerAsync(material.ObservedLength, 8).ConfigureAwait(false);
            if (p.MaterialKind == ProfileTransferPhotoMaterialKind.AdmittedImage) await w.ByteAsync((byte)material.ObservedMediaType!.Value).ConfigureAwait(false);
            await w.HexAsync(material.ComputedSha256).ConfigureAwait(false);
        }
        if (p.ContactSql is { } contact) await EmitSql(w, contact).ConfigureAwait(false);
        if (p.AccountSql is { } account) await EmitSql(w, account).ConfigureAwait(false);
        if (p.RemovalPreimageSql is { } preimage) await EmitSql(w, preimage).ConfigureAwait(false);
        if (p.RemovalIntentSql is { } intent) await EmitSql(w, intent).ConfigureAwait(false);
        if (p.AccountDocument is { } document) await EmitDocument(w, document).ConfigureAwait(false);
        if (p.HistoryEpisode is { } history) await EmitHistory(w, history).ConfigureAwait(false);
    }
    private static async Task EmitControl(Writer w, ProfileTransferPhotoControlArchiveData data, long length)
    {
        await Header(w, "TPPM0001", 1, 1, length, 4).ConfigureAwait(false);
        for (var ordinal = 0; ordinal < 4; ordinal++)
        {
            await w.ByteAsync((byte)ordinal).ConfigureAwait(false); await w.ByteAsync((byte)data.Presences[ordinal]).ConfigureAwait(false); await w.ByteAsync(1).ConfigureAwait(false);
        }
        var p = data.Provenance;
        await w.ByteAsync((byte)p.SourceRole).ConfigureAwait(false); await w.ByteAsync((byte)p.DirectoryForm).ConfigureAwait(false);
        await w.ByteAsync((byte)p.Kind).ConfigureAwait(false); await w.ByteAsync((byte)p.SourceFormat).ConfigureAwait(false);
        await w.ByteAsync(3).ConfigureAwait(false); await w.ByteAsync(0).ConfigureAwait(false); await w.ByteAsync(1).ConfigureAwait(false);
        await w.ByteAsync((byte)ControlMask(p)).ConfigureAwait(false); await EmitReference(w, p.SelfReference).ConfigureAwait(false);
        if (p.AccountDocument is { } document) await EmitDocument(w, document).ConfigureAwait(false);
        if (p.HistoryEpisode is { } history) await EmitHistory(w, history).ConfigureAwait(false);
        if (p.RemovalPreimageSql is { } preimage) await EmitSql(w, preimage).ConfigureAwait(false);
        if (p.RemovalIntentSql is { } intent) await EmitSql(w, intent).ConfigureAwait(false);
        if (p.RelatedRootControl is { } related) await EmitReference(w, related).ConfigureAwait(false);
    }
    private static async Task EmitReference(Writer w, ProfileTransferAssetRecordReference reference)
    {
        await w.HexAsync(reference.PackItemId).ConfigureAwait(false); await w.HexAsync(reference.ArchiveOperationNamespace).ConfigureAwait(false);
        await w.ByteAsync((byte)reference.Root).ConfigureAwait(false); await w.ByteAsync((byte)reference.Type).ConfigureAwait(false);
        await w.IntegerAsync(reference.RecordOrdinal, 8).ConfigureAwait(false);
    }
    private static async Task EmitSql(Writer w, ProfileTransferPhotoSqlAnchor a)
    {
        await w.HexAsync(a.ManifestItemId).ConfigureAwait(false); await w.IntegerAsync(a.SourceNamespaceOrdinal, 8).ConfigureAwait(false);
        await w.IntegerAsync(a.Catalog, 4).ConfigureAwait(false); await w.IntegerAsync(a.TableOrdinal, 2).ConfigureAwait(false);
        await w.IntegerAsync(a.SourceRowOrdinal, 8).ConfigureAwait(false); await w.IntegerAsync(a.SourcePageOrdinal, 8).ConfigureAwait(false);
        await w.ByteAsync(a.SourceRowId.HasValue ? (byte)1 : (byte)0).ConfigureAwait(false); await w.IntegerAsync(a.SourceRowId ?? 0, 8).ConfigureAwait(false);
    }
    private static async Task EmitDocument(Writer w, ProfileTransferPhotoDocumentAnchor a)
    {
        await w.HexAsync(a.ManifestItemId).ConfigureAwait(false); await w.IntegerAsync(a.SourceNamespaceOrdinal, 8).ConfigureAwait(false);
        await w.ByteAsync(a.DefinitionOrdinal).ConfigureAwait(false); await w.ByteAsync((byte)a.DocumentRole).ConfigureAwait(false);
        await w.IntegerAsync(a.SourceOccurrence, 4).ConfigureAwait(false); await w.ByteAsync((byte)a.Collection).ConfigureAwait(false); await w.IntegerAsync(a.RowOrdinal, 4).ConfigureAwait(false);
    }
    private static async Task EmitHistory(Writer w, ProfileTransferPhotoHistoryAnchor a)
    {
        await w.HexAsync(a.ContainerItemId).ConfigureAwait(false); await w.IntegerAsync(a.EpisodeOrdinal, 8).ConfigureAwait(false);
        await w.IntegerAsync(a.SourceNamespaceOrdinal, 8).ConfigureAwait(false);
    }
    private sealed class Writer(byte[] chunk, IProfileTransferCaptureArchiveCopiedSink sink, WriteState state, CancellationToken token)
    {
        private int used; private long length;
        internal async Task ByteAsync(byte value)
        { token.ThrowIfCancellationRequested(); if (used == chunk.Length) await FlushAsync().ConfigureAwait(false); chunk[used++] = value; }
        internal async Task IntegerAsync(long value, int width)
        { for (var index = 0; index < width; index++) await ByteAsync((byte)(value >> (8 * index))).ConfigureAwait(false); }
        internal async Task HexAsync(string text)
        { for (var index = 0; index < 64; index += 2) await ByteAsync((byte)((Digit(text[index]) << 4) | Digit(text[index + 1]))).ConfigureAwait(false); }
        internal async Task TextAsync(string text)
        {
            var offset = 0;
            while (offset < text.Length)
            {
                token.ThrowIfCancellationRequested(); if (chunk.Length - used < 4) await FlushAsync().ConfigureAwait(false);
                var count = Math.Min((chunk.Length - used) / 3, text.Length - offset);
                if (count < text.Length - offset && char.IsHighSurrogate(text[offset + count - 1])) count--;
                if (count == 0) count = 2;
                used += Utf8.GetBytes(text.AsSpan(offset, count), chunk.AsSpan(used)); offset += count;
            }
        }
        private async Task FlushAsync()
        {
            if (used == 0) return; token.ThrowIfCancellationRequested();
            state.ActualWrite = sink.WriteCopiedAsync(chunk.AsMemory(0, used), token) ?? throw Invalid();
            await state.ActualWrite.ConfigureAwait(false); length = Add(length, used); used = 0;
        }
        internal async Task<long> FinishAsync() { await FlushAsync().ConfigureAwait(false); return length; }
    }
    private static int Digit(char value) => value is >= '0' and <= '9' ? value - '0' : value - 'a' + 10;

    private static long MeasureScopedFields(ProfileTransferPhotoScopedArchiveData data, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(data);
        token.ThrowIfCancellationRequested(); Defined(data.Variant);
        long length = 208; long textUnits = 0;
        for (var ordinal = 0; ordinal < 13; ordinal++)
        {
            token.ThrowIfCancellationRequested(); var field = data.Fields[ordinal];
            if (field.Name != Names[ordinal] || field.Kind != Kind(ordinal)) throw Invalid();
            Defined(field.Presence);
            switch (field.Kind)
            {
                case ProfileTransferPhotoFieldKind.Text:
                    if (field.Integer != 0 || field.Timestamp != default) throw Invalid();
                    if (field.Presence is ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Null)
                    { if (field.Text is not null) throw Invalid(); }
                    else
                    {
                        if (field.Text is null || (field.Presence == ProfileTransferPhotoPresence.Empty) != (field.Text.Length == 0)) throw Invalid();
                        length = Add(length, Utf8.GetByteCount(field.Text));
                        textUnits = checked(textUnits + field.Text.Length * 2L);
                    }
                    if (ordinal is 0 or 1 or 2 or 4 && (field.Presence != ProfileTransferPhotoPresence.Present || string.IsNullOrWhiteSpace(field.Text))) throw Invalid();
                    if (ordinal == 8 && field.Text is not null && !Hex(field.Text)) throw Invalid();
                    break;
                case ProfileTransferPhotoFieldKind.Integer:
                    if (field.Presence != ProfileTransferPhotoPresence.Present || field.Integer is < 1 or > MaximumImageBytes || field.Text is not null || field.Timestamp != default) throw Invalid();
                    break;
                case ProfileTransferPhotoFieldKind.Timestamp:
                    if (field.Text is not null || field.Integer != 0 || field.Presence is ProfileTransferPhotoPresence.Null or ProfileTransferPhotoPresence.Empty ||
                        field.Presence == ProfileTransferPhotoPresence.Absent && field.Timestamp != default) throw Invalid();
                    break;
                case ProfileTransferPhotoFieldKind.Excluded:
                    if (field.Text is not null || field.Integer != 0 || field.Timestamp != default) throw Invalid();
                    break;
                default: throw Invalid();
            }
        }
        if (textUnits > MaximumDecodedTextUtf16Bytes || data.Fields[7].Timestamp < data.Fields[6].Timestamp) throw Invalid();
        return length;
    }

    // Parsed framing/provenance only. The original graph checks remain required;
    // these values issue no source, material, imported target or Prepared authority.
    public static async Task<ProfileTransferPhotoScopedSyntaxRead> ReadScopedSyntaxStreamingAsync(
        ProfileTransferDocumentProjection projection, IProfileTransferCaptureArchiveCopiedSource source,
        long actualCompletedContentLength, Action<Exception> actualRetirementObserver, CancellationToken token, int schema = 2)
    {
        ArgumentNullException.ThrowIfNull(actualRetirementObserver);
        RequireScopedSchema(schema);
        ProfileTransferPhotoScopedSyntaxRead? result = null;
        await DecodeStreaming(projection, source, async reader =>
        {
            var data = await ParseScoped(reader, schema).ConfigureAwait(false);
            ValidateParsedScopedSyntax(data, reader.FrameLength, token, schema);
            result = new(data, reader.FrameLength); projection.RememberActualProducedData(result);
        }, token, actualRetirementObserver, actualCompletedContentLength).ConfigureAwait(false);
        return result ?? throw Invalid();
    }
    public static async Task<ProfileTransferPhotoControlSyntaxRead> ReadControlSyntaxStreamingAsync(
        ProfileTransferDocumentProjection projection, IProfileTransferCaptureArchiveCopiedSource source,
        long actualCompletedContentLength, Action<Exception> actualRetirementObserver, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualRetirementObserver);
        ProfileTransferPhotoControlSyntaxRead? result = null;
        await DecodeStreaming(projection, source, async reader =>
        {
            var data = await ParseControl(reader).ConfigureAwait(false);
            ValidateParsedControlSyntax(data, reader.FrameLength);
            result = new(data, reader.FrameLength); projection.RememberActualProducedData(result);
        }, token, actualRetirementObserver, actualCompletedContentLength).ConfigureAwait(false);
        return result ?? throw Invalid();
    }
    // Photo14 is the catalog122 authenticated sidecar purpose. Existing
    // recovery/control and older scoped purposes retain their original rules.
    private static void RequireCurrentActionsPhotoSidecar(ProfileTransferPhotoScopedArchiveData data, int schema)
    {
        if (schema is not (MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope)) return;
        var p = data.Provenance;
        if (p.SelfReference.Root != ProfileTransferAssetRootKind.ContactPhotoCache ||
            p.SelfReference.Type != ProfileTransferAssetType.AuthenticatedPhotoSidecar ||
            data.Variant != ProfileTransferPhotoScopedVariant.PublishedPair ||
            p.SourceForm != ProfileTransferPhotoSourceForm.AuthenticatedEnvelope) throw Invalid();
    }
    private static void ValidateParsedScopedSyntax(ProfileTransferPhotoScopedArchiveData data,
        long declaredLength, CancellationToken token, int schema)
    {
        RequireCurrentActionsPhotoSidecar(data, schema);
        var length = MeasureScopedFields(data, token); var p = data.Provenance;
        Defined(p.SourceRole); Defined(p.SourceForm); Defined(p.DirectoryForm); Defined(p.Resolution);
        Defined(p.Authentication); Defined(p.Integrity); Defined(p.GenerationRelation); Defined(p.ContextAvailability);
        Defined(p.SourceUriRedaction); Defined(p.SourceHistoryStatus); Defined(p.MaterialKind); Defined(p.ImageAgreement);
        Reference(p.SelfReference);
        if (p.DirectoryForm == ProfileTransferPhotoDirectoryForm.RootMarker ||
            (p.SourceForm == ProfileTransferPhotoSourceForm.AuthenticatedEnvelope) !=
                (p.Authentication == ProfileTransferPhotoAuthentication.AuthenticatedEnvelope) ||
            p.SourceForm == ProfileTransferPhotoSourceForm.PlaintextLegacy &&
                p.Authentication != ProfileTransferPhotoAuthentication.UnauthenticatedPlaintext ||
            (data.Fields[12].Presence == ProfileTransferPhotoPresence.Present) !=
                (p.SourceUriRedaction == ProfileTransferPhotoSourceUriRedaction.PrivateSourceUriRedacted)) throw Invalid();
        Role(p.SourceRole, p.SelfReference, p.HistoryEpisode);
        var mask = ScopedMask(p);
        length = Add(length, 71L * Count(mask & 15) + ((mask & 16) != 0 ? 51 : 0) + ((mask & 32) != 0 ? 48 : 0));
        if (p.MaterialKind == ProfileTransferPhotoMaterialKind.None)
        {
            if (p.Material is not null || p.Integrity != ProfileTransferPhotoIntegrity.ImageAbsent ||
                p.ImageAgreement != ProfileTransferPhotoImageAgreement.NotApplicable) throw Invalid();
        }
        else
        {
            var material = p.Material ?? throw Invalid(); Reference(material.Reference);
            if (material.ObservedLength < 0 || material.ObservedLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                !Hex(material.ComputedSha256) || material.Reference.PackItemId != p.SelfReference.PackItemId ||
                material.Reference.ArchiveOperationNamespace != p.SelfReference.ArchiveOperationNamespace ||
                material.Reference.Root != p.SelfReference.Root ||
                material.Reference.RecordOrdinal >= p.SelfReference.RecordOrdinal) throw Invalid();
            if (p.MaterialKind == ProfileTransferPhotoMaterialKind.AdmittedImage)
            {
                if (material.ObservedMediaType is not { } media || !Enum.IsDefined(media) ||
                    material.ObservedLength != data.Fields[5].Integer || material.ObservedLength > MaximumImageBytes ||
                    material.Reference.Type != (material.Reference.Root == ProfileTransferAssetRootKind.ContactPhotoCache ?
                        ProfileTransferAssetType.PhotoImage : ProfileTransferAssetType.HistoricalBlob)) throw Invalid();
                if (p.Integrity == ProfileTransferPhotoIntegrity.StoredDigestMatched)
                { if (data.Fields[8].Presence != ProfileTransferPhotoPresence.Present || data.Fields[8].Text != material.ComputedSha256) throw Invalid(); }
                else if (p.Integrity != ProfileTransferPhotoIntegrity.NoStoredImageDigest ||
                    data.Fields[8].Presence is not (ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Null)) throw Invalid();
                var known = DeclaredMedia(data.Fields[4].Text!);
                if (known is null)
                { if (p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAgreesDeclaredTypeUnrecognized) throw Invalid(); }
                else if (p.ImageAgreement != ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree ||
                    known != "application/octet-stream" && known != Media(media)) throw Invalid();
                length = Add(length, 115);
            }
            else
            {
                if (material.ObservedMediaType is not null || p.Integrity != ProfileTransferPhotoIntegrity.UnpublishedBytesOnly ||
                    p.ImageAgreement != ProfileTransferPhotoImageAgreement.NotApplicable ||
                    material.Reference.Type != (material.Reference.Root == ProfileTransferAssetRootKind.ContactPhotoCache ?
                        ProfileTransferAssetType.RemovalOrHistoricalPhoto : ProfileTransferAssetType.HistoricalBlob)) throw Invalid();
                length = Add(length, 114);
            }
        }
        ValidateParsedAnchors(p.ContactSql, p.AccountSql, p.RemovalPreimageSql, p.RemovalIntentSql,
            p.AccountDocument, p.HistoryEpisode, schema == StopRetentionAndVcardOriginFormat.PhotoScope ? StopRetentionAndVcardOriginFormat.SourceCatalog : schema == MailSubscriptionCurrentActionsFormat.PhotoScope ? MailSubscriptionCurrentActionsFormat.SourceCatalog : schema == MailCleaningCohortStorageFormat.PhotoScope ? MailCleaningCohortStorageFormat.SourceCatalog : schema == MimeCleaningProtectionEvidenceFormat.PhotoScope ? MimeCleaningProtectionEvidenceFormat.SourceCatalog : schema == 11 ? MailFutureRoutingLedgerStorageFormat.MinimumCatalog : schema == 10 ? ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog : schema == 9 ? ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog : schema == 8 ? ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog : schema == 7 ? 114 : schema == 6 ? 113 : schema == 5 ? 112 : schema == 4 ? 111 : schema == 3 ? 110 : 0);
        ValidateMatrix(data);
        var expectedType = p.SelfReference.Root == ProfileTransferAssetRootKind.HistoricalRecovery ?
            ProfileTransferAssetType.RecoveryMetadata : data.Variant == ProfileTransferPhotoScopedVariant.PublishedPair &&
            p.SourceForm == ProfileTransferPhotoSourceForm.AuthenticatedEnvelope ?
                ProfileTransferAssetType.AuthenticatedPhotoSidecar : ProfileTransferAssetType.RemovalOrHistoricalPhoto;
        if (p.SelfReference.Type != expectedType || length != declaredLength) throw Invalid();
    }
    private static void ValidateParsedControlSyntax(ProfileTransferPhotoControlArchiveData data, long declaredLength)
    {
        var p = data.Provenance; Defined(p.SourceRole); Defined(p.DirectoryForm); Defined(p.Kind); Defined(p.SourceFormat);
        Role(p.SourceRole, p.SelfReference, p.HistoryEpisode);
        if (p.SelfReference.Type != (p.SelfReference.Root == ProfileTransferAssetRootKind.ContactPhotoCache ?
            ProfileTransferAssetType.RemovalOrHistoricalPhoto : ProfileTransferAssetType.RecoveryMetadata)) throw Invalid();
        var format = (int)p.SourceFormat;
        if (format <= 3 && (p.Kind != ProfileTransferPhotoControlKind.RootRemovalIntent ||
            p.DirectoryForm != ProfileTransferPhotoDirectoryForm.RootMarker || p.RelatedRootControl is not null) ||
            format == 4 && (p.Kind != ProfileTransferPhotoControlKind.AccountPendingMarker ||
                p.DirectoryForm == ProfileTransferPhotoDirectoryForm.RootMarker)) throw Invalid();
        for (var index = 0; index < 4; index++)
        {
            var present = index == 0 || index == 1 && format is 2 or 3 || index >= 2 && format == 3;
            if (data.Presences[index] != (present ? ProfileTransferPhotoPresence.Present : ProfileTransferPhotoPresence.Absent)) throw Invalid();
        }
        if (p.RelatedRootControl is { } related)
        {
            Reference(related);
            if (related.PackItemId != p.SelfReference.PackItemId ||
                related.ArchiveOperationNamespace != p.SelfReference.ArchiveOperationNamespace ||
                related.Root != p.SelfReference.Root || related.Type != p.SelfReference.Type ||
                related.RecordOrdinal >= p.SelfReference.RecordOrdinal) throw Invalid();
        }
        ValidateParsedAnchors(null, null, p.RemovalPreimageSql, p.RemovalIntentSql,
            p.AccountDocument, p.HistoryEpisode);
        var mask = ControlMask(p);
        var length = 115 + ((mask & 1) != 0 ? 51 : 0) + ((mask & 2) != 0 ? 48 : 0) +
            71 * Count((mask >> 2) & 3) + ((mask & 16) != 0 ? 74 : 0);
        if (length != declaredLength) throw Invalid();
    }

    private static void ValidateParsedAnchors(ProfileTransferPhotoSqlAnchor? contact,
        ProfileTransferPhotoSqlAnchor? account, ProfileTransferPhotoSqlAnchor? preimage,
        ProfileTransferPhotoSqlAnchor? intent, ProfileTransferPhotoDocumentAnchor? document,
        ProfileTransferPhotoHistoryAnchor? history, int catalog = 0)
    {
        ProfileTransferPhotoSqlAnchor?[] anchors = [contact, account, preimage, intent];
        ProfileTransferPhotoSqlAnchor? first = null;
        for (var index = 0; index < anchors.Length; index++)
        {
            if (anchors[index] is not { } anchor) continue;
            if (!Hex(anchor.ManifestItemId) || anchor.SourceNamespaceOrdinal < 0 || (catalog != 0 ? anchor.Catalog != catalog : anchor.Catalog is < 94 or > 109) ||
                catalog == 0 && anchor.SourceNamespaceOrdinal == 0 && anchor.Catalog is not (97 or 98 or 99 or 100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109) || anchor.TableOrdinal >= 128 ||
                anchor.SourceRowOrdinal < 0 || anchor.SourcePageOrdinal < 0 ||
                anchor.SourcePageOrdinal > anchor.SourceRowOrdinal) throw Invalid();
            if (first is not null && (first.SourceNamespaceOrdinal != anchor.SourceNamespaceOrdinal ||
                first.Catalog != anchor.Catalog)) throw Invalid();
            first ??= anchor;
            for (var prior = 0; prior < index; prior++)
                if (anchors[prior] is { } a && (a == anchor || a.TableOrdinal == anchor.TableOrdinal ||
                    anchor.SourceNamespaceOrdinal == 0 && a.ManifestItemId == anchor.ManifestItemId)) throw Invalid();
        }
        if (catalog != 0 && first is null) throw Invalid();
        if (document is not null)
        {
            Defined(document.DocumentRole); Defined(document.Collection);
            if (!Hex(document.ManifestItemId) || document.SourceNamespaceOrdinal < 0 || document.DefinitionOrdinal != 1 ||
                document.DocumentRole is not (ProfileTransferDocumentRole.Current or ProfileTransferDocumentRole.PreparedTemporary) ||
                document.SourceOccurrence is < 0 or >= ProfileTransferDocumentArchiveCodec.MaximumFacts ||
                document.DocumentRole == ProfileTransferDocumentRole.Current && document.SourceOccurrence != 0 ||
                document.RowOrdinal is < 0 or >= 4096) throw Invalid();
        }
        if (history is not null && (!Hex(history.ContainerItemId) || history.SourceNamespaceOrdinal <= 0 ||
            history.EpisodeOrdinal < 0)) throw Invalid();
    }

    public static ProfileTransferPhotoScopedArchiveData DecodeScoped(ProfileTransferDocumentProjection projection,
        ReadOnlyMemory<byte> heldInput, ProfileTransferPhotoArchiveGraph completedGraph, CancellationToken token, int schema = 2)
    {
        ArgumentNullException.ThrowIfNull(projection); ArgumentNullException.ThrowIfNull(completedGraph);
        RequireScopedSchema(schema);
        return projection.RunCapture(() =>
        {
            var reader = new MemoryReader(projection, heldInput, token);
            // Every MemoryReader operation completes synchronously. This does
            // not block on a provider/native/caller source task.
            var data = ParseScoped(reader, schema).GetAwaiter().GetResult();
            FinishScoped(projection, data, completedGraph, reader.FrameLength, token, schema);
            projection.RememberActualProducedData(data); return data;
        });
    }
    public static ProfileTransferPhotoControlArchiveData DecodeControl(ProfileTransferDocumentProjection projection,
        ReadOnlyMemory<byte> heldInput, ProfileTransferPhotoArchiveGraph completedGraph, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(projection); ArgumentNullException.ThrowIfNull(completedGraph);
        return projection.RunCapture(() =>
        {
            var reader = new MemoryReader(projection, heldInput, token); var data = ParseControl(reader).GetAwaiter().GetResult();
            FinishControl(projection, data, completedGraph, reader.FrameLength, token);
            projection.RememberActualProducedData(data); return data;
        });
    }
    public static async Task<ProfileTransferPhotoScopedArchiveData> DecodeScopedStreamingAsync(ProfileTransferDocumentProjection projection,
        IProfileTransferCaptureArchiveCopiedSource source, ProfileTransferPhotoArchiveGraph completedGraph, CancellationToken token, int schema = 2)
    {
        RequireScopedSchema(schema);
        ProfileTransferPhotoScopedArchiveData? result = null;
        await DecodeStreaming(projection, source, async reader =>
        {
            result = await ParseScoped(reader, schema).ConfigureAwait(false);
            FinishScoped(projection, result, completedGraph, reader.FrameLength, token, schema); projection.RememberActualProducedData(result);
        }, token).ConfigureAwait(false); return result!;
    }
    public static async Task<ProfileTransferPhotoControlArchiveData> DecodeControlStreamingAsync(ProfileTransferDocumentProjection projection,
        IProfileTransferCaptureArchiveCopiedSource source, ProfileTransferPhotoArchiveGraph completedGraph, CancellationToken token)
    {
        ProfileTransferPhotoControlArchiveData? result = null;
        await DecodeStreaming(projection, source, async reader =>
        {
            result = await ParseControl(reader).ConfigureAwait(false);
            FinishControl(projection, result, completedGraph, reader.FrameLength, token); projection.RememberActualProducedData(result);
        }, token).ConfigureAwait(false); return result!;
    }
    private static async Task DecodeStreaming(ProfileTransferDocumentProjection projection, IProfileTransferCaptureArchiveCopiedSource source,
        Func<Reader, Task> parse, CancellationToken token, Action<Exception>? actualRetirementObserver = null,
        long? actualCompletedContentLength = null)
    {
        ArgumentNullException.ThrowIfNull(projection); ArgumentNullException.ThrowIfNull(source);
        if (actualCompletedContentLength is < 20 or > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Invalid();
        var state = new ReadState(source, actualCompletedContentLength); projection.RememberActualProducedData(state);
        state.ActualConsumer = projection.ConsumeAsync(async () =>
        {
            try
            {
                state.Memory = WireMemory.Register(state, input: true); state.Memory.Allocate();
                var reader = new StreamingReader(projection, state, token); state.Reader = reader;
                await parse(reader).ConfigureAwait(false);
            }
            catch (Exception error) { state.BodyFailure ??= error; projection.RecordBodyFailure(error); }
            finally
            {
                try
                {
                    state.ActualJoin = source.JoinBorrowedMemoryAsync() ?? throw Invalid(); await state.ActualJoin.ConfigureAwait(false);
                    if (state.Memory is not null) await state.Memory.CloseAfterActualJoinAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    state.RetirementFailure ??= error;
                    // The new syntax-only caller receives the genuine cleanup
                    // B before its enclosing producer classifies the outward
                    // failure. Ordinary full-graph readers use the null route.
                    if (actualRetirementObserver is not null)
                        try { actualRetirementObserver(error); }
                        catch (Exception observerFailure)
                        { state.BodyFailure ??= observerFailure; projection.RecordBodyFailure(observerFailure); }
                }
            }
            ThrowFirst(state.BodyFailure, null);
        });
        await state.ActualConsumer.ConfigureAwait(false);
        ThrowFirst(state.BodyFailure, state.RetirementFailure);
    }
    private static void FinishScoped(ProfileTransferDocumentProjection projection, ProfileTransferPhotoScopedArchiveData data,
        ProfileTransferPhotoArchiveGraph graph, long length, CancellationToken token, int schema)
    {
        if (graph.CompletedSelf is null || MeasureScoped(data, graph, token, schema) != length) throw Invalid();
        ValidateProjectedRows(projection, graph, token);
    }
    private static void FinishControl(ProfileTransferDocumentProjection projection, ProfileTransferPhotoControlArchiveData data,
        ProfileTransferPhotoArchiveGraph graph, long length, CancellationToken token)
    {
        if (graph.CompletedSelf is null || MeasureControl(data, graph, token) != length) throw Invalid();
        ValidateProjectedRows(projection, graph, token);
    }

    private static async Task<int> ParseHeader(Reader r, string magic, int version, int count, int minimum)
    {
        for (var index = 0; index < 8; index++) if (await r.ByteAsync().ConfigureAwait(false) != magic[index]) throw Invalid();
        if (await r.NumberAsync(2).ConfigureAwait(false) != version) throw Invalid();
        var variant = await r.ByteAsync().ConfigureAwait(false); if (await r.ByteAsync().ConfigureAwait(false) != 0) throw Invalid();
        var length = await r.NumberAsync(8).ConfigureAwait(false); if (length < minimum || length > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Invalid();
        r.SetFrameLength(length); if (await r.ByteAsync().ConfigureAwait(false) != count) throw Invalid(); return variant;
    }
    private static async Task<ProfileTransferPhotoScopedArchiveData> ParseScoped(Reader r, int schema)
    {
        RequireScopedSchema(schema);
        var variant = (ProfileTransferPhotoScopedVariant)await ParseHeader(r, schema == StopRetentionAndVcardOriginFormat.PhotoScope ? "TPPH0015" : schema == MailSubscriptionCurrentActionsFormat.PhotoScope ? "TPPH0014" : schema == MailCleaningCohortStorageFormat.PhotoScope ? "TPPH0013" : schema == MimeCleaningProtectionEvidenceFormat.PhotoScope ? "TPPH0012" : schema == 11 ? "TPPH0011" : schema == 10 ? "TPPH0010" : schema == 9 ? "TPPH0009" : schema == 8 ? "TPPH0008" : schema == 7 ? "TPPH0007" : schema == 6 ? "TPPH0006" : schema == 5 ? "TPPH0005" : schema == 4 ? "TPPH0004" : schema == 3 ? "TPPH0003" : "TPPH0002", schema, 13, 208).ConfigureAwait(false); Defined(variant);
        var fields = new ProfileTransferPhotoArchiveField[13];
        for (var ordinal = 0; ordinal < 13; ordinal++)
        {
            if (await r.ByteAsync().ConfigureAwait(false) != ordinal) throw Invalid();
            var presence = (ProfileTransferPhotoPresence)await r.ByteAsync().ConfigureAwait(false); Defined(presence);
            string? text = null; var integer = 0; DateTimeOffset timestamp = default;
            if (Kind(ordinal) == ProfileTransferPhotoFieldKind.Text) text = await r.TextAsync(presence).ConfigureAwait(false);
            else if (Kind(ordinal) == ProfileTransferPhotoFieldKind.Integer) integer = checked((int)await r.NumberAsync(4).ConfigureAwait(false));
            else if (Kind(ordinal) == ProfileTransferPhotoFieldKind.Timestamp)
            {
                var ticks = await r.NumberAsync(8).ConfigureAwait(false); var offset = await r.NumberAsync(2).ConfigureAwait(false);
                if (offset is < -840 or > 840) throw Invalid();
                timestamp = new DateTimeOffset(ticks, TimeSpan.FromMinutes(offset));
            }
            fields[ordinal] = new(Names[ordinal], Kind(ordinal), presence, text, integer, timestamp);
        }
        var sourceRole = (ProfileTransferPhotoSourceRole)await r.ByteAsync().ConfigureAwait(false);
        var sourceForm = (ProfileTransferPhotoSourceForm)await r.ByteAsync().ConfigureAwait(false);
        var directory = (ProfileTransferPhotoDirectoryForm)await r.ByteAsync().ConfigureAwait(false);
        var resolution = (ProfileTransferPhotoResolution)await r.ByteAsync().ConfigureAwait(false);
        var authentication = (ProfileTransferPhotoAuthentication)await r.ByteAsync().ConfigureAwait(false);
        var integrity = (ProfileTransferPhotoIntegrity)await r.ByteAsync().ConfigureAwait(false);
        var generation = (ProfileTransferPhotoGenerationRelation)await r.ByteAsync().ConfigureAwait(false);
        var context = (ProfileTransferPhotoContextAvailability)await r.ByteAsync().ConfigureAwait(false);
        var redaction = (ProfileTransferPhotoSourceUriRedaction)await r.ByteAsync().ConfigureAwait(false);
        if (await r.ByteAsync().ConfigureAwait(false) != 1) throw Invalid();
        var status = (ProfileTransferPhotoSourceHistoryStatus)await r.ByteAsync().ConfigureAwait(false);
        var materialKind = (ProfileTransferPhotoMaterialKind)await r.ByteAsync().ConfigureAwait(false); Defined(materialKind);
        var agreement = (ProfileTransferPhotoImageAgreement)await r.ByteAsync().ConfigureAwait(false);
        var mask = (int)await r.Unsigned16Async().ConfigureAwait(false); if ((mask & ~63) != 0) throw Invalid();
        var self = await ParseReference(r).ConfigureAwait(false); ProfileTransferPhotoMaterialObservation? material = null;
        if (materialKind != ProfileTransferPhotoMaterialKind.None)
        {
            var reference = await ParseReference(r).ConfigureAwait(false); var length = await r.NumberAsync(8).ConfigureAwait(false);
            ProfileTransferPhotoObservedMediaType? media = materialKind == ProfileTransferPhotoMaterialKind.AdmittedImage ?
                (ProfileTransferPhotoObservedMediaType)await r.ByteAsync().ConfigureAwait(false) : null;
            material = new(reference, length, await r.HexAsync().ConfigureAwait(false), media);
        }
        var contact = (mask & 1) != 0 ? await ParseSql(r).ConfigureAwait(false) : null;
        var account = (mask & 2) != 0 ? await ParseSql(r).ConfigureAwait(false) : null;
        var preimage = (mask & 4) != 0 ? await ParseSql(r).ConfigureAwait(false) : null;
        var intent = (mask & 8) != 0 ? await ParseSql(r).ConfigureAwait(false) : null;
        var document = (mask & 16) != 0 ? await ParseDocument(r).ConfigureAwait(false) : null;
        var history = (mask & 32) != 0 ? await ParseHistory(r).ConfigureAwait(false) : null;
        await r.CompleteAsync().ConfigureAwait(false);
        return new(variant, fields, new(sourceRole, sourceForm, directory, resolution, authentication, integrity, generation,
            context, redaction, status, materialKind, agreement, self, material, contact, account, preimage, intent, document, history));
    }
    private static async Task<ProfileTransferPhotoControlArchiveData> ParseControl(Reader r)
    {
        if (await ParseHeader(r, "TPPM0001", 1, 4, 115).ConfigureAwait(false) != 1) throw Invalid();
        var presences = new ProfileTransferPhotoPresence[4];
        for (var ordinal = 0; ordinal < 4; ordinal++)
        {
            if (await r.ByteAsync().ConfigureAwait(false) != ordinal) throw Invalid();
            presences[ordinal] = (ProfileTransferPhotoPresence)await r.ByteAsync().ConfigureAwait(false);
            if (await r.ByteAsync().ConfigureAwait(false) != 1) throw Invalid();
        }
        var role = (ProfileTransferPhotoSourceRole)await r.ByteAsync().ConfigureAwait(false);
        var directory = (ProfileTransferPhotoDirectoryForm)await r.ByteAsync().ConfigureAwait(false);
        var kind = (ProfileTransferPhotoControlKind)await r.ByteAsync().ConfigureAwait(false);
        var format = (ProfileTransferPhotoControlSourceFormat)await r.ByteAsync().ConfigureAwait(false);
        if (await r.ByteAsync().ConfigureAwait(false) != 3 || await r.ByteAsync().ConfigureAwait(false) != 0 || await r.ByteAsync().ConfigureAwait(false) != 1) throw Invalid();
        var mask = await r.ByteAsync().ConfigureAwait(false); if ((mask & ~31) != 0) throw Invalid();
        var self = await ParseReference(r).ConfigureAwait(false);
        var document = (mask & 1) != 0 ? await ParseDocument(r).ConfigureAwait(false) : null;
        var history = (mask & 2) != 0 ? await ParseHistory(r).ConfigureAwait(false) : null;
        var preimage = (mask & 4) != 0 ? await ParseSql(r).ConfigureAwait(false) : null;
        var intent = (mask & 8) != 0 ? await ParseSql(r).ConfigureAwait(false) : null;
        var related = (mask & 16) != 0 ? await ParseReference(r).ConfigureAwait(false) : null;
        await r.CompleteAsync().ConfigureAwait(false);
        return new(new(role, directory, kind, format, self, document, history, preimage, intent, related), presences);
    }
    private static async Task<ProfileTransferAssetRecordReference> ParseReference(Reader r)
    {
        var item = await r.HexAsync().ConfigureAwait(false); var ns = await r.HexAsync().ConfigureAwait(false);
        var root = (ProfileTransferAssetRootKind)await r.ByteAsync().ConfigureAwait(false); var type = (ProfileTransferAssetType)await r.ByteAsync().ConfigureAwait(false);
        return new(item, ns, root, await r.NumberAsync(8).ConfigureAwait(false), type);
    }
    private static async Task<ProfileTransferPhotoSqlAnchor> ParseSql(Reader r)
    {
        var item = await r.HexAsync().ConfigureAwait(false); var ns = await r.NumberAsync(8).ConfigureAwait(false);
        var catalog = checked((int)await r.NumberAsync(4).ConfigureAwait(false)); var table = checked((ushort)await r.Unsigned16Async().ConfigureAwait(false));
        var row = await r.NumberAsync(8).ConfigureAwait(false); var page = await r.NumberAsync(8).ConfigureAwait(false);
        var present = await r.ByteAsync().ConfigureAwait(false); var id = await r.NumberAsync(8).ConfigureAwait(false);
        if (present > 1 || present == 0 && id != 0) throw Invalid(); return new(item, ns, catalog, table, row, page, present == 0 ? null : id);
    }
    private static async Task<ProfileTransferPhotoDocumentAnchor> ParseDocument(Reader r)
    {
        var item = await r.HexAsync().ConfigureAwait(false); var ns = await r.NumberAsync(8).ConfigureAwait(false);
        var definition = await r.ByteAsync().ConfigureAwait(false); var role = (ProfileTransferDocumentRole)await r.ByteAsync().ConfigureAwait(false);
        var occurrence = checked((int)await r.NumberAsync(4).ConfigureAwait(false)); var collection = (ProfileTransferPhotoDocumentCollection)await r.ByteAsync().ConfigureAwait(false);
        return new(item, ns, definition, role, occurrence, collection, checked((int)await r.NumberAsync(4).ConfigureAwait(false)));
    }
    private static async Task<ProfileTransferPhotoHistoryAnchor> ParseHistory(Reader r) => new(
        await r.HexAsync().ConfigureAwait(false), await r.NumberAsync(8).ConfigureAwait(false), await r.NumberAsync(8).ConfigureAwait(false));

    private sealed class ReadState(IProfileTransferCaptureArchiveCopiedSource source, long? actualCompletedContentLength = null)
    {
        internal readonly IProfileTransferCaptureArchiveCopiedSource Source = source;
        internal readonly long? ActualCompletedContentLength = actualCompletedContentLength;
        internal Reader? Reader;
        internal WireMemory? Memory;
        internal Task<int>? ActualRead;
        internal Task? ActualJoin, ActualConsumer;
        internal Exception? BodyFailure, RetirementFailure;
    }
    private abstract class Reader
    {
        protected readonly ProfileTransferDocumentProjection Projection;
        protected readonly CancellationToken Token;
        protected readonly byte[] Scalar;
        protected long Position;
        private long retainedTextBytes;
        internal long FrameLength { get; private set; } = ProfileTransferEnvelopeLimits.MaximumPayloadBytes;
        protected Reader(ProfileTransferDocumentProjection projection, CancellationToken token, byte[]? separateScalar = null)
        { Projection = projection; Token = token; Scalar = separateScalar ?? projection.Memory.AllocateBytes(32); }
        internal virtual void SetFrameLength(long length) { if (Position != 20 || length < Position) throw Invalid(); FrameLength = length; }
        protected void AdmitRead(int count)
        { Token.ThrowIfCancellationRequested(); if (count < 0 || count > FrameLength - Position) throw Invalid(); }
        protected abstract ValueTask ReadAsync(Memory<byte> target);
        internal async ValueTask<byte> ByteAsync() { await ReadAsync(Scalar.AsMemory(0, 1)).ConfigureAwait(false); return Scalar[0]; }
        internal async ValueTask<long> NumberAsync(int width)
        {
            await ReadAsync(Scalar.AsMemory(0, width)).ConfigureAwait(false);
            return width switch { 2 => BinaryPrimitives.ReadInt16LittleEndian(Scalar), 4 => BinaryPrimitives.ReadInt32LittleEndian(Scalar),
                8 => BinaryPrimitives.ReadInt64LittleEndian(Scalar), _ => throw Invalid() };
        }
        internal async ValueTask<ushort> Unsigned16Async()
        { await ReadAsync(Scalar.AsMemory(0, 2)).ConfigureAwait(false); return BinaryPrimitives.ReadUInt16LittleEndian(Scalar); }
        internal async ValueTask<string> HexAsync()
        { await ReadAsync(Scalar).ConfigureAwait(false); return Convert.ToHexStringLower(Scalar); }
        internal async ValueTask<string?> TextAsync(ProfileTransferPhotoPresence presence)
        {
            var bytes = await NumberAsync(8).ConfigureAwait(false);
            if (presence is ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Null)
            { if (bytes != -1) throw Invalid(); return null; }
            if (bytes < 0 || bytes > int.MaxValue || bytes > FrameLength - Position ||
                (presence == ProfileTransferPhotoPresence.Empty) != (bytes == 0)) throw Invalid();
            var result = await DecodeTextAsync(bytes).ConfigureAwait(false);
            retainedTextBytes = checked(retainedTextBytes + result.Length * 2L);
            return result;
        }
        protected int RemainingTextCharacters => checked((int)((MaximumDecodedTextUtf16Bytes - retainedTextBytes) / 2));
        protected void AdmitTextAllocation(int temporaryCharacters, int replacedCharacters, int finalStringCharacters)
        {
            if (temporaryCharacters < 0 || replacedCharacters < 0 || finalStringCharacters < 0 ||
                finalStringCharacters > RemainingTextCharacters || temporaryCharacters > RemainingTextCharacters ||
                checked(retainedTextBytes + temporaryCharacters * 2L + replacedCharacters * 2L + finalStringCharacters * 2L) > MaximumConcurrentTextUtf16Bytes) throw Invalid();
        }
        protected abstract ValueTask<string> DecodeTextAsync(long bytes);
        internal abstract ValueTask CompleteAsync();
    }
    private sealed class MemoryReader : Reader
    {
        private readonly ReadOnlyMemory<byte> input;
        internal MemoryReader(ProfileTransferDocumentProjection projection, ReadOnlyMemory<byte> input, CancellationToken token) : base(projection, token)
        { this.input = input; }
        internal override void SetFrameLength(long length) { base.SetFrameLength(length); if (length != input.Length) throw Invalid(); }
        protected override ValueTask ReadAsync(Memory<byte> target)
        {
            AdmitRead(target.Length); if (target.Length > input.Length - Position) throw Invalid();
            input.Span.Slice(checked((int)Position), target.Length).CopyTo(target.Span); Position += target.Length; return ValueTask.CompletedTask;
        }
        protected override ValueTask<string> DecodeTextAsync(long bytes)
        {
            AdmitRead(checked((int)bytes)); if (bytes > input.Length - Position) throw Invalid();
            var raw = input.Span.Slice(checked((int)Position), checked((int)bytes));
            var count = Utf8.GetCharCount(raw); AdmitTextAllocation(count, 0, count);
            var characters = Projection.AllocateCharacters(count); Exception? first = null; string? result = null;
            try
            {
                if (Utf8.GetChars(raw, characters) != count) throw Invalid();
                result = new string(characters); Position += bytes;
            }
            catch (Exception error) { first = error; Projection.RecordBodyFailure(error); }
            finally { try { Projection.RetireTemporary(characters); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return ValueTask.FromResult(result!);
        }
        internal override ValueTask CompleteAsync()
        { Token.ThrowIfCancellationRequested(); if (Position != FrameLength || Position != input.Length) throw Invalid(); return ValueTask.CompletedTask; }
    }
    private sealed class StreamingReader : Reader
    {
        private readonly ReadState state;
        private readonly byte[] chunk;
        private int offset, available;
        internal StreamingReader(ProfileTransferDocumentProjection projection, ReadState state, CancellationToken token) : base(projection, token, state.Memory!.Scalar!)
        { this.state = state; chunk = state.Memory.Chunk!; }
        internal override void SetFrameLength(long length)
        {
            // The syntax-only receiver supplies the length of its genuinely
            // completed TPAP record. A header cannot enlarge that held source
            // extent before any declared text length reaches a char factory.
            if (state.ActualCompletedContentLength is { } actual && length != actual) throw Invalid();
            base.SetFrameLength(length);
        }
        private async ValueTask FillAsync()
        {
            Token.ThrowIfCancellationRequested(); if (offset != available) throw Invalid();
            state.ActualRead = state.Source.ReadCopiedAsync(chunk, Token) ?? throw Invalid();
            var count = await state.ActualRead.ConfigureAwait(false); if (count < 0 || count > chunk.Length) throw Invalid();
            offset = 0; available = count;
        }
        protected override async ValueTask ReadAsync(Memory<byte> target)
        {
            AdmitRead(target.Length); var copied = 0;
            while (copied < target.Length)
            {
                if (offset == available) await FillAsync().ConfigureAwait(false); if (available == 0) throw Invalid();
                var count = Math.Min(available - offset, target.Length - copied);
                chunk.AsMemory(offset, count).CopyTo(target.Slice(copied, count)); copied += count; offset += count; Position += count;
            }
        }
        protected override async ValueTask<string> DecodeTextAsync(long bytes)
        {
            if (bytes > FrameLength - Position) throw Invalid();
            if (bytes == 0) return string.Empty;
            var maximumCharacters = RemainingTextCharacters;
            if (maximumCharacters == 0) throw Invalid();
            var capacity = checked((int)Math.Min(Math.Min(bytes, 65536), maximumCharacters));
            AdmitTextAllocation(capacity, 0, capacity);
            var characters = Projection.AllocateCharacters(capacity);
            var decoder = Utf8.GetDecoder(); var remaining = bytes; var usedCharacters = 0;
            Exception? first = null; string? result = null;
            try
            {
                while (remaining > 0)
                {
                    Token.ThrowIfCancellationRequested();
                    if (offset == available) await FillAsync().ConfigureAwait(false); if (available == 0) throw Invalid();
                    if (characters.Length - usedCharacters < 2 && characters.Length < maximumCharacters)
                    {
                        var next = checked((int)Math.Min(maximumCharacters, characters.Length * 2L));
                        AdmitTextAllocation(next, characters.Length, next);
                        var replacement = Projection.AllocateCharacters(next);
                        characters.AsSpan(0, usedCharacters).CopyTo(replacement);
                        var previous = characters; characters = replacement;
                        Projection.RetireTemporary(previous);
                    }
                    var count = checked((int)Math.Min(remaining, available - offset));
                    decoder.Convert(chunk.AsSpan(offset, count), characters.AsSpan(usedCharacters), remaining == count,
                        out var consumed, out var produced, out var completed);
                    offset += consumed; Position += consumed; remaining -= consumed; usedCharacters += produced;
                    if (remaining == 0) { if (!completed) throw Invalid(); break; }
                    if (consumed == 0 && produced == 0 || usedCharacters == characters.Length)
                    {
                        var next = checked((int)Math.Min(maximumCharacters, characters.Length * 2L));
                        if (next <= characters.Length) throw Invalid();
                        AdmitTextAllocation(next, characters.Length, next);
                        var replacement = Projection.AllocateCharacters(next);
                        characters.AsSpan(0, usedCharacters).CopyTo(replacement);
                        // The source only borrows the separate WireMemory chunk.
                        // Both arrays remain projection-owned if old retirement
                        // fails; no native borrower receives either char array.
                        var previous = characters; characters = replacement;
                        Projection.RetireTemporary(previous);
                    }
                }
                AdmitTextAllocation(characters.Length, 0, usedCharacters);
                result = new string(characters, 0, usedCharacters);
            }
            catch (Exception error) { first = error; Projection.RecordBodyFailure(error); }
            finally { try { Projection.RetireTemporary(characters); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result!;
        }
        internal override async ValueTask CompleteAsync()
        {
            Token.ThrowIfCancellationRequested(); if (Position != FrameLength || offset != available) throw Invalid();
            // Read one actual EOF byte, using preowned scalar memory. This is
            // not an inferred EOF from a declared frame or a successful parse.
            state.ActualRead = state.Source.ReadCopiedAsync(Scalar.AsMemory(0, 1), Token) ?? throw Invalid();
            if (await state.ActualRead.ConfigureAwait(false) != 0) throw Invalid();
        }
    }
}
