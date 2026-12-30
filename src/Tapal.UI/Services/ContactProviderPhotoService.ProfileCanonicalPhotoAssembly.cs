using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed partial class ContactProviderPhotoService
{
    private readonly record struct PhotoSqlCoordinate(int Catalog, ushort Table, long Row, long? RowId);
    private sealed partial class LiveSidecarComparison
    {
        private PhotoSqlCoordinate accountCoordinate, contactCoordinate;
        private int canonicalDocumentRow = -1;
        private bool canonicalDocumentReady, canonicalWriterMatches;
        private static PhotoSqlCoordinate Coordinate(ReadOnlyMemory<byte> bytes)
        {
            var h = bytes.Span;
            if (BinaryPrimitives.ReadInt32LittleEndian(h[60..]) != 0) throw PhotoHeld();
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(h[12..]);
            return new(BinaryPrimitives.ReadInt32LittleEndian(h[64..]),
                checked((ushort)BinaryPrimitives.ReadInt32LittleEndian(h[68..])),
                BinaryPrimitives.ReadInt64LittleEndian(h[72..]),
                (flags & 1) != 0 ? BinaryPrimitives.ReadInt64LittleEndian(h[80..]) : null);
        }
        private void ObserveCanonicalSql(ReadOnlyMemory<byte> bytes, bool contactRow)
        { if (contactRow) contactCoordinate = Coordinate(bytes); else accountCoordinate = Coordinate(bytes); }
        private void ObserveCanonicalDocument(ReadOnlyMemory<byte> bytes,
            PhotoContextSpool.ContextRead.DocumentParentObservation actual, bool identityMatches)
        {
            canonicalDocumentRow = checked((int)actual.DocumentRow);
            canonicalDocumentReady = identityMatches && Field(bytes, 4).Numeric == 0 && Field(bytes, 5).Numeric is 0 or 1 &&
                CanonicalGeneration(Field(bytes, 2)) && CanonicalGeneration(Field(bytes, 3));
            canonicalWriterMatches = TextEquals(Field(bytes, 3), metadata!.WriterGeneration);
        }
        private static bool CanonicalGeneration(BorrowedField field)
        {
            if (field.Kind != 3 || field.Presence != 3 || field.Encoding != 1 || field.Bytes.Length != 32) return false;
            var nonzero = false;
            foreach (var value in field.Bytes.Span)
            { if (!(value is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f')) return false; nonzero |= value != '0'; }
            return nonzero;
        }
        internal (PhotoSqlCoordinate Account, PhotoSqlCoordinate Contact, int DocumentRow, bool WriterMatches)
            CopyCanonicalCoordinates()
        {
            _ = CopyResult(); // Actual completed producer and no live parent/command.
            if (sqlAccounts != 1 || sqlConflict || contacts != 1 || contactConflict || witnessConflict ||
                documentAccounts != 1 || terminals != 0 || !canonicalDocumentReady ||
                documentPrincipal != PhotoCapturedValueOutcome.Matching || pointers != 0 || preimages != 0 || intents != 0 ||
                metadata!.ProviderProfileId != "gmail" || metadata.ProviderPrincipalWitness is null ||
                !Guid.TryParseExact(metadata.WriterGeneration, "N", out var writer) || writer == Guid.Empty ||
                metadata.WriterGeneration != writer.ToString("N"))
                throw new NotSupportedException("The captured photo needs removal, legacy, historical or incomplete-context resolution.");
            return (accountCoordinate, contactCoordinate, canonicalDocumentRow, canonicalWriterMatches);
        }
    }

    // This entry is selected only by the same configured coordinator and actual
    // source callback. It emits one inert v2 metadata record after its real image.
    internal async Task CaptureCanonicalCurrentPhotoPairAsync(ProfileMutationReadLease actualRead,
        ProfileExportOutputRegistry registry, PhotoContextSpool spool, IPhotoAuthenticatedSidecarBorrow sidecar,
        ProfileExportOutputRegistry.ProjectedSqlTableRead contacts,
        ProfileExportOutputRegistry.ProjectedSqlTableRead accounts, ProfileExportAssetUnion documents,
        ProfileExportOutputRegistry.AssetPackProducer pack, CancellationToken token,
        Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer, CancellationToken, Task>? actualClosedObserver = null)
    {
        PhotoSource source; lock (profilePhotoGate) source = profilePhotoSource ?? throw PhotoHeld();
        DeferredSidecarMaterial.RequireIssuedBorrow(sidecar, actualRead, source.ActualOwner, registry, spool);
        await spool.RunMaterialContextReadAsync(source.ActualOwner, async (context, cancellation) =>
        {
            var metadata = sidecar.ActualMetadata;
            var accountLength = LiveSidecarComparison.Utf8.GetByteCount(metadata.AccountId);
            var contactLength = LiveSidecarComparison.Utf8.GetByteCount(metadata.ContactId);
            var nativeLength = sidecar.ImageNativeComponentByteLength;
            const int referenceDestinations = 8960; // New projection4096 + comparator, graph, sink and explicit actors.
            var payload = checked(262144L + accountLength + contactLength + 2L * nativeLength);
            context.ReserveOwnedComparisonDestinations(payload, referenceDestinations);
            sidecar.ReserveComparisonWorkingDestinations(payload, referenceDestinations);
            var actual = new CanonicalPhotoAssembly(actualRead, source.ActualOwner, registry, spool, sidecar,
                context, metadata, contacts, accounts, documents, pack, accountLength, contactLength, nativeLength,
                payload, referenceDestinations, actualClosedObserver);
            sidecar.RetainActualComparison(actual); // Before comparator/projection/record/copy effects.
            Exception? first = null;
            try { await actual.RunAsync(cancellation).ConfigureAwait(false); }
            catch (Exception error) { first = error; }
            try { await actual.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }, token).ConfigureAwait(false);
    }

    private sealed class CanonicalPhotoAssembly : IAsyncDisposable
    {
        private readonly ProfileMutationReadLease read;
        private readonly object photoOwner;
        private readonly ProfileExportOutputRegistry registry;
        private readonly PhotoContextSpool spool;
        private IPhotoAuthenticatedSidecarBorrow? sidecar;
        private PhotoContextSpool.ContextRead? context;
        private ContactProviderPhotoCacheMetadata? metadata;
        private readonly ProfileExportOutputRegistry.ProjectedSqlTableRead contacts, accounts;
        private readonly ProfileExportAssetUnion documents;
        private readonly ProfileExportOutputRegistry.AssetPackProducer pack;
        private readonly int accountLength, contactLength, nativeLength;
        private readonly Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer, CancellationToken, Task>? actualClosedObserver;
        private long ownedPayload;
        private int ownedReferences;
        private LiveSidecarComparison? comparison;
        private byte[]? native;
        private ProfileTransferSqlArchiveRow? contactRow, accountRow;
        private ProfileTransferPhotoScopedArchiveData? data;
        private ProfileTransferPhotoArchiveGraph? graph;
        private ProfileTransferDocumentProjection? projection;
        private ProfileExportOutputRegistry.AssetPackProducer.RecordProducer? record;
        private CopiedRecordSink? sink;
        private Task? producer, command, recordClose, projectionClose, close;
        private Exception? body, retirement;
        private readonly object gate = new();
        internal CanonicalPhotoAssembly(ProfileMutationReadLease read, object photoOwner, ProfileExportOutputRegistry registry,
            PhotoContextSpool spool, IPhotoAuthenticatedSidecarBorrow sidecar, PhotoContextSpool.ContextRead context,
            ContactProviderPhotoCacheMetadata metadata, ProfileExportOutputRegistry.ProjectedSqlTableRead contacts,
            ProfileExportOutputRegistry.ProjectedSqlTableRead accounts, ProfileExportAssetUnion documents,
            ProfileExportOutputRegistry.AssetPackProducer pack, int accountLength, int contactLength, int nativeLength,
            long ownedPayload, int ownedReferences,
            Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer, CancellationToken, Task>? actualClosedObserver)
        {
            this.read = read; this.photoOwner = photoOwner; this.registry = registry; this.spool = spool;
            this.sidecar = sidecar; this.context = context; this.metadata = metadata;
            this.contacts = contacts; this.accounts = accounts; this.documents = documents; this.pack = pack;
            this.accountLength = accountLength; this.contactLength = contactLength; this.nativeLength = nativeLength;
            this.ownedPayload = ownedPayload; this.ownedReferences = ownedReferences; this.actualClosedObserver = actualClosedObserver;
        }
        private void Require() => (sidecar ?? throw PhotoHeld()).RequireActualSource(read, photoOwner, registry, spool);
        internal Task RunAsync(CancellationToken token)
        {
            Require(); lock (gate)
            {
                if (producer is not null || close is not null) throw PhotoHeld();
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                producer = RunActualAsync(start.Task, token); start.TrySetResult(); return producer;
            }
        }
        private async Task RunActualAsync(Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false); Require();
            try
            {
                comparison = new(read, photoOwner, registry, spool, sidecar!, context!, metadata!,
                    accountLength, contactLength, nativeLength, this);
                command = comparison.RunAsync(token); await command.ConfigureAwait(false); command = null;
                var observed = comparison.CopyCanonicalCoordinates();
                var contactDeclaration = contacts.ObservedPhotoTableDeclaration(0);
                var accountDeclaration = accounts.ObservedPhotoTableDeclaration(0);
                if (observed.Contact.Catalog != contactDeclaration.Catalog || observed.Contact.Table != contactDeclaration.SourceTableOrdinal ||
                    observed.Account.Catalog != accountDeclaration.Catalog || observed.Account.Table != accountDeclaration.SourceTableOrdinal)
                    throw PhotoHeld();
                _ = contacts.RequireObservedCurrentPhotoRow(observed.Contact.Row, observed.Contact.RowId);
                command = contacts.ReadIndexedRowAsync(observed.Contact.Row, (row, _) =>
                { if (row.SourceRowId != observed.Contact.RowId) throw PhotoHeld(); contactRow = CopyRow(row); return Task.CompletedTask; }, token);
                await command.ConfigureAwait(false); command = null;
                command = accounts.ReadIndexedRowAsync(observed.Account.Row, (row, _) =>
                { if (row.SourceRowId != observed.Account.RowId) throw PhotoHeld(); accountRow = CopyRow(row); return Task.CompletedTask; }, token);
                await command.ConfigureAwait(false); command = null;
                native = new byte[nativeLength]; sidecar!.CopyImageNativeComponents(native);
                RequireCanonicalAccountDirectory();
                var found = await context!.LookupLiveClosedImageAsync(native, async (image, cancellation) =>
                {
                    Require(); image.RequireCurrent(); image.RequireActualRegistry(registry);
                    var summary = image.CopyClosedSummary(); var reference = image.ImageReference;
                    var storedDigest = metadata!.ContentSha256;
                    var digestPresence = sidecar!.FieldPresence(8);
                    if (summary.Header.Type != ProfileTransferAssetType.PhotoImage ||
                        summary.Terminal.ActualPlaintextLength != metadata.ByteLength ||
                        (storedDigest is null ? digestPresence is not (ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Null) :
                            digestPresence != ProfileTransferPhotoPresence.Present || summary.Terminal.PlaintextSha256 != storedDigest))
                        throw new NotSupportedException("The actual authenticated sidecar and captured image do not form an admitted image pair.");
                    pack.RequireActualCapturedReference(registry, reference);
                    var fields = sidecar.ProjectedMetadata.Fields;
                    var media = DeclaredMedia(metadata.ContentType);
                    // Existing native kind32 carries the genuine detected type. It
                    // is checked separately below, never inferred from metadata.
                    if (image.ObservedMediaType != media) throw PhotoHeld();
                    var document = documents.CurrentPhotoAccountDocument(observed.DocumentRow, metadata.AccountId);
                    var contactAnchor = Anchor(contacts, contactRow!); var accountAnchor = Anchor(accounts, accountRow!);
                    var scopedSchema = StopRetentionAndVcardOriginFormat.IsSourceCatalog(contactAnchor.Catalog) ? StopRetentionAndVcardOriginFormat.PhotoScope :
                        MailSubscriptionCurrentActionsFormat.IsSourceCatalog(contactAnchor.Catalog) ? MailSubscriptionCurrentActionsFormat.PhotoScope :
                        MailCleaningCohortStorageFormat.IsSourceCatalog(contactAnchor.Catalog) ? MailCleaningCohortStorageFormat.PhotoScope :
                        MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(contactAnchor.Catalog) ? MimeCleaningProtectionEvidenceFormat.PhotoScope :
                        contactAnchor.Catalog == MailFutureRoutingLedgerStorageFormat.MinimumCatalog ? 11 :
                        contactAnchor.Catalog == ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog ? 10 :
                        contactAnchor.Catalog == ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog ? 9 :
                        contactAnchor.Catalog == ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog ? 8 :
                        contactAnchor.Catalog == ProfileTransferSqlCarrierPolicy.GraphClaimInstancesSourceCatalog ? 7 :
                        contactAnchor.Catalog == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog ? 6 :
                        contactAnchor.Catalog == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog ? 5 :
                        contactAnchor.Catalog == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog ? 4 :
                        contactAnchor.Catalog == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog ? 3 : 2;
                    var header = new ProfileTransferAssetRecordHeader(pack.recordCount, ProfileTransferAssetType.AuthenticatedPhotoSidecar,
                        ProfileTransferAssetReferenceDisposition.Historical, scopedSchema);
                    record = pack.ReserveRecord(header, ProfileTransferEnvelopeLimits.MaximumPayloadBytes);
                    var material = new ProfileTransferPhotoMaterialObservation(reference, summary.Terminal.ActualPlaintextLength,
                        summary.Terminal.PlaintextSha256, media);
                    // The raw original URI is observed only in this same authenticated
                    // leaf callback. SQL's cache path is independently mapped to this
                    // native image; no cache/remote URI equality is asserted or emitted.
                    var uriPresence = sidecar.FieldPresence(12);
                    var rawUri = metadata.SourcePhotoUri;
                    if ((uriPresence == ProfileTransferPhotoPresence.Present) != !string.IsNullOrEmpty(rawUri) ||
                        rawUri is { Length: > 4096 } || uriPresence == ProfileTransferPhotoPresence.Present && string.IsNullOrWhiteSpace(rawUri))
                        throw PhotoHeld();
                    var provenance = new ProfileTransferPhotoScopedProvenance(ProfileTransferPhotoSourceRole.CurrentPhotoCache,
                        ProfileTransferPhotoSourceForm.AuthenticatedEnvelope, ProfileTransferPhotoDirectoryForm.CurrentHashedAccount,
                        storedDigest is null ? ProfileTransferPhotoResolution.AuthenticatedMetadataWithoutStoredDigest :
                            ProfileTransferPhotoResolution.CurrentCachedContact, ProfileTransferPhotoAuthentication.AuthenticatedEnvelope,
                        storedDigest is null ? ProfileTransferPhotoIntegrity.NoStoredImageDigest : ProfileTransferPhotoIntegrity.StoredDigestMatched,
                        observed.WriterMatches ? ProfileTransferPhotoGenerationRelation.ExactObservedWriter :
                            ProfileTransferPhotoGenerationRelation.AdvancedObservedSettings,
                        ProfileTransferPhotoContextAvailability.CompleteCopiedContext,
                        uriPresence == ProfileTransferPhotoPresence.Present ? ProfileTransferPhotoSourceUriRedaction.PrivateSourceUriRedacted :
                            ProfileTransferPhotoSourceUriRedaction.NoNonemptyPrivateUriObserved,
                        ProfileTransferPhotoSourceHistoryStatus.NotSourceHistory, ProfileTransferPhotoMaterialKind.AdmittedImage,
                        ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree, record.Reference, material,
                        contactAnchor, accountAnchor, AccountDocument: document.Anchor);
                    data = new(ProfileTransferPhotoScopedVariant.PublishedPair, fields, provenance);
                    graph = new(new(record.Reference, header, ProfileTransferPhotoContentRole.ScopedMetadata),
                        material: new(reference, summary, ProfileTransferPhotoMaterialKind.AdmittedImage, media),
                        sqlRows: new[] { Node(contacts, contactRow!, contactAnchor), Node(accounts, accountRow!, accountAnchor) }, document: document);
                    ReserveGraphValidationPeak();
                    projection = new(ObserveBody, ObserveRetirement, ObserveRetirement);
                    sink = new(record, registry);
                    var prepared = ProfileTransferPhotoScopedArchiveCodec.PrepareScoped(projection, data, graph, cancellation, scopedSchema);
                    command = ProfileTransferPhotoScopedArchiveCodec.WriteScopedAsync(prepared, sink, cancellation);
                    await command.ConfigureAwait(false); command = null;
                    command = record.FinishAsync(cancellation); await command.ConfigureAwait(false); command = null;
                    recordClose = record.DisposeAsync().AsTask(); await recordClose.ConfigureAwait(false);
                    _ = record.RequireClosedSummary(registry);
                    if (actualClosedObserver is { } observer)
                    { command = observer(record, cancellation); await command.ConfigureAwait(false); command = null; }
                }, token).ConfigureAwait(false);
                if (!found) throw new NotSupportedException("The authenticated current metadata has no actual captured image.");
            }
            catch (Exception error) { if (registry.IsRecordedCaptureRetirement(error)) ObserveRetirement(error); else ObserveBody(error); throw; }
        }
        private static ProfileTransferPhotoSqlAnchor Anchor(ProfileExportOutputRegistry.ProjectedSqlTableRead source, ProfileTransferSqlArchiveRow row)
        { var t = source.ObservedPhotoTableDeclaration(0); return new(t.ManifestItemId, 0, t.Catalog, t.SourceTableOrdinal, row.SourceRowOrdinal, row.SourcePageOrdinal, row.SourceRowId); }
        private static ProfileTransferPhotoSqlRowNode Node(ProfileExportOutputRegistry.ProjectedSqlTableRead source,
            ProfileTransferSqlArchiveRow row, ProfileTransferPhotoSqlAnchor anchor) =>
            new(anchor, source.ObservedArchiveItem(), row, source.ObservedRows, source.ObservedPages, source.ObservedPhotoTableDeclaration(0));
        private void ChargeOwned(long bytes, int refs)
        {
            var total = checked(ownedPayload + bytes); var destinations = checked(ownedReferences + refs);
            context!.ReserveOwnedComparisonDestinations(total, destinations);
            DeferredSidecarMaterial.ReserveAdditionalComparisonDestinations(sidecar!, this, bytes, refs);
            ownedPayload = total; ownedReferences = destinations;
        }
        private static ProfileTransferPhotoObservedMediaType DeclaredMedia(string value)
        {
            // Borrow the already held authenticated text; no normalized copy.
            var media = value.AsSpan().Trim();
            if (media.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) || media.Equals("image/jpg", StringComparison.OrdinalIgnoreCase))
                return ProfileTransferPhotoObservedMediaType.Jpeg;
            if (media.Equals("image/png", StringComparison.OrdinalIgnoreCase)) return ProfileTransferPhotoObservedMediaType.Png;
            if (media.Equals("image/gif", StringComparison.OrdinalIgnoreCase)) return ProfileTransferPhotoObservedMediaType.Gif;
            if (media.Equals("image/webp", StringComparison.OrdinalIgnoreCase)) return ProfileTransferPhotoObservedMediaType.Webp;
            if (media.Equals("image/bmp", StringComparison.OrdinalIgnoreCase) || media.Equals("image/x-ms-bmp", StringComparison.OrdinalIgnoreCase))
                return ProfileTransferPhotoObservedMediaType.Bmp;
            throw new NotSupportedException("The captured metadata needs an unsupported media-type resolution.");
        }
        private void RequireCanonicalAccountDirectory()
        {
            // Exact existing MetadataBelongsToDirectory current-hash branch;
            // stableId uses UTF8(join nonblank values with '|'). Charge its
            // returned join/byte/hash/both hex strings before that pure factory.
            var id = metadata!.AccountId;
            var encoded = LiveSidecarComparison.Utf8.GetByteCount(id);
            const string prefix = "tapal-contact-photo-account";
            ChargeOwned(checked(2L * (id.Length + prefix.Length + 1) + encoded + prefix.Length + 1 + 32 + 256 + 1024), 32);
            var expected = AccountCacheSegment(id);
            var h = native!.AsSpan();
            if (h.Length < 70 || BinaryPrimitives.ReadUInt16LittleEndian(h) != 2 ||
                BinaryPrimitives.ReadUInt32LittleEndian(h[2..]) != 64 || expected.Length != 64) throw PhotoHeld();
            for (var i = 0; i < 64; i++) if (h[6 + i] != expected[i]) throw PhotoHeld();
        }
        private void ReserveGraphValidationPeak()
        {
            long maximum = 0;
            foreach (var row in new[] { contactRow!, accountRow! })
                foreach (var field in row.Fields)
                    if (field.Value.Text is { } json && field.Value.Kind is ProfileTransferSqlValueKind.ClosedStringListJson or
                        ProfileTransferSqlValueKind.ClosedInt32ListJson or ProfileTransferSqlValueKind.ClosedCalendarTemporalJson)
                        maximum = Math.Max(maximum, checked(LiveSidecarComparison.Utf8.GetByteCount(json) + 2L * json.Length));
            // Genuine PrepareScoped revalidates one closed JSON at a time under
            // its real projection. Its scratch overlaps both retained copied rows,
            // source metadata, wire controls and real record destination.
            ChargeOwned(maximum, 16);
        }
        private ProfileTransferSqlArchiveRow CopyRow(ProfileTransferSqlArchiveRow actual)
        {
            long bytes = checked(2L * (actual.TableName.Length + actual.SourceSchemaSha256.Length) + 128 + 128L * actual.Fields.Count);
            var refs = checked(8 * actual.Fields.Count + 16);
            foreach (var field in actual.Fields) bytes = checked(bytes + 2L * (field.Name.Length + (field.Value.Text?.Length ?? 0)));
            ChargeOwned(bytes, refs); // Before every copy/model/outer snapshot factory.
            var fields = new ProfileTransferSqlField[actual.Fields.Count];
            for (var i = 0; i < fields.Length; i++)
            { var field = actual.Fields[i]; fields[i] = new(new string(field.Name.AsSpan()), field.Value with { Text = field.Value.Text is { } text ? new string(text.AsSpan()) : null }); }
            return new(new string(actual.TableName.AsSpan()), new string(actual.SourceSchemaSha256.AsSpan()), actual.SourceCatalog,
                actual.SourcePageOrdinal, actual.SourceRowOrdinal, actual.SourceRowId, fields);
        }
        private void ObserveBody(Exception error) { lock (gate) body ??= error; read.RecordBodyFailure(error); }
        private void ObserveRetirement(Exception error)
        { lock (gate) retirement ??= error; sidecar?.RecordActualComparisonRetirement(this, error); }
        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                if (close is not null) return new(close);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                close = CloseActualAsync(start.Task); start.TrySetResult(); return new(close);
            }
        }
        private async Task CloseActualAsync(Task start)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            if (producer is not null) try { await producer.ConfigureAwait(false); } catch { /* Actual A independently retained. */ }
            if (command is not null) try { await command.ConfigureAwait(false); } catch { }
            async Task Join(Func<Task> factory)
            { try { await factory().ConfigureAwait(false); } catch (Exception error) { first ??= error; ObserveRetirement(error); } }
            if (sink is not null) await Join(sink.JoinBorrowedMemoryAsync).ConfigureAwait(false);
            if (record is not null) await Join(() => recordClose ??= record.DisposeAsync().AsTask()).ConfigureAwait(false);
            if (projection is not null) await Join(() => projectionClose ??= projection.DisposeAsync().AsTask()).ConfigureAwait(false);
            if (comparison is not null) await Join(() => comparison.DisposeAsync().AsTask()).ConfigureAwait(false);
            lock (gate) first ??= retirement;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            if (native is not null) CryptographicOperations.ZeroMemory(native);
            native = null; data = null; graph = null; contactRow = null; accountRow = null; projection = null;
            record = null; sink = null; metadata = null; context = null; comparison = null; sidecar = null;
        }
        private sealed class CopiedRecordSink(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actual,
            ProfileExportOutputRegistry registry) : IProfileTransferCaptureArchiveCopiedSink
        {
            private Task? latest, close;
            public Task WriteCopiedAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
            {
                actual.RequireRegistry(registry);
                if (close is not null || latest is { IsCompleted: false }) throw PhotoHeld();
                return latest = actual.WriteAsync(bytes, token); // Actual writer copies before its SDK operation.
            }
            public Task JoinBorrowedMemoryAsync() => close ??= JoinAsync();
            private async Task JoinAsync()
            {
                if (latest is null) return;
                try { await latest.ConfigureAwait(false); }
                catch (Exception error) { if (registry.IsRecordedCaptureRetirement(error)) throw; }
                // Actual write task has settled, including the exact copied SDK
                // child. No enclosing source/record/Registry close is joined here.
            }
        }

    }
}
