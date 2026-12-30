using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

// Selected Current photos borrow the actual copied account and complete SQL
// rows for inert graph validation. Private tape coordinates convey no principal rights.
internal sealed partial class ProfileTransferRestoreInputSession
{
    private const int DocumentPhotoAccountIndex = 3;
    private const long DocumentPhotoAccountControlBytes = 16 * 1024;
    private const long DocumentPhotoAccountControlReferences = 128;
    private bool documentPhotoAccountBindingsComplete = true;
    private DocumentPhotoAccountBorrow? documentPhotoAccountBorrow;

    private static long DocumentPhotoAccountInitialOwnedBytes() => checked(
        DocumentPhotoAccountControlBytes + DocumentPhotoAccountControlReferences * IntPtr.Size);

    private readonly record struct DocumentPhotoAccountRequest(int DocumentItem, int Fact,
        uint Group, ushort Source, int PhotoItem, long PhotoOrdinal, long PhotoSlot,
        long Namespace, byte Definition, ProfileTransferDocumentRole Role, int SourceOccurrence,
        ProfileTransferPhotoDocumentCollection Collection, int Row, long Target);

    private async Task CaptureDocumentPhotoAccountAsync(long photoSlot, PhotoRecord actualPhoto,
        ProfileTransferPhotoScopedArchiveData data, CancellationToken token)
    {
        RequirePhotoConsumer(); token.ThrowIfCancellationRequested();
        RequireCurrentActionsPhotoContext(actualPhoto.Schema);
        var anchor = data.Provenance.AccountDocument;
        if (anchor is null) return;
        if (!IsSupportedCurrentPhotoGraph(data) ||
            anchor.SourceNamespaceOrdinal != 0 || anchor.DefinitionOrdinal != 1 ||
            anchor.DocumentRole != ProfileTransferDocumentRole.Current || anchor.SourceOccurrence != 0 ||
            anchor.Collection != ProfileTransferPhotoDocumentCollection.Account)
        { documentPhotoAccountBindingsComplete = false; return; }
        var item = ManifestIndex(anchor.ManifestItemId); var selected = -1;
        for (var i = 0; i < documentFactsCount; i++)
        {
            var fact = documentFacts![i]!; if (fact.PayloadGroup == 0) continue;
            var group = await ReadGroupAsync(fact.PayloadGroup).ConfigureAwait(false);
            if (group.ManifestItemId != anchor.ManifestItemId) continue;
            // One portable item cannot be selected as a unique original source
            // when several foreign facts bind it. Do not choose one by order.
            if (selected >= 0) { documentPhotoAccountBindingsComplete = false; return; }
            selected = i;
        }
        if (selected < 0) { documentPhotoAccountBindingsComplete = false; return; }
        var observed = documentFacts![selected]!;
        await RequireDocumentPhotoAccountFactAsync(item, selected, observed.PayloadGroup, observed.SourceId).ConfigureAwait(false);
        if (photoSlot < 0 || photoSlot >= photoRecords || actualPhoto.Item < 0 || actualPhoto.Item >= manifest.Items.Count ||
            photoPackBases![actualPhoto.Item] < 0 || checked(photoPackBases[actualPhoto.Item] + actualPhoto.Ordinal) != photoSlot ||
            anchor.RowOrdinal is < 0 or >= 4096) throw Invalid();
        var request = new DocumentPhotoAccountRequest(item, selected, observed.PayloadGroup, observed.SourceId,
            actualPhoto.Item, actualPhoto.Ordinal, photoSlot, anchor.SourceNamespaceOrdinal,
            anchor.DefinitionOrdinal, anchor.DocumentRole, anchor.SourceOccurrence, anchor.Collection,
            anchor.RowOrdinal, actualPhoto.Target);
        PutDocumentPhotoAccountRequest(request, documentFactControl!);
        await documentOccurrencesFile!.WriteAsync(checked(documentOccurrenceCount * SlotBytes), documentFactControl!).ConfigureAwait(false);
        PutDocumentIndex(new(item, selected, anchor.RowOrdinal, 0, documentOccurrenceCount,
            DocumentPhotoAccountIndex), indexControl!);
        await documentIndexesFile!.WriteAsync(checked(documentOccurrenceCount * IndexBytes), indexControl!).ConfigureAwait(false);
        documentOccurrenceCount = checked(documentOccurrenceCount + 1);
    }

