using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // This describes an actual owned startup check, not a native/file lease.
    private int filesSearchIndexStartupBaseline;
    // The original startup retains known optional refusal separately from SQL/cleanup
    // failure. These managed facts do not grant a native/profile or migration lease.
    private enum FilesIndexStartupDisposition
    { Unobserved, Verified, Disabled, StateRefused, CapacityRefused, BaseProjectionRefused, TrustRefused }
    private sealed class FilesIndexStartupObservation
    {
        internal FilesIndexStartupDisposition Disposition;
        internal SqliteTransaction? Transaction;
        internal Task<FilesIndexStartupDisposition>? OriginalBody;
        internal Task? CommitTask, RollbackTask;
        internal ValueTask? TransactionRetirement;
        internal bool TrustRevocationEntered, TrustRevocationReturned, CommitEntered, CommitReturned,
            RollbackEntered, RollbackReturned, TransactionRetirementReturned, ReturnObserved;
        internal SqliteCommand? IntegrityCommand;
        internal Task<int>? IntegrityTask;
        internal ValueTask? IntegrityRetirement;
        internal bool IntegrityReturned, IntegrityRetirementReturned;
        internal Exception? IntegrityRefusal, FirstFailure, RollbackFailure,
            TransactionRetirementFailure, IntegrityRetirementFailure;
    }
    private FilesIndexStartupObservation? filesSearchIndexStartupObservation;
    public string FilesSearchIndexStartupStatus =>
        (filesSearchIndexStartupObservation?.Disposition ?? FilesIndexStartupDisposition.Unobserved).ToString();
    public bool IsFilesSearchIndexTrustedAtStartup =>
        Volatile.Read(ref filesSearchIndexStartupBaseline) == 1 &&
        filesSearchIndexStartupObservation?.Disposition == FilesIndexStartupDisposition.Verified;
    private sealed record FilesSearchIndexSnapshot(bool Trusted, string Generation,
        string DefinitionSha256, int TokenizerVersion, int QueryVersion);
    private static InvalidDataException FilesIndexHeld() =>
        new("The selected Files text index has no verified source baseline. Its original data was preserved.");
    private static readonly (string Name, string Kind, string Table, string TokenSha)[] FilesIndexObjects =
    [
        ("files_search_documents", "table", "files_search_documents", "f96001970db9732e824a716dde83bd88c861101ec20dd3b4a518db9b6e5be11f"),
        ("ix_files_search_documents_message", "index", "files_search_documents", "4074a8f7d99a5e88e37336977c78c44bbd035af358b5550530ee6f9a53a3ef43"),
        ("files_search_index_state", "table", "files_search_index_state", "8a0193a53221a80938e41bbeb4f70a6a659b0173ad31b014288997098db2fa89"),
        ("files_search_fts", "table", "files_search_fts", "107224448ba0a4c0d00c871fa2d3c35469079e4c9afac7bf3b6dc4136429b87b"),
        ("files_search_documents_identity_immutable", "trigger", "files_search_documents", "be743ca48a63d579aa9a1048f67d066f743f8860d0349b638463aff80b72c4de"),
        ("files_search_documents_insert", "trigger", "files_search_documents", "f4f468a5698e4f86dec9fea35e9a69b1cfc6c9ad0dbdc4d3d63a2105fbe378c8"),
        ("files_search_documents_update", "trigger", "files_search_documents", "2987ac5726b7527805374056f7c4a279f9da8b7419584d7b9dcf43c6c0fe30ef"),
        ("files_search_documents_delete", "trigger", "files_search_documents", "e22eee427a91e167a849c777ac7eccb78d10080dd10885ff44ad608c6b69483a"),
        ("files_search_attachments_rowid_update_guard", "trigger", "attachments", "05ac35b2fb7691fe82a4f5bf0d2a164b4d9e47d7dbf51e4184fce54760fbc0f3"),
        ("files_search_messages_rowid_update_guard", "trigger", "messages", "ce69016e487efd96c02c4ae808eb7c7d1fcdde61b3677a09dfa9bd394fc8e53a"),
        ("files_search_attachments_insert_preimage", "trigger", "attachments", "41955632a76628600f291d04e370d5f6ca48b2c1cd7c1f030b8128ed36fe1d41"),
        ("files_search_attachments_update_preimage", "trigger", "attachments", "af878833f20f71ce992c4cf58893216d2fb37775493ea4621b074d1e9ba0a4a6"),
        ("files_search_attachments_delete_preimage", "trigger", "attachments", "d3ed4bd2286fd809ef023492d4a6e481618b2248d200f3a75159b907d495ee48"),
        ("files_search_attachments_insert", "trigger", "attachments", "e42ce1d3903779134844720dab68fdcc096a542a9e67911562091499d7cf7d08"),
        ("files_search_attachments_update", "trigger", "attachments", "14cf8ddd466ba59460b6b73abab736472833dc6feb317cd8c41f334735f31a7b"),
        ("files_search_attachments_delete", "trigger", "attachments", "00b8a4d02c41394544bd8700d9c37988adf8d4b47e49f6d67c47b5b772c31946"),
        ("files_search_messages_insert_capacity", "trigger", "messages", "514108d4393f681fef492eca44cb242ef5f62f49bac7275a42bac6fd29d37959"),
        ("files_search_messages_update_capacity", "trigger", "messages", "f851ac6ac083e13dfd13399d0170acc521c47a0bb5c2012a54f27e0da352ecac"),
        ("files_search_messages_delete_capacity", "trigger", "messages", "61e570aafa8d245f08aba7cb742beeb38eb389cd97e50d053bcc70b91c7f33d1"),
        ("files_search_messages_insert", "trigger", "messages", "2566af36c124d717015c0e9a0076105048ebd7db9bf5cb6387252858f57a63ab"),
        ("files_search_messages_update", "trigger", "messages", "46b0a85c8f01e62160e452fa54c2e94cc6bb94d3c5190433f8e2d20e537acc80"),
        ("files_search_messages_delete", "trigger", "messages", "abdc07633b23082e61958e1a679d3979fb24016642f49fda8ede7550cc04b972"),
    ];
    // Bound one startup baseline; never rebuild or run rank-1 validation per keystroke.
    // These are proposed Files budgets, not an existing profile acceptance claim.
    private const long FilesIndexMaximumDocuments = 1_000_000;
    private const long FilesIndexMaximumTermBytes = 256L * 1024 * 1024;
    private const string FilesIndexExactBaseEquality = """
        NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (1=1) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE (1=1) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender))
        """;

    private async Task EstablishFilesSearchIndexStartupBaselineAsync(SqliteConnection connection, CancellationToken ct)
    {
        Volatile.Write(ref filesSearchIndexStartupBaseline, 0);
        var original = new FilesIndexStartupObservation();
        filesSearchIndexStartupObservation = original; // Before actual SQL/resource entry.
        SqliteTransaction? transaction = null;
        try
        {
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
            original.Transaction = transaction;
            var body = EstablishOriginalAsync(); original.OriginalBody = body;
            original.Disposition = await body.ConfigureAwait(false);
            if (original.Disposition == FilesIndexStartupDisposition.StateRefused)
            {
                // No index write entered. An actual returned rollback, not a Task
                // flag, releases this optional read-only refusal transaction.
                original.RollbackEntered = true;
                original.RollbackTask = transaction.RollbackAsync(CancellationToken.None);
                await original.RollbackTask.ConfigureAwait(false); original.RollbackReturned = true;
            }
            else
            {
                // Capacity/projection/trust refusal commits only the original
                // derived changes and verified trust=0; it never writes base data.
                original.CommitEntered = true;
                original.CommitTask = transaction.CommitAsync(ct);
                await original.CommitTask.ConfigureAwait(false); original.CommitReturned = true;
            }
        }
        catch (Exception error)
        {
            original.FirstFailure = error;
            if (original.RollbackEntered && !original.RollbackReturned) original.RollbackFailure = error;
            ProfileMutationDomain.RecordCurrentBodyFailure(error); RecordCompletionSqlBodyFailure(connection, error);
            if (transaction is not null && !original.CommitReturned && !original.RollbackReturned)
            {
                try
                {
                    // Once only: never retry an already-entered failed rollback.
                    if (!original.RollbackEntered)
                    {
                        original.RollbackEntered = true;
                        original.RollbackTask = transaction.RollbackAsync(CancellationToken.None);
                        await original.RollbackTask.ConfigureAwait(false); original.RollbackReturned = true;
                    }
                }
                catch (Exception later)
                { original.RollbackFailure = later; RecordCompletionSqlRetirementFailure(connection, later); }
            }
        }
        finally
        {
            if (transaction is not null)
            {
                try
                {
                    var retirement = RetireProfileSqlResourceAsync(transaction);
                    original.TransactionRetirement = retirement;
                    await retirement.ConfigureAwait(false); original.TransactionRetirementReturned = true;
                }
                catch (Exception error)
                {
                    original.TransactionRetirementFailure = error; original.FirstFailure ??= error;
                    RecordCompletionSqlRetirementFailure(connection, error);
                }
            }
        }
        if (original.FirstFailure is not null) ExceptionDispatchInfo.Capture(original.FirstFailure).Throw();
        // All invoked SQL/commit-or-rollback and resource tails have actually
        // returned. Known optional refusals leave the process prefix fence closed.
        original.ReturnObserved = true;
        if (original.Disposition == FilesIndexStartupDisposition.Verified)
            Volatile.Write(ref filesSearchIndexStartupBaseline, 1);

        async Task<FilesIndexStartupDisposition> EstablishOriginalAsync()
        {
            if (!await ReadFilesSearchIndexDefinitionMatchAsync(connection, transaction!, ct).ConfigureAwait(false))
                // No earlier current caller proves maintenance/table/FTS definitions.
                // Keep every mismatch mandatory; a future catalog check is not used here.
                throw new InvalidDataException("The selected Files search schema definitions are unknown or changed; mailbox startup is held.");
            var before = await ReadFilesSearchIndexSnapshotAsync(connection, transaction!, ct).ConfigureAwait(false);
            if (before is null) return FilesIndexStartupDisposition.StateRefused;
            // Exact definition and state are already observed. Revoke the old
            // persisted posting trust before optional derived repair/validation.
            original.TrustRevocationEntered = true;
            await ExecuteSelectedMigrationCommandAsync(connection, transaction!,
                "UPDATE files_search_index_state SET trusted=0,generation=lower(hex(randomblob(16))) WHERE singleton=1;", ct).ConfigureAwait(false);
            original.TrustRevocationReturned = true;
            var rows = await ScalarAsync<long>(connection,
                "SELECT COUNT(*) FROM (SELECT a.id FROM attachments a JOIN messages m ON m.id=a.message_id LIMIT 1000001);", ct, transaction).ConfigureAwait(false);
            var documents = await ScalarAsync<long>(connection,
                "SELECT COUNT(*) FROM (SELECT document_id FROM files_search_documents LIMIT 1000001);", ct, transaction).ConfigureAwait(false);
            if (rows > FilesIndexMaximumDocuments || documents > FilesIndexMaximumDocuments)
                return FilesIndexStartupDisposition.CapacityRefused;
            var bytes = await ScalarAsync<long>(connection, """
                SELECT COALESCE(SUM(length(CAST(a.file_name AS BLOB))+length(CAST(a.content_type AS BLOB))+
                    length(CAST(m.subject AS BLOB))+length(CAST(m.from_address AS BLOB))),0)
                FROM attachments a JOIN messages m ON m.id=a.message_id;
                """, ct, transaction).ConfigureAwait(false);
            if (bytes < 0 || bytes > FilesIndexMaximumTermBytes) return FilesIndexStartupDisposition.CapacityRefused;
            if (!before.Trusted)
            {
                // Original reconciliation changes derived documents only while
                // trusted=0 makes the original posting triggers skip FTS writes.
                await ExecuteSelectedMigrationCommandAsync(connection, transaction, """
                    DELETE FROM files_search_documents WHERE NOT EXISTS(
                        SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                        WHERE a.id IS files_search_documents.attachment_id AND a.message_id IS files_search_documents.message_id);
                    UPDATE files_search_documents SET
                        file_name=(SELECT a.file_name FROM attachments a WHERE a.id IS files_search_documents.attachment_id),
                        content_type=(SELECT a.content_type FROM attachments a WHERE a.id IS files_search_documents.attachment_id),
                        message_subject=(SELECT m.subject FROM messages m WHERE m.id IS files_search_documents.message_id),
                        sender=(SELECT m.from_address FROM messages m WHERE m.id IS files_search_documents.message_id)
                    WHERE file_name IS NOT (SELECT a.file_name FROM attachments a WHERE a.id IS files_search_documents.attachment_id)
                        OR content_type IS NOT (SELECT a.content_type FROM attachments a WHERE a.id IS files_search_documents.attachment_id)
                        OR message_subject IS NOT (SELECT m.subject FROM messages m WHERE m.id IS files_search_documents.message_id)
                        OR sender IS NOT (SELECT m.from_address FROM messages m WHERE m.id IS files_search_documents.message_id);
                    INSERT INTO files_search_documents(attachment_id,message_id,file_name,content_type,message_subject,sender)
                    SELECT a.id,a.message_id,a.file_name,a.content_type,m.subject,m.from_address
                    FROM attachments a JOIN messages m ON m.id=a.message_id
                    WHERE NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id)
                    ORDER BY a.id COLLATE BINARY;
                    """, ct).ConfigureAwait(false);
            }
            if (await ScalarAsync<long>(connection, "SELECT CASE WHEN " + FilesIndexExactBaseEquality + " THEN 1 ELSE 0 END;", ct, transaction).ConfigureAwait(false) != 1)
                return FilesIndexStartupDisposition.BaseProjectionRefused;
            if (!options.EnableFullTextSearch) return FilesIndexStartupDisposition.Disabled;
            if (!before.Trusted)
                await ExecuteSelectedMigrationCommandAsync(connection, transaction!,
                    "INSERT INTO files_search_fts(files_search_fts) VALUES('rebuild');", ct).ConfigureAwait(false);
            // Only this exact FTS rank1 consistency error is optional; ordinary
            // SQL/base corruption, cancellation and every cleanup fault still throw.
            if (!await ObserveFilesSearchIndexIntegrityAsync(connection, transaction!, original, ct).ConfigureAwait(false))
                return FilesIndexStartupDisposition.TrustRefused;
            await ExecuteSelectedMigrationCommandAsync(connection, transaction!,
                "UPDATE files_search_index_state SET trusted=1,generation=lower(hex(randomblob(16))) WHERE singleton=1;", ct).ConfigureAwait(false);
            var after = await ReadFilesSearchIndexSnapshotAsync(connection, transaction!, ct).ConfigureAwait(false);
            if (after is not { Trusted: true } || after.Generation == before.Generation)
            {
                // A known post-state refusal must not commit trusted=1.
                await ExecuteSelectedMigrationCommandAsync(connection, transaction!,
                    "UPDATE files_search_index_state SET trusted=0,generation=lower(hex(randomblob(16))) WHERE singleton=1;", ct).ConfigureAwait(false);
                return FilesIndexStartupDisposition.TrustRefused;
            }
            return FilesIndexStartupDisposition.Verified;
        }
    }

    private async Task<bool> ObserveFilesSearchIndexIntegrityAsync(SqliteConnection connection,
        SqliteTransaction transaction, FilesIndexStartupObservation original, CancellationToken ct)
    {
        SqliteCommand? command = null; Exception? first = null;
        try
        {
            command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
            original.IntegrityCommand = command; command.Transaction = transaction;
            command.CommandText = "INSERT INTO files_search_fts(files_search_fts,rank) VALUES('integrity-check',1);";
            var actual = command.ExecuteNonQueryAsync(ct); original.IntegrityTask = actual;
            await actual.ConfigureAwait(false); original.IntegrityReturned = true;
        }
        catch (SqliteException error) when (command is not null && original.IntegrityTask is not null &&
            error.SqliteErrorCode == 11 && error.SqliteExtendedErrorCode == 267)
        {
            // SQLITE_CORRUPT_VTAB from THIS issued integrity command is retained
            // as index inconsistency; no other corruption code is made optional.
            original.IntegrityRefusal = error;
        }
        catch (Exception error)
        { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); RecordCompletionSqlBodyFailure(connection, error); }
        finally
        {
            if (command is not null)
            {
                try
                {
                    var retirement = RetireProfileSqlResourceAsync(command); original.IntegrityRetirement = retirement;
                    await retirement.ConfigureAwait(false); original.IntegrityRetirementReturned = true;
                }
                catch (Exception error)
                {
                    original.IntegrityRetirementFailure = error;
                    first ??= original.IntegrityRefusal ?? error; // Preserve actual body A before later cleanup B.
                    RecordCompletionSqlRetirementFailure(connection, error);
                }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return original.IntegrityReturned;
    }

    private async Task<FilesSearchIndexSnapshot> RequireFilesSearchIndexSnapshotAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        if (!initialized || Volatile.Read(ref filesSearchIndexStartupBaseline) != 1) throw FilesIndexHeld();
        var value = await ReadFilesSearchIndexSnapshotAsync(connection, transaction, ct).ConfigureAwait(false);
        if (value is not { Trusted: true }) throw FilesIndexHeld();
        return value;
    }
    private async Task RequireSameFilesSearchIndexSnapshotAsync(SqliteConnection connection,
        SqliteTransaction transaction, FilesSearchIndexSnapshot expected, CancellationToken ct)
    {
        var actual = await RequireFilesSearchIndexSnapshotAsync(connection, transaction, ct).ConfigureAwait(false);
        if (actual != expected) throw FilesIndexHeld();
    }
    private async Task<FilesSearchIndexSnapshot?> ReadFilesSearchIndexSnapshotAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        SqliteCommand? command = null; SqliteDataReader? reader = null;
        Exception? first = null; FilesSearchIndexSnapshot? known = null;
        try
        {
            command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand());
            command.Transaction=transaction; command.CommandText="""
                SELECT trusted,generation,definition_version,tokenizer_version,query_version,
                    typeof(trusted),typeof(generation),length(CAST(generation AS BLOB))
                FROM files_search_index_state WHERE singleton=1 LIMIT 2;
                """;
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetString(5)=="integer" && reader.GetString(6)=="text" &&
                reader.GetInt64(7)==32 && reader.GetInt64(0) is >=0 and <=1 && reader.GetInt64(2)==1 && reader.GetInt64(3)==1 && reader.GetInt64(4)==1)
            {
                var token=reader.GetString(1);
                if (IsValidMessageIncarnation(token))
                    known=new(reader.GetInt64(0)==1,token,SqliteSchema.FilesSearchIndexDefinitionSha256,1,1);
                if (await reader.ReadAsync(ct).ConfigureAwait(false)) known=null;
            }
        }
        catch (Exception error) { first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error); RecordCompletionSqlBodyFailure(connection,error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false); }
                catch (Exception error) { first ??=error; RecordCompletionSqlRetirementFailure(connection,error); }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); }
                catch (Exception error) { first ??=error; RecordCompletionSqlRetirementFailure(connection,error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return known;
    }
    private async Task<bool> ReadFilesSearchIndexDefinitionMatchAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        SqliteCommand? command=null; SqliteDataReader? reader=null; Exception? first=null;
        var observed=new HashSet<string>(StringComparer.Ordinal); long bytes=0; var matches=true;
        try
        {
            command=AcquireProfileSqlPhysicalResource(() => connection.CreateCommand()); command.Transaction=transaction;
            command.CommandText="""
                SELECT name,type,tbl_name,sql,typeof(sql),length(CAST(sql AS BLOB)) FROM sqlite_schema
                WHERE name GLOB 'files_search_*' OR name='ix_files_search_documents_message'
                ORDER BY name COLLATE BINARY LIMIT 64;
                """;
            reader=await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (observed.Count>=63 || reader.GetString(4)!="text" || reader.GetInt64(5) is <1 or >65536) { matches=false; break; }
                bytes=checked(bytes+reader.GetInt64(5)); if(bytes>256*1024) { matches=false; break; }
                var name=reader.GetString(0); if(!observed.Add(name)) { matches=false; break; }
                var expected=FilesIndexObjects.SingleOrDefault(x=>x.Name==name);
                if(expected.Name is null)
                {
                    if (name is not ("files_search_fts_data" or "files_search_fts_idx" or "files_search_fts_docsize" or "files_search_fts_config") ||
                        reader.GetString(1)!="table" || reader.GetString(2)!=name) { matches=false; break; }
                }
                else if(reader.GetString(1)!=expected.Kind || reader.GetString(2)!=expected.Table ||
                    ProfileSqlTokenSha(reader.GetString(3))!=expected.TokenSha) { matches=false; break; }
            }
            if(FilesIndexObjects.Any(x=>!observed.Contains(x.Name)) ||
                new[]{"data","idx","docsize","config"}.Any(x=>!observed.Contains("files_search_fts_"+x))) matches=false;
        }
        catch(Exception error){first=error;ProfileMutationDomain.RecordCurrentBodyFailure(error);RecordCompletionSqlBodyFailure(connection,error);}
        finally
        {
            if(reader is not null) try{await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false);}catch(Exception error){first??=error;RecordCompletionSqlRetirementFailure(connection,error);}
            if(command is not null) try{await RetireProfileSqlResourceAsync(command).ConfigureAwait(false);}catch(Exception error){first??=error;RecordCompletionSqlRetirementFailure(connection,error);}
        }
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        return matches;
    }
}
