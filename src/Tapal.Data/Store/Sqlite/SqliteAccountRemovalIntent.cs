using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IAccountRemovalSqlIntentStore
{
    private sealed record AccountRemovalIntentMutation(
        string OperationId, string ExpectedGeneration, AccountRemovalSqlMode Mode);

    public async Task<AccountRemovalSqlIntent> BeginAccountRemovalSqlIntentAsync(
        AccountRemovalSqlIntentStart request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operationId = ValidateRemovalIntentIdentity(
            request.AccountId, request.OperationId, request.ExpectedLocalGeneration);
        if (!Enum.IsDefined(request.Mode)) throw new ArgumentOutOfRangeException(nameof(request));
        if (request.Mode == AccountRemovalSqlMode.KeepLocalArchive &&
            LegacySampleMailboxIdentity.IsReservedAccountId(request.AccountId))
            throw new InvalidOperationException(
                "Legacy sample-account history needs recovery review before local archive.");
        if (request.ReviewedIdentity is { } reviewed &&
            (string.IsNullOrWhiteSpace(reviewed.PrimaryAddress) ||
             reviewed.PrimaryAddress.Length > 4096 || reviewed.PrimaryAddress.Any(char.IsControl) ||
             !Enum.IsDefined(reviewed.ProviderKind) ||
             (reviewed.AccountIncarnationId is not null &&
              (!Guid.TryParseExact(reviewed.AccountIncarnationId, "N", out var incarnation) ||
               incarnation == Guid.Empty || incarnation.ToString("N") != reviewed.AccountIncarnationId))))
            throw new ArgumentException("The reviewed SQL account identity is invalid.", nameof(request));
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
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    var existing = await ReadAccountRemovalSqlIntentAsync(connection, transaction,
                        request.AccountId, cancellationToken);
                    if (existing is not null)
                    {
                        RequireMatchingRemovalIntent(existing, operationId, request.ExpectedLocalGeneration, request.Mode);
                        await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
                            request.AccountId, operationId, request.ExpectedLocalGeneration, request.Mode,
                            existing.Stage == AccountRemovalSqlStage.LocalDeleted, cancellationToken);
                        if (request.Mode == AccountRemovalSqlMode.KeepLocalArchive)
                            await RequireSameOwnerQueueFootprintForAccountArchiveAsync(
                                connection, transaction, request.AccountId, cancellationToken);
                        // A terminal delete has no live row; compare the caller's reviewed
                        // incarnation with the immutable operation preimage instead.
                        if (request.ReviewedIdentity is not null)
                        {
                            if (existing.Stage == AccountRemovalSqlStage.LocalDeleted)
                                await RequireReviewedRemovalPreimageIdentityAsync(
                                    connection, transaction, request, operationId, cancellationToken);
                            else
                                await RequireReviewedRemovalIdentityAsync(
                                    connection, transaction, request, cancellationToken);
                        }
                        await transaction.CommitAsync(cancellationToken);
                        return existing;
                    }

                    if (request.ReviewedIdentity is not null)
                        await RequireReviewedRemovalIdentityAsync(connection, transaction, request, cancellationToken);
                    else
                        await RequireRemovalGenerationAsync(connection, transaction, request.AccountId,
                            request.ExpectedLocalGeneration, cancellationToken);
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM imap_destination_scan_intents WHERE account_id IS $account);
                """, cancellationToken, transaction, ("$account", request.AccountId)) != 0)
                        throw new InvalidOperationException("Account removal is held by a retained IMAP destination scan intent.");
                    // Begin disables the account before Advance runs. Admit the archive
                    // footprint here, before account and POP lifecycle triggers can retire
                    // a current fetch, blob target, or draft publication witness.
                    if (request.Mode == AccountRemovalSqlMode.KeepLocalArchive)
                        await RequireSameOwnerQueueFootprintForAccountArchiveAsync(
                            connection, transaction, request.AccountId, cancellationToken);

                    var now = FormatInstant(DateTimeOffset.UtcNow);
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO account_removal_intents(
                account_id, operation_id, local_generation, mode, stage,
                is_sealed, created_at_utc, updated_at_utc)
            VALUES($account,$operation,$generation,$mode,'Begun',0,$now,$now);
            """, cancellationToken, transaction,
                        ("$account", request.AccountId), ("$operation", operationId),
                        ("$generation", request.ExpectedLocalGeneration), ("$mode", request.Mode.ToString()),
                        ("$now", now));
                    await RecordAccountRemovalPopPreimageAsync(connection, transaction, request.AccountId,
                        operationId, request.ExpectedLocalGeneration, request.Mode, cancellationToken);
                    // An already-disabled account has no new POP lifecycle transition.
                    await ExecuteNonQueryAsync(connection,
                        "UPDATE accounts SET is_enabled = 0 WHERE id = $account AND is_enabled = 1;",
                        cancellationToken, transaction, ("$account", request.AccountId));
                    await RecordAccountRemovalPopOutcomeAsync(connection, transaction, request.AccountId,
                        operationId, request.ExpectedLocalGeneration, cancellationToken);
                    await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
                        request.AccountId, operationId, request.ExpectedLocalGeneration, request.Mode,
                        terminalDeleted: false, cancellationToken: cancellationToken);
                    var result = await ReadAccountRemovalSqlIntentAsync(connection, transaction,
                        request.AccountId, cancellationToken)
                        ?? throw new InvalidOperationException("The SQL removal intent was not retained.");
                    await transaction.CommitAsync(cancellationToken);
                    return result;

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

    private static async Task RequireReviewedRemovalIdentityAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        AccountRemovalSqlIntentStart request, CancellationToken cancellationToken)
    {
        var reviewed = request.ReviewedIdentity
            ?? throw new InvalidOperationException("The reviewed account identity is required.");
        var matches = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM accounts a
                JOIN account_removal_generations g ON g.account_id = a.id
                WHERE a.id = $account AND g.generation = $generation
                    AND a.primary_address = $address COLLATE NOCASE
                    AND a.account_incarnation_id IS $incarnation
                    AND a.provider_kind = $provider);
            """, cancellationToken, transaction,
            ("$account", request.AccountId), ("$generation", request.ExpectedLocalGeneration),
            ("$address", reviewed.PrimaryAddress), ("$incarnation", reviewed.AccountIncarnationId),
            ("$provider", reviewed.ProviderKind.ToString()));
        if (matches != 1)
            throw new InvalidOperationException("The SQL account identity changed since removal review.");
    }

    public async Task<AccountRemovalSqlIntent?> ObserveAccountRemovalSqlIntentAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ValidateDeletionIdentity(accountId, nameof(accountId));
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical4 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {
                return await ReadAccountRemovalSqlIntentAsync(connection, null, accountId, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<AccountRemovalSqlIntent?> ObserveAccountRemovalSqlIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken)
    {
        var operation = ValidateRemovalIntentIdentity(accountId, operationId, expectedLocalGeneration);
        var intent = await ObserveAccountRemovalSqlIntentAsync(accountId, cancellationToken);
        if (intent is not null)
            RequireMatchingRemovalIntent(intent, operation, expectedLocalGeneration, intent.Mode);
        return intent;
    }

    public async Task<AccountRemovalSqlIntent> AdvanceAccountRemovalSqlIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration, CancellationToken cancellationToken)
    {
        var operation = ValidateRemovalIntentIdentity(accountId, operationId, expectedLocalGeneration);
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical6 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical6.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical7 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical8 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var intent = await RequireAccountRemovalSqlIntentAsync(connection, transaction,
                        accountId, operation, expectedLocalGeneration, cancellationToken);
                    if (intent.IsSealed || intent.Stage is not (AccountRemovalSqlStage.Begun or AccountRemovalSqlStage.MutationAdmitted))
                        throw new InvalidOperationException("The SQL removal intent cannot advance from its current stage.");
                    await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
                        accountId, operation, expectedLocalGeneration, intent.Mode,
                        terminalDeleted: false, cancellationToken: cancellationToken);
                    await RequireRemovalGenerationAsync(connection, transaction, accountId,
                        expectedLocalGeneration, cancellationToken);
                    // The later terminal and PIM transactions recheck deletion history.
                    // This admission also runs before private decision pruning, including
                    // retries of a previously admitted operation. Archive mode only clears
                    // queue rows, so it uses the narrower archive-specific history check.
                    if (intent.Mode == AccountRemovalSqlMode.DeleteLocalData)
                    {
                        await RequireNoLegacySampleCrossAccountHistoryForDeletionAsync(
                            connection, transaction, accountId, cancellationToken);
                        await RequireSameOwnerHistoryForAccountDeletionAsync(
                            connection, transaction, accountId, cancellationToken);
                    }
                    else
                    {
                        await RequireNoLegacySampleQueueHistoryForAccountArchiveAsync(
                            connection, transaction, accountId, cancellationToken);
                        await RequireSameOwnerQueueFootprintForAccountArchiveAsync(
                            connection, transaction, accountId, cancellationToken);
                    }
                    if (intent.Stage == AccountRemovalSqlStage.Begun)
                    {
                        await WriteAccountRemovalSqlStageAsync(connection, transaction, accountId,
                            operation, AccountRemovalSqlStage.MutationAdmitted, cancellationToken);
                        intent = await RequireAccountRemovalSqlIntentAsync(connection, transaction,
                            accountId, operation, expectedLocalGeneration, cancellationToken);
                    }

                    await transaction.CommitAsync(cancellationToken);
                    return intent;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task PrepareAccountLocalArchiveForIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration, CancellationToken cancellationToken)
    {
        var operation = ValidateRemovalIntentIdentity(accountId, operationId, expectedLocalGeneration);
        return PrepareAccountLocalArchiveCoreAsync(accountId, cancellationToken,
            new AccountRemovalIntentMutation(operation, expectedLocalGeneration, AccountRemovalSqlMode.KeepLocalArchive));
    }

    public Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataForIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration, CancellationToken cancellationToken)
    {
        var operation = ValidateRemovalIntentIdentity(accountId, operationId, expectedLocalGeneration);
        ValidateDeletionIdentity(accountId, nameof(accountId));
        cancellationToken.ThrowIfCancellationRequested();
        return DeleteAccountWithDeferredBlobsAsync(accountId, cancellationToken,
            new AccountRemovalIntentMutation(operation, expectedLocalGeneration, AccountRemovalSqlMode.DeleteLocalData));
    }

    public async Task<AccountRemovalSqlIntent> FinalizeAccountRemovalSqlIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration, CancellationToken cancellationToken)
    {
        var operation = ValidateRemovalIntentIdentity(accountId, operationId, expectedLocalGeneration);
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical9 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical9.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical10 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical11 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var intent = await RequireAccountRemovalSqlIntentAsync(connection, transaction,
                        accountId, operation, expectedLocalGeneration, cancellationToken);
                    if (intent.Stage is not (AccountRemovalSqlStage.LocalDeleted or AccountRemovalSqlStage.LocalArchived))
                        throw new InvalidOperationException("Only a transactionally recorded local outcome can be sealed.");
                    if (intent.PersonalInformationReceipt is null)
                        throw new InvalidOperationException("The account's personal-information cleanup has no operation receipt.");
                    await RequireAccountRemovalPhotoPointerPreimageAsync(connection, transaction,
                        intent, cancellationToken);
                    var accountExists = await ScalarAsync<long>(connection,
                        "SELECT EXISTS(SELECT 1 FROM accounts WHERE id = $account);",
                        cancellationToken, transaction, ("$account", accountId)) != 0;
                    if (accountExists != (intent.Stage == AccountRemovalSqlStage.LocalArchived))
                        throw new InvalidOperationException("The local account no longer matches its SQL removal outcome.");
                    await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
                        accountId, operation, expectedLocalGeneration, intent.Mode,
                        terminalDeleted: !accountExists, cancellationToken: cancellationToken);
                    if (accountExists)
                        await RequireRemovalGenerationAsync(connection, transaction, accountId,
                            expectedLocalGeneration, cancellationToken);
                    await RequireNoPostCheckpointAccountContactsOrEventsAsync(connection, transaction,
                        accountId, cancellationToken);
                    if (!intent.IsSealed)
                    {
            await ExecuteNonQueryAsync(connection, """
                UPDATE account_removal_intents SET is_sealed = 1, updated_at_utc = $now
                WHERE account_id = $account AND operation_id = $operation
                    AND local_generation = $generation AND is_sealed = 0;
                """, cancellationToken, transaction, ("$now", FormatInstant(DateTimeOffset.UtcNow)),
                            ("$account", accountId), ("$operation", operation),
                            ("$generation", expectedLocalGeneration));
                        intent = await RequireAccountRemovalSqlIntentAsync(connection, transaction,
                            accountId, operation, expectedLocalGeneration, cancellationToken);
                    }

                    await transaction.CommitAsync(cancellationToken);
                    return intent;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<AccountRemovalSqlIntent> RequireAccountRemovalSqlIntentAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string operationId, string expectedGeneration, CancellationToken cancellationToken)
    {
        var intent = await ReadAccountRemovalSqlIntentAsync(connection, transaction, accountId, cancellationToken)
            ?? throw new InvalidOperationException("The SQL account removal intent is missing.");
        RequireMatchingRemovalIntent(intent, operationId, expectedGeneration, intent.Mode);
        return intent;
    }

    private static async Task RequireAccountRemovalMutationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        AccountRemovalIntentMutation mutation, CancellationToken cancellationToken)
    {
        var intent = await RequireAccountRemovalSqlIntentAsync(connection, transaction,
            accountId, mutation.OperationId, mutation.ExpectedGeneration, cancellationToken);
        if (intent.IsSealed || intent.Stage != AccountRemovalSqlStage.MutationAdmitted ||
            intent.Mode != mutation.Mode || intent.PersonalInformationReceipt is null)
            throw new InvalidOperationException("The SQL removal intent does not admit this local mutation.");
        await RequireAccountRemovalPhotoPointerPreimageAsync(connection, transaction,
            intent, cancellationToken);
        await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
            accountId, mutation.OperationId, mutation.ExpectedGeneration, mutation.Mode,
            terminalDeleted: false, cancellationToken: cancellationToken);
        await RequireRemovalGenerationAsync(connection, transaction, accountId,
            mutation.ExpectedGeneration, cancellationToken);
        await RequireNoPostCheckpointAccountContactsOrEventsAsync(connection, transaction,
            accountId, cancellationToken);
    }

    private static async Task RequireNoAccountRemovalSqlIntentAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM account_removal_intents WHERE account_id = $account);
                """, cancellationToken, transaction, ("$account", accountId)) != 0)
            throw new InvalidOperationException("The account is held by a durable SQL removal intent.");
    }

    private static async Task WriteAccountRemovalSqlStageAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string operationId, AccountRemovalSqlStage stage, CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(connection, """
            UPDATE account_removal_intents SET stage = $stage, updated_at_utc = $now
            WHERE account_id = $account AND operation_id = $operation;
            """, cancellationToken, transaction, ("$stage", stage.ToString()),
            ("$now", FormatInstant(DateTimeOffset.UtcNow)), ("$account", accountId),
            ("$operation", operationId));
    }

    private static async Task<AccountRemovalSqlIntent?> ReadAccountRemovalSqlIntentAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string accountId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT account_id, operation_id, local_generation, mode, stage,
                is_sealed, created_at_utc, updated_at_utc,
                personal_info_deleted_at_utc, deleted_contact_count,
                deleted_calendar_event_count
            FROM account_removal_intents WHERE account_id = $account LIMIT 1;
            """, transaction);
        await using var profilePhysical12 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", accountId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical13 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                if (!Guid.TryParseExact(reader.GetString(1), "N", out var operationId) ||
                    operationId == Guid.Empty || operationId.ToString("N") != reader.GetString(1) ||
                    !Guid.TryParseExact(reader.GetString(2), "N", out var generation) ||
                    generation == Guid.Empty || generation.ToString("N") != reader.GetString(2) ||
                    !Enum.TryParse<AccountRemovalSqlMode>(reader.GetString(3), out var mode) ||
                    !Enum.IsDefined(mode) || mode.ToString() != reader.GetString(3) ||
                    !Enum.TryParse<AccountRemovalSqlStage>(reader.GetString(4), out var stage) ||
                    !Enum.IsDefined(stage) || stage.ToString() != reader.GetString(4) ||
                    reader.GetInt64(5) is not (0 or 1))
                    throw new InvalidDataException("The SQL account removal intent has invalid identity or stage metadata.");
                var hasTime = !reader.IsDBNull(8);
                var hasContacts = !reader.IsDBNull(9);
                var hasEvents = !reader.IsDBNull(10);
                if (hasTime != hasContacts || hasTime != hasEvents)
                    throw new InvalidDataException("The SQL personal-information receipt is incomplete.");
                if (hasTime && stage == AccountRemovalSqlStage.Begun)
                    throw new InvalidDataException("The SQL personal-information receipt conflicts with its removal stage.");
                AccountRemovalSqlPersonalInformationReceipt? personalInfo = null;
                if (hasTime)
                {
                    if (reader.GetFieldType(8) != typeof(string) ||
                        reader.GetFieldType(9) != typeof(long) ||
                        reader.GetFieldType(10) != typeof(long))
                        throw new InvalidDataException("The SQL personal-information receipt has invalid field types.");
                    var completedAt = ParseInstant(reader.GetString(8));
                    var contacts = reader.GetInt64(9);
                    var events = reader.GetInt64(10);
                    if (completedAt.Offset != TimeSpan.Zero || contacts < 0 || events < 0)
                        throw new InvalidDataException("The SQL personal-information receipt is invalid.");
                    personalInfo = new AccountRemovalSqlPersonalInformationReceipt(
                        reader.GetString(0), operationId, reader.GetString(2),
                        contacts, events, completedAt);
                }
                return new AccountRemovalSqlIntent(reader.GetString(0), operationId, reader.GetString(2),
                    mode, stage, reader.GetInt64(5) == 1,
                    ParseInstant(reader.GetString(6)), ParseInstant(reader.GetString(7)))
                {
                    PersonalInformationReceipt = personalInfo
                };

            }
            catch (Exception profileBodyFailure)
            {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void RequireMatchingRemovalIntent(AccountRemovalSqlIntent intent,
        string operationId, string generation, AccountRemovalSqlMode mode)
    {
        if (intent.OperationId.ToString("N") != operationId ||
            intent.LocalGeneration != generation || intent.Mode != mode)
            throw new InvalidOperationException("Another account removal intent owns this account ID.");
    }

    private static string ValidateRemovalIntentIdentity(string accountId, Guid operationId, string generation)
    {
        ValidateDeletionIdentity(accountId, nameof(accountId));
        if (operationId == Guid.Empty) throw new ArgumentException("A removal operation ID is required.", nameof(operationId));
        if (!Guid.TryParseExact(generation, "N", out var parsed) || parsed == Guid.Empty ||
            parsed.ToString("N") != generation)
            throw new ArgumentException("The expected local generation must be canonical.", nameof(generation));
        return operationId.ToString("N");
    }
}
