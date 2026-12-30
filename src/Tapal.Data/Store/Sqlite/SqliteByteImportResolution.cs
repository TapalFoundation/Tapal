using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private enum ByteImportResolutionKind
    {
        NewCanonical,
        ExactExisting,
        Conflict,
        ContentUnavailable,
        Ambiguous
    }

    private sealed record ByteImportResolution(ByteImportResolutionKind Kind, string? MessageId,
        int PreservedLegacyCandidateCount = 0);

    private sealed record ByteImportAlias(
        string LegacyId, string AccountId, string FolderId, string Fingerprint);

    private sealed record ByteImportCandidate(
        string AccountId, string FolderId, string? StorageKey);

    // The caller owns the lifecycle lease and a non-deferred transaction through
    // resolution and its final commit. This helper never creates ownership.
    private async Task<ByteImportResolution> ResolveByteImportCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string canonicalId,
        IReadOnlyList<string> legacyCandidateIds,
        string accountId,
        string folderId,
        ReadOnlyMemory<byte> rawMime,
        string fingerprint,
        DateTimeOffset verifiedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalId);
        ArgumentNullException.ThrowIfNull(legacyCandidateIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderId);
        cancellationToken.ThrowIfCancellationRequested();
        if (LocalImportFingerprint.ClassifyMessage(fingerprint) != LocalImportMessageFingerprintKind.RawMimeBytesV2 ||
            !string.Equals(LocalImportFingerprint.ForMessageRawBytes(rawMime.Span), fingerprint, StringComparison.Ordinal))
            throw new ArgumentException("The import fingerprint must describe the exact supplied MIME bytes.", nameof(fingerprint));

        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in legacyCandidateIds)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (!string.Equals(id, canonicalId, StringComparison.Ordinal)) candidates.Add(id);
            if (candidates.Count > LocalImportLegacyMessageIds.MaximumCandidateCount)
                throw new ArgumentException("Too many distinct legacy import candidates.", nameof(legacyCandidateIds));
        }

        {
            var command = CreateCommand(connection,
                "SELECT account_id FROM folders WHERE id = $folderId;", transaction);
            await using var profilePhysical1 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$folderId", folderId);
                if (!string.Equals(await command.ExecuteScalarAsync(cancellationToken) as string, accountId, StringComparison.Ordinal))
                    return new(ByteImportResolutionKind.Conflict, null);
            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        // Scope/fingerprint filters here would hide stale or conflicting aliases.
        var alias = await ReadByteImportAliasAsync(connection, transaction, canonicalId, cancellationToken);
        if (alias is not null)
        {
            if (!string.Equals(alias.AccountId, accountId, StringComparison.Ordinal) ||
                !string.Equals(alias.FolderId, folderId, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(alias.LegacyId) ||
                string.Equals(alias.LegacyId, canonicalId, StringComparison.Ordinal))
                return new(ByteImportResolutionKind.Conflict, null);

            var kind = LocalImportFingerprint.ClassifyMessage(alias.Fingerprint);
            if (kind == LocalImportMessageFingerprintKind.Unsupported ||
                (kind == LocalImportMessageFingerprintKind.RawMimeBytesV2 &&
                 !string.Equals(alias.Fingerprint, fingerprint, StringComparison.Ordinal)))
                return new(ByteImportResolutionKind.Conflict, null);
            // This mandatory target is additional to, not a replacement for,
            // the bounded caller-supplied candidates.
            candidates.Add(alias.LegacyId);
        }
        candidates.Add(canonicalId);

        var exact = new List<string>();
        var preservedLegacyCount = 0;
        foreach (var id in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mandatory = string.Equals(id, canonicalId, StringComparison.Ordinal) ||
                (alias is not null && string.Equals(id, alias.LegacyId, StringComparison.Ordinal));
            var candidate = await ReadByteImportCandidateAsync(connection, transaction, id, cancellationToken);
            if (candidate is null)
            {
                if (alias is not null && string.Equals(id, alias.LegacyId, StringComparison.Ordinal))
                    return new(ByteImportResolutionKind.Conflict, null);
                continue;
            }

            // Optional legacy candidates are index hints, not ownership proof.
            // Preserve unmatched old rows while allowing a distinct exact-byte
            // canonical identity. Canonical rows and durable aliases are binding.
            if (!string.Equals(candidate.AccountId, accountId, StringComparison.Ordinal) ||
                !string.Equals(candidate.FolderId, folderId, StringComparison.Ordinal))
            {
                if (mandatory) return new(ByteImportResolutionKind.Conflict, null);
                preservedLegacyCount++;
                continue;
            }
            if (string.IsNullOrWhiteSpace(candidate.StorageKey))
            {
                if (mandatory) return new(ByteImportResolutionKind.ContentUnavailable, null);
                preservedLegacyCount++;
                continue;
            }

            byte[]? bytes = null;
            try
            {
                bytes = await blobStore.ReadBytesWithoutMigrationAsync(candidate.StorageKey, rawMime.Length, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (bytes is null)
                {
                    if (mandatory) return new(ByteImportResolutionKind.ContentUnavailable, null);
                    preservedLegacyCount++;
                    continue;
                }
                if (!bytes.AsSpan().SequenceEqual(rawMime.Span))
                {
                    if (mandatory) return new(ByteImportResolutionKind.Conflict, null);
                    preservedLegacyCount++;
                    continue;
                }
                exact.Add(id);
            }
            catch (IOException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mandatory) return new(ByteImportResolutionKind.ContentUnavailable, null);
                preservedLegacyCount++;
            }
            catch (UnauthorizedAccessException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mandatory) return new(ByteImportResolutionKind.ContentUnavailable, null);
                preservedLegacyCount++;
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (exact.Count > 1) return new(ByteImportResolutionKind.Ambiguous, null);
        if (exact.Count == 0) return new(ByteImportResolutionKind.NewCanonical, canonicalId, preservedLegacyCount);
        var existingId = exact[0];

        // The reverse unique key may belong to a different canonical import.
        // Never steal it, even when the bytes happen to match.
        {
            var command = CreateCommand(connection,
                         """
                         SELECT canonical_id FROM local_import_legacy_aliases
                         WHERE item_kind = $itemKind AND legacy_id = $legacyId;
                         """, transaction);
            await using var profilePhysical2 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$itemKind", LocalImportOwnedItemKind.Message.ToString());
                AddParameter(command, "$legacyId", existingId);
                var reverseCanonical = await command.ExecuteScalarAsync(cancellationToken) as string;
                if (reverseCanonical is not null && !string.Equals(reverseCanonical, canonicalId, StringComparison.Ordinal))
                    return new(ByteImportResolutionKind.Conflict, null);
            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        if (string.Equals(existingId, canonicalId, StringComparison.Ordinal))
            return new(ByteImportResolutionKind.ExactExisting, existingId, preservedLegacyCount);

        if (alias is not null && !string.Equals(alias.LegacyId, existingId, StringComparison.Ordinal))
            return new(ByteImportResolutionKind.Conflict, null);

        // No mutation occurs until all candidates have been checked for an
        // unambiguous exact match. Full tuple CAS cannot rebind an existing alias.
        var sql = alias is null
            ? """
              INSERT INTO local_import_legacy_aliases (
                  item_kind, canonical_id, legacy_id, account_id, folder_id,
                  content_fingerprint, migrated_at_utc, last_verified_at_utc)
              VALUES (
                  $itemKind, $canonicalId, $legacyId, $accountId, $folderId,
                  $fingerprint, $verifiedAtUtc, $verifiedAtUtc);
              """
            : """
              UPDATE local_import_legacy_aliases
              SET content_fingerprint = $fingerprint, last_verified_at_utc = $verifiedAtUtc
              WHERE item_kind = $itemKind AND canonical_id = $canonicalId
                AND legacy_id = $legacyId AND account_id = $accountId
                AND folder_id = $folderId AND content_fingerprint = $observedFingerprint;
              """;
        {
            var command = CreateCommand(connection, sql, transaction);
            await using var profilePhysical3 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$itemKind", LocalImportOwnedItemKind.Message.ToString());
                AddParameter(command, "$canonicalId", canonicalId);
                AddParameter(command, "$legacyId", existingId);
                AddParameter(command, "$accountId", accountId);
                AddParameter(command, "$folderId", folderId);
                AddParameter(command, "$fingerprint", fingerprint);
                AddParameter(command, "$verifiedAtUtc", FormatInstant(verifiedAtUtc));
                if (alias is not null) AddParameter(command, "$observedFingerprint", alias.Fingerprint);
                try
                {
                    if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                        return new(ByteImportResolutionKind.Conflict, null);
                }
                catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return new(ByteImportResolutionKind.Conflict, null);
                }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(ByteImportResolutionKind.ExactExisting, existingId, preservedLegacyCount);
    }

    private static async Task<ByteImportAlias?> ReadByteImportAliasAsync(
        SqliteConnection connection, SqliteTransaction transaction, string canonicalId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection,
            """
            SELECT legacy_id, account_id, folder_id, content_fingerprint
            FROM local_import_legacy_aliases
            WHERE item_kind = $itemKind AND canonical_id = $canonicalId;
            """, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$itemKind", LocalImportOwnedItemKind.Message.ToString());
            AddParameter(command, "$canonicalId", canonicalId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical5 = RetainProfileSqlResource(reader);
            try
            {
                return await reader.ReadAsync(cancellationToken)
                    ? new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3))
                    : null;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<ByteImportCandidate?> ReadByteImportCandidateAsync(
        SqliteConnection connection, SqliteTransaction transaction, string id,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection,
            "SELECT account_id, folder_id, raw_mime_storage_key FROM messages WHERE id = $id;", transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", id);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical7 = RetainProfileSqlResource(reader);
            try
            {
                return await reader.ReadAsync(cancellationToken)
                    ? new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2))
                    : null;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
