using Tapal.Core.Domain;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // This nonce stays in the actual original store. An opaque DTO or a friend
    // caller cannot manufacture the original transaction-issued observation.
    private readonly object originalTaskRestoreIssuer = new();
    internal sealed class OriginalTaskRestoreTransaction : IDisposable
    {
        private readonly SqliteLocalMailStore store;
        private readonly SqliteConnection connection;
        private readonly SqliteTransaction transaction;
        private readonly RestoreAttemptWrite attempt;
        private readonly ProfileTransferRestoreInputSession.OwnedConsumptionItem borrower;
        private readonly RuleProfileRootIoAdmission root;
        private readonly Action requireTarget;
        private readonly int ordinal;
        private int active = 1;
        private OriginalTaskRestoreTransaction(SqliteLocalMailStore store, SqliteConnection connection,
            SqliteTransaction transaction, RestoreAttemptWrite attempt,
            ProfileTransferRestoreInputSession.OwnedConsumptionItem borrower,
            RuleProfileRootIoAdmission root, int ordinal, Action requireTarget)
        {
            this.store = store; this.connection = connection; this.transaction = transaction;
            this.attempt = attempt; this.borrower = borrower; this.root = root;
            this.ordinal = ordinal; this.requireTarget = requireTarget;
        }
        internal static OriginalTaskRestoreTransaction Issue(object privateIssuer, SqliteLocalMailStore store,
            SqliteConnection connection, SqliteTransaction transaction, string actualEpoch,
            RestoreAttemptWrite attempt, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrower,
            int ordinal, Action requireTarget)
        {
            if (!ReferenceEquals(privateIssuer, store.originalTaskRestoreIssuer) || !attempt.AdmissionKnown ||
                actualEpoch != attempt.TargetEpoch || actualEpoch == attempt.SourceEpoch)
                throw InvalidPeerRestore();
            var root = RuleProfileRootIoAdmission.Current ?? throw InvalidPeerRestore();
            var issued = new OriginalTaskRestoreTransaction(store, connection, transaction, attempt, borrower, root, ordinal, requireTarget);
            issued.RequireOriginal(); return issued;
        }
        internal void RequireOriginal()
        {
            requireTarget();
            if (Volatile.Read(ref active) != 1 || !ReferenceEquals(RuleProfileRootIoAdmission.Current, root) ||
                connection.State != System.Data.ConnectionState.Open || !ReferenceEquals(transaction.Connection, connection) ||
                !attempt.AdmissionKnown || borrower.Item.ItemId != attempt.Plan.ManifestItem(ordinal).ItemId ||
                !ReferenceEquals(borrower.PeerImportDisposition(attempt.Plan).TaskCarrier, attempt.Plan.Entry(ordinal).TaskCarrier))
                throw InvalidPeerRestore();
            borrower.RequireCurrentTaskCarrier(attempt.Plan);
            attempt.Target.RequireOriginalTaskOutcome(store, attempt, borrower, ordinal);
        }
        internal SupportedRestoreTaskOutcomeResource CreateResource(ISupportedRestoreLocalTaskTarget actualTask)
        {
            RequireOriginal();
            return attempt.Target.CreateOriginalTaskOutcome(this, attempt, borrower, ordinal, actualTask);
        }
        // No ownership of Main transaction/connection is transferred or closed.
        public void Dispose() => Interlocked.Exchange(ref active, 0);
    }
    private OriginalTaskRestoreTransaction IssueOriginalTaskRestoreTransaction(SqliteConnection connection,
        SqliteTransaction transaction, string epoch, RestoreAttemptWrite attempt,
        ProfileTransferRestoreInputSession.OwnedConsumptionItem borrower, int ordinal, Action requireTarget) =>
        OriginalTaskRestoreTransaction.Issue(originalTaskRestoreIssuer, this, connection, transaction, epoch,
            attempt, borrower, ordinal, requireTarget);

    internal async Task<string> ObserveOriginalTaskRestoreAttemptAsync(SupportedRestoreTaskOutcomeBinding binding, CancellationToken token)
    {
        var root = RuleProfileRootIoAdmission.Current ?? throw InvalidPeerRestore();
        ProfileOwnedDatabaseLease? lifecycle = null; IProfileMutationExecution? execution = null;
        SqliteConnection? connection = null; SqliteTransaction? transaction = null;
        var result = "Unavailable";
        try
        {
            // Missing Main remains a separate observation. No selected startup,
            // initialization, key provisioning or ReadWrite opener is used.
            if (!File.Exists(options.DatabasePath))
            {
                if (Directory.Exists(options.DatabasePath) || new FileInfo(options.DatabasePath).LinkTarget is not null) throw InvalidPeerRestore();
                return result;
            }
            RequireSelectedProfileFiles();
            lifecycle = await root.AcquireLifecycleAsync(options.DatabasePath, true, token).ConfigureAwait(false);
            execution = lifecycle.EnterExecution();
            var actualLoan = ProfileMutationDomain.CurrentPhysicalResources ?? throw InvalidPeerRestore();
            if (!options.EncryptAtRest || secretStore is null || options.RequiredExistingProfile is not { } profile ||
                profile.InstallationId != binding.InstallationId || profile.ProfileFingerprint != binding.ProfileId ||
                profile.DatabaseEpoch != binding.TargetEpoch) throw InvalidPeerRestore();
            var key = await ProfileSecretRead.ReadAsync(secretStore, options.EncryptionKeyName, actualLoan, token).ConfigureAwait(false);
            if (key is not { Length: > 0 and <= 128 }) throw InvalidPeerRestore();
            SqliteRuntime.Initialize();
            connection = AcquireProfileSqlPhysicalResource(() => new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = options.DatabasePath, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString()));
            await connection.OpenAsync(token).ConfigureAwait(false);
            await ExecuteTaskObservationPragmaAsync(connection, $"PRAGMA key = '{EscapePragmaString(key)}';", token).ConfigureAwait(false);
            var cipher = await ScalarAsync<string>(connection, "PRAGMA cipher_version;", token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(cipher)) throw InvalidPeerRestore();
            RequireSelectedProfileFiles();
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, token).ConfigureAwait(false);
            if (identity is null || identity.Value.Epoch != binding.TargetEpoch) throw InvalidPeerRestore();
            var catalog = await ReadExactSelectedCatalogAsync(connection, transaction, token).ConfigureAwait(false);
            if (catalog is not (105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog)) throw InvalidPeerRestore();
            await RequireExactSelectedOriginalSchemaAsync(connection, transaction, catalog, token).ConfigureAwait(false);
            var values = new (string Name, object? Value)[] { ("$attempt",binding.MainAttemptId),("$target",binding.TargetEpoch),
                ("$fence",binding.FenceSha256),("$source",binding.SourceEpoch),("$manifest",binding.ManifestSha256),("$items",binding.ManifestItems) };
            var state = await ScalarAsync<long>(connection, """
                SELECT COALESCE((SELECT CASE state WHEN 'Admitted' THEN 1 WHEN 'Committed' THEN 2 WHEN 'Held' THEN 3 ELSE -1 END
                FROM restore_import_attempts WHERE id=$attempt AND target_epoch=$target AND target_fence_sha256=$fence
                    AND source_epoch=$source AND manifest_sha256=$manifest AND manifest_items=$items AND policy_version=1),0);
                """, token, transaction, values).ConfigureAwait(false);
            var sameId = await ScalarAsync<long>(connection, "SELECT count(*) FROM restore_import_attempts WHERE id=$attempt;",
                token, transaction, ("$attempt",binding.MainAttemptId)).ConfigureAwait(false);
            if (state is < 0 or > 3 || (state == 0 ? sameId != 0 : sameId != 1)) throw InvalidPeerRestore();
            var legacyItems = await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_items WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false);
            var currentItems = catalog >= 109 ? await ScalarAsync<long>(connection,
                "SELECT count(*) FROM restore_import_items_v8 WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false) : 0;
            var legacyQuarantines = await ScalarAsync<long>(connection,
                "SELECT count(*) FROM restore_import_quarantine_items WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false);
            var currentQuarantines = catalog >= 109 ? await ScalarAsync<long>(connection,
                "SELECT count(*) FROM restore_import_quarantine_items_v8 WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false) : 0;
            var filesItems = catalog is 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog ? await ScalarAsync<long>(connection,
                "SELECT count(*) FROM restore_import_items_v9 WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false) : 0;
            var filesQuarantines = catalog is 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog ? await ScalarAsync<long>(connection,
                "SELECT count(*) FROM restore_import_quarantine_items_v9 WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false) : 0;
            if (filesItems < 0 || filesQuarantines < 0 || filesItems == 0 && filesQuarantines != 0 ||
                filesItems != 0 && (legacyItems != 0 || legacyQuarantines != 0 || currentItems != 0 || currentQuarantines != 0)) throw InvalidPeerRestore();
            var historyItems = catalog is 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog ? await ScalarAsync<long>(connection,
                "SELECT count(*) FROM restore_import_items_v10 WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false) : 0;
            var historyQuarantines = catalog is 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog ? await ScalarAsync<long>(connection,
                "SELECT count(*) FROM restore_import_quarantine_items_v10 WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false) : 0;
            if (historyItems < 0 || historyQuarantines < 0 || historyItems == 0 && historyQuarantines != 0 ||
                historyItems != 0 && (legacyItems != 0 || legacyQuarantines != 0 || currentItems != 0 || currentQuarantines != 0 || filesItems != 0 || filesQuarantines != 0)) throw InvalidPeerRestore();
            var identityFamily = historyItems != 0 ? 10 : filesItems != 0 ? 9 : currentItems != 0 ? 8 : 1;
            var currentFamily = identityFamily >= 8;
            if (legacyItems < 0 || currentItems < 0 || legacyQuarantines < 0 || currentQuarantines < 0 ||
                currentFamily && (legacyItems != 0 || legacyQuarantines != 0) ||
                !currentFamily && currentQuarantines != 0) throw InvalidPeerRestore();
            var itemTable = identityFamily == 10 ? "restore_import_items_v10" : identityFamily == 9 ? "restore_import_items_v9" : currentFamily ? "restore_import_items_v8" : "restore_import_items";
            var quarantineTable = identityFamily == 10 ? "restore_import_quarantine_items_v10" : identityFamily == 9 ? "restore_import_quarantine_items_v9" : currentFamily ? "restore_import_quarantine_items_v8" : "restore_import_quarantine_items";
            var items = identityFamily == 10 ? historyItems : identityFamily == 9 ? filesItems : currentFamily ? currentItems : legacyItems;
            var malformed = await ScalarAsync<long>(connection,$"""
                SELECT count(*) FROM {itemTable} WHERE attempt_id=$attempt AND
                    (typeof(manifest_ordinal)!='integer' OR manifest_ordinal<0 OR manifest_ordinal>=$items OR
                     typeof(item_id)!='text' OR length(CAST(item_id AS BLOB))!=64 OR instr(item_id,char(0))!=0 OR
                     typeof(payload_kind)!='integer' OR typeof(payload_schema)!='integer' OR
                     typeof(plaintext_length)!='integer' OR plaintext_length<0 OR
                     typeof(plaintext_sha256)!='text' OR length(CAST(plaintext_sha256 AS BLOB))!=64 OR
                     instr(plaintext_sha256,char(0))!=0 OR typeof(delivered_rows)!='integer' OR delivered_rows<0 OR
                     state NOT IN ('Planned','ValidatedControl','ValidatedEmpty','Imported','Quarantined'));
                """,token,transaction,("$attempt",binding.MainAttemptId),("$items",binding.ManifestItems)).ConfigureAwait(false);
            var evidence = await ObserveOriginalTaskAttemptEvidenceAsync(connection,transaction,binding,catalog,identityFamily,token).ConfigureAwait(false);
            var maps = evidence.Mappings;
            var q = await ScalarAsync<long>(connection,"SELECT count(*) FROM " + quarantineTable + " WHERE attempt_id=$attempt AND state='Committed';",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false);
            if (items < 0 || items > binding.ManifestItems || maps < 0 || maps > binding.ExpectedMappings || q < 0 || q > binding.QuarantineItems || malformed != 0 ||
                state == 0 && (items != 0 || maps != 0 || q != 0 || evidence.Format is not null) || state != 0 && items != binding.ManifestItems ||
                state == 2 && (evidence.Format is null || maps != binding.ExpectedMappings || q != binding.QuarantineItems)) throw InvalidPeerRestore();
            await RequireOriginalTaskObservationItemSchemasAsync(connection, transaction, binding, itemTable, token).ConfigureAwait(false);
            if (state != 0 && await ScalarAsync<long>(connection,$"""
                SELECT count(*) FROM {itemTable} WHERE attempt_id=$attempt AND manifest_ordinal=$ordinal AND
                    item_id=$item AND payload_kind=9 AND payload_schema=1 AND plaintext_sha256=$sha;
                """,token,transaction,("$attempt",binding.MainAttemptId),("$ordinal",binding.Carrier.ManifestOrdinal),
                    ("$item",binding.Carrier.ItemId),("$sha",binding.Carrier.PlaintextSha256)).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
            await transaction.CommitAsync(token).ConfigureAwait(false); // original read-only point snapshot only
            result = state switch { 0 => "Absent", 1 => "Admitted", 2 => "Committed", _ => "Held" };
        }
        catch (Exception error) { root.RecordBodyFailure(error); }
        finally
        {
            if (transaction is not null) try { await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false); } catch (Exception error) { root.RecordRetirementFailure(error); }
            if (connection is not null) try { await RetireProfileSqlResourceAsync(connection).ConfigureAwait(false); } catch (Exception error) { root.RecordRetirementFailure(error); }
            if (execution is not null) try { execution.Dispose(); } catch (Exception error) { root.RecordRetirementFailure(error); }
            if (lifecycle is not null) try { await lifecycle.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { root.RecordRetirementFailure(error); }
        }
        return result;
    }
    private static async Task<(long Mappings, int? Format)> ObserveOriginalTaskAttemptEvidenceAsync(
        SqliteConnection connection, SqliteTransaction transaction, SupportedRestoreTaskOutcomeBinding binding,
        int catalog, int identityFamily, CancellationToken token)
    {
        async Task<long> Count(string table, int format, bool exact)
        {
            // Only closed compiled names/formats supplied below; IDs remain
            // parameters. Current missing Main never suppresses saved Task ACK.
            var all = await ScalarAsync<long>(connection,"SELECT count(*) FROM " + table + " WHERE attempt_id=$attempt;",
                token,transaction,("$attempt",binding.MainAttemptId)).ConfigureAwait(false);
            if (all < 0 || all > (table.Contains("observations",StringComparison.Ordinal) ? binding.ManifestItems : binding.ExpectedMappings))
                throw InvalidPeerRestore();
            if (exact && await ScalarAsync<long>(connection,"SELECT count(*) FROM " + table +
                " WHERE attempt_id=$attempt AND evidence_format=$format;",token,transaction,
                ("$attempt",binding.MainAttemptId),("$format",format)).ConfigureAwait(false) != all) throw InvalidPeerRestore();
            return all;
        }
        var observations4 = await Count("restore_import_item_observations_v4",4,true).ConfigureAwait(false);
        var mappings4 = await Count("restore_import_typed_identity_maps_v4",4,true).ConfigureAwait(false);
        long observations5 = 0, mappings5 = 0;
        if (catalog >= 106)
        {
            observations5 = await Count("restore_import_item_observations_v5",5,true).ConfigureAwait(false);
            mappings5 = await Count("restore_import_typed_identity_maps_v5",5,true).ConfigureAwait(false);
        }
        long observations6 = 0, mappings6 = 0;
        if (catalog >= 107)
        {
            observations6 = await Count("restore_import_item_observations_v6",6,true).ConfigureAwait(false);
            mappings6 = await Count("restore_import_typed_identity_maps_v6",6,true).ConfigureAwait(false);
        }
        long observations7 = 0, mappings7 = 0;
        if (catalog >= 108)
        {
            observations7 = await Count("restore_import_item_observations_v7",7,true).ConfigureAwait(false);
            mappings7 = await Count("restore_import_typed_identity_maps_v7",7,true).ConfigureAwait(false);
        }
        long observations8 = 0, mappings8 = 0;
        if (catalog >= 109)
        {
            observations8 = await Count("restore_import_item_observations_v8",8,true).ConfigureAwait(false);
            mappings8 = await Count("restore_import_typed_identity_maps_v8",8,true).ConfigureAwait(false);
        }
        long observations9 = 0, mappings9 = 0;
        if (catalog is 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog)
        {
            observations9 = await Count("restore_import_item_observations_v9",9,true).ConfigureAwait(false);
            mappings9 = await Count("restore_import_typed_identity_maps_v9",9,true).ConfigureAwait(false);
        }
        long observations10 = 0, mappings10 = 0;
        if (catalog is 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog)
        {
            observations10 = await Count("restore_import_item_observations_v10",10,true).ConfigureAwait(false);
            mappings10 = await Count("restore_import_typed_identity_maps_v10",10,true).ConfigureAwait(false);
        }
        if (identityFamily == 10)
        {
            if (observations9 != 0 || mappings9 != 0 || observations8 != 0 || mappings8 != 0) throw InvalidPeerRestore();
        }
        else if (observations10 != 0 || mappings10 != 0) throw InvalidPeerRestore();
        if (identityFamily == 9 || identityFamily == 10)
        {
            if (observations8 != 0 || mappings8 != 0) throw InvalidPeerRestore();
        }
        else if (observations9 != 0 || mappings9 != 0) throw InvalidPeerRestore();
        if (identityFamily >= 8)
        {
            // Control-only/empty-SQL attempts still cannot mix historical
            // generations with their full-identity item and quarantine family.
            if (await Count("restore_import_item_observations_v2",2,true).ConfigureAwait(false) != 0 ||
                await Count("restore_import_typed_identity_maps",2,true).ConfigureAwait(false) != 0 ||
                await Count("restore_import_item_observations_v3",3,true).ConfigureAwait(false) != 0 ||
                await Count("restore_import_typed_identity_maps_v3",3,true).ConfigureAwait(false) != 0 ||
                await Count("restore_import_identity_maps",0,false).ConfigureAwait(false) != 0 ||
                observations4 != 0 || mappings4 != 0 || observations5 != 0 || mappings5 != 0 ||
                observations6 != 0 || mappings6 != 0 || observations7 != 0 || mappings7 != 0)
                throw InvalidPeerRestore();
        }
        else if (observations8 != 0 || mappings8 != 0) throw InvalidPeerRestore();
        var generations = (observations4 != 0 || mappings4 != 0 ? 1 : 0) +
            (observations5 != 0 || mappings5 != 0 ? 1 : 0) + (observations6 != 0 || mappings6 != 0 ? 1 : 0) +
            (observations7 != 0 || mappings7 != 0 ? 1 : 0) + (observations8 != 0 || mappings8 != 0 ? 1 : 0) +
            (observations9 != 0 || mappings9 != 0 ? 1 : 0) + (observations10 != 0 || mappings10 != 0 ? 1 : 0);
        if (generations > 1 || observations4 == 0 && mappings4 != 0 ||
            observations5 == 0 && mappings5 != 0 || observations6 == 0 && mappings6 != 0 ||
            observations7 == 0 && mappings7 != 0 || observations8 == 0 && mappings8 != 0 ||
            observations9 == 0 && mappings9 != 0 || observations10 == 0 && mappings10 != 0) throw InvalidPeerRestore();
        // An interrupted Admitted/Held attempt can have neither generation.
        // Its state stays observable without guessing a new admission/format.
        if (observations4 != 0) return (mappings4,4);
        if (observations5 != 0) return (mappings5,5);
        if (observations6 != 0) return (mappings6,6);
        if (observations7 != 0) return (mappings7,7);
        if (observations8 != 0) return (mappings8,8);
        if (observations9 != 0) return (mappings9,9);
        if (observations10 != 0) return (mappings10,10);
        return (0,null);
    }

    private static async Task RequireOriginalTaskObservationItemSchemasAsync(SqliteConnection connection,
        SqliteTransaction transaction, SupportedRestoreTaskOutcomeBinding binding, string itemTable, CancellationToken token)
    {
        var command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
        await using var commandOwner = RetainProfileSqlResource(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT DISTINCT payload_kind,payload_schema,typeof(payload_kind),typeof(payload_schema) " +
                "FROM " + itemTable + " WHERE attempt_id=$attempt LIMIT $maximum;";
            command.Parameters.AddWithValue("$attempt", binding.MainAttemptId);
            command.Parameters.AddWithValue("$maximum", checked(binding.ManifestItems + 1));
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token)).ConfigureAwait(false);
            await using var readerOwner = RetainProfileSqlResource(reader);
            try
            {
                var seen = 0;
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    if (++seen > binding.ManifestItems || reader.FieldCount != 4 ||
                        reader.GetString(2) != "integer" || reader.GetString(3) != "integer") throw InvalidPeerRestore();
                    var kind = reader.GetInt64(0); var schema = reader.GetInt64(1);
                    if (kind is < int.MinValue or > int.MaxValue || schema is < int.MinValue or > int.MaxValue ||
                        !Enum.IsDefined((ProfileTransferPayloadKind)(int)kind) ||
                        !ProfileTransferManifestCodec.SupportsPayloadSchema((ProfileTransferPayloadKind)(int)kind, (int)schema))
                        throw InvalidPeerRestore();
                }
            }
            catch (Exception error) { readerOwner.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        }
        catch (Exception error) { commandOwner.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }
    private static async Task ExecuteTaskObservationPragmaAsync(SqliteConnection connection, string sql, CancellationToken token)
    {
        var command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
        await using var actual = RetainProfileSqlResource(command);
        try { command.CommandText = sql; await command.ExecuteNonQueryAsync(token).ConfigureAwait(false); }
        catch (Exception error) { actual.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }
}
