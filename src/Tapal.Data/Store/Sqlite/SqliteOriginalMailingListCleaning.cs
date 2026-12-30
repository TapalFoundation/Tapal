using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<OriginalMailingListCleaningCohort> ReadOriginalMailingListCleaningCohortAsync(
        OriginalMailingListCleaningScope scope, CancellationToken cancellationToken) =>
        ReadOriginalMailingListCleaningCohortCoreAsync(scope, cancellationToken, publishedHeaders: false);

    public Task<OriginalMailingListCleaningCohort> ReadOriginalMailingListCleaningPublishedCohortAsync(
        OriginalMailingListCleaningScope scope, CancellationToken cancellationToken) =>
        ReadOriginalMailingListCleaningCohortCoreAsync(scope, cancellationToken, publishedHeaders: true);

    private async Task<OriginalMailingListCleaningCohort> ReadOriginalMailingListCleaningCohortCoreAsync(
        OriginalMailingListCleaningScope scope, CancellationToken cancellationToken, bool publishedHeaders)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var output = new OriginalCleaningOutputAdmission { IncludePublishedHeaders = publishedHeaders };
        // Fixed destinations precede scope normalization/Guid formatting too.
        if (!output.Charge(32768, 16384)) return CleaningCohortHeld(scope, output.Failure);
        var captured = scope with { };
        if (!ValidOriginalCleaningScope(captured))
            return CleaningCohortHeld(captured, OriginalMailingListCleaningDisposition.Unavailable);
        // SAME original mail-window lease, initialization, read snapshot, physical
        // resources and full Task. This is not a second reader or Search sample.
        var result = await Task.Run(() => ReadMailWindowCoreAsync(new(
            new FolderMailQueryWindowScope(captured.AccountId, captured.SourceFolderId),
            OriginalMailingListCleaningLimits.MaximumCompleteRows), captured, cancellationToken, output), cancellationToken);
        return result.Cleaning ?? CleaningCohortHeld(captured, OriginalMailingListCleaningDisposition.Unavailable);
    }

    public async Task<OriginalMailingListCleaningRoutes> ReadOriginalMailingListCleaningRoutesAsync(
        OriginalMailingListCleaningScope scope, string destinationFolderId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var output = new OriginalCleaningOutputAdmission();
        if (!output.Charge(32768, 16384) || !ValidOriginalCleaningScope(scope) ||
            !IsProviderFetchIdentity(destinationFolderId) || destinationFolderId == scope.SourceFolderId)
            return new(OriginalMailingListCleaningDisposition.Unavailable, scope, null, destinationFolderId, []);
        var captured = scope with { };
        var result = await Task.Run(() => ReadMailWindowCoreAsync(new(
            new FolderMailQueryWindowScope(captured.AccountId, captured.SourceFolderId), 2),
            captured, cancellationToken, output, destinationFolderId), cancellationToken);
        return result.Routes ?? new(OriginalMailingListCleaningDisposition.Unavailable,
            captured, null, destinationFolderId, []);
    }

    private async Task<OriginalMailingListCleaningRoutes> ReadOriginalCleaningRoutesInSnapshotAsync(
        SqliteConnection connection, SqliteTransaction transaction, OriginalMailingListCleaningScope scope,
        string destination, OriginalCleaningOutputAdmission output, CancellationToken token)
    {
        OriginalMailingListCleaningRoutes Held(OriginalMailingListCleaningDisposition reason) =>
            new(reason, scope, null, destination, []);
        var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, token);
        if (identity is null) return Held(OriginalMailingListCleaningDisposition.Unavailable);
        if (options.RequiredExistingProfile is { } selected && selected.DatabaseEpoch != identity.Value.Epoch ||
            !await MatchesOriginalCleaningScopeAsync(connection, transaction, scope, token))
            return Held(OriginalMailingListCleaningDisposition.SourceChanged);
        // Metadata precedes every field in the original seven-column folder
        // materializer, including the optional provider path and count scalars.
        var stamps = await ReadLocalProfileRowsAsync(connection, transaction, """
            SELECT typeof(id),length(CAST(id AS BLOB)),typeof(account_id),length(CAST(account_id AS BLOB)),
                typeof(name),length(CAST(name AS BLOB)),typeof(kind),length(CAST(kind AS BLOB)),kind,
                typeof(provider_path),length(CAST(provider_path AS BLOB)),
                typeof(total_count),total_count,typeof(unread_count),unread_count
            FROM folders WHERE account_id COLLATE BINARY=$account
                AND (id COLLATE BINARY=$source OR id COLLATE BINARY=$destination) ORDER BY id LIMIT 3;
            """, reader => {
                var lengths = new long[5];
                int[] typeAt = [0,2,4,6,9]; int[] sizeAt = [1,3,5,7,10];
                for (var i = 0; i < typeAt.Length; i++)
                {
                    if (reader.GetFieldType(typeAt[i]) != typeof(string)) return false;
                    var type = reader.GetString(typeAt[i]);
                    if (i == 4 && type == "null" && reader.IsDBNull(sizeAt[i])) continue;
                    if (type != "text" || reader.GetFieldType(sizeAt[i]) != typeof(long)) return false;
                    var length = reader.GetInt64(sizeAt[i]);
                    if (length < 0 || length > SelectedOriginalMessageReadLimits.Default.MaximumFieldEncodedBytes ||
                        i == 3 && length > 128) return false;
                    lengths[i] = length;
                }
                if (!output.Charge(checked(8 * lengths.Sum() + 4096), checked(8 * lengths.Sum() + 2048))) return false;
                if (reader.GetFieldType(8) != typeof(string) ||
                    !Enum.TryParse<WellKnownFolder>(reader.GetString(8), out var kind) || !Enum.IsDefined(kind) ||
                    reader.GetString(11) != "integer" || reader.GetString(13) != "integer" ||
                    reader.GetFieldType(12) != typeof(long) || reader.GetFieldType(14) != typeof(long)) return false;
                var total = reader.GetInt64(12); var unread = reader.GetInt64(14);
                return total >= 0 && unread >= 0 && unread <= total;
            }, 3, token, [("$account", scope.AccountId), ("$source", scope.SourceFolderId), ("$destination", destination)]);
        if (stamps.Count != 2 || stamps.Any(admitted => !admitted)) return Held(
            output.Failure == OriginalMailingListCleaningDisposition.CapacityHeld ? output.Failure :
                OriginalMailingListCleaningDisposition.InvalidStoredProjection);
        var command = CreateCommand(connection, """
            SELECT id,account_id,name,kind,provider_path,total_count,unread_count FROM folders
            WHERE account_id COLLATE BINARY=$account AND (id COLLATE BINARY=$source OR id COLLATE BINARY=$destination)
            ORDER BY id LIMIT 3;
            """, transaction);
        await using var physical = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", scope.AccountId); AddParameter(command, "$source", scope.SourceFolderId);
            AddParameter(command, "$destination", destination);
            var folders = await ReadFoldersAsync(command, token);
            if (folders.Count != 2 || folders.Count(folder => folder.Id == scope.SourceFolderId) != 1 ||
                folders.Count(folder => folder.Id == destination) != 1 || folders.Any(folder => folder.AccountId != scope.AccountId))
                return Held(OriginalMailingListCleaningDisposition.InvalidStoredProjection);
            return new(OriginalMailingListCleaningDisposition.Complete, scope, identity.Value.Epoch,
                destination, Array.AsReadOnly(folders.ToArray()));
        }
        catch (Exception error)
        { physical.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }

    private static bool ValidOriginalCleaningScope(OriginalMailingListCleaningScope scope) =>
        IsExactMailSourceLifetimeId(scope.AccountId) && IsProviderFetchIdentity(scope.SourceFolderId) &&
        !LegacySampleMailboxIdentity.IsReservedAccountId(scope.AccountId) &&
        IsCanonicalMailSourceAccountIncarnation(scope.ExpectedAccountIncarnationId) &&
        IsValidMessageIncarnation(scope.ExpectedLocalAccountGeneration) &&
        Enum.IsDefined(scope.ExpectedProviderKind) && ObservedMailingListIdentity.IsSupported(scope.ObservedListId);

    private static OriginalMailingListCleaningCohort CleaningCohortHeld(OriginalMailingListCleaningScope scope,
        OriginalMailingListCleaningDisposition reason, string? epoch = null, long matches = 0,
        long total = 0, long unknown = 0) => new(reason, scope, epoch, matches, total, unknown, []);

    // Cumulative retained summary/source/hash destinations only. Each row's
    // selected-content admission independently funds its full original input.
    // Neither counter is an allocator reservation or native/query-work bound.
    private sealed class OriginalCleaningOutputAdmission
    {
        private long encoded, characters;
        internal bool IncludePublishedHeaders { get; init; }
        internal MailCleaningCohortStorageAdmission? ReadSourceAdmission { get; init; }
        internal void ReadSourceCapacityHeld()=>Failure=OriginalMailingListCleaningDisposition.CapacityHeld;
        internal void ReadSourceUnavailable()=>Failure=OriginalMailingListCleaningDisposition.Unavailable;
        internal int HeaderCharacters { get; private set; }
        private long headerEncodedBytes;
        internal bool ChargeHeaderEncoded(long bytes)
        {
            if(bytes<0 || bytes>OriginalMailingListCleaningLimits.MaximumRetainedHeaderEncodedBytes-headerEncodedBytes)return false;
            headerEncodedBytes+=bytes;return true;
        }
        internal bool ChargeHeader(long count)
        {
            if (count < 0 || count > OriginalMailingListCleaningLimits.MaximumRetainedHeaderCharacters - HeaderCharacters)
                return false;
            HeaderCharacters = checked(HeaderCharacters + (int)count); return true;
        }
        internal OriginalMailingListCleaningDisposition Failure { get; private set; } =
            OriginalMailingListCleaningDisposition.SourceChanged;
        internal void Invalid() => Failure = OriginalMailingListCleaningDisposition.InvalidStoredProjection;
        internal bool Charge(long bytes, long chars)
        {
            if (bytes < 0 || chars < 0 ||
                bytes > OriginalMailingListCleaningLimits.MaximumRetainedSummaryEncodedBytes - encoded ||
                chars > OriginalMailingListCleaningLimits.MaximumRetainedSummaryCharacters - characters)
            { Failure = OriginalMailingListCleaningDisposition.CapacityHeld; return false; }
            encoded += bytes; characters += chars; return true;
        }
    }

    private static async Task<bool> MatchesOriginalCleaningScopeAsync(SqliteConnection connection,
        SqliteTransaction transaction, OriginalMailingListCleaningScope scope, CancellationToken token) =>
        await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM accounts a
                JOIN account_removal_generations g ON g.account_id COLLATE BINARY=a.id
                JOIN folders f ON f.account_id COLLATE BINARY=a.id
                WHERE a.id COLLATE BINARY=$account AND a.account_incarnation_id COLLATE BINARY=$incarnation
                    AND a.provider_kind COLLATE BINARY=$provider AND typeof(a.is_enabled)='integer' AND a.is_enabled=1
                    AND g.generation COLLATE BINARY=$generation AND f.id COLLATE BINARY=$folder
                    AND NOT EXISTS(SELECT 1 FROM account_removal_intents r WHERE r.account_id COLLATE BINARY=a.id)
                    AND NOT EXISTS(SELECT 1 FROM restored_account_reservations r WHERE r.account_id COLLATE BINARY=a.id));
            """, token, transaction, ("$account", scope.AccountId), ("$incarnation", scope.ExpectedAccountIncarnationId),
            ("$provider", scope.ExpectedProviderKind.ToString()), ("$generation", scope.ExpectedLocalAccountGeneration),
            ("$folder", scope.SourceFolderId)) == 1;

    private async Task<OriginalMailingListCleaningCohort> ReadOriginalCleaningCohortInSnapshotAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        OriginalMailingListCleaningScope scope, OriginalCleaningOutputAdmission output, CancellationToken token)
    {
        var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, token);
        if (identity is null) return CleaningCohortHeld(scope, OriginalMailingListCleaningDisposition.Unavailable);
        var epoch = identity.Value.Epoch;
        if (options.RequiredExistingProfile is { } selected && selected.DatabaseEpoch != epoch ||
            !await MatchesOriginalCleaningScopeAsync(connection, transaction, scope, token))
            return CleaningCohortHeld(scope, OriginalMailingListCleaningDisposition.SourceChanged);

        var relation = BuildMailWindowRelation(new FolderMailQueryWindowScope(scope.AccountId, scope.SourceFolderId));
        var folderCount = await ScalarAsync<long>(connection,
            $"SELECT count(*) {relation.FromClause} {relation.WhereClause};", token, transaction,
            relation.Parameters.Select(p => (p.Name, p.Value)).ToArray());
        var unknown = await ScalarAsync<long>(connection,
            $"SELECT count(*) {relation.FromClause} {relation.WhereClause} AND NOT EXISTS(" +
                "SELECT 1 FROM selected_message_mime_list_evidence e WHERE e.message_id COLLATE BINARY=m.id);",
            token, transaction, relation.Parameters.Select(p => (p.Name, p.Value)).ToArray());
        var exact = ExactOriginalCleaningRelation(relation, scope.ObservedListId);
        var sql = BuildMailWindowSql(new FolderMailQueryWindowScope(scope.AccountId, scope.SourceFolderId), exact, null);
        var values = exact.Parameters.Select(p => (p.Name, p.Value)).ToArray();
        var count = await ScalarAsync<long>(connection, sql.CountSql, token, transaction, values);
        if (folderCount < 0 || unknown < 0 || unknown > folderCount || count < 0 || count > folderCount - unknown)
            return CleaningCohortHeld(scope, OriginalMailingListCleaningDisposition.InvalidStoredProjection);
        if (count > OriginalMailingListCleaningLimits.MaximumCompleteRows)
            return CleaningCohortHeld(scope, OriginalMailingListCleaningDisposition.CapacityHeld,
                epoch, count, folderCount, unknown);
        // LEFT semantics do not discard missing incarnations or ownership. IDs
        // alone are read under same-row native type/encoded-length admission.
        var ids = await ReadLocalProfileRowsAsync(connection, transaction,
            $"SELECT m.id,typeof(m.id),length(CAST(m.id AS BLOB)) {exact.FromClause} {exact.WhereClause} " +
                "ORDER BY m.date_utc DESC,m.id LIMIT $cleaningLimit;",
            reader => ReadCleaningBoundedText(reader, 0, 1, 2,
                SelectedOriginalMessageReadLimits.Default.MaximumFieldEncodedBytes, output),
            OriginalMailingListCleaningLimits.MaximumCompleteRows + 1, token,
            [.. values, ("$cleaningLimit", OriginalMailingListCleaningLimits.MaximumCompleteRows + 1)]);
        if (ids.Count != count || ids.Any(id => id is null) ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            return CleaningCohortHeld(scope, output.Failure == OriginalMailingListCleaningDisposition.CapacityHeld
                ? output.Failure : OriginalMailingListCleaningDisposition.InvalidStoredProjection,
                epoch, count, folderCount, unknown);
        var rows = new List<OriginalMailingListCleaningRow>(ids.Count);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var row = await ReadOriginalCleaningRowAsync(connection, transaction, scope, id!, null, output, token);
            if (row is null) return CleaningCohortHeld(scope, output.Failure, epoch, count, folderCount, unknown);
            rows.Add(row);
        }
        return new(OriginalMailingListCleaningDisposition.Complete, scope, epoch, count, folderCount, unknown,
            Array.AsReadOnly(rows.ToArray())) { PublishedHeaderChargedCharacters = output.HeaderCharacters };
    }

    private static string? ReadCleaningBoundedText(SqliteDataReader reader, int value, int type, int length,
        int maximumBytes, OriginalCleaningOutputAdmission output)
    {
        if (reader.GetFieldType(type) != typeof(string) || reader.GetString(type) != "text" ||
            reader.IsDBNull(length) || reader.GetFieldType(length) != typeof(long) || reader.IsDBNull(value))
        { output.Invalid(); return null; }
        var bytes = reader.GetInt64(length);
        if (bytes < 1 || bytes > maximumBytes || reader.GetFieldType(value) != typeof(string))
        { output.Invalid(); return null; }
        if (!output.Charge(bytes, bytes)) return null;
        return reader.GetString(value);
    }

    private static async Task<bool> AdmitCleaningSummaryDestinationAsync(SqliteConnection connection,
        SqliteTransaction transaction, string messageId, OriginalCleaningOutputAdmission output, CancellationToken token)
    {
        // Bound ALL original summary destinations, recipient JSON+parsed values
        // included, before ReadSummaryAsync's folder-owner and summary factories.
        // UTF8 is already qualified by the unchanged epoch helper. Encoded input
        // length conservatively bounds UTF16 output; duplicate retained array/
        // hash/copy destinations are charged, with no refund for temporary input.
        string[] fields = ["m.id", "m.account_id", "m.folder_id", "m.from_address", "m.to_json", "m.cc_json",
            "m.subject", "m.body_preview", "m.date_utc", "m.thread_id", "m.provider_message_id",
            "(SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id=m.id)",
            "(SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id=m.id)",
            CurrentGmailCategoryProjectionSql];
        var lengths = string.Join(",", fields.Select(f => SelectedOriginalAdmissionTextLength(f, true)));
        var stamps = await ReadLocalProfileRowsAsync(connection, transaction,
            "SELECT " + lengths + ",CASE WHEN m.is_read IN(0,1) AND m.is_flagged IN(0,1) " +
                "AND m.has_attachments IN(0,1) AND m.has_known_date IN(0,1) THEN 1 ELSE 0 END " +
                "FROM messages m WHERE m.id=$cleaningMessage LIMIT 2;",
            reader => {
                long total = 0;
                for (var i = 0; i < fields.Length; i++)
                {
                    if (reader.IsDBNull(i) || reader.GetFieldType(i) != typeof(long)) return false;
                    var length = reader.GetInt64(i);
                    if (length < 0 || length > SelectedOriginalMessageReadLimits.Default.MaximumRecipientJsonEncodedBytes)
                        return false;
                    total = checked(total + length);
                }
                return reader.GetFieldType(fields.Length) == typeof(long) && reader.GetInt64(fields.Length) == 1 &&
                    output.Charge(checked(2 * total + 8192), checked(2 * total + 4096));
            }, 2, token, [("$cleaningMessage", messageId)]);
        if (stamps.Count != 1 || !stamps[0])
        { if (output.Failure != OriginalMailingListCleaningDisposition.CapacityHeld) output.Invalid(); return false; }
        return true;
    }

    private async Task<OriginalMailingListCleaningRow?> ReadOriginalCleaningRowAsync(SqliteConnection connection,
        SqliteTransaction transaction, OriginalMailingListCleaningScope scope, string messageId,
        string? expectedIncarnation, OriginalCleaningOutputAdmission output, CancellationToken token,
        SelectedOriginalContentAdmission? retainedInputAdmission = null)
    {
        if (!output.Charge(8192, 4096)) return null;
        var stamps = await ReadLocalProfileRowsAsync(connection, transaction, """
            SELECT v.incarnation,typeof(v.incarnation),length(CAST(v.incarnation AS BLOB)),
                e.observed_list_id,typeof(e.observed_list_id),length(CAST(e.observed_list_id AS BLOB)),
                coalesce(b.sha256,original.local_import_raw_sha256),
                typeof(coalesce(b.sha256,original.local_import_raw_sha256)),
                length(CAST(coalesce(b.sha256,original.local_import_raw_sha256) AS BLOB))
            FROM messages m LEFT JOIN message_row_incarnations v ON v.message_id COLLATE BINARY=m.id
            JOIN selected_message_mime_list_evidence e ON e.message_id COLLATE BINARY=m.id
            JOIN message_mime_list_evidence original ON original.message_id COLLATE BINARY=m.id
            LEFT JOIN provider_content_publications p ON p.fetch_token=m.content_publication_token AND p.state='Committed'
            LEFT JOIN provider_content_publication_blobs b ON b.fetch_token=p.fetch_token AND b.ordinal=0
                AND b.kind='RawMime' AND b.storage_key IS m.raw_mime_storage_key
            WHERE m.id COLLATE BINARY=$message AND m.account_id COLLATE BINARY=$account
                AND m.folder_id COLLATE BINARY=$folder LIMIT 2;
            """, reader => (
                Incarnation: ReadCleaningBoundedText(reader, 0, 1, 2, 32, output),
                List: ReadCleaningBoundedText(reader, 3, 4, 5, ObservedMailingListIdentity.MaximumCharacters, output),
                Raw: ReadCleaningBoundedText(reader, 6, 7, 8, 64, output)),
            2, token, [("$message", messageId), ("$account", scope.AccountId), ("$folder", scope.SourceFolderId)]);
        if (stamps.Count != 1) { if (stamps.Count > 1) output.Invalid(); return null; }
        var stamp = stamps[0];
        if (!IsValidMessageIncarnation(stamp.Incarnation) || expectedIncarnation is not null && stamp.Incarnation != expectedIncarnation ||
            !ObservedMailingListIdentity.IsSupported(stamp.List) ||
            !ObservedMailingListIdentity.Comparer.Equals(stamp.List, scope.ObservedListId) || !IsLowerHex(stamp.Raw, 64)) return null;
        if (!IsExactMailSourceLifetimeId(messageId)) { output.Invalid(); return null; }
        var admission = retainedInputAdmission ?? new SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits.Default);
        if (retainedInputAdmission is null && !admission.Charge(32, 4096)) return null;
        var source = new SelectedOriginalMessageSource(scope.AccountId, scope.ExpectedAccountIncarnationId,
            messageId, stamp.Incarnation!);
        if (!await MatchesSelectedOriginalMessageSourceAsync(connection, transaction, source, token)) return null;
        var admitted = await AdmitSelectedOriginalContentAsync(connection, transaction, source, admission, token);
        if (admitted != SelectedOriginalMessageBoundedReadStatus.Complete)
        {
            if (admitted == SelectedOriginalMessageBoundedReadStatus.LimitExceeded) output.Charge(long.MaxValue, long.MaxValue);
            else if (admitted == SelectedOriginalMessageBoundedReadStatus.InvalidStoredProjection) output.Invalid();
            return null;
        }
        if (!await AdmitCleaningSummaryDestinationAsync(connection, transaction, messageId, output, token)) return null;
        var summary = await ReadSummaryAsync(connection, messageId, token, transaction);
        if (summary is null || summary.AccountId != scope.AccountId || summary.FolderId != scope.SourceFolderId ||
            summary.LocalIncarnationToken != stamp.Incarnation || summary.MailingListEvidence.ObservedListId != stamp.List) return null;
        MailSubscriptionReadSourceObservation? readSource=null;
        if(output.ReadSourceAdmission is { } readLoan)
        {
            readSource=await ReadOriginalCleaningReadSourceAsync(connection,transaction,scope,summary,readLoan,output,token);
            if(readSource is null)
            {if(output.Failure==OriginalMailingListCleaningDisposition.SourceChanged)output.ReadSourceUnavailable();return null;}
        }
        var message = await ReadMessageInTransactionAsync(connection, transaction, summary, token);
        var key = await ReadSelectedRawStorageKeyAsync(connection, transaction, scope.AccountId, messageId, token);
        if (message is not { HasUsableProjection: true } || key is null ||
            !output.Charge(checked(8192L + 40L * (message.Parts.Count + message.Attachments.Count)),
                checked(4096L + 20L * (message.Parts.Count + message.Attachments.Count)))) return null;
        var content = SelectedOriginalMessageContentWitness.Create(message);
        if (!IsLowerHex(content, 64)) return null;
        // No mutable list escapes the original materializer's result.
        var frozen = summary with { To = Array.AsReadOnly(summary.To.ToArray()), Cc = Array.AsReadOnly(summary.Cc.ToArray()) };
        var headers = output.IncludePublishedHeaders
            ? await ReadOriginalPublishedCleaningHeadersAsync(connection, transaction, messageId, stamp.Raw!, output, token)
            : null;
        return new(source, frozen, content!, FingerprintSelectedRawPointer(key), stamp.Raw!)
        { PublishedProtectionHeaders = headers, ReadSource = readSource };
    }

    private async Task<MailSubscriptionReadSourceObservation?> ReadOriginalCleaningReadSourceAsync(SqliteConnection connection,
        SqliteTransaction transaction,OriginalMailingListCleaningScope scope,MailMessageSummary summary,
        MailCleaningCohortStorageAdmission loan,OriginalCleaningOutputAdmission output,CancellationToken token)
    {
        if(!loan.Charge(workingBytes:4096)){output.ReadSourceCapacityHeld();return null;}
        var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,token);
        var rows=await ReadLocalProfileRowsAsync(connection,transaction,$"""
            SELECT typeof({OriginalMessageStateFolderPathSql}),length(CAST({OriginalMessageStateFolderPathSql} AS BLOB)),CAST({OriginalMessageStateFolderPathSql} AS BLOB),
                typeof(p.generation),length(CAST(p.generation AS BLOB)),CAST(p.generation AS BLOB)
            FROM messages m JOIN folders f ON f.id=m.folder_id AND f.account_id=m.account_id
                JOIN message_folder_placements p ON p.message_id=m.id
            WHERE m.id=$message AND m.account_id=$account AND f.id=$folder LIMIT 2;
            """,reader=>
            {
                if(reader.GetString(0)!="text" || reader.GetString(3)!="text" || reader.GetFieldType(1)!=typeof(long) || reader.GetFieldType(4)!=typeof(long))
                {output.Invalid();return null;}
                var pathBytes=reader.GetInt64(1);var placementBytes=reader.GetInt64(4);
                if(pathBytes is <1 or >16384 || placementBytes is <1 or >128){output.Invalid();return null;}
                if(!loan.Charge(workingBytes:checked(3*(pathBytes+placementBytes)+512)))
                {output.ReadSourceCapacityHeld();return null;}
                var path=ReadProviderFetchText(reader,2,encoding,16384,checked((int)pathBytes));
                var placement=ReadProviderFetchText(reader,5,encoding,128,checked((int)placementBytes));
                var providerId=summary.ProviderMessageId??summary.Id;
                if(!OriginalCleaningDurableFormat.IsFolderReference(path) || !OriginalCleaningDurableFormat.IsFolderReference(providerId) ||
                    !IsValidMessageIncarnation(placement))return null;
                return new MailSubscriptionReadSourceObservation(placement!,new(path!,providerId));
            },2,token,("$message",summary.Id),("$account",scope.AccountId),("$folder",scope.SourceFolderId));
        return rows.Count==1?rows[0]:null;
    }

    private async Task<OriginalCleaningProtectionHeaderObservation?> ReadOriginalPublishedCleaningHeadersAsync(
        SqliteConnection connection, SqliteTransaction transaction, string messageId, string rawSha256,
        OriginalCleaningOutputAdmission output, CancellationToken token)
    {
        // Every fixed/result destination, including refused prefixes, is charged
        // before the query. This is header output, not Source4/body credit.
        if (!output.ChargeHeader(256)) return null;
        const string relation = """
            FROM message_mime_list_evidence e
            JOIN selected_message_mime_list_evidence selected ON selected.message_id=e.message_id
            JOIN messages m ON m.id=e.message_id
            LEFT JOIN provider_content_publications p ON p.fetch_token=m.content_publication_token
            LEFT JOIN provider_content_publication_blobs b ON b.fetch_token=p.fetch_token AND b.ordinal=0
                AND b.kind='RawMime' AND b.storage_key IS m.raw_mime_storage_key
            LEFT JOIN local_import_message_creations c ON c.message_id=m.id
            WHERE e.message_id COLLATE BINARY=$message AND e.cleaning_raw_sha256 COLLATE BINARY=$raw
                AND ((e.local_import_creation_token IS NULL AND e.local_import_raw_sha256 IS NULL
                    AND m.content_projection_status=1 AND p.state='Committed' AND p.projection_status=1
                    AND p.account_id IS m.account_id AND p.message_id IS m.id
                    AND p.cleaning_protection_evidence_sha256 IS NOT NULL AND b.sha256 IS e.cleaning_raw_sha256)
                  OR (e.local_import_creation_token IS NOT NULL AND e.local_import_raw_sha256 IS e.cleaning_raw_sha256
                    AND c.creation_token IS e.local_import_creation_token AND c.account_id IS m.account_id
                    AND c.raw_storage_key IS m.raw_mime_storage_key
                    AND c.content_fingerprint IS ('mime-bytes-v2:sha256:'||e.cleaning_raw_sha256)))
            """;
        var parameters = new (string Name, object? Value)[] { ("$message", messageId), ("$raw", rawSha256) };
        var lengths = await ReadLocalProfileRowsAsync(connection, transaction,
            "SELECT typeof(e.cleaning_list_id),length(CAST(e.cleaning_list_id AS BLOB))," +
            "typeof(e.cleaning_list_unsubscribe),length(CAST(e.cleaning_list_unsubscribe AS BLOB)) " + relation + " LIMIT 2;",
            reader =>
            {
                if (reader.GetString(0) != "text" || reader.GetString(2) != "text" ||
                    reader.GetFieldType(1) != typeof(long) || reader.GetFieldType(3) != typeof(long)) return (First:-1L,Second:-1L);
                var first = reader.GetInt64(1); var second = reader.GetInt64(3);
                var maximum = OriginalMailingListCleaningLimits.MaximumIngestionHeaderEncodedBytes;
                if (first < 1 || second < 0 || first > maximum || second > maximum-first) return (First:-1L,Second:-1L);
                return (First:first,Second:second);
            }, 2, token, parameters);
        // UTF8 source identity/encoding has already been admitted by the SAME
        // original snapshot. Native byte length conservatively funds GetString
        // plus later policy composition; no array/string precedes this gate.
        if (lengths.Count != 1 || lengths[0].First < 0 || lengths[0].Second < 0) return null;
        var bytes=checked(lengths[0].First+lengths[0].Second);
        if(!output.ChargeHeaderEncoded(bytes) || !output.ChargeHeader(bytes))return null;
        var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,token);
        var values = await ReadLocalProfileRowsAsync(connection, transaction,
            "SELECT CAST(e.cleaning_list_id AS BLOB),CAST(e.cleaning_list_unsubscribe AS BLOB) " + relation + " LIMIT 2;",
            reader => (List: ReadProviderFetchText(reader,0,encoding,MimeCleaningProtectionEvidenceFormat.MaximumHeaderEncodedBytes,checked((int)lengths[0].First)),
                Unsubscribe: ReadProviderFetchText(reader,1,encoding,MimeCleaningProtectionEvidenceFormat.MaximumHeaderEncodedBytes,checked((int)lengths[0].Second))),
            2, token, parameters);
        if (values.Count != 1) return null;
        var stored=values[0];
        if(stored.List is null || stored.Unsubscribe is null)return null;
        var value = new OriginalCleaningProtectionHeaderObservation(rawSha256, stored.List, stored.Unsubscribe);
        return value.MatchesBoundedRaw(rawSha256) ? value : null;
    }

    private Task<MailMessageSummary?> MatchOriginalCleaningMoveAsync(SqliteConnection connection,
        SqliteTransaction transaction, OriginalMailingListCleaningExpectation expected,
        OriginalCleaningOutputAdmission output, string accountId,
        string messageId, string destinationFolderId, string expectedIncarnation,
        MailProviderKind? provider, string? accountGeneration,
        CancellationToken token) => MatchOriginalCleaningSourceAsync(connection, transaction,
            expected, output, accountId, messageId, expectedIncarnation, provider,
            accountGeneration, destinationFolderId, token);

    // SAME funded original source/content/protection predicate for an explicit
    // Read leg and Move. A Read-only caller has no invented destination. Only
    // Move asks the existing route/provider-alias preflights to materialize.
    private async Task<MailMessageSummary?> MatchOriginalCleaningSourceAsync(SqliteConnection connection,
        SqliteTransaction transaction, OriginalMailingListCleaningExpectation expected,
        OriginalCleaningOutputAdmission output, string accountId,
        string messageId, string expectedIncarnation,
        MailProviderKind? provider, string? accountGeneration,
        string? destinationFolderId, CancellationToken token)
    {
        // The explicit public overload owns/charges this actual counter BEFORE
        // original core normalization, then retains it through this same txn.
        if (expected.Scope is null || expected.Row is null || expected.Row.Source is null ||
            expected.Row.Summary is null || expected.ProtectionHeaders is null || !ValidOriginalCleaningScope(expected.Scope) ||
            !IsValidSelectedOriginalMessageSource(expected.Row.Source) ||
            destinationFolderId is not null && !IsProviderFetchIdentity(destinationFolderId) ||
            !IsLowerHex(expected.DatabaseEpoch, 32) || expected.Scope.AccountId != accountId ||
            expected.Row.Source.AccountId != accountId || expected.Row.Source.MessageId != messageId ||
            expected.Row.Source.MessageLocalIncarnationToken != expectedIncarnation ||
            expected.Scope.ExpectedProviderKind != provider || expected.Scope.ExpectedLocalAccountGeneration != accountGeneration ||
            expected.Row.Source.AccountIncarnationId != expected.Scope.ExpectedAccountIncarnationId ||
            !IsLowerHex(expected.Row.ContentWitness, 64) || !IsLowerHex(expected.Row.RawPointerWitness, 64) ||
            !IsLowerHex(expected.Row.RawMimeSha256, 64) ||
            expected.ProtectionHeaders.RawSha256 != expected.Row.RawMimeSha256) return null;
        var identity = await ReadOriginalObservationIdentityAsync(connection, transaction, token);
        if (identity is null || identity.Value.Epoch != expected.DatabaseEpoch ||
            options.RequiredExistingProfile is { } selected && selected.DatabaseEpoch != expected.DatabaseEpoch ||
            !await MatchesOriginalCleaningScopeAsync(connection, transaction, expected.Scope, token)) return null;
        // The original queued core later reads destination fields; the local
        // core later reads account/placement generations. Admit those actual
        // destinations in THIS same snapshot before any of their factories.
        if (destinationFolderId is not null)
        {
            var routes = await ReadOriginalCleaningRoutesInSnapshotAsync(connection, transaction,
                expected.Scope, destinationFolderId, output, token);
            if (routes.Disposition != OriginalMailingListCleaningDisposition.Complete) return null;
        }
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM message_folder_placements
                    WHERE message_id COLLATE BINARY=$message AND typeof(generation)='text'
                        AND length(CAST(generation AS BLOB))=32);
                """, token, transaction, ("$message", messageId)) != 1) return null;
        var input = new SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits.Default);
        if (!input.Charge(32, 4096)) return null;
        // Original PreserveInitialProviderLocation reads these five fields even
        // before its IMAP-only seed query. Keep its real materializer, admitting
        // optional existing rows and every actual nullable path/ID first.
        if (destinationFolderId is not null)
        {
        var field = SelectedOriginalMessageReadLimits.Default.MaximumFieldEncodedBytes;
        var providerStatus = await ReadSelectedOriginalAdmissionRowsAsync(connection, transaction, expected.Row.Source, input,
            [("folder_provider_path",false,field,4,4), ("provider_message_id",false,field,4,4),
             ("pending_operation_id",true,field,2,2), ("pending_destination_path",true,field,2,2)],
            "uid_validity IS NULL OR (typeof(uid_validity)='integer' AND uid_validity BETWEEN 1 AND 4294967295)",
            "FROM provider_message_locations WHERE account_id=$accountId AND message_id=$messageId", "", 1, false, 128, token);
        if (providerStatus != SelectedOriginalMessageBoundedReadStatus.Complete) return null;
        var aliasStatus = await ReadSelectedOriginalAdmissionRowsAsync(connection, transaction, expected.Row.Source, input,
            [("message_id",false,field,2,2)], "1",
            "FROM provider_message_aliases WHERE account_id=$accountId AND uid_validity=0 " +
                "AND provider_message_id=(SELECT provider_message_id FROM messages WHERE id=$messageId) " +
                "AND folder_provider_path=(SELECT f.provider_path FROM messages m JOIN folders f ON f.id=m.folder_id " +
                    "AND f.account_id=m.account_id WHERE m.id=$messageId)", "", 1, false, 64, token);
        if (aliasStatus != SelectedOriginalMessageBoundedReadStatus.Complete) return null;
        }
        var actual = await ReadOriginalCleaningRowAsync(connection, transaction, expected.Scope, messageId,
            expectedIncarnation, output, token, input);
        if (actual is null || actual.Source != expected.Row.Source || actual.ContentWitness != expected.Row.ContentWitness ||
            actual.RawPointerWitness != expected.Row.RawPointerWitness || actual.RawMimeSha256 != expected.Row.RawMimeSha256 ||
            !OriginalCleaningSummaryEquals(actual.Summary, expected.Row.Summary)) return null;
        var headerChars = checked((long)expected.ProtectionHeaders.ListId.Length + expected.ProtectionHeaders.ListUnsubscribe.Length);
        if (!output.Charge(checked(4 * headerChars + 4096), checked(2 * headerChars + 4096))) return null;
        if (OriginalCleaningProtectionPolicy.RiskFlags(actual.Summary, expected.ProtectionHeaders).Count != 0) return null;
        return actual.Summary;
    }

    private static bool OriginalCleaningSummaryEquals(MailMessageSummary a, MailMessageSummary b) =>
        MailCleaningCohortStorageFormat.SameReviewedSummary(a,b);

}
