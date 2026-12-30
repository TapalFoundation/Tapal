using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<OriginalAccountLabelSaveResult> UpsertLabelForOriginalAccountAsync(
        MailLabel label, string expectedAccountIncarnationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(expectedAccountIncarnationId);
        OriginalAccountLabelSaveResult Result(
            OriginalAccountLabelSaveDisposition disposition, string? cleanupFaultType = null) =>
            new(label.AccountId, expectedAccountIncarnationId, label.Id,
                disposition, cleanupFaultType);

        // Refuse malformed and oversized UI inputs before opening the database.
        if (string.IsNullOrWhiteSpace(label.AccountId) || label.AccountId.Length > 512 ||
            string.IsNullOrWhiteSpace(label.Id) || label.Id.Length > 512 ||
            string.IsNullOrWhiteSpace(label.Name) || label.Name.Length > 256 ||
            label.Color is { Length: > 32 } ||
            label.ProviderPath is { Length: > 2048 } ||
            !Guid.TryParseExact(expectedAccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty ||
            !string.Equals(incarnation.ToString("N"), expectedAccountIncarnationId,
                StringComparison.Ordinal) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(label.AccountId))
            return Result(OriginalAccountLabelSaveDisposition.HeldInvalidInput);

        var commitAcknowledged = false;
        try
        {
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
                        // The immediate writer transaction serializes this exact account
                        // lifetime check with the label INSERT/UPDATE and final commit.
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM accounts
                        WHERE id COLLATE BINARY = $accountId
                          AND account_incarnation_id COLLATE BINARY = $incarnation);
                    """, cancellationToken, transaction,
                                ("$accountId", label.AccountId),
                                ("$incarnation", expectedAccountIncarnationId)) != 1)
                            return Result(OriginalAccountLabelSaveDisposition.HeldOriginalChanged);

            var existing = await ScalarAsync<long>(connection, """
                SELECT CASE
                    WHEN EXISTS(SELECT 1 FROM labels
                        WHERE id = $id AND account_id COLLATE BINARY = $accountId) THEN 1
                    WHEN EXISTS(SELECT 1 FROM labels WHERE id = $id) THEN -1
                    ELSE 0 END;
                """, cancellationToken, transaction,
                            ("$id", label.Id), ("$accountId", label.AccountId));
                        if (existing < 0)
                            return Result(OriginalAccountLabelSaveDisposition.HeldIdentityConflict);
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM labels
                        WHERE account_id COLLATE BINARY = $accountId
                          AND id != $id AND name COLLATE NOCASE = $name);
                    """, cancellationToken, transaction,
                                ("$accountId", label.AccountId), ("$id", label.Id),
                                ("$name", label.Name)) != 0)
                            return Result(OriginalAccountLabelSaveDisposition.HeldIdentityConflict);

                        await ExecuteNonQueryAsync(connection, existing == 1
                ? """
                  UPDATE labels SET name = $name, color = $color,
                      provider_path = $providerPath
                  WHERE id = $id AND account_id COLLATE BINARY = $accountId;
                  """
                : """
                  INSERT INTO labels (id, account_id, name, color, provider_path)
                  VALUES ($id, $accountId, $name, $color, $providerPath);
                  """, cancellationToken, transaction,
                            ("$id", label.Id), ("$accountId", label.AccountId),
                            ("$name", label.Name), ("$color", label.Color),
                            ("$providerPath", label.ProviderPath));
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM labels
                        WHERE id = $id AND account_id COLLATE BINARY = $accountId);
                    """, cancellationToken, transaction,
                                ("$id", label.Id), ("$accountId", label.AccountId)) != 1)
                            throw new InvalidOperationException("The original local label write was not confirmed.");
                        await transaction.CommitAsync(cancellationToken);
                        commitAcknowledged = true;
                        return Result(OriginalAccountLabelSaveDisposition.Acknowledged);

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
        catch (Exception error) when (commitAcknowledged && error is not OutOfMemoryException)
        {
            // CommitAsync returned successfully. A later transaction,
            // connection or lifecycle-lease cleanup fault cannot turn that
            // known durable acknowledgment into an uncertain write.
            return Result(OriginalAccountLabelSaveDisposition.Acknowledged,
                error.GetType().Name);
        }
    }

    public async Task<OriginalAccountLabelViewResult> ObserveLabelForOriginalAccountAsync(
        MailLabel expectedLabel, string expectedAccountIncarnationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedLabel);
        ArgumentNullException.ThrowIfNull(expectedAccountIncarnationId);
        OriginalAccountLabelViewResult Result(OriginalAccountLabelViewDisposition status) =>
            new(expectedLabel.AccountId, expectedAccountIncarnationId,
                expectedLabel.Id, status);
        if (string.IsNullOrWhiteSpace(expectedLabel.AccountId) ||
            expectedLabel.AccountId.Length > 512 ||
            string.IsNullOrWhiteSpace(expectedLabel.Id) ||
            expectedLabel.Id.Length > 512 ||
            string.IsNullOrWhiteSpace(expectedLabel.Name) ||
            expectedLabel.Name.Length > 256 ||
            expectedLabel.Color is { Length: > 32 } ||
            expectedLabel.ProviderPath is { Length: > 2048 } ||
            !Guid.TryParseExact(expectedAccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty ||
            !string.Equals(incarnation.ToString("N"), expectedAccountIncarnationId,
                StringComparison.Ordinal) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(expectedLabel.AccountId))
            return Result(OriginalAccountLabelViewDisposition.HeldOriginalChanged);

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical4 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical6 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    // A single read statement binds the account incarnation and the
                    // captured label identity/fields. An ID-only list cannot prove this.
        var matched = await ScalarAsync<long>(connection, """
            SELECT EXISTS(
                SELECT 1 FROM accounts AS account
                JOIN labels AS label ON label.account_id COLLATE BINARY = account.id
                WHERE typeof(account.id) = 'text'
                  AND account.id COLLATE BINARY = $accountId
                  AND typeof(account.account_incarnation_id) = 'text'
                  AND account.account_incarnation_id COLLATE BINARY = $incarnation
                  AND typeof(label.id) = 'text'
                  AND label.id COLLATE BINARY = $labelId
                  AND typeof(label.account_id) = 'text'
                  AND label.account_id COLLATE BINARY = $accountId
                  AND typeof(label.name) = 'text'
                  AND label.name COLLATE BINARY = $name
                  AND (label.color IS NULL OR typeof(label.color) = 'text')
                  AND label.color COLLATE BINARY IS $color
                  AND (label.provider_path IS NULL OR typeof(label.provider_path) = 'text')
                  AND label.provider_path COLLATE BINARY IS $providerPath);
            """, cancellationToken, transaction,
                        ("$accountId", expectedLabel.AccountId),
                        ("$incarnation", expectedAccountIncarnationId),
                        ("$labelId", expectedLabel.Id),
                        ("$name", expectedLabel.Name),
                        ("$color", expectedLabel.Color),
                        ("$providerPath", expectedLabel.ProviderPath));
                    if (matched is not (0 or 1))
                        throw new InvalidDataException("The original label readback is invalid.");
                    await transaction.CommitAsync(cancellationToken);
                    return Result(matched == 1
                        ? OriginalAccountLabelViewDisposition.VerifiedOriginalSnapshot
                        : OriginalAccountLabelViewDisposition.HeldOriginalChanged);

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
}
