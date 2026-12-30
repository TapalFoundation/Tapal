using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

// Only the trusted Graph provider assembly maps a complete, route-scoped
// issuance candidate into these internal effects. The public store entry
// additionally requires a retained writer and selected named-folder custody.
internal enum GraphContactFolderScope { All, Selected }
internal enum GraphContactFolderEffectKind { Upsert, Delete }

internal sealed record GraphContactFolderEffect(
    string ProviderContactId,
    GraphContactFolderEffectKind Kind,
    Contact? Contact,
    string? ReportedParentFolderId = null);

internal sealed record GraphContactFolderEffectBatch(
    string AccountId,
    string AccountIncarnationId,
    string TenantId,
    string UserObjectId,
    string Issuer,
    GraphContactFolderScope Scope,
    string ScopeFolderId,
    string FolderId,
    Guid InventoryRunId,
    Guid IssuanceId,
    bool IsCompleteChain,
    long ExpectedGeneration,
    string TerminalDeltaLink,
    IReadOnlyList<GraphContactFolderEffect> OrderedEffects);

public sealed partial class SqliteLocalMailStore
{
    private const int MaximumGraphFolderEffectCount = 2_000;
    private const int MaximumGraphFolderEffectBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding StrictGraphFolderUtf8 = new(false, true);

