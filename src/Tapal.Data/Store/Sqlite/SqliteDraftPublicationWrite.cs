using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record DraftPublicationProjection(MailMessageSummary Summary, string ToJson,
        string CcJson, string BccJson, string PlainTextBody, string? HtmlBody,
        IReadOnlyList<string> AttachmentNames);

    private static DraftPublicationProjection CreateDraftPublicationProjection(
        OwnedDraftPayload captured, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var draft = captured.Payload.Draft;
        var operation = captured.Operation;
        var summary = new MailMessageSummary(operation.MessageId!, operation.AccountId, captured.FolderId,
            draft.From, draft.To, draft.Cc, draft.Subject, DraftBodyPreview(draft.PlainTextBody, token),
            operation.CreatedAt, IsRead: true, IsFlagged: false, HasAttachments: draft.Attachments.Count > 0, ThreadId: null);
        var projection = new DraftPublicationProjection(summary, DataJsonSerializer.SerializeStrings(draft.To),
            DataJsonSerializer.SerializeStrings(draft.Cc), DataJsonSerializer.SerializeStrings(draft.Bcc),
            draft.PlainTextBody, draft.HtmlBody, Array.AsReadOnly(draft.Attachments.Select(item => item.FileName).ToArray()));
        token.ThrowIfCancellationRequested();
        return projection;
    }

    // Borrow the caller's immediate final transaction only after its exact
    // journal/scope/freshness checks. Own inserts intentionally stale the witness;
    // never re-admit or reset it after those mutations.
    private async Task WriteFreshDraftAggregateAsync(SqliteConnection connection, SqliteTransaction transaction,
        OwnedDraftPayload captured, IReadOnlyList<DraftBlobPublication> plans,
        DraftPublicationProjection projection, CancellationToken token)
    {
        if (plans.Count != captured.Payload.Draft.Attachments.Count ||
            projection.Summary.Id != captured.Operation.MessageId || projection.Summary.AccountId != captured.Operation.AccountId ||
            projection.Summary.FolderId != captured.FolderId)
            throw new InvalidDataException("The final draft projection does not match its captured request.");
        await InsertFreshMessageOperationAsync(connection, transaction, captured.Operation, token);
        await RequireDraftAggregateRowAsync(connection, transaction, token);
        var message = projection.Summary;
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO messages(id,account_id,folder_id,thread_id,from_address,to_json,cc_json,bcc_json,
                subject,body_preview,date_utc,has_known_date,is_read,is_flagged,has_attachments,
                provider_message_id,raw_mime_storage_key,plain_text_body,html_body,is_body_truncated)
            VALUES($id,$account,$folder,NULL,$from,$to,$cc,$bcc,$subject,$preview,$date,1,1,0,$attachments,
                NULL,NULL,$plain,$html,0);
            """, token, transaction, ("$id", message.Id), ("$account", message.AccountId), ("$folder", message.FolderId),
            ("$from", message.From), ("$to", projection.ToJson), ("$cc", projection.CcJson), ("$bcc", projection.BccJson),
            ("$subject", message.Subject), ("$preview", message.BodyPreview), ("$date", FormatInstant(message.Date)),
            ("$attachments", plans.Count > 0 ? 1 : 0), ("$plain", projection.PlainTextBody), ("$html", projection.HtmlBody));
        await RequireDraftAggregateRowAsync(connection, transaction, token);
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            var item = plan.Attachment;
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO attachments(id,message_id,file_name,content_type,size_bytes,content_hash,storage_key,
                    mime_metadata_known,content_id,disposition)
                VALUES($id,$message,$name,$type,$length,$hash,$key,0,NULL,NULL);
                """, token, transaction, ("$id", item.Id), ("$message", message.Id), ("$name", item.FileName),
                ("$type", item.ContentType), ("$length", item.SizeBytes), ("$hash", item.ContentHash), ("$key", item.StorageKey));
            await RequireDraftAggregateRowAsync(connection, transaction, token);
        }
        await RefreshFtsAsync(connection, transaction, message, projection.AttachmentNames, token);
        await RecalculateFolderCountsAsync(connection, message.AccountId, token, transaction);
    }

    private static async Task RequireDraftAggregateRowAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        if (await ScalarAsync<long>(connection, "SELECT changes();", token, transaction) != 1)
            throw new InvalidDataException("The final draft insert did not affect exactly one row.");
    }
}
