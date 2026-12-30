// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Runtime.InteropServices;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// Pure typed reconstruction only. The returned main still BORROWS the exact
// source projection attachment arrays. The actual target must immediately copy
// it through its original service capture while that source callback is live.
// This adapter issues no path, key, lifecycle, source or target write permission.
internal static class ComposerRecoveryTransferRestoreProjection
{
    internal static ComposerRecoverySnapshot BorrowUnpreparedMain(
        ProfileTransferQueuedArchiveEntry entry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var wireVersion = entry.SourceSchemaVersion;
        ComposerRecoveryPreservedState? reference;
        if (wireVersion == ComposerPreservedInputContract.MainDocumentSchemaVersion)
            reference = ProfileTransferQueuedPayloadPolicy.CaptureComposerPreservedState(entry, token);
        else
        {
            if (!ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(wireVersion)) throw Invalid();
            ProfileTransferQueuedPayloadPolicy.ValidateEntry(entry,token:token);
            reference = null;
        }
        if (entry.Carrier != ProfileTransferQueuedCarrier.ComposerRecovery ||
            entry.SourceRole != "Current" ||
            !ProfileTransferQueuedPayloadPolicy.IsComposerSource(entry.SourceName, entry.SourceRole) || entry.Payloads.Count != 0)
            throw Invalid();
        var root = entry.Content;
        var version = reference is null ? wireVersion : checked((int)Integer(Field(root,"payloadschemaversion")));
        if (reference is not null)
        {
            // Wire6 has a deliberately closed required capability shape.
            // Legacy1..5 retain the original policy's admitted optional fields.
            var required = new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaversion","payloadschemaversion","preservedinput","updatedatutc",
                "from","to","cc","bcc","subject","body","attachments","recoveryid",
                "revision","preparedsend","prepareddraft","isretired"
            };
            if (version >= 3) required.Add("preparedscheduledsend");
            if (version is 4 or 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) required.Add("trackrepliesforpreparedsend");
            if (version == ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) required.Add("recipientdefaults");
            if (!required.SetEquals(root.Fields.Select(field => field.Name)) || root.Fields.Count != required.Count)
                throw Invalid();
        }
        foreach (var name in new[] { "preparedsend","prepareddraft","preparedscheduledsend" })
            if (OptionalField(root,name) is { Kind: not ProfileTransferQueuedValueKind.Null }) throw Invalid();
        if (OptionalField(root,"trackrepliesforpreparedsend") is { } tracked && Boolean(tracked)) throw Invalid();
        var isRetired = OptionalField(root,"isretired") is { } retired && Boolean(retired);
        // A managed transition can carry complete raw/pending input behind a
        // retired main. It is not an empty/ordinary legacy restore candidate.
        if (isRetired && reference is not ComposerManagedInputReference) throw Invalid();
        var rawAttachments = Field(root,"attachments");
        if (rawAttachments.Kind != ProfileTransferQueuedValueKind.List ||
            rawAttachments.Items.Count > DraftRequestCapture.MaximumAttachments) throw Invalid();
        var attachments = new ComposerRecoveryAttachment[rawAttachments.Items.Count];
        for (var i = 0; i < attachments.Length; i++)
        {
            token.ThrowIfCancellationRequested(); var raw = rawAttachments.Items[i];
            if (raw.Kind != ProfileTransferQueuedValueKind.Object || raw.Fields.Count != 3 ||
                raw.Fields.Any(field => field.Name is not ("filename" or "contenttype" or "content"))) throw Invalid();
            var content = Field(raw,"content");
            if (content.Kind != ProfileTransferQueuedValueKind.Bytes ||
                !MemoryMarshal.TryGetArray(content.Bytes, out var segment) || segment.Array is not { } array ||
                segment.Offset != 0 || segment.Count != array.Length) throw Invalid();
            attachments[i] = new(Text(Field(raw,"filename")), Text(Field(raw,"contenttype")), array);
        }
        if (!DateTimeOffset.TryParse(Text(Field(root,"updatedatutc")), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var updated)) throw Invalid();
        var rawIdentity = OptionalField(root,"recoveryid");
        var identity = rawIdentity is null || rawIdentity.Kind == ProfileTransferQueuedValueKind.Null ? null : Text(rawIdentity);
        var rawRevision = OptionalField(root,"revision");
        var revision = rawRevision is null ? 0 : Integer(rawRevision);
        var snapshot = new ComposerRecoverySnapshot(version, updated,
            Text(Field(root,"from")), Text(Field(root,"to")), Text(Field(root,"cc")), Text(Field(root,"bcc")),
            Text(Field(root,"subject")), Text(Field(root,"body")), Array.AsReadOnly(attachments),
            identity, revision, null, isRetired) { PreservedInput = reference,
                RecipientDefaults = ProfileTransferQueuedPayloadPolicy.CaptureComposerRecipientDefaults(root,token) };
        if (identity is not null) ComposerRecoveryCodec.Identity(identity);
        if (identity is null ? revision != 0 : revision <= 0) throw Invalid();
        return snapshot;
    }

    internal static DocumentRecord<ComposerPreservedInputArchive> CaptureActiveArchive(
        ProfileTransferDocumentArchiveEntry entry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); ProfileTransferDocumentArchiveCodec.ValidateEntry(entry);
        if (entry.SourceSlot != new ProfileTransferDocumentSourceSlot(ProfileTransferDocumentArchiveCodec.ComposerPreservedInputDocumentOrdinal, ProfileTransferDocumentRole.Current, 0) ||
            entry.FixedDocumentName != ComposerPreservedInputContract.FileName ||
            entry.Presence != ProfileTransferDocumentPresence.Present ||
            entry.SourceSchemaVersion != ComposerPreservedInputContract.ArchiveDocumentSchemaVersion ||
            entry.SourceForm is not (ProfileTransferDocumentSourceForm.Plaintext or ProfileTransferDocumentSourceForm.AuthenticatedEnvelope) ||
            entry.StructurallyExcludedCategories.Count != 0 || entry.ObservedRepairHeldSlot is not null ||
            entry.Content.Kind != ProfileTransferDocumentValueKind.Object || entry.Content.Fields.Count != 5) throw Invalid();
        var root = entry.Content;
        var document = new ConditionalPrivateJsonDocument(checked((int)Number(DocumentField(root,"schemaVersion"))),
            DocumentText(DocumentField(root,"state")), DocumentText(DocumentField(root,"recordIdentity")),
            Number(DocumentField(root,"revision")), DocumentText(DocumentField(root,"payloadBase64")));
        var record = ComposerPreservedInputDocumentCodec.Codec.ToRecord(document);
        token.ThrowIfCancellationRequested();
        if (record.State != VersionedDocumentState.Active || record.ImmutablePayload is null) throw Invalid();
        return record;
    }

    internal static (string Identity, string PairSha256) ArchiveFacts(
        ComposerRecoveryPreservedState? state) => state switch
    {
        null => (string.Empty, string.Empty),
        ComposerPreservedInputReference legacy => (legacy.ArchiveRecordIdentity, legacy.PairSha256),
        ComposerManagedInputReference managed => (managed.ArchiveRecordIdentity, string.Empty),
        _ => throw Invalid()
    };

    private static ProfileTransferQueuedValue Field(ProfileTransferQueuedValue node, string name) =>
        node.Kind == ProfileTransferQueuedValueKind.Object
            ? node.Fields.SingleOrDefault(field => field.Name == name)?.Value ?? throw Invalid() : throw Invalid();
    private static ProfileTransferQueuedValue? OptionalField(ProfileTransferQueuedValue node, string name) =>
        node.Kind == ProfileTransferQueuedValueKind.Object
            ? node.Fields.SingleOrDefault(field => field.Name == name)?.Value : throw Invalid();
    private static string Text(ProfileTransferQueuedValue value) =>
        value.Kind == ProfileTransferQueuedValueKind.Text ? value.Text ?? throw Invalid() : throw Invalid();
    private static long Integer(ProfileTransferQueuedValue value) =>
        value.Kind == ProfileTransferQueuedValueKind.Integer ? value.Number : throw Invalid();
    private static bool Boolean(ProfileTransferQueuedValue value) =>
        value.Kind == ProfileTransferQueuedValueKind.Boolean ? value.Number == 1 : throw Invalid();
    private static ProfileTransferDocumentValue DocumentField(ProfileTransferDocumentValue node, string name) =>
        node.Fields.SingleOrDefault(field => field.Name == name)?.Value ?? throw Invalid();
    private static string DocumentText(ProfileTransferDocumentValue value) =>
        value.Kind == ProfileTransferDocumentValueKind.Text ? value.Text ?? throw Invalid() : throw Invalid();
    private static long Number(ProfileTransferDocumentValue value) =>
        value.Kind == ProfileTransferDocumentValueKind.Number && long.TryParse(value.Text,
            NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : throw Invalid();
    private static InvalidDataException Invalid() => new("The original Composer restore source is unsupported; it remains preserved.");
}
