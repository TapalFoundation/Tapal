using Microsoft.Data.Sqlite;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

// A typed selected-named-folder v2 snapshot. The caller must retain the
// bound account writer across this read, provider issuance and commit.
public sealed record GraphContactFolderCustodyQuery(
    string AccountId,
    string AccountIncarnationId,
    string TenantId,
    string UserObjectId,
    string SavedIssuer,
    string NamedFolderId,
    string CredentialSecretName,
    string WriterGeneration);

public enum GraphContactFolderCustodyKind
{
    AccountChanged,
    PrincipalChanged,
    ConflictingFolderCustody,
    UnclaimedAccountContacts,
    LegacyCheckpoint,
    IssuanceHistoryHeld,
    NoCursor,
    Cursor
}

public sealed record GraphContactFolderCursor(
    long Generation,
    Guid InventoryRunId,
    Guid IssuanceId,
    string TerminalDeltaLink);

public sealed record GraphContactFolderCustodyObservation(
    GraphContactFolderCustodyQuery Query,
    GraphContactFolderCustodyKind Kind,
    GraphContactFolderCursor? Cursor = null);

public sealed record GraphContactFolderCommitAttempt(
    GraphContactFolderCustodyQuery Query,
    long ExpectedGeneration,
    GraphContactFolderCursor? PriorCursor,
    Guid InventoryRunId,
    Guid IssuanceId,
    string TerminalDeltaLink);

public enum GraphContactFolderCommitOutcome { Committed, NotCommitted, Unknown }

public interface IGraphSelectedContactFolderStore
{
    Task<GraphContactFolderCustodyObservation> ObserveSelectedGraphContactFolderCustodyAsync(
        ProviderAccountWriterLease owner, GraphContactFolderCustodyQuery query,
        CancellationToken cancellationToken);

    Task CommitSelectedGraphContactFolderEffectsAsync(
        ProviderAccountWriterLease owner, GraphSelectedContactFolderCommitRequest request,
        CancellationToken cancellationToken);
}

public sealed partial class SqliteLocalMailStore : IGraphSelectedContactFolderStore
{
    // Every invocation opens its own connection. This is also the bounded
    // independent readback surface after an ambiguous commit result.
    public async Task<GraphContactFolderCustodyObservation>
        ObserveSelectedGraphContactFolderCustodyAsync(
            ProviderAccountWriterLease owner, GraphContactFolderCustodyQuery query,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query.AccountId) ||
            StrictGraphFolderUtf8.GetByteCount(query.AccountId) > 512 ||
            !IsCanonicalGraphGuid(query.AccountIncarnationId, "N") ||
            !IsCanonicalGraphGuid(query.TenantId, "D") ||
            !IsCanonicalGraphGuid(query.UserObjectId, "D") ||
            !string.Equals(query.SavedIssuer,
                $"https://login.microsoftonline.com/{query.TenantId}/v2.0",
                StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(query.NamedFolderId) ||
            StrictGraphFolderUtf8.GetByteCount(query.NamedFolderId) > 2048 ||
            string.IsNullOrWhiteSpace(query.CredentialSecretName) ||
            StrictGraphFolderUtf8.GetByteCount(query.CredentialSecretName) > 512 ||
            !IsCanonicalGraphGuid(query.WriterGeneration, "N"))
            throw new ArgumentException("The Graph contact folder custody query is invalid.", nameof(query));
        owner.RequireRetainedOperation(AccountWriter, query.AccountId);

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