    // The request constructor is internal to the Data/Graph trust boundary.
    // The future bridge must hold one writer operation before token acquisition
    // through this call. This command never nests RetainOperation.
    public async Task CommitSelectedGraphContactFolderEffectsAsync(
        ProviderAccountWriterLease owner,
        GraphSelectedContactFolderCommitRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(request);
        var query = request.Attempt.Query;
        owner.RequireRetainedOperation(AccountWriter, query.AccountId);
        var captured = CaptureGraphContactFolderBatch(request.Batch, cancellationToken);
        if (captured.Scope != GraphContactFolderScope.Selected ||
            string.IsNullOrWhiteSpace(captured.FolderId) ||
            !string.Equals(captured.FolderId, query.NamedFolderId, StringComparison.Ordinal) ||
            !string.Equals(captured.ScopeFolderId, query.NamedFolderId, StringComparison.Ordinal) ||
            !string.Equals(captured.AccountId, query.AccountId, StringComparison.Ordinal) ||
            !string.Equals(captured.AccountIncarnationId, query.AccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(captured.TenantId, query.TenantId, StringComparison.Ordinal) ||
            !string.Equals(captured.UserObjectId, query.UserObjectId, StringComparison.Ordinal) ||
            !string.Equals(captured.Issuer, query.SavedIssuer, StringComparison.Ordinal) ||
            !IsCanonicalGraphGuid(query.WriterGeneration, "N") ||
            string.IsNullOrWhiteSpace(query.CredentialSecretName) ||
            StrictGraphFolderUtf8.GetByteCount(query.CredentialSecretName) > 512 ||
            captured.ExpectedGeneration != request.Attempt.ExpectedGeneration ||
            captured.InventoryRunId != request.Attempt.InventoryRunId ||
            captured.IssuanceId != request.Attempt.IssuanceId ||
            !string.Equals(captured.TerminalDeltaLink, request.Attempt.TerminalDeltaLink,
                StringComparison.Ordinal) ||
            (request.Attempt.PriorCursor is null && captured.ExpectedGeneration != 0) ||
            (request.Attempt.PriorCursor is { } expected &&
             (expected.Generation != captured.ExpectedGeneration ||
              expected.InventoryRunId == Guid.Empty || expected.IssuanceId == Guid.Empty ||
              string.IsNullOrWhiteSpace(expected.TerminalDeltaLink) ||
              StrictGraphFolderUtf8.GetByteCount(expected.TerminalDeltaLink) > 16384 ||
              expected.IssuanceId == captured.IssuanceId)))
            throw new InvalidDataException("The selected Graph contact folder commit request is unbound.");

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
                // A tombstone removes its immutable claim through the contact FK.
                await RequireDeletionForeignKeysAsync(connection, cancellationToken);
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                await using var profilePhysical3 = RetainProfileSqlResource(transaction);
                try
                {
                    owner.RequireRetainedOperation(AccountWriter, captured.AccountId);

                    {
            var account = CreateCommand(connection, """
            SELECT 1 FROM accounts
            WHERE id=$accountId COLLATE BINARY
              AND provider_kind='MicrosoftGraph'
              AND account_incarnation_id=$incarnation COLLATE BINARY
              AND typeof(is_enabled)='integer' AND is_enabled=1
              AND NOT EXISTS (SELECT 1 FROM account_removal_intents
                  WHERE account_id=$accountId COLLATE BINARY)
            LIMIT 1;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(account);
                        try
                        {
                            AddParameter(account, "$accountId", captured.AccountId);
                            AddParameter(account, "$incarnation", captured.AccountIncarnationId);
                            if (await account.ExecuteScalarAsync(cancellationToken) is null)
                                throw new InvalidOperationException("The Graph account incarnation changed before its contact effects could commit.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    {
            var legacy = CreateCommand(connection, """
            SELECT 1 FROM sync_checkpoints
            WHERE account_id=$accountId COLLATE BINARY
              AND folder_id='pim:graph:contacts' COLLATE BINARY
            LIMIT 1;
            """, transaction);
                        await using var profilePhysical5 = RetainProfileSqlResource(legacy);
                        try
                        {
                            AddParameter(legacy, "$accountId", captured.AccountId);
                            if (await legacy.ExecuteScalarAsync(cancellationToken) is not null)
                                throw new InvalidOperationException("Legacy Graph contact checkpoint custody needs review.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    const string scopeKind = "selected";
                    const string folderKind = "named";
                    var expectedPrior = request.Attempt.PriorCursor;
                    long? observedGeneration = null;
                    {
            var prior = CreateCommand(connection, """
            SELECT generation, tenant_id, user_object_id, issuer,
                   inventory_run_id, issuance_id, terminal_delta_link
            FROM graph_contact_folder_checkpoints
            WHERE account_id=$accountId COLLATE BINARY
              AND account_incarnation_id=$incarnation COLLATE BINARY
              AND scope_kind='selected' AND scope_folder_id=$folderId COLLATE BINARY
              AND folder_kind='named' AND folder_id=$folderId COLLATE BINARY;
            """, transaction);
                        await using var profilePhysical6 = RetainProfileSqlResource(prior);
                        try
                        {
                            AddParameter(prior, "$accountId", captured.AccountId);
                            AddParameter(prior, "$incarnation", captured.AccountIncarnationId);
                            AddParameter(prior, "$folderId", captured.FolderId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await prior.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical7 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (await reader.ReadAsync(cancellationToken))
                                {
                                    for (var column = 0; column < 7; column++)
                                        if (reader.IsDBNull(column))
                                            throw new InvalidDataException("The prior Graph contact cursor is incomplete.");
                                    observedGeneration = reader.GetInt64(0);
                                    if (expectedPrior is null ||
                                        observedGeneration != expectedPrior.Generation ||
                                        !string.Equals(reader.GetString(1), captured.TenantId, StringComparison.Ordinal) ||
                                        !string.Equals(reader.GetString(2), captured.UserObjectId, StringComparison.Ordinal) ||
                                        !string.Equals(reader.GetString(3), captured.Issuer, StringComparison.Ordinal) ||
                                        !string.Equals(reader.GetString(4), expectedPrior.InventoryRunId.ToString("N"), StringComparison.Ordinal) ||
                                        !string.Equals(reader.GetString(5), expectedPrior.IssuanceId.ToString("N"), StringComparison.Ordinal) ||
                                        !string.Equals(reader.GetString(6), expectedPrior.TerminalDeltaLink, StringComparison.Ordinal))
                                        throw new InvalidOperationException("The exact prior Graph contact cursor changed.");
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    if ((expectedPrior is null && observedGeneration is not null) ||
                        (expectedPrior is not null && observedGeneration is null))
                        throw new InvalidOperationException("The selected Graph contact cursor presence changed.");
                    if (expectedPrior is not null &&
                        !await HasCompleteGraphContactIssuanceHistoryAsync(
                            connection, transaction, query, expectedPrior, cancellationToken))
                        throw new InvalidOperationException("The selected Graph contact issuance history is incomplete.");

                    if (captured.ExpectedGeneration == 0)
                    {
                        // The first cursor may only claim a clean account. Repeat this
                        // preflight inside the write transaction: a contact writer can
                        // otherwise add a legacy/unclaimed card after the reader's
                        // snapshot, and an older incarnation or another folder may
                        // already own account-level custody. Do not infer ownership of
                        // any existing card, claim, or cursor from this new batch.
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
                        await using var profilePhysical8 = RetainProfileSqlResource(priorCustody);
                        try
                        {
                            AddParameter(priorCustody, "$accountId", captured.AccountId);
                            if (await priorCustody.ExecuteScalarAsync(cancellationToken) is not null)
                                throw new InvalidOperationException(
                                    "A first Graph contact folder cursor requires an account without existing contacts or folder custody.");

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    // All-folder and selected-folder cursors have separate generations,
                    // but their contact claims are keyed only by physical folder. They
                    // therefore cannot safely own the same folder at the same time.
                    {
            var competingScope = CreateCommand(connection, """
            SELECT 1 FROM graph_contact_folder_checkpoints
            WHERE account_id=$accountId COLLATE BINARY
              AND folder_kind='named' AND folder_id=$folderId COLLATE BINARY
              AND NOT (account_incarnation_id=$incarnation COLLATE BINARY
                       AND scope_kind='selected'
                       AND scope_folder_id=$folderId COLLATE BINARY)
            LIMIT 1;
            """, transaction);
                        await using var profilePhysical9 = RetainProfileSqlResource(competingScope);
                        try
                        {
                            AddParameter(competingScope, "$accountId", captured.AccountId);
                            AddParameter(competingScope, "$incarnation", captured.AccountIncarnationId);
                            AddParameter(competingScope, "$folderId", captured.FolderId);
                            if (await competingScope.ExecuteScalarAsync(cancellationToken) is not null)
                                throw new InvalidOperationException(
                                    "This Graph contact folder already has a cursor in a different scope; its effects were held for review.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    // Repeat selected-folder claim integrity and account-wide unclaimed
                    // contact admission inside this same write transaction, including on
                    // later generations. A preflight snapshot alone is insufficient.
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
                   OR c.provider_witness_resource_id IS NOT NULL)
            LIMIT 1;
            """, transaction);
                        await using var profilePhysical10 = RetainProfileSqlResource(claims);
                        try
                        {
                            AddParameter(claims, "$accountId", captured.AccountId);
                            AddParameter(claims, "$incarnation", captured.AccountIncarnationId);
                            AddParameter(claims, "$tenant", captured.TenantId);
                            AddParameter(claims, "$user", captured.UserObjectId);
                            AddParameter(claims, "$folderId", captured.FolderId);
                            if (await claims.ExecuteScalarAsync(cancellationToken) is not null)
                                throw new InvalidOperationException("The selected Graph contact claims need review.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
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
                        await using var profilePhysical11 = RetainProfileSqlResource(unclaimed);
                        try
                        {
                            AddParameter(unclaimed, "$accountId", captured.AccountId);
                            AddParameter(unclaimed, "$incarnation", captured.AccountIncarnationId);
                            AddParameter(unclaimed, "$tenant", captured.TenantId);
                            AddParameter(unclaimed, "$user", captured.UserObjectId);
                            if (await unclaimed.ExecuteScalarAsync(cancellationToken) is not null)
                                throw new InvalidOperationException("Unclaimed Graph account contacts need review.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    var claimsCreatedInBatch = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var effect in captured.OrderedEffects)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var contactId = StableId("graph-contact-v2", captured.AccountId,
                            captured.AccountIncarnationId, folderKind, captured.FolderId,
                            effect.ProviderContactId);
                        string? claimedContactId;
                        {
                var claim = CreateCommand(connection, """
                SELECT contact_id, tenant_id, user_object_id, reported_parent_folder_id
                FROM graph_contact_link_claims
                WHERE account_id=$accountId COLLATE BINARY
                  AND account_incarnation_id=$incarnation COLLATE BINARY
                  AND folder_kind=$folderKind COLLATE BINARY
                  AND folder_id=$folderId COLLATE BINARY
                  AND provider_contact_id=$providerId COLLATE BINARY;
                """, transaction);
                            await using var profilePhysical12 = RetainProfileSqlResource(claim);
                            try
                            {
                                AddParameter(claim, "$accountId", captured.AccountId);
                                AddParameter(claim, "$incarnation", captured.AccountIncarnationId);
                                AddParameter(claim, "$folderKind", folderKind);
                                AddParameter(claim, "$folderId", captured.FolderId);
                                AddParameter(claim, "$providerId", effect.ProviderContactId);
                                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await claim.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical13 = RetainProfileSqlResource(reader);
                                try
                                {
                                    claimedContactId = null;
                                    if (await reader.ReadAsync(cancellationToken))
                                    {
                                        claimedContactId = reader.GetString(0);
                                        var priorParent = reader.IsDBNull(3) ? null : reader.GetString(3);
                                        if (!string.Equals(reader.GetString(1), captured.TenantId, StringComparison.Ordinal) ||
                                            !string.Equals(reader.GetString(2), captured.UserObjectId, StringComparison.Ordinal) ||
                                            (effect.Kind == GraphContactFolderEffectKind.Upsert &&
                                             !string.Equals(priorParent, effect.ReportedParentFolderId,
                                                 StringComparison.Ordinal)))
                                            throw new InvalidOperationException("The Graph contact claim principal or folder parent changed.");
                                    }

                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }

                        if (claimedContactId is not null &&
                            !string.Equals(claimedContactId, contactId, StringComparison.Ordinal))
                            throw new InvalidOperationException("The Graph contact folder claim has a different local identity.");
                        if (claimedContactId is not null && observedGeneration is null &&
                            !claimsCreatedInBatch.Contains(effect.ProviderContactId))
                            throw new InvalidOperationException(
                                "A first Graph contact folder cursor cannot adopt a preexisting claim.");

                        if (effect.Kind == GraphContactFolderEffectKind.Delete)
                        {
                            if (claimedContactId is not null)
                            {
                    var delete = CreateCommand(connection, """
                        DELETE FROM contacts
                        WHERE id=$contactId COLLATE BINARY
                          AND source_account_id=$accountId COLLATE BINARY
                          AND external_uid IS NULL
                          AND provider_witness_id IS NULL
                          AND provider_witness_account_id IS NULL
                          AND provider_witness_incarnation_id IS NULL
                          AND provider_witness_issuer IS NULL
                          AND provider_witness_subject IS NULL
                          AND provider_witness_resource_id IS NULL;
                        """, transaction);
                                await using var profilePhysical14 = RetainProfileSqlResource(delete);
                                try
                                {
                                    AddParameter(delete, "$contactId", contactId);
                                    AddParameter(delete, "$accountId", captured.AccountId);
                                    if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
                                        throw new InvalidOperationException("The claimed Graph contact changed before deletion.");

                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            continue;
                        }

                        var contact = effect.Contact!;
                        if (claimedContactId is null)
                        {
                            // A matching unclaimed row (including a legacy card) is never
                            // adopted. A collision or legacy provider ID aborts the entire
                            // folder transaction and leaves that row for explicit review.
                await ExecuteNonQueryAsync(connection, """
                    INSERT INTO contacts (
                        id, display_name, email_json, organization, notes,
                        is_favorite, external_uid, photo_uri, source_account_id)
                    VALUES ($id,$name,$emails,$organization,$notes,0,NULL,NULL,$accountId);
                    """, cancellationToken, transaction,
                                ("$id", contactId), ("$name", contact.DisplayName),
                                ("$emails", DataJsonSerializer.SerializeStrings(contact.EmailAddresses)),
                                ("$organization", contact.Organization), ("$notes", contact.Notes),
                                ("$accountId", captured.AccountId));
                await ExecuteNonQueryAsync(connection, """
                    INSERT INTO graph_contact_link_claims (
                        account_id, account_incarnation_id, tenant_id, user_object_id,
                        folder_kind, folder_id, provider_contact_id, contact_id,
                        reported_parent_folder_id, claim_instance_id)
                    VALUES ($accountId,$incarnation,$tenant,$user,$folderKind,
                        $folderId,$providerId,$contactId,$parentId,$claimInstance);
                    """, cancellationToken, transaction,
                                ("$accountId", captured.AccountId),
                                ("$incarnation", captured.AccountIncarnationId),
                                ("$tenant", captured.TenantId), ("$user", captured.UserObjectId),
                                ("$folderKind", folderKind), ("$folderId", captured.FolderId),
                                ("$providerId", effect.ProviderContactId),
                                ("$contactId", contactId),
                                ("$parentId", effect.ReportedParentFolderId),
                                ("$claimInstance", Guid.NewGuid().ToString("N")));
                            claimsCreatedInBatch.Add(effect.ProviderContactId);
                        }
                        else
                        {
                var update = CreateCommand(connection, """
                    UPDATE contacts SET display_name=$name, email_json=$emails,
                        organization=$organization, notes=$notes
                    WHERE id=$contactId COLLATE BINARY
                      AND source_account_id=$accountId COLLATE BINARY
                      AND external_uid IS NULL
                      AND provider_witness_id IS NULL
                      AND provider_witness_account_id IS NULL
                      AND provider_witness_incarnation_id IS NULL
                      AND provider_witness_issuer IS NULL
                      AND provider_witness_subject IS NULL
                      AND provider_witness_resource_id IS NULL;
                    """, transaction);
                            await using var profilePhysical15 = RetainProfileSqlResource(update);
                            try
                            {
                                AddParameter(update, "$name", contact.DisplayName);
                                AddParameter(update, "$emails", DataJsonSerializer.SerializeStrings(contact.EmailAddresses));
                                AddParameter(update, "$organization", contact.Organization);
                                AddParameter(update, "$notes", contact.Notes);
                                AddParameter(update, "$contactId", contactId);
                                AddParameter(update, "$accountId", captured.AccountId);
                                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                                    throw new InvalidOperationException("The claimed Graph contact changed before update.");

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical15.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                    }

                    var nextGeneration = checked(captured.ExpectedGeneration + 1);
                    // The ledger and checkpoint promote in this same immediate transaction.
                    // Its unique issuance key rejects reuse of any committed v2 issuance,
                    // including one no longer present in the mutable current checkpoint.
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO graph_contact_folder_issuances (
                account_id,account_incarnation_id,folder_id,generation,
                inventory_run_id,issuance_id,terminal_link_sha256)
            VALUES ($accountId,$incarnation,$folderId,$generation,
                    $inventoryRunId,$issuanceId,$terminalDigest);
            """, cancellationToken, transaction,
                        ("$accountId", captured.AccountId),
                        ("$incarnation", captured.AccountIncarnationId),
                        ("$folderId", captured.FolderId),
                        ("$generation", nextGeneration),
                        ("$inventoryRunId", captured.InventoryRunId.ToString("N")),
                        ("$issuanceId", captured.IssuanceId.ToString("N")),
                        ("$terminalDigest", GraphContactTerminalLinkDigest(captured.TerminalDeltaLink)));
                    if (observedGeneration is null)
                    {
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO graph_contact_folder_checkpoints (
                    account_id, account_incarnation_id, tenant_id, user_object_id,
                    issuer, scope_kind, scope_folder_id, folder_kind, folder_id,
                    inventory_run_id, issuance_id, generation, terminal_delta_link,
                    completed_at_utc)
                VALUES ($accountId,$incarnation,$tenant,$user,$issuer,$scopeKind,
                    $scopeFolderId,$folderKind,$folderId,$inventoryRunId,
                    $issuanceId,$generation,$terminalLink,$completedAt);
                """, cancellationToken, transaction,
                            ("$accountId", captured.AccountId),
                            ("$incarnation", captured.AccountIncarnationId),
                            ("$tenant", captured.TenantId), ("$user", captured.UserObjectId),
                            ("$issuer", captured.Issuer), ("$scopeKind", scopeKind),
                            ("$scopeFolderId", captured.ScopeFolderId),
                            ("$folderKind", folderKind), ("$folderId", captured.FolderId),
                            ("$inventoryRunId", captured.InventoryRunId.ToString("N")),
                            ("$issuanceId", captured.IssuanceId.ToString("N")),
                            ("$generation", nextGeneration),
                            ("$terminalLink", captured.TerminalDeltaLink),
                            ("$completedAt", FormatInstant(DateTimeOffset.UtcNow)));
                    }
                    else
                    {
            var update = CreateCommand(connection, """
                UPDATE graph_contact_folder_checkpoints SET
                    inventory_run_id=$inventoryRunId,
                    issuance_id=$issuanceId,
                    generation=$nextGeneration,
                    terminal_delta_link=$terminalLink,
                    completed_at_utc=$completedAt
                WHERE account_id=$accountId COLLATE BINARY
                  AND account_incarnation_id=$incarnation COLLATE BINARY
                  AND scope_kind=$scopeKind COLLATE BINARY
                  AND scope_folder_id=$scopeFolderId COLLATE BINARY
                  AND folder_kind=$folderKind COLLATE BINARY
                  AND folder_id=$folderId COLLATE BINARY
                  AND generation=$expectedGeneration
                  AND tenant_id=$tenant COLLATE BINARY
                  AND user_object_id=$user COLLATE BINARY
                  AND issuer=$issuer COLLATE BINARY;
                """, transaction);
                        await using var profilePhysical16 = RetainProfileSqlResource(update);
                        try
                        {
                            AddParameter(update, "$inventoryRunId", captured.InventoryRunId.ToString("N"));
                            AddParameter(update, "$issuanceId", captured.IssuanceId.ToString("N"));
                            AddParameter(update, "$nextGeneration", nextGeneration);
                            AddParameter(update, "$terminalLink", captured.TerminalDeltaLink);
                            AddParameter(update, "$completedAt", FormatInstant(DateTimeOffset.UtcNow));
                            AddParameter(update, "$accountId", captured.AccountId);
                            AddParameter(update, "$incarnation", captured.AccountIncarnationId);
                            AddParameter(update, "$scopeKind", scopeKind);
                            AddParameter(update, "$scopeFolderId", captured.ScopeFolderId);
                            AddParameter(update, "$folderKind", folderKind);
                            AddParameter(update, "$folderId", captured.FolderId);
                            AddParameter(update, "$expectedGeneration", captured.ExpectedGeneration);
                            AddParameter(update, "$tenant", captured.TenantId);
                            AddParameter(update, "$user", captured.UserObjectId);
                            AddParameter(update, "$issuer", captured.Issuer);
                            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                                throw new InvalidOperationException("The Graph contact folder cursor changed before promotion.");

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical16.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    owner.RequireRetainedOperation(AccountWriter, captured.AccountId);
                    await transaction.CommitAsync(cancellationToken);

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

    private static GraphContactFolderEffectBatch CaptureGraphContactFolderBatch(
        GraphContactFolderEffectBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(batch.AccountId) ||
            StrictGraphFolderUtf8.GetByteCount(batch.AccountId) > 512 ||
            !IsCanonicalGraphGuid(batch.AccountIncarnationId, "N") ||
            !IsCanonicalGraphGuid(batch.TenantId, "D") ||
            !IsCanonicalGraphGuid(batch.UserObjectId, "D") ||
            !string.Equals(batch.Issuer,
                $"https://login.microsoftonline.com/{batch.TenantId}/v2.0",
                StringComparison.Ordinal) ||
            batch.Scope is not (GraphContactFolderScope.All or GraphContactFolderScope.Selected) ||
            batch.ScopeFolderId is null || batch.FolderId is null ||
            StrictGraphFolderUtf8.GetByteCount(batch.ScopeFolderId) > 2048 ||
            StrictGraphFolderUtf8.GetByteCount(batch.FolderId) > 2048 ||
            (batch.FolderId.Length > 0 && string.IsNullOrWhiteSpace(batch.FolderId)) ||
            (batch.Scope == GraphContactFolderScope.All && batch.ScopeFolderId.Length != 0) ||
            (batch.Scope == GraphContactFolderScope.Selected &&
             !string.Equals(batch.ScopeFolderId, batch.FolderId, StringComparison.Ordinal)) ||
            batch.InventoryRunId == Guid.Empty || batch.IssuanceId == Guid.Empty ||
            !batch.IsCompleteChain ||
            batch.ExpectedGeneration < 0 || batch.ExpectedGeneration == long.MaxValue ||
            string.IsNullOrWhiteSpace(batch.TerminalDeltaLink) ||
            StrictGraphFolderUtf8.GetByteCount(batch.TerminalDeltaLink) > 16384 ||
            batch.OrderedEffects is null ||
            batch.OrderedEffects.Count > MaximumGraphFolderEffectCount)
            throw new InvalidDataException("The Graph contact folder effect batch is incomplete or unbounded.");

        var copied = new GraphContactFolderEffect[batch.OrderedEffects.Count];
        var totalBytes = 0;
        for (var index = 0; index < copied.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var effect = batch.OrderedEffects[index] ?? throw new InvalidDataException(
                "The Graph contact folder effect batch contains a null change.");
            if (string.IsNullOrWhiteSpace(effect.ProviderContactId) ||
                StrictGraphFolderUtf8.GetByteCount(effect.ProviderContactId) > 2048 ||
                effect.Kind is not (GraphContactFolderEffectKind.Upsert or GraphContactFolderEffectKind.Delete) ||
                (effect.ReportedParentFolderId is not null &&
                 StrictGraphFolderUtf8.GetByteCount(effect.ReportedParentFolderId) > 2048) ||
                (batch.FolderId.Length > 0 && effect.ReportedParentFolderId is not null &&
                 !string.Equals(effect.ReportedParentFolderId, batch.FolderId, StringComparison.Ordinal)) ||
                (batch.FolderId.Length > 0 && effect.Kind == GraphContactFolderEffectKind.Upsert &&
                 !string.Equals(effect.ReportedParentFolderId, batch.FolderId, StringComparison.Ordinal)) ||
                (batch.FolderId.Length == 0 && effect.ReportedParentFolderId is not null))
                throw new InvalidDataException("A Graph contact effect has an invalid folder identity.");

            Contact? capturedContact = null;
            if (effect.Kind == GraphContactFolderEffectKind.Upsert)
            {
                var contact = effect.Contact ?? throw new InvalidDataException(
                    "A Graph contact upsert has no contact payload.");
                if (!string.Equals(contact.Id, effect.ProviderContactId, StringComparison.Ordinal) ||
                    !string.Equals(contact.ExternalUid, effect.ProviderContactId, StringComparison.Ordinal) ||
                    (contact.SourceAccountId is not null &&
                     !string.Equals(contact.SourceAccountId, batch.AccountId, StringComparison.Ordinal)) ||
                    contact.ProviderPrincipalWitness is not null ||
                    string.IsNullOrWhiteSpace(contact.DisplayName) ||
                    contact.EmailAddresses is null || contact.EmailAddresses.Count > 100)
                    throw new InvalidDataException("A Graph contact upsert has an inconsistent provider identity.");
                var emails = new string[contact.EmailAddresses.Count];
                for (var emailIndex = 0; emailIndex < emails.Length; emailIndex++)
                {
                    var email = contact.EmailAddresses[emailIndex];
                    if (string.IsNullOrWhiteSpace(email) ||
                        StrictGraphFolderUtf8.GetByteCount(email) > 2048)
                        throw new InvalidDataException("A Graph contact email is invalid or oversized.");
                    totalBytes = checked(totalBytes + StrictGraphFolderUtf8.GetByteCount(email));
                    emails[emailIndex] = email;
                }
                foreach (var value in new[] { contact.DisplayName, contact.Organization, contact.Notes })
                {
                    if (value is not null)
                    {
                        var bytes = StrictGraphFolderUtf8.GetByteCount(value);
                        if (bytes > 1024 * 1024)
                            throw new InvalidDataException("A Graph contact field exceeds its size limit.");
                        totalBytes = checked(totalBytes + bytes);
                    }
                }
                capturedContact = contact with { EmailAddresses = Array.AsReadOnly(emails) };
            }
            else if (effect.Contact is not null)
            {
                throw new InvalidDataException("A Graph contact tombstone contains a live payload.");
            }
            totalBytes = checked(totalBytes +
                StrictGraphFolderUtf8.GetByteCount(effect.ProviderContactId) +
                (effect.ReportedParentFolderId is null ? 0 :
                    StrictGraphFolderUtf8.GetByteCount(effect.ReportedParentFolderId)));
            if (totalBytes > MaximumGraphFolderEffectBytes)
                throw new InvalidDataException("The Graph contact folder effects exceed their byte limit.");
            copied[index] = effect with { Contact = capturedContact };
        }

        return batch with { OrderedEffects = Array.AsReadOnly(copied) };
    }

    private static bool IsCanonicalGraphGuid(string? value, string format) =>
        Guid.TryParseExact(value, format, out var parsed) &&
        parsed != Guid.Empty &&
        string.Equals(value, parsed.ToString(format), StringComparison.Ordinal);
}
