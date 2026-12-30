// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Mail;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private async Task ImportSupportedStructuredMessageAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row,
        Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot,RestoredMailRoot> roots,
        Action requireCurrent, CancellationToken token, OriginalMailAssetRestoreTransaction? mailOutcome = null)
    {
        var entry=borrowed.RequireCurrentImportRow(exact.Plan,row);
        var original=borrowed.RequireCurrentMailRoot(exact.Plan,row);
        var captured=borrowed.RequireCurrentMailMessage(exact.Plan,row);
        if (!entry.MailMessages || entry.Quarantine || original.Catalog!=exact.Plan.SourceCatalog ||
            original.Source!=exact.Plan.SourceId || !roots.TryGetValue(original,out var mapped) ||
            !ReferenceEquals(mapped.Original,original) || mapped.Written) throw InvalidPeerRestore();
        var charge=MailRestoreProjection.RequiredReceiverBytes(row);
        if (charge<0 || charge>entry.MailReceiverAdmitted-entry.MailReceiverClaimed) throw InvalidPeerRestore();
        entry.MailReceiverClaimed=checked(entry.MailReceiverClaimed+charge);
        MailRestoreProjection.StructuredMessage? observed;
        var capturedAgain = exact.Plan.HasMailAssets
            ? MailRestoreProjection.TryCaptureAssetMessage(row,token,out observed)
            : MailRestoreProjection.TryCaptureMessage(row,token,out observed);
        if (!capturedAgain || observed!=captured) throw InvalidPeerRestore();
        RestoredMailRoot? account=null,folder=null;
        foreach (var candidate in roots.Values)
        {
            if (candidate.Original.Source!=original.Source) continue;
            if (candidate.Original.Account?.Id==captured.AccountId)
            { if (account is not null) throw InvalidPeerRestore(); account=candidate; }
            if (candidate.Original.Folder?.Id==captured.FolderId)
            { if (folder is not null) throw InvalidPeerRestore(); folder=candidate; }
        }
        if (account?.Original.Account is not { } sourceAccount || folder?.Original.Folder is not { } sourceFolder ||
            !account.Written || !folder.Written || sourceFolder.AccountId!=captured.AccountId ||
            await ReadExactRestoredArchiveAccountAsync(connection,transaction,sourceAccount with { Id=account.Id },token).ConfigureAwait(false)!=1 ||
            await ReadExactRestoredArchiveFolderAsync(connection,transaction,sourceFolder with { Id=folder.Id,AccountId=account.Id },token).ConfigureAwait(false)!=1 ||
            await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM restore_import_typed_identity_maps_v9 f
                    JOIN restore_import_typed_identity_maps_v9 a ON a.attempt_id=f.attempt_id AND a.source_id=f.source_id
                        AND a.kind=8 AND a.original_id=f.original_parent_id AND a.target_id=f.target_parent_id
                WHERE f.attempt_id=$attempt AND f.source_id=$source AND f.kind=9 AND f.evidence_format=9 AND a.evidence_format=9
                    AND f.original_id=$folder COLLATE BINARY AND f.target_id=$targetFolder COLLATE BINARY
                    AND a.original_id=$account COLLATE BINARY AND a.target_id=$targetAccount COLLATE BINARY;
                """,token,transaction,("$attempt",exact.AttemptId),("$source",original.Source),
                    ("$folder",captured.FolderId),("$targetFolder",folder.Id),("$account",captured.AccountId),("$targetAccount",account.Id)).ConfigureAwait(false)!=1)
            throw InvalidPeerRestore();
        borrowed.RequireCurrentMailMessage(exact.Plan,row); requireCurrent();
        await RequireFreshRestoredMessageIdentityAsync(connection,transaction,mapped.Id,token).ConfigureAwait(false);
        borrowed.RequireCurrentMailMessage(exact.Plan,row); requireCurrent();
        // All receiver capacities preceded these generated recipient/model
        // factories; body/scalar strings stay borrowed from the original root.
        var to=DataJsonSerializer.DeserializeStrings(captured.ToJson) ?? throw InvalidPeerRestore();
        var cc=DataJsonSerializer.DeserializeStrings(captured.CcJson) ?? throw InvalidPeerRestore();
        var bcc=DataJsonSerializer.DeserializeStrings(captured.BccJson) ?? throw InvalidPeerRestore();
        var assets = CaptureSupportedMessageAssets(exact, original, captured, token);
        foreach (var attachment in assets.Attachments)
            if (await ScalarAsync<long>(connection,"SELECT count(*) FROM attachments WHERE id=$id COLLATE BINARY;",
                token,transaction,("$id",attachment.Id)).ConfigureAwait(false)!=0) throw InvalidPeerRestore();
        borrowed.RequireCurrentMailMessage(exact.Plan,row); requireCurrent();
        var summary=new MailMessageSummary(mapped.Id,account.Id,folder.Id,captured.From,to,cc,captured.Subject,
            captured.Preview,captured.Date,captured.IsRead,captured.IsFlagged,assets.Attachments.Count!=0,captured.ThreadId,captured.ProviderMessageId)
            { HasKnownDate=captured.HasKnownDate };
        var message=new MailMessage(summary,captured.Plain ?? string.Empty,captured.Html,
            assets.Parts,assets.Attachments,false) { Bcc=bcc };
        await UpsertMessageCoreAsync(connection,transaction,message,assets.RawKey,token,preserveUnspecifiedRawMime:false).ConfigureAwait(false);
        // Core's final FTS statement can affect ZERO rows; never inspect its
        // trailing changes() as the original summary's INSERT acknowledgement.
        borrowed.RequireCurrentMailMessage(exact.Plan,row); requireCurrent();
        await RecalculateFolderCountsAsync(connection,account.Id,token,transaction).ConfigureAwait(false);
        var generation=await RequireExactRestoredStructuredMessageAsync(connection,transaction,message,assets.RawKey,token).ConfigureAwait(false);
        if (await ReadExactRestoredArchiveFolderAsync(connection,transaction,
            sourceFolder with { Id=folder.Id,AccountId=account.Id },token).ConfigureAwait(false)!=1) throw InvalidPeerRestore();
        borrowed.RequireCurrentMailMessage(exact.Plan,row); requireCurrent(); mapped.Written=true;
        if (mailOutcome is not null) mailOutcome.ObserveCoreMessage(mapped.Id, generation);
        await RecordSupportedRestoreTypedMapAsync(connection,transaction,exact,borrowed,row,10,captured.Id,
            null,null,captured.FolderId,false,null,mapped.Id,generation,token,targetParent:folder.Id).ConfigureAwait(false);
    }
    private static (IReadOnlyList<MimePart> Parts, IReadOnlyList<AttachmentMetadata> Attachments, string? RawKey)
        CaptureSupportedMessageAssets(RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.MailRestoreRoot root,
            MailRestoreProjection.StructuredMessage message, CancellationToken token)
    {
        if (!exact.Plan.HasMailAssets)
        {
            if (message.HasAttachments || message.RawMimeAlias is not null) throw InvalidPeerRestore();
            return (Array.Empty<MimePart>(),Array.Empty<AttachmentMetadata>(),null);
        }
        exact.Plan.RequireMailAssetFileMainOutcome();
        var partCount = 0; var attachmentCount = 0; var rawCount = 0;
        foreach (var use in exact.Plan.MailAssetUses)
        {
            if (use.Row.Source!=root.Source || use.Row.Catalog!=root.Catalog) throw InvalidPeerRestore();
            if (use.Row.Child?.MessageId==message.Id)
            { if (use.Row.Child.AttachmentId is null) partCount++; else attachmentCount++; }
            if (ReferenceEquals(use.Row,root)) rawCount++;
        }
        if (message.HasAttachments!=(attachmentCount!=0) || rawCount!=(message.RawMimeAlias is null?0:1)) throw InvalidPeerRestore();
        // Child models, copied Core arrays, metadata, JSON/FTS strings and SQL
        // controls were cumulatively funded before the first target factory.
        var partUses = new ProfileTransferRestoreInputSession.MailAssetUse[partCount];
        var parts = new MimePart[partCount]; var attachments = new AttachmentMetadata[attachmentCount];
        var part = 0; var attachment = 0; string? rawKey = null;
        foreach (var use in exact.Plan.MailAssetUses)
        {
            token.ThrowIfCancellationRequested();
            if (ReferenceEquals(use.Row,root))
            {
                if (use.Record.Target.Type!=ProfileTransferAssetType.RawMime || rawKey is not null) throw InvalidPeerRestore();
                rawKey=exact.Target.RequirePublishedMailAsset(use).RestoreFinalKey;
            }
            if (use.Row.Child is not { } child || child.MessageId!=message.Id) continue;
            if (use.Record.Target.Type!=ProfileTransferAssetType.Attachment || child.Length!=use.Record.Target.PlaintextLength)
                throw InvalidPeerRestore();
            var writer=exact.Target.RequirePublishedMailAsset(use);
            if (child.AttachmentId is null) partUses[part++]=use;
            else
            {
                if (child.FileName is null || child.ContentHash!=writer.RestoreContent.Sha256Hash) throw InvalidPeerRestore();
                attachments[attachment++]=new(exact.Target.RequireMailAttachmentIdentity(use),child.FileName,child.ContentType,
                    child.Length,writer.RestoreContent.Sha256Hash,writer.RestoreFinalKey)
                    { MimeMetadata=child.MimeMetadataKnown?new(child.ContentId,child.Disposition):null };
            }
        }
        if (part!=partCount || attachment!=attachmentCount) throw InvalidPeerRestore();
        Array.Sort(partUses,static (left,right)=>left.Row.Child!.OriginalPartId.CompareTo(right.Row.Child!.OriginalPartId));
        for (var index=0;index<partUses.Length;index++)
        {
            var use=partUses[index]; var child=use.Row.Child!;
            parts[index]=new(child.ContentType,child.FileName,child.Length,exact.Target.RequirePublishedMailAsset(use).RestoreFinalKey);
        }
        return (Array.AsReadOnly(parts),Array.AsReadOnly(attachments),rawKey);
    }
    private async Task<string> RequireExactRestoredStructuredMessageAsync(SqliteConnection connection,
        SqliteTransaction transaction, MailMessage message, string? rawKey, CancellationToken token)
    {
        var s=message.Summary;
        // Generated canonical recipient JSON and UTC instant are the original
        // writer's declared normalization; HTML-only NULL plain becomes empty.
        if (await ScalarAsync<long>(connection,"""
            SELECT count(*) FROM messages WHERE typeof(id)='text' AND id=$id COLLATE BINARY
                AND typeof(account_id)='text' AND account_id=$account COLLATE BINARY
                AND typeof(folder_id)='text' AND folder_id=$folder COLLATE BINARY
                AND ((thread_id IS NULL AND $thread IS NULL) OR (typeof(thread_id)='text' AND thread_id=$thread COLLATE BINARY))
                AND typeof(from_address)='text' AND from_address=$from COLLATE BINARY
                AND typeof(to_json)='text' AND to_json=$to COLLATE BINARY
                AND typeof(cc_json)='text' AND cc_json=$cc COLLATE BINARY
                AND typeof(subject)='text' AND subject=$subject COLLATE BINARY
                AND typeof(body_preview)='text' AND body_preview=$preview COLLATE BINARY
                AND typeof(date_utc)='text' AND date_utc=$date COLLATE BINARY
                AND typeof(is_read)='integer' AND is_read=$read AND typeof(is_flagged)='integer' AND is_flagged=$flag
                AND typeof(has_attachments)='integer' AND has_attachments=$hasAttachments
                AND ((raw_mime_storage_key IS NULL AND $raw IS NULL) OR
                    (typeof(raw_mime_storage_key)='text' AND raw_mime_storage_key=$raw COLLATE BINARY))
                AND typeof(plain_text_body)='text' AND plain_text_body=$plain COLLATE BINARY
                AND ((html_body IS NULL AND $html IS NULL) OR (typeof(html_body)='text' AND html_body=$html COLLATE BINARY))
                AND typeof(is_body_truncated)='integer' AND is_body_truncated=0
                AND ((provider_message_id IS NULL AND $provider IS NULL) OR (typeof(provider_message_id)='text' AND provider_message_id=$provider COLLATE BINARY))
                AND typeof(bcc_json)='text' AND bcc_json=$bcc COLLATE BINARY
                AND typeof(has_known_date)='integer' AND has_known_date=$known
                AND typeof(content_projection_status)='integer' AND content_projection_status=0
                AND typeof(content_diagnostic_codes_json)='text' AND content_diagnostic_codes_json='[]' COLLATE BINARY
                AND content_publication_token IS NULL;
            """,token,transaction,("$id",s.Id),("$account",s.AccountId),("$folder",s.FolderId),("$thread",s.ThreadId),
                ("$from",s.From),("$to",DataJsonSerializer.SerializeStrings(s.To)),("$cc",DataJsonSerializer.SerializeStrings(s.Cc)),
                ("$subject",s.Subject),("$preview",s.BodyPreview),("$date",FormatInstant(s.Date)),("$read",s.IsRead?1:0),
                ("$flag",s.IsFlagged?1:0),("$plain",message.PlainTextBody),("$html",message.HtmlBody),
                ("$provider",s.ProviderMessageId),("$bcc",DataJsonSerializer.SerializeStrings(message.Bcc ?? throw InvalidPeerRestore())),
                ("$known",s.HasKnownDate?1:0),("$hasAttachments",s.HasAttachments?1:0),("$raw",rawKey)).ConfigureAwait(false)!=1 ||
            await ScalarAsync<long>(connection,"""
                SELECT (SELECT count(*) FROM provider_content_publications WHERE message_id=$id COLLATE BINARY)+
                    (SELECT count(*) FROM local_import_message_creations WHERE message_id=$id COLLATE BINARY);
            """,token,transaction,("$id",s.Id)).ConfigureAwait(false)!=0) throw InvalidPeerRestore();
        await RequireExactRestoredMessageAssetsAsync(connection,transaction,message,token).ConfigureAwait(false);
        var generation=await ScalarAsync<string>(connection,"""
            SELECT CASE WHEN typeof(message_id)='text' AND typeof(incarnation)='text'
                AND length(CAST(incarnation AS BLOB))=32 AND incarnation NOT GLOB '*[^0-9a-f]*'
                THEN incarnation ELSE NULL END FROM message_row_incarnations WHERE message_id=$id COLLATE BINARY;
            """,token,transaction,("$id",s.Id)).ConfigureAwait(false);
        if (!IsValidMessageIncarnation(generation) || await ScalarAsync<long>(connection,
            "SELECT count(*) FROM message_row_incarnations WHERE message_id=$id COLLATE BINARY;",
            token,transaction,("$id",s.Id)).ConfigureAwait(false)!=1) throw InvalidPeerRestore();
        if (options.EnableFullTextSearch &&
            (await ScalarAsync<long>(connection,"SELECT count(*) FROM messages_fts WHERE message_id=$id COLLATE BINARY;",
                token,transaction,("$id",s.Id)).ConfigureAwait(false)!=1 ||
             await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM messages_fts WHERE typeof(message_id)='text' AND message_id=$id COLLATE BINARY
                    AND typeof(subject)='text' AND subject=$subject COLLATE BINARY
                    AND typeof(sender)='text' AND sender=$sender COLLATE BINARY
                    AND typeof(recipients)='text' AND recipients=$recipients COLLATE BINARY
                    AND typeof(body_preview)='text' AND body_preview=$preview COLLATE BINARY
                    AND typeof(attachment_names)='text' AND attachment_names=$attachmentNames COLLATE BINARY;
                """,token,transaction,("$id",s.Id),("$subject",s.Subject),("$sender",s.From),
                    ("$recipients",string.Join(' ',s.To.Concat(s.Cc))),("$preview",s.BodyPreview),
                    ("$attachmentNames",string.Join(' ',message.Attachments.Select(attachment=>attachment.FileName)))).ConfigureAwait(false)!=1))
            throw InvalidPeerRestore();
        return generation!; // exact current local observation, zero is valid
    }
    private async Task RequireExactRestoredMessageAssetsAsync(SqliteConnection connection, SqliteTransaction transaction,
        MailMessage message, CancellationToken token)
    {
        if (await ScalarAsync<long>(connection,"SELECT count(*) FROM attachments WHERE message_id=$id COLLATE BINARY;",
            token,transaction,("$id",message.Summary.Id)).ConfigureAwait(false)!=message.Attachments.Count ||
            await ScalarAsync<long>(connection,"SELECT count(*) FROM mime_parts WHERE message_id=$id COLLATE BINARY;",
            token,transaction,("$id",message.Summary.Id)).ConfigureAwait(false)!=message.Parts.Count) throw InvalidPeerRestore();
        foreach (var part in message.Parts)
        {
            var equivalent=0;
            foreach (var candidate in message.Parts) if (candidate==part) equivalent++;
            if (await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM mime_parts WHERE typeof(message_id)='text' AND message_id=$message COLLATE BINARY
                    AND typeof(content_type)='text' AND content_type=$type COLLATE BINARY
                    AND ((file_name IS NULL AND $name IS NULL) OR (typeof(file_name)='text' AND file_name=$name COLLATE BINARY))
                    AND typeof(size_bytes)='integer' AND size_bytes=$size
                    AND typeof(storage_key)='text' AND storage_key=$key COLLATE BINARY;
                """,token,transaction,("$message",message.Summary.Id),("$type",part.ContentType),("$name",part.FileName),
                    ("$size",part.SizeBytes),("$key",part.StorageKey)).ConfigureAwait(false)!=equivalent) throw InvalidPeerRestore();
        }
        foreach (var attachment in message.Attachments)
        {
            if (await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM attachments a JOIN attachment_row_incarnations i ON i.attachment_id COLLATE BINARY=a.id
                WHERE typeof(a.id)='text' AND a.id=$id COLLATE BINARY
                    AND typeof(a.message_id)='text' AND a.message_id=$message COLLATE BINARY
                    AND typeof(a.file_name)='text' AND a.file_name=$name COLLATE BINARY
                    AND typeof(a.content_type)='text' AND a.content_type=$type COLLATE BINARY
                    AND typeof(a.size_bytes)='integer' AND a.size_bytes=$size
                    AND typeof(a.content_hash)='text' AND a.content_hash=$hash COLLATE BINARY
                    AND typeof(a.storage_key)='text' AND a.storage_key=$key COLLATE BINARY
                    AND typeof(a.mime_metadata_known)='integer' AND a.mime_metadata_known=$known
                    AND ((a.content_id IS NULL AND $contentId IS NULL) OR (typeof(a.content_id)='text' AND a.content_id=$contentId COLLATE BINARY))
                    AND ((a.disposition IS NULL AND $disposition IS NULL) OR (typeof(a.disposition)='text' AND a.disposition=$disposition COLLATE BINARY))
                    AND typeof(i.attachment_id)='text' AND typeof(i.incarnation)='text'
                    AND length(CAST(i.incarnation AS BLOB))=32 AND i.incarnation NOT GLOB '*[^0-9a-f]*';
                """,token,transaction,("$id",attachment.Id),("$message",message.Summary.Id),("$name",attachment.FileName),
                    ("$type",attachment.ContentType),("$size",attachment.SizeBytes),("$hash",attachment.ContentHash),
                    ("$key",attachment.StorageKey),("$known",attachment.MimeMetadata is null?0:1),
                    ("$contentId",attachment.MimeMetadata?.ContentId),("$disposition",attachment.MimeMetadata?.Disposition)).ConfigureAwait(false)!=1)
                throw InvalidPeerRestore();
        }
    }
}
