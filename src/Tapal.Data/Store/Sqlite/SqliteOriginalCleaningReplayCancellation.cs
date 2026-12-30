using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<OriginalCleaningReplayTransitionResult> ChangeOriginalCleaningReplayWithEffectAsync(
        OriginalCleaningReplayTransitionRequest request,
        IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(admission);
        var witness = request.OriginalWitness;
        ArgumentNullException.ThrowIfNull(witness);
        var writer = witness.Writer;
        var route = witness.Route;
        var messageId = witness.MessageId;
        if ((witness.Version != 1 && !OriginalCleaningDurableFormat.IsReplayWitness(witness)) ||
            string.IsNullOrWhiteSpace(witness.QueueOperationId) ||
            string.IsNullOrWhiteSpace(witness.AccountId) || string.IsNullOrWhiteSpace(messageId) ||
            witness.PayloadSha256 is not { Length: 64 } hash ||
            hash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("An original bounded queue witness is required.", nameof(request));
        var original = new QueuedMailOperation(witness.QueueOperationId, witness.Kind,
            witness.AccountId, messageId, witness.CreatedAtUtc, string.Empty, 0)
        {
            CreationIdentity = writer
        };

        OriginalCleaningReplayTransitionResult Result(
            MessageMoveEffectDisposition disposition, string detail,
            bool cleanupHeld = false, bool enteredCancellation = false) =>
            new(disposition, original.Id, cleanupHeld, detail)
            {
                ChangedOriginalQueueOperationId = disposition == MessageMoveEffectDisposition.Committed
                    ? original.Id : null,
                CancelledOriginalQueueOperationId = disposition == MessageMoveEffectDisposition.Committed &&
                    request.Transition == OriginalCleaningReplayTransition.Cancel ? original.Id : null,
                AttemptedOriginalCancellationId = enteredCancellation ? original.Id : null
            };

        if (!Enum.IsDefined(request.Transition))
            return Result(MessageMoveEffectDisposition.NoEffect,
                "The original replay transition is unsupported.");

        // The App must retain the original typed queue operation and selected
        // writer with its admitted receipt. An ID-only or freshly selected
        // writer is never accepted here. No historical v1 item supplies this.
        if (original.Kind is not (MessageOperationKind.Move or
                MessageOperationKind.Archive or MessageOperationKind.Delete) ||
            writer is null || writer != admission.Identity ||
            !string.Equals(writer.AccountId, original.AccountId, StringComparison.Ordinal) ||
            !CanonicalMoveAccountIncarnation(writer.AccountIncarnationId) ||
            witness.CreatedAtUtc.Offset != TimeSpan.Zero ||
            !IsValidMessageIncarnation(witness.LocalIncarnationToken) ||
            !IsValidMessageIncarnation(witness.LocalAccountGeneration) ||
            !IsValidMessageIncarnation(witness.CommittedPlacementGeneration) ||
            string.IsNullOrWhiteSpace(witness.DestinationFolderId) ||
            route is null || string.IsNullOrWhiteSpace(route.SourceFolderId) ||
            string.IsNullOrWhiteSpace(route.SourceFolderProviderPath) ||
            string.IsNullOrWhiteSpace(route.SourceProviderMessageId) ||
            string.IsNullOrWhiteSpace(route.DestinationFolderProviderPath) ||
            (original.Kind == MessageOperationKind.Delete &&
             route.DestinationFolderKind != WellKnownFolder.Trash) ||
            (original.Kind == MessageOperationKind.Archive &&
             route.DestinationFolderKind != WellKnownFolder.Archive) ||
            (writer.ProviderKind == MailProviderKind.ImapSmtp &&
             witness.CommittedImapSourceLocation is null) ||
            (witness.CommittedImapSourceLocation is { } source &&
             (!string.Equals(source.FolderProviderPath,
                  route.SourceFolderProviderPath, StringComparison.Ordinal) ||
              !string.Equals(source.ProviderMessageId,
                  route.SourceProviderMessageId, StringComparison.Ordinal))) ||
            original.AttemptCount != 0 || original.LastAttemptAt is not null ||
            original.LastError is not null || original.ReplayLeaseExpiresAt is not null ||
            original.QueueStatus != "pending")
            return Result(MessageMoveEffectDisposition.NoEffect,
                "The original never-entered Cleaning replay or its selected writer is unavailable.");
        if (LegacySampleMailboxIdentity.IsReservedAccountId(original.AccountId))
            return Result(MessageMoveEffectDisposition.NoEffect,
                "Historical sample mail cannot authorize Cleaning replay cancellation.");

        OriginalCleaningReplayTransitionResult? settled = null;
        var enteredCancellation = false;
        try
        {
            var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
                throw new InvalidOperationException("The selected queue writer is unavailable.");
            using var retainedWriter = issuer.RetainOperation(admission, original.AccountId);
            var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var physicalLease = RetainProfileSqlResource(lifecycleLease);
            using var lifecycleExecution = physicalLease.EnterLifecycleExecution();
            try
            {
                await InitializeCoreAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var physicalConnection = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(
                        () => connection.BeginTransaction(deferred: false));
                    await using var physicalTransaction = RetainProfileSqlResource(transaction);
                    try
                    {
                        // A replaced or removing account is a settled no-effect,
                        // not an ambiguous queue write or a cleanup failure.
                        var sameAccountGeneration = await ScalarAsync<long>(connection, """
                            SELECT COUNT(*) FROM accounts AS account
                            JOIN account_removal_generations AS lifetime
                              ON lifetime.account_id = account.id
                            WHERE account.id = $accountId COLLATE BINARY
                              AND account.is_enabled = 1
                              AND account.account_incarnation_id = $incarnation COLLATE BINARY
                              AND account.provider_kind = $providerKind COLLATE BINARY
                              AND account.primary_address = $primaryAddress COLLATE BINARY
                              AND lifetime.generation = $generation COLLATE BINARY
                              AND NOT EXISTS(SELECT 1 FROM account_removal_intents AS removing
                                  WHERE removing.account_id = account.id COLLATE BINARY)
                              AND NOT EXISTS(SELECT 1 FROM restored_account_reservations AS restored
                                  WHERE restored.account_id = account.id COLLATE BINARY);
                            """, cancellationToken, transaction,
                            ("$accountId", original.AccountId),
                            ("$incarnation", writer.AccountIncarnationId),
                            ("$providerKind", writer.ProviderKind.ToString()),
                            ("$primaryAddress", writer.PrimaryAddress),
                            ("$generation", witness.LocalAccountGeneration));
                        if (sameAccountGeneration != 1)
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,
                                "The original local account lifetime changed.");
                            return settled;
                        }
                        var retainedPayload = await ScalarAsync<string>(connection, $"""
                            SELECT COALESCE((SELECT payload FROM operation_queue
                            WHERE id = $operationId COLLATE BINARY
                              AND account_id = $accountId COLLATE BINARY
                              AND message_id = $messageId COLLATE BINARY
                              AND kind = $kind COLLATE BINARY
                              AND created_at_utc = $createdAt COLLATE BINARY
                              AND typeof(payload) = 'text'
                              AND length(CAST(payload AS BLOB)) BETWEEN 1 AND 65536
                              AND ({OrdinaryQueueOwnerSql})
                              AND ({OrdinaryQueueCreationWitnessSql})
                              AND ({QueueCreationIdentityExactMatchSql})
                              AND (CASE WHEN $transition = 'Pause' THEN status = 'pending'
                                        WHEN $transition = 'Resume' THEN status = 'paused'
                                        ELSE status IN ('pending','paused') END)
                              AND typeof(attempt_count) = 'integer' AND attempt_count = 0
                              AND last_attempt_at_utc IS NULL AND last_error IS NULL
                              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
                              AND undo_presentation_generation IS NULL
                              AND review_generation = 0), '');
                            """, cancellationToken, transaction,
                            ("$operationId", original.Id), ("$accountId", original.AccountId),
                            ("$messageId", messageId), ("$kind", original.Kind.ToString()),
                            ("$createdAt", FormatInstant(original.CreatedAt)),
                            ("$reservedAccount", LegacySampleMailboxIdentity.AccountId),
                            ("$transition", request.Transition.ToString()),
                            ("$creationIncarnationId", writer.AccountIncarnationId),
                            ("$creationProviderKind", writer.ProviderKind.ToString()),
                            ("$creationPrimaryAddress", writer.PrimaryAddress),
                            ("$creationPrincipalIssuer", writer.PrincipalIssuer),
                            ("$creationPrincipalSubject", writer.PrincipalSubject),
                            ("$creationPrincipalTenantId", writer.PrincipalTenantId),
                            ("$creationImapWriterGeneration", writer.ImapWriterGeneration),
                            ("$creationImapAuthorityDigest", writer.ImapAuthorityDigest));
                        if (retainedPayload is null ||
                            !string.Equals(Convert.ToHexStringLower(
                                SHA256.HashData(Encoding.UTF8.GetBytes(retainedPayload))),
                                witness.PayloadSha256, StringComparison.Ordinal))
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,
                                "The original queue payload or creation witness changed.");
                            return settled;
                        }
                        original = original with { SerializedPayload = retainedPayload };
                        var sourceRefusal = await ValidateOriginalCleaningMoveReplaySourceAsync(
                            connection,transaction,original,witness,cancellationToken);
                        if (sourceRefusal is not null)
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,sourceRefusal);
                            return settled;
                        }
                        var cancel=CreateOriginalCleaningReplayStatusCommand(connection,transaction);
                        // Keep the SAME caller-owned command through Commit and
                        // settled assignment, as on the original Move path.
                        await using var physicalCancel=RetainProfileSqlResource(cancel);
                        if (!await ExecuteOriginalCleaningReplayStatusAsync(cancel,physicalCancel,original,writer,
                            request.Transition,()=>enteredCancellation=true,cancellationToken))
                        {
                            settled = Result(MessageMoveEffectDisposition.NoEffect,
                                "The original queue was claimed, changed or already cancelled.",
                                enteredCancellation: true);
                            return settled;
                        }
                        await transaction.CommitAsync(cancellationToken);
                        settled = Result(MessageMoveEffectDisposition.Committed,
                            "The exact original provider replay status changed before entry.",
                            enteredCancellation: true);
                        return settled;
                    }
                    catch (Exception bodyFailure)
                    {
                        physicalTransaction.RecordBodyFailure(bodyFailure);
                        ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                        throw;
                    }
                }
                catch (Exception bodyFailure)
                {
                    physicalConnection.RecordBodyFailure(bodyFailure);
                    ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                    throw;
                }
            }
            catch (Exception bodyFailure)
            {
                physicalLease.RecordBodyFailure(bodyFailure);
                ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
                throw;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (settled is not null)
                return settled with { CleanupHeld = true, ReviewDetail = error.GetType().Name };
            return Result(enteredCancellation
                    ? MessageMoveEffectDisposition.Unconfirmed
                    : MessageMoveEffectDisposition.NoEffect,
                error.GetType().Name, cleanupHeld: true,
                enteredCancellation: enteredCancellation);
        }
    }
    private async Task<string?> ValidateOriginalCleaningMoveReplaySourceAsync(
        SqliteConnection connection, SqliteTransaction transaction, QueuedMailOperation original,
        OriginalCleaningReplayWitness witness, CancellationToken cancellationToken)
    {
        var route=witness.Route;
        var messageId=witness.MessageId;
                        RemoteMessageLocation location;
                        string? destinationPath = null;
                        try
                        {
            switch (original.Kind)
            {
                case MessageOperationKind.Move:
                    var move = ProviderNeutralMailOperationPayloads.Deserialize<MoveMailOperation>(original);
                    location = move.Message;
                    destinationPath = move.DestinationFolderProviderPath;
                    break;
                case MessageOperationKind.Archive:
                    var archive = ProviderNeutralMailOperationPayloads.Deserialize<ArchiveMailOperation>(original);
                    location = archive.Message;
                    destinationPath = archive.ArchiveFolderProviderPath;
                    break;
                default:
                    var delete = ProviderNeutralMailOperationPayloads.Deserialize<DeleteMailOperation>(original);
                    if (delete.Permanent)
                        return "A permanent provider deletion is not Cleaning replay cancellation.";
                    location = delete.Message;
                    break;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return "The retained original queue payload is unreadable: " + error.GetType().Name;
        }
        if (!string.Equals(location.FolderProviderPath,
                route.SourceFolderProviderPath, StringComparison.Ordinal) ||
            !string.Equals(location.ProviderMessageId,
                route.SourceProviderMessageId, StringComparison.Ordinal) ||
            location.UidValidity != route.SourceUidValidity ||
            destinationPath is not null && !string.Equals(destinationPath,
                route.DestinationFolderProviderPath, StringComparison.Ordinal))
            return "The original provider request differs from its admitted route.";


                        await RequireQueueCreationIdentityForInsertAsync(
                            connection, transaction, original, cancellationToken);
                        var message = await ReadSummaryAsync(connection, messageId,
                            cancellationToken, transaction);
                        if (message is null ||
                            !string.Equals(message.AccountId, original.AccountId,
                                StringComparison.Ordinal) ||
                            !string.Equals(message.LocalIncarnationToken,
                                witness.LocalIncarnationToken, StringComparison.Ordinal) ||
                            !string.Equals(message.FolderId,
                                witness.DestinationFolderId, StringComparison.Ordinal) ||
                            !string.Equals(message.ProviderMessageId ?? message.Id,
                                route.SourceProviderMessageId, StringComparison.Ordinal))
                        {
                            return "The original message row or destination changed.";
                        }
                        foreach (var folder in new[]
                        {
                            (Id: route.SourceFolderId, Kind: route.SourceFolderKind,
                                Path: route.SourceFolderProviderPath),
                            (Id: witness.DestinationFolderId,
                                Kind: route.DestinationFolderKind,
                                Path: route.DestinationFolderProviderPath)
                        })
                        {
                            var exists = await ScalarAsync<long>(connection, """
                                SELECT COUNT(*) FROM folders
                                WHERE id = $folderId COLLATE BINARY
                                  AND account_id = $accountId COLLATE BINARY
                                  AND kind = $kind COLLATE BINARY
                                  AND COALESCE(provider_path, name) = $path COLLATE BINARY;
                                """, cancellationToken, transaction,
                                ("$folderId", folder.Id), ("$accountId", original.AccountId),
                                ("$kind", folder.Kind.ToString()), ("$path", folder.Path));
                            if (exists != 1)
                            {
                                return "An original folder route changed.";
                            }
                        }
                        var placement = await ScalarAsync<string>(connection, """
                            SELECT generation FROM message_folder_placements
                            WHERE message_id = $messageId COLLATE BINARY;
                            """, cancellationToken, transaction, ("$messageId", messageId));
                        if (!string.Equals(placement,
                                witness.CommittedPlacementGeneration,
                                StringComparison.Ordinal))
                        {
                            return "The original local placement changed.";
                        }
        return null;
    }

    // The fixed SQL factory does not bind or retire the command. The actual
    // caller retains physical custody BEFORE parameters/factories and chooses
    // its own original transaction/known-result lifetime boundary.
    private SqliteCommand CreateOriginalCleaningReplayStatusCommand(
        SqliteConnection connection,SqliteTransaction transaction)
    {
        return CreateCommand(connection, $"""
                            UPDATE operation_queue SET status = $targetStatus,
                                last_attempt_at_utc = CASE WHEN $transition = 'Cancel'
                                    THEN $changedAt ELSE last_attempt_at_utc END,
                                last_error = CASE WHEN $transition = 'Cancel'
                                    THEN NULL ELSE last_error END,
                                available_at_utc = CASE
                                    WHEN $transition = 'Cancel' THEN NULL
                                    WHEN $transition = 'Resume' AND
                                        (available_at_utc IS NULL OR available_at_utc < $changedAt)
                                        THEN $changedAt
                                    ELSE available_at_utc END,
                                lease_owner = NULL, lease_expires_at_utc = NULL
                            WHERE id = $operationId COLLATE BINARY
                              AND account_id = $accountId COLLATE BINARY
                              AND message_id = $messageId COLLATE BINARY
                              AND kind = $kind COLLATE BINARY
                              AND created_at_utc = $createdAt COLLATE BINARY
                              AND typeof(payload) = 'text'
                              AND payload = $payload COLLATE BINARY
                              AND ({OrdinaryQueueOwnerSql})
                              AND ({OrdinaryQueueCreationWitnessSql})
                              AND ({QueueCreationIdentityExactMatchSql})
                              AND (CASE WHEN $transition = 'Pause' THEN status = 'pending'
                                        WHEN $transition = 'Resume' THEN status = 'paused'
                                        ELSE status IN ('pending','paused') END)
                              AND typeof(attempt_count) = 'integer' AND attempt_count = 0
                              AND last_attempt_at_utc IS NULL AND last_error IS NULL
                              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
                              AND undo_presentation_generation IS NULL
                              AND review_generation = 0
                              AND NOT EXISTS(SELECT 1 FROM provider_message_locations AS pending
                                  WHERE pending.account_id = operation_queue.account_id COLLATE BINARY
                                    AND pending.message_id = operation_queue.message_id COLLATE BINARY
                                    AND (pending.pending_operation_id IS NOT NULL OR
                                         pending.pending_destination_path IS NOT NULL))
                              AND NOT EXISTS(SELECT 1 FROM imap_destination_scan_intents AS scan
                                  WHERE (scan.account_id IS operation_queue.account_id
                                         AND scan.message_id IS operation_queue.message_id)
                                     OR scan.pending_operation_id IS operation_queue.id);
                            """, transaction);
    }

    private async Task<bool> ExecuteOriginalCleaningReplayStatusAsync(
        SqliteCommand cancel,ProfileSqlResourceRetirement<SqliteCommand> physicalCancel,
        QueuedMailOperation original,QueueCreationIdentity writer,OriginalCleaningReplayTransition transition,
        Action entered,CancellationToken cancellationToken)
    {
        var messageId=original.MessageId;
        try
        {
            AddParameter(cancel, "$operationId", original.Id);
            AddParameter(cancel, "$accountId", original.AccountId);
            AddParameter(cancel, "$messageId", messageId);
            AddParameter(cancel, "$kind", original.Kind.ToString());
            AddParameter(cancel, "$createdAt", FormatInstant(original.CreatedAt));
            AddParameter(cancel, "$payload", original.SerializedPayload);
            AddParameter(cancel, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
            AddParameter(cancel, "$transition", transition.ToString());
            AddParameter(cancel, "$targetStatus", transition switch
            {
                OriginalCleaningReplayTransition.Pause => "paused",
                OriginalCleaningReplayTransition.Resume => "pending",
                _ => "cancelled"
            });
            AddParameter(cancel, "$changedAt", FormatInstant(DateTimeOffset.UtcNow));
            AddQueueCreationIdentityParameters(cancel, writer);
            entered(); // SAME original-owned assignment before the real Execute.
            return await cancel.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        catch (Exception bodyFailure)
        {
            physicalCancel.RecordBodyFailure(bodyFailure);
            ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
            throw;
        }
    }

    // New per-message transaction bodies retire their command before the
    // common transaction Commit. A failure here is pre-Commit uncertainty;
    // only the common owner's retainCommitted callback acknowledges a result.
    private async Task<bool> WriteOriginalCleaningReplayStatusAsync(
        SqliteConnection connection,SqliteTransaction transaction,QueuedMailOperation original,
        QueueCreationIdentity writer,OriginalCleaningReplayTransition transition,
        Action entered,CancellationToken cancellationToken)
    {
        var cancel=CreateOriginalCleaningReplayStatusCommand(connection,transaction);
        await using var physicalCancel=RetainProfileSqlResource(cancel);
        return await ExecuteOriginalCleaningReplayStatusAsync(cancel,physicalCancel,original,writer,
            transition,entered,cancellationToken).ConfigureAwait(false);
    }

    public async Task<QueuedMailOperationSummary?> ReadExactCleaningReplaySummaryAsync(
        OriginalCleaningReplayWitness witness, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(witness);
        if ((witness.Version != 1 && !OriginalCleaningDurableFormat.IsReplayWitness(witness)) || witness.Writer is null ||
            witness.PayloadSha256 is not { Length: 64 }) return null;
        var page = await ReadExactCleaningReplaySummaryPageAsync([witness], cancellationToken);
        return page[0];
    }

    public Task<IReadOnlyList<QueuedMailOperationSummary?>> ReadExactCleaningReplaySummaryPageAsync(
        IReadOnlyList<OriginalCleaningReplayWitness> witnesses, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(witnesses);
        // Refuse an arbitrary public list before enumerating or allocating it.
        // Capture no more than one bounded page before the first await.
        var count = witnesses.Count;
        if (count is < 1 or > 128)
            throw new ArgumentException("One bounded page of original Cleaning witnesses is required.", nameof(witnesses));
        var page = new OriginalCleaningReplayWitness[count];
        var valid = new bool[count];
        for (var index = 0; index < count; index++)
        {
            page[index] = witnesses[index];
            valid[index] = IsBoundedCleaningReplayPageWitness(page[index]);
        }
        // Old witness1 keeps its exact 2,048-character boundary. Witness2
        // admits only the shared bounded width-successor shape; neither value
        // replaces the original SQL/writer/currentness checks below.
        if (!valid.Contains(true))
            return Task.FromResult<IReadOnlyList<QueuedMailOperationSummary?>>(new QueuedMailOperationSummary?[count]);
        cancellationToken.ThrowIfCancellationRequested();
        // Reserve the selected profile writer on this original entry. Its
        // acquisition Task remains the actual owner until the worker has been
        // registered with RunRetainedAsync or an intervening close refuses it.
        var acquisition = AcquireOperationLeaseAsync(cancellationToken);
        return ReadExactCleaningReplaySummaryPageOwnedAsync(page, valid,
            acquisition, cancellationToken);
    }

    private async Task<IReadOnlyList<QueuedMailOperationSummary?>> ReadExactCleaningReplaySummaryPageOwnedAsync(
        OriginalCleaningReplayWitness[] page, bool[] valid,
        Task<ProfileOwnedDatabaseLease> acquisition, CancellationToken cancellationToken)
    {
        var lifecycleLease = await acquisition.ConfigureAwait(false);
        await using var physicalLease = RetainProfileSqlResource(lifecycleLease);
        try
        {
            // RunRetainedAsync installs the original writer execution BEFORE
            // invoking the producer. Its drain can see a queued Task.Run, and
            // the physical lease is disposed only after that Task has joined.
            // SQLite's ADO async calls may execute synchronously, so SQL and
            // payload SHA work run on the worker rather than the caller UI.
            return await lifecycleLease.RunRetainedAsync(
                () => Task.Run(() => ReadExactCleaningReplaySummaryPageCoreAsync(
                    page, valid, cancellationToken), CancellationToken.None),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            physicalLease.RecordBodyFailure(error);
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
            throw;
        }
    }

    private async Task<IReadOnlyList<QueuedMailOperationSummary?>> ReadExactCleaningReplaySummaryPageCoreAsync(
        OriginalCleaningReplayWitness[] page, bool[] valid, CancellationToken cancellationToken)
    {
        await InitializeCoreAsync(cancellationToken);
        var connection = await OpenConnectionAsync(cancellationToken);
        await using var physicalConnection = RetainProfileSqlResource(connection);
        try
        {
            var results = new List<QueuedMailOperationSummary?>(page.Length);
            for (var index = 0; index < page.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(valid[index]
                    ? await ReadExactCleaningReplaySummaryCoreAsync(connection, page[index], cancellationToken)
                    : null);
            }
            return results;
        }
        catch (Exception error)
        {
            physicalConnection.RecordBodyFailure(error);
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
            throw;
        }
    }

    private static bool IsBoundedCleaningReplayPageWitness(OriginalCleaningReplayWitness? witness)
    {
        if (witness?.Version == OriginalCleaningDurableFormat.ReplayWitnessVersion)
            return OriginalCleaningDurableFormat.IsReplayWitness(witness);
        static bool Required(string? value) =>
            value is { Length: > 0 and <= 2_048 } && !string.IsNullOrWhiteSpace(value);
        static bool Optional(string? value) => value is null || value.Length <= 2_048;

        if (witness is not { Version: 1, Writer: not null, Route: not null } ||
            witness.Kind is not (MessageOperationKind.Move or MessageOperationKind.Archive or MessageOperationKind.Delete) ||
            witness.CreatedAtUtc.Offset != TimeSpan.Zero ||
            !Required(witness.QueueOperationId) || !Required(witness.AccountId) ||
            !Required(witness.MessageId) || !Required(witness.DestinationFolderId) ||
            !Required(witness.LocalIncarnationToken) || !Required(witness.LocalAccountGeneration) ||
            !Required(witness.CommittedPlacementGeneration) ||
            witness.PayloadSha256 is not { Length: 64 } hash ||
            hash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            return false;

        var writer = witness.Writer;
        var route = witness.Route;
        return Enum.IsDefined(writer.ProviderKind) &&
            Enum.IsDefined(route.SourceFolderKind) && Enum.IsDefined(route.DestinationFolderKind) &&
            Required(writer.AccountId) && writer.AccountId == witness.AccountId &&
            Required(writer.AccountIncarnationId) && Required(writer.PrimaryAddress) &&
            Optional(writer.PrincipalIssuer) && Optional(writer.PrincipalSubject) &&
            Optional(writer.PrincipalTenantId) && Optional(writer.ImapWriterGeneration) &&
            Optional(writer.ImapAuthorityDigest) && Required(route.SourceFolderId) &&
            Required(route.SourceFolderProviderPath) && Required(route.SourceProviderMessageId) &&
            Required(route.DestinationFolderProviderPath) &&
            (writer.ProviderKind == MailProviderKind.ImapSmtp
                ? witness.CommittedImapSourceLocation is { } source &&
                  Required(source.FolderProviderPath) && Required(source.ProviderMessageId) &&
                  source.FolderProviderPath == route.SourceFolderProviderPath &&
                  source.ProviderMessageId == route.SourceProviderMessageId
                : witness.CommittedImapSourceLocation is null);
    }

    private sealed record OriginalCleaningQueueProof(string QueueOperationId,MessageOperationKind Kind,
        string AccountId,string MessageId,DateTimeOffset CreatedAtUtc,string PayloadSha256,QueueCreationIdentity Writer);
    private sealed record OriginalCleaningQueueRow(QueuedMailOperationSummary Summary,string Payload);

    private async Task<QueuedMailOperationSummary?> ReadExactCleaningReplaySummaryCoreAsync(
        SqliteConnection connection, OriginalCleaningReplayWitness witness, CancellationToken cancellationToken) =>
        (await ReadExactOriginalCleaningQueueRowAsync(connection,new(witness.QueueOperationId,witness.Kind,
            witness.AccountId,witness.MessageId,witness.CreatedAtUtc,witness.PayloadSha256,witness.Writer),
            null,cancellationToken).ConfigureAwait(false))?.Summary;

    // ONE original fixed queue projection/SHA/physical reader, for distinct
    // typed Read and Move entry adapters. No public proof/issuer factory.
    private async Task<OriginalCleaningQueueRow?> ReadExactOriginalCleaningQueueRowAsync(
        SqliteConnection connection,OriginalCleaningQueueProof proof,SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, $"""
            SELECT {QueueSummaryProjection}, payload FROM operation_queue
            WHERE id = $operationId COLLATE BINARY
              AND account_id = $accountId COLLATE BINARY
              AND message_id = $messageId COLLATE BINARY
              AND kind = $kind COLLATE BINARY
              AND created_at_utc = $createdAt COLLATE BINARY
              AND typeof(payload) = 'text'
              AND length(CAST(payload AS BLOB)) BETWEEN 1 AND 65536
              AND (({OrdinaryQueueOwnerSql}) OR
                   (status IN ('completed','cancelled')
                    AND operation_queue.account_id <> $reservedAccount COLLATE BINARY
                    AND NOT EXISTS(SELECT 1 FROM messages AS conflicting_owner
                        WHERE conflicting_owner.id = operation_queue.message_id COLLATE BINARY
                          AND conflicting_owner.account_id <> operation_queue.account_id COLLATE BINARY)))
              AND ({QueueCreationIdentityExactMatchSql})
              AND status IN ('pending','paused','processing','review_required',
                  'conflict','completed','cancelled')
            LIMIT 2;
            """,transaction);
        await using var physicalCommand = RetainProfileSqlResource(command);
        try
        {
            AddSummaryParameters(command);
            AddParameter(command, "$operationId", proof.QueueOperationId);
            AddParameter(command, "$accountId", proof.AccountId);
            AddParameter(command, "$messageId", proof.MessageId);
            AddParameter(command, "$kind", proof.Kind.ToString());
            AddParameter(command, "$createdAt", FormatInstant(proof.CreatedAtUtc));
            AddQueueCreationIdentityParameters(command, proof.Writer);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () =>
                await command.ExecuteReaderAsync(cancellationToken));
            await using var physicalReader = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var result = ReadQueueSummary(reader);
                var payload = reader.GetString(20);
                if (!string.Equals(Convert.ToHexStringLower(
                    SHA256.HashData(Encoding.UTF8.GetBytes(payload))),
                    proof.PayloadSha256, StringComparison.Ordinal) ||
                    await reader.ReadAsync(cancellationToken)) return null;
                // Terminal status is a historical fact. Queue-changing controls
                // still require the current selected writer at their own entry.
                return new OriginalCleaningQueueRow(result.QueueStatus is "completed" or "cancelled"
                    ? result with { IdentityAvailable = true } : result,payload);
            }
            catch (Exception error)
            {
                physicalReader.RecordBodyFailure(error);
                ProfileMutationDomain.RecordCurrentBodyFailure(error);
                throw;
            }
        }
        catch (Exception error)
        {
            physicalCommand.RecordBodyFailure(error);
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
            throw;
        }
    }
}
