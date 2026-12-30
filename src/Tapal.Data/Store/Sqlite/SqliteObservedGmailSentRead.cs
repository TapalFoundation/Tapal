// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderObservedGmailSentStore, IProviderObservedSentStore
{
    public Task<ProviderObservedGmailSentReceipt> ObserveUniqueCompleteGmailSentAsync(
        string operationId, QueueCreationIdentity creationIdentity,
        string gmailResponseMessageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(creationIdentity);
        if (creationIdentity.ProviderKind != MailProviderKind.Gmail ||
            string.IsNullOrWhiteSpace(operationId) || !operationId.StartsWith("send-", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(gmailResponseMessageId) || gmailResponseMessageId.Length > 4096 ||
            !Guid.TryParseExact(creationIdentity.AccountIncarnationId, "N", out var incarnation) || incarnation == Guid.Empty)
            throw new ArgumentException("The original Gmail send candidate is invalid.");
        return ObserveLegacyGmailAsync();
        async Task<ProviderObservedGmailSentReceipt> ObserveLegacyGmailAsync()
        {
            var actual = await ObserveUniqueCompleteSentCoreAsync(operationId, creationIdentity,
                gmailResponseMessageId, cancellationToken).ConfigureAwait(false);
            return new((ProviderObservedGmailSentKind)actual.Kind, actual.Source, actual.RawPointerWitness,
                actual.RawSha256, actual.AccountName, actual.Subject);
        }
    }

    public Task<ProviderObservedSentReceipt> ObserveUniqueCompleteSentAsync(string operationId,
        QueueCreationIdentity creationIdentity, string originalProviderMessageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(creationIdentity);
        RequireQueueCreationIdentityShape(creationIdentity, creationIdentity.AccountId);
        if (creationIdentity.ProviderKind is not (MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph) ||
            string.IsNullOrWhiteSpace(operationId) || !operationId.StartsWith("send-", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(originalProviderMessageId) || originalProviderMessageId.Length > 4096 ||
            creationIdentity.ProviderKind == MailProviderKind.MicrosoftGraph &&
                !GraphTrackedSendPhaseInput.IsValidImmutableId(originalProviderMessageId))
            throw new ArgumentException("The original Send source candidate is invalid.");
        return ObserveUniqueCompleteSentCoreAsync(operationId, creationIdentity,
            originalProviderMessageId, cancellationToken);
    }

    private async Task<ProviderObservedSentReceipt> ObserveUniqueCompleteSentCoreAsync(
        string operationId, QueueCreationIdentity creationIdentity, string responseId, CancellationToken token)
    {
        var lease = await AcquireOperationLeaseAsync(token);
        await using var physicalLease = RetainProfileSqlResource(lease);
        using var execution = physicalLease.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(token);
            var connection = await OpenConnectionAsync(token);
            await using var physicalConnection = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var physicalTransaction = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, token);
                    var completed = await ScalarAsync<long>(connection, """
                        SELECT EXISTS(SELECT 1 FROM operation_queue q JOIN accounts a
                            ON a.id COLLATE BINARY=q.account_id
                            WHERE q.id=$operation COLLATE BINARY AND q.kind='Send' AND q.status='completed'
                              AND q.account_id=$account COLLATE BINARY AND q.message_id IS NULL
                              AND q.creation_incarnation_id=$incarnation COLLATE BINARY
                              AND q.creation_provider_kind=$provider
                              AND q.creation_primary_address=$address COLLATE BINARY
                              AND q.creation_principal_issuer IS $issuer
                              AND q.creation_principal_subject IS $subject
                              AND q.creation_principal_tenant_id IS $tenant
                              AND q.creation_imap_writer_generation IS $writer
                              AND q.creation_imap_authority_digest IS $digest
                              AND a.account_incarnation_id=$incarnation COLLATE BINARY
                              AND a.provider_kind=$provider AND a.primary_address=$address COLLATE BINARY
                              AND a.is_enabled=1);
                        """, token, transaction,
                        ("$provider", creationIdentity.ProviderKind.ToString()),
                        ("$operation", operationId), ("$account", creationIdentity.AccountId),
                        ("$incarnation", creationIdentity.AccountIncarnationId),
                        ("$address", creationIdentity.PrimaryAddress),
                        ("$issuer", creationIdentity.PrincipalIssuer),
                        ("$subject", creationIdentity.PrincipalSubject),
                        ("$tenant", creationIdentity.PrincipalTenantId),
                        ("$writer", creationIdentity.ImapWriterGeneration),
                        ("$digest", creationIdentity.ImapAuthorityDigest)) == 1;
                    if (!completed)
                    {
                        return new(ProviderObservedSentKind.SendUnconfirmed);
                    }
                    var command = CreateCommand(connection, """
                        SELECT CASE WHEN length(CAST(p.account_id AS BLOB)) BETWEEN 1 AND 4000 THEN CAST(p.account_id AS BLOB) END,
                            CASE WHEN length(CAST(t.account_incarnation_id AS BLOB)) BETWEEN 32 AND 128 THEN CAST(t.account_incarnation_id AS BLOB) END,
                            CASE WHEN length(CAST(p.message_id AS BLOB)) BETWEEN 1 AND 4000 THEN CAST(p.message_id AS BLOB) END,
                            CASE WHEN length(CAST(i.incarnation AS BLOB)) BETWEEN 32 AND 128 THEN CAST(i.incarnation AS BLOB) END,
                            CASE WHEN length(CAST(raw.storage_key AS BLOB)) BETWEEN 1 AND 16384 THEN CAST(raw.storage_key AS BLOB) END,
                            CASE WHEN length(CAST(raw.sha256 AS BLOB)) BETWEEN 64 AND 256 THEN CAST(raw.sha256 AS BLOB) END,
                            raw.plaintext_length,
                            CASE WHEN length(CAST(a.display_name AS BLOB)) BETWEEN 0 AND 4000 THEN CAST(a.display_name AS BLOB) END,
                            CASE WHEN length(CAST(m.subject AS BLOB)) BETWEEN 0 AND 16384 THEN CAST(m.subject AS BLOB) END
                        FROM provider_content_publications p
                        JOIN provider_content_fetch_tickets t ON t.token=p.fetch_token
                        JOIN provider_content_publication_blobs raw ON raw.fetch_token=p.fetch_token AND raw.ordinal=0
                        JOIN messages m ON m.id COLLATE BINARY=p.message_id AND m.account_id COLLATE BINARY=p.account_id
                        JOIN folders f ON f.id COLLATE BINARY=m.folder_id AND f.account_id COLLATE BINARY=m.account_id
                        JOIN accounts a ON a.id COLLATE BINARY=m.account_id
                        JOIN message_row_incarnations i ON i.message_id COLLATE BINARY=m.id
                        WHERE p.account_id=$account COLLATE BINARY AND p.provider_message_id=$response COLLATE BINARY
                            AND p.route=$route AND p.state='Committed' AND p.projection_status=1
                            AND p.folder_id COLLATE BINARY=m.folder_id
                            AND t.account_id COLLATE BINARY=p.account_id AND t.account_incarnation_id=$incarnation COLLATE BINARY
                            AND t.message_id COLLATE BINARY=p.message_id AND t.folder_id COLLATE BINARY=p.folder_id
                            AND t.route=$route AND t.provider_message_id COLLATE BINARY=p.provider_message_id
                            AND a.account_incarnation_id=$incarnation COLLATE BINARY AND a.provider_kind=$provider
                            AND a.primary_address=$address COLLATE BINARY AND a.is_enabled=1
                            AND f.kind='Sent' AND m.content_projection_status=1
                            AND m.content_publication_token COLLATE BINARY=p.fetch_token
                            AND m.raw_mime_storage_key COLLATE BINARY=raw.storage_key
                            AND raw.kind='RawMime' AND raw.plaintext_length BETWEEN 1 AND 67108864
                        LIMIT 2;
                        """, transaction);
                    await using var physicalCommand = RetainProfileSqlResource(command);
                    try
                    {
                        AddParameter(command, "$provider", creationIdentity.ProviderKind.ToString());
                        AddParameter(command, "$route", creationIdentity.ProviderKind == MailProviderKind.Gmail ? "Gmail" : "Graph");
                        AddParameter(command, "$account", creationIdentity.AccountId);
                        AddParameter(command, "$incarnation", creationIdentity.AccountIncarnationId);
                        AddParameter(command, "$address", creationIdentity.PrimaryAddress);
                        AddParameter(command, "$response", responseId);
                        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                        await using var physicalReader = RetainProfileSqlResource(reader);
                        try
                        {
                            if (!await reader.ReadAsync(token))
                            {
                                return new(ProviderObservedSentKind.AwaitingSent);
                            }
                            string Text(int ordinal) => ReadProviderFetchText(reader, ordinal, encoding) ?? throw InvalidProviderPublication();
                            var source = new MailSourceLifetimeClaim(Text(0), Text(1), Text(2), Text(3));
                            var rawKey = Text(4); var rawSha = Text(5); var rawLength = reader.GetInt64(6);
                            var name = Text(7); var subject = Text(8);
                            if (!IsCompleteMailSourceLifetimeClaim(source) ||
                                source.AccountId != creationIdentity.AccountId ||
                                source.AccountIncarnationId != creationIdentity.AccountIncarnationId ||
                                rawLength is < 1 or > 67108864 || rawSha.Length != 64 ||
                                rawSha.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
                                throw InvalidProviderPublication();
                            var duplicate = await reader.ReadAsync(token);
                            return duplicate ? new(ProviderObservedSentKind.Ambiguous) :
                                new(ProviderObservedSentKind.UniqueComplete, source,
                                    FingerprintSelectedRawPointer(rawKey), rawSha, name, subject);
                        }
                        catch (Exception error)
                        { physicalReader.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
                    }
                    catch (Exception error)
                    { physicalCommand.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
                }
                catch (Exception error)
                { physicalTransaction.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
            }
            catch (Exception error)
            { physicalConnection.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        }
        catch (Exception error)
        { physicalLease.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }
}
