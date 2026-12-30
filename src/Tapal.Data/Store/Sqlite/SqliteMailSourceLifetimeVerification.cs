using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IMailSourceLifetimeVerificationService, IProviderCommittedOriginalVerificationStore
{
    // The task stores retain exact source IDs up to this size. Never trim or
    // truncate an ID to make a different source fit this verification boundary.
    private const int MaximumMailSourceLifetimeIdCharacters = 1000;

    public async Task<MailSourceCaptureReceipt> CaptureMailSourceLifetimeAsync(
        MailSourceCaptureRequest selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var source = new MailSourceLifetimeClaim(
            selection.AccountId, selection.ExpectedAccountIncarnationId,
            selection.MessageId, selection.ExpectedMessageLocalIncarnationToken);
        return new(await ObserveMailSourceLifetimeAsync(source, cancellationToken)
            ? source : null);
    }

    public async Task<MailSourceLifetimeVerificationReceipt> VerifyMailSourceLifetimeAsync(
        MailSourceLifetimeClaim persisted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(persisted);
        return new(await ObserveMailSourceLifetimeAsync(persisted, cancellationToken)
            ? MailSourceLifetimeVerificationStatus.Verified
            : MailSourceLifetimeVerificationStatus.Held);
    }

    public Task<bool> VerifyReceivedReplyOriginalsAsync(ProviderCommittedInboxOriginal incoming,
        MailSourceLifetimeClaim watched, string watchedRawPointerWitness, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(watched);
        if (watched.AccountId != incoming.Source.AccountId ||
            watched.AccountIncarnationId != incoming.Source.AccountIncarnationId ||
            !IsCompleteMailSourceLifetimeClaim(watched) ||
            !IsValidSelectedRawPointerWitness(watchedRawPointerWitness) ||
            !IsValidSelectedRawPointerWitness(incoming.RawPointerWitness)) return Task.FromResult(false);
        return ObserveMailSourceLifetimeAsync(incoming.Source, cancellationToken, async (connection, transaction) =>
        {
            if (!await ObserveMailSourceLifetimeInTransactionAsync(connection, transaction, watched, cancellationToken))
                return false;
            var watchedKey = await ReadSelectedRawStorageKeyAsync(connection, transaction,
                watched.AccountId, watched.MessageId, cancellationToken);
            var incomingKey = await ReadSelectedRawStorageKeyAsync(connection, transaction,
                incoming.Source.AccountId, incoming.Source.MessageId, cancellationToken);
            if (watchedKey is null || incomingKey is null ||
                FingerprintSelectedRawPointer(watchedKey) != watchedRawPointerWitness ||
                FingerprintSelectedRawPointer(incomingKey) != incoming.RawPointerWitness) return false;
            return await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages AS message
                  JOIN folders AS folder ON folder.id COLLATE BINARY = message.folder_id
                    AND folder.account_id COLLATE BINARY = message.account_id
                  JOIN provider_content_publications AS publication
                    ON publication.fetch_token COLLATE BINARY = message.content_publication_token
                  JOIN provider_content_publication_blobs AS raw
                    ON raw.fetch_token COLLATE BINARY = publication.fetch_token AND raw.ordinal = 0
                  WHERE message.id COLLATE BINARY = $message AND message.account_id COLLATE BINARY = $account
                    AND message.folder_id COLLATE BINARY = $folder
                    AND folder.kind COLLATE BINARY = 'Inbox'
                    AND message.content_projection_status = 1
                    AND message.content_publication_token COLLATE BINARY = $token
                    AND publication.state COLLATE BINARY = 'Committed'
                    AND publication.account_id COLLATE BINARY = $account
                    AND publication.message_id COLLATE BINARY = $message
                    AND publication.folder_id COLLATE BINARY = $folder
                    AND publication.route COLLATE BINARY = $route
                    AND publication.reply_watch_message_incarnation COLLATE BINARY = $incarnation
                    AND ((publication.reply_watch_origin_version = 1 AND publication.reply_watch_commit_order = $order)
                        OR (publication.reply_watch_origin_version = 2 AND $order = 0
                            AND publication.reply_watch_commit_order IS NULL))
                    AND raw.kind COLLATE BINARY = 'RawMime'
                    AND typeof(raw.sha256) = 'text' AND raw.sha256 COLLATE BINARY = $hash
                    AND typeof(raw.plaintext_length) = 'integer' AND raw.plaintext_length = $length
                    AND typeof(raw.storage_key) = 'text'
                    AND raw.storage_key COLLATE BINARY = message.raw_mime_storage_key);
                """, cancellationToken, transaction, ("$message", incoming.Source.MessageId),
                ("$account", incoming.Source.AccountId), ("$folder", incoming.FolderId), ("$token", incoming.FetchToken),
                ("$route", incoming.Route.ToString()), ("$hash", incoming.RawSha256), ("$length", incoming.RawBytes),
                ("$incarnation", incoming.Source.MessageLocalIncarnationToken), ("$order", incoming.CommitOrder)) == 1;
        });
    }

    private async Task<bool> ObserveMailSourceLifetimeAsync(
        MailSourceLifetimeClaim source, CancellationToken cancellationToken,
        Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, Task<bool>>? exactOriginal = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCompleteMailSourceLifetimeClaim(source)) return false;

        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    // Observe account membership and both original lifetimes together.
                    // There is no ID-only fallback, account lookup in another snapshot,
                    // provider request or content read when these exact claims do not match.
                    var matched = await ObserveMailSourceLifetimeInTransactionAsync(connection, transaction, source, cancellationToken);
                    if (matched && exactOriginal is not null) matched = await exactOriginal(connection, transaction);
                    await transaction.CommitAsync(cancellationToken);
                    return matched;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    // Borrows the original caller's connection/transaction/lifecycle. The exact
    // query is shared by persisted Task/Files mail return and Journal link reads.
    // No nested public-store acquisition, provider request or new source capture.
    private static async Task<bool> ObserveMailSourceLifetimeInTransactionAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        MailSourceLifetimeClaim source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCompleteMailSourceLifetimeClaim(source)) return false;
        var matched = await ScalarAsync<long>(connection, """
            SELECT EXISTS(
                SELECT 1 FROM messages AS message
                JOIN accounts AS account ON account.id COLLATE BINARY = message.account_id
                JOIN message_row_incarnations AS incarnation
                    ON incarnation.message_id COLLATE BINARY = message.id
                WHERE typeof(message.id) = 'text'
                  AND message.id COLLATE BINARY = $messageId
                  AND typeof(message.account_id) = 'text'
                  AND message.account_id COLLATE BINARY = $accountId
                  AND typeof(account.id) = 'text'
                  AND account.id COLLATE BINARY = $accountId
                  AND typeof(account.account_incarnation_id) = 'text'
                  AND account.account_incarnation_id COLLATE BINARY = $accountIncarnation
                  AND typeof(incarnation.message_id) = 'text'
                  AND incarnation.message_id COLLATE BINARY = $messageId
                  AND typeof(incarnation.incarnation) = 'text'
                  AND incarnation.incarnation COLLATE BINARY = $messageIncarnation);
            """, cancellationToken, transaction,
            ("$accountId", source.AccountId),
            ("$accountIncarnation", source.AccountIncarnationId),
            ("$messageId", source.MessageId),
            ("$messageIncarnation", source.MessageLocalIncarnationToken));
        if (matched is not (0 or 1))
            throw new InvalidDataException("The local mail source observation is invalid.");
        return matched == 1;
    }

    private static bool IsCompleteMailSourceLifetimeClaim(MailSourceLifetimeClaim source) =>
        IsExactMailSourceLifetimeId(source.AccountId) &&
        !LegacySampleMailboxIdentity.IsReservedAccountId(source.AccountId) &&
        IsExactMailSourceLifetimeId(source.MessageId) &&
        IsCanonicalMailSourceAccountIncarnation(source.AccountIncarnationId) &&
        IsValidMessageIncarnation(source.MessageLocalIncarnationToken);

    private static bool IsExactMailSourceLifetimeId(string? value) =>
        value is { Length: > 0 and <= MaximumMailSourceLifetimeIdCharacters } &&
        IsProviderFetchIdentity(value) &&
        string.Equals(value, value.Trim(), StringComparison.Ordinal);

    private static bool IsCanonicalMailSourceAccountIncarnation(string? value) =>
        value is not null && Guid.TryParseExact(value, "N", out var parsed) &&
        parsed != Guid.Empty && string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);
}
