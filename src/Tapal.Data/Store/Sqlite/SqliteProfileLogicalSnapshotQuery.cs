using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // One canonical logical reader, with separate genuine current and historical
    // transports. No parsed observation or matching path issues a read owner.
    private abstract class ProfileSqlBorrowedRead
    {
        internal readonly SqliteLocalMailStore Store;
        internal readonly ProfileSqlQuery Query;
        internal readonly Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> ConsumeBorrowedPage;
        internal ProfileLogicalSqlSection Known = ProfileLogicalSnapshotCodec.CaptureSection(
            ProfileLogicalSqlReadState.Unobserved, null, null, null, null, null, null,
            Array.Empty<ProfileLogicalSqlTableObservation>());
        internal Exception? FirstFailure;
        internal ProfileLogicalSqlFault? FirstFault;
        internal bool ReadCommitKnown;
        internal int? ObservedCatalog;
        internal string? ObservedSchema, ObservedEpoch;
        internal long? ObservedHead;
        internal ProfileLogicalSqlTextEncoding? TextEncoding;
        internal readonly List<ProfileLogicalSqlTableObservation> ObservedTables = new(ProfileLogicalSqlLimits.MaximumTables);
        internal int Invoked;
        protected ProfileSqlBorrowedRead(SqliteLocalMailStore store, ProfileSqlQuery query,
            Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> consumeBorrowedPage)
        { Store = store; Query = query; ConsumeBorrowedPage = consumeBorrowedPage; }
        // Current-only downstream routes retain their exact source context.
        // A historical transport must never synthesize or borrow that grant.
        internal virtual SourceSnapshotContext Context => throw ProfileSqlOwnership();
        internal abstract void RequireCurrent();
        protected abstract void RecordActual(Exception error);
        internal void Record(Exception error, ProfileLogicalSqlFault fault)
        {
            if (FirstFailure is null) { FirstFailure = error; FirstFault = fault; }
            RecordActual(error); // Exact source owner before observer or retirement.
        }
    }

    private sealed class CurrentProfileSqlBorrowedRead : ProfileSqlBorrowedRead
    {
        private readonly SourceSnapshotContext context;
        private readonly SqliteConnection connection;
        private readonly SqliteTransaction transaction;
        internal CurrentProfileSqlBorrowedRead(SqliteLocalMailStore store, SourceSnapshotContext actual,
            SqliteConnection borrowedConnection, SqliteTransaction borrowedTransaction,
            Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> consumer)
            : base(store, new MicrosoftProfileSqlQuery(borrowedConnection, borrowedTransaction), consumer)
        { context = actual; connection = borrowedConnection; transaction = borrowedTransaction; }
        internal override SourceSnapshotContext Context => context;
        internal override void RequireCurrent()
        {
            if (!Store.OwnsSourceReadContext(context) || !ReferenceEquals(context.Operation.Context, context) ||
                context.Operation.Producer is null || context.Operation.Producer.IsCompleted ||
                connection.State != ConnectionState.Open || !ReferenceEquals(transaction.Connection, connection))
                throw ProfileSqlOwnership();
            var configuration = new SqliteConnectionStringBuilder(connection.ConnectionString);
            if (configuration.Mode != SqliteOpenMode.ReadOnly || configuration.Pooling ||
                !string.Equals(Path.GetFullPath(configuration.DataSource), Path.GetFullPath(Store.options.DatabasePath), StringComparison.Ordinal))
                throw ProfileSqlOwnership();
            Query.RequireCurrent(); // Same retained source/connection/transaction; no replacement.
        }
        protected override void RecordActual(Exception error) =>
            context.Operation.Result.Record(error, RuleOriginalSourceSnapshotFault.SqlSnapshot);
    }

    private ProfileSqlBorrowedRead BindProfileLogicalSqlRead(SourceSnapshotContext actualSourceContext,
        SqliteConnection actualBorrowedReadonlyConnection, SqliteTransaction actualBorrowedReadTransaction,
        Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> actualRetainedPageConsumer)
    {
        ArgumentNullException.ThrowIfNull(actualRetainedPageConsumer);
        var value = new CurrentProfileSqlBorrowedRead(this, actualSourceContext, actualBorrowedReadonlyConnection,
            actualBorrowedReadTransaction, actualRetainedPageConsumer);
        RequireProfileLogicalSqlRead(value); return value;
    }

    private void RequireProfileLogicalSqlRead(ProfileSqlBorrowedRead value)
    {
        if (!ReferenceEquals(value.Store, this)) throw ProfileSqlOwnership();
        value.RequireCurrent();
    }

    private async Task ReadProfileLogicalSqlAsync(ProfileSqlBorrowedRead retained, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref retained.Invoked, 1, 0) != 0) throw ProfileSqlOwnership();
        int? prefix = null; string? schemaSha = null; string? epoch = null; long? head = null;
        var observations = retained.ObservedTables;
        var phase = ProfileLogicalSqlFault.Ownership;
        try
        {
            cancellationToken.ThrowIfCancellationRequested(); RequireProfileLogicalSqlRead(retained);
            phase = ProfileLogicalSqlFault.Schema;
            RequireProfileSqlCompiledRegistry(retained.Query);
            if (retained.TextEncoding is null)
                await ReadProfileSqlEncodingAsync(retained, cancellationToken).ConfigureAwait(false);
            prefix = await ReadProfileSqlCatalogAsync(retained, cancellationToken).ConfigureAwait(false);
            if(MailCleaningCohortStorageFormat.IsSourceCatalog(prefix) ||
                MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix))
            {
                retained.Query.ReserveOwned(65536,512);
                observations.EnsureCapacity(StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix)
                    ? StopRetentionAndVcardOriginFormat.SelectedTableCount : MailCleaningCohortStorageFormat.SelectedTableCount);
                retained.Query.ReserveOwned(checked(64L*MailCleaningCohortTransferFormat.MigrationSqlCharacters+65536),
                    checked(8*MailCleaningCohortTransferFormat.MigrationSqlCharacters+1024));
            }
            if(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix))
                // The original Query admission hook prices the additional
                // compiled DDL before schema token factories. Implementations
                // must supply their actual owner; a no-op is not funding.
                retained.Query.ReserveOwned(checked(64L*MailSubscriptionCurrentActionsTransferFormat.MigrationSqlCharacters+65536),
                    checked(8*MailSubscriptionCurrentActionsTransferFormat.MigrationSqlCharacters+1024));
            if(StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix))
                retained.Query.ReserveOwned(checked(64L*StopRetentionAndVcardOriginFormat.MigrationSqlCharacters+65536),
                    checked(8*StopRetentionAndVcardOriginFormat.MigrationSqlCharacters+1024));
            if(prefix is 118 or 119 or 120)
            {
                retained.Query.ReserveOwned(32768,256); // Two extra table/column observations before factories and array growth; original logical owner.
                observations.EnsureCapacity(MailFutureRoutingLedgerStorageFormat.SelectedTableCount);
            }
            if(MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(prefix) || MailCleaningCohortStorageFormat.IsSourceCatalog(prefix) ||
                MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix))
                retained.Query.ReserveOwned(checked(64L*MimeCleaningProtectionEvidenceFormat.MigrationSqlCharacters+65536),
                    checked(8*MimeCleaningProtectionEvidenceFormat.MigrationSqlCharacters+1024));
            schemaSha = await RequireProfileSqlSchemaAsync(retained, prefix.Value, cancellationToken).ConfigureAwait(false);
            (epoch, head) = await ReadProfileSqlIdentityAsync(retained, cancellationToken).ConfigureAwait(false);
            if (prefix is 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or 120 or 121 or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog) await RequireHistoricalHeaderSourceLedgerAsync(retained, epoch, cancellationToken).ConfigureAwait(false);
            if(prefix is 118 or 119 or 120 or 121 or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog) await RequireFutureRoutingSourceLedgerAsync(retained,cancellationToken).ConfigureAwait(false);
            long totalRows = 0, totalEncoded = 0;
            // Complete count/type/length/reference and row-frame preflight for
            // every required table precedes any page allocation/consumer call.
            foreach (var definition in ProfileSqlTablesForCatalog(prefix.Value).Where(t => t.MinimumCatalog <= prefix.Value))
            {
                var table = ProfileLogicalSnapshotCodec.CaptureTable(observations.Count, definition.Name,
                    definition.HasRowId, definition.Derived ? ProfileLogicalSqlTableClass.DerivedCountOnly : ProfileLogicalSqlTableClass.Persisted,
                    definition.SchemaSha, definition.Columns,prefix.Value);
                phase = ProfileLogicalSqlFault.Read;
                var observed = await PreflightProfileSqlTableAsync(retained, table, actual => observations.Add(actual), cancellationToken).ConfigureAwait(false);
                Retain(ProfileLogicalSqlReadState.Incomplete, ProfileLogicalSqlFault.Read);
                if (table.Classification == ProfileLogicalSqlTableClass.Persisted)
                {
                    totalRows = checked(totalRows + observed.ObservedRowCount);
                    totalEncoded = checked(totalEncoded + observed.ObservedRawBytes +
                        observed.ObservedRowCount * (table.Columns.Count * 9L + (table.HasSourceRowId ? 8 : 0)) +
                        // Worst-case one row per page: no maxima-combination or
                        // optimistic packing assumption permits a prefix.
                        observed.ObservedRowCount * (ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(table) + 4L));
                    if (totalRows > ProfileLogicalSqlLimits.MaximumRows || totalEncoded > ProfileLogicalSqlLimits.MaximumAggregateBytes)
                        throw new ProfileSqlCapacityException();
                }
            }
            retained.Query.ReserveLogicalWorking(observations); // Before any row/cell/page factory.
            phase = ProfileLogicalSqlFault.Read;
            for (var i = 0; i < observations.Count; i++)
            {
                var observed = observations[i];
                if (observed.Table.Classification == ProfileLogicalSqlTableClass.DerivedCountOnly) continue;
                await ReadProfileSqlTableAsync(retained, observed, actual =>
                {
                    observations[i] = actual; // Private known page/table facts before cleanup.
                    Retain(ProfileLogicalSqlReadState.Incomplete, ProfileLogicalSqlFault.Read);
                }, cancellationToken).ConfigureAwait(false);
            }
            RequireProfileLogicalSqlRead(retained); cancellationToken.ThrowIfCancellationRequested();
            var candidate = ProfileLogicalSnapshotCodec.CaptureSection(ProfileLogicalSqlReadState.Complete,
                null, prefix, schemaSha, epoch, head, retained.TextEncoding, observations);
            // This exact borrowed transaction is loaned for this read commit.
            // No effect/DDL is executed; the caller remains its physical owner.
            await retained.Query.CommitLogicalReadAsync(retained, candidate, CancellationToken.None).ConfigureAwait(false);
            // The exact transport publishes the candidate at real COMMIT ACK;
            // historical helper retirement may still fail after that known fact.
        }
        catch (Exception error)
        { ProfileMutationDomain.RecordCurrentBodyFailure(error);
            var fault = error switch
            {
                OperationCanceledException => ProfileLogicalSqlFault.Cancelled,
                ProfileSqlOwnershipException => ProfileLogicalSqlFault.Ownership,
                ProfileSqlSchemaException => ProfileLogicalSqlFault.Schema,
                ProfileSqlCapacityException => ProfileLogicalSqlFault.Capacity,
                ProfileSqlMalformedException or DecoderFallbackException => ProfileLogicalSqlFault.Corrupt,
                _ => retained.FirstFault ?? phase
            };
            retained.Record(error, fault);
            if (!retained.ReadCommitKnown)
                try { Retain(observations.Count == 0 ? ProfileLogicalSqlReadState.Unavailable : ProfileLogicalSqlReadState.Incomplete, retained.FirstFault ?? fault); }
                catch (Exception) { /* Retain earliest real error and prior known data; no false successful replacement. */ }
        }
        finally { Volatile.Write(ref retained.Invoked, 2); }
        if (retained.FirstFailure is not null) ExceptionDispatchInfo.Capture(retained.FirstFailure).Throw();

        void Retain(ProfileLogicalSqlReadState state, ProfileLogicalSqlFault fault) =>
            retained.Known = ProfileLogicalSnapshotCodec.CaptureSection(state, fault, retained.ObservedCatalog,
                retained.ObservedSchema, retained.ObservedEpoch, retained.ObservedHead, retained.TextEncoding, observations);
    }

    private async Task<string> RequireProfileSqlSchemaAsync(ProfileSqlBorrowedRead retained, int prefix, CancellationToken token)
    {
        var expected = ProfileSqlObjectsForCatalog(prefix).ToDictionary(o => o.Name, StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null;
        long aggregate = 0; var fingerprintPhysicalScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
            () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), retained.Query.Physical);
        var fingerprint = fingerprintPhysicalScope.Value; string? known = null;
        try
        {
            command = retained.Query.CreateCommand("""
                SELECT s.name,s.type,s.tbl_name,s.sql,typeof(s.name),length(CAST(s.name AS BLOB)),
                    typeof(s.type),typeof(s.tbl_name),length(CAST(s.tbl_name AS BLOB)),typeof(s.sql),length(CAST(s.sql AS BLOB)),metadata.type,
                    CAST(s.name AS BLOB),CAST(s.tbl_name AS BLOB),CAST(s.sql AS BLOB)
                FROM sqlite_schema AS s LEFT JOIN pragma_table_list AS metadata
                    ON metadata.schema='main' AND metadata.name=s.name COLLATE BINARY
                ORDER BY s.name COLLATE BINARY LIMIT 1025;
                """);
            rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false); var count = 0;
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                if (++count > 1024 || rows.GetString(4) != "text" || rows.GetInt64(5) is < 1 or > 256 ||
                    rows.GetString(6) != "text" || rows.GetString(7) != "text" || rows.GetInt64(8) is < 1 or > 256) throw new ProfileSqlSchemaException();
                var name = ReadProfileSqlBoundedText(retained, rows, 12, rows.GetInt64(5), 128 * 2, retained.TextEncoding!.Value);
                var kind = rows.GetString(1); var table = ReadProfileSqlBoundedText(retained, rows, 13, rows.GetInt64(8), 128 * 2, retained.TextEncoding.Value);
                var physicalType = rows.IsDBNull(11) ? null : rows.GetString(11);
                if (IsProfileSqlInternal(name, kind, table, rows.IsDBNull(3), physicalType, prefix)) continue;
                if (rows.GetString(9) != "text" || rows.GetInt64(10) is < 1 or > 1024 * 1024) throw new ProfileSqlSchemaException();
                aggregate = checked(aggregate + rows.GetInt64(10)); if (aggregate > 8 * 1024 * 1024) throw new ProfileSqlCapacityException();
                if (!expected.TryGetValue(name, out var exact) || kind != exact.Kind || table != exact.Table || !found.Add(name) ||
                    ProfileSqlTokenSha(ReadProfileSqlBoundedText(retained, rows, 14, rows.GetInt64(10), 1024 * 1024, retained.TextEncoding.Value), source: retained.Query) != exact.TokenSha) throw new ProfileSqlSchemaException();
                ProfileSqlHashField(fingerprint, name); ProfileSqlHashField(fingerprint, kind);
                ProfileSqlHashField(fingerprint, table); ProfileSqlHashField(fingerprint, exact.TokenSha);
            }
            if (found.Count != expected.Count) throw new ProfileSqlSchemaException();
            known = Convert.ToHexString(fingerprint.GetHashAndReset()).ToLowerInvariant();
            retained.ObservedSchema = known; // Plain first-known store before helper retirement.
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, ProfileSqlClassify(error, ProfileLogicalSqlFault.Schema)); }
        finally
        {
            await RetireProfileSqlHelperAsync(retained, rows, command, error => first ??= error).ConfigureAwait(false);
            try { fingerprintPhysicalScope.Dispose(); } catch (Exception error) { first ??= error; retained.Record(error, ProfileLogicalSqlFault.Read); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return known!;
    }

    private static bool IsProfileSqlInternal(string name, string kind, string table, bool nullSql, string? physicalType, int catalog)
    {
        // SQLite/FTS-owned derived objects are never copied into logical rows.
        // Exact parent CREATE definitions are still required above. No arbitrary
        // sqlite_* or *_fts_* namespace is accepted.
        if (name.StartsWith("sqlite_autoindex_", StringComparison.Ordinal))
        {
            if (kind != "index" || !nullSql || !ProfileSqlTablesForCatalog(catalog).Any(t => t.Name == table && t.MinimumCatalog <= catalog)) throw new ProfileSqlSchemaException();
            var prefix = "sqlite_autoindex_" + table + "_";
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !int.TryParse(name[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) || ordinal is < 1 or > 256)
                throw new ProfileSqlSchemaException();
            return true;
        }
        foreach (var root in catalog is 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or 120 or 121 or 122 or 123 ? new[] { "messages_fts", "files_search_fts" } : new[] { "messages_fts", "attachments_fts" })
            foreach (var suffix in root == "files_search_fts" ? new[] { "data", "idx", "docsize", "config" } : new[] { "data", "idx", "content", "docsize", "config" })
                if (name == root + "_" + suffix)
                { if (kind != "table" || table != name || nullSql || physicalType != "shadow") throw new ProfileSqlSchemaException(); return true; }
        return false;
    }

    private async Task<(string Epoch, long Head)> ReadProfileSqlIdentityAsync(ProfileSqlBorrowedRead retained, CancellationToken token)
    {
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null;
        (string Epoch, long Head)? known = null;
        try
        {
            command = retained.Query.CreateCommand("""
                SELECT database_epoch, head_revision, typeof(database_epoch),length(CAST(database_epoch AS BLOB)),
                    typeof(head_revision) FROM rule_original_journal_identity WHERE singleton=1 LIMIT 2;
                """);
            rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.GetString(2) != "text" || rows.GetInt64(3) != (retained.TextEncoding == ProfileLogicalSqlTextEncoding.Utf8 ? 32 : 64) || rows.GetString(4) != "integer") throw new ProfileSqlMalformedException();
            var epoch = rows.GetString(0); var head = rows.GetInt64(1);
            if (!IsLowerHex(epoch, 32) || head < 0) throw new ProfileSqlMalformedException();
            known = (epoch, head); retained.ObservedEpoch = epoch; retained.ObservedHead = head;
            if (await rows.ReadAsync(token).ConfigureAwait(false)) throw new ProfileSqlMalformedException();
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, ProfileSqlClassify(error, ProfileLogicalSqlFault.Read)); }
        finally { await RetireProfileSqlHelperAsync(retained, rows, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return known!.Value;
    }

    private async Task<int> ReadProfileSqlCatalogAsync(ProfileSqlBorrowedRead retained, CancellationToken token)
    {
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? reader = null; Exception? first = null; var count = 0;
        try
        {
            var migrations = SqliteSchema.Migrations;
            var observedIds = new string[migrations.Count];
            command = retained.Query.CreateCommand("""
                SELECT id,typeof(id),length(CAST(id AS BLOB)),typeof(applied_at_utc),length(CAST(applied_at_utc AS BLOB)),instr(applied_at_utc,char(0))
                FROM schema_migrations ORDER BY id COLLATE BINARY LIMIT $migrationLimit;
                """);
            command.AddParameter("$migrationLimit", checked(migrations.Count + 1));
            reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (reader.GetString(1) != "text" || reader.GetInt64(2) is < 1 or > 256 || reader.GetString(3) != "text" ||
                    reader.GetInt64(4) is < 1 or > 256 || reader.GetInt64(5) != 0) throw new ProfileSqlSchemaException();
                if (count >= migrations.Count) throw new ProfileSqlSchemaException();
                observedIds[count] = reader.GetString(0);
                count++;
            }
            if (count is not (94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog)) throw new ProfileSqlSchemaException();
            var expectedIds = new string[count];
            for (var i = 0; i < count; i++) expectedIds[i] = migrations[i].Id;
            Array.Sort(expectedIds, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
                if (!string.Equals(observedIds[i], expectedIds[i], StringComparison.Ordinal)) throw new ProfileSqlSchemaException();
            retained.ObservedCatalog = count;
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, ProfileSqlClassify(error, ProfileLogicalSqlFault.Schema)); }
        finally { await RetireProfileSqlHelperAsync(retained, reader, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return count;
    }

    private async Task ReadProfileSqlEncodingAsync(ProfileSqlBorrowedRead retained, CancellationToken token)
    {
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? reader = null; Exception? first = null;
        try
        {
            command = retained.Query.CreateCommand("PRAGMA encoding;");
            reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.IsDBNull(0)) throw new ProfileSqlSchemaException();
            retained.TextEncoding = reader.GetString(0) switch
            { "UTF-8" => ProfileLogicalSqlTextEncoding.Utf8, "UTF-16le" => ProfileLogicalSqlTextEncoding.Utf16LittleEndian,
              "UTF-16be" => ProfileLogicalSqlTextEncoding.Utf16BigEndian, _ => throw new ProfileSqlSchemaException() };
            if (await reader.ReadAsync(token).ConfigureAwait(false)) throw new ProfileSqlSchemaException();
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, ProfileSqlClassify(error, ProfileLogicalSqlFault.Schema)); }
        finally { await RetireProfileSqlHelperAsync(retained, reader, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task<ProfileLogicalSqlTableObservation> PreflightProfileSqlTableAsync(ProfileSqlBorrowedRead retained,
        ProfileLogicalSqlTable table, Action<ProfileLogicalSqlTableObservation> retainObserved, CancellationToken token)
    {
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null;
        ProfileLogicalSqlTableObservation? known = null;
        var name = ProfileSqlIdentifier(table.Name);
        var lengths = table.Columns.Select(c => "CASE typeof(" + ProfileSqlIdentifier(c.Name) + ") WHEN 'text' THEN length(CAST(" + ProfileSqlIdentifier(c.Name) +
            " AS BLOB)) WHEN 'blob' THEN length(" + ProfileSqlIdentifier(c.Name) + ") ELSE 0 END").ToArray();
        var scalars = table.Columns.Select(c => "typeof(" + ProfileSqlIdentifier(c.Name) + ") IN ('null','integer','real','text','blob')").ToArray();
        var direct = table.Columns.Where(c => c.ReferenceKind.HasFlag(ProfileLogicalSqlReferenceKind.DirectBlobKey))
            .Select(c => "CASE WHEN " + ProfileSqlIdentifier(c.Name) + " IS NULL THEN 0 ELSE 1 END").ToArray();
        var carrier = table.Columns.Where(c => c.ReferenceKind.HasFlag(ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier))
            .Select(c => "CASE WHEN " + ProfileSqlIdentifier(c.Name) + " IS NULL THEN 0 ELSE 1 END").ToArray();
        var raw = string.Join("+", lengths); var maximum = "max(" + string.Join(",", lengths.Prepend("0")) + ")";
        string Sum(string[] values) => values.Length == 0 ? "0" : string.Join("+", values);
        try
        {
            command = retained.Query.CreateCommand(table.Classification == ProfileLogicalSqlTableClass.DerivedCountOnly
                ? "SELECT COUNT(*),0,0,0,1,0,0 FROM " + name + ";"
                : "SELECT COUNT(*),COALESCE(SUM(raw_bytes),0),COALESCE(MAX(raw_bytes),0),COALESCE(MAX(scalar_max),0),COALESCE(MIN(valid),1)," +
                    "COALESCE(SUM(direct_count),0),COALESCE(SUM(carrier_count),0) FROM (SELECT " + raw + " AS raw_bytes," + maximum + " AS scalar_max," +
                    "CASE WHEN " + string.Join(" AND ", scalars) + " THEN 1 ELSE 0 END AS valid," + Sum(direct) + " AS direct_count," + Sum(carrier) + " AS carrier_count FROM " + name + ");");
            rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await rows.ReadAsync(token).ConfigureAwait(false)) throw new ProfileSqlMalformedException();
            var count = rows.GetInt64(0); var bytes = rows.GetInt64(1); var rowMax = rows.GetInt64(2); var scalarMax = rows.GetInt64(3);
            var valid = rows.GetInt64(4); var directCount = rows.GetInt64(5); var carrierCount = rows.GetInt64(6);
            if (count < 0 || bytes < 0 || rowMax < 0 || scalarMax < 0 || directCount < 0 || carrierCount < 0 || valid != 1) throw new ProfileSqlMalformedException();
            known = new(table, count, bytes, 0, 0, 0, null, directCount, carrierCount);
            retainObserved(known); // Actual count/byte/reference tuple before capacity checks/retirement.
            if (table.Classification == ProfileLogicalSqlTableClass.Persisted && (count > ProfileLogicalSqlLimits.MaximumRows ||
                scalarMax > ProfileLogicalSqlLimits.MaximumScalarBytes || bytes > ProfileLogicalSqlLimits.MaximumAggregateBytes ||
                rowMax + table.Columns.Count * 9L + (table.HasSourceRowId ? 8 : 0) + ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(table) > ProfileLogicalSqlLimits.MaximumPageBytes))
                throw new ProfileSqlCapacityException();
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, ProfileSqlClassify(error, ProfileLogicalSqlFault.Read)); }
        finally { await RetireProfileSqlHelperAsync(retained, rows, command, error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return known!;
    }

    // One quantum for the original source emitter and original retained replay
    // page. The existing projection records at most4096 invocation frames.
    // With both fragments present, imported validation records13/row; replay
    // records20/row including its outer Consume, original row projection and
    // original table/row writer. Header/terminal controls use their own owner.
    //128 is the largest power-of-two quantum below (4096 -32) /20:
    //20*128 +32 =2592, leaving1504 frames without raising the old cap.
    private const int FrozenCleaningCapturePageRows = 128;
    // Source122 changes each fragment's graph and relationship dimensions,
    // not these same original per-cell Run/Consume calls. Its two-fragment
    // imported replay also needs the 128-row quantum; plain node/alias visitors
    // do not consume invocation frames. Actual modeled/wire capacity remains
    // independently admitted and can hold an oversized row or page.
    private static int ProfileSqlCapturePageRowLimit(string table,int? actualCatalog) =>
        (MailCleaningCohortStorageFormat.IsSourceCatalog(actualCatalog) ||
            MailSubscriptionCurrentActionsFormat.IsSourceCatalog(actualCatalog) ||
            StopRetentionAndVcardOriginFormat.IsSourceCatalog(actualCatalog)) &&
        table == MailCleaningCohortStorageFormat.BatchesTable
            ? FrozenCleaningCapturePageRows : ProfileLogicalSqlLimits.MaximumRowsPerPage;

    private async Task ReadProfileSqlTableAsync(ProfileSqlBorrowedRead retained, ProfileLogicalSqlTableObservation preflight,
        Action<ProfileLogicalSqlTableObservation> retainActual, CancellationToken token)
    {
        var table = preflight.Table; ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? reader = null; Exception? first = null;
        var pageRowLimit = ProfileSqlCapturePageRowLimit(table.Name,retained.ObservedCatalog);
        var physical = retained.Query.Physical ?? throw ProfileSqlOwnership();
        var working = new ProfileSqlPageWorkingSet(physical); physical.Retain(working);
        working.Prepare(); // Actual owner precedes its raw backing and all later page/cell factories.
        var raw = working.Raw;
        long rows = 0, pages = 0, encodedTotal = 0;
        var sequencePhysicalScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
            () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), retained.Query.Physical);
        var sequence = sequencePhysicalScope.Value;
        var projection = table.Columns.Select(c =>
        {
            var name = ProfileSqlIdentifier(c.Name);
            return "typeof(" + name + ")," + name +
                ",CASE WHEN typeof(" + name + ") IN ('text','blob') THEN CAST(" + name + " AS BLOB) ELSE NULL END" +
                ",CASE WHEN typeof(" + name + ") IN ('text','blob') THEN length(CAST(" + name + " AS BLOB)) ELSE NULL END";
        });
        var order = table.HasSourceRowId ? "_rowid_ ASC" : string.Join(",", table.Columns.Where(c => c.PrimaryKeyOrder > 0).OrderBy(c => c.PrimaryKeyOrder)
            .SelectMany(c => ProfileSqlCanonicalOrder(c.Name)));
        try
        {
            RequireProfileLogicalSqlRead(retained);
            command = retained.Query.CreateCommand("SELECT " + (table.HasSourceRowId ? "_rowid_," : "") +
                string.Join(",", projection) + " FROM " + ProfileSqlIdentifier(table.Name) + " ORDER BY " + order + ";");
            reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            long pageBytes = ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(table);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (rows + raw.Count >= preflight.ObservedRowCount) throw new ProfileSqlMalformedException();
                var cells = working.PendingCells = new List<ProfileLogicalSqlCell>(table.Columns.Count);
                long? rowId = table.HasSourceRowId ? reader.GetInt64(0) : null;
                long rowBytes = table.HasSourceRowId ? 8 : 0; Exception? cellFailure = null;
                try
                {
                    for (var i = 0; i < table.Columns.Count; i++)
                    {
                        var offset = (table.HasSourceRowId ? 1 : 0) + i * 4; var kind = reader.GetString(offset);
                        ProfileLogicalSqlCell cell;
                        if (kind is "text" or "blob")
                        {
                            var length = reader.GetInt64(offset + 3);
                            if (length < 0) throw new ProfileSqlMalformedException();
                            if (length > ProfileLogicalSqlLimits.MaximumScalarBytes) throw new ProfileSqlCapacityException();
                            if(MailFutureRoutingLedgerStorageFormat.IsLedgerTable(table.Name) &&
                                (kind!="text" || length>MailFutureRoutingLedgerStorageFormat.MaximumEncodedTextBytes(table.Name,table.Columns[i].Name)))
                                throw new ProfileSqlCapacityException();
                            var expectedLength = checked((int)length); Exception? inputFailure = null;
                            try
                            {
                                // This already retained working owner receives the
                                // exact direct array before any validation/cell copy.
                                var bytes = working.Input = reader.GetByteArray(offset + 2);
                                if (bytes.Length != expectedLength) throw new ProfileSqlMalformedException();
                                if (kind == "text") ProfileLogicalSnapshotCodec.ValidateRawText(retained.TextEncoding!.Value, bytes);
                                cell = working.PendingCell = ProfileLogicalSnapshotCodec.CaptureCell(
                                    kind == "text" ? ProfileLogicalSqlCellKind.TextBytes : ProfileLogicalSqlCellKind.Blob, 0, bytes);
                            }
                            catch (Exception failure)
                            {
                                inputFailure = failure;
                                retained.Record(failure, ProfileSqlClassify(failure, ProfileLogicalSqlFault.Read));
                                ProfileMutationDomain.RecordCurrentBodyFailure(failure);
                                throw;
                            }
                            finally
                            {
                                try { working.RetireInput(); }
                                catch (Exception) when (inputFailure is not null)
                                { /* Preserve input body A; the original physical loan retains zeroing B. */ }
                            }
                        }
                        else cell = working.PendingCell = kind switch
                        {
                            "null" => ProfileLogicalSnapshotCodec.CaptureCell(ProfileLogicalSqlCellKind.Null),
                            "integer" => ProfileLogicalSnapshotCodec.CaptureCell(ProfileLogicalSqlCellKind.Integer, reader.GetInt64(offset + 1)),
                            "real" => ProfileLogicalSnapshotCodec.CaptureCell(ProfileLogicalSqlCellKind.Real, BitConverter.DoubleToInt64Bits(reader.GetDouble(offset + 1))),
                            _ => throw new ProfileSqlMalformedException()
                        };
                        cells.Add(cell); working.PendingCell = null;
                        rowBytes = checked(rowBytes + ProfileLogicalSnapshotCodec.EncodedCellBytes(cell));
                    }
                    if(MailFutureRoutingLedgerStorageFormat.IsLedgerTable(table.Name)) ValidateFutureRoutingSourceCells(retained,table,cells);
                    if (raw.Count > 0 && (raw.Count >= pageRowLimit || pageBytes + rowBytes > ProfileLogicalSqlLimits.MaximumPageBytes))
                    { await Deliver().ConfigureAwait(false); pageBytes = ProfileLogicalSnapshotCodec.EncodedPageHeaderBytes(table); }
                    raw.Add((rowId, cells)); working.PendingCells = null; pageBytes = checked(pageBytes + rowBytes);
                }
                catch (Exception failure) { cellFailure = failure; throw; }
                finally
                {
                    try { working.RetirePendingCells(); }
                    catch (Exception) when (cellFailure is not null) { /* Preserve body A; exact working owner retains B. */ }
                }
            }
            if (raw.Count > 0) await Deliver().ConfigureAwait(false);
            if (rows != preflight.ObservedRowCount) throw new ProfileSqlMalformedException();
            var digest = Convert.ToHexString(sequence.GetHashAndReset()).ToLowerInvariant();
            retainActual(preflight with { DeliveredRowCount = rows, DeliveredPageCount = pages, DeliveredEncodedBytes = encodedTotal, DeliveredPageSequenceSha256 = digest });
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, ProfileSqlClassify(error, ProfileLogicalSqlFault.Read)); }
        finally
        {
            try { await physical.RetireAsync(working).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; retained.Record(error, ProfileLogicalSqlFault.Read); }
            await RetireProfileSqlHelperAsync(retained, reader, command, error => first ??= error).ConfigureAwait(false);
            try { sequencePhysicalScope.Dispose(); } catch (Exception error) { first ??= error; retained.Record(error, ProfileLogicalSqlFault.Read); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();

        async Task Deliver()
        {
            ProfileLogicalSqlPage? page = null; byte[]? frame = null; Exception? deliveryFirst = null;
            try
            {
                page = working.Page = ProfileLogicalSnapshotCodec.CapturePage(table, retained.TextEncoding!.Value, pages, rows, raw);
                if (working.Previous is { } previous && ProfileLogicalSnapshotCodec.CompareRows(table, previous.Rows[^1], page.Rows[0]) >= 0)
                    throw new ProfileSqlMalformedException();
                frame = working.Frame = ProfileLogicalSnapshotCodec.EncodePage(page); RequireProfileLogicalSqlRead(retained);
                try
                {
                    var actualConsumer = working.Consumer = retained.ConsumeBorrowedPage(table, frame) ?? throw ProfileSqlOwnership();
                    // Already retained encompassing producer awaits the actual
                    // consumer before any page buffer or reader retirement.
                    await actualConsumer.ConfigureAwait(false);
                }
                catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); retained.Record(error, ProfileLogicalSqlFault.Consumer); throw; }
                rows = checked(rows + raw.Count); pages++; encodedTotal = checked(encodedTotal + frame.Length + 4L);
                retainActual(preflight with { DeliveredRowCount = rows, DeliveredPageCount = pages, DeliveredEncodedBytes = encodedTotal });
                var prefixBytes = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(prefixBytes, frame.Length);
                sequence.AppendData(prefixBytes); sequence.AppendData(frame);
                working.RetirePrevious();
                working.Previous = ProfileLogicalSnapshotCodec.CapturePage(table, retained.TextEncoding!.Value, 0, 0,
                    new[] { (page.Rows[^1].SourceRowId, page.Rows[^1].Values) });
                retainActual(preflight with { DeliveredRowCount = rows, DeliveredPageCount = pages, DeliveredEncodedBytes = encodedTotal,
                    DeliveredPageSequenceSha256 = Convert.ToHexString(sequence.GetCurrentHash()).ToLowerInvariant() });
            }
            catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); deliveryFirst = error; retained.Record(error, ProfileSqlClassify(error, ProfileLogicalSqlFault.Read)); }
            finally
            {
                try { working.RetireDelivery(); }
                catch (Exception error) { deliveryFirst ??= error; retained.Record(error, ProfileLogicalSqlFault.Read); }
            }
            if (deliveryFirst is not null) ExceptionDispatchInfo.Capture(deliveryFirst).Throw();
        }
    }

    // Finite actual working aliases are registered before factories. Serial
    // slots reset only after successful zeroing; a failed slot seals this owner
    // and remains in the real physical loan with its credit and cached close.
    private sealed class ProfileSqlPageWorkingSet(ProfilePhysicalResourceLoan actual) : IAsyncDisposable
    {
        private List<(long? RowId, IReadOnlyList<ProfileLogicalSqlCell> Values)>? raw;
        internal List<(long? RowId, IReadOnlyList<ProfileLogicalSqlCell> Values)> Raw => raw ?? throw ProfileSqlOwnership();
        internal List<ProfileLogicalSqlCell>? PendingCells;
        internal ProfileLogicalSqlCell? PendingCell;
        internal byte[]? Input, Frame;
        internal ProfileLogicalSqlPage? Page, Previous;
        internal Task? Consumer;
        private Exception? firstRetirement;
        private Task? close;
        internal void Prepare()
        {
            RequireOpen(); if (raw is not null) throw ProfileSqlOwnership();
            raw = new(ProfileLogicalSqlLimits.MaximumRowsPerPage);
        }
        private void RequireOpen()
        {
            if (firstRetirement is { } error) ExceptionDispatchInfo.Capture(error).Throw();
            if (close is not null) throw ProfileSqlOwnership();
        }
        private void RetireActual(Action zero)
        {
            if (firstRetirement is { } error) ExceptionDispatchInfo.Capture(error).Throw();
            try { zero(); }
            catch (Exception failure)
            { firstRetirement ??= failure; actual.RecordRetirementFailure(failure); throw; }
        }
        internal void RetireInput() => RetireActual(() =>
        {
            if (Input is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            Input = null;
        });
        internal void RetirePendingCells() => RetireActual(() =>
        {
            if (PendingCell is { } one) ProfileLogicalSnapshotCodec.RetireCell(one);
            PendingCell = null;
            if (PendingCells is { } cells) foreach (var cell in cells) ProfileLogicalSnapshotCodec.RetireCell(cell);
            PendingCells = null;
        });
        internal void RetirePrevious() => RetireActual(() =>
        {
            if (Previous is { } page) ProfileLogicalSnapshotCodec.RetirePageBuffers(page);
            Previous = null;
        });
        internal void RetireDelivery() => RetireActual(() =>
        {
            if (Consumer is { IsCompleted: false }) throw ProfileSqlOwnership();
            // The exact existing page callback was awaited. This settlement is
            // no proof about an unrelated native borrower or future export sink.
            Consumer = null;
            if (Frame is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            Frame = null;
            if (Page is { } page) ProfileLogicalSnapshotCodec.RetirePageBuffers(page);
            Page = null;
            if (raw is { } rows)
            {
                foreach (var row in rows) foreach (var cell in row.Values) ProfileLogicalSnapshotCodec.RetireCell(cell);
                rows.Clear();
            }
        });
        public ValueTask DisposeAsync()
        {
            if (close is not null) return new(close);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            close = completion.Task; _ = CloseActualAsync(completion); return new(close);
        }
        private async Task CloseActualAsync(TaskCompletionSource completion)
        {
            try
            {
                if (Consumer is { } consumer)
                    try { await consumer.ConfigureAwait(false); }
                    catch (Exception) { /* Actual callback body A already recorded; terminal settlement is awaited. */ }
                RetireInput(); RetirePendingCells(); RetireDelivery(); RetirePrevious();
                raw = null; completion.TrySetResult();
            }
            catch (Exception failure) { actual.RecordRetirementFailure(failure); completion.TrySetException(firstRetirement ?? failure); }
        }
    }

    private static async Task RetireProfileSqlHelperAsync(ProfileSqlBorrowedRead retained, ProfileSqlQueryReader? reader,
        ProfileSqlQueryCommand? command, Action<Exception> recordCaller)
    {
        if (reader is not null) try { await reader.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { retained.Record(error, ProfileLogicalSqlFault.Read); recordCaller(error); }
        if (command is not null) try { await command.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { retained.Record(error, ProfileLogicalSqlFault.Read); recordCaller(error); }
    }
    private static IEnumerable<string> ProfileSqlCanonicalOrder(string name)
    {
        var c = ProfileSqlIdentifier(name);
        // Raw canonical key ordering is explicit; SQLite BINARY collation can
        // otherwise transcode UTF-16 TEXT before comparison. Numeric ordering
        // remains SQLite's exact INTEGER/REAL order; equal keys are rejected.
        yield return "CASE typeof(" + c + ") WHEN 'null' THEN 0 WHEN 'integer' THEN 1 WHEN 'real' THEN 1 WHEN 'text' THEN 2 WHEN 'blob' THEN 3 END ASC";
        yield return "CASE WHEN typeof(" + c + ") IN ('integer','real') THEN " + c + " END ASC";
        yield return "CASE WHEN typeof(" + c + ") IN ('text','blob') THEN CAST(" + c + " AS BLOB) END ASC";
    }
    private static string ReadProfileSqlBoundedText(ProfileSqlBorrowedRead retained,
        ProfileSqlQueryReader reader, int ordinal, long expectedBytes, int maximumBytes, ProfileLogicalSqlTextEncoding encoding) =>
        ReadProfileSqlBoundedText(retained.Query, reader, ordinal, expectedBytes, maximumBytes, encoding,
            failure => retained.Record(failure, ProfileSqlClassify(failure, ProfileLogicalSqlFault.Read)));

    // The selected forward writer uses its actual query/physical mutation loan,
    // without manufacturing a borrowed source read or a source-codec frame.
    private static string ReadProfileSqlBoundedText(ProfileSqlQuery source,
        ProfileSqlQueryReader reader, int ordinal, long expectedBytes, int maximumBytes,
        ProfileLogicalSqlTextEncoding encoding, Action<Exception> recordFailure)
    {
        if (expectedBytes < 0) throw new ProfileSqlMalformedException();
        if (expectedBytes > maximumBytes) throw new ProfileSqlCapacityException();
        var expectedLength = checked((int)expectedBytes);
        var scope = ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(
            () => new SourceSqlCatalogBuffer(), source.Physical);
        Exception? first = null;
        try
        {
            var bytes = scope.Value.Bytes = reader.GetByteArray(ordinal);
            if (bytes.Length != expectedLength) throw new ProfileSqlMalformedException();
            return DecodeLocalProfileStoredText(bytes, encoding);
        }
        catch (Exception failure)
        {
            first = failure;
            recordFailure(failure);
            scope.RecordBodyFailure(failure);
            throw;
        }
        finally
        {
            try { scope.Dispose(); }
            catch (Exception) when (first is not null) { /* Exact loan retains B; preserve raw text A. */ }
        }
    }
    private static string ProfileSqlIdentifier(string value)
    {
        if (value.Length is < 1 or > 128 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_'))) throw new ProfileSqlSchemaException();
        return "\"" + value + "\"";
    }
    private static ProfileLogicalSqlFault ProfileSqlClassify(Exception error, ProfileLogicalSqlFault fallback) => error switch
    { OperationCanceledException => ProfileLogicalSqlFault.Cancelled, ProfileSqlCapacityException => ProfileLogicalSqlFault.Capacity,
      ProfileSqlMalformedException or DecoderFallbackException => ProfileLogicalSqlFault.Corrupt, ProfileSqlSchemaException => ProfileLogicalSqlFault.Schema,
      ProfileSqlOwnershipException => ProfileLogicalSqlFault.Ownership, _ => fallback };
    private sealed class ProfileSqlCapacityException : Exception { internal ProfileSqlCapacityException() : base("Mail SQL observation exceeds its finite capacity.") { } }
    private sealed class ProfileSqlMalformedException : Exception { internal ProfileSqlMalformedException() : base("Mail SQL observation is malformed.") { } }
    private sealed class ProfileSqlSchemaException : Exception { internal ProfileSqlSchemaException() : base("Mail SQL source schema is unsupported or incomplete.") { } }
    private sealed class ProfileSqlOwnershipException : Exception { internal ProfileSqlOwnershipException() : base("The private borrowed mail SQL source read is not owned.") { } }
    private static ProfileSqlOwnershipException ProfileSqlOwnership() => new();

    // Static final registry and its finite lexical verifier are generated from
    // the exact 96 reviewed migration bodies (including rename/drop/rebuild).
    // BEGIN/CASE bodies and quoted validation strings are not interpreted as DDL.
    // No SQLite engine was used to derive this source registry.
    private sealed record ProfileSqlObject(string Name, string Kind, string Table, string TokenSha, int[] Catalogs);
    private sealed record ProfileSqlTableDefinition(string Name, bool HasRowId, bool Derived, string SchemaSha, int MinimumCatalog, ProfileLogicalSqlColumn[] Columns);
    private static readonly ProfileSqlObject[] ProfileSqlObjects =
    [
        new("account_incarnation_no_rebind","trigger","accounts","38c758b7da03a06fb9f17bced97098cd8609c62cede3938521967b6c96a7f86c", [94,95,96]),
        new("account_incarnation_no_replace","trigger","accounts","c846076931fcb49ed8fd5ec35d7f0e3448dd2360a1835b23732562b134689aa6", [94,95,96]),
        new("account_removal_contact_delete_stage_fence","trigger","contacts","e6b53790ca6f206c1806baa69c3277601529c2efb0ef61c53777cdf6ac70f41a", [94,95,96]),
        new("account_removal_contact_insert_fence","trigger","contacts","bd6ae0e045b53a9161c24279222aac4e6e424f3934d32c007597a9a55fbd722e", [94,95,96]),
        new("account_removal_contact_update_fence","trigger","contacts","dadea6435636f887529f83e629070662d48e1a6471d2cd3e72fc3215a320e446", [94,95,96]),
        new("account_removal_generation_after_insert","trigger","accounts","11cf6efa2fb1c8ad7a1c4f9b6ba0b0912842a56f6454a5144cb834b0773469ab", [94,95,96]),
        new("account_removal_generation_immutable","trigger","account_removal_generations","014f63fe8ee5a6cbd7490eb624b4ac3b6cd669a825f8ba9f365f94fc360cbe2a", [94,95,96]),
        new("account_removal_generations","table","account_removal_generations","d30f835383dd40ecf4d16f9f9d3ece076a66a44ab178624367e8326c3892312a", [94,95,96]),
        new("account_removal_intent_delete_fence","trigger","accounts","0126acb7073cc5e1b376969f8b5d8c84eac339724279c539e01702f39490b52b", [94,95,96]),
        new("account_removal_intent_enable_fence","trigger","accounts","f6f4fb873c97116c96d9fc3acab174143c5495eaae3bc564d34b43ed5405d350", [94,95,96]),
        new("account_removal_intent_identity_fence","trigger","accounts","1cca2f1f5cf7a5a0654271e6aa9a05b7a23614de42d714560973b1a45a5f3225", [94,95,96]),
        new("account_removal_intent_insert_fence","trigger","accounts","b8d0076dfca15b5c4e8d28b214104f09d2fd841ffe07b05a67d1aa0940236c91", [94,95,96]),
        new("account_removal_intents","table","account_removal_intents","de688707afd143bc982a00727306fd550bb8786b62023a4e6d633933db513d17", [94,95,96]),
        new("account_removal_personal_info_receipt_complete","trigger","account_removal_intents","f19b670e19433395c72c5bf242e1d309f294cecc861f7b94b2b83ec5592681bb", [94,95,96]),
        new("account_removal_personal_info_receipt_immutable","trigger","account_removal_intents","3144a26f3e7ca0d36c38509182bf670e6f20b26f49a4a94fb3f590a41434d590", [94,95,96]),
        new("account_removal_personal_info_receipt_insert_empty","trigger","account_removal_intents","2b73ad5e3d09051635e588feb0684469a124da0d5b5e3a832047ef38212813ba", [94,95,96]),
        new("account_removal_photo_pointer_contact_delete_guard","trigger","contacts","a59d2fde43cd5803dde50ec6c914c1d20ddaecda15c214cf96fc28ea1ab9c854", [94,95,96]),
        new("account_removal_photo_pointer_entries","table","account_removal_photo_pointer_entries","eb97e3677165d54d841c082385b52b0d684b8ebd6e5987b2711db6f8c155a664", [94,95,96]),
        new("account_removal_photo_pointer_entry_admit","trigger","account_removal_photo_pointer_entries","6a0daf32e528d654ec10c3395fb9c96aeac60652e14d6c9afb11755f7926d1ac", [94,95,96]),
        new("account_removal_photo_pointer_entry_no_delete","trigger","account_removal_photo_pointer_entries","44acac3a7188190eaa1eae1bd405e95b37a85b10e10b2ed11dbda9c07fa7422f", [94,95,96]),
        new("account_removal_photo_pointer_entry_no_update","trigger","account_removal_photo_pointer_entries","d845e4d3f00b78e46e1d6c171220adf07c661877619dbd8b232f1cc9f902a43e", [94,95,96]),
        new("account_removal_photo_pointer_preimage_admit","trigger","account_removal_photo_pointer_preimages","3b7a85d5e77ec2df103968a222a7b047d39752e0b5dcec922a141df9d89e74d0", [94,95,96]),
        new("account_removal_photo_pointer_preimage_no_delete","trigger","account_removal_photo_pointer_preimages","58547fba583fba91a7993a2dc88a188a0753feda8d1196eac4eead53d7e78b9f", [94,95,96]),
        new("account_removal_photo_pointer_preimage_no_update","trigger","account_removal_photo_pointer_preimages","915c8bc73e81ac021d3dd4e0d51fa25efd65fb89d83cb5644685b001b8b4ca53", [94,95,96]),
        new("account_removal_photo_pointer_preimages","table","account_removal_photo_pointer_preimages","0c114e8e736f1f2d4cc73447b140bbcfb923ab52ee558f05e549ffdf68c2747c", [94,95,96]),
        new("account_removal_photo_pointer_receipt_guard","trigger","account_removal_intents","a39335a12ee0534b9ed7bf6d0c321bb4ceda85122b7d79f194caffc2647253ea", [94,95,96]),
        new("account_removal_pop_disable_guard","trigger","accounts","5551cd6e95da52c737591dc416d50404c138f8e9319668852281a3a1ab2b91c6", [94,95,96]),
        new("account_removal_pop_outcome_admit","trigger","account_removal_pop_outcomes","c95b91dcd952ed83cec9a2fe4f5ab91334ccfd68fed2b8d9cfcd14bc295cc858", [94,95,96]),
        new("account_removal_pop_outcome_no_delete","trigger","account_removal_pop_outcomes","2b38c27f22d9bc1636fbfbd2b7e9ff25ac5b355a770f8759caf5338f3419a37d", [94,95,96]),
        new("account_removal_pop_outcome_no_update","trigger","account_removal_pop_outcomes","3804fb9a69f980b3bf3d55de83df25265e5346a6b0b92ff656f32109c2b905b8", [94,95,96]),
        new("account_removal_pop_outcomes","table","account_removal_pop_outcomes","bf4f5384ebfae08ebb4ccfd409688a50cff2dec5172d073b8397fa631dd12c9e", [94,95,96]),
        new("account_removal_pop_preimage_admit","trigger","account_removal_pop_preimages","0faa614f3f8de97e94e34278b3e16b21467b496579968883ba5172a5f3705f2c", [94,95,96]),
        new("account_removal_pop_preimage_no_delete","trigger","account_removal_pop_preimages","f66b26e11743b828c8c7d1ca2e91f34dea15aa780ac442620c0b2f9c0573b662", [94,95,96]),
        new("account_removal_pop_preimage_no_update","trigger","account_removal_pop_preimages","1fc8f600d3713a5fa77a994d3b5f67b175877d11b796109ed92208b354609ea0", [94,95,96]),
        new("account_removal_pop_preimages","table","account_removal_pop_preimages","7cb1bd8f742ad693d38ad23a764262735ee1de6d79ef40178b6ce2c1b6c2b5ad", [94,95,96]),
        new("accounts","table","accounts","ad0d91adec97c1d4f8e22299099a610393636d61e21152ec52609f1d8d9ea2c3", [94,95,96]),
        new("active_thunderbird_run_account_reclassified","trigger","accounts","e52cb9cb67b475da7dd3de48cd34d1d0318ab74ca5c1418888aaeb1fd6276eb8", [94,95,96]),
        new("active_thunderbird_run_folder_deleted","trigger","folders","a25e137688c5a7b249be42d8389caa76dfde6194acc8e9ff66f13bac822eacd7", [94,95,96]),
        new("active_thunderbird_run_folder_inserted","trigger","folders","1e432f6cd7ca82f12e0336e0f7cbf4232472b88eb153fe92f54eebb66938874c", [94,95,96]),
        new("active_thunderbird_run_folder_metadata_changed","trigger","folders","6ee48d07f1b502ba1787995b4d66619a4b6610c2afeddc5bdba65b5ee89adcce", [94,95,96]),
        new("active_thunderbird_run_folder_reassigned","trigger","folders","7258f80a85c7b59ed049851b667788776397f6b5cdfc7aab4715410001ea2232", [94,95,96]),
        new("agent_audit_events","table","agent_audit_events","dd8ef1a74d746b21fd27100f812b677dabe6969da62aa2bfcfd7ebcc79208aaf", [94,95,96]),
        new("attachment_incarnation_after_delete","trigger","attachments","debaeb6be48f8daf508f19850b6468d9a0e40535f8d956ac1c20641411f537e2", [94,95,96]),
        new("attachment_incarnation_after_insert","trigger","attachments","3046e97eacea162b13d4d514b68b73387107c7a0a88b29b4a4e44961985c3ac2", [94,95,96]),
        new("attachment_incarnation_after_update","trigger","attachments","581ca992df7cdd2458c405563f3991f19b7e8d4fcc9bd5d9490aba2d67edb855", [94,95,96]),
        new("attachment_memory_cohort","table","attachment_memory_cohort","f54c15752c124ad6fb93283969de2198c3949109490c04f69f4d9d170e465fb6", [94,95,96]),
        new("attachment_memory_cohort_accounts_delete","trigger","accounts","0067cd493e695cb76aaf6ee68dc74bf6b3e86f8f57c0fcb09a2fcc4de2473d10", [94,95,96]),
        new("attachment_memory_cohort_accounts_insert","trigger","accounts","66c74d5bdbf1a0dd931c902e7b631f18f794be58f5f82847d24a2aafd4913452", [94,95,96]),
        new("attachment_memory_cohort_accounts_update","trigger","accounts","a6bac28ff763ab1fcbd4372f25388a28a492ae91704739c80a437164fb7a1e38", [94,95,96]),
        new("attachment_memory_cohort_attachments_delete","trigger","attachments","e8caf58f212c2a3f535fde4611790d2db997ad6b72d79d0b40416040ba426d4e", [94,95,96]),
        new("attachment_memory_cohort_attachments_insert","trigger","attachments","f8e22a2f914a5b9aea5437f3089536182a05779774013992d33236fc9ed26d06", [94,95,96]),
        new("attachment_memory_cohort_attachments_update","trigger","attachments","fc65b20bc878cb218f2e01bc45dd4b7718bf5022c0c49f0db10d13ff710bfc13", [94,95,96]),
        new("attachment_memory_cohort_messages_delete","trigger","messages","c2eb42857a0c74e2a551b9f29cd42918893028703ed74fc70b51512b65a93537", [94,95,96]),
        new("attachment_memory_cohort_messages_insert","trigger","messages","220ed362f0db451fc1566b4b6dd7f2657a79495574c81c55af4afe427d39cb93", [94,95,96]),
        new("attachment_memory_cohort_messages_update","trigger","messages","1b13b345e1807b96b042bbb16f48032a88fbc7dc883bf10d4bbaee494f26463b", [94,95,96]),
        new("attachment_row_incarnations","table","attachment_row_incarnations","d701c51bf4e7723516cbd8520d1f3114ae414d603beefb6f17e6785f77e7337e", [94,95,96]),
        new("attachments","table","attachments","4ad06df74dcdf5e9b3f5081f773606a4a7cfe99082e07c2cfa1443a67593f33d", [94,95,96]),
        new("attachments_fts","table","attachments_fts","4f26ac714e722d24eed5a834627f86f173b45b3d9dfca52bdea1e400d78a8e75", [94,95,96]),
        new("calendar_event_versions","table","calendar_event_versions","59bca1ea081c8e306ae46bec9f2a95953e7e9123d6899ea1f21659a2cdec1028", [94,95,96]),
        new("calendar_events","table","calendar_events","b6e9a891cba1707a53c8bf577686abbf5133f2e1553d84bf3840f9ce5639fe17", [94,95,96]),
        new("calendar_version_after_delete","trigger","calendar_events","5af8906f53ebea807bb831f34919cb980d83191de6c645798955c6ab06e696d8", [94,95,96]),
        new("calendar_version_after_insert","trigger","calendar_events","82d7295856cea9542af7b4e0573afa3f8262b935d0b50252273dd1fb3dbff8a3", [94,95,96]),
        new("calendar_version_after_update_new_id","trigger","calendar_events","709f4756aece851b21c16e39b167789f13e132eaf1eef1200885027278994194", [94,95,96]),
        new("calendar_version_after_update_same_id","trigger","calendar_events","2122020b6be0677d34ad5512621de9769bc10035515b9d95cdc317174c746966", [94,95,96]),
        new("calendar_version_before_delete","trigger","calendar_events","2fff94ff47d9f597a330568fce38e42ddbc35062fac7d9e46c8de97aa7a135d4", [94,95,96]),
        new("calendar_version_before_insert","trigger","calendar_events","fbdee626015f8522708d6c119051f6237106fae72ae8975fe88827b4ba018bff", [94,95,96]),
        new("calendar_version_before_update","trigger","calendar_events","e33c79a00559672394f15f10be50fe9600f62f1ec56a73b31934cdf089d52e82", [94,95,96]),
        new("cleaning_search_candidates","table","cleaning_search_candidates","ced02a1b8d7398cc058a2d06bc1b5e0e9c4cb6edf6cd0607417350be7fbc9529", [94,95,96]),
        new("contact_principal_witness_insert_complete","trigger","contacts","99b43e04354a41c68ba4693bb200f8cb275f34422ad1845118b6876afbf27f0a", [94,95,96]),
        new("contact_principal_witness_update_complete","trigger","contacts","b5ac2ccdcac4b94a4590884df10bd50dc381e559ba561765690d2e94e34fa228", [94,95,96]),
        new("contact_provider_link_claim_insert_unique","trigger","contacts","39453b5be96d121bffe84953e0da45a66e383053a55180622f26ae5547662813", [94,95,96]),
        new("contact_provider_link_claim_update_unique","trigger","contacts","0262265a11b816ddb3fafd9d4242060d84f05cfcbfc3f92fe55b72fd2cd35a63", [94,95,96]),
        new("contacts","table","contacts","aa7389c5d44ff2bbabacebb030150c7e62cfcbae291167a7249e83205deaa3f3", [94,95,96]),
        new("deferred_blob_deletion_candidates","table","deferred_blob_deletion_candidates","cc106587e9be6cda77e36d326627ea7f2e6c4aeb0136fb1f79bb7d2560b17a21", [94,95,96]),
        new("deferred_blob_deletion_candidates_immutable","trigger","deferred_blob_deletion_candidates","add469cb27d03290bdb966fc91760213bb94e6722cd60c165eefb78ecf91fac4", [94,95,96]),
        new("delete_account_provider_message_identity","trigger","accounts","5f86eeee3b9152915f503fab160f0149ca9301403e319b431a3732c4012f831f", [94,95,96]),
        new("draft_cancel_messages_insert","trigger","messages","297e61ec0164ffce4bccc9d3ac4f7c2f1317b07133d90196734bf7d6adcd702a", [94,95,96]),
        new("draft_cancel_messages_update_identity","trigger","messages","2da518e28bf57594295abc1ca47fbaddd5fc04b0dc7f23411efff9641f7c2fa3", [94,95,96]),
        new("draft_cancel_publications_insert","trigger","draft_publications","5eac5acb9cada4eda3b615d6865222efa55567b461a6ae790dab92d358993f0a", [94,95,96]),
        new("draft_cancel_queue_insert","trigger","operation_queue","8cf007b795f9d837947ed3e51eba8daf0414798ace744ae148b13b882e4ef067", [94,95,96]),
        new("draft_cancel_queue_update_identity","trigger","operation_queue","243312b2c2efe83957bdf8393314713c6d6feb318864aed0dfe6d6ec2b398370", [94,95,96]),
        new("draft_preparation_cancellations","table","draft_preparation_cancellations","3a835864bebbb700dfcb8a83099d315b9733498c6ad670f00bd0f901dfb707b9", [94,95,96]),
        new("draft_preparation_cancellations_creation_binding_insert","trigger","draft_preparation_cancellations","6851e5ff47c0f22d27dc087a044e97f9ebf860de967263c6b19ce6cff3d31288", [94,95,96]),
        new("draft_preparation_cancellations_insert_guard","trigger","draft_preparation_cancellations","c847069275f00d904f9d670913788a839149aad0b9a5f4e0629e0ec400d283ce", [94,95,96]),
        new("draft_preparation_cancellations_no_delete","trigger","draft_preparation_cancellations","6942a641db301a30a176b673f9b62673dd8fc9f4c8a6da869078c3bc336da56a", [94,95,96]),
        new("draft_preparation_cancellations_no_update","trigger","draft_preparation_cancellations","821c264c79c94a7ba392f3b2aacd2690db7a22f6f3de59e1f6e000a2a0359e57", [94,95,96]),
        new("draft_publication_blobs","table","draft_publication_blobs","bda3ab8c887781e9e82451007800e01b0376aa08474286cfe0c8707daad8eb32", [94,95,96]),
        new("draft_publication_blobs_insert_admission","trigger","draft_publication_blobs","ef5a9907e94083d28e287d92e16d6020b0dbba4165d64c620091f98bbdcdfccf", [94,95,96]),
        new("draft_publication_blobs_no_delete","trigger","draft_publication_blobs","cc8a791e0beebe1648482750d33de27a789085266e8b0c34901408ee5d0d0c17", [94,95,96]),
        new("draft_publication_blobs_no_replace","trigger","draft_publication_blobs","8d873e863961f770bed4975f1aa8df9808771e7d8ae5a97da872292fa1d50b9d", [94,95,96]),
        new("draft_publication_blobs_no_update","trigger","draft_publication_blobs","d9f834f82e7093bd59ab37b0242f8a2ce5c5fc60b10d1ddf9a935fa5a4a40122", [94,95,96]),
        new("draft_publications","table","draft_publications","355e470e4c45f5d12a4358547134c6303aa32199d0ec031205f5d9bfff86c813", [94,95,96]),
        new("draft_publications_creation_binding_immutable","trigger","draft_publications","f2ea6e882afc9c9800a03794379ec5551b07a717472226309ab9401fb06504c4", [94,95,96]),
        new("draft_publications_creation_binding_insert","trigger","draft_publications","99ddcefef2a0e6dcd7fa8be31d49050f6b99ed4643bece6c1e5897629054fdb0", [94,95,96]),
        new("draft_publications_insert_admission","trigger","draft_publications","451f5e48a5b11811b87097c45ff04df0cc9373e0fa91f18441119690f96f87d6", [94,95,96]),
        new("draft_publications_legacy_commit_hold","trigger","draft_publications","de3e591fbd108354e402f4b1f0f30e2027f976003f0eb082ebb0e50c0a4e120e", [94,95,96]),
        new("draft_publications_no_delete","trigger","draft_publications","77e66f95b5d53c279249e96121442c54a0d3640c03426d5b79248340707a7a93", [94,95,96]),
        new("draft_publications_no_replace","trigger","draft_publications","76f9287ba29390a987a8d783e99e51142c6950049259553eb32e5ae888d9444b", [94,95,96]),
        new("draft_publications_update_guard","trigger","draft_publications","c1dd43fbf154d1391e26de87408c80a0ecc0679a515b8ddff79c9d1b4d396c5e", [94,95,96]),
        new("draft_witness_accounts_delete","trigger","accounts","25aa5a446923a00bef29c05e57ad33e896cf22ed1f7105db0926f4eef6fbdba3", [94,95,96]),
        new("draft_witness_accounts_insert","trigger","accounts","2c3a13c5a42e9f46dad93addf9dbabdd4d47dbc013635e76d2792e20051d7fba", [94,95,96]),
        new("draft_witness_accounts_update","trigger","accounts","cc9a140cd178e7a1cacf9d9eb9754cf453528cbad3bb9cdc11c740bb5eac4414", [94,95,96]),
        new("draft_witness_attachments_delete","trigger","attachments","6aa6ce20153f6c4d0e46c26a0cd6c3c9a0bc158d327b2493e3741f5d92109a86", [94,95,96]),
        new("draft_witness_attachments_insert","trigger","attachments","126d835c48fe68ebb88840ff883d8abbd7636ba2ad9491facfb12ab8b34dcb0d", [94,95,96]),
        new("draft_witness_attachments_insert_victim","trigger","attachments","dd1244ddeec7e3a0e4a8388eb0d0422ccd72651dc2c5c08e82bda34cf7ebc512", [94,95,96]),
        new("draft_witness_attachments_update","trigger","attachments","2789d1cc186b568ef5fd91726c94848bcf1e44700ec29affba250d08ff210142", [94,95,96]),
        new("draft_witness_attachments_update_victim","trigger","attachments","eff335672e20bf36c4a1d567f2befbc4c5054565f793afb123f758e4b9ecf5e0", [94,95,96]),
        new("draft_witness_cleaning_search_candidates_delete","trigger","cleaning_search_candidates","ee7c0191dcde0a85feaf4afbaaf1a0fa85def439750e7e7a2d5e260765535c18", [94,95,96]),
        new("draft_witness_cleaning_search_candidates_insert","trigger","cleaning_search_candidates","299f13c476ef41d59638c33eb77580834ff2b4020fd95d7b01eaccd62cbf610c", [94,95,96]),
        new("draft_witness_cleaning_search_candidates_insert_victim","trigger","cleaning_search_candidates","5406d032a19e86502333e7cbe77a36892af088981bd9299dea82796ccc444693", [94,95,96]),
        new("draft_witness_cleaning_search_candidates_update","trigger","cleaning_search_candidates","654eb1c20f5985b09e6248a0689e52d92fbe6933b831670a89bd8742dbc67c6d", [94,95,96]),
        new("draft_witness_cleaning_search_candidates_update_victim","trigger","cleaning_search_candidates","09525ce800dabcfcbeafc2b9b81fc5f8851a00f6d9b3761cc583e07f5a361f52", [94,95,96]),
        new("draft_witness_deferred_blob_deletion_candidates_delete","trigger","deferred_blob_deletion_candidates","1a0480fbcea0e0863f90c50a1d9e4c49beab6511cb95ba101de41f122ee6ff3d", [94,95,96]),
        new("draft_witness_deferred_blob_deletion_candidates_insert","trigger","deferred_blob_deletion_candidates","5c50de79fad2bdf44470fa4cd8a97b1761b951e15d27e83cbe0a021622f83c6f", [94,95,96]),
        new("draft_witness_deferred_blob_deletion_candidates_insert_victim","trigger","deferred_blob_deletion_candidates","4fedc7df3b42bff3070b3b5dce3bde16d6c7c4a319a187a2ccc2e7645239120f", [94,95,96]),
        new("draft_witness_deferred_blob_deletion_candidates_update","trigger","deferred_blob_deletion_candidates","57f8f0efda43d373cbe4f1537966ced9785c3767ddf61f587845c59cb6f95d88", [94,95,96]),
        new("draft_witness_deferred_blob_deletion_candidates_update_victim","trigger","deferred_blob_deletion_candidates","0e4783ad3f3d0e580153bab90950b2f802f11138664839af71b1f27d5cd4f9b2", [94,95,96]),
        new("draft_witness_folders_delete","trigger","folders","89ea0a0e0f9d250277f4b447c065bd3f7b5511806757257cd89d7a17ba369aa3", [94,95,96]),
        new("draft_witness_folders_insert","trigger","folders","03b1e8ad50c405970dd8f8335abb30200927bd440971da91b2254fa1491ea0e7", [94,95,96]),
        new("draft_witness_folders_update","trigger","folders","34e2dae2d37df7029292015c10c8b0d46fb0eb091deb7ac80efce9dc886107cf", [94,95,96]),
        new("draft_witness_generic_blob_retirement_observations_delete","trigger","generic_blob_retirement_observations","bc549ec11a8ca9045473dd4b9af814a73053a6a04def7bbc93c3f308ec2cc891", [94,95,96]),
        new("draft_witness_generic_blob_retirement_observations_insert","trigger","generic_blob_retirement_observations","f053a5d802801ca3eb600d2a8f5b53b4db47b6ff0ae4bb3c9dd4edf408d4770f", [94,95,96]),
        new("draft_witness_generic_blob_retirement_observations_insert_victim","trigger","generic_blob_retirement_observations","382734676a17928f32bbffda4300412f08cc75abf11bf6b9c466126576a72643", [94,95,96]),
        new("draft_witness_generic_blob_retirement_observations_update","trigger","generic_blob_retirement_observations","bf0f7939a1a8b34af77e4dcda682617d67014e65f292a8945784244b235322f0", [94,95,96]),
        new("draft_witness_generic_blob_retirement_observations_update_victim","trigger","generic_blob_retirement_observations","b09b6823532306f9e47c46943de098586d9dcbe56da181a7a72e202a8b7dbe74", [94,95,96]),
        new("draft_witness_local_import_blob_cleanup_requests_delete","trigger","local_import_blob_cleanup_requests","37f19a1eb6631ff6c575ea4cb4bfa62033fbe519dda978109e14a4dc3a08d884", [94,95,96]),
        new("draft_witness_local_import_blob_cleanup_requests_insert","trigger","local_import_blob_cleanup_requests","29ad1b603c87aa7460d5f501745b80b288c76b20f7e550776d1561ed0732377b", [94,95,96]),
        new("draft_witness_local_import_blob_cleanup_requests_insert_victim","trigger","local_import_blob_cleanup_requests","680812ebed6138f618b20531216f50c3e4f2fdfd7c563a05373aeac5181cce21", [94,95,96]),
        new("draft_witness_local_import_blob_cleanup_requests_update","trigger","local_import_blob_cleanup_requests","18dee3a0d1d771ef22885f37ca41e76463db5f688b70310796700ddf22e8332e", [94,95,96]),
        new("draft_witness_local_import_blob_cleanup_requests_update_victim","trigger","local_import_blob_cleanup_requests","cb544451056d36fc10c5876de7bb319453ce2935100357540433020b4da03783", [94,95,96]),
        new("draft_witness_local_import_blob_publications_delete","trigger","local_import_blob_publications","1803f73e886c80bac6645b84c74f3b57b96ab5ef1f8db2ab6db4979e38fe5a57", [94,95,96]),
        new("draft_witness_local_import_blob_publications_insert","trigger","local_import_blob_publications","0629918f09a5a69f9fd163492d49cd477c520a9cd2c21c5d7478b66fdcbdf86b", [94,95,96]),
        new("draft_witness_local_import_blob_publications_insert_victim","trigger","local_import_blob_publications","b31efe6346fd668ac072253bab167f9ac827a78c21598a592d69975bd4829e97", [94,95,96]),
        new("draft_witness_local_import_blob_publications_update","trigger","local_import_blob_publications","73d4d0e516a52e129908833a9fe0447a5bcd9bbb8e7dc85fb340cc0625b31c7a", [94,95,96]),
        new("draft_witness_local_import_blob_publications_update_victim","trigger","local_import_blob_publications","7eaa617a7d8ae0bb1becdf15ea36928d872af83f6b4686a04c90d19fdab032ee", [94,95,96]),
        new("draft_witness_local_import_legacy_aliases_delete","trigger","local_import_legacy_aliases","0113821bda5a2c9dba769ab95fc0d34b848fd19673a44a434e10aa525844aa3e", [94,95,96]),
        new("draft_witness_local_import_legacy_aliases_insert","trigger","local_import_legacy_aliases","929a7b2d495a1e7d892a1496d13af366460d99cabdd630358a95dfe7f98936f7", [94,95,96]),
        new("draft_witness_local_import_legacy_aliases_insert_victim","trigger","local_import_legacy_aliases","43d47584f3e82dfe6e2fbcbffddcabfd40c4c0fd28a5d8d6448f42d0874d095b", [94,95,96]),
        new("draft_witness_local_import_legacy_aliases_update","trigger","local_import_legacy_aliases","c1124a21b11ace80cfe3c95cc55c05e3abeea4eef586b9a63f7c282bbdafd411", [94,95,96]),
        new("draft_witness_local_import_legacy_aliases_update_victim","trigger","local_import_legacy_aliases","ec1a80187d1ab0d2220dba26a6c0123def2d3ec8ba2b7620a8abb38a8f31d768", [94,95,96]),
        new("draft_witness_local_import_message_creations_delete","trigger","local_import_message_creations","c2dee8865b41ec75b3600e8426b3df31e5f672a00c2c2dc5f490d49e05f3d270", [94,95,96]),
        new("draft_witness_local_import_message_creations_insert","trigger","local_import_message_creations","fbcd285c45445321431f5c69fc26cf10d2270cfc84b66726b371544e1a43e2fe", [94,95,96]),
        new("draft_witness_local_import_message_creations_insert_victim","trigger","local_import_message_creations","94c6b833fe4afbaf739139a88632bdab003ec5896db6f68c4c4ce36e50b66b3c", [94,95,96]),
        new("draft_witness_local_import_message_creations_update","trigger","local_import_message_creations","165763315aba41d9aac164faa330c01d63a721990ffa329ba4b3db3f5819f392", [94,95,96]),
        new("draft_witness_local_import_message_creations_update_victim","trigger","local_import_message_creations","b43a1390c7347fb641dfa5f684e12c08a63de2128faef21d3683bf54fa576768", [94,95,96]),
        new("draft_witness_local_import_owned_items_delete","trigger","local_import_owned_items","042f5ce0a4e97e23e859a7ce98537db9122ff2f7cfbe84c4bdcecef7128ba5c7", [94,95,96]),
        new("draft_witness_local_import_owned_items_insert","trigger","local_import_owned_items","ba4ff5b520617f7e769ae9b5f7d660c1ea57bb4c2957fbb6a7e8613af4764411", [94,95,96]),
        new("draft_witness_local_import_owned_items_insert_victim","trigger","local_import_owned_items","fc5a1938dfd19e02fe89955772ccc16ee0aa470a82ba1411124a6fb3d5c8c341", [94,95,96]),
        new("draft_witness_local_import_owned_items_update","trigger","local_import_owned_items","06f3594bcfa1c5c5a4fb8e4f259014653cb67432112e5a3ce2ab3a7bf8376b8d", [94,95,96]),
        new("draft_witness_local_import_owned_items_update_victim","trigger","local_import_owned_items","b198cafe505bbc4491378f4d09c199c2fc988402a2a6890f333745f8f159b602", [94,95,96]),
        new("draft_witness_message_labels_delete","trigger","message_labels","a54d88ae78c49fef0c4d7b12f14277aa6a3c38b03b3c4c13da39937264c8c505", [94,95,96]),
        new("draft_witness_message_labels_insert","trigger","message_labels","8a4f363bac922d6807099ba307e56806655d0d03b2d773c4f24c3b66a53b1e5f", [94,95,96]),
        new("draft_witness_message_labels_insert_victim","trigger","message_labels","80353de68add8cb14d6b9b75d5f40a9e0334d1633d24d6211f8237a0a8f475a7", [94,95,96]),
        new("draft_witness_message_labels_update","trigger","message_labels","54328ac36b684dad6efc38fbdd3524332333ad3904cf307968ff81d35e8b038a", [94,95,96]),
        new("draft_witness_message_labels_update_victim","trigger","message_labels","81993b546824b571802cb2afa64888d1933301782e9e0d3fd6999ab0ec565985", [94,95,96]),
        new("draft_witness_messages_delete","trigger","messages","c30da892210d35d9f4b40ae7e8598434aed8daa85910a194b68be48eef8c00bd", [94,95,96]),
        new("draft_witness_messages_insert","trigger","messages","66110d861e9a28b3d059502d952b365e6ac0819428e1552c868054fc794b0278", [94,95,96]),
        new("draft_witness_messages_insert_victim","trigger","messages","2874bed22ed1c901065a99ea8c132b260117c82f5d2d4d383b60d950e2e1d03a", [94,95,96]),
        new("draft_witness_messages_update","trigger","messages","136b169c82ebbd35fe35c37deabe38493cf596ede56dbf70573cf63aebc659fb", [94,95,96]),
        new("draft_witness_messages_update_victim","trigger","messages","5f019e4eb0666d829a893106942149d547288b40ef3553a8deea3e5c9f886169", [94,95,96]),
        new("draft_witness_mime_parts_delete","trigger","mime_parts","6052bfb7e03f4770307639a2ea2c4ef7c2aef40e824ab4ac8bd705f9b6026b08", [94,95,96]),
        new("draft_witness_mime_parts_insert","trigger","mime_parts","9852cdd9b6b46348a946a4f6ddfde50b7ed614fb9fd17072cbf1cf580676bf78", [94,95,96]),
        new("draft_witness_mime_parts_insert_victim","trigger","mime_parts","ebc2d54628a48b8f49ae65a04d8c8b44f6bbb03df7bb65bbd4b79d9ca1a27696", [94,95,96]),
        new("draft_witness_mime_parts_update","trigger","mime_parts","012dfb8fd66e12b198588d6c6458663a3302c700a37c4f2955eff7197d352da0", [94,95,96]),
        new("draft_witness_mime_parts_update_victim","trigger","mime_parts","d976dff039e83c176b5701b47ed575e72755a0d7c24f50ea523c636c806e97e5", [94,95,96]),
        new("draft_witness_operation_queue_delete","trigger","operation_queue","25e3de36f876ec9bfea102ef1f0aa80fa69c94ecebbb45ae9ad1eb5c46336e87", [94,95,96]),
        new("draft_witness_operation_queue_insert","trigger","operation_queue","602c57dd6d1c624a3de9f624302c67067f69c9e2aacbc3089cec419cbb02fd40", [94,95,96]),
        new("draft_witness_operation_queue_insert_victim","trigger","operation_queue","9f009f34724c30633735a915e63d053d754631d2b3beb293fcdeb97cc77d29a4", [94,95,96]),
        new("draft_witness_operation_queue_update","trigger","operation_queue","5d59a5285cf185c76426509a404ba81fc97e91855c36501e08e31d766a6186b2", [94,95,96]),
        new("draft_witness_operation_queue_update_victim","trigger","operation_queue","999993ea38cb4568686fc86a8de9bbbf3926859b3760cd685f992dd05dfdebd3", [94,95,96]),
        new("draft_witness_pop3_uidl_targets_delete","trigger","pop3_uidl_targets","f46567944613bc48d5344a36178cc507246d0310a36e86971b51a386cb0aed7f", [94,95,96]),
        new("draft_witness_pop3_uidl_targets_insert","trigger","pop3_uidl_targets","57a3b21d9365bf3ac1a5b5ecf6ec4673106aa6d03e99f6341701afa91a5c1a2c", [94,95,96]),
        new("draft_witness_pop3_uidl_targets_insert_victim","trigger","pop3_uidl_targets","02121ddae11bd9798cb9a708ce7ddfab12c9cfc111110558e4f88e855d948ccd", [94,95,96]),
        new("draft_witness_pop3_uidl_targets_update","trigger","pop3_uidl_targets","3f645603fdf1a147ba486ff9fce3a1d01e8c10cbc37f346b22096d5af553f270", [94,95,96]),
        new("draft_witness_pop3_uidl_targets_update_victim","trigger","pop3_uidl_targets","de8a54d2c9b913314f473be7f397a82c6668db9759e49c1e3f71d0739ae71698", [94,95,96]),
        new("draft_witness_provider_content_fetch_tickets_delete","trigger","provider_content_fetch_tickets","1c9c50f2ea3bc40a02e713c391a1a8bfccbf0666482593fafd4cf972533341f7", [94,95,96]),
        new("draft_witness_provider_content_fetch_tickets_insert","trigger","provider_content_fetch_tickets","191e88d0efc17bb16ace7c69223d8ca1bbd5b04649cde78da129c929279845a5", [94,95,96]),
        new("draft_witness_provider_content_fetch_tickets_insert_victim","trigger","provider_content_fetch_tickets","13c93a7a4dbed32a910044052b617b56c949f4e3505f8d30c79ad51c26da6681", [94,95,96]),
        new("draft_witness_provider_content_fetch_tickets_update","trigger","provider_content_fetch_tickets","57859883e11dffe8b1cfb81649460a3df983864d8e913e4d6ce9936677c4e24b", [94,95,96]),
        new("draft_witness_provider_content_fetch_tickets_update_victim","trigger","provider_content_fetch_tickets","a9eb0e6a7f5b0b3cdeb99e14cdcc991bbda2a0ca0e92c4dfe1096f6684c1eb3e", [94,95,96]),
        new("draft_witness_provider_content_previous_attachments_delete","trigger","provider_content_previous_attachments","cfb8e9eb13c82f4035990e2841cc7f923c07db854b4c9841ef26f480c129b113", [94,95,96]),
        new("draft_witness_provider_content_previous_attachments_insert","trigger","provider_content_previous_attachments","9a7cc7bfc467becc421c0fd8215267a5c16d2c3bc4f351181d66838092dd4335", [94,95,96]),
        new("draft_witness_provider_content_previous_attachments_insert_victim","trigger","provider_content_previous_attachments","f68d7a865a8866d980b9599dc00d49c86d703ebf47e5094bfc95d206a0108b70", [94,95,96]),
        new("draft_witness_provider_content_previous_attachments_update","trigger","provider_content_previous_attachments","03e514ae9462566b457955158afae54c65f65a6c92d20208d0d5dfd4dedf68d1", [94,95,96]),
        new("draft_witness_provider_content_previous_attachments_update_victim","trigger","provider_content_previous_attachments","48826de25150bcf6a6dcc992ab41076d7cfa904858810beb1ca52801fae227bf", [94,95,96]),
        new("draft_witness_provider_content_previous_labels_delete","trigger","provider_content_previous_labels","d726aba57cf2e64eb9c2bc524ba472a27b4dbb8b3b49c006819b70160f8844a8", [94,95,96]),
        new("draft_witness_provider_content_previous_labels_insert","trigger","provider_content_previous_labels","cc4d3142cc17fbb6442f5ac9841217f737743cbc0cd4d49b5b4203a9e02cfa4c", [94,95,96]),
        new("draft_witness_provider_content_previous_labels_insert_victim","trigger","provider_content_previous_labels","2654e56e8bd84b71ffa340c9a32878c4d57c3c6538c8b7d96d5dd77f6d8a77e3", [94,95,96]),
        new("draft_witness_provider_content_previous_labels_update","trigger","provider_content_previous_labels","4fd33f46fbd70438d2f876b4af2391de786d4037cfcd24d69bf1a1d3698fa741", [94,95,96]),
        new("draft_witness_provider_content_previous_labels_update_victim","trigger","provider_content_previous_labels","10c6eed93dd78286b02404cb12f0e3c433a954d4ced9db3a984233e8e8c108b8", [94,95,96]),
        new("draft_witness_provider_content_previous_messages_delete","trigger","provider_content_previous_messages","ce9335235e8dbff7c87036cd39cb685b7c41b34bf4d20aaaf1cf031936fd4652", [94,95,96]),
        new("draft_witness_provider_content_previous_messages_insert","trigger","provider_content_previous_messages","337077a300391f44159c03abd056afe7288f2777e659e5806ee33e3acbf6cd96", [94,95,96]),
        new("draft_witness_provider_content_previous_messages_insert_victim","trigger","provider_content_previous_messages","fbf4660fae59fc33a72c87c0b5b1cbe5ab28c43371add6deb09b28eee9a5b542", [94,95,96]),
        new("draft_witness_provider_content_previous_messages_update","trigger","provider_content_previous_messages","9b5c9380e5b46e435473695f6b08caf39ff717108ed9dae5a0fae154df552cdf", [94,95,96]),
        new("draft_witness_provider_content_previous_messages_update_victim","trigger","provider_content_previous_messages","e1c698633d696110aa34d7f0d2e1e309d484423047aaa367edff967555734d4a", [94,95,96]),
        new("draft_witness_provider_content_previous_parts_delete","trigger","provider_content_previous_parts","d43c493081d38b7748ee4f7757edd8a510b105b049f617c36b3e5d0e449f5d60", [94,95,96]),
        new("draft_witness_provider_content_previous_parts_insert","trigger","provider_content_previous_parts","89c0ca5425097f43fac9bdd754240c373113e3ed38c6c1b756a883451c519745", [94,95,96]),
        new("draft_witness_provider_content_previous_parts_insert_victim","trigger","provider_content_previous_parts","6b043fbc8e587ea415658a77ca51a9abbf98a14454e36ee2c67ca50385f8fdc9", [94,95,96]),
        new("draft_witness_provider_content_previous_parts_update","trigger","provider_content_previous_parts","da4ac0e573a205ab681091cb195f9d5b277ca20717a395fbc3f5a5f3df580732", [94,95,96]),
        new("draft_witness_provider_content_previous_parts_update_victim","trigger","provider_content_previous_parts","f1c451b5977aa9bac6eef3dd561eefefc5c27d1131607cd4b564a5cbe7b4cb43", [94,95,96]),
        new("draft_witness_provider_content_publication_blobs_delete","trigger","provider_content_publication_blobs","4ebcf26249a131466eff367fabf75da4383faa2180e4bb8cf8b55cf43312748c", [94,95,96]),
        new("draft_witness_provider_content_publication_blobs_insert","trigger","provider_content_publication_blobs","77ea991c19b65de1c99694582e34ee254e0bb2ed5b1f37381661ffbc7eeba9b2", [94,95,96]),
        new("draft_witness_provider_content_publication_blobs_insert_victim","trigger","provider_content_publication_blobs","b0b8fb7360beceaf53864ba4241b26284239242f53bc9d85cf892f1df668f2c5", [94,95,96]),
        new("draft_witness_provider_content_publication_blobs_update","trigger","provider_content_publication_blobs","b6b52f5136eda6411a88032a797ed7e21199717d4cc64a5389bbb1503fa8a61e", [94,95,96]),
        new("draft_witness_provider_content_publication_blobs_update_victim","trigger","provider_content_publication_blobs","bbe7b9caafeba3b746a872ace2e4fb299bd372ce5ccf724bd42681057b587ec5", [94,95,96]),
        new("draft_witness_provider_content_publications_delete","trigger","provider_content_publications","55f48ce9d2b1a27a086ff188b145e6e7c845af964053be0941ce02f1572414bf", [94,95,96]),
        new("draft_witness_provider_content_publications_insert","trigger","provider_content_publications","ba42a9a53ecdcc13cb1ddd2c7244819cfb9a34f92b0f96e3c17e096a299d424c", [94,95,96]),
        new("draft_witness_provider_content_publications_insert_victim","trigger","provider_content_publications","11426f6541343214190f72b3972302adbeef5ab5ef33f805096e5f51436773e1", [94,95,96]),
        new("draft_witness_provider_content_publications_update","trigger","provider_content_publications","37d8b6b7db393ecf55c1a9e29763a66237454d157fcb29e41302b4adc55108bc", [94,95,96]),
        new("draft_witness_provider_content_publications_update_victim","trigger","provider_content_publications","a505faf24ffc2f3c3987cc05ad54f6e47804dd9bfec92751ff874bf37494b63c", [94,95,96]),
        new("draft_witness_provider_message_aliases_delete","trigger","provider_message_aliases","f2c85953bd05521264c0b5760721bfc6074005c10b416b0bfeba9a667b5aab1f", [94,95,96]),
        new("draft_witness_provider_message_aliases_insert","trigger","provider_message_aliases","c21e0789f00717369f60d03679c26d2363f6d4715f781f9dffa34fadfa63a591", [94,95,96]),
        new("draft_witness_provider_message_aliases_insert_victim","trigger","provider_message_aliases","9c7f6ab7952a0c10374f1a052cae32bba42f3225dbc61f43910125ce14e641fe", [94,95,96]),
        new("draft_witness_provider_message_aliases_update","trigger","provider_message_aliases","a6755eb99e6efd6dec8a0972b40682e36ab9acb1e39a514e4df0f0677918935f", [94,95,96]),
        new("draft_witness_provider_message_aliases_update_victim","trigger","provider_message_aliases","1fdf270add963956f9d81af1476809c275c5fcf6df25290e93db9fd61d5cd501", [94,95,96]),
        new("draft_witness_provider_message_locations_delete","trigger","provider_message_locations","ea4178a1a51a79d30630e11f6f90047ee52a399386d33922a6820c88448b7a24", [94,95,96]),
        new("draft_witness_provider_message_locations_insert","trigger","provider_message_locations","d066456d4c6a35362ae6816f99019800a852ba5edf63761b6796c1b6db2d916b", [94,95,96]),
        new("draft_witness_provider_message_locations_insert_victim","trigger","provider_message_locations","44a4ea595143c4c80cc04eaba47b648f9b723380304e42d441fbb32c4a1f51c5", [94,95,96]),
        new("draft_witness_provider_message_locations_update","trigger","provider_message_locations","e765547cc88825cd8c12f198411fc240b44fd75245eab9e95b90e288f5ae8ba0", [94,95,96]),
        new("draft_witness_provider_message_locations_update_victim","trigger","provider_message_locations","3fbe2b00344b6f46aa1402d21a8e4c2a9f848783c0b8390577deed9e5ea7ee65", [94,95,96]),
        new("folders","table","folders","efcf4b5667495368453502e14eb5e96073ce2702e2213172bf7dc976fdb39015", [94,95,96]),
        new("generic_blob_capture_attempt_insert_guard","trigger","generic_blob_capture_attempts","0577a63bf178c71249488fd0b0fc92587b89bf9f9c3a6a3130dba444894165c3", [94,95,96]),
        new("generic_blob_capture_attempt_no_delete","trigger","generic_blob_capture_attempts","208335c5f16f4d80dbc02da965b7fa8ff423f9fcebd39d6c81c0426b62dfbf5a", [94,95,96]),
        new("generic_blob_capture_attempt_no_update","trigger","generic_blob_capture_attempts","2c7be3e07b31d6962b293c431f4340a195cf0c832e7fbc95cb126c74909d2f2a", [94,95,96]),
        new("generic_blob_capture_attempt_plan_guard","trigger","generic_blob_publication_plans","9eea9db1baf89085f673698c3a19381908fe7514d5ff8420b4378f511561f958", [94,95,96]),
        new("generic_blob_capture_attempt_seal_guard","trigger","generic_blob_publications","6f40da1b88264985906d65aac9a8d5c86444a2afb37f8e219fb62af010b34291", [94,95,96]),
        new("generic_blob_capture_attempts","table","generic_blob_capture_attempts","1984cc103884bcb93ecf1d4f54cb195b534e20dbe83d792ff05dcc7cab6f0205", [94,95,96]),
        new("generic_blob_capture_policy_immutable","trigger","generic_blob_publications","76bde12bd00e6eaf072121f176a6d2c8054aed5e8a39c36f8033958be1829015", [94,95,96]),
        new("generic_blob_publication_plans","table","generic_blob_publication_plans","349e5e59b36928b5ddbd90f91b6e0993a677f6917e0d7613bb83ad1cc8a3f1d2", [94,95,96]),
        new("generic_blob_publication_plans_insert_guard","trigger","generic_blob_publication_plans","a0034d4acc1828c11f119294154edd535bff5e258beed739a88127ea1b86448d", [94,95,96]),
        new("generic_blob_publication_plans_no_delete","trigger","generic_blob_publication_plans","cdc460b6680e2ec0b3253b2ebd8e42d71342b41f0cd1b352dbf96328e0dd7694", [94,95,96]),
        new("generic_blob_publication_plans_no_update","trigger","generic_blob_publication_plans","ac0f67516aa7cd866cc7b3dc104dcabcf7ddfe9b93d80a4f3b608b93116b9bc2", [94,95,96]),
        new("generic_blob_publication_witnesses","table","generic_blob_publication_witnesses","a3e47c34e0a9d181c5f0307fa2f1e9f9eba71fb1bafa029c1c0ba21a2a90022d", [94,95,96]),
        new("generic_blob_publication_witnesses_insert_guard","trigger","generic_blob_publication_witnesses","8ad8755adb45411934aa2711e39f1da19e43e8ce70a42df5951fc2353348de08", [94,95,96]),
        new("generic_blob_publication_witnesses_no_delete","trigger","generic_blob_publication_witnesses","0e87df8ae5e9c33d200d19acd4597f9ffa8159713194e8543742f2e77e3074a9", [94,95,96]),
        new("generic_blob_publication_witnesses_no_update","trigger","generic_blob_publication_witnesses","1c8f67734c4b02246f9d44148bc3115a94707fc639b9a910ffb398874a85b1b0", [94,95,96]),
        new("generic_blob_publications","table","generic_blob_publications","cfc0294c5572e196e154a20bad05c6ab3f7f42b4da29a9214be8674daee843bf", [94,95,96]),
        new("generic_blob_publications_insert_guard","trigger","generic_blob_publications","289eba29d11f9691ffcbf821392848d17b908fdf30168dc71f526411b06b98cc", [94,95,96]),
        new("generic_blob_publications_no_delete","trigger","generic_blob_publications","cd501a7ac0de1a79258f2d840e1729ba317674ba803a90c289f34fb8752211eb", [94,95,96]),
        new("generic_blob_publications_update_guard","trigger","generic_blob_publications","a417ae467137165ef00ee42af5add6a0a7a1cade06caf5ec26e53f674a8a3f88", [94,95,96]),
        new("generic_blob_retirement_observations","table","generic_blob_retirement_observations","f806d1b9b38782951652b149473f29dbbba6f9214c1b2fc969486240ad91c0b7", [94,95,96]),
        new("generic_blob_retirement_observations_no_delete","trigger","generic_blob_retirement_observations","d25bd43850e585010d56a5fac194a37bf4fbea251816b3688b5a21156d7e4552", [94,95,96]),
        new("generic_blob_retirement_observations_no_replace","trigger","generic_blob_retirement_observations","0983630d7b41cb8e55c88175aa195cfb7111d691677dee461d8c759d573421e9", [94,95,96]),
        new("generic_blob_retirement_observations_no_update","trigger","generic_blob_retirement_observations","9e312f696005a7a326f943e1bc89f1edbb91c750897b2fac241cfd5bd0e09a4f", [94,95,96]),
        new("generic_blob_target_admissions","table","generic_blob_target_admissions","fc4db92ee4f7983c9a70fdc09045e968804cf699eefaaf3fa93becc69152bb83", [94,95,96]),
        new("generic_blob_target_competing_intent","trigger","generic_blob_publications","c3a8317976dababe91ba014dfa38dda6d5cccdc89f60db2b54cd75758851dd21", [94,95,96]),
        new("generic_blob_target_insert_guard","trigger","generic_blob_target_admissions","a9a7746ae250a52585b92251283a61faa1c9702691782c67e49696531419aab0", [94,95,96]),
        new("generic_blob_target_no_delete","trigger","generic_blob_target_admissions","c945e3cd59ea25720f73456088473348e5410024a077cf3d98bf0433d9a94edb", [94,95,96]),
        new("generic_blob_target_seal_guard","trigger","generic_blob_publications","7f54094f5e2a806ccbae1056869ae54f3167f0f6b5279cf6c9f3038c461a4ac9", [94,95,96]),
        new("generic_blob_target_terminal","trigger","generic_blob_publications","90d23dcb6997f6537d0af467dde0cf05cefc36b2db7d235d7e940c3f9b1a7f2f", [94,95,96]),
        new("generic_blob_target_update_guard","trigger","generic_blob_target_admissions","331e334b615985d073fab9f6eef4c0f314a4582d6dd31060c5a8c10edf72bd10", [94,95,96]),
        new("generic_target_accounts_delete","trigger","accounts","f4ecfae54aba0c11a6580e868ff51197149207b953b276dba68168e3d849bcb2", [94,95,96]),
        new("generic_target_accounts_insert","trigger","accounts","6b181764d60c41ff1d0f6589966be32000b58baec490a7bf09321d18d57c9688", [94,95,96]),
        new("generic_target_accounts_insert_victim","trigger","accounts","6c500cda8b62f31afd16c5219252290e7e66aa265d77e04788114b3a6856a061", [94,95,96]),
        new("generic_target_accounts_update","trigger","accounts","6a26ec32c65c2f5c6b48eda2ac13caf41368d4ad4950777e6c09bcb11296c26a", [94,95,96]),
        new("generic_target_accounts_update_victim","trigger","accounts","29213c9e654232e40a51f5ab95a4966d4f324484fea23e70279053bc60d25ab0", [94,95,96]),
        new("generic_target_attachments_delete","trigger","attachments","275a3667c34ecd1dcf21c994928355cd21268c3f092558099f5fc5dc771d1fb9", [94,95,96]),
        new("generic_target_attachments_insert","trigger","attachments","8b9bf69d802e3e3fbc1045c7aae94616990c6e993c2908e6bf72653604238470", [94,95,96]),
        new("generic_target_attachments_insert_victim","trigger","attachments","094450da959c79dfe1b023e97ad7b91f35e1f08a6974dcd0582a250526acc68c", [94,95,96]),
        new("generic_target_attachments_update","trigger","attachments","11c9af7f613c523e3dd8009dfc619994a685689a7d4fa6c4d9afad9a06236ebb", [94,95,96]),
        new("generic_target_attachments_update_victim","trigger","attachments","8fd81ed928d516136888fcd6c5f02129418fb5f10b24fb0eb25f6f30d16afa3e", [94,95,96]),
        new("generic_target_draft_preparation_cancellations_delete","trigger","draft_preparation_cancellations","035abd8943fe244d9b2e2e68152f7c7055047c3fe28938e2f37922a44ab46426", [94,95,96]),
        new("generic_target_draft_preparation_cancellations_insert","trigger","draft_preparation_cancellations","b707ac6249c13b9ab2ca33004e9462057b130ec5c61d57891cf8c2ed539d6942", [94,95,96]),
        new("generic_target_draft_preparation_cancellations_insert_victim","trigger","draft_preparation_cancellations","fff053e20c47973e36d6d6bf7840f972a32fbd4c3253a54f8118f30b8b5bbcd7", [94,95,96]),
        new("generic_target_draft_preparation_cancellations_update","trigger","draft_preparation_cancellations","055c29974ca8decb6e321ad4b743be299a8dd282d9d33bfe042cf8ac853baf11", [94,95,96]),
        new("generic_target_draft_preparation_cancellations_update_victim","trigger","draft_preparation_cancellations","ffdf350908658eb226ce75ca58c7b17fdafff9770cbb43cf5764185bbf65e8c0", [94,95,96]),
        new("generic_target_draft_publications_delete","trigger","draft_publications","24614ec68e6d46d8375c75af3b838bd5e62c26bedc3a641d12ae5c683d5a3b9a", [94,95,96]),
        new("generic_target_draft_publications_insert","trigger","draft_publications","262e9fa42604a18636260cd029d6f3d9e6b02b70aa210eb5040e6924b77c9243", [94,95,96]),
        new("generic_target_draft_publications_insert_victim","trigger","draft_publications","c599a6da1e7dd7dd4ccf903baab2f572374aed2090892aee122b193cbf9ac358", [94,95,96]),
        new("generic_target_draft_publications_update","trigger","draft_publications","b4acde182768f55ef92d9a7e18d03742b573c970069707a1d007123b8e7a182f", [94,95,96]),
        new("generic_target_draft_publications_update_victim","trigger","draft_publications","1c377c9b22bfb2b943e08746be3546f36a6724b4a7286e174c277867ad080dc1", [94,95,96]),
        new("generic_target_folders_delete","trigger","folders","dee27c0770683dc8a464b29d008af5069853d02679deb69f32506edbe67a99da", [94,95,96]),
        new("generic_target_folders_insert","trigger","folders","bdd8a87538d798ea94853d8b97fe3d6bb3d43399ad9fbb4d22ddf98a6ce0cb2f", [94,95,96]),
        new("generic_target_folders_insert_victim","trigger","folders","d0ccb3cc421167bdad619606e0fcb6494c960f03bbb70089e87ac7ca6b11b5d9", [94,95,96]),
        new("generic_target_folders_update","trigger","folders","d18334dd7f5653e77e048461116b53acb3b38bf1be94dc556ca8eca43bab59cc", [94,95,96]),
        new("generic_target_folders_update_victim","trigger","folders","735ae9350166c27d03bf0aa736bb29348cecaf2ed63c5c5f7e4d2524088ffb17", [94,95,96]),
        new("generic_target_message_labels_delete","trigger","message_labels","8277b0d29b621d3dc1b9b9de42b3c713529c802fe4a6e83c441419f8843eb96b", [94,95,96]),
        new("generic_target_message_labels_insert","trigger","message_labels","16368701cf234ad9ce844228bd682a5b71a98d01b731a775de55cecb8cc9797d", [94,95,96]),
        new("generic_target_message_labels_insert_victim","trigger","message_labels","9171b3117b5cb08940e27ba7d4a5726936bcd4cf2ac3192849d3071bd5c552f7", [94,95,96]),
        new("generic_target_message_labels_update","trigger","message_labels","9f375fc3adf452ad0803cc6785c691aae874ffc3b8c55494e3bdc06f13124a9a", [94,95,96]),
        new("generic_target_message_labels_update_victim","trigger","message_labels","bbd4e67da27eeafaf86c00db65d91f98b6ce2c556763c25bf7bebf60034c6f8b", [94,95,96]),
        new("generic_target_messages_delete","trigger","messages","fed0f7c8e400bdee3e2418d4fa41cef411cfe3377bb47f70c3d67d51ccc1ef0a", [94,95,96]),
        new("generic_target_messages_insert","trigger","messages","5ee2391e6aba773d5831b4d3487301600c62032791309a7b35d66678106c7538", [94,95,96]),
        new("generic_target_messages_insert_victim","trigger","messages","ce2a6a42684568ec89e214774d5064cb1efd6c5bd1d14f845eaeab37552470cc", [94,95,96]),
        new("generic_target_messages_update","trigger","messages","cda98d1e1aebb574829b57fef431f4aa717f414441592329eb94268fe4603d59", [94,95,96]),
        new("generic_target_messages_update_victim","trigger","messages","d2d967827a727fb5da47313e3cafc62809a3ad6da64dbd790e4298ddc07ba2f5", [94,95,96]),
        new("generic_target_mime_parts_delete","trigger","mime_parts","9c73a14bfafe909564fe46145251a7bdb725e3d0f6aaf58e1c833d6d935095f5", [94,95,96]),
        new("generic_target_mime_parts_insert","trigger","mime_parts","c2ac4502417de3a3c8f7141b11380f5f8f52e30ff72849ae34f1f94ea550fd08", [94,95,96]),
        new("generic_target_mime_parts_insert_victim","trigger","mime_parts","15c8c2dd8d45f834c783beb8b67ced0d8287fff0d7a88e6c7772a9046058b11e", [94,95,96]),
        new("generic_target_mime_parts_update","trigger","mime_parts","f525e6f0df95840f82d387463ca59ebe0cc9df8dbfff6b4054ea1adf78d04cb6", [94,95,96]),
        new("generic_target_mime_parts_update_victim","trigger","mime_parts","bb132636f4658712d900b63748de63ba274d5648b9d32fd87e3f62320289fb7a", [94,95,96]),
        new("generic_target_operation_queue_delete","trigger","operation_queue","b31a213592a874045ae95ecefea312da2e372eb571895ee54e413bde0db84b0a", [94,95,96]),
        new("generic_target_operation_queue_insert","trigger","operation_queue","bafec6af7b6651e204b794ffc78a1cc2d54f4ff2843738353dbb4fbcc52b23fe", [94,95,96]),
        new("generic_target_operation_queue_insert_victim","trigger","operation_queue","120c8c99fb6eccce32097cc16fd2f58a8be02e005e28e7e18d220ddceb420599", [94,95,96]),
        new("generic_target_operation_queue_update","trigger","operation_queue","1262d8ef2c5e0b1f60c3549efc346b55d7a874471e500c6d73550f217c00f076", [94,95,96]),
        new("generic_target_operation_queue_update_victim","trigger","operation_queue","03ee573095f6dc166598e276411be31272e0cebc56c2b9a6aadd58c3786c336f", [94,95,96]),
        new("generic_target_pop3_account_scope_anchors_delete","trigger","pop3_account_scope_anchors","997027585c63a63436ea6ac56056551d55b81c7c54497f12d6108631943ff980", [94,95,96]),
        new("generic_target_pop3_account_scope_anchors_insert","trigger","pop3_account_scope_anchors","20acb74942eec1b78d75751ce8cbf823699b2910e4e64d791f0a5e9b196eed9f", [94,95,96]),
        new("generic_target_pop3_account_scope_anchors_insert_victim","trigger","pop3_account_scope_anchors","1509b61073d01e00532b67a0e3b9e0144171e0062c9383c4e3c708a444bfb422", [94,95,96]),
        new("generic_target_pop3_account_scope_anchors_update","trigger","pop3_account_scope_anchors","d1eb1ce1b8c2ae983bd1ab263dd0972bf306869e2e046672f83bf580455da880", [94,95,96]),
        new("generic_target_pop3_account_scope_anchors_update_victim","trigger","pop3_account_scope_anchors","2598aa54b61ecf6b9e62bb835dfe28401ad6284615e6e8a6405742e70101a885", [94,95,96]),
        new("generic_target_pop3_maildrop_scopes_delete","trigger","pop3_maildrop_scopes","6551f9ac9efed5905505b4e33e7296a75a2e3a8c1922b012e389731e25400055", [94,95,96]),
        new("generic_target_pop3_maildrop_scopes_insert","trigger","pop3_maildrop_scopes","0a39d1f0c89350b703b2eb293b51272acde8cb62eba96439081e20889e8cfbd6", [94,95,96]),
        new("generic_target_pop3_maildrop_scopes_insert_victim","trigger","pop3_maildrop_scopes","c61f9a548c9680d3f64b2af876dd4a3a4a2ebac2242908b7c6376a5ee57af10d", [94,95,96]),
        new("generic_target_pop3_maildrop_scopes_update","trigger","pop3_maildrop_scopes","0f04447dafc1b09f847da3ca9bb3b70e463d4a16151bcc8786068ae5ff456d36", [94,95,96]),
        new("generic_target_pop3_maildrop_scopes_update_victim","trigger","pop3_maildrop_scopes","a779fdda2ff3947efa93e18a569cd51c626550f69daf5d7ca3f1b8d35f3d1d9f", [94,95,96]),
        new("generic_target_pop3_uidl_targets_delete","trigger","pop3_uidl_targets","af848ec02df7369d4ca2d1e210dc6b46ec33e5c6119c4c28b6cdc1c257b65695", [94,95,96]),
        new("generic_target_pop3_uidl_targets_insert","trigger","pop3_uidl_targets","59146e6acd031bb7edddc6dbaddd55b9eccb7b1467819bbc081f0161e3b7195f", [94,95,96]),
        new("generic_target_pop3_uidl_targets_insert_victim","trigger","pop3_uidl_targets","74c986283ff6d6abeebd8aa117103a543f3ff64cadcccb4540db32aa373ad549", [94,95,96]),
        new("generic_target_pop3_uidl_targets_update","trigger","pop3_uidl_targets","ceae1471fa51989e04a632bf9ff6da094d89f26d2adcc0656676b17325a37668", [94,95,96]),
        new("generic_target_pop3_uidl_targets_update_victim","trigger","pop3_uidl_targets","57eedf7eae83e9d1fb78b4c139308a393af5f1216c5a0c0a3a94e9c1d98052b5", [94,95,96]),
        new("generic_target_provider_content_fetch_tickets_delete","trigger","provider_content_fetch_tickets","21d470af3c0276d1a1f22c9b0a7cd3ee35ef0932d2706166cd9671fc7fb49a36", [94,95,96]),
        new("generic_target_provider_content_fetch_tickets_insert","trigger","provider_content_fetch_tickets","600965f866793b2f49628946744bc39337afd2fb1f71dd6794aa7a3bac6501d3", [94,95,96]),
        new("generic_target_provider_content_fetch_tickets_insert_victim","trigger","provider_content_fetch_tickets","20938d9650d027432ad7db51e496def973748b2c9a8e01312e40486cd2095669", [94,95,96]),
        new("generic_target_provider_content_fetch_tickets_update","trigger","provider_content_fetch_tickets","99f2a698716b93b242b96a7aee164c99a34c803c5f1d43c7f12de4e665199234", [94,95,96]),
        new("generic_target_provider_content_fetch_tickets_update_victim","trigger","provider_content_fetch_tickets","91953bf31facd7cdc90e8b04cba6efbb17febc9ee24181ad213270baea823900", [94,95,96]),
        new("generic_target_provider_content_publications_delete","trigger","provider_content_publications","4cde0103afc7d0fd9b69f4f5fd1141abe1c18d89d902c38dd032a50240cb8580", [94,95,96]),
        new("generic_target_provider_content_publications_insert","trigger","provider_content_publications","832ff13fa9f701c492111f8a62ecd744632beb66d12408678e187a01b6aac221", [94,95,96]),
        new("generic_target_provider_content_publications_insert_victim","trigger","provider_content_publications","769cb53623da883f2794de3bec1cfab245ffe31a795ef344a7f80c8ca4b3c077", [94,95,96]),
        new("generic_target_provider_content_publications_update","trigger","provider_content_publications","ebeb4d122bd935c7def53e4390f11bc62526f578828cc06eb40a6d5610272af3", [94,95,96]),
        new("generic_target_provider_content_publications_update_victim","trigger","provider_content_publications","ea6808897584949cb458be4d46f1469cf6394d81f88c13a8cb89c47b1cc14ed4", [94,95,96]),
        new("generic_target_provider_message_aliases_delete","trigger","provider_message_aliases","8dcf14b6ae29ff9fd6be662142cb98eb61714ef69ed5e39ab5f4dba3f5cf7529", [94,95,96]),
        new("generic_target_provider_message_aliases_insert","trigger","provider_message_aliases","34ea6363fc725b7c474ebf1ab93d80d92d37574fc18abdc02e38ba3871e7cafd", [94,95,96]),
        new("generic_target_provider_message_aliases_insert_victim","trigger","provider_message_aliases","226169be1709f5126babe06f905d4b5c02f4a2a0440f12eeade9b30c6b7b4129", [94,95,96]),
        new("generic_target_provider_message_aliases_update","trigger","provider_message_aliases","07affc9b2977606970a6182115ec276d1a71264751fbfa98fc609c7615c88d7c", [94,95,96]),
        new("generic_target_provider_message_aliases_update_victim","trigger","provider_message_aliases","3df03f37fc76b21a936cd222e842042a281d9ccd012b8c372294e3d073884965", [94,95,96]),
        new("generic_target_provider_message_locations_delete","trigger","provider_message_locations","b80f32b78be44aff91999d7c55bb86db1ad268cc5836b72d37ad705767c9e69d", [94,95,96]),
        new("generic_target_provider_message_locations_insert","trigger","provider_message_locations","0750fbce39d6a0251f9917134d25aab48ad0b8ec3f5e8785465e4a343c7375b0", [94,95,96]),
        new("generic_target_provider_message_locations_insert_victim","trigger","provider_message_locations","af8925e6937e8c397eb17959e9515f2eafacd03d968b5ffb029007aa93979323", [94,95,96]),
        new("generic_target_provider_message_locations_update","trigger","provider_message_locations","95fab218f632903288a41964fc4da8ab854a7f8dd3e06c32125b07eeec9fa1ec", [94,95,96]),
        new("generic_target_provider_message_locations_update_victim","trigger","provider_message_locations","37ee75af048bbe7c1f52948d3a2eb273a1d805ada3d0d925d82be7c754d1f8b5", [94,95,96]),
        new("gmail_category_observation_account_delete","trigger","accounts","e20955752af70da42b0c127de85b8ac26cb7b22341cb92e2337c0bcfe2279057", [94,95,96]),
        new("gmail_category_observation_account_identity_change","trigger","accounts","f29bcb7e7a8d50ed0db03f6147836e670da159102350274f18697e6cf4088876", [94,95,96]),
        new("gmail_category_observation_insert_admit","trigger","gmail_category_observations","685d6749eb4b9513919655f46de2a6b7b304d51e75ee2412e8abc53a3772e21e", [94,95,96]),
        new("gmail_category_observation_message_delete","trigger","messages","41595e886fd48e1b530fede1aef3794e97840d77f0ffbe6a20f56364a124758c", [94,95,96]),
        new("gmail_category_observation_message_identity_change","trigger","messages","0cb79c102f027bf1557f9eb048a22664dd62830ff59b6f9dcd1369226f41957e", [94,95,96]),
        new("gmail_category_observation_message_insert","trigger","messages","c4bcdee0b8320d6a847e2edc44981842e4a639550a7666d8ff8881144706213c", [94,95,96]),
        new("gmail_category_observation_row_incarnation_delete","trigger","message_row_incarnations","1be6f9150bb587d25518b1b9c2e866c906a00701971c3c93d8e72bd03f03878e", [94,95,96]),
        new("gmail_category_observation_row_incarnation_insert_victim","trigger","message_row_incarnations","b466746ed5a4fab58fe0da420c50c5d7eb3aae2c12722beee67675653555c693", [94,95,96]),
        new("gmail_category_observation_row_incarnation_update","trigger","message_row_incarnations","a5131f3b532bf38523af6eada57cf73f99951c94a8b11535d00acbcdfdd7246b", [94,95,96]),
        new("gmail_category_observation_row_incarnation_update_victim","trigger","message_row_incarnations","87a0d6cfc6135f312f378694e388b14a7af584b3cf116415e10715bdb3e5e2ea", [94,95,96]),
        new("gmail_category_observation_update_admit","trigger","gmail_category_observations","451b924cb6e7d666275602c84f1f6e7f374ffa841c90f7a5a83dc5e57afa63b4", [94,95,96]),
        new("gmail_category_observations","table","gmail_category_observations","bbdeaa5d5121f6debc861e53d702b0260b98697c894a7c062ee1f587cd1c66a3", [94,95,96]),
        new("graph_contact_checkpoint_insert_account","trigger","graph_contact_folder_checkpoints","cc993955456d9b197b8ad661ac499fdce8b6383b5d918ddf32463882cbf31bad", [94,95,96]),
        new("graph_contact_checkpoint_update_generation","trigger","graph_contact_folder_checkpoints","e803038af3b8a263cf539d13fe4d4a0481dc3b453515df3ac4899d1cec58e79e", [94,95,96]),
        new("graph_contact_claim_contact_update","trigger","contacts","0cb54ee66aac003c85b61690132a255f9d265015ca0babdf7d7051db67ee3069", [94,95,96]),
        new("graph_contact_claim_insert_account_and_contact","trigger","graph_contact_link_claims","bf4647fa260d6e03f52e02f25ee76febe75d09388393a4ae9d9c71a7f8473ea9", [94,95,96]),
        new("graph_contact_claim_update_immutable","trigger","graph_contact_link_claims","1ab386a8e8df38adb8c77bb9775c612415ba415c5255522fd19cf96599bddc02", [94,95,96]),
        new("graph_contact_folder_checkpoints","table","graph_contact_folder_checkpoints","cddcf4e90c516aae3b1198197685e87a1176c26ea8d2ecd18d6730cc8f6fbc2c", [94,95,96]),
        new("graph_contact_folder_issuances","table","graph_contact_folder_issuances","23aa3cdd33b116b93cf2021c75c7b36ed6d3ce1f48eef9b62be68e186aae3628", [94,95,96]),
        new("graph_contact_link_claims","table","graph_contact_link_claims","d877b7bca5aef4f462cbf2844f1b90eb6c16266738a50ae7c70b40b57d2b7d59", [94,95,96]),
        new("graph_contact_unclaimed_for_review","view","graph_contact_unclaimed_for_review","5b81ba9b6c82f1b10aecad85479848719d17418dc4eb0f3ed552c100abd5567c", [94,95,96]),
        new("identities","table","identities","5f95ac1c5cebeb4e101f6c0f472d7733debdba471c9bdac0909f123062ba6810", [94,95,96]),
        new("imap_destination_scan_admissions","table","imap_destination_scan_admissions","7534644ec4aa98cd56f414441ed18f867def4fdabac0e897ad1b639051635066", [94,95,96]),
        new("imap_destination_scan_admissions_admit","trigger","imap_destination_scan_admissions","6f72556da619ccec2dd62d495c036915e54bfaabf0d1c8cf3e7e165e5e5ce62d", [94,95,96]),
        new("imap_destination_scan_admissions_no_delete","trigger","imap_destination_scan_admissions","11d8f1f403c926058a123247315aefe9e93e1470b5c310085a29df9430e96fb2", [94,95,96]),
        new("imap_destination_scan_admissions_no_replace","trigger","imap_destination_scan_admissions","9bbb12b236c6ac66fbed9deebaaadbd893ae7db98098520f6c4c5927269b303e", [94,95,96]),
        new("imap_destination_scan_admissions_no_update","trigger","imap_destination_scan_admissions","a53ccb7562cf0e7b1c76b1b1fd2a793484b16d89638673a60b7f221967848423", [94,95,96]),
        new("imap_destination_scan_decisions_admit","trigger","imap_destination_scan_page_decisions","92cc7d8c092e7198464b5dd2aa2692cd7264f83b07a5d4a07f1f36a4430b8056", [94,95,96]),
        new("imap_destination_scan_decisions_incarnation_admit","trigger","imap_destination_scan_page_decisions","d4071b40a330ce10125bd4c384ee0c470517ddf27a419c9b17fbd6a12de69a28", [94,95,96]),
        new("imap_destination_scan_decisions_no_delete","trigger","imap_destination_scan_page_decisions","1cf49c78a6e29a3509fa562dbccf2e731defde690b02a41ac9cc5ef8ecdf3e66", [94,95,96]),
        new("imap_destination_scan_decisions_no_replace","trigger","imap_destination_scan_page_decisions","2dbdc70a1a044c771fcef45323817a484856b19b3d36b1bdf7f0c29e7f9c2c69", [94,95,96]),
        new("imap_destination_scan_decisions_no_update","trigger","imap_destination_scan_page_decisions","750c9d6edb51b3d80438ff453ea8c9beeb3fdcd6fd9b20cade3f43b4d7e2a562", [94,95,96]),
        new("imap_destination_scan_intents","table","imap_destination_scan_intents","36463cc05521e4a8f7529e94b6418319a348ea16601bb343e562130787a69b0b", [94,95,96]),
        new("imap_destination_scan_intents_admit","trigger","imap_destination_scan_intents","c396fdf940da50d2bff1039dd023a69a13a1cd03f4be04c18b163eb91821e036", [94,95,96]),
        new("imap_destination_scan_intents_incarnation_admit","trigger","imap_destination_scan_intents","39e8486eae133ff6dc5bb0eabd3134b1d97794deeabe666d96499f97aaf2ebd9", [94,95,96]),
        new("imap_destination_scan_intents_no_delete","trigger","imap_destination_scan_intents","6d15d10150caaffd8845e711d6ef6de4c73c6a4a8582b3cbe6de93f049f24ce8", [94,95,96]),
        new("imap_destination_scan_intents_no_replace","trigger","imap_destination_scan_intents","71d9d2b40575eb2578fce07610e327e6a8c77710ec66265b0e371b80c8f287c1", [94,95,96]),
        new("imap_destination_scan_intents_no_update","trigger","imap_destination_scan_intents","4fa9736916b9e1574056a044363af1493a86242fe33af4880f9cb6eac1e42666", [94,95,96]),
        new("imap_destination_scan_page_decisions","table","imap_destination_scan_page_decisions","b3549c3f7b9b474cbf263086fcf06b1558916e4484266dcbdbde64b866d309eb", [94,95,96]),
        new("imap_destination_scan_pages","table","imap_destination_scan_pages","130b25cc07eb9b673ca5a89ff96e45d1fd985988bcc30ca52240312bbde46570", [94,95,96]),
        new("imap_destination_scan_pages_admit","trigger","imap_destination_scan_pages","c3457aa32c5fa23a83af81972969c12a71fcb37f063eb20f5f49858364fa61e0", [94,95,96]),
        new("imap_destination_scan_pages_generation_admit","trigger","imap_destination_scan_pages","a88d49e16db07806c5d6f2e8dfd1320abbbb7199ca69be58914588fd8d4a1a81", [94,95,96]),
        new("imap_destination_scan_pages_no_delete","trigger","imap_destination_scan_pages","5706957343f935bf99461ba47134f2816ac4e0c95aa5fdcb55cf3b3d47ae4a44", [94,95,96]),
        new("imap_destination_scan_pages_no_replace","trigger","imap_destination_scan_pages","f9090701116043f5f866bf3099ee5705a6cd11da205886ab54da885d5e0902e3", [94,95,96]),
        new("imap_destination_scan_pages_no_update","trigger","imap_destination_scan_pages","c6d5573d47b811ca193df1b7388358556e56ea0f5fa290195fa910128d2477ca", [94,95,96]),
        new("imap_intent_account_deletion_hold","trigger","accounts","80578c4cde9f0656269d90aa24fcc916aa88267428b5511e1b590d19eb165e66", [94,95,96]),
        new("imap_separated_alias_insert","trigger","provider_message_aliases","75c1a76f436a0013af7dbc5c510e3cda2f7bd8b40368c8a984f92453553680c7", [94,95,96]),
        new("imap_separated_alias_update","trigger","provider_message_aliases","48773cc1c2556889fbe4820418e195dbf1babf98abd2efa05ccd3affd49dd2e0", [94,95,96]),
        new("imap_separated_location_insert","trigger","provider_message_locations","2716a25b00cdaf43dc8f86f60e8a0ece76959b30679f257e8de137b1ffdcb549", [94,95,96]),
        new("imap_separated_location_update","trigger","provider_message_locations","26f7d1e382ca6da5c64234dc9babfef40f8492d1640b640b61689be34caa4d6a", [94,95,96]),
        new("imap_separated_queue_insert","trigger","operation_queue","8b3681105242b9fb1c41c67f42413edc50a49bc4fb4865d76c881d336a2a62da", [94,95,96]),
        new("imap_separated_queue_update","trigger","operation_queue","1378388f5ce3c5dbfa5dc041baed1291104c8f38d76be0386abaff431832efa6", [94,95,96]),
        new("ix_agent_audit_events_timestamp","index","agent_audit_events","56656225f29980674e08a9864f585aea2387ad5e219d36ed36c853dc7e8c4f01", [94,95,96]),
        new("ix_attachments_content_hash","index","attachments","10256ced9dddba815d6c1bdf7fdad008c4d980a5a3bc2b1ba75e50a364a0d136", [94,95,96]),
        new("ix_attachments_message_id","index","attachments","ca41fd5e6a8008271ebdacbbb33388d8c56d0587bc8bb80e0f4670725d05f6a8", [94,95,96]),
        new("ix_calendar_events_external_uid","index","calendar_events","e510769f2e654d99f199f5fd6d3c8a6806657ab3939c487804e874a7ab36c432", [94,95,96]),
        new("ix_calendar_events_recurrence_parent","index","calendar_events","337563cb45f342d32e219da6b918c22e7df7446459fc3f422c0a5d2e8b8357b2", [94,95,96]),
        new("ix_calendar_events_source_account_id","index","calendar_events","4e718dc70a0ecfe758bb3967ad59b696da806c7d4edb804d4cb24815de0600c8", [94,95,96]),
        new("ix_cleaning_search_candidates_generated","index","cleaning_search_candidates","c4b7cfe603164d3a92a2cc87674397a8b8d99a1b3ad0b6e91c67f8acdceb6b1d", [94,95,96]),
        new("ix_contacts_external_uid","index","contacts","3b0f0ae3477f0aa10b51818b878634608c26cca8eb081d44b7c8a3f78e05dec6", [94,95,96]),
        new("ix_contacts_provider_link_claim","index","contacts","8c5b533daf010ca2d4d4102cc708b71155dbf6104a29327f3e2bed30cdd0c83d", [94,95,96]),
        new("ix_contacts_source_account_id","index","contacts","61d44549568e2cf779a62ecf3556a6933697f6052a241d725b4e9f1757c6ea95", [94,95,96]),
        new("ix_deferred_blob_deletion_candidates_key","index","deferred_blob_deletion_candidates","fc96c4552af913fc7bd00febcb459b1f33c3487c3ce9cd06726f6eb612a991c9", [94,95,96]),
        new("ix_draft_preparation_cancellations_account_operation","index","draft_preparation_cancellations","27bec0b13d307baa2e5e9c40f41844550023479889565698d31b76a93c1869de", [94,95,96]),
        new("ix_draft_publications_account_operation","index","draft_publications","db764dbeb03ee75c8f6198a5c83050efac2b6ebfbd652c66f820771a47d63c28", [94,95,96]),
        new("ix_draft_publications_current_account","index","draft_publications","14eff0a4379410ef36a8a49562a5d815673e4c26ba8310568ec7c6082c8de2a1", [94,95,96]),
        new("ix_draft_publications_current_folder","index","draft_publications","b0981110897e0d82e34fa96616adc172fbb13c7c1414a98ea4367150856417b1", [94,95,96]),
        new("ix_folders_account_id","index","folders","d5ec394f39889da338b4e406b0f57864306b67303d7008120b91895a90bba326", [94,95,96]),
        new("ix_generic_blob_publications_account_operation","index","generic_blob_publications","eee7e5600b390a561558dc45c48d28c8be730ea36735c42552a0585d6ddc430d", [94,95,96]),
        new("ix_generic_blob_publications_message","index","generic_blob_publications","aef91b59fd720944cd611b9a38b5bdc8756af757e401ae3d715d71a7d43704ce", [94,95,96]),
        new("ix_generic_blob_retirement_observations_key","index","generic_blob_retirement_observations","19d5ecedcc9a2a21d8d1a2b724baffcfaa4dd6bf92bd06a2e13ec83e8428ede3", [94,95,96]),
        new("ix_generic_blob_retirement_observations_message","index","generic_blob_retirement_observations","940c49cf2896b98146bec95180dba056107c5612e2b30d5fe7232b3badd04a51", [94,95,96]),
        new("ix_generic_blob_target_current_account","index","generic_blob_target_admissions","566e4214121001ee1df244b5c5d63f4f2bb98c53770ac8327b21bde440c45fa0", [94,95,96]),
        new("ix_generic_blob_target_current_folder","index","generic_blob_target_admissions","661c2ad83e544410fe8971e054191ba5d111d939e2b93ba1873c49d76dc53613", [94,95,96]),
        new("ix_generic_blob_target_current_message","index","generic_blob_target_admissions","60e2055798b998d1e54fe39a768815f1b5b5d26407e7519fdb4a7537fa8b193e", [94,95,96]),
        new("ix_gmail_category_observations_account_category","index","gmail_category_observations","fccb75d3ebb1472a8e3c4f712c519a7e0b4610fd1d75f8e4b959ccaa313e55ad", [94,95,96]),
        new("ix_imap_destination_scan_intents_folder","index","imap_destination_scan_intents","e5a285ffd2f9d6cb904fb933486edda0c8bd7ee2f6d417379bdf06323d71e5df", [94,95,96]),
        new("ix_imap_destination_scan_intents_source","index","imap_destination_scan_intents","88f63fa5db831a9d3e28ad3f93815b1c0bca9f2c343e53685de967eabd5307cc", [94,95,96]),
        new("ix_local_import_blob_cleanup_requests_message","index","local_import_blob_cleanup_requests","3accac819be766b589334c6968c21c685cd65a47855f5c157eee6c33a0fe1322", [94,95,96]),
        new("ix_local_import_blob_publications_message","index","local_import_blob_publications","17c276f563c9a6863d8b5136d4a9f8ab75df882ff07b5bf6d9e854e4187735e2", [94,95,96]),
        new("ix_local_import_emlx_message_links_message","index","local_import_emlx_message_links","f31f8f7c724516ea665203ed0e595f65c36ab7d80047a742bdb2ab69e5fe29ef", [94,95,96]),
        new("ix_local_import_legacy_aliases_legacy","index","local_import_legacy_aliases","3434e9e6b8e1091ae93c4133b5c4ef21f700de018f57672b00c4336e00d6a0fb", [94,95,96]),
        new("ix_local_import_owned_items_run_state","index","local_import_owned_items","f68e42f5bc4b17bdad330b2ccbcf5cae6644b3e8ef74cd2184ee1679308b7b3e", [94,95,96]),
        new("ix_local_import_rule_creation_token","index","local_import_owned_items","8c02aa0ae6632f8cf612ed3677d04d677217fff0b2240d59d2033cbe2432750c", [94,95,96]),
        new("ix_message_mime_list_evidence_lookup","index","message_mime_list_evidence","7c3a593c1a94b846de6f1f5539c199074028e0fee304d96c75e25d5ba458ea0a", [94,95,96]),
        new("ix_messages_account_folder_date","index","messages","4a4d58adad656abb08afe5f98341b36d4a1aff6fe3f023365c0f795fc4889aad", [94,95,96]),
        new("ix_messages_badge_unread","index","messages","f2f8b57aaaa5c1a2ffa6ad58394186f3c3b79bc5ef63a519fa399d2cd7bc4bf7", [94,95,96]),
        new("ix_messages_folder_unread_date","index","messages","a55af18f40c2ae6a9696942feac1305cd7ecdde950a83497ddabcafbe126a128", [94,95,96]),
        new("ix_messages_thread_id","index","messages","472101a23cd32af34adc2a0c282b6cb9d5cabd6b8d0c359c588ade823ad04457", [94,95,96]),
        new("ix_operation_queue_badge_attention","index","operation_queue","e03f1edf08820cc30655eff0bd681b1cc5aaf8c28161f5750c261dd111936cb1", [94,95,96]),
        new("ix_operation_queue_held_send","index","operation_queue","4515af5deecbb1d448d521af984f6ce5bda8e02757c78a1bf67e242d55cbee09", [94,95,96]),
        new("ix_operation_queue_message_order","index","operation_queue","9e6423791211609222406bb395a1539c608b8279d061632f4d3b10124dbc00fc", [94,95,96]),
        new("ix_operation_queue_replay_claim","index","operation_queue","9bfc12dc93aa5fc3180f364b2f94694110a7844a87fae062949932b250f48775", [94,95,96]),
        new("ix_operation_queue_status_available_created","index","operation_queue","085e4b5d50dcd434dd638877a919362fff68aabf0295e3e364c525bd3a25f957", [94,95,96]),
        new("ix_operation_queue_status_created","index","operation_queue","abed77c23a9a800899549ca2ef2847b441db0b4a444a0ab58d7abac838fc9143", [94,95,96]),
        new("ix_pop3_scope_account_token","index","pop3_maildrop_scopes","b68bc2c4283064a86f0324c38357db2b3f36273d5a271b2b72dc3dfb5d0ed248", [94,95,96]),
        new("ix_pop3_scope_active_account","index","pop3_maildrop_scopes","811cc67bfbc87463e8f7a9b67dc4cf33552e1ddbe5ae6e348011c29b3c28355b", [94,95,96]),
        new("ix_pop3_uidl_targets_account_scope","index","pop3_uidl_targets","35cc2fb0edc090253b7d39d009a1c80fbe0e4f9a6c14af9752747c29b3a02f48", [94,95,96]),
        new("ix_provider_content_publications_account_planned","index","provider_content_publications","308ac5f7e86cdb36d75957a9497594dc6e3eea0af3ff80d3a46c5b38f4198a3c", [94,95,96]),
        new("ix_provider_content_publications_message","index","provider_content_publications","ee0a191802c8cf1d64e74b1577d532f9a3e887b758baacd25e750a7838cbeb3a", [94,95,96]),
        new("ix_provider_fetch_current_folder","index","provider_content_fetch_tickets","5d157c4b97972c0345166b78045247890f5fb25f46c1682606601bb978470f37", [94,95,96]),
        new("ix_provider_fetch_current_message","index","provider_content_fetch_tickets","72dbae95c8f5a55944ccb2fe25353296624f0209de42fec8a3a8d154c7073bef", [94,95,96]),
        new("ix_provider_fetch_current_target","index","provider_content_fetch_tickets","a27579d18424c1e944e50cdcddcf82e1fab119ea18995a8078999032d5415763", [94,95,96]),
        new("ix_provider_message_aliases_local","index","provider_message_aliases","3dd51a5eaa6217f49767dbc07af37463ec5a781e81504b83094ca73658960646", [94,95,96]),
        new("ix_provider_message_locations_pending","index","provider_message_locations","a263937456bf0bae5ba77e7e222ee670b45e8ee5b6fd17f9ae3ebc63f668e7bb", [94,95,96]),
        new("ix_provider_stop_operations_account","index","provider_content_stop_operations","275a7d620ba9cb7f350be73b304e90b7fbda59c22f800582caf69f4930de6cd7", [94,95,96]),
        new("ix_provider_stop_retired_operations_account","index","provider_content_stop_retired_operations","21ea66417cd41bd82f1a96c135367982faa4a27c95fab5b3b9864dd7b4a02bca", [94,95,96]),
        new("ix_provider_stop_retired_tokens_operation","index","provider_content_stop_retired_tokens","f4207bbf4422b6457f611e76d2b3ec1e4412461b7ffb385559262e9dcbb75439", [94,95,96]),
        new("ix_provider_stop_ticket_token_all","index","provider_content_stop_tickets","0d59a9db6865891033eb68fc72b5329903e94998de72b8563d2c7a042db5a1ab", [94,95,96]),
        new("labels","table","labels","e9761c2ec43d53b778a6cff1149a8c1880b8e4b9a0bc80d05b588ebc7ba86f3b", [94,95,96]),
        new("legacy_sample_queue_delete_hold","trigger","operation_queue","594f3a585605f8df87b56b7322a2e40e1aad1ae06a8d479b4e8a17a116914114", [94,95,96]),
        new("legacy_sample_queue_insert_hold","trigger","operation_queue","f83b7e6b6c73ffd264c5c167ba3450f65f11e14cc7f9895fc3c9f84eb79b2050", [94,95,96]),
        new("legacy_sample_queue_update_hold","trigger","operation_queue","1817926feffe3c328e1b87621867413c6a7cb67837f52e46ea550cef8795dddb", [94,95,96]),
        new("local_import_active_thunderbird_runs","table","local_import_active_thunderbird_runs","815c73cc48f5c48ba34df70c20368f7f3fdcf51e3d80c3172c854771992cb737", [94,95,96]),
        new("local_import_attachment_delete","trigger","attachments","bcf3ef0da9220b790d5925116a6f2fad87fb0829b846a14ed5197cef0cd5b432", [94,95,96]),
        new("local_import_attachment_existing_owner","trigger","attachments","acfef9c673324f976b2ab248eeb5161ddb2b15424d58762d36237bb206c443e3", [94,95,96]),
        new("local_import_attachment_insert","trigger","attachments","5972fed536a087800fcb227e1325604f8fdcfee12d2f3e2a02d583bcd1ad83cf", [94,95,96]),
        new("local_import_attachment_update","trigger","attachments","8ec16ec87655137ec2e5a3eec1021edc52ff6900edf0ab98c7bf65aade55ecf5", [94,95,96]),
        new("local_import_blob_cleanup_request_immutable","trigger","local_import_blob_cleanup_requests","1f40a144664203aaa197778f9c694d965bd5b5a5f3f78acdf5d35530e3376435", [94,95,96]),
        new("local_import_blob_cleanup_requests","table","local_import_blob_cleanup_requests","53c2a21c4347f20fcd441494b924dc0ee9aa26ed0e9d0c9c39b65b6bc7629707", [94,95,96]),
        new("local_import_blob_publications","table","local_import_blob_publications","5db171354aedac59561938c7001032d8412828371a32cf7fda60823b2d81e3fb", [94,95,96]),
        new("local_import_contact_creation_delete","trigger","contacts","fa0951f39aa68ba4c53f1424b7fdc700cd3247e35c03b3321068c4c53b8c4ea3", [94,95,96]),
        new("local_import_contact_creation_dirty","trigger","contacts","28ea71263e416b217f10206ff598494b18390884d7534f9b4b10ae2e4e6ebe54", [94,95,96]),
        new("local_import_contact_creations","table","local_import_contact_creations","6283b8410781b166c27b8ef011585594e43a18a73ce71435a2b6ce24d9b05436", [94,95,96]),
        new("local_import_creation_immutable","trigger","local_import_message_creations","ae1ba656e2afc6cc4385bef2ccd950491b0ad444a5329a871926a02389a66f64", [94,95,96]),
        new("local_import_emlx_message_links","table","local_import_emlx_message_links","7972f398a0b13e7f7e03bd7f074b4d6862df0408c33b2b8cf504aa0e82cb3672", [94,95,96]),
        new("local_import_emlx_message_links_immutable","trigger","local_import_emlx_message_links","5f7a053c2651e2e217d14c1cdf58af101f7bbd840352916f77d00973001abc0d", [94,95,96]),
        new("local_import_emlx_message_links_insert_collision","trigger","local_import_emlx_message_links","3601c14c0f7ee7653b1bdcfd54f8ad084b0f45540a8d3f05f4c898e00ffb047d", [94,95,96]),
        new("local_import_emlx_message_links_no_delete","trigger","local_import_emlx_message_links","b01432e1d4561575b325ed16868008f84424b3d0c146b2b52fb9e37989db6c0f", [94,95,96]),
        new("local_import_emlx_source_observations","table","local_import_emlx_source_observations","fea0aaf8dba3e37e89e3ac8f896d35ca7fd242720167eb8b96f5523a9d322a0f", [94,95,96]),
        new("local_import_emlx_source_observations_immutable","trigger","local_import_emlx_source_observations","ce844c121933d5aa513306a1a621627df47a7d1ca7056dd31242228163e60722", [94,95,96]),
        new("local_import_emlx_source_observations_insert_collision","trigger","local_import_emlx_source_observations","e9119bb755bb88d59e0d49739fab142234b6c49d63924b8beac5a54ff375b9a5", [94,95,96]),
        new("local_import_emlx_source_observations_no_delete","trigger","local_import_emlx_source_observations","502d049405fc67ceb9c99d80c3e70af9165732b2e89a78720dce2c92aabceddb", [94,95,96]),
        new("local_import_legacy_aliases","table","local_import_legacy_aliases","d1345fda62291214a18a952f77a6bb6e17c896f1f74cfb2edbcc461e78ac2800", [94,95,96]),
        new("local_import_message_creations","table","local_import_message_creations","b176a63fda50e7bf78718c280001cc7baeb4e2886cc089786eb436ed159e8a11", [94,95,96]),
        new("local_import_message_delete","trigger","messages","684796246dbd2bec41eb7d14007e04109b19faf0fce4e5bd687f98ada7151681", [94,95,96]),
        new("local_import_message_insert","trigger","messages","003ceae714bba6ffee887220fc08f4112679ed8241a36b2dfabce4ed09a5256d", [94,95,96]),
        new("local_import_message_label_delete","trigger","message_labels","96b914d03f847450d41c5a05db87a93655089120f16d9bbdcb2fc9eb61924f9f", [94,95,96]),
        new("local_import_message_label_insert","trigger","message_labels","35e672b63f99873d558c85309bf7a3b9fbc29a4d36e65ebb0a888a50a1c33bec", [94,95,96]),
        new("local_import_message_label_update","trigger","message_labels","68c76b02b402a4df9b118d552328e9c86a3106606806914ee90c280ba9216d86", [94,95,96]),
        new("local_import_message_update","trigger","messages","8cebf80234b2565ea5484445862b2ef7a0b82ca588a32d4f0f757d366ab2dd86", [94,95,96]),
        new("local_import_mime_part_delete","trigger","mime_parts","617c9b5815dd8fb0b31208031620afe548b45a7fcb7d8b84005ee1a8c8b7be6a", [94,95,96]),
        new("local_import_mime_part_existing_owner","trigger","mime_parts","dafabbb077033682154c306a50d88ab5665f76072641b9cc55989b962cf29e96", [94,95,96]),
        new("local_import_mime_part_insert","trigger","mime_parts","21bafe86e83e8518485057540843d7ea6f5aa658c9dd636376847d3f45dff9e8", [94,95,96]),
        new("local_import_mime_part_update","trigger","mime_parts","ac69d76a0aad4c563c862563341a7ffc9fecf1abbbcc5adf4c3c1290ed7508be", [94,95,96]),
        new("local_import_operation_delete","trigger","operation_queue","ea6619890139c855d5ad635999ccfe1d104a33f1c48c4793d7b0097e720cdff7", [94,95,96]),
        new("local_import_operation_insert","trigger","operation_queue","e9155dd27c28db0ac6d40d9f4203d2c2fdd5676f39f2985a6e074e04fdfa0a37", [94,95,96]),
        new("local_import_operation_update","trigger","operation_queue","7bc6de8eafeed1bcedefd8c63596f5aa6d278b12f1368cfc809c439879cae61b", [94,95,96]),
        new("local_import_owned_items","table","local_import_owned_items","7bea8f407d5b3e2a4959c0ac7c596a0e3400f39e0233d2e05301244aee1189de", [94,95,96]),
        new("local_import_provider_alias_delete","trigger","provider_message_aliases","0555183d45c0bfe9df7de1d26de0ff78a2e08932d6ade549ba3a890ebc1e7a47", [94,95,96]),
        new("local_import_provider_alias_insert","trigger","provider_message_aliases","6774f51e668a2f76942877bd46646bfaa3cdde7ebee6bc32ff78b25865196603", [94,95,96]),
        new("local_import_provider_alias_update","trigger","provider_message_aliases","f93d2bad33d0f829e9f952331d29b5d82e3c401e0da4937c4548684c3a2098f1", [94,95,96]),
        new("local_import_provider_location_delete","trigger","provider_message_locations","565f257f311ca154c8a21525b7a68ea5083a580f2051cb0852e39979e920a304", [94,95,96]),
        new("local_import_provider_location_insert","trigger","provider_message_locations","71a6260067b6ccc912fda56ea92a6fe0a08dba2327086a9169562f21cc44d6c6", [94,95,96]),
        new("local_import_provider_location_update","trigger","provider_message_locations","1b010183c72e1813eb722d81f3d00fef41f1d239f3a16705a645ea09c4966fd1", [94,95,96]),
        new("local_import_publication_immutable","trigger","local_import_blob_publications","cc9df8efc582d45e1fa9bd41c083f7bb0377bee6f692b6e4ec6d0a4ef37ecd68", [94,95,96]),
        new("local_import_receipt_creation_immutable","trigger","local_import_owned_items","1dfe17394623d065511256431fe221e4330ad635c52890ca79c4ac1cafd9e328", [94,95,96]),
        new("local_import_rule_creation_immutable","trigger","local_import_owned_items","5bbf1cbe56fe1ec8f3623ebd125dbc5db09888bbd24baddc481f0233248696e1", [94,95,96]),
        new("local_import_rule_creation_insert","trigger","local_import_owned_items","21b580963fe931cadefbc246c36de84d165290921b0fc23cfb6f848ea1eba1d9", [94,95,96]),
        new("local_import_rule_creation_no_replace","trigger","local_import_owned_items","3c34e5c48274e31132afccbf865d8784e21dd40094ae227a30c97619e3dc28c9", [94,95,96]),
        new("local_import_source_files","table","local_import_source_files","1d9e25d0de76aaf2221aefa421efedc9ae39ad580d9f2aeef6472663517f577c", [94,95,96]),
        new("local_import_source_files_immutable","trigger","local_import_source_files","069f25344f3e1caa2cece141fb04891665e4cc9f8bec363c21c282ca8207ca24", [94,95,96]),
        new("local_import_source_observations","table","local_import_source_observations","f82ea335684edf5d4f83b06f4f08e09e70c7e3cf160ef5c09a920c48995652a2", [94,95,96]),
        new("local_import_source_observations_immutable","trigger","local_import_source_observations","aefa8bfd3d9505904f385689951310c2af60914299573e07b76ac84e822a92ca", [94,95,96]),
        new("local_import_source_runs","table","local_import_source_runs","530da460917974d98117c6af288e9221089ca2b29eebefe33a60f8889ab759a8", [94,95,96]),
        new("local_import_source_runs_immutable","trigger","local_import_source_runs","d2163f0b35102fb302d4a1d7b751cee12464c26573c791838291cc50f94c2a2b", [94,95,96]),
        new("local_import_thunderbird_activated_supersessions","table","local_import_thunderbird_activated_supersessions","5fe2e5104bd7f8ad09f6799146bf7d64d672a6c40dc54af93a620284a956e061", [94,95,96]),
        new("local_import_thunderbird_predecessor_nominations","table","local_import_thunderbird_predecessor_nominations","7f3a3750b7f38a695363382bb62fd750cbb2341edb4e117675ba2781f9008793", [94,95,96]),
        new("message_folder_placements","table","message_folder_placements","26ca158a51b16b2b85ceb72610d49272e0d98aebfea1f37244c29ff2d6560642", [94,95,96]),
        new("message_incarnation_after_delete","trigger","messages","7dc9e4fe08f2ac4834db7c7531efe9b395965ed743f321ff3dbaa5f552abb161", [94,95,96]),
        new("message_incarnation_after_insert","trigger","messages","6f94cbe3e383f5c60f37f98473a118006bb8da467b086cb3a28718801d711456", [94,95,96]),
        new("message_incarnation_after_update_identity","trigger","messages","c14a07a8270a1a25142fb8b774cae30c86a391a3cceead41190ace220efea520", [94,95,96]),
        new("message_labels","table","message_labels","f804e549552c3d9b56f01e87d75560bcaae708ee1b7b9c5a39adae81c8d4d145", [94,95,96]),
        new("message_mime_list_evidence","table","message_mime_list_evidence","f1a8ce29f67319d7ac4280d4227f3765cece9fea01c9ee6a23de0697a530ac13", [94,95,96]),
        new("message_mime_list_evidence_attachment_delete","trigger","attachments","54ed98410e09a0546f237fe7d1cc7d6860b873bef7ebc3cca6db677ff606dbec", [94,95,96]),
        new("message_mime_list_evidence_attachment_insert","trigger","attachments","e7a58e26bbb1dff1b959981430434115e508eb51768552331cf3d54c5bfea514", [94,95,96]),
        new("message_mime_list_evidence_attachment_replacement","trigger","attachments","1f0beba4b2143e6cbaeb955eef7070a06349d4d7558f9fbb3d2c7ac55ab319e0", [94,95,96]),
        new("message_mime_list_evidence_attachment_update","trigger","attachments","29888989c6e65771da0521626aad1923cf8f4287eed2db79a43843a247fab77f", [94,95,96]),
        new("message_mime_list_evidence_content_change","trigger","messages","18bbdaf1d525aeb7c59e42383cccf72bfcfba40ddc6817660d19d8fd3c296007", [94,95,96]),
        new("message_mime_list_evidence_part_delete","trigger","mime_parts","e91e3f74c3d19f8ea754c61b372d91970a2143a2d9b96d624c8da27716ef1041", [94,95,96]),
        new("message_mime_list_evidence_part_insert","trigger","mime_parts","aea01c6d837ae87efeaa4f0f39e6c75f746edade674cf69f2e41620f6fffd32c", [94,95,96]),
        new("message_mime_list_evidence_part_replacement","trigger","mime_parts","ec5842197c07e3ad0ee668c74f180c4498688326d00330ddffe203dffc160bca", [94,95,96]),
        new("message_mime_list_evidence_part_update","trigger","mime_parts","b544576bfc7b414ea98a8d9f5f703ce2c2876355ba82fa5e4fdcc4c112d59b67", [94,95,96]),
        new("message_placement_after_delete","trigger","messages","cf1c8234b95001f8eaaf8db858a8ba9367db3ecb6302d337311ff2e1eae405ed", [94,95,96]),
        new("message_placement_after_insert","trigger","messages","a142291fb7fc4f2293d83d2c19d9b6b923ae310b0d52407fe209a47c4ec859ca", [94,95,96]),
        new("message_placement_after_update","trigger","messages","c70576090502ff6fc320a6033642c65b12599a96359cfbfcfda925d7b4729977", [94,95,96]),
        new("message_row_incarnations","table","message_row_incarnations","4b4b72f77c502823d16cd63210a8d3630f6c9807bee8cb693d44289bbda9dddc", [94,95,96]),
        new("messages","table","messages","5f7876193a2dbe544e5465ceaca4edc20a4a8ad939f8689a531b80c1e2c84ff4", [94,95,96]),
        new("messages_fts","table","messages_fts","ccdb80b7b0f5dca66a685a72c147e811db21a959cfe0e30b62b0b6f20045d28c", [94,95,96]),
        new("mime_parts","table","mime_parts","66d131acce54c41f17e7a439105987172c6a3895ed4fb1670aeb4a60a7ad934b", [94,95,96]),
        new("operation_queue","table","operation_queue","eb9745a81f8a03d938f1cb122dd0e9f459de3d1e32661df6b90fc473e00dc19e", [94,95,96]),
        new("operation_review_decisions","table","operation_review_decisions","64269f7854c34f7a43c12fe9a5b39111cbfb9cab269c44c1a84597cb6e80110c", [94,95,96]),
        new("operation_review_decisions_no_replace","trigger","operation_review_decisions","98f6eeab97736787d958c5253e3a6d7e0285a0064c0362ec2524979d9dfdd1dd", [94,95,96]),
        new("operation_review_decisions_no_update","trigger","operation_review_decisions","ab77fac46f3d0c1d36be78fc88ada768f1636ea4db0aa5954af6b08fa15f73ce", [94,95,96]),
        new("operation_review_decisions_queue_delete","trigger","operation_queue","25ec132521860141ee1f47009ff28b8c814a8b0e269a6e84438d5d50fbd1efb7", [94,95,96]),
        new("operation_review_generation_enter","trigger","operation_queue","0f92568874da46f4f51545ccd2e966728d60d72ecc11a8a9ee611f99de5a9183", [94,95,96]),
        new("operation_review_generation_insert","trigger","operation_queue","7adec3d419a4551987f2cfd0e616bdb81bfad221e27896b40dbab9ab8d63b845", [94,95,96]),
        new("operation_review_generation_monotonic","trigger","operation_queue","78cc974684bee52ae3b167a6318eb64221a8da5cae0897a69de3e32942f4a3a9", [94,95,96]),
        new("operation_review_provider_completion_hold","trigger","operation_queue","043cf5fe86c2e88ccc91fb96031b1a5ea848b11f9b3b4068505d65cd886a789b", [94,95,96]),
        new("operation_review_retry_admit","trigger","operation_queue","748446473d654f74200f111d3af9597804cc76a9d5688b4aefe9178b86f053c5", [94,95,96]),
        new("pop3_account_delete_lifecycle","trigger","accounts","f17820f3e6c92c11f25049315b769e0ed896f521654590e01e870a7af117b67c", [94,95,96]),
        new("pop3_account_id_replacement","trigger","accounts","3bb1e5640ec439429a0d1d416a3e8f81a902d7c9afce52b3f27b51863b965d94", [94,95,96]),
        new("pop3_account_insert_existing_anchor","trigger","accounts","f6ab77b2202b59a08adba89766f356f50a1c0328ee4b20aca489deba303c1989", [94,95,96]),
        new("pop3_account_insert_lifecycle","trigger","accounts","91b29482ccbe083887ef34cacefee3044975bb39ee06e10296720d460fe7fe0c", [94,95,96]),
        new("pop3_account_scope_anchors","table","pop3_account_scope_anchors","90f7f0bdafb14de445875d8fecb740b909586cdd707f622811c05b39fc9cfcfb", [94,95,96]),
        new("pop3_account_update_lifecycle","trigger","accounts","65ffed902b4b5eefa19230148ca2c137ef13119c1d7f7fadf68d84081d507581", [94,95,96]),
        new("pop3_anchor_insert_admission","trigger","pop3_account_scope_anchors","71dec9c9138c71511a96b77b8234aaa029d4eb8d3449c9e7a1fbd3bf955bfd54", [94,95,96]),
        new("pop3_anchor_no_delete","trigger","pop3_account_scope_anchors","c673d6967eb5bbc5f15b74b8073a17678352cee187238f4aef710943908cab4b", [94,95,96]),
        new("pop3_anchor_update_guard","trigger","pop3_account_scope_anchors","6b25b218326cf5caecbd3a24609baaa0ccae527ee0787efb16e43e29e9fc1db8", [94,95,96]),
        new("pop3_fetch_target_admission","trigger","provider_content_fetch_tickets","bb8481fe42f1899f89be938d8d8092bf0321c21e992fb212f9714aaf2e5d1e82", [94,95,96]),
        new("pop3_maildrop_scopes","table","pop3_maildrop_scopes","a58314be10948bcc4b673b99a1232a386c0f0ec6398c79ee0e86528bc5b71be6", [94,95,96]),
        new("pop3_publication_commit_admission","trigger","provider_content_publications","4d982c8e2853754fda23f7091c7a09064b827668a16d90d29b01664eccd25ae7", [94,95,96]),
        new("pop3_publication_latch_first_raw","trigger","provider_content_publications","18ea831139ee36341c01d46945e2b0e8523f65df38552602b6874347043aad05", [94,95,96]),
        new("pop3_publication_target_admission","trigger","provider_content_publications","80f30e1c435a8916e4d38ce99daad4f65507c7c3a1d71fdf7f2bdda59921ea29", [94,95,96]),
        new("pop3_raw_plan_matches_first","trigger","provider_content_publication_blobs","0d444fdae56bbefcd5f0a33b6f3406328438ab53928880a3de5fa8ded36c39c8", [94,95,96]),
        new("pop3_scope_advance_head","trigger","pop3_maildrop_scopes","7ae3eeec3fe568940f2b6a11c1b1c6b949da34b918696766d847f3dfba09adff", [94,95,96]),
        new("pop3_scope_insert_admission","trigger","pop3_maildrop_scopes","c1db4bfb519c9884f5f7f60b422c1631ca3c7c49edb611e36dcd0407fff1a049", [94,95,96]),
        new("pop3_scope_insert_collision","trigger","pop3_maildrop_scopes","e076a00b10750074edfc3d62fbdf99c89d000510743ff21a5a87ae48fa1487d5", [94,95,96]),
        new("pop3_scope_no_delete","trigger","pop3_maildrop_scopes","2d755804885977437008bc699fdb0ec54b9a96fbf67f2912ae8e04fb0c6b3263", [94,95,96]),
        new("pop3_scope_retirement_invalidates_fetch","trigger","pop3_maildrop_scopes","61b0fb2f78db61a7f69c07b085e2350991b786a37fe977509491468f01258697", [94,95,96]),
        new("pop3_scope_update_guard","trigger","pop3_maildrop_scopes","f24096b7cecb530de8799c30f96c9a987bfa182bc723eeb30054becb5e92482e", [94,95,96]),
        new("pop3_target_insert_admission","trigger","pop3_uidl_targets","3d5c0b84488161c913b5289e3199b17229fae1a68a460afc7b8fe4829984bc84", [94,95,96]),
        new("pop3_target_insert_collision","trigger","pop3_uidl_targets","0774b215b944f26f7508425c6a76a10c8ff7f448dc736bbf2bcdbc91c36f8fb2", [94,95,96]),
        new("pop3_target_message_deleted","trigger","messages","795032909f4d4ed9cbd58cbf931fba501a57a2df37d7f8b32fec14af8a81c107", [94,95,96]),
        new("pop3_target_message_identity_changed","trigger","messages","a3234cc6900241d411037444291c0c02e15c6b8249aee9f678fa5e2b161feadb", [94,95,96]),
        new("pop3_target_message_inserted","trigger","messages","a5e44855de9d070386071fa78e732150dbcf9915c3f19c01beb26ce61700b248", [94,95,96]),
        new("pop3_target_no_delete","trigger","pop3_uidl_targets","a885977f491aa82e2b29c93210c9f7246522a376eea9e5195d38b4b28dbd01f5", [94,95,96]),
        new("pop3_target_revoke_fetch","trigger","pop3_uidl_targets","08d274ed9b8ed5daf280ef8fb57bcf7e49736c060303fc0d848f3d624a58e35a", [94,95,96]),
        new("pop3_target_update_guard","trigger","pop3_uidl_targets","e75beac355689639adf350fff51eccc43f94e5d70aa499111caecf5fc17b8583", [94,95,96]),
        new("pop3_uidl_targets","table","pop3_uidl_targets","ed12719563fabda0402ee950d879df7c64424b35bf935df5ef4a824a828250d6", [94,95,96]),
        new("provider_content_attachments_delete","trigger","attachments","891eb3bbc795b64937663348f2833e6e43fa82b269a39ae44ce9997ab57dd945", [94,95,96]),
        new("provider_content_attachments_insert","trigger","attachments","16d2e1f5a67017f452ee81d408c754b6b164ee0b9b961f3c9d3b97a75692b879", [94,95,96]),
        new("provider_content_attachments_replacement_insert","trigger","attachments","3ce64c04c4a1dccda9f21f59bd443ce565a2c63a48b41e7ef684de1e7161d870", [94,95,96]),
        new("provider_content_attachments_replacement_update","trigger","attachments","3a2d186708ebc51dfeaa6b76c5415baa60e437a6f20da5781dda03ba69bef396", [94,95,96]),
        new("provider_content_attachments_update","trigger","attachments","cac3c0e8c190447abcc83a940dfa47f33a466f120cb96cffe4948dc911acf3f2", [94,95,96]),
        new("provider_content_blob_plan_admission","trigger","provider_content_publication_blobs","14de5ba2e635ff4d3bb9201b948a50c488cd4b3429587927c534a4e9f62cca40", [94,95,96]),
        new("provider_content_fetch_tickets","table","provider_content_fetch_tickets","23ba4737e8050d0913c2f48fd6926a1771294b03aa7ee57cd46e1ae6c11da93e", [94,95,96]),
        new("provider_content_list_evidence_immutable","trigger","provider_content_publications","9239090e9035783adb18f38e7cfe6251c9f25dea079b8715ab7929896592675b", [94,95,96]),
        new("provider_content_list_evidence_new_plan","trigger","provider_content_publications","e68ff92b09ec94fb1d6a71a2c3334ca6ec54b327a4c302c4d090e91c0ccb7361", [94,95,96]),
        new("provider_content_message_historical_lineage","trigger","messages","b334350605d912121e5aa74fc938ea86fe836a1d6a8644c7e2009df519b938af", [94,95,96]),
        new("provider_content_message_historical_lineage_update","trigger","messages","962b52ccdabda055dc7e3ced49fe2b55483dadd93c46db98806016ef28e09e02", [94,95,96]),
        new("provider_content_message_initial_projection","trigger","messages","eabc996614bab126c4d6976fbcbd62ee9c7caed691b32ca5dd7c4bc23339e54b", [94,95,96]),
        new("provider_content_message_invalidation","trigger","messages","50fcbf761498a43935b933b551d7eedc48cc92c96cf0ce503e5b8ea84aaa5228", [94,95,96]),
        new("provider_content_message_projection_assignment","trigger","messages","4c010877fd8c13b152a3afd59bd75eb84da4673790f10418b60d1ae893082b60", [94,95,96]),
        new("provider_content_mime_parts_delete","trigger","mime_parts","bfd7f32fd213a9923e5ed1b5eb08da8344b0d20b4d3f4e10d10a220ee6a2824f", [94,95,96]),
        new("provider_content_mime_parts_insert","trigger","mime_parts","e1899f8c23a73a92a306328308ea21fd52f034930a9e5ae370d836885847fc24", [94,95,96]),
        new("provider_content_mime_parts_replacement_insert","trigger","mime_parts","7508f673c539494be82a5e65eb10d0eb65153df196ea17a593bc33aa003a016e", [94,95,96]),
        new("provider_content_mime_parts_replacement_update","trigger","mime_parts","098d5cb1dc91a5997dca49f365838d3e214417e3ab765c32cae6305f0df11a64", [94,95,96]),
        new("provider_content_mime_parts_update","trigger","mime_parts","782b48172fe98d2cefc837036a6df0bd131de397273eba0fa7038337af7c9c79", [94,95,96]),
        new("provider_content_previous_attachments","table","provider_content_previous_attachments","79e2b4adc49f1701db5ec50e3fb7f35d996a3275f3132100ed9281689702981e", [94,95,96]),
        new("provider_content_previous_attachments_admission","trigger","provider_content_previous_attachments","44fbed740602bbe3854ccdf85155bb3d4f665fb55cbe24d15ff5875b145dfdaa", [94,95,96]),
        new("provider_content_previous_attachments_no_delete","trigger","provider_content_previous_attachments","e4ab47c8b9af601fb95b65d0d91127c5a70be6a68b1605a196277f4d9d7382c0", [94,95,96]),
        new("provider_content_previous_attachments_no_replace","trigger","provider_content_previous_attachments","eccec7f670036938e8ae6ee6befe376620e61364183ec3f710584e71eb6d71a4", [94,95,96]),
        new("provider_content_previous_attachments_no_update","trigger","provider_content_previous_attachments","25ed539e2493c76f3dbc48777f0d02ff8941068aacb9e24a571277f7524b6d9d", [94,95,96]),
        new("provider_content_previous_labels","table","provider_content_previous_labels","b8929b3689936637140f648d7a6077ec7c69a3d03c4322ba52d4338f3bad4bbd", [94,95,96]),
        new("provider_content_previous_labels_admission","trigger","provider_content_previous_labels","edb823b05315870317b6b1c38cacf57926857c3cc5c6b9a757dd05f2a4cad822", [94,95,96]),
        new("provider_content_previous_labels_no_delete","trigger","provider_content_previous_labels","e0a84ec25258314e475d4edc38bb4f1c2a379879c2ee4bd9b0ad6a08a50d302e", [94,95,96]),
        new("provider_content_previous_labels_no_replace","trigger","provider_content_previous_labels","4b7fd74b0530f758a92374f6e2ff3f58a1438f539ee758e702703fdb54db69d6", [94,95,96]),
        new("provider_content_previous_labels_no_update","trigger","provider_content_previous_labels","77b1fe3deb1527ed7fc76930c5acfb0067bd6f9e9f4dd382241f90091cd06720", [94,95,96]),
        new("provider_content_previous_message_admission","trigger","provider_content_previous_messages","531b4385034fa643788c3ae4779f08becc0e57043049a2d5af854a401c3373f3", [94,95,96]),
        new("provider_content_previous_messages","table","provider_content_previous_messages","0ac6101d6b8e226b855fa9e2c43dd0d428c800019053665371333a8029bc6e60", [94,95,96]),
        new("provider_content_previous_messages_no_delete","trigger","provider_content_previous_messages","5cdecdf0caae183669d9091c2cb29ea4e43b1d693c66f612f89000bbe6b9a693", [94,95,96]),
        new("provider_content_previous_messages_no_replace","trigger","provider_content_previous_messages","6cb7438412cdd90573bef941b10e4c7acc9d2f10f1b8754ec0aa5e5fb7798644", [94,95,96]),
        new("provider_content_previous_messages_no_update","trigger","provider_content_previous_messages","735b7ae988cc483346d38a209bf0aa385ee124008d52461555d63f96df6bb38b", [94,95,96]),
        new("provider_content_previous_parts","table","provider_content_previous_parts","5aca305ecce3eb43cbfa76fe88f1ca0eb28cc45e970cee78dab57e5200154115", [94,95,96]),
        new("provider_content_previous_parts_admission","trigger","provider_content_previous_parts","94d2feeee98b4afb7dbb583c57a43683a3e5d041c59c1e117ce55f5396211671", [94,95,96]),
        new("provider_content_previous_parts_no_delete","trigger","provider_content_previous_parts","77a82da97952c10740ff86712bca78aeec93167354b5f3b729730f3a5c0cddc5", [94,95,96]),
        new("provider_content_previous_parts_no_replace","trigger","provider_content_previous_parts","11ea8fe43bc20b93ed9483ab1b81b190dd6cb882ef9405dc5f90692e6b262af1", [94,95,96]),
        new("provider_content_previous_parts_no_update","trigger","provider_content_previous_parts","142bff901d15b3374477909af3bc7506c0daa8f57b279af44aecada3f54a8873", [94,95,96]),
        new("provider_content_publication_admission","trigger","provider_content_publications","b4a71f984843fee5b0945ad93b9c3c84e7b82105a5c7ddedfeeeb6b777c05d7b", [94,95,96]),
        new("provider_content_publication_blobs","table","provider_content_publication_blobs","7d1c9f3946ee0ed2ada6aa93a7717cb5181a62499d274933acc8d0d5b3555144", [94,95,96]),
        new("provider_content_publication_blobs_no_delete","trigger","provider_content_publication_blobs","2ea325bb2b0bef930a2234f696e86e797fb10bee11cbf8184745501a593d7468", [94,95,96]),
        new("provider_content_publication_blobs_no_replace","trigger","provider_content_publication_blobs","418763d04446aa263dd25748932f28e032ebe64533a8db90c81ac3bd38872f45", [94,95,96]),
        new("provider_content_publication_blobs_no_update","trigger","provider_content_publication_blobs","1da8794d6f220c4348790770c37bdd460a1bd594ebb45d9dc7a8c804f3217e27", [94,95,96]),
        new("provider_content_publication_commit_complete","trigger","provider_content_publications","d8f8e77b69398dfbc9a8aaa0e21a8714a72879ede3103fedb6cd68d5ff1152aa", [94,95,96]),
        new("provider_content_publication_diagnostics","trigger","provider_content_publications","8d5f635fd441be6c5363d5626b71b5daa9dadffc1e570c5e122c599fb34c4f73", [94,95,96]),
        new("provider_content_publication_no_delete","trigger","provider_content_publications","9dd79a6a6e039776d8b1c79178bd08572b01ba4ab75872e7b1d66f5bb397cb64", [94,95,96]),
        new("provider_content_publication_no_replace","trigger","provider_content_publications","6e68ef4a28e433777f16fc15ed1d2ccbaa7ff3d2dc59bfc435eddb1474cfc6e0", [94,95,96]),
        new("provider_content_publication_terminal_plan_complete","trigger","provider_content_publications","4f4f999152f3775bc683cc279e825254b75c7cc2ecaf6b319b8eae2a0203bf8d", [94,95,96]),
        new("provider_content_publication_transition","trigger","provider_content_publications","387ccf9eba19e184498a3f41520742509d184286b48b31e1352ab75116845150", [94,95,96]),
        new("provider_content_publications","table","provider_content_publications","912fae2b0d341cf00d66a92286078fc68b9869b770f1ee19d4330d30ac9798f2", [94,95,96]),
        new("provider_content_stop_operations","table","provider_content_stop_operations","b11c0e34a30f7b710561161fdee53debaf7996f56010605f30d4b607f189fb5d", [94,95,96]),
        new("provider_content_stop_ordinary_retirement_admissions","table","provider_content_stop_ordinary_retirement_admissions","83efd95886d77db5a42e39a739981e28fa9bf6d806550d75bd99fe23fe93221d", [94,95,96]),
        new("provider_content_stop_retired_operations","table","provider_content_stop_retired_operations","a723506670a0d8f90c010a918576985b7b06d3357aaf62f9f347841dd554a84f", [94,95,96]),
        new("provider_content_stop_retired_tokens","table","provider_content_stop_retired_tokens","5cfadf998623530f71a414b958161ba3e6609872cc9b710d5f8dce1689575382", [94,95,96]),
        new("provider_content_stop_retirement_admissions","table","provider_content_stop_retirement_admissions","c68accc704a7bbe925e1003967006e15a1bb4390478eb785e206b0de298767d1", [94,95,96]),
        new("provider_content_stop_tickets","table","provider_content_stop_tickets","c0b6260661c0273fec9c279dec28db46e1bedc213b3465076a0ea26f04763577", [94,95,96]),
        new("provider_fetch_accounts_delete","trigger","accounts","f6be8ba2c784ab1f61bb9d7d0b8d899012086f776aacb87b70b498bbbdcb70ea", [94,95,96]),
        new("provider_fetch_accounts_insert","trigger","accounts","a3fe41e6bbbaeaaee5873d59db51d851aa485b7a523c0670f97478b082765cd2", [94,95,96]),
        new("provider_fetch_accounts_update","trigger","accounts","ae9b40022e7b71e291c849cbd70d196680901c784743b3a52502a1c6577faa06", [94,95,96]),
        new("provider_fetch_attachments_delete","trigger","attachments","8be75d61cbe8bb6533e3f94deace581b0e8f91faa7cf21900f4747c0f65486ed", [94,95,96]),
        new("provider_fetch_attachments_insert","trigger","attachments","b4d34616fd7b398fef5218045b0e615144bd3f40da22cf9eb3bd83a80d56599f", [94,95,96]),
        new("provider_fetch_attachments_replacement_insert","trigger","attachments","1d44dabb93ca1bb5797d7f3c8b159fe4640114adb92c624bf5217312aecc958b", [94,95,96]),
        new("provider_fetch_attachments_replacement_update","trigger","attachments","c53f1bc508d91eb902388b72e2a7fe37dff7f68acb772074ab68fc6cfc113df6", [94,95,96]),
        new("provider_fetch_attachments_update","trigger","attachments","65926b2bbf5f2360db4a9de6439b34645619361b7d91b8b2de9b4965b1b0b6bb", [94,95,96]),
        new("provider_fetch_folders_delete","trigger","folders","a4704e7e3f4a9322222460e072b1f22869a4ece76c4e5299703097c1f00aab7c", [94,95,96]),
        new("provider_fetch_folders_insert","trigger","folders","4949c4624929f2678970519ecadb5bbbace737993af630afe9a8e32611f73f46", [94,95,96]),
        new("provider_fetch_folders_update","trigger","folders","1d54cc3296a6a922c7f3e07339ad40345d8051dc8520142d8bcebddf449e31a6", [94,95,96]),
        new("provider_fetch_immutable","trigger","provider_content_fetch_tickets","183f5f76c5086e8ed113cb888e92be4e108437e9d786954017572c345d897943", [94,95,96]),
        new("provider_fetch_incarnation_insert","trigger","provider_content_fetch_tickets","50ce3ab2b44f693f2f8b900ce90dbf83ed77b7984160bd162807e67bc4688d98", [94,95,96]),
        new("provider_fetch_incarnation_no_rebind","trigger","provider_content_fetch_tickets","0b1329d3173eac12ba50247fa275f3936d882c6803bb762db228c2846a1db143", [94,95,96]),
        new("provider_fetch_insert_identity","trigger","provider_content_fetch_tickets","eb3be02842831884aaf62300a6873f329863a53d6da85642579208811a8af87e", [94,95,96]),
        new("provider_fetch_labels_delete","trigger","labels","7a4e78cf51daf37277a749c096accfe05112c7aeae095cff06299099c63a6d2a", [94,95,96]),
        new("provider_fetch_labels_insert","trigger","labels","caa5142adeefc0d62fa1c3446e0441dfebb24ac2605320aa9f272aa9e2d8e2bc", [94,95,96]),
        new("provider_fetch_labels_replacement_insert","trigger","labels","9c7c9b394697ae7cde226ec4eced056f4e208344996a5e2b3ab2b6ea8c1df901", [94,95,96]),
        new("provider_fetch_labels_replacement_update","trigger","labels","ca38049a49977bf442cccf3ed231ab7993272ba65c59d50df70e1e0ffa2dbc23", [94,95,96]),
        new("provider_fetch_labels_update","trigger","labels","442bb67dd367482d812bb46dba4f80d82e3861c5233ca5f8da0acd0a667178a9", [94,95,96]),
        new("provider_fetch_message_labels_delete","trigger","message_labels","503549cfa3c6063333d6a4f7ca252a64f6fb3b1fe73bf01ed73b8fd4f95912cf", [94,95,96]),
        new("provider_fetch_message_labels_insert","trigger","message_labels","9776cb85404fd4cfed5cb8a2d96edc859d7e9ae40ec3eb0e1c7ec3be45ac6426", [94,95,96]),
        new("provider_fetch_message_labels_update","trigger","message_labels","7709f409686b9732615113902cba9aba65e30555d1d206bbca1c67cbecb81f0f", [94,95,96]),
        new("provider_fetch_messages_delete","trigger","messages","1dc9d488df7d067c9b09043bd1e2bdc380d0fc8e36503a34950674f2af092293", [94,95,96]),
        new("provider_fetch_messages_insert","trigger","messages","64e589fc7df90e1a4b96062bb8d474e899581142fdc1a6b5670fcda4c13137e7", [94,95,96]),
        new("provider_fetch_messages_update","trigger","messages","694763de7da49cedde9c943f46187a887e419dced2994d0fda08bd38772fb442", [94,95,96]),
        new("provider_fetch_mime_parts_delete","trigger","mime_parts","b4fe73e1508ae56186ad583d869da5bcc0a78846cfaebd14f37e2635d0c2ce6a", [94,95,96]),
        new("provider_fetch_mime_parts_insert","trigger","mime_parts","f8563dc9cfa394a12a0a1ee3747d0eecd0c5b45a63f4b6d90d5882ed1901d701", [94,95,96]),
        new("provider_fetch_mime_parts_replacement_insert","trigger","mime_parts","1d1ea1810024bad6f51a14de6f0a2b5da152f03709d0feb359969a0e577d347e", [94,95,96]),
        new("provider_fetch_mime_parts_replacement_update","trigger","mime_parts","5ae879738ddecd53ee72127c27d1692cf3180abea38e5ee08f92668cc8171edc", [94,95,96]),
        new("provider_fetch_mime_parts_update","trigger","mime_parts","b8c86997de3f9cc2dfae66af319b21f53485df1c560469430f05207723fda1cb", [94,95,96]),
        new("provider_fetch_operation_queue_delete","trigger","operation_queue","f8a4382573e7872f92e06f66544762eb941f6cd48eaa5edb9f65ffe7934fe8b4", [94,95,96]),
        new("provider_fetch_operation_queue_insert","trigger","operation_queue","715a01f42ff0f9c52533ef78d12f0948f1b2e9d29a5271f05d3dfe7f90e474b5", [94,95,96]),
        new("provider_fetch_operation_queue_replacement_insert","trigger","operation_queue","e7a8ee5544e2cf38f3afcc1d472996006bf7dc803bf659acaa7e66a2e0d213f4", [94,95,96]),
        new("provider_fetch_operation_queue_replacement_update","trigger","operation_queue","821b004ad0679af97ab52fa37a9764e2f44b4a25ba92440f314dc05b70736865", [94,95,96]),
        new("provider_fetch_operation_queue_update","trigger","operation_queue","665a525add98f668b80deabc837675d4c6b7cb5bb6ca317a761f6f1b815a9a4d", [94,95,96]),
        new("provider_fetch_preserve_evidence","trigger","provider_content_fetch_tickets","c9e1f3e16f6f6834849823aae4ab1902506fc887ab5a6287a81b60091c0db643", [94,95,96]),
        new("provider_fetch_provider_message_aliases_delete","trigger","provider_message_aliases","12631379c95ce80dd0c0cf1f4f69083f44daf4a07cf1467a152af53474440e8e", [94,95,96]),
        new("provider_fetch_provider_message_aliases_insert","trigger","provider_message_aliases","1c4b34990d50629fbbe13c2cf5cc7251b89b54d06eaea21cbd03bfd136a426d5", [94,95,96]),
        new("provider_fetch_provider_message_aliases_replacement_insert","trigger","provider_message_aliases","5334d4c56e4cbc0aafe95b193194128460eb4e13f38ce57d8695e64014e219c8", [94,95,96]),
        new("provider_fetch_provider_message_aliases_replacement_update","trigger","provider_message_aliases","7779bc3eb5bbd3b8b8dc5a9bc3eef6c46dff43038360cd10711d92a6e51a2359", [94,95,96]),
        new("provider_fetch_provider_message_aliases_update","trigger","provider_message_aliases","e531c3eb619bda40cb186b3a2aa5c25a5ff1aba4bacd8e029be57dd851086611", [94,95,96]),
        new("provider_fetch_provider_message_locations_delete","trigger","provider_message_locations","73a185d393384d65b4669e4b58e30e1d97fab1dfd3158a1cb9c3086c0d1b9d83", [94,95,96]),
        new("provider_fetch_provider_message_locations_insert","trigger","provider_message_locations","b374bab07247e22266d7f8c23090c8345c609c69577473ed8711c6c0d7c282df", [94,95,96]),
        new("provider_fetch_provider_message_locations_update","trigger","provider_message_locations","b9e9b3b413155153278517cb54c20a57cf9a3f8d78477a71c90b5b1ca4972bc4", [94,95,96]),
        new("provider_message_aliases","table","provider_message_aliases","6c041e442a540e620f8dd07158da40ced187f67275dda660ce18273103258029", [94,95,96]),
        new("provider_message_locations","table","provider_message_locations","aedeb1f6615294ae8e74765290cf4f96303ba62de07a5eff9bffa677f012c306", [94,95,96]),
        new("provider_stop_account_delete","trigger","accounts","a1d882edb4b90deccc0876d4b323134cae4f82cdca85f2ba4067bcb909a5fe9c", [94,95,96]),
        new("provider_stop_operation_insert","trigger","provider_content_stop_operations","c1497076b21cef536affdae9735f5521d7dea172b8444eb581010b0ff988cf58", [94,95,96]),
        new("provider_stop_operation_retirement_delete","trigger","provider_content_stop_operations","bc430bdffc655286faabaf3408ae4e260b6cd9cedf35f7db62ce4821ff57f428", [94,95,96]),
        new("provider_stop_operation_update","trigger","provider_content_stop_operations","39a40f30c68c92c99fd9fa4df5cfa83c77be2e98acb86f9db8007d1d0a6eb9eb", [94,95,96]),
        new("provider_stop_ordinary_retirement_admission_insert","trigger","provider_content_stop_ordinary_retirement_admissions","2088cd6cb4f322b59dfce6902bf720254fd6d04825a4532199ecd03958d4014c", [94,95,96]),
        new("provider_stop_ordinary_retirement_consume","trigger","provider_content_stop_ordinary_retirement_admissions","51f98b3e235716b16635ded66b219876de5df173e7bc81fd4ca56841d20902ba", [94,95,96]),
        new("provider_stop_removal_claim_fence","trigger","provider_content_stop_tickets","80c73b1ad416df6c76382c19e079f631c6b7e07611f62dba353a8da35db7014d", [94,95,96]),
        new("provider_stop_removal_ready_fence","trigger","provider_content_stop_operations","c4c7b582550d330ef16f28eec3381b35add2b7130081a992002990186cf29010", [94,95,96]),
        new("provider_stop_removal_roster_fence","trigger","provider_content_stop_operations","90e2e82c45904ee600f734ebb72a9308889bb60ad26028bdc0a4eaef219775e9", [94,95,96]),
        new("provider_stop_removal_ticket_insert_fence","trigger","provider_content_stop_tickets","53dc4174da86cefeb3b061233c3ef8055f0da4b54ee85243af0ce4c5a01d0c27", [94,95,96]),
        new("provider_stop_retired_account_delete","trigger","accounts","51e89caa2e568bcc2e3858c444b74427ccfe51840fc07579f8de30c7e355541b", [94,95,96]),
        new("provider_stop_retired_operation_id_insert","trigger","provider_content_stop_operations","7c5143acd2b613dfab9cd108287ba0f99284dd27e528af275bedd0a20f0cb28f", [94,95,96]),
        new("provider_stop_retired_operation_insert","trigger","provider_content_stop_retired_operations","47189cadedf56ac0e2bb65af657cba0f8207a3fc80daf2541ef6fc5274d50aae", [94,95,96]),
        new("provider_stop_retired_operation_no_delete","trigger","provider_content_stop_retired_operations","99de942361da7b5f3c6447111608eac2039975b51e45ae510842cd97a499f788", [94,95,96]),
        new("provider_stop_retired_operation_no_update","trigger","provider_content_stop_retired_operations","6a0b1eb1c4e693b746265517bf500eccc3b7bb2f501a8f6895085ffe7731b891", [94,95,96]),
        new("provider_stop_retired_ticket_token_insert","trigger","provider_content_stop_tickets","150b5864b2c1b377308faf06cb84da26752495aca1e2333814680568b293bd63", [94,95,96]),
        new("provider_stop_retired_token_insert","trigger","provider_content_stop_retired_tokens","82de5fe24e3dbc9b5e0c8690ed668889b77d7d25718d85755dcc1d417933fb43", [94,95,96]),
        new("provider_stop_retired_token_no_delete","trigger","provider_content_stop_retired_tokens","18ff6775b0a1418ad7060a08765a1b16e1df20dc4e0b3af7b34f9a5606276e26", [94,95,96]),
        new("provider_stop_retired_token_no_update","trigger","provider_content_stop_retired_tokens","9b6d06927cf31af32ac5c46301808e39c97fadc7cd021507e235d51dea88419c", [94,95,96]),
        new("provider_stop_retirement_admission_insert","trigger","provider_content_stop_retirement_admissions","dfcfa570d0186f452440a40ad3382bfae85e4c54ee74e23241f37f071714cde5", [94,95,96]),
        new("provider_stop_retirement_admission_no_update","trigger","provider_content_stop_retirement_admissions","6e9958287ee24a0439bb8d3fd79226d83ad22f1fba00d117ffba654820d06da7", [94,95,96]),
        new("provider_stop_ticket_insert","trigger","provider_content_stop_tickets","b08044e6872264a36e76180f6511cd676ba507c31f5a81895208b69d61c0f906", [94,95,96]),
        new("provider_stop_ticket_retirement_delete","trigger","provider_content_stop_tickets","8a05d80e57bd2c97f8d4fe28bf9fddf02155f553e6f426bc03c32724b7b3d65d", [94,95,96]),
        new("provider_stop_ticket_update","trigger","provider_content_stop_tickets","aa9482f1ad869c418435e697b83c49cacf0c430b680cac4fd22daea62a6de99b", [94,95,96]),
        new("queue_creation_identity_no_rebind","trigger","operation_queue","e10210319af4fcf057868da795a3a6c59b2622102c5d2b50f57cd73ed6901a0d", [94,95,96]),
        new("queue_retained_id_insert_guard","trigger","operation_queue","369de546792fdd61fb0b634625ee3e4bd4445652948d582a8a582b3dc29e146e", [94,95,96]),
        new("queue_retained_id_update_guard","trigger","operation_queue","c1c63b94e701ddc4dd557a3a59d607035a00300462f8573baad0a5c371d98239", [94,95,96]),
        new("queue_rowid_update_guard","trigger","operation_queue","0bba1d36285ae37bea467ca73e9d29b6c1f79751eb2bc1d177baf8bba23ea05d", [94,95,96]),
        new("queue_scheduled_instance_canonical_insert","trigger","queue_scheduled_row_instances","c3a1ce2e7cf94f13231ea2e6b1f01e0f3b53a6640e18c1e89886107c4874983d", [94,95,96]),
        new("queue_scheduled_instance_delete_guard","trigger","queue_scheduled_row_instances","48dc2b29373b76a868af322a50ebe8f145e11598be9b03ae843a7edc419bf05c", [94,95,96]),
        new("queue_scheduled_instance_insert_guard","trigger","queue_scheduled_row_instances","145debd41d4f643b9bb589cee048a0666ed43cef1ab5f010f35dd52af75befdb", [94,95,96]),
        new("queue_scheduled_instance_issue","trigger","operation_queue","095e4f6d99486703890c0f8a74e7f530deca4d7bbfa431ffc1feb29d75b4d5c9", [94,95,96]),
        new("queue_scheduled_instance_no_reuse","trigger","operation_queue","2e67fecbb47e26ff8be21ff4569006fe4fdd9ba0fedfb9d8a21228035fdc9355", [94,95,96]),
        new("queue_scheduled_instance_update_guard","trigger","queue_scheduled_row_instances","b531265c25ba34e4180acf6e2807cbaf8cd18cd98fa9f5abc65cc59f7e2efa87", [94,95,96]),
        new("queue_scheduled_instance_valid_id","trigger","operation_queue","c14d19269a005663c5085221673d230934d5e9b97404e1fc70b5af6e3c389dd8", [94,95,96]),
        new("queue_scheduled_row_instances","table","queue_scheduled_row_instances","5db52dee6addf1cd6d45bc341cc632cc9dd34e13f8a05e0d2caee71739ffd581", [94,95,96]),
        new("restored_account_account_delete","trigger","accounts","58be44c7c78f8e97dfb80e8d160f587a5aab586bbdd723923c34dcd851176cb5", [94,95,96]),
        new("restored_account_account_insert","trigger","accounts","31d4ef97e9693747901458952e8317e37f9b8e658057afd9a0a7a9addc3ed574", [94,95,96]),
        new("restored_account_account_update","trigger","accounts","34a54e0f9cfe7c3e14e11aba011986d03e0365f51ae14eaf3ac1454600ce1392", [94,95,96]),
        new("restored_account_queue_delete","trigger","operation_queue","02340e6e135dbd2fa873f902dc9d1eec97d32012c058e86b845b76593d9fd06d", [94,95,96]),
        new("restored_account_queue_insert","trigger","operation_queue","104276774ec88dd2be2cb141d67586d1e02ae860dda24791af5347ecf26c0f8f", [94,95,96]),
        new("restored_account_queue_update","trigger","operation_queue","34d436e8db4cd1f8448792df3bface0b00c4317f7fcdeeebb94ad1fbe95b397f", [94,95,96]),
        new("restored_account_reservation_admit","trigger","restored_account_reservations","e782fc384d138380f2e6a79d4223f34e5904bc68b1bbc682cb81e6b0abadf50b", [94,95,96]),
        new("restored_account_reservation_no_delete","trigger","restored_account_reservations","a18e3a79a7b0281b90b9a8ec2636ad7652230287f30d3154dac686338b7ec01a", [94,95,96]),
        new("restored_account_reservation_no_replace","trigger","restored_account_reservations","a7599dacf9916c44ed44a1af4014746887031e89d6256c18198efff5d275202c", [94,95,96]),
        new("restored_account_reservation_no_update","trigger","restored_account_reservations","453d10349b8fbb8bf14fc2ff00c1b41fd8e3c4c2d0e764965208966760f0774b", [94,95,96]),
        new("restored_account_reservations","table","restored_account_reservations","b5d5412ef86d6be0d352c94b4292ee1e75551770f8924202021dc11e1d08f47b", [94,95,96]),
        new("rule_original_capture_guard_insert","trigger","rule_original_preview_captures","7cfd899ac7722d6c3b8ae61cc06d2ea1348d3344d28ba3677ff428f5af5e7aac", [95,96]),
        new("rule_original_capture_guard_legacy_insert","trigger","rule_original_executions","a9a509a1b7408e165dfcebe2216aeecce316d047e190d72a70d92103e707f556", [95,96]),
        new("rule_original_capture_head_insert","trigger","rule_original_preview_captures","c96868b92241168fa57be805909cc422d57c2e96a11e80668e5f1327c474c56b", [95,96]),
        new("rule_original_capture_head_terminal","trigger","rule_original_preview_captures","650dda1a50a0e35ad8c9faa371a59d9bca6a37df589ab62acfa925ae99028f49", [95,96]),
        new("rule_original_capture_immutable","trigger","rule_original_preview_captures","987e59531b67d7ae4b3a3f6e2032cf7f869a76f21a58f2c988a98b7795253592", [95,96]),
        new("rule_original_capture_no_delete","trigger","rule_original_preview_captures","f441be79ed62dc53eca9cecdda33c2a4960b34fb3dff7e902883ed1348a3e745", [95,96]),
        new("rule_original_execution_capacity","trigger","rule_original_executions","910b0ac2503f75819ecb11f9cdd49f787bcbe8135092b52231914f921efbc8d3", [94,95,96]),
        new("rule_original_execution_head_insert","trigger","rule_original_executions","b9b3b47a2100b4f5997bb4d01779f6494bcdbfe120528fdb7f77379c117f3fac", [94,95,96]),
        new("rule_original_execution_head_terminal","trigger","rule_original_executions","c246f135257560f3353ad7e155de29184b75f641f2bdd0abcec64d6316d10992", [94,95,96]),
        new("rule_original_execution_immutable","trigger","rule_original_executions","fcd985de8214cf88a5c4d9388355bc2fa708d91ffa3251e370345f3d9c7de165", [94,95,96]),
        new("rule_original_execution_no_delete","trigger","rule_original_executions","29f93a044a6f9c9c737b8533d35c6b50858af4b25d22428921fd15ff3a84d214", [94,95,96]),
        new("rule_original_execution_no_replace","trigger","rule_original_executions","f9e475af027e225f7b936f87ff2ba98356c543770434105297955af566ebafa2", [94,95,96]),
        new("rule_original_executions","table","rule_original_executions","5b70fa730ccc092a49b2371f9c2989b203ce6bc3836ac9f780dd14621d2365d7", [94,95,96]),
        new("rule_original_journal_identity","table","rule_original_journal_identity","2dd3a1732c52c428e2e553a503af3fbeb7897b59d471bd88317c62e45fcbc019", [94,95,96]),
        new("rule_original_preview_captures","table","rule_original_preview_captures","7e29d615a482f6fd164a662a9b064bf0309baf85417e187f5b5bdce4e240817c", [95,96]),
        new("rule_original_undo_guard_capture","trigger","rule_original_preview_captures","2913e02fcdb0fcf26cd82ad8b1e1595585ce3e443335b933c03a8c692e3d7c07", [96]),
        new("rule_original_undo_guard_legacy","trigger","rule_original_executions","ea2b9e925c4c96ae4d0629de4cc2ac3c32d349d0e75cdfef2dd018e69446a0a0", [96]),
        new("rule_original_undo_head_insert","trigger","rule_original_undos","9e653c6d4869b81635983f1880db477012416623766eebc6a256b2587f6e3035", [96]),
        new("rule_original_undo_head_terminal","trigger","rule_original_undos","c34614887233098c69d828e6907721fe0cc0d15edd53c5a749c6ca5cb5ca719e", [96]),
        new("rule_original_undo_immutable","trigger","rule_original_undos","689b5d153757d98ebb334c0ff09cbedc4ed62dd9d3f1ee92ccfa753eced1e9bf", [96]),
        new("rule_original_undo_insert_guard","trigger","rule_original_undos","6a83ee92d2d615d4f3bfb97ffeca0009f859815cee34a1b0c360e3a449d8a513", [96]),
        new("rule_original_undo_no_delete","trigger","rule_original_undos","ba5db74e3751743fb128811936f5c528897280c94cd7375a8341a7ca97a81ddd", [96]),
        new("rule_original_undo_source_fence","index","rule_original_undos","47ac4317d213c873f437527ec4814f96db5b405330cb7b2f5df5da021b97bca0", [96]),
        new("rule_original_undos","table","rule_original_undos","c8340bec0df5207f9c1d9fc43c3f86c83a59533068e762be19f0bebb12079c84", [96]),
        new("scheduled_send_original_available_immutable","trigger","operation_queue","fd8f7dd6dce68a2e7573e98bad61b64a87569c76a871ffa320e4affee71666a3", [94,95,96]),
        new("schema_migrations","table","schema_migrations","0a985ea7a3033bba7300049158ff1d754aa4d1c39b453d26dda8cf232c4e28a6", [94,95,96]),
        new("selected_message_mime_list_evidence","view","selected_message_mime_list_evidence","7b55809b6f0bb3e51fcc876a1fc50628baef71a5a794385af59f5c5e19a61394", [94,95,96]),
        new("sqlite_sequence","table","sqlite_sequence","e84c91225cf4dc73472a4659ccd137a3464134148ee271e14fd31c82475efe59", [94,95,96]),
        new("sync_checkpoints","table","sync_checkpoints","00aada623bc632c169e5ae952ef2ba9cae0e90bb8ed3b841be2a21a8dbe493b5", [94,95,96]),
        new("threads","table","threads","eb972b1145448016edd590948d1d1c70c24837ae035b16c1d233f51dabf77542", [94,95,96]),
        new("thunderbird_activated_supersession_admit","trigger","local_import_thunderbird_activated_supersessions","92e8b9c3707754202280dae8f9c41293eea66295d32550647b7a038e6e1398aa", [94,95,96]),
        new("thunderbird_activated_supersession_no_delete","trigger","local_import_thunderbird_activated_supersessions","04e2c08c0e74c36f7151bee056c0dc147872ea334077382b1e6960ef8a742fc5", [94,95,96]),
        new("thunderbird_activated_supersession_no_replace","trigger","local_import_thunderbird_activated_supersessions","19da9423fdd746effdf2a38a1e7b99dad80829e9c9adc6b3a51d61099c068afe", [94,95,96]),
        new("thunderbird_activated_supersession_no_update","trigger","local_import_thunderbird_activated_supersessions","8975f560740c1fe94d70f66db715e045ffb7d302174615f960b77a154d7a9812", [94,95,96]),
        new("thunderbird_predecessor_nomination_admit","trigger","local_import_thunderbird_predecessor_nominations","83e4e4c114cbdd4247a2fbd8e92008489185cea8340510580612fd7bdf5d966a", [94,95,96]),
        new("thunderbird_predecessor_nomination_no_delete","trigger","local_import_thunderbird_predecessor_nominations","4d461d50f18fb402705c21e3d3e9a7bbd6075738ed4a95a4b07793b3f461bb9e", [94,95,96]),
        new("thunderbird_predecessor_nomination_no_replace","trigger","local_import_thunderbird_predecessor_nominations","f20ea77bd3c4ed90c295cf831579ba39b2300fb657b99a53bf2eae040fc6c6f8", [94,95,96]),
        new("thunderbird_predecessor_nomination_no_update","trigger","local_import_thunderbird_predecessor_nominations","162a527a4cb0bb848398f3176f471a14b328c0dce04d1ed7fd90e22053169fe0", [94,95,96]),
        new("ux_accounts_incarnation","index","accounts","ec6a944732ec87350e4bead001eff3b14ff46c738e861a67155d861a5b437efb", [94,95,96]),
        new("ux_provider_stop_unconfirmed_token","index","provider_content_stop_tickets","fd1e9b15226a63dc491de551baa70df4798bac675db0e8e4ae5f575e6cd940e2", [94,95,96]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlTables =
    [
        new("account_removal_generations", true, false, "d30f835383dd40ecf4d16f9f9d3ece076a66a44ab178624367e8326c3892312a", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("account_removal_intents", true, false, "de688707afd143bc982a00727306fd550bb8786b62023a4e6d633933db513d17", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("mode","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("stage","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_sealed","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("updated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("personal_info_deleted_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("deleted_contact_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("deleted_calendar_event_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("account_removal_photo_pointer_entries", false, false, "eb97e3677165d54d841c082385b52b0d684b8ebd6e5987b2711db6f8c155a664", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"account_removal_photo_pointer_preimages"),
            new("contact_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("raw_photo_uri","text",0,(ProfileLogicalSqlReferenceKind)12,null),
        ]),
        new("account_removal_photo_pointer_preimages", false, false, "0c114e8e736f1f2d4cc73447b140bbcfb923ab52ee558f05e549ffdf68c2747c", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"account_removal_intents"),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("mode","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("contact_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("pointer_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("pointer_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("recorded_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("account_removal_pop_outcomes", false, false, "bf4f5384ebfae08ebb4ccfd409688a50cff2dec5172d073b8397fa631dd12c9e", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"account_removal_pop_preimages"),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("after_enabled","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("after_anchor_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("after_anchor_live","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("after_anchor_head","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("observed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("account_removal_pop_preimages", false, false, "7cb1bd8f742ad693d38ad23a764262735ee1de6d79ef40178b6ce2c1b6c2b5ad", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"account_removal_intents"),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("mode","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("before_enabled","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("before_anchor_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("before_anchor_live","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("before_anchor_head","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("recorded_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("accounts", true, false, "ad0d91adec97c1d4f8e22299099a610393636d61e21152ec52609f1d8d9ea2c3", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_enabled","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("agent_audit_events", true, false, "dd8ef1a74d746b21fd27100f812b677dabe6969da62aa2bfcfd7ebcc79208aaf", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("timestamp_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("client_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("client_display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("surface","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("action","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("outcome","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("detail","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("attachment_memory_cohort", false, true, "f54c15752c124ad6fb93283969de2198c3949109490c04f69f4d9d170e465fb6", 94,
        [
            new("singleton","integer",1,(ProfileLogicalSqlReferenceKind)0,null),
            new("token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("attachment_row_incarnations", false, false, "d701c51bf4e7723516cbd8520d1f3114ae414d603beefb6f17e6785f77e7337e", 94,
        [
            new("attachment_id","text",1,(ProfileLogicalSqlReferenceKind)5,"attachments"),
            new("incarnation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("attachments", true, false, "4ad06df74dcdf5e9b3f5081f773606a4a7cfe99082e07c2cfa1443a67593f33d", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)5,"messages"),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("size_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("mime_metadata_known","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("content_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("attachments_fts", true, true, "4f26ac714e722d24eed5a834627f86f173b45b3d9dfca52bdea1e400d78a8e75", 94,
        [
            new("attachment_id","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("file_name","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("content_type","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("message_subject","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("sender","",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("calendar_event_versions", true, false, "59bca1ea081c8e306ae46bec9f2a95953e7e9123d6899ea1f21659a2cdec1028", 94,
        [
            new("event_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("incarnation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("calendar_events", true, false, "b6e9a891cba1707a53c8bf577686abbf5133f2e1553d84bf3840f9ce5639fe17", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("external_uid","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("summary","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("starts_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("ends_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("location","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("organizer_email","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("attendee_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("recurrence_rule","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("reminder_minutes_before","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("time_zone_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("availability_status","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("recurrence_parent_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("recurrence_original_starts_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("recurrence_exception_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("reminder_offsets_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("source_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("temporal_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("cleaning_search_candidates", true, true, "ced02a1b8d7398cc058a2d06bc1b5e0e9c4cb6edf6cd0607417350be7fbc9529", 94,
        [
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages"),
            new("generated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("contacts", true, false, "aa7389c5d44ff2bbabacebb030150c7e62cfcbae291167a7249e83205deaa3f3", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("email_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("organization","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("notes","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_favorite","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("external_uid","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("photo_uri","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("source_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_witness_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_witness_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_witness_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_witness_issuer","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_witness_subject","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_witness_resource_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("deferred_blob_deletion_candidates", true, false, "cc106587e9be6cda77e36d326627ea7f2e6c4aeb0136fb1f79bb7d2560b17a21", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("reason","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("reference_kind","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("reference_id","text",3,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("observed_plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("observed_content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("observed_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("captured_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("draft_preparation_cancellations", false, false, "3a835864bebbb700dfcb8a83099d315b9733498c6ad670f00bd0f901dfb707b9", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("serialized_payload_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("drafts_provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("attachment_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("created_at","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("available_at","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("cancelled_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_binding_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("creation_identity_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("draft_publication_blobs", false, false, "bda3ab8c887781e9e82451007800e01b0376aa08474286cfe0c8707daad8eb32", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("draft_publications", false, false, "355e470e4c45f5d12a4358547134c6303aa32199d0ec031205f5d9bfff86c813", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("serialized_payload_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_is_enabled","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("drafts_provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("created_at","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("available_at","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("attachment_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("prepared_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_current","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("hold_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_binding_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("creation_identity_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("folders", true, false, "efcf4b5667495368453502e14eb5e96073ce2702e2213172bf7dc976fdb39015", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("total_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("unread_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("generic_blob_capture_attempts", false, false, "1984cc103884bcb93ecf1d4f54cb195b534e20dbe83d792ff05dcc7cab6f0205", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("capture_policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("attempt_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("claimed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("generic_blob_publication_plans", false, false, "349e5e59b36928b5ddbd90f91b6e0993a677f6917e0d7613bb83ad1cc8a3f1d2", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("plaintext_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("sealed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("generic_blob_publication_witnesses", false, false, "a3e47c34e0a9d181c5f0307fa2f1e9f9eba71fb1bafa029c1c0ba21a2a90022d", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("witness_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("storage_binding_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("native_object_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("observed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("generic_blob_publications", false, false, "cfc0294c5572e196e154a20bad05c6ab3f7f42b4da29a9214be8674daee843bf", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("spool_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("final_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("maximum_plaintext_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("prepared_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("hold_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("capture_policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("generic_blob_retirement_observations", false, false, "f806d1b9b38782951652b149473f29dbbba6f9214c1b2fc969486240ad91c0b7", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("reason","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("reference_kind","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("reference_id","text",3,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("observed_plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("observed_content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("observed_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("captured_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("generic_blob_target_admissions", false, false, "fc4db92ee4f7983c9a70fdc09045e968804cf699eefaaf3fa93becc69152bb83", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("admitted_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_current","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("gmail_category_observations", false, false, "bbdeaa5d5121f6debc861e53d702b0260b98697c894a7c062ee1f587cd1c66a3", 94,
        [
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages"),
            new("format_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_row_incarnation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("requested_provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("response_provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("mailbox_email_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("credential_secret_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("principal_issuer","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("principal_subject","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("history_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("observation_state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("category_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("graph_contact_folder_checkpoints", true, false, "cddcf4e90c516aae3b1198197685e87a1176c26ea8d2ecd18d6730cc8f6fbc2c", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("account_incarnation_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("tenant_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("user_object_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("issuer","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("scope_kind","text",3,(ProfileLogicalSqlReferenceKind)4,null),
            new("scope_folder_id","text",4,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_kind","text",5,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",6,(ProfileLogicalSqlReferenceKind)4,null),
            new("inventory_run_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("issuance_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("generation","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("terminal_delta_link","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("completed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("graph_contact_folder_issuances", false, false, "23aa3cdd33b116b93cf2021c75c7b36ed6d3ce1f48eef9b62be68e186aae3628", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("account_incarnation_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",3,(ProfileLogicalSqlReferenceKind)4,null),
            new("generation","integer",4,(ProfileLogicalSqlReferenceKind)0,null),
            new("inventory_run_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("issuance_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("terminal_link_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("graph_contact_link_claims", true, false, "d877b7bca5aef4f462cbf2844f1b90eb6c16266738a50ae7c70b40b57d2b7d59", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("account_incarnation_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("tenant_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("user_object_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_kind","text",3,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",4,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_contact_id","text",5,(ProfileLogicalSqlReferenceKind)4,null),
            new("contact_id","text",0,(ProfileLogicalSqlReferenceKind)5,"contacts"),
            new("reported_parent_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("identities", true, false, "5f95ac1c5cebeb4e101f6c0f472d7733debdba471c9bdac0909f123062ba6810", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("email_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("signature_html","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("imap_destination_scan_admissions", false, false, "7534644ec4aa98cd56f414441ed18f867def4fdabac0e897ad1b639051635066", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"imap_destination_scan_intents"),
            new("message_id","text",2,(ProfileLogicalSqlReferenceKind)5,"imap_destination_scan_intents"),
            new("intent_scan_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("admitted_writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("scan_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("high_water_exclusive","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("scanned_through_uid","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("started_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("imap_destination_scan_intents", false, false, "36463cc05521e4a8f7529e94b6418319a348ea16601bb343e562130787a69b0b", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("pending_operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("source_folder_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("source_uid","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("source_uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("destination_folder_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("scan_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("issued_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("imap_destination_scan_page_decisions", false, false, "b3549c3f7b9b474cbf263086fcf06b1558916e4484266dcbdbde64b866d309eb", 94,
        [
            new("scan_generation","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("through_uid","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
            new("observed_uid","integer",3,(ProfileLogicalSqlReferenceKind)0,null),
            new("incoming_summary_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("candidate_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("imap_destination_scan_pages", false, false, "130b25cc07eb9b673ca5a89ff96e45d1fd985988bcc30ca52240312bbde46570", 94,
        [
            new("scan_generation","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("after_uid","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("through_uid","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
            new("requested_uid_span","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("observed_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("applied_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("not_applied_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("committed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("labels", true, false, "e9761c2ec43d53b778a6cff1149a8c1880b8e4b9a0bc80d05b588ebc7ba86f3b", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("color","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
        ]),
        new("local_import_active_thunderbird_runs", true, false, "815c73cc48f5c48ba34df70c20368f7f3fdcf51e3d80c3172c854771992cb737", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("run_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)5,"local_import_source_runs"),
            new("is_active","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("local_import_blob_cleanup_requests", true, false, "53c2a21c4347f20fcd441494b924dc0ee9aa26ed0e9d0c9c39b65b6bc7629707", 94,
        [
            new("creation_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("requested_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("reason","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_blob_publications", true, false, "5db171354aedac59561938c7001032d8412828371a32cf7fda60823b2d81e3fb", 94,
        [
            new("creation_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_contact_creations", true, false, "6283b8410781b166c27b8ef011585594e43a18a73ce71435a2b6ce24d9b05436", 94,
        [
            new("contact_id","text",1,(ProfileLogicalSqlReferenceKind)5,"contacts"),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("run_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_pristine","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("local_import_emlx_message_links", true, false, "7972f398a0b13e7f7e03bd7f074b4d6862df0408c33b2b8cf504aa0e82cb3672", 94,
        [
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_emlx_source_observations"),
            new("source_id","text",2,(ProfileLogicalSqlReferenceKind)5,"local_import_emlx_source_observations"),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("mime_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("linked_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_emlx_source_observations", true, false, "fea0aaf8dba3e37e89e3ac8f896d35ca7fd242720167eb8b96f5523a9d322a0f", 94,
        [
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("source_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("target_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("destination_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("private_absolute_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("maximum_mime_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_trailer_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_mime_depth","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("maximum_entities","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("maximum_decoded_attachment_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_aggregate_decoded_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_projected_text_characters","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("envelope_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("mime_offset","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("mime_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("trailer_offset","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("trailer_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("container_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("envelope_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("mime_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("trailer_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("container_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("observed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_legacy_aliases", true, false, "d1345fda62291214a18a952f77a6bb6e17c896f1f74cfb2edbcc461e78ac2800", 94,
        [
            new("item_kind","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("canonical_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("legacy_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("migrated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("last_verified_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_message_creations", true, false, "b176a63fda50e7bf78718c280001cc7baeb4e2886cc089786eb436ed159e8a11", 94,
        [
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages"),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("raw_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("is_pristine","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("local_import_owned_items", true, false, "7bea8f407d5b3e2a4959c0ac7c596a0e3400f39e0233d2e05301244aee1189de", 94,
        [
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("item_kind","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("local_id","text",3,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("recorded_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("updated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("rule_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("rule_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("contact_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_source_files", true, false, "1d9e25d0de76aaf2221aefa421efedc9ae39ad580d9f2aeef6472663517f577c", 94,
        [
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_source_runs"),
            new("source_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("private_absolute_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("destination_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("registered_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_source_observations", true, false, "f82ea335684edf5d4f83b06f4f08e09e70c7e3cf160ef5c09a920c48995652a2", 94,
        [
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_source_files"),
            new("source_id","text",2,(ProfileLogicalSqlReferenceKind)5,"local_import_source_files"),
            new("kind","integer",3,(ProfileLogicalSqlReferenceKind)0,null),
            new("source_offset","integer",4,(ProfileLogicalSqlReferenceKind)0,null),
            new("encoded_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("wire_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("mime_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("detail_code","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_source_runs", true, false, "530da460917974d98117c6af288e9221089ca2b29eebefe33a60f8889ab759a8", 94,
        [
            new("run_fingerprint","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("target_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("reader_policy","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("maximum_raw_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_mime_depth","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("maximum_entities","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("maximum_decoded_attachment_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_aggregate_decoded_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_projected_text_characters","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("maximum_encoded_record_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_envelope_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("maximum_header_lookahead_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("local_import_thunderbird_activated_supersessions", false, false, "5fe2e5104bd7f8ad09f6799146bf7d64d672a6c40dc54af93a620284a956e061", 94,
        [
            new("successor_run","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_thunderbird_predecessor_nominations"),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"local_import_thunderbird_predecessor_nominations"),
            new("predecessor_run","text",0,(ProfileLogicalSqlReferenceKind)5,"local_import_thunderbird_predecessor_nominations"),
        ]),
        new("local_import_thunderbird_predecessor_nominations", false, false, "7f3a3750b7f38a695363382bb62fd750cbb2341edb4e117675ba2781f9008793", 94,
        [
            new("successor_run","text",1,(ProfileLogicalSqlReferenceKind)5,"local_import_source_runs"),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("predecessor_run","text",0,(ProfileLogicalSqlReferenceKind)5,"local_import_source_runs"),
        ]),
        new("message_folder_placements", false, false, "26ca158a51b16b2b85ceb72610d49272e0d98aebfea1f37244c29ff2d6560642", 94,
        [
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("message_labels", true, false, "f804e549552c3d9b56f01e87d75560bcaae708ee1b7b9c5a39adae81c8d4d145", 94,
        [
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages"),
            new("label_id","text",2,(ProfileLogicalSqlReferenceKind)5,"labels"),
        ]),
        new("message_mime_list_evidence", false, false, "f1a8ce29f67319d7ac4280d4227f3765cece9fea01c9ee6a23de0697a530ac13", 94,
        [
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)5,"messages"),
            new("observed_list_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("source","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("local_import_creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("local_import_raw_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("message_row_incarnations", false, false, "4b4b72f77c502823d16cd63210a8d3630f6c9807bee8cb693d44289bbda9dddc", 94,
        [
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("incarnation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("messages", true, false, "5f7876193a2dbe544e5465ceaca4edc20a4a8ad939f8689a531b80c1e2c84ff4", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)5,"folders"),
            new("thread_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("from_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("to_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("cc_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("subject","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("body_preview","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("date_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_read","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("is_flagged","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("has_attachments","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("raw_mime_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("plain_text_body","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("html_body","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_body_truncated","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("bcc_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("has_known_date","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("content_projection_status","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("content_diagnostic_codes_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("messages_fts", true, true, "ccdb80b7b0f5dca66a685a72c147e811db21a959cfe0e30b62b0b6f20045d28c", 94,
        [
            new("message_id","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("subject","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("sender","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("recipients","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("body_preview","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("attachment_names","",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("mime_parts", true, false, "66d131acce54c41f17e7a439105987172c6a3895ed4fb1670aeb4a60a7ad934b", 94,
        [
            new("id","integer",1,(ProfileLogicalSqlReferenceKind)0,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)5,"messages"),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("size_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
        ]),
        new("operation_queue", true, false, "eb9745a81f8a03d938f1cb122dd0e9f459de3d1e32661df6b90fc473e00dc19e", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("payload","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("attempt_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("last_attempt_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("last_error","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("status","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("available_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("lease_owner","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("lease_expires_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("undo_presentation_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("review_generation","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("original_available_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_principal_issuer","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_principal_subject","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_principal_tenant_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_imap_writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_imap_authority_digest","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("undo_window_seconds","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("operation_review_decisions", false, false, "64269f7854c34f7a43c12fe9a5b39111cbfb9cab269c44c1a84597cb6e80110c", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)5,"operation_queue"),
            new("review_generation","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("operation_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("decision","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("decided_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("observed_last_attempt_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("pop3_account_scope_anchors", true, false, "90f7f0bdafb14de445875d8fecb740b909586cdd707f622811c05b39fc9cfcfb", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("lifecycle_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("is_live","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("latest_scope_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("pop3_maildrop_scopes", true, false, "a58314be10948bcc4b673b99a1232a386c0f0ec6398c79ee0e86528bc5b71be6", 94,
        [
            new("scope_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_lifecycle_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("predecessor_scope_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("host","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("port","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("security","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("auth_kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("principal","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("enrolled_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("retired_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("retirement_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("pop3_uidl_targets", true, false, "ed12719563fabda0402ee950d879df7c64424b35bf935df5ef4a824a828250d6", 94,
        [
            new("message_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("scope_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_lifecycle_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("uidl","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("initial_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("reserved_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_message_current","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("first_publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("first_raw_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("first_raw_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("provider_content_fetch_tickets", true, false, "23ba4737e8050d0913c2f48fd6926a1771294b03aa7ee57cd46e1ae6c11da93e", 94,
        [
            new("token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("route","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("imap_mailbox_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("imap_uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_current","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("is_cancelled","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_content_previous_attachments", true, false, "79e2b4adc49f1701db5ec50e3fb7f35d996a3275f3132100ed9281689702981e", 94,
        [
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("size_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_hash","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("mime_metadata_known","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("content_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_content_previous_labels", true, false, "b8929b3689936637140f648d7a6077ec7c69a3d03c4322ba52d4338f3bad4bbd", 94,
        [
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("label_id","text",3,(ProfileLogicalSqlReferenceKind)4,null),
            new("label_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("label_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("label_color","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("label_provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
        ]),
        new("provider_content_previous_messages", true, false, "0ac6101d6b8e226b855fa9e2c43dd0d428c800019053665371333a8029bc6e60", 94,
        [
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("snapshot_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("captured_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("attachment_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("part_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("label_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("thread_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("from_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("to_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("cc_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("subject","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("body_preview","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("date_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("has_known_date","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("is_read","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("is_flagged","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("has_attachments","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("raw_mime_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("plain_text_body","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("html_body","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("is_body_truncated","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("bcc_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_projection_status","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("content_diagnostic_codes_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("had_import_creation","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("creation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_content_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("creation_raw_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("creation_is_pristine","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("provider_content_previous_parts", true, false, "5aca305ecce3eb43cbfa76fe88f1ca0eb28cc45e970cee78dab57e5200154115", 94,
        [
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("id","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("size_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
        ]),
        new("provider_content_publication_blobs", true, false, "7d1c9f3946ee0ed2ada6aa93a7717cb5181a62499d274933acc8d0d5b3555144", 94,
        [
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("mime_metadata_known","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("content_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("disposition","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_content_publications", true, false, "912fae2b0d341cf00d66a92286078fc68b9869b770f1ee19d4330d30ac9798f2", 94,
        [
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("route","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("imap_mailbox_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("imap_uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("prepared_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("payload_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("payload_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("projection_status","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("diagnostic_codes_json","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("planned_blob_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("attachment_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("completed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("hold_code","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("list_evidence_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_content_stop_operations", false, false, "b11c0e34a30f7b710561161fdee53debaf7996f56010605f30d4b607f189fb5d", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("total_tickets","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("ready_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_content_stop_ordinary_retirement_admissions", false, false, "83efd95886d77db5a42e39a739981e28fa9bf6d806550d75bd99fe23fe93221d", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("expected_ticket_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("expected_created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("expected_ready_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("retired_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_content_stop_retired_operations", false, false, "a723506670a0d8f90c010a918576985b7b06d3357aaf62f9f347841dd554a84f", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("total_tickets","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("retired_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_content_stop_retired_tokens", false, false, "5cfadf998623530f71a414b958161ba3e6609872cc9b710d5f8dce1689575382", 94,
        [
            new("fetch_token","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)5,"provider_content_stop_retired_operations"),
            new("fetch_created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_content_stop_retirement_admissions", false, false, "c68accc704a7bbe925e1003967006e15a1bb4390478eb785e206b0de298767d1", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)5,"provider_content_stop_operations"),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_incarnation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("removal_operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("removal_local_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("expected_ticket_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("provider_content_stop_tickets", false, false, "c0b6260661c0273fec9c279dec28db46e1bedc213b3465076a0ea26f04763577", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)5,"provider_content_stop_operations"),
            new("ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
            new("fetch_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("fetch_created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("result_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("fetch_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("publication_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("publication_hold_code","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("ticket_cancellation_changed","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("acknowledged_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_message_aliases", true, false, "6c041e442a540e620f8dd07158da40ced187f67275dda660ce18273103258029", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_provider_path","text",2,(ProfileLogicalSqlReferenceKind)12,null),
            new("provider_message_id","text",3,(ProfileLogicalSqlReferenceKind)4,null),
            new("uid_validity","integer",4,(ProfileLogicalSqlReferenceKind)0,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("provider_message_locations", true, false, "aedeb1f6615294ae8e74765290cf4f96303ba62de07a5eff9bffa677f012c306", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_provider_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
            new("provider_message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("uid_validity","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("pending_operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("pending_destination_path","text",0,(ProfileLogicalSqlReferenceKind)12,null),
        ]),
        new("queue_scheduled_row_instances", false, false, "5db52dee6addf1cd6d45bc341cc632cc9dd34e13f8a05e0d2caee71739ffd581", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("instance_token","blob",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("restored_account_reservations", false, false, "b5d5412ef86d6be0d352c94b4292ee1e75551770f8924202021dc11e1d08f47b", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("operation_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("writer_generation","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("display_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("primary_address","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("reservation_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("reserved_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("rule_original_executions", false, false, "5b70fa730ccc092a49b2371f9c2989b203ce6bc3836ac9f780dd14621d2365d7", 94,
        [
            new("execution_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("database_epoch","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_journal_identity"),
            new("profile_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("roster_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("roster_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("group_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("action_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("receipt_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("receipt_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("rule_original_journal_identity", false, false, "2dd3a1732c52c428e2e553a503af3fbeb7897b59d471bd88317c62e45fcbc019", 94,
        [
            new("singleton","integer",1,(ProfileLogicalSqlReferenceKind)0,null),
            new("database_epoch","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("head_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("rule_original_preview_captures", false, false, "7e29d615a482f6fd164a662a9b064bf0309baf85417e187f5b5bdce4e240817c", 95,
        [
            new("execution_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("database_epoch","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_journal_identity"),
            new("profile_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("format_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("capture_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("capture_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("group_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("action_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("disposition","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("rule_original_undos", false, false, "c8340bec0df5207f9c1d9fc43c3f86c83a59533068e762be19f0bebb12079c84", 96,
        [
            new("undo_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("source_execution_id","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_executions"),
            new("prior_held_undo_id","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_undos"),
            new("database_epoch","text",0,(ProfileLogicalSqlReferenceKind)5,"rule_original_journal_identity"),
            new("profile_fingerprint","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("undo_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("undo_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("move_group_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("reservation_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("terminal_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("receipt_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("receipt_bytes","blob",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("held_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("created_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("schema_migrations", true, false, "0a985ea7a3033bba7300049158ff1d754aa4d1c39b453d26dda8cf232c4e28a6", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("applied_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("sqlite_sequence", true, false, "e84c91225cf4dc73472a4659ccd137a3464134148ee271e14fd31c82475efe59", 94,
        [
            new("name","",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("seq","",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
        new("sync_checkpoints", true, false, "00aada623bc632c169e5ae952ef2ba9cae0e90bb8ed3b841be2a21a8dbe493b5", 94,
        [
            new("account_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("folder_id","text",2,(ProfileLogicalSqlReferenceKind)4,null),
            new("provider_state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("updated_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("threads", true, false, "eb972b1145448016edd590948d1d1c70c24837ae035b16c1d233f51dabf77542", 94,
        [
            new("id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)5,"accounts"),
            new("subject","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("last_message_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_count","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        ]),
    ];
    private static readonly ProfileSqlObject ProfileSqlReplyWatchPublicationObject = new(
        "provider_content_publications", "table", "provider_content_publications", "9fc160a431adb5939dd28d621f74b42ce28af077b5eb60ae08a8acb89faad89b", [112]);
    private static readonly ProfileSqlObject ProfileSqlReplyWatchTransitionObject = new(
        "provider_content_publication_transition", "trigger", "provider_content_publications", "96e18f3e43296da67343d28e90c7f0d0405d9f30b224e6a8fc94c086ca81474e", [112]);
    private static readonly ProfileSqlObject[] ProfileSqlReplyWatchOtherObjects =
    [
        new("ix_provider_content_publications_reply_watch_order", "index", "provider_content_publications", "eef8e6025b2cd8eabe543bb09e81bb2447d8ee616937fca4af13ad8bd686a8ea", [112]),
        new("ix_provider_content_publications_reply_watch_overflow", "index", "provider_content_publications", "f4d1c90429b6785f77a209e560a929ec0e91fdb317b25a730645509e7ddfeb3b", [112]),
        new("provider_content_reply_watch_planned", "trigger", "provider_content_publications", "57ed668ed09c5cc2cf654e61f48d7067bbb426012de16e5e9cef079584a05ca2", [112]),
        new("provider_content_reply_watch_commit_proof", "trigger", "provider_content_publications", "c4d12f2e645e36133130d03c575aa1294cbdc59ce38f94a3773de397828b1eb1", [112]),
    ];

    private static readonly ProfileSqlObject[] ProfileSqlImportanceObjects =
    [
        new("provider_content_importance_new_plan", "trigger", "provider_content_publications", "3c873382c52b8457ea47ee63dd15e0a46368dc0fa29ff4ef4deddcad8887b493", [115]),
        new("provider_content_importance_immutable", "trigger", "provider_content_publications", "3cf16e78cbe102259ef5043d27bb6fc74eb52704220fdad43886185e50abb656", [115]),
        new("selected_message_mime_importance", "view", "selected_message_mime_importance", "7b3c2d4dbf510360c3a7469d6b89cf45ebc72edfed47630cf7cbdf9f134d0c7a", [115]),
        new("message_mime_importance_content_change", "trigger", "messages", "a39955b433ae2cfa71690f35ac88f3b97a746dc62953b62f6ecd9b7af6390035", [115]),
    ];

    private static IEnumerable<ProfileSqlObject> ProfileSqlObjectsForCatalog(int catalog)
    {
        if (StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog))
            return ProfileSqlObjectsForCatalog(MailSubscriptionCurrentActionsFormat.SourceCatalog)
                .Where(value => value.Name is not ("provider_stop_retired_operation_no_delete" or "provider_stop_retired_token_no_delete"))
                .Select(value => value.Name switch
                {
                    "provider_content_fetch_tickets" => value with { TokenSha = StopRetentionAndVcardOriginFormat.ProviderContentFetchTicketsFingerprint },
                    "restore_import_items_v10" => value with { TokenSha = StopRetentionAndVcardOriginFormat.RestoreImportItemsV10Fingerprint },
                    "restore_import_quarantine_items_v10" => value with { TokenSha = StopRetentionAndVcardOriginFormat.RestoreImportQuarantineItemsV10Fingerprint },
                    "restore_import_item_observations_v10" => value with { TokenSha = StopRetentionAndVcardOriginFormat.RestoreImportItemObservationsV10Fingerprint },
                    "restore_import_typed_identity_maps_v10" => value with { TokenSha = StopRetentionAndVcardOriginFormat.RestoreImportTypedIdentityMapsV10Fingerprint },
                    "restored_account_reservation_admit" => value with { TokenSha = StopRetentionAndVcardOriginFormat.RestoredAccountReservationAdmitFingerprint },
                    "provider_stop_ticket_retirement_delete" => value with { TokenSha = StopRetentionAndVcardOriginFormat.ProviderStopTicketRetirementDeleteFingerprint },
                    "provider_stop_operation_retirement_delete" => value with { TokenSha = StopRetentionAndVcardOriginFormat.ProviderStopOperationRetirementDeleteFingerprint },
                    _ => value
                })
                .Concat(new ProfileSqlObject[]
                {
                    new(StopRetentionAndVcardOriginFormat.VcardOriginWitnessesTable, "table", StopRetentionAndVcardOriginFormat.VcardOriginWitnessesTable, StopRetentionAndVcardOriginFormat.LocalImportVcardOriginWitnessesFingerprint, [123]),
                    new(StopRetentionAndVcardOriginFormat.StopRemovalAdmissionsTable, "table", StopRetentionAndVcardOriginFormat.StopRemovalAdmissionsTable, StopRetentionAndVcardOriginFormat.ProviderContentStopRemovalAdmissionsFingerprint, [123]),
                    new(StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable, "table", StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable, StopRetentionAndVcardOriginFormat.ProviderContentStopRemovalTombstonesFingerprint, [123]),
                    new(StopRetentionAndVcardOriginFormat.StopRemovalTombstonesAccountIndex, "index", StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable, StopRetentionAndVcardOriginFormat.IxProviderStopRemovalTombstonesAccountFingerprint, [123]),
                    new("local_import_vcard_origin_insert", "trigger", StopRetentionAndVcardOriginFormat.VcardOriginWitnessesTable, StopRetentionAndVcardOriginFormat.LocalImportVcardOriginInsertFingerprint, [123]),
                    new("local_import_vcard_origin_no_update", "trigger", StopRetentionAndVcardOriginFormat.VcardOriginWitnessesTable, StopRetentionAndVcardOriginFormat.LocalImportVcardOriginNoUpdateFingerprint, [123]),
                    new("local_import_vcard_origin_no_delete", "trigger", StopRetentionAndVcardOriginFormat.VcardOriginWitnessesTable, StopRetentionAndVcardOriginFormat.LocalImportVcardOriginNoDeleteFingerprint, [123]),
                    new("provider_stop_removal_tombstone_insert", "trigger", StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable, StopRetentionAndVcardOriginFormat.ProviderStopRemovalTombstoneInsertFingerprint, [123]),
                    new("provider_stop_removal_tombstone_no_update", "trigger", StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable, StopRetentionAndVcardOriginFormat.ProviderStopRemovalTombstoneNoUpdateFingerprint, [123]),
                    new("provider_stop_removal_tombstone_no_delete", "trigger", StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable, StopRetentionAndVcardOriginFormat.ProviderStopRemovalTombstoneNoDeleteFingerprint, [123]),
                    new("provider_stop_removal_tombstone_op_id_fence", "trigger", "provider_content_stop_operations", StopRetentionAndVcardOriginFormat.ProviderStopRemovalTombstoneOpIdFenceFingerprint, [123]),
                    new("provider_stop_removal_admission_insert", "trigger", StopRetentionAndVcardOriginFormat.StopRemovalAdmissionsTable, StopRetentionAndVcardOriginFormat.ProviderStopRemovalAdmissionInsertFingerprint, [123]),
                    new("provider_stop_removal_admission_consume", "trigger", StopRetentionAndVcardOriginFormat.StopRemovalAdmissionsTable, StopRetentionAndVcardOriginFormat.ProviderStopRemovalAdmissionConsumeFingerprint, [123]),
                    new("provider_stop_removal_admission_no_update", "trigger", StopRetentionAndVcardOriginFormat.StopRemovalAdmissionsTable, StopRetentionAndVcardOriginFormat.ProviderStopRemovalAdmissionNoUpdateFingerprint, [123]),
                    new("provider_stop_retired_capacity_guard", "trigger", "provider_content_stop_ordinary_retirement_admissions", StopRetentionAndVcardOriginFormat.ProviderStopRetiredCapacityGuardFingerprint, [123]),
                    new("provider_stop_retired_operation_removal_delete", "trigger", "provider_content_stop_retired_operations", StopRetentionAndVcardOriginFormat.ProviderStopRetiredOperationRemovalDeleteFingerprint, [123]),
                    new("provider_stop_retired_token_removal_delete", "trigger", "provider_content_stop_retired_tokens", StopRetentionAndVcardOriginFormat.ProviderStopRetiredTokenRemovalDeleteFingerprint, [123]),
                });
        if(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog))
            return ProfileSqlObjectsForCatalog(MailCleaningCohortStorageFormat.SourceCatalog).Select(value => value.Name switch
            {
                "operation_queue" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.OperationQueueFingerprint },
                "mail_cleaning_cohorts" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.MailCleaningCohortsFingerprint },
                "mail_cleaning_cohort_members" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.MailCleaningCohortMembersFingerprint },
                "mail_cleaning_cohort_batches" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.MailCleaningCohortBatchesFingerprint },
                "mail_cleaning_cohort_batch_identity_immutable" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.MailCleaningCohortBatchIdentityImmutableFingerprint },
                "restore_import_items_v10" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.RestoreImportItemsV10Fingerprint },
                "restore_import_quarantine_items_v10" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.RestoreImportQuarantineItemsV10Fingerprint },
                "restore_import_item_observations_v10" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.RestoreImportItemObservationsV10Fingerprint },
                "restore_import_typed_identity_maps_v10" => value with { TokenSha = MailSubscriptionCurrentActionsTransferFormat.RestoreImportTypedIdentityMapsV10Fingerprint },
                _ => value
            }).Concat(new ProfileSqlObject[]
            {
                new("mail_subscription_current_actions_parent_guard", "trigger", "mail_cleaning_cohorts", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsParentGuardFingerprint, [122]),
                new("mail_subscription_current_actions_parent_immutable", "trigger", "mail_cleaning_cohorts", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsParentImmutableFingerprint, [122]),
                new("mail_subscription_current_actions_child_guard", "trigger", "mail_cleaning_cohort_batches", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsChildGuardFingerprint, [122]),
                new("mail_subscription_current_actions_child_immutable", "trigger", "mail_cleaning_cohort_batches", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsChildImmutableFingerprint, [122]),
                new("mail_subscription_current_actions_read_identity", "trigger", "mail_cleaning_cohort_members", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsReadIdentityFingerprint, [122]),
                new("mail_subscription_current_actions_read_shape", "trigger", "mail_cleaning_cohort_members", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsReadShapeFingerprint, [122]),
                new("mail_subscription_current_actions_read_shape_insert", "trigger", "mail_cleaning_cohort_members", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsReadShapeInsertFingerprint, [122]),
                new("mail_subscription_current_actions_queue_origin_insert", "trigger", "operation_queue", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsQueueOriginInsertFingerprint, [122]),
                new("mail_subscription_current_actions_queue_origin_immutable", "trigger", "operation_queue", MailSubscriptionCurrentActionsTransferFormat.MailSubscriptionCurrentActionsQueueOriginImmutableFingerprint, [122]),
            });
        if(MailCleaningCohortStorageFormat.IsSourceCatalog(catalog))
            return ProfileSqlObjectsForCatalog(MimeCleaningProtectionEvidenceFormat.SourceCatalog).Select(value => value.Name switch
            {
                "restore_import_items_v10" => value with { TokenSha = MailCleaningCohortTransferFormat.RestoreImportItemsV10Fingerprint },
                "restore_import_quarantine_items_v10" => value with { TokenSha = MailCleaningCohortTransferFormat.RestoreImportQuarantineItemsV10Fingerprint },
                "restore_import_item_observations_v10" => value with { TokenSha = MailCleaningCohortTransferFormat.RestoreImportItemObservationsV10Fingerprint },
                "restore_import_typed_identity_maps_v10" => value with { TokenSha = MailCleaningCohortTransferFormat.RestoreImportTypedIdentityMapsV10Fingerprint },
                _ => value
            }).Concat(new ProfileSqlObject[]
            {
                new("mail_cleaning_cohorts", "table", "mail_cleaning_cohorts", MailCleaningCohortTransferFormat.MailCleaningCohortsFingerprint, [121]),
                new("mail_cleaning_cohort_members", "table", "mail_cleaning_cohort_members", MailCleaningCohortTransferFormat.MailCleaningCohortMembersFingerprint, [121]),
                new("mail_cleaning_cohort_batches", "table", "mail_cleaning_cohort_batches", MailCleaningCohortTransferFormat.MailCleaningCohortBatchesFingerprint, [121]),
                new("mail_cleaning_cohorts_owner", "index", "mail_cleaning_cohorts", MailCleaningCohortTransferFormat.MailCleaningCohortsOwnerFingerprint, [121]),
                new("mail_cleaning_cohort_batches_phase", "index", "mail_cleaning_cohort_batches", MailCleaningCohortTransferFormat.MailCleaningCohortBatchesPhaseFingerprint, [121]),
                new("mail_cleaning_cohort_coordinates_immutable", "trigger", "mail_cleaning_cohort_members", MailCleaningCohortTransferFormat.MailCleaningCohortCoordinatesImmutableFingerprint, [121]),
                new("mail_cleaning_cohort_source_immutable", "trigger", "mail_cleaning_cohorts", MailCleaningCohortTransferFormat.MailCleaningCohortSourceImmutableFingerprint, [121]),
                new("mail_cleaning_cohort_batch_range_guard", "trigger", "mail_cleaning_cohort_batches", MailCleaningCohortTransferFormat.MailCleaningCohortBatchRangeGuardFingerprint, [121]),
                new("mail_cleaning_cohort_batch_identity_immutable", "trigger", "mail_cleaning_cohort_batches", MailCleaningCohortTransferFormat.MailCleaningCohortBatchIdentityImmutableFingerprint, [121]),
            });
        if(MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(catalog))
            return ProfileSqlObjectsForCatalog(119).Select(value=>value.Name switch
            {
                "message_mime_list_evidence"=>value with{TokenSha=MimeCleaningProtectionEvidenceFormat.EvidenceTableFingerprint},
                "provider_content_publications"=>value with{TokenSha=MimeCleaningProtectionEvidenceFormat.PublicationTableFingerprint},
                "restore_import_items_v10"=>value with{TokenSha=MimeCleaningProtectionEvidenceFormat.RestoreItemsFingerprint},
                "restore_import_quarantine_items_v10"=>value with{TokenSha=MimeCleaningProtectionEvidenceFormat.RestoreQuarantineFingerprint},
                "restore_import_item_observations_v10"=>value with{TokenSha=MimeCleaningProtectionEvidenceFormat.RestoreObservationsFingerprint},
                "restore_import_typed_identity_maps_v10"=>value with{TokenSha=MimeCleaningProtectionEvidenceFormat.RestoreMapsFingerprint},
                _=>value
            }).Concat(new ProfileSqlObject[]
            {
                new("provider_content_cleaning_new_plan","trigger","provider_content_publications",MimeCleaningProtectionEvidenceFormat.NewPlanTriggerFingerprint,[120]),
                new("provider_content_cleaning_immutable","trigger","provider_content_publications",MimeCleaningProtectionEvidenceFormat.ImmutableTriggerFingerprint,[120])
            });
        if(catalog==119)return ProfileSqlObjectsForCatalog(118).Select(value=>value.Name switch
        {
            "restore_import_items_v10"=>value with{TokenSha=FutureRuleExecutionStorageFormat.RestoreImportItemsV10Fingerprint},
            "restore_import_quarantine_items_v10"=>value with{TokenSha=FutureRuleExecutionStorageFormat.RestoreImportQuarantineItemsV10Fingerprint},
            "restore_import_item_observations_v10"=>value with{TokenSha=FutureRuleExecutionStorageFormat.RestoreImportItemObservationsV10Fingerprint},
            "restore_import_typed_identity_maps_v10"=>value with{TokenSha=FutureRuleExecutionStorageFormat.RestoreImportTypedIdentityMapsV10Fingerprint},
            "rule_original_executions"=>value with{TokenSha=FutureRuleExecutionStorageFormat.JournalFingerprint},
            "operation_queue"=>value with{TokenSha=FutureRuleExecutionStorageFormat.QueueFingerprint},
            _=>value
        }).Concat(new ProfileSqlObject[]
        {
            new("rule_original_execution_format_immutable","trigger","rule_original_executions",FutureRuleExecutionStorageFormat.RuleOriginalExecutionFormatImmutableFingerprint,[119]),
            new("queue_future_rule_format_immutable","trigger","operation_queue",FutureRuleExecutionStorageFormat.QueueFutureRuleFormatImmutableFingerprint,[119]),
            new("queue_future_rule_no_replace","trigger","operation_queue",FutureRuleExecutionStorageFormat.QueueFutureRuleNoReplaceFingerprint,[119]),
            new("queue_future_rule_origin_insert","trigger","operation_queue",FutureRuleExecutionStorageFormat.QueueFutureRuleOriginInsertFingerprint,[119]),
        });
        if(catalog==118) return ProfileSqlObjectsForCatalog(117).Select(value => value.Name switch
        {
            "restore_import_items_v10" => value with {TokenSha=MailFutureRoutingLedgerStorageFormat.RestoreImportItemsV10Fingerprint},
            "restore_import_quarantine_items_v10" => value with {TokenSha=MailFutureRoutingLedgerStorageFormat.RestoreImportQuarantineItemsV10Fingerprint},
            "restore_import_item_observations_v10" => value with {TokenSha=MailFutureRoutingLedgerStorageFormat.RestoreImportItemObservationsV10Fingerprint},
            "restore_import_typed_identity_maps_v10" => value with {TokenSha=MailFutureRoutingLedgerStorageFormat.RestoreImportTypedIdentityMapsV10Fingerprint},
            "rule_original_preview_captures" => value with {TokenSha=MailFutureRoutingLedgerStorageFormat.RuleOriginalPreviewCapturesFingerprint},
            _=>value,
        }).Concat(new ProfileSqlObject[]
        {
            new("rule_future_activations","table","rule_future_activations",MailFutureRoutingLedgerStorageFormat.RuleFutureActivationsFingerprint,[118]),
            new("ix_rule_future_active_list","index","rule_future_activations",MailFutureRoutingLedgerStorageFormat.IxRuleFutureActiveListFingerprint,[118]),
            new("ix_rule_future_owner","index","rule_future_activations",MailFutureRoutingLedgerStorageFormat.IxRuleFutureOwnerFingerprint,[118]),
            new("rule_future_arrivals","table","rule_future_arrivals",MailFutureRoutingLedgerStorageFormat.RuleFutureArrivalsFingerprint,[118]),
            new("ix_rule_future_pending","index","rule_future_arrivals",MailFutureRoutingLedgerStorageFormat.IxRuleFuturePendingFingerprint,[118]),
            new("rule_future_activation_no_replace","trigger","rule_future_activations",MailFutureRoutingLedgerStorageFormat.RuleFutureActivationNoReplaceFingerprint,[118]),
            new("rule_future_cursor_monotone","trigger","rule_future_activations",MailFutureRoutingLedgerStorageFormat.RuleFutureCursorMonotoneFingerprint,[118]),
            new("rule_future_work_no_replace","trigger","rule_future_arrivals",MailFutureRoutingLedgerStorageFormat.RuleFutureWorkNoReplaceFingerprint,[118]),
            new("rule_future_work_parent","trigger","rule_future_arrivals",MailFutureRoutingLedgerStorageFormat.RuleFutureWorkParentFingerprint,[118]),
            new("rule_future_work_current_update","trigger","rule_future_arrivals",MailFutureRoutingLedgerStorageFormat.RuleFutureWorkCurrentUpdateFingerprint,[118]),
            new("rule_future_work_delete","trigger","rule_future_arrivals",MailFutureRoutingLedgerStorageFormat.RuleFutureWorkDeleteFingerprint,[118]),
            new("rule_future_activation_delete","trigger","rule_future_activations",MailFutureRoutingLedgerStorageFormat.RuleFutureActivationDeleteFingerprint,[118]),
        });
        if (catalog == 117) return ProfileSqlObjectsForCatalog(116).Select(value => value.Name switch
        {
            "mail_subscription_entries" => value with { TokenSha = MailSubscriptionCatalogueStorageFormat.UserMarkEntryTableFingerprint },
            "restore_import_items_v10" => value with { TokenSha = "145037d5a0fa1c24e6efa27e991fbbbc04f8e1810860cecb89ba68622ada5dbd" },
            "restore_import_item_observations_v10" => value with { TokenSha = "24921856563566c68aa83bbd740bc41635ad325b73e925ecf2a243cedd53f2bd" },
            "restore_import_typed_identity_maps_v10" => value with { TokenSha = "c60014b6cf9d1fca77319ff32ee045231b88aaa30239cf866e61d7fb3877fcd2" },
            _ => value,
        }).Append(new ProfileSqlObject("ix_mail_subscription_entries_user_mark_saved", "index",
            MailSubscriptionCatalogueStorageFormat.TableName, MailSubscriptionCatalogueStorageFormat.UserMarkIndexFingerprint, [117]));
        if (catalog == 116) return ProfileSqlObjectsForCatalog(115).Select(value => value.Name switch
        {
            "restore_import_attempts" => value with { TokenSha = "bb23625c4516c2b008a591df0bbb23b1e528588a3862a1aa9c7c95771bb26eca" },
            "restore_import_items_v10" => value with { TokenSha = "fdce5bbf4e5bb475c0eb058183a6099671f038b7182be386e0554877fcd98f9c" },
            "restore_import_quarantine_items_v10" => value with { TokenSha = "033b0a6df02ad348fc909aa345ba976c4b853cff522496f03a204121ef8021a6" },
            "restore_import_item_observations_v10" => value with { TokenSha = "ba0bffde72b2187a643ce40493b5b95647a75cac22276394fd9362f3e16054b1" },
            "restore_import_typed_identity_maps_v10" => value with { TokenSha = "7b1da4de6368368f769a235dd769b3030b692cf4a698168f1c23aec8a65ff667" },
            _ => value,
        }).Concat(new ProfileSqlObject[]
        {
            new(MailSubscriptionCatalogueStorageFormat.TableName, "table", MailSubscriptionCatalogueStorageFormat.TableName,
                MailSubscriptionCatalogueStorageFormat.EntryTableFingerprint, [116]),
            new("ix_mail_subscription_entries_saved", "index", MailSubscriptionCatalogueStorageFormat.TableName,
                MailSubscriptionCatalogueStorageFormat.EntryIndexFingerprint, [116]),
        });
        if (catalog < 97) return ProfileSqlObjects.Where(value => value.Catalogs.Contains(catalog));
        var original = ProfileSqlObjects.Where(value => value.Catalogs.Contains(96) &&
            (catalog is not (110 or 111 or 112 or 113 or 114 or 115) || value.Name != "attachments_fts")).Select(value =>
            catalog == 115 && value.Name == "messages" ? value with { TokenSha = "74d971000b1cb99c8fce80e5642cdfbcabbb3c076c925125383f23353eeaf7a6" } :
            catalog == 115 && value.Name == "provider_content_publications" ? ProfileSqlReplyWatchPublicationObject with { TokenSha = "d73879824bea5216d6024c0cfebc8743e911909109782934e5c5082f69ffaa56" } :
            catalog is 114 or 115 && value.Name == "graph_contact_link_claims" ? value with { TokenSha = "e3b357a52a1ba2087b3b75825464b53e4a8972ca475bebd7d77a7c982d287095" } :
            catalog is 113 or 114 or 115 && value.Name == "accounts" ? value with { TokenSha = "30289f67615d2aa7ffde83fb860fc1ee683434c0ed160f08e7755c8955da2dec" } :
            catalog is 112 or 113 or 114 or 115 && value.Name == "provider_content_publications" ? ProfileSqlReplyWatchPublicationObject :
            catalog is 112 or 113 or 114 or 115 && value.Name == "provider_content_publication_transition" ? ProfileSqlReplyWatchTransitionObject :
            ProfileSqlWriterObjects.SingleOrDefault(replacement => replacement.Name == value.Name) ?? value);
        return original.Concat(catalog == 115 ? ProfileSqlImportanceObjects : Array.Empty<ProfileSqlObject>()).Concat(catalog >= 98 ? ProfileSqlJournalObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 99 ? ProfileSqlJournalTaskObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 100 ? ProfileSqlPeerChatObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 101 ? ProfileSqlJournalPeerObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 102 ? ProfileSqlRestoreObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 103 ? ProfileSqlTypedJournalObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 104 ? ProfileSqlCalendarRestoreObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 105 ? ProfileSqlContactsRestoreObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 106 ? ProfileSqlMailRestoreObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 107 ? ProfileSqlMailMessageRestoreObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 108 ? ProfileSqlLegacyMailRestoreObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog >= 109 ? ProfileSqlManifestIdentityRestoreObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog is 112 or 113 or 114 or 115 ? ProfileSqlReplyWatchOtherObjects : Array.Empty<ProfileSqlObject>())
            .Concat(catalog is 110 or 111 or 112 or 113 or 114 or 115 ? FilesIndexObjects.Select(value =>
                new ProfileSqlObject(value.Name, value.Kind, value.Table, value.TokenSha, [110])).Concat(new ProfileSqlObject[]
            {
                new ProfileSqlObject("restore_import_items_v9", "table", "restore_import_items_v9", "1ef2c00b764abe4c74463385f026d4d7ef24d59f756e5fe1e35d9b2c84b84dd8", [110]),
                new ProfileSqlObject("restore_import_quarantine_items_v9", "table", "restore_import_quarantine_items_v9", "3491acb1dc46c9c91d36feff5e5c247fce65fd50e79eac95634427fabd7e0358", [110]),
                new ProfileSqlObject("restore_import_item_observations_v9", "table", "restore_import_item_observations_v9", "409bb4cc1ca1a6431b16aa1ac95f2c3bb62e4d7689578e5371a3128ab06114e7", [110]),
                new ProfileSqlObject("restore_import_typed_identity_maps_v9", "table", "restore_import_typed_identity_maps_v9", "b743c4115084bc35ad21957062838e471106ef9d151e0337974bccbe1c741f89", [110]),
            }) : Array.Empty<ProfileSqlObject>())
            .Concat(catalog is 111 or 112 or 113 or 114 or 115 ? new ProfileSqlObject[]
            {
                new("imap_history_sessions","table","imap_history_sessions","892941c1926e4683551f964ae9e411a6a58557d03910961920e11fa956f95be4",[111]),
                new("imap_history_intervals","table","imap_history_intervals","a9206572337e22c388efe61357896b08a2386217079995eaaa73d607e029dc6e",[111]),
                new("imap_history_page_revision","index","imap_history_intervals","21f2eecb51ec2a8bebde45e59e532981638a8cd956f7b336994e7cdf23c2469c",[111]),
                new("imap_history_unresolved","index","imap_history_intervals","c565ec423c8d761b42b3f7a6c9246b2d8abde38b435897aa33838a5b43551439",[111]),
                new("imap_history_session_no_replace","trigger","imap_history_sessions","5788912bf9651cc570b90bfcbb55e724afe4cff30666f257c5431c1f0eac8cce",[111]),
                new("imap_history_session_no_delete","trigger","imap_history_sessions","22a0c31063e9b0020bda5fc751d89396af8d1e773670bea22e842a478c8dcfd4",[111]),
                new("imap_history_session_source_immutable","trigger","imap_history_sessions","86f61deda99ba558e289eca150c95e46c81a20ff7cf39329b3201fd837f59e9a",[111]),
                new("imap_history_interval_no_replace","trigger","imap_history_intervals","952bcb93053ef0a65b726cbcd6a505ec404c292a67f1b585ac7f7815651ecc71",[111]),
                new("imap_history_interval_no_delete","trigger","imap_history_intervals","af0a6e107a6d4d6990a65b916c3b7569483625aff9a71eb2079062d9858dee67",[111]),
                new("imap_history_interval_parent","trigger","imap_history_intervals","065fa941f45ee8ba66baff972ceeabcdc8f0f43ed57038f95fa703694a4cbf1e",[111]),
                new("imap_history_interval_immutable","trigger","imap_history_intervals","9501c70769b4869419cc271ccf31c72ec0f67a6bdc6a03593c2427cbc87f21c5",[111]),
                new("imap_history_interval_insert_resolution","trigger","imap_history_intervals","4cb0d282384d7835d000c8adf03c80d9414a1d8511cd24349f4dc3c67e931ab2",[111]),
                new("restore_import_items_v10","table","restore_import_items_v10","35466ecbca65d97f158151e13cc8d27ca45e21fcb403e7ec116595110c86add9",[111]),
                new("restore_import_quarantine_items_v10","table","restore_import_quarantine_items_v10","6e53db257f367866a9a27014ac380e3a047a2698684c8d5b4055b492048b6b25",[111]),
                new("restore_import_item_observations_v10","table","restore_import_item_observations_v10","7044bd87fd897c45c307b47dbbbc8f352ecc06da7c013febbba22c53f2dcf8da",[111]),
                new("restore_import_typed_identity_maps_v10","table","restore_import_typed_identity_maps_v10","f22f4348dc0c042ff9c05831a1d95dcbc4a575c1dc5ff282f64c22f53e77090e",[111]),
            }.Select(value => catalog == 115 ? value.Name switch
            {
                "restore_import_items_v10" => value with { TokenSha = "cc4df7f5462b05e865d0dcb5170bed2854f92c0393234925921973630a0f417c" },
                "restore_import_item_observations_v10" => value with { TokenSha = "778b2735c858b2dd279cbef2c417d83e48d81df13b77d057df0f908f12ca7202" },
                "restore_import_typed_identity_maps_v10" => value with { TokenSha = "853c01f3b25a8a924c5eb0f1a1fef214149b8efd44d90e912cb512ff36ee7ed5" },
                _ => value,
            } : catalog == 114 ? value.Name switch
            {
                "restore_import_items_v10" => value with { TokenSha = "d810d4b69ee904a82f2acda6c4f332b9d57f24b292e49b3986438d674dd019fa" },
                "restore_import_item_observations_v10" => value with { TokenSha = "19d5caa98ab85cefdf38d71a7679166cd1bb6df643f6168cc19a5b8d81a0d2c1" },
                "restore_import_typed_identity_maps_v10" => value with { TokenSha = "b75d6e101ac90e5d4e84d6ef83024cab957d8aa16408ba16ad2c2e9fad42d6d1" },
                _ => value,
            } : catalog == 113 ? value.Name switch
            {
                "restore_import_items_v10" => value with { TokenSha = "3784fdb5390addc711516740ce4807b135ccecea517488a4c77a7f43423b95f8" },
                "restore_import_item_observations_v10" => value with { TokenSha = "aabad8159f85a684eae9b748751390efa646f14a780a868d96c98fdc1038665c" },
                "restore_import_typed_identity_maps_v10" => value with { TokenSha = "f3a8e7bbf313b103a2170155cc765162a5c48d262e6a4353a360c4dc8e8d04b6" },
                _ => value,
            } : catalog != 112 ? value : value.Name switch
            {
                "restore_import_items_v10" => value with { TokenSha = "39b6a407511815f39ad5af354d679150119adf3876f7f37d560edfaa04399ff3" },
                "restore_import_item_observations_v10" => value with { TokenSha = "92bf071e6309341e929fc0f84af27f5583bba6cfa96f24c4d87157f91e650162" },
                "restore_import_typed_identity_maps_v10" => value with { TokenSha = "bb995142a2aed634283e9fb3f1063a4c3e574947136d44dc9a81d78af9db6541" },
                _ => value,
            }) : Array.Empty<ProfileSqlObject>());
    }
    private static IEnumerable<ProfileSqlTableDefinition> ProfileSqlTablesForCatalog(int catalog) =>
        StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog) ? ProfileSqlTablesForCatalog(MailSubscriptionCurrentActionsFormat.SourceCatalog)
            .Select(value => value.Name == "provider_content_fetch_tickets"
                ? value with { HasRowId = false, SchemaSha = StopRetentionAndVcardOriginFormat.ProviderContentFetchTicketsFingerprint }
                : value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                    "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10"
                    ? value with { SchemaSha = ProfileTransferSqlCarrierPolicy.Specification(value.Name, catalog).SchemaSha256 }
                    : value)
            .Concat(new[]
            {
                StopRetentionAndVcardOriginFormat.VcardOriginWitnessesTable,
                StopRetentionAndVcardOriginFormat.StopRemovalAdmissionsTable,
                StopRetentionAndVcardOriginFormat.StopRemovalTombstonesTable
            }.Select(name =>
            {
                var policy = ProfileTransferSqlCarrierPolicy.Specification(name, catalog);
                return new ProfileSqlTableDefinition(policy.Name, false, false, policy.SchemaSha256,
                    StopRetentionAndVcardOriginFormat.SourceCatalog, policy.Columns.Select(column => new ProfileLogicalSqlColumn(
                        column.Name, column.DeclaredType, column.PrimaryKeyOrder, column.ReferenceKind, column.ReferencedTable)).ToArray());
            })) :
        MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) ? ProfileSqlTablesForCatalog(MailCleaningCohortStorageFormat.SourceCatalog)
            .Select(value => value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10" or "operation_queue" or
                "mail_cleaning_cohorts" or "mail_cleaning_cohort_members" or "mail_cleaning_cohort_batches"
                ? CurrentSubscriptionActionTableDefinition(value, catalog) : value) :
        MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) ? ProfileSqlTablesForCatalog(MimeCleaningProtectionEvidenceFormat.SourceCatalog)
            .Select(value => value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10"
                ? value with { SchemaSha = ProfileTransferSqlCarrierPolicy.Specification(value.Name, catalog).SchemaSha256 } : value)
            .Concat(new[] { MailCleaningCohortStorageFormat.CohortsTable, MailCleaningCohortStorageFormat.MembersTable,
                MailCleaningCohortStorageFormat.BatchesTable }.Select(name =>
            {
                var policy = ProfileTransferSqlCarrierPolicy.Specification(name, catalog);
                return new ProfileSqlTableDefinition(policy.Name, false, false, policy.SchemaSha256,
                    MailCleaningCohortStorageFormat.SourceCatalog, policy.Columns.Select(column => new ProfileLogicalSqlColumn(
                        column.Name, column.DeclaredType, column.PrimaryKeyOrder, column.ReferenceKind, column.ReferencedTable)).ToArray());
            })) :
        MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(catalog) ? ProfileSqlTablesForCatalog(119).Select(value=>
            value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10" or
                "message_mime_list_evidence" or "provider_content_publications"
            ? value with { SchemaSha=ProfileTransferSqlCarrierPolicy.Specification(value.Name,MimeCleaningProtectionEvidenceFormat.SourceCatalog).SchemaSha256,
                Columns=ProfileTransferSqlCarrierPolicy.Specification(value.Name,MimeCleaningProtectionEvidenceFormat.SourceCatalog).Columns
                    .Select(column=>new ProfileLogicalSqlColumn(column.Name,column.DeclaredType,column.PrimaryKeyOrder,column.ReferenceKind,column.ReferencedTable)).ToArray() }
            : value) :
        catalog==119 ? ProfileSqlTablesForCatalog(118).Select(value=>value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10"
            ? value with{SchemaSha=ProfileTransferSqlCarrierPolicy.Specification(value.Name,119).SchemaSha256} : value.Name is "rule_original_executions" or "operation_queue"
            ? value with{SchemaSha=ProfileTransferSqlCarrierPolicy.Specification(value.Name,119).SchemaSha256,
                Columns=value.Columns.Append(new ProfileLogicalSqlColumn(value.Name=="operation_queue"?"rules_origin_format":"roster_format",
                    "integer",0,(ProfileLogicalSqlReferenceKind)0,null)).ToArray()} : value) :
        catalog==118 ? ProfileSqlTablesForCatalog(117).Select(value =>
            value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or "restore_import_item_observations_v10" or
                "restore_import_typed_identity_maps_v10" or "rule_original_preview_captures" ? value with {
                    SchemaSha=ProfileTransferSqlCarrierPolicy.Specification(value.Name,118).SchemaSha256} : value)
            .Append(new ProfileSqlTableDefinition(MailFutureRoutingLedgerStorageFormat.ActivationTable,false,false,
                MailFutureRoutingLedgerStorageFormat.RuleFutureActivationsFingerprint,118,MailFutureRoutingLedgerStorageFormat.ActivationColumns.ToArray()))
            .Append(new ProfileSqlTableDefinition(MailFutureRoutingLedgerStorageFormat.WorkTable,false,false,
                MailFutureRoutingLedgerStorageFormat.RuleFutureArrivalsFingerprint,118,MailFutureRoutingLedgerStorageFormat.WorkColumns.ToArray())) :
        catalog == 117 ? ProfileSqlTablesForCatalog(116).Select(value =>
            value.Name is "mail_subscription_entries" or "restore_import_items_v10" or "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10" ?
                value with { SchemaSha = ProfileTransferSqlCarrierPolicy.Specification(value.Name, catalog).SchemaSha256,
                    Columns = ProfileTransferSqlCarrierPolicy.Specification(value.Name, catalog).Columns.Select(column =>
                        new ProfileLogicalSqlColumn(column.Name, column.DeclaredType, column.PrimaryKeyOrder,
                            column.ReferenceKind, column.ReferencedTable)).ToArray() } : value) :
        catalog == 116 ? ProfileSqlTablesForCatalog(115).Select(value =>
            value.Name is "restore_import_attempts" or "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10" ?
                value with { SchemaSha = ProfileTransferSqlCarrierPolicy.Specification(value.Name, catalog).SchemaSha256 } : value)
            .Append(new ProfileSqlTableDefinition(MailSubscriptionCatalogueStorageFormat.TableName, true, false,
                MailSubscriptionCatalogueStorageFormat.EntryTableFingerprint, 116,
                MailSubscriptionCatalogueStorageFormat.EntryColumns.ToArray())) :
        catalog < 97 ? ProfileSqlTables :
        ProfileSqlTables.Where(value => ProfileTransferSqlCarrierPolicy.IsSelectedTable(value.Name, catalog)).Select(value => (catalog is 112 or 113 or 114 or 115 && value.Name == "provider_content_publications" ||
            catalog is 113 or 114 or 115 && value.Name == "accounts" ||
            catalog is 114 or 115 && value.Name == "graph_contact_link_claims" ||
            catalog == 115 && value.Name == "messages") ?
            new ProfileSqlTableDefinition(ProfileTransferSqlCarrierPolicy.Specification(value.Name, catalog).Name,
                value.HasRowId, value.Derived, ProfileTransferSqlCarrierPolicy.Specification(value.Name, catalog).SchemaSha256,
                value.MinimumCatalog, ProfileTransferSqlCarrierPolicy.Specification(value.Name, catalog).Columns.Select(column =>
                    new ProfileLogicalSqlColumn(column.Name, column.DeclaredType, column.PrimaryKeyOrder,
                        column.ReferenceKind, column.ReferencedTable)).ToArray()) :
            ProfileSqlWriterTables.SingleOrDefault(replacement => replacement.Name == value.Name) ?? value).Concat(
                catalog >= 98 ? ProfileSqlJournalTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 99 ? ProfileSqlJournalTaskTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 100 ? ProfileSqlPeerChatTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 101 ? ProfileSqlJournalPeerTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 102 ? ProfileSqlRestoreTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 103 ? ProfileSqlTypedJournalTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 104 ? ProfileSqlCalendarRestoreTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 105 ? ProfileSqlContactsRestoreTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 106 ? ProfileSqlMailRestoreTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 107 ? ProfileSqlMailMessageRestoreTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 108 ? ProfileSqlLegacyMailRestoreTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog >= 109 ? ProfileSqlManifestIdentityRestoreTables : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog is 110 or 111 or 112 or 113 or 114 or 115 ? new[] { "files_search_documents", "files_search_index_state", "files_search_fts",
                    "restore_import_items_v9", "restore_import_quarantine_items_v9",
                    "restore_import_item_observations_v9", "restore_import_typed_identity_maps_v9" }.Select(name =>
                {
                    var policy = ProfileTransferSqlCarrierPolicy.Specification(name, catalog);
                    return new ProfileSqlTableDefinition(policy.Name, policy.HasSourceRowId, policy.Derived,
                        policy.SchemaSha256, policy.MinimumCatalog, policy.Columns.Select(column =>
                            new ProfileLogicalSqlColumn(column.Name, column.DeclaredType, column.PrimaryKeyOrder,
                                column.ReferenceKind, column.ReferencedTable)).ToArray());
                }) : Array.Empty<ProfileSqlTableDefinition>()).Concat(
                catalog is 111 or 112 or 113 or 114 or 115 ? new[] { "imap_history_sessions", "imap_history_intervals",
                    "restore_import_items_v10", "restore_import_quarantine_items_v10",
                    "restore_import_item_observations_v10", "restore_import_typed_identity_maps_v10" }.Select(name =>
                {
                    var policy = ProfileTransferSqlCarrierPolicy.Specification(name, catalog);
                    return new ProfileSqlTableDefinition(policy.Name, policy.HasSourceRowId, policy.Derived,
                        policy.SchemaSha256, policy.MinimumCatalog, policy.Columns.Select(column =>
                            new ProfileLogicalSqlColumn(column.Name, column.DeclaredType, column.PrimaryKeyOrder,
                                column.ReferenceKind, column.ReferencedTable)).ToArray());
                }) : Array.Empty<ProfileSqlTableDefinition>());
    private static readonly ProfileSqlObject[] ProfileSqlWriterObjects =
    [
        new("generic_blob_publications","table","generic_blob_publications","d367ed790b704b3e46068d47cb9efebee4ec05e9a4f14e818b99a8264a4ff6e5",[97]),
        new("generic_blob_publication_plans","table","generic_blob_publication_plans","199717f8e7e51de987e8603c746cf901ad4d2ed98304d0ee463f08d8617bc29b",[97]),
        new("generic_blob_publication_witnesses","table","generic_blob_publication_witnesses","729856dc8c5bf66a45590a2c6a9770d42533035b98ada8264188bfcdde775c30",[97]),
        new("generic_blob_capture_attempts","table","generic_blob_capture_attempts","2e2c8ff89b900f24236447465e9b3f82ba5c1d362f4193aa278186e4bbaff950",[97]),
        new("ix_generic_blob_publications_account_operation","index","generic_blob_publications","eee7e5600b390a561558dc45c48d28c8be730ea36735c42552a0585d6ddc430d",[97]),
        new("ix_generic_blob_publications_message","index","generic_blob_publications","aef91b59fd720944cd611b9a38b5bdc8756af757e401ae3d715d71a7d43704ce",[97]),
        new("generic_blob_publications_insert_guard","trigger","generic_blob_publications","289eba29d11f9691ffcbf821392848d17b908fdf30168dc71f526411b06b98cc",[97]),
        new("generic_blob_publications_update_guard","trigger","generic_blob_publications","e67d10182fd137a33e9e3475333fbb9f4a45b8cc50d9e7c1ee171433c98b8145",[97]),
        new("generic_blob_publications_no_delete","trigger","generic_blob_publications","cd501a7ac0de1a79258f2d840e1729ba317674ba803a90c289f34fb8752211eb",[97]),
        new("generic_blob_publication_plans_insert_guard","trigger","generic_blob_publication_plans","d410d12e95ae0dc6de87f69e05ed0e0a61bd665e2e5c66f6a45c3ac2139ed97c",[97]),
        new("generic_blob_publication_plans_no_update","trigger","generic_blob_publication_plans","ac0f67516aa7cd866cc7b3dc104dcabcf7ddfe9b93d80a4f3b608b93116b9bc2",[97]),
        new("generic_blob_publication_plans_no_delete","trigger","generic_blob_publication_plans","cdc460b6680e2ec0b3253b2ebd8e42d71342b41f0cd1b352dbf96328e0dd7694",[97]),
        new("generic_blob_publication_witnesses_insert_guard","trigger","generic_blob_publication_witnesses","0246cd924a7469709898a41e9dbbb09c488505d3bc56b717ec0aa6718b65e72b",[97]),
        new("generic_blob_publication_witnesses_no_update","trigger","generic_blob_publication_witnesses","1c8f67734c4b02246f9d44148bc3115a94707fc639b9a910ffb398874a85b1b0",[97]),
        new("generic_blob_publication_witnesses_no_delete","trigger","generic_blob_publication_witnesses","0e87df8ae5e9c33d200d19acd4597f9ffa8159713194e8543742f2e77e3074a9",[97]),
        new("generic_blob_capture_policy_immutable","trigger","generic_blob_publications","76bde12bd00e6eaf072121f176a6d2c8054aed5e8a39c36f8033958be1829015",[97]),
        new("generic_blob_capture_attempt_insert_guard","trigger","generic_blob_capture_attempts","29bd21744056ddf20916c796a4a37fbb73b4494944a8b36d237ef46cb1cc865a",[97]),
        new("generic_blob_capture_attempt_no_update","trigger","generic_blob_capture_attempts","2c7be3e07b31d6962b293c431f4340a195cf0c832e7fbc95cb126c74909d2f2a",[97]),
        new("generic_blob_capture_attempt_no_delete","trigger","generic_blob_capture_attempts","208335c5f16f4d80dbc02da965b7fa8ff423f9fcebd39d6c81c0426b62dfbf5a",[97]),
        new("generic_blob_capture_attempt_plan_guard","trigger","generic_blob_publication_plans","e0d255eabb14a27b74d944354c470970bdce249f5ac76a9f93072f1a6f778ffe",[97]),
        new("generic_blob_capture_attempt_seal_guard","trigger","generic_blob_publications","6b3389f2702c54653271079f60f52d3d9a3a22c338dde5c40b86d4645d38ea92",[97]),
        new("generic_blob_target_insert_guard","trigger","generic_blob_target_admissions","a9a7746ae250a52585b92251283a61faa1c9702691782c67e49696531419aab0",[97]),
        new("generic_blob_target_seal_guard","trigger","generic_blob_publications","7f54094f5e2a806ccbae1056869ae54f3167f0f6b5279cf6c9f3038c461a4ac9",[97]),
        new("generic_blob_target_terminal","trigger","generic_blob_publications","90d23dcb6997f6537d0af467dde0cf05cefc36b2db7d235d7e940c3f9b1a7f2f",[97]),
        new("generic_blob_target_competing_intent","trigger","generic_blob_publications","c3a8317976dababe91ba014dfa38dda6d5cccdc89f60db2b54cd75758851dd21",[97]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlWriterTables =
    [
        new("generic_blob_publications", false, false, "d367ed790b704b3e46068d47cb9efebee4ec05e9a4f14e818b99a8264a4ff6e5", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("kind","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("spool_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("final_storage_key","text",0,(ProfileLogicalSqlReferenceKind)6,null),
            new("maximum_plaintext_bytes","integer",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("file_name","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("content_type","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("prepared_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("state","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("hold_reason","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("capture_policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("writer_binding_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("writer_mode","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("writer_key_configuration","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("generic_blob_publication_plans", false, false, "199717f8e7e51de987e8603c746cf901ad4d2ed98304d0ee463f08d8617bc29b", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("plaintext_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("attachment_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("sealed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("generic_blob_publication_witnesses", false, false, "729856dc8c5bf66a45590a2c6a9770d42533035b98ada8264188bfcdde775c30", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("witness_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("storage_binding_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("native_object_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("observed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
        new("generic_blob_capture_attempts", false, false, "2e2c8ff89b900f24236447465e9b3f82ba5c1d362f4193aa278186e4bbaff950", 94,
        [
            new("operation_id","text",1,(ProfileLogicalSqlReferenceKind)4,null),
            new("account_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("message_id","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("request_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("target_witness_sha256","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("capture_policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
            new("attempt_token","text",0,(ProfileLogicalSqlReferenceKind)4,null),
            new("claimed_at_utc","text",0,(ProfileLogicalSqlReferenceKind)4,null),
        ]),
    ];

    // Append only: every old KnownTableId and table ordinal remains unchanged.
    private static readonly ProfileSqlObject[] ProfileSqlJournalObjects =
    [
        new("journal_entries","table","journal_entries","39ad3f8f5e4383d7e4ff105d20576b67aa4e04e4032a31b11b7a5bbc8525fb31",[98]),
        new("ix_journal_entries_date","index","journal_entries","834cc1307abe0922e34612b017baf5358c69c643a5b88329d6a6b29ae7fc888c",[98]),
        new("journal_entries_identity_immutable","trigger","journal_entries","b8a330e127cda9a5ca9d53d14521b0a0bd294d730f937418ba4c478834b61490",[98]),
        new("journal_entries_no_delete","trigger","journal_entries","39c6407506eebddccba5cf84b898cfc030709bef383fc0c2835a125bd84b880a",[98]),
        new("journal_links","table","journal_links","63209914db8213323be0de24fd0e92d13a3e9395f1776cb0e3df2e675201e10e",[98]),
        new("ix_journal_links_entry","index","journal_links","e967cc94b81d286082318c3fc4493c9e26db78bdf450ce465e27d1397f0a77da",[98]),
        new("journal_links_limit","trigger","journal_links","d280f1c681d69266c778e52b41deec4b736a32792425909e2ca612fb735038cf",[98]),
        new("journal_links_no_update","trigger","journal_links","39abda8212bacdf824723c9c98f5e0808268743d1040cf4c0ae1b0ad006bee67",[98]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlJournalTables =
    [
        new("journal_entries", false, false, LocalJournalStorageFormat.EntryTableFingerprint, 98, LocalJournalStorageFormat.EntryColumns.ToArray()),
        new("journal_links", false, false, LocalJournalStorageFormat.LinkTableFingerprint, 98, LocalJournalStorageFormat.LinkColumns.ToArray())
    ];

    private static readonly ProfileSqlObject[] ProfileSqlJournalTaskObjects =
    [
        new("journal_task_links","table","journal_task_links","f69f8f7504df09d13b4793b5a497572e5e40f71b352835619afcb523b4a66327",[99]),
        new("ix_journal_task_links_entry","index","journal_task_links","ef6349d0d4968551f2b8549d69f32979e528f139ca8ebdc18bffcfc5d6515b3c",[99]),
        new("journal_task_links_no_update","trigger","journal_task_links","0314fd7396b6a46f20bd4f913aa204a7dff2043a71c84f597114166aca6f283f",[99]),
        new("journal_task_links_limit","trigger","journal_task_links","2512dd19275ed0cb314ddfd12246a7fb8bda35bd09d0ef951651144816755fe1",[99]),
        new("journal_links_task_limit","trigger","journal_links","3360dd9f93bf787156d7a2fc0b0efa84b8298a34c4c267d2a22fc70a3d95c9e1",[99]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlJournalTaskTables =
    [
        new("journal_task_links", false, false, LocalJournalStorageFormat.TaskLinkTableFingerprint, 99, LocalJournalStorageFormat.TaskLinkColumns.ToArray())
    ];

    private static readonly ProfileSqlObject[] ProfileSqlPeerChatObjects =
    [
        new("peer_chat_store_identity","table","peer_chat_store_identity","b1f8d335326e198341554c8856562732402a4b23f7ed762fb07397ef2e3aef36",[100]),
        new("peer_chat_accounts","table","peer_chat_accounts","6f309461920e97d3cdac27f945f46b992a1457e760bba7382428f7f93f69a87b",[100]),
        new("ix_peer_chat_accounts_active_provider","index","peer_chat_accounts","16413613f972a8218fc0df8bc096ea0ca2684b123a269a12325ddd0bf61958fc",[100]),
        new("peer_chat_conversations","table","peer_chat_conversations","9d00c0bf8ace326f065eeb5cb44ad449d0e91973c1ce0867f4081be51b267432",[100]),
        new("ix_peer_chat_conversations_active_provider","index","peer_chat_conversations","237ac68ee36ab70c2f011256555d5df95a3554ac2350c25ced34d7c9f8b2d9b6",[100]),
        new("peer_chat_messages","table","peer_chat_messages","b2e0f0aa262b1dbcc89e53c80bccd84a1340143bfcc3c368a215fdde8d04671a",[100]),
        new("ix_peer_chat_messages_active_provider","index","peer_chat_messages","adb110bd9bd22eab298d4631c3883c9493110d0e9678a95e1309825813135ea5",[100]),
        new("ix_peer_chat_messages_history","index","peer_chat_messages","6312bd1d7650ff4eedd5de770855dd0723837f162136865d815d38a77bbff7ad",[100]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlPeerChatTables =
    [
        new("peer_chat_store_identity", false, false, LocalPeerChatStorageFormat.StoreIdentityTableFingerprint, 100, LocalPeerChatStorageFormat.StoreIdentityColumns.ToArray()),
        new("peer_chat_accounts", false, false, LocalPeerChatStorageFormat.AccountTableFingerprint, 100, LocalPeerChatStorageFormat.AccountColumns.ToArray()),
        new("peer_chat_conversations", false, false, LocalPeerChatStorageFormat.ConversationTableFingerprint, 100, LocalPeerChatStorageFormat.ConversationColumns.ToArray()),
        new("peer_chat_messages", false, false, LocalPeerChatStorageFormat.MessageTableFingerprint, 100, LocalPeerChatStorageFormat.MessageColumns.ToArray()),
    ];

    private static readonly ProfileSqlObject[] ProfileSqlJournalPeerObjects =
    [
        new("journal_peer_links","table","journal_peer_links","bfbe2cfb62b24b56a6c09e9144dcb9d447a8fa835c52a6ed85cdff2d8344a109",[101]),
        new("ix_journal_peer_links_original","index","journal_peer_links","4a1fc502f2353e74d55156bda2a45a1e0d9f12cb334c77e7f339fc81be9a2fdc",[101]),
        new("ix_journal_peer_links_entry","index","journal_peer_links","530aa04cc9672791486cc24fb1fb5b123607665a4d6a5f2399bb9045dfb225b1",[101]),
        new("journal_peer_links_no_update","trigger","journal_peer_links","5ac50088d8f6b7b47265dd0a7d0d6a2eb26ee50bd91af8fa844421d5e9f250ab",[101]),
        new("journal_peer_links_limit","trigger","journal_peer_links","f52bc367071bca1e3923d5fb4c50603f2ef4567d4b8e9ce92a0f8a7aa9e17f52",[101]),
        new("journal_links_peer_limit","trigger","journal_links","9b07bc1fb1566540a0bd1954f0bdb2a1fe3e4c5b2d5edffbdfefe27faf6994d2",[101]),
        new("journal_task_links_peer_limit","trigger","journal_task_links","c816e55596c7c9b54084738f4ca356530049644142b5852f9cf239827228c525",[101]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlJournalPeerTables =
    [
        new("journal_peer_links", false, false, LocalJournalStorageFormat.PeerLinkTableFingerprint, 101,
            LocalJournalStorageFormat.PeerLinkColumns.ToArray())
    ];

    private static readonly ProfileSqlObject[] ProfileSqlRestoreObjects =
    [
        new("restore_import_attempts","table","restore_import_attempts",SupportedRestoreStorageFormat.RestoreImportAttemptsFingerprint,[102]),
        new("restore_import_items","table","restore_import_items",SupportedRestoreStorageFormat.RestoreImportItemsFingerprint,[102]),
        new("restore_import_identity_maps","table","restore_import_identity_maps",SupportedRestoreStorageFormat.RestoreImportIdentityMapsFingerprint,[102]),
        new("restore_import_quarantine_items","table","restore_import_quarantine_items",SupportedRestoreStorageFormat.RestoreImportQuarantineItemsFingerprint,[102]),
    ];
    private static readonly ProfileSqlObject[] ProfileSqlTypedJournalObjects =
    [
        new("restore_import_item_observations_v2","table","restore_import_item_observations_v2",SupportedRestoreStorageFormat.RestoreImportItemObservationsV2Fingerprint,[103]),
        new("restore_import_typed_identity_maps","table","restore_import_typed_identity_maps",SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsFingerprint,[103]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlRestoreTables =
    [
        new("restore_import_attempts",false,false,SupportedRestoreStorageFormat.RestoreImportAttemptsFingerprint,102,
            SupportedRestoreStorageFormat.RestoreImportAttemptsColumns.ToArray()),
        new("restore_import_items",false,false,SupportedRestoreStorageFormat.RestoreImportItemsFingerprint,102,
            SupportedRestoreStorageFormat.RestoreImportItemsColumns.ToArray()),
        new("restore_import_identity_maps",false,false,SupportedRestoreStorageFormat.RestoreImportIdentityMapsFingerprint,102,
            SupportedRestoreStorageFormat.RestoreImportIdentityMapsColumns.ToArray()),
        new("restore_import_quarantine_items",false,false,SupportedRestoreStorageFormat.RestoreImportQuarantineItemsFingerprint,102,
            SupportedRestoreStorageFormat.RestoreImportQuarantineItemsColumns.ToArray()),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlTypedJournalTables =
    [
        new("restore_import_item_observations_v2",false,false,SupportedRestoreStorageFormat.RestoreImportItemObservationsV2Fingerprint,103,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV2Columns.ToArray()),
        new("restore_import_typed_identity_maps",false,false,SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsFingerprint,103,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsColumns.ToArray()),
    ];

    private static readonly ProfileSqlObject[] ProfileSqlCalendarRestoreObjects =
    [
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3TableName,"table",SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3TableName,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3Fingerprint,[104]),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV3TableName,"table",SupportedRestoreStorageFormat.RestoreImportItemObservationsV3TableName,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV3Fingerprint,[104]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlCalendarRestoreTables =
    [
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3Fingerprint,104,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV3Columns.ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV3TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV3Fingerprint,104,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV3Columns.ToArray()),
    ];

    private static readonly ProfileSqlObject[] ProfileSqlContactsRestoreObjects =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV4TableName,"table",SupportedRestoreStorageFormat.RestoreImportItemObservationsV4TableName,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV4Fingerprint,[105]),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4TableName,"table",SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4TableName,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4Fingerprint,[105]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlContactsRestoreTables =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV4TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV4Fingerprint,105,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV4Columns.ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4Fingerprint,105,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV4Columns.ToArray()),
    ];

    private static readonly ProfileSqlObject[] ProfileSqlMailRestoreObjects =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV5TableName,"table",SupportedRestoreStorageFormat.RestoreImportItemObservationsV5TableName,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV5Fingerprint,[106]),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5TableName,"table",SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5TableName,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5Fingerprint,[106]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlMailRestoreTables =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV5TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV5Fingerprint,106,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV5Columns.ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5Fingerprint,106,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV5Columns.ToArray()),
    ];

    private static readonly ProfileSqlObject[] ProfileSqlMailMessageRestoreObjects =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV6TableName,"table",SupportedRestoreStorageFormat.RestoreImportItemObservationsV6TableName,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV6Fingerprint,[107]),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6TableName,"table",SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6TableName,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6Fingerprint,[107]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlMailMessageRestoreTables =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV6TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV6Fingerprint,107,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV6Columns.ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6Fingerprint,107,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV6Columns.ToArray()),
    ];

    private static readonly ProfileSqlObject[] ProfileSqlLegacyMailRestoreObjects =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV7TableName,"table",SupportedRestoreStorageFormat.RestoreImportItemObservationsV7TableName,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV7Fingerprint,[108]),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7TableName,"table",SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7TableName,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7Fingerprint,[108]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlLegacyMailRestoreTables =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV7TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV7Fingerprint,108,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV7Columns.ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7Fingerprint,108,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV7Columns.ToArray()),
    ];

    private static readonly ProfileSqlObject[] ProfileSqlManifestIdentityRestoreObjects =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemsV8TableName,"table",SupportedRestoreStorageFormat.RestoreImportItemsV8TableName,
            SupportedRestoreStorageFormat.RestoreImportItemsV8Fingerprint,[109]),
        new(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8TableName,"table",SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8TableName,
            SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8Fingerprint,[109]),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV8TableName,"table",SupportedRestoreStorageFormat.RestoreImportItemObservationsV8TableName,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV8Fingerprint,[109]),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8TableName,"table",SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8TableName,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8Fingerprint,[109]),
    ];
    private static readonly ProfileSqlTableDefinition[] ProfileSqlManifestIdentityRestoreTables =
    [
        new(SupportedRestoreStorageFormat.RestoreImportItemsV8TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportItemsV8Fingerprint,109,
            SupportedRestoreStorageFormat.RestoreImportItemsV8Columns.ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8Fingerprint,109,
            SupportedRestoreStorageFormat.RestoreImportQuarantineItemsV8Columns.ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportItemObservationsV8TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV8Fingerprint,109,
            SupportedRestoreStorageFormat.RestoreImportItemObservationsV8Columns.ToArray()),
        new(SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8TableName,false,false,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8Fingerprint,109,
            SupportedRestoreStorageFormat.RestoreImportTypedIdentityMapsV8Columns.ToArray()),
    ];

    private static ProfileSqlTableDefinition CurrentSubscriptionActionTableDefinition(ProfileSqlTableDefinition original, int catalog)
    {
        var policy = ProfileTransferSqlCarrierPolicy.Specification(original.Name, catalog);
        return original with { SchemaSha = policy.SchemaSha256,
            Columns = policy.Columns.Select(column => new ProfileLogicalSqlColumn(column.Name, column.DeclaredType,
                column.PrimaryKeyOrder, column.ReferenceKind, column.ReferencedTable)).ToArray() };
    }

    private static readonly string[] ProfileSqlMigrationTokenShas =
    [
        "d1323f0ec37245af2e819b23235325cfef602ca60c23e063a9f9c9d8408a52b3",
        "41d1baabea1cb361b3ad9073e3562e25b016915882e0c262ecf53b213e93b213",
        "645d5f0c0ab294f7b62f9569f9cadbfdf0e5d72ba1e183d892edf9a9d9b4c21e",
        "68367776658c1975f02fd52acea4a77d87b0ac56d238cf0c585d5b81544f2565",
        "e0dadb1b3b4f185e483c1040252a58aead923fd57e604517b2dc508d6bea07bf",
        "8e194d3c413783741042158a86b0b914d28cb2c26bea4b0095eeb64abee236ea",
        "c7d7e5937a5590355733024c4c44155af17299789d6c29e4cab6412f74920da7",
        "d78141621b665929c6919b614a7419577bad7c3b0f5d051758c384cfa73c3fd2",
        "08c6c105a34cf370ed89af19113a03bc3f7eb8f5634e1ed8d294f6357003a191",
        "562da0df7e544137dfd4c2eab2279192c80e1bcfbfb95a53670e6c257d60425b",
        "443ee36d7fda10d86f6204d6a4692456cc2b86a1682e6be1ce327523a9f2232a",
        "dbc869780d85a5948fae5255472032e93ea9a8fa4f36bad9545df40beb44cf1f",
        "9f60df9f021457f6e632a6769c9e73572daa1e61af5e91fff87656b14a963d67",
        "f265915ad84d29d605158538ef0f3ff7bb87184038f2590dff2e5df7d258d029",
        "0f72397ced444a25a216407f4512874caa70010e18dfc0409821c6bd873c324b",
        "669ce5b53ed0dfee8340e336e6b6ae717ae374917988c37a27d6f79e5a3ffbb2",
        "6ce2b6d7ff4c969070bf7a8a044998bd9ffd9ee449fc20d3063f601441d5250b",
        "da807dfd67599f4028ae110d273ab4b32661f61283102fd6ec19a5c2a61aae1c",
        "99ef1c5e39641528bacd90716dc27436f78a907295a4c3dc5884dc66565aece2",
        "5fb7387376079d91f3491b860980087c2a46478824ed1bc2c5ba39954bd07b93",
        "6aea71acf7c0d3d2ab88d4507da9b108e40d44cfe4e4a1616b7219ea7a578612",
        "b66a4f9d8bfd8cd1f4c6fb1d4671efa17ce4041edabd5cec3b48bb19a34c7ee8",
        "37f627541ab3d61305d6a06fcac9c4a55d9b64c06b36d7ac8eef694ced5443bd",
        "76841febc023eec3f75325e5079fe0e4cfe532e03d9f26534481e6a0ccc1694f",
        "cb7f2a3798d38de5fbf969d8297791c10764d8072a2677cb0708d5c34f772d43",
        "25c8baf35d58888cfb992d16c70434c78a563af7ed9f33265acad5336802db34",
        "2ce4f475510b11057ba63f59556effb506927db7fc2ccb27b401e178d5409dc5",
        "8d4e77e95c104deed05bbeb97b10d4481239ab67d8b0ca851fcee918bbe885bb",
        "5aea309af11b642329ef1e9d01d1b21f4dcb8010d6bc1c72b8a382d99effdb2b",
        "212dcfc575c4976843abc20c95ac36ff4aae495a90fb1e870b85590d0b427f69",
        "4863a512af7f727eb43aaad9eb863a41f8d9d80b1e59426d9e3b8881502d2638",
        "fc62efdcb6a24219a1f40dd6817c2ebaa0561ecdd26fd062a6c9a883fe6b3532",
        "07d04e64d75d303204f2655921feb440f1a45c05a3bf783b70a2e8902d6ac5e7",
        "7a7b4e432b7a96075e87ce8e093686cf22be489521756e90b24b7c66f1162bb6",
        "236c92421c00cf7fe3c6e9bbb9aed368d3a657967e867339a35fc1553cf7a11f",
        "afe4743ce6e60fe6b6e14e146eee790d4d34d7e4454e275cce9ad0d3689f5f4d",
        "024ad67dbc5e657c04b6fb7eea81fc9a88746b5067bff6b2e674df0144dff0d1",
        "05af60cd6300446cd3d006b8a0496c970fc68310eeb0a5497e16dfd6b9f3fc17",
        "74e62975e32effefef910c743f70a89f395540419dce03d37e87d54e18feadad",
        "0dbdffb03b8c2f69213e7eb72982727b210a5054920c90f7f04120f33c3753c4",
        "1f85c779088cbee4aea4021cade8e1d22a3e2861d46c441076182e64b78d99e6",
        "d6b2d3326c3233a464fca489238cf6635edd1842f487c7e26816de12dcd20c34",
        "df00cf663629478112bde62c2cbc52177e784f80f8b63d77bb7faed6fa3099ab",
        "8bdc95cabfa2efeafc11df67ed6d39c5a220fed8496fe5dcaee97192eaff47ff",
        "a5dd299616837a1a0baaf19aba401fccef4991faf319c8705a363a826bdc9504",
        "bd4defe0b666fae077696e1cb9ade3877d5322337162d1dc8eda1bebc1c04e6c",
        "1a81e8fda0305f3a9b88fe7e906e710f5728d85ceb9d5f8f231c0a7aaf07314f",
        "c749ffca94aac80139e1ba437c25b3da1dadc6342dd0916d39a9e21349785859",
        "680118a628928145fb4793f4744f5d5a3d046ba4ad40876db56daa06e5f875af",
        "fa2efd461b559a9404f0c5db6b6122be0cdc2c2fc3889511f4d72e79162950cf",
        "583c8ffe4a98296fb4e29efebf539be866069b10f306e963ed298b9fcd037238",
        "ed3b61f226195e05e0c2e16680eaa4978149e6168780649ca8c532581bc7decf",
        "a41531bc8d09d28fc56309bd61067892788dc3e48d0cbb3f05a0041b2a2707f0",
        "caf8533e35a1a0b06ce7280a6ec6c330cb8ab3e5256f56a8188a1c1e811b20bb",
        "a693c51d81bfa86637189c3e377d7ecef2f131fba702e1819b73e08a4b64e3f3",
        "aaadffb08494f306b85cfb662f52477fd27a1d096a655d4ef4f6c0fcf4ff8746",
        "78a6db05fb1da446560157aabfe9adf8e89c854889970b1a962685960f0498ad",
        "b4891796d47a91bebd754704ff67ef208d45dfb8a273efd1b78da54797ceb03a",
        "4a3a9a39b77dbbbe5077b19c48930ec1f8fb1140263e45f838c577c072ab88d2",
        "f4eb41e160abd293a044a1a38a6462f475bb31616c85cc88033358324cc8b93e",
        "b34aec639683c2b0ae0e4ad2aa1ff040273b736bcad9a1acb48b341778fec4e0",
        "4a8477400f61e740bd8276328a15e30b68ca2fffb21f0ab16b58ecf5179e9359",
        "9a00f978b1d21ae8db51899a9f9cc544277347adca60c3095a49847af1c248f3",
        "224dda211e7ad058ff63a031b30cfa37b0934a2bd37d58fc7c0f513f72efded3",
        "a316d7cbec0fd8064595d45f74135f83b9a4c48e7769e74f92c3861b2964b5a0",
        "450683b830eeea3568508d45378339583bf05efb15dbc044ddcd3455f7b833d9",
        "03c7cb88e600f81b566f0b067191be6332bc66528c68aa210922cb38777ccd24",
        "f1327ea3e5a633e14d8213678534e68c00c28b03db340409f730a1978eab65aa",
        "fe147d1a7adc23b3388e0cac70dc59f931fe7423d16876f8da3789b959eaf9f1",
        "183c7e95006f1297f1bab76826948e3ac34bc5efa744b746769b95fd03a87b2e",
        "dd9864cd0028e2015f891803489601ed701bba70d8534fab876e316053544249",
        "ddd5bb8c684bfc7a10450b4361b09a52aa596262c3941308c4961682635a1a09",
        "e60a197e5be160a43d4a260fa85ee8eb01d8b78b2dbf0c36803a3f5837290ad4",
        "793cb8c91a4b5cec3c24905e71deecb6ea3012e18024a268077f0d37e531a43c",
        "5681c3b53f138cc0ffaaf3e827584225659704c43e7e655f65e6afd578df589c",
        "65d16001aa94261cd0e7dae799e8bdcca2b1be9551e8a270e4a86cbf0178a960",
        "13f889d66a2a862328a127587bc1bd51cb72617e5db9c917bb8f3bdeaaef261a",
        "21cfe541ddcb755f49d0c99e658ac83c7ee86f36dc1349bce8eb3f1b006e842e",
        "6ce668bb4534927b88c754d69c7d36b804b2740d433e03cb1435e26a97bb13de",
        "7476b38a104aeac0c7b9a8bd72f453226f29a67e70bb02143f232ceedabc90d9",
        "5f6bd10b8b07eec8efa12a1928bb20ff20212f26fc34da3a3a6a56b828500253",
        "fc87f1010b40784340bd005aed8862f47ad9e5c17450f0dbac7261587bcfebe7",
        "3b00ac1acdce6d5ea5fe4ab6df779a9e2775a098e3e00002ba00bc668254ea0d",
        "fc28bd974a1fc32a8a53ce165b20d1aa2fc18ec42ede7e97d419c66904900c6c",
        "4e7df4e8886d19ce4fbe00c9232cb460672a9ddcf8d794a5f2cace44161fe915",
        "1d9109ac8e2e0e1dee07d5134d68202f08d5cced7fa1caed1e54f96d60e71b8c",
        "0cf0009e6f4a603c7b10e030255d06cef3e3fc2c7370556d73b6647ea021d109",
        "efceb97eee6e8cd2f5bb2c23767c331b2691b804388bc8826b76bb6f65abb92f",
        "d9cb1543d242181af8b245e906b882d04f334f94b6088329515fdbc441e073fb",
        "eea7a3ae52def7bce13e80840f9c30eba04c89a8427661b87e4a0a5cae02691b",
        "e42e4664bdfa646b396ca163712f6026acfa3e95c9677d905d56f5f57fa2b336",
        "1b66463677f6d941c297f593bdf257c609e4987a6aceef799412ebd76f1aeb27",
        "45fa36e17c8548d4b7aef00f075a76b75f5dfd877b005e7247ab78e6904df3e4",
        "e4e3950a593ec2582b6d3eb6e30b5cd8a587a79222d4ef8c391c94bf510cdef6",
        "220824e8b7c842eb1fd2842eeddf2a17b8b0b6367de313d03226623b0b4f652d",
        "0df24a6945222a70ddfc3b74a4d03a974cb550af374e4c9d8c62f81551d420b3",
        "319417ea9c2b60a2fffdc8973710713e44b383baaea258452e0eefdceb369150",
        LocalJournalStorageFormat.MigrationFingerprint,
        LocalJournalStorageFormat.TaskLinkMigrationFingerprint,
        LocalPeerChatStorageFormat.MigrationFingerprint,
        LocalJournalStorageFormat.PeerLinkMigrationFingerprint,
        SupportedRestoreStorageFormat.MigrationFingerprint,
        SupportedRestoreStorageFormat.TypedJournalMigrationFingerprint,
        SupportedRestoreStorageFormat.CalendarMigrationFingerprint,
        SupportedRestoreStorageFormat.ContactsMigrationFingerprint,
        SupportedRestoreStorageFormat.MailRootsMigrationFingerprint,
        SupportedRestoreStorageFormat.MailMessagesMigrationFingerprint,
        SupportedRestoreStorageFormat.LegacyMailMigrationFingerprint,
        SupportedRestoreStorageFormat.ManifestIdentityMigrationFingerprint,
        SqliteSchema.FilesSearchDocumentsMigrationFingerprint,
        SqliteSchema.ImapHistoricalHeadersMigrationFingerprint,
        "5d334b01d20e61fab63a555f16b5f87f83dd108b72cdfdff295ea3727ccaa0dd",
        "048147b855466b8518f5ba3b6369d6823d1f4200c49096a130fc67f910513d44",
        SqliteSchema.GraphContactClaimInstancesMigrationFingerprint,
        "720de97c81997619e7068bc3cc97e1dafe08f0bb31ce882d0077ddd48e0d68c3",
        MailSubscriptionCatalogueStorageFormat.MigrationFingerprint,
        MailSubscriptionCatalogueStorageFormat.UserMarkMigrationFingerprint,
        MailFutureRoutingLedgerStorageFormat.MigrationFingerprint,
        FutureRuleExecutionStorageFormat.MigrationFingerprint,
        MimeCleaningProtectionEvidenceFormat.MigrationFingerprint,
        MailCleaningCohortTransferFormat.MigrationFingerprint,
        MailSubscriptionCurrentActionsTransferFormat.MigrationFingerprint,
        StopRetentionAndVcardOriginFormat.MigrationFingerprint,
    ];

    private static void RequireProfileSqlCompiledRegistry(ProfileSqlQuery source)
    {
        if (SqliteSchema.CurrentVersion != StopRetentionAndVcardOriginFormat.SourceCatalog || SqliteSchema.Migrations.Count != ProfileSqlMigrationTokenShas.Length) throw new ProfileSqlSchemaException();
        for (var i = 0; i < SqliteSchema.Migrations.Count; i++)
            if (ProfileSqlTokenSha(SqliteSchema.Migrations[i].Sql, normalizeCreate: false, source) != ProfileSqlMigrationTokenShas[i]) throw new ProfileSqlSchemaException();
    }
    private static void ProfileSqlHashField(IncrementalHash output, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        output.AppendData(Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + ":"));
        output.AppendData(bytes); output.AppendData("\n"u8);
    }
    private static string ProfileSqlTokenSha(string sql, bool normalizeCreate = true, ProfileSqlQuery? source = null)
    {
        if (sql.Length > 1024 * 1024 || Encoding.UTF8.GetByteCount(sql) > 1024 * 1024) throw new ProfileSqlCapacityException();
        var tokens = new List<string>(); var i = 0;
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i])) { i++; continue; }
            if (sql[i] == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            { i += 2; while (i < sql.Length && sql[i] != '\n') i++; continue; }
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            { var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal); if (end < 0) throw new ProfileSqlSchemaException(); i = end + 2; continue; }
            var start = i; var tokenFirstCharacter = sql[i++];
            if (tokenFirstCharacter is '\'' or '"' or '`' or '[')
            {
                var terminator = tokenFirstCharacter == '[' ? ']' : tokenFirstCharacter; var closed = false;
                while (i < sql.Length)
                {
                    if (sql[i++] != terminator) continue;
                    if (tokenFirstCharacter != '[' && i < sql.Length && sql[i] == terminator) { i++; continue; }
                    closed = true; break;
                }
                if (!closed) throw new ProfileSqlSchemaException();
                var value = sql[start..i];
                tokens.Add(tokenFirstCharacter == '\'' ? value : value[1..^1].Replace(new string(terminator, 2), terminator.ToString(), StringComparison.Ordinal));
            }
            else if (char.IsAsciiLetterOrDigit(tokenFirstCharacter) || tokenFirstCharacter == '_')
            { while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++; tokens.Add(sql[start..i].ToLowerInvariant()); }
            else tokens.Add(tokenFirstCharacter.ToString());
            if (tokens.Count > 1024 * 1024) throw new ProfileSqlCapacityException();
        }
        if (normalizeCreate)
        {
            while (tokens.Count > 0 && tokens[^1] == ";") tokens.RemoveAt(tokens.Count - 1);
            if (tokens.Count < 3 || tokens[0] != "create") throw new ProfileSqlSchemaException();
            var at = 1; while (tokens[at] is "unique" or "virtual") at++; at++;
            if (tokens.Skip(at).Take(3).SequenceEqual(new[] { "if", "not", "exists" })) tokens.RemoveRange(at, 3);
        }
        var hashPhysicalScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
            () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), source is null ? GetActualProfileSqlPhysicalLoan(typeof(IncrementalHash)) : source.Physical);
        var hash = hashPhysicalScope.Value; Exception? first = null; string? known = null;
        try
        {
            foreach (var token in tokens) ProfileSqlHashField(hash, token);
            known = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception error) { first = error; if (source is null) RecordCurrentSourceSqlBodyFailure(error); else source.RecordBody(error); }
        finally { try { hashPhysicalScope.Dispose(); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return known!;
    }

}
