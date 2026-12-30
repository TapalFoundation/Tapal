using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<RuleApplyResult> ApplyMailRulePlanAsync(
        IRetainedMailRuleDocumentAdmission admission,
        RuleApplyMessagePlan plan,
        CancellationToken cancellationToken) =>
        Task.FromException<RuleApplyResult>(new InvalidOperationException(
            "Rule Apply requires an explicit retained selected-account admission route."));

    public async Task<RuleApplyResult> ApplyMailRulePlanAsync(
        IRetainedMailRuleDocumentAdmission admission,
        RuleApplyMessagePlan plan,
        IQueueCreationIdentityAdmission? queueAdmission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(plan.ExpectedMessage);
        ArgumentNullException.ThrowIfNull(plan.ExpectedSourceFolder);
        ArgumentNullException.ThrowIfNull(plan.Actions);
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.ExpectedMessage.To is null || plan.ExpectedMessage.Cc is null ||
            string.IsNullOrWhiteSpace(plan.ExpectedMessage.Id) ||
            string.IsNullOrWhiteSpace(plan.ExpectedMessage.AccountId) ||
            string.IsNullOrWhiteSpace(plan.ExpectedMessage.FolderId) ||
            plan.Actions.Count is < 1 or > 4096)
            throw new ArgumentException("The rule Apply plan is incomplete.", nameof(plan));

        // The UI may mutate its collection while a lease is awaited. Capture all
        // caller-owned sequence storage before acquiring any authority.
        var expected = plan.ExpectedMessage with
        {
            To = Array.AsReadOnly(plan.ExpectedMessage.To.ToArray()),
            Cc = Array.AsReadOnly(plan.ExpectedMessage.Cc.ToArray())
        };
        var proposed = Array.AsReadOnly(plan.Actions.Select(action => action ??
            throw new ArgumentException("The rule Apply plan contains a missing action.", nameof(plan))).ToArray());
        var creationIdentity = plan.CreationIdentity;

        // Fixed ordering: rules file → selected account writer (when queueing)
        // → mail-store lifecycle → immediate SQL transaction. Both bound issuers
        // retain their owners through the whole-plan commit; a typed claim alone
        // never authorizes a first provider queue insert.
        IRetainedMailRuleDocumentOperation? document = null;
        IDisposable? retainedAccount = null;
        Tapal.Core.Contracts.IProfileMutationExecution? lifecycleLeaseExecution = null; ProfileOwnedDatabaseLease? lifecycleLease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        RuleApplyResult? acknowledged = null;
        Exception? primaryFailure = null;
        try
        {
            document = RetainRuleDocumentOperation(admission);
            retainedAccount = queueAdmission is null ? null :
                (Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
                    throw new InvalidOperationException("This mail store has no bound queue identity issuer."))
                    .RetainOperation(queueAdmission, expected.AccountId);
            if (queueAdmission is not null && queueAdmission.Identity != creationIdentity)
                return Declined(RuleApplyDisposition.Held);
            lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
            lifecycleLeaseExecution = lifecycleLease.EnterExecution();
            await InitializeCoreAsync(cancellationToken);
            connection = await OpenConnectionAsync(cancellationToken);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));

            var current = await ReadSummaryAsync(connection, expected.Id, cancellationToken, transaction);
            if (current is null || !SameRuleMatchSource(expected, current))
                return Declined(RuleApplyDisposition.Stale);
            if (LegacySampleMailboxIdentity.IsReservedAccountId(current.AccountId))
                return Declined(RuleApplyDisposition.Conflict);

            MailProviderKind providerKind;
            {
                var account = CreateCommand(connection,
                    "SELECT provider_kind FROM accounts WHERE id = $accountId;", transaction);
                await using var profilePhysical1 = RetainProfileSqlResource(account);
                try
                {
                    AddParameter(account, "$accountId", current.AccountId);
                    var value = await account.ExecuteScalarAsync(cancellationToken) as string;
                    if (value is null || !Enum.TryParse(value, out providerKind) ||
                        !Enum.IsDefined(providerKind))
                        return Declined(RuleApplyDisposition.Stale);
                }
                catch (Exception profileBodyFailure)
                {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            var providerReplay = providerKind is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph or
                MailProviderKind.ImapSmtp;
            if (providerKind != plan.ExpectedProviderKind)
                return Declined(RuleApplyDisposition.Stale);

            IReadOnlyList<MailFolder> folders;
            {
                var folderQuery = CreateCommand(connection, """
                SELECT id, account_id, name, kind, provider_path, total_count, unread_count
                FROM folders WHERE account_id = $accountId;
                """, transaction);
                await using var profilePhysical2 = RetainProfileSqlResource(folderQuery);
                try
                {
                    AddParameter(folderQuery, "$accountId", current.AccountId);
                    folders = await ReadFoldersAsync(folderQuery, cancellationToken);
                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            var byFolderId = folders.ToDictionary(folder => folder.Id, StringComparer.Ordinal);
            if (!byFolderId.TryGetValue(current.FolderId, out var sourceFolder) ||
                !SameRuleSourceFolder(plan.ExpectedSourceFolder, sourceFolder))
                return Declined(RuleApplyDisposition.Stale);

            IReadOnlyList<MailLabel> labels;
            {
                var labelQuery = CreateCommand(connection, """
                SELECT id, account_id, name, color, provider_path
                FROM labels WHERE account_id = $accountId;
                """, transaction);
                await using var profilePhysical3 = RetainProfileSqlResource(labelQuery);
                try
                {
                    AddParameter(labelQuery, "$accountId", current.AccountId);
                    labels = await ReadLabelsAsync(labelQuery, cancellationToken);
                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            var byLabelId = labels.ToDictionary(label => label.Id, StringComparer.Ordinal);

            string? activeRun;
            {
                var runQuery = CreateCommand(connection, """
                SELECT active.run_fingerprint
                FROM local_import_active_thunderbird_runs AS active
                JOIN local_import_source_runs AS source ON source.run_fingerprint = active.run_fingerprint
                JOIN accounts AS account ON account.id = active.account_id
                WHERE active.account_id = $account AND active.is_active = 1
                  AND source.target_account_id = active.account_id
                  AND source.kind = 2 AND account.provider_kind = 'ThunderbirdImport';
                """, transaction);
                await using var profilePhysical4 = RetainProfileSqlResource(runQuery);
                try
                {
                    AddParameter(runQuery, "$account", current.AccountId);
                    activeRun = await runQuery.ExecuteScalarAsync(cancellationToken) as string;
                }
                catch (Exception profileBodyFailure)
                {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            var activeRuns = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [current.AccountId] = activeRun
            };

            // The issuer reuses the exact UI preview engine over its retained whole
            // document. A changed earlier StopProcessing rule or target metadata
            // cannot be reduced to a check of only the selected rule.
            var fresh = document.PreviewSafeActions(current, providerKind, byFolderId, byLabelId, activeRuns);
            if (fresh.Count != proposed.Count || !fresh.SequenceEqual(proposed))
                return Declined(RuleApplyDisposition.Conflict);

            var sourcePath = sourceFolder.ProviderPath ?? sourceFolder.Name;
            if (providerReplay && (string.IsNullOrWhiteSpace(sourcePath) ||
                                   string.IsNullOrWhiteSpace(current.ProviderMessageId)))
                return Declined(RuleApplyDisposition.Conflict);
            var originalLocation = providerReplay
                ? new RemoteMessageLocation(sourcePath, current.ProviderMessageId!)
                : null;

            // Validate and serialize every provider payload before the first SQL
            // projection. The transaction's current source, not a stale UI fallback,
            // supplies the provider location for every ordered action.
            var operations = new QueuedMailOperation?[fresh.Count];
            var operationKinds = new MessageOperationKind?[fresh.Count];
            var createdAt = DateTimeOffset.UtcNow;
            for (var index = 0; index < fresh.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var action = fresh[index];
                object? payload = null;
                MessageOperationKind? kind = null;
                switch (action.Kind)
                {
                    case RuleApplyActionKind.MarkRead when providerReplay:
                        kind = MessageOperationKind.MarkRead;
                        payload = new MarkReadMailOperation(originalLocation!, true);
                        break;
                    case RuleApplyActionKind.Flag when providerReplay:
                        kind = MessageOperationKind.Flag;
                        payload = new FlagMailOperation(originalLocation!, true);
                        break;
                    case RuleApplyActionKind.MoveToFolder:
                        if (action.TargetId is null || !byFolderId.TryGetValue(action.TargetId, out var destination))
                            return Declined(RuleApplyDisposition.Conflict);
                        if (providerReplay)
                        {
                            var destinationPath = destination.ProviderPath ?? destination.Name;
                            if (string.IsNullOrWhiteSpace(destinationPath))
                                return Declined(RuleApplyDisposition.Conflict);
                            switch (destination.Kind)
                            {
                                case WellKnownFolder.Trash:
                                    kind = MessageOperationKind.Delete;
                                    payload = new DeleteMailOperation(originalLocation!, Permanent: false);
                                    break;
                                case WellKnownFolder.Archive:
                                    kind = MessageOperationKind.Archive;
                                    payload = new ArchiveMailOperation(originalLocation!, destinationPath);
                                    break;
                                default:
                                    kind = MessageOperationKind.Move;
                                    payload = new MoveMailOperation(originalLocation!, destinationPath);
                                    break;
                            }
                        }
                        break;
                    case RuleApplyActionKind.ApplyLabel:
                        if (action.TargetId is null || !byLabelId.TryGetValue(action.TargetId, out var label))
                            return Declined(RuleApplyDisposition.Conflict);
                        if ((providerKind is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph) &&
                            !string.IsNullOrWhiteSpace(label.ProviderPath))
                        {
                            kind = MessageOperationKind.ApplyLabel;
                            payload = new LabelMailOperation(originalLocation!, label.ProviderPath, label.Name);
                        }
                        break;
                }
                if (kind is not { } selectedKind) continue;
                operationKinds[index] = selectedKind;
                operations[index] = new QueuedMailOperation(
                    Id: $"{selectedKind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
                    Kind: selectedKind,
                    AccountId: current.AccountId,
                    MessageId: current.Id,
                    CreatedAt: createdAt.AddTicks(index),
                    SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(selectedKind, payload!),
                    AttemptCount: 0) { CreationIdentity = creationIdentity };
            }

            // One message plan commits as a unit. A real queued action must also
            // have the live issuer-owned writer retained across this whole SQL commit.
            // Keep the existing typed SQL claim and per-INSERT checks as separate fences.
            if (operations.FirstOrDefault(operation => operation is not null) is { } firstQueuedOperation)
            {
                if (retainedAccount is null || queueAdmission?.Identity != creationIdentity)
                    return Declined(RuleApplyDisposition.Held);
                try
                {
                    await RequireQueueCreationIdentityForInsertAsync(
                        connection, transaction, firstQueuedOperation, cancellationToken);
                }
                catch (InvalidOperationException)
                {
                    return Declined(RuleApplyDisposition.Held);
                }
            }

            // Rule Apply is one transaction. Hold the whole plan before its first
            // queue insert or local projection if an IMAP move has an unresolved
            // predecessor or a non-unique/stale confirmed source route.
            if (providerKind == MailProviderKind.ImapSmtp)
            {
                var moveCount = 0;
                foreach (var queued in operations)
                {
                    if (queued is null || queued.Kind is not (MessageOperationKind.Move or
                        MessageOperationKind.Restore or MessageOperationKind.Archive or
                        MessageOperationKind.Delete))
                        continue;
                    if (++moveCount > 1)
                        return Declined(RuleApplyDisposition.Held);
                    try
                    {
                        await AdmitDirectImapLocationChangingEnqueueAsync(
                            connection, transaction, queued, cancellationToken);
                    }
                    catch (Exception error) when (error is ImapQueuedMoveNeedsReviewException or
                        ProviderMessageLocationUncertainException)
                    {
                        return Declined(RuleApplyDisposition.Held);
                    }
                }
            }

            var receipts = new List<RuleApplyActionReceipt>(fresh.Count);
            var projectedFolderId = current.FolderId;
            var recount = false;
            for (var index = 0; index < fresh.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var action = fresh[index];
                var operation = operations[index];
                if (operation is not null)
                    await InsertFreshMessageOperationAsync(connection, transaction, operation, cancellationToken);
                string? previousFolderId = null;
                switch (action.Kind)
                {
                    case RuleApplyActionKind.MarkRead:
                        await ExecuteNonQueryAsync(connection,
                            "UPDATE messages SET is_read = 1 WHERE id = $id AND account_id = $account;",
                            cancellationToken, transaction, ("$id", current.Id), ("$account", current.AccountId));
                        recount = true;
                        break;
                    case RuleApplyActionKind.Flag:
                        await ExecuteNonQueryAsync(connection,
                            "UPDATE messages SET is_flagged = 1 WHERE id = $id AND account_id = $account;",
                            cancellationToken, transaction, ("$id", current.Id), ("$account", current.AccountId));
                        break;
                    case RuleApplyActionKind.MoveToFolder:
                        previousFolderId = projectedFolderId;
                        projectedFolderId = action.TargetId!;
                        await PreserveInitialProviderLocationAsync(connection, transaction,
                            current.AccountId, current.Id, cancellationToken);
                        await ExecuteNonQueryAsync(connection,
                            "UPDATE messages SET folder_id = $folder WHERE id = $id AND account_id = $account;",
                            cancellationToken, transaction, ("$folder", projectedFolderId),
                            ("$id", current.Id), ("$account", current.AccountId));
                        recount = true;
                        break;
                    case RuleApplyActionKind.ApplyLabel:
                        // Repeated ApplyLabel actions remain idempotent within this
                        // transaction, but a retained foreign/orphan link holds the
                        // entire rule plan before it can change message history.
                        if (!await IsVerifiedMessageLabelPresentAsync(
                                connection, transaction, current.Id, action.TargetId!, cancellationToken))
                            await ExecuteNonQueryAsync(connection, """
                                INSERT INTO message_labels (message_id, label_id)
                                VALUES ($messageId, $labelId);
                                """, cancellationToken, transaction,
                                ("$messageId", current.Id), ("$labelId", action.TargetId));
                        break;
                    default:
                        throw new InvalidDataException("The admitted rule action is unsupported.");
                }
                receipts.Add(new RuleApplyActionReceipt(action.RuleId, action.Kind,
                    operation?.Id, operationKinds[index], previousFolderId));
            }
            if (recount)
                await RecalculateFolderCountsAsync(connection, current.AccountId, cancellationToken, transaction);
            // Freeze the exact whole-plan receipt before commit. Only a
            // successfully returned commit await sets acknowledgment authority;
            // a thrown or canceled commit remains unconfirmed.
            var staged = new RuleApplyResult(RuleApplyDisposition.Applied,
                Array.AsReadOnly(receipts.ToArray()));
            await transaction.CommitAsync(cancellationToken);
            acknowledged = staged;
            return staged;
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); primaryFailure = error; throw; }
        finally
        {
            // Reverse acquisition order, attempting every cleanup even if an
            // earlier disposal fails. Preserve the first cleanup fault. A
            // primary/ambiguous commit failure is never replaced by a receipt.
            Exception? cleanupFailure = null;
            if (transaction is not null) try { RetireProfileSqlResourceSynchronously(transaction); } catch (Exception error) { cleanupFailure ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { cleanupFailure ??= error; }
            if (lifecycleLease is not null) try { lifecycleLeaseExecution?.Dispose(); lifecycleLeaseExecution = null; await lifecycleLease.DisposeAsync(); } catch (Exception error) { cleanupFailure ??= error; }
            if (retainedAccount is not null) try { retainedAccount.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
            if (document is not null) try { document.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
            if (primaryFailure is null && cleanupFailure is not null)
            {
                if (acknowledged is not null)
                    throw new RuleApplyAcknowledgedException(acknowledged, cleanupFailure);
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private static bool SameRuleMatchSource(MailMessageSummary expected, MailMessageSummary current) =>
        // This comparison runs inside the original immediate transaction,
        // before any action. Matching text IDs never prove the original row.
        IsValidMessageIncarnation(expected.LocalIncarnationToken) &&
        string.Equals(expected.LocalIncarnationToken, current.LocalIncarnationToken, StringComparison.Ordinal) &&
        string.Equals(expected.Id, current.Id, StringComparison.Ordinal) &&
        string.Equals(expected.AccountId, current.AccountId, StringComparison.Ordinal) &&
        string.Equals(expected.FolderId, current.FolderId, StringComparison.Ordinal) &&
        string.Equals(expected.ProviderMessageId, current.ProviderMessageId, StringComparison.Ordinal) &&
        string.Equals(expected.From, current.From, StringComparison.Ordinal) &&
        expected.To.SequenceEqual(current.To, StringComparer.Ordinal) &&
        expected.Cc.SequenceEqual(current.Cc, StringComparer.Ordinal) &&
        string.Equals(expected.Subject, current.Subject, StringComparison.Ordinal) &&
        string.Equals(expected.BodyPreview, current.BodyPreview, StringComparison.Ordinal) &&
        expected.Date == current.Date &&
        expected.HasKnownDate == current.HasKnownDate &&
        expected.IsRead == current.IsRead &&
        expected.IsFlagged == current.IsFlagged &&
        expected.HasAttachments == current.HasAttachments &&
        string.Equals(expected.ThreadId, current.ThreadId, StringComparison.Ordinal);

    private static bool SameRuleSourceFolder(MailFolder expected, MailFolder current) =>
        string.Equals(expected.Id, current.Id, StringComparison.Ordinal) &&
        string.Equals(expected.AccountId, current.AccountId, StringComparison.Ordinal) &&
        string.Equals(expected.Name, current.Name, StringComparison.Ordinal) &&
        expected.Kind == current.Kind &&
        string.Equals(expected.ProviderPath, current.ProviderPath, StringComparison.Ordinal);

    private static RuleApplyResult Declined(RuleApplyDisposition disposition) => new(disposition, []);
}
