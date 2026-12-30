using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

// Read both Gmail PIM checkpoints from one snapshot. The separate atomic-commit
// partial checks these generations again inside its single writer transaction.
public sealed partial class SqliteLocalMailStore : IGmailPimObservationBaselineStore
{
    private const int MaximumGmailPimCheckpointStateBytes = 64 * 1024;
    private const int MaximumGmailPimCheckpointTimestampBytes = 128;
    private const int MaximumGmailPimAccountIdBytes = 4096;
    private const string GmailPimCalendarFolderId = "pim:gmail:calendar";
    private const string GmailPimContactsFolderId = "pim:gmail:contacts";
    private static readonly UTF8Encoding GmailPimStrictUtf8 = new(false, true);

    public async Task<GmailPimObservationBaseline> ReadGmailPimObservationBaselineAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        ValidateGmailPimBaselineAccountId(accountId);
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
                // One explicit read transaction covers both resources. A concurrent writer
                // cannot make the pair represent two different SQLite snapshots.
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    GmailPimCheckpointBaseline calendar;
                    GmailPimCheckpointBaseline contacts;
                    {
            var command = CreateCommand(connection, """
            WITH resources(resource_order, folder_id) AS (
                VALUES (0, 'pim:gmail:calendar'), (1, 'pim:gmail:contacts')
            )
            SELECT resources.resource_order,
                   checkpoint.folder_id IS NOT NULL,
                   CASE WHEN typeof(checkpoint.provider_state) = 'text'
                             AND length(CAST(checkpoint.provider_state AS BLOB))
                                 BETWEEN 1 AND $maximumStateBytes
                        THEN CAST(checkpoint.provider_state AS BLOB)
                        ELSE NULL END,
                   CASE WHEN typeof(checkpoint.updated_at_utc) = 'text'
                             AND length(CAST(checkpoint.updated_at_utc AS BLOB))
                                 BETWEEN 1 AND $maximumTimestampBytes
                        THEN CAST(checkpoint.updated_at_utc AS BLOB)
                        ELSE NULL END
            FROM resources
            LEFT JOIN sync_checkpoints AS checkpoint
              ON checkpoint.account_id = $accountId
             AND checkpoint.folder_id = resources.folder_id
            ORDER BY resources.resource_order;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$accountId", accountId);
                            AddParameter(command, "$maximumStateBytes", MaximumGmailPimCheckpointStateBytes);
                            AddParameter(command, "$maximumTimestampBytes", MaximumGmailPimCheckpointTimestampBytes);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken) || reader.GetInt64(0) != 0)
                                    throw new InvalidDataException("The Gmail calendar checkpoint baseline is unavailable.");
                                calendar = ReadGmailPimCheckpointBaseline(reader, accountId, GmailPimCalendarFolderId);
                                if (!await reader.ReadAsync(cancellationToken) || reader.GetInt64(0) != 1)
                                    throw new InvalidDataException("The Gmail contacts checkpoint baseline is unavailable.");
                                contacts = ReadGmailPimCheckpointBaseline(reader, accountId, GmailPimContactsFolderId);
                                if (await reader.ReadAsync(cancellationToken))
                                    throw new InvalidDataException("The Gmail checkpoint baseline is ambiguous.");

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    transaction.Commit();
                    return new GmailPimObservationBaseline(accountId, calendar, contacts);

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

    private static GmailPimCheckpointBaseline ReadGmailPimCheckpointBaseline(
        SqliteDataReader reader,
        string accountId,
        string folderId)
    {
        var present = reader.GetInt64(1) == 1;
        if (!present)
        {
            if (!reader.IsDBNull(2) || !reader.IsDBNull(3))
                throw new InvalidDataException("An absent Gmail checkpoint has stored values.");
            return new GmailPimCheckpointBaseline(
                null,
                CreateGmailPimCheckpointGeneration(accountId, folderId, false, [], []));
        }

        // The SQL CASE expressions verify SQLite TEXT type and byte size before
        // provider_state or updated_at_utc enters managed memory as a byte array.
        if (reader.IsDBNull(2) || reader.IsDBNull(3))
            throw new InvalidDataException("A Gmail checkpoint contains malformed or oversized text.");
        var stateBytes = reader.GetFieldValue<byte[]>(2);
        var timestampBytes = reader.GetFieldValue<byte[]>(3);
        if (stateBytes.Length is < 1 or > MaximumGmailPimCheckpointStateBytes ||
            timestampBytes.Length is < 1 or > MaximumGmailPimCheckpointTimestampBytes)
            throw new InvalidDataException("A Gmail checkpoint exceeds its byte limit.");

        string state;
        DateTimeOffset updatedAt;
        try
        {
            state = GmailPimStrictUtf8.GetString(stateBytes);
            updatedAt = ParseInstant(GmailPimStrictUtf8.GetString(timestampBytes));
        }
        catch (EncoderFallbackException exception)
        {
            throw new InvalidDataException("A Gmail checkpoint is not valid UTF-8 text.", exception);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("A Gmail checkpoint is not valid UTF-8 text.", exception);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("A Gmail checkpoint has an invalid timestamp.", exception);
        }

        return new GmailPimCheckpointBaseline(
            new SyncCheckpoint(accountId, folderId, state, updatedAt),
            CreateGmailPimCheckpointGeneration(accountId, folderId, true, stateBytes, timestampBytes));
    }

    private static GmailPimCheckpointGeneration CreateGmailPimCheckpointGeneration(
        string accountId,
        string folderId,
        bool present,
        ReadOnlySpan<byte> stateBytes,
        ReadOnlySpan<byte> timestampBytes)
    {
        using var hashPhysicalScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
            () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), ProfileMutationDomain.CurrentPhysicalResources);
        var hash = hashPhysicalScope.Value;
        try
        {
            AppendGmailPimGenerationPart(hash, "tapal.gmail.pim.checkpoint.v1"u8);
            AppendGmailPimGenerationPart(hash, GmailPimStrictUtf8.GetBytes(accountId));
            AppendGmailPimGenerationPart(hash, GmailPimStrictUtf8.GetBytes(folderId));
            AppendGmailPimGenerationPart(hash, present ? "present"u8 : "absent"u8);
            if (present)
            {
                // SQL admits only TEXT. Include its exact storage type and raw bytes;
                // neither Unicode normalization nor DateTimeOffset parsing changes CAS.
                AppendGmailPimGenerationPart(hash, "text"u8);
                AppendGmailPimGenerationPart(hash, stateBytes);
                AppendGmailPimGenerationPart(hash, "text"u8);
                AppendGmailPimGenerationPart(hash, timestampBytes);
            }
            return new GmailPimCheckpointGeneration(present, hash.GetHashAndReset());

        }
        catch (Exception physicalBodyFailure)
        { hashPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
    }

    private static void AppendGmailPimGenerationPart(
        IncrementalHash hash,
        ReadOnlySpan<byte> bytes)
    {
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private static void ValidateGmailPimBaselineAccountId(string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            throw new InvalidOperationException("The reserved sample account has no Gmail PIM baseline.");
        try
        {
            if (GmailPimStrictUtf8.GetByteCount(accountId) > MaximumGmailPimAccountIdBytes ||
                accountId.Any(char.IsControl))
                throw new ArgumentException("The Gmail PIM account ID is invalid.", nameof(accountId));
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("The Gmail PIM account ID is not valid UTF-8.", nameof(accountId), exception);
        }
    }
}