    private async Task RequireDocumentPhotoAccountFactAsync(int item, int fact, uint groupOrdinal, ushort sourceId)
    {
        if (item < 0 || item >= manifest.Items.Count || fact < 0 || fact >= documentFactsCount ||
            sourceId >= families!.Length) throw Invalid();
        var actual = documentFacts![fact]!;
        if (actual.PayloadGroup != groupOrdinal || actual.SourceId != sourceId || groupOrdinal == 0 ||
            families![sourceId] != (byte)ProfileTransferCaptureSourceFamily.Document ||
            actual.DefinitionOrdinal != 1 || actual.Role != ProfileTransferDocumentRole.Current ||
            actual.SourceOccurrence != 0 || actual.Presence != ProfileTransferDocumentPresence.Present ||
            actual.SourceSchema is not (null or 2) || actual.SourceForm is null or ProfileTransferDocumentSourceForm.RepairJournal)
            throw Invalid();
        var group = await ReadGroupAsync(groupOrdinal).ConfigureAwait(false);
        if (group.SourceId != sourceId || group.GroupKind != ProfileTransferCaptureGroupKind.DocumentPayload ||
            group.ManifestItemId != manifest.Items[item].ItemId || group.SourceRole != actual.Role ||
            group.Selector != ProfileTransferCaptureSelector.WholeItem || group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1 ||
            manifest.Items[item].Kind is not (ProfileTransferPayloadKind.PrivateDocumentArchive or ProfileTransferPayloadKind.PortableConfigurationArchive))
            throw Invalid();
    }

