using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // This observes one existing database snapshot. It neither enrolls a new
    // profile nor supplies a trusted pre-write epoch/head or retry authority.
    public async Task<RuleOriginalJournalIdentityObservation> ObserveEstablishedOriginalRuleJournalIdentityAsync(
        RuleOriginalJournalIdentityObservationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsLowerHex(request.ExpectedProfileFingerprint, 64))
            return Held(RuleOriginalJournalIdentityDisposition.InvalidProfileBindingHeld);

        // The existing lifecycle lease and read connection are both required.
        // WAL/SHM are required conservatively: a clean checkpoint may remove
        // them, in which case this source-only route holds rather than asking a
        // read-only SQLite open to manufacture new sidecar state.
        if (!Directory.Exists(Path.GetDirectoryName(options.DatabasePath)) ||
            !File.Exists(options.DatabasePath) ||
            !File.Exists(options.DatabasePath + ".lifecycle.lock"))
            return Held(RuleOriginalJournalIdentityDisposition.MissingDatabaseOrLeaseHeld);

        try
        {
            var lifecycleLease = await AcquireExistingOperationLeaseAsync(cancellationToken);
            await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
            using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
            try
            {
                await initializationGate.WaitAsync(cancellationToken);
                try
                {
                    if (!initialized)
                        return Held(RuleOriginalJournalIdentityDisposition.UnestablishedHeld);
                }
                finally { initializationGate.Release(); }

                var walExists = File.Exists(options.DatabasePath + "-wal");
                var shmExists = File.Exists(options.DatabasePath + "-shm");
                if (walExists != shmExists)
                    return Held(RuleOriginalJournalIdentityDisposition.MissingSidecarHeld);
                var checkpointedWithoutSidecars = !walExists && !shmExists;

                var connection = await OpenExistingRuleJournalReadConnectionAsync(
                    cancellationToken, immutableCheckpointedRead: checkpointedWithoutSidecars);
                await using var profilePhysical2 = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        var objects = new HashSet<string>(StringComparer.Ordinal);
                        {
                var schema = CreateCommand(connection, """
                SELECT CASE WHEN typeof(name) = 'text' AND
                    name IN ('rule_original_journal_identity', 'rule_original_executions', 'rule_original_preview_captures', 'rule_original_undos')
                    THEN name ELSE NULL END,
                    CASE WHEN typeof(type) = 'text' AND type = 'table'
                    THEN 1 ELSE 0 END
                FROM sqlite_master
                WHERE name IN ('rule_original_journal_identity', 'rule_original_executions', 'rule_original_preview_captures', 'rule_original_undos')
                LIMIT 5;
                """, transaction);
                            await using var profilePhysical4 = RetainProfileSqlResource(schema);
                            try

                            {
                                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await schema.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical5 = RetainProfileSqlResource(reader);
                                try
                                {
                                    while (await reader.ReadAsync(cancellationToken))
                                    {
                                        if (reader.IsDBNull(0) || reader.IsDBNull(1) ||
                                            reader.GetInt64(1) != 1 || !objects.Add(reader.GetString(0)))
                                            return Held(RuleOriginalJournalIdentityDisposition.CorruptJournalHeld);
                                    }
                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        if (!objects.Contains("rule_original_journal_identity") ||
                            !objects.Contains("rule_original_executions"))
                            return Held(RuleOriginalJournalIdentityDisposition.MissingJournalHeld);

                        if (objects.Contains("rule_original_undos") && !objects.Contains("rule_original_preview_captures"))
                            return Held(RuleOriginalJournalIdentityDisposition.CorruptJournalHeld);

                        string epoch;
                        long head;
                        {
                var identity = CreateCommand(connection, """
                SELECT CASE WHEN typeof(singleton) = 'integer' AND
                    singleton = 1 THEN singleton ELSE NULL END,
                   CASE WHEN typeof(database_epoch) = 'text' AND
                    length(database_epoch) = 32 AND
                    length(CAST(database_epoch AS BLOB)) = 32 AND
                    instr(database_epoch, char(0)) = 0 AND
                    database_epoch NOT GLOB '*[^0-9a-f]*'
                    THEN database_epoch ELSE NULL END,
                   CASE WHEN typeof(head_revision) = 'integer' AND
                    head_revision >= 0 THEN head_revision ELSE NULL END
                FROM rule_original_journal_identity LIMIT 2;
                """, transaction);
                            await using var profilePhysical6 = RetainProfileSqlResource(identity);
                            try

                            {
                                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await identity.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical7 = RetainProfileSqlResource(reader);
                                try
                                {
                                    if (!await reader.ReadAsync(cancellationToken))
                                        return Held(RuleOriginalJournalIdentityDisposition.MissingJournalHeld);
                                    if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) ||
                                        reader.GetInt64(0) != 1)
                                        return Held(RuleOriginalJournalIdentityDisposition.CorruptJournalHeld);
                                    epoch = reader.GetString(1);
                                    head = reader.GetInt64(2);
                                    if (await reader.ReadAsync(cancellationToken) || !IsLowerHex(epoch, 32))
                                        return Held(RuleOriginalJournalIdentityDisposition.CorruptJournalHeld);
                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }

                        var rows = 0;
                        var foreign = false;
                        var corrupt = false;
                        // Same-snapshot profile/count census covers both immutable formats.
                        // Absence preserves the exact older query and never creates a table.
                        {
                            var profiles = CreateCommand(connection,
                objects.Contains("rule_original_undos") ? """
                SELECT CASE WHEN typeof(profile_fingerprint) = 'text' AND
                    length(profile_fingerprint) = 64 AND
                    length(CAST(profile_fingerprint AS BLOB)) = 64 AND
                    instr(profile_fingerprint, char(0)) = 0 AND
                    profile_fingerprint NOT GLOB '*[^0-9a-f]*'
                    THEN profile_fingerprint ELSE NULL END,
                   CASE WHEN typeof(database_epoch) = 'text' AND
                    length(database_epoch) = 32 AND
                    length(CAST(database_epoch AS BLOB)) = 32 AND
                    instr(database_epoch, char(0)) = 0 AND
                    database_epoch NOT GLOB '*[^0-9a-f]*'
                    THEN database_epoch ELSE NULL END
                FROM (
                    SELECT profile_fingerprint, database_epoch FROM rule_original_executions
                    UNION ALL
                    SELECT profile_fingerprint, database_epoch FROM rule_original_preview_captures
                    UNION ALL
                    SELECT profile_fingerprint, database_epoch FROM rule_original_undos
                ) LIMIT 1025;
                """ : objects.Contains("rule_original_preview_captures") ? """
                SELECT CASE WHEN typeof(profile_fingerprint) = 'text' AND
                    length(profile_fingerprint) = 64 AND
                    length(CAST(profile_fingerprint AS BLOB)) = 64 AND
                    instr(profile_fingerprint, char(0)) = 0 AND
                    profile_fingerprint NOT GLOB '*[^0-9a-f]*'
                    THEN profile_fingerprint ELSE NULL END,
                   CASE WHEN typeof(database_epoch) = 'text' AND
                    length(database_epoch) = 32 AND
                    length(CAST(database_epoch AS BLOB)) = 32 AND
                    instr(database_epoch, char(0)) = 0 AND
                    database_epoch NOT GLOB '*[^0-9a-f]*'
                    THEN database_epoch ELSE NULL END
                FROM (
                    SELECT profile_fingerprint, database_epoch FROM rule_original_executions
                    UNION ALL
                    SELECT profile_fingerprint, database_epoch FROM rule_original_preview_captures
                ) LIMIT 1025;
                """ : """
                SELECT CASE WHEN typeof(profile_fingerprint) = 'text' AND
                    length(profile_fingerprint) = 64 AND
                    length(CAST(profile_fingerprint AS BLOB)) = 64 AND
                    instr(profile_fingerprint, char(0)) = 0 AND
                    profile_fingerprint NOT GLOB '*[^0-9a-f]*'
                    THEN profile_fingerprint ELSE NULL END,
                   CASE WHEN typeof(database_epoch) = 'text' AND
                    length(database_epoch) = 32 AND
                    length(CAST(database_epoch AS BLOB)) = 32 AND
                    instr(database_epoch, char(0)) = 0 AND
                    database_epoch NOT GLOB '*[^0-9a-f]*'
                    THEN database_epoch ELSE NULL END
                FROM rule_original_executions LIMIT 1025;
                """, transaction);
                            await using var profilePhysical8 = RetainProfileSqlResource(profiles);
                            try

                            {
                                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await profiles.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical9 = RetainProfileSqlResource(reader);
                                try
                                {
                                    while (await reader.ReadAsync(cancellationToken))
                                    {
                                        rows++;
                                        if (rows > 1024 || reader.IsDBNull(0) || reader.IsDBNull(1))
                                        {
                                            corrupt = true;
                                            break;
                                        }
                                        var profile = reader.GetString(0);
                                        var rowEpoch = reader.GetString(1);
                                        if (!IsLowerHex(profile, 64) || !string.Equals(rowEpoch, epoch, StringComparison.Ordinal))
                                            corrupt = true;
                                        else if (!string.Equals(profile, request.ExpectedProfileFingerprint, StringComparison.Ordinal))
                                            foreign = true;
                                    }
                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        if (corrupt || head < rows || (head != 0 && rows == 0))
                            return Held(RuleOriginalJournalIdentityDisposition.CorruptJournalHeld);
                        if (foreign)
                            return Held(RuleOriginalJournalIdentityDisposition.ForeignProfileHeld);
                        var walStillExists = File.Exists(options.DatabasePath + "-wal");
                        var shmStillExists = File.Exists(options.DatabasePath + "-shm");
                        if (checkpointedWithoutSidecars
                            ? (walStillExists || shmStillExists)
                            : (!walStillExists || !shmStillExists))
                            return Held(RuleOriginalJournalIdentityDisposition.MissingSidecarHeld);

                        await transaction.CommitAsync(cancellationToken);
                        return new(RuleOriginalJournalIdentityDisposition.Observed, epoch, head,
                            rows == 0 ? RuleOriginalJournalProfileBinding.NoOriginalRows :
                                RuleOriginalJournalProfileBinding.MatchingOriginalRows);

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
        catch (OperationCanceledException) { throw; }
        catch (OutOfMemoryException) { throw; }
        catch (PlatformNotSupportedException error)
        {
            return Held(RuleOriginalJournalIdentityDisposition.Unsupported, error.GetType().Name);
        }
        catch (FileNotFoundException error)
        {
            return Held(RuleOriginalJournalIdentityDisposition.MissingDatabaseOrLeaseHeld,
                error.GetType().Name);
        }
        catch (DirectoryNotFoundException error)
        {
            return Held(RuleOriginalJournalIdentityDisposition.MissingDatabaseOrLeaseHeld,
                error.GetType().Name);
        }
        catch (LocalStoreFailureException error) when (
            error.InnerException is FileNotFoundException or DirectoryNotFoundException)
        {
            return Held(RuleOriginalJournalIdentityDisposition.MissingDatabaseOrLeaseHeld,
                error.InnerException.GetType().Name);
        }
        catch (LocalStoreFailureException error) when (error.Kind == LocalStoreFailureKind.Corrupt)
        {
            return Held(RuleOriginalJournalIdentityDisposition.CorruptJournalHeld,
                error.GetType().Name);
        }
        catch (SqliteException error)
        {
            return Held(error.SqliteErrorCode is 1 or 11 or 26
                    ? RuleOriginalJournalIdentityDisposition.CorruptJournalHeld
                    : RuleOriginalJournalIdentityDisposition.AccessHeld,
                error.GetType().Name);
        }
        catch (Exception error)
        {
            // An opening or disposal fault must not return an Observed receipt.
            return Held(RuleOriginalJournalIdentityDisposition.AccessHeld,
                error.GetType().Name);
        }
    }

    private static RuleOriginalJournalIdentityObservation Held(
        RuleOriginalJournalIdentityDisposition disposition, string? faultType = null) =>
        new(disposition, null, null, RuleOriginalJournalProfileBinding.None, faultType);
}
