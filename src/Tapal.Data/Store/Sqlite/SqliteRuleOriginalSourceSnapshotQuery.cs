using Tapal.Core.Domain;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // These private producer classifications do not infer a data fault from a
    // generic database/reader-retirement exception of the same runtime type.
    private sealed class SourceSqlCapacityException : Exception
    { internal SourceSqlCapacityException() : base("Source SQL exceeds its finite frame.") { } }
    private sealed class SourceSqlMalformedException : Exception
    { internal SourceSqlMalformedException(string message) : base(message) { } }

    // Called only by the retained source producer on its already owned existing
    // connection. This method never opens a database, acquires a lifecycle,
    // initializes, migrates, writes a journal or calls a native effect.
    private static async Task ReadOriginalSourceSqlSnapshotAsync(SqliteConnection connection,
        Action<RuleOriginalSourceSqlSnapshot> retainActual, CancellationToken cancellationToken)
    {
        SqliteTransaction? transaction = null; Exception? first = null;
        try
        {
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            await ReadOriginalSourceSqlSnapshotCoreAsync(connection, transaction, retainActual,
                cancellationToken, commitRead: true).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordCurrentSourceSqlBodyFailure(error); }
        finally
        {
            if (transaction is not null)
            try { RetireProfileSqlResourceSynchronously(transaction); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static Task ReadOriginalSourceSqlSnapshotCoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, Action<RuleOriginalSourceSqlSnapshot> retainActual,
        CancellationToken cancellationToken, bool commitRead,
        Action<RuleOriginalSourceSqlSnapshot>? retainPending = null) =>
        ReadOriginalSourceSqlSnapshotCoreAsync(new MicrosoftProfileSqlQuery(connection, transaction),
            retainActual, cancellationToken, commitRead, retainPending);

    private static async Task ReadOriginalSourceSqlSnapshotCoreAsync(ProfileSqlQuery source,
        Action<RuleOriginalSourceSqlSnapshot> retainActual, CancellationToken cancellationToken,
        bool commitRead, Action<RuleOriginalSourceSqlSnapshot>? retainPending = null)
    {
        Exception? first = null;
        int? maximumFormat = null; int? sourceCatalogVersion=null; string? catalogSha = null;
        (string Epoch, long Head, int Count)? metadata = null;
        source.RequireCurrent();
        source.ReserveOwned(32768, 4096); // Two provisional row/receiver vectors and exact helper controls.
        var completed = new List<RuleOriginalSourceSqlRow>(RuleOriginalExecutionCodec.MaximumSourceSqlRows);
        var preparedRows = new List<RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlOriginal>>(
            RuleOriginalExecutionCodec.MaximumSourceSqlRows);
        RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlSnapshot>? preparedCandidate = null;
        RuleOriginalSourceSqlSnapshot? complete = null;
        var codec = source.Codec;
        var phase = RuleOriginalSourceSqlFault.Schema;
        RuleOriginalSourceSqlFault? retainedHelperFault = null;
        try
        {
            var prefix = await ReadExactSelectedCatalogAsync(source, cancellationToken);
            await RequireExactSelectedOriginalSchemaAsync(source, prefix, cancellationToken);
            sourceCatalogVersion=prefix==119?119:MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(prefix) || MailCleaningCohortStorageFormat.IsSourceCatalog(prefix) || MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix)?prefix:null;
            maximumFormat = RuleOriginalExecutionCodec.SourceSqlMaximumRosterFormatForSelectedCatalog(prefix); catalogSha = SourceSqlCatalogFingerprint(source, prefix, value => catalogSha = value);
            phase = RuleOriginalSourceSqlFault.Read;
            await ReadSourceSqlMetadataAsync(source, maximumFormat.Value, value =>
            {
                metadata = value;
                // Retain this actual closed tuple before reader retirement.
                // The fault-bearing snapshot is issued only if a real failure
                // occurs; successful completion later replaces no known fact.
            }, fault => retainedHelperFault ??= fault, cancellationToken);
            var actual = metadata!.Value;
            phase = RuleOriginalSourceSqlFault.Read;
            await RequireSourceSqlAggregateBudgetAsync(source, maximumFormat.Value, actual.Count,sourceCatalogVersion is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog,
                fault => retainedHelperFault ??= fault, cancellationToken);
            phase = RuleOriginalSourceSqlFault.Read;
            var identities = await ReadSourceSqlIdentitiesAsync(source, maximumFormat.Value, actual.Count,sourceCatalogVersion is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog,
                fault => retainedHelperFault ??= fault, cancellationToken);
            foreach (var identity in identities)
            {
                if (identity.Epoch != actual.Epoch) throw new SourceSqlMalformedException("Source SQL row epoch does not match its physical snapshot.");
                await ReadSourceSqlRowAsync(source, identity, actual.Epoch, actual.Head,sourceCatalogVersion is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog,
                    (value, actualReceiver) =>
                    {
                        // Retain the exact owner-issued prepared receiver before
                        // row/helper cleanup. Its validated Original remains
                        // reachable even if later cleanup prevents normal return.
                        preparedRows.Add(actualReceiver);
                        completed.Add(value.Row);
                    }, fault => retainedHelperFault ??= fault, cancellationToken);
            }
            RuleOriginalSourceSqlSnapshot candidate;
            try
            {
                preparedCandidate = codec.PrepareCaptureSnapshot(RuleOriginalSourceSqlReadState.Complete,
                    maximumFormat, catalogSha, actual.Epoch, actual.Head, actual.Count, null, completed,sourceCatalogVersion);
                candidate = preparedCandidate.Invoke();
                // A produced complete candidate is historical strict data only;
                // the original commit rule below still gates its retained state.
            }
            catch (Exception error) { source.RecordBody(error); phase = SourceSqlCanonicalFault(error); throw; }
            phase = RuleOriginalSourceSqlFault.Read;
            if (commitRead) await source.CommitReadAsync(cancellationToken);
            else if (retainPending is not null)
            {
                var invocation = codec.PrepareKnownIncomplete(preparedCandidate!, RuleOriginalSourceSqlFault.Read);
                try { retainPending(invocation.Invoke()); }
                catch
                {
                    if (invocation.ActualProduced is { } known) retainPending(known);
                    throw;
                }
            }
            complete = candidate;
            retainActual(candidate); // Ordinary commit ACK, or private uncommitted candidate only.
        }
        catch (Exception error)
        {
            first = error; source.RecordBody(error);
            if (complete is null)
            {
                var fault = error is OperationCanceledException ? RuleOriginalSourceSqlFault.Cancelled :
                    error is SourceSqlCapacityException ? RuleOriginalSourceSqlFault.Capacity :
                    error is SourceSqlMalformedException ? RuleOriginalSourceSqlFault.Corrupt :
                    retainedHelperFault ?? phase;
                // The callbacks are private source-owner storage, never UI or
                // provider publication. Completed strict row facts survive a
                // later read/canonical/retirement failure as incomplete data.
                try
                {
                    if (metadata is null)
                    {
                        // Zero rows use only the original managed tuple checks;
                        // no parser, copy, native helper, or Capture admission.
                        retainActual(RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(
                            RuleOriginalSourceSqlReadState.Unavailable, maximumFormat, catalogSha,
                            null, null, null, fault, Array.Empty<RuleOriginalSourceSqlRow>(),sourceCatalogVersion));
                    }
                    else
                    {
                        var actual = metadata.Value;
                        // A genuine Capture cleanup failure seals that family.
                        // Derive only historical incomplete metadata from exact
                        // already validated receivers; never retry its helpers.
                        var invocation = preparedCandidate?.ActualProduced is not null
                        ? codec.PrepareKnownIncomplete(preparedCandidate, fault)
                        : codec.PrepareKnownIncomplete(maximumFormat!.Value, catalogSha!,
                            actual.Epoch, actual.Head, actual.Count, fault, preparedRows,sourceCatalogVersion);
                        try { retainActual(invocation.Invoke()); }
                        catch
                        {
                            if (invocation.ActualProduced is { } known) retainActual(known);
                            throw;
                        }
                    }
                }
                catch (Exception) { /* Keep the actual first error; no invalid candidate replaces known data. */ }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    // Only this isolated strict canonical decoder/encoder scope interprets its
    // declared malformed-data failures. Database/reader retirement never calls
    // this classifier, and an allocation/unknown failure is still a Read fault.
    private static RuleOriginalSourceSqlFault SourceSqlCanonicalFault(Exception error) =>
        error is RuleOriginalSourceSqlCodecRetirementException ? RuleOriginalSourceSqlFault.Read :
        error is InvalidDataException or DecoderFallbackException ? RuleOriginalSourceSqlFault.Corrupt : RuleOriginalSourceSqlFault.Read;

    // A canonical fingerprint of the exact validated catalog prefix and Rules
    // definitions. It is derived data after physical schema validation, never
    // a stored SQL header, native key binding or a migration acknowledgement.
    private static string SourceSqlCatalogFingerprint(ProfileSqlQuery source, int prefix, Action<string> retainActual)
    {
        var objects = new List<SelectedSchemaObject>();
        CaptureSelectedSchemaObjects(objects, "CREATE TABLE schema_migrations (id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);", 94);
        CaptureSelectedSchemaObjects(objects, SqliteSchema.RuleOriginalExecutionJournalMigrationSql, 94);
        CaptureSelectedSchemaObjects(objects, SqliteSchema.RuleOriginalPreviewCaptureMigrationSql, 95);
        CaptureSelectedSchemaObjects(objects, SqliteSchema.RuleOriginalUndoMigrationSql, 96);
        if (prefix is 118 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or 119 or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog)
        {
            objects.RemoveAll(value => value.Name == "rule_original_preview_captures" && value.Kind == "table");
            CaptureSelectedSchemaObjects(objects, SqliteSchema.BuildMailFutureRoutingPreview118TableSchema(), 118);
        }
        if(prefix is 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog)
        {
            objects.RemoveAll(value=>value.Name=="rule_original_executions" && value.Kind=="table");
            CaptureSelectedSchemaObjects(objects,SqliteSchema.BuildFutureRuleExecution119JournalSchema(),119);
            CaptureSelectedSchemaObjects(objects,SqliteSchema.FutureRuleExecutionMigrationSql,119);
        }
        var text = new StringBuilder("Tapal Rules source catalog v1\n");
        foreach (var migration in SqliteSchema.Migrations.Take(prefix)) SourceSqlCatalogField(text, migration.Id);
        foreach (var value in objects.Where(value => value.CatalogCount <= prefix).OrderBy(value => value.Name, StringComparer.Ordinal))
        {
            SourceSqlCatalogField(text, value.Name); SourceSqlCatalogField(text, value.Kind); SourceSqlCatalogField(text, value.Table);
            foreach (var token in value.Tokens) SourceSqlCatalogField(text, token);
        }
        var loan = source.Physical;
        var scope = ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(
            () => new SourceSqlCatalogBuffer(), loan);
        ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>? digest = null;
        ProfilePhysicalResourceScope<IncrementalHash>? hash = null;
        Exception? first = null;
        try
        {
            var catalogBytes = scope.Value.Bytes = Encoding.UTF8.GetBytes(text.ToString());
            digest = ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(
                () => new SourceSqlCatalogBuffer(), loan);
            var digestBytes = digest.Value.Bytes = new byte[32];
            hash = ProfilePhysicalResourceScope<IncrementalHash>.Create(
                () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), loan);
            hash.Value.AppendData(catalogBytes);
            if (hash.Value.GetHashAndReset(digestBytes) != digestBytes.Length)
                throw new InvalidOperationException("The source catalog digest is incomplete.");
            var produced = Convert.ToHexString(digestBytes).ToLowerInvariant();
            // The sole caller retains this exact known string in its existing
            // schema storage before fallible physical helper retirement.
            retainActual(produced);
            return produced;
        }
        catch (Exception error)
        {
            first = error; source.RecordBody(error); scope.RecordBodyFailure(error);
            digest?.RecordBodyFailure(error); hash?.RecordBodyFailure(error);
            throw;
        }
        finally
        {
            Exception? retirement = null;
            if (hash is not null) try { hash.Dispose(); } catch (Exception error) { retirement = error; }
            if (digest is not null) try { digest.Dispose(); } catch (Exception error) { retirement ??= error; }
            try { scope.Dispose(); } catch (Exception error) { retirement ??= error; }
            // All independent cached attempts run. Their exact failed resources
            // remain in the child loan; only an invocation without A exposes B.
            if (first is null && retirement is not null) ExceptionDispatchInfo.Capture(retirement).Throw();
        }
    }

    private static void SourceSqlCatalogField(StringBuilder output, string value)
    {
        output.Append(Encoding.UTF8.GetByteCount(value).ToString(System.Globalization.CultureInfo.InvariantCulture));
        output.Append(':'); output.Append(value); output.Append('\n');
        if (output.Length > SelectedSchemaSqlBudget) throw new InvalidDataException("Source catalog exceeds its finite budget.");
    }

    private static async Task ReadSourceSqlMetadataAsync(ProfileSqlQuery source,
        int maximumFormat, Action<(string Epoch, long Head, int Count)> retainActual,
        Action<RuleOriginalSourceSqlFault> retainFirstFaultClass, CancellationToken cancellationToken)
    {
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null;
        try
        {
            var countProjection = "SELECT 1 FROM rule_original_executions";
            if (maximumFormat >= 2) countProjection += " UNION ALL SELECT 1 FROM rule_original_preview_captures";
            if (maximumFormat >= 3) countProjection += " UNION ALL SELECT 1 FROM rule_original_undos";
            command = source.CreateCommand("""
                SELECT CASE WHEN typeof(database_epoch)='text' AND length(CAST(database_epoch AS BLOB))=32
                    AND instr(database_epoch,char(0))=0 THEN database_epoch ELSE NULL END,
                    CASE WHEN typeof(head_revision)='integer' AND head_revision>=0 THEN head_revision ELSE NULL END,
                    (SELECT COUNT(*) FROM (
                """ + countProjection + " LIMIT 1025)) FROM rule_original_journal_identity WHERE singleton=1 LIMIT 1;");
            rows = await command.ExecuteReaderAsync(cancellationToken);
            if (!await rows.ReadAsync(cancellationToken) || rows.IsDBNull(0) || rows.IsDBNull(1) || rows.IsDBNull(2))
                throw new SourceSqlMalformedException("Source SQL identity tuple is unavailable.");
            var epoch = rows.GetString(0); var head = rows.GetInt64(1); var count = rows.GetInt64(2);
            if (!IsLowerHex(epoch, 32) || head < 0 || count < 0)
                throw new SourceSqlMalformedException("Source SQL identity tuple is unsupported.");
            if (count > 1024) throw new SourceSqlCapacityException();
            // Exact prior schema validation proves singleton uniqueness. The
            // tuple is retained before any reader/command cleanup can fail.
            retainActual((epoch, head, (int)count));
        }
        catch (Exception error)
        {
            first = error; source.RecordBody(error);
            retainFirstFaultClass(error is SourceSqlCapacityException ? RuleOriginalSourceSqlFault.Capacity :
                error is SourceSqlMalformedException ? RuleOriginalSourceSqlFault.Corrupt : RuleOriginalSourceSqlFault.Read);
        }
        finally
        {
            if (rows is not null) try { await rows.DisposeAsync(); } catch (Exception error) { RetirementFailure(error); }
            if (command is not null) try { await command.DisposeAsync(); } catch (Exception error) { RetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        void RetirementFailure(Exception error)
        {
            if (first is null) { first = error; retainFirstFaultClass(RuleOriginalSourceSqlFault.Read); }
        }
    }

    private static string SourceSqlProjection(int maximumFormat,bool futureExecution=false)
    {
        var sql = """
            SELECT 1 AS format, execution_id AS id, database_epoch AS epoch, profile_fingerprint AS profile,
                request_fingerprint AS request, roster_sha256 AS roster_hash, roster_bytes AS roster,
                group_count AS group_total, action_count AS action_total, state, receipt_sha256 AS receipt_hash,
                receipt_bytes AS receipt, created_at_utc AS created, terminal_at_utc AS terminal,
                NULL AS captured, NULL AS source_id, NULL AS prior_id, NULL AS reserved, NULL AS ended, NULL AS reason
            FROM rule_original_executions
            """;
        if(futureExecution)sql=sql.Replace("SELECT 1 AS format",
            "SELECT CASE WHEN typeof(roster_format)='integer' AND roster_format IN(1,4) THEN roster_format ELSE 0 END AS format",
            StringComparison.Ordinal);
        if (maximumFormat >= 2) sql += "\n" + """
            UNION ALL SELECT CASE WHEN typeof(format_version)='integer' AND format_version IN (2,5) THEN format_version ELSE 0 END,
                execution_id, database_epoch, profile_fingerprint, request_fingerprint, capture_sha256, capture_bytes,
                group_count, action_count, state, NULL, NULL, created_at_utc, terminal_at_utc,
                disposition, NULL, NULL, NULL, NULL, NULL FROM rule_original_preview_captures
            """;
        if (maximumFormat >= 3) sql += "\n" + """
            UNION ALL SELECT 3, undo_id, database_epoch, profile_fingerprint, NULL, undo_sha256, undo_bytes,
                move_group_count, NULL, state, receipt_sha256, receipt_bytes, created_at_utc, terminal_at_utc,
                NULL, source_execution_id, prior_held_undo_id, reservation_revision, terminal_revision, held_reason FROM rule_original_undos
            """;
        return sql;
    }

    // Column names below are fixed private literals, never user input. Guard
    // every raw nullable value too; malformed optional columns must not become
    // apparently legitimate nulls after a CASE projection.
    private static string SourceSqlTextGuard(string column, int maximum, bool optional = false, int? exact = null, int unitBytes = 1)
    {
        var length = exact is null ? "BETWEEN 1 AND " + checked(maximum * unitBytes) : "=" + checked(exact.Value * unitBytes);
        var guard = "(typeof(" + column + ")='text' AND length(CAST(" + column + " AS BLOB)) " + length + " AND instr(" + column + ",char(0))=0)";
        return optional ? "(" + column + " IS NULL OR " + guard + ")" : guard;
    }
    private static string SourceSqlBlobGuard(string column, bool optional = false)
    {
        var guard = "(typeof(" + column + ")='blob' AND length(" + column + ") BETWEEN 1 AND 1048576)";
        return optional ? "(" + column + " IS NULL OR " + guard + ")" : guard;
    }
    private static string SourceSqlValidity(int unitBytes = 1,bool futureExecution=false) => string.Join(" AND ", new[]
    {
        futureExecution?"format IN (1,2,3,4,5)":"format IN (1,2,3,5)", SourceSqlTextGuard("id",32,exact:32,unitBytes:unitBytes), SourceSqlTextGuard("epoch",32,exact:32,unitBytes:unitBytes),
        SourceSqlTextGuard("profile",64,exact:64,unitBytes:unitBytes), SourceSqlTextGuard("roster_hash",64,exact:64,unitBytes:unitBytes), SourceSqlBlobGuard("roster"),
        "typeof(group_total)='integer' AND group_total BETWEEN CASE WHEN format IN (2,5) THEN 0 ELSE 1 END AND 256",
        "((format=3 AND request IS NULL AND action_total IS NULL) OR (format IN (1,2,4,5) AND " + SourceSqlTextGuard("request",64,exact:64,unitBytes:unitBytes) +
            " AND typeof(action_total)='integer' AND action_total BETWEEN CASE WHEN format IN (2,5) THEN 0 ELSE 1 END AND 4096))",
        "typeof(state)='text' AND state IN ('pending','held','acknowledged')",
        SourceSqlTextGuard("receipt_hash",64,true,64,unitBytes:unitBytes), SourceSqlBlobGuard("receipt",true),
        SourceSqlTextGuard("created",64,unitBytes:unitBytes), SourceSqlTextGuard("terminal",64,true,unitBytes:unitBytes),
        "((format IN (2,5) AND typeof(captured)='integer' AND captured IN (0,1)) OR (format NOT IN (2,5) AND captured IS NULL))",
        "((format IN (1,2,4,5) AND source_id IS NULL AND prior_id IS NULL AND reserved IS NULL AND ended IS NULL AND reason IS NULL) OR " +
            "(format=3 AND " + SourceSqlTextGuard("source_id",32,exact:32,unitBytes:unitBytes) + " AND " + SourceSqlTextGuard("prior_id",32,true,32,unitBytes:unitBytes) +
            " AND typeof(reserved)='integer' AND reserved>0 AND (ended IS NULL OR typeof(ended)='integer' AND ended>reserved) AND " + SourceSqlTextGuard("reason",8192,true,unitBytes:unitBytes) + "))"
    });

    private static async Task RequireSourceSqlAggregateBudgetAsync(ProfileSqlQuery source,
        int maximumFormat, int actualRows,bool futureExecution, Action<RuleOriginalSourceSqlFault> retainFirstFaultClass, CancellationToken cancellationToken)
    {
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null;
        try
        {
            // Exact TRSS0001 framing includes all optional markers/text/blob
            // lengths and metadata. Reserve its maximum fault-bearing header
            // (141 bytes) before materializing any row or payload. No prefix.
            var textColumns = new[] { "id", "epoch", "profile", "request", "roster_hash", "state", "receipt_hash", "created", "terminal", "source_id", "prior_id", "reason" };
            var size = "4+4+COALESCE(length(roster),0)+4+4+COALESCE(length(receipt),0)";
            foreach (var column in textColumns) size += "+4+" + source.SourceWireTextUpperMultiplier + "*COALESCE(length(CAST(" + column + " AS BLOB)),0)";
            size += "+1+CASE WHEN action_total IS NULL THEN 0 ELSE 4 END+1+CASE WHEN captured IS NULL THEN 0 ELSE 4 END" +
                "+1+CASE WHEN reserved IS NULL THEN 0 ELSE 8 END+1+CASE WHEN ended IS NULL THEN 0 ELSE 8 END";
            // Metadata already proved a complete same-snapshot count<=1024.
            // LIMIT1025 bounds the probe itself without accepting any prefix.
            // Invalid raw fields and actual valid-byte capacity are independent
            // columns in this one aggregate row; no over-budget sentinel.
            var valid = SourceSqlValidity(source.SourceTextUnitBytes,futureExecution);
            command = source.CreateCommand("SELECT COALESCE(SUM(CASE WHEN " + valid + " THEN 0 ELSE 1 END),0)," +
                "COALESCE(SUM(CASE WHEN " + valid + " THEN " + size + " ELSE 0 END),0)," +
                "COALESCE(SUM(CASE WHEN " + valid + " THEN group_total ELSE 0 END),0)," +
                "COALESCE(SUM(CASE WHEN " + valid + " THEN COALESCE(action_total,0) ELSE 0 END),0) FROM (" +
                SourceSqlProjection(maximumFormat,futureExecution) + " LIMIT 1025);");
            rows = await command.ExecuteReaderAsync(cancellationToken);
            if (!await rows.ReadAsync(cancellationToken) || rows.IsDBNull(0) || rows.IsDBNull(1))
                throw new SourceSqlMalformedException("Source SQL aggregate metadata is unavailable.");
            var invalidRows = rows.GetInt64(0); var bytes = rows.GetInt64(1);
            if (invalidRows < 0 || invalidRows > 1024 || bytes < 0 || invalidRows != 0)
                throw new SourceSqlMalformedException("Source SQL aggregate contains malformed raw fields.");
            if (bytes > RuleOriginalExecutionCodec.MaximumSourceSqlBytes - (futureExecution?145:141))
                throw new SourceSqlCapacityException();
            var groups = rows.GetInt64(2); var actions = rows.GetInt64(3);
            if (groups < 0 || groups > checked(256L * actualRows) ||
                actions < 0 || actions > checked(4096L * actualRows)) throw new SourceSqlMalformedException(
                    "Source SQL scalar cardinality differs from its complete metadata.");
            source.ReserveRulesModels(actualRows, bytes, groups, actions); // Before identities, raw rows or canonical models.
        }
        catch (Exception error)
        {
            first = error; source.RecordBody(error);
            retainFirstFaultClass(error is SourceSqlCapacityException ? RuleOriginalSourceSqlFault.Capacity :
                error is SourceSqlMalformedException ? RuleOriginalSourceSqlFault.Corrupt : RuleOriginalSourceSqlFault.Read);
        }
        finally
        {
            if (rows is not null) try { await rows.DisposeAsync(); } catch (Exception error) { RetirementFailure(error); }
            if (command is not null) try { await command.DisposeAsync(); } catch (Exception error) { RetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        void RetirementFailure(Exception error)
        {
            if (first is null) { first = error; retainFirstFaultClass(RuleOriginalSourceSqlFault.Read); }
        }
    }

    // The ordinary historical reader remains unchanged. This source-only
    // discovery uses the already proved complete aggregate/count and tags only
    // its actual identity checks; a database/read/retirement fault remains Read.
    private static async Task<IReadOnlyList<OriginalHistoryRowIdentity>> ReadSourceSqlIdentitiesAsync(
        ProfileSqlQuery source, int maximumFormat, int count,bool futureExecution,
        Action<RuleOriginalSourceSqlFault> retainFirstFaultClass, CancellationToken cancellationToken)
    {
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null;
        IReadOnlyList<OriginalHistoryRowIdentity>? result = null;
        try
        {
            command = source.CreateCommand("SELECT id,epoch,profile,COALESCE(request,roster_hash),roster_hash,format," +
                "CASE WHEN " + SourceSqlValidity(source.SourceTextUnitBytes,futureExecution) + " THEN 1 ELSE 0 END FROM (" + SourceSqlProjection(maximumFormat,futureExecution) +
                ") ORDER BY id COLLATE BINARY LIMIT 1025;");
            rows = await command.ExecuteReaderAsync(cancellationToken);
            var identities = new List<OriginalHistoryRowIdentity>(count);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            while (await rows.ReadAsync(cancellationToken))
            {
                if (rows.GetInt64(6) != 1 || identities.Count >= count)
                    throw new SourceSqlMalformedException("Source SQL identity discovery differs from its complete metadata.");
                for (var index = 0; index < 5; index++) if (rows.IsDBNull(index))
                    throw new SourceSqlMalformedException("Source SQL identity discovery contains null identity data.");
                var identity = new OriginalHistoryRowIdentity(rows.GetString(0), rows.GetString(1), rows.GetString(2),
                    rows.GetString(3), rows.GetString(4), rows.GetInt32(5));
                if (!IsLowerHex(identity.Id, 32) || !IsLowerHex(identity.Epoch, 32) || !IsLowerHex(identity.Profile, 64) ||
                    !IsLowerHex(identity.RequestHash, 64) || !IsLowerHex(identity.RosterHash, 64) || !ids.Add(identity.Id))
                    throw new SourceSqlMalformedException("Source SQL identity discovery contains ambiguous identity data.");
                identities.Add(identity);
            }
            if (identities.Count != count)
                throw new SourceSqlMalformedException("Source SQL identity discovery is incomplete.");
            result = identities.AsReadOnly();
        }
        catch (Exception error)
        {
            first = error; source.RecordBody(error);
            retainFirstFaultClass(error is SourceSqlMalformedException ? RuleOriginalSourceSqlFault.Corrupt : RuleOriginalSourceSqlFault.Read);
        }
        finally
        {
            if (rows is not null) try { await rows.DisposeAsync(); } catch (Exception error) { RetirementFailure(error); }
            if (command is not null) try { await command.DisposeAsync(); } catch (Exception error) { RetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
        void RetirementFailure(Exception error)
        {
            if (first is null) { first = error; retainFirstFaultClass(RuleOriginalSourceSqlFault.Read); }
        }
    }

    private static async Task ReadSourceSqlRowAsync(ProfileSqlQuery source,
        OriginalHistoryRowIdentity identity, string epoch, long head,bool futureExecution,
        Action<RuleOriginalSourceSqlOriginal, RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlOriginal>> retainActual,
        Action<RuleOriginalSourceSqlFault> retainFirstFaultClass, CancellationToken cancellationToken)
    {
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null;
        byte[]? roster = null; byte[]? receipt = null;
        ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>? rosterScope = null, receiptScope = null;
        var producerFaultClass = RuleOriginalSourceSqlFault.Read;
        try
        {
            command = source.CreateCommand("SELECT format,CAST(id AS BLOB),CAST(epoch AS BLOB),CAST(profile AS BLOB),CAST(request AS BLOB),CAST(roster_hash AS BLOB),roster,group_total,action_total,CAST(state AS BLOB)," +
                "CAST(receipt_hash AS BLOB),receipt,CAST(created AS BLOB),CAST(terminal AS BLOB),captured,CAST(source_id AS BLOB),CAST(prior_id AS BLOB),reserved,ended,CAST(reason AS BLOB),CASE WHEN " +
                SourceSqlValidity(source.SourceTextUnitBytes,futureExecution) + " THEN 1 ELSE 0 END FROM (" + SourceSqlProjection(identity.Format,futureExecution) +
                ") WHERE format=$format AND id=$id COLLATE BINARY LIMIT 1;");
            command.AddParameter("$format", identity.Format); command.AddParameter("$id", identity.Id);
            rows = await command.ExecuteReaderAsync(cancellationToken);
            if (!await rows.ReadAsync(cancellationToken) || rows.GetInt64(20) != 1)
                throw new SourceSqlMalformedException("Source SQL row is missing or malformed.");
            // Retain each memory-only buffer owner in the actual SQL child loan
            // before the provider can return an array. The field receives the
            // exact array before any later strict decoding or registration.
            rosterScope = ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(
                () => new SourceSqlCatalogBuffer(), source.Physical);
            roster = rosterScope.Value.Bytes = rows.GetByteArray(6);
            if (!rows.IsDBNull(11))
            {
                receiptScope = ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(
                    () => new SourceSqlCatalogBuffer(), source.Physical);
                receipt = receiptScope.Value.Bytes = rows.GetByteArray(11);
            }
            string? Text(int column)
            {
                if (rows.IsDBNull(column)) return null;
                var scope = ProfilePhysicalResourceScope<SourceSqlCatalogBuffer>.Create(
                    () => new SourceSqlCatalogBuffer(), source.Physical);
                Exception? textFailure = null;
                try
                {
                    scope.Value.Bytes = rows.GetByteArray(column);
                    var maximum = column switch { 1 or 2 or 15 or 16 => 32, 9 => 12, 19 => 8192, _ => 64 };
                    return source.DecodeSourceText(scope.Value.Bytes, maximum);
                }
                catch (Exception error)
                {
                    textFailure = error; source.RecordBody(error); scope.RecordBodyFailure(error);
                    if (error is DecoderFallbackException) producerFaultClass = RuleOriginalSourceSqlFault.Corrupt;
                    throw;
                }
                finally
                {
                    try { scope.Dispose(); }
                    catch (Exception) when (textFailure is not null) { /* Keep this exact strict decode/read A; the actual loan retains zeroing B. */ }
                }
            }
            int? Integer(int column) => rows.IsDBNull(column) ? null : rows.GetInt32(column);
            long? Revision(int column) => rows.IsDBNull(column) ? null : rows.GetInt64(column);
            var raw = new RuleOriginalSourceSqlRow(rows.GetInt32(0), Text(1)!, Text(2)!, Text(3)!,
                Text(4), Text(5)!, Array.AsReadOnly(roster), rows.GetInt32(7), Integer(8), Text(9)!,
                Text(10), receipt is null ? null : Array.AsReadOnly(receipt), Text(12)!, Text(13),
                Integer(14) is { } disposition ? (RuleOriginalPreviewCaptureDisposition)disposition : null,
                Text(15), Text(16), Revision(17), Revision(18), Text(19));
            if (raw.ExecutionId != identity.Id || raw.DatabaseEpoch != identity.Epoch || raw.ProfileFingerprint != identity.Profile ||
                raw.RosterSha256 != identity.RosterHash || (raw.StoredRequestFingerprint ?? raw.RosterSha256) != identity.RequestHash)
                throw new SourceSqlMalformedException("Source SQL row differs from the same-snapshot identity discovery.");
            RuleOriginalSourceSqlOriginal closed;
            var invocation = source.Codec.PrepareCaptureOriginal(raw, epoch, head);
            try { closed = invocation.Invoke(); }
            catch (Exception error)
            {
                if (invocation.ActualProduced is { } known) retainActual(known, invocation);
                source.RecordBody(error);
                producerFaultClass = SourceSqlCanonicalFault(error);
                throw;
            }
            producerFaultClass = RuleOriginalSourceSqlFault.Read;
            retainActual(closed, invocation); // Exact strict full fact and actual receiver before row/command retirement.
        }
        catch (Exception error)
        {
            first = error; source.RecordBody(error);
            retainFirstFaultClass(error is SourceSqlMalformedException ? RuleOriginalSourceSqlFault.Corrupt : producerFaultClass);
        }
        finally
        {
            if (rows is not null) try { await rows.DisposeAsync(); } catch (Exception error) { RetirementFailure(error); }
            if (command is not null) try { await command.DisposeAsync(); } catch (Exception error) { RetirementFailure(error); }
            // Record the exact row invocation's A before either cached zeroing
            // attempt. A cleanup B is kept in its actual child loan and cannot
            // release the connection/lifecycle or replace an earlier body A.
            if (first is not null) { rosterScope?.RecordBodyFailure(first); receiptScope?.RecordBodyFailure(first); }
            if (rosterScope is not null) try { rosterScope.Dispose(); } catch (Exception error) { RetirementFailure(error); }
            if (receiptScope is not null) try { receiptScope.Dispose(); } catch (Exception error) { RetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        void RetirementFailure(Exception error)
        {
            if (first is null) { first = error; retainFirstFaultClass(RuleOriginalSourceSqlFault.Read); }
        }
    }
}
