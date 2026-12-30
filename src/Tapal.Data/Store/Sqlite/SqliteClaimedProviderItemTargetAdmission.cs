using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Message actions contain only a provider item and a few short fields. Do
    // not parse an outbound-sized JSON document merely to decide its target.
    private const int MaximumClaimedProviderItemPayloadBytes = 64 * 1024;
    private const int MaximumClaimedProviderItemIdentityCharacters = 4096;

    private sealed record ClaimedProviderItemTarget(
        string ProviderMessageId,
        string? FolderProviderPath,
        uint? UidValidity,
        bool IsProviderNeutral);

    private static bool TryCaptureClaimedProviderItemTarget(
        QueuedMailOperation operation,
        int payloadBytes,
        out ClaimedProviderItemTarget? target)
    {
        target = null;
        if (operation.MessageId is null || payloadBytes > MaximumClaimedProviderItemPayloadBytes ||
            operation.Kind is not (MessageOperationKind.Move or MessageOperationKind.Delete or
                MessageOperationKind.Restore or MessageOperationKind.Flag or MessageOperationKind.Unflag or
                MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread or MessageOperationKind.Archive or
                MessageOperationKind.ApplyLabel or MessageOperationKind.RemoveLabel))
            return false;

        try
        {
            using var document = JsonDocument.Parse(operation.SerializedPayload,
                new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !HasUniqueJsonProperties(root))
                return false;
            var hasNeutralMessage = root.TryGetProperty("Message", out var message);
            var hasDirectMessageId = root.TryGetProperty("MessageId", out var directId);
            if (hasNeutralMessage == hasDirectMessageId)
                return false;

            if (hasDirectMessageId)
            {
                if (directId.ValueKind != JsonValueKind.String ||
                    !ValidClaimedProviderItemIdentity(directId.GetString(), out var providerId))
                    return false;
                target = new ClaimedProviderItemTarget(providerId!, null, null, false);
                return true;
            }

            if (message.ValueKind != JsonValueKind.Object || !HasUniqueJsonProperties(message) ||
                !message.TryGetProperty("ProviderMessageId", out var neutralId) ||
                neutralId.ValueKind != JsonValueKind.String ||
                !ValidClaimedProviderItemIdentity(neutralId.GetString(), out var messageProviderId) ||
                !message.TryGetProperty("FolderProviderPath", out var path) ||
                path.ValueKind != JsonValueKind.String ||
                !ValidClaimedProviderItemIdentity(path.GetString(), out var folderPath))
                return false;

            uint? epoch = null;
            if (message.TryGetProperty("UidValidity", out var uidValidity))
            {
                if (uidValidity.ValueKind != JsonValueKind.Number ||
                    !uidValidity.TryGetUInt32(out var parsedEpoch) || parsedEpoch == 0)
                    return false;
                epoch = parsedEpoch;
            }
            target = new ClaimedProviderItemTarget(messageProviderId!, folderPath, epoch, true);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasUniqueJsonProperties(JsonElement item)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in item.EnumerateObject())
            if (!names.Add(property.Name)) return false;
        return true;
    }

    private static bool ValidClaimedProviderItemIdentity(string? value, out string? captured)
    {
        captured = value;
        return value is { Length: > 0 and <= MaximumClaimedProviderItemIdentityCharacters } &&
            !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    }

    private static async Task<bool> AdmitClaimedProviderItemTargetAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        QueuedMailOperation operation,
        int payloadBytes,
        CancellationToken cancellationToken)
    {
        if (!TryCaptureClaimedProviderItemTarget(operation, payloadBytes, out var target) || target is null)
            return false;

        var provider = await ScalarAsync<string>(connection, """
            SELECT COALESCE((SELECT provider_kind FROM accounts
                WHERE id = $accountId COLLATE BINARY AND is_enabled = 1), '');
            """, cancellationToken, transaction, ("$accountId", operation.AccountId));
        if (provider is "Gmail" or "MicrosoftGraph")
        {
            // The provider ID and local row must identify one current ordinary
            // item in the same account. A different ID after Graph MOVE is a
            // review case, never authority to retarget the queued payload.
            return await ScalarAsync<long>(connection, """
                SELECT EXISTS(
                    SELECT 1 FROM messages AS message
                    WHERE message.id = $messageId COLLATE BINARY
                      AND message.account_id = $accountId COLLATE BINARY
                      AND message.account_id <> $reservedAccount COLLATE BINARY
                      AND typeof(message.provider_message_id) = 'text'
                      AND message.provider_message_id = $providerId COLLATE BINARY)
                  AND (SELECT COUNT(*) FROM (
                      SELECT 1 FROM messages AS candidate
                      WHERE candidate.account_id = $accountId COLLATE BINARY
                        AND candidate.provider_message_id = $providerId COLLATE BINARY
                      LIMIT 2)) = 1;
                """, cancellationToken, transaction,
                ("$messageId", operation.MessageId),
                ("$accountId", operation.AccountId),
                ("$reservedAccount", LegacySampleMailboxIdentity.AccountId),
                ("$providerId", target.ProviderMessageId)) == 1;
        }

        if (provider != "ImapSmtp" || !target.IsProviderNeutral || target.FolderProviderPath is null)
            return false;

        // UI and MCP operations omit UIDVALIDITY. Their payload must match
        // either the confirmed source route or the optimistic local folder
        // projection for this exact row, and a confirmed current route must
        // have a known epoch. IMAP replay replaces the payload route with
        // that confirmed route before dispatch. An explicit epoch requires
        // its exact durable alias for this same row.
        return await ScalarAsync<long>(connection, """
            SELECT EXISTS(
                SELECT 1 FROM messages AS message
                JOIN folders AS folder ON folder.id = message.folder_id
                    AND folder.account_id = message.account_id
                JOIN provider_message_locations AS current
                    ON current.account_id = message.account_id
                   AND current.message_id = message.id
                WHERE message.id = $messageId COLLATE BINARY
                  AND message.account_id = $accountId COLLATE BINARY
                  AND message.account_id <> $reservedAccount COLLATE BINARY
                  AND typeof(current.uid_validity) = 'integer'
                  AND current.uid_validity > 0
                  AND current.pending_operation_id IS NULL
                  AND current.pending_destination_path IS NULL
                  -- The location table is unique only by local message ID.
                  -- A duplicate provider route, including a pending row,
                  -- cannot authorize either local row before provider work.
                  AND (SELECT COUNT(*) FROM (
                      SELECT 1 FROM provider_message_locations AS same_route
                      WHERE same_route.account_id = current.account_id COLLATE BINARY
                        AND same_route.folder_provider_path = current.folder_provider_path COLLATE BINARY
                        AND same_route.provider_message_id = current.provider_message_id COLLATE BINARY
                        AND same_route.uid_validity = current.uid_validity
                      LIMIT 2)) = 1
                  AND (
                    ($epoch IS NULL AND (
                        (current.provider_message_id = $providerId COLLATE BINARY
                         AND current.folder_provider_path = $folderPath COLLATE BINARY)
                        OR (message.provider_message_id = $providerId COLLATE BINARY
                            AND COALESCE(folder.provider_path, folder.name) = $folderPath COLLATE BINARY)))
                    OR ($epoch IS NOT NULL AND EXISTS(
                        SELECT 1 FROM provider_message_aliases AS alias
                        WHERE alias.account_id = message.account_id COLLATE BINARY
                          AND alias.message_id = message.id COLLATE BINARY
                          AND alias.folder_provider_path = $folderPath COLLATE BINARY
                          AND alias.provider_message_id = $providerId COLLATE BINARY
                          AND alias.uid_validity = $epoch))));
            """, cancellationToken, transaction,
            ("$messageId", operation.MessageId),
            ("$accountId", operation.AccountId),
            ("$reservedAccount", LegacySampleMailboxIdentity.AccountId),
            ("$providerId", target.ProviderMessageId),
            ("$folderPath", target.FolderProviderPath),
            ("$epoch", target.UidValidity)) == 1;
    }
}
