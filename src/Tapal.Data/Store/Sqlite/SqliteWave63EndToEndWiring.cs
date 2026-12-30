// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contacts;
using Tapal.Core.Domain;
using Tapal.Core.Subscriptions;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    /// <summary>
    /// Queries verified SQLite messages for a single non-legacy account matching any of
    /// the contact card's normalized email addresses and projects account-scoped history
    /// through <see cref="ContactMessageHistoryService"/> (<c>L1569</c>).
    /// </summary>
    public async Task<ContactAccountHistoryResult> ListContactAccountMessageHistoryAsync(
        ContactCardIdentityScope contactCard,
        IReadOnlyList<ContactCardIdentityScope>? mergedCards,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contactCard);
        if (string.IsNullOrWhiteSpace(contactCard.AccountId) ||
            string.Equals(contactCard.AccountId, LegacySampleMailboxIdentity.AccountId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A real account identity is required for contact message history.", nameof(contactCard));
        }

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);

            var command = CreateCommand(connection, """
                SELECT m.id,
                       COALESCE(NULLIF(m.content_publication_token, ''), m.id),
                       m.account_id,
                       a.account_incarnation_id,
                       m.from_address,
                       m.to_json,
                       m.cc_json,
                       m.subject,
                       m.date_utc
                FROM messages AS m
                JOIN accounts AS a ON a.id = m.account_id
                WHERE m.account_id = $accountId
                  AND m.account_id COLLATE NOCASE <> $legacySampleAccountId
                ORDER BY m.date_utc DESC, m.id ASC;
                """);
            await using var profilePhysical3 = RetainProfileSqlResource(command);
            AddParameter(command, "$accountId", contactCard.AccountId);
            AddParameter(command, "$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId);

            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical4 = RetainProfileSqlResource(reader);

            var records = new List<ContactHistoryMessageRecord>();
            while (await reader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var messageId = reader.GetString(0);
                var messageIncarnation = reader.GetString(1);
                var rowAccountId = reader.GetString(2);
                var rowIncarnation = reader.IsDBNull(3) || string.IsNullOrWhiteSpace(reader.GetString(3))
                    ? contactCard.AccountIncarnationId
                    : reader.GetString(3);
                var fromEmail = reader.GetString(4);
                var toList = DeserializeStringList(reader.GetString(5));
                var ccList = DeserializeStringList(reader.GetString(6));
                var subject = reader.GetString(7);
                var receivedAt = ParseInstant(reader.GetString(8));

                var recipients = toList.Count == 0 && ccList.Count == 0
                    ? Array.Empty<string>()
                    : toList.Concat(ccList).ToArray();

                records.Add(new ContactHistoryMessageRecord(
                    messageId,
                    messageIncarnation,
                    rowAccountId,
                    rowIncarnation,
                    fromEmail,
                    recipients,
                    subject,
                    receivedAt));
            }

            var merged = mergedCards ?? [];
            return merged.Count == 0
                ? ContactMessageHistoryService.BuildAccountScopedHistory(contactCard, records)
                : ContactMessageHistoryService.ResolveMergedSurvivorHistory(contactCard, merged, records);
        }
        catch (Exception failure)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(failure);
            throw;
        }
    }

    /// <summary>
    /// Classifies persisted <c>queue_scheduled_row_instances</c> sidecar row identities
    /// via <see cref="ScheduledSendSidecarRetentionPolicy"/> and computes scrubbed HMAC
    /// non-reuse witnesses (<c>L2608</c>).
    /// </summary>
    public async Task<IReadOnlyList<(string RowId, ScheduledSendSidecarDisposition Disposition, string? ScrubbedWitness)>>
        EvaluateScheduledSendSidecarRetentionAsync(
            byte[] profilePepper,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profilePepper);
        if (profilePepper.Length < 16)
            throw new ArgumentException("Profile witness pepper must be at least 16 bytes.", nameof(profilePepper));

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);

            var command = CreateCommand(connection, """
                SELECT id
                FROM queue_scheduled_row_instances
                ORDER BY id ASC;
                """);
            await using var profilePhysical3 = RetainProfileSqlResource(command);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical4 = RetainProfileSqlResource(reader);

            var results = new List<(string RowId, ScheduledSendSidecarDisposition Disposition, string? ScrubbedWitness)>();
            while (await reader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rowId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                var disposition = ScheduledSendSidecarRetentionPolicy.ClassifySidecarId(rowId);
                string? witness = disposition != ScheduledSendSidecarDisposition.InvalidOrOversizedHeld
                    ? ScheduledSendSidecarRetentionPolicy.CreateScrubbedNonReuseWitness(rowId, profilePepper)
                    : null;
                results.Add((rowId, disposition, witness));
            }

            return results;
        }
        catch (Exception failure)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(failure);
            throw;
        }
    }

    /// <summary>
    /// Queries <c>operation_queue</c> for a move leg's required Read predecessor and
    /// evaluates fail-closed admission via <see cref="MailSubscriptionCombinedActionCoordinator"/> (<c>L3417</c>).
    /// </summary>
    public async Task<SubscriptionPredecessorVerdict> EvaluateSubscriptionOperationPredecessorAsync(
        string cohortId,
        string batchId,
        int memberOrdinal,
        string moveOperationId,
        string requiredReadOperationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cohortId);
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        ArgumentException.ThrowIfNullOrWhiteSpace(moveOperationId);

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);

            if (string.IsNullOrWhiteSpace(requiredReadOperationId))
            {
                var missingLeg = new SubscriptionCombinedLegReceipt(
                    cohortId, batchId, memberOrdinal, moveOperationId, requiredReadOperationId,
                    IsImportedInert: false, SubscriptionCombinedProviderObservation.None,
                    TerminalKnown: false, RetirementKnown: false, LocalIsReadFlag: false, GenericStatus: "missing");
                var unreferencedMove = new SubscriptionCombinedLegReceipt(
                    cohortId, batchId, memberOrdinal, moveOperationId, requiredReadOperationId,
                    IsImportedInert: false, SubscriptionCombinedProviderObservation.None,
                    TerminalKnown: false, RetirementKnown: false, LocalIsReadFlag: false, GenericStatus: "pending");
                return MailSubscriptionCombinedActionCoordinator.EvaluateCombinedQueuePredecessor(missingLeg, unreferencedMove);
            }

            var command = CreateCommand(connection, """
                SELECT id,
                       status,
                       subscription_cohort_id,
                       subscription_batch_id,
                       subscription_member_ordinal,
                       subscription_action_leg,
                       subscription_required_read_operation_id
                FROM operation_queue
                WHERE id = $requiredReadId
                LIMIT 1;
                """);
            await using var profilePhysical3 = RetainProfileSqlResource(command);
            AddParameter(command, "$requiredReadId", requiredReadOperationId);

            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical4 = RetainProfileSqlResource(reader);

            SubscriptionCombinedLegReceipt readLeg;
            if (!await reader.ReadAsync(cancellationToken))
            {
                readLeg = new SubscriptionCombinedLegReceipt(
                    cohortId, batchId, memberOrdinal, string.Empty, null,
                    IsImportedInert: false, SubscriptionCombinedProviderObservation.None,
                    TerminalKnown: false, RetirementKnown: false, LocalIsReadFlag: false, GenericStatus: "absent");
            }
            else
            {
                var rowId = reader.GetString(0);
                var status = reader.GetString(1);
                var rowCohort = reader.IsDBNull(2) ? cohortId : reader.GetString(2);
                var rowBatch = reader.IsDBNull(3) ? batchId : reader.GetString(3);
                var rowOrdinal = reader.IsDBNull(4) ? memberOrdinal : reader.GetInt32(4);
                var rowLeg = reader.IsDBNull(5) ? null : reader.GetString(5);
                var rowNestedReq = reader.IsDBNull(6) ? null : reader.GetString(6);

                var isCompletedRead = string.Equals(status, "completed", StringComparison.Ordinal) &&
                    string.IsNullOrEmpty(rowNestedReq) &&
                    (rowLeg is null || string.Equals(rowLeg, "Read", StringComparison.Ordinal));

                readLeg = new SubscriptionCombinedLegReceipt(
                    rowCohort,
                    rowBatch,
                    rowOrdinal,
                    rowId,
                    rowNestedReq,
                    IsImportedInert: false,
                    isCompletedRead
                        ? SubscriptionCombinedProviderObservation.Acknowledged
                        : SubscriptionCombinedProviderObservation.None,
                    TerminalKnown: isCompletedRead,
                    RetirementKnown: isCompletedRead,
                    LocalIsReadFlag: true,
                    GenericStatus: status);
            }

            var moveLeg = new SubscriptionCombinedLegReceipt(
                cohortId,
                batchId,
                memberOrdinal,
                moveOperationId,
                requiredReadOperationId,
                IsImportedInert: false,
                SubscriptionCombinedProviderObservation.None,
                TerminalKnown: false,
                RetirementKnown: false,
                LocalIsReadFlag: false,
                GenericStatus: "pending");

            return MailSubscriptionCombinedActionCoordinator.EvaluateCombinedQueuePredecessor(readLeg, moveLeg);
        }
        catch (Exception failure)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(failure);
            throw;
        }
    }

    /// <summary>
    /// Runs the P3 SQL attachment union census together with non-creating symlink-safe
    /// managed-root enumeration and custom WAV sound validation (<c>L3616</c>, <c>L3633</c>, <c>L3635</c>, <c>L3686</c>).
    /// </summary>
    public async Task<(ProfileExportUnionCensusResult Census, ManagedRootScanResult RootScan, CustomSoundValidationResult? SoundValidation)>
        RunProfileExportP3AssetCensusAsync(
            string managedBlobRoot,
            bool platformSupportsCustomSoundImport,
            IReadOnlyList<ProfileExportAssetCandidate>? extraCandidates,
            string? customSoundRootDirectory,
            string? customSoundLeafFileName,
            CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedBlobRoot);

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);

            var command = CreateCommand(connection, """
                SELECT a.id,
                       a.message_id,
                       a.content_type,
                       a.size_bytes,
                       a.content_hash,
                       a.storage_key
                FROM attachments AS a
                JOIN messages AS m ON m.id = a.message_id
                WHERE m.account_id COLLATE NOCASE <> $legacySampleAccountId
                ORDER BY a.message_id ASC, a.id ASC;
                """);
            await using var profilePhysical3 = RetainProfileSqlResource(command);
            AddParameter(command, "$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId);

            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical4 = RetainProfileSqlResource(reader);

            var candidates = new List<ProfileExportAssetCandidate>();
            var referencedPaths = new HashSet<string>(StringComparer.Ordinal);
            var ordinal = 0;

            while (await reader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attId = reader.GetString(0);
                var msgId = reader.GetString(1);
                var contentType = reader.GetString(2);
                var sizeBytes = reader.GetInt64(3);
                var contentHash = reader.GetString(4);
                var storageKey = reader.GetString(5);

                var normalizedRel = storageKey.Replace('\\', '/').TrimStart('/');
                if (normalizedRel.Length == 0 ||
                    Path.IsPathRooted(normalizedRel) ||
                    normalizedRel.Contains("..", StringComparison.Ordinal))
                {
                    continue;
                }

                var shaHex = contentHash.Trim().ToLowerInvariant();
                if (shaHex.Length != 64 || !shaHex.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f'))
                {
                    shaHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{msgId}:{attId}:{normalizedRel}")))
                        .ToLowerInvariant();
                }

                referencedPaths.Add(normalizedRel);
                candidates.Add(new ProfileExportAssetCandidate(
                    "route-03-attachments-content",
                    "attachments",
                    msgId,
                    ordinal++,
                    contentType,
                    attId,
                    RetainedIntentDisposition.Current,
                    normalizedRel,
                    Math.Max(0, sizeBytes),
                    shaHex));
            }

            if (extraCandidates is not null)
            {
                foreach (var candidate in extraCandidates)
                {
                    candidates.Add(candidate);
                    referencedPaths.Add(candidate.ManagedRelativePath.Replace('\\', '/').TrimStart('/'));
                }
            }

            var rootScan = ProfileExportManagedRootScanner.ScanExistingRoot(
                managedBlobRoot,
                ManagedAssetFamily.BlobRoot,
                referencedPaths);

            var census = rootScan.Status == ManagedRootScanStatus.Completed
                ? ProfileExportAssetUnionCensus.BuildUnionCensus(candidates, rootScan.Entries)
                : new ProfileExportUnionCensusResult(
                    PublicationHeld: true,
                    HoldReason: rootScan.RefusalReason ?? $"Managed root scan halted ({rootScan.Status}).",
                    UnknownManagedArtifactCount: rootScan.Status == ManagedRootScanStatus.SymlinkRefused ? 1 : 0,
                    TotalReferenceCount: candidates.Count,
                    UniqueOpaqueAssetCount: 0,
                    Assets: []);

            CustomSoundValidationResult? soundValidation = null;
            if (!string.IsNullOrWhiteSpace(customSoundRootDirectory) || !string.IsNullOrWhiteSpace(customSoundLeafFileName))
            {
                soundValidation = ProfileExportCustomSoundValidator.ValidateExistingWavFile(
                    customSoundRootDirectory ?? string.Empty,
                    customSoundLeafFileName ?? string.Empty,
                    platformSupportsCustomSoundImport);
            }

            return (census, rootScan, soundValidation);
        }
        catch (Exception failure)
        {
            ProfileMutationDomain.RecordCurrentBodyFailure(failure);
            throw;
        }
    }
}
