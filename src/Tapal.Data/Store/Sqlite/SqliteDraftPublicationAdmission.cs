using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record DraftPublicationScope(string AccountProviderKind, string AccountPrimaryAddress,
        bool AccountIsEnabled, string DraftsProviderPath);

    private static async Task<(DraftPublicationScope? Scope, DraftPublicationReason? Reason)>
        InspectDraftPublicationScopeAsync(SqliteConnection connection, SqliteTransaction transaction,
            OwnedDraftPayload captured, DraftPublicationScope? expected, CancellationToken token)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(captured.Operation.AccountId))
            return (null, expected is null ? DraftPublicationReason.ScopeMismatch : DraftPublicationReason.ScopeChanged);

        var encoding = await ReadDraftAdmissionEncodingAsync(connection, transaction, token);
        string provider, address;
        bool enabled;
        MailProviderKind providerKind;
        {
            var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(provider_kind)='text' AND length(CAST(provider_kind AS BLOB))<=16384
                    THEN CAST(provider_kind AS BLOB) ELSE NULL END,
                CASE WHEN typeof(primary_address)='text' AND length(CAST(primary_address AS BLOB))<=16384
                    THEN CAST(primary_address AS BLOB) ELSE NULL END,
                is_enabled, typeof(is_enabled),
                length(CAST(provider_kind AS BLOB)), length(CAST(primary_address AS BLOB))
            FROM accounts WHERE id IS $account;
            """, transaction);
            await using var profilePhysical1 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$account", captured.Operation.AccountId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                await using var profilePhysical2 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(token)) return (null, DraftPublicationReason.AccountMissing);
                    if (OverLimit(reader, 4) || OverLimit(reader, 5)) return (null, DraftPublicationReason.ResourceLimit);
                    var observedProvider = ReadDraftScopeText(reader, 0, encoding);
                    var observedAddress = ReadDraftScopeText(reader, 1, encoding);
                    if (observedProvider is null || observedAddress is null ||
                        !Enum.TryParse<MailProviderKind>(observedProvider, out var kind) || !Enum.IsDefined(kind) ||
                        kind.ToString() != observedProvider || reader.GetString(3) != "integer")
                        return (null, DraftPublicationReason.ScopeMismatch);
                    var rawEnabled = reader.GetInt64(2);
                    if (rawEnabled is not (0 or 1)) return (null, DraftPublicationReason.ScopeMismatch);
                    provider = observedProvider; address = observedAddress; enabled = rawEnabled == 1;
                    providerKind = kind;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        // First planning and final aggregate insertion both call this within
        // BEGIN IMMEDIATE. A changed provider cannot turn a prior Bcc plan into
        // a newly acknowledged Gmail draft.
        if (captured.Payload.Draft.Bcc.Count > 0 &&
            (!enabled || providerKind is not (MailProviderKind.ImapSmtp or MailProviderKind.MicrosoftGraph)))
            return (null, expected is null ? DraftPublicationReason.ScopeMismatch : DraftPublicationReason.ScopeChanged);

        string path;
        {
            var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(account_id)='text' AND length(CAST(account_id AS BLOB))<=16384
                    THEN CAST(account_id AS BLOB) ELSE NULL END,
                CASE WHEN typeof(kind)='text' AND length(CAST(kind AS BLOB))<=16384
                    THEN CAST(kind AS BLOB) ELSE NULL END,
                CASE WHEN typeof(COALESCE(provider_path,name))='text'
                    AND length(CAST(COALESCE(provider_path,name) AS BLOB))<=16384
                    THEN CAST(COALESCE(provider_path,name) AS BLOB) ELSE NULL END,
                length(CAST(account_id AS BLOB)), length(CAST(kind AS BLOB)),
                length(CAST(COALESCE(provider_path,name) AS BLOB))
            FROM folders WHERE id IS $folder;
            """, transaction);
            await using var profilePhysical3 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$folder", captured.FolderId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                await using var profilePhysical4 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(token)) return (null, DraftPublicationReason.DestinationMissing);
                    if (OverLimit(reader, 3) || OverLimit(reader, 4) || OverLimit(reader, 5))
                        return (null, DraftPublicationReason.ResourceLimit);
                    var account = ReadDraftScopeText(reader, 0, encoding);
                    var kind = ReadDraftScopeText(reader, 1, encoding);
                    var observedPath = ReadDraftScopeText(reader, 2, encoding);
                    if (account != captured.Operation.AccountId || kind != WellKnownFolder.Drafts.ToString() ||
                        observedPath is null || observedPath != captured.Payload.DraftsFolderProviderPath)
                        return (null, DraftPublicationReason.ScopeMismatch);
                    path = observedPath;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        token.ThrowIfCancellationRequested();
        var scope = new DraftPublicationScope(provider, address, enabled, path);
        return expected is not null && scope != expected
            ? (null, DraftPublicationReason.ScopeChanged) : (scope, null);

        static bool OverLimit(SqliteDataReader reader, int ordinal) =>
            !reader.IsDBNull(ordinal) && reader.GetInt64(ordinal) > 16384;
    }

    private static async Task<Encoding> ReadDraftAdmissionEncodingAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        var command = CreateCommand(connection, "PRAGMA encoding;", transaction);
        await using var profilePhysical5 = RetainProfileSqlResource(command);
        try
        {
            return (await command.ExecuteScalarAsync(token)) switch
            {
                "UTF-8" => new UTF8Encoding(false, true),
                "UTF-16le" => new UnicodeEncoding(false, false, true),
                "UTF-16be" => new UnicodeEncoding(true, false, true),
                _ => throw new InvalidDataException("The draft database encoding is unsupported.")
            };

        }
        catch (Exception profileBodyFailure)
        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string? ReadDraftScopeText(SqliteDataReader reader, int ordinal, Encoding encoding)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var bytes = reader.GetFieldValue<byte[]>(ordinal);
        try
        {
            if (bytes.Length > 16384) return null;
            string value;
            try { value = encoding.GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
            return value.Length <= DraftMaximumReferenceCharacters ? value : null;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<DraftPublicationReason?> InspectDraftPublicationFreshnessAsync(
        SqliteConnection connection, SqliteTransaction transaction, OwnedDraftPayload captured,
        IReadOnlyList<DraftBlobPublication> plans, string? ownOperationId, CancellationToken token,
        bool identityOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if ((identityOnly ? plans.Count != 0 : plans.Count != captured.Payload.Draft.Attachments.Count) ||
            plans.Count > DraftMaximumAttachments ||
            ownOperationId is not null && ownOperationId != captured.Operation.Id)
            throw new InvalidDataException("The draft freshness request does not match its captured plan.");
        // The immutable factory produces at most256 short IDs/keys. Both sets
        // describe the same complete plan, never borrowed caller collections.
        var ids = DataJsonSerializer.SerializeStrings(plans.Select(plan => plan.Attachment.Id));
        var keys = DataJsonSerializer.SerializeStrings(plans.Select(plan => plan.StorageKey));
        var occupied = await ScalarAsync<long>(connection, """
            WITH ids AS MATERIALIZED (SELECT CAST(value AS TEXT) AS value FROM json_each($ids)),
                 keys AS MATERIALIZED (SELECT CAST(value AS TEXT) AS value FROM json_each($keys))
            SELECT CASE WHEN
                EXISTS(SELECT 1 FROM draft_publications WHERE ($own IS NULL OR operation_id IS NOT $own)
                    AND (operation_id IS $operation OR message_id IS $message))
                OR EXISTS(SELECT 1 FROM draft_preparation_cancellations
                    WHERE operation_id IS $operation OR message_id IS $message)
                OR EXISTS(SELECT 1 FROM draft_publication_blobs WHERE ($own IS NULL OR operation_id IS NOT $own)
                    AND (attachment_id IN (SELECT value FROM ids) OR storage_key IN (SELECT value FROM keys)))
                OR EXISTS(SELECT 1 FROM messages WHERE id IS $message OR raw_mime_storage_key IN (SELECT value FROM keys))
                OR EXISTS(SELECT 1 FROM operation_queue WHERE id IS $operation OR message_id IS $message)
                OR EXISTS(SELECT 1 FROM attachments WHERE message_id IS $message
                    OR id IN (SELECT value FROM ids) OR storage_key IN (SELECT value FROM keys))
                OR EXISTS(SELECT 1 FROM mime_parts WHERE message_id IS $message OR storage_key IN (SELECT value FROM keys))
                OR EXISTS(SELECT 1 FROM message_labels WHERE message_id IS $message)
                OR EXISTS(SELECT 1 FROM cleaning_search_candidates WHERE message_id IS $message)
                OR EXISTS(SELECT 1 FROM provider_message_locations WHERE message_id IS $message OR pending_operation_id IS $operation)
                OR EXISTS(SELECT 1 FROM provider_message_aliases WHERE message_id IS $message)
                OR EXISTS(SELECT 1 FROM local_import_owned_items WHERE item_kind='Message' AND local_id IS $message)
                OR EXISTS(SELECT 1 FROM local_import_legacy_aliases WHERE item_kind='Message'
                    AND (canonical_id IS $message OR legacy_id IS $message))
                OR EXISTS(SELECT 1 FROM local_import_message_creations WHERE message_id IS $message
                    OR raw_storage_key IN (SELECT value FROM keys))
                OR EXISTS(SELECT 1 FROM local_import_blob_publications WHERE message_id IS $message
                    OR storage_key IN (SELECT value FROM keys))
                OR EXISTS(SELECT 1 FROM local_import_blob_cleanup_requests WHERE message_id IS $message)
                OR EXISTS(SELECT 1 FROM deferred_blob_deletion_candidates WHERE message_id IS $message
                    OR storage_key IN (SELECT value FROM keys)
                    OR (reference_kind='Attachment' AND reference_id IN (SELECT value FROM ids)))
                OR EXISTS(SELECT 1 FROM generic_blob_retirement_observations WHERE message_id IS $message
                    OR storage_key IN (SELECT value FROM keys)
                    OR (reference_kind='Attachment' AND reference_id IN (SELECT value FROM ids)))
                OR EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE message_id IS $message)
                OR EXISTS(SELECT 1 FROM provider_content_publications WHERE message_id IS $message)
                OR EXISTS(SELECT 1 FROM provider_content_publication_blobs b WHERE attachment_id IN (SELECT value FROM ids)
                    OR storage_key IN (SELECT value FROM keys) OR EXISTS(SELECT 1 FROM provider_content_publications p
                        WHERE p.fetch_token IS b.fetch_token AND p.message_id IS $message))
                OR EXISTS(SELECT 1 FROM provider_content_previous_messages WHERE id IS $message
                    OR raw_mime_storage_key IN (SELECT value FROM keys) OR creation_raw_storage_key IN (SELECT value FROM keys))
                OR EXISTS(SELECT 1 FROM provider_content_previous_attachments WHERE message_id IS $message
                    OR id IN (SELECT value FROM ids) OR storage_key IN (SELECT value FROM keys))
                OR EXISTS(SELECT 1 FROM provider_content_previous_parts WHERE message_id IS $message
                    OR storage_key IN (SELECT value FROM keys))
                OR EXISTS(SELECT 1 FROM provider_content_previous_labels WHERE message_id IS $message)
                OR EXISTS(SELECT 1 FROM pop3_uidl_targets WHERE message_id IS $message)
                THEN 1 ELSE 0 END;
            """, token, transaction, ("$operation", captured.Operation.Id), ("$message", captured.Operation.MessageId),
            ("$own", ownOperationId), ("$ids", ids), ("$keys", keys));
        return occupied == 0 ? null : DraftPublicationReason.IdentityOccupied;
    }
}
