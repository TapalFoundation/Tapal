using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<DraftPublicationResult> PublishDraftOperationAsync(
        QueuedMailOperation operation, string draftFolderId, CancellationToken cancellationToken)
    {
        // The complete original request and attachment bytes are privately owned
        // before the first await. No caller list can change the prepared plan.
        var captured = CaptureDraftPayload(operation, draftFolderId, cancellationToken);
        try { return PublishCapturedDraftOperationAsync(captured, null, cancellationToken); }
        catch { captured.Dispose(); throw; }
    }

    public Task<DraftPublicationResult> PublishDraftOperationAsync(
        QueuedMailOperation operation, string draftFolderId,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationResult>(new InvalidOperationException(
            "A general selected-account admission cannot publish an original draft."));

    public Task<DraftPublicationResult> PublishDraftOperationAsync(
        QueuedMailOperation operation, string draftFolderId,
        IDraftPublicationCreationAdmission admission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        var captured = CaptureDraftPayload(operation, draftFolderId, cancellationToken);
        try { return PublishCapturedDraftOperationAsync(captured, admission, cancellationToken); }
        catch { captured.Dispose(); throw; }
    }

    private async Task<DraftPublicationResult> PublishCapturedDraftOperationAsync(
        OwnedDraftPayload captured, IDraftPublicationCreationAdmission? admission, CancellationToken ct)
    {
        IDisposable? retainedWriter = null;
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? prepare = null;
        SqliteTransaction? finish = null;
        Exception? primaryFailure = null;
        DraftPublicationResult? acknowledged = null;
        try
        {
            var operation = captured.Operation;
            if (admission is not null)
            {
                var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
                    throw new InvalidOperationException("This mail store has no bound queue identity issuer.");
                retainedWriter = issuer.RetainDraftOperation(admission, operation.AccountId,
                    operation.Id, operation.MessageId!);
                if (admission.Identity != operation.CreationIdentity ||
                    admission.OperationId != operation.Id || admission.MessageId != operation.MessageId)
                    throw new InvalidOperationException("The live draft admission differs from the original operation.");
            }
            var fingerprint = ComputeDraftPublicationFingerprint(captured, ct);
            var identity = new DraftPublicationIdentity(operation.AccountId, operation.Id,
                operation.MessageId!, captured.FolderId, fingerprint.Version, fingerprint.Sha256);
            // The historical sample account has no authenticated creation receipt.
            // Refuse publication before any database or blob operation, including
            // retries of a caller-supplied draft intent.
            if (LegacySampleMailboxIdentity.IsReservedAccountId(operation.AccountId))
            {
                acknowledged = new(DraftPublicationWriteKind.NotAdmitted, identity, DraftPublicationReason.ScopeMismatch);
                return acknowledged;
            }
            var projection = CreateDraftPublicationProjection(captured, ct);
            lease = await AcquireOperationLeaseAsync(ct);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(ct);
            connection = await OpenConnectionAsync(ct);
            await RequireDeletionForeignKeysAsync(connection, ct);
            prepare = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));

            var prior = await ReadDraftPublicationInTransactionAsync(connection, prepare,
                operation.AccountId, operation.Id, ct);
            if (prior is not null)
            {
                await RequireExclusiveDraftCancellationHistoryAsync(connection, prepare, prior.Identity,
                    journalObserved: true, ct);
                var observed = ExistingDraftPublicationResult(prior, identity, captured, fingerprint, ct);
                if (observed.Kind == DraftPublicationWriteKind.Pending && prior.Blobs.Count == 0)
                {
                    if (retainedWriter is null)
                    {
                        acknowledged = new(DraftPublicationWriteKind.NotAdmitted, identity, DraftPublicationReason.ScopeChanged);
                        return acknowledged;
                    }
                    // A complete zero-attachment plan has no native file to
                    // adopt or republish. The original request, current scope
                    // and all historical identity reservations still have to
                    // pass before its first aggregate insertion.
                    acknowledged = await FinishPlannedEmptyDraftAsync(connection, prepare,
                        prior, captured, fingerprint, identity, projection, ct);
                    return acknowledged;
                }
                acknowledged = observed;
                return acknowledged;
            }
            // The account-scoped reader never leaks a foreign receipt. The
            // global primary-key collision is still an explicit request conflict.
            if (await ScalarAsync<long>(connection,
                "SELECT EXISTS(SELECT 1 FROM draft_publications WHERE operation_id = $id);",
                ct, prepare, ("$id", operation.Id)) != 0)
            {
                acknowledged = new(DraftPublicationWriteKind.Conflict, identity, DraftPublicationReason.PlanMismatch);
                return acknowledged;
            }

            // A committed pre-preparation cancellation permanently prevents the
            // original operation from acquiring a plan. Read the exact scoped
            // binding before live-scope admission or private blob naming.
            var cancellation = await ReadDraftPreparationCancellationAsync(connection, prepare,
                operation.AccountId, operation.Id, ct);
            if (cancellation is not null)
            {
                await RequireExclusiveDraftCancellationHistoryAsync(connection, prepare, cancellation.Identity,
                    journalObserved: false, ct);
                acknowledged = ExactDraftPreparationCancellation(cancellation, identity, captured, fingerprint)
                    ? new(DraftPublicationWriteKind.Held, identity, DraftPublicationReason.Cancelled)
                    : new(DraftPublicationWriteKind.Conflict, identity, DraftPublicationReason.PlanMismatch);
                return acknowledged;
            }
            if (await ScalarAsync<long>(connection,
                "SELECT EXISTS(SELECT 1 FROM draft_preparation_cancellations WHERE operation_id = $id);",
                ct, prepare, ("$id", operation.Id)) != 0)
            {
                acknowledged = new(DraftPublicationWriteKind.Conflict, identity, DraftPublicationReason.PlanMismatch);
                return acknowledged;
            }

            // Typed v2 creation binding cannot prove the original private
            // credential locator or writer generation after recovery.
            if (retainedWriter is null)
            {
                acknowledged = new(DraftPublicationWriteKind.NotAdmitted, identity, DraftPublicationReason.ScopeChanged);
                return acknowledged;
            }
            var scopeAdmission = await InspectDraftPublicationScopeAsync(connection, prepare, captured, null, ct);
            if (scopeAdmission.Reason is { } scopeReason)
            {
                acknowledged = new(DraftPublicationWriteKind.NotAdmitted, identity, scopeReason);
                return acknowledged;
            }
            var scope = scopeAdmission.Scope ?? throw InvalidDraftPublicationCommand();
            // A new Planned journal is durable queue-adjacent evidence. Admit
            // the provider-issued creation witness against the current account
            // lifetime under this same immediate transaction, before any plan.
            await RequireQueueCreationIdentityForInsertAsync(
                connection, prepare, operation, ct);
            var publicationToken = Guid.NewGuid().ToString("N");
            var plans = new List<DraftBlobPublication>(captured.Payload.Draft.Attachments.Count);
            for (var ordinal = 0; ordinal < captured.Payload.Draft.Attachments.Count; ordinal++)
            {
                ct.ThrowIfCancellationRequested();
                var attachment = captured.Payload.Draft.Attachments[ordinal];
                plans.Add(AttachmentBlobStore.PlanDraftAttachment(publicationToken, ordinal,
                    attachment.FileName, attachment.ContentType, attachment.Content));
            }
            ct.ThrowIfCancellationRequested();
            var freshness = await InspectDraftPublicationFreshnessAsync(connection, prepare, captured, plans, null, ct);
            if (freshness is { } occupied)
            {
                acknowledged = new(DraftPublicationWriteKind.NotAdmitted, identity, occupied);
                return acknowledged;
            }
            var preparedAt = DateTimeOffset.UtcNow;
            await InsertDraftPublicationPlanAsync(connection, prepare, captured, fingerprint, scope,
                publicationToken, preparedAt, plans, ct);
            var prepared = await ReadDraftPublicationInTransactionAsync(connection, prepare,
                operation.AccountId, operation.Id, ct);
            if (prepared is null || prepared.Kind != DraftPublicationObservationKind.Planned || !prepared.IsCurrent ||
                !DraftPublicationBindingMatches(prepared, captured, identity, fingerprint, scope,
                    publicationToken, preparedAt, plans))
                throw InvalidDraftPublicationCommand();
            await prepare.CommitAsync(ct);
            // The complete journal and every ordinal are durable before any file
            // publication. A failure below leaves retained Planned evidence.
            for (var ordinal = 0; ordinal < plans.Count; ordinal++)
            {
                ct.ThrowIfCancellationRequested();
                var bytes = captured.Payload.Draft.Attachments[ordinal].Content;
                await blobStore.PublishDraftBlobAsync(plans[ordinal], bytes, ct);
                await VerifyDraftPublicationBlobAsync(plans[ordinal], bytes, ct);
            }

            finish = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            var current = await ReadDraftPublicationInTransactionAsync(connection, finish,
                operation.AccountId, operation.Id, ct);
            if (current is null || !DraftPublicationBindingMatches(current, captured, identity, fingerprint,
                scope, publicationToken, preparedAt, plans))
                throw InvalidDraftPublicationCommand();
            if (current.Kind != DraftPublicationObservationKind.Planned)
            {
                acknowledged = ExistingDraftPublicationResult(current, identity, captured, fingerprint, ct);
                return acknowledged;
            }
            DraftPublicationReason? held = current.IsCurrent ? null : DraftPublicationReason.ScopeChanged;
            if (held is null)
            {
                var finalScope = await InspectDraftPublicationScopeAsync(connection, finish, captured, scope, ct);
                held = finalScope.Reason;
                if (held is null && finalScope.Scope != scope) held = DraftPublicationReason.ScopeMismatch;
            }
            if (held is null)
                held = await InspectDraftPublicationFreshnessAsync(connection, finish, captured, plans, operation.Id, ct);
            if (held is null && !await IsCurrentDraftCreationIdentityAsync(connection, finish, operation, ct))
                held = DraftPublicationReason.ScopeChanged;

            if (held is null)
            {
                // Scope authority is checked before these own writes invalidate
                // the witness. Do not renew it or demand currentness afterward.
                await WriteFreshDraftAggregateAsync(connection, finish, captured, plans, projection, ct);
            }
            await FinishDraftPublicationAsync(connection, finish, identity, held, ct);
            var terminal = await ReadDraftPublicationInTransactionAsync(connection, finish,
                operation.AccountId, operation.Id, ct);
            if (terminal is null || terminal.IsCurrent || terminal.HoldReason != held ||
                terminal.Kind != (held is null ? DraftPublicationObservationKind.Committed : DraftPublicationObservationKind.Held) ||
                !DraftPublicationBindingMatches(terminal, captured, identity, fingerprint, scope,
                    publicationToken, preparedAt, plans))
                throw InvalidDraftPublicationCommand();
            var staged = new DraftPublicationResult(held is null ? DraftPublicationWriteKind.Committed : DraftPublicationWriteKind.Held,
                identity, held);
            await finish.CommitAsync(ct);
            // Assignment precedes every cleanup. A commit exception never reaches
            // this acknowledgement; observe that uncertain result by original ID.
            acknowledged = staged;
            return staged;
        }
        catch (Exception exception) { ProfileMutationDomain.RecordCurrentBodyFailure(exception); primaryFailure = exception; throw; }
        finally
        {
            Exception? cleanupFailure = null;
            if (finish is not null) try { await RetireProfileSqlResourceAsync(finish); } catch (Exception error) { cleanupFailure ??= error; }
            if (prepare is not null) try { await RetireProfileSqlResourceAsync(prepare); } catch (Exception error) { cleanupFailure ??= error; }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection); } catch (Exception error) { cleanupFailure ??= error; }
            if (lease is not null) try { leaseExecution?.Dispose(); leaseExecution = null; await lease.DisposeAsync(); } catch (Exception error) { cleanupFailure ??= error; }
            try { captured.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
            if (retainedWriter is not null) try { retainedWriter.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
            if (primaryFailure is null && cleanupFailure is not null)
            {
                if (acknowledged is not null) throw new DraftPublicationAcknowledgedException(acknowledged, cleanupFailure);
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private async Task<DraftPublicationResult> FinishPlannedEmptyDraftAsync(
        SqliteConnection connection, SqliteTransaction transaction, DraftPublicationSnapshot prior,
        OwnedDraftPayload captured, DraftPublicationFingerprint fingerprint, DraftPublicationIdentity identity,
        DraftPublicationProjection projection, CancellationToken ct)
    {
        if (prior.Kind != DraftPublicationObservationKind.Planned || prior.Blobs.Count != 0 ||
            captured.Payload.Draft.Attachments.Count != 0 ||
            !DraftPublicationBindingMatches(prior, captured, identity, fingerprint, prior.Scope,
                prior.PublicationToken, prior.PreparedAt, Array.Empty<DraftBlobPublication>()))
            throw InvalidDraftPublicationCommand();

        DraftPublicationReason? held = prior.IsCurrent ? null : DraftPublicationReason.ScopeChanged;
        if (held is null)
        {
            var finalScope = await InspectDraftPublicationScopeAsync(connection, transaction, captured, prior.Scope, ct);
            held = finalScope.Reason;
            if (held is null && finalScope.Scope != prior.Scope) held = DraftPublicationReason.ScopeMismatch;
        }
        if (held is null)
            held = await InspectDraftPublicationFreshnessAsync(connection, transaction, captured,
                Array.Empty<DraftBlobPublication>(), identity.OperationId, ct);
        if (held is null && !await IsCurrentDraftCreationIdentityAsync(connection, transaction,
                captured.Operation, ct))
            held = DraftPublicationReason.ScopeChanged;
        if (held is null)
            await WriteFreshDraftAggregateAsync(connection, transaction, captured,
                Array.Empty<DraftBlobPublication>(), projection, ct);

        await FinishDraftPublicationAsync(connection, transaction, identity, held, ct);
        var terminal = await ReadDraftPublicationInTransactionAsync(connection, transaction,
            identity.AccountId, identity.OperationId, ct);
        if (terminal is null || terminal.IsCurrent || terminal.HoldReason != held ||
            terminal.Kind != (held is null ? DraftPublicationObservationKind.Committed : DraftPublicationObservationKind.Held) ||
            !DraftPublicationBindingMatches(terminal, captured, identity, fingerprint, prior.Scope,
                prior.PublicationToken, prior.PreparedAt, Array.Empty<DraftBlobPublication>()))
            throw InvalidDraftPublicationCommand();
        var result = new DraftPublicationResult(held is null ? DraftPublicationWriteKind.Committed : DraftPublicationWriteKind.Held,
            identity, held);
        await transaction.CommitAsync(ct);
        return result;
    }

    private static DraftPublicationResult ExistingDraftPublicationResult(DraftPublicationSnapshot stored,
        DraftPublicationIdentity requested, OwnedDraftPayload captured, DraftPublicationFingerprint fingerprint,
        CancellationToken ct)
    {
        if (stored.Identity != requested ||
            !DraftCreationBindingMatches(stored.CreationBindingVersion, stored.CreationIdentitySha256,
                captured.Operation, ct))
            return new(DraftPublicationWriteKind.Conflict, requested, DraftPublicationReason.PlanMismatch);
        // The v1 request and v2 creation digests bind the request; redundant retained fields must also
        // agree before historical acknowledgement. No live scope lookup or file
        // adoption occurs here: even a deleted draft may have a valid receipt.
        if (stored.SerializedPayloadBytes != fingerprint.SerializedPayloadBytes ||
            !stored.CreatedAt.EqualsExact(captured.Operation.CreatedAt) ||
            !ExactDraftOptionalInstant(stored.AvailableAt, captured.Operation.AvailableAt) ||
            stored.Scope.DraftsProviderPath != captured.Payload.DraftsFolderProviderPath ||
            stored.Blobs.Count != captured.Payload.Draft.Attachments.Count)
            throw InvalidDraftPublicationCommand();
        for (var ordinal = 0; ordinal < stored.Blobs.Count; ordinal++)
        {
            ct.ThrowIfCancellationRequested();
            var attachment = captured.Payload.Draft.Attachments[ordinal];
            var plan = AttachmentBlobStore.PlanDraftAttachment(stored.PublicationToken, ordinal,
                attachment.FileName, attachment.ContentType, attachment.Content);
            if (!DraftStoredBlobMatches(stored.Blobs[ordinal], plan)) throw InvalidDraftPublicationCommand();
        }
        ct.ThrowIfCancellationRequested();
        return stored.Kind switch
        {
            DraftPublicationObservationKind.Committed => new(DraftPublicationWriteKind.AlreadyCommitted, requested),
            DraftPublicationObservationKind.Planned => new(DraftPublicationWriteKind.Pending, requested),
            DraftPublicationObservationKind.Held => new(DraftPublicationWriteKind.Held, requested, stored.HoldReason),
            _ => throw InvalidDraftPublicationCommand()
        };
    }

    private static bool DraftPublicationBindingMatches(DraftPublicationSnapshot stored, OwnedDraftPayload captured,
        DraftPublicationIdentity identity, DraftPublicationFingerprint fingerprint, DraftPublicationScope scope,
        string publicationToken, DateTimeOffset preparedAt, IReadOnlyList<DraftBlobPublication> plans)
    {
        if (!DraftCreationBindingMatches(stored.CreationBindingVersion, stored.CreationIdentitySha256,
                captured.Operation, CancellationToken.None) ||
            stored.Identity != identity || stored.PublicationToken != publicationToken ||
            stored.SerializedPayloadBytes != fingerprint.SerializedPayloadBytes || stored.Scope != scope ||
            !stored.CreatedAt.EqualsExact(captured.Operation.CreatedAt) ||
            !ExactDraftOptionalInstant(stored.AvailableAt, captured.Operation.AvailableAt) ||
            !stored.PreparedAt.EqualsExact(preparedAt) || stored.Blobs.Count != plans.Count)
            return false;
        for (var ordinal = 0; ordinal < plans.Count; ordinal++)
        {
            if (!DraftStoredBlobMatches(stored.Blobs[ordinal], plans[ordinal])) return false;
        }
        return true;
    }

    private static bool DraftStoredBlobMatches(DraftStoredBlob actual, DraftBlobPublication expected) =>
        actual.Ordinal == expected.Ordinal && actual.StorageKey == expected.StorageKey &&
        actual.AttachmentId == expected.Attachment.Id && actual.FileName == expected.Attachment.FileName &&
        actual.ContentType == expected.Attachment.ContentType && actual.PlaintextLength == expected.Length &&
        actual.Sha256 == expected.Sha256;

    private static bool ExactDraftOptionalInstant(DateTimeOffset? left, DateTimeOffset? right) =>
        left.HasValue == right.HasValue && (!left.HasValue || left.Value.EqualsExact(right!.Value));

    private async Task VerifyDraftPublicationBlobAsync(DraftBlobPublication plan, ReadOnlyMemory<byte> expected,
        CancellationToken ct)
    {
        byte[]? bytes = null;
        try
        {
            bytes = await blobStore.ReadBytesWithoutMigrationAsync(plan.StorageKey, plan.Length, ct);
            ct.ThrowIfCancellationRequested();
            if (bytes is null || bytes.Length != plan.Length ||
                !CryptographicOperations.FixedTimeEquals(bytes, expected.Span))
                throw new InvalidDataException("Prepared draft attachment bytes could not be verified; review the original save operation.");
            ct.ThrowIfCancellationRequested();
        }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task InsertDraftPublicationPlanAsync(SqliteConnection connection, SqliteTransaction transaction,
        OwnedDraftPayload captured, DraftPublicationFingerprint fingerprint, DraftPublicationScope scope,
        string publicationToken, DateTimeOffset preparedAt, IReadOnlyList<DraftBlobPublication> plans, CancellationToken ct)
    {
        var operation = captured.Operation;
        var creationIdentitySha256 = ComputeDraftCreationIdentitySha256(operation, ct) ??
            throw new InvalidOperationException("A verified draft creation identity is required.");
        await ExecuteNonQueryAsync(connection,
            """
            INSERT INTO draft_publications(operation_id, publication_token, message_id, account_id, folder_id,
                request_version, request_sha256, serialized_payload_bytes, account_provider_kind,
                account_primary_address, account_is_enabled, drafts_provider_path, created_at, available_at,
                attachment_count, prepared_at_utc, is_current, state, terminal_at_utc, hold_reason,
                creation_binding_version, creation_identity_sha256)
            VALUES($operation, $token, $message, $account, $folder, $version, $hash, $bytes, $provider,
                $address, $enabled, $path, $created, $available, $count, $prepared, 1, 'Planned', NULL, NULL,
                2, $creationIdentitySha256);
            """, ct, transaction,
            ("$operation", operation.Id), ("$token", publicationToken), ("$message", operation.MessageId),
            ("$account", operation.AccountId), ("$folder", captured.FolderId), ("$version", fingerprint.Version),
            ("$hash", fingerprint.Sha256), ("$bytes", fingerprint.SerializedPayloadBytes),
            ("$provider", scope.AccountProviderKind), ("$address", scope.AccountPrimaryAddress),
            ("$enabled", scope.AccountIsEnabled ? 1 : 0), ("$path", scope.DraftsProviderPath),
            ("$created", operation.CreatedAt.ToString("O", CultureInfo.InvariantCulture)),
            ("$available", operation.AvailableAt?.ToString("O", CultureInfo.InvariantCulture)),
            ("$count", plans.Count), ("$prepared", preparedAt.ToString("O", CultureInfo.InvariantCulture)),
            ("$creationIdentitySha256", creationIdentitySha256));
        await RequireDraftPublicationOneChangeAsync(connection, transaction, ct);
        foreach (var plan in plans)
        {
            ct.ThrowIfCancellationRequested();
            await ExecuteNonQueryAsync(connection,
                """
                INSERT INTO draft_publication_blobs(operation_id, ordinal, storage_key, attachment_id,
                    file_name, content_type, plaintext_length, sha256)
                VALUES($operation, $ordinal, $key, $attachment, $name, $type, $length, $hash);
                """, ct, transaction, ("$operation", operation.Id), ("$ordinal", plan.Ordinal),
                ("$key", plan.StorageKey), ("$attachment", plan.Attachment.Id),
                ("$name", plan.Attachment.FileName), ("$type", plan.Attachment.ContentType),
                ("$length", plan.Length), ("$hash", plan.Sha256));
            await RequireDraftPublicationOneChangeAsync(connection, transaction, ct);
        }
    }

    private static async Task FinishDraftPublicationAsync(SqliteConnection connection, SqliteTransaction transaction,
        DraftPublicationIdentity identity, DraftPublicationReason? held, CancellationToken ct)
    {
        await ExecuteNonQueryAsync(connection,
            """
            UPDATE draft_publications SET state = $state, is_current = 0,
                terminal_at_utc = $at, hold_reason = $reason
            WHERE operation_id = $operation AND account_id = $account AND message_id = $message
                AND folder_id = $folder AND request_version = $version AND request_sha256 = $hash
                AND state = 'Planned';
            """, ct, transaction, ("$state", held is null ? "Committed" : "Held"),
            ("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)), ("$reason", held?.ToString()),
            ("$operation", identity.OperationId), ("$account", identity.AccountId), ("$message", identity.MessageId),
            ("$folder", identity.FolderId), ("$version", identity.RequestVersion), ("$hash", identity.RequestSha256));
        await RequireDraftPublicationOneChangeAsync(connection, transaction, ct);
    }

    private static async Task RequireDraftPublicationOneChangeAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken ct)
    {
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
            throw InvalidDraftPublicationCommand();
    }

    private static InvalidDataException InvalidDraftPublicationCommand() =>
        new("The retained draft publication does not match its complete original request and plan. Review the original save operation.");
}