    private static void PutDocumentPhotoAccountRequest(DocumentPhotoAccountRequest value, byte[] bytes)
    {
        Array.Clear(bytes); "DPAC0001"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), value.DocumentItem);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), value.Fact);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), value.Group);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20), value.Source);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), value.PhotoItem);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(32), value.PhotoOrdinal);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(40), value.PhotoSlot);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(48), value.Namespace);
        bytes[56] = value.Definition; bytes[57] = (byte)value.Role; bytes[58] = (byte)value.Collection;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(60), value.SourceOccurrence);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(64), value.Row);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(72), value.Target);
    }
    private async Task<DocumentPhotoAccountRequest> ReadDocumentPhotoAccountRequestAsync(DocumentIndex index)
    {
        if (index.Kind != DocumentPhotoAccountIndex) throw Invalid();
        await documentOccurrencesFile!.ReadAsync(checked(index.Occurrence * SlotBytes), documentFactControl!).ConfigureAwait(false);
        var b = documentFactControl!;
        if (!b.AsSpan(0, 8).SequenceEqual("DPAC0001"u8) || b[22] != 0 || b[23] != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(28)) != 0 || b[59] != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(68)) != 0) throw Invalid();
        for (var i = 80; i < SlotBytes; i++) if (b[i] != 0) throw Invalid();
        var request = new DocumentPhotoAccountRequest(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(8)),
            BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(12)), BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(16)),
            BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(20)), BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(24)),
            BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(32)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(40)),
            BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(48)), b[56], (ProfileTransferDocumentRole)b[57],
            BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(60)), (ProfileTransferPhotoDocumentCollection)b[58],
            BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(64)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(72)));
        if (request.DocumentItem != index.Item || request.Fact != index.Fact || request.Row != index.Field ||
            index.Element != 0 || request.Namespace != 0 || request.Definition != 1 ||
            request.Role != ProfileTransferDocumentRole.Current || request.SourceOccurrence != 0 ||
            request.Collection != ProfileTransferPhotoDocumentCollection.Account || request.Row is < 0 or >= 4096 ||
            request.PhotoItem < 0 || request.PhotoItem >= manifest.Items.Count || request.PhotoOrdinal < 0 ||
            request.PhotoSlot < 0 || request.PhotoSlot >= photoRecords || request.Target < 0 || request.Target >= targets ||
            photoPackBases![request.PhotoItem] < 0 || checked(photoPackBases[request.PhotoItem] + request.PhotoOrdinal) != request.PhotoSlot)
            throw Invalid();
        await RequireDocumentPhotoAccountFactAsync(request.DocumentItem, request.Fact, request.Group, request.Source).ConfigureAwait(false);
        return request;
    }

    private async Task ValidateDocumentPhotoAccountsAsync(ProfileTransferDocumentArchiveEntry entry,
        int item, int fact, CancellationToken token)
    {
        while (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } index &&
            index.Item == item && index.Kind == DocumentPhotoAccountIndex)
        {
            token.ThrowIfCancellationRequested();
            if (index.Fact != fact || documentPhotoAccountBorrow is not null ||
                !ReferenceEquals(documentModel, entry) || documentProjection is null) throw Invalid();
            var request = await ReadDocumentPhotoAccountRequestAsync(index).ConfigureAwait(false);
            // Fixed borrower controls are part of the genuine initial admission.
            // The actual second model credit is admitted inside the retained child
            // while the whole TPDD wire/model credit remains held.
            var actual = new DocumentPhotoAccountBorrow(this, documentProjection, entry, request);
            documentPhotoAccountBorrow = actual;
            Exception? first = null;
            try { await actual.CompareAsync(token).ConfigureAwait(false); }
            catch (Exception error) { first = error; Body(error); }
            finally
            {
                try { await JoinDocumentPhotoAccountBorrowAsync().ConfigureAwait(false); }
                catch (Exception error) { Retirement(error); first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            documentIndexPosition++;
        }
    }
    private async Task JoinDocumentPhotoAccountBorrowAsync()
    {
        if (documentPhotoAccountBorrow is not { } actual) return;
        await actual.RetireAsync().ConfigureAwait(false);
        if (!actual.RetirementConfirmed) throw new IOException("The actual photo/account model borrower has not retired.");
        documentPhotoAccountBorrow = null;
    }
    private void FinishDocumentPhotoAccountCorrespondence()
    { if (!documentPhotoAccountBindingsComplete) documentBindingsComplete = false; }

    private sealed class DocumentPhotoAccountBorrow
    {
        private readonly ProfileTransferRestoreInputSession session;
        private readonly DocumentPhotoAccountRequest request;
        private ProfileTransferDocumentProjection? actualDocumentOwner;
        private ProfileTransferDocumentArchiveEntry? actualDocument;
        private Task? comparison, close, sqlGraphRead, contactSqlClose, accountSqlClose;
        private ProfileTransferQueuedProjection? contactSqlProjection, accountSqlProjection;
        private ProfileTransferSqlArchiveRow? contactSqlRow, accountSqlRow;
        private byte[]? contactSqlWire, accountSqlWire;
        private long graphCharge;
        internal DocumentPhotoAccountBorrow(ProfileTransferRestoreInputSession session,
            ProfileTransferDocumentProjection actualDocumentOwner, ProfileTransferDocumentArchiveEntry actualDocument,
            DocumentPhotoAccountRequest request)
        {
            this.session = session; this.actualDocumentOwner = actualDocumentOwner;
            this.actualDocument = actualDocument; this.request = request;
        }
        internal bool RetirementConfirmed => close is { IsCompletedSuccessfully: true } &&
            actualDocumentOwner is null && actualDocument is null && contactSqlProjection is null &&
            accountSqlProjection is null && graphCharge == 0;
        private void Require()
        {
            session.RequirePhotoConsumer();
            if (!ReferenceEquals(session.documentPhotoAccountBorrow, this) ||
                !ReferenceEquals(session.documentProjection, actualDocumentOwner) ||
                !ReferenceEquals(session.documentModel, actualDocument) || actualDocumentOwner is null || actualDocument is null)
                throw Invalid();
        }
        internal Task CompareAsync(CancellationToken token) => comparison ??= CompareActualAsync(token);
        private async Task CompareActualAsync(CancellationToken token)
        {
            Require(); token.ThrowIfCancellationRequested();
            var record = await session.ReadPhotoRecordAsync(request.PhotoItem, request.PhotoOrdinal).ConfigureAwait(false);
            if (record.Target != request.Target || record.Schema is not (2 or 3 or MimeCleaningProtectionEvidenceFormat.PhotoScope or MailCleaningCohortStorageFormat.PhotoScope or MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope) || record.Offset < 0 || record.ContentLength != record.Length)
                throw Invalid();
            session.AdmitPhotoModel(record.ContentLength, false);
            session.photoProjection = new(session.Body, session.Retirement, session.Retirement);
            session.photoBorrow = new(session, request.PhotoSlot, record.Offset, record.ContentLength);
            var decode = ProfileTransferPhotoScopedArchiveCodec.ReadScopedSyntaxStreamingAsync(session.photoProjection,
                session.photoBorrow, record.ContentLength, session.Retirement, token, record.Schema);
            session.photoDecodeTask = decode;
            var parsed = await decode.ConfigureAwait(false); session.photoSyntax = parsed;
            Require();
            var anchor = parsed.Data.Provenance.AccountDocument;
            if (parsed.EncodedLength != record.ContentLength || parsed.Data.Provenance.SelfReference != session.ActualPhotoReference(record) ||
                !IsSupportedCurrentPhotoGraph(parsed.Data) || anchor is null ||
                anchor.ManifestItemId != session.manifest.Items[request.DocumentItem].ItemId ||
                anchor.SourceNamespaceOrdinal != request.Namespace || anchor.DefinitionOrdinal != request.Definition ||
                anchor.DocumentRole != request.Role || anchor.SourceOccurrence != request.SourceOccurrence ||
                anchor.Collection != request.Collection || anchor.RowOrdinal != request.Row) throw Invalid();
            ProfileTransferDocumentValue? collection = null, row = null;
            try
            {
                var entry = actualDocument!;
                if (entry.SourceSlot.DefinitionOrdinal != request.Definition || entry.SourceSlot.Role != request.Role ||
                    entry.SourceSlot.SourceOccurrence != request.SourceOccurrence || entry.Presence != ProfileTransferDocumentPresence.Present ||
                    entry.SourceSchemaVersion is not (null or 2)) throw Invalid();
                collection = entry.SourceSchemaVersion is null ? entry.Content : Field(entry.Content, "accounts");
                if (collection.Kind != ProfileTransferDocumentValueKind.List || collection.Items.Count is < 1 or > 4096 ||
                    request.Row >= collection.Items.Count) throw Invalid();
                row = collection.Items[request.Row];
                var id = Field(row, "accountId"); var provider = Field(row, "providerProfileId");
                if (id.Kind != ProfileTransferDocumentValueKind.Text || provider.Kind != ProfileTransferDocumentValueKind.Text ||
                    !string.Equals(id.Text, parsed.Data.Fields[0].Text, StringComparison.Ordinal) ||
                    !string.Equals(provider.Text, parsed.Data.Fields[1].Text, StringComparison.Ordinal)) throw Invalid();
                if (record.GraphState == 1)
                {
                    if (!IsSupportedCurrentPhotoGraph(parsed.Data)) throw Invalid();
                    await ValidateActualCurrentGraphAsync(record, parsed.Data, entry, row, collection.Items.Count, token).ConfigureAwait(false);
                }
            }
            finally { collection = row = null; }
        }

        private async Task<ProfileTransferPhotoSqlRowNode> ReadActualSqlNodeAsync(ProfileTransferPhotoSqlAnchor anchor,
            string tableName, bool contact, CancellationToken token)
        {
            Require(); var boundary = await session.RequireCurrentPhotoSqlBoundaryAsync(anchor, tableName, token).ConfigureAwait(false); Require();
            // Same original decoder peak, admitted twice for the two simultaneously
            // retained complete rows. No caller budget or descriptor is fabricated.
            var charge = SqlModelPeakOwnedBytes(); session.AdmitMemory(charge); graphCharge = checked(graphCharge + charge);
            var projection = ProfileTransferQueuedProjection.ForSqlRecordRead(session.Body, session.Retirement, session.Retirement);
            if (contact) contactSqlProjection = projection; else accountSqlProjection = projection;
            var wire = projection.Run(() => projection.AllocateBytes(checked((int)boundary.Marker.PhotoRowLength)));
            if (contact) contactSqlWire = wire; else accountSqlWire = wire;
            sqlGraphRead = session.photoContentsFile!.ReadAsync(boundary.Marker.Number, wire);
            await sqlGraphRead.ConfigureAwait(false); sqlGraphRead = null; Require();
            var actual = ProfileTransferSqlArchiveCodec.DecodeRow(projection, wire, token);
            if (actual.TableName != tableName || actual.SourceCatalog != anchor.Catalog ||
                actual.SourceSchemaSha256 != boundary.Table.SchemaSha256 || actual.SourcePageOrdinal != anchor.SourcePageOrdinal ||
                actual.SourceRowOrdinal != anchor.SourceRowOrdinal || actual.SourceRowId != anchor.SourceRowId) throw Invalid();
            if (contact) contactSqlRow = actual; else accountSqlRow = actual;
            var declaration = new ProfileTransferPhotoSqlTableDeclaration(anchor.ManifestItemId, 0, anchor.Catalog,
                boundary.Table.SourceTableOrdinal, tableName, boundary.Table.SchemaSha256);
            return new(anchor, session.manifest.Items[boundary.Marker.Item], actual, boundary.Table.DeliveredRows,
                boundary.Table.DeliveredPages, declaration);
        }
        private static ProfileTransferSqlValue SqlField(ProfileTransferSqlArchiveRow row, string name)
        { foreach (var field in row.Fields) if (field.Name == name) return field.Value; throw Invalid(); }
        private static void SqlText(ProfileTransferSqlArchiveRow row, string name, string? expected)
        {
            var field = SqlField(row, name);
            if (expected is null ? field.Kind != ProfileTransferSqlValueKind.Null :
                field.Kind != ProfileTransferSqlValueKind.Text || !string.Equals(field.Text, expected, StringComparison.Ordinal)) throw Invalid();
        }
        private static void SqlOmittedPresent(ProfileTransferSqlArchiveRow row, string name)
        {
            var field = SqlField(row, name);
            if (field.Kind != ProfileTransferSqlValueKind.DetailsOmitted || field.Disposition != ProfileTransferSqlDisposition.AuthorityDetailsOmitted ||
                field.Presence != ProfileTransferSqlPresence.Present) throw Invalid();
        }
        private static void DocumentOmittedPresent(ProfileTransferDocumentValue row, string name)
        {
            var field = Field(row, name);
            if (field.Kind != ProfileTransferDocumentValueKind.Excluded || field.ExcludedPresence != ProfileTransferDocumentExcludedPresence.Present)
                throw Invalid();
        }
        private async Task ValidateActualCurrentGraphAsync(PhotoRecord self, ProfileTransferPhotoScopedArchiveData data,
            ProfileTransferDocumentArchiveEntry entry, ProfileTransferDocumentValue documentRow, int documentRows, CancellationToken token)
        {
            Require(); var p = data.Provenance;
            session.RequireCurrentActionsPhotoContext(self.Schema);
            var sourceForm = entry.SourceForm ?? throw Invalid();
            var contactAnchor = p.ContactSql ?? throw Invalid(); var accountAnchor = p.AccountSql ?? throw Invalid();
            if (self.Schema is MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope &&
                (contactAnchor.Catalog != session.manifest.Source.SchemaCatalogVersion ||
                 accountAnchor.Catalog != session.manifest.Source.SchemaCatalogVersion)) throw Invalid();
            var contact = await ReadActualSqlNodeAsync(contactAnchor, "contacts", true, token).ConfigureAwait(false); Require();
            var account = await ReadActualSqlNodeAsync(accountAnchor, "accounts", false, token).ConfigureAwait(false); Require();
            var c = contact.ProjectedRow; var a = account.ProjectedRow;
            SqlText(a, "id", data.Fields[0].Text); SqlText(a, "provider_kind", "Gmail");
            var enabled = SqlField(a, "is_enabled");
            if (enabled.Kind != ProfileTransferSqlValueKind.Integer || enabled.NumberBits != 1) throw Invalid();
            SqlOmittedPresent(a, "account_incarnation_id");
            SqlText(c, "id", data.Fields[2].Text); SqlText(c, "source_account_id", data.Fields[0].Text);
            SqlText(c, "external_uid", data.Fields[3].Text);
            SqlText(c, "provider_witness_account_id", data.Fields[0].Text);
            SqlText(c, "provider_witness_resource_id", data.Fields[3].Text);
            foreach (var name in new[] { "provider_witness_id", "provider_witness_incarnation_id", "provider_witness_issuer", "provider_witness_subject" })
                SqlOmittedPresent(c, name);
            DocumentOmittedPresent(documentRow, "accountIncarnationId"); DocumentOmittedPresent(documentRow, "writerGeneration");
            DocumentOmittedPresent(documentRow, "googlePrincipal");
            var microsoft = Field(documentRow, "microsoftPrincipal");
            if (microsoft.Kind != ProfileTransferDocumentValueKind.Excluded ||
                microsoft.ExcludedPresence is not (ProfileTransferDocumentExcludedPresence.Absent or ProfileTransferDocumentExcludedPresence.Null) ||
                Field(documentRow, "pendingRemoval").Kind != ProfileTransferDocumentValueKind.Null) throw Invalid();
            var material = p.Material ?? throw Invalid();
            var image = await session.FindPhotoMaterialAsync(self, material.Reference).ConfigureAwait(false); Require();
            if (self.GraphState != 1 || image.GraphState != 0 || image.Item != self.Item || image.Ordinal >= self.Ordinal) throw Invalid();
            var boundary = await session.RequireCurrentPhotoSqlBoundaryAsync(contactAnchor, "contacts", token).ConfigureAwait(false); Require();
            await session.RequireCurrentPhotoImageAliasAsync(boundary, c, image, token).ConfigureAwait(false); Require();
            long jsonPeak = 0;
            foreach (var node in new[] { contact, account })
                foreach (var field in node.ProjectedRow.Fields)
                    if (field.Value.Text is { } json && field.Value.Kind is ProfileTransferSqlValueKind.ClosedStringListJson or
                        ProfileTransferSqlValueKind.ClosedInt32ListJson or ProfileTransferSqlValueKind.ClosedCalendarTemporalJson)
                        jsonPeak = Math.Max(jsonPeak, checked(System.Text.Encoding.UTF8.GetByteCount(json) + 2L * json.Length));
            var metadataPeak = Math.Min(ProfileTransferPhotoScopedArchiveCodec.MaximumConcurrentTextUtf16Bytes,
                checked(6 * self.ContentLength));
            var extra = checked(metadataPeak + jsonPeak + 256 * 1024 + (4096L + 1024) * IntPtr.Size);
            session.AdmitMemory(extra); graphCharge = checked(graphCharge + extra);
            var graph = new ProfileTransferPhotoArchiveGraph(new(session.ActualPhotoReference(self), ActualPhotoSummary(self).Header,
                ProfileTransferPhotoContentRole.ScopedMetadata), completedSelf: ActualPhotoSummary(self),
                material: new(session.ActualPhotoReference(image), ActualPhotoSummary(image), ProfileTransferPhotoMaterialKind.AdmittedImage, image.Media),
                sqlRows: new[] { contact, account }, document: new(p.AccountDocument ?? throw Invalid(),
                    session.manifest.Items[request.DocumentItem], entry.Presence, entry.SourceSchemaVersion, sourceForm, documentRows));
            // The first syntax borrower has already joined. A fresh privately
            // issued reader of the same retained bytes now invokes the ORIGINAL
            // complete-graph decoder under the still-owned metadata projection.
            await session.photoBorrow!.JoinBorrowedMemoryAsync().ConfigureAwait(false); Require();
            session.photoBorrow = new(session, request.PhotoSlot, self.Offset, self.ContentLength);
            var decoded = ProfileTransferPhotoScopedArchiveCodec.DecodeScopedStreamingAsync(session.photoProjection!,
                session.photoBorrow, graph, token, self.Schema);
            session.photoDecodeTask = decoded; var actual = await decoded.ConfigureAwait(false); Require();
            if (actual.Provenance.SelfReference != session.ActualPhotoReference(self)) throw Invalid();
            await session.WritePhotoRecordAsync(request.PhotoSlot, self with {
                GraphState = 2, GraphPeerItem = image.Item, GraphPeerOrdinal = image.Ordinal }).ConfigureAwait(false); Require();
            var imageSlot = checked(session.photoPackBases![image.Item] + image.Ordinal);
            await session.WritePhotoRecordAsync(imageSlot, image with {
                GraphState = 4, GraphPeerItem = self.Item, GraphPeerOrdinal = self.Ordinal }).ConfigureAwait(false); Require();
        }

        private static ProfileTransferDocumentValue Field(ProfileTransferDocumentValue parent, string name)
        {
            if (parent.Kind != ProfileTransferDocumentValueKind.Object) throw Invalid();
            foreach (var field in parent.Fields) if (field.Name == name) return field.Value;
            throw Invalid();
        }
        internal Task RetireAsync() => close ??= RetireActualAsync();
        private async Task RetireActualAsync()
        {
            if (comparison is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception) { /* original bodyA retained */ }
            // Failure keeps both exact original document references, the photo
            // model/borrow and their credits. A status flag cannot replace joins.
            await session.RetirePhotoProjectionAsync().ConfigureAwait(false);
            if (session.photoModelCharge != 0)
            { session.transientMemory = checked(session.transientMemory - session.photoModelCharge); session.photoModelCharge = 0; }
            // The graph projection must settle before either borrowed SQL row
            // owner can release its copied backing. Each cached independent SQL
            // close is still attempted if the other SQL close fails.
            if (sqlGraphRead is { } read) try { await read.ConfigureAwait(false); } catch { /* settled bodyA retained */ }
            Exception? first = null;
            if (contactSqlProjection is { } contacts)
                try { contactSqlClose ??= contacts.DisposeAsync().AsTask(); await contactSqlClose.ConfigureAwait(false); }
                catch (Exception error) { session.Retirement(error); first ??= error; }
            if (accountSqlProjection is { } accounts)
                try { accountSqlClose ??= accounts.DisposeAsync().AsTask(); await accountSqlClose.ConfigureAwait(false); }
                catch (Exception error) { session.Retirement(error); first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            contactSqlProjection = accountSqlProjection = null; contactSqlRow = accountSqlRow = null;
            contactSqlWire = accountSqlWire = null; sqlGraphRead = null;
            if (graphCharge != 0) { session.transientMemory = checked(session.transientMemory - graphCharge); graphCharge = 0; }
            actualDocumentOwner = null; actualDocument = null;
        }
    }
}
