using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int MaximumReplayLeaseOwnerBytes = 8192;

    private const string UnadmittedProcessingCustodyMessage =
        "The claimed operation no longer has a current account identity or message owner. Review retained history before further provider actions.";

    private const string MalformedProcessingLeaseCustodyMessage =
        "The claimed operation has malformed replay lease data. Review retained history before further provider actions.";

    private const string UnmatchedProcessingLeaseCustodyMessage =
        "The claimed operation's replay lease does not match this account and provider format. Review retained history before further provider actions.";

    // Only the three production provider replay workers mint queue leases. An
    // account ID can contain a colon, so a prefix alone is insufficient: the
    // remaining suffix must have exactly one separator and a 32-hex attempt ID.
    // The process-ID component is decimal and length-bounded but not
    // authenticated. This proves a local format match, not that the provider
    // actually issued the lease or still owns a remote request.
    private const string ExpectedQueueReplayLeasePrefixSql =
        """
        CASE operation_queue.creation_provider_kind
            WHEN 'Gmail' THEN 'gmail:' || operation_queue.account_id || ':'
            WHEN 'MicrosoftGraph' THEN 'graph:' || operation_queue.account_id || ':'
            WHEN 'ImapSmtp' THEN 'imap-smtp:' || operation_queue.account_id || ':'
            ELSE NULL
        END
        """;
    private static readonly string QueueReplayLeaseSuffixSql =
        $"substr(operation_queue.lease_owner, length(({ExpectedQueueReplayLeasePrefixSql})) + 1)";
    private static readonly string QueueReplayLeaseSeparatorSql =
        $"instr(({QueueReplayLeaseSuffixSql}), ':')";
    private static readonly string CurrentQueueReplayLeaseOwnerSql = $"""
        typeof(operation_queue.lease_owner) = 'text'
        AND substr(operation_queue.lease_owner, 1, length(({ExpectedQueueReplayLeasePrefixSql}))) =
            ({ExpectedQueueReplayLeasePrefixSql}) COLLATE BINARY
        AND ({QueueReplayLeaseSeparatorSql}) BETWEEN 2 AND 11
        AND substr(({QueueReplayLeaseSuffixSql}), 1, ({QueueReplayLeaseSeparatorSql}) - 1)
            NOT GLOB '*[^0-9]*'
        AND length(({QueueReplayLeaseSuffixSql})) = ({QueueReplayLeaseSeparatorSql}) + 32
        AND substr(({QueueReplayLeaseSuffixSql}), ({QueueReplayLeaseSeparatorSql}) + 1)
            NOT GLOB '*[^0-9a-f]*'
        """;

    private static async Task QuarantineMalformedProcessingLeaseAsync(
        SqliteConnection connection, string? accountId, CancellationToken cancellationToken)
    {
        // A malformed lease cannot establish whether a provider effect is in
        // flight or safely retryable. Hold it one-way before either expired
        // recovery path; never manufacture a fresh pending attempt from it.
        // Keep the same protected historical exclusions as the invalid-owner
        // quarantine, and leave payload, attempt count, and witness untouched.
        await ExecuteNonQueryAsync(connection, $"""
            UPDATE operation_queue
            SET status = 'review_required',
                last_error = CASE WHEN last_error IS NULL OR last_error = ''
                                  THEN $reason ELSE last_error END,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE status = 'processing'
              AND ($accountId IS NULL OR account_id = $accountId)
              AND operation_queue.account_id <> $reservedAccount COLLATE BINARY
              AND NOT EXISTS (SELECT 1 FROM messages AS reserved_owner
                              WHERE reserved_owner.id = operation_queue.message_id COLLATE BINARY
                                AND reserved_owner.account_id = $reservedAccount COLLATE BINARY)
              AND NOT EXISTS (SELECT 1 FROM restored_account_reservations AS reserved
                              WHERE reserved.account_id IS operation_queue.account_id)
              AND NOT EXISTS (SELECT 1 FROM imap_destination_scan_intents AS intent
                              WHERE (intent.account_id IS operation_queue.account_id
                                 AND intent.message_id IS operation_queue.message_id)
                                 OR intent.pending_operation_id IS operation_queue.id)
              AND typeof(review_generation) = 'integer'
              AND review_generation BETWEEN 0 AND 9223372036854775805
              AND (typeof(lease_owner) != 'text'
                   OR length(CAST(lease_owner AS BLOB)) NOT BETWEEN 1 AND {MaximumReplayLeaseOwnerBytes}
                   OR instr(lease_owner, char(0)) != 0
                   OR typeof(lease_expires_at_utc) != 'text'
                   OR length(CAST(lease_expires_at_utc AS BLOB)) != 33
                   OR lease_expires_at_utc NOT GLOB '????-??-??T??:??:??.???????+00:00'
                   OR julianday(lease_expires_at_utc) IS NULL);
            """, cancellationToken, parameters:
            [
                ("$accountId", accountId),
                ("$reservedAccount", LegacySampleMailboxIdentity.AccountId),
                ("$reason", MalformedProcessingLeaseCustodyMessage)
            ]);
    }

    private static async Task QuarantineExpiredUnmatchedProcessingLeaseAsync(
        SqliteConnection connection, string? accountId, DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        // A lease that does not match this account/provider format is not an
        // idempotent replay credential. Once it expires, retain the row for
        // review before ordinary uncertain/idempotent recovery can clear it.
        // Keep the protected historical exclusions in the review-only owner
        // predicate and preserve the payload, attempt count and witness.
        await ExecuteNonQueryAsync(connection, $"""
            UPDATE operation_queue
            SET status = 'review_required',
                last_attempt_at_utc = COALESCE(last_attempt_at_utc, $detectedAt),
                last_error = CASE WHEN last_error IS NULL OR last_error = ''
                                  THEN $reason ELSE last_error END,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE status = 'processing'
              AND ($accountId IS NULL OR account_id = $accountId COLLATE BINARY)
              AND ({QueueReviewHoldOwnerSql})
              AND ({OrdinaryQueueCreationWitnessSql})
              AND typeof(lease_expires_at_utc) = 'text'
              AND length(CAST(lease_expires_at_utc AS BLOB)) = 33
              AND lease_expires_at_utc GLOB '????-??-??T??:??:??.???????+00:00'
              AND lease_expires_at_utc <= $detectedAt COLLATE BINARY
              AND NOT ({CurrentQueueReplayLeaseOwnerSql});
            """, cancellationToken, parameters:
            [
                ("$accountId", accountId),
                ("$reservedAccount", LegacySampleMailboxIdentity.AccountId),
                ("$detectedAt", FormatInstant(detectedAt)),
                ("$reason", UnmatchedProcessingLeaseCustodyMessage)
            ]);
    }

    private static async Task QuarantineUnadmittedProcessingOperationsAsync(
        SqliteConnection connection, string? accountId, DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        // An active, well-formed lease may have a provider request in flight.
        // Once its lease expires (or is absent/invalid), hold a stale lifetime
        // or missing/foreign message owner instead of leaving it processing.
        // This update never creates a new pending attempt or deletes evidence.
        await ExecuteNonQueryAsync(connection, $"""
            UPDATE operation_queue
            SET status = 'review_required',
                last_attempt_at_utc = COALESCE(last_attempt_at_utc, $detectedAt),
                last_error = CASE WHEN last_error IS NULL OR last_error = ''
                                  THEN $reason ELSE last_error END,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE status = 'processing'
              AND ($accountId IS NULL OR account_id = $accountId)
              AND operation_queue.account_id <> $reservedAccount COLLATE BINARY
              AND NOT EXISTS (SELECT 1 FROM messages AS reserved_owner
                              WHERE reserved_owner.id = operation_queue.message_id COLLATE BINARY
                                AND reserved_owner.account_id = $reservedAccount COLLATE BINARY)
              AND NOT EXISTS (SELECT 1 FROM restored_account_reservations AS reserved
                              WHERE reserved.account_id IS operation_queue.account_id)
              AND NOT EXISTS (SELECT 1 FROM imap_destination_scan_intents AS intent
                              WHERE (intent.account_id IS operation_queue.account_id
                                 AND intent.message_id IS operation_queue.message_id)
                                 OR intent.pending_operation_id IS operation_queue.id)
              AND typeof(review_generation) = 'integer'
              AND review_generation BETWEEN 0 AND 9223372036854775805
              AND CASE
                    WHEN lease_expires_at_utc IS NULL THEN 1
                    WHEN typeof(lease_expires_at_utc) != 'text' THEN 1
                    WHEN length(CAST(lease_expires_at_utc AS BLOB)) > 64 THEN 1
                    WHEN julianday(lease_expires_at_utc) IS NULL THEN 1
                    WHEN length(CAST(lease_expires_at_utc AS BLOB)) = 33
                         AND lease_expires_at_utc GLOB '????-??-??T??:??:??.???????+00:00'
                         AND lease_expires_at_utc <= $detectedAt COLLATE BINARY THEN 1
                    WHEN julianday(lease_expires_at_utc) < julianday($detectedAt) THEN 1
                    ELSE 0 END = 1
              AND CASE WHEN ({OrdinaryQueueCreationWitnessSql})
                         AND ({OrdinaryQueueOwnerSql})
                       THEN 0 ELSE 1 END = 1;
            """, cancellationToken, parameters:
            [
                ("$accountId", accountId),
                ("$reservedAccount", LegacySampleMailboxIdentity.AccountId),
                ("$detectedAt", FormatInstant(detectedAt)),
                ("$reason", UnadmittedProcessingCustodyMessage)
            ]);
    }
}
