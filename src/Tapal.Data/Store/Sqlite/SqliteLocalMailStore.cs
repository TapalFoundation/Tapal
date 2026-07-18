using System.Globalization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Core.Security;
using Tapal.Data.Store.Blob;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed class SqliteLocalMailStore : ILocalMailStore, IAttachmentMemoryService, INotificationBadgeStore, IMailCommandService, IAgentAuditStore
{
    private const string UncertainProviderOutcomeMessage =
        "Tapal stopped before it could confirm this provider action. Review Sent or Drafts before deciding whether to discard the local retry.";
    private const string InterruptedIdempotentOperationMessage =
        "Tapal recovered this action after an interrupted provider request. Provider state must be verified before the action is repeated.";

    private readonly TapalStoreOptions options;
    private readonly ISecretStore? secretStore;
    private readonly AttachmentBlobStore blobStore;
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private bool initialized;

    public SqliteLocalMailStore(
        TapalStoreOptions options,
        ISecretStore? secretStore = null)
    {
        this.options = options;
        this.secretStore = secretStore;
        blobStore = new AttachmentBlobStore(
            options.BlobRoot,
            secretStore,
            options.EncryptAtRest,
            $"{options.EncryptionKeyName}.blobs.v1");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (initialized)
        {
            return;
        }

        await initializationGate.WaitAsync(cancellationToken);
        try
        {
            if (initialized)
            {
                return;
            }

            var databaseDirectory = Path.GetDirectoryName(options.DatabasePath)!;
            Directory.CreateDirectory(databaseDirectory);
            Directory.CreateDirectory(options.BlobRoot);
            RestrictDirectoryPermissions(databaseDirectory);
            RestrictDirectoryPermissions(options.BlobRoot);
            await blobStore.InitializeEncryptionAsync(cancellationToken);
            await PrepareEncryptedDatabaseFileAsync(cancellationToken);
            await ValidateWalHeaderAsync(cancellationToken);

            await using var connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
            await ExecuteNonQueryAsync(connection, "PRAGMA busy_timeout = 5000;", cancellationToken);
            await ExecuteNonQueryAsync(connection, "PRAGMA journal_mode = WAL;", cancellationToken);
            await ExecuteNonQueryAsync(connection, "PRAGMA synchronous = NORMAL;", cancellationToken);

            await ExecuteNonQueryAsync(
                connection,
                """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                id TEXT PRIMARY KEY NOT NULL,
                applied_at_utc TEXT NOT NULL
            );
            """,
                cancellationToken);

            foreach (var (id, sql) in SqliteSchema.Migrations)
            {
                if (await MigrationAppliedAsync(connection, id, cancellationToken))
                {
                    continue;
                }

                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await ExecuteNonQueryAsync(
                    connection,
                    sql,
                    cancellationToken,
                    (SqliteTransaction)transaction);
                await ExecuteNonQueryAsync(
                    connection,
                    "INSERT INTO schema_migrations (id, applied_at_utc) VALUES ($id, $appliedAt);",
                    cancellationToken,
                    (SqliteTransaction)transaction,
                    ("$id", id),
                    ("$appliedAt", FormatInstant(DateTimeOffset.UtcNow)));
                await transaction.CommitAsync(cancellationToken);
            }

            initialized = true;
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
        finally
        {
            initializationGate.Release();
        }
    }

    public async Task<StoreHealth> CheckHealthAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var hasMessagesTable = await ScalarAsync<long>(
            connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'messages';",
            cancellationToken) > 0;
        var hasFtsTable = await ScalarAsync<long>(
            connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'messages_fts';",
            cancellationToken) > 0;
        var encryptionAvailable = !options.EncryptAtRest ||
            !string.IsNullOrWhiteSpace(await TryReadScalarStringAsync(connection, "PRAGMA cipher_version;", cancellationToken));
        var integrityResult = await TryReadScalarStringAsync(connection, "PRAGMA quick_check(1);", cancellationToken);
        var integrityAvailable = string.Equals(integrityResult, "ok", StringComparison.OrdinalIgnoreCase);

        return new StoreHealth(
            DatabaseAvailable: hasMessagesTable && integrityAvailable,
            FullTextSearchAvailable: options.EnableFullTextSearch && hasFtsTable,
            EncryptionAvailable: encryptionAvailable,
            Summary: hasMessagesTable && integrityAvailable
                ? "Tapal local store is initialized."
                : hasMessagesTable
                    ? "Tapal local store failed its integrity check."
                    : "Tapal local store has not completed initialization.");
    }

    public async Task<LocalStoreRecoveryResult> PreserveAndRebuildAsync(
        CancellationToken cancellationToken)
    {
        await initializationGate.WaitAsync(cancellationToken);
        string recoveryId;
        DateTimeOffset preservedAt;
        var preservedItemCount = 0;
        try
        {
            if (initialized)
            {
                throw new InvalidOperationException(
                    "Tapal can preserve and rebuild the local cache only after storage integrity has failed.");
            }

            preservedAt = DateTimeOffset.UtcNow;
            recoveryId = $"local-mailbox-{preservedAt:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
            var databaseDirectory = Path.GetDirectoryName(options.DatabasePath)!;
            var recoveryDirectory = Path.Combine(databaseDirectory, "recovery", recoveryId);
            SqliteConnection.ClearAllPools();
            Directory.CreateDirectory(recoveryDirectory);
            RestrictDirectoryPermissions(recoveryDirectory);
            var movedItems = new List<(string Source, string Destination)>();
            try
            {
                foreach (var source in new[]
                         {
                             options.DatabasePath,
                             options.DatabasePath + "-wal",
                             options.DatabasePath + "-shm"
                         })
                {
                    if (!File.Exists(source))
                    {
                        continue;
                    }

                    var destination = Path.Combine(recoveryDirectory, Path.GetFileName(source));
                    File.Move(source, destination);
                    movedItems.Add((source, destination));
                }

                if (Directory.Exists(options.BlobRoot))
                {
                    var destination = Path.Combine(recoveryDirectory, "blobs");
                    Directory.Move(options.BlobRoot, destination);
                    movedItems.Add((options.BlobRoot, destination));
                }

                preservedItemCount = movedItems.Count;
                var recoveryEvidencePath = Path.Combine(recoveryDirectory, "recovery.json");
                await File.WriteAllTextAsync(
                    recoveryEvidencePath,
                    JsonSerializer.Serialize(
                        new
                        {
                            RecoveryId = recoveryId,
                            PreservedAt = FormatInstant(preservedAt),
                            ItemCount = preservedItemCount,
                            Purpose = "Tapal local mailbox recovery evidence"
                        },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }),
                    cancellationToken);
                RestrictFilePermissions(recoveryEvidencePath);
            }
            catch
            {
                foreach (var moved in movedItems.AsEnumerable().Reverse())
                {
                    try
                    {
                        if (File.Exists(moved.Destination))
                        {
                            File.Move(moved.Destination, moved.Source);
                        }
                        else if (Directory.Exists(moved.Destination))
                        {
                            Directory.Move(moved.Destination, moved.Source);
                        }
                    }
                    catch (Exception rollbackException) when (
                        rollbackException is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                throw;
            }
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
        finally
        {
            initializationGate.Release();
        }

        SqliteConnection.ClearAllPools();
        await InitializeAsync(cancellationToken);
        return new LocalStoreRecoveryResult(recoveryId, preservedAt, preservedItemCount);
    }

    public async Task PurgeKnownDemoDataAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);

        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM accounts
            WHERE id LIKE 'demo-%'
               OR primary_address = 'reader@example.com'
               OR id IN (
                    SELECT DISTINCT account_id
                    FROM messages
                    WHERE id LIKE 'demo-%'
                       OR folder_id LIKE 'demo-%'
                       OR subject = 'Legacy Apple Mail MCP parity'
               );
            """,
            cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM messages
            WHERE id LIKE 'demo-%'
               OR account_id LIKE 'demo-%'
               OR folder_id LIKE 'demo-%'
               OR subject = 'Legacy Apple Mail MCP parity';
            """,
            cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM contacts
            WHERE id LIKE 'demo-%'
               OR email_json LIKE '%reader@example.com%';
            """,
            cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM calendar_events
            WHERE id LIKE 'demo-%'
               OR attendee_json LIKE '%reader@example.com%'
               OR organizer_email = 'reader@example.com';
            """,
            cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM operation_queue
            WHERE account_id LIKE 'demo-%';
            """,
            cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM messages_fts WHERE message_id NOT IN (SELECT id FROM messages);",
            cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM attachments_fts WHERE attachment_id NOT IN (SELECT id FROM attachments);",
            cancellationToken);
    }

    public async Task UpsertAccountAsync(
        MailAccount account,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO accounts (id, display_name, primary_address, provider_kind, is_enabled)
            VALUES ($id, $displayName, $primaryAddress, $providerKind, $isEnabled)
            ON CONFLICT(id) DO UPDATE SET
                display_name = excluded.display_name,
                primary_address = excluded.primary_address,
                provider_kind = excluded.provider_kind,
                is_enabled = excluded.is_enabled;
            """,
            cancellationToken,
            parameters:
            [
                ("$id", account.Id),
                ("$displayName", account.DisplayName),
                ("$primaryAddress", account.PrimaryAddress),
                ("$providerKind", account.ProviderKind.ToString()),
                ("$isEnabled", account.IsEnabled ? 1 : 0)
            ]);
    }

    public async Task<AccountLocalDataSummary> GetAccountLocalDataSummaryAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        async Task<long> CountAsync(string sql) =>
            await ScalarAsync<long>(
                connection,
                sql,
                cancellationToken,
                parameters: [("$accountId", accountId)]);

        return new AccountLocalDataSummary(
            AccountExists: await CountAsync("SELECT COUNT(*) FROM accounts WHERE id = $accountId;") > 0,
            FolderCount: await CountAsync("SELECT COUNT(*) FROM folders WHERE account_id = $accountId;"),
            MessageCount: await CountAsync("SELECT COUNT(*) FROM messages WHERE account_id = $accountId;"),
            AttachmentCount: await CountAsync(
                "SELECT COUNT(*) FROM attachments WHERE message_id IN (SELECT id FROM messages WHERE account_id = $accountId);"),
            AttachmentBytes: await CountAsync(
                "SELECT COALESCE(SUM(size_bytes), 0) FROM attachments WHERE message_id IN (SELECT id FROM messages WHERE account_id = $accountId);"),
            PendingOperationCount: await CountAsync(
                "SELECT COUNT(*) FROM operation_queue WHERE account_id = $accountId AND status NOT IN ('completed', 'cancelled');"),
            SyncCheckpointCount: await CountAsync(
                "SELECT COUNT(*) FROM sync_checkpoints WHERE account_id = $accountId;"),
            ContactCount: await CountAsync(
                "SELECT COUNT(*) FROM contacts WHERE source_account_id = $accountId;"),
            CalendarEventCount: await CountAsync(
                "SELECT COUNT(*) FROM calendar_events WHERE source_account_id = $accountId;"));
    }

    public async Task SetAccountEnabledAsync(
        string accountId,
        bool isEnabled,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            "UPDATE accounts SET is_enabled = $isEnabled WHERE id = $accountId;",
            cancellationToken,
            parameters:
            [
                ("$isEnabled", isEnabled ? 1 : 0),
                ("$accountId", accountId)
            ]);
    }

    public async Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateAsync(
        CancellationToken cancellationToken) =>
        await GetNotificationBadgeMailboxStateCoreAsync(null, cancellationToken);

    public async Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateAsync(
        IReadOnlyCollection<string> accountIds,
        CancellationToken cancellationToken) =>
        await GetNotificationBadgeMailboxStateCoreAsync(accountIds, cancellationToken);

    private async Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateCoreAsync(
        IReadOnlyCollection<string>? accountIds,
        CancellationToken cancellationToken)
    {
        var normalizedAccountIds = accountIds?
            .Where(accountId => !string.IsNullOrWhiteSpace(accountId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(256)
            .ToArray();
        if (accountIds is not null && normalizedAccountIds?.Length == 0)
        {
            return new NotificationBadgeMailboxState(0, 0, 0);
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await QuarantineExpiredUncertainOperationsAsync(
            connection,
            accountId: null,
            DateTimeOffset.UtcNow,
            cancellationToken);
        var accountParameterList = normalizedAccountIds is null
            ? string.Empty
            : string.Join(", ", normalizedAccountIds.Select((_, index) => $"$notificationAccount{index}"));
        var messageAccountFilter = normalizedAccountIds is null
            ? string.Empty
            : $" AND account.id IN ({accountParameterList})";
        var operationAccountFilter = normalizedAccountIds is null
            ? string.Empty
            : $" AND operation_account.id IN ({accountParameterList})";
        await using var command = CreateCommand(
            connection,
            $"""
            SELECT
                COALESCE(SUM(CASE WHEN m.is_read = 0 THEN 1 ELSE 0 END), 0) AS all_unread,
                COALESCE(SUM(CASE WHEN m.is_read = 0 AND m.is_flagged = 1 THEN 1 ELSE 0 END), 0) AS priority_unread,
                (
                    SELECT COUNT(*)
                    FROM operation_queue AS operation
                    JOIN accounts AS operation_account ON operation_account.id = operation.account_id
                    WHERE operation_account.is_enabled = 1
                      AND operation.status IN ('review_required', 'conflict')
                      {operationAccountFilter}
                ) AS operation_attention
            FROM messages AS m
            JOIN accounts AS account ON account.id = m.account_id
            JOIN folders AS folder ON folder.id = m.folder_id
            WHERE account.is_enabled = 1
              AND folder.kind NOT IN ('Junk', 'Trash')
              {messageAccountFilter};
            """);
        if (normalizedAccountIds is not null)
        {
            for (var index = 0; index < normalizedAccountIds.Length; index++)
            {
                AddParameter(command, $"$notificationAccount{index}", normalizedAccountIds[index]);
            }
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new NotificationBadgeMailboxState(0, 0, 0);
        }

        return new NotificationBadgeMailboxState(
            AllUnread: reader.GetInt64(0),
            PriorityUnread: reader.GetInt64(1),
            OperationAttention: reader.GetInt64(2));
    }

    public async Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxFromSendersAsync(
        IReadOnlyCollection<string> senderEmailAddresses,
        int limit,
        CancellationToken cancellationToken)
    {
        var normalized = senderEmailAddresses
            .Select(MailAddressIdentity.Normalize)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(256)
            .ToArray();
        if (normalized.Length == 0)
        {
            return [];
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var senderPredicates = normalized
            .Select((_, index) => $"LOWER(m.from_address) LIKE $sender{index} ESCAPE '\\'")
            .ToArray();
        await using var command = CreateCommand(
            connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id
            FROM messages AS m
            JOIN accounts AS account ON account.id = m.account_id
            JOIN folders AS folder ON folder.id = m.folder_id
            WHERE account.is_enabled = 1
              AND folder.kind = 'Inbox'
              AND m.is_read = 0
              AND ({string.Join(" OR ", senderPredicates)})
            ORDER BY m.date_utc DESC
            LIMIT $limit;
            """);
        for (var index = 0; index < normalized.Length; index++)
        {
            AddParameter(command, $"$sender{index}", LikePattern(normalized[index]));
        }

        AddParameter(command, "$limit", Math.Clamp(limit, 1, 512) * 4);
        var exactSenders = normalized.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (await ReadSummariesAsync(command, cancellationToken))
            .Where(message => exactSenders.Contains(MailAddressIdentity.Normalize(message.From)))
            .Take(Math.Clamp(limit, 1, 512))
            .ToArray();
    }

    public async Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxSecurityCandidatesAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var subjectPredicates = SecurityAttentionClassifier.SubjectSignals
            .Select((_, index) => $"LOWER(m.subject) LIKE $securitySignal{index} ESCAPE '\\'")
            .ToArray();
        await using var command = CreateCommand(
            connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id
            FROM messages AS m
            JOIN accounts AS account ON account.id = m.account_id
            JOIN folders AS folder ON folder.id = m.folder_id
            WHERE account.is_enabled = 1
              AND folder.kind = 'Inbox'
              AND m.is_read = 0
              AND (
                    {string.Join(" OR ", subjectPredicates)}
                    OR EXISTS (
                        SELECT 1
                        FROM message_labels AS message_label
                        JOIN labels AS label ON label.id = message_label.label_id
                        WHERE message_label.message_id = m.id
                          AND LOWER(label.name) IN ('security', 'account security')
                    )
              )
            ORDER BY m.date_utc DESC
            LIMIT $limit;
            """);
        for (var index = 0; index < SecurityAttentionClassifier.SubjectSignals.Count; index++)
        {
            AddParameter(
                command,
                $"$securitySignal{index}",
                LikePattern(SecurityAttentionClassifier.SubjectSignals[index].ToLowerInvariant()));
        }

        AddParameter(command, "$limit", Math.Clamp(limit, 1, 512));
        return await ReadSummariesAsync(command, cancellationToken);
    }

    public async Task PrepareAccountLocalArchiveAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var sqliteTransaction = (SqliteTransaction)transaction;
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM operation_queue WHERE account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM sync_checkpoints WHERE account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            "UPDATE accounts SET is_enabled = 0 WHERE id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var sqliteTransaction = (SqliteTransaction)transaction;
        var deletedContactCount = await ScalarAsync<long>(
            connection,
            "SELECT COUNT(*) FROM contacts WHERE source_account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            parameters: [("$accountId", accountId)]);
        var deletedCalendarEventCount = await ScalarAsync<long>(
            connection,
            "SELECT COUNT(*) FROM calendar_events WHERE source_account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            parameters: [("$accountId", accountId)]);

        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM contacts WHERE source_account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM calendar_events WHERE source_account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await transaction.CommitAsync(cancellationToken);

        return new AccountPersonalInformationDeletionResult(
            deletedContactCount,
            deletedCalendarEventCount);
    }

    public async Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var summary = await GetAccountLocalDataSummaryAsync(accountId, cancellationToken);
        if (!summary.AccountExists && summary.ContactCount == 0 && summary.CalendarEventCount == 0)
        {
            return new AccountLocalDataDeletionResult(
                false,
                0,
                0,
                0,
                0,
                0,
                0,
                0);
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var storageKeys = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = CreateCommand(
                         connection,
                         """
                         SELECT raw_mime_storage_key
                         FROM messages
                         WHERE account_id = $accountId AND raw_mime_storage_key IS NOT NULL
                         UNION
                         SELECT a.storage_key
                         FROM attachments a
                         INNER JOIN messages m ON m.id = a.message_id
                         WHERE m.account_id = $accountId;
                         """))
        {
            AddParameter(command, "$accountId", accountId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(0) && reader.GetString(0) is { Length: > 0 } storageKey)
                {
                    storageKeys.Add(storageKey);
                }
            }
        }

        var deletedBlobFiles = 0;
        foreach (var storageKey in storageKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (blobStore.DeleteStorageKey(storageKey))
            {
                deletedBlobFiles++;
            }
        }

        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var sqliteTransaction = (SqliteTransaction)transaction;
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM messages_fts WHERE message_id IN (SELECT id FROM messages WHERE account_id = $accountId);",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM attachments_fts
            WHERE attachment_id IN (
                SELECT attachment.id
                FROM attachments AS attachment
                JOIN messages AS message ON message.id = attachment.message_id
                WHERE message.account_id = $accountId
            );
            """,
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM operation_queue WHERE account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM sync_checkpoints WHERE account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM contacts WHERE source_account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM calendar_events WHERE source_account_id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM accounts WHERE id = $accountId;",
            cancellationToken,
            sqliteTransaction,
            ("$accountId", accountId));
        await transaction.CommitAsync(cancellationToken);

        return new AccountLocalDataDeletionResult(
            true,
            summary.FolderCount,
            summary.MessageCount,
            summary.AttachmentCount,
            summary.AttachmentBytes,
            summary.PendingOperationCount,
            summary.SyncCheckpointCount,
            deletedBlobFiles,
            summary.ContactCount,
            summary.CalendarEventCount);
    }

    public async Task UpsertFoldersAsync(
        IReadOnlyList<MailFolder> folders,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        foreach (var folder in folders)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT INTO folders (id, account_id, name, kind, provider_path, total_count, unread_count)
                VALUES ($id, $accountId, $name, $kind, $providerPath, $totalCount, $unreadCount)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    name = excluded.name,
                    kind = excluded.kind,
                    provider_path = excluded.provider_path,
                    total_count = excluded.total_count,
                    unread_count = excluded.unread_count;
                """,
                cancellationToken,
                (SqliteTransaction)transaction,
                ("$id", folder.Id),
                ("$accountId", folder.AccountId),
                ("$name", folder.Name),
                ("$kind", folder.Kind.ToString()),
                ("$providerPath", folder.ProviderPath),
                ("$totalCount", folder.TotalCount),
                ("$unreadCount", folder.UnreadCount));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpsertLabelsAsync(
        IReadOnlyList<MailLabel> labels,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        foreach (var label in labels)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT INTO labels (id, account_id, name, color, provider_path)
                VALUES ($id, $accountId, $name, $color, $providerPath)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    name = excluded.name,
                    color = excluded.color,
                    provider_path = excluded.provider_path;
                """,
                cancellationToken,
                (SqliteTransaction)transaction,
                ("$id", label.Id),
                ("$accountId", label.AccountId),
                ("$name", label.Name),
                ("$color", label.Color),
                ("$providerPath", label.ProviderPath));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpsertMessageLabelsAsync(
        string messageId,
        IReadOnlyList<string> labelIds,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM message_labels WHERE message_id = $messageId;",
            cancellationToken,
            (SqliteTransaction)transaction,
            ("$messageId", messageId));

        foreach (var labelId in labelIds.Distinct(StringComparer.Ordinal))
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT OR IGNORE INTO message_labels (message_id, label_id)
                VALUES ($messageId, $labelId);
                """,
                cancellationToken,
                (SqliteTransaction)transaction,
                ("$messageId", messageId),
                ("$labelId", labelId));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpsertContactsAsync(
        IReadOnlyList<Contact> contacts,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        foreach (var contact in contacts)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT INTO contacts (
                    id, display_name, email_json, organization, notes, is_favorite,
                    external_uid, photo_uri, source_account_id)
                VALUES (
                    $id, $displayName, $emailJson, $organization, $notes, $isFavorite,
                    $externalUid, $photoUri, $sourceAccountId)
                ON CONFLICT(id) DO UPDATE SET
                    display_name = excluded.display_name,
                    email_json = excluded.email_json,
                    organization = excluded.organization,
                    notes = excluded.notes,
                    is_favorite = excluded.is_favorite,
                    external_uid = excluded.external_uid,
                    photo_uri = excluded.photo_uri,
                    source_account_id = excluded.source_account_id;
                """,
                cancellationToken,
                (SqliteTransaction)transaction,
                ("$id", contact.Id),
                ("$displayName", contact.DisplayName),
                ("$emailJson", JsonSerializer.Serialize(contact.EmailAddresses)),
                ("$organization", contact.Organization),
                ("$notes", contact.Notes),
                ("$isFavorite", contact.IsFavorite ? 1 : 0),
                ("$externalUid", contact.ExternalUid),
                ("$photoUri", contact.PhotoUri),
                ("$sourceAccountId", contact.SourceAccountId));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteContactsAsync(
        IReadOnlyList<string> contactIds,
        CancellationToken cancellationToken)
    {
        if (contactIds.Count == 0)
        {
            return;
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        foreach (var contactId in contactIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                DELETE FROM contacts
                WHERE id = $id;
                """,
                cancellationToken,
                (SqliteTransaction)transaction,
                ("$id", contactId));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpsertCalendarEventsAsync(
        IReadOnlyList<CalendarEvent> events,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        foreach (var calendarEvent in events)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT INTO calendar_events (
                    id, external_uid, summary, starts_at_utc, ends_at_utc,
                    location, organizer_email, attendee_json, recurrence_rule,
                    reminder_minutes_before, time_zone_id, availability_status,
                    recurrence_parent_id, recurrence_original_starts_at_utc,
                    recurrence_exception_kind, reminder_offsets_json,
                    source_account_id)
                VALUES (
                    $id, $externalUid, $summary, $startsAt, $endsAt,
                    $location, $organizerEmail, $attendeeJson, $recurrenceRule,
                    $reminderMinutesBefore, $timeZoneId, $availabilityStatus,
                    $recurrenceParentId, $recurrenceOriginalStartsAt,
                    $recurrenceExceptionKind, $reminderOffsetsJson,
                    $sourceAccountId)
                ON CONFLICT(id) DO UPDATE SET
                    external_uid = excluded.external_uid,
                    summary = excluded.summary,
                    starts_at_utc = excluded.starts_at_utc,
                    ends_at_utc = excluded.ends_at_utc,
                    location = excluded.location,
                    organizer_email = excluded.organizer_email,
                    attendee_json = excluded.attendee_json,
                    recurrence_rule = excluded.recurrence_rule,
                    reminder_minutes_before = excluded.reminder_minutes_before,
                    time_zone_id = excluded.time_zone_id,
                    availability_status = excluded.availability_status,
                    recurrence_parent_id = excluded.recurrence_parent_id,
                    recurrence_original_starts_at_utc = excluded.recurrence_original_starts_at_utc,
                    recurrence_exception_kind = excluded.recurrence_exception_kind,
                    reminder_offsets_json = excluded.reminder_offsets_json,
                    source_account_id = excluded.source_account_id;
                """,
                cancellationToken,
                (SqliteTransaction)transaction,
                ("$id", calendarEvent.Id),
                ("$externalUid", calendarEvent.ExternalUid),
                ("$summary", calendarEvent.Summary),
                ("$startsAt", FormatInstant(calendarEvent.StartsAt)),
                ("$endsAt", FormatInstant(calendarEvent.EndsAt)),
                ("$location", calendarEvent.Location),
                ("$organizerEmail", calendarEvent.OrganizerEmail),
                ("$attendeeJson", JsonSerializer.Serialize(calendarEvent.AttendeeEmails)),
                ("$recurrenceRule", calendarEvent.RecurrenceRule),
                ("$reminderMinutesBefore", calendarEvent.ReminderMinutesBefore),
                ("$timeZoneId", calendarEvent.TimeZoneId),
                ("$availabilityStatus", calendarEvent.AvailabilityStatus),
                ("$recurrenceParentId", calendarEvent.RecurrenceParentId),
                ("$recurrenceOriginalStartsAt", calendarEvent.RecurrenceOriginalStartsAt is null
                    ? null
                    : FormatInstant(calendarEvent.RecurrenceOriginalStartsAt.Value)),
                ("$recurrenceExceptionKind", calendarEvent.RecurrenceExceptionKind),
                ("$reminderOffsetsJson", SerializeReminderOffsets(calendarEvent)),
                ("$sourceAccountId", calendarEvent.SourceAccountId));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpsertMessageSummariesAsync(
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var upsertCommand = CreateCommand(
            connection,
            """
            INSERT INTO messages (
                id, account_id, folder_id, thread_id, from_address, to_json, cc_json,
                subject, body_preview, date_utc, is_read, is_flagged, has_attachments,
                provider_message_id, raw_mime_storage_key, plain_text_body, html_body, is_body_truncated)
            VALUES (
                $id, $accountId, $folderId, $threadId, $fromAddress, $toJson, $ccJson,
                $subject, $bodyPreview, $dateUtc, $isRead, $isFlagged, $hasAttachments,
                $providerMessageId,
                NULL,
                NULL,
                NULL,
                0)
            ON CONFLICT(id) DO UPDATE SET
                account_id = excluded.account_id,
                folder_id = excluded.folder_id,
                thread_id = excluded.thread_id,
                from_address = excluded.from_address,
                to_json = excluded.to_json,
                cc_json = excluded.cc_json,
                subject = excluded.subject,
                body_preview = excluded.body_preview,
                date_utc = excluded.date_utc,
                is_read = excluded.is_read,
                is_flagged = excluded.is_flagged,
                has_attachments = excluded.has_attachments,
                provider_message_id = excluded.provider_message_id;
            """,
            (SqliteTransaction)transaction);
        var upsertParameters = CreateMessageParameters(upsertCommand);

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

        await using var rememberCommand = CreateCommand(
            connection,
            "INSERT OR IGNORE INTO tapal_bulk_message_ids (id) VALUES ($id);",
            (SqliteTransaction)transaction);
        var rememberId = AddParameter(rememberCommand, "$id", string.Empty);

        foreach (var message in messages)
        {
            BindMessageParameters(upsertParameters, message);
            upsertCommand.ExecuteNonQuery();

            rememberId.Value = message.Id;
            rememberCommand.ExecuteNonQuery();
        }

        if (options.EnableFullTextSearch)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                DELETE FROM messages_fts
                WHERE message_id IN (SELECT id FROM tapal_bulk_message_ids);

                INSERT INTO messages_fts (
                    message_id, subject, sender, recipients, body_preview, attachment_names)
                SELECT
                    m.id,
                    m.subject,
                    m.from_address,
                    m.to_json || ' ' || m.cc_json,
                    m.body_preview,
                    COALESCE((
                        SELECT group_concat(a.file_name, ' ')
                        FROM attachments a
                        WHERE a.message_id = m.id
                    ), '')
                FROM messages m
                JOIN tapal_bulk_message_ids b ON b.id = m.id;

                DELETE FROM attachments_fts
                WHERE attachment_id IN (
                    SELECT attachment.id
                    FROM attachments AS attachment
                    JOIN tapal_bulk_message_ids AS bulk_message ON bulk_message.id = attachment.message_id
                );

                INSERT INTO attachments_fts (
                    attachment_id, file_name, content_type, message_subject, sender)
                SELECT
                    attachment.id,
                    attachment.file_name,
                    attachment.content_type,
                    message.subject,
                    message.from_address
                FROM attachments AS attachment
                JOIN messages AS message ON message.id = attachment.message_id
                JOIN tapal_bulk_message_ids AS bulk_message ON bulk_message.id = message.id;
                """,
                cancellationToken,
                (SqliteTransaction)transaction);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpsertMessageAsync(
        MailMessage message,
        string rawMimeStorageKey,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await UpsertMessageSummaryAsync(connection, (SqliteTransaction)transaction, message.Summary, cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE messages
            SET raw_mime_storage_key = $rawMimeStorageKey,
                plain_text_body = $plainTextBody,
                html_body = $htmlBody,
                is_body_truncated = $isBodyTruncated
            WHERE id = $id;
            """,
            cancellationToken,
            (SqliteTransaction)transaction,
            ("$id", message.Summary.Id),
            ("$rawMimeStorageKey", rawMimeStorageKey),
            ("$plainTextBody", message.PlainTextBody),
            ("$htmlBody", message.HtmlBody),
            ("$isBodyTruncated", message.IsBodyTruncated ? 1 : 0));

        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM mime_parts WHERE message_id = $messageId;",
            cancellationToken,
            (SqliteTransaction)transaction,
            ("$messageId", message.Summary.Id));
        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM attachments_fts
            WHERE attachment_id IN (
                SELECT id FROM attachments WHERE message_id = $messageId
            );
            """,
            cancellationToken,
            (SqliteTransaction)transaction,
            ("$messageId", message.Summary.Id));
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM attachments WHERE message_id = $messageId;",
            cancellationToken,
            (SqliteTransaction)transaction,
            ("$messageId", message.Summary.Id));

        foreach (var part in message.Parts)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT INTO mime_parts (message_id, content_type, file_name, size_bytes, storage_key)
                VALUES ($messageId, $contentType, $fileName, $sizeBytes, $storageKey);
                """,
                cancellationToken,
                (SqliteTransaction)transaction,
                ("$messageId", message.Summary.Id),
                ("$contentType", part.ContentType),
                ("$fileName", part.FileName),
                ("$sizeBytes", part.SizeBytes),
                ("$storageKey", part.StorageKey));
        }

        foreach (var attachment in message.Attachments)
        {
            await InsertAttachmentAsync(connection, (SqliteTransaction)transaction, message.Summary.Id, attachment, cancellationToken);
        }

        await RefreshFtsAsync(
            connection,
            (SqliteTransaction)transaction,
            message.Summary,
            message.Attachments.Select(attachment => attachment.FileName).ToArray(),
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ReplaceCleaningSearchCandidatesAsync(
        IReadOnlyCollection<string> messageIds,
        DateTimeOffset generatedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM cleaning_search_candidates;",
            cancellationToken,
            (SqliteTransaction)transaction);

        const int insertBatchSize = 5_000;
        var normalizedIds = messageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        for (var offset = 0; offset < normalizedIds.Length; offset += insertBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(insertBatchSize, normalizedIds.Length - offset);
            var batch = normalizedIds.AsSpan(offset, count).ToArray();
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT OR IGNORE INTO cleaning_search_candidates (message_id, generated_at_utc)
                SELECT message.id, $generatedAtUtc
                FROM messages AS message
                JOIN json_each($messageIds) AS candidate
                  ON CAST(candidate.value AS TEXT) = message.id;
                """,
                cancellationToken,
                (SqliteTransaction)transaction,
                ("$generatedAtUtc", FormatInstant(generatedAtUtc)),
                ("$messageIds", JsonSerializer.Serialize(batch)));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SaveRawMimeAsync(
        string messageId,
        Stream rawMime,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        var storageKey = await blobStore.SaveRawMimeAsync(messageId, rawMime, cancellationToken);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            "UPDATE messages SET raw_mime_storage_key = $storageKey WHERE id = $messageId;",
            cancellationToken,
            parameters:
            [
                ("$messageId", messageId),
                ("$storageKey", storageKey)
            ]);
    }

    public async Task<string?> ReadRawMimeAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            "SELECT raw_mime_storage_key FROM messages WHERE id = $messageId;");
        AddParameter(command, "$messageId", messageId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is not string storageKey || string.IsNullOrWhiteSpace(storageKey))
        {
            return null;
        }

        var bytes = await blobStore.ReadBytesAsync(storageKey, cancellationToken);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async Task<string?> ResolveLocalImportMessageIdAsync(
        string canonicalId,
        IReadOnlyList<string> legacyCandidateIds,
        string accountId,
        string folderId,
        string contentFingerprint,
        DateTimeOffset verifiedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalId);
        ArgumentNullException.ThrowIfNull(legacyCandidateIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentFingerprint);

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        if (await MessageExistsAsync(connection, canonicalId, cancellationToken))
        {
            return canonicalId;
        }

        var durableLegacyId = await ReadLocalImportLegacyAliasAsync(
            connection,
            canonicalId,
            accountId,
            folderId,
            contentFingerprint,
            cancellationToken);
        var candidates = new[] { durableLegacyId }
            .Concat(legacyCandidateIds)
            .Where(candidate =>
                !string.IsNullOrWhiteSpace(candidate) &&
                !string.Equals(candidate, canonicalId, StringComparison.Ordinal))
            .Select(candidate => candidate!)
            .Distinct(StringComparer.Ordinal)
            .Take(LocalImportLegacyMessageIds.MaximumCandidateCount)
            .ToArray();

        foreach (var legacyId in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await LegacyImportMessageMatchesAsync(
                    connection,
                    legacyId,
                    accountId,
                    folderId,
                    contentFingerprint,
                    cancellationToken))
            {
                continue;
            }

            if (await MessageExistsAsync(connection, canonicalId, cancellationToken))
            {
                return canonicalId;
            }

            if (await RecordLocalImportLegacyAliasAsync(
                    connection,
                    canonicalId,
                    legacyId,
                    accountId,
                    folderId,
                    contentFingerprint,
                    verifiedAtUtc,
                    cancellationToken))
            {
                return legacyId;
            }
        }

        return null;
    }

    private static async Task<bool> MessageExistsAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            "SELECT 1 FROM messages WHERE id = $messageId LIMIT 1;");
        AddParameter(command, "$messageId", messageId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<string?> ReadLocalImportLegacyAliasAsync(
        SqliteConnection connection,
        string canonicalId,
        string accountId,
        string folderId,
        string contentFingerprint,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            """
            SELECT legacy_id
            FROM local_import_legacy_aliases
            WHERE item_kind = $itemKind
              AND canonical_id = $canonicalId
              AND account_id = $accountId
              AND folder_id = $folderId
              AND content_fingerprint = $contentFingerprint;
            """);
        AddParameter(command, "$itemKind", LocalImportOwnedItemKind.Message.ToString());
        AddParameter(command, "$canonicalId", canonicalId);
        AddParameter(command, "$accountId", accountId);
        AddParameter(command, "$folderId", folderId);
        AddParameter(command, "$contentFingerprint", contentFingerprint);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private async Task<bool> LegacyImportMessageMatchesAsync(
        SqliteConnection connection,
        string legacyId,
        string accountId,
        string folderId,
        string contentFingerprint,
        CancellationToken cancellationToken)
    {
        string? storageKey;
        await using (var command = CreateCommand(
                         connection,
                         """
                         SELECT raw_mime_storage_key
                         FROM messages
                         WHERE id = $legacyId
                           AND account_id = $accountId
                           AND folder_id = $folderId;
                         """))
        {
            AddParameter(command, "$legacyId", legacyId);
            AddParameter(command, "$accountId", accountId);
            AddParameter(command, "$folderId", folderId);
            storageKey = await command.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (string.IsNullOrWhiteSpace(storageKey))
        {
            return false;
        }

        var bytes = await blobStore.ReadBytesAsync(storageKey, cancellationToken);
        if (bytes is null)
        {
            return false;
        }

        try
        {
            var raw = Encoding.UTF8.GetString(bytes);
            return string.Equals(
                LocalImportFingerprint.ForMessageRaw(raw),
                contentFingerprint,
                StringComparison.Ordinal);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static async Task<bool> RecordLocalImportLegacyAliasAsync(
        SqliteConnection connection,
        string canonicalId,
        string legacyId,
        string accountId,
        string folderId,
        string contentFingerprint,
        DateTimeOffset verifiedAtUtc,
        CancellationToken cancellationToken)
    {
        var timestamp = FormatInstant(verifiedAtUtc);
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT OR IGNORE INTO local_import_legacy_aliases (
                item_kind, canonical_id, legacy_id, account_id, folder_id,
                content_fingerprint, migrated_at_utc, last_verified_at_utc)
            VALUES (
                $itemKind, $canonicalId, $legacyId, $accountId, $folderId,
                $contentFingerprint, $migratedAtUtc, $lastVerifiedAtUtc);
            """,
            cancellationToken,
            parameters:
            [
                ("$itemKind", LocalImportOwnedItemKind.Message.ToString()),
                ("$canonicalId", canonicalId),
                ("$legacyId", legacyId),
                ("$accountId", accountId),
                ("$folderId", folderId),
                ("$contentFingerprint", contentFingerprint),
                ("$migratedAtUtc", timestamp),
                ("$lastVerifiedAtUtc", timestamp)
            ]);
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE local_import_legacy_aliases
            SET last_verified_at_utc = $lastVerifiedAtUtc
            WHERE item_kind = $itemKind
              AND canonical_id = $canonicalId
              AND legacy_id = $legacyId
              AND account_id = $accountId
              AND folder_id = $folderId
              AND content_fingerprint = $contentFingerprint;
            """,
            cancellationToken,
            parameters:
            [
                ("$lastVerifiedAtUtc", timestamp),
                ("$itemKind", LocalImportOwnedItemKind.Message.ToString()),
                ("$canonicalId", canonicalId),
                ("$legacyId", legacyId),
                ("$accountId", accountId),
                ("$folderId", folderId),
                ("$contentFingerprint", contentFingerprint)
            ]);

        return string.Equals(
            await ReadLocalImportLegacyAliasAsync(
                connection,
                canonicalId,
                accountId,
                folderId,
                contentFingerprint,
                cancellationToken),
            legacyId,
            StringComparison.Ordinal);
    }

    public async Task RecordLocalImportOwnershipAsync(
        string runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState state,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(localId);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentFingerprint);
        if (state is not (LocalImportOwnedItemState.Planned or LocalImportOwnedItemState.Committed))
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "Only planned or committed ownership can be recorded.");
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var timestamp = FormatInstant(recordedAtUtc);
        if (state == LocalImportOwnedItemState.Planned)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT OR IGNORE INTO local_import_owned_items (
                    run_fingerprint, item_kind, local_id, content_fingerprint,
                    state, recorded_at_utc, updated_at_utc)
                VALUES (
                    $runFingerprint, $itemKind, $localId, $contentFingerprint,
                    $state, $recordedAtUtc, $updatedAtUtc);
                """,
                cancellationToken,
                parameters:
                [
                    ("$runFingerprint", runFingerprint),
                    ("$itemKind", kind.ToString()),
                    ("$localId", localId),
                    ("$contentFingerprint", contentFingerprint),
                    ("$state", state.ToString()),
                    ("$recordedAtUtc", timestamp),
                    ("$updatedAtUtc", timestamp)
                ]);
            return;
        }

        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE local_import_owned_items
            SET state = $committedState,
                updated_at_utc = $updatedAtUtc
            WHERE run_fingerprint = $runFingerprint
              AND item_kind = $itemKind
              AND local_id = $localId
              AND content_fingerprint = $contentFingerprint
              AND state = $plannedState;
            """,
            cancellationToken,
            parameters:
            [
                ("$committedState", LocalImportOwnedItemState.Committed.ToString()),
                ("$updatedAtUtc", timestamp),
                ("$runFingerprint", runFingerprint),
                ("$itemKind", kind.ToString()),
                ("$localId", localId),
                ("$contentFingerprint", contentFingerprint),
                ("$plannedState", LocalImportOwnedItemState.Planned.ToString())
            ]);
    }

    public async Task<IReadOnlyList<LocalImportOwnedItem>> ListLocalImportOwnedItemsAsync(
        string runFingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT run_fingerprint, item_kind, local_id, content_fingerprint,
                   state, recorded_at_utc, updated_at_utc
            FROM local_import_owned_items
            WHERE run_fingerprint = $runFingerprint
            ORDER BY item_kind, local_id;
            """);
        AddParameter(command, "$runFingerprint", runFingerprint);
        var items = new List<LocalImportOwnedItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!Enum.TryParse<LocalImportOwnedItemKind>(reader.GetString(1), out var kind) ||
                !Enum.TryParse<LocalImportOwnedItemState>(reader.GetString(4), out var state))
            {
                continue;
            }

            items.Add(new LocalImportOwnedItem(
                reader.GetString(0),
                kind,
                reader.GetString(2),
                reader.GetString(3),
                state,
                ParseInstant(reader.GetString(5)),
                ParseInstant(reader.GetString(6))));
        }

        return items;
    }

    public async Task<IReadOnlyList<LocalImportOwnershipSummary>> ListLocalImportOwnershipSummariesAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT run_fingerprint,
                   SUM(CASE WHEN state = $planned THEN 1 ELSE 0 END),
                   SUM(CASE WHEN state = $committed THEN 1 ELSE 0 END),
                   SUM(CASE WHEN state = $rolledBack THEN 1 ELSE 0 END),
                   SUM(CASE WHEN state = $preserved THEN 1 ELSE 0 END),
                   MAX(updated_at_utc)
            FROM local_import_owned_items
            GROUP BY run_fingerprint
            ORDER BY MAX(updated_at_utc) DESC
            LIMIT $limit;
            """);
        AddParameter(command, "$planned", LocalImportOwnedItemState.Planned.ToString());
        AddParameter(command, "$committed", LocalImportOwnedItemState.Committed.ToString());
        AddParameter(command, "$rolledBack", LocalImportOwnedItemState.RolledBack.ToString());
        AddParameter(command, "$preserved", LocalImportOwnedItemState.Preserved.ToString());
        AddParameter(command, "$limit", Math.Clamp(limit, 1, 256));
        var summaries = new List<LocalImportOwnershipSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            summaries.Add(new LocalImportOwnershipSummary(
                reader.GetString(0),
                Convert.ToInt32(reader.GetInt64(1), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetInt64(2), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetInt64(3), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetInt64(4), CultureInfo.InvariantCulture),
                ParseInstant(reader.GetString(5))));
        }

        return summaries;
    }

    public async Task<bool> SetLocalImportOwnedItemStateAsync(
        string runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState expectedState,
        LocalImportOwnedItemState newState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE local_import_owned_items
            SET state = $newState,
                updated_at_utc = $updatedAtUtc
            WHERE run_fingerprint = $runFingerprint
              AND item_kind = $itemKind
              AND local_id = $localId
              AND content_fingerprint = $contentFingerprint
              AND state = $expectedState;
            """,
            cancellationToken,
            parameters:
            [
                ("$newState", newState.ToString()),
                ("$updatedAtUtc", FormatInstant(updatedAtUtc)),
                ("$runFingerprint", runFingerprint),
                ("$itemKind", kind.ToString()),
                ("$localId", localId),
                ("$contentFingerprint", contentFingerprint),
                ("$expectedState", expectedState.ToString())
            ]);
        return await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken) > 0;
    }

    public async Task<int> DeleteMessagesAsync(
        IReadOnlyList<string> messageIds,
        CancellationToken cancellationToken)
    {
        var normalizedIds = messageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (normalizedIds.Length == 0)
        {
            return 0;
        }

        await InitializeAsync(cancellationToken);
        var deleted = 0;
        const int batchSize = 2_000;
        for (var offset = 0; offset < normalizedIds.Length; offset += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = normalizedIds.AsSpan(offset, Math.Min(batchSize, normalizedIds.Length - offset)).ToArray();
            var serializedIds = JsonSerializer.Serialize(batch);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            var storageKeys = new HashSet<string>(StringComparer.Ordinal);
            await using (var command = CreateCommand(
                             connection,
                             """
                             SELECT raw_mime_storage_key
                             FROM messages
                             WHERE id IN (SELECT CAST(value AS TEXT) FROM json_each($messageIds))
                               AND raw_mime_storage_key IS NOT NULL
                             UNION
                             SELECT attachment.storage_key
                             FROM attachments AS attachment
                             WHERE attachment.message_id IN (
                                 SELECT CAST(value AS TEXT) FROM json_each($messageIds));
                             """))
            {
                AddParameter(command, "$messageIds", serializedIds);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (!reader.IsDBNull(0) && reader.GetString(0) is { Length: > 0 } storageKey)
                    {
                        storageKeys.Add(storageKey);
                    }
                }
            }

            foreach (var storageKey in storageKeys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                blobStore.DeleteStorageKey(storageKey);
            }

            await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var sqliteTransaction = (SqliteTransaction)transaction;
            await ExecuteNonQueryAsync(
                connection,
                "DELETE FROM messages_fts WHERE message_id IN (SELECT CAST(value AS TEXT) FROM json_each($messageIds));",
                cancellationToken,
                sqliteTransaction,
                ("$messageIds", serializedIds));
            await ExecuteNonQueryAsync(
                connection,
                "DELETE FROM attachments_fts WHERE attachment_id IN (SELECT id FROM attachments WHERE message_id IN (SELECT CAST(value AS TEXT) FROM json_each($messageIds)));",
                cancellationToken,
                sqliteTransaction,
                ("$messageIds", serializedIds));
            await ExecuteNonQueryAsync(
                connection,
                "DELETE FROM operation_queue WHERE message_id IN (SELECT CAST(value AS TEXT) FROM json_each($messageIds));",
                cancellationToken,
                sqliteTransaction,
                ("$messageIds", serializedIds));
            await ExecuteNonQueryAsync(
                connection,
                "DELETE FROM messages WHERE id IN (SELECT CAST(value AS TEXT) FROM json_each($messageIds));",
                cancellationToken,
                sqliteTransaction,
                ("$messageIds", serializedIds));
            deleted += Convert.ToInt32(
                await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, sqliteTransaction),
                CultureInfo.InvariantCulture);
            await transaction.CommitAsync(cancellationToken);
        }

        return deleted;
    }

    public async Task<AttachmentMetadata> SaveAttachmentAsync(
        string messageId,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        var attachment = await blobStore.SaveAttachmentAsync(messageId, fileName, contentType, content, cancellationToken);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await InsertAttachmentAsync(connection, (SqliteTransaction)transaction, messageId, attachment, cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            "UPDATE messages SET has_attachments = 1 WHERE id = $messageId;",
            cancellationToken,
            (SqliteTransaction)transaction,
            ("$messageId", messageId));

        var summary = await ReadSummaryAsync(connection, messageId, cancellationToken, (SqliteTransaction)transaction);
        if (summary is not null)
        {
            var attachmentNames = await ReadAttachmentNamesAsync(connection, messageId, cancellationToken, (SqliteTransaction)transaction);
            await RefreshFtsAsync(connection, (SqliteTransaction)transaction, summary, attachmentNames, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return attachment;
    }

    public async Task<byte[]?> ReadAttachmentAsync(
        string attachmentId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            "SELECT storage_key, content_hash FROM attachments WHERE id = $attachmentId;");
        AddParameter(command, "$attachmentId", attachmentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) ||
            reader.IsDBNull(0) ||
            reader.IsDBNull(1))
        {
            return null;
        }

        var storageKey = reader.GetString(0);
        var contentHash = reader.GetString(1);
        var bytes = await blobStore.ReadBytesAsync(storageKey, cancellationToken);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            var expectedHash = Convert.FromHexString(contentHash);
            var actualHash = SHA256.HashData(bytes);
            return expectedHash.Length == actualHash.Length &&
                   CryptographicOperations.FixedTimeEquals(expectedHash, actualHash)
                ? bytes
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public async Task<PageResult<AttachmentMemoryItem>> SearchAttachmentsAsync(
        AttachmentMemoryQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (page.Offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(page), "Attachment page offset cannot be negative.");
        }

        var limit = Math.Clamp(page.Limit, 1, 200);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var (fromClause, whereClause, parameters) = BuildAttachmentMemorySql(query, options.EnableFullTextSearch);

        await using var countCommand = CreateCommand(
            connection,
            $"SELECT COUNT(*) {fromClause} {whereClause};");
        foreach (var parameter in parameters)
        {
            AddParameter(countCommand, parameter.Name, parameter.Value);
        }

        var total = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);

        await using var command = CreateCommand(
            connection,
            $"""
            SELECT attachment.id,
                   attachment.file_name,
                   attachment.content_type,
                   attachment.size_bytes,
                   attachment.content_hash,
                   attachment.storage_key,
                   message.id,
                   account.id,
                   account.display_name,
                   account.primary_address,
                   account.is_enabled,
                   message.subject,
                   message.from_address,
                   message.date_utc,
                   (
                       SELECT COUNT(*)
                       FROM attachments AS matching_attachment
                       WHERE matching_attachment.content_hash = attachment.content_hash
                   ) AS matching_content_count
            {fromClause}
            {whereClause}
            ORDER BY message.date_utc DESC, attachment.file_name COLLATE NOCASE, attachment.id
            LIMIT $limit OFFSET $offset;
            """);
        foreach (var parameter in parameters)
        {
            AddParameter(command, parameter.Name, parameter.Value);
        }

        AddParameter(command, "$limit", limit);
        AddParameter(command, "$offset", page.Offset);

        var items = new List<AttachmentMemoryItem>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var attachment = new AttachmentMetadata(
                Id: reader.GetString(0),
                FileName: reader.GetString(1),
                ContentType: reader.GetString(2),
                SizeBytes: reader.GetInt64(3),
                ContentHash: reader.GetString(4),
                StorageKey: reader.GetString(5));
            items.Add(new AttachmentMemoryItem(
                attachment,
                MessageId: reader.GetString(6),
                AccountId: reader.GetString(7),
                AccountDisplayName: reader.GetString(8),
                AccountAddress: reader.GetString(9),
                IsAccountEnabled: reader.GetInt64(10) != 0,
                MessageSubject: reader.GetString(11),
                Sender: reader.GetString(12),
                MessageDate: ParseInstant(reader.GetString(13)),
                MatchingContentCount: checked((int)reader.GetInt64(14)),
                IsAvailableLocally: File.Exists(blobStore.ResolveStorageKey(attachment.StorageKey))));
        }

        return new PageResult<AttachmentMemoryItem>(
            items,
            page.Offset,
            limit,
            total,
            page.Offset + items.Count < total);
    }

    public Task<QueuedMailOperation> QueueOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken) =>
        EnqueueOperationAsync(operation, cancellationToken);

    public async Task UpdateMessageStateAsync(
        string messageId,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken)
    {
        if (isRead is null && isFlagged is null)
        {
            return;
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var assignments = new List<string>();
        var parameters = new List<(string Name, object? Value)>
        {
            ("$messageId", messageId)
        };

        if (isRead is not null)
        {
            assignments.Add("is_read = $isRead");
            parameters.Add(("$isRead", isRead.Value ? 1 : 0));
        }

        if (isFlagged is not null)
        {
            assignments.Add("is_flagged = $isFlagged");
            parameters.Add(("$isFlagged", isFlagged.Value ? 1 : 0));
        }

        await ExecuteNonQueryAsync(
            connection,
            $"UPDATE messages SET {string.Join(", ", assignments)} WHERE id = $messageId;",
            cancellationToken,
            parameters: parameters.ToArray());

        var accountId = await TryReadMessageAccountIdAsync(connection, messageId, cancellationToken);
        if (accountId is not null && isRead is not null)
        {
            await RecalculateFolderCountsAsync(connection, accountId, cancellationToken);
        }
    }

    public async Task MoveMessageToFolderAsync(
        string messageId,
        string folderId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var accountId = await TryReadMessageAccountIdAsync(connection, messageId, cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            "UPDATE messages SET folder_id = $folderId WHERE id = $messageId;",
            cancellationToken,
            parameters:
            [
                ("$messageId", messageId),
                ("$folderId", folderId)
            ]);

        if (accountId is not null)
        {
            await RecalculateFolderCountsAsync(connection, accountId, cancellationToken);
        }
    }

    public async Task<QueuedMailOperation> EnqueueOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO operation_queue (
                id, kind, account_id, message_id, created_at_utc, payload,
                attempt_count, last_attempt_at_utc, last_error, available_at_utc, status)
            VALUES (
                $id, $kind, $accountId, $messageId, $createdAt, $payload,
                $attemptCount, $lastAttemptAt, $lastError, $availableAt, 'pending')
            ON CONFLICT(id) DO UPDATE SET
                payload = excluded.payload,
                attempt_count = excluded.attempt_count,
                last_attempt_at_utc = excluded.last_attempt_at_utc,
                last_error = excluded.last_error,
                available_at_utc = excluded.available_at_utc,
                lease_owner = NULL,
                lease_expires_at_utc = NULL,
                status = excluded.status;
            """,
            cancellationToken,
            parameters:
            [
                ("$id", operation.Id),
                ("$kind", operation.Kind.ToString()),
                ("$accountId", operation.AccountId),
                ("$messageId", operation.MessageId),
                ("$createdAt", FormatInstant(operation.CreatedAt)),
                ("$payload", operation.SerializedPayload),
                ("$attemptCount", operation.AttemptCount),
                ("$lastAttemptAt", operation.LastAttemptAt is null ? null : FormatInstant(operation.LastAttemptAt.Value)),
                ("$lastError", operation.LastError),
                ("$availableAt", operation.AvailableAt is null ? null : FormatInstant(operation.AvailableAt.Value))
            ]);

        return operation;
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> GetPendingOperationsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await QuarantineExpiredUncertainOperationsAsync(connection, accountId: null, now, cancellationToken);
        await RecoverExpiredIdempotentOperationsAsync(connection, accountId: null, now, cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, kind, account_id, message_id, created_at_utc, payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc, 0 AS requires_review, 0 AS has_conflict,
                   0 AS is_paused
            FROM operation_queue
            WHERE status = 'pending'
              AND (available_at_utc IS NULL OR available_at_utc <= $now)
            ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC
            LIMIT $limit;
            """);
        AddParameter(command, "$limit", Math.Max(1, limit));
        AddParameter(command, "$now", FormatInstant(now));

        var operations = new List<QueuedMailOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            operations.Add(ReadQueuedOperation(reader));
        }

        return operations;
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsAsync(
        string accountId,
        int limit,
        string leaseOwner,
        DateTimeOffset claimedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        if (leaseExpiresAt <= claimedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(leaseExpiresAt),
                "The replay lease must expire after it is claimed.");
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await QuarantineExpiredUncertainOperationsAsync(connection, accountId, claimedAt, cancellationToken);
        await RecoverExpiredIdempotentOperationsAsync(connection, accountId, claimedAt, cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'processing',
                lease_owner = $leaseOwner,
                lease_expires_at_utc = $leaseExpiresAt,
                last_attempt_at_utc = $claimedAt
            WHERE id IN (
                SELECT id
                FROM operation_queue
                WHERE account_id = $accountId
                  AND status = 'pending'
                  AND (available_at_utc IS NULL OR available_at_utc <= $claimedAt)
                ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC
                LIMIT $limit
            )
            RETURNING id, kind, account_id, message_id, created_at_utc, payload,
                      attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                      lease_expires_at_utc, 0 AS requires_review, 0 AS has_conflict,
                      0 AS is_paused;
            """);
        AddParameter(command, "$accountId", accountId);
        AddParameter(command, "$limit", Math.Max(1, limit));
        AddParameter(command, "$leaseOwner", leaseOwner);
        AddParameter(command, "$claimedAt", FormatInstant(claimedAt));
        AddParameter(command, "$leaseExpiresAt", FormatInstant(leaseExpiresAt));

        var operations = new List<QueuedMailOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            operations.Add(ReadQueuedOperation(reader));
        }

        return operations
            .OrderBy(operation => operation.AvailableAt ?? operation.CreatedAt)
            .ThenBy(operation => operation.CreatedAt)
            .ToArray();
    }

    public async Task<bool> RenewClaimedOperationLeaseAsync(
        string operationId,
        string leaseOwner,
        DateTimeOffset renewedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        if (leaseExpiresAt <= renewedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(leaseExpiresAt),
                "The renewed replay lease must expire after its renewal time.");
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET lease_expires_at_utc = $leaseExpiresAt
            WHERE id = $id
              AND status = 'processing'
              AND lease_owner = $leaseOwner
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc > $renewedAt;
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$leaseOwner", leaseOwner);
        AddParameter(command, "$renewedAt", FormatInstant(renewedAt));
        AddParameter(command, "$leaseExpiresAt", FormatInstant(leaseExpiresAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ListQueuedOperationsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await QuarantineExpiredUncertainOperationsAsync(
            connection,
            accountId: null,
            DateTimeOffset.UtcNow,
            cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, kind, account_id, message_id, created_at_utc, payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc,
                   CASE WHEN status = 'review_required' THEN 1 ELSE 0 END AS requires_review,
                   CASE WHEN status = 'conflict' THEN 1 ELSE 0 END AS has_conflict,
                   CASE WHEN status = 'paused' THEN 1 ELSE 0 END AS is_paused
            FROM operation_queue
            WHERE status IN ('pending', 'paused', 'processing', 'review_required', 'conflict')
            ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC
            LIMIT $limit;
            """);
        AddParameter(command, "$limit", Math.Max(1, limit));

        var operations = new List<QueuedMailOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            operations.Add(ReadQueuedOperation(reader));
        }

        return operations;
    }

    public async Task<QueuedMailOperation?> GetLatestUndoableSendAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, kind, account_id, message_id, created_at_utc, payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc, 0 AS requires_review, 0 AS has_conflict,
                   0 AS is_paused
            FROM operation_queue
            WHERE status = 'pending'
              AND kind = $kind
              AND attempt_count = 0
              AND last_attempt_at_utc IS NULL
              AND lease_owner IS NULL
              AND lease_expires_at_utc IS NULL
              AND available_at_utc > $now
            ORDER BY created_at_utc DESC
            LIMIT 1;
            """);
        AddParameter(command, "$kind", MessageOperationKind.Send.ToString());
        AddParameter(command, "$now", FormatInstant(now));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadQueuedOperation(reader)
            : null;
    }

    public async Task<int> CountOperationConflictsAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ScalarAsync<int>(
            connection,
            "SELECT COUNT(*) FROM operation_queue WHERE account_id = $accountId AND status = 'conflict';",
            cancellationToken,
            parameters: [("$accountId", accountId)]);
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ListOutgoingOperationsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await QuarantineExpiredUncertainOperationsAsync(
            connection,
            accountId: null,
            DateTimeOffset.UtcNow,
            cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, kind, account_id, message_id, created_at_utc, payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc,
                   CASE WHEN status = 'review_required' THEN 1 ELSE 0 END AS requires_review,
                   CASE WHEN status = 'conflict' THEN 1 ELSE 0 END AS has_conflict,
                   0 AS is_paused
            FROM operation_queue
            WHERE status IN ('pending', 'processing', 'review_required', 'conflict')
              AND kind IN ('Send', 'SaveDraft')
            ORDER BY CASE WHEN status IN ('review_required', 'conflict') THEN 0 ELSE 1 END,
                     COALESCE(available_at_utc, created_at_utc) ASC,
                     created_at_utc ASC
            LIMIT $limit;
            """);
        AddParameter(command, "$limit", Math.Max(1, limit));

        var operations = new List<QueuedMailOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            operations.Add(ReadQueuedOperation(reader));
        }

        return operations;
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ReadQueuedOperationsAsync(
        IReadOnlyCollection<string> operationIds,
        CancellationToken cancellationToken)
    {
        var ids = operationIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await QuarantineExpiredUncertainOperationsAsync(
            connection,
            accountId: null,
            DateTimeOffset.UtcNow,
            cancellationToken);
        var operations = new List<QueuedMailOperation>();
        foreach (var chunk in ids.Chunk(500))
        {
            var parameterNames = chunk
                .Select((_, index) => $"$id{index}")
                .ToArray();
            await using var command = CreateCommand(
                connection,
                $"""
                SELECT id, kind, account_id, message_id, created_at_utc, payload,
                       attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                       lease_expires_at_utc,
                       CASE WHEN status = 'review_required' THEN 1 ELSE 0 END AS requires_review,
                       CASE WHEN status = 'conflict' THEN 1 ELSE 0 END AS has_conflict,
                       CASE WHEN status = 'paused' THEN 1 ELSE 0 END AS is_paused
                FROM operation_queue
                WHERE status IN ('pending', 'paused', 'processing', 'review_required', 'conflict')
                  AND id IN ({string.Join(", ", parameterNames)})
                ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC;
                """);
            for (var index = 0; index < chunk.Length; index++)
            {
                AddParameter(command, parameterNames[index], chunk[index]);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                operations.Add(ReadQueuedOperation(reader));
            }
        }

        return operations
            .OrderBy(operation => operation.AvailableAt ?? operation.CreatedAt)
            .ThenBy(operation => operation.CreatedAt)
            .ToArray();
    }

    public async Task<IReadOnlyList<QueuedMailOperation>> ListReviewRequiredOperationsAsync(
        string accountId,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await QuarantineExpiredUncertainOperationsAsync(
            connection,
            accountId,
            DateTimeOffset.UtcNow,
            cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, kind, account_id, message_id, created_at_utc, payload,
                   attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                   lease_expires_at_utc, 1 AS requires_review, 0 AS has_conflict,
                   0 AS is_paused
            FROM operation_queue
            WHERE account_id = $accountId
              AND status = 'review_required'
            ORDER BY created_at_utc ASC
            LIMIT $limit;
            """);
        AddParameter(command, "$accountId", accountId);
        AddParameter(command, "$limit", Math.Max(1, limit));

        var operations = new List<QueuedMailOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            operations.Add(ReadQueuedOperation(reader));
        }

        return operations;
    }

    public async Task MarkOperationCompletedAsync(
        string operationId,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE operation_queue
            SET status = 'completed',
                last_attempt_at_utc = $completedAt,
                last_error = NULL,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id;
            """,
            cancellationToken,
            parameters:
            [
                ("$id", operationId),
                ("$completedAt", FormatInstant(completedAt))
            ]);
    }

    public async Task<bool> MarkClaimedOperationCompletedAsync(
        string operationId,
        string leaseOwner,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'completed',
                last_attempt_at_utc = $completedAt,
                last_error = NULL,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status = 'processing'
              AND lease_owner = $leaseOwner
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc > $completedAt;
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$leaseOwner", leaseOwner);
        AddParameter(command, "$completedAt", FormatInstant(completedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task MarkOperationFailedAsync(
        QueuedMailOperation operation,
        string error,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken)
    {
        var nextAttemptAt = attemptedAt + ResolveRetryDelay(operation.AttemptCount + 1, error);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE operation_queue
            SET status = 'pending',
                attempt_count = $attemptCount,
                last_attempt_at_utc = $attemptedAt,
                last_error = $lastError,
                available_at_utc = $availableAt,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id;
            """,
            cancellationToken,
            parameters:
            [
                ("$id", operation.Id),
                ("$attemptCount", operation.AttemptCount + 1),
                ("$attemptedAt", FormatInstant(attemptedAt)),
                ("$lastError", error),
                ("$availableAt", FormatInstant(nextAttemptAt))
            ]);
    }

    public async Task<bool> MarkClaimedOperationFailedAsync(
        QueuedMailOperation operation,
        string leaseOwner,
        string error,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        var nextAttemptAt = attemptedAt + ResolveRetryDelay(operation.AttemptCount + 1, error);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'pending',
                attempt_count = $attemptCount,
                last_attempt_at_utc = $attemptedAt,
                last_error = $lastError,
                available_at_utc = $availableAt,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status = 'processing'
              AND lease_owner = $leaseOwner
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc > $attemptedAt;
            """);
        AddParameter(command, "$id", operation.Id);
        AddParameter(command, "$leaseOwner", leaseOwner);
        AddParameter(command, "$attemptCount", operation.AttemptCount + 1);
        AddParameter(command, "$attemptedAt", FormatInstant(attemptedAt));
        AddParameter(command, "$lastError", error);
        AddParameter(command, "$availableAt", FormatInstant(nextAttemptAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> MarkClaimedOperationRequiresReviewAsync(
        string operationId,
        string leaseOwner,
        string reason,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'review_required',
                last_attempt_at_utc = COALESCE(last_attempt_at_utc, $detectedAt),
                last_error = $reason,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status = 'processing'
              AND lease_owner = $leaseOwner;
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$leaseOwner", leaseOwner);
        AddParameter(command, "$detectedAt", FormatInstant(detectedAt));
        AddParameter(command, "$reason", reason);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> MarkClaimedOperationConflictAsync(
        string operationId,
        string leaseOwner,
        string reason,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'conflict',
                last_attempt_at_utc = $detectedAt,
                last_error = $reason,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status = 'processing'
              AND lease_owner = $leaseOwner
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc > $detectedAt;
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$leaseOwner", leaseOwner);
        AddParameter(command, "$reason", reason);
        AddParameter(command, "$detectedAt", FormatInstant(detectedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> MarkOperationReconciledAsync(
        string operationId,
        DateTimeOffset reconciledAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'completed',
                last_attempt_at_utc = $reconciledAt,
                last_error = NULL,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status = 'review_required';
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$reconciledAt", FormatInstant(reconciledAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> RetryOperationAfterReviewAsync(
        string operationId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'pending',
                last_error = NULL,
                available_at_utc = $requestedAt,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status = 'review_required';
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$requestedAt", FormatInstant(requestedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> CancelOperationAsync(
        string operationId,
        DateTimeOffset cancelledAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'cancelled',
                last_attempt_at_utc = $cancelledAt,
                last_error = NULL,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status IN ('pending', 'paused', 'review_required', 'conflict');
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$cancelledAt", FormatInstant(cancelledAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> PauseOperationAsync(
        string operationId,
        DateTimeOffset pausedAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'paused',
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status = 'pending'
              AND (lease_expires_at_utc IS NULL OR lease_expires_at_utc <= $pausedAt);
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$pausedAt", FormatInstant(pausedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> ResumeOperationAsync(
        string operationId,
        DateTimeOffset resumedAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            UPDATE operation_queue
            SET status = 'pending',
                available_at_utc = CASE
                    WHEN available_at_utc IS NULL OR available_at_utc < $resumedAt THEN $resumedAt
                    ELSE available_at_utc
                END,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE id = $id
              AND status = 'paused';
            """);
        AddParameter(command, "$id", operationId);
        AddParameter(command, "$resumedAt", FormatInstant(resumedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task SaveSyncCheckpointAsync(
        SyncCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO sync_checkpoints (account_id, folder_id, provider_state, updated_at_utc)
            VALUES ($accountId, $folderId, $providerState, $updatedAt)
            ON CONFLICT(account_id, folder_id) DO UPDATE SET
                provider_state = excluded.provider_state,
                updated_at_utc = excluded.updated_at_utc;
            """,
            cancellationToken,
            parameters:
            [
                ("$accountId", checkpoint.AccountId),
                ("$folderId", checkpoint.FolderId),
                ("$providerState", checkpoint.ProviderState),
                ("$updatedAt", FormatInstant(checkpoint.UpdatedAt))
            ]);
    }

    public async Task<SyncCheckpoint?> ReadSyncCheckpointAsync(
        string accountId,
        string folderId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT account_id, folder_id, provider_state, updated_at_utc
            FROM sync_checkpoints
            WHERE account_id = $accountId
              AND folder_id = $folderId;
            """);
        AddParameter(command, "$accountId", accountId);
        AddParameter(command, "$folderId", folderId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new SyncCheckpoint(
            AccountId: reader.GetString(0),
            FolderId: reader.GetString(1),
            ProviderState: reader.GetString(2),
            UpdatedAt: ParseInstant(reader.GetString(3)));
    }

    public async Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, display_name, primary_address, provider_kind, is_enabled
            FROM accounts
            ORDER BY display_name COLLATE NOCASE;
            """);

        var accounts = new List<MailAccount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            accounts.Add(new MailAccount(
                Id: reader.GetString(0),
                DisplayName: reader.GetString(1),
                PrimaryAddress: reader.GetString(2),
                ProviderKind: Enum.Parse<MailProviderKind>(reader.GetString(3)),
                IsEnabled: reader.GetInt64(4) == 1));
        }

        return accounts;
    }

    public async Task<IReadOnlyList<MailFolder>> ListFoldersAsync(
        string? accountId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var sql = string.IsNullOrWhiteSpace(accountId)
            ? """
              SELECT id, account_id, name, kind, provider_path, total_count, unread_count
              FROM folders
              ORDER BY account_id, kind, name COLLATE NOCASE;
              """
            : """
              SELECT id, account_id, name, kind, provider_path, total_count, unread_count
              FROM folders
              WHERE account_id = $accountId
              ORDER BY kind, name COLLATE NOCASE;
              """;
        await using var command = CreateCommand(connection, sql);
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            AddParameter(command, "$accountId", accountId);
        }

        return await ReadFoldersAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<MailLabel>> ListLabelsAsync(
        string? accountId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var sql = string.IsNullOrWhiteSpace(accountId)
            ? """
              SELECT id, account_id, name, color, provider_path
              FROM labels
              ORDER BY account_id, name COLLATE NOCASE;
              """
            : """
              SELECT id, account_id, name, color, provider_path
              FROM labels
              WHERE account_id = $accountId
              ORDER BY name COLLATE NOCASE;
              """;
        await using var command = CreateCommand(connection, sql);
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            AddParameter(command, "$accountId", accountId);
        }

        return await ReadLabelsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT l.id, l.account_id, l.name, l.color, l.provider_path
            FROM labels l
            INNER JOIN message_labels ml ON ml.label_id = l.id
            WHERE ml.message_id = $messageId
            ORDER BY l.name COLLATE NOCASE;
            """);
        AddParameter(command, "$messageId", messageId);
        return await ReadLabelsAsync(command, cancellationToken);
    }

    public async Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(
        PageRequest page,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var total = await ScalarAsync<long>(
            connection,
            """
            SELECT COUNT(*)
            FROM messages m
            JOIN folders f ON f.id = m.folder_id
            WHERE f.kind = 'Inbox';
            """,
            cancellationToken);

        await using var command = CreateCommand(
            connection,
            """
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id
            FROM messages m
            JOIN folders f ON f.id = m.folder_id
            WHERE f.kind = 'Inbox'
            ORDER BY m.date_utc DESC
            LIMIT $limit OFFSET $offset;
            """);
        AddParameter(command, "$limit", page.Limit);
        AddParameter(command, "$offset", page.Offset);

        var messages = await ReadSummariesAsync(command, cancellationToken);
        return ToPage(messages, page, total);
    }

    public async Task<PageResult<MailMessageSummary>> ListMessagesAsync(
        string accountId,
        string folderId,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var total = await ScalarAsync<long>(
            connection,
            "SELECT COUNT(*) FROM messages WHERE account_id = $accountId AND folder_id = $folderId;",
            cancellationToken,
            parameters:
            [
                ("$accountId", accountId),
                ("$folderId", folderId)
            ]);

        await using var command = CreateCommand(
            connection,
            """
            SELECT id, account_id, folder_id, from_address, to_json, cc_json, subject,
                   body_preview, date_utc, is_read, is_flagged, has_attachments,
                   thread_id, provider_message_id
            FROM messages
            WHERE account_id = $accountId AND folder_id = $folderId
            ORDER BY date_utc DESC
            LIMIT $limit OFFSET $offset;
            """);
        AddParameter(command, "$accountId", accountId);
        AddParameter(command, "$folderId", folderId);
        AddParameter(command, "$limit", page.Limit);
        AddParameter(command, "$offset", page.Offset);

        var messages = await ReadSummariesAsync(command, cancellationToken);
        return ToPage(messages, page, total);
    }

    public async Task<MailMessage?> ReadMessageAsync(
        string messageId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var summary = await ReadSummaryAsync(connection, messageId, cancellationToken);
        if (summary is null)
        {
            return null;
        }

        await using var bodyCommand = CreateCommand(
            connection,
            "SELECT plain_text_body, html_body, is_body_truncated FROM messages WHERE id = $messageId;");
        AddParameter(bodyCommand, "$messageId", messageId);
        await using var bodyReader = await bodyCommand.ExecuteReaderAsync(cancellationToken);
        if (!await bodyReader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var parts = await ReadPartsAsync(connection, messageId, cancellationToken);
        var attachments = await ReadAttachmentsAsync(connection, messageId, cancellationToken);

        return new MailMessage(
            Summary: summary,
            PlainTextBody: bodyReader.IsDBNull(0) ? string.Empty : bodyReader.GetString(0),
            HtmlBody: bodyReader.IsDBNull(1) ? null : bodyReader.GetString(1),
            Parts: parts,
            Attachments: attachments,
            IsBodyTruncated: bodyReader.GetInt64(2) == 1);
    }

    public async Task<PageResult<MailMessageSummary>> SearchAsync(
        MailSearchQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await PrepareIncludedMessageIdsAsync(connection, query.IncludedMessageIds, cancellationToken);

        var (fromClause, whereClause, parameters) = BuildSearchSql(query);
        await using var countCommand = CreateCommand(
            connection,
            $"SELECT COUNT(*) {fromClause} {whereClause};");
        foreach (var parameter in parameters)
        {
            AddParameter(countCommand, parameter.Name, parameter.Value);
        }

        var total = (long)(await countCommand.ExecuteScalarAsync(cancellationToken) ?? 0L);

        await using var command = CreateCommand(
            connection,
            $"""
            SELECT m.id, m.account_id, m.folder_id, m.from_address, m.to_json, m.cc_json,
                   m.subject, m.body_preview, m.date_utc, m.is_read, m.is_flagged,
                   m.has_attachments, m.thread_id, m.provider_message_id
            {fromClause}
            {whereClause}
            ORDER BY m.date_utc DESC
            LIMIT $limit OFFSET $offset;
            """);
        foreach (var parameter in parameters)
        {
            AddParameter(command, parameter.Name, parameter.Value);
        }

        AddParameter(command, "$limit", page.Limit);
        AddParameter(command, "$offset", page.Offset);

        var messages = await ReadSummariesAsync(command, cancellationToken);
        return ToPage(messages, page, total);
    }

    private static async Task PrepareIncludedMessageIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<string>? messageIds,
        CancellationToken cancellationToken)
    {
        if (messageIds is null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await ExecuteNonQueryAsync(
            connection,
            """
            PRAGMA temp_store = MEMORY;
            CREATE TEMP TABLE IF NOT EXISTS tapal_search_message_ids (
                id TEXT PRIMARY KEY NOT NULL
            ) WITHOUT ROWID;
            DELETE FROM tapal_search_message_ids;
            """,
            cancellationToken);
        const int insertBatchSize = 10_000;
        var normalizedIds = messageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        for (var offset = 0; offset < normalizedIds.Length; offset += insertBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(insertBatchSize, normalizedIds.Length - offset);
            var batch = normalizedIds.AsSpan(offset, count).ToArray();
            await ExecuteNonQueryAsync(
                connection,
                """
                INSERT OR IGNORE INTO tapal_search_message_ids (id)
                SELECT CAST(value AS TEXT) FROM json_each($messageIds);
                """,
                cancellationToken,
                parameters: [("$messageIds", JsonSerializer.Serialize(batch))]);
        }
    }

    public async Task<PageResult<Contact>> ListContactsAsync(
        ContactQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var where = string.IsNullOrWhiteSpace(query.Query)
            ? string.Empty
            : "WHERE id LIKE $query OR display_name LIKE $query OR email_json LIKE $query OR organization LIKE $query OR notes LIKE $query OR external_uid LIKE $query OR photo_uri LIKE $query";
        await using var countCommand = CreateCommand(
            connection,
            $"SELECT COUNT(*) FROM contacts {where};");
        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            AddParameter(countCommand, "$query", LikePattern(query.Query));
        }

        var total = (long)(await countCommand.ExecuteScalarAsync(cancellationToken) ?? 0L);
        var limit = Math.Min(Math.Max(1, query.Limit), page.Limit);
        await using var command = CreateCommand(
            connection,
            $"""
            SELECT id, display_name, email_json, organization, notes, is_favorite,
                   external_uid, photo_uri, source_account_id
            FROM contacts
            {where}
            ORDER BY display_name COLLATE NOCASE
            LIMIT $limit OFFSET $offset;
            """);
        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            AddParameter(command, "$query", LikePattern(query.Query));
        }

        AddParameter(command, "$limit", limit);
        AddParameter(command, "$offset", page.Offset);

        var contacts = await ReadContactsAsync(command, cancellationToken);
        return new PageResult<Contact>(
            contacts,
            page.Offset,
            limit,
            total,
            page.Offset + contacts.Count < total);
    }

    public async Task<Contact?> ReadContactAsync(
        string contactId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contactId);
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, display_name, email_json, organization, notes, is_favorite,
                   external_uid, photo_uri, source_account_id
            FROM contacts
            WHERE id = $contactId
            LIMIT 1;
            """);
        AddParameter(command, "$contactId", contactId);
        return (await ReadContactsAsync(command, cancellationToken)).FirstOrDefault();
    }

    public async Task<ContactCard?> GetContactCardAsync(
        string emailAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(emailAddress))
        {
            return null;
        }

        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var contactCommand = CreateCommand(
            connection,
            """
            SELECT id, display_name, email_json, organization, notes, is_favorite,
                   external_uid, photo_uri, source_account_id
            FROM contacts
            WHERE email_json LIKE $email
            ORDER BY display_name COLLATE NOCASE
            LIMIT 1;
            """);
        AddParameter(contactCommand, "$email", LikePattern(emailAddress));
        var contact = (await ReadContactsAsync(contactCommand, cancellationToken)).FirstOrDefault() ??
            new Contact(
                StableId("contact", emailAddress.Trim().ToLowerInvariant()),
                emailAddress,
                [emailAddress]);

        await using var messageCommand = CreateCommand(
            connection,
            """
            SELECT COUNT(*), MAX(date_utc)
            FROM messages
            WHERE from_address LIKE $email
               OR to_json LIKE $email
               OR cc_json LIKE $email;
            """);
        AddParameter(messageCommand, "$email", LikePattern(emailAddress));
        await using var reader = await messageCommand.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new ContactCard(contact, 0, null);
        }

        return new ContactCard(
            contact,
            Convert.ToInt32(reader.GetInt64(0), CultureInfo.InvariantCulture),
            reader.IsDBNull(1) ? null : ParseInstant(reader.GetString(1)));
    }

    public async Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(
        CalendarEventQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var (whereClause, parameters) = BuildCalendarWhere(query);
        await using var countCommand = CreateCommand(
            connection,
            $"SELECT COUNT(*) FROM calendar_events {whereClause};");
        foreach (var parameter in parameters)
        {
            AddParameter(countCommand, parameter.Name, parameter.Value);
        }

        var total = (long)(await countCommand.ExecuteScalarAsync(cancellationToken) ?? 0L);
        await using var command = CreateCommand(
            connection,
            $"""
            SELECT id, external_uid, summary, starts_at_utc, ends_at_utc,
                   location, organizer_email, attendee_json, recurrence_rule,
                   reminder_minutes_before, time_zone_id, availability_status,
                   recurrence_parent_id, recurrence_original_starts_at_utc,
                   recurrence_exception_kind, reminder_offsets_json,
                   source_account_id
            FROM calendar_events
            {whereClause}
            ORDER BY starts_at_utc ASC
            LIMIT $limit OFFSET $offset;
            """);
        foreach (var parameter in parameters)
        {
            AddParameter(command, parameter.Name, parameter.Value);
        }

        AddParameter(command, "$limit", page.Limit);
        AddParameter(command, "$offset", page.Offset);

        var events = await ReadCalendarEventsAsync(command, cancellationToken);
        return new PageResult<CalendarEvent>(
            events,
            page.Offset,
            page.Limit,
            total,
            page.Offset + events.Count < total);
    }

    public async Task DeleteCalendarEventAsync(
        string eventId,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM calendar_events WHERE id = $eventId OR recurrence_parent_id = $eventId;",
            cancellationToken,
            parameters: [("$eventId", eventId)]);
    }

    public async Task AppendAgentAuditEventAsync(
        AgentAuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO agent_audit_events (
                id, timestamp_utc, client_id, client_display_name,
                surface, action, outcome, detail)
            VALUES (
                $id, $timestamp, $clientId, $clientDisplayName,
                $surface, $action, $outcome, $detail)
            ON CONFLICT(id) DO UPDATE SET
                timestamp_utc = excluded.timestamp_utc,
                client_id = excluded.client_id,
                client_display_name = excluded.client_display_name,
                surface = excluded.surface,
                action = excluded.action,
                outcome = excluded.outcome,
                detail = excluded.detail;
            """,
            cancellationToken,
            parameters:
            [
                ("$id", auditEvent.Id),
                ("$timestamp", FormatInstant(auditEvent.Timestamp)),
                ("$clientId", auditEvent.ClientId),
                ("$clientDisplayName", auditEvent.ClientDisplayName),
                ("$surface", auditEvent.Surface),
                ("$action", auditEvent.Action),
                ("$outcome", auditEvent.Outcome),
                ("$detail", auditEvent.Detail)
            ]);
    }

    public async Task<IReadOnlyList<AgentAuditEvent>> ListAgentAuditEventsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, timestamp_utc, client_id, client_display_name,
                   surface, action, outcome, detail
            FROM agent_audit_events
            ORDER BY timestamp_utc DESC, id DESC
            LIMIT $limit;
            """);
        AddParameter(command, "$limit", Math.Max(1, limit));

        var events = new List<AgentAuditEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new AgentAuditEvent(
                Id: reader.GetString(0),
                Timestamp: ParseInstant(reader.GetString(1)),
                ClientId: reader.GetString(2),
                ClientDisplayName: reader.GetString(3),
                Surface: reader.GetString(4),
                Action: reader.GetString(5),
                Outcome: reader.GetString(6),
                Detail: reader.GetString(7)));
        }

        return events;
    }

    public async Task<IReadOnlyList<string>> GetAppliedMigrationsAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(
            connection,
            "SELECT id FROM schema_migrations ORDER BY id;");

        var migrations = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            migrations.Add(reader.GetString(0));
        }

        return migrations;
    }

    private async Task UpsertMessageSummaryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MailMessageSummary message,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO messages (
                id, account_id, folder_id, thread_id, from_address, to_json, cc_json,
                subject, body_preview, date_utc, is_read, is_flagged, has_attachments,
                provider_message_id, raw_mime_storage_key, plain_text_body, html_body, is_body_truncated)
            VALUES (
                $id, $accountId, $folderId, $threadId, $fromAddress, $toJson, $ccJson,
                $subject, $bodyPreview, $dateUtc, $isRead, $isFlagged, $hasAttachments,
                $providerMessageId,
                NULL,
                NULL,
                NULL,
                0)
            ON CONFLICT(id) DO UPDATE SET
                account_id = excluded.account_id,
                folder_id = excluded.folder_id,
                thread_id = excluded.thread_id,
                from_address = excluded.from_address,
                to_json = excluded.to_json,
                cc_json = excluded.cc_json,
                subject = excluded.subject,
                body_preview = excluded.body_preview,
                date_utc = excluded.date_utc,
                is_read = excluded.is_read,
                is_flagged = excluded.is_flagged,
                has_attachments = excluded.has_attachments,
                provider_message_id = excluded.provider_message_id;
            """,
            cancellationToken,
            transaction,
            ("$id", message.Id),
            ("$accountId", message.AccountId),
            ("$folderId", message.FolderId),
            ("$threadId", message.ThreadId),
            ("$fromAddress", message.From),
            ("$toJson", JsonSerializer.Serialize(message.To)),
            ("$ccJson", JsonSerializer.Serialize(message.Cc)),
            ("$subject", message.Subject),
            ("$bodyPreview", message.BodyPreview),
            ("$dateUtc", FormatInstant(message.Date)),
            ("$isRead", message.IsRead ? 1 : 0),
            ("$isFlagged", message.IsFlagged ? 1 : 0),
            ("$hasAttachments", message.HasAttachments ? 1 : 0),
            ("$providerMessageId", message.ProviderMessageId));
    }

    private static async Task InsertAttachmentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string messageId,
        AttachmentMetadata attachment,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO attachments (
                id, message_id, file_name, content_type, size_bytes, content_hash, storage_key)
            VALUES (
                $id, $messageId, $fileName, $contentType, $sizeBytes, $contentHash, $storageKey)
            ON CONFLICT(id) DO UPDATE SET
                file_name = excluded.file_name,
                content_type = excluded.content_type,
                size_bytes = excluded.size_bytes,
                content_hash = excluded.content_hash,
                storage_key = excluded.storage_key;
            """,
            cancellationToken,
            transaction,
            ("$id", attachment.Id),
            ("$messageId", messageId),
            ("$fileName", attachment.FileName),
            ("$contentType", attachment.ContentType),
            ("$sizeBytes", attachment.SizeBytes),
            ("$contentHash", attachment.ContentHash),
            ("$storageKey", attachment.StorageKey));
    }

    private async Task RefreshFtsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MailMessageSummary message,
        IReadOnlyList<string> attachmentNames,
        CancellationToken cancellationToken)
    {
        if (!options.EnableFullTextSearch)
        {
            return;
        }

        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM messages_fts WHERE message_id = $messageId;",
            cancellationToken,
            transaction,
            ("$messageId", message.Id));
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO messages_fts (
                message_id, subject, sender, recipients, body_preview, attachment_names)
            VALUES (
                $messageId, $subject, $sender, $recipients, $bodyPreview, $attachmentNames);
            """,
            cancellationToken,
            transaction,
            ("$messageId", message.Id),
            ("$subject", message.Subject),
            ("$sender", message.From),
            ("$recipients", string.Join(' ', message.To.Concat(message.Cc))),
            ("$bodyPreview", message.BodyPreview),
            ("$attachmentNames", string.Join(' ', attachmentNames)));
        await ExecuteNonQueryAsync(
            connection,
            """
            DELETE FROM attachments_fts
            WHERE attachment_id IN (
                SELECT id FROM attachments WHERE message_id = $messageId
            );

            INSERT INTO attachments_fts (
                attachment_id, file_name, content_type, message_subject, sender)
            SELECT
                attachment.id,
                attachment.file_name,
                attachment.content_type,
                message.subject,
                message.from_address
            FROM attachments AS attachment
            JOIN messages AS message ON message.id = attachment.message_id
            WHERE message.id = $messageId;
            """,
            cancellationToken,
            transaction,
            ("$messageId", message.Id));
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        SqliteRuntime.Initialize();

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);

            if (options.EncryptAtRest)
            {
                await ApplyEncryptionAsync(connection, cancellationToken);
                await VerifyEncryptionAvailableAsync(connection, cancellationToken);
            }

            RestrictLocalStorePermissions();

            return connection;
        }
        catch (Exception exception)
        {
            await connection.DisposeAsync();
            if (LocalStoreFailures.TryTranslate(exception, out var translated))
            {
                throw translated;
            }

            throw;
        }
    }

    private async Task PrepareEncryptedDatabaseFileAsync(CancellationToken cancellationToken)
    {
        if (!options.EncryptAtRest || secretStore is null || !File.Exists(options.DatabasePath))
        {
            return;
        }

        var key = await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken);
        if (!string.IsNullOrWhiteSpace(key) || new FileInfo(options.DatabasePath).Length == 0)
        {
            return;
        }

        var backupSuffix = $".lost-key-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
        MoveIfExists(options.DatabasePath, options.DatabasePath + backupSuffix);
        MoveIfExists(options.DatabasePath + "-wal", options.DatabasePath + "-wal" + backupSuffix);
        MoveIfExists(options.DatabasePath + "-shm", options.DatabasePath + "-shm" + backupSuffix);
    }

    private async Task ValidateWalHeaderAsync(CancellationToken cancellationToken)
    {
        const int walHeaderLength = 32;
        const uint walMagicBigEndianChecksum = 0x377F0682;
        const uint walMagicLittleEndianChecksum = 0x377F0683;
        var walPath = options.DatabasePath + "-wal";
        if (!File.Exists(walPath) || new FileInfo(walPath).Length == 0)
        {
            return;
        }

        var header = new byte[walHeaderLength];
        try
        {
            await using var stream = new FileStream(
                walPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: walHeaderLength,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var read = await stream.ReadAtLeastAsync(
                header,
                walHeaderLength,
                throwOnEndOfStream: false,
                cancellationToken);
            if (read < walHeaderLength)
            {
                throw LocalStoreFailures.Corrupt(
                    new InvalidDataException("The SQLite write-ahead log header is incomplete."));
            }

            var magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var encodedPageSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
            var pageSize = encodedPageSize == 1 ? 65536u : encodedPageSize;
            var validPageSize = pageSize is >= 512 and <= 65536 && (pageSize & (pageSize - 1)) == 0;
            if (magic is not (walMagicBigEndianChecksum or walMagicLittleEndianChecksum) || !validPageSize)
            {
                throw LocalStoreFailures.Corrupt(
                    new InvalidDataException("The SQLite write-ahead log header is invalid."));
            }
        }
        catch (LocalStoreFailureException)
        {
            throw;
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private async Task ApplyEncryptionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (secretStore is null)
        {
            throw new InvalidOperationException("Encrypted Tapal store requires an ISecretStore.");
        }

        var key = await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(key))
        {
            key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await secretStore.SaveAsync(options.EncryptionKeyName, key, cancellationToken);
        }

        await ExecuteNonQueryAsync(
            connection,
            $"PRAGMA key = '{EscapePragmaString(key)}';",
            cancellationToken);
    }

    private static async Task VerifyEncryptionAvailableAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var cipherVersion = await TryReadScalarStringAsync(connection, "PRAGMA cipher_version;", cancellationToken);
        if (string.IsNullOrWhiteSpace(cipherVersion))
        {
            throw new InvalidOperationException("Encrypted Tapal store requires SQLCipher support. Refusing to open an unencrypted production mailbox.");
        }
    }

    private static void MoveIfExists(string source, string destination)
    {
        if (!File.Exists(source))
        {
            return;
        }

        var finalDestination = destination;
        if (File.Exists(finalDestination))
        {
            finalDestination = $"{destination}-{Guid.NewGuid():N}";
        }

        File.Move(source, finalDestination);
    }

    private void RestrictLocalStorePermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        RestrictDirectoryPermissions(Path.GetDirectoryName(options.DatabasePath)!);
        RestrictDirectoryPermissions(options.BlobRoot);
        RestrictFilePermissions(options.DatabasePath);
        RestrictFilePermissions(options.DatabasePath + "-wal");
        RestrictFilePermissions(options.DatabasePath + "-shm");
    }

    private static void RestrictDirectoryPermissions(string path)
    {
        if (!OperatingSystem.IsWindows() && Directory.Exists(path))
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void RestrictFilePermissions(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static (string FromClause, string WhereClause, IReadOnlyList<SqlParameter> Parameters) BuildSearchSql(
        MailSearchQuery query)
    {
        var joins = new StringBuilder("FROM messages m");
        var predicates = new List<string>();
        var parameters = new List<SqlParameter>();

        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            joins.Append(" JOIN messages_fts ON messages_fts.message_id = m.id");
            predicates.Add("messages_fts MATCH $match");
            parameters.Add(new SqlParameter("$match", BuildFtsMatch(query.Query)));
        }

        if (query.AccountIds.Count > 0)
        {
            var accountPredicates = new List<string>();
            for (var index = 0; index < query.AccountIds.Count; index++)
            {
                var name = $"$account{index}";
                accountPredicates.Add(name);
                parameters.Add(new SqlParameter(name, query.AccountIds[index]));
            }

            predicates.Add($"m.account_id IN ({string.Join(", ", accountPredicates)})");
        }

        if (!string.IsNullOrWhiteSpace(query.FolderId))
        {
            predicates.Add("m.folder_id = $folderId");
            parameters.Add(new SqlParameter("$folderId", query.FolderId));
        }

        if (query.FolderKind is not null)
        {
            joins.Append(" JOIN folders sf ON sf.id = m.folder_id");
            predicates.Add("sf.kind = $folderKind");
            parameters.Add(new SqlParameter("$folderKind", query.FolderKind.Value.ToString()));
        }

        if (!string.IsNullOrWhiteSpace(query.LabelId))
        {
            joins.Append(" JOIN message_labels ml ON ml.message_id = m.id");
            predicates.Add("ml.label_id = $labelId");
            parameters.Add(new SqlParameter("$labelId", query.LabelId));
        }

        if (!string.IsNullOrWhiteSpace(query.From))
        {
            predicates.Add("m.from_address LIKE $from ESCAPE '\\'");
            parameters.Add(new SqlParameter("$from", LikePattern(query.From)));
        }

        if (!string.IsNullOrWhiteSpace(query.To))
        {
            predicates.Add("(m.to_json LIKE $to ESCAPE '\\' OR m.cc_json LIKE $to ESCAPE '\\')");
            parameters.Add(new SqlParameter("$to", LikePattern(query.To)));
        }

        if (query.AfterInstant is not null)
        {
            predicates.Add("m.date_utc >= $afterInstant");
            parameters.Add(new SqlParameter("$afterInstant", FormatInstant(query.AfterInstant.Value)));
        }
        if (query.After is not null)
        {
            predicates.Add("m.date_utc >= $after");
            parameters.Add(new SqlParameter("$after", FormatInstant(query.After.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))));
        }

        if (query.BeforeInstantExclusive is not null)
        {
            predicates.Add("m.date_utc < $beforeInstantExclusive");
            parameters.Add(new SqlParameter("$beforeInstantExclusive", FormatInstant(query.BeforeInstantExclusive.Value)));
        }
        if (query.Before is not null)
        {
            predicates.Add("m.date_utc <= $before");
            parameters.Add(new SqlParameter("$before", FormatInstant(query.Before.Value.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc))));
        }

        if (query.UnreadOnly)
        {
            predicates.Add("m.is_read = 0");
        }

        if (query.FlaggedOnly)
        {
            predicates.Add("m.is_flagged = 1");
        }

        if (query.HasAttachments)
        {
            predicates.Add("m.has_attachments = 1");
        }

        if (query.CleanupCandidateOnly)
        {
            joins.Append(" JOIN cleaning_search_candidates csc ON csc.message_id = m.id");
        }

        if (query.IncludedMessageIds is not null)
        {
            if (query.IncludedMessageIds.Count == 0)
            {
                predicates.Add("0 = 1");
            }
            else
            {
                joins.Append(" JOIN tapal_search_message_ids search_ids ON search_ids.id = m.id");
            }
        }

        var where = predicates.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", predicates)}";
        return (joins.ToString(), where, parameters);
    }

    private static (string FromClause, string WhereClause, IReadOnlyList<SqlParameter> Parameters) BuildAttachmentMemorySql(
        AttachmentMemoryQuery query,
        bool useFullTextSearch)
    {
        var joins = new StringBuilder(
            "FROM attachments AS attachment " +
            "JOIN messages AS message ON message.id = attachment.message_id " +
            "JOIN accounts AS account ON account.id = message.account_id");
        var predicates = new List<string>();
        var parameters = new List<SqlParameter>();

        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            if (useFullTextSearch)
            {
                joins.Append(" JOIN attachments_fts ON attachments_fts.attachment_id = attachment.id");
                predicates.Add("attachments_fts MATCH $attachmentMatch");
                parameters.Add(new SqlParameter("$attachmentMatch", BuildFtsMatch(query.Query)));
            }
            else
            {
                predicates.Add(
                    "(attachment.file_name LIKE $attachmentQuery ESCAPE '\\' " +
                    "OR attachment.content_type LIKE $attachmentQuery ESCAPE '\\' " +
                    "OR message.subject LIKE $attachmentQuery ESCAPE '\\' " +
                    "OR message.from_address LIKE $attachmentQuery ESCAPE '\\')");
                parameters.Add(new SqlParameter("$attachmentQuery", LikePattern(query.Query)));
            }
        }

        var accountIds = query.AccountIds
            .Where(accountId => !string.IsNullOrWhiteSpace(accountId))
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        if (accountIds.Length > 0)
        {
            var accountParameters = new List<string>(accountIds.Length);
            for (var index = 0; index < accountIds.Length; index++)
            {
                var name = $"$attachmentAccount{index}";
                accountParameters.Add(name);
                parameters.Add(new SqlParameter(name, accountIds[index]));
            }

            predicates.Add($"message.account_id IN ({string.Join(", ", accountParameters)})");
        }

        if (!string.IsNullOrWhiteSpace(query.ContentTypePrefix))
        {
            predicates.Add("attachment.content_type LIKE $contentTypePrefix ESCAPE '\\'");
            parameters.Add(new SqlParameter("$contentTypePrefix", LikePrefix(query.ContentTypePrefix)));
        }

        var where = predicates.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", predicates)}";
        return (joins.ToString(), where, parameters);
    }

    private static (string WhereClause, IReadOnlyList<SqlParameter> Parameters) BuildCalendarWhere(
        CalendarEventQuery query)
    {
        var predicates = new List<string>();
        var parameters = new List<SqlParameter>();

        if (query.StartsAfter is not null)
        {
            predicates.Add("ends_at_utc >= $startsAfter");
            parameters.Add(new SqlParameter("$startsAfter", FormatInstant(query.StartsAfter.Value)));
        }

        if (query.EndsBefore is not null)
        {
            predicates.Add("starts_at_utc <= $endsBefore");
            parameters.Add(new SqlParameter("$endsBefore", FormatInstant(query.EndsBefore.Value)));
        }

        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            predicates.Add("(id LIKE $calendarQuery OR external_uid LIKE $calendarQuery OR summary LIKE $calendarQuery OR location LIKE $calendarQuery OR organizer_email LIKE $calendarQuery OR attendee_json LIKE $calendarQuery)");
            parameters.Add(new SqlParameter("$calendarQuery", LikePattern(query.Query)));
        }

        return (predicates.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", predicates)}", parameters);
    }

    private static string BuildFtsMatch(string query)
    {
        var tokens = query
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => token.Replace("\"", "\"\"", StringComparison.Ordinal))
            .Where(token => token.Length > 0)
            .Select(token => $"\"{token}\"*")
            .ToArray();

        return tokens.Length == 0 ? "\"\"" : string.Join(" AND ", tokens);
    }

    private static async Task<MailMessageSummary?> ReadSummaryAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, account_id, folder_id, from_address, to_json, cc_json, subject,
                   body_preview, date_utc, is_read, is_flagged, has_attachments,
                   thread_id, provider_message_id
            FROM messages
            WHERE id = $messageId;
            """,
            transaction);
        AddParameter(command, "$messageId", messageId);

        var messages = await ReadSummariesAsync(command, cancellationToken);
        return messages.Count == 0 ? null : messages[0];
    }

    private static async Task<IReadOnlyList<MailMessageSummary>> ReadSummariesAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var messages = new List<MailMessageSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new MailMessageSummary(
                Id: reader.GetString(0),
                AccountId: reader.GetString(1),
                FolderId: reader.GetString(2),
                From: reader.GetString(3),
                To: DeserializeStringList(reader.GetString(4)),
                Cc: DeserializeStringList(reader.GetString(5)),
                Subject: reader.GetString(6),
                BodyPreview: reader.GetString(7),
                Date: ParseInstant(reader.GetString(8)),
                IsRead: reader.GetInt64(9) == 1,
                IsFlagged: reader.GetInt64(10) == 1,
                HasAttachments: reader.GetInt64(11) == 1,
                ThreadId: reader.IsDBNull(12) ? null : reader.GetString(12),
                ProviderMessageId: reader.IsDBNull(13) ? null : reader.GetString(13)));
        }

        return messages;
    }

    private static async Task<IReadOnlyList<MailFolder>> ReadFoldersAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var folders = new List<MailFolder>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            folders.Add(new MailFolder(
                Id: reader.GetString(0),
                AccountId: reader.GetString(1),
                Name: reader.GetString(2),
                Kind: Enum.Parse<WellKnownFolder>(reader.GetString(3)),
                ProviderPath: reader.IsDBNull(4) ? null : reader.GetString(4),
                TotalCount: reader.GetInt64(5),
                UnreadCount: reader.GetInt64(6)));
        }

        return folders;
    }

    private static async Task<IReadOnlyList<MailLabel>> ReadLabelsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var labels = new List<MailLabel>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            labels.Add(new MailLabel(
                Id: reader.GetString(0),
                AccountId: reader.GetString(1),
                Name: reader.GetString(2),
                Color: reader.IsDBNull(3) ? null : reader.GetString(3),
                ProviderPath: reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return labels;
    }

    private static async Task<IReadOnlyList<Contact>> ReadContactsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var contacts = new List<Contact>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            contacts.Add(new Contact(
                Id: reader.GetString(0),
                DisplayName: reader.GetString(1),
                EmailAddresses: DeserializeStringList(reader.GetString(2)),
                Organization: reader.IsDBNull(3) ? null : reader.GetString(3),
                Notes: reader.IsDBNull(4) ? null : reader.GetString(4),
                IsFavorite: !reader.IsDBNull(5) && reader.GetInt64(5) != 0,
                ExternalUid: reader.IsDBNull(6) ? null : reader.GetString(6),
                PhotoUri: reader.IsDBNull(7) ? null : reader.GetString(7),
                SourceAccountId: reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return contacts;
    }

    private static async Task<IReadOnlyList<CalendarEvent>> ReadCalendarEventsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var events = new List<CalendarEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new CalendarEvent(
                Id: reader.GetString(0),
                ExternalUid: reader.IsDBNull(1) ? null : reader.GetString(1),
                Summary: reader.GetString(2),
                StartsAt: ParseInstant(reader.GetString(3)),
                EndsAt: ParseInstant(reader.GetString(4)),
                Location: reader.IsDBNull(5) ? null : reader.GetString(5),
                OrganizerEmail: reader.IsDBNull(6) ? null : reader.GetString(6),
                AttendeeEmails: DeserializeStringList(reader.GetString(7)),
                RecurrenceRule: reader.IsDBNull(8) ? null : reader.GetString(8),
                ReminderMinutesBefore: reader.IsDBNull(9) ? null : Convert.ToInt32(reader.GetInt64(9), CultureInfo.InvariantCulture),
                TimeZoneId: reader.IsDBNull(10) ? null : reader.GetString(10),
                AvailabilityStatus: reader.IsDBNull(11) ? null : reader.GetString(11),
                RecurrenceParentId: reader.IsDBNull(12) ? null : reader.GetString(12),
                RecurrenceOriginalStartsAt: reader.IsDBNull(13) ? null : ParseInstant(reader.GetString(13)),
                RecurrenceExceptionKind: reader.IsDBNull(14) ? null : reader.GetString(14),
                ReminderOffsetsMinutesBefore: DeserializeReminderOffsets(
                    reader.IsDBNull(15) ? null : reader.GetString(15),
                    reader.IsDBNull(9) ? null : Convert.ToInt32(reader.GetInt64(9), CultureInfo.InvariantCulture)),
                SourceAccountId: reader.IsDBNull(16) ? null : reader.GetString(16)));
        }

        return events;
    }

    private static async Task<string?> TryReadMessageAccountIdAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            "SELECT account_id FROM messages WHERE id = $messageId;");
        AddParameter(command, "$messageId", messageId);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result?.ToString();
    }

    private static async Task RecalculateFolderCountsAsync(
        SqliteConnection connection,
        string accountId,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE folders
            SET total_count = (
                    SELECT COUNT(*)
                    FROM messages
                    WHERE messages.folder_id = folders.id
                ),
                unread_count = (
                    SELECT COUNT(*)
                    FROM messages
                    WHERE messages.folder_id = folders.id
                      AND messages.is_read = 0
                )
            WHERE account_id = $accountId;
            """,
            cancellationToken,
            parameters: [("$accountId", accountId)]);
    }

    private static async Task<IReadOnlyList<MimePart>> ReadPartsAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            """
            SELECT content_type, file_name, size_bytes, storage_key
            FROM mime_parts
            WHERE message_id = $messageId
            ORDER BY id;
            """);
        AddParameter(command, "$messageId", messageId);

        var parts = new List<MimePart>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            parts.Add(new MimePart(
                ContentType: reader.GetString(0),
                FileName: reader.IsDBNull(1) ? null : reader.GetString(1),
                SizeBytes: reader.GetInt64(2),
                StorageKey: reader.GetString(3)));
        }

        return parts;
    }

    private static async Task<IReadOnlyList<AttachmentMetadata>> ReadAttachmentsAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            """
            SELECT id, file_name, content_type, size_bytes, content_hash, storage_key
            FROM attachments
            WHERE message_id = $messageId
            ORDER BY file_name;
            """);
        AddParameter(command, "$messageId", messageId);

        var attachments = new List<AttachmentMetadata>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            attachments.Add(new AttachmentMetadata(
                Id: reader.GetString(0),
                FileName: reader.GetString(1),
                ContentType: reader.GetString(2),
                SizeBytes: reader.GetInt64(3),
                ContentHash: reader.GetString(4),
                StorageKey: reader.GetString(5)));
        }

        return attachments;
    }

    private static async Task<IReadOnlyList<string>> ReadAttachmentNamesAsync(
        SqliteConnection connection,
        string messageId,
        CancellationToken cancellationToken,
        SqliteTransaction transaction)
    {
        await using var command = CreateCommand(
            connection,
            "SELECT file_name FROM attachments WHERE message_id = $messageId ORDER BY file_name;",
            transaction);
        AddParameter(command, "$messageId", messageId);

        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static PageResult<MailMessageSummary> ToPage(
        IReadOnlyList<MailMessageSummary> messages,
        PageRequest page,
        long total) =>
        new(
            Items: messages,
            Offset: page.Offset,
            Limit: page.Limit,
            Total: total,
            HasMore: page.Offset + messages.Count < total);

    private static async Task<bool> MigrationAppliedAsync(
        SqliteConnection connection,
        string id,
        CancellationToken cancellationToken)
    {
        var count = await ScalarAsync<long>(
            connection,
            "SELECT COUNT(*) FROM schema_migrations WHERE id = $id;",
            cancellationToken,
            parameters: [("$id", id)]);
        return count > 0;
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, transaction);
        foreach (var parameter in parameters)
        {
            AddParameter(command, parameter.Name, parameter.Value);
        }

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private static QueuedMailOperation ReadQueuedOperation(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            Kind: Enum.Parse<MessageOperationKind>(reader.GetString(1)),
            AccountId: reader.GetString(2),
            MessageId: reader.IsDBNull(3) ? null : reader.GetString(3),
            CreatedAt: ParseInstant(reader.GetString(4)),
            SerializedPayload: reader.GetString(5),
            AttemptCount: reader.GetInt32(6),
            LastAttemptAt: reader.IsDBNull(7) ? null : ParseInstant(reader.GetString(7)),
            LastError: reader.IsDBNull(8) ? null : reader.GetString(8),
            AvailableAt: reader.IsDBNull(9) ? null : ParseInstant(reader.GetString(9)),
            ReplayLeaseExpiresAt: reader.IsDBNull(10) ? null : ParseInstant(reader.GetString(10)),
            RequiresReview: reader.GetInt32(11) == 1,
            HasConflict: reader.GetInt32(12) == 1,
            IsPaused: reader.GetInt32(13) == 1);

    private static async Task QuarantineExpiredUncertainOperationsAsync(
        SqliteConnection connection,
        string? accountId,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE operation_queue
            SET status = 'review_required',
                last_attempt_at_utc = COALESCE(last_attempt_at_utc, $detectedAt),
                last_error = $reason,
                available_at_utc = NULL,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE status = 'processing'
              AND kind IN ('Send', 'SaveDraft')
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc <= $detectedAt
              AND ($accountId IS NULL OR account_id = $accountId);
            """,
            cancellationToken,
            parameters:
            [
                ("$detectedAt", FormatInstant(detectedAt)),
                ("$reason", UncertainProviderOutcomeMessage),
                ("$accountId", accountId)
            ]);
    }

    private static async Task RecoverExpiredIdempotentOperationsAsync(
        SqliteConnection connection,
        string? accountId,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE operation_queue
            SET status = 'pending',
                attempt_count = attempt_count + 1,
                last_attempt_at_utc = $detectedAt,
                last_error = $reason,
                available_at_utc = $detectedAt,
                lease_owner = NULL,
                lease_expires_at_utc = NULL
            WHERE status = 'processing'
              AND kind NOT IN ('Send', 'SaveDraft')
              AND lease_expires_at_utc IS NOT NULL
              AND lease_expires_at_utc <= $detectedAt
              AND ($accountId IS NULL OR account_id = $accountId);
            """,
            cancellationToken,
            parameters:
            [
                ("$detectedAt", FormatInstant(detectedAt)),
                ("$reason", InterruptedIdempotentOperationMessage),
                ("$accountId", accountId)
            ]);
    }

    private static TimeSpan ResolveRetryDelay(int attemptCount, string error)
    {
        if (TryReadProviderRetryAfter(error, out var providerDelay))
        {
            return providerDelay;
        }

        return attemptCount switch
        {
            <= 1 => TimeSpan.FromMinutes(1),
            2 => TimeSpan.FromMinutes(5),
            3 => TimeSpan.FromMinutes(15),
            4 => TimeSpan.FromMinutes(30),
            _ => TimeSpan.FromHours(1)
        };
    }

    private static bool TryReadProviderRetryAfter(string error, out TimeSpan delay)
    {
        const string marker = "Retry after ";
        var markerIndex = error.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            delay = TimeSpan.Zero;
            return false;
        }

        var start = markerIndex + marker.Length;
        var end = start;
        while (end < error.Length && (char.IsDigit(error[end]) || error[end] == '.'))
        {
            end++;
        }

        if (end == start ||
            !double.TryParse(error[start..end], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
            seconds <= 0)
        {
            delay = TimeSpan.Zero;
            return false;
        }

        delay = TimeSpan.FromSeconds(Math.Min(seconds, 3600));
        return true;
    }

    private static async Task<T> ScalarAsync<T>(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, transaction);
        foreach (var parameter in parameters)
        {
            AddParameter(command, parameter.Name, parameter.Value);
        }

        try
        {
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return (T)Convert.ChangeType(result!, typeof(T), CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private static async Task<string?> TryReadScalarStringAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = CreateCommand(connection, sql);
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return result?.ToString();
        }
        catch (SqliteException exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static SqliteCommand CreateCommand(
        SqliteConnection connection,
        string sql,
        SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static SqliteParameter AddParameter(
        SqliteCommand command,
        string name,
        object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
        return parameter;
    }

    private static MessageParameters CreateMessageParameters(SqliteCommand command) =>
        new(
            Id: AddParameter(command, "$id", string.Empty),
            AccountId: AddParameter(command, "$accountId", string.Empty),
            FolderId: AddParameter(command, "$folderId", string.Empty),
            ThreadId: AddParameter(command, "$threadId", DBNull.Value),
            FromAddress: AddParameter(command, "$fromAddress", string.Empty),
            ToJson: AddParameter(command, "$toJson", "[]"),
            CcJson: AddParameter(command, "$ccJson", "[]"),
            Subject: AddParameter(command, "$subject", string.Empty),
            BodyPreview: AddParameter(command, "$bodyPreview", string.Empty),
            DateUtc: AddParameter(command, "$dateUtc", string.Empty),
            IsRead: AddParameter(command, "$isRead", 0),
            IsFlagged: AddParameter(command, "$isFlagged", 0),
            HasAttachments: AddParameter(command, "$hasAttachments", 0),
            ProviderMessageId: AddParameter(command, "$providerMessageId", DBNull.Value));

    private static void BindMessageParameters(
        MessageParameters parameters,
        MailMessageSummary message)
    {
        parameters.Id.Value = message.Id;
        parameters.AccountId.Value = message.AccountId;
        parameters.FolderId.Value = message.FolderId;
        parameters.ThreadId.Value = message.ThreadId ?? (object)DBNull.Value;
        parameters.FromAddress.Value = message.From;
        parameters.ToJson.Value = JsonSerializer.Serialize(message.To);
        parameters.CcJson.Value = JsonSerializer.Serialize(message.Cc);
        parameters.Subject.Value = message.Subject;
        parameters.BodyPreview.Value = message.BodyPreview;
        parameters.DateUtc.Value = FormatInstant(message.Date);
        parameters.IsRead.Value = message.IsRead ? 1 : 0;
        parameters.IsFlagged.Value = message.IsFlagged ? 1 : 0;
        parameters.HasAttachments.Value = message.HasAttachments ? 1 : 0;
        parameters.ProviderMessageId.Value = message.ProviderMessageId ?? (object)DBNull.Value;
    }

    private static FtsParameters CreateFtsParameters(SqliteCommand command) =>
        new(
            MessageId: AddParameter(command, "$messageId", string.Empty),
            Subject: AddParameter(command, "$subject", string.Empty),
            Sender: AddParameter(command, "$sender", string.Empty),
            Recipients: AddParameter(command, "$recipients", string.Empty),
            BodyPreview: AddParameter(command, "$bodyPreview", string.Empty),
            AttachmentNames: AddParameter(command, "$attachmentNames", string.Empty));

    private static void BindFtsParameters(
        FtsParameters parameters,
        MailMessageSummary message,
        IReadOnlyList<string> attachmentNames)
    {
        parameters.MessageId.Value = message.Id;
        parameters.Subject.Value = message.Subject;
        parameters.Sender.Value = message.From;
        parameters.Recipients.Value = string.Join(' ', message.To.Concat(message.Cc));
        parameters.BodyPreview.Value = message.BodyPreview;
        parameters.AttachmentNames.Value = string.Join(' ', attachmentNames);
    }

    private static IReadOnlyList<string> DeserializeStringList(string json) =>
        JsonSerializer.Deserialize<string[]>(json) ?? [];

    private static string? SerializeReminderOffsets(CalendarEvent calendarEvent)
    {
        var offsets = NormalizeReminderOffsets(calendarEvent.ReminderOffsetsMinutesBefore, calendarEvent.ReminderMinutesBefore);
        return offsets.Count == 0
            ? null
            : JsonSerializer.Serialize(offsets);
    }

    private static IReadOnlyList<int> DeserializeReminderOffsets(string? json, int? fallback)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                return NormalizeReminderOffsets(JsonSerializer.Deserialize<int[]>(json), fallback);
            }
            catch (JsonException)
            {
            }
        }

        return NormalizeReminderOffsets(null, fallback);
    }

    private static IReadOnlyList<int> NormalizeReminderOffsets(IReadOnlyList<int>? offsets, int? fallback)
    {
        var values = (offsets ?? [])
            .Concat(fallback is { } minutes ? [minutes] : [])
            .Where(minutes => minutes is >= 0 and <= 10080)
            .Distinct()
            .ToArray();
        return values;
    }

    private static string LikePattern(string value) =>
        $"%{value.Trim().Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";

    private static string LikePrefix(string value) =>
        $"{value.Trim().Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";

    private static string FormatInstant(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseInstant(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string EscapePragmaString(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed record SqlParameter(string Name, object? Value);

    private sealed record MessageParameters(
        SqliteParameter Id,
        SqliteParameter AccountId,
        SqliteParameter FolderId,
        SqliteParameter ThreadId,
        SqliteParameter FromAddress,
        SqliteParameter ToJson,
        SqliteParameter CcJson,
        SqliteParameter Subject,
        SqliteParameter BodyPreview,
        SqliteParameter DateUtc,
        SqliteParameter IsRead,
        SqliteParameter IsFlagged,
        SqliteParameter HasAttachments,
        SqliteParameter ProviderMessageId);

    private sealed record FtsParameters(
        SqliteParameter MessageId,
        SqliteParameter Subject,
        SqliteParameter Sender,
        SqliteParameter Recipients,
        SqliteParameter BodyPreview,
        SqliteParameter AttachmentNames);
}
