using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderCommittedInboxPublicationStore
{
    private sealed record ProviderContentSqlProjection(bool Complete, string? From, string? ToJson,
        string? CcJson, string? Subject, string BodyPreview, string PlainTextBody, string? HtmlBody,
        string BccJson, string DiagnosticsJson, DateTimeOffset? HeaderDate, string? VerifiedListId, MailImportance Importance, OriginalCleaningProtectionHeaderObservation? CleaningHeaders);

    public Task<ProviderContentWriteResult> ReplaceProviderContentAsync(string accountId, string fetchToken,
        ProviderContentPayload payload, CancellationToken cancellationToken) =>
        ReplaceProviderContentAsync(accountId, fetchToken, payload, cancellationToken, observeReceivedOriginal: false);

    public Task<ProviderContentWriteResult> ReplaceProviderContentWithInboxObservationAsync(string accountId,
        string fetchToken, ProviderContentPayload payload, CancellationToken cancellationToken) =>
        ReplaceProviderContentAsync(accountId, fetchToken, payload, cancellationToken, observeReceivedOriginal: true);

    private Task<ProviderContentWriteResult> ReplaceProviderContentAsync(string accountId, string fetchToken,
        ProviderContentPayload payload, CancellationToken cancellationToken, bool observeReceivedOriginal)
    {
        ValidateProviderFetchAccount(accountId);
        ValidateProviderFetchToken(fetchToken);
        cancellationToken.ThrowIfCancellationRequested();
        // Hold before copying borrowed MIME/attachment bytes or planning blobs.
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            return Task.FromResult(new ProviderContentWriteResult(
                ProviderContentWriteKind.NotAdmitted, HoldCode: ProviderContentPublicationHoldCode.ScopeMismatch));
        var snapshot = ProviderContentPayloadSnapshot.Capture(payload, cancellationToken);
        return ReplaceProviderContentCoreAsync(accountId, fetchToken, snapshot, cancellationToken, observeReceivedOriginal);
    }

    private async Task<ProviderContentWriteResult> ReplaceProviderContentCoreAsync(string accountId, string fetchToken,
        ProviderContentPayloadSnapshot snapshot, CancellationToken ct, bool observeReceivedOriginal)
    {
        using (snapshot)
        {
            var payload = snapshot.Payload;
            var fingerprint = ProviderContentPayloadFingerprint.Compute(snapshot, ct);
            var evidenceFingerprint = ProviderContentPayloadFingerprint.ComputeListEvidenceV2(snapshot, fingerprint, ct);
            var importanceFingerprint = ProviderContentPayloadFingerprint.ComputeImportanceEvidenceV1(snapshot, fingerprint, ct);
            var cleaningFingerprint = ProviderContentPayloadFingerprint.ComputeCleaningProtectionEvidenceV1(snapshot, fingerprint, ct);
            var projection = CreateProviderContentSqlProjection(payload);
            var plans = new List<ProviderBlobPublication>(payload.Attachments.Count + 1)
                { AttachmentBlobStore.PlanProviderRaw(fetchToken, payload.RawMime.Span) };
            foreach (var item in payload.Attachments)
            {
                ct.ThrowIfCancellationRequested();
                plans.Add(AttachmentBlobStore.PlanProviderAttachment(fetchToken, item.Ordinal,
                    item.FileName, item.ContentType, item.MimeMetadata, item.Content.Span));
            }
            var lease = await AcquireOperationLeaseAsync(ct);
            await using var profilePhysical1 = RetainProfileSqlResource(lease);
            using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
            try
            {
                await InitializeCoreAsync(ct);
                var connection = await OpenConnectionAsync(ct);
                await using var profilePhysical2 = RetainProfileSqlResource(connection);
                try
                {
                    await RequireDeletionForeignKeysAsync(connection, ct);
                    ProviderContentFetchTicket ticket;
                    {
                        var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                        using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                        try
                        {
                            var prior = await ReadProviderContentPublicationInTransactionAsync(connection, transaction, accountId, fetchToken, ct);
                            if (prior.Kind != ProviderContentPublicationKind.Unknown)
                                return ProviderContentExistingResult(prior, fingerprint, evidenceFingerprint, importanceFingerprint, cleaningFingerprint);
                            var admission = await InspectProviderPublicationTicketAsync(connection, transaction, accountId, fetchToken, ct);
                            if (admission.Hold is not null)
                                return new(ProviderContentWriteKind.NotAdmitted, admission.Ticket?.MessageId, admission.Hold);
                            ticket = admission.Ticket!;
                            var hold = await InspectPop3RawIdentityAsync(connection, transaction, ticket, plans[0].Sha256, plans[0].Length, ct)
                                ?? await InspectProviderContentAggregateAsync(connection, transaction, ticket, ct)
                                ?? await InspectProspectiveProviderContentAggregateAsync(connection, transaction, ticket, projection, plans, ct);
                            if (hold is not null) return new(ProviderContentWriteKind.NotAdmitted, ticket.MessageId, hold);
                            await InsertProviderPublicationPlanAsync(connection, transaction, ticket, payload, fingerprint,
                                evidenceFingerprint, importanceFingerprint, cleaningFingerprint, projection, plans, ct);
                            await transaction.CommitAsync(ct);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    for (var ordinal = 0; ordinal < plans.Count; ordinal++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var bytes = ordinal == 0 ? payload.RawMime : payload.Attachments[ordinal - 1].Content;
                        await blobStore.PublishProviderBlobAsync(plans[ordinal], bytes, ct);
                        await VerifyProviderContentBlobAsync(plans[ordinal], bytes, ct);
                    }

                    {
                        var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                        using var profilePhysical4 = RetainProfileSqlResourceSynchronously(transaction);
                        try
                        {
                            var journal = await ReadProviderContentPublicationInTransactionAsync(connection, transaction, accountId, fetchToken, ct);
                            if (journal.Kind != ProviderContentPublicationKind.Planned ||
                                journal.Publication?.PayloadSha256 != fingerprint ||
                                journal.Publication?.ListEvidenceSha256 != evidenceFingerprint ||
                                journal.Publication?.ImportanceEvidenceSha256 != importanceFingerprint ||
                                journal.Publication?.CleaningProtectionEvidenceSha256 != cleaningFingerprint)
                                throw new InvalidOperationException("The prepared provider publication no longer matches this operation.");
                            if (!await ProviderPublicationPlansMatchAsync(connection, transaction, plans, ct))
                                throw InvalidProviderPublication();
                            var admission = await InspectProviderPublicationTicketAsync(connection, transaction, accountId, fetchToken, ct);
                            var hold = admission.Hold;
                            if (hold is null && admission.Ticket != ticket) hold = ProviderContentPublicationHoldCode.ScopeMismatch;
                            if (hold is null)
                                hold = await InspectPop3RawIdentityAsync(connection, transaction, ticket, plans[0].Sha256, plans[0].Length, ct);
                            if (hold is null)
                                hold = await InspectProspectiveProviderContentAggregateAsync(connection, transaction, ticket, projection, plans, ct);
                            if (hold is null)
                                hold = await CaptureProviderContentPreviousAggregateAsync(connection, transaction, ticket, DateTimeOffset.UtcNow, ct);
                            if (hold is not null)
                            {
                                await FinishProviderContentPublicationAsync(connection, transaction, ticket.Token, hold, ct);
                                await transaction.CommitAsync(ct);
                                return new(ProviderContentWriteKind.Held, ticket.MessageId, hold);
                            }
                            await WriteProviderContentAggregateAsync(connection, transaction, ticket, projection, plans, ct);
                            // All aggregate changes and the last projection setter invalidate
                            // this ticket. The entry check held an immediate transaction;
                            // never renew it or demand currentness after our own writes.
                            // Persist every qualifying original, independently of optional live checks.
                            // Its identity and order enter the SAME terminal journal transition.
                            var committedOriginal = payload.Status == ProviderContentProjectionStatus.Complete
                                ? await CaptureCommittedInboxOriginalAsync(connection, transaction, ticket, plans[0], ct) : null;
                            await FinishProviderContentPublicationAsync(connection, transaction, ticket.Token, hold: null, ct, committedOriginal);
                            await VerifyPop3FirstRawIdentityAsync(connection, transaction, ticket, plans[0].Sha256, plans[0].Length, ct);
                            await transaction.CommitAsync(ct);
                            return new(ProviderContentWriteKind.Committed, ticket.MessageId)
                                { CommittedInboxOriginal = observeReceivedOriginal ? committedOriginal : null };
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
    }

    private static async Task<ProviderCommittedInboxOriginal?> CaptureCommittedInboxOriginalAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProviderContentFetchTicket ticket,
        ProviderBlobPublication raw, CancellationToken token)
    {
        if (ticket.Route is not (ProviderContentFetchRoute.Imap or ProviderContentFetchRoute.Gmail or ProviderContentFetchRoute.Graph) ||
            ticket.AccountIncarnationId is not { } accountIncarnation) return null;
        var summary = await ReadSummaryAsync(connection, ticket.MessageId, token, transaction);
        if (summary is null || summary.Id != ticket.MessageId || summary.AccountId != ticket.AccountId ||
            summary.FolderId != ticket.FolderId || summary.LocalIncarnationToken is not { } rowIncarnation)
            return null;
        var source = new MailSourceLifetimeClaim(ticket.AccountId, accountIncarnation, ticket.MessageId, rowIncarnation);
        if (!await ObserveMailSourceLifetimeInTransactionAsync(connection, transaction, source, token) ||
            await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages AS message
                  JOIN folders AS folder ON folder.id COLLATE BINARY = message.folder_id
                    AND folder.account_id COLLATE BINARY = message.account_id
                  WHERE message.id COLLATE BINARY = $message AND message.account_id COLLATE BINARY = $account
                    AND message.folder_id COLLATE BINARY = $folder
                    AND folder.kind COLLATE BINARY = 'Inbox'
                    AND message.content_publication_token COLLATE BINARY = $token
                    AND message.content_projection_status = 1
                    AND message.raw_mime_storage_key COLLATE BINARY = $raw);
                """, token, transaction, ("$message", ticket.MessageId), ("$account", ticket.AccountId),
                ("$folder", ticket.FolderId), ("$token", ticket.Token), ("$raw", raw.StorageKey)) != 1)
            return null;
        var previousOrder = await ScalarAsync<long>(connection, """
            SELECT COALESCE(MAX(reply_watch_commit_order), 0)
            FROM provider_content_publications WHERE reply_watch_origin_version = 1;
            """, token, transaction);
        // Exhaustion records a durable unorderable original; it does not stop mail.
        // Database/schema/publication failures still fail this original transaction.
        var order = previousOrder >= 9223372036854775806L ? 0 : checked(previousOrder + 1);
        return new(source, ticket.FolderId, ticket.Token, ticket.Route,
            FingerprintSelectedRawPointer(raw.StorageKey), raw.Sha256, raw.Length, order);
    }

    private static ProviderContentWriteResult ProviderContentExistingResult(
        ProviderContentPublicationObservation prior, string fingerprint, string evidenceFingerprint, string importanceFingerprint, string cleaningFingerprint)
    {
        var record = prior.Publication ?? throw InvalidProviderPublication();
        // Historical null-digest rows retain the exact v1 retry contract. A
        // newly prepared row always has the v2 digest (migration insert guard),
        // so a same-raw but different List-ID claim is a plan conflict.
        if (record.PayloadSha256 != fingerprint ||
            (record.ListEvidenceSha256 is { } retainedEvidence && retainedEvidence != evidenceFingerprint) ||
            (record.ImportanceEvidenceSha256 is { } retainedImportance && retainedImportance != importanceFingerprint) ||
            (record.CleaningProtectionEvidenceSha256 is { } retainedCleaning && retainedCleaning != cleaningFingerprint))
            return new(ProviderContentWriteKind.Conflict, record.Fetch.MessageId, ProviderContentPublicationHoldCode.PlanMismatch);
        return prior.Kind switch
        {
            ProviderContentPublicationKind.Committed => new(ProviderContentWriteKind.AlreadyCommitted, record.Fetch.MessageId),
            ProviderContentPublicationKind.Planned => new(ProviderContentWriteKind.Pending, record.Fetch.MessageId),
            ProviderContentPublicationKind.Held => new(ProviderContentWriteKind.Held, record.Fetch.MessageId, record.HoldCode),
            _ => throw InvalidProviderPublication()
        };
    }

    private static async Task<(ProviderContentFetchTicket? Ticket, ProviderContentPublicationHoldCode? Hold)>
        InspectProviderPublicationTicketAsync(SqliteConnection connection, SqliteTransaction transaction,
            string accountId, string fetchToken, CancellationToken ct)
    {
        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE token = $token AND account_id = $account);
            """, ct, transaction, ("$token", fetchToken), ("$account", accountId)) != 1)
            return (null, ProviderContentPublicationHoldCode.TargetMissing);
        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
        var observation = await ReadProviderFetchTicketAsync(connection, transaction, fetchToken, encoding, ct);
        var ticket = observation.Ticket ?? throw InvalidProviderFetchTicket();
        if (ticket.AccountId != accountId) throw InvalidProviderFetchTicket();
        if (observation.Kind == ProviderContentFetchObservationKind.Cancelled)
            return (ticket, ProviderContentPublicationHoldCode.Cancelled);
        if (observation.Kind != ProviderContentFetchObservationKind.Current)
            return (ticket, ProviderContentPublicationHoldCode.TicketStale);
        var target = await InspectProviderFetchTargetAsync(connection, transaction,
            new(ticket.AccountId, ticket.MessageId, ticket.FolderId, ticket.Route, ticket.ProviderMessageId, ticket.ImapLocation), ct);
        var hold = target.Kind switch
        {
            ProviderContentFetchAdmissionKind.Ready => (ProviderContentPublicationHoldCode?)null,
            ProviderContentFetchAdmissionKind.MissingTarget => ProviderContentPublicationHoldCode.TargetMissing,
            ProviderContentFetchAdmissionKind.LocationUncertain => ProviderContentPublicationHoldCode.LocationUncertain,
            ProviderContentFetchAdmissionKind.PendingLocalOperation => ProviderContentPublicationHoldCode.PendingLocalOperation,
            ProviderContentFetchAdmissionKind.ResourceLimit => ProviderContentPublicationHoldCode.ResourceLimit,
            _ => ProviderContentPublicationHoldCode.ScopeMismatch
        };
        if (hold is null && target.MessageId != ticket.MessageId) hold = ProviderContentPublicationHoldCode.ScopeMismatch;
        return (ticket, hold);
    }

    private static ProviderContentSqlProjection CreateProviderContentSqlProjection(ProviderContentPayload payload)
    {
        var codes = "[" + string.Join(",", payload.Diagnostics.Select(code => (int)code).Order()
            .Select(code => code.ToString(CultureInfo.InvariantCulture))) + "]";
        var projection = payload.Projection;
        if (payload.Status == ProviderContentProjectionStatus.RawRetained)
            return new(false, null, null, null, null, string.Empty, string.Empty, null, "[]", codes, null, null, MailImportance.Unknown, null);
        if (projection is null) throw new InvalidDataException("A complete provider projection is required.");
        var plain = projection.PlainTextBody ?? string.Empty;
        var end = plain.AsSpan().IndexOfAny('\r', '\n');
        var length = Math.Min(end < 0 ? plain.Length : end, 256);
        if (length > 0 && length < plain.Length && char.IsHighSurrogate(plain[length - 1])) length--;
        return new(true, projection.From, DataJsonSerializer.SerializeStrings(projection.To),
            DataJsonSerializer.SerializeStrings(projection.Cc), projection.Subject, plain[..length], plain,
            projection.HtmlBody, DataJsonSerializer.SerializeStrings(projection.Bcc), codes, projection.HeaderDate,
            projection.MailingListEvidence.ObservedListId, projection.ObservedImportance, projection.CleaningProtectionHeaders);
    }

    private static async Task InsertProviderPublicationPlanAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProviderContentFetchTicket ticket, ProviderContentPayload payload, string fingerprint,
        string evidenceFingerprint, string importanceFingerprint, string cleaningFingerprint, ProviderContentSqlProjection projection,
        IReadOnlyList<ProviderBlobPublication> plans, CancellationToken ct)
    {
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO provider_content_publications (fetch_token,account_id,message_id,folder_id,route,
                provider_message_id,imap_mailbox_path,imap_uid_validity,prepared_at_utc,payload_version,payload_sha256,
                list_evidence_sha256,importance_evidence_sha256,cleaning_protection_evidence_sha256,projection_status,diagnostic_codes_json,planned_blob_count,attachment_count,state)
            VALUES ($token,$account,$message,$folder,$route,$provider,$mailbox,$epoch,$prepared,$version,$hash,
                $evidenceHash,$importanceHash,$cleaningHash,$status,$diagnostics,$plans,$attachments,'Planned');
            """, ct, transaction, ("$token", ticket.Token), ("$account", ticket.AccountId), ("$message", ticket.MessageId),
            ("$folder", ticket.FolderId), ("$route", ticket.Route.ToString()), ("$provider", ticket.ProviderMessageId),
            ("$mailbox", ticket.ImapLocation?.FolderProviderPath), ("$epoch", ticket.ImapLocation?.UidValidity),
            ("$prepared", FormatInstant(DateTimeOffset.UtcNow)), ("$version", ProviderContentPayloadFingerprint.Version),
            ("$hash", fingerprint), ("$evidenceHash", evidenceFingerprint), ("$importanceHash", importanceFingerprint),
            ("$cleaningHash", cleaningFingerprint),
            ("$status", (int)payload.Status), ("$diagnostics", projection.DiagnosticsJson),
            ("$plans", plans.Count), ("$attachments", payload.Attachments.Count));
        foreach (var plan in plans)
        {
            ct.ThrowIfCancellationRequested();
            var item = plan.Attachment;
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO provider_content_publication_blobs (fetch_token,ordinal,kind,storage_key,plaintext_length,
                    sha256,attachment_id,file_name,content_type,mime_metadata_known,content_id,disposition)
                VALUES ($token,$ordinal,$kind,$key,$length,$hash,$id,$name,$type,$known,$cid,$disposition);
                """, ct, transaction, ("$token", ticket.Token), ("$ordinal", plan.Ordinal), ("$kind", plan.Kind.ToString()),
                ("$key", plan.StorageKey), ("$length", plan.Length), ("$hash", plan.Sha256), ("$id", item?.Id),
                ("$name", item?.FileName), ("$type", item?.ContentType), ("$known", item is null ? (int?)null : 1),
                ("$cid", item?.MimeMetadata?.ContentId), ("$disposition", item?.MimeMetadata?.Disposition));
        }
        if (!await ProviderPublicationPlansMatchAsync(connection, transaction, plans, ct)) throw InvalidProviderPublication();
    }

    private static async Task<bool> ProviderPublicationPlansMatchAsync(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyList<ProviderBlobPublication> plans, CancellationToken ct)
    {
        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM (SELECT 1 FROM provider_content_publication_blobs WHERE fetch_token = $token LIMIT 4098);
            """, ct, transaction, ("$token", plans[0].FetchToken)) != plans.Count) return false;
        foreach (var plan in plans)
        {
            ct.ThrowIfCancellationRequested();
            var item = plan.Attachment;
            if (await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM provider_content_publication_blobs WHERE fetch_token = $token AND ordinal = $ordinal
                  AND kind IS $kind AND storage_key IS $key AND plaintext_length IS $length AND sha256 IS $hash
                  AND attachment_id IS $id AND file_name IS $name AND content_type IS $type
                  AND mime_metadata_known IS $known AND content_id IS $cid AND disposition IS $disposition;
                """, ct, transaction, ("$token", plan.FetchToken), ("$ordinal", plan.Ordinal), ("$kind", plan.Kind.ToString()),
                ("$key", plan.StorageKey), ("$length", plan.Length), ("$hash", plan.Sha256), ("$id", item?.Id),
                ("$name", item?.FileName), ("$type", item?.ContentType), ("$known", item is null ? (int?)null : 1),
                ("$cid", item?.MimeMetadata?.ContentId), ("$disposition", item?.MimeMetadata?.Disposition)) != 1) return false;
        }
        return true;
    }

    private async Task VerifyProviderContentBlobAsync(ProviderBlobPublication plan, ReadOnlyMemory<byte> expected, CancellationToken ct)
    {
        var actual = await blobStore.ReadBytesWithoutMigrationAsync(plan.StorageKey, plan.Length, ct);
        if (actual is null) throw new IOException("A planned provider file could not be read back.");
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!actual.AsSpan().SequenceEqual(expected.Span))
                throw new InvalidDataException("A planned provider file does not match the captured content.");
        }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }

    private static async Task FinishProviderContentPublicationAsync(SqliteConnection connection, SqliteTransaction transaction,
        string fetchToken, ProviderContentPublicationHoldCode? hold, CancellationToken ct,
        ProviderCommittedInboxOriginal? original = null)
    {
        await ExecuteNonQueryAsync(connection, """
            UPDATE provider_content_publications SET state = $state, completed_at_utc = $completed, hold_code = $hold,
                reply_watch_origin_version = $originVersion,
                reply_watch_message_incarnation = $messageIncarnation,
                reply_watch_commit_order = $commitOrder
            WHERE fetch_token = $token AND state = 'Planned';
            """, ct, transaction, ("$token", fetchToken), ("$state", hold is null ? "Committed" : "Held"),
            ("$completed", FormatInstant(DateTimeOffset.UtcNow)), ("$hold", hold?.ToString()),
            ("$originVersion", original is null ? 0 : original.CommitOrder == 0 ? 2 : 1),
            ("$messageIncarnation", original?.Source.MessageLocalIncarnationToken),
            ("$commitOrder", original is { CommitOrder: > 0 } ? original.CommitOrder : (long?)null));
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
            throw new InvalidOperationException("The provider publication outcome could not be acknowledged.");
    }

    private async Task WriteProviderContentAggregateAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProviderContentFetchTicket ticket, ProviderContentSqlProjection projection, IReadOnlyList<ProviderBlobPublication> plans,
        CancellationToken ct)
    {
        var datePolicy = GetProviderContentDatePolicy(ticket, projection);
        await ExecuteNonQueryAsync(connection, """
            UPDATE messages SET from_address = CASE WHEN $complete = 1 THEN $from ELSE from_address END,
                to_json = CASE WHEN $complete = 1 THEN $to ELSE to_json END,
                cc_json = CASE WHEN $complete = 1 THEN $cc ELSE cc_json END,
                subject = CASE WHEN $complete = 1 THEN $subject ELSE subject END,
                date_utc = CASE WHEN $adoptMimeDate = 1 THEN $mimeDate ELSE date_utc END,
                has_known_date = CASE WHEN $adoptMimeDate = 1 THEN $mimeDateKnown ELSE has_known_date END,
                body_preview = $preview, plain_text_body = $plain, html_body = $html, bcc_json = $bcc,
                is_body_truncated = $truncated, has_attachments = $hasAttachments, raw_mime_storage_key = $raw
            WHERE id = $id AND account_id = $account AND folder_id = $folder;
            """, ct, transaction, ("$complete", projection.Complete ? 1 : 0), ("$from", projection.From),
            ("$to", projection.ToJson), ("$cc", projection.CcJson), ("$subject", projection.Subject),
            ("$adoptMimeDate", datePolicy.Adopt ? 1 : 0), ("$mimeDate", datePolicy.DateUtc), ("$mimeDateKnown", datePolicy.HasKnownDate),
            ("$preview", projection.BodyPreview), ("$plain", projection.PlainTextBody), ("$html", projection.HtmlBody),
            ("$bcc", projection.BccJson), ("$truncated", projection.Complete ? 0 : 1), ("$hasAttachments", plans.Count > 1 ? 1 : 0),
            ("$raw", plans[0].StorageKey), ("$id", ticket.MessageId), ("$account", ticket.AccountId), ("$folder", ticket.FolderId));
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
            throw new InvalidOperationException("The provider target changed during content replacement.");
        await ExecuteNonQueryAsync(connection, """
            DELETE FROM messages_fts WHERE message_id = $id;
            DELETE FROM attachments WHERE message_id = $id;
            DELETE FROM mime_parts WHERE message_id = $id;
            INSERT INTO mime_parts(message_id,content_type,file_name,size_bytes,storage_key)
            VALUES ($id,'message/rfc822',NULL,$length,$raw);
            """, ct, transaction, ("$id", ticket.MessageId), ("$length", plans[0].Length), ("$raw", plans[0].StorageKey));
        foreach (var plan in plans.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            var item = plan.Attachment ?? throw InvalidProviderPublication();
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO attachments(id,message_id,file_name,content_type,size_bytes,content_hash,storage_key,
                    mime_metadata_known,content_id,disposition)
                VALUES ($attachment,$id,$name,$type,$length,$hash,$key,1,$cid,$disposition);
                """, ct, transaction, ("$attachment", item.Id), ("$id", ticket.MessageId), ("$name", item.FileName),
                ("$type", item.ContentType), ("$length", item.SizeBytes), ("$hash", item.ContentHash), ("$key", item.StorageKey),
                ("$cid", item.MimeMetadata!.ContentId), ("$disposition", item.MimeMetadata.Disposition));
        }
        if (options.EnableFullTextSearch)
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO messages_fts(message_id,subject,sender,recipients,body_preview,attachment_names)
                SELECT m.id,m.subject,m.from_address,m.to_json || ' ' || m.cc_json,m.body_preview,
                    COALESCE((SELECT group_concat(file_name,' ') FROM attachments WHERE message_id = m.id),'')
                FROM messages m WHERE m.id = $id;
                """, ct, transaction, ("$id", ticket.MessageId));
        // Gmail owns observed folder counts in its normal label traversal.
        // A filtered provider search can publish this same content projection,
        // but its matching rows are not a folder inventory. Content replacement
        // does not change message membership or read state, so keep Gmail counts
        // untouched while retaining the older other-provider reconciliation.
        if (ticket.Route != ProviderContentFetchRoute.Gmail)
            await ExecuteNonQueryAsync(connection, """
                UPDATE folders SET total_count = (SELECT COUNT(*) FROM messages WHERE account_id = $account AND folder_id = $folder),
                    unread_count = (SELECT COUNT(*) FROM messages WHERE account_id = $account AND folder_id = $folder AND is_read = 0)
                WHERE id = $folder AND account_id = $account;
                """, ct, transaction, ("$folder", ticket.FolderId), ("$account", ticket.AccountId));
        await ExecuteNonQueryAsync(connection, """
            UPDATE messages SET content_projection_status = $status, content_diagnostic_codes_json = $diagnostics,
                content_publication_token = $token WHERE id = $id AND account_id = $account AND folder_id = $folder;
            """, ct, transaction, ("$status", projection.Complete ? 1 : 2),
            ("$diagnostics", projection.DiagnosticsJson), ("$token", ticket.Token),
            ("$id", ticket.MessageId), ("$account", ticket.AccountId), ("$folder", ticket.FolderId));
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
            throw new InvalidOperationException("The provider projection could not be selected.");
        // All content and projection invalidation triggers have now run. Restore
        // only this parser-verified value after the final selected status/token;
        // it becomes visible with the journal's Committed transition atomically.
        await ExecuteNonQueryAsync(connection,
            "DELETE FROM message_mime_list_evidence WHERE message_id = $id;", ct, transaction,
            ("$id", ticket.MessageId));
        if (projection.VerifiedListId is { } listId)
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO message_mime_list_evidence(message_id, observed_list_id, source,
                    cleaning_list_id, cleaning_list_unsubscribe, cleaning_raw_sha256)
                VALUES ($id, $listId, 5, $cleaningId, $cleaningUnsubscribe, $cleaningRaw);
                """, ct, transaction, ("$id", ticket.MessageId), ("$listId", listId),
                ("$cleaningId", projection.CleaningHeaders?.ListId),
                ("$cleaningUnsubscribe", projection.CleaningHeaders?.ListUnsubscribe),
                ("$cleaningRaw", projection.CleaningHeaders?.RawSha256));
        // Restore only the proof bound to this operation's copied raw MIME after
        // the final content invalidation. The original journal commit selects it.
        await ExecuteNonQueryAsync(connection, """
            UPDATE messages SET mime_importance = $importance, mime_importance_raw_sha256 = $rawHash
            WHERE id = $id AND account_id = $account AND folder_id = $folder
              AND content_publication_token = $token;
            """, ct, transaction,
            ("$importance", MailImportancePolicy.IsKnown(projection.Importance) ? (int)projection.Importance : (int?)null),
            ("$rawHash", MailImportancePolicy.IsKnown(projection.Importance) ? plans[0].Sha256 : null),
            ("$id", ticket.MessageId), ("$account", ticket.AccountId), ("$folder", ticket.FolderId), ("$token", ticket.Token));
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
            throw new InvalidOperationException("The provider Importance projection could not be selected.");
    }
}
