using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

/// <summary>Atomic accepted-summary and monotonic Gmail metadata observation.</summary>
public sealed partial class SqliteLocalMailStore : IGmailCategorySummaryPageStore
{
    async Task<bool> IGmailCategorySummaryPageStore.TryUpsertGmailCategorySummaryPageAsync(
        QueueCreationIdentity selected, string selectedSecretName,
        string selectedWriterGeneration, IQueueCreationIdentityIssuer issuer,
        ProviderAccountWriterLease owner, IReadOnlyList<MailMessageSummary> summaries,
        IReadOnlyList<GmailCategoryMetadataProof?> proofs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(summaries);
        ArgumentNullException.ThrowIfNull(proofs);
        if (summaries.Count != proofs.Count || summaries.Count > 500)
            throw new InvalidDataException("The Gmail category page is not a bounded aligned summary page.");
        var snapshot = summaries.ToArray();
        var observed = proofs.ToArray();
        if (selected.ProviderKind != MailProviderKind.Gmail ||
            issuer is not IGmailCategoryCurrentIssuer currentIssuer ||
            !ReferenceEquals(issuer, Volatile.Read(ref boundQueueCreationIdentityIssuer)))
            return false;
        for (var index = 0; index < snapshot.Length; index++)
        {
            if (snapshot[index] is null || snapshot[index].AccountId != selected.AccountId)
                return false;
            if (observed[index] is { } proof &&
                !MatchesGmailCategoryScope(proof, selected, selectedSecretName,
                    selectedWriterGeneration, snapshot[index]))
                return false;
        }

        // This is the only pre-effect fallback. A failed selected-account check
        // leaves the ordinary generic summary path available with category Unknown.
        IDisposable retained;
        try
        {
            retained = owner.RetainOperation(AccountWriter, selected.AccountId);
            try
            {
                await currentIssuer.RequireSameCurrentGmailCategoryAsync(selected,
                    selectedSecretName, selectedWriterGeneration, owner, cancellationToken);
            }
            catch
            {
                retained.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
        using (retained)
        {
            // Core owns the whole immediate transaction and physical cleanup.
            // A throwing commit/cleanup is unconfirmed: never fall back to a
            // second generic write or claim an acknowledged category page.
            await WriteSynchronizedSummaryPageCoreAsync(snapshot, observed, cancellationToken);
            return true;
        }
    }

    private static bool MatchesGmailCategoryScope(GmailCategoryMetadataProof proof,
        QueueCreationIdentity selected, string secret, string generation, MailMessageSummary message) =>
        proof.AccountId == selected.AccountId &&
        proof.AccountIncarnationId == selected.AccountIncarnationId &&
        proof.WriterGeneration == generation &&
        proof.CredentialSecretName == secret &&
        proof.MailboxEmailAddress == selected.PrimaryAddress &&
        proof.PrincipalIssuer == selected.PrincipalIssuer &&
        proof.PrincipalSubject == selected.PrincipalSubject &&
        proof.LocalMessageId == message.Id &&
        proof.AccountId == message.AccountId &&
        proof.RequestedProviderMessageId == message.ProviderMessageId &&
        proof.ResponseProviderMessageId == message.ProviderMessageId;

    private static async Task ApplyGmailCategoryObservationAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        GmailCategoryMetadataProof proof, CancellationToken cancellationToken)
    {
        // The summary write and exact row lifetime are observed under this
        // same immediate transaction. Absent queued rows never reach here.
        var rowCommand = CreateCommand(connection, """
            SELECT v.incarnation FROM messages m
            JOIN accounts a ON a.id = m.account_id
            JOIN message_row_incarnations v ON v.message_id = m.id
            WHERE m.id IS $id AND m.account_id IS $account
              AND m.provider_message_id IS $provider
              AND a.provider_kind = 'Gmail' AND a.is_enabled = 1
              AND a.account_incarnation_id IS $incarnation
              AND a.primary_address IS $address;
            """, transaction);
        await using var profilePhysical1 = RetainProfileSqlResource(rowCommand);
        try
        {
            AddParameter(rowCommand, "$id", proof.LocalMessageId);
            AddParameter(rowCommand, "$account", proof.AccountId);
            AddParameter(rowCommand, "$provider", proof.RequestedProviderMessageId);
            AddParameter(rowCommand, "$incarnation", proof.AccountIncarnationId);
            AddParameter(rowCommand, "$address", proof.MailboxEmailAddress);
            var rowIncarnation = await rowCommand.ExecuteScalarAsync(cancellationToken) as string;
            if (rowIncarnation is null)
                throw new InvalidOperationException("Gmail category proof has no current local row incarnation.");

            string? oldHistory = null;
            string? oldState = null;
            string? oldCategory = null;
            string? oldRowIncarnation = null;
            {
            var oldCommand = CreateCommand(connection, """
            SELECT history_id,observation_state,category_id,message_row_incarnation
            FROM gmail_category_observations WHERE message_id IS $id;
            """, transaction);
                await using var profilePhysical2 = RetainProfileSqlResource(oldCommand);
                try
                {
                    AddParameter(oldCommand, "$id", proof.LocalMessageId);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await oldCommand.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical3 = RetainProfileSqlResource(reader);
                    try
                    {
                        if (await reader.ReadAsync(cancellationToken))
                        {
                            oldHistory = reader.GetString(0);
                            oldState = reader.GetString(1);
                            oldCategory = reader.IsDBNull(2) ? null : reader.GetString(2);
                            oldRowIncarnation = reader.GetString(3);
                        }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            if (oldHistory is not null && oldRowIncarnation != rowIncarnation)
                throw new InvalidOperationException("Gmail category history belongs to a retired message row.");
            var newState = proof.CandidateCategoryId is null ? "Unknown" : "Positive";
            if (oldHistory is not null)
            {
                var order = proof.HistoryId.Length.CompareTo(oldHistory.Length);
                if (order == 0) order = string.CompareOrdinal(proof.HistoryId, oldHistory);
                if (order < 0 || (order == 0 && (oldState == "Conflict" ||
                    (oldState == newState && oldCategory == proof.CandidateCategoryId))))
                    return;
                if (order == 0)
                {
                await ExecuteNonQueryAsync(connection, """
                    UPDATE gmail_category_observations
                    SET observation_state = 'Conflict', category_id = NULL
                    WHERE message_id IS $id AND history_id IS $history;
                    """, cancellationToken, transaction,
                        ("$id", proof.LocalMessageId), ("$history", oldHistory));
                    return;
                }
            }
        var sql = oldHistory is null ? """
            INSERT INTO gmail_category_observations (
                message_id,format_version,account_id,account_incarnation_id,
                message_row_incarnation,requested_provider_message_id,
                response_provider_message_id,writer_generation,mailbox_email_address,
                credential_secret_name,principal_issuer,principal_subject,history_id,
                observation_state,category_id)
            VALUES ($id,1,$account,$accountIncarnation,$rowIncarnation,$requested,
                $response,$generation,$address,$secret,$issuer,$subject,$history,$state,$category);
            """ : """
            UPDATE gmail_category_observations SET
                account_id=$account,account_incarnation_id=$accountIncarnation,
                message_row_incarnation=$rowIncarnation,
                requested_provider_message_id=$requested,
                response_provider_message_id=$response,writer_generation=$generation,
                mailbox_email_address=$address,credential_secret_name=$secret,
                principal_issuer=$issuer,principal_subject=$subject,history_id=$history,
                observation_state=$state,category_id=$category
            WHERE message_id IS $id;
            """;
            var write = CreateCommand(connection, sql, transaction);
            await using var profilePhysical4 = RetainProfileSqlResource(write);
            try
            {
                AddParameter(write, "$id", proof.LocalMessageId);
                AddParameter(write, "$account", proof.AccountId);
                AddParameter(write, "$accountIncarnation", proof.AccountIncarnationId);
                AddParameter(write, "$rowIncarnation", rowIncarnation);
                AddParameter(write, "$requested", proof.RequestedProviderMessageId);
                AddParameter(write, "$response", proof.ResponseProviderMessageId);
                AddParameter(write, "$generation", proof.WriterGeneration);
                AddParameter(write, "$address", proof.MailboxEmailAddress);
                AddParameter(write, "$secret", proof.CredentialSecretName);
                AddParameter(write, "$issuer", proof.PrincipalIssuer);
                AddParameter(write, "$subject", proof.PrincipalSubject);
                AddParameter(write, "$history", proof.HistoryId);
                AddParameter(write, "$state", newState);
                AddParameter(write, "$category", (object?)proof.CandidateCategoryId ?? DBNull.Value);
                if (await write.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new InvalidOperationException("Gmail category observation was not stored.");

            }
            catch (Exception profileBodyFailure)
            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