                    string? accountIncarnation;
                    string? providerKind;
                    {
            var account = CreateCommand(connection, """
            SELECT provider_kind, account_incarnation_id FROM accounts
            WHERE id=$accountId COLLATE BINARY
              AND typeof(is_enabled)='integer' AND is_enabled=1
              AND NOT EXISTS (SELECT 1 FROM account_removal_intents
                  WHERE account_id=$accountId COLLATE BINARY);
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(account);
                        try
                        {
                            AddParameter(account, "$accountId", query.AccountId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await account.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (await reader.ReadAsync(cancellationToken))
                                {
                                    providerKind = reader.IsDBNull(0) ? null : reader.GetString(0);
                                    // Pre-incarnation account rows are legitimate legacy data.
                                    // They cannot own a v2 cursor and must produce a custody hold.
                                    accountIncarnation = reader.IsDBNull(1) ? null : reader.GetString(1);
                                }
                                else
                                {
                                    providerKind = null;
                                    accountIncarnation = null;
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    if (!string.Equals(providerKind, "MicrosoftGraph", StringComparison.Ordinal) ||
                        !string.Equals(accountIncarnation, query.AccountIncarnationId, StringComparison.Ordinal))
                        return new(query, GraphContactFolderCustodyKind.AccountChanged);

                    {
            var legacy = CreateCommand(connection, """
            SELECT 1 FROM sync_checkpoints
            WHERE account_id=$accountId COLLATE BINARY
              AND folder_id='pim:graph:contacts' COLLATE BINARY
            LIMIT 1;
            """, transaction);
                        await using var profilePhysical6 = RetainProfileSqlResource(legacy);
                        try
                        {
                            AddParameter(legacy, "$accountId", query.AccountId);
                            if (await legacy.ExecuteScalarAsync(cancellationToken) is not null)
                                return new(query, GraphContactFolderCustodyKind.LegacyCheckpoint);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    // A physical folder cannot be assigned to another scope or principal.
                    // Include older incarnations so stale custody is held for review.
                    {
            var competing = CreateCommand(connection, """
            SELECT 1 FROM graph_contact_folder_checkpoints
            WHERE account_id=$accountId COLLATE BINARY
              AND folder_kind='named' AND folder_id=$folderId COLLATE BINARY
              AND NOT (account_incarnation_id=$incarnation COLLATE BINARY
                   AND scope_kind='selected'
                   AND scope_folder_id=$folderId COLLATE BINARY)
            LIMIT 1;
            """, transaction);
                        await using var profilePhysical7 = RetainProfileSqlResource(competing);
                        try
                        {
                            AddParameter(competing, "$accountId", query.AccountId);
                            AddParameter(competing, "$incarnation", query.AccountIncarnationId);
                            AddParameter(competing, "$folderId", query.NamedFolderId);
                            if (await competing.ExecuteScalarAsync(cancellationToken) is not null)
                                return new(query, GraphContactFolderCustodyKind.ConflictingFolderCustody);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    GraphContactFolderCursor? cursor = null;
                    {
            var current = CreateCommand(connection, """
            SELECT tenant_id, user_object_id, issuer, generation,
                   inventory_run_id, issuance_id, terminal_delta_link
            FROM graph_contact_folder_checkpoints
            WHERE account_id=$accountId COLLATE BINARY
              AND account_incarnation_id=$incarnation COLLATE BINARY
              AND scope_kind='selected'
              AND scope_folder_id=$folderId COLLATE BINARY
              AND folder_kind='named' AND folder_id=$folderId COLLATE BINARY;
            """, transaction);
                        await using var profilePhysical8 = RetainProfileSqlResource(current);
                        try
                        {
                            AddParameter(current, "$accountId", query.AccountId);
                            AddParameter(current, "$incarnation", query.AccountIncarnationId);
                            AddParameter(current, "$folderId", query.NamedFolderId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await current.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical9 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (await reader.ReadAsync(cancellationToken))
                                {
                                    // The v2 schema rejects NULL fields, but a damaged or externally
                                    // modified row must fail explicitly instead of becoming a cursor.
                                    for (var column = 0; column < 7; column++)
                                    {
                                        if (reader.IsDBNull(column))
                                            throw new InvalidDataException("The Graph contact folder cursor is incomplete.");
                                    }
                                    if (!string.Equals(reader.GetString(0), query.TenantId, StringComparison.Ordinal) ||
                                        !string.Equals(reader.GetString(1), query.UserObjectId, StringComparison.Ordinal) ||
                                        !string.Equals(reader.GetString(2), query.SavedIssuer, StringComparison.Ordinal))
                                        return new(query, GraphContactFolderCustodyKind.PrincipalChanged);
                                    var generation = reader.GetInt64(3);
                                    var inventoryRunId = reader.GetString(4);
                                    var issuanceId = reader.GetString(5);
                                    var terminalLink = reader.GetString(6);
                                    if (generation <= 0 ||
                                        !IsCanonicalGraphGuid(inventoryRunId, "N") ||
                                        !IsCanonicalGraphGuid(issuanceId, "N") ||
                                        string.IsNullOrWhiteSpace(terminalLink) ||
                                        StrictGraphFolderUtf8.GetByteCount(terminalLink) > 16384)
                                        throw new InvalidDataException("The Graph contact folder cursor is malformed.");
                                    cursor = new(generation, Guid.ParseExact(inventoryRunId, "N"),
                                        Guid.ParseExact(issuanceId, "N"), terminalLink);
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    if (cursor is not null &&
                        !await HasCompleteGraphContactIssuanceHistoryAsync(
                            connection, transaction, query, cursor, cancellationToken))
                        return new(query, GraphContactFolderCustodyKind.IssuanceHistoryHeld);

                    if (cursor is null)
                    {
            var priorCustody = CreateCommand(connection, """
                SELECT 1 WHERE
                    EXISTS (SELECT 1 FROM contacts
                            WHERE source_account_id=$accountId COLLATE BINARY)
                    OR EXISTS (SELECT 1 FROM graph_contact_link_claims
                               WHERE account_id=$accountId COLLATE BINARY)
                    OR EXISTS (SELECT 1 FROM graph_contact_folder_checkpoints
                               WHERE account_id=$accountId COLLATE BINARY)
                    OR EXISTS (SELECT 1 FROM graph_contact_folder_issuances
                               WHERE account_id=$accountId COLLATE BINARY);
                """, transaction);
                        await using var profilePhysical10 = RetainProfileSqlResource(priorCustody);
                        try
                        {
                            AddParameter(priorCustody, "$accountId", query.AccountId);
                            if (await priorCustody.ExecuteScalarAsync(cancellationToken) is not null)
                                return new(query, GraphContactFolderCustodyKind.ConflictingFolderCustody);

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    {
            var claims = CreateCommand(connection, """
            SELECT 1 FROM graph_contact_link_claims claim
            LEFT JOIN contacts c ON c.id=claim.contact_id COLLATE BINARY
            WHERE claim.account_id=$accountId COLLATE BINARY
              AND claim.folder_kind='named' AND claim.folder_id=$folderId COLLATE BINARY
              AND (claim.account_incarnation_id<>$incarnation COLLATE BINARY
                   OR claim.tenant_id<>$tenant COLLATE BINARY
                   OR claim.user_object_id<>$user COLLATE BINARY
                   OR claim.reported_parent_folder_id IS NOT $folderId COLLATE BINARY
                   OR c.id IS NULL
                   OR c.source_account_id IS NOT claim.account_id
                   OR c.external_uid IS NOT NULL
                   OR c.provider_witness_id IS NOT NULL
                   OR c.provider_witness_account_id IS NOT NULL
                   OR c.provider_witness_incarnation_id IS NOT NULL
                   OR c.provider_witness_issuer IS NOT NULL
                   OR c.provider_witness_subject IS NOT NULL
                   OR c.provider_witness_resource_id IS NOT NULL
                   OR $noCursor=1)
            LIMIT 1;
            """, transaction);
                        await using var profilePhysical11 = RetainProfileSqlResource(claims);
                        try
                        {
                            AddParameter(claims, "$accountId", query.AccountId);
                            AddParameter(claims, "$folderId", query.NamedFolderId);
                            AddParameter(claims, "$incarnation", query.AccountIncarnationId);
                            AddParameter(claims, "$tenant", query.TenantId);
                            AddParameter(claims, "$user", query.UserObjectId);
                            AddParameter(claims, "$noCursor", cursor is null ? 1 : 0);
                            if (await claims.ExecuteScalarAsync(cancellationToken) is not null)
                                return new(query, GraphContactFolderCustodyKind.ConflictingFolderCustody);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    // All unclaimed account contacts, including legacy Graph cards, are
                    // held rather than inferred to belong to this named folder.
                    {
            var unclaimed = CreateCommand(connection, """
            SELECT 1 FROM contacts c
            WHERE c.source_account_id=$accountId COLLATE BINARY
              AND NOT EXISTS (SELECT 1 FROM graph_contact_link_claims claim
                  WHERE claim.contact_id=c.id COLLATE BINARY
                    AND claim.account_id=$accountId COLLATE BINARY
                    AND claim.account_incarnation_id=$incarnation COLLATE BINARY
                    AND claim.tenant_id=$tenant COLLATE BINARY
                    AND claim.user_object_id=$user COLLATE BINARY)
            LIMIT 1;
            """, transaction);
                        await using var profilePhysical12 = RetainProfileSqlResource(unclaimed);
                        try
                        {
                            AddParameter(unclaimed, "$accountId", query.AccountId);
                            AddParameter(unclaimed, "$incarnation", query.AccountIncarnationId);
                            AddParameter(unclaimed, "$tenant", query.TenantId);
                            AddParameter(unclaimed, "$user", query.UserObjectId);
                            if (await unclaimed.ExecuteScalarAsync(cancellationToken) is not null)
                                return new(query, GraphContactFolderCustodyKind.UnclaimedAccountContacts);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    owner.RequireRetainedOperation(AccountWriter, query.AccountId);
                    await transaction.CommitAsync(cancellationToken);
                    return cursor is null
                        ? new(query, GraphContactFolderCustodyKind.NoCursor)
                        : new(query, GraphContactFolderCustodyKind.Cursor, cursor);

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

    // Classification is intentionally conservative. The caller must use a
    // fresh issuance ID for each attempted commit and perform this read on an
    // independent connection after an ambiguous commit result. A newer or
    // different cursor or any custody hold is Unknown. A failed/unreadable
    // observation must also be treated as Unknown by the future caller.
    public static GraphContactFolderCommitOutcome ClassifyGraphContactFolderCommit(
        GraphContactFolderCustodyObservation observation,
        GraphContactFolderCommitAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(attempt);
        if (attempt.Query is null || attempt.ExpectedGeneration < 0 ||
            attempt.ExpectedGeneration == long.MaxValue ||
            (attempt.PriorCursor is null && attempt.ExpectedGeneration != 0) ||
            (attempt.PriorCursor is { } prior &&
             (prior.Generation <= 0 ||
              prior.Generation != attempt.ExpectedGeneration ||
              prior.InventoryRunId == Guid.Empty || prior.IssuanceId == Guid.Empty ||
              string.IsNullOrWhiteSpace(prior.TerminalDeltaLink) ||
              StrictGraphFolderUtf8.GetByteCount(prior.TerminalDeltaLink) > 16384 ||
              prior.IssuanceId == attempt.IssuanceId)) ||
            attempt.InventoryRunId == Guid.Empty || attempt.IssuanceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(attempt.TerminalDeltaLink) ||
            StrictGraphFolderUtf8.GetByteCount(attempt.TerminalDeltaLink) > 16384)
            throw new ArgumentException("The Graph contact folder commit attempt is invalid.", nameof(attempt));
        if (observation.Query != attempt.Query)
            return GraphContactFolderCommitOutcome.Unknown;

        if (observation.Kind == GraphContactFolderCustodyKind.NoCursor &&
            observation.Cursor is null && attempt.PriorCursor is null)
            return GraphContactFolderCommitOutcome.NotCommitted;
        if (observation.Kind != GraphContactFolderCustodyKind.Cursor ||
            observation.Cursor is not { } cursor)
            return GraphContactFolderCommitOutcome.Unknown;
        if (cursor.Generation == attempt.ExpectedGeneration)
            return attempt.PriorCursor == cursor
                ? GraphContactFolderCommitOutcome.NotCommitted
                : GraphContactFolderCommitOutcome.Unknown;
        return cursor.Generation == attempt.ExpectedGeneration + 1 &&
               cursor.InventoryRunId == attempt.InventoryRunId &&
               cursor.IssuanceId == attempt.IssuanceId &&
               string.Equals(cursor.TerminalDeltaLink, attempt.TerminalDeltaLink,
                   StringComparison.Ordinal)
            ? GraphContactFolderCommitOutcome.Committed
            : GraphContactFolderCommitOutcome.Unknown;
    }
}
