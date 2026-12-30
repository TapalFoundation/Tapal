using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // One transaction policy for generic and selected Gmail summary pages.
    // The caller has already snapshotted inputs; selected Gmail also retains
    // its exact account writer through this method's physical cleanup.
    private async Task WriteSynchronizedSummaryPageCoreAsync(
        MailMessageSummary[] snapshot,
        IReadOnlyList<GmailCategoryMetadataProof?>? categoryProofs,
        CancellationToken cancellationToken)
    {
        if (categoryProofs is not null && categoryProofs.Count != snapshot.Length)
            throw new InvalidDataException("The Gmail category page is not aligned with its summary rows.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    // Admit every supplied identity before the first temp-table or summary write.
                    // A later reserved target must hold the entire mixed batch.
                    foreach (var message in snapshot)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ArgumentNullException.ThrowIfNull(message);
                        await RequireNonLegacySampleMessageWriteAsync(connection, transaction,
                            message.Id, message.AccountId, cancellationToken);
                    }

                    var insertCommand = CreateCommand(connection, ProviderCompatibleSummaryInsertSql, transaction);
                    await using var profilePhysical4 = RetainProfileSqlResource(insertCommand);
                    try
                    {
                        var updateCommand = CreateCommand(connection, ProviderCompatibleSummaryUpdateSql, transaction);
                        await using var profilePhysical5 = RetainProfileSqlResource(updateCommand);
                        try
                        {
                            var insertParameters = CreateMessageParameters(insertCommand);
                            var updateParameters = CreateMessageParameters(updateCommand);

                            await ExecuteNonQueryAsync(
                                connection,
            """
            CREATE TEMP TABLE IF NOT EXISTS tapal_bulk_message_ids (
                id TEXT PRIMARY KEY NOT NULL
            );
            DELETE FROM tapal_bulk_message_ids;
            """,
                                cancellationToken,
                                (SqliteTransaction)transaction);

                            var rememberCommand = CreateCommand(
                                connection,
                                "INSERT OR IGNORE INTO tapal_bulk_message_ids (id) VALUES ($id);",
                                (SqliteTransaction)transaction);
                            await using var profilePhysical6 = RetainProfileSqlResource(rememberCommand);
                            try
                            {
                                var rememberId = AddParameter(rememberCommand, "$id", string.Empty);

                                for (var index = 0; index < snapshot.Length; index++)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var message = snapshot[index];
                                    if (!await AdmitSummarySynchronizationAsync(connection, transaction, message,
                                            providerIdentityResolved: false, cancellationToken)) continue;
                                    var exists = await MessageRowExistsForBranchAsync(connection, transaction, message.Id, cancellationToken);
                                    var command = exists ? updateCommand : insertCommand;
                                    BindMessageParameters(exists ? updateParameters : insertParameters, message);
                                    if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                                        throw new InvalidOperationException(categoryProofs is null
                                            ? "The admitted message summary could not be stored."
                                            : "The admitted Gmail summary could not be stored.");

                                    rememberId.Value = message.Id;
                                    rememberCommand.ExecuteNonQuery();
                                    // A queued absent row never reaches this point. Proofless rows
                                    // retain ordinary summary behavior inside the selected page.
                                    if (categoryProofs is not null && categoryProofs[index] is { } proof)
                                        await ApplyGmailCategoryObservationAsync(connection, transaction,
                                            proof, cancellationToken);
                                }

                                await RefreshSynchronizedSummaryFtsAsync(connection, transaction,
                                    bulk: true, messageId: null, cancellationToken);
                                // No caller reports success or retries after an ambiguous CommitAsync.
                                await transaction.CommitAsync(cancellationToken);

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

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
}
